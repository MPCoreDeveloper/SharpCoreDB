// <copyright file="SqliteSweepTests.cs" company="MPCoreDeveloper">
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
using System.Numerics;
using Xunit;

/// <summary>
/// A sweep of statements against SQLite 3.53, each expected result SQLite's own, on both storages. It covers what the
/// sweep found the engine answering differently:
/// <list type="bullet">
/// <item>select-list aliases written without AS, and WHERE aliases over a CTE, a view, a derived table or in a subquery;</item>
/// <item>the postfix NULL tests <c>x ISNULL</c>, <c>x NOTNULL</c> and <c>x NOT NULL</c>;</item>
/// <item><c>WHERE true</c> (which matched no row), and <c>COUNT(*)</c> with GROUP BY (which counted the whole table);</item>
/// <item>UPSERT: a DO UPDATE WHERE over <c>excluded</c> or the table, and <c>excluded</c> of a column left to its DEFAULT;</item>
/// <item>RETURNING an expression or an alias, and of an unknown column;</item>
/// <item><c>strftime</c> week numbers and <c>timediff</c>;</item>
/// <item>integer overflow, which SQLite answers as a REAL;</item>
/// <item>collations: RTRIM, and NOCASE in GROUP BY, DISTINCT, MIN and MAX;</item>
/// <item>window functions, date modifiers, CAST and the error wording of a missing table or a UNIQUE violation.</item>
/// </list>
/// Groups come out in key order, as SQLite's do.
/// </summary>
public sealed class SqliteSweepTests : IDisposable
{
    private static readonly string[] Scores =
    [
        "CREATE TABLE s(id INTEGER PRIMARY KEY, g TEXT, v INTEGER, n TEXT)",
        "INSERT INTO s VALUES (1, 'a', 10, 'Bob')",
        "INSERT INTO s VALUES (2, 'a', 20, 'alice')",
        "INSERT INTO s VALUES (3, 'b', 20, 'Carl')",
        "INSERT INTO s VALUES (4, 'b', NULL, 'dave')",
        "INSERT INTO s VALUES (5, 'c', 50, 'Eve')",
    ];

    private static readonly string[] Stock =
    [
        "CREATE TABLE u(id INTEGER PRIMARY KEY, name TEXT UNIQUE, qty INTEGER DEFAULT 0)",
        "INSERT INTO u VALUES (1, 'x', 5)",
        "INSERT INTO u VALUES (2, 'y', 7)",
    ];

    private static readonly string[] Abc =
    [
        "CREATE TABLE t(a INTEGER, b TEXT, c INTEGER)",
        "INSERT INTO t VALUES (1, 'x', 10)",
        "INSERT INTO t VALUES (2, 'y', 20)",
        "INSERT INTO t VALUES (3, 'x', 30)",
    ];

    private static readonly string[] AbcTwo =
    [
        "CREATE TABLE t(a INTEGER, b TEXT, c INTEGER)",
        "INSERT INTO t VALUES (1, 'x', 10)",
        "INSERT INTO t VALUES (2, 'y', 20)",
    ];

    private static readonly string[] Nulls =
    [
        "CREATE TABLE t(a INTEGER, b TEXT)",
        "INSERT INTO t VALUES (1, NULL)",
        "INSERT INTO t VALUES (NULL, 'y')",
        "INSERT INTO t VALUES (3, 'z')",
    ];

    private static readonly string[] StockNotes =
    [
        "CREATE TABLE u(id INTEGER PRIMARY KEY, name TEXT UNIQUE, qty INTEGER DEFAULT 0, note TEXT DEFAULT 'n/a', z TEXT)",
        "INSERT INTO u VALUES (1, 'x', 5, 'a', 'b')",
        "INSERT INTO u VALUES (2, 'y', 7, 'c', 'd')",
    ];

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SqliteSweepTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_Sweep_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_Sweep_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    /// <summary>A script: its setup, the statement under test, and either SQLite's rows or SQLite's error.</summary>
    private sealed record Script(string[] Statements, string Statement, string[]? Expected, string? Error);

