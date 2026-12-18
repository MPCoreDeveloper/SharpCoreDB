// <copyright file="FixedWidthBulkUpdateEncryptedAllocationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

#if NET11_0_OR_GREATER
namespace SharpCoreDB.Tests.Net11;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.DataStructures;
using Xunit;

/// <summary>
/// Allocation canary for the ENCRYPTED contiguous fixed-width bulk UPDATE (CRUD parity plan phase 1,
/// cut 2): the AEAD frame is opened straight into the per-row buffer that is patched and then sealed, so
/// neither the decrypt array nor the raw→payload copy is paid per row. The batch is kept below
/// <c>ParallelDecryptRecordThreshold</c> (64), so both the open and the seal run on the calling thread
/// and <see cref="GC.GetAllocatedBytesForCurrentThread"/> sees the engine work.
/// </summary>
public sealed class FixedWidthBulkUpdateEncryptedAllocationTests : IDisposable
{
    private const int Rows = 2_000;
    private const int WarmOps = 20;
    private const int MeasuredOps = 32; // below the 64-record parallel threshold on purpose

    private readonly string testDbPath;
    private readonly Database db;

    public FixedWidthBulkUpdateEncryptedAllocationTests()
    {
        testDbPath = Path.Combine(Path.GetTempPath(), $"net11_encalloc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(testDbPath);

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        db = (Database)factory.Create(testDbPath, "test_password", isReadOnly: false, config: new DatabaseConfig
        {
            NoEncryptMode = false,
            EnableAtRestRecordEncryption = true,
        });

        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, score REAL, age INTEGER)");

        var rows = new List<Dictionary<string, object>>(Rows);
        for (int i = 1; i <= Rows; i++)
        {
            rows.Add(new Dictionary<string, object>
            {
                ["id"] = i,
                ["name"] = $"User{i}",
                ["score"] = i * 0.5,
                ["age"] = 20 + (i % 60),
            });
        }

        db.InsertBatch("docs", rows);
        db.Flush();
    }

    public void Dispose()
    {
        try { db.Dispose(); } catch { }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        try
        {
            if (Directory.Exists(testDbPath))
            {
                Directory.Delete(testDbPath, recursive: true);
            }
        }
        catch { }
    }

    private static List<string> BuildUpdates(int fromId, int toId, double score)
    {
        var stmts = new List<string>(toId - fromId + 1);
        for (int i = fromId; i <= toId; i++)
        {
            stmts.Add(string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "UPDATE docs SET score = {0} WHERE id = {1}",
                score,
                i));
        }

        return stmts;
    }

    /// <summary>
    /// Per-update allocation of the encrypted contiguous fixed-width bulk UPDATE. The ceiling is a
    /// canary, not a target. Measured on the developer box for this 32-row sequential batch: 733.0 B/op
    /// at master (2d1d21c3), 593.8 B/op with phase 1 cuts 1+2 (cut 1 alone is pinned by the plaintext
    /// canary at 38.4 B/op, so cut 2 accounts for roughly 100 B/op — the per-row decrypt array plus the
    /// repack copy into the batch-wide plaintext range). The ceiling sits between the two with ~3 %
    /// headroom above the measured figure.
    /// </summary>
    [Fact]
    [Trait("Category", "Allocation")]
    public void ContiguousEncryptedUpdateBatch_OpensFramesIntoTheRowBuffer_AllocatesAtMostPerUpdate()
    {
        const int CeilingBytesPerOp = 610;

        Assert.True(db.TryGetTable("docs", out var probe));
        var table = Assert.IsType<Table>(probe);
        Assert.True(table.IsFixedWidthRecords);

        // Warm the call shape on a different key range; a tiered-JIT promotion inside the measured call
        // would otherwise be charged to it.
        db.ExecuteBatchSQL(BuildUpdates(100, 100 + WarmOps - 1, 50.0));
        db.Flush();
        long warmBatches = table.BulkContiguousUpdateBatches;

        var stmts = BuildUpdates(1, MeasuredOps, 99.0);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        db.ExecuteBatchSQL(stmts);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        db.Flush();

        Assert.True(
            table.BulkContiguousUpdateBatches > warmBatches,
            "The contiguous fixed-width UPDATE fast path did not engage for the measured batch.");

        double perOp = allocated / (double)MeasuredOps;
        Assert.True(
            allocated <= MeasuredOps * (long)CeilingBytesPerOp,
            $"The encrypted contiguous fixed-width bulk UPDATE allocated {allocated:N0} bytes for {MeasuredOps:N0} updates ({perOp:F1} B/op); at most {CeilingBytesPerOp} B/op was expected.");
    }
}
#endif
