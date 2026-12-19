// <copyright file="CommonTableExpressionEdgeTests.cs" company="MPCoreDeveloper">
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
/// The refusals and parameters of a WITH clause: a column list of another length is refused as SQLite refuses it, a
/// recursion that never ends is refused once it passes the row limit unless the outer query's LIMIT ends it, WITH before
/// INSERT, UPDATE or DELETE runs that statement (see <see cref="WithBeforeDmlTests"/>), and a parameter in a CTE is bound.
/// </summary>
public sealed class CommonTableExpressionEdgeTests : IDisposable
{
    private readonly string _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_CteEdge_{Guid.NewGuid():N}");
    private readonly IDatabase _db;

    public CommonTableExpressionEdgeTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _db = factory.Create(_dirPath, "pw");
        _db.ExecuteSQL("CREATE TABLE a (id INTEGER, name TEXT)");
        _db.ExecuteSQL("INSERT INTO a VALUES (1, 'x')");
        _db.ExecuteSQL("INSERT INTO a VALUES (2, 'y')");
        _db.ExecuteSQL("INSERT INTO a VALUES (3, 'z')");
    }

    public void Dispose()
    {
        (_db as IDisposable)?.Dispose();
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    [Fact]
    public void ExecuteQuery_CteColumnListOfOtherLength_IsRefused()
    {
        var error = Assert.ThrowsAny<Exception>(() => _db.ExecuteQuery("WITH c(x) AS (SELECT id, name FROM a) SELECT x FROM c"));

        Assert.Contains("table c has 2 values for 1 columns", Innermost(error).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecuteQuery_UnboundedRecursiveCte_IsRefused()
    {
        // Two recursive arms double the rows at each step, so the limit is passed in about 20 steps.
        var error = Assert.ThrowsAny<Exception>(() => _db.ExecuteQuery(
            "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n FROM r UNION ALL SELECT n FROM r) SELECT COUNT(*) FROM r"));

        Assert.Contains("produced more than", Innermost(error).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecuteQuery_UnboundedRecursiveCteUnderOrderBy_IsRefused()
    {
        // The outer LIMIT cannot end the recursion: ORDER BY needs every row. SQLite never finishes this statement.
        var error = Assert.ThrowsAny<Exception>(() => _db.ExecuteQuery(
            "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r UNION ALL SELECT n + 1 FROM r) SELECT n FROM r ORDER BY n LIMIT 3"));

        Assert.Contains("produced more than", Innermost(error).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecuteQuery_UnboundedRecursiveCteUnderOuterLimit_StopsAtTheOuterLimit()
    {
        // Two recursive arms double the rows at each step: read in full, this passes the row limit in about 20 steps.
        var rows = _db.ExecuteQuery(
            "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r UNION ALL SELECT n + 1 FROM r) SELECT n FROM r LIMIT 3");

        Assert.Equal([1L, 2L, 2L], rows.Select(static r => Convert.ToInt64(r["n"], CultureInfo.InvariantCulture)));
    }

    [Theory]
    [InlineData("WITH c AS (SELECT id FROM a WHERE id > 1) DELETE FROM a WHERE id IN (SELECT id FROM c)", "1")]
    [InlineData("WITH c AS (SELECT 9 AS x) UPDATE a SET id = 9 WHERE id = 1", "2,3,9")]
    [InlineData("WITH c(i, n) AS (SELECT 7, 'q') INSERT INTO a (id, name) SELECT i, n FROM c", "1,2,3,7")]
    public void ExecuteSql_WithBeforeDml_RunsAsSqlite(string sql, string expectedIds)
    {
        _db.ExecuteSQL(sql);

        var ids = _db.ExecuteQuery("SELECT id FROM a ORDER BY id")
            .Select(static r => Convert.ToInt64(r["id"], CultureInfo.InvariantCulture));
        Assert.Equal(expectedIds, string.Join(",", ids));
    }

    [Fact]
    public void ExecuteQuery_RecursiveCteWithLimit_StopsAtTheLimit()
    {
        var rows = _db.ExecuteQuery("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r LIMIT 4) SELECT SUM(n) AS s FROM r");

        Assert.Equal(10L, Convert.ToInt64(Assert.Single(rows)["s"], CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ExecuteQuery_ParameterInCte_IsBound()
    {
        var rows = _db.ExecuteQuery(
            "WITH c AS (SELECT id FROM a WHERE id > @min) SELECT COUNT(*) AS n FROM c",
            new Dictionary<string, object?> { ["@min"] = 1 });

        Assert.Equal(2L, Convert.ToInt64(Assert.Single(rows)["n"], CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ExecuteQuery_TwoUnaliasedScalarSubqueries_AreTwoColumns()
    {
        var row = Assert.Single(_db.ExecuteQuery("SELECT (SELECT MAX(id) FROM a), (SELECT COUNT(*) FROM a WHERE id > 1)"));

        Assert.Equal(2, row.Count);
        Assert.Equal(3L, Convert.ToInt64(row["(SELECT MAX(id) FROM a)"], CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ExecuteQuery_SelfReferenceWithoutRecursive_IsRecursive()
    {
        var rows = _db.ExecuteQuery("WITH r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 3) SELECT n FROM r");

        Assert.Equal(3, rows.Count);
    }

    [Fact]
    public void ExecuteQuery_CteReadingItselfWithoutUnion_IsRefusedAsCircular()
    {
        var error = Assert.ThrowsAny<Exception>(() => _db.ExecuteQuery("WITH a AS (SELECT id FROM a WHERE id > 1) SELECT id FROM a"));

        Assert.Contains("circular reference: a", Innermost(error).Message, StringComparison.Ordinal);
    }

    private static Exception Innermost(Exception error)
    {
        while (error.InnerException is not null)
        {
            error = error.InnerException;
        }

        return error;
    }
}
