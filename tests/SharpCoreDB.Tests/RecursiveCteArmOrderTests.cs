// <copyright file="RecursiveCteArmOrderTests.cs" company="MPCoreDeveloper">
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
/// A recursive CTE with more than one recursive arm returns its rows in SQLite's order. SQLite takes one row at a time
/// from its queue and runs every recursive arm on it; the engine ran each arm over the whole previous step, so
/// <c>SELECT x*2 … UNION ALL SELECT x*2+1 …</c> answered 1, 2, 3, 4, 6, 5, 7 where SQLite answers 1 to 7 in order.
/// Each expected result is SQLite 3.53's, on both storages.
/// </summary>
public sealed class RecursiveCteArmOrderTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public RecursiveCteArmOrderTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_RecursiveCteArmOrderTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_RecursiveCteArmOrderTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private sealed record Script(string[] Statements, string Query, string[] Expected);

    private static readonly Script[] Scripts =
    [
        new(
            [],
            "WITH RECURSIVE r(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM r WHERE x < 3 UNION ALL SELECT x+10 FROM r WHERE x < 3) SELECT x FROM r",
            ["1", "2", "11", "3", "12"]),
        new(
            [],
            "WITH RECURSIVE r(x) AS (SELECT 1 UNION SELECT x*2 FROM r WHERE x < 8 UNION SELECT x*3 FROM r WHERE x < 8) SELECT x FROM r",
            ["1", "2", "3", "4", "6", "9", "8", "12", "18"]),
        new(
            [],
            "WITH RECURSIVE r(x,d) AS (SELECT 1,0 UNION ALL SELECT x*2,d+1 FROM r WHERE d < 2 UNION ALL SELECT x*2+1,d+1 FROM r WHERE d < 2) SELECT x FROM r",
            ["1", "2", "3", "4", "5", "6", "7"]),
        new(
            [],
            "WITH RECURSIVE r(x,d) AS (SELECT 1,0 UNION ALL SELECT x*2,d+1 FROM r WHERE d < 3 UNION ALL SELECT x*2+1,d+1 FROM r WHERE d < 3) SELECT x FROM r",
            ["1", "2", "3", "4", "5", "6", "7", "8", "9", "10", "11", "12", "13", "14", "15"]),
        new(
            [],
            "WITH RECURSIVE r(x,d) AS (SELECT 1,0 UNION ALL SELECT x*2,d+1 FROM r WHERE d < 3 UNION ALL SELECT x*2+1,d+1 FROM r WHERE d < 3 LIMIT 5) SELECT x FROM r",
            ["1", "2", "3", "4", "5"]),
        new(
            [],
            "WITH RECURSIVE r(x,d) AS (SELECT 1,0 UNION ALL SELECT x*2,d+1 FROM r WHERE d < 3 UNION ALL SELECT x*2+1,d+1 FROM r WHERE d < 3) SELECT x FROM r LIMIT 4",
            ["1", "2", "3", "4"]),
        new(
            [],
            "WITH RECURSIVE r(x) AS (SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT x+10 FROM r WHERE x < 10 UNION ALL SELECT x+100 FROM r WHERE x < 10) SELECT x FROM r",
            ["1", "2", "11", "101", "12", "102"]),
        new(
            [],
            "WITH RECURSIVE r(x) AS (SELECT 1 UNION SELECT x*2 FROM r WHERE x < 20 UNION SELECT x+3 FROM r WHERE x < 20) SELECT x FROM r",
            ["1", "2", "4", "5", "8", "7", "10", "16", "11", "14", "20", "13", "32", "19", "22", "28", "17", "26", "38", "34"]),
        new(
            [],
            "WITH RECURSIVE r(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM r WHERE x < 5) SELECT x FROM r",
            ["1", "2", "3", "4", "5"]),
        new(
            [
                "CREATE TABLE e(a INTEGER, b INTEGER)",
                "INSERT INTO e VALUES (1, 2)",
                "INSERT INTO e VALUES (1, 3)",
                "INSERT INTO e VALUES (2, 4)",
                "INSERT INTO e VALUES (3, 5)",
            ],
            "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT b FROM e JOIN r ON e.a = r.n UNION ALL SELECT n * 100 FROM r WHERE n < 3) SELECT n FROM r",
            ["1", "2", "3", "100", "4", "200", "5"]),
    ];

    public static TheoryData<int, bool> Cases()
    {
        var data = new TheoryData<int, bool>();
        for (int i = 0; i < Scripts.Length; i++)
        {
            data.Add(i, false);
            data.Add(i, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ExecuteQuery_RecursiveCte_ReturnsRowsInSqliteOrder(int index, bool singleFile)
    {
        var script = Scripts[index];
        var db = Open(singleFile);
        try
        {
            foreach (var statement in script.Statements)
            {
                db.ExecuteSQL(statement);
            }

            Assert.Equal(script.Expected, Rows(db, script.Query));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static IEnumerable<string> Rows(IDatabase db, string sql) =>
        db.ExecuteQuery(sql).Select(static r => string.Join("|", r.Values.Select(Text)));

    private static string Text(object? value) => value switch
    {
        null or DBNull => "NULL",
        double d when d == Math.Floor(d) => ((long)d).ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    private IDatabase Open(bool singleFile) => _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
}
