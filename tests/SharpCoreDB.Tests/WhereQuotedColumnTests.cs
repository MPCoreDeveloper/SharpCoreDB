// <copyright file="WhereQuotedColumnTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using Xunit;
using SharpCoreDB;
using SharpCoreDB.Interfaces;

/// <summary>
/// A WHERE predicate on a quoted or qualified column must match like the bare column. linq2db writes
/// <c>WHERE [n].[body] LIKE 'two%' ESCAPE '~'</c>, which matched nothing in directory storage.
/// </summary>
public sealed class WhereQuotedColumnTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public WhereQuotedColumnTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"where_quoted_{Guid.NewGuid():N}");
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
        var db = _factory.Create(Path.Combine(_root, singleFile ? "notes.scdb" : "notes"), "test123");
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
        db.ExecuteSQL("INSERT INTO notes VALUES (1, 'two words'), (2, 'two more'), (3, 'other')");
        return db;
    }

    [Theory]
    [InlineData("body LIKE 'two%'", 2)]
    [InlineData("body LIKE 'two%' ESCAPE '~'", 2)]
    [InlineData("body = 'other'", 1)]
    [InlineData("id > 1", 2)]
    [InlineData("body IN ('other', 'two more')", 2)]
    [InlineData("body NOT LIKE 'two%'", 1)]
    [InlineData("body LIKE 'two%' AND id > 1", 1)]
    public void Where_QuotedOrQualifiedColumn_MatchesLikeBareColumn(string predicate, int expected)
    {
        var failures = new List<string>();
        foreach (var singleFile in new[] { false, true })
        {
            var db = CreateNotes(singleFile);
            foreach (var (column, from) in new[] { ("body", "notes"), ("[body]", "notes"), ("`body`", "notes"), ("n.body", "notes n"), ("[n].[body]", "notes n") })
            {
                var id = column.Replace("body", "id", StringComparison.Ordinal);
                var where = predicate.Replace("body", column, StringComparison.Ordinal).Replace("id ", id + " ", StringComparison.Ordinal);
                var sql = $"SELECT id FROM {from} WHERE {where}";
                var count = db.ExecuteQuery(sql).Count;
                if (count != expected)
                    failures.Add($"{(singleFile ? "single file" : "directory")}: {sql} returned {count}, expected {expected}");
            }

            (db as IDisposable)?.Dispose();
            Directory.Delete(_root, true);
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
