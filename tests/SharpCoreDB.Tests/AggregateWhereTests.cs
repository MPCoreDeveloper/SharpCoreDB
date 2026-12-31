// <copyright file="AggregateWhereTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using Xunit;
using SharpCoreDB;
using SharpCoreDB.Interfaces;

/// <summary>
/// An aggregate query must aggregate only the rows its WHERE clause selects.
/// <c>SELECT body, COUNT(*) FROM notes WHERE id > 1 GROUP BY body</c> counted every row.
/// </summary>
public sealed class AggregateWhereTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _testDbPath;

    public AggregateWhereTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), $"aggregate_where_{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testDbPath))
                Directory.Delete(_testDbPath, true);
        }
        catch { /* Best effort cleanup */ }
    }

    private IDatabase CreateNotes()
    {
        var db = _factory.Create(_testDbPath, "test123");
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT, amount INTEGER)");
        db.ExecuteSQL("INSERT INTO notes VALUES (1, 'alpha', 10), (2, 'alpha', 20), (3, 'beta', 30), (4, 'beta', 40)");
        return db;
    }

    private static Dictionary<string, long> Counts(List<Dictionary<string, object>> rows)
        => rows.ToDictionary(r => r["body"].ToString()!, r => Convert.ToInt64(r.Values.Last()));

    [Theory]
    [InlineData("SELECT body, COUNT(*) FROM notes WHERE id > 1 GROUP BY body", 1, 2)]
    [InlineData("SELECT body, COUNT(*) FROM notes WHERE id > 1 AND id < 4 GROUP BY body", 1, 1)]
    [InlineData("SELECT body, COUNT(*) FROM notes WHERE id > 1 GROUP BY body ORDER BY body", 1, 2)]
    [InlineData("SELECT body, COUNT(*) FROM notes WHERE body = 'alpha' OR id = 3 GROUP BY body", 2, 1)]
    public void GroupBy_CountStar_CountsOnlyMatchingRows(string sql, long alpha, long beta)
    {
        var db = CreateNotes();

        var counts = Counts(db.ExecuteQuery(sql));

        Assert.Equal(alpha, counts["alpha"]);
        Assert.Equal(beta, counts["beta"]);
    }

    [Fact]
    public void GroupBy_WhereMatchingOneGroup_ReturnsOnlyThatGroup()
    {
        var db = CreateNotes();

        var counts = Counts(db.ExecuteQuery("SELECT body, COUNT(*) FROM notes WHERE body = 'beta' GROUP BY body"));

        Assert.Equal(2, Assert.Single(counts).Value);
        Assert.True(counts.ContainsKey("beta"));
    }

    [Fact]
    public void GroupBy_WhereMatchingNothing_ReturnsNoRows()
    {
        var db = CreateNotes();

        Assert.Empty(db.ExecuteQuery("SELECT body, COUNT(*) FROM notes WHERE id > 100 GROUP BY body"));
    }

    [Theory]
    [InlineData("SELECT SUM(amount) FROM notes WHERE id > 2", "SUM(amount)", 70)]
    [InlineData("SELECT MAX(amount) FROM notes WHERE id < 3", "MAX(amount)", 20)]
    [InlineData("SELECT MIN(amount) FROM notes WHERE id > 2", "MIN(amount)", 30)]
    [InlineData("SELECT COUNT(amount) FROM notes WHERE id > 1", "COUNT(amount)", 3)]
    [InlineData("SELECT AVG(amount) FROM notes WHERE id > 2", "AVG(amount)", 35)]
    public void Aggregate_WithoutGroupBy_UsesOnlyMatchingRows(string sql, string key, decimal expected)
    {
        var db = CreateNotes();

        var row = Assert.Single(db.ExecuteQuery(sql));

        Assert.Equal(expected, Convert.ToDecimal(row[key]));
    }

    [Theory]
    [InlineData("SELECT body, SUM(amount) FROM notes WHERE id > 1 GROUP BY body", "alpha", 20)]
    [InlineData("SELECT body, SUM(amount) FROM notes WHERE id > 1 GROUP BY body", "beta", 70)]
    public void GroupBy_Sum_UsesOnlyMatchingRows(string sql, string group, decimal expected)
    {
        var db = CreateNotes();

        var row = Assert.Single(db.ExecuteQuery(sql), r => r["body"].ToString() == group);

        Assert.Equal(expected, Convert.ToDecimal(row.Values.Skip(1).Single()));
    }

    [Fact]
    public void CountStar_Alone_UsesOnlyMatchingRows()
    {
        var db = CreateNotes();

        var row = Assert.Single(db.ExecuteQuery("SELECT COUNT(*) FROM notes WHERE id > 1"));

        Assert.Equal(3L, Convert.ToInt64(row.Values.Single()));
    }
}
