// <copyright file="InsertBatchPrimaryKeyKeyReuseTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// The dictionary <c>InsertBatch</c> path builds each primary key's string form once per row and reuses it
/// for the upfront validation, the critical section's re-check and the PK B-tree insert (session 133). Those
/// three sites used to call <c>pkValue.ToString()</c> each, allocating two throwaway strings and doing two
/// extra conversions per row. These tests pin that the reuse kept every behaviour the three sites had: rows
/// land and stay findable through the PK B-tree and the hash index, duplicates still throw the same errors, a
/// deferred DELETE of the key still lets the same key be re-inserted, and a table without a primary key takes
/// the unchanged null-keys path.
/// </summary>
public sealed class InsertBatchPrimaryKeyKeyReuseTests : IAsyncDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly List<IDatabase> _dbs = [];
    private readonly List<string> _paths = [];

    public InsertBatchPrimaryKeyKeyReuseTests()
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

    private Database Create(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), $"SCDB_PkKeyReuse_{name}_{Guid.NewGuid():N}");
        _paths.Add(path);
        var db = (Database)_factory.Create(path, "pk-key-reuse-test-password");
        _dbs.Add(db);
        return db;
    }

    private static List<Dictionary<string, object>> Rows(int count, int firstId = 1) =>
        [.. Enumerable.Range(0, count).Select(k => new Dictionary<string, object>
        {
            ["id"] = firstId + k,
            ["name"] = $"User{firstId + k}",
        })];

    private static long Count(IDatabase db, string sql) =>
        Convert.ToInt64(db.ExecuteQuery(sql)[0].Values.First(), CultureInfo.InvariantCulture);

    /// <summary>
    /// Every row of a 300-row batch lands, and both the PK B-tree lookup and the hash index on
    /// <c>name</c> find the rows afterwards.
    /// </summary>
    [Fact]
    public void InsertBatch_DictionaryRows_InsertsEveryRowAndBothIndexesFindThem()
    {
        var db = Create("insert");
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT)");

        db.InsertBatch("docs", Rows(300));

        Assert.Equal(300L, Count(db, "SELECT COUNT(*) FROM docs"));
        Assert.Equal(150L, Convert.ToInt64(db.ExecuteQuery("SELECT id FROM docs WHERE id = 150")[0]["id"], CultureInfo.InvariantCulture));
        Assert.Equal(150L, Convert.ToInt64(db.ExecuteQuery("SELECT id FROM docs WHERE name = 'User150'")[0]["id"], CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// A duplicate primary key inside the batch still throws the batch-duplicate error naming the key.
    /// </summary>
    [Fact]
    public void InsertBatch_DuplicatePrimaryKeyWithinBatch_ThrowsTheBatchDuplicateError()
    {
        var db = Create("dup_in_batch");
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT)");
        var rows = Rows(2);
        rows.Add(new Dictionary<string, object> { ["id"] = 2, ["name"] = "dup" });

        var ex = Assert.Throws<InvalidOperationException>(() => db.InsertBatch("docs", rows));
        Assert.Contains("Batch contains duplicate primary key value: '2'", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A primary key that an existing row already holds still throws the uniqueness error naming the key, and
    /// the batch leaves the table as it was. The batch carries exactly one (repeated) key so the error's key
    /// is deterministic regardless of set iteration order.
    /// </summary>
    [Fact]
    public void InsertBatch_DuplicatePrimaryKeyAgainstExistingRows_ThrowsTheUniqueError()
    {
        var db = Create("dup_existing");
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT)");
        db.InsertBatch("docs", Rows(2));
        var rows = Rows(1);

        var ex = Assert.Throws<InvalidOperationException>(() => db.InsertBatch("docs", rows));
        Assert.Contains("Duplicate key value '1' violates unique constraint on primary key", ex.Message, StringComparison.Ordinal);
        Assert.Equal(2L, Count(db, "SELECT COUNT(*) FROM docs"));
    }

    /// <summary>
    /// Deleting a row by primary key (a deferred DELETE — the PK B-tree keeps the stale entry pointing at
    /// the tombstone) and re-inserting the same key through a batch still succeeds, and the new row is what
    /// both lookups answer.
    /// </summary>
    [Fact]
    public void InsertBatch_AfterDeletingTheSameKey_ReinsertsTheRow()
    {
        var db = Create("delete_reinsert");
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT)");
        db.InsertBatch("docs", Rows(1));
        db.ExecuteSQL("DELETE FROM docs WHERE id = 1");

        db.InsertBatch("docs", [new Dictionary<string, object> { ["id"] = 1, ["name"] = "Reborn" }]);

        Assert.Equal(1L, Count(db, "SELECT COUNT(*) FROM docs"));
        Assert.Equal("Reborn", db.ExecuteQuery("SELECT name FROM docs WHERE id = 1")[0]["name"]?.ToString());
    }

    /// <summary>
    /// A table without a primary key takes the null-keys path (no key strings at all) and inserts every row.
    /// </summary>
    [Fact]
    public void InsertBatch_WithoutPrimaryKey_InsertsEveryRow()
    {
        var db = Create("no_pk");
        db.ExecuteSQL("CREATE TABLE logs (msg TEXT, n INTEGER)");
        var rows = Enumerable.Range(0, 100)
            .Select(i => new Dictionary<string, object> { ["msg"] = $"m{i}", ["n"] = i })
            .ToList();

        db.InsertBatch("logs", rows);

        Assert.Equal(100L, Count(db, "SELECT COUNT(*) FROM logs"));
    }
}
