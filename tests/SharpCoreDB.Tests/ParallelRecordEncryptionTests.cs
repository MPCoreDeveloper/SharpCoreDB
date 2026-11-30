// <copyright file="ParallelRecordEncryptionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage.Hybrid;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Xunit;

/// <summary>
/// Pins plan 006 US1: an encrypted fixed-width table's contiguous UPDATE/DELETE span decrypts its records in
/// parallel (≥ 64 records), producing byte-identical plaintext to the sequential loop. The branch is
/// observable through <see cref="Table.BulkContiguousParallelDecryptBatches"/>; a small batch keeps the
/// sequential loop. Proven red by disabling the parallel guard (the counter then stays 0 and the first test
/// fails), which is exactly what the counter exists to make visible.
/// </summary>
public sealed class ParallelRecordEncryptionTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;

    public ParallelRecordEncryptionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_ParallelEnc_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    private IDatabase CreateEncryptedDb() => _factory.Create(_dirPath, "pw", isReadOnly: false,
        config: new DatabaseConfig { NoEncryptMode = false, EnableAtRestRecordEncryption = true });

    private static Table TableOf(IDatabase db, string tableName)
    {
        Assert.True(db.TryGetTable(tableName, out var t));
        return Assert.IsType<Table>(t);
    }

    private static void InsertDocs(IDatabase db, int fromId, int toId)
    {
        var stmts = new List<string>(toId - fromId + 1);
        for (int i = fromId; i <= toId; i++)
        {
            stmts.Add(string.Format(CultureInfo.InvariantCulture,
                "INSERT INTO docs VALUES ({0}, 'user{0}', {1}, {2})", i, i * 0.5, 20 + (i % 60)));
        }

        db.ExecuteBatchSQL(stmts);
    }

    private static List<string> BuildUpdates(int fromId, int toId, string setExpr)
    {
        var stmts = new List<string>(Math.Abs(toId - fromId) + 1);
        for (int i = fromId; i <= toId; i++)
        {
            stmts.Add(string.Format(CultureInfo.InvariantCulture,
                "UPDATE docs SET {0} WHERE id = {1}", setExpr, i));
        }

        return stmts;
    }

    [Fact]
    public void EncryptedContiguousUpdate_DecryptsSpanInParallel_AndPersists()
    {
        IDatabase? db = null;
        try
        {
            db = CreateEncryptedDb();
            db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, score REAL, age INTEGER)");
            InsertDocs(db, 1, 2000);
            db.Flush();

            var table = TableOf(db, "docs");
            Assert.True(table.IsFixedWidthRecords);
            Assert.Equal(0L, table.BulkContiguousParallelDecryptBatches);

            db.ExecuteBatchSQL(BuildUpdates(1, 1000, "score = 99.0"));
            db.Flush();

            // The 1000-record span is above the 64-record threshold: the parallel decrypt and the parallel
            // seal each ran exactly once (the two halves of the at-rest tax).
            Assert.Equal(1L, table.BulkContiguousParallelDecryptBatches);
            Assert.Equal(1L, table.BulkContiguousParallelEncryptBatches);

            // Byte-identical: every row of the batch and every untouched row, after reopen.
            (db as IDisposable)?.Dispose();
            db = CreateEncryptedDb();
            var all = db.ExecuteQuery("SELECT id, score FROM docs");
            Assert.Equal(2000, all.Count);
            foreach (var row in all)
            {
                int id = Convert.ToInt32(row["id"]);
                Assert.Equal(id <= 1000 ? 99.0 : id * 0.5, Convert.ToDouble(row["score"]));
            }
        }
        finally { (db as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void EncryptedSmallBatch_KeepsTheSequentialLoop()
    {
        IDatabase? db = null;
        try
        {
            db = CreateEncryptedDb();
            db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, score REAL, age INTEGER)");
            InsertDocs(db, 1, 200);
            db.Flush();

            var table = TableOf(db, "docs");

            // 10 records — below the threshold, so the sequential loop and no Parallel.For overhead.
            db.ExecuteBatchSQL(BuildUpdates(1, 10, "score = 42.0"));
            db.Flush();

            Assert.Equal(0L, table.BulkContiguousParallelDecryptBatches);
            Assert.Equal(0L, table.BulkContiguousParallelEncryptBatches);
            var row = db.ExecuteQuery("SELECT score FROM docs WHERE id = @id",
                new Dictionary<string, object?> { ["@id"] = 5 });
            Assert.Single(row);
            Assert.Equal(42.0, Convert.ToDouble(row[0]["score"]));
        }
        finally { (db as IDisposable)?.Dispose(); }
    }
}
