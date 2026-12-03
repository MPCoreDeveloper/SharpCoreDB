// <copyright file="ShardLexicalTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore shard.rs lexical component.
// </copyright>

using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Store;
using Xunit;
using static SharpCoreDB.VectorSearch.Tests.ShardTestData;

namespace SharpCoreDB.VectorSearch.Tests;

/// <summary>
/// The sealed lexical leg: the writer seals the component opaquely, the opener verifies it like any
/// other component, and it becomes searchable only when the caller supplies a reader — the artifact
/// layer itself never learns the lexical format.
/// </summary>
public class ShardLexicalTests
{
    [Fact]
    public void Seal_WithALexicalComponent_RoundTripsAndAnswersALexicalQuery()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = SealWithLexical(temp.Store, probes: null);

        using OpenShard shard = OpenShard.Open(
            temp.Store,
            sealedArtifact.ArtifactId,
            lexicalFactory: _ => new FakeLexicalReader(3, ("boston", 1)));

        Assert.True(shard.HasLexicalLeg);
        Assert.Equal(7, shard.Manifest.Counts.Terms);
        Assert.Contains(shard.Manifest.Components, component => component.Path == ArtifactComponentPaths.Lexical);

        IReadOnlyList<LexicalShardCandidate> hits = shard.LexicalCandidates("boston", 1);
        Assert.Equal("c2", hits[0].ChunkId);
        Assert.Equal(1, hits[0].DocumentId);
    }

    [Fact]
    public void Open_WithoutALexicalReader_RefusesALexicalQueryAsUnsupported()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = SealWithLexical(temp.Store, probes: null);

        using OpenShard shard = OpenShard.Open(temp.Store, sealedArtifact.ArtifactId);

        Assert.False(shard.HasLexicalLeg);
        var ex = Assert.Throws<ArtifactException>(() => shard.LexicalCandidates("boston", 1));
        Assert.Equal(ArtifactErrorKind.Unsupported, ex.Kind);
    }

    [Fact]
    public void Open_ExecutesASealedLexicalProbe_WhenAReaderIsLoaded()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = SealWithLexical(temp.Store, probes: [LexicalProbe()]);

        using OpenShard shard = OpenShard.Open(
            temp.Store,
            sealedArtifact.ArtifactId,
            lexicalFactory: _ => new FakeLexicalReader(3, ("boston", 1)));

        ProbeResult result = Assert.Single(shard.RunProbes());
        Assert.True(result.Ok, result.Detail);
    }

    [Fact]
    public void Open_ALexicalProbeWithoutAReader_IsUnsupported()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = SealWithLexical(temp.Store, probes: [LexicalProbe()]);

        var ex = Assert.Throws<ArtifactException>(() => OpenShard.Open(temp.Store, sealedArtifact.ArtifactId));

        Assert.Equal(ArtifactErrorKind.Unsupported, ex.Kind);
    }

    [Fact]
    public void Open_ALexicalComponentThatDoesNotLoad_IsIntegrity()
    {
        using var temp = new TempArtifactStore();
        SealedArtifact sealedArtifact = SealWithLexical(temp.Store, probes: null);

        var ex = Assert.Throws<ArtifactException>(() => OpenShard.Open(
            temp.Store,
            sealedArtifact.ArtifactId,
            lexicalFactory: _ => throw new InvalidDataException("not a lexical component")));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
        Assert.Contains("does not load", ex.Message);
    }

    [Fact]
    public void Seal_APlanWithALexicalEngineAndNoComponent_IsRefused()
    {
        using var temp = new TempArtifactStore();
        (BuildSpec spec, ArtifactBuildPlan plan) = (
            SealingPlan.CreateBuildSpec("col-1", Dimensions),
            SealingPlan.CreateBuildPlan(withVectors: true, withLexical: true));

        var ex = Assert.Throws<ArtifactException>(() => ThreeChunkWriter().Seal(spec, plan, temp.Store));

        Assert.Contains("no lexical component", ex.Message);
    }

    [Fact]
    public void Seal_ALexicalComponentWithoutThePlan_IsRefused()
    {
        using var temp = new TempArtifactStore();
        (BuildSpec spec, ArtifactBuildPlan plan) = Plans(withVectors: true);

        var ex = Assert.Throws<ArtifactException>(() => ThreeChunkWriter()
            .AddLexical(new LexicalComponent { Bytes = [1, 2, 3], Documents = 3, Terms = 7 })
            .Seal(spec, plan, temp.Store));

        Assert.Contains("declares no lexical engine", ex.Message);
    }

    [Fact]
    public void AddLexical_Twice_IsRefused()
    {
        var writer = ThreeChunkWriter()
            .AddLexical(new LexicalComponent { Bytes = [1, 2, 3], Documents = 3, Terms = 7 });

        var ex = Assert.Throws<ArtifactException>(
            () => writer.AddLexical(new LexicalComponent { Bytes = [4, 5, 6], Documents = 3, Terms = 7 }));

        Assert.Contains("already added", ex.Message);
    }

    private static ArtifactProbe LexicalProbe() => new()
    {
        Id = "l1",
        Kind = ProbeKind.Lexical,
        Query = "boston",
        Expect = new ProbeExpectation { ChunkIds = ["c2"] },
    };

    private static SealedArtifact SealWithLexical(LocalFileStore store, ArtifactProbe[]? probes)
    {
        (BuildSpec spec, ArtifactBuildPlan plan) = (
            SealingPlan.CreateBuildSpec("col-1", Dimensions),
            SealingPlan.CreateBuildPlan(withVectors: true, withLexical: true));

        ShardWriter writer = ThreeChunkWriter()
            .AddLexical(new LexicalComponent { Bytes = "opaque-lexical-bytes"u8.ToArray(), Documents = 3, Terms = 7 });

        foreach (ArtifactProbe probe in probes ?? [])
        {
            writer.AddProbe(probe);
        }

        SealedArtifact sealedArtifact = writer.Seal(spec, plan, store);
        sealedArtifact.PublishManifest(store);
        return sealedArtifact;
    }

    /// <summary>A stand-in reader: the artifact layer must work with any implementation.</summary>
    private sealed class FakeLexicalReader(int documents, params (string Query, long Document)[] hits)
        : ILexicalComponentReader
    {
        public int DocumentCount => documents;

        public IReadOnlyList<LexicalCandidate> Search(string query, int k)
        {
            var candidates = new List<LexicalCandidate>();
            foreach ((string text, long document) in hits)
            {
                if (string.Equals(text, query, StringComparison.Ordinal) && candidates.Count < k)
                {
                    candidates.Add(new LexicalCandidate(document, 1.0f));
                }
            }

            return candidates;
        }
    }
}
