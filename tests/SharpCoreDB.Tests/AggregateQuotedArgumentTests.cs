// <copyright file="AggregateQuotedArgumentTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using Xunit;
using SharpCoreDB;
using SharpCoreDB.Interfaces;

/// <summary>
/// An aggregate's argument may be quoted or qualified: linq2db writes <c>Sum([t1].[amount])</c>.
/// Only a bare name was read, so <c>SUM([amount])</c> or <c>SUM(x.amount)</c> produced no value at all.
/// </summary>
public sealed class AggregateQuotedArgumentTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _testDbPath;

    public AggregateQuotedArgumentTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), $"aggregate_quoted_{Guid.NewGuid():N}");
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
        db.ExecuteSQL("INSERT INTO notes VALUES (1, 'alpha', 10), (2, 'alpha', 20), (3, 'beta', 30), (4, 'beta', NULL)");
        return db;
    }

    [Theory]
    [InlineData("SUM", 60)]
    [InlineData("AVG", 20)]
    [InlineData("MAX", 30)]
    [InlineData("MIN", 10)]
    [InlineData("COUNT", 3)]
    public void Aggregate_ReadsQuotedAndQualifiedArguments(string function, decimal expected)
    {
        var db = CreateNotes();

        foreach (var argument in new[] { "amount", "[amount]", "`amount`", "x.amount", "[x].[amount]", " [x] . [amount] " })
        {
            var sql = $"SELECT {function}({argument}) AS total FROM notes x";
            var row = Assert.Single(db.ExecuteQuery(sql));
            Assert.True(row.ContainsKey("total"), $"{sql} gave no 'total' value");
            Assert.Equal(expected, Convert.ToDecimal(row["total"]));
        }
    }

    [Theory]
    [InlineData("SELECT body, SUM(amount) FROM notes GROUP BY body")]
    [InlineData("SELECT body, SUM([amount]) FROM notes GROUP BY body")]
    [InlineData("SELECT body, Sum(x.amount) FROM notes x GROUP BY body")]
    public void GroupBy_Sum_ReadsQuotedAndQualifiedArguments(string sql)
    {
        var db = CreateNotes();

        var sums = db.ExecuteQuery(sql)
            .ToDictionary(r => r["body"].ToString()!, r => Convert.ToDecimal(r.Values.Skip(1).Single()));

        Assert.Equal(30m, sums["alpha"]);
        Assert.Equal(30m, sums["beta"]);
    }
}
