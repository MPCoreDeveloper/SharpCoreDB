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
