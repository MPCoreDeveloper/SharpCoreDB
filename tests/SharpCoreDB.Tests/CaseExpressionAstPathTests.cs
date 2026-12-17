// <copyright file="CaseExpressionAstPathTests.cs" company="MPCoreDeveloper">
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
/// SQLite compatibility: CASE wherever the AST path reads an expression. A CASE (or a scalar subquery) in a WHERE comparison
/// was refused, an ORDER BY or GROUP BY CASE was a syntax error, a CASE item ended at END (so <c>CASE … END || '!'</c> was
/// refused) and every CASE item was named "(case)", a simple CASE matched a NULL operand, an aggregate inside a CASE was
/// read over one row, and SUM(CASE …) was refused.
/// Each expected answer is SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'),
/// (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q'), on directory and single-file storage.
/// </summary>
public sealed class CaseExpressionAstPathTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public CaseExpressionAstPathTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_CaseExpressionAstPathTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_CaseExpressionAstPathTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT id FROM a WHERE CASE WHEN id % 2 = 1 THEN 1 ELSE 0 END = 1 ORDER BY id", ["1", "3"]),
        ("SELECT id FROM a WHERE CASE name WHEN 'y' THEN 0 ELSE 1 END ORDER BY id", ["1", "3"]),
        ("SELECT id FROM a ORDER BY CASE WHEN name = 'y' THEN 0 ELSE 1 END, id", ["2", "1", "3"]),
        ("SELECT id FROM a ORDER BY CASE name WHEN 'z' THEN 0 WHEN 'x' THEN 1 ELSE 2 END DESC", ["2", "1", "3"]),
        ("SELECT CASE WHEN NULL THEN 1 ELSE 2 END, CASE NULL WHEN NULL THEN 1 ELSE 2 END, CASE 1 WHEN 1.0 THEN 'eq' END", ["2|2|eq"]),
        ("SELECT CASE WHEN 1 > 2 THEN 'a' WHEN 2 > 1 THEN 'b' END AS c", ["b"]),
        ("SELECT CASE 3 WHEN 1 THEN 'one' END", ["NULL"]),
        ("SELECT aid, CASE WHEN COUNT(*) > 1 THEN 'many' ELSE 'one' END FROM b GROUP BY aid ORDER BY aid", ["1|many", "2|one", "3|many"]),
        ("SELECT aid, CASE WHEN MAX(v) > 'p' THEN MAX(v) ELSE MIN(v) END AS m FROM b GROUP BY aid ORDER BY aid", ["1|ORDER", "2|LIMIT 1", "3|q"]),
        ("SELECT aid, SUM(CASE WHEN v LIKE '%R%' THEN 1 ELSE 0 END) AS r FROM b GROUP BY aid ORDER BY aid", ["1|1", "2|0", "3|1"]),
        ("SELECT CASE WHEN COUNT(*) > 3 THEN 'big' ELSE 'small' END FROM b", ["big"]),
        ("SELECT a.id, CASE WHEN b.v IS NULL THEN 'none' ELSE b.v END FROM a LEFT JOIN b ON a.id = b.aid AND b.v = 'p' ORDER BY a.id", ["1|p", "2|none", "3|none"]),
        ("SELECT id, CASE WHEN id IN (SELECT aid FROM b WHERE v = 'q') THEN 'q' ELSE '-' END FROM a ORDER BY id", ["1|-", "2|-", "3|q"]),
        ("SELECT id FROM a WHERE id > (SELECT COUNT(*) FROM b WHERE b.aid = a.id) OR CASE WHEN name = 'x' THEN 1 END = 1 ORDER BY id", ["1", "2", "3"]),
        ("SELECT id, CASE WHEN name = 'x' THEN 'X' END AS c FROM a ORDER BY c DESC, id", ["1|X", "2|NULL", "3|NULL"]),
        ("SELECT id FROM a WHERE (CASE WHEN id = 2 THEN 'two' ELSE 'other' END) = 'two'", ["2"]),
        ("SELECT id, CASE WHEN id = 1 THEN 'a' WHEN id = 2 THEN 'b' ELSE 'c' END || '!' FROM a ORDER BY id", ["1|a!", "2|b!", "3|c!"]),
        ("SELECT aid, COUNT(*) FROM b GROUP BY aid HAVING CASE WHEN COUNT(*) > 1 THEN 1 ELSE 0 END = 1 ORDER BY aid", ["1|2", "3|2"]),
        ("SELECT CASE WHEN aid > 1 THEN 'hi' ELSE 'lo' END, COUNT(*) FROM b GROUP BY CASE WHEN aid > 1 THEN 'hi' ELSE 'lo' END ORDER BY 1", ["hi|3", "lo|2"]),
        ("SELECT a.id, b.v FROM a JOIN b ON a.id = b.aid WHERE CASE WHEN b.v = 'p' THEN 1 ELSE 0 END = 1", ["1|p"]),
        ("SELECT id FROM a WHERE name = 'case' OR name = 'my case' OR id = 2", ["2"]),
        ("SELECT id, 'a case' AS t FROM a WHERE id = 1", ["1|a case"]),
        ("SELECT aid, COUNT(*) FROM b GROUP BY aid ORDER BY CASE WHEN COUNT(*) > 1 THEN 0 ELSE 1 END, aid", ["1|2", "3|2", "2|1"]),
        ("SELECT COUNT(*) + 1, MAX(id) * 2 FROM a", ["4|6"]),
        ("SELECT SUM(CASE WHEN id > 1 THEN id END), COUNT(CASE WHEN id > 5 THEN 1 END), AVG(CASE id WHEN 1 THEN 10 ELSE 0 END) FROM a", ["5|0|3.3333333333333335"]),
        ("SELECT CASE WHEN COUNT(*) = 0 THEN 'empty' ELSE 'some' END FROM a WHERE id > 10", ["empty"]),
        ("SELECT id, CASE WHEN id = 1 THEN 'one' WHEN id = 2 THEN CASE WHEN name = 'y' THEN 'two-y' END ELSE 'many' END AS c FROM a ORDER BY id", ["1|one", "2|two-y", "3|many"]),
        ("SELECT id FROM a WHERE NOT CASE WHEN id = 2 THEN 1 ELSE 0 END ORDER BY id", ["1", "3"]),
        ("SELECT id FROM a WHERE NOT CASE WHEN id = 2 THEN NULL ELSE 0 END ORDER BY id", ["1", "3"]),
        ("SELECT id FROM a WHERE iif(id > 1, 1, 0) ORDER BY id", ["2", "3"]),
        ("SELECT id FROM a ORDER BY CASE WHEN id = 2 THEN NULL ELSE id END DESC", ["3", "1", "2"]),
        ("SELECT id, CASE WHEN name LIKE 'x%' THEN 'L' WHEN name IN ('y') THEN 'I' WHEN name IS NULL THEN 'N' ELSE '-' END FROM a ORDER BY id", ["1|L", "2|I", "3|-"]),
        ("SELECT id FROM a WHERE id IN (SELECT CASE WHEN aid = 3 THEN 1 ELSE aid END FROM b) ORDER BY id", ["1", "2"]),
        ("SELECT x.k, COUNT(*) FROM (SELECT CASE WHEN aid = 1 THEN 'one' ELSE 'other' END AS k FROM b) x GROUP BY x.k ORDER BY x.k", ["one|2", "other|3"]),
        ("SELECT CASE WHEN aid > 1 THEN 'hi' ELSE 'lo' END AS s, COUNT(*) FROM b GROUP BY 1 ORDER BY 1", ["hi|3", "lo|2"]),
        ("SELECT a.id % 2, COUNT(*) FROM a JOIN b ON a.id = b.aid GROUP BY a.id % 2 ORDER BY 1", ["0|1", "1|4"]),
        ("SELECT upper(b.v), COUNT(*) FROM a JOIN b ON a.id = b.aid GROUP BY upper(b.v) HAVING COUNT(*) >= 1 ORDER BY 1", ["GROUP BY|1", "LIMIT 1|1", "ORDER|1", "P|1", "Q|1"]),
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
    public void ExecuteQuery_CaseExpression_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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
