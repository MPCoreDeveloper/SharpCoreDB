// <copyright file="ArtifactVerifyFromBytesTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore verify.rs "verify the fetched bytes".
// </copyright>

using System.Text.Json;
using SharpCoreDB.VectorSearch.Artifacts;
using Xunit;
using static SharpCoreDB.VectorSearch.Tests.ShardTestData;

namespace SharpCoreDB.VectorSearch.Tests;

/// <summary>
/// The fail-closed verify overloads on <see cref="IVerifiableIndex"/>: the bytes that were fetched must
/// be the artifact's bytes, not a re-serialization of the same document, and a store-based check must
/// work before a caller switches reads to a published artifact.
/// </summary>
public class ArtifactVerifyFromBytesTests
{
    [Fact]
    public void Verify_FetchedManifestBytes_AreAccepted()
    {
        using var index = new FlatIndex(4);
        index.Add(1, [1f, 0f, 0f, 0f]);
        var verifiable = (IVerifiableIndex)index;

        BuildResult result = verifiable.Verify(verifiable.SerializeManifest(), index.Manifest.ArtifactId);

        Assert.IsType<BuildResult.Success>(result);
    }

    [Fact]
    public void Verify_AReSerializedManifest_IsRefused()
    {
        using var index = new FlatIndex(4);
        index.Add(1, [1f, 0f, 0f, 0f]);
        var verifiable = (IVerifiableIndex)index;

        // The same document, written by this process's encoder instead of the canonical one: it parses
        // back to the same manifest, so only the fetched-bytes check can tell the difference.
        byte[] pretty = JsonSerializer.SerializeToUtf8Bytes(
            index.Manifest,
            new JsonSerializerOptions { WriteIndented = true });

        BuildResult result = verifiable.Verify(pretty, index.Manifest.ArtifactId);

        var failure = Assert.IsType<BuildResult.VerificationFailed>(result);
        Assert.Contains("Integrity", failure.Reason);
    }

    [Fact]
    public void Verify_AManifestFromADifferentIndex_IsRefused()
    {
        using var four = new FlatIndex(4);
        using var eight = new FlatIndex(8);
        four.Add(1, [1f, 0f, 0f, 0f]);
        eight.Add(1, [1f, 0f, 0f, 0f, 0f, 0f, 0f, 0f]);

        BuildResult result = ((IVerifiableIndex)four).Verify(
            ((IVerifiableIndex)eight).SerializeManifest(),
            eight.Manifest.ArtifactId);

        Assert.IsType<BuildResult.VerificationFailed>(result);
    }

    [Fact]
    public void Verify_AStoreWithoutAManifest_Fails()
    {
        using var temp = new TempArtifactStore();
        using var index = new FlatIndex(4);
        index.Add(1, [1f, 0f, 0f, 0f]);

        BuildResult result = ((IVerifiableIndex)index).Verify(temp.Store);

        var failure = Assert.IsType<BuildResult.VerificationFailed>(result);
        Assert.Contains(ArtifactComponentPaths.Manifest, failure.Reason);
    }

    [Fact]
    public void Verify_APublishedManifest_IsAcceptedFromTheStore()
    {
        using var temp = new TempArtifactStore();
        using var index = new FlatIndex(4);
        index.Add(1, [1f, 0f, 0f, 0f]);
        var verifiable = (IVerifiableIndex)index;
        temp.Store.PutComponent(ArtifactComponentPaths.Manifest, verifiable.SerializeManifest());

        Assert.IsType<BuildResult.Success>(verifiable.Verify(temp.Store));
    }
}
