// <copyright file="TableIndexUsageCacheTests.cs" company="MPCoreDeveloper">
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
/// PK catalogue-name cache canaries for spec 019 T007 (R2/R3): a warm <c>RecordPrimaryKeySeek</c> must allocate
/// zero bytes, and every index/schema/rename DDL must invalidate the cached PK and leading-column catalogue names so
/// the next lookup sees what a cold handle sees.
/// </summary>
public sealed class TableIndexUsageCacheTests : IDisposable
{
    private const int WarmOps = 100;
    private const int MeasuredOps = 1_000;

    private readonly string testDbPath;
    private Database db;

    public TableIndexUsageCacheTests()
    {
        testDbPath = Path.Combine(Path.GetTempPath(), $"net11_indexusagecache_{Guid.NewGuid()}");
        Directory.CreateDirectory(testDbPath);
        db = OpenDatabase();
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        db.InsertBatch("docs",
        [
            new Dictionary<string, object> { ["id"] = 1, ["name"] = "User0" },
        ]);
        db.Flush();
    }

    public void Dispose()
    {
        try { db.Dispose(); } catch { }
        try { if (Directory.Exists(testDbPath)) Directory.Delete(testDbPath, recursive: true); } catch { }
    }

    private Database OpenDatabase()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        return (Database)factory.Create(testDbPath, "test_password", isReadOnly: false, config: new DatabaseConfig
        {
            NoEncryptMode = true,
        });
    }

    private Table GetTable(string tableName)
    {
        Assert.True(db.TryGetTable(tableName, out var tableInterface));
        return Assert.IsType<Table>(tableInterface);
    }

    /// <summary>
    /// R2: the warm PK catalogue-name cache must make <c>RecordPrimaryKeySeek</c> allocation-free
    /// (504 B/op before T007, 0 B/op after).
    /// </summary>
    [Fact]
    [Trait("Category", "Allocation")]
    public void RecordPrimaryKeySeek_WarmCache_AllocatesZeroBytes()
    {
        var table = GetTable("docs");

        for (int i = 0; i < WarmOps; i++)
        {
            table.RecordPrimaryKeySeek(1);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < MeasuredOps; i++)
        {
            table.RecordPrimaryKeySeek(1);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(
            allocated == 0,
            $"RecordPrimaryKeySeek allocated {allocated:N0} bytes for {MeasuredOps:N0} warm calls ({allocated / (double)MeasuredOps:F1} B/op); 0 B/op is expected after the PK catalogue-name cache (T007).");
    }

    /// <summary>
    /// R3: CREATE INDEX and DROP INDEX invalidate the leading-column catalogue-name cache, and ALTER TABLE … RENAME TO
    /// invalidates the PK catalogue-name cache (<c>&lt;table&gt;_pkey</c>). The warm handle must credit the same
    /// catalogue names as a cold handle reopened from disk.
    /// </summary>
    [Fact]
    public void CreateOrDropIndex_AfterWarmCache_InvalidatesCatalogueNames()
    {
        var table = GetTable("docs");

        // Warm both caches: the PK name list and the leading-column map (which is empty for `name` until the index exists).
        table.RecordPrimaryKeySeek(1);
        table.RecordIndexSeek("name", 1);
        Assert.Equal(0, table.GetIndexUsage("idx_docs_name").Seeks);

        db.ExecuteSQL("CREATE INDEX idx_docs_name ON docs(name)");
        table.RecordIndexSeek("name", 1);
        Assert.Equal(1, table.GetIndexUsage("idx_docs_name").Seeks);

        db.ExecuteSQL("DROP INDEX idx_docs_name");
        long afterDrop = table.GetIndexUsage("idx_docs_name").Seeks;
        table.RecordIndexSeek("name", 1);
        Assert.Equal(afterDrop, table.GetIndexUsage("idx_docs_name").Seeks);

        // ALTER TABLE … RENAME TO changes the PK catalogue name from docs_pkey to notes_pkey.
        Assert.Equal(1, table.GetIndexUsage("docs_pkey").Seeks);
        db.ExecuteSQL("ALTER TABLE docs RENAME TO notes");
        Assert.Same(table, GetTable("notes"));

        table.RecordPrimaryKeySeek(1);
        Assert.Equal(1, table.GetIndexUsage("docs_pkey").Seeks);
        Assert.Equal(1, table.GetIndexUsage("notes_pkey").Seeks);

        // Cold handle reopened from disk must agree with the warm handle's post-DDL catalogue names.
        db.Dispose();
        db = OpenDatabase();
        var coldTable = GetTable("notes");
        coldTable.RecordPrimaryKeySeek(1);
        Assert.Equal(0, coldTable.GetIndexUsage("docs_pkey").Seeks);
        Assert.Equal(1, coldTable.GetIndexUsage("notes_pkey").Seeks);
    }
}
#endif
