// <copyright file="VectorQueryRowFetchTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;

/// <summary>
/// Issue #962 — a vector query reads k rows, not the table.
/// <para>
/// The optimizer used to materialise the whole table (<c>table.Select()</c>) and index into it with the id the index
/// reported, so a top-5 query on a million rows copied a million rows. The id is now resolved through the row key the
/// build recorded (<see cref="ITable.FindByPrimaryKey"/>), so the work is k point lookups — and when an id cannot be
/// resolved (a keyless table, a row deleted since the build) the optimizer <b>declines</b> instead of answering with
/// fewer or guessed rows.
/// </para>
/// </summary>
public sealed class VectorQueryRowFetchTests : IDisposable
{
    private const string Table = "docs";
    private const string Column = "embedding";
    private const string Query = "[1,0,0,0]";

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"SCDB_RowFetch_{Guid.NewGuid():N}.scdb");
    private ServiceProvider? _provider;
    private IDatabase? _database;

    /// <inheritdoc />
    public void Dispose()
    {
        (_database as IDisposable)?.Dispose();
        _provider?.Dispose();

        try
        {
            if (File.Exists(_path))
            {
                File.Delete(_path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp file.
        }
    }

    [Fact]
    public void ExecuteOptimized_ReadsKRows_NotTheTable()
    {
        var table = new FakeVectorTable(4, 60);
        var optimizer = BuildFlatIndex(table);

        table.ResetCounts();
        var results = optimizer.ExecuteOptimized(table, Table, Column, "VEC_DISTANCE_COSINE", Query, 5, false);

        Assert.NotNull(results);
        Assert.Equal(5, results!.Count);

        // The whole table is never read for the query, and the work is exactly one point lookup per hit.
        Assert.Equal(0, table.TableReads);
        Assert.Equal(5, table.KeyLookups);
    }

    [Fact]
    public void ExecuteOptimized_FlatAnswer_EqualsTheScan()
    {
        var table = new FakeVectorTable(4, 40);
        var optimizer = BuildFlatIndex(table);
        float[] query = [0.9f, 0.1f, 0.2f, 0.3f];
        const int k = 7;

        var results = optimizer.ExecuteOptimized(table, Table, Column, "VEC_DISTANCE_COSINE", query, k, false);

        // What a scan over the same rows and the same metric would answer.
        var scan = table.Select()
            .Select(row => (Id: Convert.ToInt64(row["id"]), Distance: DistanceMetrics.CosineDistance((float[])row[Column], query)))
            .OrderBy(item => item.Distance)
            .ThenBy(item => item.Id)
            .Take(k)
            .Select(item => item.Id)
            .ToArray();

        Assert.NotNull(results);
        Assert.Equal(scan, results!.Select(row => Convert.ToInt64(row["id"])).ToArray());
    }

    [Fact]
    public void ExecuteOptimized_AfterADelete_StillReturnsTheRightRows()
    {
        var table = new FakeVectorTable(4, 30);
        var optimizer = BuildFlatIndex(table);

        var before = optimizer.ExecuteOptimized(table, Table, Column, "VEC_DISTANCE_COSINE", Query, 4, false);
        Assert.NotNull(before);
        var hitIds = before!.Select(row => Convert.ToInt64(row["id"])).ToHashSet();

        // Delete a row the query does not ask for: every later row moves one position, so an id that was a position
        // before names a different row now.
        var doomed = Convert.ToInt64(
            table.Select().First(row => !hitIds.Contains(Convert.ToInt64(row["id"])))["id"]);
        table.RemoveRow(doomed);

        var after = optimizer.ExecuteOptimized(table, Table, Column, "VEC_DISTANCE_COSINE", Query, 4, false);

        Assert.NotNull(after);
        Assert.Equal(hitIds, after!.Select(row => Convert.ToInt64(row["id"])).ToHashSet());
    }

    [Fact]
    public void ExecuteOptimized_WhenAHitNoLongerResolves_DeclinesInsteadOfDroppingIt()
    {
        var table = new FakeVectorTable(4, 30);
        var optimizer = BuildFlatIndex(table);
        var before = optimizer.ExecuteOptimized(table, Table, Column, "VEC_DISTANCE_COSINE", Query, 3, false);
        Assert.NotNull(before);

        // The nearest hit is deleted: the index still names it, its row is gone. A shorter answer is not an answer —
        // the optimizer declines so the caller scans.
        table.RemoveRow(Convert.ToInt64(before![0]["id"]));

        Assert.Null(optimizer.ExecuteOptimized(table, Table, Column, "VEC_DISTANCE_COSINE", Query, 3, false));
    }

    [Fact]
    public void ExecuteOptimized_WithoutAKey_Declines()
    {
        // A table with no key column records no id → row-key map: the optimizer declines and the caller scans.
        var table = new FakeVectorTable(4, 20, primaryKeyIndex: -1);
        var optimizer = BuildFlatIndex(table);

        table.ResetCounts();
        var results = optimizer.ExecuteOptimized(table, Table, Column, "VEC_DISTANCE_COSINE", Query, 3, false);

        Assert.Null(results);
        Assert.Equal(0, table.TableReads);
    }

    [Fact]
    public void SingleFileKeylessTable_ResolvesHitsThroughItsHiddenRowId()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        services.AddVectorSupport();
        _provider = services.BuildServiceProvider();

        var database = _provider.GetRequiredService<DatabaseFactory>().Create(_path, "pw");
        _database = database;

        // A single-file table without a declared key is addressed by its hidden ULID _rowid — the key the index records
        // (#960/#962). The three rows are chosen so the index's own metric (cosine) orders them differently from the L2
        // distance the query asks for: which order comes back says whether the index answered.
        database.ExecuteSQL("CREATE TABLE notes (body TEXT, embedding VECTOR(4))");
        database.ExecuteSQL("INSERT INTO notes (body, embedding) VALUES ('closer-in-l2', [1.0,0.1,0,0])");
        database.ExecuteSQL("INSERT INTO notes (body, embedding) VALUES ('mid', [0.6,0.8,0,0])");
        database.ExecuteSQL("INSERT INTO notes (body, embedding) VALUES ('closer-in-cosine', [0.1,0,0,0])");
        database.ExecuteSQL("CREATE VECTOR INDEX ix_notes_embedding ON notes(embedding) USING FLAT");

        var rows = database.ExecuteQuery(
            "SELECT body FROM notes ORDER BY vec_distance_l2(embedding, '[1,0,0,0]') LIMIT 2");

        Assert.Equal(
            ["closer-in-cosine", "closer-in-l2"],
            rows.Select(row => Convert.ToString(row["body"])).ToArray());

        // SELECT * over the same index resolves the rows by key and still hides the storage column.
        var star = database.ExecuteQuery(
            "SELECT * FROM notes ORDER BY vec_distance_cosine(embedding, '[1,0,0,0]') LIMIT 2");
        Assert.Equal(2, star.Count);
        Assert.DoesNotContain("_rowid", star[0].Keys, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Builds a FLAT index through the optimizer, exactly as <c>CREATE VECTOR INDEX … USING FLAT</c> does.</summary>
    /// <param name="table">The table to index.</param>
    /// <returns>The optimizer that owns the built index.</returns>
    private static VectorQueryOptimizer BuildFlatIndex(FakeVectorTable table)
    {
        var optimizer = new VectorQueryOptimizer(new VectorIndexManager(new VectorSearchOptions()));
        optimizer.BuildIndex(table, Table, Column, "FLAT");
        return optimizer;
    }
}
