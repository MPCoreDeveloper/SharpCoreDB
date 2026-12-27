// <copyright file="SqliteSyntaxOracleTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Data.Sqlite;
using SQLitePCL;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Runs the SQLite syntax corpus (tests/Probes/Sqlite/*.json) against live SQLite and SharpCoreDB on both
/// storage layouts. Expected results are produced by SQLite itself, so new SQLite syntax can be checked
/// proactively without hand-maintaining expected rows or error messages. The run machinery lives in
/// <see cref="SqliteOracleHarness"/> and is shared with the seeded generator of
/// <see cref="SqliteGeneratedOracleTests"/>.
/// </summary>
public sealed class SqliteSyntaxOracleTests : IDisposable
{
    private readonly SqliteOracleHarness _harness = new("SCDB_SqliteOracle", "sqloracle");

    static SqliteSyntaxOracleTests() => Batteries_V2.Init();

    public void Dispose() => _harness.Dispose();

    [Fact]
    public void Oracle_UsesModernSqlite()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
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
        string corpusDirectory = Path.Combine(FindRepoRoot(), "tests", "Probes", "Sqlite");
        foreach (SqliteOracleHarness.OracleCase testCase in SqliteOracleHarness.LoadCases(corpusDirectory))
        {
            if (!string.IsNullOrEmpty(filter) &&
                !testCase.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] profiles = testCase.Profiles is { Length: > 0 } ? testCase.Profiles : ["Native"];
            SqliteOracleHarness.Outcome oracle = SqliteOracleHarness.RunSqlite(testCase);
            foreach (string profileName in profiles)
            {
                if (!Enum.TryParse<SqlDialectKind>(profileName, ignoreCase: true, out var profile))
                {
                    failures.Add($"{testCase.Name}: unknown profile '{profileName}'");
                    continue;
                }

                foreach (bool singleFile in new[] { false, true })
                {
                    SqliteOracleHarness.Outcome actual = _harness.RunSharpCoreDb(testCase, profile, singleFile);
                    string? difference = SqliteOracleHarness.Compare(oracle, actual, testCase.CompareError);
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

    /// <summary>
    /// The same corpus through the ADO.NET provider (issue #985, outside review §7 recommendation 5): each case has to
    /// give the same answer through <see cref="SharpCoreDB.Data.Provider.SharpCoreDBConnection"/> as through the
    /// engine's <c>IDatabase</c> surface, on both layouts, for the same profile — a statement that disagrees on one
    /// path and not the other is a defect of the path, and only a shared corpus sees it.
    /// </summary>
    [Fact]
    public void SqliteSyntaxCorpus_MatchesLiveSqliteThroughTheAdoNetProvider()
    {
        var failures = new List<string>();
        string? filter = Environment.GetEnvironmentVariable("SQLITE_ORACLE_FILTER");
        // The provider pass runs the outside review's shared file of 72 cases (issue #985): one corpus file through the
        // ADO.NET path keeps the gate inside its budget; widening it to every file is this one line.
        string corpusDirectory = Path.Combine(FindRepoRoot(), "tests", "Probes", "Sqlite");
        string providerCorpus = Path.Combine(corpusDirectory, "08-outside-review-2026-12.json");
        foreach (SqliteOracleHarness.OracleCase testCase in SqliteOracleHarness.LoadCasesFromFile(providerCorpus))
        {
            if (!string.IsNullOrEmpty(filter) &&
                !testCase.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] profiles = testCase.Profiles is { Length: > 0 } ? testCase.Profiles : ["Native"];
            SqliteOracleHarness.Outcome oracle = SqliteOracleHarness.RunSqlite(testCase);
            foreach (string profileName in profiles)
            {
                if (!Enum.TryParse<SqlDialectKind>(profileName, ignoreCase: true, out var profile))
                {
                    failures.Add($"{testCase.Name}: unknown profile '{profileName}'");
                    continue;
                }

                foreach (bool singleFile in new[] { false, true })
                {
                    SqliteOracleHarness.Outcome actual =
                        _harness.RunSharpCoreDbViaProvider(testCase, profile, singleFile);
                    string? difference = SqliteOracleHarness.Compare(oracle, actual, testCase.CompareError);
                    if (difference is not null)
                    {
                        failures.Add(
                            $"{testCase.Name} [provider, {profileName}, {(singleFile ? "single-file" : "directory")}]: {difference}");
                    }
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// A statement that fails must leave the same state on both engines (issue #985, outside review §7
    /// recommendation 5: compare the state after a failed statement, not only the happy path). Each case runs its setup
    /// and the failing statement — the refusal is swallowed on both engines, the state query is what is compared —
    /// through the ADO.NET provider on both layouts, against live SQLite.
    /// </summary>
    [Fact]
    public void FailedStatement_LeavesTheSameStateOnBothEngines()
    {
        (string Name, string[] Setup, string Failing, string State, bool ForeignKeys)[] cases =
        [
            ("insert_duplicate_primary_key",
                ["CREATE TABLE t(id INTEGER PRIMARY KEY, n INTEGER)", "INSERT INTO t VALUES (1, 10)"],
                "INSERT INTO t VALUES (1, 20)",
                "SELECT id, n FROM t ORDER BY id", false),
            ("insert_not_null_violation",
                ["CREATE TABLE t(id INTEGER PRIMARY KEY, n INTEGER NOT NULL)", "INSERT INTO t VALUES (1, 10)"],
                "INSERT INTO t VALUES (2, NULL)",
                "SELECT id, n FROM t ORDER BY id", false),
            ("insert_check_violation",
                ["CREATE TABLE t(id INTEGER PRIMARY KEY, n INTEGER CHECK (n > 0))", "INSERT INTO t VALUES (1, 10)"],
                "INSERT INTO t VALUES (2, -5)",
                "SELECT id, n FROM t ORDER BY id", false),
            ("insert_unique_violation",
                ["CREATE TABLE t(id INTEGER PRIMARY KEY, a TEXT UNIQUE)", "INSERT INTO t VALUES (1, 'x')"],
                "INSERT INTO t VALUES (2, 'x')",
                "SELECT id, a FROM t ORDER BY id", false),
            ("update_unique_violation",
                [
                    "CREATE TABLE t(id INTEGER PRIMARY KEY, a TEXT UNIQUE)",
                    "INSERT INTO t VALUES (1, 'x')",
                    "INSERT INTO t VALUES (2, 'y')",
                ],
                "UPDATE t SET a = 'x' WHERE id = 2",
                "SELECT id, a FROM t ORDER BY id", false),
            ("multi_row_insert_with_a_bad_row",
                ["CREATE TABLE t(id INTEGER PRIMARY KEY, n INTEGER)", "INSERT INTO t VALUES (1, 10)"],
                "INSERT INTO t VALUES (2, 20), (1, 30)",
                "SELECT id, n FROM t ORDER BY id", false),
            ("delete_foreign_key_violation",
                [
                    "CREATE TABLE p(id INTEGER PRIMARY KEY)",
                    "CREATE TABLE c(id INTEGER PRIMARY KEY, p_id INTEGER REFERENCES p(id))",
                    "INSERT INTO p VALUES (1)",
                    "INSERT INTO c VALUES (1, 1)",
                ],
                "DELETE FROM p WHERE id = 1",
                "SELECT id, p_id FROM c ORDER BY id", true),
        ];

        var failures = new List<string>();
        foreach (var (name, setup, failing, state, foreignKeys) in cases)
        {
            string[] script = [.. setup, failing];
            SqliteOracleHarness.Outcome oracle = SqliteOracleHarness.RunSqliteAfterFailure(script, state, foreignKeys);
            foreach (bool singleFile in new[] { false, true })
            {
                SqliteOracleHarness.Outcome actual = _harness.RunSharpCoreDbViaProviderAfterFailure(
                    script, state, SqlDialectKind.Native, singleFile);
                string? difference = SqliteOracleHarness.Compare(oracle, actual, compareError: false);
                if (difference is not null)
                {
                    failures.Add($"{name} [{(singleFile ? "single-file" : "directory")}]: {difference}");
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// A corpus case that leaves <c>setup</c> out loads with the empty list, and one without a <c>query</c> is refused
    /// (issue #953). An absent <c>setup</c> used to deserialize to <c>null</c>: the setup loop threw on both engines,
    /// and the two identical messages compared equal — a case that never ran counted as a pass.
    /// </summary>
    [Fact]
    public void CorpusCaseWithoutSetup_LoadsWithAnEmptyList_AndOneWithoutQueryIsRefused()
    {
        string file = Path.Combine(Path.GetTempPath(), $"scdb_oracle_shape_{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(file, "[{\"name\":\"no_setup\",\"query\":\"SELECT 1\"}]");
            SqliteOracleHarness.OracleCase loaded = Assert.Single(SqliteOracleHarness.LoadCasesFromFile(file));
            Assert.Empty(loaded.Setup);

            File.WriteAllText(file, "[{\"name\":\"no_query\",\"setup\":[]}]");
            InvalidOperationException refused = Assert.Throws<InvalidOperationException>(
                () => SqliteOracleHarness.LoadCasesFromFile(file));
            Assert.Contains("no_query", refused.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(file);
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
}
