// <copyright file="ReadPlanCacheAllocationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

#if NET11_0_OR_GREATER
namespace SharpCoreDB.Tests.Net11;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.Services;
using Xunit;

/// <summary>
/// Allocation canaries for the READ path plan-cache key memoization (2026-12-17). Before the change a
/// parameterized <c>ExecuteQuery</c> rebuilt the cache-key string on every call (<c>QueryPlanCache.BuildKey</c>
/// 248 B + the suffix concat ~146 B, probe-measured) and <c>SELECT *</c> point lookups sliced/joined the token
/// array and ran the SELECT-list splitter. <see cref="Database.GetOrAddPlan"/> with one parameter must now
/// allocate no key string on a hit, and the parameterized point lookup must cost the same as its literal twin.
/// </summary>
public sealed class ReadPlanCacheAllocationTests : IDisposable
{
    private const string SelectSql = "SELECT * FROM docs WHERE name = @name";
    private const string SelectLiteralSql = "SELECT * FROM docs WHERE name = 'User0'";
    private const int WarmOps = 100;
    private const int MeasuredOps = 1_000;

    private readonly string testDbPath;
    private readonly Database db;

    public ReadPlanCacheAllocationTests()
    {
        testDbPath = Path.Combine(Path.GetTempPath(), $"net11_readplancachealloc_{Guid.NewGuid()}");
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

        var rows = new List<Dictionary<string, object>>(50);
        for (int i = 0; i < 50; i++)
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
        try { if (Directory.Exists(testDbPath)) Directory.Delete(testDbPath, recursive: true); } catch { }
    }

    /// <summary>
    /// The plan-cache lookup for the same (SQL, parameter name, parameter type) shape must not rebuild the
    /// key string: before the memoization this allocated ~394 B/op (BuildKey + suffix concat), after it 0 B/op.
    /// </summary>
    [Fact]
    [Trait("Category", "Allocation")]
    public void GetOrAddPlan_SingleParameter_DoesNotRebuildTheKeyStringPerCall()
    {
        const int CeilingBytesPerOp = 32;
        var parameters = new Dictionary<string, object?> { ["@name"] = "User0" };

        for (int i = 0; i < WarmOps; i++)
        {
            Assert.NotNull(db.GetOrAddPlan(SelectSql, parameters, SqlCommandType.SELECT));
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < MeasuredOps; i++)
        {
            if (db.GetOrAddPlan(SelectSql, parameters, SqlCommandType.SELECT) is null)
            {
                throw new InvalidOperationException("plan cache is expected to be enabled");
            }
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        double perOp = allocated / (double)MeasuredOps;
        Assert.True(
            allocated <= MeasuredOps * (long)CeilingBytesPerOp,
            $"GetOrAddPlan allocated {allocated:N0} bytes for {MeasuredOps:N0} lookups ({perOp:F1} B/op); at most {CeilingBytesPerOp} B/op was expected.");
    }

    /// <summary>
    /// A single-parameter point lookup must now allocate the same as the literal form: both hit the same
    /// simple-SELECT fast path, and the parameterized key no longer costs an extra ~270 B/call. Comparing the
    /// two calls on the same runtime keeps the canary independent of platform allocation differences.
    /// </summary>
    [Fact]
    [Trait("Category", "Allocation")]
    public void ExecuteQuery_ParameterizedPointLookup_AllocatesNoMoreThanTheLiteralTwin()
    {
        const int CeilingExtraBytesPerOp = 64;
        var parameters = new Dictionary<string, object?> { ["@name"] = "User0" };

        for (int i = 0; i < WarmOps; i++)
        {
            _ = db.ExecuteQuery(SelectSql, parameters);
            _ = db.ExecuteQuery(SelectLiteralSql, (Dictionary<string, object?>?)null);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long beforeParam = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < MeasuredOps; i++)
        {
            _ = db.ExecuteQuery(SelectSql, parameters);
        }

        long parameterized = GC.GetAllocatedBytesForCurrentThread() - beforeParam;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long beforeLiteral = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < MeasuredOps; i++)
        {
            _ = db.ExecuteQuery(SelectLiteralSql, (Dictionary<string, object?>?)null);
        }

        long literal = GC.GetAllocatedBytesForCurrentThread() - beforeLiteral;

        double parameterizedPerOp = parameterized / (double)MeasuredOps;
        double literalPerOp = literal / (double)MeasuredOps;
        Assert.True(
            parameterized <= literal + (MeasuredOps * (long)CeilingExtraBytesPerOp),
            $"parameterized ExecuteQuery allocated {parameterizedPerOp:F1} B/op vs {literalPerOp:F1} B/op for the literal twin; at most {CeilingExtraBytesPerOp} B/op extra was expected.");
    }
}
#endif
