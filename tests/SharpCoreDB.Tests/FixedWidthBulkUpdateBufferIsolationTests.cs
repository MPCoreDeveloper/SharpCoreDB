// <copyright file="FixedWidthBulkUpdateBufferIsolationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Xunit;

/// <summary>
/// CRUD parity plan phase 1, cut 2: the encrypted contiguous bulk UPDATE opens each AEAD frame straight into
/// the per-row buffer that is patched and then re-sealed (one plaintext array per row instead of two, no
/// repack copy). The storage layer buffers the array REFERENCE of every in-place overwrite
/// (<c>BufferOrWriteOverwriteInPlace</c> stores <c>record</c>, and for plaintext <c>EncryptRecord</c> hands
/// the same instance back), so a shared scratch buffer would leave every buffered overwrite holding the
/// last row's bytes. These tests pin both halves of that contract: every buffered overwrite of one
/// contiguous batch is a distinct instance, and the committed rows each keep their own value.
/// </summary>
public sealed class FixedWidthBulkUpdateBufferIsolationTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;

    public FixedWidthBulkUpdateBufferIsolationTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_BufIsolation_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContiguousBulkUpdate_BuffersADistinctRecordInstancePerRow(bool atRestEncrypted)
    {
        var config = new DatabaseConfig
        {
            NoEncryptMode = !atRestEncrypted,
            EnableAtRestRecordEncryption = atRestEncrypted,
        };

        var db = _factory.Create(_dirPath, "pw", isReadOnly: false, config: config);
        try
        {
            db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, score REAL, age INTEGER)");

            var inserts = new List<string>(3);
            for (int i = 1; i <= 3; i++)
            {
                inserts.Add(string.Format(CultureInfo.InvariantCulture,
                    "INSERT INTO docs VALUES ({0}, 'user{0}', 0.5, 20)", i));
            }

            db.ExecuteBatchSQL(inserts);
            db.Flush();

            Assert.True(db.TryGetTable("docs", out var probe));
            var table = Assert.IsType<Table>(probe);
            Assert.True(table.IsFixedWidthRecords);

            var storage = (SharpCoreDB.Services.Storage)typeof(Table)
                .GetField("storage", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(table)!;
            var overwritesField = typeof(SharpCoreDB.Services.Storage).GetField(
                "bufferedOverwrites", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(overwritesField);

            var ops = new List<(string Where, string? KeyColumn, object? KeyValue, string? KeyLiteral, UpdateSet Updates)>
            {
                (string.Empty, "id", 1L, null, new UpdateSet("score", 11.0)),
                (string.Empty, "id", 2L, null, new UpdateSet("score", 22.0)),
                (string.Empty, "id", 3L, null, new UpdateSet("score", 33.0)),
            };

            // Same transaction contract the batch dispatcher uses (Database.Batch.RunInBatchTransaction):
            // the overwrites stay buffered until CommitSync, which is what lets this test look at them.
            long batchesBefore = table.BulkContiguousUpdateBatches;
            storage.BeginTransaction();
            var committed = false;
            try
            {
                int updated = table.UpdateMultiplePrepared(ops);
                Assert.Equal(3, updated);
                Assert.True(
                    table.BulkContiguousUpdateBatches > batchesBefore,
                    "the contiguous fixed-width UPDATE fast path must have handled the batch");

                var buffered = (ConcurrentDictionary<string, Dictionary<long, byte[]>>)overwritesField!.GetValue(storage)!;
                Assert.True(
                    buffered.TryGetValue(table.DataFile, out var overwrites),
                    "the in-place overwrites must be buffered while the transaction is open");
                Assert.Equal(3, overwrites.Count);

                var recordBuffers = overwrites.Values.ToArray();
                for (int a = 0; a < recordBuffers.Length; a++)
                {
                    for (int b = a + 1; b < recordBuffers.Length; b++)
                    {
                        Assert.False(
                            ReferenceEquals(recordBuffers[a], recordBuffers[b]),
                            "two buffered overwrites of one contiguous batch share the same array instance — a shared "
                            + "scratch would leave every buffered row holding the last row's bytes at commit");
                    }
                }

                storage.CommitSync();
                storage.FlushTransactionBuffer();
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    storage.Rollback();
                }
            }
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        // The committed rows each kept their own value, and the values survive a reopen.
        var reopened = _factory.Create(_dirPath, "pw", isReadOnly: false, config: config);
        try
        {
            var rows = reopened.ExecuteQuery("SELECT id, score FROM docs ORDER BY id");
            Assert.Equal(3, rows.Count);
            Assert.Equal(11.0, Convert.ToDouble(rows[0]["score"]));
            Assert.Equal(22.0, Convert.ToDouble(rows[1]["score"]));
            Assert.Equal(33.0, Convert.ToDouble(rows[2]["score"]));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }
}
