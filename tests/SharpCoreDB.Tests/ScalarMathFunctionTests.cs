// <copyright file="ScalarMathFunctionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// <c>ceil</c>, <c>ceiling</c>, <c>floor</c>, <c>mod</c>, <c>pow</c>, <c>power</c>, <c>sqrt</c>, <c>char</c>,
/// <c>unicode</c> and <c>unhex</c> answer as SQLite does on every path. Only the AST evaluator had the math functions,
/// and none had the other three, so on the string path (a SELECT without a subquery) the call came back as its own
/// text, a select list holding one returned every column of the table, and a WHERE testing one matched no row. Each
/// expected value is what SQLite 3.53 returns, its type included: <c>ceil(2)</c> is the integer 2, <c>ceil(1.5)</c>
/// the real 2.0, and <c>mod</c>, <c>pow</c> and <c>sqrt</c> are always real.
/// </summary>
public sealed class ScalarMathFunctionTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public ScalarMathFunctionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_MathFn_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_MathFn_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    public static TheoryData<string, object?> SqliteAnswers => new()
    {
        { "ceil(1.5)", 2.0 },
        { "ceil(-1.5)", -1.0 },
        { "ceil(2)", 2L },
        { "ceiling(2.1)", 3.0 },
        { "ceil('12abc')", null },
        { "floor(-1.5)", -2.0 },
        { "floor(2)", 2L },
        { "floor('2.5')", 2.0 },
        { "floor('abc')", null },
        { "floor(NULL)", null },
        { "mod(7, 2)", 1.0 },
        { "mod(7.5, 2)", 1.5 },
        { "mod(-7, 2)", -1.0 },
        { "mod(7, 0)", null },
        { "pow(2, 3)", 8.0 },
        { "power(2, 0.5)", Math.Sqrt(2) },
        { "pow(-1, 0.5)", null },
        { "sqrt(16)", 4.0 },
        { "sqrt(-1)", null },
        { "sqrt('9')", 3.0 },
        { "char(65, 66)", "AB" },
        { "char()", "" },
        { "char(128512)", "\U0001F600" },
        { "char(-1)", "�" },
        { "unicode('A')", 65L },
        { "unicode('')", null },
        { "unicode(5)", 53L },
        { "unhex('4a4B')", new byte[] { 0x4A, 0x4B } },
        { "unhex('414')", null },
        { "unhex('4G')", null },
        { "unhex(' 4142 ', ' ')", new byte[] { 0x41, 0x42 } },
    };

    [Theory]
    [MemberData(nameof(SqliteAnswers))]
    public void ExecuteQuery_WithoutFrom_AnswersAsSqlite(string expression, object? expected)
        => AssertAnswer(expected, Single(Open(singleFile: false), $"SELECT {expression} AS v"));

    [Theory]
    [MemberData(nameof(SqliteAnswers))]
    public void ExecuteQuery_SelectListWithFrom_AnswersAsSqlite(string expression, object? expected)
    {
        AssertAnswer(expected, Single(Open(singleFile: false), $"SELECT {expression} AS v FROM t WHERE id = 1"));
        AssertAnswer(expected, Single(Open(singleFile: true), $"SELECT {expression} AS v FROM t WHERE id = 1"));
    }

    /// <summary>
    /// The same answers on the AST path, less the expressions with a negative literal: that parser does not read
    /// <c>-1.5</c> as a number yet (a syntax error, not a wrong answer), which is a separate fault.
    /// </summary>
    public static TheoryData<string, object?> SqliteAnswersWithoutNegativeLiterals()
    {
        var data = new TheoryData<string, object?>();
        foreach (var row in SqliteAnswers)
        {
            var (expression, expected) = row.Data;
            if (!expression.Contains('-', StringComparison.Ordinal))
            {
                data.Add(expression, expected);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(SqliteAnswersWithoutNegativeLiterals))]
    public void ExecuteQuery_AstPath_AnswersAsSqlite(string expression, object? expected)
        => AssertAnswer(expected, Single(Open(singleFile: false), $"SELECT {expression} AS v FROM t WHERE id = 1 AND EXISTS (SELECT 1 FROM t)"));

    [Fact]
    public void ExecuteQuery_MathOverColumns_AnswersEachRow()
    {
        var rows = Open(singleFile: false).ExecuteQuery("SELECT id, ceil(x) AS c, floor(x) AS f, mod(id, 2) AS m FROM t ORDER BY id");

        Assert.Equal([2.0, -2.0], rows.Select(static r => r["c"]));
        Assert.Equal([1.0, -3.0], rows.Select(static r => r["f"]));
        Assert.Equal([1.0, 0.0], rows.Select(static r => r["m"]));
    }

    [Fact]
    public void ExecuteQuery_MathInWhere_FiltersRows()
    {
        var rows = Open(singleFile: false).ExecuteQuery("SELECT id FROM t WHERE floor(x) = 1");

        Assert.Equal(1, Convert.ToInt32(Assert.Single(rows)["id"], System.Globalization.CultureInfo.InvariantCulture));
    }

    private static object? Single(IDatabase db, string sql)
    {
        try
        {
            var value = Assert.Single(Assert.Single(db.ExecuteQuery(sql)).Values);
            return value is DBNull ? null : value;
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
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
                Assert.True(actual is long or int, $"expected the integer {l}, got {actual} ({actual?.GetType().Name})");
                Assert.Equal(l, Convert.ToInt64(actual, System.Globalization.CultureInfo.InvariantCulture));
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
        db.ExecuteSQL("CREATE TABLE IF NOT EXISTS t (id INTEGER, x REAL)");
        db.ExecuteSQL("DELETE FROM t");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 1.5)");
        db.ExecuteSQL("INSERT INTO t VALUES (2, -2.5)");
        return db;
    }
}
