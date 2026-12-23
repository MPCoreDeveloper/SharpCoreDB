// <copyright file="RecordReadCacheTests.cs" company="MPCoreDeveloper">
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
using System.IO;
using Xunit;

/// <summary>
/// Canaries for the append-only record read cache (session 134, Storage.RecordReadCache.cs): a point read
/// that hits a cached page must return exactly what the direct pread path returns, and every mutation the
/// engine can make to the file — in-place overwrite, tombstone, delete + re-insert of the same key,
/// buffered transaction commit and rollback, compaction, whole-file replacement — must be visible on the
/// very next read (the cache's generation bump), never a page loaded before the write. The bounded cache
/// under capacity pressure, the cache-off configuration, and a read-only handle that lives beside a writer
/// in the same process (cache disabled there by design) round out the contract.
/// </summary>
public sealed class RecordReadCacheTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;

    public RecordReadCacheTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_RecordReadCache_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    private Database CreateDb(bool noEncrypt = false, int pageCacheCapacity = 1000, bool enablePageCache = true) =>
        (Database)_factory.Create(_dirPath, "pw", isReadOnly: false, config: new DatabaseConfig
        {
            StorageEngineType = StorageEngineType.AppendOnly,
            EnableHashIndexes = true,
            NoEncryptMode = noEncrypt,
            EnableAtRestRecordEncryption = !noEncrypt,
            EnablePageCache = enablePageCache,
            PageCacheCapacity = pageCacheCapacity,
        });

    private static List<Dictionary<string, object>> ReadById(IDatabase db, long id) =>
        db.ExecuteQuery("SELECT * FROM docs WHERE id = @id", new Dictionary<string, object?> { ["@id"] = id });

    /// <summary>Creates the docs table and inserts <paramref name="count"/> rows with fixed-width values (same length per column).</summary>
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

    private static void AssertSeededRow(Dictionary<string, object> row, int i)
    {
        Assert.Equal($"User{i:D4}", row["name"]);
        Assert.Equal($"u{i:D4}@test.com", row["email"]);
        Assert.Equal(20 + i % 60, Convert.ToInt32(row["age"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(i * 0.1, Convert.ToDouble(row["score"], System.Globalization.CultureInfo.InvariantCulture), precision: 6);
        Assert.Equal($"payload-{i:D4}", row["data"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PointRead_RepeatedReads_ReturnSameRow(bool noEncrypt)
    {
        var db = CreateDb(noEncrypt);
        Seed(db, 60);

        // Three passes: the first populates the cache pages, the next two are cache hits.
        for (int pass = 0; pass < 3; pass++)
        {
            for (int i = 0; i < 60; i++)
            {
                var row = Assert.Single(ReadById(db, i + 1));
                AssertSeededRow(row, i);
            }
        }
    }

    [Fact]
    public void InPlaceUpdate_SameLength_IsVisibleAfterWarmRead()
    {
        var db = CreateDb();
        Seed(db, 40);
        Assert.Equal("User0007", Assert.Single(ReadById(db, 8))["name"]);
        Assert.Equal("User0007", Assert.Single(ReadById(db, 8))["name"]); // cache hit

        db.ExecuteSQL("UPDATE docs SET name = 'UserXXXX' WHERE id = 8");

        Assert.Equal("UserXXXX", Assert.Single(ReadById(db, 8))["name"]);
        Assert.Equal("UserXXXX", Assert.Single(ReadById(db, 8))["name"]);
        AssertSeededRow(Assert.Single(ReadById(db, 9)), 8); // neighbour still intact
        AssertSeededRow(Assert.Single(ReadById(db, 7)), 6);
    }

    [Fact]
    public void Delete_ThenReinsert_IsVisibleAfterWarmRead()
    {
        var db = CreateDb();
        Seed(db, 30);
        Assert.Equal("User0004", Assert.Single(ReadById(db, 5))["name"]);
        Assert.Equal("User0004", Assert.Single(ReadById(db, 5))["name"]); // cache hit

        db.ExecuteSQL("DELETE FROM docs WHERE id = 5");
        db.Flush();
        Assert.Empty(ReadById(db, 5));

        db.InsertBatch("docs", [new Dictionary<string, object>
        {
            ["id"] = 5,
            ["name"] = "ReUser",
            ["email"] = "re@test.com",
            ["age"] = 99,
            ["score"] = 7.5,
            ["data"] = "payload-reinserted",
        }]);
        db.Flush();

        var row = Assert.Single(ReadById(db, 5));
        Assert.Equal("ReUser", row["name"]);
        Assert.Equal(99, Convert.ToInt32(row["age"], System.Globalization.CultureInfo.InvariantCulture));
        AssertSeededRow(Assert.Single(ReadById(db, 6)), 5);
    }

    [Fact]
    public void BufferedTransactionUpdate_IsVisibleInside_AfterCommit_AndRollbackRestores()
    {
        var db = (Database)CreateDb();
        Seed(db, 40);
        Assert.Equal("User0020", Assert.Single(ReadById(db, 21))["name"]);
        Assert.Equal("User0020", Assert.Single(ReadById(db, 21))["name"]); // cache hit

        db.BeginStorageTransactionOnly();
        try
        {
            db.ExecuteBatchSQL(["UPDATE docs SET name = 'TxnXXXXX' WHERE id = 21"]);
            Assert.Equal("TxnXXXXX", Assert.Single(ReadById(db, 21))["name"]);
        }
        finally
        {
            db.CommitStorageTransaction();
        }

        Assert.Equal("TxnXXXXX", Assert.Single(ReadById(db, 21))["name"]);

        db.BeginStorageTransactionOnly();
        try
        {
            db.ExecuteBatchSQL(["UPDATE docs SET name = 'RollXXXX' WHERE id = 21"]);
            Assert.Equal("RollXXXX", Assert.Single(ReadById(db, 21))["name"]);
        }
        finally
        {
            db.RollbackStorageTransaction();
        }

        // The rolled-back value must never be served (not from the buffer, not from a cached page).
        Assert.Equal("TxnXXXXX", Assert.Single(ReadById(db, 21))["name"]);
    }

    [Fact]
    public void Compaction_AfterWarmReads_KeepsRowsReadable()
    {
        var db = (Database)CreateDb();
        Seed(db, 200);
        for (int i = 0; i < 200; i++)
        {
            AssertSeededRow(Assert.Single(ReadById(db, i + 1)), i); // warm the cache pages
        }

        db.ExecuteBatchSQL([.. System.Linq.Enumerable.Range(1, 50).Select(i => $"DELETE FROM docs WHERE id = {i}")]);
        db.Flush();
        Assert.True(db.TryGetTable("docs", out var itable));
        _ = ((Table)itable).CompactStorage();

        for (int i = 0; i < 50; i++)
        {
            Assert.Empty(ReadById(db, i + 1));
        }

        for (int i = 50; i < 200; i++)
        {
            AssertSeededRow(Assert.Single(ReadById(db, i + 1)), i);
        }
    }

    [Fact]
    public void BoundedCache_UnderCapacityPressure_StillReadsCorrectly()
    {
        // Capacity 16 pages: the table's records span more pages than that, so the cache clears itself
        // during the sweep and every row must still come back right.
        var db = CreateDb(pageCacheCapacity: 16);
        Seed(db, 600);

        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < 600; i++)
            {
                AssertSeededRow(Assert.Single(ReadById(db, i + 1)), i);
            }
        }

        db.ExecuteSQL("UPDATE docs SET name = 'UserZZZZ' WHERE id = 600");
        Assert.Equal("UserZZZZ", Assert.Single(ReadById(db, 600))["name"]);
        AssertSeededRow(Assert.Single(ReadById(db, 599)), 598);
    }

    [Fact]
    public void PageCacheDisabled_ReadsStillCorrect_AndSeesUpdates()
    {
        var db = CreateDb(enablePageCache: false);
        Seed(db, 40);
        AssertSeededRow(Assert.Single(ReadById(db, 12)), 11);
        db.ExecuteSQL("UPDATE docs SET name = 'NoCacheX' WHERE id = 12");
        Assert.Equal("NoCacheX", Assert.Single(ReadById(db, 12))["name"]);
    }

    [Fact]
    public void ReadOnlyHandleBesideWriter_SeesWriterUpdate_AfterReaderWarmRead()
    {
        var writer = (Database)_factory.Create(_dirPath, "pw");
        IDatabase? reader = null;
        try
        {
            writer.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, age INTEGER)");
            writer.ExecuteSQL("INSERT INTO docs VALUES (1, 'AAAA', 30)");
            writer.ExecuteSQL("INSERT INTO docs VALUES (2, 'BBBB', 40)");
            writer.Flush();

            Assert.Equal("AAAA", Assert.Single(ReadById(writer, 1))["name"]);
            reader = _factory.Create(_dirPath, "pw", isReadOnly: true);
            Assert.Equal("AAAA", Assert.Single(ReadById(reader, 1))["name"]);
            Assert.Equal("AAAA", Assert.Single(ReadById(reader, 1))["name"]); // rewarm: a read-only handle never caches

            writer.ExecuteSQL("UPDATE docs SET name = 'CCCC' WHERE id = 1");
            writer.Flush();

            Assert.Equal("CCCC", Assert.Single(ReadById(reader, 1))["name"]);
            Assert.Equal("CCCC", Assert.Single(ReadById(writer, 1))["name"]);
        }
        finally
        {
            (reader as IDisposable)?.Dispose();
            writer.Dispose();
        }
    }

    [Fact]
    public void Append_AfterWarmRead_LeavesEarlierPagesReadable()
    {
        // Regression guard for page-range invalidation (perf #879): an append only extends the tail, so the
        // pages holding earlier rows must stay valid — and, correctness-wise, every earlier row must read back
        // exactly as before while the appended row is visible immediately.
        var db = CreateDb();
        Seed(db, 40);

        // Warm the early pages (rows 1..20 sit on the first few pages).
        for (int i = 0; i < 20; i++)
        {
            AssertSeededRow(Assert.Single(ReadById(db, i + 1)), i);
        }

        // Append a new row at the tail of the file.
        db.ExecuteSQL("INSERT INTO docs (id, name, email, age, score, data) VALUES (1000, 'TailRow', 'tail@test.com', 1, 1.0, 'tail-payload')");
        db.Flush();

        // Earlier rows still read back correctly (their pages were not evicted by the append).
        for (int i = 0; i < 20; i++)
        {
            AssertSeededRow(Assert.Single(ReadById(db, i + 1)), i);
        }

        // The appended row is visible immediately.
        var tail = Assert.Single(ReadById(db, 1000));
        Assert.Equal("TailRow", tail["name"]);
        Assert.Equal("tail-payload", tail["data"]);
    }

    [Fact]
    public void InPlaceOverwrite_LeavesDistantPageReadable()
    {
        // Range invalidation for a single in-place overwrite must touch only the overwritten record's page.
        var db = CreateDb();
        Seed(db, 60);

        // Warm two records that live on different pages: the earliest and the last.
        AssertSeededRow(Assert.Single(ReadById(db, 1)), 0);
        AssertSeededRow(Assert.Single(ReadById(db, 60)), 59);

        // Overwrite one record in place (same length so the in-place path is taken).
        db.ExecuteSQL("UPDATE docs SET name = 'PatchOne' WHERE id = 1");
        db.Flush();

        Assert.Equal("PatchOne", Assert.Single(ReadById(db, 1))["name"]);
        AssertSeededRow(Assert.Single(ReadById(db, 60)), 59);
    }
}
