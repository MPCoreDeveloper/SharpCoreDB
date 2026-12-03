// <copyright file="ShardRoundTripTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Cases ported from munarium-datastore round_trip.rs.
// </copyright>

using System.Buffers.Binary;
using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Records;
using SharpCoreDB.VectorSearch.Store;
using Xunit;
using static SharpCoreDB.VectorSearch.Tests.ShardTestData;

namespace SharpCoreDB.VectorSearch.Tests;

/// <summary>
/// Milestone M2 — the seal → publish → open → verify → query contract, with no database or server in
/// the loop: a byte-identical rebuild converges, a tampered component is refused by name, a declared
/// size is bounded before allocation, and an open pin keeps answering after a newer generation.
/// </summary>
public class ShardRoundTripTests
{

    [Fact]
    public void Seal_ThenOpen_RoundTripsRecordsAndAnswersAVectorQuery()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = RebuildArtifact(temp.Store);

        using OpenShard shard = OpenShard.Open(temp.Store, sealedArtifact.ArtifactId);

        Assert.Equal(3, shard.Count);
        Assert.Equal(["c1", "c2", "c3"], shard.Records.Select(static record => record.ChunkId).ToArray());
        Assert.Equal("body of c2", shard.Record("c2")!.Text);
        Assert.Equal(ShardWriter.HashText("body of c1"), shard.Record("c1")!.TextSha256);
        Assert.Equal(sealedArtifact.IndexVersionId, shard.IndexVersionId);
        Assert.True(shard.HasVectorLeg);

