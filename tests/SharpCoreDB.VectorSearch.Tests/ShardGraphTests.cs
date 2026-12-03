// <copyright file="ShardGraphTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore shard.rs vector component.
// </copyright>

using SharpCoreDB.VectorSearch;
using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Index;
using SharpCoreDB.VectorSearch.Store;
using Xunit;
using static SharpCoreDB.VectorSearch.Tests.ShardTestData;

namespace SharpCoreDB.VectorSearch.Tests;

/// <summary>
/// M5 — a sealed artifact can carry a <b>prebuilt graph</b> (HNSW or DiskANN) instead of the exact flat
/// oracle: the vectors and their adjacency travel with the artifact, the opener verifies them like any
/// other component, and the engine is reconstructed from the bytes rather than rebuilt.
/// </summary>
public class ShardGraphTests
{
    private const int Dimensions = 4;

    [Fact]
    public void Seal_WithASealedDiskAnnGraph_RoundTripsAndAnswersAVectorQuery()
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(Dimensions));
        index.Add(0, [1f, 0f, 0f, 0f]);
        index.Add(1, [0f, 1f, 0f, 0f]);
        index.Add(2, [0f, 0f, 1f, 0f]);
        byte[] graph = index.ToGraphBytes();

        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = SealGraphShard(
            temp.Store,
            DiskAnnIndex.EngineId,
            DiskAnnIndex.EngineRevision,
            graph);

        using OpenShard shard = OpenShard.Open(temp.Store, sealedArtifact.ArtifactId);

        Assert.True(shard.HasVectorLeg);
        Assert.Equal(VectorIndexType.DiskAnn, shard.Manifest.IndexType);
        Assert.Contains(ArtifactFeatures.DiskAnn, shard.Manifest.Reader.RequiredFeatures);
        Assert.Contains(shard.Manifest.Components, component => component.Path == ArtifactComponentPaths.GraphVector);
        Assert.DoesNotContain(shard.Manifest.Components, component => component.Path == ArtifactComponentPaths.FlatVector);

        IReadOnlyList<ShardCandidate> hits = shard.VectorCandidates([0f, 1f, 0f, 0f], 1);
        Assert.Equal("c2", hits[0].ChunkId);
    }

    [Fact]
    public void Seal_WithASealedHnswGraph_RoundTripsAndAnswersAVectorQuery()
    {
        using var index = new HnswIndex(HnswConfig.Default(Dimensions), seed: 3);
        index.Add(0, [1f, 0f, 0f, 0f]);
        index.Add(1, [0f, 1f, 0f, 0f]);
        index.Add(2, [0f, 0f, 1f, 0f]);
        byte[] graph = HnswPersistence.Serialize(index);

        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = SealGraphShard(
            temp.Store,
            HnswIndex.EngineId,
            HnswIndex.EngineRevision,
            graph);

        using OpenShard shard = OpenShard.Open(temp.Store, sealedArtifact.ArtifactId);

        Assert.Equal(VectorIndexType.Hnsw, shard.Manifest.IndexType);
        Assert.Contains(ArtifactFeatures.Hnsw, shard.Manifest.Reader.RequiredFeatures);
        Assert.Equal("c2", shard.VectorCandidates([0f, 1f, 0f, 0f], 1)[0].ChunkId);
    }

    [Fact]
    public void Seal_AGraphWhoseEngineDoesNotMatchThePlan_IsRefused()
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(Dimensions));
        index.Add(0, [1f, 0f, 0f, 0f]);
        byte[] graph = index.ToGraphBytes();

        using var temp = new TempArtifactStore();
        BuildSpec spec = SealingPlan.CreateBuildSpec("col-1", Dimensions);
        ArtifactBuildPlan plan = SealingPlan.CreateBuildPlan(
            withVectors: true,
            vectorEngineId: HnswIndex.EngineId,
            vectorEngineRevision: HnswIndex.EngineRevision);

        var writer = new ShardWriter().Add(Prepared("c1", null));
        writer.AddVectorGraph(new SealedVectorGraph
        {
            EngineId = DiskAnnIndex.EngineId,
            Bytes = graph,
            Count = 1,
            Dimensions = Dimensions,
        });

        var ex = Assert.Throws<ArtifactException>(() => writer.Seal(spec, plan, temp.Store));

        Assert.Contains("does not match", ex.Message);
    }

    [Fact]
    public void Seal_AGraphShardWhoseChunksCarryEmbeddings_IsRefused()
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(Dimensions));
        index.Add(0, [1f, 0f, 0f, 0f]);
        byte[] graph = index.ToGraphBytes();

        using var temp = new TempArtifactStore();
        BuildSpec spec = SealingPlan.CreateBuildSpec("col-1", Dimensions);
        ArtifactBuildPlan plan = SealingPlan.CreateBuildPlan(
            withVectors: true,
            vectorEngineId: DiskAnnIndex.EngineId,
            vectorEngineRevision: DiskAnnIndex.EngineRevision);

        // The fixture chunk carries an embedding, which a graph shard must not silently ignore.
        var writer = new ShardWriter().Add(Prepared("c1", [1f, 0f, 0f, 0f]));
        writer.AddVectorGraph(new SealedVectorGraph
        {
            EngineId = DiskAnnIndex.EngineId,
            Bytes = graph,
            Count = 1,
            Dimensions = Dimensions,
        });

        var ex = Assert.Throws<ArtifactException>(() => writer.Seal(spec, plan, temp.Store));

        Assert.Contains("keeps its vectors", ex.Message);
    }

    [Fact]
    public void Open_ATamperedGraphComponent_IsRefusedAsIntegrity()
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(Dimensions));
        index.Add(0, [1f, 0f, 0f, 0f]);
        index.Add(1, [0f, 1f, 0f, 0f]);
        byte[] graph = index.ToGraphBytes();

        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = SealGraphShard(
            temp.Store,
            DiskAnnIndex.EngineId,
            DiskAnnIndex.EngineRevision,
            graph);

        FlipOneByte(temp.Store, ArtifactComponentPaths.GraphVector);

        var ex = Assert.Throws<ArtifactException>(() => OpenShard.Open(temp.Store, sealedArtifact.ArtifactId));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
        Assert.Contains(ArtifactComponentPaths.GraphVector, ex.Message);
    }

    private static SealedArtifact SealGraphShard(
        LocalFileStore store,
        string engineId,
        string engineRevision,
        byte[] graph)
    {
        BuildSpec spec = SealingPlan.CreateBuildSpec("col-1", Dimensions);
        ArtifactBuildPlan plan = SealingPlan.CreateBuildPlan(
            withVectors: true,
            vectorEngineId: engineId,
            vectorEngineRevision: engineRevision);

        var writer = new ShardWriter()
            .Add(Prepared("c1", null))
            .Add(Prepared("c2", null))
            .Add(Prepared("c3", null));

        writer.AddVectorGraph(new SealedVectorGraph
        {
            EngineId = engineId,
            Bytes = graph,
            Count = 3,
            Dimensions = Dimensions,
        });

        SealedArtifact sealedArtifact = writer.Seal(spec, plan, store);
        sealedArtifact.PublishManifest(store);
        return sealedArtifact;
    }
}
