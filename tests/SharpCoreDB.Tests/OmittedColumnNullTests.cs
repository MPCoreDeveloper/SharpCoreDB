// <copyright file="OmittedColumnNullTests.cs" company="MPCoreDeveloper">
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
/// A column an INSERT leaves out, with no DEFAULT, is NULL, as in SQLite. Directory storage stored the type's zero value
/// ('' for TEXT, 0 for numbers, false, the current time, a new GUID), so the column failed <c>IS NULL</c>, counted in
/// <c>COUNT(col)</c> and <c>AVG</c>, and a NOT NULL column took the zero value instead of refusing the row. Single-file
/// storage already stored NULL. Each expected result is SQLite 3.53's, on both storages.
/// </summary>
public sealed class OmittedColumnNullTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public OmittedColumnNullTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_OmittedColumnNullTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_OmittedColumnNullTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private sealed record Script(string[] Statements, string Query, string[] Expected);

    private static readonly Script[] Scripts =
    [
        new(["CREATE TABLE t (id INTEGER, name TEXT, n INTEGER, r REAL)", "INSERT INTO t (id) VALUES (1)"],
            "SELECT id, name IS NULL, n IS NULL, r IS NULL, typeof(name) FROM t",
            ["1|1|1|1|null"]),
        new(["CREATE TABLE t (id INTEGER, name TEXT, n INTEGER)", "INSERT INTO t (id) VALUES (1)"],
            "SELECT id, name, n FROM t",
            ["1|NULL|NULL"]),
        new(["CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)", "INSERT INTO t (id) VALUES (1)"],
            "SELECT COUNT(*) FROM t WHERE name IS NULL",
            ["1"]),
        new(["CREATE TABLE t (id INTEGER, b BOOLEAN, d DATETIME, g GUID, m DECIMAL, l BIGINT)", "INSERT INTO t (id) VALUES (1)"],
            "SELECT b IS NULL, d IS NULL, g IS NULL, m IS NULL, l IS NULL FROM t",
            ["1|1|1|1|1"]),
        new(["CREATE TABLE t (id INTEGER, name TEXT)", "INSERT INTO t (id) VALUES (1), (2)"],
            "SELECT COUNT(*) FROM t WHERE name IS NULL",
            ["2"]),
        new(["CREATE TABLE t (id INTEGER, name TEXT)", "INSERT INTO t VALUES (1, 'a')", "INSERT INTO t (id) VALUES (2)"],
            "SELECT id FROM t WHERE name IS NULL",
            ["2"]),
        new(["CREATE TABLE t (id INTEGER, name TEXT)", "INSERT INTO t (id) VALUES (1)"],
            "SELECT COUNT(name), COUNT(*), COALESCE(name, 'none') FROM t",
            ["0|1|none"]),
        new(["CREATE TABLE t (id INTEGER, n INTEGER)", "INSERT INTO t (id) VALUES (1)", "INSERT INTO t VALUES (2, 4)"],
            "SELECT SUM(n), AVG(n), COUNT(n) FROM t",
            ["4|4|1"]),
        new(["CREATE TABLE t (id INTEGER, name TEXT)", "INSERT INTO t (id) VALUES (1)", "UPDATE t SET id = 2"],
            "SELECT id, name IS NULL FROM t",
            ["2|1"]),
        new(["CREATE TABLE t (id INTEGER, name TEXT)", "INSERT INTO t (id) VALUES (1)", "UPDATE t SET name = 'x' WHERE name IS NULL"],
            "SELECT id, name FROM t",
            ["1|x"]),
        new(["CREATE TABLE t (id INTEGER, name TEXT)", "CREATE INDEX ix ON t (name)", "INSERT INTO t (id) VALUES (1)", "INSERT INTO t VALUES (2, 'b')"],
            "SELECT id FROM t WHERE name IS NULL",
            ["1"]),
        new(["CREATE TABLE t (id INTEGER, name TEXT UNIQUE)", "INSERT INTO t (id) VALUES (1)", "INSERT INTO t (id) VALUES (2)"],
            "SELECT COUNT(*) FROM t WHERE name IS NULL",
            ["2"]),
        new(["CREATE TABLE s (id INTEGER)", "INSERT INTO s VALUES (1)", "CREATE TABLE t (id INTEGER, name TEXT)", "INSERT INTO t (id) SELECT id FROM s"],
            "SELECT id, name IS NULL FROM t",
            ["1|1"]),
        new(["CREATE TABLE t (id INTEGER, name TEXT DEFAULT 'd', n INTEGER DEFAULT 5)", "INSERT INTO t (id) VALUES (1)"],
            "SELECT name, n FROM t",
            ["d|5"]),
        new(["CREATE TABLE t (id INTEGER, name TEXT)", "INSERT INTO t (id, name) VALUES (1, '')"],
            "SELECT COUNT(*) FROM t WHERE name IS NULL",
            ["0"]),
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
    public void Insert_OmittedColumn_IsNullAsInSqlite(int index, bool singleFile)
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
    [InlineData("CREATE TABLE t (id INTEGER, name TEXT NOT NULL)", false)]
    [InlineData("CREATE TABLE t (id INTEGER, name TEXT NOT NULL)", true)]
    [InlineData("CREATE TABLE t (id INTEGER, name INTEGER NOT NULL)", false)]
    [InlineData("CREATE TABLE t (id INTEGER, name INTEGER NOT NULL)", true)]
    public void Insert_OmittedNotNullColumn_IsRefused(string create, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL(create);
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO t (id) VALUES (1)"));
            Assert.Empty(db.ExecuteQuery("SELECT id FROM t"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Insert_OmittedColumn_IsStillNullAfterReopen(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT, n INTEGER)");
            db.ExecuteSQL("INSERT INTO t (id) VALUES (1)");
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
            Assert.Equal(["1|NULL|NULL", "2|b|3"], Rows(db, "SELECT id, name, n FROM t ORDER BY id"));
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
