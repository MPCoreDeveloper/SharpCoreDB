// <copyright file="WindowFunctionTests.cs" company="MPCoreDeveloper">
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
/// SQLite compatibility: window functions. ROW_NUMBER, RANK, DENSE_RANK, PERCENT_RANK, CUME_DIST, NTILE, LAG, LEAD,
/// FIRST_VALUE, LAST_VALUE, NTH_VALUE and the aggregates over a window, with PARTITION BY, ORDER BY (NULLS FIRST/LAST),
/// ROWS/RANGE/GROUPS frames with EXCLUDE, FILTER, named windows (WINDOW w AS …), inside expressions, over joins, CTEs and
/// derived tables, and over the groups of a GROUP BY. They were parsed and never evaluated: a ranking or offset function
/// answered the plain column and an aggregate with OVER was refused.
/// Each expected answer is SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'),
/// (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q'), on directory and single-file storage.
/// </summary>
public sealed class WindowFunctionTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public WindowFunctionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_WindowFunctionTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_WindowFunctionTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT id, ROW_NUMBER() OVER (ORDER BY id DESC) AS rn FROM a ORDER BY id", ["1|3", "2|2", "3|1"]),
        ("SELECT aid, v, ROW_NUMBER() OVER (PARTITION BY aid ORDER BY v) AS rn FROM b ORDER BY aid, v", ["1|ORDER|1", "1|p|2", "2|LIMIT 1|1", "3|GROUP BY|1", "3|q|2"]),
        ("SELECT aid, RANK() OVER (ORDER BY aid) AS r, DENSE_RANK() OVER (ORDER BY aid) AS d FROM b ORDER BY aid, v", ["1|1|1", "1|1|1", "2|3|2", "3|4|3", "3|4|3"]),
        ("SELECT id, LAG(id) OVER (ORDER BY id) AS p, LEAD(id) OVER (ORDER BY id) AS n FROM a ORDER BY id", ["1|NULL|2", "2|1|3", "3|2|NULL"]),
        ("SELECT id, LAG(name, 2) OVER (ORDER BY id) AS p FROM a ORDER BY id", ["1|NULL", "2|NULL", "3|x"]),
        ("SELECT id, LAG(name, 1, 'none') OVER (ORDER BY id) AS p FROM a ORDER BY id", ["1|none", "2|x", "3|y"]),
        ("SELECT aid, v, SUM(aid) OVER (ORDER BY aid, v) AS s FROM b ORDER BY aid, v", ["1|ORDER|1", "1|p|2", "2|LIMIT 1|4", "3|GROUP BY|7", "3|q|10"]),
        ("SELECT aid, v, SUM(aid) OVER (PARTITION BY aid) AS s FROM b ORDER BY aid, v", ["1|ORDER|2", "1|p|2", "2|LIMIT 1|2", "3|GROUP BY|6", "3|q|6"]),
        ("SELECT aid, v, COUNT(*) OVER () AS c FROM b ORDER BY aid, v", ["1|ORDER|5", "1|p|5", "2|LIMIT 1|5", "3|GROUP BY|5", "3|q|5"]),
        ("SELECT aid, v, COUNT(*) OVER (PARTITION BY aid) AS c FROM b ORDER BY aid, v", ["1|ORDER|2", "1|p|2", "2|LIMIT 1|1", "3|GROUP BY|2", "3|q|2"]),
        ("SELECT aid, AVG(aid) OVER (ORDER BY aid ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) AS m FROM b ORDER BY aid, v", ["1|1", "1|1.3333333333333333", "2|2", "3|2.6666666666666665", "3|3"]),
        ("SELECT aid, v, FIRST_VALUE(v) OVER (PARTITION BY aid ORDER BY v) AS f FROM b ORDER BY aid, v", ["1|ORDER|ORDER", "1|p|ORDER", "2|LIMIT 1|LIMIT 1", "3|GROUP BY|GROUP BY", "3|q|GROUP BY"]),
        ("SELECT aid, v, LAST_VALUE(v) OVER (PARTITION BY aid ORDER BY v ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) AS l FROM b ORDER BY aid, v", ["1|ORDER|p", "1|p|p", "2|LIMIT 1|LIMIT 1", "3|GROUP BY|q", "3|q|q"]),
        ("SELECT id, NTILE(2) OVER (ORDER BY id) AS t FROM a ORDER BY id", ["1|1", "2|1", "3|2"]),
        ("SELECT id, MAX(id) OVER (ORDER BY id ROWS UNBOUNDED PRECEDING) AS m FROM a ORDER BY id", ["1|1", "2|2", "3|3"]),
        ("SELECT aid, v, MIN(v) OVER (PARTITION BY aid) AS m FROM b ORDER BY aid, v", ["1|ORDER|ORDER", "1|p|ORDER", "2|LIMIT 1|LIMIT 1", "3|GROUP BY|GROUP BY", "3|q|GROUP BY"]),
        ("SELECT id, ROW_NUMBER() OVER (ORDER BY name DESC) FROM a ORDER BY id", ["1|3", "2|2", "3|1"]),
        ("SELECT id, PERCENT_RANK() OVER (ORDER BY id) AS pr, CUME_DIST() OVER (ORDER BY id) AS cd FROM a ORDER BY id", ["1|0|0.3333333333333333", "2|0.5|0.6666666666666666", "3|1|1"]),
        ("SELECT aid, SUM(aid) OVER (ORDER BY aid) AS s FROM b ORDER BY aid, v", ["1|2", "1|2", "2|4", "3|10", "3|10"]),
        ("SELECT id, id * 10 + ROW_NUMBER() OVER (ORDER BY id) AS x FROM a ORDER BY id", ["1|11", "2|22", "3|33"]),
        ("SELECT a.id, b.v, ROW_NUMBER() OVER (PARTITION BY a.id ORDER BY b.v) AS rn FROM a JOIN b ON a.id = b.aid ORDER BY a.id, b.v", ["1|ORDER|1", "1|p|2", "2|LIMIT 1|1", "3|GROUP BY|1", "3|q|2"]),
        ("SELECT id FROM (SELECT id, ROW_NUMBER() OVER (ORDER BY id DESC) AS rn FROM a) WHERE rn = 1", ["3"]),
        ("SELECT id, ROW_NUMBER() OVER w AS rn FROM a WINDOW w AS (ORDER BY id DESC) ORDER BY id", ["1|3", "2|2", "3|1"]),
        ("SELECT aid, COUNT(*), ROW_NUMBER() OVER (ORDER BY COUNT(*) DESC, aid) AS rn FROM b GROUP BY aid ORDER BY aid", ["1|2|1", "2|1|3", "3|2|2"]),
        ("SELECT DISTINCT aid, COUNT(*) OVER (PARTITION BY aid) AS c FROM b ORDER BY aid", ["1|2", "2|1", "3|2"]),
        ("SELECT id, NTH_VALUE(name, 2) OVER (ORDER BY id) AS n FROM a ORDER BY id", ["1|NULL", "2|y", "3|y"]),
        ("SELECT aid, v, SUM(aid) OVER (ORDER BY aid GROUPS BETWEEN 1 PRECEDING AND CURRENT ROW) AS s FROM b ORDER BY aid, v", ["1|ORDER|2", "1|p|2", "2|LIMIT 1|4", "3|GROUP BY|8", "3|q|8"]),
        ("SELECT aid, v, SUM(aid) OVER (ORDER BY aid RANGE BETWEEN 1 PRECEDING AND 1 FOLLOWING) AS s FROM b ORDER BY aid, v", ["1|ORDER|4", "1|p|4", "2|LIMIT 1|10", "3|GROUP BY|8", "3|q|8"]),
        ("SELECT aid, v, SUM(aid) OVER (ORDER BY aid DESC RANGE BETWEEN 1 PRECEDING AND CURRENT ROW) AS s FROM b ORDER BY aid, v", ["1|ORDER|4", "1|p|4", "2|LIMIT 1|8", "3|GROUP BY|6", "3|q|6"]),
        ("SELECT aid, v, COUNT(*) OVER (ORDER BY aid ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING EXCLUDE CURRENT ROW) AS c FROM b ORDER BY aid, v", ["1|ORDER|4", "1|p|4", "2|LIMIT 1|4", "3|GROUP BY|4", "3|q|4"]),
        ("SELECT aid, v, COUNT(*) OVER (ORDER BY aid ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING EXCLUDE GROUP) AS c FROM b ORDER BY aid, v", ["1|ORDER|3", "1|p|3", "2|LIMIT 1|4", "3|GROUP BY|3", "3|q|3"]),
        ("SELECT aid, v, COUNT(*) OVER (ORDER BY aid ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING EXCLUDE TIES) AS c FROM b ORDER BY aid, v", ["1|ORDER|4", "1|p|4", "2|LIMIT 1|5", "3|GROUP BY|4", "3|q|4"]),
        ("SELECT aid, v, ROW_NUMBER() OVER (ORDER BY NULLIF(aid, 2), v) AS rn FROM b ORDER BY aid, v", ["1|ORDER|2", "1|p|3", "2|LIMIT 1|1", "3|GROUP BY|4", "3|q|5"]),
        ("SELECT aid, v, ROW_NUMBER() OVER (ORDER BY NULLIF(aid, 2) NULLS LAST, v) AS rn FROM b ORDER BY aid, v", ["1|ORDER|1", "1|p|2", "2|LIMIT 1|5", "3|GROUP BY|3", "3|q|4"]),
        ("SELECT aid, v, ROW_NUMBER() OVER (ORDER BY NULLIF(aid, 2) DESC, v) AS rn FROM b ORDER BY aid, v", ["1|ORDER|3", "1|p|4", "2|LIMIT 1|5", "3|GROUP BY|1", "3|q|2"]),
        ("SELECT aid, v, COUNT(*) FILTER (WHERE v <> 'p') OVER (PARTITION BY aid) AS c FROM b ORDER BY aid, v", ["1|ORDER|1", "1|p|1", "2|LIMIT 1|1", "3|GROUP BY|2", "3|q|2"]),
        ("SELECT aid, v, GROUP_CONCAT(v, '/') OVER (PARTITION BY aid ORDER BY v) AS g FROM b ORDER BY aid, v", ["1|ORDER|ORDER", "1|p|ORDER/p", "2|LIMIT 1|LIMIT 1", "3|GROUP BY|GROUP BY", "3|q|GROUP BY/q"]),
        ("SELECT id, LEAD(name, 1, '-') OVER (ORDER BY id) AS n FROM a ORDER BY id", ["1|y", "2|z", "3|-"]),
        ("SELECT id, ROW_NUMBER() OVER (ORDER BY id DESC) AS rn FROM a ORDER BY rn", ["3|1", "2|2", "1|3"]),
        ("SELECT id, ROW_NUMBER() OVER (ORDER BY id) AS rn FROM a ORDER BY id DESC LIMIT 2", ["3|3", "2|2"]),
        ("SELECT aid, v, RANK() OVER w AS r, SUM(aid) OVER (w ROWS BETWEEN CURRENT ROW AND 1 FOLLOWING) AS s FROM b WINDOW w AS (ORDER BY aid) ORDER BY aid, v", ["1|ORDER|1|2", "1|p|1|3", "2|LIMIT 1|3|5", "3|GROUP BY|4|6", "3|q|4|3"]),
        ("SELECT aid, v, ROW_NUMBER() OVER (p ORDER BY v DESC) AS rn FROM b WINDOW p AS (PARTITION BY aid) ORDER BY aid, v", ["1|ORDER|2", "1|p|1", "2|LIMIT 1|1", "3|GROUP BY|2", "3|q|1"]),
        ("SELECT aid, ROW_NUMBER() OVER (PARTITION BY aid % 2 ORDER BY v) AS rn FROM b ORDER BY aid, v", ["1|2", "1|3", "2|1", "3|1", "3|4"]),
        ("WITH t AS (SELECT aid, v, ROW_NUMBER() OVER (PARTITION BY aid ORDER BY v DESC) AS rn FROM b) SELECT aid, v FROM t WHERE rn = 1 ORDER BY aid", ["1|p", "2|LIMIT 1", "3|q"]),
        ("SELECT id FROM a WHERE id IN (SELECT aid FROM (SELECT aid, COUNT(*) OVER (PARTITION BY aid) AS c FROM b) WHERE c > 1) ORDER BY id", ["1", "3"]),
        ("SELECT id, SUM(id) OVER () AS t, id * 1.0 / SUM(id) OVER () AS share FROM a ORDER BY id", ["1|6|0.16666666666666666", "2|6|0.3333333333333333", "3|6|0.5"]),
        ("SELECT id, MAX(name) OVER (ORDER BY id ROWS BETWEEN 1 FOLLOWING AND 2 FOLLOWING) AS m FROM a ORDER BY id", ["1|z", "2|z", "3|NULL"]),
        ("SELECT id, AVG(id) OVER (ORDER BY id ROWS 1 PRECEDING) AS m FROM a ORDER BY id", ["1|1", "2|1.5", "3|2.5"]),
        ("SELECT id, TOTAL(id) OVER (ORDER BY id ROWS BETWEEN 2 FOLLOWING AND 3 FOLLOWING) AS t FROM a ORDER BY id", ["1|3", "2|0", "3|0"]),
        ("SELECT id, CUME_DIST() OVER (), PERCENT_RANK() OVER () FROM a ORDER BY id", ["1|1|0", "2|1|0", "3|1|0"]),
        ("SELECT DISTINCT aid, DENSE_RANK() OVER (ORDER BY aid DESC) AS d FROM b ORDER BY aid", ["1|3", "2|2", "3|1"]),
        ("SELECT aid, v, LAST_VALUE(v) OVER (PARTITION BY aid ORDER BY v) AS l FROM b ORDER BY aid, v", ["1|ORDER|ORDER", "1|p|p", "2|LIMIT 1|LIMIT 1", "3|GROUP BY|GROUP BY", "3|q|q"]),
        ("SELECT a.id, COUNT(b.v), RANK() OVER (ORDER BY COUNT(b.v) DESC) AS r FROM a LEFT JOIN b ON a.id = b.aid GROUP BY a.id ORDER BY a.id", ["1|2|1", "2|1|3", "3|2|1"]),
        ("SELECT aid, SUM(COUNT(*)) OVER (ORDER BY aid) AS running FROM b GROUP BY aid ORDER BY aid", ["1|2", "2|3", "3|5"]),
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
    public void ExecuteQuery_WindowFunction_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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
