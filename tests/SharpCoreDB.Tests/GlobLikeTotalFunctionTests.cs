// <copyright file="GlobLikeTotalFunctionTests.cs" company="MPCoreDeveloper">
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
/// <c>glob(pattern, value)</c> and <c>like(pattern, value[, escape])</c> answer as SQLite's functions, and
/// <c>total(x)</c> as its aggregate. None was known to the string path: a select list holding one returned the scanned
/// row, a SELECT without FROM returned the call's own text, and a WHERE testing one matched no row or was refused.
/// Each expected value is what SQLite 3.53 returns.
/// </summary>
public sealed class GlobLikeTotalFunctionTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public GlobLikeTotalFunctionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_GlobLike_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_GlobLike_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    public static TheoryData<string, long?> SqliteAnswers => new()
    {
        { "glob('a*', 'abc')", 1 },
        { "glob('A*', 'abc')", 0 },
        { "glob('a?c', 'abc')", 1 },
        { "glob('a?c', 'abbc')", 0 },
        { "glob('[a-c]*', 'bcd')", 1 },
        { "glob('[^a-c]*', 'bcd')", 0 },
        { "glob('[*]', '*')", 1 },
        { "glob('*.txt', 'a.txt')", 1 },
        { "glob('a*', NULL)", null },
        { "like('A%', 'abc')", 1 },
        { "like('a_c', 'abc')", 1 },
        { "like('a_c', 'abbc')", 0 },
        { "like('a!%', 'a%', '!')", 1 },
        { "like('a!%', 'ab', '!')", 0 },
        { "like(NULL, 'a')", null },
    };

    [Theory]
    [MemberData(nameof(SqliteAnswers))]
    public void ExecuteQuery_FunctionWithoutFrom_AnswersAsSqlite(string expression, long? expected)
    {
        var db = Open(singleFile: false);
        try
        {
            var value = Assert.Single(Assert.Single(db.ExecuteQuery($"SELECT {expression} AS v"))).Value;

            AssertInteger(expected, value);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(SqliteAnswers))]
    public void ExecuteQuery_FunctionWithFrom_AnswersAsSqlite(string expression, long? expected)
    {
        foreach (var singleFile in new[] { false, true })
        {
            var db = Open(singleFile);
            try
            {
                var value = Assert.Single(Assert.Single(db.ExecuteQuery($"SELECT {expression} AS v FROM t WHERE id = 1"))).Value;

                AssertInteger(expected, value);
            }
            finally
            {
                (db as IDisposable)?.Dispose();
            }
        }
    }

    [Theory]
    [InlineData("SELECT glob('a*', name) AS v FROM t ORDER BY id")]
    [InlineData("SELECT glob('a*', name) AS v FROM t WHERE EXISTS (SELECT 1 FROM t) ORDER BY id")]
    public void ExecuteQuery_GlobOverAColumn_AnswersEachRow(string sql)
    {
        var db = Open(singleFile: false);
        try
        {
            var rows = db.ExecuteQuery(sql);

            Assert.Equal(3, rows.Count);
            AssertInteger(1, rows[0]["v"]);
            AssertInteger(null, rows[1]["v"]);
            AssertInteger(0, rows[2]["v"]);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData("glob('a*', name)", false, new long[] { 1 })]
    [InlineData("glob('a*', name)", true, new long[] { 1 })]
    [InlineData("like('C_', name) = 1", false, new long[] { 7 })]
    [InlineData("like('C_', name) = 1", true, new long[] { 7 })]
    [InlineData("name LIKE 'a%'", false, new long[] { 1 })]
    public void ExecuteQuery_FunctionInWhere_FiltersRows(string condition, bool singleFile, long[] expected)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery($"SELECT id FROM t WHERE {condition} ORDER BY id");

            Assert.Equal(expected, rows.Select(static r => Convert.ToInt64(r["id"], CultureInfo.InvariantCulture)));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ExecuteQuery_LikeWithALongEscape_IsRefused()
    {
        var db = Open(singleFile: false);
        try
        {
            var error = Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT like('a', 'a', '!!') AS v FROM t"));

            while (error.InnerException is not null)
            {
                error = error.InnerException;
            }

            Assert.Contains("ESCAPE expression must be a single character", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData("SELECT total(id) AS s FROM t", 11.0)]
    [InlineData("SELECT total(id) AS s FROM t WHERE id > 100", 0.0)]
    [InlineData("SELECT total(id) AS s FROM t WHERE EXISTS (SELECT 1 FROM t)", 11.0)]
    public void ExecuteQuery_TotalWithFrom_IsTheRealSum(string sql, double expected)
    {
        foreach (var singleFile in new[] { false, true })
        {
            var db = Open(singleFile);
            try
            {
                var value = Assert.Single(Assert.Single(db.ExecuteQuery(sql))).Value;

                Assert.Equal(expected, Assert.IsType<double>(value));
            }
            finally
            {
                (db as IDisposable)?.Dispose();
            }
        }
    }

    [Fact]
    public void ExecuteQuery_TotalWithGroupBy_SumsEachGroup()
    {
        var db = Open(singleFile: false);
        try
        {
            db.ExecuteSQL("INSERT INTO t VALUES (4, 'ab')");

            var rows = db.ExecuteQuery("SELECT name, total(id) AS s FROM t GROUP BY name");

            var byName = rows.ToDictionary(static r => r["name"] is string n ? n : "(null)", static r => r["s"]);
            Assert.Equal(5.0, Assert.IsType<double>(byName["ab"]));
            Assert.Equal(7.0, Assert.IsType<double>(byName["Cd"]));
            Assert.Equal(3.0, Assert.IsType<double>(byName["(null)"]));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static void AssertInteger(long? expected, object? actual)
    {
        actual = actual is DBNull ? null : actual;
        if (expected is null)
        {
            Assert.Null(actual);
            return;
        }

        Assert.True(actual is long, $"expected the integer {expected}, got {actual} ({actual?.GetType().Name})");
        Assert.Equal(expected.Value, (long)actual!);
    }

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE IF NOT EXISTS t (id INTEGER, name TEXT)");
        db.ExecuteSQL("DELETE FROM t");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'ab')");
        db.ExecuteSQL("INSERT INTO t VALUES (3, NULL)");
        db.ExecuteSQL("INSERT INTO t VALUES (7, 'Cd')");
        return db;
    }
}
