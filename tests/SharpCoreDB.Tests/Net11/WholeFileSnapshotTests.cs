// <copyright file="WholeFileSnapshotTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

#if NET11_0_OR_GREATER
namespace SharpCoreDB.Tests.Net11;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using Xunit;

/// <summary>
/// U5/D1 (2026-12-16): the whole-file snapshot the batch UPDATE/DELETE resolution reads used to copy the
/// entire data file for every batch — including a one-row batch on a multi-megabyte table — and allocated
/// a fresh array each time. The snapshot now has a break-even threshold (<c>max(64, fileLength / 4096)</c>
/// rows) and comes from <see cref="System.Buffers.ArrayPool{T}.Shared"/>. These tests pin the cliff and the
/// pooled reuse on the legacy variable-length shape, the one the snapshot exists for.
/// </summary>
public sealed class WholeFileSnapshotTests : IDisposable
{
    private const int Rows = 2_000;
    private const int PayloadLength = 512;

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;

    public WholeFileSnapshotTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_WholeFileSnap_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    private Database CreateLegacyDocsDb()
    {
        var db = (Database)_factory.Create(_dirPath, "pw", isReadOnly: false, config: new DatabaseConfig
        {
            NoEncryptMode = true,
            AutoFixedWidthRecords = false,
            FixedWidthRecordLayout = false,
        });
        db.ExecuteSQL("CREATE TABLE docs (name TEXT NOT NULL, email TEXT, age INTEGER, score REAL, data TEXT)");
        db.ExecuteSQL("CREATE INDEX idx_docs_name ON docs(name)");

        string payload = new string('x', PayloadLength);
        var rows = new List<Dictionary<string, object>>(Rows);
        for (int i = 0; i < Rows; i++)
        {
            rows.Add(new Dictionary<string, object>
            {
                ["name"] = $"User{i}",
                ["email"] = $"user{i}@test.com",
                ["age"] = 20 + (i % 60),
                ["score"] = i * 0.1,
                ["data"] = payload,
            });
        }

        db.InsertBatch("docs", rows);
        db.Flush();
        return db;
    }

    private static List<(string KeyColumn, object? KeyValue, Dictionary<string, object> Values)> ScoreOps(int start, int count)
    {
        var ops = new List<(string KeyColumn, object? KeyValue, Dictionary<string, object> Values)>(count);
        for (int i = 0; i < count; i++)
        {
            int index = start + i;
            ops.Add(("name", $"User{index}", new Dictionary<string, object>(1) { ["score"] = index * 99.9 }));
        }

        return ops;
    }

    [Fact]
    [Trait("Category", "Allocation")]
    public void SingleRowUpdate_OnLargeTable_DoesNotCopyTheWholeFile()
    {
        using var db = CreateLegacyDocsDb();
        long fileLength = new FileInfo(Path.Combine(_dirPath, "docs.dat")).Length;
        Assert.True(fileLength > 512 * 1024, $"fixture file length {fileLength} is too small to exercise the snapshot threshold");

        // Warm the call shape (also 1 op: no snapshot either way).
        db.UpdateBatch("docs", ScoreOps(1, 1));

        var ops = ScoreOps(42, 1);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        int updated = db.UpdateBatch("docs", ops);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(1, updated);
        // Pre-U5 behaviour copied the whole file for this batch: allocated >= fileLength.
        Assert.True(
            allocated < fileLength / 2,
            $"a one-row UPDATE on a {fileLength:N0}-byte table allocated {allocated:N0} bytes; expected far less than the whole-file snapshot.");
    }

    [Fact]
    [Trait("Category", "Allocation")]
    public void LargeBatchUpdate_ReusesThePooledSnapshot()
    {
        using var db = CreateLegacyDocsDb();
        long fileLength = new FileInfo(Path.Combine(_dirPath, "docs.dat")).Length;
        int minOps = (int)Math.Max(64, fileLength / 4096);
        int batch = minOps + 50;
        Assert.True(batch >= minOps && batch <= Rows - 400, $"batch {batch} does not fit the fixture (fileLength {fileLength})");

        // Warm: same shape, other keys — the rented buffer lands in the pool on return.
        db.UpdateBatch("docs", ScoreOps(batch, 400));

        var ops = ScoreOps(0, batch);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        int updated = db.UpdateBatch("docs", ops);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(batch, updated);
        // Without pooling the snapshot itself would charge >= fileLength on top of the per-op work.
        Assert.True(
            allocated < fileLength,
            $"a {batch}-row UPDATE allocated {allocated:N0} bytes on a {fileLength:N0}-byte file; expected the pooled snapshot not to be re-allocated.");
    }

    [Fact]
    public void LargeBatchDelete_ResolvesFromTheSnapshotAndDeletesTheRows()
    {
        using var db = (Database)_factory.Create(_dirPath, "pw", isReadOnly: false, config: new DatabaseConfig
        {
            NoEncryptMode = true,
            AutoFixedWidthRecords = false,
            FixedWidthRecordLayout = false,
        });
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, tag TEXT, score REAL)");
        db.ExecuteSQL("CREATE INDEX idx_t_tag ON t(tag)");

        const int rowCount = 2_000;
        var rowList = new List<Dictionary<string, object>>(rowCount);
        for (int i = 0; i < rowCount; i++)
        {
            rowList.Add(new Dictionary<string, object>
            {
                ["id"] = i,
                ["tag"] = $"tag{i:D4}",
                ["score"] = i * 1.0,
            });
        }

        db.InsertBatch("t", rowList);
        db.Flush();

        // 400 keys > max(64, fileLength/4096): the structured delete resolves through the whole-file snapshot.
        const int deleteCount = 400;
        var keys = new List<(string KeyColumn, object? KeyValue)>(deleteCount);
        for (int i = 0; i < deleteCount; i++)
        {
            keys.Add(("tag", $"tag{i:D4}"));
        }

        Assert.Equal(deleteCount, db.DeleteBatch("t", keys));
        Assert.Equal(rowCount - deleteCount, db.ExecuteQuery("SELECT * FROM t").Count);
        Assert.Empty(db.ExecuteQuery("SELECT * FROM t WHERE tag = @t", new Dictionary<string, object?> { ["@t"] = "tag0000" }));
        Assert.Single(db.ExecuteQuery("SELECT * FROM t WHERE tag = @t", new Dictionary<string, object?> { ["@t"] = $"tag{deleteCount:D4}" }));
    }
}
#endif