        IReadOnlyList<ShardCandidate> hits = shard.VectorCandidates([0f, 1f, 0f, 0f], 1);
        Assert.Equal("c2", hits[0].ChunkId);
        Assert.True(hits[0].Distance < 0.001f, $"nearest should be the identical row (got {hits[0].Distance})");
    }

    [Fact]
    public void Seal_SameContentTwice_ProducesTheSameIdAndByteIdenticalComponents()
    {
        using var first = new TempArtifactStore();
        using var second = new TempArtifactStore();

        SealedArtifact one = RebuildArtifact(first.Store);
        SealedArtifact two = RebuildArtifact(second.Store);

        Assert.Equal(one.ArtifactId, two.ArtifactId);
        Assert.Equal(one.ManifestBytes(), two.ManifestBytes());
        foreach (string path in one.Components)
        {
            Assert.Equal(first.Store.GetComponent(path), second.Store.GetComponent(path));
        }
    }

    [Fact]
    public void Seal_ChangedText_KeepsTheLogicalIdAndChangesTheArtifactId()
    {
        using var one = new TempArtifactStore();
        using var two = new TempArtifactStore();

        SealedArtifact first = RebuildArtifact(one.Store, "body of ");
        SealedArtifact second = RebuildArtifact(two.Store, "edited body of ");

        Assert.Equal(first.IndexVersionId, second.IndexVersionId);
        Assert.NotEqual(first.ArtifactId, second.ArtifactId);
    }

    [Fact]
    public void Open_WithoutAPublishedManifest_IsRefusedAsIntegrity()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedOnly = SealOnly(temp.Store);

        var ex = Assert.Throws<ArtifactException>(() => OpenShard.Open(temp.Store, sealedOnly.ArtifactId));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
        Assert.Contains(ArtifactComponentPaths.Manifest, ex.Message);
    }

    [Fact]
    public void Open_TheSealedSpecAndPlan_ReproduceTheManifestIdentities()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = RebuildArtifact(temp.Store);

        using OpenShard shard = OpenShard.Open(temp.Store, sealedArtifact.ArtifactId);

        Assert.Equal(sealedArtifact.Manifest.BuildSpecSha256, shard.Manifest.BuildSpecSha256);
        Assert.Equal(shard.BuildSpec.IndexVersionId(), shard.IndexVersionId);
        Assert.Equal(shard.BuildPlan.PlanSha256(), shard.Manifest.ArtifactPlanSha256);
        Assert.Equal(ChunkRecords.CurrentFormat, shard.BuildPlan.Records.Format);
    }

    [Fact]
    public void Open_TamperedRecordsComponent_IsRefusedNamingTheComponent()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = RebuildArtifact(temp.Store);
        FlipOneByte(temp.Store, ArtifactComponentPaths.RecordsBody);

        var ex = Assert.Throws<ArtifactException>(() => OpenShard.Open(temp.Store, sealedArtifact.ArtifactId));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
        Assert.Contains(ArtifactComponentPaths.RecordsBody, ex.Message);
    }

    [Fact]
    public void Open_TamperedVectorComponent_IsRefusedNamingTheComponent()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = RebuildArtifact(temp.Store);
        FlipOneByte(temp.Store, ArtifactComponentPaths.FlatVector);

        var ex = Assert.Throws<ArtifactException>(() => OpenShard.Open(temp.Store, sealedArtifact.ArtifactId));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
        Assert.Contains(ArtifactComponentPaths.FlatVector, ex.Message);
    }

    [Fact]
    public void Open_TamperedManifestBytes_AreRefused()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = RebuildArtifact(temp.Store);
        FlipOneByte(temp.Store, ArtifactComponentPaths.Manifest);

        var ex = Assert.Throws<ArtifactException>(() => OpenShard.Open(temp.Store, sealedArtifact.ArtifactId));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
        Assert.Contains("manifest bytes hash to", ex.Message);
    }

    [Fact]
    public void Open_AMissingRequiredComponent_IsRefusedAsIntegrity()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = RebuildArtifact(temp.Store);
        File.Delete(Path.Combine(temp.Dir, "records", "chunks.idx"));

        var ex = Assert.Throws<ArtifactException>(() => OpenShard.Open(temp.Store, sealedArtifact.ArtifactId));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
        Assert.Contains("is missing", ex.Message);
    }

    [Fact]
    public void Open_DeclaredRowCountNearInt64Max_IsRefusedAsLimitBeforeAllocation()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = RebuildArtifact(temp.Store);

        // A hostile artifact whose hashes all match: the vector component is rewritten and the manifest
        // is republished over it, so the only thing wrong is a declared count that would reserve the heap.
        byte[] vector = temp.Store.GetComponent(ArtifactComponentPaths.FlatVector);
        BinaryPrimitives.WriteInt64LittleEndian(vector.AsSpan(16), long.MaxValue);
        temp.Store.PutComponent(ArtifactComponentPaths.FlatVector, vector);
        ArtifactManifest crafted = ReplaceComponent(temp.Store, sealedArtifact.Manifest, ArtifactComponentPaths.FlatVector, vector);

        var ex = Assert.Throws<ArtifactException>(() => OpenShard.Open(temp.Store, crafted.ArtifactId));

        Assert.Equal(ArtifactErrorKind.Limit, ex.Kind);
        Assert.Contains("limit is", ex.Message);
    }

    [Fact]
    public void Open_ManifestCountsThatDisagreeWithContent_AreRefused()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = RebuildArtifact(temp.Store);

        ArtifactManifest lying = (sealedArtifact.Manifest with
        {
            Counts = sealedArtifact.Manifest.Counts with { Chunks = sealedArtifact.Manifest.Counts.Chunks + 1 },
        }).WithComputedIds();
        temp.Store.PutComponent(ArtifactComponentPaths.Manifest, lying.CanonicalBytes());

        var ex = Assert.Throws<ArtifactException>(() => OpenShard.Open(temp.Store, lying.ArtifactId));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
        Assert.Contains("the records component holds", ex.Message);
    }

    [Fact]
    public void Open_ADeclaredChunkCountOverTheLimit_IsRefusedAsLimit()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = RebuildArtifact(temp.Store);

        var ex = Assert.Throws<ArtifactException>(
            () => OpenShard.Open(temp.Store, sealedArtifact.ArtifactId, limits: new ArtifactLimits { MaxChunks = 2 }));

        Assert.Equal(ArtifactErrorKind.Limit, ex.Kind);
        Assert.Contains("chunks", ex.Message);
    }

    [Fact]
    public void Open_AReaderWithoutTheFlatFeature_IsRefusedBeforeAComponentIsFetched()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = RebuildArtifact(temp.Store);

        // The records body is removed: if the capability check did not run first, this would surface as
        // Integrity ("component missing") instead of Unsupported.
        File.Delete(Path.Combine(temp.Dir, "records", "chunks.bin"));

        var capabilities = new ReaderCapabilities
        {
            FormatMin = 1,
            FormatMax = 1,
            Features = new HashSet<string>(StringComparer.Ordinal)
            {
                ArtifactFeatures.Records,
                ArtifactFeatures.InMemory,
                ArtifactFeatures.Hnsw,
            },
        };

        var ex = Assert.Throws<ArtifactException>(
            () => OpenShard.Open(temp.Store, sealedArtifact.ArtifactId, capabilities));

        Assert.Equal(ArtifactErrorKind.Unsupported, ex.Kind);
        Assert.Contains(ArtifactFeatures.Flat, ex.Message);
    }

    [Fact]
    public void Open_AForeignArtifactId_IsRefused()
    {
        using var temp = new TempArtifactStore();
        RebuildArtifact(temp.Store);

        var ex = Assert.Throws<ArtifactException>(
            () => OpenShard.Open(temp.Store, new string('a', 64)));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
    }
}
