// <copyright file="FixedWidthBulkDeleteEncryptedProofTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// CRUD parity plan phase 3: the encrypted, deferred-index contiguous DELETE tombstones from the PK
/// index position plus the record's 4-byte length prefix instead of decrypting every payload. These tests
/// are the phase's canaries: a layout where the index positions and the physical stride disagree must
/// fall back (never tombstone an unrequested row), a stale deferred-index entry must fall back on the
/// tombstoned prefix, the proof path must not decrypt (no parallel-decrypt batch), and the file bytes
/// after the fast path must equal the generic per-row delete's.
/// </summary>
public sealed class FixedWidthBulkDeleteEncryptedProofTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public FixedWidthBulkDeleteEncryptedProofTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_P3Delete_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private Database Open(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return (Database)_factory.Create(dir, "pw", isReadOnly: false, config: new DatabaseConfig
        {
            NoEncryptMode = false,
            EnableAtRestRecordEncryption = true,
        });
    }

    private static void Seed(Database db, params int[] idsInPhysicalOrder)
    {
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, score REAL, age INTEGER)");
        var rows = new List<Dictionary<string, object>>(idsInPhysicalOrder.Length);
        foreach (var id in idsInPhysicalOrder)
        {
            rows.Add(new Dictionary<string, object>
            {
                ["id"] = id,
                ["name"] = $"User{id}",
                ["score"] = id * 0.5,
                ["age"] = 20 + (id % 60),
            });
        }

        db.InsertBatch("docs", rows);
        db.Flush();
    }

    private static List<(string KeyColumn, object? KeyValue)> Keys(params int[] ids) =>
        ids.Select(id => ("id", (object?)(long)id)).ToList();

    private static List<long> RemainingIds(IDatabase db) =>
        db.ExecuteQuery("SELECT id FROM docs ORDER BY id")
            .Select(r => Convert.ToInt64(r["id"]))
            .ToList();

    [Fact]
    public void EncryptedContiguousDelete_UsesThePrefixProof_WithoutDecryptingPayloads()
    {
        var db = Open("proof");
        try
        {
            Seed(db, Enumerable.Range(1, 100).ToArray());
            db.TryGetTable("docs", out var probe);
            var table = Assert.IsType<Table>(probe);
            Assert.True(table.IsFixedWidthRecords);

            long batchesBefore = table.BulkContiguousDeleteBatches;
            long decryptBatchesBefore = table.BulkContiguousParallelDecryptBatches;

            // 80 ascending keys (> the 64-record parallel threshold, so the old path would have shown
            // a parallel-decrypt batch): the proof path handles it without opening a single AEAD frame.
            int deleted = db.DeleteBatch("docs", Keys(Enumerable.Range(1, 80).ToArray()));
            db.Flush();

            Assert.Equal(80, deleted);
            Assert.Equal(batchesBefore + 1, table.BulkContiguousDeleteBatches);
            Assert.Equal(decryptBatchesBefore, table.BulkContiguousParallelDecryptBatches);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = Open("proof");
        try
        {
            Assert.Equal(Enumerable.Range(81, 20).Select(i => (long)i).ToList(), RemainingIds(reopened));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void OutOfOrderPhysicalLayout_RejectsTheProof_AndDeletesOnlyTheRequestedRows()
    {
        // Physical order 1,5,2,6,3: key 2 sits at P+2s and key 3 at P+4s — NOT the repeated stride the
        // fast path assumes. A prefix-only check would accept the live record at P+3s (key 6) and tombstone
        // it; the proof must reject the non-adjacency and the decrypt-and-verify fallback must catch the
        // slot mismatch, so the generic loop deletes exactly keys 2 and 3.
        var db = Open("outoforder");
        try
        {
            Seed(db, 1, 5, 2, 6, 3);
            db.TryGetTable("docs", out var probe);
            var table = Assert.IsType<Table>(probe);
            long batchesBefore = table.BulkContiguousDeleteBatches;

            int deleted = db.DeleteBatch("docs", Keys(2, 3));
            db.Flush();

            Assert.Equal(2, deleted);
            Assert.Equal(batchesBefore, table.BulkContiguousDeleteBatches);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = Open("outoforder");
        try
        {
            Assert.Equal(new List<long> { 1, 5, 6 }, RemainingIds(reopened));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void StaleDeferredIndexEntry_FallsBackOnTheTombstonedPrefix()
    {
        var db = Open("stale");
        try
        {
            Seed(db, 1, 2, 3, 4, 5);

            // A single-key delete is below the contiguous gate, so it runs the generic deferred delete:
            // the tombstone is written and the PK B-tree keeps the stale entry for key 2.
            Assert.Equal(1, db.DeleteBatch("docs", Keys(2)));
            db.Flush();

            db.TryGetTable("docs", out var probe);
            var table = Assert.IsType<Table>(probe);
            long batchesBefore = table.BulkContiguousDeleteBatches;

            // Keys 1..3 resolve contiguously, but the prefix at key 2's stale position is the tombstone
            // marker, not the ciphertext size — the proof must fall back and the remaining keys must go.
            int deleted = db.DeleteBatch("docs", Keys(1, 2, 3));
            db.Flush();

            Assert.Equal(2, deleted);
            Assert.Equal(batchesBefore, table.BulkContiguousDeleteBatches);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = Open("stale");
        try
        {
            Assert.Equal(new List<long> { 4, 5 }, RemainingIds(reopened));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void BytesAfterReopen_MatchTheGenericDeletePath()
    {
        // One seeded database, copied twice BEFORE any delete: per-instance GCM nonces make two
        // independently written files differ in ciphertext, so the twins must share the seeded bytes.
        var common = Open("bytes-common");
        try
        {
            Seed(common, Enumerable.Range(1, 8).ToArray());
        }
        finally
        {
            (common as IDisposable)?.Dispose();
        }

        CopyDirectory(Path.Combine(_root, "bytes-common"), Path.Combine(_root, "bytes-proof"));
        CopyDirectory(Path.Combine(_root, "bytes-common"), Path.Combine(_root, "bytes-generic"));

        string proofDataFile;
        var proof = Open("bytes-proof");
        try
        {
            // Ascending keys -> the contiguous proof path.
            proof.TryGetTable("docs", out var t);
            var table = Assert.IsType<Table>(t);
            long batchesBefore = table.BulkContiguousDeleteBatches;
            Assert.Equal(3, proof.DeleteBatch("docs", Keys(2, 3, 4)));
            Assert.Equal(batchesBefore + 1, table.BulkContiguousDeleteBatches);
            proof.Flush();
            proofDataFile = table.DataFile;
        }
        finally
        {
            (proof as IDisposable)?.Dispose();
        }

        string genericDataFile;
        var generic = Open("bytes-generic");
        try
        {
            // Descending keys -> the ascending check fails -> the generic per-row delete path.
            generic.TryGetTable("docs", out var t);
            var table = Assert.IsType<Table>(t);
            long batchesBefore = table.BulkContiguousDeleteBatches;
            Assert.Equal(3, generic.DeleteBatch("docs", Keys(4, 3, 2)));
            Assert.Equal(batchesBefore, table.BulkContiguousDeleteBatches);
            generic.Flush();
            genericDataFile = table.DataFile;
        }
        finally
        {
            (generic as IDisposable)?.Dispose();
        }

        // Reopen both once (the state after reopen is what the plan names), then compare the data files
        // byte for byte: the proof path must leave exactly the bytes the generic delete leaves.
        foreach (var name in new[] { "bytes-proof", "bytes-generic" })
        {
            var reopened = Open(name);
            try
            {
                Assert.Equal(new List<long> { 1, 5, 6, 7, 8 }, RemainingIds(reopened));
            }
            finally
            {
                (reopened as IDisposable)?.Dispose();
            }
        }

        Assert.Equal(File.ReadAllBytes(genericDataFile), File.ReadAllBytes(proofDataFile));
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var sub in Directory.GetDirectories(source))
        {
            CopyDirectory(sub, Path.Combine(destination, Path.GetFileName(sub)));
        }
    }
}
