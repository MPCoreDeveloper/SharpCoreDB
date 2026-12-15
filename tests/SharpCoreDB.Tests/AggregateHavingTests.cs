// <copyright file="AggregateHavingTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using Xunit;
using SharpCoreDB;
using SharpCoreDB.Interfaces;

/// <summary>
/// HAVING must keep only the groups whose aggregates meet it. It was not applied at all, so
/// <c>SELECT body, COUNT(*) FROM notes GROUP BY body HAVING COUNT(*) > 1</c> returned every group.
/// </summary>
public sealed class AggregateHavingTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _testDbPath;

    public AggregateHavingTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), $"aggregate_having_{Guid.NewGuid():N}");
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

    private IDatabase CreateNotes(bool singleFile)
    {
        Directory.CreateDirectory(_testDbPath);
        var db = _factory.Create(Path.Combine(_testDbPath, singleFile ? "notes.scdb" : "notes"), "test123");
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT, amount INTEGER)");
        db.ExecuteSQL("INSERT INTO notes VALUES (1, 'alpha', 10), (2, 'alpha', 20), (3, 'beta', 30), (4, 'gamma', 5), (5, 'gamma', NULL), (6, 'gamma', 1)");
        return db;
    }

    [Theory]
    [InlineData("SELECT body, COUNT(*) FROM notes GROUP BY body HAVING COUNT(*) > 1", "alpha,gamma")]
    [InlineData("SELECT body, COUNT(*) FROM notes GROUP BY body HAVING count(*) >= 3", "gamma")]
    [InlineData("SELECT body, COUNT(*) FROM notes GROUP BY body HAVING COUNT(*) = 1", "beta")]
    [InlineData("SELECT body, COUNT(*) FROM notes GROUP BY body HAVING COUNT(amount) = 2", "alpha,gamma")]
    [InlineData("SELECT body, SUM(amount) FROM notes GROUP BY body HAVING SUM(amount) >= 30", "alpha,beta")]
    [InlineData("SELECT body, SUM(amount) FROM notes GROUP BY body HAVING SUM(amount) < 10", "gamma")]
    [InlineData("SELECT body, COUNT(*) FROM notes GROUP BY body HAVING MAX(amount) > 15 AND MIN(amount) < 15", "alpha")]
    [InlineData("SELECT body, COUNT(*) FROM notes GROUP BY body HAVING AVG(amount) = 30 OR COUNT(*) = 3", "beta,gamma")]
    [InlineData("SELECT body, COUNT(*) FROM notes GROUP BY body HAVING COUNT(*) > 1 AND body <> 'gamma'", "alpha")]
    [InlineData("SELECT body, COUNT(*) FROM notes GROUP BY body HAVING COUNT(*) > 1 ORDER BY body", "alpha,gamma")]
    [InlineData("SELECT body, COUNT(*) FROM notes GROUP BY body HAVING COUNT(*) > 10", "")]
    [InlineData("SELECT body, COUNT(*) FROM notes GROUP BY body HAVING SUM(x.amount) >= 30", "alpha,beta")]
    [InlineData("SELECT body, COUNT(*) FROM notes GROUP BY body HAVING SUM([amount]) >= 30", "alpha,beta")]
    public void GroupBy_Having_KeepsOnlyMatchingGroups(string sql, string expectedGroups)
    {
        foreach (var singleFile in new[] { false, true })
        {
            var db = CreateNotes(singleFile);

            var groups = db.ExecuteQuery(sql).Select(r => r["body"].ToString()!).Order(StringComparer.Ordinal);

            Assert.True(expectedGroups == string.Join(",", groups), $"{(singleFile ? "single file" : "directory")}: got '{string.Join(",", groups)}'");
        }
    }

    [Fact]
    public void GroupBy_WithoutHaving_ReturnsEveryGroup()
    {
        foreach (var singleFile in new[] { false, true })
        {
            var db = CreateNotes(singleFile);

            Assert.Equal(3, db.ExecuteQuery("SELECT body, COUNT(*) FROM notes GROUP BY body").Count);
        }
    }
}
