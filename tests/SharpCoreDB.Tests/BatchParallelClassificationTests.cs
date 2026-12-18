// <copyright file="BatchParallelClassificationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// The chunked parallel classification of large batches (session 130, Lever B).
/// <para>
/// From <c>ParallelClassificationThreshold</c> (2,048) statements on, the classifier splits the batch into
/// contiguous 1,024-statement chunks that run on worker threads and merges the chunks in order. These tests pin
/// what the merge must preserve: every row of a large INSERT batch lands in its own column shape, every UPDATE
/// and DELETE of a large homogeneous batch is applied, a large mixed batch still runs in the caller's order, and
/// the sync and async dispatchers answer the same rows. The batches below are sized to cross chunk boundaries
/// (1,024 / 2,048 / 2,049) so an off-by-one in the merge shows up as a wrong row.
/// </para>
/// </summary>
public sealed class BatchParallelClassificationTests : IAsyncDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly List<IDatabase> _dbs = [];
    private readonly List<string> _paths = [];

    public BatchParallelClassificationTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var db in _dbs)
        {
            await db.DisposeAsync();
        }

        foreach (var path in _paths)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, true);
                }
            }
            catch
            {
                // Ignore cleanup errors.
            }
        }
    }

    private IDatabase Create(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), $"SCDB_BatchParallel_{name}_{Guid.NewGuid():N}");
        _paths.Add(path);
        var db = _factory.Create(path, "batch-parallel-test-password");
        _dbs.Add(db);
        return db;
    }

    private static long? ScalarLong(IDatabase db, string sql)
    {
        var rows = db.ExecuteQuery(sql);
        return rows.Count == 0 ? null : Convert.ToInt64(rows[0].Values.First(), CultureInfo.InvariantCulture);
    }

    private static double? ScalarDouble(IDatabase db, string sql)
    {
        var rows = db.ExecuteQuery(sql);
        return rows.Count == 0 ? null : Convert.ToDouble(rows[0].Values.First(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A 2,500-statement canonical UPDATE batch (2,500 seeded through a 2,500-statement INSERT batch, both above
    /// the parallel threshold) updates every row — the rows around the 1,024 / 2,048 chunk boundaries included.
    /// </summary>
    [Fact]
    public void ExecuteBatchSQL_LargeCanonicalUpdateBatch_UpdatesEveryRow()
    {
        // Arrange
        const int rows = 2500;
        var db = Create("update");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, score REAL)");

        List<string> inserts = [];
        for (var i = 1; i <= rows; i++)
        {
            inserts.Add($"INSERT INTO t (id, score) VALUES ({i}, 0)");
        }

        db.ExecuteBatchSQL(inserts);
        Assert.Equal(rows, ScalarLong(db, "SELECT COUNT(*) FROM t"));

        List<string> updates = [];
        for (var i = 1; i <= rows; i++)
        {
            updates.Add($"UPDATE t SET score = {i} WHERE id = {i}");
        }

        // Act
        db.ExecuteBatchSQL(updates);

        // Assert — every row carries its own value, the chunk boundaries and the last row first.
        Assert.Equal(rows, ScalarLong(db, "SELECT COUNT(*) FROM t"));
        foreach (var id in new[] { 1, 2, 1023, 1024, 1025, 2047, 2048, 2049, rows - 1, rows })
        {
            Assert.Equal((double)id, ScalarDouble(db, $"SELECT score FROM t WHERE id = {id}"));
        }
    }

    /// <summary>
    /// A 4,600-statement INSERT batch with two column shapes in every chunk: each shape keeps its own bucket and
    /// column order across the chunk merge, and every row lands in the columns its list names.
    /// </summary>
    [Fact]
    public void ExecuteBatchSQL_LargeInsertBatchWithTwoShapes_AssignsEveryRowByItsOwnList()
    {
        // Arrange
        const int rows = 2300;
        var db = Create("insert_shapes");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, score REAL)");

        List<string> batch = [];
        for (var k = 1; k <= rows; k++)
        {
            batch.Add($"INSERT INTO t (id, name) VALUES ({k}, 'a{k}')");
            batch.Add($"INSERT INTO t (name, id) VALUES ('b{k}', {5000 + k})");
        }

        // Act
        db.ExecuteBatchSQL(batch);

        // Assert — both shapes landed, rows around the chunk boundaries included.
        Assert.Equal(rows * 2, ScalarLong(db, "SELECT COUNT(*) FROM t"));
        foreach (var k in new[] { 1, 1024, 1025, 2048, 2049, rows })
        {
            Assert.Equal($"a{k}", db.ExecuteQuery($"SELECT name FROM t WHERE id = {k}")[0]["name"]?.ToString());
            Assert.Equal($"b{k}", db.ExecuteQuery($"SELECT name FROM t WHERE id = {5000 + k}")[0]["name"]?.ToString());
        }
    }

    /// <summary>
    /// A 2,400-statement canonical DELETE batch removes every row of the 2,400-row table it follows.
    /// </summary>
    [Fact]
    public void ExecuteBatchSQL_LargeCanonicalDeleteBatch_DeletesEveryRow()
    {
        // Arrange
        const int rows = 2400;
        var db = Create("delete");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, score REAL)");

        List<string> inserts = [];
        for (var i = 1; i <= rows; i++)
        {
            inserts.Add($"INSERT INTO t (id, score) VALUES ({i}, 0)");
        }

        db.ExecuteBatchSQL(inserts);
        Assert.Equal(rows, ScalarLong(db, "SELECT COUNT(*) FROM t"));

        List<string> deletes = [];
        for (var i = 1; i <= rows; i++)
        {
            deletes.Add($"DELETE FROM t WHERE id = {i}");
        }

        // Act
        db.ExecuteBatchSQL(deletes);

        // Assert
        Assert.Equal(0L, ScalarLong(db, "SELECT COUNT(*) FROM t"));
    }

    /// <summary>
    /// A 2,120-statement mixed-verb batch (> the parallel threshold, so every chunk crosses the mixed-verb early
    /// stop) runs in the caller's order: ten seeded rows are deleted and re-inserted under the same key and
    /// survive as the newly inserted rows, the 700 seeded rows the DELETE names are gone, and the 700 new rows
    /// all carry the value the UPDATE that follows each INSERT wrote. The ten recycled keys stay below the
    /// engine's existing 63rd-row DELETE+INSERT defect (found while writing this test, present without any batch
    /// or classifier — see WORKLOG session 130) so this test pins the batch path alone.
    /// </summary>
    [Fact]
    public void ExecuteBatchSQL_LargeMixedVerbBatch_AppliesEveryStatementInCallerOrder()
    {
        // Arrange
        const int rows = 700;
        const int recycled = 10;
        var db = Create("mixed");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, score REAL)");

        List<string> seeds = [];
        for (var k = 0; k < rows; k++)
        {
            seeds.Add($"INSERT INTO t (id, score) VALUES ({1 + k}, 0)");
        }

        for (var k = 0; k < recycled; k++)
        {
            seeds.Add($"INSERT INTO t (id, score) VALUES ({2000 + k}, 0)");
        }

        db.ExecuteBatchSQL(seeds);
        Assert.Equal(rows + recycled, ScalarLong(db, "SELECT COUNT(*) FROM t"));

        List<string> batch = [];
        for (var k = 0; k < recycled; k++)
        {
            batch.Add($"DELETE FROM t WHERE id = {2000 + k}");
            batch.Add($"INSERT INTO t (id, score) VALUES ({2000 + k}, 99)");
        }

        for (var k = 0; k < rows; k++)
        {
            batch.Add($"UPDATE t SET score = 5 WHERE id = {1 + k}");
            batch.Add($"DELETE FROM t WHERE id = {1 + k}");
            batch.Add($"INSERT INTO t (id, score) VALUES ({1000 + k}, 7)");
        }

        // Act
        db.ExecuteBatchSQL(batch);

        // Assert — only the 700 new rows plus the ten recycled rows remain; a grouped run (inserts before
        // deletes) would have deleted the recycled rows and those ten are the caller-order canary.
        Assert.Equal(rows + recycled, ScalarLong(db, "SELECT COUNT(*) FROM t"));
        Assert.Equal(0L, ScalarLong(db, "SELECT COUNT(*) FROM t WHERE id < 1000"));
        Assert.Equal(rows, ScalarLong(db, "SELECT COUNT(*) FROM t WHERE id >= 1000 AND id < 1700"));
        for (var k = 0; k < recycled; k++)
        {
            Assert.Equal(99.0, ScalarDouble(db, $"SELECT score FROM t WHERE id = {2000 + k}"));
        }

        foreach (var id in new[] { 1000, 1024, 1350, 1699 })
        {
            Assert.Equal(7.0, ScalarDouble(db, $"SELECT score FROM t WHERE id = {id}"));
        }
    }

    /// <summary>
    /// The async dispatcher shares the classifier, so a 2,200-statement batch above the threshold must land the
    /// same rows through both entry points (2,200 seeds, then 2,200 canonical UPDATEs).
    /// </summary>
    [Fact]
    public async Task ExecuteBatchSQLAsync_LargeCanonicalUpdateBatch_MatchesTheSyncDispatcher()
    {
        // Arrange
        const int rows = 2200;
        var syncDb = Create("large_sync");
        var asyncDb = Create("large_async");
        foreach (var db in new[] { syncDb, asyncDb })
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, score REAL)");
        }

        List<string> seeds = [];
        for (var i = 1; i <= rows; i++)
        {
            seeds.Add($"INSERT INTO t (id, score) VALUES ({i}, 0)");
        }

        syncDb.ExecuteBatchSQL(seeds);
        await asyncDb.ExecuteBatchSQLAsync(seeds);

        List<string> updates = [];
        for (var i = 1; i <= rows; i++)
        {
            updates.Add($"UPDATE t SET score = {i} WHERE id = {i}");
        }

        // Act
        syncDb.ExecuteBatchSQL(updates);
        await asyncDb.ExecuteBatchSQLAsync(updates);

        // Assert
        Assert.Equal(rows, ScalarLong(syncDb, "SELECT COUNT(*) FROM t"));
        Assert.Equal(rows, ScalarLong(asyncDb, "SELECT COUNT(*) FROM t"));
        foreach (var id in new[] { 1, 1024, 2048, rows })
        {
            Assert.Equal((double)id, ScalarDouble(syncDb, $"SELECT score FROM t WHERE id = {id}"));
            Assert.Equal(
                ScalarDouble(syncDb, $"SELECT score FROM t WHERE id = {id}"),
                ScalarDouble(asyncDb, $"SELECT score FROM t WHERE id = {id}"));
        }
    }

    /// <summary>
    /// Just under the parallel threshold (2,000 &lt; 2,048) the sequential pass applies the same batch shape — the
    /// threshold must not lose rows, only the worker threads.
    /// </summary>
    [Fact]
    public void ExecuteBatchSQL_BelowParallelThreshold_StillUpdatesEveryRow()
    {
        // Arrange
        const int rows = 2000;
        var db = Create("below_threshold");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, score REAL)");

        List<string> inserts = [];
        for (var i = 1; i <= rows; i++)
        {
            inserts.Add($"INSERT INTO t (id, score) VALUES ({i}, 0)");
        }

        db.ExecuteBatchSQL(inserts);

        List<string> updates = [];
        for (var i = 1; i <= rows; i++)
        {
            updates.Add($"UPDATE t SET score = {i} WHERE id = {i}");
        }

        // Act
        db.ExecuteBatchSQL(updates);

        // Assert
        Assert.Equal(rows, ScalarLong(db, "SELECT COUNT(*) FROM t"));
        Assert.Equal(1.0, ScalarDouble(db, "SELECT score FROM t WHERE id = 1"));
        Assert.Equal((double)rows, ScalarDouble(db, $"SELECT score FROM t WHERE id = {rows}"));
    }
}
