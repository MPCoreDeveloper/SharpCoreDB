// <copyright file="WithInSubqueryTests.cs" company="MPCoreDeveloper">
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
/// A WITH clause inside a subquery — a derived table, an IN subquery, a scalar subquery, an EXISTS subquery, a JOIN
/// source — runs the way SQLite runs it: the clause's CTEs are evaluated into the subquery's own scope, a nested CTE may
/// read the enclosing statement's CTEs, an inner CTE shadows an outer one of the same name without leaking after the
/// subquery, and a recursive CTE or a set operation inside the clause works. Each expected result is SQLite 3.49's over
/// a (1, 'x'), (2, 'y'), (3, 'z'), on directory and single-file storage.
/// </summary>
public sealed class WithInSubqueryTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public WithInSubqueryTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_WithInSubqueryTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_WithInSubqueryTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Expected)[] Queries =
    [
        ("SELECT x FROM (WITH c AS (SELECT 1 AS x) SELECT * FROM c)", ["1"]),
        ("SELECT id FROM a WHERE id IN (WITH c AS (SELECT 2 AS id) SELECT id FROM c)", ["2"]),
        ("SELECT (WITH c AS (SELECT 2 AS x) SELECT x FROM c) AS v", ["2"]),
        ("SELECT id FROM a WHERE EXISTS (WITH c AS (SELECT 1 AS v) SELECT v FROM c WHERE v = 1) ORDER BY id", ["1", "2", "3"]),
        ("SELECT id FROM a WHERE EXISTS (WITH c AS (SELECT 1 AS v) SELECT v FROM c WHERE v = 0)", []),
        ("WITH o AS (SELECT 2 AS v) SELECT x FROM (WITH i AS (SELECT v * 10 AS x FROM o) SELECT * FROM i)", ["20"]),
        ("WITH c AS (SELECT 1 AS x) SELECT x, (WITH c AS (SELECT 2 AS x) SELECT x FROM c) FROM c", ["1|2"]),
        ("SELECT COUNT(*) AS n FROM (WITH c AS (SELECT 1 AS x UNION ALL SELECT 2) SELECT * FROM c)", ["2"]),
        ("SELECT SUM(n) AS s FROM (WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 4) SELECT n FROM r)", ["10"]),
        ("SELECT COUNT(*) AS n FROM (SELECT x FROM (WITH c AS (SELECT 1 AS x) SELECT x FROM c) UNION ALL SELECT 2)", ["2"]),
        ("SELECT id, (WITH c(v) AS (SELECT id + 10) SELECT v FROM c) AS w FROM a ORDER BY id", ["1|11", "2|12", "3|13"]),
        ("SELECT id FROM a WHERE id > (WITH c AS (SELECT 1 AS v) SELECT v FROM c) ORDER BY id", ["2", "3"]),
        ("SELECT id, (SELECT id + 10) AS w FROM a ORDER BY id", ["1|11", "2|12", "3|13"]),
        ("SELECT COUNT(*) AS n FROM (WITH c AS (SELECT 1 AS x) SELECT x FROM c UNION ALL SELECT 2)", ["2"]),
        ("SELECT COUNT(*) AS n FROM (WITH a1 AS (SELECT 1 AS x), b1 AS (SELECT x + 1 AS y FROM a1) SELECT * FROM b1)", ["1"]),
        ("SELECT d.n FROM (WITH c AS (SELECT 2 AS x) SELECT x AS n FROM c) d", ["2"]),
    ];

    public static TheoryData<string, string[], bool> QueriesOnBothStorages
    {
        get
        {
            var data = new TheoryData<string, string[], bool>();
            foreach (var singleFile in (bool[])[false, true])
            {
                foreach (var (sql, expected) in Queries)
                {
                    data.Add(sql, expected, singleFile);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(QueriesOnBothStorages))]
    public void ExecuteQuery_WithInsideASubquery_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Assert.Equal(expected, Rows(db, sql));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_InsertSelectFromASubqueryWith_InsertsTheRows(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("INSERT INTO a (id, name) SELECT x, 'q' FROM (WITH c AS (SELECT 7 AS x) SELECT x FROM c)");

            Assert.Equal(["1|x", "2|y", "3|z", "7|q"], Rows(db, "SELECT id, name FROM a ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static IEnumerable<string> Rows(IDatabase db, string sql) =>
        db.ExecuteQuery(sql).Select(static r => string.Join("|", r.Values.Select(Text)));

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE a (id INTEGER, name TEXT)");
        db.ExecuteSQL("INSERT INTO a VALUES (1, 'x')");
        db.ExecuteSQL("INSERT INTO a VALUES (2, 'y')");
        db.ExecuteSQL("INSERT INTO a VALUES (3, 'z')");
        return db;
    }
}
