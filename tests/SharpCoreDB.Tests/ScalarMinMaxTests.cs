// <copyright file="ScalarMinMaxTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// <c>min</c> and <c>max</c> with two or more arguments are SQLite's scalar functions, the least and greatest argument
/// for each row. Any <c>MIN(</c> or <c>MAX(</c> sent the statement to the aggregate path, which reads only a one-column
/// call, so <c>SELECT min(id, 5) FROM t</c> returned no row; and the AST path had its own two-argument copy that made
/// every number a real, took no third argument and did not compare text.
/// </summary>
public sealed class ScalarMinMaxTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public ScalarMinMaxTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_MinMax_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_MinMax_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    /// <summary>The expression and what SQLite 3.53 returns for the rows id 1 and id 7, in id order.</summary>
    public static TheoryData<string, object?[]> SqliteAnswers => new()
    {
        { "min(id, 5)", [1L, 5L] },
        { "max(id, 5)", [5L, 7L] },
        { "max(id, 1, 0)", [1L, 7L] },
        { "min(id, 8, 6)", [1L, 6L] },
        { "min(name, 'b')", ["ab", "b"] },
        { "max(name, 'b')", ["b", "cd"] },
        { "max(id, NULL)", [null, null] },
        { "max(id, 2.5)", [2.5, 7L] },
    };

    [Theory]
    [MemberData(nameof(SqliteAnswers))]
    public void ExecuteQuery_ScalarMinMaxWithFrom_AnswersEachRow(string expression, object?[] expected)
    {
        foreach (var singleFile in new[] { false, true })
        {
            var db = Open(singleFile);
            try
            {
                var rows = db.ExecuteQuery($"SELECT {expression} AS v FROM t ORDER BY id");

                Assert.Equal(expected.Length, rows.Count);
                for (int i = 0; i < expected.Length; i++)
                {
                    AssertAnswer(expected[i], Assert.Single(rows[i]).Value);
                }
            }
            finally
            {
                (db as IDisposable)?.Dispose();
            }
        }
    }

    [Theory]
    [MemberData(nameof(SqliteAnswers))]
    public void ExecuteQuery_ScalarMinMaxOnAstPath_AnswersEachRow(string expression, object?[] expected)
    {
        var db = Open(singleFile: false);
        try
        {
            var rows = db.ExecuteQuery($"SELECT {expression} AS v FROM t WHERE EXISTS (SELECT 1 FROM t) ORDER BY id");

            Assert.Equal(expected.Length, rows.Count);
            for (int i = 0; i < expected.Length; i++)
            {
                AssertAnswer(expected[i], rows[i]["v"]);
            }
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ExecuteQuery_UnaliasedBesideAColumn_ProjectsTheSelectList()
    {
        var db = Open(singleFile: false);
        try
        {
            var rows = db.ExecuteQuery("SELECT id, max(id, 5) FROM t ORDER BY id");

            Assert.All(rows, static r => Assert.Equal(["id", "max(id, 5)"], r.Keys));
            Assert.Equal([5L, 7L], rows.Select(static r => Convert.ToInt64(r["max(id, 5)"], CultureInfo.InvariantCulture)));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ExecuteQuery_AggregateMinMax_StillAggregates()
    {
        var db = Open(singleFile: false);
        try
        {
            var row = Assert.Single(db.ExecuteQuery("SELECT MIN(id), MAX(id) FROM t"));

            Assert.Equal([1L, 7L], row.Values.Select(static v => Convert.ToInt64(v, CultureInfo.InvariantCulture)).Order());
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ExecuteQuery_ScalarMinMaxInWhere_FiltersRows()
    {
        var db = Open(singleFile: false);
        try
        {
            var rows = db.ExecuteQuery("SELECT id FROM t WHERE max(id, 5) = 5");

            Assert.Equal(1L, Convert.ToInt64(Assert.Single(rows)["id"], CultureInfo.InvariantCulture));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    /// <summary>The value and its SQLite storage class: an integer is not a real of the same value.</summary>
    private static void AssertAnswer(object? expected, object? actual)
    {
        actual = actual is DBNull ? null : actual;
        switch (expected)
        {
            case null:
                Assert.Null(actual);
                break;
            case long l:
                Assert.True(actual is long or int, $"expected the integer {l}, got {actual} ({actual?.GetType().Name})");
                Assert.Equal(l, Convert.ToInt64(actual, CultureInfo.InvariantCulture));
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

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE IF NOT EXISTS t (id INTEGER, name TEXT)");
        db.ExecuteSQL("DELETE FROM t");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'ab')");
        db.ExecuteSQL("INSERT INTO t VALUES (7, 'cd')");
        return db;
    }
}
