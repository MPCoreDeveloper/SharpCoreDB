// <copyright file="WithBeforeDmlTests.cs" company="MPCoreDeveloper">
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
/// A WITH clause before an INSERT, UPDATE or DELETE runs that statement with the CTEs in scope, as SQLite does: the
/// statement's subqueries read a CTE by name (before a table of the same name), a recursive CTE feeds the statement, and
/// the rows every match and value is computed from are read before the first write. Each expected table is SQLite 3.53's
/// after the statement over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'), (2, 'LIMIT 1'), (3, 'GROUP BY'),
/// (3, 'q'), on directory and single-file storage.
/// </summary>
public sealed class WithBeforeDmlTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public WithBeforeDmlTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_WithBeforeDmlTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_WithBeforeDmlTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly string[] BUnchanged = ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"];

    private static readonly (string Sql, string[] A, string[] B)[] Statements =
    [
        ("WITH c AS (SELECT id FROM a WHERE id > 1) DELETE FROM a WHERE id IN (SELECT id FROM c)", ["1|x"], BUnchanged),
        ("WITH c AS (SELECT 9 AS x) UPDATE a SET id = 9 WHERE id = 1", ["2|y", "3|z", "9|x"], BUnchanged),
        ("WITH c(i, n) AS (SELECT 7, 'q') INSERT INTO a (id, name) SELECT i, n FROM c", ["1|x", "2|y", "3|z", "7|q"], BUnchanged),
        ("WITH ids AS (SELECT aid FROM b WHERE v = 'p') UPDATE a SET name = 'w' WHERE id IN (SELECT aid FROM ids)", ["1|w", "2|y", "3|z"], BUnchanged),
        ("WITH m AS (SELECT aid, MAX(v) AS m FROM b GROUP BY aid) UPDATE a SET name = (SELECT m FROM m WHERE m.aid = a.id)", ["1|p", "2|LIMIT 1", "3|q"], BUnchanged),
        ("WITH RECURSIVE r(n) AS (SELECT 4 UNION ALL SELECT n + 1 FROM r WHERE n < 6) INSERT INTO a (id, name) SELECT n, 'r' FROM r", ["1|x", "2|y", "3|z", "4|r", "5|r", "6|r"], BUnchanged),
        ("WITH c AS (SELECT MAX(id) AS m FROM a) INSERT INTO b VALUES ((SELECT m FROM c), 'v')", ["1|x", "2|y", "3|z"], ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q", "3|v"]),
        ("WITH c AS (SELECT aid FROM b WHERE v = 'q') DELETE FROM a WHERE id IN (SELECT aid FROM c) AND name <> 'y'", ["1|x", "2|y"], BUnchanged),
        ("WITH c AS (SELECT id, name FROM a WHERE id > 1) INSERT INTO a (id, name) SELECT id + 10, name FROM c", ["1|x", "2|y", "3|z", "12|y", "13|z"], BUnchanged),
        ("WITH c AS (SELECT 8 AS id) DELETE FROM a WHERE id = (SELECT id FROM c)", ["1|x", "2|y", "3|z"], BUnchanged),
        ("WITH c AS (SELECT aid FROM b) DELETE FROM a WHERE id IN (SELECT aid FROM c)", [], BUnchanged),
        ("WITH c AS (SELECT COUNT(*) AS n FROM b) UPDATE a SET name = (SELECT n FROM c) WHERE id = 1", ["1|5", "2|y", "3|z"], BUnchanged),
        ("WITH c AS (SELECT id FROM a WHERE id = 1) UPDATE a SET id = 4 WHERE id IN (SELECT id FROM c)", ["2|y", "3|z", "4|x"], BUnchanged),
        ("WITH c AS (SELECT v FROM b WHERE aid = 1 ORDER BY v LIMIT 1) UPDATE a SET name = (SELECT v FROM c) WHERE id = 1", ["1|ORDER", "2|y", "3|z"], BUnchanged),
        ("WITH c AS (SELECT aid FROM b WHERE v = 'none') DELETE FROM a WHERE id IN (SELECT aid FROM c)", ["1|x", "2|y", "3|z"], BUnchanged),
        ("WITH c AS (SELECT aid, COUNT(*) AS n FROM b GROUP BY aid) UPDATE a SET name = 'x' || (SELECT n FROM c WHERE c.aid = a.id) WHERE id IN (SELECT aid FROM c)", ["1|x2", "2|x1", "3|x2"], BUnchanged),
        ("WITH c AS (SELECT id FROM a) UPDATE a SET name = 'u' WHERE id IN (SELECT id FROM c)", ["1|u", "2|u", "3|u"], BUnchanged),
        ("with c as (select id from a where id < 3) delete from a where id in (select id from c)", ["3|z"], BUnchanged),
        ("WITH c AS (SELECT id FROM a WHERE id > 99) INSERT INTO a (id, name) SELECT id, 'n' FROM c", ["1|x", "2|y", "3|z"], BUnchanged),
        // Issue #917 (the reporter's real-server finding 3): a WITH before UPDATE … FROM cte rewrites the FROM the way
        // the plain statement does — without it the FROM was still in the UPDATE and a.id = c.aid came back as an
        // unknown column (or, on another layout, updated nothing).
        ("WITH c AS (SELECT aid FROM b WHERE v = 'p') UPDATE a SET name = 'w' FROM c WHERE a.id = c.aid", ["1|w", "2|y", "3|z"], BUnchanged),
        ("WITH c AS (SELECT 2 AS id, 'f' AS n) UPDATE a SET name = c.n FROM c WHERE a.id = c.id", ["1|x", "2|f", "3|z"], BUnchanged),
        ("WITH c AS (SELECT aid FROM b WHERE v = 'p' ORDER BY aid LIMIT 1) UPDATE a SET name = 'lim' FROM c WHERE a.id = c.aid", ["1|lim", "2|y", "3|z"], BUnchanged),
        ("WITH c AS (SELECT aid FROM b WHERE aid = 2) UPDATE a SET name = 's' FROM c WHERE a.id = c.aid RETURNING a.id", ["1|x", "2|s", "3|z"], BUnchanged),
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
    public void ExecuteSql_WithBeforeDml_LeavesTheTablesAsSqlite(string sql, string[] expectedA, string[] expectedB, bool singleFile)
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
    public void ExecuteQuery_WithBeforeDeleteReturning_ReturnsTheDeletedRows(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery("WITH c AS (SELECT 1 AS id) DELETE FROM a WHERE id IN (SELECT id FROM c) RETURNING id, name");

            Assert.Equal(["1|x"], rows.Select(static r => string.Join("|", r.Values.Select(Text))));
            Assert.Equal(["2|y", "3|z"], Rows(db, "SELECT id, name FROM a ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_WithBeforeInsertReturning_ReturnsTheInsertedRow(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery("WITH c(i, n) AS (SELECT 7, 'q') INSERT INTO a (id, name) SELECT i, n FROM c RETURNING id, name");

            Assert.Equal(["7|q"], rows.Select(static r => string.Join("|", r.Values.Select(Text))));
            Assert.Equal(["1|x", "2|y", "3|z", "7|q"], Rows(db, "SELECT id, name FROM a ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_WithBeforeUpdate_ChangesTheRowsAsSqlite(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery("WITH c AS (SELECT 9 AS x) UPDATE a SET id = 9 WHERE id = 1");

            Assert.Empty(rows);
            Assert.Equal(["2|y", "3|z", "9|x"], Rows(db, "SELECT id, name FROM a ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_WithBeforeDmlWithParameter_IsBound(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL(
                "WITH c AS (SELECT 7 AS i) INSERT INTO a (id, name) SELECT i, @n FROM c",
                new Dictionary<string, object?> { ["@n"] = "q" });

            Assert.Equal(["1|x", "2|y", "3|z", "7|q"], Rows(db, "SELECT id, name FROM a ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_WithBeforeInsertWhoseSourceIsAWith_InsertsFromTheCte(bool singleFile)
    {
        // The INSERT's source is a WITH of its own: the CTE of the clause before the INSERT is in scope for it.
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("WITH c AS (SELECT 5 AS i) INSERT INTO a (id, name) WITH d AS (SELECT i, 'n' AS n FROM c) SELECT i, n FROM d");

            Assert.Equal(["1|x", "2|y", "3|z", "5|n"], Rows(db, "SELECT id, name FROM a ORDER BY id"));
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
