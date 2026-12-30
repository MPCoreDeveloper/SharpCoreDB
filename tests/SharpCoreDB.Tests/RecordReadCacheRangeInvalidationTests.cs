// <copyright file="RecordReadCacheRangeInvalidationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Xunit;

/// <summary>
/// Spec 019 T025 (#1138, R13): range invalidation and per-file LRU correctness on the append-only record read
/// cache. A mixed 70% read / 20% update / 10% delete workload stays byte-correct through update, delete,
/// re-insert, compaction and reopen, and the bounded cache evicts per-file least-recently-used pages without ever
/// serving a stale page.
/// </summary>
public sealed class RecordReadCacheRangeInvalidationTests : IDisposable
{
    private readonly string _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_RecordReadCacheR13_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    private Database CreateDb(int pageCacheCapacity = 1000) =>
        (Database)CreateFactory().Create(_dirPath, "pw", isReadOnly: false, config: new DatabaseConfig
        {
            StorageEngineType = StorageEngineType.AppendOnly,
            EnableHashIndexes = true,
            NoEncryptMode = false,
            EnablePageCache = true,
            PageCacheCapacity = pageCacheCapacity,
        });

    private static DatabaseFactory CreateFactory()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        return services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    private static void Seed(Database db, int count)
    {
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT, age INTEGER, score REAL, data TEXT)");
        var rows = new List<Dictionary<string, object>>(count);
        for (int i = 0; i < count; i++)
        {
            rows.Add(new Dictionary<string, object>
            {
                ["id"] = i + 1,
                ["name"] = $"User{i:D4}",
                ["email"] = $"u{i:D4}@test.com",
                ["age"] = 20 + i % 60,
                ["score"] = i * 0.1,
                ["data"] = $"payload-{i:D4}",
            });
        }
        db.InsertBatch("docs", rows);
        db.Flush();
    }

    private static Dictionary<string, object> ReadById(IDatabase db, long id) =>
        Assert.Single(db.ExecuteQuery("SELECT * FROM docs WHERE id = @id", new Dictionary<string, object?> { ["@id"] = id }));

    [Fact]
    public void MixedWorkload_70Read20Update10Delete_IsCorrectAtEveryStepAndAfterReopen()
    {
        const int rowCount = 200;
        var db = CreateDb();
        Seed(db, rowCount);

        // 70% point reads, 20% same-length updates, 10% deletes (then re-insert the key to keep the dataset stable).
        // A deterministic pattern exercises every row and every page multiple times.
        var expectedNames = new Dictionary<long, string>();
        for (int i = 0; i < rowCount; i++) expectedNames[i + 1] = $"User{i:D4}";

        for (int cycle = 0; cycle < 25; cycle++)
        {
            for (int k = 0; k < 10; k++)
            {
                long id = 1 + ((cycle * 37 + k * 17) % rowCount);
                var row = ReadById(db, id);
                Assert.Equal(expectedNames[id], row["name"]);
            }

            // 2 updates (20%): keep the same 8-char width so the in-place overwrite path runs.
            for (int u = 0; u < 2; u++)
            {
                long id = 1 + ((cycle * 41 + u * 53) % rowCount);
                string updated = $"U{cycle % 100:D2}{u}{id % 10000:D4}";
                db.ExecuteSQL($"UPDATE docs SET name = '{updated}' WHERE id = {id}");
                expectedNames[id] = updated;
                Assert.Equal(updated, ReadById(db, id)["name"]);
            }

            // 1 delete (10%): tombstone it, verify absence, then re-insert a same-width row for future cycles.
            long deletedId = 1 + ((cycle * 43) % rowCount);
            db.ExecuteSQL($"DELETE FROM docs WHERE id = {deletedId}");
            db.Flush();
            Assert.Empty(db.ExecuteQuery("SELECT * FROM docs WHERE id = @id", new Dictionary<string, object?> { ["@id"] = deletedId }));
            db.ExecuteSQL($"INSERT INTO docs (id, name, email, age, score, data) VALUES ({deletedId}, 'User{deletedId - 1:D4}', 'u{deletedId - 1:D4}@test.com', {20 + (deletedId - 1) % 60}, 1.0, 'payload-{deletedId - 1:D4}')");
            db.Flush();
            expectedNames[deletedId] = $"User{deletedId - 1:D4}";
            Assert.Equal(expectedNames[deletedId], ReadById(db, deletedId)["name"]);
        }

        db.ExecuteSQL("UPDATE docs SET age = 99 WHERE id = 1");
        db.Flush();
        Assert.Equal(99, Convert.ToInt32(ReadById(db, 1)["age"], CultureInfo.InvariantCulture));

        db.Dispose();
        using var reopened = (Database)CreateFactory().Create(_dirPath, "pw");
        Assert.Equal(99, Convert.ToInt32(ReadById(reopened, 1)["age"], CultureInfo.InvariantCulture));
        foreach (var (id, name) in expectedNames)
        {
            if (id == 1) continue;
            Assert.Equal(name, ReadById(reopened, id)["name"]);
        }
    }

    [Fact]
    public void MixedWorkload_UnderTightPerFileCacheCapacity_NeverServesStaleRows()
    {
        // Capacity 8 pages: the table spans more pages, so the per-file LRU evicts pages continuously while
        // updates, deletes and appends mutate the same file.
        var db = CreateDb(pageCacheCapacity: 8);
        Seed(db, 400);
        var expectedNames = new Dictionary<long, string>();
        for (int i = 0; i < 400; i++) expectedNames[i + 1] = $"User{i:D4}";

        for (int pass = 0; pass < 3; pass++)
        {
            for (int i = 0; i < 400; i++)
            {
                long id = i + 1;
                Assert.Equal(expectedNames[id], ReadById(db, id)["name"]);
            }

            for (int u = 0; u < 20; u++)
            {
                long id = 1 + ((pass * 73 + u * 19) % 400);
                string updated = $"P{pass}{u % 100:D2}{id % 10000:D4}";
                Assert.Equal(8, updated.Length);
                db.ExecuteSQL($"UPDATE docs SET name = '{updated}' WHERE id = {id}");
                expectedNames[id] = updated;
                Assert.Equal(updated, ReadById(db, id)["name"]);
                Assert.Equal(updated, ReadById(db, id)["name"]); // warm hit after invalidation
            }

            long del = 1 + ((pass * 31 + 5) % 400);
            db.ExecuteSQL($"DELETE FROM docs WHERE id = {del}");
            db.Flush();
            Assert.Empty(db.ExecuteQuery("SELECT * FROM docs WHERE id = @id", new Dictionary<string, object?> { ["@id"] = del }));
            db.ExecuteSQL($"INSERT INTO docs (id, name, email, age, score, data) VALUES ({del}, 'User{del - 1:D4}', 'u{del - 1:D4}@test.com', {20 + (del - 1) % 60}, 1.0, 'payload-{del - 1:D4}')");
            db.Flush();
            expectedNames[del] = $"User{del - 1:D4}";
        }

        // Compaction must not leave a stale cached page either.
        db.ExecuteBatchSQL(["DELETE FROM docs WHERE id = 2", "DELETE FROM docs WHERE id = 3"]);
        db.Flush();
        Assert.True(db.TryGetTable("docs", out var itable));
        _ = ((Table)itable).CompactStorage();
        Assert.Empty(db.ExecuteQuery("SELECT * FROM docs WHERE id = @id", new Dictionary<string, object?> { ["@id"] = 2 }));
        Assert.Equal(expectedNames[4], ReadById(db, 4)["name"]);
    }

    [Fact]
    public void AppendAndOverwrite_AfterWarmRead_KeepDistantPagesCorrect()
    {
        var db = CreateDb(pageCacheCapacity: 64);
        Seed(db, 120);

        // Warm the whole table.
        for (int i = 0; i < 120; i++) Assert.Equal($"User{i:D4}", ReadById(db, i + 1)["name"]);

        // Overwrite page-local row and append at tail; earlier rows and new row must be correct.
        db.ExecuteSQL("UPDATE docs SET name = 'TailPatc' WHERE id = 5");
        db.ExecuteSQL("INSERT INTO docs (id, name, email, age, score, data) VALUES (500, 'Appended', 'a@test.com', 1, 1.0, 'payload-9999')");
        db.Flush();

        Assert.Equal("TailPatc", ReadById(db, 5)["name"]);
        Assert.Equal("User0003", ReadById(db, 4)["name"]);
        Assert.Equal("Appended", ReadById(db, 500)["name"]);
        for (int i = 0; i < 120; i++)
        {
            if (i == 4) continue;
            Assert.Equal($"User{i:D4}", ReadById(db, i + 1)["name"]);
        }
    }

    [Fact]
    public void BatchOverwriteAndTombstone_InvalidateWarmReadCacheOncePerBatch()
    {
        Directory.CreateDirectory(_dirPath);
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var crypto = services.BuildServiceProvider().GetRequiredService<ICryptoService>();
        var config = new DatabaseConfig
        {
            StorageEngineType = StorageEngineType.AppendOnly,
            NoEncryptMode = true,
            EnablePageCache = true,
            PageCacheCapacity = 1000,
        };
        var key = SharpCoreDB.Services.AesGcmEncryption.DeriveKeyFromPassword(
            "pw", [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16], 1000);
        var storage = new SharpCoreDB.Services.Storage(crypto, key, config, pageCache: null, enableRecordReadCache: true);
        var file = Path.Combine(_dirPath, "cache-batch.dat");
        const int recordCount = 200;
        const int payloadLength = 64;
        var offsets = new long[recordCount];
        for (int i = 0; i < recordCount; i++)
        {
            offsets[i] = storage.AppendBytes(file, new byte[payloadLength]);
        }

        for (int i = 0; i < recordCount; i++)
        {
            _ = storage.ReadBytesFrom(file, offsets[i]);
        }

        var records = new byte[recordCount][];
        for (int i = 0; i < recordCount; i++)
        {
            records[i] = new byte[payloadLength];
        }

        long beforeOverwrite = storage.RecordReadCacheGenerationForTests(file);
        storage.BeginTransaction();
        try
        {
            Assert.True(storage.TryBufferInPlaceOverwrites(file, offsets, records));
            Assert.Equal(beforeOverwrite + 1, storage.RecordReadCacheGenerationForTests(file));
        }
        finally
        {
            storage.Rollback();
        }

        long beforeTombstone = storage.RecordReadCacheGenerationForTests(file);
        storage.BeginTransaction();
        try
        {
            storage.BufferTombstonesForCommit(file, offsets, payloadLength);
            Assert.Equal(beforeTombstone + 1, storage.RecordReadCacheGenerationForTests(file));
        }
        finally
        {
            storage.Rollback();
        }
    }
}
