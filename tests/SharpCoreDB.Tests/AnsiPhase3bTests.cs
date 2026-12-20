// <copyright file="AnsiPhase3bTests.cs" company="MPCoreDeveloper">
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
/// ANSI SQL Phase 3b: <c>GROUP BY ROLLUP</c>, <c>CUBE</c> and <c>GROUPING SETS</c> with <c>GROUPING(…)</c>.
/// Runs on directory and single-file storage.
/// </summary>
public sealed class AnsiPhase3bTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase3bTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase3b_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase3b_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly string[] Fixture =
    [
        "CREATE TABLE s (id INTEGER PRIMARY KEY, flag INTEGER, b_id INTEGER, n INTEGER)",
        "INSERT INTO s VALUES (1, 0, 10, 1)",
        "INSERT INTO s VALUES (2, 0, 20, 2)",
        "INSERT INTO s VALUES (3, 1, 10, 3)",
        "INSERT INTO s VALUES (4, 1, 20, 4)",
    ];

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT flag, COUNT(*) AS c FROM s GROUP BY ROLLUP(flag) ORDER BY flag", ["NULL|4", "0|2", "1|2"]),
        ("SELECT flag, COUNT(*) AS c FROM s GROUP BY CUBE(flag) ORDER BY flag", ["NULL|4", "0|2", "1|2"]),
        ("SELECT flag, COUNT(*) AS c FROM s GROUP BY GROUPING SETS ((flag), ()) ORDER BY flag", ["NULL|4", "0|2", "1|2"]),
        ("SELECT flag, GROUPING(flag) AS g, COUNT(*) AS c FROM s GROUP BY ROLLUP(flag) ORDER BY flag", ["NULL|1|4", "0|0|2", "1|0|2"]),
        (
            "SELECT flag, b_id, GROUPING(flag, b_id) AS g, COUNT(*) AS c FROM s GROUP BY ROLLUP(flag, b_id) ORDER BY flag, b_id",
            ["NULL|NULL|3|4", "0|NULL|1|2", "0|10|0|1", "0|20|0|1", "1|NULL|1|2", "1|10|0|1", "1|20|0|1"]),
        (
            "SELECT flag, b_id, COUNT(*) AS c FROM s GROUP BY CUBE(flag, b_id) ORDER BY flag, b_id",
            ["NULL|NULL|4", "NULL|10|2", "NULL|20|2", "0|NULL|2", "0|10|1", "0|20|1", "1|NULL|2", "1|10|1", "1|20|1"]),
        (
            "SELECT flag, b_id, GROUPING(flag) AS gf, GROUPING(b_id) AS gb, COUNT(*) AS c FROM s GROUP BY GROUPING SETS ((flag), (b_id), ()) ORDER BY flag, b_id",
            ["NULL|NULL|1|1|4", "NULL|10|1|0|2", "NULL|20|1|0|2", "0|NULL|0|1|2", "1|NULL|0|1|2"]),
        (
            "SELECT flag, b_id, COUNT(*) AS c FROM s GROUP BY flag, ROLLUP(b_id) ORDER BY flag, b_id",
            ["0|NULL|2", "0|10|1", "0|20|1", "1|NULL|2", "1|10|1", "1|20|1"]),
        ("SELECT flag, GROUPING(flag) AS g, COUNT(*) AS c FROM s GROUP BY flag ORDER BY flag", ["0|0|2", "1|0|2"]),
        ("SELECT flag, COUNT(*) AS c FROM s GROUP BY ROLLUP(flag) HAVING COUNT(*) > 2 ORDER BY flag", ["NULL|4"]),
        ("SELECT COUNT(*) AS c FROM s WHERE id > 100 GROUP BY GROUPING SETS (())", ["0"]),
    ];

    public static TheoryData<string, string[], bool> StatementsOnBothStorages
    {
        get
        {
            var data = new TheoryData<string, string[], bool>();
            foreach (bool singleFile in (bool[])[false, true])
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
    public void ExecuteQuery_GroupingSets_AnswersAsExpected(string sql, string[] expected, bool singleFile)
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
