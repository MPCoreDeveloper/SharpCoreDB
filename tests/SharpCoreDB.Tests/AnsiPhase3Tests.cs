// <copyright file="AnsiPhase3Tests.cs" company="MPCoreDeveloper">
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
/// ANSI SQL Phase 3a: aggregate <c>FILTER (WHERE …)</c> and <c>LISTAGG(…) WITHIN GROUP (ORDER BY …)</c>.
/// Runs on directory and single-file storage.
/// </summary>
public sealed class AnsiPhase3Tests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase3Tests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase3_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase3_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly string[] Fixture =
    [
        "CREATE TABLE s (id INTEGER PRIMARY KEY, flag INTEGER, name TEXT, n INTEGER)",
        "INSERT INTO s VALUES (1, 0, 'b', 10)",
        "INSERT INTO s VALUES (2, 1, 'a', 20)",
        "INSERT INTO s VALUES (3, 1, 'c', 30)",
        "INSERT INTO s VALUES (4, 0, 'd', 5)",
        "INSERT INTO s VALUES (5, 1, NULL, 40)",
    ];

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT count(*) FILTER (WHERE id > 2) FROM s", ["3"]),
        ("SELECT count(*) FILTER (WHERE flag = 1), sum(n) FILTER (WHERE flag = 0), count(*) FROM s", ["3|15|5"]),
        ("SELECT flag, count(*) FILTER (WHERE n > 10) AS c FROM s GROUP BY flag ORDER BY flag", ["0|0", "1|3"]),
        ("SELECT count(*) FILTER (WHERE id > 100) FROM s", ["0"]),
        ("SELECT sum(n) FILTER (WHERE id > 100) FROM s", ["NULL"]),
        ("SELECT sum(n) FILTER (WHERE name IS NULL) FROM s", ["40"]),
        ("SELECT COUNT(DISTINCT flag) FILTER (WHERE id < 5) FROM s", ["2"]),
        ("SELECT LISTAGG(name, ',') WITHIN GROUP (ORDER BY name) FROM s", ["a,b,c,d"]),
        ("SELECT flag, LISTAGG(name, '|') WITHIN GROUP (ORDER BY id DESC) AS names FROM s GROUP BY flag ORDER BY flag", ["0|d|b", "1|c|a"]),
        ("SELECT LISTAGG(name, '-') WITHIN GROUP (ORDER BY name DESC) FROM s", ["d-c-b-a"]),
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
    public void ExecuteQuery_AggregateFilterAndListAgg_AnswersAsExpected(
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
