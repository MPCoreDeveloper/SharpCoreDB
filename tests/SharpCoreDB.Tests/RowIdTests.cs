// <copyright file="RowIdTests.cs" company="MPCoreDeveloper">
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
/// SQLite's rowid (also oid and _rowid_): in a table with an INTEGER PRIMARY KEY that column is the rowid, so each name
/// reads it in SELECT, WHERE, ORDER BY, UPDATE and DELETE, qualified or not, and the result column takes the key's name.
/// The engine refused the names as select items, read NULL for them in WHERE, so a filter matched no row, and an UPDATE
/// or DELETE by rowid changed nothing. Each expected result is SQLite 3.53's, on both storages.
/// </summary>
public sealed class RowIdTests : IDisposable
{
    private static readonly string[] Keyed =
    [
        "CREATE TABLE k(id INTEGER PRIMARY KEY, b TEXT)",
        "INSERT INTO k VALUES (5, 'p')",
        "INSERT INTO k VALUES (9, 'q')",
        "INSERT INTO k VALUES (12, 'r')",
    ];

    private static readonly string[] TwoKeyed =
    [
        "CREATE TABLE k(id INTEGER PRIMARY KEY, b TEXT)",
        "INSERT INTO k VALUES (5, 'p')",
        "INSERT INTO k VALUES (9, 'q')",
    ];

    private static readonly string[] Linked =
    [
        "CREATE TABLE m(n INTEGER PRIMARY KEY, kid INTEGER)",
        "INSERT INTO m VALUES (1, 9)",
    ];

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public RowIdTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_RowId_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_RowId_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    /// <summary>A script: its setup, the query under test, and either SQLite's rows or SQLite's error.</summary>
    private sealed record Script(string[] Statements, string Statement, string[]? Expected, string? Error);

    private static readonly Script[] Scripts =
    [
        new([.. TwoKeyed], "SELECT rowid, id FROM k ORDER BY id", ["5|5", "9|9"], null),
        new([.. TwoKeyed], "SELECT b FROM k WHERE rowid = 9", ["q"], null),
        new([.. TwoKeyed], "SELECT rowid FROM k WHERE b = 'p'", ["5"], null),
        new([.. Keyed], "SELECT rowid, b FROM k ORDER BY rowid DESC", ["12|r", "9|q", "5|p"], null),
        new([.. Keyed], "SELECT b FROM k WHERE rowid > 6 ORDER BY b", ["q", "r"], null),
        new([.. Keyed], "SELECT oid, _rowid_, ROWID FROM k WHERE b = 'q'", ["9|9|9"], null),
        new([.. Keyed], "SELECT k.rowid FROM k WHERE b = 'r'", ["12"], null),
        new([.. Keyed], "SELECT x.rowid, x.b FROM k AS x WHERE x.rowid = 9", ["9|q"], null),
        new([.. Keyed], "SELECT x.rowid FROM k x ORDER BY x.rowid", ["5", "9", "12"], null),
        new([.. Keyed], "SELECT MAX(rowid), MIN(rowid), COUNT(rowid) FROM k", ["12|5|3"], null),
        new([.. Keyed], "SELECT rowid + 1 FROM k WHERE b = 'p'", ["6"], null),
        new([.. Keyed], "SELECT b FROM k WHERE rowid IN (5, 12) ORDER BY b", ["p", "r"], null),
        new([.. Keyed], "SELECT b FROM k WHERE rowid = (SELECT MAX(rowid) FROM k)", ["r"], null),
        new([.. Keyed], "SELECT rowid AS r FROM k WHERE r > 5 ORDER BY r", ["9", "12"], null),
        new([.. Keyed], "SELECT * FROM k WHERE rowid = 9", ["9|q"], null),
        new([.. Keyed, "UPDATE k SET b = 'z' WHERE rowid = 9"], "SELECT id, b FROM k ORDER BY id", ["5|p", "9|z", "12|r"], null),
        new([.. Keyed, "DELETE FROM k WHERE rowid = 5"], "SELECT rowid, b FROM k ORDER BY rowid", ["9|q", "12|r"], null),
        new([.. Keyed, "DELETE FROM k WHERE oid >= 9"], "SELECT id FROM k", ["5"], null),
        new([.. Keyed, "UPDATE k SET b = 'u' WHERE _rowid_ BETWEEN 5 AND 9"], "SELECT b FROM k ORDER BY id", ["u", "u", "r"], null),
        new([.. Keyed, "INSERT INTO k (b) VALUES ('s')"], "SELECT rowid, b FROM k ORDER BY rowid", ["5|p", "9|q", "12|r", "13|s"], null),
        new([.. Keyed], "SELECT b FROM k ORDER BY rowid LIMIT 1", ["p"], null),
        new([.. Keyed], "SELECT COUNT(*) FROM k WHERE rowid <> 9", ["2"], null),
        new([.. Keyed, .. Linked], "SELECT k.b FROM k JOIN m ON m.kid = k.rowid", ["q"], null),
        new([.. Keyed, .. Linked], "SELECT k.rowid, m.rowid FROM k JOIN m ON m.kid = k.id", ["9|1"], null),
        new([.. Keyed, .. Linked], "SELECT rowid FROM k JOIN m ON m.kid = k.id", null, "ambiguous column name: rowid"),
        new(["CREATE TABLE w(rowid INTEGER, b TEXT)", "INSERT INTO w VALUES (77, 'a')"], "SELECT rowid, b FROM w", ["77|a"], null),
        new(["CREATE TABLE w(id INTEGER PRIMARY KEY, oid TEXT)", "INSERT INTO w VALUES (3, 'x')"], "SELECT oid, rowid FROM w", ["x|3"], null),
        new([.. Keyed], "SELECT b FROM k WHERE b = 'rowid'", [], null),
        new([.. Keyed], "SELECT 'rowid' FROM k WHERE id = 5", ["rowid"], null),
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
    public void Script_WithRowId_MatchesSqlite(bool singleFile, int index)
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
                var error = Assert.ThrowsAny<Exception>(() => Rows(db, script.Statement));
                Assert.Equal(script.Error, error.GetBaseException().Message);
            }
            else
            {
                Assert.Equal(script.Expected!, Rows(db, script.Statement));
            }
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false, "SELECT rowid FROM t")]
    [InlineData(true, "SELECT rowid FROM t")]
    [InlineData(false, "SELECT a FROM t WHERE oid = 1")]
    [InlineData(true, "SELECT a FROM t WHERE oid = 1")]
    public void Query_RowIdWithoutIntegerKey_IsRefused(bool singleFile, string sql)
    {
        // Neither storage keeps an integer row identifier for a table without an INTEGER PRIMARY KEY, so the name is
        // refused with the table named, where it read NULL and matched no row.
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t(a INTEGER, b TEXT)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'x')");

            var error = Assert.ThrowsAny<Exception>(() => Rows(db, sql));
            Assert.Contains("only a table with an INTEGER PRIMARY KEY has a rowid", error.GetBaseException().Message);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Update_RowIdWithoutIntegerKey_IsRefusedAndChangesNothing(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t(a INTEGER, b TEXT)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'x')");

            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("UPDATE t SET b = 'w' WHERE rowid = 1"));
            Assert.Equal(["1|x"], Rows(db, "SELECT a, b FROM t"));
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
        double d when d == Math.Floor(d) => ((long)d).ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    private IDatabase Open(bool singleFile) => _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
}
