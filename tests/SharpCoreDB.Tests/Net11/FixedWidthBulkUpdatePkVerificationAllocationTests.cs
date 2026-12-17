// <copyright file="FixedWidthBulkUpdatePkVerificationAllocationTests.cs" company="MPCoreDeveloper">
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
/// Allocation canary for the contiguous fixed-width bulk UPDATE path's PK-slot verification
/// (CRUD parity plan phase 1, cut 1). The verification used to decode the PK slot through
/// <c>Table.ReadTypedValueFromSpan</c> (a boxed <see cref="int"/>) and compare through
/// <c>ToString()</c> (a string per record); it now compares the Integer/Long payload numerically
/// against the key the caller already parsed. Measured the way the other Net11 canaries measure
/// their path: warm the call shape, then read <see cref="GC.GetAllocatedBytesForCurrentThread"/>
/// around one batch. Plaintext config on purpose — the encrypted contiguous path seals on
/// <c>Parallel.For</c> workers, whose allocations the current-thread counter cannot see.
/// </summary>
public sealed class FixedWidthBulkUpdatePkVerificationAllocationTests : IDisposable
{
    private const int Rows = 2_000;
    private const int WarmOps = 200;
    private const int MeasuredOps = 1_000;

    private readonly string testDbPath;
    private readonly Database db;

    public FixedWidthBulkUpdatePkVerificationAllocationTests()
    {
        testDbPath = Path.Combine(Path.GetTempPath(), $"net11_pkverify_alloc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(testDbPath);

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        db = (Database)factory.Create(testDbPath, "test_password", isReadOnly: false, config: new DatabaseConfig
        {
            NoEncryptMode = true,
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
    /// Per-update allocation of the contiguous fixed-width bulk UPDATE. The ceiling is a canary, not
    /// a target: the numeric PK-slot verification removes the boxed <c>int</c> and its
    /// <c>ToString()</c> string per record. Measured on the developer box: 680.2 B/op before the cut,
    /// 641.8 B/op after it (38.4 B/op, two allocations per row). The ceiling sits between the two with
    /// ~3 % headroom above the measured figure for runner accounting.
    /// </summary>
    [Fact]
    [Trait("Category", "Allocation")]
    public void ContiguousAscendingUpdateBatch_PrimaryKeyVerification_AllocatesAtMostPerUpdate()
    {
        const int CeilingBytesPerOp = 660;

        Assert.True(db.TryGetTable("docs", out var probe));
        var table = Assert.IsType<Table>(probe);
        Assert.True(table.IsFixedWidthRecords);
        Assert.Equal(SharpCoreDB.Storage.Hybrid.StorageMode.Columnar, table.StorageMode);

        // Warm the call shape first: a tiered-JIT promotion inside the measured call would be charged to it.
        db.ExecuteBatchSQL(BuildUpdates(1, WarmOps, 50.0));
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

        // The contiguous fast path must have handled the batch, or the canary measures the generic loop.
        Assert.True(
            table.BulkContiguousUpdateBatches > warmBatches,
            "The contiguous fixed-width UPDATE fast path did not engage for the measured batch.");

        double perOp = allocated / (double)MeasuredOps;
        Assert.True(
            allocated <= MeasuredOps * (long)CeilingBytesPerOp,
            $"The contiguous fixed-width bulk UPDATE allocated {allocated:N0} bytes for {MeasuredOps:N0} updates ({perOp:F1} B/op); at most {CeilingBytesPerOp} B/op was expected.");
    }
}
#endif
