// <copyright file="DiskAnnIndexPersistenceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Vector;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;
using SharpCoreDB.VectorSearch;
using Xunit;

/// <summary>
/// Issue #961 (spec 016 E2) — a real DISKANN graph survives a restart on both storage layouts, without a rebuild, and
/// every artifact the definition or the engine disagrees with is discarded so the query scans instead.
/// <para>
/// The twin of <see cref="VectorIndexPersistenceTests"/>: the optimizer is wrapped in a counting decorator while the
/// graph, the codec and the query path stay the real implementation.
/// </para>
/// </summary>
public sealed class DiskAnnIndexPersistenceTests : IDisposable
{
    private const string ArtifactFile = "vec_docs_embedding.bin";
    private const string CreateIndex =
        "CREATE VECTOR INDEX vx_docs_embedding ON docs(embedding) USING DISKANN(max_neighbors = 64, query_list_size = 200)";

    private readonly VectorIndexActivity _activity = new();
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_DiskAnnPersist_{Guid.NewGuid():N}");

    public DiskAnnIndexPersistenceTests()
    {
        Directory.CreateDirectory(_root);

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        services.AddVectorSupport();

        var real = services.BuildServiceProvider().GetRequiredService<IVectorQueryOptimizer>();
        services.AddSingleton<IVectorQueryOptimizer>(new CountingVectorOptimizer(real, this._activity));

        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    public static TheoryData<string> Modes => new() { "directory", "single-file" };

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Index_SurvivesRestart_WithoutARebuild(string mode)
    {
        var path = NewPath(mode);
        List<long> before;
        List<double> distancesBefore;

        var first = _factory.Create(path, "pw");
        try
        {
            Seed(first);
            first.ExecuteSQL(CreateIndex);
            (before, distancesBefore) = QueryNearest(first);
        }
        finally
        {
            (first as IDisposable)?.Dispose();
        }

        // 4 then 1 is the index's own (cosine) order — a scan would answer 1 then 2 (see AssertAnsweredByScan), so the
        // ids prove the built graph answered and, after the reopen, that the restored one did.
        Assert.Equal([4L, 1L], before);
        Assert.True(_activity.Serializations > 0, "closing should have serialized the built DISKANN graph");
        Assert.Equal(1, _activity.Builds);

        var second = _factory.Create(path, "pw");
        try
        {
            // Restored from the artifact: this session never ran CREATE VECTOR INDEX.
            Assert.Equal(1, _activity.Loads);
            Assert.Equal(1, _activity.Builds);

            var (after, distancesAfter) = QueryNearest(second);

            Assert.Equal(before, after);
            Assert.Equal(distancesBefore, distancesAfter);
        }
        finally
        {
            (second as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void VectorInsert_DiscardsTheArtifact(string mode)
    {
        var path = NewPath(mode);

        var first = _factory.Create(path, "pw");
        try
        {
            Seed(first);
            first.ExecuteSQL(CreateIndex);
        }
        finally
        {
            (first as IDisposable)?.Dispose();
        }

        Assert.True(_activity.Serializations > 0);

        // The graph no longer describes the table, so closing must not leave it behind for the next open to trust.
        var second = _factory.Create(path, "pw");
        try
        {
            Assert.Equal(1, _activity.Loads);
            Assert.True(second.TryGetTable("docs", out var table));
            table.Insert(new Dictionary<string, object> { ["id"] = 9, ["embedding"] = new[] { 0.9f, 0.1f, 0.0f } });
        }
        finally
        {
            (second as IDisposable)?.Dispose();
        }

        var third = _factory.Create(path, "pw");
        try
        {
            Assert.Equal(1, _activity.Loads);
        }
        finally
        {
            (third as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void DropIndex_LeavesNothingToRestore(string mode)
    {
        var path = NewPath(mode);

        var first = _factory.Create(path, "pw");
        try
        {
            Seed(first);
            first.ExecuteSQL(CreateIndex);
        }
        finally
        {
            (first as IDisposable)?.Dispose();
        }

        var second = _factory.Create(path, "pw");
        try
        {
            Assert.Equal(1, _activity.Loads);
            second.ExecuteSQL("DROP INDEX vx_docs_embedding");
        }
        finally
        {
            (second as IDisposable)?.Dispose();
        }

        var third = _factory.Create(path, "pw");
        try
        {
            Assert.Equal(1, _activity.Loads);
        }
        finally
        {
            (third as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void Restore_ParametersDifferFromTheDefinition_IsDiscarded()
    {
        var (path, rows) = CreateAndCloseWithArtifact();
        var artifactPath = Path.Combine(path, ArtifactFile);
        var stored = VectorIndexArtifact.TryParse(File.ReadAllBytes(artifactPath));
        Assert.NotNull(stored);

        // The artifact claims a different max_neighbors than the definition declares: the map #960 persists is what
        // #961 compares, so this graph is not the one the statement asked for.
        var forged = VectorIndexArtifact.Create(
            "DISKANN",
            new VectorIndexIdentity(stored!.EngineId!, stored.EngineRevision!),
            new Dictionary<string, string> { ["max_neighbors"] = "128", ["query_list_size"] = "200" },
            "embedding",
            rows,
            stored.Payload);
        File.WriteAllBytes(artifactPath, forged.ToBytes());

        var reopened = _factory.Create(path, "pw", config: new DatabaseConfig { NoEncryptMode = true });
        try
        {
            Assert.Equal(0, _activity.Loads);
            AssertAnsweredByScan(reopened);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void Restore_ForeignEngineRevision_IsDiscarded()
    {
        var (path, rows) = CreateAndCloseWithArtifact();
        var artifactPath = Path.Combine(path, ArtifactFile);
        var stored = VectorIndexArtifact.TryParse(File.ReadAllBytes(artifactPath));
        Assert.NotNull(stored);

        // The same definition, but a graph another engine revision wrote: it is not trusted without a rebuild.
        var forged = VectorIndexArtifact.Create(
            "DISKANN",
            new VectorIndexIdentity(stored!.EngineId!, "0.9.0-old-graph"),
            stored.Parameters,
            "embedding",
            rows,
            stored.Payload);
        File.WriteAllBytes(artifactPath, forged.ToBytes());

        var reopened = _factory.Create(path, "pw", config: new DatabaseConfig { NoEncryptMode = true });
        try
        {
            Assert.Equal(0, _activity.Loads);
            AssertAnsweredByScan(reopened);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void Restore_WithAForeignPayload_LeavesNothingBehind_AndTheQueryScans()
    {
        var (path, rows) = CreateAndCloseWithArtifact();
        var artifactPath = Path.Combine(path, ArtifactFile);
        var stored = VectorIndexArtifact.TryParse(File.ReadAllBytes(artifactPath));
        Assert.NotNull(stored);

        // The envelope is intact and matches the definition, so the engine asks the optimizer to restore it — and the
        // graph codec refuses the payload. Nothing may be left live: the query answers from the scan.
        var forged = VectorIndexArtifact.Create(
            "DISKANN",
            new VectorIndexIdentity(stored!.EngineId!, stored.EngineRevision!),
            stored.Parameters,
            "embedding",
            rows,
            System.Text.Encoding.ASCII.GetBytes("SCDNDG01-not-really-a-graph"));
        File.WriteAllBytes(artifactPath, forged.ToBytes());

        var reopened = _factory.Create(path, "pw", config: new DatabaseConfig { NoEncryptMode = true });
        try
        {
            Assert.Equal(1, _activity.Loads);
            AssertAnsweredByScan(reopened);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    /// <summary>Creates the index in a fresh database, closes it (which persists the graph) and returns the rows.</summary>
    /// <returns>The database path and the rows the graph was built from.</returns>
    private (string Path, List<Dictionary<string, object>> Rows) CreateAndCloseWithArtifact()
    {
        var path = NewPath("directory");

        // The artifact is rewritten by the test below, so this database stores its files unencrypted: the test forges
        // the envelope the way another build (or another definition) would have written it.
        var database = _factory.Create(path, "pw", config: new DatabaseConfig { NoEncryptMode = true });
        try
        {
            Seed(database);
            database.ExecuteSQL(CreateIndex);
            Assert.True(database.TryGetTable("docs", out var table));
            return (path, table.Select());
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    private string NewPath(string mode) =>
        mode == "single-file" ? Path.Combine(_root, mode + ".scdb") : Path.Combine(_root, mode);

    private static void Seed(IDatabase database)
    {
        database.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, embedding VECTOR)");
        Insert(database, 1, [1.0f, 0.1f, 0.0f]);
        Insert(database, 2, [0.6f, 0.8f, 0.0f]);
        Insert(database, 3, [0.0f, 0.0f, 1.0f]);
        Insert(database, 4, [0.1f, 0.0f, 0.0f]);
    }

    private static void Insert(IDatabase database, int id, float[] embedding)
    {
        Assert.True(database.TryGetTable("docs", out var table));
        table.Insert(new Dictionary<string, object> { ["id"] = id, ["embedding"] = embedding });
    }

    /// <summary>Returns the two nearest ids and their distances for the query vector <c>[1,0,0]</c>.</summary>
    private static (List<long> Ids, List<double> Distances) QueryNearest(IDatabase database)
    {
        var rows = database.ExecuteQuery(
            "SELECT id, vec_distance_l2(embedding, '[1,0,0]') AS d FROM docs ORDER BY vec_distance_l2(embedding, '[1,0,0]') LIMIT 2");

        return
        (
            [.. rows.Select(row => Convert.ToInt64(row["id"]))],
            [.. rows.Select(row => Math.Round(Convert.ToDouble(row["d"]), 5))]
        );
    }

    /// <summary>
    /// Asserts the query answered from the scan rather than from an index. A DISKANN index orders by its own metric
    /// (cosine by default), so its top-2 for <c>[1,0,0]</c> is 4 then 1; the scan orders by the L2 distance the statement
    /// asked for — 1 (0.1) then 2 (0.894). The ids therefore say which path answered (see <see cref="Seed"/>).
    /// </summary>
    private static void AssertAnsweredByScan(IDatabase database)
    {
        var rows = database.ExecuteQuery(
            "SELECT id FROM docs ORDER BY vec_distance_l2(embedding, '[1,0,0]') LIMIT 2");

        Assert.Equal([1L, 2L], rows.Select(row => Convert.ToInt64(row["id"])).ToArray());
    }
}
