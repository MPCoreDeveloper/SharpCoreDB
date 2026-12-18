// <copyright file="DeleteInsertSameKeyTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Deleting a row by primary key and re-inserting the same key keeps the row (session 131).
/// <para>
/// The primary-key index is a B+ tree whose separator is the smallest key of its right child. Re-inserting a
/// key equal to a separator used to descend into the left child and add a duplicate entry there, while
/// <c>Search</c> kept answering with the old (tombstoned) position. The scan's current-version filter
/// (<c>IsCurrentRecordVersion</c>) compares the record's position with what the PK tree answers, so the
/// re-inserted row vanished from scans — every 63rd recycled row of the 300-row repro (ids 2063, 2126, 2189,
/// the tree's separators), while the index lookup still found it and a reopen rebuilt everything correctly.
/// Fixed in <see cref="DataStructures.BTree{TKey, TValue}"/>.InsertNonFull; the unit-level pins are
/// <see cref="BTreeSeparatorKeyTests"/>.
/// </para>
/// </summary>
public sealed class DeleteInsertSameKeyTests : IAsyncDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly List<IDatabase> _dbs = [];
    private readonly List<string> _paths = [];

    public DeleteInsertSameKeyTests()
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

    private (IDatabase Db, string Path) Create(string name, bool deferredDeleteIndexes = true)
    {
        var path = Path.Combine(Path.GetTempPath(), $"SCDB_DelInsSameKey_{name}_{Guid.NewGuid():N}");
        _paths.Add(path);
        var config = deferredDeleteIndexes
            ? null
            : new DatabaseConfig { EnableDeferredDeleteIndexes = false };
        var db = config is null
            ? _factory.Create(path, "del-ins-same-key-test-password")
            : _factory.Create(path, "del-ins-same-key-test-password", isReadOnly: false, config: config);
        _dbs.Add(db);
        return (db, path);
    }

    private static long Count(IDatabase db) =>
        Convert.ToInt64(db.ExecuteQuery("SELECT COUNT(*) FROM t")[0].Values.First(), CultureInfo.InvariantCulture);

    private static List<int> MissingIds(IDatabase db, int rows, int baseId)
    {
        var present = new HashSet<int>(db.ExecuteQuery("SELECT id FROM t").Select(r => Convert.ToInt32(r.Values.First(), CultureInfo.InvariantCulture)));
        var missing = new List<int>();
        for (var k = 0; k < rows; k++)
        {
            if (!present.Contains(baseId + k))
            {
                missing.Add(baseId + k);
            }
        }

        return missing;
    }

    private static double? ScoreOf(IDatabase db, int id)
    {
        var rows = db.ExecuteQuery($"SELECT score FROM t WHERE id = {id}");
        return rows.Count == 0 ? null : Convert.ToDouble(rows[0].Values.First(), CultureInfo.InvariantCulture);
    }

    private static void Seed(IDatabase db, int rows, int baseId)
    {
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, score REAL)");
        List<string> seeds = [];
        for (var k = 0; k < rows; k++)
        {
            seeds.Add($"INSERT INTO t (id, score) VALUES ({baseId + k}, 0)");
        }

        db.ExecuteBatchSQL(seeds);
    }

    /// <summary>
    /// The recorded repro: a 300-row table (ids 2000..2299) whose PK B+ tree separators are 2063, 2126 and 2189.
    /// Deleting and re-inserting each separator key — and the neighbours on both sides of every separator — keeps
    /// every row in the scan and gives the recycled rows their new value, with deferred DELETE indexes on and off
    /// (the defect was in the tree's insert descent, not in the deferred maintenance).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExecuteSQL_DeleteInsertAroundSeparatorKeys_KeepsEveryRow(bool deferredDeleteIndexes)
    {
        // Arrange
        const int rows = 300;
        const int baseId = 2000;
        var (db, _) = Create($"separators_{deferredDeleteIndexes}", deferredDeleteIndexes);
        Seed(db, rows, baseId);
        Assert.Equal(rows, Count(db));

        int[] recycled = [2062, 2063, 2064, 2125, 2126, 2127, 2188, 2189, 2190];

        // Act
        foreach (var id in recycled)
        {
            db.ExecuteSQL($"DELETE FROM t WHERE id = {id}");
            db.ExecuteSQL($"INSERT INTO t (id, score) VALUES ({id}, 42)");
        }

        // Assert — the scan still holds all 300 rows, the recycled ones at their new value, found both by the
        // sequential scan and by the index lookup.
        Assert.Equal(rows, Count(db));
        Assert.Empty(MissingIds(db, rows, baseId));
        var scan = db.ExecuteQuery("SELECT id, score FROM t");
        Assert.Equal(recycled.Length, scan.Count(r => Convert.ToDouble(r["score"], CultureInfo.InvariantCulture) == 42));
        foreach (var id in recycled)
        {
            Assert.Equal(42.0, ScoreOf(db, id));
        }
    }

    /// <summary>
    /// The same recycle through a mixed batch of DELETE/INSERT pairs (the batch dispatcher runs a mixed batch
    /// statement by statement, so this is the per-statement path with the batch's array handling around it).
    /// </summary>
    [Fact]
    public void ExecuteBatchSQL_DeleteInsertPairsInOneBatch_KeepsEveryRow()
    {
        // Arrange
        const int rows = 130;
        const int baseId = 2000;
        var (db, _) = Create("batch_pairs");
        Seed(db, rows, baseId);

        int[] recycled = [2062, 2063, 2064];

        // Act
        List<string> batch = [];
        foreach (var id in recycled)
        {
            batch.Add($"DELETE FROM t WHERE id = {id}");
            batch.Add($"INSERT INTO t (id, score) VALUES ({id}, 42)");
        }

        db.ExecuteBatchSQL(batch);

        // Assert
        Assert.Equal(rows, Count(db));
        Assert.Empty(MissingIds(db, rows, baseId));
        foreach (var id in recycled)
        {
            Assert.Equal(42.0, ScoreOf(db, id));
        }
    }

    /// <summary>
    /// The recycled row survives a close and reopen (the reopen rebuilds the PK tree from the data file, which
    /// was always consistent — the vanished row was a live-session index mismatch).
    /// </summary>
    [Fact]
    public void DeleteInsertSamePrimaryKey_KeepsTheRowAcrossReopen()
    {
        // Arrange
        const int rows = 130;
        const int baseId = 2000;
        var (db, path) = Create("reopen");
        Seed(db, rows, baseId);

        // Act
        db.ExecuteSQL("DELETE FROM t WHERE id = 2063");
        db.ExecuteSQL("INSERT INTO t (id, score) VALUES (2063, 42)");

        // Assert — live before the reopen and still there after it.
        Assert.Equal(rows, Count(db));
        Assert.Empty(MissingIds(db, rows, baseId));
        (db as IDisposable)?.Dispose();

        var reopened = _factory.Create(path, "del-ins-same-key-test-password");
        _dbs.Add(reopened);
        Assert.Equal(rows, Count(reopened));
        Assert.Empty(MissingIds(reopened, rows, baseId));
        Assert.Equal(42.0, ScoreOf(reopened, 2063));
    }
}
