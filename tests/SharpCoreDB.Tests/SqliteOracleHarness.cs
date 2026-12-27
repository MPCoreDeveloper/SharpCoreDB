// <copyright file="SqliteOracleHarness.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Data.Sqlite;
using SQLitePCL;
using SharpCoreDB.Data.Provider;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// Shared machinery for the live-SQLite oracles: runs one <see cref="OracleCase"/> against real SQLite and
/// against SharpCoreDB on both storage layouts and compares rows, columns and errors. Used by the hand-written
/// corpus (<c>SqliteSyntaxOracleTests</c>) and the seeded generator (<c>SqliteGeneratedOracleTests</c>).
/// Expected results are produced by SQLite itself, never written by hand.
/// </summary>
internal sealed class SqliteOracleHarness : IDisposable
{
    private readonly DialectProfileTestHost _host;

    static SqliteOracleHarness() => Batteries_V2.Init();

    internal SqliteOracleHarness(string rootPrefix, string filePrefix) =>
        _host = new DialectProfileTestHost(rootPrefix, filePrefix);

    public void Dispose() => _host.Dispose();

    internal sealed record OracleCase(
        string Name,
        string[] Setup,
        string Query,
        bool ForeignKeys = false,
        string[]? Profiles = null,
        bool Reopen = false,
        bool CompareError = true);

    internal sealed record Outcome(
        bool Failed,
        string? Error,
        List<string> Columns,
        List<string[]> Rows);

    internal static List<OracleCase> LoadCases(string directory)
    {
        var cases = new List<OracleCase>();
        if (!Directory.Exists(directory))
        {
            return cases;
        }

        foreach (string file in Directory.EnumerateFiles(directory, "*.json").OrderBy(static path => path, StringComparer.Ordinal))
        {
            cases.AddRange(LoadCasesFromFile(file));
        }

        return cases;
    }

    /// <summary>
    /// Reads one corpus file (issue #985: the ADO.NET provider pass runs the outside review's 72 cases, one shared
    /// file, so the gate stays inside its budget).
    /// </summary>
    /// <param name="file">The JSON file.</param>
    /// <returns>The cases in it, in file order.</returns>
    internal static List<OracleCase> LoadCasesFromFile(string file)
    {
        if (!File.Exists(file))
        {
            return [];
        }

        var options = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        string json = File.ReadAllText(file);
        List<OracleCase>? parsed = System.Text.Json.JsonSerializer.Deserialize<List<OracleCase>>(json, options);
        return parsed is null ? [] : [.. parsed.Select(testCase => NormalizeCase(testCase, file))];
    }

    /// <summary>
    /// A corpus case with its two required fields settled: `setup` may be left out (it is then the empty list) and a case
    /// without a `query` is refused. Both used to be a silent pass: an absent `setup` deserialized to <c>null</c>, the
    /// setup loop threw a <c>NullReferenceException</c> on both engines, and <see cref="Compare"/> read "both failed with
    /// the same message" as agreement — a case that never ran counted as green (issue #953).
    /// </summary>
    /// <param name="testCase">The case as read.</param>
    /// <param name="file">The corpus file, for the error message.</param>
    /// <returns>The case with its setup list present.</returns>
    /// <exception cref="InvalidOperationException">The case has no query.</exception>
    internal static OracleCase NormalizeCase(OracleCase testCase, string file)
    {
        if (string.IsNullOrWhiteSpace(testCase.Query))
        {
            throw new InvalidOperationException(
                $"{Path.GetFileName(file)}: oracle case '{testCase.Name}' has no query");
        }

        return testCase.Setup is null ? testCase with { Setup = [] } : testCase;
    }

