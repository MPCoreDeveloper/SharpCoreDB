// <copyright file="ShardWriterTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Cases ported from munarium-datastore shard.rs refusals.
// </copyright>

using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Store;
using Xunit;
using static SharpCoreDB.VectorSearch.Tests.ShardTestData;

namespace SharpCoreDB.VectorSearch.Tests;

/// <summary>
/// The writer refuses what would make an artifact unopenable or unverifiable, at the moment the
/// contradiction exists rather than when a reader first trips over it.
/// </summary>
public class ShardWriterTests
{
    [Fact]
    public void Add_ADuplicateChunkId_IsRefused()
    {
        var writer = new ShardWriter().Add(Prepared("c1", [1f, 0f, 0f, 0f]));

        var ex = Assert.Throws<ArtifactException>(() => writer.Add(Prepared("c1", [0f, 1f, 0f, 0f])));

        Assert.Equal(ArtifactErrorKind.Invalid, ex.Kind);
        Assert.Contains("duplicate chunk id", ex.Message);
    }

    [Fact]
    public void Add_AChunkWhoseTextHashDoesNotDescribeItsText_IsRefused()
    {
        var writer = new ShardWriter();

        var ex = Assert.Throws<ArtifactException>(
            () => writer.Add(Prepared("c1", [1f, 0f, 0f, 0f]) with { TextSha256 = new string('a', 64) }));

        Assert.Contains("hashes to", ex.Message);
    }

    [Fact]
    public void Add_ANonNormalizedSourcePath_IsRefused()
    {
        var writer = new ShardWriter();

        var ex = Assert.Throws<ArtifactException>(
            () => writer.Add(Prepared("c1", [1f, 0f, 0f, 0f]) with { SourcePath = "../escape.md" }));

        Assert.Equal(ArtifactErrorKind.Path, ex.Kind);
    }

    [Fact]
    public void Add_ANonFiniteEmbedding_IsRefused()
    {
        var writer = new ShardWriter();

        var ex = Assert.Throws<ArtifactException>(() => writer.Add(Prepared("c1", [float.NaN, 0f, 0f, 0f])));

        Assert.Contains("non-finite", ex.Message);
    }

    [Fact]
    public void Add_EmbeddingsOfDifferentSizes_AreRefused()
    {
        var writer = new ShardWriter().Add(Prepared("c1", [1f, 0f, 0f, 0f]));

        var ex = Assert.Throws<ArtifactException>(() => writer.Add(Prepared("c2", [1f, 0f, 0f])));

        Assert.Contains("dimensions", ex.Message);
    }

    [Fact]
    public void AddProbe_ADuplicateProbeId_IsRefused()
    {
        var probe = new ArtifactProbe
        {
            Id = "p1",
            Kind = ProbeKind.Record,
            Expect = new ProbeExpectation { ChunkIds = ["c1"] },
        };
        var writer = new ShardWriter().AddProbe(probe);

        var ex = Assert.Throws<ArtifactException>(() => writer.AddProbe(probe));

        Assert.Contains("duplicate probe id", ex.Message);
    }

    [Fact]
    public void Seal_AChunkMissingItsEmbedding_IsRefused()
    {
        using var temp = new TempArtifactStore();
        (BuildSpec spec, ArtifactBuildPlan plan) = Plans(withVectors: true);
        var writer = new ShardWriter().Add(Prepared("c1", null));

        var ex = Assert.Throws<ArtifactException>(() => writer.Seal(spec, plan, temp.Store));

        Assert.Contains("no embedding", ex.Message);
    }

    [Fact]
    public void Seal_AVectorPlanWithNoDimensions_IsRefused()
    {
        using var temp = new TempArtifactStore();
        BuildSpec spec = SealingPlan.CreateBuildSpec("col-1", dimensions: null);
        ArtifactBuildPlan plan = SealingPlan.CreateBuildPlan(withVectors: true);
        var writer = new ShardWriter().Add(Prepared("c1", [1f, 0f, 0f, 0f]));

        var ex = Assert.Throws<ArtifactException>(() => writer.Seal(spec, plan, temp.Store));

        Assert.Contains("positive dimensions", ex.Message);
    }

    [Fact]
    public void Seal_APlanWhoseRecordsFormatIsNotTheCurrentOne_IsRefused()
    {
        using var temp = new TempArtifactStore();
        (BuildSpec spec, ArtifactBuildPlan plan) = Plans(withVectors: true);
        ArtifactBuildPlan custom = plan with { Records = new RecordsFormat { Format = "custom@1" } };

        var ex = Assert.Throws<ArtifactException>(() => ThreeChunkWriter().Seal(spec, custom, temp.Store));

        Assert.Equal(ArtifactErrorKind.Unsupported, ex.Kind);
    }

    [Fact]
    public void Seal_APlanThatDoesNotDeclareTheFlatFeature_IsRefused()
    {
        using var temp = new TempArtifactStore();
        (BuildSpec spec, ArtifactBuildPlan plan) = Plans(withVectors: true);
        ArtifactBuildPlan recordsOnly = plan with
        {
            Envelope = new Envelope { FormatVersion = 1, FeatureBits = [ArtifactFeatures.Records] },
        };

        var ex = Assert.Throws<ArtifactException>(() => ThreeChunkWriter().Seal(spec, recordsOnly, temp.Store));

        Assert.Contains(ArtifactFeatures.Flat, ex.Message);
    }

    [Fact]
    public void Seal_EmbeddingsWithoutAVectorPlan_AreRefused()
    {
        using var temp = new TempArtifactStore();
        (BuildSpec spec, ArtifactBuildPlan plan) = Plans(withVectors: false);
        var writer = new ShardWriter().Add(Prepared("c1", [1f, 0f, 0f, 0f]));

        var ex = Assert.Throws<ArtifactException>(() => writer.Seal(spec, plan, temp.Store));

        Assert.Contains("no vector leg", ex.Message);
    }
}
