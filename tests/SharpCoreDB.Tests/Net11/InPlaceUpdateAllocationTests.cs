// <copyright file="InPlaceUpdateAllocationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

#if NET11_0_OR_GREATER
namespace SharpCoreDB.Tests.Net11;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using Xunit;

/// <summary>
/// Allocation canary for the legacy variable-length batch UPDATE path (U2, 2026-12-16). The in-place field
/// patch used to allocate an <c>int[Columns.Count]</c> offsets array and a full copy of the record per update;
/// both are gone, and this canary pins the drop on the same shape the benchmark's default job uses.
/// Measured the way <see cref="InsertBatchAllocationTests"/> measures its own path: warm the call shape, then
/// read <see cref="GC.GetAllocatedBytesForCurrentThread"/> around one batch.
/// </summary>
public sealed class InPlaceUpdateAllocationTests : IDisposable
{
    private const int Rows = 2_000;
    private const int WarmOps = 200;
    private const int MeasuredOps = 1_000;

    private readonly string testDbPath;
    private readonly Database db;

    public InPlaceUpdateAllocationTests()
    {
        testDbPath = Path.Combine(Path.GetTempPath(), $"net11_inplacealloc_{Guid.NewGuid()}");
        Directory.CreateDirectory(testDbPath);

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        db = (Database)factory.Create(testDbPath, "test_password", isReadOnly: false, config: new DatabaseConfig
        {
            NoEncryptMode = true,
            AutoFixedWidthRecords = false,
            FixedWidthRecordLayout = false,
        });

        db.ExecuteSQL("CREATE TABLE docs (name TEXT NOT NULL, email TEXT, age INTEGER, score REAL, data TEXT)");
        db.ExecuteSQL("CREATE INDEX idx_docs_name ON docs(name)");

        var rows = new List<Dictionary<string, object>>(Rows);
        for (int i = 0; i < Rows; i++)
        {
            rows.Add(new Dictionary<string, object>
            {
                ["name"] = $"User{i}",
                ["email"] = $"user{i}@test.com",
                ["age"] = 20 + (i % 60),
                ["score"] = i * 0.1,
                ["data"] = $"payload-{i}",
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

    private static List<(string KeyColumn, object? KeyValue, Dictionary<string, object> Values)> BuildOps(int start, int count)
    {
        var ops = new List<(string KeyColumn, object? KeyValue, Dictionary<string, object> Values)>(count);
        for (int i = 0; i < count; i++)
        {
            int index = start + i;
            ops.Add(("name", $"User{index}", new Dictionary<string, object>(1) { ["score"] = index * 99.9 }));
        }

        return ops;
    }

    /// <summary>
    /// Per-update allocation of <c>UpdateBatch</c> on the legacy variable-length shape. The ceiling is a canary,
    /// not a target: before U2 this path measured 1072.6 B/op (the <c>int[5]</c> offsets array + the record
    /// copy = +172 B/op); after U2 it measures 900.6 B/op on the developer box. The ceiling sits between the
    /// two, with ~6 % headroom above the measured figure for runner accounting.
    /// </summary>
    [Fact]
    [Trait("Category", "Allocation")]
    public void UpdateBatch_LegacyVariableLength_InPlacePatch_AllocatesAtMostPerUpdate()
    {
        const int CeilingBytesPerOp = 960;

        // Warm the call shape first: a tiered-JIT promotion inside the measured call would be charged to it.
        db.UpdateBatch("docs", BuildOps(0, WarmOps));

        var ops = BuildOps(500, MeasuredOps);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        int updated = db.UpdateBatch("docs", ops);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(MeasuredOps, updated);
        double perOp = allocated / (double)MeasuredOps;
        Assert.True(
            allocated <= MeasuredOps * (long)CeilingBytesPerOp,
            $"UpdateBatch allocated {allocated:N0} bytes for {MeasuredOps:N0} updates ({perOp:F1} B/op); at most {CeilingBytesPerOp} B/op was expected.");
    }
}
#endif
