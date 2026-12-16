// <copyright file="ScalarComparisonTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// A comparison (<c>=</c>, <c>==</c>, <c>!=</c>, <c>&lt;&gt;</c>, <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>,
/// <c>&gt;=</c>) is an expression, as in SQLite: 1, 0 or NULL, usable as a function argument
/// (<c>iif(id = 1, 'y', 'n')</c>), a select item or an ORDER BY key. <see cref="Services.SqlScalarExpression"/> read
/// only <c>||</c> and arithmetic, so such an expression did not parse: <c>SELECT iif(1 = 1, 'y', 'n')</c> answered with
/// its own text and a select list holding one returned every column of the table. Each expected value is SQLite 3.53's.
/// </summary>
public sealed class ScalarComparisonTests : IDisposable
{
    private const string Ast = " AND EXISTS (SELECT 1 FROM t)";

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public ScalarComparisonTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_Compare_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_Compare_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    public static TheoryData<string, object?> SqliteAnswers => new()
    {
        { "iif(1 = 1, 'y', 'n')", "y" },
        { "iif(1 = 2, 'y', 'n')", "n" },
        { "iif(NULL = 1, 'y', 'n')", "n" },
        { "2 > 1", 1L },
        { "2 < 1", 0L },
        { "1 <> 2", 1L },
        { "1 != 1", 0L },
        { "1 == 1", 1L },
        { "2 >= 2", 1L },
        { "1 <= 0", 0L },
        { "NULL = 1", null },
        { "'a' < 'b'", 1L },
        { "1 < 'a'", 1L },
        { "1 + 1 = 2", 1L },
        { "2 * 3 > 5", 1L },
        { "'a' || 'b' = 'ab'", 1L },
        { "1 < 2 = 1", 1L },
        { "3 > 2 > 1", 0L },
        { "2 = 2.0", 1L },
    };

    [Theory]
    [MemberData(nameof(SqliteAnswers))]
    public void ExecuteQuery_ComparisonWithoutFrom_AnswersAsSqlite(string expression, object? expected)
        => AssertAnswer(expected, Single(Open(singleFile: false), $"SELECT {expression} AS v"));

    [Theory]
    [MemberData(nameof(SqliteAnswers))]
    public void ExecuteQuery_ComparisonInSelectList_AnswersAsSqlite(string expression, object? expected)
    {
        AssertAnswer(expected, Single(Open(singleFile: false), $"SELECT {expression} AS v FROM t WHERE id = 1"));
        AssertAnswer(expected, Single(Open(singleFile: true), $"SELECT {expression} AS v FROM t WHERE id = 1"));
    }

    /// <summary>
    /// The AST parser (a statement with a subquery) reads a comparison inside a function argument, not as a select item
    /// of its own and without arithmetic or <c>==</c> (syntax errors there, a separate gap); its evaluator gave every
    /// comparison used as a value NULL, so these took the else branch.
    /// </summary>
    public static TheoryData<string, object?> AstAnswers => new()
    {
        { "iif(1 = 1, 'y', 'n')", "y" },
        { "iif(1 = 2, 'y', 'n')", "n" },
        { "iif(NULL = 1, 'y', 'n')", "n" },
        { "iif(2 > 1, 1, 0)", 1L },
        { "iif('a' < 'b', 1, 0)", 1L },
        { "iif(1 < 'a', 1, 0)", 1L },
        { "iif(1 <> 2, 1, 0)", 1L },
        { "iif(1 != 1, 1, 0)", 0L },
        { "iif(2 >= 2, 1, 0)", 1L },
        { "iif(1 <= 0, 1, 0)", 0L },
        { "iif(2 = 2.0, 1, 0)", 1L },
    };

    [Theory]
    [MemberData(nameof(AstAnswers))]
    public void ExecuteQuery_ComparisonOnAstPath_AnswersAsSqlite(string expression, object? expected)
        => AssertAnswer(expected, Single(Open(singleFile: false), $"SELECT {expression} AS v FROM t WHERE id = 1{Ast}"));

    public static TheoryData<string, string> Queries => new()
    {
        { "SELECT id, iif(id = 1, 'y', 'n') AS v FROM t ORDER BY id", "1:y|2:n|3:n" },
        { "SELECT id, id = 1 AS v FROM t ORDER BY id", "1:1|2:0|3:0" },
        { "SELECT id, iif(x > 1, 'big', 'small') AS v FROM t ORDER BY id", "1:big|2:small|3:small" },
        { "SELECT id, name = 'a' AS v FROM t ORDER BY id", "1:1|2:0|3:NULL" },
        { $"SELECT id, iif(id = 1, 'y', 'n') AS v FROM t WHERE id > 0{Ast} ORDER BY id", "1:y|2:n|3:n" },
        { "SELECT id FROM t WHERE iif(id = 1, 'y', 'n') = 'y'", "1" },
        { "SELECT id FROM t WHERE iif(x < 0, 1, 0) = 1", "2" },
        { "SELECT id FROM t ORDER BY id = 2, id", "1|3|2" },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void ExecuteQuery_ComparisonOverRows_AnswersAsSqlite(string sql, string expected)
    {
        var db = Open(singleFile: false);
        try
        {
            var rows = db.ExecuteQuery(sql);
            Assert.Equal(expected, string.Join("|", rows.Select(static r => string.Join(":", r.Values.Select(Text)))));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ExecuteSQL_UpdateSetToComparison_StoresItsValue()
    {
        var db = Open(singleFile: false);
        try
        {
            db.ExecuteSQL("CREATE TABLE IF NOT EXISTS flags (id INTEGER, big INTEGER)");
            db.ExecuteSQL("DELETE FROM flags");
            db.ExecuteSQL("INSERT INTO flags VALUES (1, NULL)");
            db.ExecuteSQL("INSERT INTO flags VALUES (5, NULL)");
            db.ExecuteSQL("UPDATE flags SET big = iif(id > 2, 1, 0)");

            var rows = db.ExecuteQuery("SELECT id, big FROM flags ORDER BY id");
            Assert.Equal("1:0|5:1", string.Join("|", rows.Select(static r => string.Join(":", r.Values.Select(Text)))));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static string Text(object? value) => value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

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

    private static void AssertAnswer(object? expected, object? actual)
    {
        switch (expected)
        {
            case null:
                Assert.Null(actual);
                break;
            case long l:
                Assert.True(actual is long or int, $"expected the integer {l}, got {actual} ({actual?.GetType().Name})");
                Assert.Equal(l, Convert.ToInt64(actual, CultureInfo.InvariantCulture));
                break;
            default:
                Assert.Equal(expected, actual);
                break;
        }
    }

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE IF NOT EXISTS t (id INTEGER, x REAL, name TEXT)");
        db.ExecuteSQL("DELETE FROM t");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 1.5, 'a')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, -2.5, 'b')");
        db.ExecuteSQL("INSERT INTO t VALUES (3, 0.5, NULL)");
        return db;
    }
}
