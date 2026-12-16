// <copyright file="AstSelectExpressionTests.cs" company="MPCoreDeveloper">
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
/// Arithmetic, concatenation and comparisons on the AST path: a statement with a subquery, a set operation or a typed
/// parameter. The AST parser read a select item as one operand and a comparison's sides as primaries, so <c>id + 1</c>,
/// <c>name || 'x'</c>, <c>-id</c>, <c>id = 1</c> as an item and <c>==</c> anywhere were syntax errors, and
/// <c>WHERE id + 1 = 2</c> failed. Each expected value is what SQLite 3.53 returns, and the string path (no subquery)
/// returns it too.
/// </summary>
public sealed class AstSelectExpressionTests : IDisposable
{
    private const string AstSuffix = " FROM t WHERE EXISTS (SELECT 1 FROM t) ORDER BY id";
    private const string StringSuffix = " FROM t ORDER BY id";

    private readonly IDatabase _db;
    private readonly string _dirPath;

    public AstSelectExpressionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AstExpr_{Guid.NewGuid():N}");
        _db = factory.Create(_dirPath, "pw");
        _db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
        _db.ExecuteSQL("INSERT INTO t VALUES (1, 'ab')");
        _db.ExecuteSQL("INSERT INTO t VALUES (3, NULL)");
        _db.ExecuteSQL("INSERT INTO t VALUES (7, 'Cd')");
    }

    public void Dispose()
    {
        (_db as IDisposable)?.Dispose();
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    /// <summary>The item and its value for the rows id 1, 3 (name NULL) and 7.</summary>
    public static TheoryData<string, object?[]> SqliteAnswers => new()
    {
        { "id + 1", [2L, 4L, 8L] },
        { "id * 2 - 1", [1L, 5L, 13L] },
        { "id / 2", [0L, 1L, 3L] },
        { "id % 2", [1L, 1L, 1L] },
        { "id + 0.5", [1.5, 3.5, 7.5] },
        { "-id", [-1L, -3L, -7L] },
        { "(id + 1) * 2", [4L, 8L, 16L] },
        { "1 + id * 2", [3L, 7L, 15L] },
        { "id = 1", [1L, 0L, 0L] },
        { "id == 1", [1L, 0L, 0L] },
        { "id <> 1", [0L, 1L, 1L] },
        { "id != 1", [0L, 1L, 1L] },
        { "id > 2", [0L, 1L, 1L] },
        { "id <= 3", [1L, 1L, 0L] },
        { "name = 'ab'", [1L, null, 0L] },
        { "name || 'x'", ["abx", null, "Cdx"] },
        { "upper(name) || '-' || id", ["AB-1", null, "CD-7"] },
        { "id + 1 > 3", [0L, 1L, 1L] },
    };

    [Theory]
    [MemberData(nameof(SqliteAnswers))]
    public void ExecuteQuery_ExpressionItemOnAstPath_AnswersAsSqlite(string item, object?[] expected)
        => AssertColumn(expected, _db.ExecuteQuery($"SELECT {item} AS v{AstSuffix}"), "v");

    [Theory]
    [MemberData(nameof(SqliteAnswers))]
    public void ExecuteQuery_ExpressionItemOnStringPath_AnswersTheSame(string item, object?[] expected)
        => AssertColumn(expected, _db.ExecuteQuery($"SELECT {item} AS v{StringSuffix}"), "v");

    [Fact]
    public void ExecuteQuery_UnaliasedExpressionOnAstPath_IsNamedAsWritten()
    {
        var rows = _db.ExecuteQuery($"SELECT id, id + 1{AstSuffix}");

        Assert.All(rows, static r => Assert.Equal(["id", "id + 1"], r.Keys));
        AssertColumn([2L, 4L, 8L], rows, "id + 1");
    }

    [Theory]
    [InlineData("id == 1", new long[] { 1 })]
    [InlineData("id + 1 = 2", new long[] { 1 })]
    [InlineData("(id * 2) > 5", new long[] { 3, 7 })]
    [InlineData("id * 2 = id + 3", new long[] { 3 })]
    [InlineData("name || 'x' = 'abx'", new long[] { 1 })]
    public void ExecuteQuery_ExpressionInWhereOnAstPath_FiltersRows(string condition, long[] expected)
    {
        var rows = _db.ExecuteQuery($"SELECT id FROM t WHERE {condition} AND EXISTS (SELECT 1 FROM t) ORDER BY id");

        Assert.Equal(expected, rows.Select(static r => Convert.ToInt64(r["id"], CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void ExecuteQuery_PlainItemsOnAstPath_AreUnchanged()
    {
        var rows = _db.ExecuteQuery($"SELECT id, name AS n, upper(name) AS u, 'a-b' AS k{AstSuffix}");

        Assert.Equal(["id", "n", "u", "k"], rows[0].Keys);
        Assert.Equal("AB", rows[0]["u"]);
        Assert.Equal("a-b", rows[0]["k"]);
    }

    private static void AssertColumn(object?[] expected, System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, object>> rows, string column)
    {
        Assert.Equal(expected.Length, rows.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            var actual = rows[i][column] is DBNull ? null : rows[i][column];
            switch (expected[i])
            {
                case null:
                    Assert.Null(actual);
                    break;
                case long l:
                    Assert.True(actual is long or int, $"row {i}: expected the integer {l}, got {actual} ({actual?.GetType().Name})");
                    Assert.Equal(l, Convert.ToInt64(actual, CultureInfo.InvariantCulture));
                    break;
                case double d:
                    Assert.True(actual is double, $"row {i}: expected the real {d}, got {actual} ({actual?.GetType().Name})");
                    Assert.Equal(d, (double)actual!, 12);
                    break;
                default:
                    Assert.Equal(expected[i], actual);
                    break;
            }
        }
    }
}
