// <copyright file="PromiseLedgerTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Promises;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

/// <summary>
/// Gate for <c>docs/quality/PROMISE_LEDGER.md</c>: every public promise the product makes in README,
/// FEATURE_MATRIX, CHANGELOG or CONFORMANCE is a row with an exact quote and the test class that would fail if
/// the promise stopped being true. The gate fails when a quote no longer appears in its source (doc drift), when
/// a proof test class disappears from the suite, or when a README core-capability bullet has no row at all.
/// </summary>
public sealed class PromiseLedgerTests
{
    private static readonly string[] AllowedStatuses = ["Proven", "Partial", "Unproven"];

    private const int MinimumQuoteLength = 20;

    private const int MinimumRows = 20;

    private static readonly Regex ClassDeclaration = new(@"\bclass\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Compiled);

    /// <summary>Declared test methods, for the `Class.Method` proof form of issue #986.</summary>
    private static readonly Regex MethodDeclaration = new(
        @"\b(?:void|Task)\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(", RegexOptions.Compiled);

    [Fact]
    public void Ledger_EveryRowIsWellFormedAndBackedByALiveQuoteAndProof()
    {
        // Arrange
        var repositoryRoot = FindRepositoryRoot();
        var ledgerPath = Path.Combine(repositoryRoot, "docs", "quality", "PROMISE_LEDGER.md");
        var rows = ParseRows(File.ReadAllText(ledgerPath));
        var declaredTestClasses = IndexTestClassNames(Path.Combine(repositoryRoot, "tests"));
        var declaredTestMethods = IndexTestMethodNames(Path.Combine(repositoryRoot, "tests"));
        var assemblyTypes = typeof(PromiseLedgerTests).Assembly.GetTypes()
            .Select(static type => type.Name)
            .ToHashSet(StringComparer.Ordinal);
        var failures = new List<string>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        // Act
        Assert.True(rows.Count >= MinimumRows, $"PROMISE_LEDGER.md declares {rows.Count} rows; expected at least {MinimumRows}.");
        foreach (var row in rows)
        {
            if (!seenIds.Add(row.Id))
            {
                failures.Add($"duplicate id '{row.Id}'");
            }

            if (!AllowedStatuses.Contains(row.Status, StringComparer.Ordinal))
            {
                failures.Add($"{row.Id}: status '{row.Status}' is not one of {string.Join("/", AllowedStatuses)}");
            }

            if (Normalize(row.Quote).Length < MinimumQuoteLength)
            {
                failures.Add($"{row.Id}: quote is shorter than {MinimumQuoteLength} characters — a quote must pin a sentence");
            }

            var sourcePath = Path.Combine(repositoryRoot, row.Source.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(sourcePath))
            {
                failures.Add($"{row.Id}: source '{row.Source}' does not exist");
                continue;
            }

            if (!Normalize(File.ReadAllText(sourcePath)).Contains(Normalize(row.Quote), StringComparison.Ordinal))
            {
                failures.Add($"{row.Id}: quote no longer appears in {row.Source}: '{row.Quote}'");
            }

            if (row.Status == "Unproven")
            {
                if (row.Proof.Length > 0)
                {
                    failures.Add($"{row.Id}: Unproven rows must not name a proof ({string.Join(", ", row.Proof)})");
                }

                continue;
            }

            if (row.Proof.Length == 0)
            {
                failures.Add($"{row.Id}: {row.Status} row names no proof test class");
                continue;
            }

            foreach (var proof in row.Proof)
            {
                // Issue #986: a proof names the test method and the case it would fail on — `Class.Method`. The class
                // part is checked as before; the method part has to be declared under tests/ too.
                int separator = proof.IndexOf('.', StringComparison.Ordinal);
                string testClass = separator < 0 ? proof : proof[..separator];
                if (!assemblyTypes.Contains(testClass) && !declaredTestClasses.Contains(testClass))
                {
                    failures.Add($"{row.Id}: proof test class '{testClass}' is not in SharpCoreDB.Tests and not declared under tests/");
                    continue;
                }

                if (separator >= 0)
                {
                    string testMethod = proof[(separator + 1)..];
                    if (!declaredTestMethods.Contains(testMethod))
                    {
                        failures.Add($"{row.Id}: proof test method '{testMethod}' of '{testClass}' is not declared under tests/");
                    }
                }
            }
        }

        // Assert
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void Ledger_EveryReadmeCoreCapabilityBulletIsClaimed()
    {
        // Arrange
        var repositoryRoot = FindRepositoryRoot();
        var bullets = ReadCoreCapabilityBullets(File.ReadAllText(Path.Combine(repositoryRoot, "README.md")));
        var rows = ParseRows(File.ReadAllText(Path.Combine(repositoryRoot, "docs", "quality", "PROMISE_LEDGER.md")));
        var readmeQuotes = rows
            .Where(static row => row.Source == "README.md")
            .Select(static row => Normalize(row.Quote))
            .ToList();

        // Act
        Assert.True(bullets.Count >= 6, $"README.md declares {bullets.Count} core-capability bullets; expected at least 6.");
        var uncovered = bullets
            .Where(bullet => !readmeQuotes.Any(quote => Normalize(bullet).Contains(quote, StringComparison.Ordinal)))
            .ToList();

        // Assert
        Assert.True(
            uncovered.Count == 0,
            "README.md core capabilities without a promise-ledger row:" + Environment.NewLine +
            string.Join(Environment.NewLine, uncovered.Select(static bullet => "  - " + bullet)));
    }

    private static List<string> ReadCoreCapabilityBullets(string readme)
    {
        var bullets = new List<string>();
        var inSection = false;
        foreach (var rawLine in readme.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                if (inSection)
                {
                    break;
                }

                inSection = string.Equals(line, "## Core capabilities", StringComparison.Ordinal);
                continue;
            }

            if (inSection && line.StartsWith("- ", StringComparison.Ordinal))
            {
                bullets.Add(line[2..].Trim());
            }
        }

        return bullets;
    }

    private static HashSet<string> IndexTestClassNames(string testsRoot)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(testsRoot))
        {
            return names;
        }

