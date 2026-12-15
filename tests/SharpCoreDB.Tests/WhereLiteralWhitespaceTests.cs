// <copyright file="WhereLiteralWhitespaceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using Xunit;
using SharpCoreDB;
using SharpCoreDB.Interfaces;

/// <summary>
/// Whitespace inside a string value is data. The statement was split into words on every space, tab and line break,
/// quotes or not, and the words joined again with one space, so <c>WHERE body = 'line1⏎line2'</c>, a value with a tab,
/// leading spaces or a double space matched no row.
/// </summary>
public sealed class WhereLiteralWhitespaceTests : IDisposable
{
    private static readonly string[] Values = ["line1\nline2", "a\r\nb", "  padded  ", "\ttab", "a  b", "trailing ", "x\ty", "plain"];

    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public WhereLiteralWhitespaceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"where_whitespace_{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }
        catch { /* Best effort cleanup */ }
    }

    private IDatabase CreateNotes(bool singleFile)
    {
        Directory.CreateDirectory(_root);
        var db = _factory.Create(Path.Combine(_root, singleFile ? $"notes-{Guid.NewGuid():N}.scdb" : $"notes-{Guid.NewGuid():N}"), "test123");
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
        for (var i = 0; i < Values.Length; i++)
            db.ExecuteSQL("INSERT INTO notes (id, body) VALUES (@id, @body)", new Dictionary<string, object?> { ["@id"] = i + 1, ["@body"] = Values[i] });
        return db;
    }

    private static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string Show(string value) => value.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

    [Fact]
    public void Where_ValueWithWhitespace_MatchesExactlyItsRow()
    {
        var failures = new List<string>();
        foreach (var singleFile in new[] { false, true })
        {
            var db = CreateNotes(singleFile);
            var mode = singleFile ? "single file" : "directory";

            var stored = db.ExecuteQuery("SELECT id, body FROM notes").ToDictionary(r => Convert.ToInt32(r["id"]), r => r["body"]?.ToString());
            for (var i = 0; i < Values.Length; i++)
            {
                if (stored[i + 1] != Values[i])
                    failures.Add($"{mode}: stored '{Show(Values[i])}' read back as '{Show(stored[i + 1] ?? "")}'");

                var literal = db.ExecuteQuery($"SELECT id FROM notes WHERE body = {Literal(Values[i])}");
                if (literal.Count != 1 || Convert.ToInt32(literal[0]["id"]) != i + 1)
                    failures.Add($"{mode}: literal '{Show(Values[i])}' matched {literal.Count} rows");

                var bound = db.ExecuteQuery("SELECT id FROM notes WHERE body = @body", new Dictionary<string, object?> { ["@body"] = Values[i] });
                if (bound.Count != 1 || Convert.ToInt32(bound[0]["id"]) != i + 1)
                    failures.Add($"{mode}: parameter '{Show(Values[i])}' matched {bound.Count} rows");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// Two literals that differ only in whitespace are different values. The plan cache keyed a statement by its text
    /// with every whitespace run collapsed, quotes or not, so <c>'a  b'</c> returned the row holding <c>'a b'</c>.
    /// </summary>
    [Fact]
    public void Where_LiteralsDifferingOnlyInWhitespace_ReturnTheirOwnRows()
    {
        foreach (var singleFile in new[] { false, true })
        {
            Directory.CreateDirectory(_root);
            var db = _factory.Create(Path.Combine(_root, singleFile ? $"pairs-{Guid.NewGuid():N}.scdb" : $"pairs-{Guid.NewGuid():N}"), "test123");
            db.ExecuteSQL("CREATE TABLE pairs (id INTEGER PRIMARY KEY, body TEXT)");
            db.ExecuteSQL("INSERT INTO pairs (id, body) VALUES (1, 'a b')");
            db.ExecuteSQL("INSERT INTO pairs (id, body) VALUES (2, 'a  b')");

            var one = db.ExecuteQuery("SELECT id FROM pairs WHERE body = 'a b'");
            var two = db.ExecuteQuery("SELECT id FROM pairs WHERE body = 'a  b'");

            var mode = singleFile ? "single file" : "directory";
            Assert.True(one.Count == 1 && Convert.ToInt32(one[0]["id"]) == 1, $"{mode}: 'a b' returned [{string.Join(",", one.Select(r => r["id"]))}]");
            Assert.True(two.Count == 1 && Convert.ToInt32(two[0]["id"]) == 2, $"{mode}: 'a  b' returned [{string.Join(",", two.Select(r => r["id"]))}]");
        }
    }
}