    private static readonly Script[] Scripts =
    [
        new([.. Abc], "SELECT a * 2 d FROM t WHERE d > 4", ["6"], null),
        new([.. Abc], "SELECT a k FROM t WHERE k = 2", ["2"], null),
        new([.. Abc], "SELECT a k, b v FROM t WHERE k > 1 AND v = 'x'", ["3|x"], null),
        new([.. Abc], "SELECT UPPER(b) u FROM t WHERE u = 'Y'", ["Y"], null),
        new([.. Abc], "SELECT CASE WHEN a > 1 THEN 'big' ELSE 'small' END sz FROM t WHERE sz = 'small'", ["small"], null),
        new([.. Abc], "SELECT 'lit' w, a FROM t WHERE w = 'lit' AND a = 1", ["lit|1"], null),
        new([.. Abc], "SELECT a \"my k\" FROM t WHERE \"my k\" = 3", ["3"], null),
        new([.. Abc], "SELECT t.a k FROM t WHERE k = 3", ["3"], null),
        new([.. Abc], "SELECT COUNT(*) n FROM t WHERE n > 0", null, "misuse of aggregate: COUNT()"),
        new([.. Abc], "SELECT a, b FROM t WHERE a = 1", ["1|x"], null),
        new([.. Abc], "SELECT a COLLATE NOCASE FROM t WHERE a = 1", ["1"], null),
        new([.. Abc], "SELECT b IS NULL FROM t WHERE a = 1", ["0"], null),
        new([.. Abc], "SELECT CAST(a AS TEXT) s FROM t WHERE s = '2'", ["2"], null),
        new([.. Abc], "WITH w AS (SELECT a FROM t) SELECT a * 2 AS d FROM w WHERE d > 4", ["6"], null),
        new([.. Abc], "WITH w AS (SELECT a, c FROM t) SELECT a * 2 d FROM w WHERE d > 4 ORDER BY d", ["6"], null),
        new([.. Abc], "WITH w(x) AS (SELECT a FROM t) SELECT x * 2 AS d FROM w WHERE d > 4", ["6"], null),
        new([.. Abc], "WITH w(d) AS (SELECT a FROM t) SELECT d * 10 AS d FROM w WHERE d > 2", ["30"], null),
        new([.. Abc], "WITH w AS (SELECT a AS d FROM t) SELECT d * 10 AS d FROM w WHERE d > 2", ["30"], null),
        new([.. Abc], "WITH w AS (SELECT * FROM t) SELECT a * 2 AS c FROM w WHERE c = 20", ["4"], null),
        new([.. Abc], "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 5) SELECT n * 2 AS m FROM r WHERE m > 6", ["8", "10"], null),
        new([.. Abc], "SELECT a * 2 AS d FROM (SELECT a FROM t) WHERE d > 4", ["6"], null),
        new([.. Abc], "SELECT a * 2 AS d FROM (SELECT a FROM t) AS s WHERE d > 4", ["6"], null),
        new([.. Abc], "SELECT k * 2 AS d FROM (SELECT a AS k FROM t) WHERE d > 4", ["6"], null),
        new([.. Abc], "SELECT k * 2 AS k FROM (SELECT a AS k FROM t) WHERE k > 2", ["6"], null),
        new([.. Abc], "SELECT a * 2 AS b FROM (SELECT a, b FROM t) WHERE b = 'x'", ["2", "6"], null),
        new([.. Abc], "SELECT x.a * 2 AS d FROM (SELECT a FROM t) x JOIN t ON t.a = x.a WHERE d > 2", ["4", "6"], null),
        new([.. Abc, "CREATE VIEW v AS SELECT a FROM t"], "SELECT a * 2 AS d FROM v WHERE d > 4", ["6"], null),
        new([.. AbcTwo], "SELECT a * 2 AS d FROM t, (SELECT c AS e FROM t) WHERE d > 2 AND e = 10", ["4"], null),
        new([.. AbcTwo], "SELECT a * 2 AS e FROM t, (SELECT c AS e FROM t) s WHERE e = 10", ["2", "4"], null),
        new([.. AbcTwo], "SELECT a AS x, b y FROM t WHERE x = 1 OR y = 'y' ORDER BY x", ["1|x", "2|y"], null),
        new([.. AbcTwo], "SELECT a ISNULL FROM t", ["0", "0"], null),
        new(["CREATE TABLE t(a INTEGER, b TEXT, c INTEGER)", "INSERT INTO t VALUES (1, 'x', 10)"], "SELECT a NOTNULL FROM t", ["1"], null),
        new(["CREATE TABLE t(a INTEGER, b TEXT, c INTEGER)", "INSERT INTO t VALUES (1, 'x', 10)"], "SELECT a d FROM t GROUP BY d", ["1"], null),
        new(["CREATE TABLE t(a INTEGER, b TEXT, c INTEGER)", "INSERT INTO t VALUES (1, 'x', 10)"], "SELECT a d FROM t ORDER BY d DESC", ["1"], null),
        new(["CREATE TABLE t(a INTEGER, b TEXT, c INTEGER)", "INSERT INTO t VALUES (1, 'x', 10)"], "SELECT x.a d FROM t x WHERE d = 1", ["1"], null),
        new(["CREATE TABLE t(a INTEGER, b TEXT, c INTEGER)", "INSERT INTO t VALUES (1, 'x', 10)"], "SELECT (SELECT MAX(a) m FROM t) n FROM t WHERE n = 1", ["1"], null),
        new(["CREATE TABLE t(a INTEGER, b TEXT, c INTEGER)", "INSERT INTO t VALUES (1, 'x', 10)"], "SELECT a FROM t WHERE a IN (SELECT a k FROM t WHERE k = 1)", ["1"], null),
        new([.. AbcTwo], "SELECT a FROM t WHERE EXISTS (SELECT c * 2 AS k FROM t u WHERE k = 40 AND u.a = t.a)", ["2"], null),
        new([.. AbcTwo], "WITH w AS (SELECT a * 3 AS k FROM t WHERE k > 3) SELECT k FROM w", ["6"], null),
        new([.. AbcTwo], "WITH w AS (SELECT a AS k FROM t) SELECT (SELECT k * 2 AS m FROM w WHERE m = 4) AS z FROM t WHERE a = 1", ["4"], null),
        new([.. AbcTwo], "SELECT a NOTNULL n FROM t WHERE n = 1", ["1", "1"], null),
        new(["CREATE TABLE t(a INTEGER)", "INSERT INTO t VALUES (1)"], "SELECT CASE WHEN a > 0 THEN 'p' END sz FROM t", ["p"], null),
        new([.. Nulls], "SELECT a ISNULL FROM t", ["0", "1", "0"], null),
        new([.. Nulls], "SELECT a NOTNULL FROM t", ["1", "0", "1"], null),
        new([.. Nulls], "SELECT a NOT NULL FROM t", ["1", "0", "1"], null),
        new([.. Nulls], "SELECT a IS NOT NULL FROM t", ["1", "0", "1"], null),
        new([.. Nulls], "SELECT b FROM t WHERE a ISNULL", ["y"], null),
        new([.. Nulls], "SELECT b FROM t WHERE a NOTNULL ORDER BY b", ["NULL", "z"], null),
        new([.. Nulls], "SELECT a FROM t WHERE b NOT NULL ORDER BY a", ["NULL", "3"], null),
        new([.. Nulls], "SELECT a FROM t WHERE NOT b IS NULL ORDER BY a", ["NULL", "3"], null),
        new([.. Nulls], "SELECT a FROM t WHERE b IS NOT NULL AND a NOTNULL", ["3"], null),
        new([.. Nulls], "SELECT (a + 1) ISNULL, b || 'x' NOTNULL FROM t", ["0|0", "1|1", "0|1"], null),
        new([.. Nulls], "SELECT a ISNULL AS n FROM t", ["0", "1", "0"], null),
        new([.. Nulls], "SELECT a ISNULL n FROM t WHERE n = 1", ["1"], null),
        new([.. Nulls, "UPDATE t SET b = 'set' WHERE a ISNULL"], "SELECT b FROM t ORDER BY b", ["NULL", "set", "z"], null),
        new([.. Nulls, "DELETE FROM t WHERE b NOTNULL"], "SELECT COUNT(*) FROM t", ["1"], null),
        new([.. Nulls], "SELECT COUNT(*) FROM t WHERE a NOT NULL AND b NOT NULL", ["1"], null),
        new([.. Nulls], "SELECT CASE WHEN a ISNULL THEN 'none' ELSE 'some' END FROM t", ["some", "none", "some"], null),
        new([.. Nulls], "SELECT 'ISNULL', \"b\" FROM t WHERE a = 1", ["ISNULL|NULL"], null),
        new([.. Nulls], "SELECT a FROM t WHERE a NOT IN (1) AND a NOTNULL", ["3"], null),
        new([.. Stock], "SELECT id FROM u WHERE true ORDER BY id", ["1", "2"], null),
        new([.. Stock], "SELECT id FROM u WHERE TRUE AND id > 1", ["2"], null),
        new([.. Stock], "SELECT id FROM u WHERE 1 ORDER BY id", ["1", "2"], null),
        new([.. Stock], "SELECT id FROM u WHERE false", [], null),
        new([.. Stock, "CREATE TABLE v(id INTEGER, name TEXT, qty INTEGER)", "INSERT INTO v SELECT id, name, qty FROM u WHERE 1"], "SELECT COUNT(*) FROM v", ["2"], null),
        new([.. Stock, "CREATE TABLE v(id INTEGER, name TEXT, qty INTEGER)", "INSERT INTO v SELECT id, name, qty FROM u WHERE id > 0"], "SELECT COUNT(*) FROM v", ["2"], null),
        new([.. Stock, "CREATE TABLE v(id INTEGER, name TEXT, qty INTEGER)", "INSERT INTO v SELECT id + 10, name, qty FROM u"], "SELECT COUNT(*) FROM v", ["2"], null),
        new([.. Stock, "CREATE TABLE v(id INTEGER, name TEXT, qty INTEGER)", "INSERT INTO v SELECT id, name || '2', qty FROM u"], "SELECT COUNT(*) FROM v", ["2"], null),
        new([.. Stock, "INSERT INTO u SELECT id + 10, name || '2', qty FROM u"], "SELECT COUNT(*) FROM u", ["4"], null),
        new([.. Stock, "INSERT INTO u SELECT id + 10, 'k' || id, qty FROM u"], "SELECT COUNT(*) FROM u", ["4"], null),
        new([.. Stock, "INSERT INTO u VALUES (1, 'z', 9) ON CONFLICT (id) DO UPDATE SET qty = excluded.qty WHERE excluded.qty > 100"], "SELECT * FROM u ORDER BY id", ["1|x|5", "2|y|7"], null),
        new([.. Stock, "INSERT INTO u VALUES (1, 'z', 9) ON CONFLICT (id) DO UPDATE SET qty = excluded.qty WHERE qty > 100"], "SELECT * FROM u ORDER BY id", ["1|x|5", "2|y|7"], null),
        new([.. Stock, "INSERT INTO u VALUES (1, 'z', 9) ON CONFLICT (id) DO UPDATE SET qty = excluded.qty WHERE u.qty > 100"], "SELECT * FROM u ORDER BY id", ["1|x|5", "2|y|7"], null),
        new([.. Stock, "INSERT INTO u VALUES (1, 'z', 9) ON CONFLICT (id) DO UPDATE SET qty = excluded.qty WHERE 1 = 0"], "SELECT * FROM u ORDER BY id", ["1|x|5", "2|y|7"], null),
        new([.. Stock, "INSERT INTO u VALUES (1, 'z', 9) ON CONFLICT (id) DO UPDATE SET qty = excluded.qty + 0 WHERE excluded.qty > 100"], "SELECT * FROM u ORDER BY id", ["1|x|5", "2|y|7"], null),
        new([.. Stock, "INSERT INTO u VALUES (3, 'x', 9) ON CONFLICT (name) DO UPDATE SET qty = excluded.qty WHERE excluded.qty > 100"], "SELECT * FROM u ORDER BY id", ["1|x|5", "2|y|7"], null),
        new([.. Stock, "INSERT INTO u SELECT id + 10, name || '2', qty FROM u WHERE true ON CONFLICT (id) DO NOTHING"], "SELECT * FROM u ORDER BY id", ["1|x|5", "2|y|7", "11|x2|5", "12|y2|7"], null),
        new([.. Stock, "INSERT INTO u SELECT id + 10, name || '2', qty FROM u WHERE true"], "SELECT * FROM u ORDER BY id", ["1|x|5", "2|y|7", "11|x2|5", "12|y2|7"], null),
        new([.. Stock, "INSERT INTO u SELECT id + 10, name || '2', qty FROM u"], "SELECT * FROM u ORDER BY id", ["1|x|5", "2|y|7", "11|x2|5", "12|y2|7"], null),
        new([.. Stock, "INSERT INTO u SELECT id, name, qty + 1 FROM u WHERE true ON CONFLICT (id) DO UPDATE SET qty = excluded.qty"], "SELECT * FROM u ORDER BY id", ["1|x|6", "2|y|8"], null),
        new([.. Stock], "INSERT INTO u VALUES (3, 'n', 1) RETURNING qty * 2", ["2"], null),
        new([.. Stock], "INSERT INTO u VALUES (3, 'n', 1) RETURNING qty AS q", ["1"], null),
        new([.. Stock], "UPDATE u SET qty = 1 WHERE id = 1 RETURNING qty * 2 AS dbl", ["2"], null),
        new([.. Stock], "DELETE FROM u WHERE id = 1 RETURNING qty * 2 AS dbl", ["10"], null),
        new([.. Stock], "INSERT INTO u VALUES (3, 'n', 1) RETURNING qty q, upper(name) un", ["1|N"], null),
        new([.. Stock], "INSERT INTO u VALUES (3, 'n', 1) RETURNING id, coalesce(NULL, name, 'z'), 'lit'", ["3|n|lit"], null),
        new([.. Stock], "INSERT INTO u VALUES (3, 'n', 1) RETURNING u.id, u.name", ["3|n"], null),
        new([.. Stock], "INSERT INTO u VALUES (3, 'n', 1), (4, 'm', 2) RETURNING id * 10", ["30", "40"], null),
        new([.. Stock], "UPDATE u SET qty = qty + 1 RETURNING id, qty, qty * qty", ["1|6|36", "2|8|64"], null),
        new([.. Stock], "DELETE FROM u WHERE id = 2 RETURNING *, qty + 1", ["2|y|7|8"], null),
        new([.. Stock], "INSERT INTO u VALUES (1, 'z', 9) ON CONFLICT (id) DO UPDATE SET qty = excluded.qty RETURNING id, qty + 1 AS q", ["1|10"], null),
        new([.. Stock], "INSERT INTO u (name) VALUES ('w') RETURNING id, length(name)", ["3|1"], null),
        new([.. Stock], "INSERT INTO u VALUES (3, 'it''s, here', 1) RETURNING name", ["it's, here"], null),
        new([.. Stock], "INSERT INTO u VALUES (3, 'n', 1) RETURNING nosuch", null, "no such column: nosuch"),
        new(["CREATE TABLE u(id INTEGER PRIMARY KEY, name TEXT, qty INTEGER)", "INSERT INTO u VALUES (3, 'n', 1) RETURNING nosuch"], "SELECT COUNT(*) FROM u", null, "no such column: nosuch"),
        new([.. StockNotes, "INSERT INTO u (id, name) VALUES (2, 'q') ON CONFLICT (id) DO UPDATE SET qty = excluded.qty, note = excluded.note, z = excluded.z"], "SELECT * FROM u ORDER BY id", ["1|x|5|a|b", "2|y|0|n/a|NULL"], null),
        new([.. StockNotes, "INSERT INTO u (id, name) VALUES (2, 'q') ON CONFLICT (id) DO UPDATE SET qty = excluded.qty + 10"], "SELECT * FROM u ORDER BY id", ["1|x|5|a|b", "2|y|10|c|d"], null),
        new([.. StockNotes, "INSERT INTO u (id, name) VALUES (2, 'q') ON CONFLICT (id) DO UPDATE SET qty = 1 WHERE excluded.note = 'n/a'"], "SELECT * FROM u ORDER BY id", ["1|x|5|a|b", "2|y|1|c|d"], null),
        new([.. StockNotes, "INSERT INTO u (id, name) VALUES (2, 'q') ON CONFLICT (id) DO UPDATE SET qty = 1 WHERE excluded.z IS NULL"], "SELECT * FROM u ORDER BY id", ["1|x|5|a|b", "2|y|1|c|d"], null),
        new([.. StockNotes, "INSERT INTO u (id, name, qty) VALUES (2, 'q', 99) ON CONFLICT (id) DO UPDATE SET qty = excluded.qty"], "SELECT * FROM u ORDER BY id", ["1|x|5|a|b", "2|y|99|c|d"], null),
        new([], "SELECT timediff('2024-03-01', '2024-01-01')", ["+0000-02-00 00:00:00.000"], null),
        new([], "SELECT timediff('2024-01-01', '2024-03-01')", ["-0000-02-00 00:00:00.000"], null),
        new([], "SELECT timediff('2024-03-31', '2024-02-29')", ["+0000-01-02 00:00:00.000"], null),
        new([], "SELECT timediff('2024-02-29', '2024-03-31')", ["-0000-01-02 00:00:00.000"], null),
        new([], "SELECT timediff('2025-02-28', '2024-02-29')", ["+0000-11-30 00:00:00.000"], null),
        new([], "SELECT timediff('2024-02-29', '2025-02-28')", ["-0000-11-28 00:00:00.000"], null),
        new([], "SELECT timediff('2024-01-31 10:00:00', '2023-11-30 12:30:15.250')", ["+0000-02-00 21:29:44.750"], null),
        new([], "SELECT timediff('2023-11-30 12:30:15.250', '2024-01-31 10:00:00')", ["-0000-02-00 21:29:44.750"], null),
        new([], "SELECT timediff('2000-01-01', '2000-01-01')", ["+0000-00-00 00:00:00.000"], null),
        new([], "SELECT timediff('2024-05-15 00:00:01', '2024-05-15')", ["+0000-00-00 00:00:01.000"], null),
        new([], "SELECT timediff('2030-12-31 23:59:59', '2001-01-01')", ["+0029-11-30 23:59:59.000"], null),
        new([], "SELECT timediff('2001-01-01', '2030-12-31 23:59:59')", ["-0029-11-30 23:59:59.000"], null),
        new([], "SELECT timediff('2024-03-01', '2024-01-31')", ["+0000-00-30 00:00:00.000"], null),
        new([], "SELECT timediff('2024-01-31', '2024-03-01')", ["-0000-01-01 00:00:00.000"], null),
        new([], "SELECT timediff('2023-03-01', '2023-01-31')", ["+0000-00-29 00:00:00.000"], null),
        new([], "SELECT timediff('2024-12-31', '2024-01-01')", ["+0000-11-30 00:00:00.000"], null),
        new([], "SELECT timediff('x', '2024-01-01')", ["NULL"], null),
        new([], "SELECT timediff(NULL, '2024-01-01')", ["NULL"], null),
        new([], "SELECT strftime('%W %U %V %G %g %j %w %u', '2024-12-31')", ["53 52 01 2025 25 366 2 2"], null),
        new([], "SELECT strftime('%W %U %V %G %g %j %w %u', '2024-01-01')", ["01 00 01 2024 24 001 1 1"], null),
        new([], "SELECT strftime('%W %U %V %G %g %j %w %u', '2023-01-01')", ["00 01 52 2022 22 001 0 7"], null),
        new([], "SELECT strftime('%W %U %V %G %g %j %w %u', '2021-01-03')", ["00 01 53 2020 20 003 0 7"], null),
        new([], "SELECT strftime('%W %U %V %G %g %j %w %u', '2026-12-21')", ["51 51 52 2026 26 355 1 1"], null),
        new([], "SELECT strftime('%W %U %V %G %g %j %w %u', '2020-12-31')", ["52 52 53 2020 20 366 4 4"], null),
        new([], "SELECT strftime('%W %U %V %G %g %j %w %u', '2027-01-01')", ["00 00 53 2026 26 001 5 5"], null),
        new([], "SELECT 9223372036854775807 + 1", ["9223372036854775808"], null),
        new([], "SELECT -9223372036854775807 - 2", ["-9223372036854775808"], null),
        new([], "SELECT 9223372036854775807 * 2", ["18446744073709551616"], null),
        new([], "SELECT 4294967296 * 4294967296", ["18446744073709551616"], null),
        new([], "SELECT 3037000499 * 3037000499", ["9223372030926249001"], null),
        new([], "SELECT (-9223372036854775807 - 1) / -1", ["9223372036854775808"], null),
        new([], "SELECT (-9223372036854775807 - 1) % -1", ["0"], null),
        new([], "SELECT 7 % -1, -7 % 3, 7 / -2", ["0|-1|-3"], null),
        new([], "SELECT typeof(9223372036854775807 + 1), typeof(9223372036854775806 + 1)", ["real|integer"], null),
        new([], "SELECT 9223372036854775807 - -1", ["9223372036854775808"], null),
        new([], "SELECT abs(-9223372036854775807 - 1)", null, "integer overflow"),
        new(["CREATE TABLE o(i INTEGER)", "INSERT INTO o VALUES (3)"], "SELECT i * 4, i - 10, i + 2 FROM o", ["12|-7|5"], null),
        new([], "SELECT 'a ' = 'a' COLLATE RTRIM, 'a ' = 'a', 'a' COLLATE RTRIM = 'a  ', ' a' = 'a' COLLATE RTRIM", ["1|0|1|0"], null),
        new([], "SELECT 'b ' < 'b' COLLATE RTRIM, 'A ' = 'a' COLLATE RTRIM", ["0|0"], null),
        new([.. Scores], "SELECT id FROM s WHERE n || '  ' = 'Bob' COLLATE RTRIM", ["1"], null),
        new([.. Scores], "SELECT MAX(n COLLATE NOCASE) FROM s", ["Eve"], null),
        new([.. Scores], "SELECT MIN(n COLLATE NOCASE) FROM s", ["alice"], null),
        new([.. Scores], "SELECT MAX(n), MIN(n) FROM s", ["dave|Bob"], null),
        new([.. Scores], "SELECT g, MAX(n COLLATE NOCASE) FROM s GROUP BY g ORDER BY g", ["a|Bob", "b|dave", "c|Eve"], null),
        new(["CREATE TABLE c(n TEXT COLLATE NOCASE)", "INSERT INTO c VALUES ('b'), ('B'), ('a')"], "SELECT n, COUNT(*) FROM c GROUP BY n ORDER BY n", ["a|1", "b|2"], null),
        new(["CREATE TABLE c(n TEXT COLLATE NOCASE)", "INSERT INTO c VALUES ('b'), ('B'), ('a')"], "SELECT DISTINCT n FROM c ORDER BY n", ["a", "b"], null),
        new(["CREATE TABLE c(n TEXT COLLATE NOCASE)", "INSERT INTO c VALUES ('b'), ('B'), ('a')"], "SELECT COUNT(DISTINCT n) FROM c", ["2"], null),
        new(["CREATE TABLE c(n TEXT COLLATE NOCASE)", "INSERT INTO c VALUES ('b'), ('B'), ('a')"], "SELECT MAX(n), MIN(n) FROM c", ["b|a"], null),
        new(["CREATE TABLE c(n TEXT)", "INSERT INTO c VALUES ('b'), ('B'), ('a')"], "SELECT n COLLATE NOCASE AS k, COUNT(*) FROM c GROUP BY k ORDER BY k", ["a|1", "b|2"], null),
        new(["CREATE TABLE c(n TEXT)", "INSERT INTO c VALUES ('b'), ('B'), ('a')"], "SELECT COUNT(*) FROM c GROUP BY n COLLATE NOCASE", ["1", "2"], null),
        new([.. Scores], "SELECT id, ROW_NUMBER() OVER (ORDER BY v DESC, id) FROM s ORDER BY id", ["1|4", "2|2", "3|3", "4|5", "5|1"], null),
        new([.. Scores], "SELECT id, RANK() OVER (ORDER BY v) FROM s ORDER BY id", ["1|2", "2|3", "3|3", "4|1", "5|5"], null),
        new([.. Scores], "SELECT id, DENSE_RANK() OVER (ORDER BY v) FROM s ORDER BY id", ["1|2", "2|3", "3|3", "4|1", "5|4"], null),
        new([.. Scores], "SELECT id, SUM(v) OVER (PARTITION BY g) FROM s ORDER BY id", ["1|30", "2|30", "3|20", "4|20", "5|50"], null),
        new([.. Scores], "SELECT id, SUM(v) OVER (PARTITION BY g ORDER BY id) FROM s ORDER BY id", ["1|10", "2|30", "3|20", "4|20", "5|50"], null),
        new([.. Scores], "SELECT id, SUM(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) FROM s ORDER BY id", ["1|10", "2|30", "3|40", "4|20", "5|50"], null),
        new([.. Scores], "SELECT id, AVG(v) OVER () FROM s ORDER BY id", ["1|25", "2|25", "3|25", "4|25", "5|25"], null),
        new([.. Scores], "SELECT id, COUNT(*) OVER (PARTITION BY g) FROM s ORDER BY id", ["1|2", "2|2", "3|2", "4|2", "5|1"], null),
        new([.. Scores], "SELECT id, COUNT(v) OVER (PARTITION BY g) FROM s ORDER BY id", ["1|2", "2|2", "3|1", "4|1", "5|1"], null),
        new([.. Scores], "SELECT id, LAG(v) OVER (ORDER BY id) FROM s ORDER BY id", ["1|NULL", "2|10", "3|20", "4|20", "5|NULL"], null),
        new([.. Scores], "SELECT id, LAG(v, 2, -1) OVER (ORDER BY id) FROM s ORDER BY id", ["1|-1", "2|-1", "3|10", "4|20", "5|20"], null),
        new([.. Scores], "SELECT id, LEAD(v) OVER (ORDER BY id) FROM s ORDER BY id", ["1|20", "2|20", "3|NULL", "4|50", "5|NULL"], null),
        new([.. Scores], "SELECT id, FIRST_VALUE(v) OVER (PARTITION BY g ORDER BY id) FROM s ORDER BY id", ["1|10", "2|10", "3|20", "4|20", "5|50"], null),
        new([.. Scores], "SELECT id, LAST_VALUE(v) OVER (PARTITION BY g ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) FROM s ORDER BY id", ["1|20", "2|20", "3|NULL", "4|NULL", "5|50"], null),
        new([.. Scores], "SELECT id, NTH_VALUE(v, 2) OVER (ORDER BY id) FROM s ORDER BY id", ["1|NULL", "2|20", "3|20", "4|20", "5|20"], null),
        new([.. Scores], "SELECT id, NTILE(2) OVER (ORDER BY id) FROM s ORDER BY id", ["1|1", "2|1", "3|1", "4|2", "5|2"], null),
        new([.. Scores], "SELECT id, PERCENT_RANK() OVER (ORDER BY id) FROM s ORDER BY id", ["1|0", "2|0.25", "3|0.5", "4|0.75", "5|1"], null),
        new([.. Scores], "SELECT id, CUME_DIST() OVER (ORDER BY id) FROM s ORDER BY id", ["1|0.2", "2|0.4", "3|0.6", "4|0.8", "5|1"], null),
        new([.. Scores], "SELECT id, MAX(v) OVER w FROM s WINDOW w AS (PARTITION BY g) ORDER BY id", ["1|20", "2|20", "3|20", "4|20", "5|50"], null),
        new([.. Scores], "SELECT g, SUM(v), RANK() OVER (ORDER BY SUM(v) DESC) FROM s GROUP BY g ORDER BY g", ["a|30|2", "b|20|3", "c|50|1"], null),
        new([.. Scores], "SELECT id, MIN(v) OVER (ORDER BY id RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM s ORDER BY id", ["1|10", "2|10", "3|10", "4|10", "5|10"], null),
        new([.. Scores], "SELECT * FROM (SELECT id, ROW_NUMBER() OVER (PARTITION BY g ORDER BY id) AS rn FROM s) WHERE rn = 1 ORDER BY id", ["1|1", "3|1", "5|1"], null),
        new([.. Scores], "SELECT id, SUM(v) FILTER (WHERE v > 15) OVER () FROM s ORDER BY id", ["1|90", "2|90", "3|90", "4|90", "5|90"], null),
        new([.. Scores], "SELECT id, ROW_NUMBER() OVER (ORDER BY id) * 10 FROM s ORDER BY id", ["1|10", "2|20", "3|30", "4|40", "5|50"], null),
        new([.. Stock, "INSERT INTO u VALUES (1, 'z', 9) ON CONFLICT (id) DO UPDATE SET qty = excluded.qty"], "SELECT * FROM u ORDER BY id", ["1|x|9", "2|y|7"], null),
        new([.. Stock, "INSERT INTO u VALUES (1, 'z', 9) ON CONFLICT (id) DO NOTHING"], "SELECT * FROM u ORDER BY id", ["1|x|5", "2|y|7"], null),
        new([.. Stock, "INSERT INTO u VALUES (3, 'x', 9) ON CONFLICT (name) DO UPDATE SET qty = qty + excluded.qty"], "SELECT * FROM u ORDER BY id", ["1|x|14", "2|y|7"], null),
        new([.. Stock, "INSERT INTO u VALUES (1, 'z', 9) ON CONFLICT DO NOTHING"], "SELECT * FROM u ORDER BY id", ["1|x|5", "2|y|7"], null),
        new([.. Stock, "INSERT INTO u VALUES (1, 'z', 9) ON CONFLICT (id) DO UPDATE SET qty = u.qty * 2, name = excluded.name"], "SELECT * FROM u ORDER BY id", ["1|z|10", "2|y|7"], null),
        new([.. Stock, "INSERT INTO u (id, name) VALUES (2, 'q') ON CONFLICT (id) DO UPDATE SET qty = excluded.qty"], "SELECT * FROM u ORDER BY id", ["1|x|5", "2|y|0"], null),
        new([.. Stock, "INSERT INTO u VALUES (1, 'z', 9), (4, 'w', 1) ON CONFLICT (id) DO UPDATE SET qty = excluded.qty"], "SELECT * FROM u ORDER BY id", ["1|x|9", "2|y|7", "4|w|1"], null),
        new([.. Stock, "INSERT OR REPLACE INTO u VALUES (1, 'y', 3)"], "SELECT * FROM u ORDER BY id", ["1|y|3"], null),
        new([.. Stock, "INSERT OR IGNORE INTO u VALUES (1, 'z', 3)"], "SELECT * FROM u ORDER BY id", ["1|x|5", "2|y|7"], null),
        new([.. Stock, "REPLACE INTO u VALUES (2, 'x', 1)"], "SELECT * FROM u ORDER BY id", ["2|x|1"], null),
        new([.. Stock], "INSERT INTO u VALUES (3, 'n', 1) RETURNING id, name", ["3|n"], null),
        new([.. Stock], "INSERT INTO u VALUES (3, 'n', 1) RETURNING *", ["3|n|1"], null),
        new([.. Stock], "INSERT INTO u (name) VALUES ('auto') RETURNING id", ["3"], null),
        new([.. Stock], "INSERT INTO u VALUES (3, 'n', 1) RETURNING qty * 2 AS dbl", ["2"], null),
        new([.. Stock], "UPDATE u SET qty = qty + 1 RETURNING id, qty", ["1|6", "2|8"], null),
        new([.. Stock], "UPDATE u SET qty = qty + 1 WHERE id = 2 RETURNING qty", ["8"], null),
        new([.. Stock], "DELETE FROM u WHERE id = 1 RETURNING name", ["x"], null),
        new([.. Stock], "DELETE FROM u RETURNING *", ["1|x|5", "2|y|7"], null),
        new([.. Stock], "INSERT INTO u VALUES (1, 'z', 9) ON CONFLICT (id) DO UPDATE SET qty = excluded.qty RETURNING *", ["1|x|9"], null),
        new([.. Stock], "INSERT INTO u VALUES (1, 'z', 9) ON CONFLICT (id) DO NOTHING RETURNING *", [], null),
        new([.. Stock], "UPDATE u SET qty = 0 WHERE id = 99 RETURNING id", [], null),
        new([], "SELECT date('2024-02-29', '+1 year')", ["2025-03-01"], null),
        new([], "SELECT date('2024-01-31', '+1 month')", ["2024-03-02"], null),
        new([], "SELECT date('2024-03-15', 'start of month')", ["2024-03-01"], null),
        new([], "SELECT date('2024-03-15', 'start of year', '+10 days')", ["2024-01-11"], null),
        new([], "SELECT time('12:30:45', '+90 minutes')", ["14:00:45"], null),
        new([], "SELECT datetime('2024-01-01 23:59:59', '+1 second')", ["2024-01-02 00:00:00"], null),
        new([], "SELECT datetime('2024-01-01', '-1 day', 'start of month')", ["2023-12-01 00:00:00"], null),
        new([], "SELECT julianday('2024-01-01')", ["2460310.5"], null),
        new([], "SELECT julianday('2024-01-02') - julianday('2024-01-01')", ["1"], null),
        new([], "SELECT strftime('%Y-%m-%d %H:%M', '2024-05-06 07:08:09')", ["2024-05-06 07:08"], null),
        new([], "SELECT strftime('%j %w %W', '2024-12-31')", ["366 2 53"], null),
        new([], "SELECT strftime('%s', '2024-01-01 00:00:00')", ["1704067200"], null),
        new([], "SELECT strftime('%f', '2024-01-01 00:00:01.250')", ["01.250"], null),
        new([], "SELECT unixepoch('2024-01-01')", ["1704067200"], null),
        new([], "SELECT datetime(1700000000, 'unixepoch')", ["2023-11-14 22:13:20"], null),
        new([], "SELECT date('2024-02-30')", ["2024-03-01"], null),
        new([], "SELECT date('nonsense')", ["NULL"], null),
        new([], "SELECT date(NULL)", ["NULL"], null),
        new([], "SELECT date('2024-03-10', 'weekday 0')", ["2024-03-10"], null),
        new([], "SELECT datetime('2024-01-01T10:00:00Z')", ["2024-01-01 10:00:00"], null),
        new([], "SELECT time('2024-01-01 10:20:30.123')", ["10:20:30"], null),
        new([], "SELECT date('2024-01-01', '+1.5 days')", ["2024-01-02"], null),
        new([], "SELECT date(2460000.5)", ["2023-02-25"], null),
        new([], "SELECT CAST('12abc' AS INTEGER)", ["12"], null),
        new([], "SELECT CAST('  42  ' AS INTEGER)", ["42"], null),
        new([], "SELECT CAST('3.9' AS INTEGER)", ["3"], null),
        new([], "SELECT CAST(3.9 AS INTEGER)", ["3"], null),
        new([], "SELECT CAST(-3.9 AS INTEGER)", ["-3"], null),
        new([], "SELECT CAST('1e3' AS INTEGER)", ["1"], null),
        new([], "SELECT CAST('1e3' AS REAL)", ["1000"], null),
        new([], "SELECT CAST('abc' AS REAL)", ["0"], null),
        new([], "SELECT CAST(12 AS TEXT) || 'x'", ["12x"], null),
        new([], "SELECT CAST(1.0 AS TEXT)", ["1.0"], null),
        new([], "SELECT CAST(NULL AS INTEGER)", ["NULL"], null),
        new([], "SELECT CAST('0x1F' AS INTEGER)", ["0"], null),
        new([], "SELECT CAST(x'3132' AS INTEGER)", ["12"], null),
        new([], "SELECT CAST(12.5 AS NUMERIC)", ["12.5"], null),
        new([], "SELECT CAST('12.0' AS NUMERIC)", ["12"], null),
        new([], "SELECT CAST('9223372036854775808' AS INTEGER)", ["9223372036854775807"], null),
        new([], "SELECT typeof(CAST('5' AS NUMERIC)), typeof(CAST('5.5' AS NUMERIC))", ["integer|real"], null),
        new([], "SELECT typeof(1), typeof(1.0), typeof('1'), typeof(NULL), typeof(x'00')", ["integer|real|text|null|blob"], null),
        new([], "SELECT 1 = '1', 1 = 1.0, '1' = '1.0'", ["0|1|0"], null),
        new([], "SELECT 10 / 4, 10 / 4.0, 10 % 3, -7 / 2, -7 % 3", ["2|2.5|1|-3|-1"], null),
        new([], "SELECT 1 / 0, 1.0 / 0, 5 % 0", ["NULL|NULL|NULL"], null),
        new([], "SELECT '5' + 3, '5x' + 3, 'x' + 3", ["8|8|3"], null),
        new(["CREATE TABLE af(i INTEGER)", "INSERT INTO af VALUES ('10')", "INSERT INTO af VALUES (9)"], "SELECT i FROM af ORDER BY i", ["9", "10"], null),
        new(["CREATE TABLE af(t TEXT)", "INSERT INTO af VALUES (10)", "INSERT INTO af VALUES (9)"], "SELECT t FROM af ORDER BY t", ["10", "9"], null),
        new(["CREATE TABLE af(t TEXT)", "INSERT INTO af VALUES ('10')"], "SELECT COUNT(*) FROM af WHERE t = 10", ["1"], null),
        new(["CREATE TABLE af(i INTEGER)", "INSERT INTO af VALUES (10)"], "SELECT COUNT(*) FROM af WHERE i = '10'", ["1"], null),
        new([.. Scores], "SELECT n FROM s ORDER BY n", ["Bob", "Carl", "Eve", "alice", "dave"], null),
        new([.. Scores], "SELECT n FROM s ORDER BY n COLLATE NOCASE", ["alice", "Bob", "Carl", "dave", "Eve"], null),
        new([.. Scores], "SELECT n FROM s ORDER BY n COLLATE NOCASE DESC", ["Eve", "dave", "Carl", "Bob", "alice"], null),
        new([.. Scores], "SELECT n FROM s WHERE n = 'bob'", [], null),
        new([.. Scores], "SELECT n FROM s WHERE n = 'bob' COLLATE NOCASE", ["Bob"], null),
        new([.. Scores], "SELECT n FROM s WHERE n COLLATE NOCASE = 'BOB'", ["Bob"], null),
        new([.. Scores], "SELECT 'abc' = 'ABC' COLLATE NOCASE, 'abc' < 'ABD' COLLATE NOCASE", ["1|1"], null),
        new([], "SELECT 'a ' = 'a' COLLATE RTRIM, 'a ' = 'a'", ["1|0"], null),
        new([], "SELECT 'b' COLLATE BINARY < 'B'", ["0"], null),
        new([], "SELECT 'x' COLLATE NOSUCH", ["x"], null),
        new([.. Scores], "SELECT DISTINCT g COLLATE NOCASE FROM s ORDER BY 1", ["a", "b", "c"], null),
        new(["CREATE TABLE c(n TEXT COLLATE NOCASE)", "INSERT INTO c VALUES ('b'), ('A'), ('C')"], "SELECT n FROM c ORDER BY n", ["A", "b", "C"], null),
        new(["CREATE TABLE c(n TEXT COLLATE NOCASE)", "INSERT INTO c VALUES ('b'), ('A')"], "SELECT COUNT(*) FROM c WHERE n = 'B'", ["1"], null),
        new(["CREATE TABLE c(n TEXT COLLATE NOCASE UNIQUE)", "INSERT INTO c VALUES ('b')", "INSERT INTO c VALUES ('B')"], "SELECT COUNT(*) FROM c", null, "UNIQUE constraint failed: c.n"),
        new(["CREATE TABLE c(n TEXT)", "INSERT INTO c VALUES ('b'), ('B'), ('a')"], "SELECT COUNT(DISTINCT n) FROM c", ["3"], null),
        new([.. Scores], "SELECT n FROM s WHERE n LIKE 'B%' ORDER BY n", ["Bob"], null),
        new([.. Scores], "SELECT n FROM s WHERE n GLOB 'B*' ORDER BY n", ["Bob"], null),
        new([.. Scores], "SELECT n FROM s WHERE n BETWEEN 'B' AND 'd' ORDER BY n", ["Bob", "Carl", "Eve", "alice"], null),
        new([.. Scores], "SELECT n FROM s WHERE n IN ('bob', 'Eve') ORDER BY n", ["Eve"], null),
        new([.. Scores], "SELECT n FROM s WHERE n IN ('bob' COLLATE NOCASE, 'eve') ORDER BY n", [], null),
        new(["CREATE TABLE c(n TEXT)", "INSERT INTO c VALUES ('b'), ('B'), ('a')"], "SELECT COUNT(*) FROM c GROUP BY n", ["1", "1", "1"], null),
        new(["CREATE TABLE c(n TEXT)", "INSERT INTO c VALUES ('b'), ('B'), ('a')"], "SELECT n, COUNT(*) FROM c GROUP BY n COLLATE NOCASE", ["a|1", "b|2"], null),
        new(["CREATE TABLE c(n TEXT)", "INSERT INTO c VALUES ('b'), ('B'), ('a')"], "SELECT COUNT(*) FROM c GROUP BY n COLLATE NOCASE ORDER BY 1", ["1", "2"], null),
    ];