        foreach (var file in Directory.EnumerateFiles(testsRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (Match match in ClassDeclaration.Matches(File.ReadAllText(file)))
            {
                names.Add(match.Groups[1].Value);
            }
        }

        return names;
    }

    private static HashSet<string> IndexTestMethodNames(string testsRoot)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(testsRoot))
        {
            return names;
        }

        foreach (var file in Directory.EnumerateFiles(testsRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (Match match in MethodDeclaration.Matches(File.ReadAllText(file)))
            {
                names.Add(match.Groups[1].Value);
            }
        }

        return names;
    }

    private static List<LedgerRow> ParseRows(string text)
    {
        var rows = new List<LedgerRow>();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('|'))
            {
                continue;
            }

            var cells = SplitCells(line);
            if (cells.Count < 8)
            {
                continue;
            }

            var id = cells[0].Trim();
            if (!id.StartsWith("P-", StringComparison.Ordinal))
            {
                continue;
            }

            rows.Add(new LedgerRow(
                id,
                cells[1].Trim(),
                cells[2].Trim().Trim('`'),
                Unescape(cells[3].Trim()),
                ParseProof(cells[6]),
                cells[7].Trim()));
        }

        return rows;
    }

    private static string[] ParseProof(string cell) =>
        [.. cell.Split(',')
            .Select(static token => token.Trim().Trim('`'))
            .Where(static token => token.Length > 0 && token is not ("—" or "-" or "none"))];

    private static string Unescape(string value) => value.Replace("\\|", "|", StringComparison.Ordinal);

    private static string Normalize(string value)
    {
        var builder = new StringBuilder(value.Length);
        var previousWhitespace = false;
        var lineStart = true;
        foreach (var character in value)
        {
            if (character == '\n' || character == '\r')
            {
                lineStart = true;
                if (!previousWhitespace && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                previousWhitespace = true;
                continue;
            }

            if (lineStart)
            {
                if (char.IsWhiteSpace(character))
                {
                    continue;
                }

                // A markdown blockquote marker at the start of a wrapped line is layout, not text: quotes in
                // FEATURE_MATRIX.md cross wrapped blockquote lines and must still match the source.
                if (character == '>')
                {
                    continue;
                }

                lineStart = false;
            }

            if (char.IsWhiteSpace(character))
            {
                if (!previousWhitespace && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                previousWhitespace = true;
                continue;
            }

            builder.Append(character);
            previousWhitespace = false;
        }

        return builder.ToString().Trim();
    }

    private static List<string> SplitCells(string line)
    {
        var cells = new List<string>();
        var current = new StringBuilder();
        for (int i = 0; i < line.Length; i++)
        {
            char character = line[i];
            if (character == '\\' && i + 1 < line.Length && line[i + 1] == '|')
            {
                current.Append('|');
                i++;
                continue;
            }

            if (character == '|')
            {
                cells.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(character);
        }

        cells.Add(current.ToString());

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

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if ((File.Exists(Path.Combine(directory.FullName, "SharpCoreDB.slnx")) || File.Exists(Path.Combine(directory.FullName, "SharpCoreDB.sln"))))
            {
                return directory.FullName;
            }
        }

        throw new FileNotFoundException("SharpCoreDB.slnx was not found in any directory above the test runner.");
    }

    private sealed record LedgerRow(string Id, string Promise, string Source, string Quote, string[] Proof, string Status);
}
