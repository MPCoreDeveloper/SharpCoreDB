// <copyright file="SqliteSyntaxOracleTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Data.Sqlite;
using SQLitePCL;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

/// <summary>
/// Runs the SQLite syntax corpus (tests/Probes/Sqlite/*.json) against live SQLite and SharpCoreDB on both
/// storage layouts. Expected results are produced by SQLite itself, so new SQLite syntax can be checked
/// proactively without hand-maintaining expected rows or error messages.
/// </summary>
public sealed class SqliteSyntaxOracleTests : IDisposable
{
    private readonly DialectProfileTestHost _host = new("SCDB_SqliteOracle", "sqloracle");

    static SqliteSyntaxOracleTests() => Batteries_V2.Init();

    public void Dispose() => _host.Dispose();

    private sealed record OracleCase(
        string Name,
        string[] Setup,
        string Query,
        bool ForeignKeys = false,
        string[]? Profiles = null,
        bool Reopen = false,
        bool CompareError = true);

    private sealed record Outcome(
        bool Failed,
        string? Error,
        List<string> Columns,
        List<string[]> Rows);

    [Fact]
    public void Oracle_UsesModernSqlite()
    {
        using var connection = OpenSqlite(foreignKeys: false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version()";
        string version = Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
        Assert.True(Version.TryParse(version, out var parsed) && parsed >= new Version(3, 53),
            $"SQLite oracle must be at least 3.53, found {version}.");
    }

    [Fact]
    public void SqliteSyntaxCorpus_MatchesLiveSqliteOnBothStorages()
    {
        var failures = new List<string>();
        string? filter = Environment.GetEnvironmentVariable("SQLITE_ORACLE_FILTER");
        foreach (OracleCase testCase in LoadCases())
        {
            if (!string.IsNullOrEmpty(filter) &&
                !testCase.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] profiles = testCase.Profiles is { Length: > 0 } ? testCase.Profiles : ["Native"];
            Outcome oracle = RunSqlite(testCase);
            foreach (string profileName in profiles)
            {
                if (!Enum.TryParse<SqlDialectKind>(profileName, ignoreCase: true, out var profile))
                {
                    failures.Add($"{testCase.Name}: unknown profile '{profileName}'");
                    continue;
                }

                foreach (bool singleFile in new[] { false, true })
                {
                    Outcome actual = RunSharpCoreDb(testCase, profile, singleFile);
                    string? difference = Compare(oracle, actual, testCase.CompareError);
                    if (difference is not null)
                    {
                        failures.Add(
                            $"{testCase.Name} [{profileName}, {(singleFile ? "single-file" : "directory")}]: {difference}");
                    }
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static IEnumerable<OracleCase> LoadCases()
    {
        string directory = Path.Combine(FindRepoRoot(), "tests", "Probes", "Sqlite");
        if (!Directory.Exists(directory))
        {
            yield break;
        }

        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        foreach (string file in Directory.EnumerateFiles(directory, "*.json").OrderBy(static path => path, StringComparer.Ordinal))
        {
            string json = File.ReadAllText(file);
            List<OracleCase>? cases = JsonSerializer.Deserialize<List<OracleCase>>(json, options);
            foreach (OracleCase testCase in cases ?? [])
            {
                yield return testCase;
            }
        }
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "SharpCoreDB.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return Directory.GetCurrentDirectory();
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

    private static Outcome RunSqlite(OracleCase testCase)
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

    private Outcome RunSharpCoreDb(OracleCase testCase, SqlDialectKind profile, bool singleFile)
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

    private static string? Compare(Outcome oracle, Outcome actual, bool compareError)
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

    private static string FormatRows(List<string[]> rows) =>
        string.Join("; ", rows.Select(row => string.Join('|', row)));

    private static string FormatValue(object? value)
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

    private static string NormalizeSqliteError(Exception exception)
    {
        string message = exception.Message;
        Match match = Regex.Match(message, @"SQLite Error \d+: '(?<message>.*)'\.?$", RegexOptions.Singleline);
        return match.Success ? match.Groups["message"].Value : message.Trim();
    }

    private static string NormalizeError(string? message) =>
        (message ?? string.Empty).Trim().TrimEnd('.').Trim();

    private static bool IsNonQuery(string sql)
    {
        string trimmed = sql.TrimStart();
        if (trimmed.Contains("RETURNING", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("REPLACE", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("CREATE", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("DROP", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("ALTER", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("VACUUM", StringComparison.OrdinalIgnoreCase);
    }

    private static string Sanitize(string name)
    {
        char[] chars = name.Select(static c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
        return new string(chars);
    }
}
