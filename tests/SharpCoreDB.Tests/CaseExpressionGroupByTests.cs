// <copyright file="CaseExpressionGroupByTests.cs" company="MPCoreDeveloper">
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
/// SQLite compatibility: CASE in the shared evaluator, and GROUP BY a select-list alias of an expression. CASE was not
/// read, and the AST path grouped by a column named like the alias that no row has, so <c>CASE … END AS s … GROUP BY s</c>
/// put every row in one group.
/// Each expected answer is SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'),
/// (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q'), on directory and single-file storage.
/// </summary>
public sealed class CaseExpressionGroupByTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public CaseExpressionGroupByTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_CaseExpressionGroupByTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_CaseExpressionGroupByTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT CASE WHEN id > 1 THEN 'big' ELSE 'small' END AS s, COUNT(*) FROM a GROUP BY s ORDER BY s", ["big|2", "small|1"]),
        ("SELECT id % 2 AS p, COUNT(*) FROM a GROUP BY p ORDER BY p", ["0|1", "1|2"]),
        ("SELECT upper(name) AS u, COUNT(*) FROM a GROUP BY u ORDER BY u", ["X|1", "Y|1", "Z|1"]),
        ("SELECT CASE WHEN aid > 1 THEN 'hi' ELSE 'lo' END AS s, COUNT(*) AS n FROM b GROUP BY s HAVING COUNT(*) > 1 ORDER BY s", ["hi|3", "lo|2"]),
        ("SELECT id, CASE WHEN id > 1 THEN 'big' ELSE 'small' END FROM a ORDER BY id", ["1|small", "2|big", "3|big"]),
        ("SELECT id, CASE name WHEN 'x' THEN 1 WHEN 'y' THEN 2 END AS c FROM a ORDER BY id", ["1|1", "2|2", "3|NULL"]),
        ("SELECT SUM(CASE WHEN aid = 1 THEN 1 ELSE 0 END), COUNT(CASE WHEN v LIKE '%R%' THEN 1 END) FROM b", ["2|2"]),
        ("SELECT a.id, CASE WHEN b.v = 'p' THEN 'P!' ELSE b.v END FROM a JOIN b ON a.id = b.aid ORDER BY a.id, b.v", ["1|ORDER", "1|P!", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("SELECT id, CASE WHEN name = 'x' THEN 'has END and WHEN' ELSE 'no' END FROM a ORDER BY id", ["1|has END and WHEN", "2|no", "3|no"]),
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
    public void ExecuteQuery_CaseOrExpressionAlias_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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
