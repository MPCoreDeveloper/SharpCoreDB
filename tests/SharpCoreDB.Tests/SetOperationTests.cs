// <copyright file="SetOperationTests.cs" company="MPCoreDeveloper">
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
/// UNION, UNION ALL, INTERSECT and EXCEPT match their arms by position and answer as SQLite does, on directory and
/// single-file storage. The arms were matched by column name, so <c>SELECT aid FROM b UNION SELECT id FROM a</c> kept
/// every right-hand row as a NULL, INTERSECT found nothing in common and EXCEPT removed nothing; an arm without FROM
/// (<c>UNION SELECT 9</c>) answered no row; a third arm was refused; ORDER BY a position sorted by the constant; and
/// <c>SELECT *</c> answered each column twice. Each expected answer is SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z')
/// and b (1, 'ORDER'), (1, 'p'), (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q').
/// </summary>
public sealed class SetOperationTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SetOperationTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_SetOperation_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_SetOperation_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT aid FROM b UNION SELECT 9 ORDER BY 1", ["1", "2", "3", "9"]),
        ("SELECT aid FROM b UNION SELECT id FROM a ORDER BY 1", ["1", "2", "3"]),
        ("SELECT aid FROM b UNION ALL SELECT 9 ORDER BY 1", ["1", "1", "2", "3", "3", "9"]),
        ("SELECT 9 UNION SELECT aid FROM b ORDER BY 1", ["1", "2", "3", "9"]),
        ("SELECT aid FROM b UNION SELECT id FROM a", ["1", "2", "3"]),
        ("SELECT aid, v FROM b UNION SELECT id, name FROM a ORDER BY 1, 2", ["1|ORDER", "1|p", "1|x", "2|LIMIT 1", "2|y", "3|GROUP BY", "3|q", "3|z"]),
        ("SELECT aid AS k FROM b UNION SELECT id FROM a ORDER BY k DESC", ["3", "2", "1"]),
        ("SELECT aid FROM b UNION ALL SELECT id FROM a ORDER BY aid", ["1", "1", "1", "2", "2", "3", "3", "3"]),
        ("SELECT aid FROM b INTERSECT SELECT id FROM a ORDER BY 1", ["1", "2", "3"]),
        ("SELECT id FROM a EXCEPT SELECT aid FROM b WHERE aid > 1 ORDER BY 1", ["1"]),
        ("SELECT aid FROM b UNION SELECT id FROM a ORDER BY 1 LIMIT 2", ["1", "2"]),
        ("SELECT aid FROM b UNION SELECT id FROM a ORDER BY 1 LIMIT 1 OFFSET 1", ["2"]),
        ("SELECT v FROM b WHERE aid = 1 UNION SELECT name FROM a WHERE id = 1 ORDER BY 1", ["ORDER", "p", "x"]),
        ("SELECT aid FROM b UNION SELECT NULL ORDER BY 1", ["NULL", "1", "2", "3"]),
        ("SELECT 1 UNION SELECT 1.0 UNION SELECT '1' ORDER BY 1", ["1", "1"]),
        ("SELECT aid FROM b UNION SELECT id FROM a UNION SELECT 7 ORDER BY 1", ["1", "2", "3", "7"]),
        ("SELECT aid FROM b UNION ALL SELECT id FROM a UNION SELECT 7 ORDER BY 1", ["1", "2", "3", "7"]),
        ("SELECT 'x' AS c UNION SELECT name FROM a ORDER BY c", ["x", "y", "z"]),
        ("SELECT aid, 'b' FROM b UNION SELECT id, 'a' FROM a ORDER BY 2, 1", ["1|a", "2|a", "3|a", "1|b", "2|b", "3|b"]),
        ("SELECT * FROM a UNION SELECT aid, v FROM b ORDER BY 1, 2", ["1|ORDER", "1|p", "1|x", "2|LIMIT 1", "2|y", "3|GROUP BY", "3|q", "3|z"]),
        ("SELECT aid FROM b WHERE aid > 5 UNION SELECT id FROM a ORDER BY 1", ["1", "2", "3"]),
        ("SELECT aid FROM b UNION SELECT id FROM a WHERE id > 5 ORDER BY 1", ["1", "2", "3"]),
        ("SELECT id, name FROM a EXCEPT SELECT id, name FROM a WHERE id = 2 ORDER BY 1", ["1|x", "3|z"]),
        ("SELECT aid FROM b INTERSECT SELECT aid FROM b ORDER BY 1", ["1", "2", "3"]),
        ("SELECT aid FROM b UNION SELECT id FROM a ORDER BY aid DESC LIMIT 2", ["3", "2"]),
        ("SELECT name FROM a UNION ALL SELECT v FROM b ORDER BY 1 LIMIT 3 OFFSET 2", ["ORDER", "p", "q"]),
        ("SELECT aid FROM b EXCEPT SELECT 1 INTERSECT SELECT 3", ["3"]),
        ("SELECT id * 10 AS x FROM a UNION SELECT aid FROM b ORDER BY x", ["1", "2", "3", "10", "20", "30"]),
        ("SELECT aid, COUNT(*) FROM b GROUP BY aid UNION SELECT id, 0 FROM a ORDER BY 1, 2", ["1|0", "1|2", "2|0", "2|1", "3|0", "3|2"]),
        ("SELECT DISTINCT aid FROM b UNION ALL SELECT id FROM a ORDER BY 1", ["1", "1", "2", "2", "3", "3"]),
        ("SELECT * FROM a WHERE id IN (SELECT aid FROM b) ORDER BY id", ["1|x", "2|y", "3|z"]),
        ("SELECT * FROM a UNION ALL SELECT * FROM a ORDER BY 1", ["1|x", "1|x", "2|y", "2|y", "3|z", "3|z"]),
        ("SELECT * FROM a WHERE id IN (SELECT aid FROM b WHERE v = name) ORDER BY id", []),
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
    public void ExecuteQuery_SetOperation_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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
    public void ExecuteQuery_SetOperation_TakesTheFirstArmsColumnNames(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery("SELECT aid AS k, v FROM b WHERE aid = 2 UNION ALL SELECT id, name FROM a WHERE id = 3");

            Assert.All(rows, static row => Assert.Equal(["k", "v"], row.Keys));
            Assert.Equal(["2|LIMIT 1", "3|z"], rows.Select(static r => string.Join("|", r.Values.Select(Text))));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_SetOperationWithDifferentColumnCounts_Throws(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var error = Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT aid, v FROM b UNION SELECT id FROM a"));

            Assert.Contains("same number of result columns", error.ToString(), StringComparison.Ordinal);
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
