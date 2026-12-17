// <copyright file="SelectDistinctTests.cs" company="MPCoreDeveloper">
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
/// SELECT DISTINCT compares the projected rows and LIMIT and OFFSET count the rows that remain, as in SQLite, on
/// directory and single-file storage. The main path skipped the word and removed nothing (SELECT DISTINCT aid FROM b
/// returned every row's aid), the AST path compared the whole source rows before the projection, and the aggregate
/// path read the word as part of the first item and failed. Each expected answer is SQLite 3.53's over a (1, 'x'),
/// (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'), (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q').
/// </summary>
public sealed class SelectDistinctTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SelectDistinctTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_SelectDistinct_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_SelectDistinct_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT DISTINCT aid FROM b", ["1", "2", "3"]),
        ("SELECT DISTINCT aid FROM b ORDER BY aid", ["1", "2", "3"]),
        ("SELECT DISTINCT aid FROM b ORDER BY aid LIMIT 2", ["1", "2"]),
        ("SELECT DISTINCT aid FROM b ORDER BY aid LIMIT 1 OFFSET 1", ["2"]),
        ("SELECT DISTINCT aid FROM b WHERE v <> 'p' ORDER BY aid DESC", ["3", "2", "1"]),
        ("SELECT DISTINCT aid * 1 FROM b ORDER BY 1", ["1", "2", "3"]),
        ("SELECT DISTINCT aid, v FROM b ORDER BY aid, v", ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("SELECT DISTINCT aid AS k FROM b ORDER BY k", ["1", "2", "3"]),
        ("SELECT DISTINCT upper(substr(v, 1, 1)) FROM b ORDER BY 1", ["G", "L", "O", "P", "Q"]),
        ("SELECT DISTINCT aid % 2 AS k FROM b ORDER BY k LIMIT 1 OFFSET 1", ["1"]),
        ("SELECT DISTINCT * FROM b ORDER BY aid, v", ["1|ORDER", "1|p", "2|LIMIT 1", "3|GROUP BY", "3|q"]),
        ("SELECT DISTINCT name FROM a ORDER BY name", ["x", "y", "z"]),
        ("SELECT DISTINCT b.aid FROM b ORDER BY b.aid", ["1", "2", "3"]),
        ("SELECT distinct aid FROM b ORDER BY aid", ["1", "2", "3"]),
        ("SELECT DISTINCT aid FROM b WHERE aid IN (SELECT id FROM a) ORDER BY aid", ["1", "2", "3"]),
        ("SELECT DISTINCT aid FROM b ORDER BY v", ["3", "2", "1"]),
        ("SELECT COUNT(*) FROM (SELECT DISTINCT aid FROM b)", ["3"]),
        ("SELECT DISTINCT aid FROM b WHERE aid = 3", ["3"]),
        ("SELECT DISTINCT v FROM b WHERE aid = 1 ORDER BY v", ["ORDER", "p"]),
        ("SELECT DISTINCT aid FROM b WHERE aid BETWEEN 1 AND 3 ORDER BY aid", ["1", "2", "3"]),
        ("SELECT DISTINCT aid, aid > 1 FROM b ORDER BY 1", ["1|0", "2|1", "3|1"]),
        ("SELECT DISTINCT NULL FROM b", ["NULL"]),
        ("SELECT DISTINCT aid FROM b LIMIT 0", []),
        ("SELECT DISTINCT aid FROM b ORDER BY aid DESC LIMIT 5 OFFSET 2", ["1"]),
        ("SELECT DISTINCT 'x' FROM b", ["x"]),
        ("SELECT DISTINCT COUNT(*) FROM b", ["5"]),
        ("SELECT DISTINCT aid, COUNT(*) FROM b GROUP BY aid ORDER BY aid", ["1|2", "2|1", "3|2"]),
        ("SELECT DISTINCT COUNT(*) FROM b GROUP BY aid", ["2", "1"]),
        ("SELECT * FROM (SELECT DISTINCT aid FROM b) ORDER BY aid", ["1", "2", "3"]),
        ("SELECT id FROM a WHERE id IN (SELECT DISTINCT aid FROM b) ORDER BY id", ["1", "2", "3"]),
        ("SELECT DISTINCT a.id FROM a JOIN b ON a.id = b.aid ORDER BY a.id", ["1", "2", "3"]),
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
    public void ExecuteQuery_SelectDistinct_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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
    public void ExecuteQuery_SelectDistinctWithParameter_RemovesDuplicates(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery(
                "SELECT DISTINCT aid FROM b WHERE aid >= @low ORDER BY aid LIMIT 2",
                new Dictionary<string, object?> { ["@low"] = 1 });

            Assert.Equal(["1", "2"], rows.Select(static r => Text(r["aid"])));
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
