// <copyright file="PostgresDifferentialProbeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

/// <summary>
/// Runs the checked-in PostgreSQL differential probe cases (tests/Probes/Postgres/probes.json) against SharpCoreDB's
/// PostgreSQL profile. The expected rows were normalised from a real PostgreSQL instance; scripts/run-postgres-probe.ps1
/// re-runs the same cases against a Docker PostgreSQL container.
/// </summary>
public sealed class PostgresDifferentialProbeTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_PGProbe_{Guid.NewGuid():N}");

    public PostgresDifferentialProbeTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
        _provider.Dispose();
    }

    private static string Normalize(object? value)
    {
        if (value is null or DBNull)
        {
            return "NULL";
        }

        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL";
    }

    private static string FindProbeFile()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, "tests", "Probes", "Postgres", "probes.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("tests/Probes/Postgres/probes.json was not found above the test output directory.");
    }

    [Fact]
    public void PostgresDifferentialProbes_MatchCheckedInPostgresExpectedRows()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(FindProbeFile()));
        var failures = new List<string>();
        foreach (var testCase in document.RootElement.EnumerateArray())
        {
            string name = testCase.GetProperty("name").GetString() ?? string.Empty;
            string query = testCase.GetProperty("query").GetString() ?? string.Empty;
            string[] expected = [.. testCase.GetProperty("expected").EnumerateArray().Select(static item => item.GetString() ?? string.Empty)];

            string path = Path.Combine(_root, name + ".scdb");
            var db = _factory.Create(path, "pw", config: new DatabaseConfig { SqlDialect = SqlDialectKind.Postgres });
            try
            {
                foreach (var setup in testCase.GetProperty("setup").EnumerateArray())
                {
                    db.ExecuteSQL(setup.GetString() ?? string.Empty);
                }

                var actual = db.ExecuteQuery(query)
                    .Select(static row => string.Join("|", row.Values.Select(Normalize)))
                    .ToArray();
                if (!actual.SequenceEqual(expected))
                {
                    failures.Add($"{name}: expected [{string.Join(", ", expected)}], actual [{string.Join(", ", actual)}]");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{name}: threw {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                (db as IDisposable)?.Dispose();
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
