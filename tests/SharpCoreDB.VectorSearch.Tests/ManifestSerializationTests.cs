// <copyright file="ManifestSerializationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Text.Json;
using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Index;
using Xunit;

namespace SharpCoreDB.VectorSearch.Tests;

/// <summary>
/// The bytes an index hands to storage must be the bytes its artifact id hashes.
/// </summary>
/// <remarks>
/// <see cref="ArtifactVerifier.VerifyManifestBytes"/> is the open path's integrity check, and it
/// hashes the FETCHED bytes. An index whose own <c>SerializeManifest</c> returns a non-canonical
/// document (pretty-printed JSON, a live audit timestamp, an omitted audit field) produces bytes
/// that can never satisfy it — the artifact would be unopenable by the rule the library itself
/// documents.
/// </remarks>
public class ManifestSerializationTests
{
    private static float[] Vector(int dimensions)
    {
        var vector = new float[dimensions];
        for (int i = 0; i < dimensions; i++)
        {
            vector[i] = 0.1f * (i + 1);
        }

        return vector;
    }

    [Fact]
    public void SerializeManifest_DiskAnnIndex_HashesToArtifactId()
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(4));
        index.Add(1, Vector(4));

        byte[] bytes = index.SerializeManifest();

        ArtifactVerifier.VerifyManifestBytes(bytes, index.Manifest.ArtifactId);
        Assert.True(index.Manifest.Verify(bytes));
    }

    [Fact]
    public void SerializeManifest_HnswIndex_HashesToArtifactId()
    {
        using var index = new HnswIndex(HnswConfig.Default(4), seed: 7);
        index.Add(1, Vector(4));

        byte[] bytes = index.SerializeManifest();

        ArtifactVerifier.VerifyManifestBytes(bytes, index.Manifest.ArtifactId);
        Assert.True(index.Manifest.Verify(bytes));
    }

    [Fact]
    public void SerializeManifest_DiskAnnIndex_RoundTripsToTheSameArtifactId()
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(4));
        index.Add(1, Vector(4));

        ArtifactManifest parsed = JsonSerializer.Deserialize<ArtifactManifest>(index.SerializeManifest())!;

        Assert.Equal(index.Manifest.ArtifactId, parsed.WithComputedId().ArtifactId);
    }

    [Fact]
    public void SerializeManifest_HnswIndex_RoundTripsToTheSameArtifactId()
    {
        using var index = new HnswIndex(HnswConfig.Default(4), seed: 7);
        index.Add(1, Vector(4));

        ArtifactManifest parsed = JsonSerializer.Deserialize<ArtifactManifest>(index.SerializeManifest())!;

        Assert.Equal(index.Manifest.ArtifactId, parsed.WithComputedId().ArtifactId);
    }

    [Fact]
    public void Verify_DiskAnnManifestLoadedFromStoredBytes_Succeeds()
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(4));
        index.Add(1, Vector(4));
        ArtifactManifest stored = JsonSerializer.Deserialize<ArtifactManifest>(index.SerializeManifest())!;

        // The id is [JsonIgnore] on purpose: it is the name of the bytes, not a field of them. A
        // caller that reloads a stored manifest therefore has no id to hand back, and verification
        // must compare CONTENT (the recomputed id), not an empty claimed id.
        Assert.IsType<BuildResult.Success>(index.Verify(stored));
    }

    [Fact]
    public void Verify_HnswManifestLoadedFromStoredBytes_Succeeds()
    {
        using var index = new HnswIndex(HnswConfig.Default(4), seed: 7);
        index.Add(1, Vector(4));
        ArtifactManifest stored = JsonSerializer.Deserialize<ArtifactManifest>(index.SerializeManifest())!;

        Assert.IsType<BuildResult.Success>(index.Verify(stored));
    }

    [Fact]
    public void Verify_DiskAnnTamperedStoredManifest_Fails()
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(4));
        index.Add(1, Vector(4));
        ArtifactManifest stored = JsonSerializer.Deserialize<ArtifactManifest>(index.SerializeManifest())!;

        Assert.IsType<BuildResult.VerificationFailed>(index.Verify(stored with { Count = stored.Count + 1 }));
    }
}
