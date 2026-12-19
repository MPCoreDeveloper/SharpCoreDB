// <copyright file="SqliteComparisonAffinityTests.cs" company="MPCoreDeveloper">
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
/// SQLite's comparison affinity and storage-class comparison, on directory and single-file storage: a column applies
/// its affinity to the other operand (<c>id = '1'</c> and <c>id = '1.0'</c> match the integer 1, a REAL 5.0 equals
/// '5.0'), while two operands without affinity compare by storage class (<c>'1' = 1</c> is 0, <c>'2' &lt; 10</c> is 0,
/// <c>10 &lt; '2'</c> is 1) — in comparisons, IN, BETWEEN, simple CASE, NULLIF and the scalar MIN/MAX, on the legacy
/// evaluator, the AST executor and the simple-scan fallbacks. A WHERE naming a column no source has raises SQLite's
/// "no such column: xs" instead of silently matching no row. Every expected result is SQLite 3.49's.
/// </summary>
public sealed class SqliteComparisonAffinityTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SqliteComparisonAffinityTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_CompareAffinity_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_CompareAffinity_Scdb_{Guid.NewGuid():N}.scdb");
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
        "CREATE TABLE cmp (id INTEGER PRIMARY KEY, tx TEXT, r REAL)",
        "INSERT INTO cmp VALUES (1, '5', 2.5)",
        "INSERT INTO cmp VALUES (2, 'abc', 5.0)",
        "INSERT INTO cmp VALUES (3, '1.0', NULL)",
        "CREATE TABLE u (id INTEGER PRIMARY KEY, s TEXT)",
        "INSERT INTO u VALUES (1, 'a')",
        "INSERT INTO u VALUES (2, 'A')",
        "INSERT INTO u VALUES (3, '5')",
        "INSERT INTO u VALUES (4, 'x')",
    ];

    private static readonly (string Sql, string Rows)[] Statements =
    [
        // No affinity: literals and computed expressions compare by storage class (numbers sort before text).
        ("SELECT ('1' = 1) AS a, ('1.0' = 1) AS b, ('1' = '1.0') AS c", "0|0|0"),
        ("SELECT ('2' < 10) AS a, ('10' < 2) AS b, (10 < '2') AS c", "0|0|1"),
        ("SELECT ('2' > 10) AS a, ('2' < '10') AS b, (2 < '10') AS c", "1|0|1"),
        ("SELECT ('1' = 1.0) AS a, (1 = 1.0) AS b, (1 < 1.5) AS c, ('a' > 1) AS d, ('10' > '2') AS e, ('abc' = 'ABC') AS f", "0|1|1|1|0|0"),
        // A column applies its affinity to the other operand.
        ("SELECT id FROM t WHERE id = '1' ORDER BY id", "1"),
        ("SELECT id FROM t WHERE id = '1.0' ORDER BY id", "1"),
        ("SELECT id FROM t WHERE id > '1' ORDER BY id", "2"),
        ("SELECT id FROM t WHERE id = ' 1 ' ORDER BY id", "1"),
        ("SELECT id FROM t WHERE id = 'abc' ORDER BY id", ""),
        ("SELECT id FROM t WHERE id < 'abc' ORDER BY id", "1;2"),
        ("SELECT id FROM t WHERE id = '1' AND upper(name) = 'A' ORDER BY id", "1"),
        ("SELECT id FROM t WHERE t.id = 1 ORDER BY id", "1"),
        ("SELECT id FROM cmp WHERE tx = 5 ORDER BY id", "1"),
        ("SELECT id FROM cmp WHERE tx = 1.0 ORDER BY id", "3"),
        ("SELECT id FROM cmp WHERE tx > 10 ORDER BY id", "1;2"),
        ("SELECT id FROM cmp WHERE r = '5.0' ORDER BY id", "2"),
        ("SELECT id FROM cmp WHERE r = '5' ORDER BY id", "2"),
        ("SELECT id FROM cmp WHERE r = 5 ORDER BY id", "2"),
        ("SELECT id FROM u WHERE s = 'a' ORDER BY id", "1"),
        ("SELECT id FROM u WHERE s = 'A' ORDER BY id", "2"),
        ("SELECT id FROM u WHERE s = 5 ORDER BY id", "3"),
        ("SELECT id FROM u WHERE s = 1.0 ORDER BY id", ""),
        // A computed expression has no affinity; parentheses around a column keep the column's.
        ("SELECT id FROM cmp WHERE id + 0 = '1'", ""),
        ("SELECT id FROM cmp WHERE id + 0 = 1 ORDER BY id", "1"),
        ("SELECT id FROM cmp WHERE (id) = '1' ORDER BY id", "1"),
        ("SELECT id FROM cmp WHERE CAST(id AS TEXT) = '1' ORDER BY id", "1"),
        ("SELECT id FROM cmp WHERE upper(tx) = 'ABC' ORDER BY id", "2"),
        ("SELECT (id + 0) = '1' AS v FROM cmp WHERE id = 1", "0"),
        ("SELECT (id) = '1' AS v FROM cmp WHERE id = 1", "1"),
        // IN, BETWEEN, simple CASE, NULLIF and scalar MIN/MAX use the same comparison rules.
        ("SELECT (1 IN ('1', 2)) AS a, ('1' IN (1,2)) AS b", "0|0"),
        ("SELECT id FROM t WHERE id IN ('1','2') ORDER BY id", "1;2"),
        ("SELECT id FROM t WHERE id + 0 IN ('1',2) ORDER BY id", "2"),
        ("SELECT id FROM t WHERE id IN (SELECT '1') ORDER BY id", "1"),
        ("SELECT ('2' BETWEEN 1 AND 10) AS a", "0"),
        ("SELECT id FROM t WHERE id BETWEEN '1' AND '2' ORDER BY id", "1;2"),
        ("SELECT (id + 0 BETWEEN '1' AND '2') AS v FROM t WHERE id = 1", "0"),
        ("SELECT CASE '1' WHEN 1 THEN 'y' ELSE 'n' END AS v", "n"),
        ("SELECT CASE id WHEN '1' THEN 'y' ELSE 'n' END AS v FROM t WHERE id = 1", "y"),
        ("SELECT nullif('1', 1) AS v, typeof(nullif('1', 1)) AS t, nullif('a','A') AS w", "1|text|a"),
        ("SELECT nullif(id,'1') AS v, typeof(nullif(id,'1')) AS t FROM t WHERE id = 1", "1|integer"),
        ("SELECT max('1', 1) AS v, min('1', 1) AS w, typeof(max('1',1)) AS tv, typeof(min('1',1)) AS tw", "1|1|text|integer"),
        // The AST executor (a subquery or EXISTS forces it): the same rules there.
        ("SELECT (1 = '1') AS a, (id = '1') AS b, (id + 0) = '1' AS c, (id) = '1' AS d FROM t WHERE id = 1 AND EXISTS (SELECT 1)", "0|1|0|1"),
        ("SELECT (1 IN ('1',2)) AS a, ('2' BETWEEN 1 AND 10) AS b, nullif('1',1) AS c, max('1',1) AS d FROM t WHERE id = 1 AND id IN (SELECT id FROM t)", "0|0|1|1"),
        ("SELECT CASE '1' WHEN 1 THEN 'y' ELSE 'n' END AS a, CASE id WHEN '1' THEN 'y' ELSE 'n' END AS b FROM t WHERE id = 1 AND id IN (SELECT id FROM t)", "n|y"),
        ("SELECT id FROM t WHERE id IN ('1','2') AND id IN (SELECT id FROM t) ORDER BY id", "1;2"),
        ("SELECT id FROM t WHERE id + 0 = '1' AND id IN (SELECT id FROM t)", ""),
        ("SELECT count(*) AS c FROM t WHERE id IN ('1','2') AND id IN (SELECT id FROM t)", "2"),
        ("SELECT id FROM t WHERE EXISTS (SELECT 1 FROM cmp WHERE cmp.id = t.id) ORDER BY id", "1;2"),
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
    public void ExecuteQuery_ComparisonAffinityAndFunctions_AnswerAsSqlite(string sql, string expected, bool singleFile)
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
    [InlineData(false, "xs", "SELECT id FROM t WHERE xs = 1")]
    [InlineData(true, "xs", "SELECT id FROM t WHERE xs = 1")]
    [InlineData(false, "xs", "SELECT id FROM t WHERE id = 1 AND xs = 1 ORDER BY id")]
    [InlineData(true, "xs", "SELECT id FROM t WHERE id = 1 AND xs = 1 ORDER BY id")]
    [InlineData(false, "xs", "SELECT id FROM t WHERE upper(xs) = 'A'")]
    [InlineData(true, "xs", "SELECT id FROM t WHERE upper(xs) = 'A'")]
    [InlineData(false, "t.xs", "SELECT id FROM t WHERE t.xs = 1")]
    [InlineData(true, "t.xs", "SELECT id FROM t WHERE t.xs = 1")]
    [InlineData(false, "xs", "SELECT id FROM t WHERE id IN (SELECT id FROM t WHERE xs = 1)")]
    [InlineData(true, "xs", "SELECT id FROM t WHERE id IN (SELECT id FROM t WHERE xs = 1)")]
    public void ExecuteQuery_WhereOnUnknownColumn_ThrowsNoSuchColumn(bool singleFile, string column, string sql)
    {
        var db = Open(singleFile);
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => db.ExecuteQuery(sql));
            Assert.Contains($"no such column: {column}", ex.Message, StringComparison.Ordinal);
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
