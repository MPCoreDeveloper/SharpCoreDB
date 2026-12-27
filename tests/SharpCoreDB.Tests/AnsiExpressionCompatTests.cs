// <copyright file="AnsiExpressionCompatTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// ANSI SQL (ISO/IEC 9075) Phase 1a on both storages: typed literals (<c>DATE '…'</c>, <c>TIME '…'</c>,
/// <c>TIMESTAMP '…'</c>, <c>N'…'</c>, <c>X'…'</c>), the standard string/date functions
/// (<c>CHARACTER_LENGTH</c>, <c>CHAR_LENGTH</c>, <c>OCTET_LENGTH</c>, <c>BIT_LENGTH</c>,
/// <c>POSITION(x IN y)</c>, <c>SUBSTRING(x FROM a FOR b)</c>, <c>TRIM(… FROM …)</c>,
/// <c>EXTRACT(field FROM x)</c>), <c>IS [NOT] DISTINCT FROM</c> and <c>BETWEEN SYMMETRIC</c>.
/// A select-list expression the engine cannot evaluate is refused instead of being answered as its own text
/// (<c>SELECT LEN('abc')</c> used to return <c>"LEN('abc')"</c>).
/// </summary>
public sealed class AnsiExpressionCompatTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiExpressionCompatTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiExpr_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiExpr_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly string[] Fixture =
    [
        "CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)",
        "INSERT INTO t VALUES (1, 1)",
        "INSERT INTO t VALUES (2, NULL)",
        "INSERT INTO t VALUES (3, 2)",
        "CREATE TABLE u (id INTEGER PRIMARY KEY, name TEXT)",
        "INSERT INTO u VALUES (1, 'abxx')",
    ];

    private static string Val(object? value) => value switch
    {
        null or DBNull => "NULL",
        byte[] bytes => Convert.ToHexString(bytes),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static string Rows(IEnumerable<Dictionary<string, object>> rows)
        => string.Join(";", rows.Select(r => string.Join("|", r.Values.Select(Val))));

    private void OnBoth(Action<IDatabase> action)
    {
        IDatabase? dir = null;
        IDatabase? scdb = null;
        try
        {
            dir = _factory.Create(_dirPath, "pw");
            scdb = _factory.Create(_scdbPath, "pw");
            foreach (var stmt in Fixture)
            {
                dir.ExecuteSQL(stmt);
                scdb.ExecuteSQL(stmt);
            }

            action(dir);
            action(scdb);
        }
        finally
        {
            (dir as IDisposable)?.Dispose();
            (scdb as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void TypedLiterals_And_StandardFunctions_And_Predicates_MatchAnsiSql()
    {
        var cases = new (string Sql, string Expected)[]
        {
            ("SELECT DATE '2024-03-05' AS v", "2024-03-05"),
            ("SELECT TIME '12:30:00' AS v", "12:30:00"),
            ("SELECT TIMESTAMP '2024-03-05 12:30:00' AS v", "2024-03-05 12:30:00"),
            ("SELECT N'abc' AS v", "abc"),
            ("SELECT length(X'0102') AS v", "2"),
            ("SELECT CHARACTER_LENGTH('h\u00e9llo') AS a, CHAR_LENGTH('abc') AS b, OCTET_LENGTH('h\u00e9llo') AS c, BIT_LENGTH('ab') AS d", "5|3|6|16"),
            ("SELECT LEN('abc') AS v", "3"),
            ("SELECT POSITION('b' IN 'abc') AS v", "2"),
            ("SELECT SUBSTRING('abcdef' FROM 2 FOR 3) AS v", "bcd"),
            ("SELECT SUBSTRING('abcdef' FROM 2) AS v", "bcdef"),
            ("SELECT TRIM(LEADING 'x' FROM 'xxaxx') AS v", "axx"),
            ("SELECT TRIM(TRAILING 'x' FROM 'xxaxx') AS v", "xxa"),
            ("SELECT TRIM(BOTH 'x' FROM 'xxaxx') AS v", "a"),
            ("SELECT TRIM(LEADING FROM '  a  ') AS v", "a  "),
            ("SELECT EXTRACT(YEAR FROM DATE '2024-03-05') AS y, EXTRACT(MONTH FROM DATE '2024-03-05') AS m, EXTRACT(DAY FROM TIMESTAMP '2024-03-05 12:30:45') AS d", "2024|3|5"),
            ("SELECT EXTRACT(HOUR FROM TIME '12:30:45') AS h, EXTRACT(MINUTE FROM TIME '12:30:45') AS mi", "12|30"),
            ("SELECT (1 IS DISTINCT FROM NULL) AS a, (1 IS DISTINCT FROM 1) AS b, (NULL IS NOT DISTINCT FROM NULL) AS c, (NULL IS DISTINCT FROM NULL) AS d", "1|0|1|0"),
            ("SELECT (3 BETWEEN SYMMETRIC 4 AND 2) AS a, (3 BETWEEN SYMMETRIC 2 AND 4) AS b, (5 BETWEEN SYMMETRIC 4 AND 2) AS c", "1|1|0"),
            // Standard syntax over a table row (the AST parser/evaluator path).
            ("SELECT DATE '2024-03-05' AS d, N'ab' AS n FROM t WHERE id = 1", "2024-03-05|ab"),
            ("SELECT CHARACTER_LENGTH(name) AS l FROM u WHERE id = 1", "4"),
            ("SELECT POSITION('b' IN name) AS p FROM u WHERE id = 1", "2"),
            ("SELECT SUBSTRING(name FROM 2 FOR 2) AS s FROM u WHERE id = 1", "bx"),
            ("SELECT TRIM(LEADING 'x' FROM name) AS tl FROM u WHERE id = 1", "abxx"),
            ("SELECT EXTRACT(YEAR FROM DATE '2024-03-05') AS y FROM u WHERE id = 1", "2024"),
            ("SELECT id FROM t WHERE v IS DISTINCT FROM 1 ORDER BY id", "2;3"),
            ("SELECT id FROM t WHERE v IS NOT DISTINCT FROM NULL ORDER BY id", "2"),
            ("SELECT id FROM t WHERE id BETWEEN SYMMETRIC 2 AND 1 ORDER BY id", "1;2"),
            ("SELECT id FROM t WHERE id NOT BETWEEN SYMMETRIC 2 AND 1 ORDER BY id", "3"),
            ("SELECT id, (v IS DISTINCT FROM 1) AS d FROM t ORDER BY id", "1|0;2|1;3|1"),
            // SQLite-compatible forms that must keep working.
            ("SELECT LENGTH('abc') AS a, upper('abc') AS b, 'a' || 'b' AS c, 1 + 2 AS d", "3|ABC|ab|3"),
            ("SELECT substr('abcdef', 2, 3) AS a, ltrim('xxyxx', 'x') AS b", "bcd|yxx"),
            ("SELECT ltrim('xxyxx', 'x') AS v FROM u WHERE id = 1", "yxx"),

        // SQL:2016 x IS [NOT] JSON [VALUE|SCALAR|ARRAY|OBJECT] [WITH|WITHOUT UNIQUE KEYS] - never unknown.
        ("SELECT ('{\"a\":1}' IS JSON) AS v", "1"),
        ("SELECT ('{\"a\":1}' IS JSON VALUE) AS v", "1"),
        ("SELECT ('{\"a\":1}' IS JSON OBJECT) AS v", "1"),
        ("SELECT ('{\"a\":1}' IS JSON ARRAY) AS v", "0"),
        ("SELECT ('[1,2]' IS JSON ARRAY) AS v", "1"),
        ("SELECT ('42' IS JSON SCALAR) AS v", "1"),
        ("SELECT ('\"x\"' IS JSON SCALAR) AS v", "1"),
        ("SELECT ('null' IS JSON SCALAR) AS v", "1"),
        ("SELECT ('[1]' IS JSON SCALAR) AS v", "0"),
        ("SELECT ('nope' IS JSON) AS v", "0"),
        ("SELECT ('' IS JSON) AS v", "0"),
        ("SELECT (NULL IS JSON) AS v", "0"),
        ("SELECT ('nope' IS NOT JSON) AS v", "1"),
        ("SELECT ('{\"a\":1}' IS NOT JSON) AS v", "0"),
        ("SELECT ('{\"a\":1,\"b\":2}' IS JSON WITH UNIQUE KEYS) AS v", "1"),
        ("SELECT ('{\"a\":1,\"a\":2}' IS JSON WITH UNIQUE KEYS) AS v", "0"),
        ("SELECT ('{\"a\":1,\"a\":2}' IS JSON WITHOUT UNIQUE KEYS) AS v", "1"),
        ("SELECT ('{\"a\":{\"b\":1,\"b\":2}}' IS JSON WITH UNIQUE KEYS) AS v", "0"),
        ("SELECT id FROM t WHERE ('{\"a\":1}' IS JSON) AND id <= 2 ORDER BY id", "1;2"),
        ("SELECT id FROM t WHERE ('nope' IS NOT JSON) AND id = 3 ORDER BY id", "3"),
        ("SELECT name, (name IS JSON) AS j FROM u WHERE id = 1", "abxx|0"),
        };

        OnBoth(db =>
        {
            foreach (var (sql, expected) in cases)
            {
                string actual;
                try
                {
                    actual = Rows(db.ExecuteQuery(sql));
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"Query failed: {sql}", ex);
                }

                Assert.True(expected == actual, $"{sql} → expected [{expected}], got [{actual}]");
            }
        });
    }

    [Fact]
    public void BinaryLiteral_AnswersItsBytes_OnBothStorages()
    {
        OnBoth(db =>
        {
            var rows = db.ExecuteQuery("SELECT X'41' AS v");
            var bytes = Assert.IsType<byte[]>(rows[0]["v"]);
            Assert.Equal(new byte[] { 0x41 }, bytes);
            var fromRow = db.ExecuteQuery("SELECT X'4142' AS v FROM u WHERE id = 1");
            Assert.Equal(new byte[] { 0x41, 0x42 }, Assert.IsType<byte[]>(fromRow[0]["v"]));
        });
    }

    [Fact]
    public void UnsupportedExpressions_AreRefused_InsteadOfAnsweredAsTheirOwnText()
    {
        string[] refused =
        [
            "SELECT ('abc' ILIKE 'a%') AS v",
            "SELECT GETDATE() AS v",
            "SELECT DATE 'not-a-date' AS v",
        ];

        OnBoth(db =>
        {
            foreach (var sql in refused)
            {
                var ex = Assert.Throws<SqlSyntaxException>(() => db.ExecuteQuery(sql));
                Assert.Contains("unsupported expression", ex.Message, StringComparison.OrdinalIgnoreCase);
            }

            // Plain literals, functions and typed literals still answer normally.
            Assert.Equal("1", Val(db.ExecuteQuery("SELECT 'abc' SIMILAR TO 'a.c' AS v")[0]["v"]));
            Assert.Equal("plain", Val(db.ExecuteQuery("SELECT 'plain' AS v")[0]["v"]));
            Assert.Equal("NULL", Val(db.ExecuteQuery("SELECT NULL AS v")[0]["v"]));
            Assert.Contains(Val(db.ExecuteQuery("SELECT TRUE AS v")[0]["v"]), new[] { "True", "1" });
        });
    }
}
