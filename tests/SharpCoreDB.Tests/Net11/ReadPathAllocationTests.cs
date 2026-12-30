// <copyright file="ReadPathAllocationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

#if NET11_0_OR_GREATER
namespace SharpCoreDB.Tests.Net11;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.DataStructures;
using Xunit;

/// <summary>
/// READ allocation canaries and parity scaffold for spec 019 (T005). Records the baseline allocation of the
/// cached SQL point-read chain and pins the red-before/green-after targets: the PK catalogue-name cache
/// (T007) and the simple-SELECT wrapper cuts (T009). Allocation counts are deterministic; timing is not asserted.
/// </summary>
public sealed class ReadPathAllocationTests : IDisposable
{
    private const string SelectSql = "SELECT * FROM docs WHERE id = @id";
    private const string CreateTableSql = """
        CREATE TABLE docs (
            id INTEGER PRIMARY KEY,
            name TEXT NOT NULL,
            email TEXT,
            age INTEGER,
            score REAL,
            data TEXT
        )
        """;
    private const string CreateIndexSql = "CREATE INDEX idx_docs_name ON docs(name)";
    private const int WarmOps = 100;
    private const int MeasuredOps = 1_000;

    /// <summary>
    /// Final R1 acceptance ceiling after the US2 cuts (T009). T005 started with a lenient baseline ceiling
    /// (~1,872 B/op measured); T007/T008/T009 brought this canary to 992.0 B/op (stretch target ≤1,000).
    /// </summary>
    private const double FinalCeilingBytesPerOp = 1_000;

    private readonly string testDbPath;
    private readonly Database db;

    public ReadPathAllocationTests()
    {
        testDbPath = Path.Combine(Path.GetTempPath(), $"net11_readpathalloc_{Guid.NewGuid()}");
        Directory.CreateDirectory(testDbPath);

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        db = (Database)factory.Create(testDbPath, "test_password", isReadOnly: false, config: new DatabaseConfig());

        db.ExecuteSQL(CreateTableSql);
        db.ExecuteSQL(CreateIndexSql);
        db.InsertBatch("docs",
        [
            new Dictionary<string, object>
            {
                ["id"] = 1,
                ["name"] = "User0",
                ["email"] = "user0@test.com",
                ["age"] = 20,
                ["score"] = 0.5,
                ["data"] = "payload-0",
            },
        ]);
        db.Flush();

        Assert.True(db.TryGetTable("docs", out var tableInterface));
        Assert.IsType<Table>(tableInterface);
    }

    public void Dispose()
    {
        try { db.Dispose(); } catch { }
        try { if (Directory.Exists(testDbPath)) Directory.Delete(testDbPath, recursive: true); } catch { }
    }

    /// <summary>
    /// R1: the cached simple point read returns the same row and column metadata as the general parser, and its
    /// per-read allocation stays under the recorded baseline ceiling (tightened by T009 to the final target).
    /// </summary>
    [Fact]
    [Trait("Category", "Allocation")]
    public void ExecuteQuery_CachedPrimaryKeySelection_MatchesGeneralParserAndAllocationCeiling()
    {
        var parameters = new Dictionary<string, object?> { ["@id"] = 1 };

        for (int i = 0; i < WarmOps; i++)
        {
            _ = db.ExecuteQuery(SelectSql, parameters);
            _ = db.SharedSqlParser.ExecuteQuery(SelectSql, parameters);
        }

        var cached = db.ExecuteQuery(SelectSql, parameters);
        var general = db.SharedSqlParser.ExecuteQuery(SelectSql, parameters);

        Assert.Single(cached);
        Assert.Single(general);
        Assert.Equal(general[0].Keys, cached[0].Keys);
        foreach (var (key, value) in general[0])
        {
            Assert.Equal(value, cached[0][key]);
        }

        Assert.Equal("User0", cached[0]["name"]);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < MeasuredOps; i++)
        {
            _ = db.ExecuteQuery(SelectSql, parameters);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        double perOp = allocated / (double)MeasuredOps;
        Assert.True(
            perOp <= FinalCeilingBytesPerOp,
            $"cached SQL point read allocated {perOp:F1} B/op ({allocated:N0} bytes / {MeasuredOps:N0} reads); ceiling is {FinalCeilingBytesPerOp:F0} B/op.");
    }
}
#endif
