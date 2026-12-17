// <copyright file="UpdateSetBatchAllocationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

#if NET11_0_OR_GREATER
namespace SharpCoreDB.Tests.Net11;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using Xunit;

/// <summary>
/// Allocation canary for the canonical SQL batch UPDATE classifier and the UPDATE core's locate loop
/// (U1/U3, 2026-12-16). Before the change the classifier built a <c>Dictionary&lt;string, object&gt;</c> per
/// canonical statement (and the prepared-batch binder built one per parameter set) and the core allocated a
/// fresh row list per operation; both are gone. Measured the way <see cref="InPlaceUpdateAllocationTests"/>
/// measures its own path: warm the call shape, then read <see cref="GC.GetAllocatedBytesForCurrentThread"/>
/// around one batch on the benchmark's legacy variable-length docs fixture.
/// </summary>
public sealed class UpdateSetBatchAllocationTests : IDisposable
{
    private const int Rows = 2_000;
    private const int WarmOps = 200;
    private const int MeasuredOps = 1_000;

    private readonly string testDbPath;
    private readonly Database db;

    public UpdateSetBatchAllocationTests()
    {
        testDbPath = Path.Combine(Path.GetTempPath(), $"net11_updatesetalloc_{Guid.NewGuid()}");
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

    private static List<string> BuildStatements(int start, int count)
    {
        var statements = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            int index = start + i;
            string value = (100 + (index * 0.5)).ToString(CultureInfo.InvariantCulture);
            statements.Add($"UPDATE docs SET score = {value} WHERE name = 'User{index}'");
        }

        return statements;
    }

    private static List<Dictionary<string, object?>> BuildParameterSets(int start, int count)
    {
        var sets = new List<Dictionary<string, object?>>(count);
        for (int i = 0; i < count; i++)
        {
            int index = start + i;
            sets.Add(new Dictionary<string, object?>
            {
                ["@s"] = 100 + (index * 0.5),
                ["@n"] = $"User{index}",
            });
        }

        return sets;
    }

    /// <summary>
    /// Per-statement allocation of <c>ExecuteBatchSQL</c> for a batch of canonical single-column UPDATEs.
    /// Before U1/U3 this shape measured 1179.3 B/op on the developer box (per-statement dictionary in the
    /// classifier, table/SET/WHERE string copies and the per-operation row list in the core); after it
    /// measures 707.8 B/op. The ceiling sits between the two with ~20 % headroom above the measured figure
    /// for runner accounting.
    /// </summary>
    [Fact]
    [Trait("Category", "Allocation")]
    public void ExecuteBatchSQL_CanonicalUpdateBatch_AllocatesAtMostPerStatement()
    {
        const int CeilingBytesPerOp = 850;

        db.ExecuteBatchSQL(BuildStatements(0, WarmOps));

        var statements = BuildStatements(500, MeasuredOps);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        db.ExecuteBatchSQL(statements);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        double perOp = allocated / (double)MeasuredOps;
        Assert.True(
            allocated <= MeasuredOps * (long)CeilingBytesPerOp,
            $"ExecuteBatchSQL allocated {allocated:N0} bytes for {MeasuredOps:N0} canonical updates ({perOp:F1} B/op); at most {CeilingBytesPerOp} B/op was expected.");

        var check = db.ExecuteQuery("SELECT score FROM docs WHERE name = @n",
            new Dictionary<string, object?> { ["@n"] = "User1000" });
        Assert.Equal(600.0, Convert.ToDouble(check[0]["score"], CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Per-parameter-set allocation of <c>ExecuteBatchPrepared</c> for the same UPDATE shape. The template
    /// is classified once, so this path isolates the per-row operation shape: 786.9 B/op before U1/U3
    /// (the dictionary the binder built per parameter set + the core's per-op list/set-up) and 411.0 B/op
    /// after on Windows. Ubuntu CI measures 542.3 B/op (runtime allocation differences), so the ceiling sits
    /// above that figure (~20 % headroom) while staying well below the pre-U1/U3 baseline.
    /// </summary>
    [Fact]
    [Trait("Category", "Allocation")]
    public void ExecuteBatchPrepared_CanonicalUpdateBatch_AllocatesAtMostPerParameterSet()
    {
        const int CeilingBytesPerOp = 650;
        const string Template = "UPDATE docs SET score = @s WHERE name = @n";

        db.ExecuteBatchPrepared(Template, BuildParameterSets(0, WarmOps));

        var sets = BuildParameterSets(500, MeasuredOps);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        int affected = db.ExecuteBatchPrepared(Template, sets);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(MeasuredOps, affected);
        double perOp = allocated / (double)MeasuredOps;
        Assert.True(
            allocated <= MeasuredOps * (long)CeilingBytesPerOp,
            $"ExecuteBatchPrepared allocated {allocated:N0} bytes for {MeasuredOps:N0} parameter sets ({perOp:F1} B/op); at most {CeilingBytesPerOp} B/op was expected.");

        var check = db.ExecuteQuery("SELECT score FROM docs WHERE name = @n",
            new Dictionary<string, object?> { ["@n"] = "User1000" });
        Assert.Equal(600.0, Convert.ToDouble(check[0]["score"], CultureInfo.InvariantCulture));
    }
}
#endif
