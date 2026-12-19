// <copyright file="CommonTableExpressionTests.cs" company="MPCoreDeveloper">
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
/// A statement with a WITH clause is answered as SQLite answers it: any number of common table expressions, with or without
/// a column list, quoted or MATERIALIZED, each a SELECT or a set operation, read by later CTEs and by the outer query, its
/// joins and its subqueries like tables; RECURSIVE ones iterate to a fixed point (UNION ends a cycle, a LIMIT in the CTE ends
/// the recursion). Only one recursive CTE with a column list over constants was read before, and anything else was refused.
/// `SELECT *` over a join on the same path returns each column once, and two unaliased scalar subqueries are two columns.
/// Each expected answer is SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'),
/// (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q'), on directory and single-file storage.
/// </summary>
public sealed class CommonTableExpressionTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public CommonTableExpressionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_CommonTableExpressionTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_CommonTableExpressionTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("WITH c AS (SELECT 1 AS x) SELECT x FROM c", ["1"]),
        ("WITH c(x) AS (SELECT 1) SELECT x FROM c", ["1"]),
        ("WITH \"c\"(\"x\") AS (SELECT 1) SELECT x FROM \"c\"", ["1"]),
        ("WITH c AS (SELECT id, name FROM a WHERE id > 1) SELECT name FROM c ORDER BY name", ["y", "z"]),
        ("WITH c AS (SELECT aid, COUNT(*) AS n FROM b GROUP BY aid) SELECT a.name, c.n FROM a JOIN c ON a.id = c.aid ORDER BY a.id", ["x|2", "y|1", "z|2"]),
        ("WITH x AS (SELECT 1 AS v), y AS (SELECT v + 1 AS v FROM x) SELECT v FROM y", ["2"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 5) SELECT n FROM r", ["1", "2", "3", "4", "5"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 5) SELECT SUM(n) FROM r", ["15"]),
        ("WITH c AS (SELECT id FROM a) SELECT COUNT(*) FROM c", ["3"]),
        ("WITH c AS (SELECT id FROM a) SELECT id FROM a WHERE id IN (SELECT id FROM c WHERE id < 3) ORDER BY id", ["1", "2"]),
        ("WITH c AS (SELECT id, name FROM a) SELECT * FROM c ORDER BY id DESC LIMIT 2", ["3|z", "2|y"]),
        ("WITH c AS (SELECT aid AS id FROM b UNION SELECT id FROM a) SELECT id FROM c ORDER BY id", ["1", "2", "3"]),
        ("WITH c AS (SELECT v FROM b WHERE aid = 1) SELECT upper(v) FROM c ORDER BY v", ["ORDER", "P"]),
        ("WITH c AS (SELECT id FROM a) SELECT c.id, b.v FROM c JOIN b ON c.id = b.aid WHERE b.v <> 'p' ORDER BY c.id, b.v", ["1|ORDER", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("WITH c AS MATERIALIZED (SELECT id FROM a) SELECT MAX(id) FROM c", ["3"]),
        ("WITH c AS (SELECT 'with' AS w) SELECT w FROM c", ["with"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION SELECT n % 3 + 1 FROM r) SELECT n FROM r ORDER BY n", ["1", "2", "3"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT 10 UNION ALL SELECT n + 1 FROM r WHERE n < 3 OR (n >= 10 AND n < 12)) SELECT n FROM r ORDER BY n", ["1", "2", "3", "10", "11", "12"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r LIMIT 4) SELECT n FROM r", ["1", "2", "3", "4"]),
        ("WITH RECURSIVE fib(a, b) AS (SELECT 0, 1 UNION ALL SELECT b, a + b FROM fib WHERE b < 30) SELECT a FROM fib ORDER BY a", ["0", "1", "1", "2", "3", "5", "8", "13", "21"]),
        ("WITH RECURSIVE chain(id, depth) AS (SELECT id, 0 FROM a WHERE id = 1 UNION ALL SELECT a.id, chain.depth + 1 FROM a JOIN chain ON a.id = chain.id + 1) SELECT id, depth FROM chain ORDER BY id", ["1|0", "2|1", "3|2"]),
        ("WITH x AS (SELECT id FROM a), y AS (SELECT id * 10 AS t FROM x WHERE id > 1) SELECT t FROM y ORDER BY t", ["20", "30"]),
        ("WITH a AS (SELECT 42 AS id) SELECT id FROM a", ["42"]),
        ("WITH c AS (SELECT id FROM a) SELECT c1.id, c2.id FROM c AS c1 JOIN c AS c2 ON c1.id + 1 = c2.id ORDER BY c1.id", ["1|2", "2|3"]),
        ("WITH e AS (SELECT id FROM a WHERE id > 99) SELECT a.id, e.id FROM a LEFT JOIN e ON a.id = e.id ORDER BY a.id", ["1|NULL", "2|NULL", "3|NULL"]),
        ("WITH c AS (SELECT id FROM a) SELECT id FROM c UNION SELECT aid FROM b ORDER BY 1", ["1", "2", "3"]),
        ("WITH c AS (SELECT aid, v FROM b) SELECT aid, COUNT(*) FROM c GROUP BY aid HAVING COUNT(*) > 1 ORDER BY aid", ["1|2", "3|2"]),
        ("WITH c AS (SELECT aid FROM b) SELECT DISTINCT aid FROM c ORDER BY aid", ["1", "2", "3"]),
        ("WITH c AS (SELECT \"count\"(*) AS n FROM b) SELECT n FROM c", ["5"]),
        ("WITH c(x, y) AS (SELECT id, name FROM a) SELECT y, x FROM c WHERE x = 2", ["y|2"]),
        ("WITH c AS (SELECT id FROM a) SELECT (SELECT MAX(id) FROM c), (SELECT COUNT(*) FROM c WHERE id > 1)", ["3|2"]),
        ("WITH c AS (SELECT id FROM a) SELECT id FROM a WHERE EXISTS (SELECT 1 FROM c WHERE c.id = a.id + 1) ORDER BY id", ["1", "2"]),
        ("WITH c AS (SELECT id, name FROM a ORDER BY id DESC LIMIT 2) SELECT name FROM c ORDER BY name", ["y", "z"]),
        ("WITH c AS (SELECT id FROM a) SELECT * FROM c JOIN b ON c.id = b.aid WHERE b.v = 'q'", ["3|3|q"]),

        // A recursive CTE with no end condition of its own is read only as far as the outer query's LIMIT needs, as
        // SQLite reads it lazily; an outer query that may need every row (ORDER BY, an aggregate, a join, a subquery)
        // still reads it in full.
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r) SELECT n FROM r LIMIT 5", ["1", "2", "3", "4", "5"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r) SELECT n FROM r LIMIT 3 OFFSET 4", ["5", "6", "7"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r) SELECT n * 10 AS t FROM r WHERE n % 3 = 0 LIMIT 4", ["30", "60", "90", "120"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r) SELECT * FROM r LIMIT 0", []),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r) SELECT n FROM r LIMIT 1", ["1"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n % 3 + 1 FROM r) SELECT DISTINCT n FROM r LIMIT 3", ["1", "2", "3"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r) SELECT CASE WHEN n > 2 THEN 'big' ELSE upper('s') END FROM r LIMIT 4", ["S", "S", "big", "big"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r) SELECT n FROM r WHERE n IN (2, 4, 6) LIMIT 2", ["2", "4"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT 10 UNION ALL SELECT n + 1 FROM r) SELECT n FROM r LIMIT 7", ["1", "10", "2", "11", "3", "12", "4"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION SELECT n + 1 FROM r) SELECT n FROM r LIMIT 4", ["1", "2", "3", "4"]),
        ("WITH x AS (SELECT 2 AS s), r(n) AS (SELECT s FROM x UNION ALL SELECT n * 2 FROM r) SELECT n FROM r LIMIT 5", ["2", "4", "8", "16", "32"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 3) SELECT n FROM r LIMIT 10", ["1", "2", "3"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 5) SELECT n FROM r ORDER BY n DESC LIMIT 2", ["5", "4"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 5) SELECT COUNT(*) FROM r LIMIT 1", ["5"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 5) SELECT n FROM r WHERE n > (SELECT COUNT(*) FROM r) - 2 LIMIT 3", ["4", "5"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r LIMIT 4) SELECT n FROM r LIMIT 10", ["1", "2", "3", "4"]),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 4) SELECT r.n, a.name FROM r JOIN a ON a.id = r.n LIMIT 2", ["1|x", "2|y"]),
        ("SELECT (SELECT MAX(id) FROM a), (SELECT COUNT(*) FROM a WHERE id > 1)", ["3|2"]),
        ("SELECT * FROM (SELECT id FROM a) AS c JOIN b ON c.id = b.aid WHERE b.v = 'q'", ["3|3|q"]),
        ("SELECT * FROM a JOIN b ON a.id = b.aid WHERE b.v = 'q' AND a.id IN (SELECT id FROM a)", ["3|z|3|q"]),
    ];

    public static TheoryData<string, string[], bool> StatementsOnBothStorages
    {
        get
        {
            var data = new TheoryData<string, string[], bool>();
            foreach (var singleFile in (bool[])[false, true])
            {
                foreach (var (sql, rows) in Statements)
                {
                    data.Add(sql, rows, singleFile);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(StatementsOnBothStorages))]
    public void ExecuteQuery_WithClause_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery(sql);

            Assert.Equal(expected, rows.Select(static r => string.Join("|", r.Values.Select(Text))));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// A WITH query through ExecuteSQL runs as a SELECT does there, its rows left unread, as in SQLite. It was refused as
    /// "Unsupported SQL statement: WITH C".
    /// </summary>
    [Theory]
    [InlineData("WITH c AS (SELECT 1 AS x) SELECT x FROM c", false)]
    [InlineData("WITH c AS (SELECT 1 AS x) SELECT x FROM c", true)]
    [InlineData("with c as (select id from a) select count(*) from c", false)]
    [InlineData("with c as (select id from a) select count(*) from c", true)]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r) SELECT n FROM r LIMIT 5", false)]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r) SELECT n FROM r LIMIT 5", true)]
    public void ExecuteSql_WithQuery_RunsAsASelectDoes(string sql, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL(sql);

            Assert.Equal(["1|x", "2|y", "3|z"], db.ExecuteQuery("SELECT id, name FROM a ORDER BY id").Select(static r => string.Join("|", r.Values.Select(Text))));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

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
