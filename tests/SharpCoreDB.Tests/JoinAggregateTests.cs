// <copyright file="JoinAggregateTests.cs" company="MPCoreDeveloper">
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
/// A JOIN with an aggregate, GROUP BY or HAVING answers as SQLite does, on directory and single-file storage. The legacy
/// join executor has no aggregation: <c>SELECT COUNT(*) FROM a JOIN b ON …</c> answered one NULL per joined row, and
/// GROUP BY and HAVING were ignored. Such a join now runs on the AST path, where grouped rows are also sorted by a
/// qualified column or a position, named without one column overwriting another, filtered by HAVING (an alias, an
/// aggregate call), sorted by an aggregate, and read once per value under DISTINCT. Each expected answer is SQLite 3.53's
/// over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'), (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q').
/// </summary>
public sealed class JoinAggregateTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public JoinAggregateTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_JoinAggregate_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_JoinAggregate_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT COUNT(*) FROM a JOIN b ON a.id = b.aid", ["5"]),
        ("SELECT COUNT(*) FROM a JOIN b ON a.id = b.aid HAVING COUNT(*) > 10", []),
        ("SELECT COUNT(*) FROM a JOIN b ON a.id = b.aid WHERE b.v <> 'p'", ["4"]),
        ("SELECT COUNT(DISTINCT b.aid) FROM a JOIN b ON a.id = b.aid", ["3"]),
        ("SELECT MIN(b.v), MAX(b.v), AVG(a.id), SUM(a.id), TOTAL(a.id) FROM a JOIN b ON a.id = b.aid", ["GROUP BY|q|2|10|10"]),
        ("SELECT a.id AS k, COUNT(c.id) AS n FROM a LEFT JOIN a AS c ON c.id = a.id + 1 GROUP BY a.id ORDER BY a.id", ["1|1", "2|1", "3|0"]),
        ("SELECT a.id FROM a JOIN b ON a.id = b.aid GROUP BY a.id HAVING COUNT(*) = 1", ["2"]),
        ("SELECT a.id FROM a JOIN b ON a.id = b.aid GROUP BY a.id ORDER BY a.id", ["1", "2", "3"]),
        ("SELECT a.id, COUNT(*) AS n FROM a JOIN b ON a.id = b.aid GROUP BY a.id HAVING n > 1 ORDER BY a.id", ["1|2", "3|2"]),
        ("SELECT a.id, COUNT(*) FROM a CROSS JOIN b GROUP BY a.id ORDER BY a.id", ["1|5", "2|5", "3|5"]),
        ("SELECT a.id, COUNT(*) FROM a FULL JOIN b ON a.id = b.aid GROUP BY a.id ORDER BY a.id", ["1|2", "2|1", "3|2"]),
        ("SELECT a.id, COUNT(*) FROM a JOIN b ON a.id = b.aid GROUP BY a.id HAVING COUNT(*) > 1 AND a.id < 3", ["1|2"]),
        ("SELECT a.id, COUNT(*) FROM a JOIN b ON a.id = b.aid GROUP BY a.id HAVING COUNT(*) > 1 ORDER BY a.id", ["1|2", "3|2"]),
        ("SELECT a.id, COUNT(*) FROM a JOIN b ON a.id = b.aid GROUP BY a.id HAVING SUM(a.id) > 2 OR MAX(b.v) = 'LIMIT 1' ORDER BY a.id", ["2|1", "3|2"]),
        ("SELECT a.id, COUNT(*) FROM a JOIN b ON a.id = b.aid GROUP BY a.id ORDER BY COUNT(*) DESC, a.id LIMIT 2", ["1|2", "3|2"]),
        ("SELECT a.id, COUNT(*) FROM a JOIN b ON a.id = b.aid GROUP BY a.id ORDER BY a.id", ["1|2", "2|1", "3|2"]),
        ("SELECT a.id, COUNT(*) FROM a JOIN b ON a.id = b.aid GROUP BY a.id ORDER BY a.id DESC", ["3|2", "2|1", "1|2"]),
        ("SELECT a.id, COUNT(*) FROM a JOIN b ON a.id = b.aid GROUP BY a.id ORDER BY a.id DESC LIMIT 1 OFFSET 1", ["2|1"]),
        ("SELECT a.id, COUNT(*) FROM a JOIN b ON a.id = b.aid WHERE b.v <> 'q' GROUP BY a.id HAVING COUNT(b.v) >= 1 ORDER BY COUNT(*), a.id DESC", ["3|1", "2|1", "1|2"]),
        ("SELECT a.id, COUNT(*) FROM a RIGHT JOIN b ON a.id = b.aid GROUP BY a.id ORDER BY a.id", ["1|2", "2|1", "3|2"]),
        ("SELECT a.id, COUNT(DISTINCT b.v) FROM a JOIN b ON a.id = b.aid GROUP BY a.id ORDER BY 2 DESC, 1", ["1|2", "3|2", "2|1"]),
        ("SELECT a.id, COUNT(c.id) FROM a JOIN b ON a.id = b.aid LEFT JOIN a AS c ON c.id = b.aid + 1 GROUP BY a.id ORDER BY a.id", ["1|2", "2|1", "3|0"]),
        ("SELECT a.id, COUNT(c.id) FROM a LEFT JOIN a AS c ON c.id = a.id + 1 GROUP BY a.id ORDER BY a.id", ["1|1", "2|1", "3|0"]),
        ("SELECT a.id, SUM(DISTINCT b.aid) FROM a JOIN b ON a.id = b.aid GROUP BY a.id ORDER BY SUM(b.aid) DESC, a.id", ["3|3", "1|1", "2|2"]),
        ("SELECT a.name, COUNT(*) FROM a INNER JOIN b ON b.aid = a.id GROUP BY a.name ORDER BY a.name", ["x|2", "y|1", "z|2"]),
        ("SELECT a.name, COUNT(*) FROM a JOIN b ON a.id = b.aid GROUP BY a.name ORDER BY a.name DESC", ["z|2", "y|1", "x|2"]),
        ("SELECT a.name, COUNT(b.v) FROM a LEFT JOIN b ON a.id = b.aid AND b.v = 'p' GROUP BY a.name ORDER BY a.name", ["x|1", "y|0", "z|0"]),
        ("SELECT a.name, GROUP_CONCAT(b.v) FROM a JOIN b ON a.id = b.aid WHERE a.id = 1 GROUP BY a.name", ["x|ORDER,p"]),
        ("SELECT a.name, SUM(b.aid) FROM a LEFT JOIN b ON a.id = b.aid GROUP BY a.name ORDER BY a.name", ["x|2", "y|2", "z|6"]),
        ("SELECT b.aid, COUNT(*) FROM a JOIN b ON a.id = b.aid GROUP BY b.aid HAVING SUM(a.id) >= 2 ORDER BY b.aid", ["1|2", "2|1", "3|2"]),
        ("SELECT b.v AS w, COUNT(*) FROM a JOIN b ON a.id = b.aid GROUP BY b.v ORDER BY w", ["GROUP BY|1", "LIMIT 1|1", "ORDER|1", "p|1", "q|1"]),
        ("SELECT b.v, COUNT(*) FROM a JOIN b ON a.id = b.aid GROUP BY b.v ORDER BY 1", ["GROUP BY|1", "LIMIT 1|1", "ORDER|1", "p|1", "q|1"]),
        ("SELECT b.v, COUNT(*) FROM a JOIN b ON a.id = b.aid GROUP BY b.v ORDER BY b.v", ["GROUP BY|1", "LIMIT 1|1", "ORDER|1", "p|1", "q|1"]),
        ("SELECT b.v, COUNT(*) FROM a JOIN b ON a.id = b.aid WHERE b.v LIKE '%R%' GROUP BY b.v ORDER BY b.v", ["GROUP BY|1", "ORDER|1"]),
        ("SELECT b.v, COUNT(*) FROM b WHERE EXISTS (SELECT 1 FROM a) GROUP BY b.v ORDER BY b.v", ["GROUP BY|1", "LIMIT 1|1", "ORDER|1", "p|1", "q|1"]),
        ("SELECT v, COUNT(*) FROM b WHERE EXISTS (SELECT 1 FROM a) GROUP BY v ORDER BY v", ["GROUP BY|1", "LIMIT 1|1", "ORDER|1", "p|1", "q|1"]),
        ("SELECT x.id, COUNT(*) FROM a AS x JOIN b AS y ON x.id = y.aid GROUP BY x.id ORDER BY x.id", ["1|2", "2|1", "3|2"]),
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
    public void ExecuteQuery_JoinWithAggregateOrGroupBy_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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
