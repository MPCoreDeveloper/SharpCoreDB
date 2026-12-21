// <copyright file="DialectProbeTestRunner.cs" company="MPCoreDeveloper">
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

/// <summary>Shared runner for the checked-in dialect probe JSON files (PostgreSQL and T-SQL).</summary>
internal static class DialectProbeTestRunner
{
    internal static string FindProbeFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"{relativePath} was not found above the test output directory.");
    }

    internal static string Normalize(object? value) => value is null or DBNull
        ? "NULL"
        : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL";

    internal static List<string> RunWithFreshFactory(string relativeProbePath, SqlDialectKind dialect)
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<DatabaseFactory>();
        string root = Path.Combine(Path.GetTempPath(), $"SCDB_Probe_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            return Run(factory, root, relativeProbePath, dialect);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    internal static List<string> Run(
        DatabaseFactory factory,
        string root,
        string relativeProbePath,
        SqlDialectKind dialect)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(FindProbeFile(relativeProbePath)));
        var failures = new List<string>();
        foreach (var testCase in document.RootElement.EnumerateArray())
        {
            RunCase(factory, root, dialect, testCase, failures);
        }

        return failures;
    }

    private static void RunCase(
        DatabaseFactory factory,
        string root,
        SqlDialectKind dialect,
        JsonElement testCase,
        List<string> failures)
    {
        string name = testCase.GetProperty("name").GetString() ?? string.Empty;
        string query = testCase.GetProperty("query").GetString() ?? string.Empty;
        string[] expected = [.. testCase.GetProperty("expected").EnumerateArray()
            .Select(static item => item.GetString() ?? string.Empty)];

        string path = Path.Combine(root, name + ".scdb");
        var db = factory.Create(path, "pw", config: new DatabaseConfig { SqlDialect = dialect });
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
}
