// <copyright file="AnsiPhase1bTests.cs" company="MPCoreDeveloper">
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
/// ANSI SQL (ISO/IEC 9075) Phase 1b, on directory and single-file storage: INTERVAL literals and temporal arithmetic
/// (DATE + INTERVAL, DATE - DATE, TIMESTAMP - TIMESTAMP), ISO-8601 rendering of DATE/TIMESTAMP columns, CAST to
/// DATE/TIME/TIMESTAMP/NUMERIC(p,s)/BOOLEAN (and refusal of invalid dates), SIMILAR TO, quantified comparisons
/// (= ANY / SOME / &gt; ALL) and the UNIQUE (subquery) predicate.
/// </summary>
public sealed class AnsiPhase1bTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase1bTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_Ansi1b_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_Ansi1b_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly string[] Fixture =
    [
        "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)",
        "INSERT INTO t VALUES (1, 'a')",
        "INSERT INTO t VALUES (2, 'b')",
        "CREATE TABLE b (id INTEGER PRIMARY KEY, label TEXT)",
        "INSERT INTO b VALUES (1, 'p')",
        "INSERT INTO b VALUES (2, 'q')",
        "INSERT INTO b VALUES (3, NULL)",
        "CREATE TABLE e (id INTEGER)",
        "CREATE TABLE dup (v INTEGER)",
        "INSERT INTO dup VALUES (1)",
        "INSERT INTO dup VALUES (1)",
        "INSERT INTO dup VALUES (2)",
        "CREATE TABLE st (id INTEGER PRIMARY KEY, d DATE, ts TIMESTAMP, tm TIME)",
        "INSERT INTO st VALUES (1, '2024-01-02', '2024-01-02 03:04:05', '03:04:05')",
    ];

    private static readonly (string Sql, string Rows)[] Statements =
    [
        // INTERVAL literals and temporal arithmetic.
        ("SELECT INTERVAL '1' DAY AS v", "P1D"),
        ("SELECT INTERVAL '2' HOURS AS v", "PT2H"),
        ("SELECT INTERVAL '1' YEAR AS y, INTERVAL '3' MONTH AS m, INTERVAL '30' SECOND AS s", "P1Y|P3M|PT30S"),
        ("SELECT DATE '2024-01-31' + INTERVAL '1' DAY AS v", "2024-02-01"),
        ("SELECT DATE '2024-03-01' - INTERVAL '1' DAY AS v", "2024-02-29"),
        ("SELECT DATE '2024-01-31' + INTERVAL '1' MONTH AS v", "2024-02-29"),
        ("SELECT TIMESTAMP '2024-03-05 12:30:00' + INTERVAL '90' MINUTE AS v", "2024-03-05 14:00:00"),
        ("SELECT TIMESTAMP '2024-03-05 12:30:00' - INTERVAL '2' HOUR AS v", "2024-03-05 10:30:00"),
        ("SELECT DATE '2024-03-05' - DATE '2024-03-01' AS v", "P4D"),
        ("SELECT TIMESTAMP '2024-03-05 13:00:00' - TIMESTAMP '2024-03-05 12:00:00' AS v", "PT1H"),
        ("SELECT (DATE '2024-03-05' - DATE '2024-03-01') = INTERVAL '4' DAY AS v", "1"),
        ("SELECT INTERVAL '1' DAY + INTERVAL '6' HOUR AS v", "P1DT6H"),
        // CAST to temporal, scaled numeric and boolean.
        ("SELECT CAST('2024-03-05' AS DATE) AS v", "2024-03-05"),
        ("SELECT CAST('2024-03-05 12:30:00' AS TIMESTAMP) AS v", "2024-03-05 12:30:00"),
        ("SELECT CAST('12:30:45' AS TIME) AS v", "12:30:45"),
        ("SELECT CAST('2024-03-05 12:30:45' AS DATE) AS d, CAST('2024-03-05 12:30:45' AS TIME) AS t", "2024-03-05|12:30:45"),
        ("SELECT CAST('12.345' AS NUMERIC(10,2)) AS a, CAST('12.345' AS DECIMAL(10,2)) AS b", "12.35|12.35"),
        ("SELECT CAST('2.5' AS NUMERIC(10,0)) AS v", "3"),
        ("SELECT CAST('TRUE' AS BOOLEAN) AS a, CAST('FALSE' AS BOOLEAN) AS b, CAST(1 AS BOOLEAN) AS c, CAST(0 AS BOOLEAN) AS d", "true|false|true|false"),
        // Temporal columns render as ISO-8601, not the machine's date format.
        ("SELECT id, d, ts, tm FROM st", "1|2024-01-02|2024-01-02 03:04:05|03:04:05"),
        // SIMILAR TO: whole-value match, SQL wildcards and regex atoms.
        ("SELECT ('abc' SIMILAR TO 'a.c') AS v", "1"),
        ("SELECT ('abc' SIMILAR TO 'a%') AS a, ('abc' SIMILAR TO 'a_c') AS b, ('abc' SIMILAR TO 'abd') AS c, ('abc' SIMILAR TO 'A.C') AS d", "1|1|0|0"),
        ("SELECT ('abc' NOT SIMILAR TO 'a.c') AS a, ('abc' NOT SIMILAR TO 'x%') AS b", "0|1"),
        ("SELECT (NULL SIMILAR TO 'a%') AS v", "NULL"),
        ("SELECT id FROM t WHERE name SIMILAR TO '[ab]' ORDER BY id", "1;2"),
        ("SELECT id FROM t WHERE name NOT SIMILAR TO 'a%' ORDER BY id", "2"),
        // Quantified comparisons and the UNIQUE predicate.
        ("SELECT (1 = ANY (SELECT id FROM b)) AS a, (5 > ALL (SELECT id FROM b)) AS b2, (1 = SOME (SELECT id FROM b)) AS c", "1|1|1"),
        ("SELECT (9 = ANY (SELECT id FROM b)) AS a, (2 > ALL (SELECT id FROM b)) AS b2", "0|0"),
        ("SELECT (1 = ANY (SELECT id FROM e)) AS a, (1 = ALL (SELECT id FROM e)) AS b, UNIQUE (SELECT id FROM e) AS c", "0|1|1"),
        ("SELECT UNIQUE (SELECT id FROM b) AS v", "1"),
        ("SELECT UNIQUE (SELECT v FROM dup) AS v", "0"),
        ("SELECT UNIQUE (SELECT v FROM dup WHERE v = 2) AS v", "1"),
        ("SELECT (1 = ANY (SELECT NULL)) AS a, (1 = ALL (SELECT NULL)) AS b", "NULL|NULL"),
        ("SELECT (2 > ANY (SELECT 1 UNION ALL SELECT NULL)) AS a, (1 > ALL (SELECT 0 UNION ALL SELECT NULL)) AS b", "1|NULL"),
        ("SELECT id FROM b WHERE id = ANY (SELECT id FROM b WHERE id > 1) ORDER BY id", "2;3"),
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
    public void ExecuteQuery_AnsiPhase1bExpressions_AnswerAsStandardSql(string sql, string expected, bool singleFile)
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
    [InlineData(false, "SELECT CAST('not-a-date' AS DATE) AS v", "invalid DATE value")]
    [InlineData(true, "SELECT CAST('not-a-date' AS DATE) AS v", "invalid DATE value")]
    [InlineData(false, "SELECT CAST('2024-13-40' AS TIMESTAMP) AS v", "invalid TIMESTAMP value")]
    [InlineData(true, "SELECT CAST('2024-13-40' AS TIMESTAMP) AS v", "invalid TIMESTAMP value")]
    [InlineData(false, "SELECT CAST('maybe' AS BOOLEAN) AS v", "invalid BOOLEAN value")]
    [InlineData(true, "SELECT CAST('maybe' AS BOOLEAN) AS v", "invalid BOOLEAN value")]
    public void ExecuteQuery_InvalidCast_Throws(bool singleFile, string sql, string expectedMessage)
    {
        var db = Open(singleFile);
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => db.ExecuteQuery(sql));
            Assert.Contains(expectedMessage, ex.Message, StringComparison.Ordinal);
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
        bool flag => flag ? "true" : "false",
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
