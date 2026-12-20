// <copyright file="AnsiPhase4dTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// ANSI SQL Phase 4d: named table constraints on both storages — <c>CREATE TABLE … CONSTRAINT name CHECK (…)</c> and
/// <c>ALTER TABLE … ADD [CONSTRAINT name] CHECK (…)</c> / <c>DROP CONSTRAINT [IF EXISTS] name</c>, with the names
/// persisted across a reopen.
/// </summary>
public sealed class AnsiPhase4dTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase4dTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4d_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4d_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string[] Statements, string Query, string[] Rows)[] Cases =
    [
        (
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER, CONSTRAINT ck_v CHECK (v > 0))",
                "INSERT INTO t VALUES (1, 5)",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|5"]),
        (
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)",
                "ALTER TABLE t ADD CONSTRAINT ck_v CHECK (v > 0)",
                "INSERT INTO t VALUES (1, 5)",
                "INSERT INTO t VALUES (2, 7)",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|5", "2|7"]),
        (
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)",
                "ALTER TABLE t ADD CONSTRAINT ck_v CHECK (v > 0)",
                "ALTER TABLE t DROP CONSTRAINT ck_v",
                "INSERT INTO t VALUES (1, -1)",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|-1"]),
        (
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER, CONSTRAINT ck_v CHECK (v > 0))",
                "ALTER TABLE t DROP CONSTRAINT ck_v",
                "INSERT INTO t VALUES (1, -1)",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|-1"]),
        (
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)",
                "ALTER TABLE t ADD CHECK (v > 0)",
                "ALTER TABLE t DROP CONSTRAINT \"CHECK:t:1\"",
                "INSERT INTO t VALUES (1, -1)",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|-1"]),
        (
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)",
                "ALTER TABLE t DROP CONSTRAINT IF EXISTS nope",
                "INSERT INTO t VALUES (1, 1)",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|1"]),
        (
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)",
                "INSERT INTO t VALUES (1, 'ab')",
                "ALTER TABLE t ADD CONSTRAINT ck_len CHECK (length(name) >= 2)",
                "INSERT INTO t VALUES (2, 'cd')",
            ],
            "SELECT COUNT(*) AS c FROM t",
            ["2"]),
    ];

    public static TheoryData<string[], string, string[], bool> CasesOnBothStorages
    {
        get
        {
            var data = new TheoryData<string[], string, string[], bool>();
            foreach (bool singleFile in (bool[])[false, true])
            {
                foreach (var (statements, query, rows) in Cases)
                {
                    data.Add(statements, query, rows, singleFile);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(CasesOnBothStorages))]
    public void ExecuteQuery_AlterTableConstraint_AnswersAsExpected(
        string[] statements, string query, string[] expected, bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            foreach (var stmt in statements)
            {
                db.ExecuteSQL(stmt);
            }

            var rows = db.ExecuteQuery(query);

            Assert.Equal(expected, rows.Select(static row => string.Join("|", row.Values.Select(Text))));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateTable_NamedTableConstraints_DoNotBecomeColumns(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            db.ExecuteSQL(
                "CREATE TABLE nc (id INTEGER, a INTEGER, CONSTRAINT nc_pk PRIMARY KEY (id), CONSTRAINT nc_chk CHECK (a > 0))");

            var provider = (IMetadataProvider)db;
            var table = provider.GetTables()
                .Single(t => t.Name.Equals("nc", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(["id", "a"], provider.GetColumns(table.Name).Select(static column => column.Name));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlterTableConstraint_AddAndDrop_AreEnforced(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 5)");
            db.ExecuteSQL("ALTER TABLE t ADD CONSTRAINT ck_v CHECK (v > 0)");

            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO t VALUES (2, -1)"));
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("ALTER TABLE t ADD CONSTRAINT ck_v CHECK (v > 10)"));

            db.ExecuteSQL("ALTER TABLE t DROP CONSTRAINT ck_v");
            db.ExecuteSQL("INSERT INTO t VALUES (2, -1)");

            Assert.Equal(["2"], Counter(db));
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("ALTER TABLE t DROP CONSTRAINT ck_v"));
            db.ExecuteSQL("ALTER TABLE t DROP CONSTRAINT IF EXISTS ck_v");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlterTableConstraint_AddCheckOverViolatingRows_IsRefused(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, -1)");

            var refused = Assert.ThrowsAny<Exception>(
                () => db.ExecuteSQL("ALTER TABLE t ADD CONSTRAINT ck_v CHECK (v > 0)"));
            Assert.Contains("CHECK", refused.Message, StringComparison.Ordinal);

            // The refused constraint is not in force: a second violating row is accepted.
            db.ExecuteSQL("INSERT INTO t VALUES (2, -1)");
            Assert.Equal(["2"], Counter(db));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlterTableConstraint_NamesAndEnforcement_PersistAcrossReopen(bool singleFile)
    {
        var path = singleFile ? _scdbPath : _dirPath;
        var db = _factory.Create(path, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER, CONSTRAINT ck_v CHECK (v > 0))");
            db.ExecuteSQL("ALTER TABLE t ADD CONSTRAINT ck_w CHECK (v < 100)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 5)");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(path, "pw");
        try
        {
            Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("INSERT INTO t VALUES (2, -1)"));
            Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("INSERT INTO t VALUES (3, 500)"));
            reopened.ExecuteSQL("ALTER TABLE t DROP CONSTRAINT ck_v");
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }

        var afterDrop = _factory.Create(path, "pw");
        try
        {
            // ck_v is gone (a negative value is accepted); ck_w still holds.
            afterDrop.ExecuteSQL("INSERT INTO t VALUES (2, -1)");
            Assert.ThrowsAny<Exception>(() => afterDrop.ExecuteSQL("INSERT INTO t VALUES (3, 500)"));
            Assert.Equal(["2"], Counter(afterDrop));
        }
        finally
        {
            (afterDrop as IDisposable)?.Dispose();
        }
    }

    private static string[] Counter(IDatabase db) =>
        [.. db.ExecuteQuery("SELECT COUNT(*) AS c FROM t").Select(static row => Text(row.Values.First()))];

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
}
