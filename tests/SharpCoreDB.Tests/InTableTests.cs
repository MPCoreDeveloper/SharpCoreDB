// <copyright file="InTableTests.cs" company="MPCoreDeveloper">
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
/// <c>x IN name</c>, where <c>name</c> is a table or a common table expression, reads every row of it, as SQLite does:
/// the same as <c>x IN (SELECT * FROM name)</c>. The parser refused the form inside a WITH statement ("Expected ( after
/// IN"); a directory-storage WHERE matched every row, so <c>WITH c AS (…) DELETE FROM t WHERE a IN c</c> deleted the
/// whole table; and single-file storage reported the predicate as unsupported. Each expected result is SQLite 3.53's,
/// on both storages.
/// </summary>
public sealed class InTableTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public InTableTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_InTableTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_InTableTests_Scdb_{Guid.NewGuid():N}.scdb");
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
                "CREATE TABLE t(a INTEGER)",
                "INSERT INTO t VALUES (1)",
                "INSERT INTO t VALUES (2)",
                "INSERT INTO t VALUES (3)",
            ],
            "WITH c(x) AS (SELECT 2 UNION ALL SELECT 3) SELECT a FROM t WHERE a IN c ORDER BY a",
            ["2", "3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER)",
                "INSERT INTO t VALUES (1)",
                "INSERT INTO t VALUES (2)",
                "INSERT INTO t VALUES (3)",
            ],
            "WITH c(x) AS (SELECT 2) SELECT a FROM t WHERE a NOT IN c ORDER BY a",
            ["1", "3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER)",
                "INSERT INTO t VALUES (1)",
                "INSERT INTO t VALUES (2)",
                "INSERT INTO t VALUES (3)",
            ],
            "WITH c AS (SELECT a FROM t WHERE a > 1) SELECT a FROM t WHERE a IN c ORDER BY a",
            ["2", "3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER)",
                "INSERT INTO t VALUES (1)",
                "INSERT INTO t VALUES (2)",
                "INSERT INTO t VALUES (3)",
            ],
            "WITH c(x) AS (SELECT 2), d(y) AS (SELECT 3) SELECT a FROM t WHERE a IN c OR a IN d ORDER BY a",
            ["2", "3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER)",
                "INSERT INTO t VALUES (1)",
                "INSERT INTO t VALUES (2)",
                "INSERT INTO t VALUES (3)",
                "CREATE TABLE u(b INTEGER)",
                "INSERT INTO u VALUES (3)",
            ],
            "SELECT a FROM t WHERE a IN u ORDER BY a",
            ["3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER)",
                "INSERT INTO t VALUES (1)",
                "INSERT INTO t VALUES (2)",
                "INSERT INTO t VALUES (3)",
                "CREATE TABLE u(b INTEGER)",
                "INSERT INTO u VALUES (3)",
            ],
            "SELECT a FROM t WHERE a NOT IN u ORDER BY a",
            ["1", "2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER)",
                "INSERT INTO t VALUES (1)",
                "INSERT INTO t VALUES (2)",
                "INSERT INTO t VALUES (3)",
            ],
            "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+2 FROM c WHERE x < 3) SELECT a FROM t WHERE a IN c ORDER BY a",
            ["1", "3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER)",
                "INSERT INTO t VALUES (1)",
                "INSERT INTO t VALUES (2)",
                "INSERT INTO t VALUES (3)",
                "WITH c(x) AS (SELECT 2) DELETE FROM t WHERE a IN c",
            ],
            "SELECT a FROM t ORDER BY a",
            ["1", "3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER)",
                "INSERT INTO t VALUES (1)",
                "INSERT INTO t VALUES (2)",
                "INSERT INTO t VALUES (3)",
                "WITH c(x) AS (SELECT 2) UPDATE t SET a = 20 WHERE a IN c",
            ],
            "SELECT a FROM t ORDER BY a",
            ["1", "3", "20"]),
        new(
            [
                "CREATE TABLE t(a INTEGER)",
                "INSERT INTO t VALUES (1)",
                "INSERT INTO t VALUES (2)",
            ],
            "SELECT a FROM t WHERE a IN (SELECT 2) ORDER BY a",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER)",
                "INSERT INTO t VALUES (1)",
                "INSERT INTO t VALUES (2)",
            ],
            "SELECT a FROM t WHERE a IN (1, 2) ORDER BY a",
            ["1", "2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER)",
                "INSERT INTO t VALUES (1)",
                "INSERT INTO t VALUES (2)",
                "CREATE TABLE \"u v\"(b INTEGER)",
                "INSERT INTO \"u v\" VALUES (2)",
            ],
            "SELECT a FROM t WHERE a IN \"u v\" ORDER BY a",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a TEXT)",
                "INSERT INTO t VALUES ('x IN y')",
                "INSERT INTO t VALUES ('z')",
            ],
            "SELECT a FROM t WHERE a = 'x IN y'",
            ["x IN y"]),
        new(
            [
                "CREATE TABLE t(a INTEGER)",
                "INSERT INTO t VALUES (1)",
                "INSERT INTO t VALUES (2)",
                "CREATE TABLE u(b INTEGER)",
                "INSERT INTO u VALUES (2)",
            ],
            "SELECT COUNT(*) FROM t WHERE a IN u",
            ["1"]),
        new(
            [
                "CREATE TABLE t(a INTEGER)",
                "INSERT INTO t VALUES (1)",
                "INSERT INTO t VALUES (2)",
                "CREATE TABLE u(b INTEGER)",
                "INSERT INTO u VALUES (2)",
                "DELETE FROM t WHERE a IN u",
            ],
            "SELECT a FROM t",
            ["1"]),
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
    public void ExecuteQuery_InTableOrCte_ReadsItsRowsAsSqlite(int index, bool singleFile)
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_InUnknownName_IsRefused(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (a INTEGER)");
            db.ExecuteSQL("INSERT INTO t VALUES (1)");

            Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("WITH c(x) AS (SELECT 1) SELECT a FROM t WHERE a IN nosuch"));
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
