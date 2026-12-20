// <copyright file="AnsiPhase4cTests.cs" company="MPCoreDeveloper">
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
/// ANSI SQL Phase 4c: <c>ALTER TABLE … ALTER [COLUMN] c SET DEFAULT</c> and <c>DROP DEFAULT</c> on both storages,
/// including persistence across a reopen.
/// </summary>
public sealed class AnsiPhase4cTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase4cTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4c_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4c_Scdb_{Guid.NewGuid():N}.scdb");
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
                "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT DEFAULT 'a', n INTEGER)",
                "ALTER TABLE t ALTER COLUMN v SET DEFAULT 'z'",
                "INSERT INTO t (id) VALUES (1)",
            ],
            "SELECT id, v, n FROM t ORDER BY id",
            ["1|z|NULL"]),
        (
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT DEFAULT 'a')",
                "ALTER TABLE t ALTER COLUMN v DROP DEFAULT",
                "INSERT INTO t (id) VALUES (1)",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|NULL"]),
        (
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT DEFAULT 'x', n INTEGER DEFAULT 5)",
                "ALTER TABLE t ALTER COLUMN n SET DEFAULT 9",
                "INSERT INTO t DEFAULT VALUES",
            ],
            "SELECT id, name, n FROM t",
            ["1|x|9"]),
        (
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, created TEXT)",
                "ALTER TABLE t ALTER COLUMN created SET DEFAULT CURRENT_TIMESTAMP",
                "INSERT INTO t (id) VALUES (1)",
            ],
            "SELECT COUNT(*) AS c FROM t WHERE created IS NOT NULL",
            ["1"]),
        (
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)",
                "ALTER TABLE t ALTER COLUMN V SET DEFAULT 'q'",
                "INSERT INTO t (id) VALUES (1)",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|q"]),
        (
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT DEFAULT 'a')",
                "ALTER TABLE t ALTER COLUMN v SET DEFAULT NULL",
                "INSERT INTO t (id) VALUES (1)",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|NULL"]),
        (
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT DEFAULT 'a')",
                "ALTER TABLE t ALTER COLUMN v SET DEFAULT 'first'",
                "INSERT INTO t (id) VALUES (1)",
                "ALTER TABLE t ALTER COLUMN v SET DEFAULT 'second'",
                "INSERT INTO t (id) VALUES (2)",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|first", "2|second"]),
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
    public void ExecuteQuery_AlterColumnDefault_AnswersAsExpected(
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
    public void AlterColumnDefault_SetAndDrop_PersistsAcrossReopen(bool singleFile)
    {
        var path = singleFile ? _scdbPath : _dirPath;
        var db = _factory.Create(path, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT DEFAULT 'a')");
            db.ExecuteSQL("ALTER TABLE t ALTER COLUMN v SET DEFAULT 'kept'");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(path, "pw");
        try
        {
            reopened.ExecuteSQL("INSERT INTO t (id) VALUES (1)");
            var rows = reopened.ExecuteQuery("SELECT id, v FROM t ORDER BY id");
            Assert.Equal(["1|kept"], rows.Select(static row => string.Join("|", row.Values.Select(Text))));

            reopened.ExecuteSQL("ALTER TABLE t ALTER COLUMN v DROP DEFAULT");
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }

        var afterDrop = _factory.Create(path, "pw");
        try
        {
            afterDrop.ExecuteSQL("INSERT INTO t (id) VALUES (2)");
            var rows = afterDrop.ExecuteQuery("SELECT id, v FROM t ORDER BY id");
            Assert.Equal(["1|kept", "2|NULL"], rows.Select(static row => string.Join("|", row.Values.Select(Text))));
        }
        finally
        {
            (afterDrop as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlterColumnDefault_UnknownColumnOrTable_Throws(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");

            var missingColumn = Assert.ThrowsAny<Exception>(
                () => db.ExecuteSQL("ALTER TABLE t ALTER COLUMN nope SET DEFAULT 'x'"));
            Assert.Contains("nope", missingColumn.Message, StringComparison.Ordinal);

            Assert.ThrowsAny<Exception>(
                () => db.ExecuteSQL("ALTER TABLE missing ALTER COLUMN v SET DEFAULT 'x'"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
}
