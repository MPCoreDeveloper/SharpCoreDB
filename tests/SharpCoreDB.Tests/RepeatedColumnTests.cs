// <copyright file="RepeatedColumnTests.cs" company="MPCoreDeveloper">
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
/// A SELECT list that names the same column or expression twice returns every column, as SQLite does. A result row is
/// keyed by name, so the second <c>id</c> of <c>SELECT id, id</c> overwrote the first and a reader by ordinal saw one
/// column fewer: <c>SELECT 1, 1, 2</c> answered <c>1|2</c>, <c>SELECT id, name AS id</c> lost the name, and
/// <c>WITH c(x, y) AS (SELECT 1, 1)</c> failed with "1 values for 2 columns". A repeated name is now keyed
/// <c>name:1</c>, <c>name:2</c>, as SQLite names the repeated columns of a view or subquery. Each expected result is
/// SQLite 3.53's, on both storages. A repeated unaliased aggregate follows the same rule: <c>COUNT(*), COUNT(*)</c> is
/// <c>cnt</c>, <c>cnt:1</c> (it was <c>cnt</c>, <c>COUNT(*)</c>, and a WITH query named an unaliased COUNT(*) <c>*</c>).
/// </summary>
public sealed class RepeatedColumnTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public RepeatedColumnTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_RepeatedColumnTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_RepeatedColumnTests_Scdb_{Guid.NewGuid():N}.scdb");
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
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "SELECT id, id FROM a",
            ["1|1"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "SELECT id, name AS id FROM a",
            ["1|x"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "SELECT name, upper(name), name FROM a",
            ["x|X|x"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "SELECT id, upper(name), upper(name) FROM a",
            ["1|X|X"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "SELECT 1, 1, 2",
            ["1|1|2"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "SELECT 'a', 'a'",
            ["a|a"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "SELECT *, id FROM a",
            ["1|x|1"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "SELECT id, * FROM a",
            ["1|1|x"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "SELECT id, id FROM a ORDER BY id",
            ["1|1"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
                "INSERT INTO a VALUES (2, 'y')",
            ],
            "SELECT id, id FROM a WHERE id > 1",
            ["2|2"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
                "INSERT INTO a VALUES (2, 'x')",
            ],
            "SELECT name, COUNT(*), COUNT(*) FROM a GROUP BY name",
            ["x|2|2"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
                "INSERT INTO a VALUES (2, 'x')",
            ],
            "SELECT name, name, COUNT(*) FROM a GROUP BY name",
            ["x|x|2"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "SELECT COUNT(*), COUNT(*) FROM a",
            ["1|1"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "SELECT DISTINCT id, id FROM a",
            ["1|1"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "CREATE TABLE b (id INTEGER, v TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
                "INSERT INTO b VALUES (1, 'p')",
            ],
            "SELECT a.id, b.id, a.id FROM a JOIN b ON a.id = b.id",
            ["1|1|1"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "CREATE TABLE b (id INTEGER, v TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
                "INSERT INTO b VALUES (1, 'p')",
            ],
            "SELECT a.id, a.id FROM a JOIN b ON a.id = b.id",
            ["1|1"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "SELECT x, y FROM (SELECT id AS x, id AS y FROM a)",
            ["1|1"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "WITH c(x, y) AS (SELECT 1, 1) SELECT x, y FROM c",
            ["1|1"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "WITH c(x, y) AS (SELECT id, id FROM a) SELECT x, y FROM c",
            ["1|1"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "WITH RECURSIVE r(n, f) AS (SELECT 1, 1 UNION ALL SELECT n + 1, f * (n + 1) FROM r WHERE n < 4) SELECT n, f FROM r",
            ["1|1", "2|2", "3|6", "4|24"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "SELECT id, id FROM a UNION ALL SELECT 2, 2",
            ["1|1", "2|2"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
                "CREATE TABLE t (p INTEGER, q INTEGER)",
                "INSERT INTO t SELECT id, id FROM a",
            ],
            "SELECT p, q FROM t",
            ["1|1"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
                "CREATE VIEW v AS SELECT id, id FROM a",
            ],
            "SELECT * FROM v",
            ["1|1"]),
        new(
            [
                "CREATE TABLE a (id INTEGER, name TEXT)",
                "INSERT INTO a VALUES (1, 'x')",
            ],
            "SELECT 1 AS k, 2 AS k",
            ["1|2"]),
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
    public void ExecuteQuery_RepeatedColumn_KeepsEveryColumnAsSqlite(int index, bool singleFile)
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
    [InlineData("SELECT id, id FROM a", new[] { "id", "id:1" }, false)]
    [InlineData("SELECT id, id FROM a", new[] { "id", "id:1" }, true)]
    [InlineData("SELECT id, name AS id, id FROM a", new[] { "id", "id:1", "id:2" }, false)]
    [InlineData("SELECT id, name AS id, id FROM a", new[] { "id", "id:1", "id:2" }, true)]
    [InlineData("SELECT 1, 1", new[] { "1", "1:1" }, false)]
    [InlineData("SELECT COUNT(*), COUNT(*) FROM a", new[] { "COUNT(*)", "COUNT(*):1" }, false)]
    [InlineData("SELECT COUNT(*), COUNT(*) FROM a", new[] { "COUNT(*)", "COUNT(*):1" }, true)]
    [InlineData("SELECT count(*), Count( * ) FROM a", new[] { "count(*)", "Count( * )" }, false)]
    [InlineData("SELECT name, COUNT(*), COUNT(*) FROM a GROUP BY name", new[] { "name", "COUNT(*)", "COUNT(*):1" }, false)]
    [InlineData("SELECT name, COUNT(*), COUNT(*) FROM a GROUP BY name", new[] { "name", "COUNT(*)", "COUNT(*):1" }, true)]
    [InlineData("SELECT SUM(id), SUM(id) FROM a", new[] { "SUM(id)", "SUM(id):1" }, false)]
    [InlineData("SELECT SUM(id), MAX(id), SUM(id) FROM a", new[] { "SUM(id)", "MAX(id)", "SUM(id):1" }, true)]
    [InlineData("SELECT COUNT(*) AS cnt, COUNT(*) FROM a", new[] { "cnt", "COUNT(*)" }, false)]
    [InlineData("WITH c AS (SELECT id FROM a) SELECT COUNT(*) FROM c", new[] { "COUNT(*)" }, false)]
    [InlineData("WITH c AS (SELECT id FROM a) SELECT COUNT(*), COUNT(*) FROM c", new[] { "COUNT(*)", "COUNT(*):1" }, false)]
    [InlineData("WITH c AS (SELECT id FROM a) SELECT COUNT(*), COUNT(*) FROM c", new[] { "COUNT(*)", "COUNT(*):1" }, true)]
    public void ExecuteQuery_RepeatedColumn_IsNamedWithAnOrdinalSuffix(string sql, string[] expectedNames, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE a (id INTEGER, name TEXT)");
            db.ExecuteSQL("INSERT INTO a VALUES (1, 'x')");

            Assert.Equal(expectedNames, db.ExecuteQuery(sql).Single().Keys);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void AddColumn_TakenName_UsesTheNextFreeSuffix()
    {
        var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["id"] = 1, ["id:1"] = 2 };

        ProjectionKeyNameNormalizer.AddColumn(row, "ID", 3);

        Assert.Equal(["id", "id:1", "ID:2"], row.Keys);
        Assert.Equal(3, row["id:2"]);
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
