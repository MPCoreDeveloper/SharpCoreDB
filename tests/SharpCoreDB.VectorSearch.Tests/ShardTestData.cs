// <copyright file="ShardTestData.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Store;
using Xunit;

namespace SharpCoreDB.VectorSearch.Tests;

/// <summary>
/// The shared fixture behind the seal/open tests: one three-chunk corpus, two plans, and a temporary
/// artifact store. One definition, so every suite seals the same artifact and a change to the format
/// cannot make two suites disagree about what "the same artifact" means.
/// </summary>
internal static class ShardTestData
{
    /// <summary>The fixture's vector dimensionality.</summary>
    public const int Dimensions = 4;

    /// <summary>Seal the fixture into a store and publish its manifest.</summary>
    public static SealedArtifact RebuildArtifact(LocalFileStore store, string textPrefix = "body of ")
    {
        SealedArtifact sealedArtifact = SealOnly(store, textPrefix);
        sealedArtifact.PublishManifest(store);
        return sealedArtifact;
    }

    /// <summary>Seal the fixture without publishing the manifest.</summary>
    public static SealedArtifact SealOnly(LocalFileStore store, string textPrefix = "body of ")
    {
        (BuildSpec spec, ArtifactBuildPlan plan) = Plans(withVectors: true);
        return ThreeChunkWriter(textPrefix).Seal(spec, plan, store);
    }

    /// <summary>The fixture corpus: three orthogonal four-dimensional chunks.</summary>
    public static ShardWriter ThreeChunkWriter(string textPrefix = "body of ") => new ShardWriter()
        .Add(Prepared("c1", [1f, 0f, 0f, 0f], textPrefix))
        .Add(Prepared("c2", [0f, 1f, 0f, 0f], textPrefix))
        .Add(Prepared("c3", [0f, 0f, 1f, 0f], textPrefix));

    /// <summary>A matching spec/plan pair for the fixture.</summary>
    public static (BuildSpec Spec, ArtifactBuildPlan Plan) Plans(bool withVectors) => (
        SealingPlan.CreateBuildSpec("col-1", withVectors ? Dimensions : null),
        SealingPlan.CreateBuildPlan(withVectors));

    /// <summary>One prepared chunk at the fixture's source path.</summary>
    public static PreparedChunk Prepared(string id, float[]? embedding, string textPrefix = "body of ") => new()
    {
        ChunkId = id,
        SourceId = "src-1",
        SourcePath = "docs/a.md",
        Ordinal = 0,
        Text = textPrefix + id,
        Embedding = embedding,
    };

    /// <summary>Corrupt one byte in a stored component, keeping its length.</summary>
    public static void FlipOneByte(LocalFileStore store, string path)
    {
        byte[] bytes = store.GetComponent(path);
        bytes[bytes.Length / 2] ^= 0xFF;
        store.PutComponent(path, bytes);
    }

    /// <summary>
    /// Republish a manifest whose hash matches the given bytes — the hostile-artifact shape: every
    /// checksum is satisfied and only the declared shape is wrong.
    /// </summary>
    public static ArtifactManifest ReplaceComponent(
        LocalFileStore store,
        ArtifactManifest manifest,
        string path,
        byte[] bytes)
    {
        ArtifactComponent replacement = manifest.Components.First(component => component.Path == path) with
        {
            BytesLen = bytes.LongLength,
            Sha256 = ArtifactVerifier.Sha256Hex(bytes),
        };

        ArtifactManifest crafted = (manifest with
        {
            Components = manifest.Components
                .Select(component => component.Path == path ? replacement : component)
                .ToArray(),
        }).WithComputedIds();

        store.PutComponent(ArtifactComponentPaths.Manifest, crafted.CanonicalBytes());
        return crafted;
    }
}

/// <summary>A temporary directory plus the artifact store rooted in it.</summary>
internal sealed class TempArtifactStore : IDisposable
{
    /// <summary>Create the directory and the store.</summary>
    public TempArtifactStore()
    {
        Dir = Path.Combine(Path.GetTempPath(), "scdb-shard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Dir);
        Store = new LocalFileStore(Dir);
    }

    /// <summary>Gets the temporary directory.</summary>
    public string Dir { get; }

    /// <summary>Gets the store rooted in <see cref="Dir"/>.</summary>
    public LocalFileStore Store { get; }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(Dir))
        {
            Directory.Delete(Dir, recursive: true);
        }
    }
}
