// <copyright file="ConformanceProfileTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

/// <summary>
/// Phase 6 gate: <c>CONFORMANCE.md</c> is the declared ANSI SQL profile (issue #789). This test fails the build when
/// the profile loses a required section, a row loses its status, a Supported/Partial row has no pinned test, or a
/// pinned test class no longer exists in the suite — so a behaviour cannot quietly drop out of the profile.
/// </summary>
public sealed class ConformanceProfileTests
{
    private static readonly string[] RequiredSections =
        ["## Core feature areas", "## Declared optional packages", "## Open Core gaps"];

    private static readonly string[] AllowedStatuses = ["Supported", "Partial", "Not supported"];

    // Rows of the EF Core provider (for example the temporal period mappings of issue #802) are pinned to the
    // provider test project: the class must exist in its source file, and CI runs that test project alongside
    // this one.
    private static readonly Dictionary<string, string> ProviderTestClasses = new(StringComparer.Ordinal)
    {
        ["TemporalPeriodMappingTests"] = Path.Combine(
            "tests", "SharpCoreDB.EntityFrameworkCore.Tests", "Temporal", "TemporalPeriodMappingTests.cs"),
        ["TemporalPeriodClrPropertyTests"] = Path.Combine(
            "tests", "SharpCoreDB.EntityFrameworkCore.Tests", "Temporal", "TemporalPeriodClrPropertyTests.cs"),
    };

    [Fact]
    public void Profile_KeepsItsSectionsAndRowsGated()
    {
        var text = File.ReadAllText(FindProfile());
        foreach (var section in RequiredSections)
        {
            Assert.Contains(section, text, StringComparison.Ordinal);
        }

        var knownTestClasses = typeof(ConformanceProfileTests).Assembly.GetTypes()
            .Select(static type => type.Name)
            .ToHashSet(StringComparer.Ordinal);
        var rows = ParseRows(text);
        int coreRows = rows.Count(static row => row.Section == "## Core feature areas");
        int optionalRows = rows.Count(static row => row.Section == "## Declared optional packages");
        Assert.True(coreRows >= 15, $"CONFORMANCE.md declares {coreRows} Core rows; expected at least 15.");
        Assert.True(optionalRows >= 6, $"CONFORMANCE.md declares {optionalRows} optional-package rows; expected at least 6.");

        foreach (var row in rows)
        {
            Assert.Contains(row.Status, AllowedStatuses);
            if (row.Status == "Not supported")
            {
                Assert.Empty(row.Pinned);
                continue;
            }

            Assert.NotEmpty(row.Pinned);
            var repositoryRoot = Path.GetDirectoryName(FindProfile());
            foreach (var testClass in row.Pinned)
            {
                if (knownTestClasses.Contains(testClass))
                {
                    continue;
                }

                Assert.True(
                    PinsProviderTestClass(repositoryRoot, testClass),
                    $"CONFORMANCE.md pins '{testClass}' for '{row.Id}', but no test class has that name in " +
                    "SharpCoreDB.Tests or in the EF Core provider test sources.");
            }
        }
    }

    private static List<(string Section, string Id, string Status, string[] Pinned)> ParseRows(string text)
    {
        var rows = new List<(string, string, string, string[])>();
        string? section = null;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                section = line;
                continue;
            }

            if (section is null || !line.StartsWith('|'))
            {
                continue;
            }

            var cells = SplitCells(line);
            if (cells.Count < 4)
            {
                continue;
            }

            var id = cells[0].Trim();
            if (id.Length == 0 || id is "Area" or "Package" || id.All(static c => c is '-' or ':' or ' '))
            {
                continue;
            }

            rows.Add((section, id, cells[2].Trim(), ParsePinned(cells[3])));
        }

        return rows;
    }

    private static string[] ParsePinned(string cell) =>
        [.. cell.Split(',')
            .Select(static token => token.Trim().Trim('`'))
            .Where(static token => token.Length > 0 && token is not ("—" or "-" or "none"))];

    private static List<string> SplitCells(string line)
    {
        var cells = new List<string>();
        var current = new StringBuilder();
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && i + 1 < line.Length && line[i + 1] == '|')
            {
                current.Append('|');
                i++;
                continue;
            }

            if (c == '|')
            {
                cells.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(c);
        }

        cells.Add(current.ToString());

        // The leading and trailing pipes delimit an empty first and last cell.
        if (cells.Count > 0 && cells[0].Trim().Length == 0)
        {
            cells.RemoveAt(0);
        }

        if (cells.Count > 0 && cells[^1].Trim().Length == 0)
        {
            cells.RemoveAt(cells.Count - 1);
        }

        return cells;
    }

    private static bool PinsProviderTestClass(string? repositoryRoot, string testClass)
    {
        if (repositoryRoot is null || !ProviderTestClasses.TryGetValue(testClass, out var relativePath))
        {
            return false;
        }

        var sourcePath = Path.Combine(repositoryRoot, relativePath);
        return File.Exists(sourcePath) &&
               File.ReadAllText(sourcePath).Contains($"class {testClass}", StringComparison.Ordinal);
    }

    private static string FindProfile()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "CONFORMANCE.md");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("CONFORMANCE.md was not found in any directory above the test runner.");
    }
}
