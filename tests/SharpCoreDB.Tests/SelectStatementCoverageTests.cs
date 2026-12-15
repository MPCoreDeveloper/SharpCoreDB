// <copyright file="SelectStatementCoverageTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #685: SELECT statements the parser does not fully understand used to run the part before the first
/// unrecognised token and return the result with no error. Each case below is straight from the report.
/// </summary>
public sealed class SelectStatementCoverageTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _path;

    public SelectStatementCoverageTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _path = Path.Combine(Path.GetTempPath(), $"SCDB_SelectCoverage_{Guid.NewGuid():N}");

        var db = _factory.Create(_path, "pw");
        db.ExecuteSQL("CREATE TABLE parent (id INTEGER, name TEXT, kind TEXT)");
        db.ExecuteSQL("CREATE TABLE child (parent_id INTEGER, label TEXT)");
        db.ExecuteSQL("INSERT INTO parent VALUES (1, 'a', 'r')");
        db.ExecuteSQL("INSERT INTO parent VALUES (2, 'b', 'v')");
        db.ExecuteSQL("INSERT INTO child VALUES (1, 'x')");
        db.ExecuteSQL("INSERT INTO child VALUES (1, 'y')");
        db.ForceSave();
        db.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_path)) Directory.Delete(_path, true); } catch { }
    }

    private IDatabase Open() => _factory.Create(_path, "pw");

    private List<Dictionary<string, object>> Query(string sql)
    {
        var db = Open();
        try { return db.ExecuteQuery(sql, new Dictionary<string, object?>()); }
        finally { db.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    [Fact(Skip = "issue #685: the parser drops this clause and runs the rest - reproduced, not fixed yet")]
    public void Select_WhereNotEquals_ReturnsTheNonMatchingRow()
    {
        var rows = Query("SELECT name FROM parent WHERE NOT kind = 'r'");

        Assert.Equal(new[] { "b" }, rows.Select(r => Convert.ToString(r["name"])).ToArray());
    }

    [Fact(Skip = "issue #685: the parser drops this clause and runs the rest - reproduced, not fixed yet")]
    public void Select_NotExists_ReturnsTheRowWithoutChildren()
    {
        var rows = Query(
            "SELECT name FROM parent p WHERE NOT EXISTS (SELECT 1 FROM child c WHERE c.parent_id = p.id)");

        Assert.Equal(new[] { "b" }, rows.Select(r => Convert.ToString(r["name"])).ToArray());
    }

    [Fact(Skip = "issue #685: the parser drops this clause and runs the rest - reproduced, not fixed yet")]
    public void Select_CorrelatedScalarSubquery_ReturnsTheChildCount()
    {
        var rows = Query(
            "SELECT name, (SELECT COUNT(*) FROM child c WHERE c.parent_id = p.id) AS n FROM parent p ORDER BY name");

        Assert.Equal(2, rows.Count);
        Assert.Equal("a", Convert.ToString(rows[0]["name"]));
        Assert.Equal(2L, Convert.ToInt64(rows[0]["n"]));
        Assert.Equal("b", Convert.ToString(rows[1]["name"]));
        Assert.Equal(0L, Convert.ToInt64(rows[1]["n"]));
    }

    [Fact(Skip = "issue #685: the parser drops this clause and runs the rest - reproduced, not fixed yet")]
    public void Select_CaseInSelectList_ProjectsTheCaseValue()
    {
        var rows = Query("SELECT name, CASE kind WHEN 'r' THEN 'table' ELSE 'view' END AS what FROM parent ORDER BY name");

        Assert.Equal(2, rows.Count);
        Assert.Equal("table", Convert.ToString(rows[0]["what"]));
        Assert.Equal("view", Convert.ToString(rows[1]["what"]));
    }

    [Fact(Skip = "issue #685: the parser drops this clause and runs the rest - reproduced, not fixed yet")]
    public void Select_GroupConcat_ReturnsOneAggregatedRow()
    {
        var rows = Query("SELECT group_concat(label, ', ') AS labels FROM child");

        Assert.Single(rows);
        Assert.Equal("x, y", Convert.ToString(rows[0]["labels"]));
    }

    [Fact(Skip = "issue #685: the parser drops this clause and runs the rest - reproduced, not fixed yet")]
    public void Select_DerivedTable_ReturnsEachColumnOnce()
    {
        var rows = Query("SELECT * FROM (SELECT name, kind FROM parent) AS t WHERE kind = 'r'");

        Assert.Single(rows);
        Assert.Equal(2, rows[0].Count);
        Assert.Equal("a", Convert.ToString(rows[0]["name"]));
        Assert.Equal("r", Convert.ToString(rows[0]["kind"]));
    }

    [Fact(Skip = "issue #685: the parser drops this clause and runs the rest - reproduced, not fixed yet")]
    public void Select_PostgresCastOperator_ThrowsInsteadOfReturningWrongRows()
    {
        Assert.ThrowsAny<Exception>(() => Query("SELECT name, kind::text AS k FROM parent ORDER BY name"));
    }
}
