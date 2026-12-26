// <copyright file="DialectProbeTestRunner.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using SharpCoreDB.Interfaces;

/// <summary>
/// Shared runner for the checked-in dialect probe JSON files (PostgreSQL and T-SQL). Issue #935 brings it to the SQLite
/// oracle's capability set: every case runs on directory <b>and</b> single-file storage, a case may expect an
/// <c>error</c> substring instead of rows, <c>reopen</c> closes and reopens between setup and query, and
/// <c>profiles</c> / <c>layouts</c> / <c>compareError</c> narrow or widen a case. A probe path may be one file or a
/// folder (every <c>*.json</c> in it, in name order).
/// </summary>
internal static class DialectProbeTestRunner
{
    private static readonly string[] DefaultLayouts = ["directory", "single-file"];

    internal static string FindProbePath(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate) || Directory.Exists(candidate))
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
        using var host = new DialectProfileTestHost("SCDB_Probe", "probe");
        return Run(host.Factory, host.Root, relativeProbePath, dialect);
    }

    internal static List<string> Run(
        DatabaseFactory factory,
        string root,
        string relativeProbePath,
        SqlDialectKind dialect)
    {
        string resolved = FindProbePath(relativeProbePath);
        IEnumerable<string> files = Directory.Exists(resolved)
            ? Directory.EnumerateFiles(resolved, "*.json").OrderBy(static path => path, StringComparer.Ordinal)
            : [resolved];
        var failures = new List<string>();
        foreach (string file in files)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            string fileName = Path.GetFileNameWithoutExtension(file);
            foreach (var testCase in document.RootElement.EnumerateArray())
            {
                RunCase(factory, root, dialect, fileName, testCase, failures);
            }
        }

        return failures;
    }

    private static void RunCase(
        DatabaseFactory factory,
        string root,
        SqlDialectKind dialect,
        string fileName,
        JsonElement testCase,
        List<string> failures)
    {
        string name = testCase.GetProperty("name").GetString() ?? string.Empty;
        string query = testCase.GetProperty("query").GetString() ?? string.Empty;
        string[] expected = ReadStringArray(testCase, "expected");
        string? error = ReadOptionalString(testCase, "error");
        bool reopen = testCase.TryGetProperty("reopen", out var reopenElement) && reopenElement.GetBoolean();
        bool compareError = !testCase.TryGetProperty("compareError", out var compareElement) || compareElement.GetBoolean();
        string[] profiles = ReadStringArray(testCase, "profiles");
        string[] layouts = testCase.TryGetProperty("layouts", out _) ? ReadStringArray(testCase, "layouts") : DefaultLayouts;
        string caseId = $"{fileName}/{name}";

        if (error is not null && expected.Length > 0)
        {
            failures.Add($"{caseId}: a case declares either 'expected' rows or an 'error', never both");
            return;
        }

        IEnumerable<SqlDialectKind> resolvedProfiles = profiles.Length == 0
            ? [dialect]
            : profiles.Select(profileName =>
                Enum.TryParse<SqlDialectKind>(profileName, ignoreCase: true, out var profile)
                    ? profile
                    : throw new InvalidOperationException($"{caseId}: unknown profile '{profileName}'"));

        foreach (var profile in resolvedProfiles)
        {
            foreach (string layout in layouts)
            {
                RunCaseForLayout(
                    factory, root, profile, layout, caseId, query, expected, error, compareError, reopen, testCase,
                    failures);
            }
        }
    }

    private static void RunCaseForLayout(
        DatabaseFactory factory,
        string root,
        SqlDialectKind profile,
        string layout,
        string caseId,
        string query,
        string[] expected,
        string? error,
        bool compareError,
        bool reopen,
        JsonElement testCase,
        List<string> failures)
    {
        bool singleFile = layout.Equals("single-file", StringComparison.OrdinalIgnoreCase);
        string path = Path.Combine(root, Sanitize(caseId) + (singleFile ? "_sf.scdb" : "_dir"));
        var config = new DatabaseConfig { SqlDialect = profile };
        string label = $"{caseId} [{profile}, {layout}]";
        var db = factory.Create(path, "pw", config: config);
        try
        {
            foreach (var setup in testCase.GetProperty("setup").EnumerateArray())
            {
                db.ExecuteSQL(setup.GetString() ?? string.Empty);
            }

            if (reopen)
            {
                db.Flush();
                (db as IDisposable)?.Dispose();
                db = factory.Create(path, "pw", config: config);
            }

            if (error is not null)
            {
                RunErrorCase(db, label, query, error, compareError, failures);
                return;
            }

            var actual = db.ExecuteQuery(query)
                .Select(static row => string.Join("|", row.Values.Select(Normalize)))
                .ToArray();
            if (!actual.SequenceEqual(expected))
            {
                failures.Add($"{label}: expected [{string.Join(", ", expected)}], actual [{string.Join(", ", actual)}]");
            }
        }
        catch (Exception ex)
        {
            failures.Add($"{label}: threw {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static void RunErrorCase(
        IDatabase db,
        string label,
        string query,
        string error,
        bool compareError,
        List<string> failures)
    {
        try
        {
            // A preamble or DML statement is run as a statement: the single-file ExecuteQuery path refuses anything
            // that is not a SELECT ("Query not supported in single-file mode"), which would hide the profile's own
            // message for `SET IDENTITY_INSERT` or `USE` (issue #942 probes).
            if (IsQueryStatement(query))
            {
                db.ExecuteQuery(query);
            }
            else
            {
                db.ExecuteSQL(query);
            }

            failures.Add($"{label}: expected an error containing '{error}', but the query succeeded");
        }
        catch (Exception ex) when (compareError && !ex.Message.Contains(error, StringComparison.Ordinal))
        {
            failures.Add($"{label}: expected an error containing '{error}', but got '{ex.Message}'");
        }
        catch (Exception)
        {
            // The statement failed with the expected message (or, with compareError: false, with any message).
        }
    }

    /// <summary>Whether the statement is a query (answered by ExecuteQuery on both layouts).</summary>
    private static bool IsQueryStatement(string sql)
    {
        string trimmed = sql.TrimStart();
        foreach (string verb in new[] { "SELECT", "WITH", "VALUES", "EXPLAIN", "PRAGMA" })
        {
            if (trimmed.StartsWith(verb, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string Sanitize(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (char c in value)
        {
            builder.Append(char.IsLetterOrDigit(c) ? c : '_');
        }

        return builder.ToString();
    }

    private static string[] ReadStringArray(JsonElement testCase, string property) =>
        testCase.TryGetProperty(property, out var element)
            ? [.. element.EnumerateArray().Select(static item => item.GetString() ?? string.Empty)]
            : [];

    private static string? ReadOptionalString(JsonElement testCase, string property) =>
        testCase.TryGetProperty(property, out var element) ? element.GetString() : null;
}
