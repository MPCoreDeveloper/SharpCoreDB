// <copyright file="DiskAnnIncrementalTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Cases ported from munarium-datastore vector_diskann.rs incremental paths.
// </copyright>

using SharpCoreDB.VectorSearch;
using SharpCoreDB.VectorSearch.Index;
using Xunit;

namespace SharpCoreDB.VectorSearch.Tests;

/// <summary>
/// M4 — an online index must not rebuild the whole graph to accept one vector. These cases pin the
/// observable contract: an insert into a built graph does not rebuild it, the new id is findable, recall
/// on the existing set survives many inserts, and a delete tombstones instead of rebuilding until the
/// tombstones actually matter.
/// </summary>
public class DiskAnnIncrementalTests
{
    private const int Dimensions = 8;

    [Fact]
    public void Add_IntoABuiltGraph_DoesNotRebuildIt_AndTheNewIdIsFindable()
    {
        using DiskAnnIndex index = Build(200);
        long builds = index.GraphBuildCount;
        Assert.True(builds > 0, "the fixture must have built the graph");

        var newVector = Vector(999);
        index.Add(999, newVector);

        Assert.Equal(builds, index.GraphBuildCount);
        Assert.Equal(999, index.Search(newVector, 1)[0].Id);
    }

    [Fact]
    public void Add_FiftyVectorsIncrementally_KeepsTheGraphAndTheRecall()
    {
        using var exact = new FlatIndex(Dimensions);
        using DiskAnnIndex index = new(DiskAnnConfig.Default(Dimensions));
        for (int i = 1; i <= 200; i++)
        {
            float[] vector = Vector(i);
            exact.Add(i, vector);
            index.Add(i, vector);
        }

        index.Search(Vector(1), 1); // build the graph
        long builds = index.GraphBuildCount;

        for (int i = 1000; i < 1050; i++)
        {
            float[] vector = Vector(i);
            exact.Add(i, vector); // the oracle must hold the same corpus, or "recall" measures the difference
            index.Add(i, vector);
        }

        Assert.Equal(builds, index.GraphBuildCount);
        Assert.Equal(250, index.Count);

        double recall = index.MeasureRecallAgainstExact(exact, k: 10, numQueries: 50);
        Assert.True(recall >= 0.85, $"incremental inserts must not collapse recall (got {recall:F3})");
    }

    [Fact]
    public void Remove_ManyRows_KeepsRecallAboveTheGate()
    {
        // Issue #963, T026: the write path deletes rows one tombstone at a time, so recall has to survive a delete storm
        // that stays below the rebuild threshold — a graph that answers the remaining rows less and less well would be a
        // worse index than the scan it replaces.
        using var exact = new FlatIndex(Dimensions);
        using DiskAnnIndex index = new(DiskAnnConfig.Default(Dimensions));
        for (int i = 1; i <= 200; i++)
        {
            float[] vector = Vector(i);
            exact.Add(i, vector);
            index.Add(i, vector);
        }

        index.Search(Vector(1), 1); // build the graph
        long builds = index.GraphBuildCount;

        for (int i = 1; i <= 40; i++)
        {
            exact.Remove(i);
            Assert.True(index.Remove(i));
        }

        Assert.Equal(builds, index.GraphBuildCount);
        Assert.Equal(160, index.Count);

        double recall = index.MeasureRecallAgainstExact(exact, k: 10, numQueries: 50);
        Assert.True(recall >= 0.85, $"deletes must not collapse recall (got {recall:F3})");
    }

    [Fact]
    public void Remove_TombstonesTheId_WithoutRebuildingForAFewDeletes()
    {
        using DiskAnnIndex index = Build(200);
        long builds = index.GraphBuildCount;

        Assert.True(index.Remove(100));

        Assert.Equal(builds, index.GraphBuildCount);
        Assert.DoesNotContain(index.Search(Vector(100), 5), hit => hit.Id == 100);
        Assert.Equal(199, index.Count);
    }

    [Fact]
    public void Remove_PastTheTombstoneThreshold_RebuildsOnceAndStillAnswers()
    {
        using DiskAnnIndex index = Build(200);
        long builds = index.GraphBuildCount;

        for (int i = 1; i <= 100; i++)
        {
            Assert.True(index.Remove(i));
        }

        IReadOnlyList<VectorSearchResult> hits = index.Search(Vector(150), 5);

        Assert.True(index.GraphBuildCount > builds, "the tombstone threshold must force a rebuild");
        Assert.DoesNotContain(hits, hit => hit.Id <= 100);
        Assert.Equal(100, index.Count);
        Assert.Contains(hits, hit => hit.Id == 150);
    }

    [Fact]
    public void Compact_RemovesTombstonesAndKeepsEveryLiveVector()
    {
        using DiskAnnIndex index = Build(100);
        for (int i = 1; i <= 40; i++)
        {
            Assert.True(index.Remove(i));
        }

        Assert.Equal(40, index.TombstoneCount);

        int removed = index.Compact();

        Assert.Equal(40, removed);
        Assert.Equal(0, index.TombstoneCount);
        Assert.Equal(60, index.Count);

        // Every surviving id still answers with its own vector, and a removed id never comes back.
        foreach (int id in new[] { 41, 60, 100 })
        {
            Assert.Equal(id, index.Search(Vector(id), 1)[0].Id);
        }

        Assert.DoesNotContain(index.Search(Vector(1), 5), hit => hit.Id <= 40);
    }

    [Fact]
    public void Compact_OnACleanIndex_DoesNothing()
    {
        using DiskAnnIndex index = Build(20);

        Assert.Equal(0, index.Compact());
        Assert.Equal(20, index.Count);
    }

    [Fact]
    public void Remove_PastTheSecondThreshold_CompactsTheStorageAutomatically()
    {
        using DiskAnnIndex index = Build(300);
        int threshold = Math.Max(64, 300 / 10);

        for (int i = 1; i <= 2 * threshold + 2; i++)
        {
            Assert.True(index.Remove(i));
        }

        Assert.True(index.TombstoneCount <= 1, $"storage should have been compacted (found {index.TombstoneCount} tombstones)");
        Assert.Equal(300 - (2 * threshold + 2), index.Count);
        Assert.Contains(index.Search(Vector(250), 5), hit => hit.Id == 250);
    }

    [Fact]
    public void Add_TheSameIdTwice_StillUpdatesInPlace()
    {
        using DiskAnnIndex index = Build(50);
        int count = index.Count;

        index.Add(10, Vector(9999));

        Assert.Equal(count, index.Count);
        Assert.Equal(10, index.Search(Vector(9999), 1)[0].Id);
    }

    private static DiskAnnIndex Build(int count)
    {
        var index = new DiskAnnIndex(DiskAnnConfig.Default(Dimensions));
        for (int i = 1; i <= count; i++)
        {
            index.Add(i, Vector(i));
        }

        index.Search(Vector(1), 1); // force the lazy build
        return index;
    }

    private static float[] Vector(int seed)
    {
        var vector = new float[Dimensions];
        for (int d = 0; d < Dimensions; d++)
        {
            vector[d] = MathF.Sin((seed * (d + 1)) * 0.37f);
        }

        return vector;
    }
}
