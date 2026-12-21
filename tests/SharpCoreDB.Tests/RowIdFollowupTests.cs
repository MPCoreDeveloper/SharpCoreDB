// <copyright file="RowIdFollowupTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Follow-ups #851 (view SELECT * duplicates columns), #852 (pragma_table_info table-valued form) and
/// #850 (cached virtual rowid max semantics).
/// </summary>
public sealed class RowIdFollowupTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly ServiceProvider _provider;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_RowIdFollowup_{Guid.NewGuid():N}");

    public RowIdFollowupTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
        _provider.Dispose();
    }

    private string PathFor(bool singleFile) => Path.Combine(_root, singleFile ? "db.scdb" : "dir");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectStarFromSelectStarView_ReturnsEachColumnOnce(bool singleFile)
    {
        var db = _factory.Create(PathFor(singleFile), "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (a INTEGER, b TEXT)");
            db.ExecuteSQL("INSERT INTO t (a, b) VALUES (1, 'x'), (2, 'y')");
            db.ExecuteSQL("CREATE VIEW v AS SELECT * FROM t");

            var rows = db.ExecuteQuery("SELECT * FROM v ORDER BY a");
            Assert.Equal(2, rows.Count);
            Assert.Equal("a,b", string.Join(",", rows[0].Keys));
            Assert.Equal(["1", "x"], [Convert.ToString(rows[0]["a"]), Convert.ToString(rows[0]["b"])]);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PragmaTableInfo_TableValuedForm_MatchesPragma(bool singleFile)
    {
        var db = _factory.Create(PathFor(singleFile), "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, b TEXT DEFAULT 'z')");
            var direct = db.ExecuteQuery("PRAGMA table_info('t')");
            var tableValued = db.ExecuteQuery("SELECT * FROM pragma_table_info('t') ORDER BY cid");

            Assert.Equal(direct.Count, tableValued.Count);
            Assert.Equal(
                direct.Select(static r => string.Join("|", r.Values.Select(static v => Convert.ToString(v) ?? "NULL"))),
                tableValued.Select(static r => string.Join("|", r.Values.Select(static v => Convert.ToString(v) ?? "NULL"))));
            Assert.Equal(
                ["b|TEXT"],
                db.ExecuteQuery("SELECT name, type FROM pragma_table_info('t') WHERE name = 'b'")
                    .Select(static r => $"{r["name"]}|{r["type"]}"));
            Assert.Empty(db.ExecuteQuery("SELECT * FROM pragma_table_info('missing_table')"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VirtualRowId_NextValueRemainsCorrectAfterDeletingHighestRow(bool singleFile)
    {
        var db = _factory.Create(PathFor(singleFile), "pw", config: new DatabaseConfig
        {
            SqliteRowIdMode = SqliteRowIdMode.VirtualInteger,
        });
        try
        {
            db.ExecuteSQL("CREATE TABLE t (a INTEGER)");
            db.ExecuteSQL("INSERT INTO t (a) VALUES (10), (20), (30)");
            db.ExecuteSQL("DELETE FROM t WHERE rowid = 3");
            db.ExecuteSQL("INSERT INTO t (a) VALUES (40)");
            Assert.Equal(["1", "2", "3"], db.ExecuteQuery("SELECT rowid FROM t ORDER BY rowid")
                .Select(static r => Convert.ToString(r["rowid"])));

            db.ExecuteSQL("DELETE FROM t WHERE rowid = 1");
            db.ExecuteSQL("INSERT INTO t (a) VALUES (50)");
            Assert.Equal(["2", "3", "4"], db.ExecuteQuery("SELECT rowid FROM t ORDER BY rowid")
                .Select(static r => Convert.ToString(r["rowid"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
