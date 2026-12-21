// <copyright file="SingleFileJsonFlushAllocationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

#if NET11_0_OR_GREATER
namespace SharpCoreDB.Tests.Net11;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using Xunit;

/// <summary>
/// Allocation canary for the single-file JSON flush (2026-12-17). Every autocommit single-row INSERT of a
/// JSON table rewrites that table's JSON block, and the old path cloned every cached row into a
/// <c>Dictionary&lt;string, object?&gt;</c> just to map DBNull → null (~276 B per row per insert) and then copied
/// the serialized bytes once more. The converter now writes DBNull as null itself, the cached rows serialize
/// directly, and the provider takes ownership of the fresh buffers. Probe: single-row INSERT 271.7 → 57.9 KB/call
/// (−78.7 %) and direct <c>SingleFileTable.Insert</c> 94.7 → 19.7 KB/call (−79.2 %).
/// </summary>
public sealed class SingleFileJsonFlushAllocationTests : IDisposable
{
    private const int InitialRows = 10;
    private const int WarmOps = 20;
    private const int MeasuredOps = 200;

    private readonly string testDir;
    private readonly SingleFileDatabase db;
    private readonly SharpCoreDB.Interfaces.ITable table;

    public SingleFileJsonFlushAllocationTests()
    {
        testDir = Path.Combine(Path.GetTempPath(), $"net11_singlefilejsonflush_{Guid.NewGuid():N}");
        Directory.CreateDirectory(testDir);

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        db = (SingleFileDatabase)factory.Create(
            Path.Combine(testDir, "db.scdb"),
            "test_password",
            isReadOnly: false,
            config: new DatabaseConfig { NoEncryptMode = true, AutoFixedWidthRecords = false, FixedWidthRecordLayout = false });

        db.ExecuteSQL("CREATE TABLE docs (name TEXT NOT NULL, email TEXT, age INTEGER, score REAL, data TEXT)");
        for (int i = 0; i < InitialRows; i++)
        {
            db.ExecuteSQL(InsertSql(i));
        }

        table = db.Tables["docs"];
    }

    public void Dispose()
    {
        try { db.Dispose(); } catch { }
        try { if (Directory.Exists(testDir)) Directory.Delete(testDir, recursive: true); } catch { }
    }

    private static Dictionary<string, object> Row(int n) => new(5)
    {
        ["name"] = $"User{n}",
        ["email"] = $"user{n}@test.com",
        ["age"] = 20 + (n % 60),
        ["score"] = n * 0.1,
        ["data"] = $"payload-{n}",
    };

    private static string InsertSql(int n) =>
        $"INSERT INTO docs (name, email, age, score, data) VALUES ('User{n}', 'user{n}@test.com', {20 + n % 60}, {(n * 0.1).ToString(System.Globalization.CultureInfo.InvariantCulture)}, 'payload-{n}')";

    [Fact]
    [Trait("Category", "Allocation")]
    public void Insert_SingleRowAutocommit_JsonTable_AllocatesAtMostPerCall()
    {
        // Single-file keyless tables now carry the hidden ULID `_rowid` column (AUTO-ROWID parity with directory
        // storage, spec 010): every JSON flush serializes that extra 26-character value per row (~21 KB/op measured
        // on Linux, still far below the ~2-3x row-clone path this canary guards against).
        const long CeilingBytesPerOp = 25_000;

        for (int i = 0; i < WarmOps; i++)
        {
            table.Insert(Row(10_000 + i));
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < MeasuredOps; i++)
        {
            table.Insert(Row(20_000 + i));
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        double perOp = allocated / (double)MeasuredOps;
        Assert.True(
            allocated <= MeasuredOps * CeilingBytesPerOp,
            $"single-row JSON table Insert allocated {perOp:F1} B/op; at most {CeilingBytesPerOp:N0} B/op was expected (the row-clone path measured ~2-3x this; the hidden ULID _rowid adds one value per row).");
    }
}
#endif
