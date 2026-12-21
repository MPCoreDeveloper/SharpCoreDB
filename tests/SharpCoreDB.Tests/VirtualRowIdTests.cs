// <copyright file="VirtualRowIdTests.cs" company="MPCoreDeveloper">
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
/// <see cref="SqliteRowIdMode.VirtualInteger"/>: the persisted hidden integer rowid mapping on keyless tables
/// (SQLite-compatible <c>rowid</c>/<c>oid</c>/<c>_rowid_</c>) while <c>_rowid</c> stays the native ULID.
/// </summary>
public sealed class VirtualRowIdTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_VirtualRowId_{Guid.NewGuid():N}");

    public VirtualRowIdTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private string PathFor(bool singleFile) => Path.Combine(_root, singleFile ? "db.scdb" : "dir");

    private IDatabase Open(bool singleFile) =>
        _factory.Create(
            PathFor(singleFile),
            "pw",
            config: new DatabaseConfig { SqliteRowIdMode = SqliteRowIdMode.VirtualInteger });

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KeylessTable_PersistsVirtualRowIdMapping(bool singleFile)
    {
        List<(string RowId, string Ulid)> before;
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t(a INTEGER, b TEXT)");
            Assert.True(db.TryGetTable("t", out var table));
            Assert.True(table.HasInternalRowId);
            Assert.Contains("_rowid", table.Columns);
            Assert.Contains("__scdb_vrowid", table.Columns);
            Assert.Equal(2, db.ExecuteQuery("PRAGMA table_info('t')").Count);

            db.ExecuteSQL("INSERT INTO t (a, b) VALUES (10, 'p')");
            db.ExecuteSQL("INSERT INTO t (a, b) VALUES (20, 'q')");
            db.ExecuteSQL("INSERT INTO t VALUES (30, 'r')");

            Assert.Equal(["10|p", "20|q", "30|r"], Rows(db, "SELECT a, b FROM t ORDER BY a"));
            Assert.Equal(["1", "2", "3"], Rows(db, "SELECT rowid FROM t ORDER BY rowid"));
            Assert.Equal(["1", "2"], Rows(db, "SELECT oid AS o FROM t WHERE rowid <= 2 ORDER BY o"));
            Assert.Equal(["20|q"], Rows(db, "SELECT a, b FROM t WHERE rowid = 2"));
            Assert.Equal(["3|1"], Rows(db, "SELECT MAX(rowid), MIN(rowid) FROM t"));
            Assert.Equal(["2"], Rows(db, "SELECT COUNT(rowid) AS n FROM t WHERE rowid IN (1, 3)"));
            Assert.All(db.ExecuteQuery("SELECT * FROM t"), row =>
            {
                Assert.False(row.ContainsKey("_rowid"));
                Assert.False(row.ContainsKey("__scdb_vrowid"));
            });

            var both = db.ExecuteQuery("SELECT rowid, _rowid FROM t ORDER BY rowid");
            Assert.Equal(3, both.Count);
            Assert.All(both, row => Assert.Equal(26, row["_rowid"]?.ToString()?.Length));
            Assert.DoesNotContain(both, row => row.ContainsKey("__scdb_vrowid"));

            db.ExecuteSQL("UPDATE t SET b = 'Q' WHERE rowid = 2");
            Assert.Equal(["2|20|Q"], Rows(db, "SELECT rowid, a, b FROM t WHERE rowid = 2"));
            db.ExecuteSQL("DELETE FROM t WHERE rowid = 1");
            Assert.Equal(["2", "3"], Rows(db, "SELECT rowid FROM t ORDER BY rowid"));

            // SQLite max + 1 after deleting the smallest row: max is 3, so the next id is 4.
            db.ExecuteSQL("INSERT INTO t (a, b) VALUES (40, 's')");
            Assert.Equal(["2", "3", "4"], Rows(db, "SELECT rowid FROM t ORDER BY rowid"));

            // Multi-row INSERT assigns consecutive ids and skips both hidden storage columns.
            db.ExecuteSQL("INSERT INTO t VALUES (50, 't'), (60, 'u')");
            Assert.Equal(["2", "3", "4", "5", "6"], Rows(db, "SELECT rowid FROM t ORDER BY rowid"));

            before = [.. db.ExecuteQuery("SELECT rowid, _rowid FROM t ORDER BY rowid")
                .Select(r => (r["rowid"]!.ToString()!, r["_rowid"]!.ToString()!))];
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = Open(singleFile);
        try
        {
            var after = reopened.ExecuteQuery("SELECT rowid, _rowid FROM t ORDER BY rowid")
                .Select(r => (r["rowid"]!.ToString()!, r["_rowid"]!.ToString()!)).ToList();
            Assert.Equal(before, after);
            reopened.ExecuteSQL("INSERT INTO t (a, b) VALUES (70, 'v')");
            Assert.Equal(["2", "3", "4", "5", "6", "7"], Rows(reopened, "SELECT rowid FROM t ORDER BY rowid"));
            Assert.Equal(["70|v"], Rows(reopened, "SELECT a, b FROM t WHERE rowid = 7"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LastInsertRowId_ReportsTheVirtualInteger(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t(a INTEGER, b TEXT)");
            db.ExecuteSQL("INSERT INTO t (a, b) VALUES (10, 'p')");
            db.ExecuteSQL("INSERT INTO t (a, b) VALUES (20, 'q')");
            Assert.Equal(["2"], Rows(db, "SELECT last_insert_rowid() AS l"));
            var row = db.ExecuteQuery("SELECT rowid, _rowid FROM t WHERE rowid = 2").Single();
            Assert.Equal("2", Text(row["rowid"]));
            Assert.Equal(26, row["_rowid"]?.ToString()?.Length);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VirtualRowId_IsSelectableInAJoin(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t(a INTEGER, b TEXT)");
            db.ExecuteSQL("CREATE TABLE u(a INTEGER, c TEXT)");
            db.ExecuteSQL("INSERT INTO t (a, b) VALUES (10, 'p'), (20, 'q')");
            db.ExecuteSQL("INSERT INTO u (a, c) VALUES (10, 'x'), (20, 'y')");

            Assert.Equal(
                ["1|p|1|x", "2|q|2|y"],
                Rows(db, "SELECT t.rowid, t.b, u.rowid, u.c FROM t JOIN u ON t.a = u.a ORDER BY t.rowid"));
            Assert.Equal(
                ["1|p", "2|q"],
                Rows(db, "SELECT t.rowid, t.b FROM t JOIN u ON t.a = u.a ORDER BY t.rowid"));
            Assert.Equal(
                ["20|y"],
                Rows(db, "SELECT t.a, u.c FROM t JOIN u ON t.a = u.a WHERE u.rowid = 2"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IntegerPrimaryKeyTable_IsUnchanged(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE k(id INTEGER PRIMARY KEY, b TEXT)");
            Assert.True(db.TryGetTable("k", out var table));
            Assert.False(table.HasInternalRowId);
            Assert.DoesNotContain("__scdb_vrowid", table.Columns);
            db.ExecuteSQL("INSERT INTO k VALUES (5, 'p')");
            db.ExecuteSQL("INSERT INTO k VALUES (9, 'q')");
            Assert.Equal(["5|p", "9|q"], Rows(db, "SELECT rowid, b FROM k ORDER BY rowid"));
            Assert.Null(((IMetadataProvider)db).GetTables().Single(t => t.Name == "k").RowIdColumn);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
