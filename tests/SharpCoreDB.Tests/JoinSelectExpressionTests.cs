// <copyright file="JoinSelectExpressionTests.cs" company="MPCoreDeveloper">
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
/// The select list of a join answers as SQLite does, on directory and single-file storage. The join path split the list
/// at every comma and looked every item up as a column: a computed item (<c>a.id + b.aid</c>, <c>upper(b.v)</c>,
/// <c>min(a.id, b.aid)</c>) answered NULL, one starting with a string literal or a minus sign answered its own text,
/// <c>a.*</c> and a double-quoted alias matched no column, and SELECT DISTINCT removed nothing. Each expected answer is
/// SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'), (2, 'LIMIT 1'), (3, 'GROUP BY'),
/// (3, 'q').
/// </summary>
public sealed class JoinSelectExpressionTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public JoinSelectExpressionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_JoinSelectExpression_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_JoinSelectExpression_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT a.id, 'sum(' || b.v FROM a JOIN b ON a.id = b.aid WHERE a.id = 2", ["2|sum(LIMIT 1"]),
        ("SELECT MIN(a.id, b.aid), MAX(a.id, 2) FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["3|3", "2|2", "1|2", "1|2", "3|3"]),
        ("SELECT a.id + b.aid AS s FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["6", "4", "2", "2", "6"]),
        ("SELECT a.name || '-' || b.v FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["z-GROUP BY", "y-LIMIT 1", "x-ORDER", "x-p", "z-q"]),
        ("SELECT UPPER(b.v), LENGTH(a.name) FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["GROUP BY|1", "LIMIT 1|1", "ORDER|1", "P|1", "Q|1"]),
        ("SELECT a.id * 10 AS x, b.v FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["30|GROUP BY", "20|LIMIT 1", "10|ORDER", "10|p", "30|q"]),
        ("SELECT a.id, b.v FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["3|GROUP BY", "2|LIMIT 1", "1|ORDER", "1|p", "3|q"]),
        ("SELECT a.*, b.v FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["3|z|GROUP BY", "2|y|LIMIT 1", "1|x|ORDER", "1|x|p", "3|z|q"]),
        ("SELECT * FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["3|z|3|GROUP BY", "2|y|2|LIMIT 1", "1|x|1|ORDER", "1|x|1|p", "3|z|3|q"]),
        ("SELECT a.id AS k, b.v AS w FROM a JOIN b ON a.id = b.aid ORDER BY w", ["3|GROUP BY", "2|LIMIT 1", "1|ORDER", "1|p", "3|q"]),
        ("SELECT CASE WHEN a.id > 1 THEN 'big' ELSE 'small' END, b.v FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["big|GROUP BY", "big|LIMIT 1", "small|ORDER", "small|p", "big|q"]),
        ("SELECT COALESCE(b.v, 'none'), a.id FROM a LEFT JOIN b ON a.id = b.aid AND b.v = 'p' ORDER BY a.id", ["p|1", "none|2", "none|3"]),
        ("SELECT a.id, a.id = b.aid, a.id > 1 FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["3|1|1", "2|1|1", "1|1|0", "1|1|0", "3|1|1"]),
        ("SELECT 1, 'x', NULL, a.id FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["1|x|NULL|3", "1|x|NULL|2", "1|x|NULL|1", "1|x|NULL|1", "1|x|NULL|3"]),
        ("SELECT a.id, SUBSTR(b.v, 1, 3) FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["3|GRO", "2|LIM", "1|ORD", "1|p", "3|q"]),
        ("SELECT x.id, y.v || '!' FROM a x JOIN b y ON x.id = y.aid ORDER BY y.v", ["3|GROUP BY!", "2|LIMIT 1!", "1|ORDER!", "1|p!", "3|q!"]),
        ("SELECT a.id, CAST(a.id AS TEXT) || b.v FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["3|3GROUP BY", "2|2LIMIT 1", "1|1ORDER", "1|1p", "3|3q"]),
        ("SELECT DISTINCT a.name FROM a JOIN b ON a.id = b.aid ORDER BY a.name", ["x", "y", "z"]),
        ("SELECT DISTINCT a.id % 2 FROM a JOIN b ON a.id = b.aid ORDER BY 1", ["0", "1"]),
        ("SELECT a.id, b.v FROM a JOIN b ON a.id = b.aid ORDER BY a.id DESC, b.v LIMIT 2", ["3|GROUP BY", "3|q"]),
        ("SELECT a.id - b.aid, -a.id FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["0|-3", "0|-2", "0|-1", "0|-1", "0|-3"]),
        ("SELECT a.id, b.v FROM a JOIN b ON a.id = b.aid ORDER BY LENGTH(b.v), b.v", ["1|p", "3|q", "1|ORDER", "2|LIMIT 1", "3|GROUP BY"]),
        ("SELECT a.id, IFNULL(NULL, b.v), ABS(-a.id), ROUND(a.id / 2.0, 1) FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["3|GROUP BY|3|1.5", "2|LIMIT 1|2|1", "1|ORDER|1|0.5", "1|p|1|0.5", "3|q|3|1.5"]),
        ("SELECT a.id, -5, +2, 1.5, 'it''s', NULL FROM a JOIN b ON a.id = b.aid WHERE b.v = 'p'", ["1|-5|2|1.5|it's|NULL"]),
        ("SELECT a.id, b.v FROM a JOIN b ON a.id = b.aid AND b.v = 'p'", ["1|p"]),
        ("SELECT a.id AS k, a.id * 2 AS k2, b.v AS \"w x\" FROM a JOIN b ON a.id = b.aid ORDER BY b.v LIMIT 2 OFFSET 1", ["2|4|LIMIT 1", "1|2|ORDER"]),
        ("SELECT DISTINCT a.id, a.name FROM a JOIN b ON a.id = b.aid ORDER BY a.id LIMIT 2", ["1|x", "2|y"]),
        ("SELECT x.*, y.* FROM a x JOIN b y ON x.id = y.aid WHERE y.v = 'q'", ["3|z|3|q"]),
        ("SELECT a.id, b.v FROM a LEFT JOIN b ON a.id = b.aid AND b.v = 'zz' ORDER BY a.id", ["1|NULL", "2|NULL", "3|NULL"]),
        ("SELECT a.id, b.v || '?' FROM a LEFT JOIN b ON a.id = b.aid AND b.v = 'p' ORDER BY a.id", ["1|p?", "2|NULL", "3|NULL"]),
        ("SELECT LOWER(a.name || b.v) AS m FROM a JOIN b ON a.id = b.aid ORDER BY m", ["xorder", "xp", "ylimit 1", "zgroup by", "zq"]),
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
    public void ExecuteQuery_JoinSelectList_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_JoinSelectList_NamesItemsAsSqlite(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var row = Assert.Single(db.ExecuteQuery(
                "SELECT a.*, a.id * 10 AS x, upper(b.v), b.v AS \"w x\" FROM a JOIN b ON a.id = b.aid WHERE b.v = 'p'"));

            Assert.Equal(["id", "name", "x", "upper(b.v)", "w x"], row.Keys);
            Assert.Equal(10L, Convert.ToInt64(row["x"], CultureInfo.InvariantCulture));
            Assert.Equal("P", row["upper(b.v)"]);
            Assert.Equal("p", row["w x"]);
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
