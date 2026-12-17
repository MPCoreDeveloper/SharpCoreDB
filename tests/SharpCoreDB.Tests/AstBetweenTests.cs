// <copyright file="AstBetweenTests.cs" company="MPCoreDeveloper">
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
/// <c>BETWEEN</c> on the AST path, the one a statement with a subquery takes. The AST parser had no BETWEEN, so
/// <c>WHERE id BETWEEN 2 AND 7</c> next to a subquery failed with "Unexpected trailing content". It is read as SQLite
/// defines it, <c>x &gt;= a AND x &lt;= b</c>, which needs a comparison with NULL to be unknown: the AST compared NULL
/// as the lowest value, so <c>id &gt;= NULL</c> and <c>id &lt;&gt; NULL</c> kept every row. Each expected answer is
/// SQLite 3.53's over the rows (1, 'ab', 1.5), (3, NULL, NULL) and (7, 'Cd', 2.0).
/// </summary>
public sealed class AstBetweenTests : IDisposable
{
    private const string Subquery = " AND EXISTS (SELECT 1 FROM t)";

    private readonly IDatabase _db;
    private readonly string _dirPath;

    public AstBetweenTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AstBetween_{Guid.NewGuid():N}");
        _db = factory.Create(_dirPath, "pw");
        _db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT, score REAL)");
        _db.ExecuteSQL("INSERT INTO t VALUES (1, 'ab', 1.5)");
        _db.ExecuteSQL("INSERT INTO t VALUES (3, NULL, NULL)");
        _db.ExecuteSQL("INSERT INTO t VALUES (7, 'Cd', 2.0)");
        _db.ExecuteSQL("CREATE TABLE u (uid INTEGER, tid INTEGER)");
        _db.ExecuteSQL("INSERT INTO u VALUES (10, 1)");
        _db.ExecuteSQL("INSERT INTO u VALUES (20, 7)");
    }

    public void Dispose()
    {
        (_db as IDisposable)?.Dispose();
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    [Theory]
    [InlineData("id BETWEEN 2 AND 7", new long[] { 3, 7 })]
    [InlineData("id BETWEEN 3 AND 3", new long[] { 3 })]
    [InlineData("id BETWEEN 7 AND 2", new long[] { })]
    [InlineData("id NOT BETWEEN 2 AND 5", new long[] { 1, 7 })]
    [InlineData("NOT id BETWEEN 2 AND 5", new long[] { 1, 7 })]
    [InlineData("name BETWEEN 'a' AND 'b'", new long[] { 1 })]
    [InlineData("name NOT BETWEEN 'a' AND 'b'", new long[] { 7 })]
    [InlineData("score BETWEEN 1 AND 1.5", new long[] { 1 })]
    [InlineData("score NOT BETWEEN 0 AND 1", new long[] { 1, 7 })]
    [InlineData("id BETWEEN 1 + 1 AND 2 * 3", new long[] { 3 })]
    [InlineData("id BETWEEN 2 AND 7 AND name IS NOT NULL", new long[] { 7 })]
    [InlineData("id BETWEEN 2 AND 5 OR id = 1", new long[] { 1, 3 })]
    [InlineData("id BETWEEN NULL AND 5", new long[] { })]
    [InlineData("id BETWEEN 5 AND NULL", new long[] { })]
    [InlineData("id NOT BETWEEN 5 AND NULL", new long[] { 1, 3 })]
    [InlineData("id NOT BETWEEN NULL AND 5", new long[] { 7 })]
    [InlineData("id BETWEEN (SELECT MIN(tid) FROM u) + 1 AND 7", new long[] { 3, 7 })]
    public void ExecuteQuery_BetweenOnAstPath_FiltersAsSqlite(string condition, long[] expected)
        => AssertIds(expected, $"SELECT id FROM t WHERE {condition}{Subquery} ORDER BY id");

    [Theory]
    [InlineData("id >= NULL", new long[] { })]
    [InlineData("id <= NULL", new long[] { })]
    [InlineData("id <> NULL", new long[] { })]
    [InlineData("id = NULL", new long[] { })]
    [InlineData("name <> 'ab'", new long[] { 7 })]
    [InlineData("name NOT LIKE 'a%'", new long[] { 7 })]
    [InlineData("name IS NULL", new long[] { 3 })]
    [InlineData("name IS NOT NULL", new long[] { 1, 7 })]
    public void ExecuteQuery_ComparisonWithNullOnAstPath_IsUnknown(string condition, long[] expected)
        => AssertIds(expected, $"SELECT id FROM t WHERE {condition}{Subquery} ORDER BY id");

    [Fact]
    public void ExecuteQuery_BetweenInsideSubquery_FiltersTheInnerRows()
        => AssertIds([7], "SELECT id FROM t WHERE EXISTS (SELECT 1 FROM u WHERE u.tid = t.id AND u.uid BETWEEN 15 AND 25) ORDER BY id");

    [Fact]
    public void ExecuteQuery_BetweenInCaseOnAstPath_PicksTheArm()
    {
        var rows = _db.ExecuteQuery($"SELECT id, CASE WHEN id BETWEEN 2 AND 5 THEN 'mid' ELSE 'out' END AS b FROM t WHERE id > 0{Subquery} ORDER BY id");

        Assert.Equal(["out", "mid", "out"], rows.Select(static r => r["b"]));
    }

    private void AssertIds(long[] expected, string sql)
    {
        var rows = _db.ExecuteQuery(sql);

        Assert.Equal(expected, rows.Select(static r => Convert.ToInt64(r["id"], CultureInfo.InvariantCulture)));
    }
}
