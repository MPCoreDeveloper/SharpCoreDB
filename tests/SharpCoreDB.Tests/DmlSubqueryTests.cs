// <copyright file="DmlSubqueryTests.cs" company="MPCoreDeveloper">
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
/// An UPDATE, DELETE or INSERT that holds a subquery is answered as SQLite answers it. The WHERE of an UPDATE or DELETE and
/// each SET value are evaluated per row by the AST evaluator, so <c>IN (SELECT …)</c>, <c>NOT IN</c>, <c>EXISTS</c>, a
/// scalar subquery in a comparison or a SET value, and a correlated subquery that reads the row being changed all work.
/// Before, <c>IN (SELECT …)</c> matched no row, <c>NOT IN</c> every row, and <c>SET name = (SELECT …)</c> stored the
/// subquery's text. <c>INSERT … SELECT</c> without a column list fills the table's columns by position, <c>INSERT … WITH</c>
/// inserts, and a subquery among VALUES is evaluated. Each expected table is SQLite 3.53's after the statement over a (1,
/// 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'), (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q'), on directory and
/// single-file storage.
/// </summary>
public sealed class DmlSubqueryTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public DmlSubqueryTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_DmlSubqueryTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_DmlSubqueryTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] A, string[] B)[] Statements =
    [
        ("DELETE FROM a WHERE id IN (SELECT aid FROM b WHERE v = 'p')", ["2|y", "3|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE id IN (SELECT aid FROM b)", [], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE id NOT IN (SELECT aid FROM b WHERE v = 'q')", ["3|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE id = (SELECT MAX(aid) FROM b)", ["1|x", "2|y"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE EXISTS (SELECT 1 FROM b WHERE b.aid = a.id AND b.v = 'q')", ["1|x", "2|y"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE id IN (SELECT 2)", ["1|x", "3|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE id IN (SELECT id FROM a WHERE id > 1)", ["1|x"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET name = 'w' WHERE id IN (SELECT aid FROM b WHERE v = 'p')", ["1|w", "2|y", "3|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET name = (SELECT MAX(v) FROM b)", ["1|q", "2|q", "3|q"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET name = (SELECT v FROM b WHERE b.aid = a.id ORDER BY v LIMIT 1)", ["1|ORDER", "2|LIMIT 1", "3|GROUP BY"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET id = (SELECT 9) WHERE id = 1", ["2|y", "3|z", "9|x"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET id = id + (SELECT COUNT(*) FROM b)", ["6|x", "7|y", "8|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET name = 'w' WHERE EXISTS (SELECT 1 FROM b WHERE b.aid = a.id AND b.v = 'p')", ["1|w", "2|y", "3|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("INSERT INTO a SELECT id + 10, name FROM a", ["1|x", "2|y", "3|z", "11|x", "12|y", "13|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("INSERT INTO a (id, name) SELECT aid, v FROM b WHERE v = 'q'", ["1|x", "2|y", "3|q", "3|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("INSERT INTO a (id, name) SELECT 7, 'q'", ["1|x", "2|y", "3|z", "7|q"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("INSERT INTO a (id, name) SELECT aid, v FROM b UNION SELECT 9, 'n'", ["1|ORDER", "1|p", "1|x", "2|LIMIT 1", "2|y", "3|GROUP BY", "3|q", "3|z", "9|n"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("INSERT INTO b VALUES ((SELECT MAX(id) FROM a), 'v')", ["1|x", "2|y", "3|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q", "3|v"]),
        ("INSERT INTO a (id, name) WITH c(i, n) AS (SELECT 7, 'q') SELECT i, n FROM c", ["1|x", "2|y", "3|z", "7|q"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("INSERT INTO a WITH c AS (SELECT id + 10 AS id, name FROM a) SELECT id, name FROM c", ["1|x", "2|y", "3|z", "11|x", "12|y", "13|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("INSERT INTO a (id, name) WITH RECURSIVE r(n) AS (SELECT 4 UNION ALL SELECT n + 1 FROM r WHERE n < 6) SELECT n, 'r' FROM r", ["1|x", "2|y", "3|z", "4|r", "5|r", "6|r"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("INSERT INTO b VALUES ((SELECT MAX(id) FROM a), 'v'), (7, (SELECT name FROM a WHERE id = 2))", ["1|x", "2|y", "3|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q", "3|v", "7|y"]),
        ("INSERT INTO a SELECT 7, 'm'", ["1|x", "2|y", "3|z", "7|m"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("INSERT INTO a (name, id) SELECT v, aid + 100 FROM b WHERE v = 'q'", ["1|x", "2|y", "3|z", "103|q"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("INSERT INTO a SELECT aid, v FROM b WHERE aid = 2 UNION ALL SELECT 8, 'k'", ["1|x", "2|LIMIT 1", "2|y", "3|z", "8|k"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE id NOT IN (SELECT aid FROM b WHERE v = 'none')", [], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE id IN (SELECT aid FROM b WHERE v = 'none')", ["1|x", "2|y", "3|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET name = (SELECT v FROM b WHERE v = 'none')", ["1|NULL", "2|NULL", "3|NULL"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE NOT EXISTS (SELECT 1 FROM b WHERE b.aid = a.id AND b.v = 'p')", ["1|x"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET name = (SELECT COUNT(*) FROM b WHERE aid = id)", ["1|2", "2|1", "3|2"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET name = (SELECT COUNT(*) FROM b WHERE b.aid = a.id) WHERE id > 1", ["1|x", "2|1", "3|2"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET name = (SELECT MAX(x.v) FROM b AS x WHERE x.aid = a.id)", ["1|p", "2|LIMIT 1", "3|q"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET id = (SELECT COUNT(*) FROM a AS a2 WHERE a2.id < a.id)", ["0|x", "1|y", "2|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET id = id * 10 WHERE id IN (SELECT aid FROM b WHERE aid IN (SELECT id FROM a WHERE name <> 'x'))", ["1|x", "20|y", "30|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE id = (SELECT MIN(b.aid) FROM b JOIN a ON a.id = b.aid WHERE b.v = 'q')", ["1|x", "2|y"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE id IN (SELECT aid FROM b GROUP BY aid HAVING COUNT(*) > 1)", ["2|y"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE id > (SELECT AVG(aid) FROM b)", ["1|x", "2|y"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET name = CASE WHEN id IN (SELECT aid FROM b WHERE v = 'q') THEN 'Q' ELSE name END", ["1|x", "2|y", "3|Q"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET name = upper(name) || (SELECT COUNT(*) FROM b) WHERE id = 2", ["1|x", "2|Y5", "3|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET name = 'w', id = (SELECT MAX(aid) FROM b) + id WHERE name = 'x'", ["2|y", "3|z", "4|w"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE (SELECT COUNT(*) FROM b WHERE b.aid = a.id) = 1", ["1|x", "3|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE id IN (SELECT aid FROM b ORDER BY aid DESC LIMIT 1)", ["1|x", "2|y"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE id IN (SELECT aid FROM b) AND name <> 'y'", ["2|y"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE id IN (SELECT aid FROM b WHERE v = 'p') OR name = 'z'", ["2|y"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM b WHERE v = 'select'", ["1|x", "2|y", "3|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE b SET v = 'SELECT' WHERE aid = 2", ["1|x", "2|y", "3|z"], ["1|ORDER", "1|p", "2|SELECT", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE \"id\" IN (SELECT \"aid\" FROM \"b\" WHERE \"v\" = 'p')", ["2|y", "3|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("DELETE FROM a WHERE id IN (SELECT aid FROM b UNION SELECT 9)", [], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("UPDATE a SET name = (SELECT v FROM b WHERE b.aid = a.id AND v <> 'ORDER') WHERE EXISTS (SELECT 1 FROM b WHERE b.aid = a.id)", ["1|p", "2|LIMIT 1", "3|GROUP BY"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
    ];

    public static TheoryData<string, string[], string[], bool> StatementsOnBothStorages
    {
        get
        {
            var data = new TheoryData<string, string[], string[], bool>();
            foreach (var singleFile in (bool[])[false, true])
            {
                foreach (var (sql, a, b) in Statements)
                {
                    data.Add(sql, a, b, singleFile);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(StatementsOnBothStorages))]
    public void ExecuteSql_DmlWithSubquery_LeavesTheTablesAsSqlite(string sql, string[] expectedA, string[] expectedB, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL(sql);

            Assert.Equal(expectedA, Rows(db, "SELECT id, name FROM a ORDER BY id, name"));
            Assert.Equal(expectedB, Rows(db, "SELECT aid, v FROM b ORDER BY aid, v"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_ParameterInDmlSubquery_IsBound(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("DELETE FROM a WHERE id IN (SELECT aid FROM b WHERE v = @v)", new Dictionary<string, object?> { ["@v"] = "q" });
            db.ExecuteSQL("UPDATE a SET name = (SELECT MAX(v) FROM b WHERE aid = @aid) WHERE id = @id", new Dictionary<string, object?> { ["@aid"] = 2, ["@id"] = 1 });

            Assert.Equal(["1|LIMIT 1", "2|y"], Rows(db, "SELECT id, name FROM a ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_DmlSubqueryOnTableWithPrimaryKey_ChangesTheMatchedRows(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE k (id INTEGER PRIMARY KEY, n INTEGER)");
            foreach (var id in (int[])[1, 2, 3, 4])
            {
                db.ExecuteSQL($"INSERT INTO k VALUES ({id}, 0)");
            }

            db.ExecuteSQL("UPDATE k SET n = (SELECT COUNT(*) FROM b WHERE b.aid = k.id) WHERE id IN (SELECT aid FROM b)");
            db.ExecuteSQL("DELETE FROM k WHERE NOT EXISTS (SELECT 1 FROM b WHERE b.aid = k.id)");

            Assert.Equal(["1|2", "2|1", "3|2"], Rows(db, "SELECT id, n FROM k ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_DeleteWithSubqueryReturning_ReturnsTheDeletedRows(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery("DELETE FROM a WHERE id IN (SELECT aid FROM b WHERE v = 'q') RETURNING id, name");

            Assert.Equal(["3|z"], rows.Select(static r => string.Join("|", r.Values.Select(Text))));
            Assert.Equal(["1|x", "2|y"], Rows(db, "SELECT id, name FROM a ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_UpdateWithSubqueryReturning_ReturnsUpdatedRows(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var returned = db.ExecuteQuery("UPDATE a SET name = (SELECT MAX(v) FROM b) RETURNING id");

            Assert.Equal(["1", "2", "3"], returned.Select(static row => Text(row["id"])));
            Assert.Equal(["1|q", "2|q", "3|q"], Rows(db, "SELECT id, name FROM a ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Two fixes on the SELECT path the DML evaluation shares: in a correlated subquery, a qualified name whose qualifier
    /// names nothing inside is the outer row's (an inner row read <c>FROM a AS a2</c> also carried <c>a.id</c>, which hid
    /// the outer one), and a scalar subquery or CASE may be a comparison operand (it was refused).
    /// </summary>
    [Theory]
    [InlineData("SELECT id, (SELECT COUNT(*) FROM a AS a2 WHERE a2.id < a.id) FROM a ORDER BY id", new[] { "1|0", "2|1", "3|2" }, false)]
    [InlineData("SELECT id, (SELECT COUNT(*) FROM a AS a2 WHERE a2.id < a.id) FROM a ORDER BY id", new[] { "1|0", "2|1", "3|2" }, true)]
    [InlineData("SELECT id FROM a WHERE id = (SELECT MAX(aid) FROM b)", new[] { "3" }, false)]
    [InlineData("SELECT id FROM a WHERE id = (SELECT MAX(aid) FROM b)", new[] { "3" }, true)]
    [InlineData("SELECT id FROM a WHERE CASE WHEN id % 2 = 1 THEN 1 ELSE 0 END = 1 ORDER BY id", new[] { "1", "3" }, false)]
    [InlineData("SELECT id FROM a WHERE CASE WHEN id % 2 = 1 THEN 1 ELSE 0 END = 1 ORDER BY id", new[] { "1", "3" }, true)]
    public void ExecuteQuery_SubqueryScopeAndOperands_AnswerAsSqlite(string sql, string[] expected, bool singleFile)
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
        db.ExecuteSQL("CREATE TABLE b (aid INTEGER, v TEXT)");
        db.ExecuteSQL("INSERT INTO b VALUES (1, 'ORDER')");
        db.ExecuteSQL("INSERT INTO b VALUES (1, 'p')");
        db.ExecuteSQL("INSERT INTO b VALUES (2, 'LIMIT 1')");
        db.ExecuteSQL("INSERT INTO b VALUES (3, 'GROUP BY')");
        db.ExecuteSQL("INSERT INTO b VALUES (3, 'q')");
        return db;
    }
}
