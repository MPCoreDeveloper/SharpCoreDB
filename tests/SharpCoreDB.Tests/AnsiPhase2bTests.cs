// <copyright file="AnsiPhase2bTests.cs" company="MPCoreDeveloper">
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
/// ANSI SQL Phase 2b: standalone and derived <c>VALUES</c>, derived-table column alias lists (<c>AS t(x, y)</c>) and
/// <c>LATERAL</c> joins, on directory and single-file storage.
/// </summary>
public sealed class AnsiPhase2bTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase2bTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase2b_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase2b_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly string[] Fixture =
    [
        "CREATE TABLE a (id INTEGER PRIMARY KEY, name TEXT, b_id INTEGER)",
        "INSERT INTO a VALUES (1, 'a1', 1)",
        "INSERT INTO a VALUES (2, 'a2', 1)",
        "INSERT INTO a VALUES (3, 'a3', 2)",
        "CREATE TABLE b (id INTEGER PRIMARY KEY, v TEXT)",
        "INSERT INTO b VALUES (1, 'one')",
        "INSERT INTO b VALUES (2, 'two')",
    ];

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        // Standalone and derived VALUES
        ("VALUES (1, 'a'), (2, 'b')", ["1|a", "2|b"]),
        ("VALUES (1 + 1, upper('ab'))", ["2|AB"]),
        ("SELECT * FROM (VALUES (1, 'a'), (2, 'b')) AS t(x, y) ORDER BY 1", ["1|a", "2|b"]),
        ("SELECT t.x, t.y FROM (VALUES (1, 'a'), (2, 'b')) AS t(x, y) WHERE t.x > 1", ["2|b"]),
        ("SELECT * FROM (VALUES (1, 'a'), (2, 'b')) AS t(x, y) ORDER BY 1 DESC", ["2|b", "1|a"]),
        ("SELECT a.id, d.val FROM a JOIN (VALUES (1, 'one'), (3, 'three')) AS d(k, val) ON d.k = a.id ORDER BY a.id", ["1|one", "3|three"]),

        // Derived-table column alias lists
        ("SELECT * FROM (SELECT id FROM a WHERE id = 1) AS t(x)", ["1"]),
        ("SELECT t.x FROM (SELECT id FROM a WHERE id = 1) AS t(x)", ["1"]),
        ("SELECT code, label FROM (SELECT id, name FROM a) AS t(code, label) ORDER BY code", ["1|a1", "2|a2", "3|a3"]),
        ("SELECT t.code FROM (SELECT id, name FROM a) AS t(code, label) WHERE t.label = 'a2'", ["2"]),

        // LATERAL joins
        ("SELECT x.id, y.id AS yid FROM a x CROSS JOIN LATERAL (SELECT id FROM b WHERE b.id = x.b_id) y ORDER BY x.id", ["1|1", "2|1", "3|2"]),
        ("SELECT x.id, y.get_id FROM a x CROSS JOIN LATERAL (SELECT id AS get_id FROM b WHERE b.id = x.b_id) AS y(get_id) ORDER BY x.id", ["1|1", "2|1", "3|2"]),
        ("SELECT x.id, y.id FROM a x LEFT JOIN LATERAL (SELECT id FROM b WHERE b.id = x.b_id AND x.id = 1) y ON 1 = 1 ORDER BY x.id", ["1|1", "2|NULL", "3|NULL"]),
        ("SELECT x.id, y.k FROM a x CROSS JOIN LATERAL (VALUES (x.id * 10)) AS y(k) ORDER BY x.id", ["1|10", "2|20", "3|30"]),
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
    public void ExecuteQuery_ValuesDerivedAliasesAndLateral_AnswersAsExpected(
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
