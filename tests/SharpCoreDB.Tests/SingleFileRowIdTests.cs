// <copyright file="SingleFileRowIdTests.cs" company="MPCoreDeveloper">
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
/// AUTO-ROWID parity: a keyless table gets the hidden ULID <c>_rowid</c> on both storage layouts, and the new
/// <see cref="SqliteRowIdMode.VirtualInteger"/> mode adds the persisted virtual integer rowid mapping
/// (<c>__scdb_vrowid</c>) without replacing the ULID.
/// </summary>
public sealed class SingleFileRowIdTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_UlidRowId_{Guid.NewGuid():N}");

    public SingleFileRowIdTests()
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

    private IDatabase Open(bool singleFile, SqliteRowIdMode mode = SqliteRowIdMode.NativeUlid) =>
        _factory.Create(
            PathFor(singleFile),
            "pw",
            config: new DatabaseConfig { SqliteRowIdMode = mode });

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
    public void KeylessTable_HasHiddenUlidRowId_AndHidesItFromSelectStar(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t(a INTEGER, b TEXT)");
            Assert.True(db.TryGetTable("t", out var table));
            Assert.True(table.HasInternalRowId);
            Assert.Equal(0, table.PrimaryKeyIndex);
            Assert.Equal("_rowid", table.Columns[0]);
            Assert.Equal(DataType.Ulid, table.ColumnTypes[0]);
            Assert.True(table.IsAuto[0]);

            db.ExecuteSQL("INSERT INTO t (a, b) VALUES (10, 'p')");
            db.ExecuteSQL("INSERT INTO t (a, b) VALUES (20, 'q')");
            db.ExecuteSQL("INSERT INTO t VALUES (30, 'r')");

            Assert.Equal(["10|p", "20|q", "30|r"], Rows(db, "SELECT a, b FROM t ORDER BY a"));
            Assert.All(db.ExecuteQuery("SELECT * FROM t"), row =>
            {
                Assert.False(row.ContainsKey("_rowid"));
                Assert.False(row.ContainsKey("__scdb_vrowid"));
            });

            var ids = db.ExecuteQuery("SELECT _rowid FROM t ORDER BY a")
                .Select(r => r["_rowid"]?.ToString()).ToList();
            Assert.Equal(3, ids.Count);
            Assert.All(ids, id => Assert.Equal(26, id!.Length));
            Assert.Equal(3, ids.Distinct().Count());

            Assert.Equal(["q"], Rows(db, $"SELECT b FROM t WHERE _rowid = '{ids[1]}'"));
            db.ExecuteSQL($"UPDATE t SET b = 'Q' WHERE _rowid = '{ids[1]}'");
            Assert.Equal(["Q"], Rows(db, $"SELECT b FROM t WHERE _rowid = '{ids[1]}'"));
            db.ExecuteSQL($"DELETE FROM t WHERE _rowid = '{ids[0]}'");
            Assert.Equal(["Q", "r"], Rows(db, "SELECT b FROM t ORDER BY b"));

            var meta = (IMetadataProvider)db;
            Assert.Equal("_rowid", meta.GetTables().Single(x => x.Name == "t").RowIdColumn);
            Assert.DoesNotContain(meta.GetColumns("t"), c => c.Name == "_rowid" || c.Name == "__scdb_vrowid");
            Assert.Equal(2, db.ExecuteQuery("PRAGMA table_info('t')").Count);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        // Reopen keeps the same ULID identities.
        var reopened = Open(singleFile);
        try
        {
            Assert.Equal(["Q", "r"], Rows(reopened, "SELECT b FROM t ORDER BY b"));
            var ids = reopened.ExecuteQuery("SELECT _rowid FROM t ORDER BY b")
                .Select(r => r["_rowid"]?.ToString()).ToList();
            Assert.All(ids, id => Assert.Equal(26, id!.Length));
            reopened.ExecuteSQL("INSERT INTO t VALUES (40, 's')");
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }
}
