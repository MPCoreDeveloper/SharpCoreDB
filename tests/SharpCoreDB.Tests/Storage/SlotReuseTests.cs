// <copyright file="SlotReuseTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

/// <summary>
/// Feature 026 (#1262): opt-in exact-size reuse of deleted append-only record slots. Tombstones remain the
/// durable source of truth; the free list is in-memory and rebuilt from tombstone markers on reopen.
/// </summary>
public sealed class SlotReuseTests : IDisposable
{
    private readonly List<string> _paths = [];
    private readonly DatabaseFactory _factory;

    public SlotReuseTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    public void Dispose() => TempDatabaseFiles.DeleteAll(_paths);

    private string NewDirectory(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), $"SCDB_SlotReuse_{name}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _paths.Add(path);
        return path;
    }

    private static DatabaseConfig Config(bool slotReuse, bool noEncrypt = true, bool buffered = false) => new()
    {
        NoEncryptMode = noEncrypt,
        EnableAtRestRecordEncryption = true,
        EnableSlotReuse = slotReuse,
        EnableBufferedAppends = buffered,
    };

    private IDatabase Open(string directory, DatabaseConfig config) =>
        _factory.Create(directory, "pw", isReadOnly: false, config: config);

    private static string TableFile(string directory, string table = "t") =>
        Path.Combine(directory, table + ".dat");

    private static long FileSize(string path) => new FileInfo(path).Length;

    private static void Seed(IDatabase db, int count = 10, string valuePrefix = "value-")
    {
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
        SeedRows(db, 10, count, valuePrefix);
    }

    private static void SeedRows(IDatabase db, int from, int count, string valuePrefix = "value-")
    {
        for (var i = from; i < from + count; i++)
        {
            db.ExecuteSQL($"INSERT INTO t (id, v) VALUES ({i}, '{valuePrefix}{i}')");
        }
    }

    private static long RowCount(IDatabase db) => Convert.ToInt64(db.ExecuteQuery("SELECT COUNT(*) FROM t")[0].Values.First());

    [Fact]
    public void EnableSlotReuse_DefaultOff()
    {
        Assert.False(new DatabaseConfig().EnableSlotReuse);
    }

    [Fact]
    public async Task SlotReuse_Off_InsertAfterDeleteAppends()
    {
        var dir = NewDirectory("off");
        await using var db = Open(dir, Config(slotReuse: false));
        Seed(db);
        var file = TableFile(dir);
        var before = FileSize(file);

        db.ExecuteSQL("DELETE FROM t WHERE id = 15");
        var afterDelete = FileSize(file);
        db.ExecuteSQL("INSERT INTO t (id, v) VALUES (20, 'value-20')");
        var afterInsert = FileSize(file);

        Assert.Equal(before, afterDelete);
        Assert.True(afterInsert > afterDelete, $"without slot reuse the insert must append: {afterDelete} -> {afterInsert}");
        Assert.Empty(db.ExecuteQuery("SELECT id FROM t WHERE id = 15"));
        Assert.Single(db.ExecuteQuery("SELECT id FROM t WHERE id = 20"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlotReuse_On_ReusesExactSlot_AndSurvivesReopen(bool encrypted)
    {
        var dir = NewDirectory(encrypted ? "on_atrest" : "on_plain");
        var config = Config(slotReuse: true, noEncrypt: !encrypted);
        var file = TableFile(dir);

        await using (var db = Open(dir, config))
        {
            Seed(db);
            var beforeDelete = FileSize(file);
            db.ExecuteSQL("DELETE FROM t WHERE id = 15");
            var afterDelete = FileSize(file);
            Assert.Equal(beforeDelete, afterDelete);

            db.ExecuteSQL("INSERT INTO t (id, v) VALUES (20, 'value-20')");
            var afterInsert = FileSize(file);
            Assert.Equal(afterDelete, afterInsert);
            Assert.Equal(10, RowCount(db));
            Assert.Empty(db.ExecuteQuery("SELECT id FROM t WHERE id = 15"));
            Assert.Single(db.ExecuteQuery("SELECT id FROM t WHERE id = 20"));
            db.Flush();
        }

        await using var reopened = Open(dir, config);
        Assert.Equal(10, RowCount(reopened));
        Assert.Empty(reopened.ExecuteQuery("SELECT id FROM t WHERE id = 15"));
        var row = Assert.Single(reopened.ExecuteQuery("SELECT id, v FROM t WHERE id = 20"));
        Assert.Equal("value-20", Convert.ToString(row["v"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlotReuse_Reopen_RebuildsFreeListFromTombstones(bool encrypted)
    {
        var dir = NewDirectory(encrypted ? "rebuild_atrest" : "rebuild_plain");
        var config = Config(slotReuse: true, noEncrypt: !encrypted);
        var file = TableFile(dir);

        await using (var db = Open(dir, config))
        {
            Seed(db);
            db.ExecuteSQL("DELETE FROM t WHERE id = 15");
            db.Flush();
        }

        var beforeReopenInsert = FileSize(file);
        await using var reopened = Open(dir, config);
        reopened.ExecuteSQL("INSERT INTO t (id, v) VALUES (20, 'value-20')");
        var afterInsert = FileSize(file);

        Assert.Equal(beforeReopenInsert, afterInsert);
        Assert.Equal(10, RowCount(reopened));
        Assert.Single(reopened.ExecuteQuery("SELECT id FROM t WHERE id = 20"));
    }

    [Fact]
    public async Task SlotReuse_DifferentPayloadLength_AppendsAndKeepsOriginalSlotFree()
    {
        var dir = NewDirectory("sizes");
        var config = new DatabaseConfig
        {
            NoEncryptMode = true,
            EnableAtRestRecordEncryption = true,
            EnableSlotReuse = true,
            AutoFixedWidthRecords = false,
        };
        await using var db = Open(dir, config);
        Seed(db);
        var file = TableFile(dir);

        db.ExecuteSQL("DELETE FROM t WHERE id = 15");
        var afterDelete = FileSize(file);

        db.ExecuteSQL("INSERT INTO t (id, v) VALUES (20, 'a much longer value that cannot fit the old slot')");
        var afterLongInsert = FileSize(file);
        Assert.True(afterLongInsert > afterDelete, "a different payload length must fall back to append");

        db.ExecuteSQL("INSERT INTO t (id, v) VALUES (21, 'value-21')");
        var afterMatchingInsert = FileSize(file);
        Assert.Equal(afterLongInsert, afterMatchingInsert);
        Assert.Equal(11, RowCount(db));
    }

    [Fact]
    public async Task SlotReuse_TransactionalInsertAndRollback_DoNotConsumeTombstone()
    {
        var dir = NewDirectory("transaction");
        await using var db = Open(dir, Config(slotReuse: true));
        Seed(db);
        var file = TableFile(dir);
        db.ExecuteSQL("DELETE FROM t WHERE id = 15");
        var afterDelete = FileSize(file);

        db.BeginBatchUpdate();
        db.ExecuteSQL("INSERT INTO t (id, v) VALUES (20, 'value-20')");
        db.CancelBatchUpdate();
        Assert.Equal(afterDelete, FileSize(file));
        Assert.Equal(9, RowCount(db));

        db.BeginBatchUpdate();
        db.ExecuteSQL("INSERT INTO t (id, v) VALUES (21, 'value-21')");
        db.EndBatchUpdate();
        var afterTransactionalInsert = FileSize(file);
        Assert.True(afterTransactionalInsert > afterDelete, "a transactional insert keeps appending");

        db.ExecuteSQL("INSERT INTO t (id, v) VALUES (22, 'value-22')");
        Assert.Equal(afterTransactionalInsert, FileSize(file));
        Assert.Equal(11, RowCount(db));
    }

    [Fact]
    public async Task SlotReuse_BufferedAppends_KeepAppending()
    {
        var dir = NewDirectory("buffered");
        await using var db = Open(dir, Config(slotReuse: true, buffered: true));
        Seed(db);
        var file = TableFile(dir);
        db.ExecuteSQL("DELETE FROM t WHERE id = 15");
        db.Flush();
        var afterDelete = FileSize(file);

        db.ExecuteSQL("INSERT INTO t (id, v) VALUES (20, 'value-20')");
        db.Flush();
        var afterInsert = FileSize(file);

        Assert.True(afterInsert > afterDelete, "buffered appends must not use random-access slot reuse");
        Assert.Equal(10, RowCount(db));
    }

    [Fact]
    public async Task SlotReuse_IndexedLookups_NeverAnswerForDeletedKeys()
    {
        var dir = NewDirectory("indexes");
        var config = Config(slotReuse: true);
        await using (var db = Open(dir, config))
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
            db.ExecuteSQL("CREATE INDEX ix_name ON t(name)");
            for (var i = 0; i < 10; i++)
            {
                db.ExecuteSQL($"INSERT INTO t (id, name) VALUES ({i}, 'name-{i}')");
            }

            Assert.True(db.TryGetTable("t", out var tableObj));
            var table = Assert.IsType<Table>(tableObj);
            Assert.False(table.DeferredDeleteIndexesEnabled);

            db.ExecuteSQL("DELETE FROM t WHERE id = 5 AND name = 'name-5'");
            db.ExecuteSQL("INSERT INTO t (id, name) VALUES (20, 'name-20')");

            Assert.Empty(db.ExecuteQuery("SELECT id FROM t WHERE id = 5"));
            Assert.Empty(db.ExecuteQuery("SELECT id FROM t WHERE name = 'name-5'"));
            Assert.Single(db.ExecuteQuery("SELECT id FROM t WHERE id = 20"));
            Assert.Single(db.ExecuteQuery("SELECT id FROM t WHERE name = 'name-20'"));
            db.Flush();
        }

        await using var reopened = Open(dir, config);
        Assert.Equal(10, RowCount(reopened));
        Assert.Empty(reopened.ExecuteQuery("SELECT id FROM t WHERE id = 5"));
        Assert.Empty(reopened.ExecuteQuery("SELECT id FROM t WHERE name = 'name-5'"));
        Assert.Single(reopened.ExecuteQuery("SELECT id FROM t WHERE id = 20"));
    }

    [Fact]
    public async Task SlotReuse_MultipleChurnCycles_ReuseRepeatedlyAndStayCorrect()
    {
        var dir = NewDirectory("churn");
        var config = Config(slotReuse: true);
        await using var db = Open(dir, config);
        Seed(db);
        var file = TableFile(dir);
        var initialSize = FileSize(file);

        for (var i = 0; i < 40; i++)
        {
            db.ExecuteSQL($"DELETE FROM t WHERE id = {15 + (i % 2)}");
            db.ExecuteSQL($"INSERT INTO t (id, v) VALUES ({20 + i}, 'value-{20 + i}')");
            if (i % 7 == 0)
            {
                db.ExecuteSQL($"DELETE FROM t WHERE id = {20 + i}");
            }
        }

        Assert.True(FileSize(file) < initialSize + 8192, "churn should reuse slots instead of growing the file per insert");
        var rows = db.ExecuteQuery("SELECT id FROM t");
        Assert.Equal(rows.Count, rows.Select(r => Convert.ToInt64(r["id"])).Distinct().Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlotReuse_BulkDeleteCommit_RegistersSlotsAndReusesThem(bool encrypted)
    {
        var dir = NewDirectory(encrypted ? "bulk_delete_atrest" : "bulk_delete_plain");
        var config = Config(slotReuse: true, noEncrypt: !encrypted);
        var file = TableFile(dir);
        await using var db = Open(dir, config);
        Seed(db);
        db.Flush();
        var initialSize = FileSize(file);

        db.ExecuteBatchSQL([
            "DELETE FROM t WHERE id = 15",
            "DELETE FROM t WHERE id = 16",
        ]);
        db.Flush();
        var afterDeletes = FileSize(file);
        Assert.Equal(initialSize, afterDeletes);

        db.ExecuteSQL("INSERT INTO t (id, v) VALUES (20, 'value-20')");
        db.ExecuteSQL("INSERT INTO t (id, v) VALUES (21, 'value-21')");
        var afterInserts = FileSize(file);

        Assert.Equal(afterDeletes, afterInserts);
        Assert.Equal(10, RowCount(db));
        Assert.Empty(db.ExecuteQuery("SELECT id FROM t WHERE id = 15"));
        Assert.Empty(db.ExecuteQuery("SELECT id FROM t WHERE id = 16"));
        Assert.Single(db.ExecuteQuery("SELECT id FROM t WHERE id = 20"));
        Assert.Single(db.ExecuteQuery("SELECT id FROM t WHERE id = 21"));
    }

    [Fact]
    public async Task SlotReuse_RolledBackTransactionalDelete_DoesNotFreeSlot()
    {
        var dir = NewDirectory("delete_rollback");
        var file = TableFile(dir);
        await using var db = Open(dir, Config(slotReuse: true));
        Seed(db);
        var initialSize = FileSize(file);

        db.BeginBatchUpdate();
        db.ExecuteSQL("DELETE FROM t WHERE id = 15");
        db.CancelBatchUpdate();

        db.ExecuteSQL("INSERT INTO t (id, v) VALUES (20, 'value-20')");
        var afterAppendInsert = FileSize(file);
        Assert.True(afterAppendInsert > initialSize, "a rolled-back tombstone must not make the slot reusable");
        Assert.Single(db.ExecuteQuery("SELECT id FROM t WHERE id = 15"));

        db.ExecuteSQL("DELETE FROM t WHERE id = 16");
        var afterDelete = FileSize(file);
        db.ExecuteSQL("INSERT INTO t (id, v) VALUES (21, 'value-21')");
        Assert.Equal(afterDelete, FileSize(file));
        Assert.Empty(db.ExecuteQuery("SELECT id FROM t WHERE id = 16"));
        Assert.Single(db.ExecuteQuery("SELECT id FROM t WHERE id = 21"));
    }

    [Fact]
    public async Task SlotReuse_CommittedTransactionalDelete_FreesSlotAfterCommit()
    {
        var dir = NewDirectory("delete_commit");
        var file = TableFile(dir);
        await using var db = Open(dir, Config(slotReuse: true));
        Seed(db);
        var initialSize = FileSize(file);

        db.BeginBatchUpdate();
        db.ExecuteSQL("DELETE FROM t WHERE id = 15");
        db.EndBatchUpdate();

        db.ExecuteSQL("INSERT INTO t (id, v) VALUES (20, 'value-20')");
        Assert.Equal(initialSize, FileSize(file));
        Assert.Empty(db.ExecuteQuery("SELECT id FROM t WHERE id = 15"));
        Assert.Single(db.ExecuteQuery("SELECT id FROM t WHERE id = 20"));
    }

    [Fact]
    public async Task SlotReuse_DoesNotTouchOverflowArena()
    {
        var dir = NewDirectory("overflow");
        var config = Config(slotReuse: true);
        await using var db = Open(dir, config);
        var longValue = new string('x', 200);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
        db.ExecuteSQL($"INSERT INTO t (id, v) VALUES (1, '{longValue}')");
        db.ExecuteSQL("DELETE FROM t WHERE id = 1");
        db.ExecuteSQL($"INSERT INTO t (id, v) VALUES (2, '{longValue}')");

        var row = Assert.Single(db.ExecuteQuery("SELECT id, v FROM t WHERE id = 2"));
        Assert.Equal(longValue, Convert.ToString(row["v"]));
        Assert.Empty(db.ExecuteQuery("SELECT id FROM t WHERE id = 1"));
    }
}

