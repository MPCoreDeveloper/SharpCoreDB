// <copyright file="AlterTableColumnTests.cs" company="MPCoreDeveloper">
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
/// <c>ALTER TABLE … ADD COLUMN</c> and <c>DROP COLUMN</c> on a table that holds rows leave it readable and writable, as in
/// SQLite. On directory storage only fixed-width records (a table with a declared primary key) were rewritten for the new
/// column set; a keyless table's variable-width records were not, so the next SELECT threw "Data truncated during
/// deserialization" and the next INSERT a KeyNotFoundException. Each expected result is SQLite 3.53's, on both storages.
/// </summary>
public sealed class AlterTableColumnTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AlterTableColumnTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AlterTableColumnTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AlterTableColumnTests_Scdb_{Guid.NewGuid():N}.scdb");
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
                "CREATE TABLE t (id INTEGER, name TEXT)",
                "INSERT INTO t VALUES (1, 'a')",
                "ALTER TABLE t ADD COLUMN n INTEGER",
            ],
            "SELECT id, name, n FROM t",
            ["1|a|NULL"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT)",
                "INSERT INTO t VALUES (1, 'a')",
                "ALTER TABLE t ADD COLUMN n INTEGER DEFAULT 7",
            ],
            "SELECT id, name, n FROM t",
            ["1|a|7"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT)",
                "INSERT INTO t VALUES (1, 'a')",
                "ALTER TABLE t ADD COLUMN s TEXT",
            ],
            "SELECT id, name, s FROM t",
            ["1|a|NULL"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT)",
                "INSERT INTO t VALUES (1, 'a')",
                "ALTER TABLE t ADD COLUMN s TEXT DEFAULT 'z'",
            ],
            "SELECT id, name, s FROM t",
            ["1|a|z"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, n INTEGER)",
                "INSERT INTO t VALUES (1, 2)",
                "ALTER TABLE t ADD COLUMN m INTEGER",
            ],
            "SELECT id, n, m FROM t",
            ["1|2|NULL"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, n INTEGER)",
                "INSERT INTO t VALUES (1, 2)",
                "ALTER TABLE t ADD COLUMN s TEXT",
            ],
            "SELECT id, n, s FROM t",
            ["1|2|NULL"]),
        new(
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)",
                "INSERT INTO t VALUES (1, 'a')",
                "ALTER TABLE t ADD COLUMN n INTEGER",
            ],
            "SELECT id, name, n FROM t",
            ["1|a|NULL"]),
        new(
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)",
                "INSERT INTO t VALUES (1, 'a')",
                "ALTER TABLE t ADD COLUMN n INTEGER",
                "INSERT INTO t VALUES (2, 'b', 3)",
            ],
            "SELECT id, name, n FROM t ORDER BY id",
            ["1|a|NULL", "2|b|3"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT)",
                "INSERT INTO t VALUES (1, 'a')",
                "ALTER TABLE t ADD COLUMN n INTEGER",
                "UPDATE t SET n = 5",
            ],
            "SELECT id, name, n FROM t",
            ["1|a|5"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT)",
                "INSERT INTO t VALUES (1, 'a')",
                "ALTER TABLE t ADD COLUMN n INTEGER",
                "DELETE FROM t WHERE id = 1",
            ],
            "SELECT COUNT(*) FROM t",
            ["0"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT)",
                "ALTER TABLE t ADD COLUMN n INTEGER",
                "INSERT INTO t VALUES (1, 'a', 2)",
            ],
            "SELECT id, name, n FROM t",
            ["1|a|2"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT)",
                "INSERT INTO t VALUES (1, 'a')",
                "INSERT INTO t VALUES (2, 'b')",
                "ALTER TABLE t ADD COLUMN n INTEGER",
                "ALTER TABLE t ADD COLUMN s TEXT",
            ],
            "SELECT id, name, n, s FROM t ORDER BY id",
            ["1|a|NULL|NULL", "2|b|NULL|NULL"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT)",
                "INSERT INTO t VALUES (1, 'a')",
                "ALTER TABLE t ADD COLUMN n REAL",
            ],
            "SELECT id, n FROM t",
            ["1|NULL"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT, n INTEGER)",
                "INSERT INTO t VALUES (1, 'a', 2)",
                "ALTER TABLE t DROP COLUMN n",
            ],
            "SELECT id, name FROM t",
            ["1|a"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT, n INTEGER)",
                "INSERT INTO t VALUES (1, 'a', 2)",
                "ALTER TABLE t DROP COLUMN name",
            ],
            "SELECT id, n FROM t",
            ["1|2"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT, n INTEGER)",
                "INSERT INTO t VALUES (1, 'a', 2)",
                "ALTER TABLE t DROP COLUMN name",
                "INSERT INTO t VALUES (2, 3)",
            ],
            "SELECT id, n FROM t ORDER BY id",
            ["1|2", "2|3"]),
        new(
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, n INTEGER)",
                "INSERT INTO t VALUES (1, 'a', 2)",
                "ALTER TABLE t DROP COLUMN name",
            ],
            "SELECT id, n FROM t",
            ["1|2"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT)",
                "CREATE INDEX ix ON t (name)",
                "INSERT INTO t VALUES (1, 'a')",
                "INSERT INTO t VALUES (2, 'b')",
                "ALTER TABLE t ADD COLUMN n INTEGER",
            ],
            "SELECT id FROM t WHERE name = 'b'",
            ["2"]),
        new(
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)",
                "CREATE INDEX ix ON t (name)",
                "INSERT INTO t VALUES (1, 'a')",
                "INSERT INTO t VALUES (2, 'b')",
                "ALTER TABLE t ADD COLUMN n INTEGER",
            ],
            "SELECT id FROM t WHERE name = 'b'",
            ["2"]),
        new(
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)",
                "INSERT INTO t VALUES (1, 'a')",
                "INSERT INTO t VALUES (2, 'b')",
                "ALTER TABLE t ADD COLUMN n INTEGER",
            ],
            "SELECT name FROM t WHERE id = 2",
            ["b"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT)",
                "INSERT INTO t VALUES (1, 'a')",
                "INSERT INTO t VALUES (2, 'b')",
                "ALTER TABLE t ADD COLUMN n INTEGER",
                "UPDATE t SET n = id * 10 WHERE id = 2",
            ],
            "SELECT id, name, n FROM t ORDER BY id",
            ["1|a|NULL", "2|b|20"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT)",
                "INSERT INTO t VALUES (1, 'a')",
                "UPDATE t SET name = 'b'",
                "ALTER TABLE t ADD COLUMN n INTEGER",
            ],
            "SELECT id, name, n FROM t",
            ["1|b|NULL"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT)",
                "INSERT INTO t VALUES (1, 'a')",
                "INSERT INTO t VALUES (2, 'b')",
                "DELETE FROM t WHERE id = 1",
                "ALTER TABLE t ADD COLUMN n INTEGER",
            ],
            "SELECT id, name, n FROM t",
            ["2|b|NULL"]),
        new(
            [
                "CREATE TABLE t (id INTEGER, name TEXT)",
                "INSERT INTO t VALUES (1, 'a')",
                "ALTER TABLE t ADD COLUMN n INTEGER",
                "ALTER TABLE t DROP COLUMN n",
            ],
            "SELECT id, name FROM t",
            ["1|a"]),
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
    public void AlterTable_TableWithRows_AnswersAsSqlite(int index, bool singleFile)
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
    [InlineData("CREATE TABLE t (id INTEGER, name TEXT)", false)]
    [InlineData("CREATE TABLE t (id INTEGER, name TEXT)", true)]
    [InlineData("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)", false)]
    [InlineData("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)", true)]
    public void AlterTable_AddColumn_IsStillReadableAfterReopen(string create, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL(create);
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
            db.ExecuteSQL("ALTER TABLE t ADD COLUMN n INTEGER DEFAULT 7");
            db.ExecuteSQL("INSERT INTO t VALUES (2, 'b', 3)");
            db.Flush();
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        db = Open(singleFile);
        try
        {
            Assert.Equal(["1|a|7", "2|b|3"], Rows(db, "SELECT id, name, n FROM t ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void AlterTable_KeylessTable_KeepsEachRowsRowId()
    {
        var db = Open(singleFile: false);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
            db.ExecuteSQL("INSERT INTO t VALUES (2, 'b')");
            var before = Rows(db, "SELECT _rowid, id FROM t ORDER BY id").ToList();

            db.ExecuteSQL("ALTER TABLE t ADD COLUMN n INTEGER");

            Assert.Equal(before, Rows(db, "SELECT _rowid, id FROM t ORDER BY id"));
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
