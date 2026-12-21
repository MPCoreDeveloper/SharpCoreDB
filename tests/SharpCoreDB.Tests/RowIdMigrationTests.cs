// <copyright file="RowIdMigrationTests.cs" company="MPCoreDeveloper">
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
/// Spec 010 Phase 5: the migration helper for pre-existing keyless tables on directory and single-file storage.
/// </summary>
public sealed class RowIdMigrationTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly ServiceProvider _provider;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_RowIdMigration_{Guid.NewGuid():N}");

    public RowIdMigrationTests()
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

    private static string[] Rows(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(static r => string.Join("|", r.Values.Select(static v =>
            Convert.ToString(v, CultureInfo.InvariantCulture) ?? "NULL")))];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddVirtualIntegerRowId_BackfillsExistingKeylessRowsAndPersists(bool singleFile)
    {
        var db = _factory.Create(PathFor(singleFile), "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t(a INTEGER, b TEXT)");
            db.ExecuteSQL("CREATE TABLE k(id INTEGER PRIMARY KEY, b TEXT)");
            db.ExecuteSQL("INSERT INTO t (a, b) VALUES (10, 'p'), (20, 'q'), (30, 'r')");
            db.ExecuteSQL("INSERT INTO k (id, b) VALUES (5, 'k')");

            var report = db.MigrateKeylessRowIds(new RowIdMigrationOptions { AddVirtualIntegerRowId = true });

            Assert.Equal(2, report.TablesScanned);
            Assert.Equal(1, report.TablesMigrated);
            Assert.Equal(["t"], report.MigratedTables);
            Assert.Equal(3, report.VirtualRowIdsBackfilled);

            Assert.True(db.TryGetTable("t", out var table));
            Assert.Contains("__scdb_vrowid", table.Columns);
            Assert.True(db.TryGetTable("k", out var keyed));
            Assert.DoesNotContain("__scdb_vrowid", keyed.Columns);

            Assert.Equal(["1|10", "2|20", "3|30"], Rows(db, "SELECT rowid, a FROM t ORDER BY rowid"));
            Assert.All(db.ExecuteQuery("SELECT * FROM t"), row =>
            {
                Assert.False(row.ContainsKey("_rowid"));
                Assert.False(row.ContainsKey("__scdb_vrowid"));
            });

            db.ExecuteSQL("INSERT INTO t (a, b) VALUES (40, 's')");
            Assert.Equal(["1|10", "2|20", "3|30", "4|40"], Rows(db, "SELECT rowid, a FROM t ORDER BY rowid"));

            var again = db.MigrateKeylessRowIds(new RowIdMigrationOptions { AddVirtualIntegerRowId = true });
            Assert.Equal(0, again.TablesMigrated);
            Assert.Equal(0, again.VirtualRowIdsBackfilled);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(PathFor(singleFile), "pw");
        try
        {
            Assert.Equal(["1|10", "2|20", "3|30", "4|40"], Rows(reopened, "SELECT rowid, a FROM t ORDER BY rowid"));
            reopened.ExecuteSQL("INSERT INTO t (a, b) VALUES (50, 't')");
            Assert.Equal(["1", "2", "3", "4", "5"], Rows(reopened, "SELECT rowid FROM t ORDER BY rowid"));
            Assert.Equal(["5|50"], Rows(reopened, "SELECT rowid, a FROM t WHERE rowid = 5"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DefaultOptions_AreANoOpForDirectoryAndSingleFileTables(bool singleFile)
    {
        var db = _factory.Create(PathFor(singleFile), "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t(a INTEGER)");
            db.ExecuteSQL("INSERT INTO t (a) VALUES (1)");
            var report = db.MigrateKeylessRowIds();
            Assert.Equal(1, report.TablesScanned);
            Assert.Equal(0, report.TablesMigrated);
            Assert.Equal(0, report.VirtualRowIdsBackfilled);
            Assert.True(db.TryGetTable("t", out var table));
            Assert.DoesNotContain("__scdb_vrowid", table.Columns);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void LegacySingleFileKeylessTable_GainsUlidRowIdOnMigration()
    {
        var path = PathFor(singleFile: true);
        var db = _factory.Create(path, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE legacy(a INTEGER, b TEXT)");
            db.ExecuteSQL("INSERT INTO legacy (a, b) VALUES (10, 'p'), (20, 'q')");
            Assert.True(db.TryGetTable("legacy", out var itable));
            var table = Assert.IsType<SharpCoreDB.SingleFileTable>(itable);

            // Simulate a pre-Phase-1 single-file schema: no hidden _rowid column or values.
            var cacheField = typeof(SharpCoreDB.SingleFileTable).GetField(
                "_rowCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var cache = Assert.IsType<System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, object>>>(
                cacheField!.GetValue(table));
            foreach (var row in cache)
            {
                row.Remove("_rowid");
            }

            int index = table.Columns.IndexOf("_rowid");
            Assert.Equal(0, index);
            table.Columns.RemoveAt(0);
            table.ColumnTypes.RemoveAt(0);
            table.IsAuto.RemoveAt(0);
            table.IsNotNull.RemoveAt(0);
            table.DefaultValues.RemoveAt(0);
            table.DefaultExpressions.RemoveAt(0);
            table.ColumnCheckExpressions.RemoveAt(0);
            table.GeneratedColumnExpressions.RemoveAt(0);
            table.ColumnCollations.RemoveAt(0);
            table.ColumnLocaleNames.RemoveAt(0);
            table.PrimaryKeyColumnIndexes.Clear();
            table.PrimaryKeyIndex = -1;
            table.KeysModelled = false;
            table.HasInternalRowId = false;

            var report = db.MigrateKeylessRowIds();

            Assert.Equal(1, report.TablesMigrated);
            Assert.Equal(2, report.UlidRowIdsBackfilled);
            Assert.True(table.HasInternalRowId);
            Assert.Equal("_rowid", table.Columns[0]);
            Assert.Equal(0, table.PrimaryKeyIndex);
            Assert.Equal(["10|p", "20|q"], Rows(db, "SELECT a, b FROM legacy ORDER BY a"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(path, "pw");
        try
        {
            var rows = reopened.ExecuteQuery("SELECT _rowid, a, b FROM legacy ORDER BY a");
            Assert.Equal(2, rows.Count);
            Assert.All(rows, row => Assert.Equal(26, row["_rowid"]?.ToString()?.Length));
            Assert.NotEqual(rows[0]["_rowid"]?.ToString(), rows[1]["_rowid"]?.ToString());
            Assert.All(reopened.ExecuteQuery("SELECT * FROM legacy"), row =>
                Assert.False(row.ContainsKey("_rowid")));

            var again = reopened.MigrateKeylessRowIds();
            Assert.Equal(0, again.TablesMigrated);
            Assert.Equal(0, again.UlidRowIdsBackfilled);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ReadOnlyDatabase_IsRefused()
    {
        var path = PathFor(false);
        var writer = _factory.Create(path, "pw");
        try
        {
            writer.ExecuteSQL("CREATE TABLE t(a INTEGER)");
        }
        finally
        {
            (writer as IDisposable)?.Dispose();
        }

        var reader = _factory.Create(path, "pw", isReadOnly: true);
        try
        {
            Assert.Throws<InvalidOperationException>(() =>
                reader.MigrateKeylessRowIds(new RowIdMigrationOptions { AddVirtualIntegerRowId = true }));
        }
        finally
        {
            (reader as IDisposable)?.Dispose();
        }
    }
}
