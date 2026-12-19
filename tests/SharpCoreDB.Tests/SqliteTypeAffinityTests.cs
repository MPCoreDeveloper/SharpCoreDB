// <copyright file="SqliteTypeAffinityTests.cs" company="MPCoreDeveloper">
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
/// SQLite's CAST, NUMERIC affinity, ASCII-only case mapping, abs() over text and integer-preserving SUM on the AST
/// paths, on directory and single-file storage. CAST('1e3' AS INTEGER) answered 1000 instead of the integer prefix 1,
/// a NUMERIC column kept '7.0' as the real 7.0 instead of the integer 7, upper/lower mapped non-ASCII letters, abs()
/// of text answered an integer instead of a real, and SUM in a window or recursive CTE was boxed as a real because
/// `allIntegral ? (long)total : total` unified to double. Every expected result is SQLite 3.49's.
/// </summary>
public sealed class SqliteTypeAffinityTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SqliteTypeAffinityTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_TypeAffinity_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_TypeAffinity_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly string[] Fixture =
    [
        "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, score REAL, n INTEGER)",
        "INSERT INTO t VALUES (1, 'a', 1.5, 10)",
        "INSERT INTO t VALUES (2, 'b', NULL, 20)",
        "CREATE TABLE ty (i INTEGER, t TEXT, r REAL, n NUMERIC)",
        "INSERT INTO ty VALUES ('12', 34, '3.5', '7.0')",
        "CREATE TABLE tu (id INTEGER PRIMARY KEY, n NUMERIC, t TEXT)",
        "INSERT INTO tu VALUES (1, '1.0', 7)",
    ];

    private static readonly (string Sql, string Rows)[] Statements =
    [
        ("SELECT typeof(CAST('1e3' AS INTEGER)) AS a, CAST('1e3' AS INTEGER) AS b, CAST('0x10' AS INTEGER) AS c, CAST(' 12abc' AS INTEGER) AS d, CAST('-12.9' AS INTEGER) AS e, CAST('12.9' AS INTEGER) AS f, CAST('abc' AS INTEGER) AS g",
            "integer|1|0|12|-12|12|0"),
        ("SELECT CAST('12abc' AS INTEGER) AS a, CAST('  12 ' AS INTEGER) AS b, CAST('12.9' AS INTEGER) AS c, CAST(12.9 AS INTEGER) AS d, CAST(-12.9 AS INTEGER) AS e, CAST('abc' AS REAL) AS f, CAST(NULL AS INTEGER) AS g",
            "12|12|12|12|-12|0.0|NULL"),
        ("SELECT CAST('12abc' AS REAL) AS a, CAST('1e3' AS REAL) AS b, CAST('0x10' AS REAL) AS c, CAST(' 3.5x' AS REAL) AS d, typeof(CAST('1e3' AS REAL)) AS e",
            "12.0|1000.0|0.0|3.5|real"),
        ("SELECT CAST('1e3' AS NUMERIC) AS a, typeof(CAST('1e3' AS NUMERIC)) AS b, CAST('7.0' AS NUMERIC) AS c, typeof(CAST('7.0' AS NUMERIC)) AS d, CAST('7.5' AS NUMERIC) AS e, typeof(CAST('7.5' AS NUMERIC)) AS f",
            "1000|integer|7|integer|7.5|real"),
        ("SELECT upper('héllo') AS a, lower('HÉLLO') AS b, upper('abc') AS c, lower('ABC') AS d",
            "HéLLO|hÉllo|ABC|abc"),
        ("SELECT upper(NULL) AS a, lower(NULL) AS b",
            "NULL|NULL"),
        ("SELECT abs(-3) AS a, abs('-5') AS b, typeof(abs('-5')) AS c, abs('12abc') AS d, typeof(abs('12abc')) AS e, abs(-3.5) AS f, abs('-3.5') AS g, abs(NULL) AS h",
            "3|5.0|real|12.0|real|3.5|3.5|NULL"),
        ("SELECT abs('abc') AS a, typeof(abs('abc')) AS b",
            "0.0|real"),
        ("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 5) SELECT sum(n) AS s, typeof(sum(n)) AS ts FROM r",
            "15|integer"),
        ("SELECT id, sum(id) OVER (ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS s, typeof(sum(id) OVER (ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW)) AS ts FROM t ORDER BY id",
            "1|1|integer;2|3|integer"),
        // The AST path (a subquery forces it): the same functions there.
        ("SELECT abs('-5') AS a, typeof(abs('-5')) AS b, upper('héllo') AS c, lower('HÉLLO') AS d FROM t WHERE id = 1 AND id IN (SELECT id FROM t)",
            "5.0|real|HéLLO|hÉllo"),
        ("SELECT i, t, r, n, typeof(i) AS ti, typeof(t) AS tt, typeof(r) AS tr, typeof(n) AS tn FROM ty",
            "12|34|3.5|7|integer|text|real|integer"),
        ("SELECT n, typeof(n) AS tn, n + 1 AS np, typeof(n + 1) AS tnp, abs(n) AS na, typeof(abs(n)) AS tna, sum(n) AS ns, typeof(sum(n)) AS tns, avg(n) AS nav, typeof(avg(n)) AS tnav FROM ty",
            "7|integer|8|integer|7|integer|7|integer|7.0|real"),
    ];

    public static TheoryData<string, string, bool> StatementsOnBothStorages
    {
        get
        {
            var data = new TheoryData<string, string, bool>();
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
    public void ExecuteQuery_CastAffinityAndFunctions_AnswerAsSqlite(string sql, string expected, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Assert.Equal(expected, Dump(db, sql));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Update_NumericAndTextAffinity_NormalizesAsSqlite(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("UPDATE tu SET n = '9.0', t = 42 WHERE id = 1");
            Assert.Equal("9|integer|42|text", Dump(db, "SELECT n, typeof(n) AS tn, t, typeof(t) AS tt FROM tu WHERE id = 1"));

            db.ExecuteSQL("UPDATE tu SET n = '9.5' WHERE id = 1");
            Assert.Equal("9.5|real", Dump(db, "SELECT n, typeof(n) AS tn FROM tu WHERE id = 1"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Insert_NumericAffinityViaParameters_NormalizesAsSqlite(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL(
                "INSERT INTO tu (id, n, t) VALUES (2, @n, @t)",
                new Dictionary<string, object?> { ["@n"] = "7.0", ["@t"] = 99 });
            Assert.Equal("2|7|integer|99|text", Dump(db, "SELECT id, n, typeof(n) AS tn, t, typeof(t) AS tt FROM tu WHERE id = 2"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static string Dump(IDatabase db, string sql) =>
        string.Join(";", db.ExecuteQuery(sql).Select(row => string.Join("|", row.Values.Select(Val))));

    private static string Val(object? value) => value switch
    {
        null or DBNull => "NULL",
        byte[] bytes => Convert.ToHexString(bytes),
        double real => FormatReal(real),
        float real => FormatReal(real),
        decimal number => number.ToString(CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static string FormatReal(double value)
    {
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        return double.IsFinite(value) && !text.Contains('.') && !text.Contains('E') ? text + ".0" : text;
    }

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        foreach (var sql in Fixture)
        {
            db.ExecuteSQL(sql);
        }

        return db;
    }
}
