// <copyright file="GroupByHavingTests.cs" company="MPCoreDeveloper">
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
/// SQLite compatibility: HAVING over text aggregates, and GROUP BY or HAVING with no aggregate in the select list. HAVING
/// converted every value to a number, so <c>HAVING MAX(v) > 'p'</c> failed with a FormatException; and a grouped SELECT
/// with no aggregate item went to the plain scan, which ignored GROUP BY and HAVING and returned every row.
/// Each expected answer is SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'),
/// (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q'), on directory and single-file storage.
/// </summary>
public sealed class GroupByHavingTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public GroupByHavingTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_GroupByHavingTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_GroupByHavingTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT aid, COUNT(*) FROM b GROUP BY aid HAVING MAX(v) > 'p' ORDER BY aid", ["3|2"]),
        ("SELECT aid, MIN(v) FROM b GROUP BY aid HAVING MIN(v) < 'P' ORDER BY aid", ["1|ORDER", "2|LIMIT 1", "3|GROUP BY"]),
        ("SELECT aid FROM b GROUP BY aid HAVING MAX(v) = 'q'", ["3"]),
        ("SELECT aid, MAX(v) FROM b GROUP BY aid HAVING MAX(v) >= 'ORDER' ORDER BY aid", ["1|p", "3|q"]),
        ("SELECT aid FROM b GROUP BY aid ORDER BY aid", ["1", "2", "3"]),
        ("SELECT aid FROM b GROUP BY aid HAVING COUNT(*) > 1 ORDER BY aid", ["1", "3"]),
        ("SELECT aid, v FROM b WHERE aid > 1 GROUP BY aid HAVING MIN(v) < 'Z' ORDER BY aid", ["2|LIMIT 1", "3|GROUP BY"]),
        ("SELECT aid + 1 AS k FROM b GROUP BY k HAVING SUM(aid) > 2 ORDER BY k", ["4"]),
        ("SELECT id FROM a GROUP BY id HAVING id > 1 ORDER BY id", ["2", "3"]),
        ("SELECT * FROM b GROUP BY aid HAVING COUNT(*) > 1 ORDER BY aid", ["1|ORDER", "3|GROUP BY"]),
        ("SELECT name FROM a WHERE id < 3 GROUP BY name ORDER BY name DESC", ["y", "x"]),
        ("SELECT DISTINCT aid FROM b GROUP BY aid, v HAVING aid <> 2 ORDER BY aid", ["1", "3"]),
        ("SELECT *, COUNT(*) FROM b GROUP BY aid ORDER BY aid", ["1|ORDER|2", "2|LIMIT 1|1", "3|GROUP BY|2"]),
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
    public void ExecuteQuery_GroupByOrHaving_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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
