// <copyright file="JoinOnConditionTests.cs" company="MPCoreDeveloper">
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
/// A join's ON condition is any SQLite condition: a comparison other than =, LIKE, IN, IS, BETWEEN, OR, NOT, parentheses,
/// arithmetic and functions, over either side's columns. Only `operand = operand` conjunctions were read: anything else was
/// refused as "Invalid ON clause" or misread as an equality that matched nothing.
/// Each expected answer is SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'),
/// (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q'), on directory and single-file storage.
/// </summary>
public sealed class JoinOnConditionTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public JoinOnConditionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_JoinOnConditionTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_JoinOnConditionTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT a.id, b.v FROM a JOIN b ON a.id = b.aid AND b.v <> 'WHERE' WHERE a.id = 2", ["2|LIMIT 1"]),
        ("SELECT a.id, b.v FROM a JOIN b ON a.id = b.aid AND b.v <> 'p' ORDER BY a.id, b.v", ["1|ORDER", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("SELECT a.id, b.v FROM a JOIN b ON a.id < b.aid ORDER BY a.id, b.v", ["1|GROUP BY", "1|LIMIT 1", "1|q", "2|GROUP BY", "2|q"]),
        ("SELECT a.id, b.v FROM a JOIN b ON a.id = b.aid AND length(b.v) > 1 ORDER BY a.id, b.v", ["1|ORDER", "2|LIMIT 1", "3|GROUP BY"]),
        ("SELECT a.id, b.v FROM a JOIN b ON a.id = b.aid OR b.v = 'q' ORDER BY a.id, b.v", ["1|ORDER", "1|p", "1|q", "2|LIMIT 1", "2|q", "3|GROUP BY", "3|q"]),
        ("SELECT a.id, b.v FROM a LEFT JOIN b ON a.id = b.aid AND b.v LIKE 'L%' ORDER BY a.id", ["1|NULL", "2|LIMIT 1", "3|NULL"]),
        ("SELECT a.id, b.v FROM a JOIN b ON (a.id = b.aid) ORDER BY a.id, b.v", ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("SELECT a.id, b.v FROM a JOIN b ON a.id + 1 = b.aid ORDER BY a.id, b.v", ["1|LIMIT 1", "2|GROUP BY", "2|q"]),
        ("SELECT a.id, b.v FROM a JOIN b ON a.id = b.aid AND b.v IN ('p', 'q') ORDER BY a.id", ["1|p", "3|q"]),
        ("SELECT a.id, b.v FROM a JOIN b ON a.id = b.aid AND b.v = 'ORDER BY' ORDER BY a.id", []),
        ("SELECT a.id, b.v FROM a JOIN b ON b.aid = a.id AND a.name = 'x' ORDER BY b.v", ["1|ORDER", "1|p"]),
        ("SELECT a.id, b.v FROM a LEFT JOIN b ON a.id = b.aid AND b.v = 'nope' ORDER BY a.id", ["1|NULL", "2|NULL", "3|NULL"]),
        ("SELECT a.id, b.v FROM a JOIN b ON id = aid AND v <> 'p' ORDER BY a.id, b.v", ["1|ORDER", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("SELECT x.id, y.id FROM a AS x JOIN a AS y ON x.id < y.id ORDER BY x.id, y.id", ["1|2", "1|3", "2|3"]),
        ("SELECT a.id, b.v, c.name FROM a JOIN b ON a.id = b.aid JOIN a AS c ON c.id > b.aid ORDER BY a.id, b.v, c.name", ["1|ORDER|y", "1|ORDER|z", "1|p|y", "1|p|z", "2|LIMIT 1|z"]),
        ("SELECT a.id, b.v FROM a RIGHT JOIN b ON a.id = b.aid AND a.name <> 'x' ORDER BY b.v", ["3|GROUP BY", "2|LIMIT 1", "NULL|ORDER", "NULL|p", "3|q"]),
        ("SELECT a.id, b.v FROM a FULL JOIN b ON a.id = b.aid AND b.v = 'q' ORDER BY a.id, b.v", ["NULL|GROUP BY", "NULL|LIMIT 1", "NULL|ORDER", "NULL|p", "1|NULL", "2|NULL", "3|q"]),
        ("SELECT a.id, b.v FROM a LEFT JOIN b ON a.id = b.aid AND b.v IS NOT NULL AND b.v BETWEEN 'A' AND 'M' ORDER BY a.id, b.v", ["1|NULL", "2|LIMIT 1", "3|GROUP BY"]),
        ("SELECT a.id, b.v FROM a JOIN b ON NOT (a.id = b.aid) AND b.aid = 3 ORDER BY a.id, b.v", ["1|GROUP BY", "1|q", "2|GROUP BY", "2|q"]),
        ("SELECT a.id, b.v FROM a JOIN b ON a.id = b.aid AND b.v = 'x AND y' ORDER BY a.id", []),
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
    public void ExecuteQuery_JoinOnCondition_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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