    public static TheoryData<bool, int> Cases()
    {
        var data = new TheoryData<bool, int>();
        foreach (var singleFile in new[] { false, true })
        {
            for (int i = 0; i < Scripts.Length; i++)
            {
                data.Add(singleFile, i);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Script_AgainstSqlite_AnswersAsSqliteDoes(bool singleFile, int index)
    {
        var script = Scripts[index];
        var db = Open(singleFile);
        try
        {
            if (script.Error is not null)
            {
                // SQLite stops at the first statement that fails, a setup statement included.
                var error = Assert.ThrowsAny<Exception>(() =>
                {
                    foreach (var statement in script.Statements)
                    {
                        db.ExecuteSQL(statement);
                    }

                    Rows(db, script.Statement);
                });
                Assert.Equal(script.Error, error.GetBaseException().Message);
                return;
            }

            foreach (var statement in script.Statements)
            {
                db.ExecuteSQL(statement);
            }

            Assert.Equal(script.Expected!, Rows(db, script.Statement));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateTable_ColumnWithoutType_IsCreatedOnBothStorages(bool singleFile)
    {
        // `CREATE TABLE t(x, y TEXT)`: the single-file storage skipped a one-word column definition, so the table had
        // only y, and read the constraint word of `z UNIQUE` as a type. SQLite gives such a column BLOB affinity.
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t(x, y TEXT, z UNIQUE)");
            db.ExecuteSQL("INSERT INTO t (y) VALUES ('a')");

            Assert.Equal(["NULL|a|NULL"], Rows(db, "SELECT x, y, z FROM t"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static List<string> Rows(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(static r => string.Join("|", r.Values.Select(Text)))];

    private static string Text(object? value) => value switch
    {
        null or DBNull => "NULL",
        bool b => b ? "1" : "0",
        byte[] => "BLOB",
        double d when d == Math.Floor(d) && Math.Abs(d) < 9e18 => ((long)d).ToString(CultureInfo.InvariantCulture),
        double d when d == Math.Floor(d) => new BigInteger(d).ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    private IDatabase Open(bool singleFile) => _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
}
