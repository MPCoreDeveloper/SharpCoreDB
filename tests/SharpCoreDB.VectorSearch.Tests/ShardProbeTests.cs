// <copyright file="ShardProbeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Cases ported from munarium-datastore round_trip.rs probes.
// </copyright>

using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Store;
using Xunit;
using static SharpCoreDB.VectorSearch.Tests.ShardTestData;

namespace SharpCoreDB.VectorSearch.Tests;

/// <summary>
/// A checksum match is not proof an index answers: these cases pin that an artifact which does not
/// answer its own probes is refused, that a probe kind this reader cannot run is Unsupported rather
/// than a silent pass, and that an already-open shard survives a newer generation being published.
/// </summary>
public class ShardProbeTests
{
    [Fact]
    public void RecordProbe_ThatResolvesItsChunks_OpensAndAnswers()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = SealWithProbes(
            temp.Store,
            new ArtifactProbe
            {
                Id = "p1",
                Kind = ProbeKind.Record,
                Expect = new ProbeExpectation { ChunkIds = ["c1", "c2"] },
            });

        using OpenShard shard = OpenShard.Open(temp.Store, sealedArtifact.ArtifactId);

        ProbeResult result = Assert.Single(shard.RunProbes());
        Assert.True(result.Ok, result.Detail);
        Assert.Equal("p1", result.ProbeId);
    }

    [Fact]
    public void RecordProbe_ExpectingAMissingChunk_RefusesTheArtifactAsIntegrity()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = SealWithProbes(
            temp.Store,
            new ArtifactProbe
            {
                Id = "p1",
                Kind = ProbeKind.Record,
                Expect = new ProbeExpectation { ChunkIds = ["c1", "nope"] },
            });

        var ex = Assert.Throws<ArtifactException>(() => OpenShard.Open(temp.Store, sealedArtifact.ArtifactId));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
        Assert.Contains("nope", ex.Message);
    }

    [Fact]
    public void RecordProbe_WithAWrongResultHash_RefusesTheArtifactAsIntegrity()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = SealWithProbes(
            temp.Store,
            new ArtifactProbe
            {
                Id = "p1",
                Kind = ProbeKind.Record,
                Expect = new ProbeExpectation { ChunkIds = ["c1"], ResultSha256 = new string('a', 64) },
            });

        var ex = Assert.Throws<ArtifactException>(() => OpenShard.Open(temp.Store, sealedArtifact.ArtifactId));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
        Assert.Contains("hash to", ex.Message);
    }

    [Fact]
    public void VectorProbe_WithTheExpectedNearestChunk_Opens()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = SealWithProbes(
            temp.Store,
            new ArtifactProbe
            {
                Id = "v1",
                Kind = ProbeKind.Vector,
                Query = "[0, 1, 0, 0]",
                Expect = new ProbeExpectation { ChunkIds = ["c2"] },
            });

        using OpenShard shard = OpenShard.Open(temp.Store, sealedArtifact.ArtifactId);

        Assert.True(Assert.Single(shard.RunProbes()).Ok);
    }

    [Fact]
    public void VectorProbe_WithAWrongExpectation_RefusesTheArtifactAsIntegrity()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = SealWithProbes(
            temp.Store,
            new ArtifactProbe
            {
                Id = "v1",
                Kind = ProbeKind.Vector,
                Query = "[0, 1, 0, 0]",
                Expect = new ProbeExpectation { ChunkIds = ["c1"] },
            });

        var ex = Assert.Throws<ArtifactException>(() => OpenShard.Open(temp.Store, sealedArtifact.ArtifactId));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
        Assert.Contains("v1", ex.Message);
    }

    [Fact]
    public void LexicalProbe_IsUnsupportedRatherThanSilentlyPassing()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = SealWithProbes(
            temp.Store,
            new ArtifactProbe
            {
                Id = "l1",
                Kind = ProbeKind.Lexical,
                Query = "alpha",
                Expect = new ProbeExpectation { ChunkIds = ["c1"] },
            });

        var ex = Assert.Throws<ArtifactException>(() => OpenShard.Open(temp.Store, sealedArtifact.ArtifactId));

        Assert.Equal(ArtifactErrorKind.Unsupported, ex.Kind);
        Assert.Contains("lexical", ex.Message);
    }

    [Fact]
    public void Open_AnEarlierGeneration_KeepsAnsweringAfterANewOneIsPublished()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact first = RebuildArtifact(temp.Store, "first generation of ");
        using OpenShard shard = OpenShard.Open(temp.Store, first.ArtifactId);

        SealedArtifact second = RebuildArtifact(temp.Store, "second generation of ");

        Assert.NotEqual(first.ArtifactId, second.ArtifactId);
        Assert.Equal(first.ArtifactId, shard.ArtifactId);
        Assert.Equal("first generation of c1", shard.Record("c1")!.Text);
        Assert.Equal("c2", shard.VectorCandidates([0f, 1f, 0f, 0f], 1)[0].ChunkId);

        using var reopened = OpenShard.Open(temp.Store, second.ArtifactId);
        Assert.Equal("second generation of c1", reopened.Record("c1")!.Text);
    }

    [Fact]
    public void RecordsOnlyShard_RoundTripsWithoutAVectorLeg()
    {
        using var temp = new TempArtifactStore();
        (BuildSpec spec, ArtifactBuildPlan plan) = Plans(withVectors: false);
        var writer = new ShardWriter()
            .Add(Prepared("c1", null))
            .Add(Prepared("c2", null));
        SealedArtifact sealedArtifact = writer.Seal(spec, plan, temp.Store);
        sealedArtifact.PublishManifest(temp.Store);

        using OpenShard shard = OpenShard.Open(temp.Store, sealedArtifact.ArtifactId);

        Assert.False(shard.HasVectorLeg);
        Assert.Equal(2, shard.Count);
        Assert.Null(shard.Manifest.Counts.Vectors);
        Assert.DoesNotContain(
            shard.Manifest.Components,
            component => component.Path == ArtifactComponentPaths.FlatVector);

        var ex = Assert.Throws<ArtifactException>(() => shard.VectorCandidates([1f, 0f, 0f, 0f], 1));
        Assert.Equal(ArtifactErrorKind.Unsupported, ex.Kind);
    }

    private static SealedArtifact SealWithProbes(LocalFileStore store, params ArtifactProbe[] probes)
    {
        (BuildSpec spec, ArtifactBuildPlan plan) = Plans(withVectors: true);
        ShardWriter writer = ThreeChunkWriter();
        foreach (ArtifactProbe probe in probes)
        {
            writer.AddProbe(probe);
        }

        SealedArtifact sealedArtifact = writer.Seal(spec, plan, store);
        sealedArtifact.PublishManifest(store);
        return sealedArtifact;
    }
}
