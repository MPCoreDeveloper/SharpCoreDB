// <copyright file="AggregateWithoutFromTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.IO;
using Xunit;

/// <summary>
/// An aggregate in a SELECT without FROM runs over the single row such a SELECT has, as in SQLite. The statement went
/// to the aggregate path, which reads a table, so <c>SELECT sum(1)</c> returned no row, <c>SELECT count(*)</c> failed,
/// and <c>SELECT group_concat('a')</c> was refused by the parser. Each expected value is what SQLite 3.53 returns, its
/// type included.
/// </summary>
public sealed class AggregateWithoutFromTests : IDisposable
{
    private readonly IDatabase _db;
    private readonly string _dirPath;

    public AggregateWithoutFromTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AggNoFrom_{Guid.NewGuid():N}");
        _db = factory.Create(_dirPath, "pw");
    }

    public void Dispose()
    {
        (_db as IDisposable)?.Dispose();
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    public static TheoryData<string, object?> SqliteAnswers => new()
    {
        { "count(*)", 1L },
        { "count(1)", 1L },
        { "count('x')", 1L },
        { "count(NULL)", 0L },
        { "count(DISTINCT 1)", 1L },
        { "sum(1)", 1L },
        { "sum(2.5)", 2.5 },
        { "sum(NULL)", null },
        { "sum('3')", 3L },
        { "sum('2.5')", 2.5 },
        { "sum('abc')", 0.0 },
        { "total(1)", 1.0 },
        { "total(NULL)", 0.0 },
        { "avg(2)", 2.0 },
        { "avg(NULL)", null },
        { "min(3)", 3L },
        { "max('b')", "b" },
        { "min(NULL)", null },
        { "group_concat('a')", "a" },
        { "group_concat('a', '-')", "a" },
        { "group_concat(NULL)", null },
        { "string_agg('a', ',')", "a" },
        { "count(*) + 1", 2L },
        { "sum(2) * 3", 6L },
        { "min(1, 5)", 1L },
        { "max(1, 5)", 5L },
        { "upper(group_concat('a'))", "A" },
    };

    [Theory]
    [MemberData(nameof(SqliteAnswers))]
    public void ExecuteQuery_AggregateWithoutFrom_AnswersAsSqlite(string expression, object? expected)
    {
        var row = Assert.Single(_db.ExecuteQuery($"SELECT {expression}"));

        var (name, value) = Assert.Single(row);
        Assert.Equal(expression, name);
        AssertAnswer(expected, value is DBNull ? null : value);
    }

    [Fact]
    public void ExecuteQuery_SeveralAggregatesWithAliases_AnswersOneRow()
    {
        var row = Assert.Single(_db.ExecuteQuery("SELECT count(*) AS n, sum(2) AS s, avg(4) AS a"));

        Assert.Equal(["n", "s", "a"], row.Keys);
        AssertAnswer(1L, row["n"]);
        AssertAnswer(2L, row["s"]);
        AssertAnswer(4.0, row["a"]);
    }

    [Fact]
    public void ExecuteQuery_AggregateOfAColumnWithoutFrom_IsNoSuchColumn()
    {
        var error = Assert.ThrowsAny<Exception>(() => _db.ExecuteQuery("SELECT sum(id)"));

        Assert.Contains("no such column: id", Innermost(error).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecuteQuery_AggregateWithFrom_StillReadsTheTable()
    {
        _db.ExecuteSQL("CREATE TABLE t (id INTEGER)");
        _db.ExecuteSQL("INSERT INTO t VALUES (1)");
        _db.ExecuteSQL("INSERT INTO t VALUES (2)");

        var row = Assert.Single(_db.ExecuteQuery("SELECT COUNT(*) FROM t"));

        AssertAnswer(2L, Assert.Single(row).Value);
    }

    private static Exception Innermost(Exception error)
    {
        while (error.InnerException is not null)
        {
            error = error.InnerException;
        }

        return error;
    }

    /// <summary>The value and its SQLite storage class: an integer is not a real of the same value.</summary>
    private static void AssertAnswer(object? expected, object? actual)
    {
        switch (expected)
        {
            case null:
                Assert.Null(actual);
                break;
            case long l:
                Assert.True(actual is long, $"expected the integer {l}, got {actual} ({actual?.GetType().Name})");
                Assert.Equal(l, (long)actual!);
                break;
            case double d:
                Assert.True(actual is double, $"expected the real {d}, got {actual} ({actual?.GetType().Name})");
                Assert.Equal(d, (double)actual!, 12);
                break;
            default:
                Assert.Equal(expected, actual);
                break;
        }
    }
}
