// <copyright file="ManifestV2Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Index;
using Xunit;

namespace SharpCoreDB.VectorSearch.Tests;

/// <summary>
/// The manifest-v2 transition: a logical <c>idx2-</c> identity derived from the build spec, a
/// physical artifact id that covers the build plan, and a manifest that carries engines, counts,
/// reader range and probes.
/// </summary>
public class ManifestV2Tests
{
    private static float[] Vector(int dimensions, float seed = 0.1f)
    {
        var vector = new float[dimensions];
        for (int i = 0; i < dimensions; i++)
        {
            vector[i] = seed * (i + 1);
        }

        return vector;
    }

    [Fact]
    public void Manifest_HasLogicalAndPhysicalIdentities()
    {
        using var index = new FlatIndex(4);
        index.Add(1, Vector(4));

        ArtifactManifest manifest = index.Manifest;

        Assert.Equal(2, manifest.ManifestVersion);
        Assert.StartsWith("idx2-", manifest.IndexVersionId, StringComparison.Ordinal);
        Assert.Equal("idx2-" + manifest.BuildSpecSha256, manifest.IndexVersionId, StringComparer.Ordinal);
        Assert.Equal(64, manifest.BuildSpecSha256.Length);
        Assert.Equal(64, manifest.ArtifactPlanSha256.Length);
        Assert.Equal(64, manifest.ArtifactId.Length);
        Assert.Equal(1, manifest.Counts.Vectors);
        Assert.Equal(4, manifest.Counts.Dimensions);
        Assert.Contains(manifest.Engines, e => e.EngineId == FlatIndex.EngineId && e.Role == EngineRole.Vector);
        Assert.Contains(ArtifactFeatures.InMemory, manifest.Reader.RequiredFeatures);
        Assert.Contains(FlatIndex.FeatureBit, manifest.Reader.RequiredFeatures);
    }

    [Fact]
    public void SameLogicalIndex_AcrossEngines_SharesIndexVersionIdButNotArtifactId()
    {
        using var flat = new FlatIndex(8);
        using var hnsw = new HnswIndex(HnswConfig.Default(8), seed: 3);
        flat.Add(1, Vector(8));
        hnsw.Add(1, Vector(8));

        Assert.Equal(flat.Manifest.IndexVersionId, hnsw.Manifest.IndexVersionId, StringComparer.Ordinal);
        Assert.NotEqual(flat.Manifest.ArtifactId, hnsw.Manifest.ArtifactId, StringComparer.Ordinal);
    }

    [Fact]
    public void PhysicalKnob_ChangesArtifactIdButNotIndexVersionId()
    {
        using var narrow = new HnswIndex(new HnswConfig { Dimensions = 4, M = 8, EfConstruction = 50 }, seed: 3);
        using var wide = new HnswIndex(new HnswConfig { Dimensions = 4, M = 32, EfConstruction = 400 }, seed: 3);
        narrow.Add(1, Vector(4));
        wide.Add(1, Vector(4));

        Assert.Equal(narrow.Manifest.IndexVersionId, wide.Manifest.IndexVersionId, StringComparer.Ordinal);
        Assert.NotEqual(narrow.Manifest.ArtifactId, wide.Manifest.ArtifactId, StringComparer.Ordinal);
    }

    [Fact]
    public void LogicalDimension_ChangesBothIdentities()
    {
        using var four = new FlatIndex(4);
        using var eight = new FlatIndex(8);
        four.Add(1, Vector(4));
        eight.Add(1, Vector(8));

        Assert.NotEqual(four.Manifest.IndexVersionId, eight.Manifest.IndexVersionId, StringComparer.Ordinal);
        Assert.NotEqual(four.Manifest.ArtifactId, eight.Manifest.ArtifactId, StringComparer.Ordinal);
    }

    [Theory]
    [InlineData(VectorIndexType.Flat)]
    [InlineData(VectorIndexType.Hnsw)]
    [InlineData(VectorIndexType.DiskAnn)]
    public void Manifest_Cache_IsInvalidatedByAdd(VectorIndexType type)
    {
        using IVectorIndex index = type switch
        {
            VectorIndexType.Flat => new FlatIndex(4),
            VectorIndexType.Hnsw => new HnswIndex(HnswConfig.Default(4), seed: 3),
            VectorIndexType.DiskAnn => new DiskAnnIndex(DiskAnnConfig.Default(4)),
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
        var verifiable = (IVerifiableIndex)index;

        index.Add(1, Vector(4));
        long firstCount = verifiable.Manifest.Count;

        index.Add(2, Vector(4, seed: 0.2f));

        Assert.Equal(firstCount + 1, verifiable.Manifest.Count);
        Assert.Equal(firstCount + 1, verifiable.Manifest.Counts.Vectors);
    }

    [Fact]
    public void ArtifactProbe_WithNoExpectedChunks_IsRefused()
    {
        var probe = new ArtifactProbe { Id = "p1", Kind = ProbeKind.Record };

        Assert.Throws<ArtifactException>(probe.Validate);
    }

    [Fact]
    public void ValidateManifest_EnforcesCountsAndRequiredFeatures()
    {
        using (var index = new FlatIndex(4))
        {
            index.Add(1, Vector(4));
            ArtifactVerifier.ValidateManifest(index.Manifest, ArtifactLimits.Default, ReaderCapabilities.V1());
        }

        var tooMany = new ArtifactManifest
        {
            ManifestVersion = 2,
            Components = [new ArtifactComponent { Path = "records/chunks.bin", Sha256 = new string('a', 64) }],
            Count = 10,
            Dimensions = 4,
            Counts = new ArtifactCounts { Chunks = 10, Documents = 1, Terms = 0, Vectors = 10, Dimensions = 4 },
        };
        var limit = Assert.Throws<ArtifactException>(
            () => ArtifactVerifier.ValidateManifest(tooMany, new ArtifactLimits { MaxChunks = 5 }, ReaderCapabilities.V1()));
        Assert.Equal(ArtifactErrorKind.Limit, limit.Kind);

        var contradictory = tooMany with
        {
            Counts = new ArtifactCounts { Chunks = 1, Documents = 1, Terms = 0, Vectors = 1 },
        };
        var invalid = Assert.Throws<ArtifactException>(
            () => ArtifactVerifier.ValidateManifest(contradictory, ArtifactLimits.Default, ReaderCapabilities.V1()));
        Assert.Equal(ArtifactErrorKind.Invalid, invalid.Kind);

        var countDrift = tooMany with
        {
            Counts = new ArtifactCounts { Chunks = 10, Documents = 1, Terms = 0, Vectors = 2, Dimensions = 4 },
        };
        var drift = Assert.Throws<ArtifactException>(
            () => ArtifactVerifier.ValidateManifest(countDrift, ArtifactLimits.Default, ReaderCapabilities.V1()));
        Assert.Equal(ArtifactErrorKind.Invalid, drift.Kind);

        var needsUnknown = tooMany with
        {
            Reader = ReaderRange.V1(ArtifactFeatures.InMemory, "feature.unknown.v1"),
        };
        var unsupported = Assert.Throws<ArtifactException>(
            () => ArtifactVerifier.ValidateManifest(needsUnknown, ArtifactLimits.Default, ReaderCapabilities.V1()));
        Assert.Equal(ArtifactErrorKind.Unsupported, unsupported.Kind);
    }
}

