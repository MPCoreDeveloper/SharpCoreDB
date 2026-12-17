// <copyright file="SingleFileQueryAllocationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

#if NET11_0_OR_GREATER
namespace SharpCoreDB.Tests.Net11;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using Xunit;

/// <summary>
/// Allocation canaries for the single-file dispatch and SELECT plan cache (2026-12-17). Before the change
/// <c>SingleFileDatabase.ExecuteSQL</c> upper-cased the whole statement per dispatch (144 B for a no-op) and a
/// parameterised point lookup took the AST path and reparsed with <c>EnhancedSqlParser</c> on every call (207 KB and
/// 359 µs per call on the probe); the literal twin cost 2.7 KB. The two canaries pin the dispatch at zero and the
/// parameterised lookup at no more than its literal twin plus the cache-key string.
/// </summary>
public sealed class SingleFileQueryAllocationTests : IDisposable
{
    private const string SelectParamSql = "SELECT * FROM docs WHERE name = @name";
    private const string SelectLiteralSql = "SELECT * FROM docs WHERE name = 'User0'";
    private const string NoopTriggerSql = "CREATE TRIGGER trg AFTER INSERT ON docs BEGIN SELECT 1; END";
    private const int WarmOps = 100;
    private const int MeasuredOps = 500;

    private readonly string testDir;
    private readonly SingleFileDatabase db;

    public SingleFileQueryAllocationTests()
    {
        testDir = Path.Combine(Path.GetTempPath(), $"net11_singlefilealloc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(testDir);

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        db = (SingleFileDatabase)factory.Create(
            Path.Combine(testDir, "db.scdb"),
            "test_password",
            isReadOnly: false,
            config: new DatabaseConfig { NoEncryptMode = true });

        db.ExecuteSQL("CREATE TABLE docs (name TEXT NOT NULL, email TEXT, age INTEGER, score REAL, data TEXT)");
        db.ExecuteSQL("INSERT INTO docs (name, email, age, score, data) VALUES ('User0', 'user0@test.com', 20, 0.0, 'payload-0')");
    }

    public void Dispose()
    {
        try { db.Dispose(); } catch { }
        try { if (Directory.Exists(testDir)) Directory.Delete(testDir, recursive: true); } catch { }
    }

#pragma warning disable CS0618 // SingleFileDatabase's obsolete ExecuteQuery overloads are the single-file API under test.
    [Fact]
    [Trait("Category", "Allocation")]
    public void ExecuteSQL_IgnoredTrigger_DoesNotCopyTheStatementPerDispatch()
    {
        const int CeilingBytesPerOp = 16;

        for (int i = 0; i < WarmOps; i++)
        {
            db.ExecuteSQL(NoopTriggerSql);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < MeasuredOps; i++)
        {
            db.ExecuteSQL(NoopTriggerSql);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        double perOp = allocated / (double)MeasuredOps;
        Assert.True(
            allocated <= MeasuredOps * (long)CeilingBytesPerOp,
            $"ExecuteSQL dispatched the no-op trigger at {perOp:F1} B/op; at most {CeilingBytesPerOp} B/op was expected.");
    }

    [Fact]
    [Trait("Category", "Allocation")]
    public void ExecuteQuery_ParameterizedPointLookup_DoesNotReparseTheStatement()
    {
        const int CeilingExtraBytesPerOp = 256;
        var parameters = new Dictionary<string, object?> { ["@name"] = "User0" };

        for (int i = 0; i < WarmOps; i++)
        {
            _ = db.ExecuteQuery(SelectParamSql, parameters);
            _ = db.ExecuteQuery(SelectLiteralSql, (Dictionary<string, object?>?)null);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long beforeParam = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < MeasuredOps; i++)
        {
            _ = db.ExecuteQuery(SelectParamSql, parameters);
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
            $"parameterized single-file ExecuteQuery allocated {parameterizedPerOp:F1} B/op vs {literalPerOp:F1} B/op for the literal twin; at most {CeilingExtraBytesPerOp} B/op extra was expected.");
    }
#pragma warning restore CS0618
}
#endif
