// <copyright file="LeftLiteralComparisonTests.cs" company="MPCoreDeveloper">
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
/// A WHERE condition with a literal on the left of its operator (<c>2 = a</c>, <c>'x' &lt;&gt; s</c>, <c>1 = 1</c>) and a
/// literal truth test (<c>WHERE 1</c>) answer as in SQLite. The single-table readers took the left operand for a column
/// name, so such a condition matched no row, and an UPDATE or DELETE with one changed nothing; <c>WHERE 1</c> was
/// refused. Each expected result is SQLite 3.53's, on both storages.
/// </summary>
public sealed class LeftLiteralComparisonTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public LeftLiteralComparisonTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_LeftLiteralComparisonTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_LeftLiteralComparisonTests_Scdb_{Guid.NewGuid():N}.scdb");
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
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a, quote(b) FROM t ORDER BY a",
            ["1|X'0102'", "2|X'FF'", "3|NULL"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE length(b) = 2",
            ["1"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 'x' <> s ORDER BY a",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 'x' = s",
            ["1"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 2 = a",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 2 < a",
            ["3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 2 <= a ORDER BY a",
            ["2", "3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 2 > a",
            ["1"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 2 >= a ORDER BY a",
            ["1", "2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 2 != a ORDER BY a",
            ["1", "3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 'y' >= s ORDER BY a",
            ["1", "2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 1 = 1 ORDER BY a",
            ["1", "2", "3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 1 = 0",
            []),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 'a' = 'a' ORDER BY a",
            ["1", "2", "3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 'a' <> 'a'",
            []),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 2 = a AND 'x' <> s",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 2 = a OR 'x' = s ORDER BY a",
            ["1", "2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE NULL = a",
            []),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 1 + 1 = a",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 'X' = upper(s)",
            ["1"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
                "DELETE FROM t WHERE 2 = a",
            ],
            "SELECT a FROM t ORDER BY a",
            ["1", "3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
                "UPDATE t SET s = 'q' WHERE 'x' = s",
            ],
            "SELECT s FROM t ORDER BY a",
            ["q", "y", "NULL"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
                "DELETE FROM t WHERE 'x' <> s",
            ],
            "SELECT a FROM t ORDER BY a",
            ["1", "3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT COUNT(*) FROM t WHERE 1 < a",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 2 = a ORDER BY a",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
                "CREATE TABLE u(a INTEGER PRIMARY KEY, s TEXT)",
                "INSERT INTO u VALUES (1, 'p')",
                "INSERT INTO u VALUES (2, 'q')",
            ],
            "SELECT s FROM u WHERE 2 = a",
            ["q"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "WITH c AS (SELECT a, s FROM t) SELECT a FROM c WHERE 'x' <> s ORDER BY a",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT t.a FROM t JOIN t AS t2 ON t.a = t2.a WHERE 'x' <> t.s ORDER BY t.a",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 'x' LIKE s",
            ["1"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 2 IN (a, 5)",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 2 BETWEEN a AND 3 ORDER BY a",
            ["1", "2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 'x' IS s",
            ["1"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE NOT 2 = a ORDER BY a",
            ["1", "3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE (2 = a)",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE a = 2 AND 1 = 1",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 1",
            ["1", "2", "3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 0",
            []),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 2.0 = a",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE '2' = a",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE s = 'x'",
            ["1"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE a = 2",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE 'AND' = s",
            []),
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
    public void ExecuteQuery_LiteralOnTheLeft_AnswersAsSqlite(int index, bool singleFile)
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
