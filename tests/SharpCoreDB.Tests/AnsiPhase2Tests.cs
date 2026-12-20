// <copyright file="AnsiPhase2Tests.cs" company="MPCoreDeveloper">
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
/// ANSI SQL Phase 2a: standard paging (<c>OFFSET … ROWS</c>, <c>FETCH FIRST|NEXT … ROWS ONLY|WITH TIES</c>),
/// multiset <c>INTERSECT ALL</c> / <c>EXCEPT ALL</c> and parenthesized query expressions
/// (<c>(SELECT …) UNION ALL (SELECT …)</c>). Runs on directory and single-file storage.
/// </summary>
public sealed class AnsiPhase2Tests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase2Tests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase2_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase2_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly string[] Fixture =
    [
        "CREATE TABLE a (id INTEGER PRIMARY KEY, score INTEGER)",
        "INSERT INTO a VALUES (1, 10)",
        "INSERT INTO a VALUES (2, 20)",
        "INSERT INTO a VALUES (3, 20)",
        "INSERT INTO a VALUES (4, 5)",
        "INSERT INTO a VALUES (5, NULL)",
        "CREATE TABLE d (id INTEGER PRIMARY KEY, v INTEGER)",
        "INSERT INTO d VALUES (1, 1)",
        "INSERT INTO d VALUES (2, 1)",
        "INSERT INTO d VALUES (3, 2)",
        "INSERT INTO d VALUES (4, 3)",
        "CREATE TABLE e (id INTEGER PRIMARY KEY, v INTEGER)",
        "INSERT INTO e VALUES (1, 1)",
        "INSERT INTO e VALUES (2, 2)",
        "INSERT INTO e VALUES (3, 2)",
        "INSERT INTO e VALUES (4, 4)",
    ];

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        // Standard paging
        ("SELECT id FROM a ORDER BY id OFFSET 1 ROWS FETCH FIRST 2 ROWS ONLY", ["2", "3"]),
        ("SELECT id FROM a ORDER BY id FETCH FIRST ROW ONLY", ["1"]),
        ("SELECT id FROM a ORDER BY id FETCH FIRST 3 ROWS ONLY", ["1", "2", "3"]),
        ("SELECT id FROM a ORDER BY id OFFSET 2 ROWS", ["3", "4", "5"]),
        ("SELECT id FROM a ORDER BY id OFFSET 1 ROWS FETCH NEXT 2 ROWS ONLY", ["2", "3"]),
        ("SELECT score FROM a WHERE score IS NOT NULL ORDER BY score DESC FETCH FIRST 1 ROW WITH TIES", ["20", "20"]),
        ("SELECT score FROM a ORDER BY score DESC NULLS LAST FETCH FIRST 2 ROWS WITH TIES", ["20", "20"]),
        ("SELECT score FROM a ORDER BY score DESC NULLS LAST FETCH FIRST 3 ROWS WITH TIES", ["20", "20", "10"]),
        ("SELECT score FROM a ORDER BY score DESC NULLS LAST FETCH FIRST 4 ROWS WITH TIES", ["20", "20", "10", "5"]),
        ("SELECT score FROM a ORDER BY score DESC NULLS LAST OFFSET 1 ROWS FETCH NEXT 2 ROWS WITH TIES", ["20", "10"]),
        ("SELECT id FROM a WHERE id <= 2 UNION ALL SELECT id FROM a WHERE id >= 2 ORDER BY 1 OFFSET 1 ROWS FETCH NEXT 2 ROWS ONLY", ["2", "2"]),
        ("SELECT id FROM a ORDER BY score DESC NULLS LAST OFFSET 1 ROWS FETCH FIRST 2 ROWS ONLY", ["3", "1"]),

        // Multiset set operations
        ("SELECT v FROM d INTERSECT ALL SELECT v FROM e ORDER BY 1", ["1", "2"]),
        ("SELECT v FROM d EXCEPT ALL SELECT v FROM e ORDER BY 1", ["1", "3"]),
        ("SELECT v FROM e INTERSECT ALL SELECT v FROM d ORDER BY 1", ["1", "2"]),
        ("SELECT v FROM e EXCEPT ALL SELECT v FROM d ORDER BY 1", ["2", "4"]),

        // Parenthesized query expressions
        ("(SELECT id FROM a WHERE id = 1) UNION ALL (SELECT id FROM a WHERE id = 2) ORDER BY 1", ["1", "2"]),
        ("(SELECT id FROM a WHERE id = 1) UNION ALL SELECT id FROM a WHERE id = 3 ORDER BY 1", ["1", "3"]),
        ("(SELECT id FROM a ORDER BY id DESC LIMIT 2) UNION ALL (SELECT id FROM a WHERE id = 1) ORDER BY 1", ["1", "4", "5"]),
        ("(SELECT id FROM a WHERE id <= 2) INTERSECT ALL (SELECT id FROM a WHERE id = 2)", ["2"]),
        ("(SELECT id FROM a WHERE id <= 3) UNION ALL (SELECT id FROM a WHERE id >= 3) ORDER BY 1 OFFSET 1 ROWS FETCH FIRST 2 ROWS ONLY", ["2", "3"]),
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
    public void ExecuteQuery_StandardPagingSetAllAndParenthesizedQueries_AnswersAsExpected(
        string sql, string[] expected, bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            foreach (var stmt in Fixture)
            {
                db.ExecuteSQL(stmt);
            }

            var rows = db.ExecuteQuery(sql);

            Assert.Equal(expected, rows.Select(static row => string.Join("|", row.Values.Select(Text))));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
}