    internal static Outcome RunSqlite(OracleCase testCase)
    {
        try
        {
            using var connection = OpenSqlite(testCase.ForeignKeys);
            foreach (string statement in testCase.Setup)
            {
                using var setup = connection.CreateCommand();
                setup.CommandText = statement;
                setup.ExecuteNonQuery();
            }

            using var query = connection.CreateCommand();
            query.CommandText = testCase.Query;
            if (IsNonQuery(testCase.Query))
            {
                query.ExecuteNonQuery();
                return new Outcome(false, null, [], []);
            }

            using var reader = query.ExecuteReader();
            var columns = new List<string>();
            for (int i = 0; i < reader.FieldCount; i++)
            {
                columns.Add(reader.GetName(i));
            }

            var rows = new List<string[]>();
            while (reader.Read())
            {
                var values = new string[reader.FieldCount];
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    values[i] = FormatValue(reader.IsDBNull(i) ? null : reader.GetValue(i));
                }

                rows.Add(values);
            }

            return new Outcome(false, null, columns, rows);
        }
        catch (Exception exception)
        {
            return new Outcome(true, NormalizeSqliteError(exception), [], []);
        }
    }

    internal Outcome RunSharpCoreDb(OracleCase testCase, SqlDialectKind profile, bool singleFile)
    {
        string suffix = singleFile ? ".scdb" : "dir";
        string path = Path.Combine(
            _host.Root,
            $"{Sanitize(testCase.Name)}_{profile}_{(singleFile ? "sf" : "dir")}_{Guid.NewGuid():N}{suffix}");
        IDatabase? database = null;
        try
        {
            database = _host.Factory.Create(path, "pw", config: new DatabaseConfig { SqlDialect = profile });
            foreach (string statement in testCase.Setup)
            {
                database.ExecuteSQL(statement);
            }

            if (testCase.Reopen)
            {
                (database as IDisposable)?.Dispose();
                database = _host.Factory.Create(path, "pw", config: new DatabaseConfig { SqlDialect = profile });
            }

            if (IsNonQuery(testCase.Query))
            {
                database.ExecuteSQL(testCase.Query);
                return new Outcome(false, null, [], []);
            }

            List<Dictionary<string, object>> rows = database.ExecuteQuery(testCase.Query, []);
            List<string> columns = rows.Count > 0 ? [.. rows[0].Keys] : [];
            var formatted = rows
                .Select(row => columns.Select(column => FormatValue(row.TryGetValue(column, out var value) ? value : null)).ToArray())
                .ToList();
            return new Outcome(false, null, columns, formatted);
        }
        catch (Exception exception)
        {
            return new Outcome(true, exception.Message.Trim(), [], []);
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Runs one case through the ADO.NET provider (<see cref="SharpCoreDBConnection"/>) instead of the engine's
    /// <c>IDatabase</c> surface (issue #985, outside review §7 recommendation 5): the same setup, the same query, the
    /// same profile and the same comparison as <see cref="RunSharpCoreDb"/>, so a statement that disagrees through the
    /// provider is caught by the shared corpus and not only by the provider's own tests. An error is compared by its
    /// innermost message — the provider wraps the engine exception in
    /// <c>SharpCoreDBException("Error executing … command.", inner)</c>, and the wording that matters is the engine's.
    /// </summary>
    /// <param name="testCase">The case to run.</param>
    /// <param name="profile">The SQL dialect profile (the connection string's <c>Dialect</c>).</param>
    /// <param name="singleFile">Whether to run the single-file or the directory layout.</param>
    /// <returns>The outcome, comparable with <see cref="Compare"/> against the SQLite one.</returns>
    internal Outcome RunSharpCoreDbViaProvider(OracleCase testCase, SqlDialectKind profile, bool singleFile)
    {
        string suffix = singleFile ? ".scdb" : "dir";
        string path = Path.Combine(
            _host.Root,
            $"{Sanitize(testCase.Name)}_{profile}_ado_{(singleFile ? "sf" : "dir")}_{Guid.NewGuid():N}{suffix}");
        SharpCoreDBConnection? connection = null;
        try
        {
            connection = OpenProvider(path, profile);
            foreach (string statement in testCase.Setup)
            {
                RunProviderStatement(connection, statement);
            }

            if (testCase.Reopen)
            {
                connection.Dispose();
                connection = OpenProvider(path, profile);
            }

            if (IsNonQuery(testCase.Query))
            {
                RunProviderStatement(connection, testCase.Query);
                return new Outcome(false, null, [], []);
            }

            using var command = connection.CreateCommand();
            command.CommandText = testCase.Query;
            using var reader = command.ExecuteReader();
            var columns = new List<string>();
            for (int i = 0; i < reader.FieldCount; i++)
            {
                columns.Add(reader.GetName(i));
            }

            var rows = new List<string[]>();
            while (reader.Read())
            {
                var values = new string[reader.FieldCount];
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    values[i] = FormatValue(reader.IsDBNull(i) ? null : reader.GetValue(i));
                }

                rows.Add(values);
            }

            return new Outcome(false, null, columns, rows);
        }
        catch (Exception exception)
        {
            return new Outcome(true, exception.GetBaseException().Message.Trim(), [], []);
        }
        finally
        {
            connection?.Dispose();
        }
    }

    /// <summary>
    /// The state a script leaves after a statement it contains failed (issue #985, outside review §7 recommendation 5:
    /// compare the state after a failed statement, not only the happy path). Each statement runs and its refusal is
    /// swallowed — the failing statement is the point of the script — and then <paramref name="stateQuery"/> is read,
    /// so the caller can compare the two engines' state with <see cref="Compare"/>.
    /// </summary>
    /// <param name="statements">The script, including the statement that is expected to fail.</param>
    /// <param name="stateQuery">The query that reads the state to compare (a SELECT).</param>
    /// <param name="foreignKeys">Whether SQLite enforces declared foreign keys (<c>PRAGMA foreign_keys = ON</c>).</param>
    /// <returns>The outcome of the state query.</returns>
    internal static Outcome RunSqliteAfterFailure(string[] statements, string stateQuery, bool foreignKeys = false)
    {
        try
        {
            using var connection = OpenSqlite(foreignKeys);
            foreach (string statement in statements)
            {
                try
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = statement;
                    command.ExecuteNonQuery();
                }
                catch (SqliteException)
                {
                    // the script contains the failing statement on purpose
                }
            }

            using var query = connection.CreateCommand();
            query.CommandText = stateQuery;
            using var reader = query.ExecuteReader();
            return ReadRows(reader);
        }
        catch (Exception exception)
        {
            return new Outcome(true, NormalizeSqliteError(exception), [], []);
        }
    }

    /// <summary>
    /// The ADO.NET-provider form of <see cref="RunSqliteAfterFailure"/>: the same script with its failures swallowed,
    /// run through <see cref="SharpCoreDBConnection"/>, then the state query.
    /// </summary>
    /// <param name="statements">The script, including the statement that is expected to fail.</param>
    /// <param name="stateQuery">The query that reads the state to compare (a SELECT).</param>
    /// <param name="profile">The SQL dialect profile.</param>
    /// <param name="singleFile">Whether to run the single-file or the directory layout.</param>
    /// <returns>The outcome of the state query.</returns>
    internal Outcome RunSharpCoreDbViaProviderAfterFailure(
        string[] statements, string stateQuery, SqlDialectKind profile, bool singleFile)
    {
        string path = Path.Combine(_host.Root, $"{Guid.NewGuid():N}_state{(singleFile ? ".scdb" : "dir")}");
        SharpCoreDBConnection? connection = null;
        try
        {
            connection = OpenProvider(path, profile);
            foreach (string statement in statements)
            {
                try
                {
                    RunProviderStatement(connection, statement);
                }
                catch (SharpCoreDBException)
                {
                    // the script contains the failing statement on purpose
                }
            }

            using var command = connection.CreateCommand();
            command.CommandText = stateQuery;
            using var reader = command.ExecuteReader();
            return ReadRows(reader);
        }
        catch (Exception exception)
        {
            return new Outcome(true, exception.GetBaseException().Message.Trim(), [], []);
        }
        finally
        {
            connection?.Dispose();
        }
    }

    private static Outcome ReadRows(System.Data.Common.DbDataReader reader)
    {
        var columns = new List<string>();
        for (int i = 0; i < reader.FieldCount; i++)
        {
            columns.Add(reader.GetName(i));
        }

        var rows = new List<string[]>();
        while (reader.Read())
        {
            var values = new string[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
            {
                values[i] = FormatValue(reader.IsDBNull(i) ? null : reader.GetValue(i));
            }

            rows.Add(values);
        }

        return new Outcome(false, null, columns, rows);
    }

    private static SharpCoreDBConnection OpenProvider(string path, SqlDialectKind profile)
    {
        var connection = new SharpCoreDBConnection($"Path={path};Password=pw;Dialect={profile}");
        connection.Open();
        return connection;
    }

    private static void RunProviderStatement(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        if (IsNonQuery(sql))
        {
            command.ExecuteNonQuery();
            return;
        }

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            // a setup statement that returns rows (PRAGMA, SELECT) is executed, not compared
        }
    }

    internal static string? Compare(Outcome oracle, Outcome actual, bool compareError)
    {
        if (oracle.Failed || actual.Failed)
        {
            if (oracle.Failed != actual.Failed)
            {
                return oracle.Failed
                    ? $"SQLite failed with '{oracle.Error}' but SharpCoreDB returned rows"
                    : $"SQLite returned {oracle.Rows.Count} row(s) but SharpCoreDB failed with '{actual.Error}'";
            }

            return !compareError ||
                   string.Equals(NormalizeError(oracle.Error), NormalizeError(actual.Error), StringComparison.OrdinalIgnoreCase)
                ? null
                : $"error mismatch: SQLite='{oracle.Error}' SharpCoreDB='{actual.Error}'";
        }

        if (oracle.Rows.Count != actual.Rows.Count)
        {
            return $"row count mismatch: SQLite={oracle.Rows.Count} SharpCoreDB={actual.Rows.Count}; " +
                   $"SQLite rows=[{FormatRows(oracle.Rows)}] SharpCoreDB rows=[{FormatRows(actual.Rows)}]";
        }

        for (int rowIndex = 0; rowIndex < oracle.Rows.Count; rowIndex++)
        {
            string[] expected = oracle.Rows[rowIndex];
            string[] observed = actual.Rows[rowIndex];
            if (expected.Length != observed.Length)
            {
                return $"column count mismatch on row {rowIndex}: SQLite={expected.Length} SharpCoreDB={observed.Length}; " +
                       $"SQLite columns=[{string.Join(", ", oracle.Columns)}] " +
                       $"SharpCoreDB columns=[{string.Join(", ", actual.Columns)}]";
            }

            for (int columnIndex = 0; columnIndex < expected.Length; columnIndex++)
            {
                if (!string.Equals(expected[columnIndex], observed[columnIndex], StringComparison.Ordinal))
                {
                    string expectedName = columnIndex < oracle.Columns.Count ? oracle.Columns[columnIndex] : $"#{columnIndex}";
                    string observedName = columnIndex < actual.Columns.Count ? actual.Columns[columnIndex] : $"#{columnIndex}";
                    return $"value mismatch at row {rowIndex}, column {columnIndex} ('{expectedName}' vs '{observedName}'): " +
                           $"SQLite='{expected[columnIndex]}' SharpCoreDB='{observed[columnIndex]}'";
                }
            }
        }

        return null;
    }

    internal static string FormatRows(List<string[]> rows) =>
        string.Join("; ", rows.Select(row => string.Join('|', row)));

    internal static string FormatValue(object? value)
    {
        return value switch
        {
            null or DBNull => "NULL",
            bool boolean => boolean ? "1" : "0",
            byte[] bytes => "0x" + Convert.ToHexString(bytes).ToLowerInvariant(),
            float single => single.ToString("R", CultureInfo.InvariantCulture),
            double number => number.ToString("R", CultureInfo.InvariantCulture),
            decimal number => number.ToString(CultureInfo.InvariantCulture),
            DateTime dateTime => dateTime.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "NULL",
        };
    }

    internal static string NormalizeSqliteError(Exception exception)
    {
        string message = exception.Message;
        Match match = Regex.Match(message, @"SQLite Error \d+: '(?<message>.*)'\.?$", RegexOptions.Singleline);
        return match.Success ? match.Groups["message"].Value : message.Trim();
    }

    internal static string NormalizeError(string? message) =>
        (message ?? string.Empty).Trim().TrimEnd('.').Trim();

    internal static bool IsNonQuery(string sql)
    {
        string trimmed = sql.TrimStart();
        if (trimmed.Contains("RETURNING", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Issue #985: the transaction statements return no rows either — read through a data reader the provider
        // refuses them ("Unsupported SQL statement: BEGIN" / "Query not supported in single-file mode: BEGIN"), while
        // ExecuteNonQuery runs them on both layouts (the review's E.10/E.11 cases carry BEGIN/COMMIT/ROLLBACK in their
        // setup).
        return trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("REPLACE", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("CREATE", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("DROP", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("ALTER", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("VACUUM", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("COMMIT", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("ROLLBACK", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("SAVEPOINT", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("RELEASE", StringComparison.OrdinalIgnoreCase);
    }

    internal static string Sanitize(string name)
    {
        char[] chars = name.Select(static c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
        return new string(chars);
    }

    private static SqliteConnection OpenSqlite(bool foreignKeys)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        if (foreignKeys)
        {
            using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA foreign_keys = ON";
            pragma.ExecuteNonQuery();
        }

        return connection;
    }
}
