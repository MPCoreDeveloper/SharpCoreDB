// <copyright file="UnknownColumnTests.cs" company="MPCoreDeveloper">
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
/// A name that no table of the statement has is refused with SQLite's "no such column", in WHERE, the select list,
/// GROUP BY, ORDER BY, an UPDATE or DELETE, a join's ON, a CTE, a derived table and a subquery. It was read as NULL:
/// <c>WHERE xs = 1</c> matched no row, <c>WHERE xs IS NULL</c> matched every row, and <c>DELETE FROM t WHERE xs = 1</c>
/// deleted nothing, each reported as a result. The second half of the cases are statements whose names are all valid
/// (correlated references, CTE and derived columns, aliases, quoted names, CURRENT_* keywords), which must still answer.
/// Each expected result or message is SQLite 3.53's, on both storages.
/// </summary>
public sealed class UnknownColumnTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public UnknownColumnTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_UnknownColumn_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_UnknownColumn_Scdb_{Guid.NewGuid():N}.scdb");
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
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE xs = 1",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE 1 = xs",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE xs IS NULL",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE xs IN (1, 2)",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE xs LIKE 'a%'",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE xs BETWEEN 1 AND 2",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE a = 1 AND xs = 1",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE a = 1 OR xs = 1",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE upper(xs) = 'X'",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE t.xs = 1",
            null,
            "no such column: t.xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE q.a = 1",
            null,
            "no such column: q.a"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT xs FROM t",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a, xs FROM t",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT upper(xs) FROM t",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT t.xs FROM t",
            null,
            "no such column: t.xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t ORDER BY xs",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a, COUNT(*) FROM t GROUP BY xs",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT COUNT(*) FROM t WHERE xs = 1",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT SUM(xs) FROM t",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE \"a\" = 1",
            ["1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE [a] = 1",
            ["1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE t.a = 1",
            ["1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t x WHERE x.a = 1",
            ["1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a AS k FROM t ORDER BY k DESC",
            ["2", "1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE s = \"x\"",
            ["1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE s = \"zz\"",
            [],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "UPDATE t SET s = 'z' WHERE xs = 1",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "DELETE FROM t WHERE xs = 1",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
                "CREATE TABLE u(a INTEGER, v TEXT)",
                "INSERT INTO u VALUES (1, 'p')",
            ],
            "SELECT t.a FROM t JOIN u ON t.a = u.xs",
            null,
            "no such column: u.xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
                "CREATE TABLE u(a INTEGER, v TEXT)",
                "INSERT INTO u VALUES (1, 'p')",
            ],
            "SELECT t.a FROM t JOIN u ON t.a = u.a WHERE u.xs = 1",
            null,
            "no such column: u.xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
                "CREATE TABLE u(a INTEGER, v TEXT)",
                "INSERT INTO u VALUES (1, 'p')",
            ],
            "SELECT t.a FROM t JOIN u ON t.a = u.a WHERE v = 'p'",
            ["1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "WITH c AS (SELECT a FROM t) SELECT a FROM c WHERE xs = 1",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "WITH c AS (SELECT a FROM t) SELECT xs FROM c",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE a IN (SELECT xs FROM t)",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE EXISTS (SELECT 1 FROM t WHERE xs = 1)",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM (SELECT a FROM t) WHERE xs = 1",
            null,
            "no such column: xs"),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE a = 1 ORDER BY a",
            ["1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT * FROM t WHERE s = 'x'",
            ["1|x"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
                "CREATE TABLE u(a INTEGER, v TEXT)",
                "INSERT INTO u VALUES (1, 'p')",
            ],
            "SELECT a FROM t WHERE EXISTS (SELECT 1 FROM u WHERE u.a = t.a)",
            ["1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
                "CREATE TABLE u(a INTEGER, v TEXT)",
                "INSERT INTO u VALUES (1, 'p')",
            ],
            "SELECT a FROM t WHERE EXISTS (SELECT 1 FROM u WHERE u.a = a) ORDER BY a",
            ["1", "2"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
                "CREATE TABLE u(a INTEGER, v TEXT)",
                "INSERT INTO u VALUES (1, 'p')",
            ],
            "SELECT a FROM t WHERE a IN (SELECT a FROM u WHERE v = s OR v = 'p')",
            ["1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
                "CREATE TABLE u(a INTEGER, v TEXT)",
                "INSERT INTO u VALUES (1, 'p')",
            ],
            "SELECT a, (SELECT v FROM u WHERE u.a = t.a) FROM t ORDER BY a",
            ["1|p", "2|NULL"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
                "CREATE TABLE u(a INTEGER, v TEXT)",
                "INSERT INTO u VALUES (1, 'p')",
            ],
            "SELECT t.a, u.v FROM t LEFT JOIN u ON u.a = t.a ORDER BY t.a",
            ["1|p", "2|NULL"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
                "CREATE TABLE u(a INTEGER, v TEXT)",
                "INSERT INTO u VALUES (1, 'p')",
            ],
            "SELECT x.a, y.v FROM t x JOIN u y ON x.a = y.a",
            ["1|p"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
                "CREATE TABLE u(a INTEGER, v TEXT)",
                "INSERT INTO u VALUES (1, 'p')",
            ],
            "SELECT a FROM t WHERE NOT EXISTS (SELECT 1 FROM u WHERE u.a = t.a)",
            ["2"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "WITH c(k) AS (SELECT a FROM t) SELECT k FROM c ORDER BY k",
            ["1", "2"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "WITH c AS (SELECT a AS k, s FROM t) SELECT k, s FROM c WHERE k > 1",
            ["2|y"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "WITH c AS (SELECT a FROM t) SELECT c.a FROM c WHERE c.a = 2",
            ["2"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 3) SELECT n FROM r",
            ["1", "2", "3"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT k FROM (SELECT a AS k FROM t) d WHERE d.k = 2",
            ["2"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT k FROM (SELECT a + 1 AS k FROM t) WHERE k = 2",
            ["2"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT * FROM (SELECT a, s FROM t) WHERE s = 'y'",
            ["2|y"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE s = \"x\"",
            ["1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE CURRENT_TIMESTAMP IS NOT NULL ORDER BY a",
            ["1", "2"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a, CURRENT_DATE IS NOT NULL FROM t ORDER BY a",
            ["1|1", "2|1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a AS k FROM t ORDER BY k DESC",
            ["2", "1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a, COUNT(*) AS n FROM t GROUP BY a HAVING n > 0 ORDER BY n, a",
            ["1|1", "2|1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT s, MAX(a) FROM t GROUP BY s ORDER BY MAX(a) DESC",
            ["y|2", "x|1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE a = 1 UNION SELECT a FROM t WHERE s = 'y'",
            ["1", "2"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t t2 WHERE t2.a = 2",
            ["2"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT t.* FROM t WHERE t.s = 'x'",
            ["1|x"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT \"a\" FROM t ORDER BY a",
            ["1", "2"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT [a], `s` FROM t ORDER BY [a]",
            ["1|x", "2|y"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE a = 1 AND s IS NOT NULL",
            ["1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
                "CREATE VIEW vw AS SELECT a AS k FROM t",
            ],
            "SELECT k FROM vw WHERE k = 2",
            ["2"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
                "UPDATE t SET s = upper(s) WHERE a = 1",
            ],
            "SELECT s FROM t ORDER BY a",
            ["X", "y"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
                "UPDATE t SET a = a + 10 WHERE s = 'y'",
            ],
            "SELECT a FROM t ORDER BY a",
            ["1", "12"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
                "DELETE FROM t WHERE s = 'x' AND a = 1",
            ],
            "SELECT a FROM t",
            ["2"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a, ROW_NUMBER() OVER (ORDER BY s DESC) AS r FROM t ORDER BY a",
            ["1|2", "2|1"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT CASE WHEN a = 1 THEN s ELSE 'z' END FROM t ORDER BY a",
            ["x", "z"],
            null),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT)",
                "INSERT INTO t VALUES (1, 'x')",
                "INSERT INTO t VALUES (2, 'y')",
            ],
            "SELECT a FROM t WHERE upper(s) = 'X' OR coalesce(s, '') = 'y' ORDER BY a",
            ["1", "2"],
            null),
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
    public void Execute_ColumnNames_AreResolvedAsSqlite(int index, bool singleFile)
    {
        var script = Scripts[index];
        var db = Open(singleFile);
        try
        {
            foreach (var statement in script.Statements)
            {
                db.ExecuteSQL(statement);
            }

            if (script.Error is not null)
            {
                var error = Assert.ThrowsAny<Exception>(() => Run(db, script.Statement));
                Assert.Equal(script.Error, error.GetBaseException().Message);
            }
            else
            {
                Assert.Equal(script.Expected!, Run(db, script.Statement));
            }
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Delete_UnknownColumn_LeavesEveryRow(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (a INTEGER, s TEXT)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'x')");
            db.ExecuteSQL("INSERT INTO t VALUES (2, 'y')");

            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("DELETE FROM t WHERE xs = 1 OR a = 1"));

            Assert.Equal(["1", "2"], Rows(db, "SELECT a FROM t ORDER BY a"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static List<string> Run(IDatabase db, string statement)
    {
        if (statement.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) ||
            statement.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))
        {
            return Rows(db, statement);
        }

        db.ExecuteSQL(statement);
        return [];
    }

    private static List<string> Rows(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(static r => string.Join("|", r.Values.Select(Text)))];

    private static string Text(object? value) => value switch
    {
        null or DBNull => "NULL",
        bool b => b ? "1" : "0",
        double d when d == Math.Floor(d) => ((long)d).ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    private IDatabase Open(bool singleFile) => _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
}
