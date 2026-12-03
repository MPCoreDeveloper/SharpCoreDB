// <copyright file="IVerifiableIndex.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore verify.rs + store.rs.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

using SharpCoreDB.VectorSearch;

/// <summary>
/// Interface for indexes that support content-verified immutable artifacts
/// (munarium-datastore style). Enables verify-before-use, quarantine on mismatch,
/// and reproducible RAG caches.
/// </summary>
public interface IVerifiableIndex : IVectorIndex
{
    /// <summary>
    /// Gets the immutable manifest for this index (contains canonical artifact_id).
    /// </summary>
    ArtifactManifest Manifest { get; }

    /// <summary>
    /// Verifies the index against an expected manifest (or bytes).
    /// Throws VerificationFailed or returns BuildResult.VerificationFailed on mismatch.
    /// </summary>
    BuildResult Verify(ArtifactManifest expectedManifest);

    /// <summary>
    /// Serializes the current manifest to bytes for storage/persistence.
    /// </summary>
    byte[] SerializeManifest();

    /// <summary>
    /// Verifies this index against manifest bytes that were <b>fetched</b>: the bytes must hash to
    /// <paramref name="expectedArtifactId"/>, parse back into a document that reproduces it, satisfy the
    /// default limits/capabilities, and describe this index. A re-serialization of a parsed manifest is
    /// not accepted in place of the fetched bytes.
    /// </summary>
    /// <param name="manifestBytes">The bytes as they were fetched from a store.</param>
    /// <param name="expectedArtifactId">The id they are claimed to carry.</param>
    /// <returns>Success when the stored manifest names this index; a classified failure otherwise.</returns>
    BuildResult Verify(byte[] manifestBytes, string expectedArtifactId)
    {
        ArgumentNullException.ThrowIfNull(manifestBytes);
        ArgumentException.ThrowIfNullOrEmpty(expectedArtifactId);

        try
        {
            // The bytes must BE the artifact's bytes, not merely describe the same document: a
            // re-serialization proves this process's encoder agrees with itself and nothing more.
            ArtifactVerifier.VerifyManifestBytes(manifestBytes, expectedArtifactId);

            ArtifactManifest reloaded = ArtifactManifestCodec.FromBytes(manifestBytes, expectedArtifactId);
            ArtifactVerifier.ValidateManifest(reloaded, ArtifactLimits.Default, ReaderCapabilities.V1());
            return IndexArtifact.Verify(Manifest, reloaded);
        }
        catch (ArtifactException e)
        {
            return new BuildResult.VerificationFailed($"{e.Kind}: {e.Message}", expectedArtifactId);
        }
    }

    /// <summary>
    /// Verifies the artifact this index would be stored as, straight from a store: fetches
    /// <c>manifest.json</c> and proves the fetched bytes name this index. This is the fail-closed path a
    /// caller can run before switching reads to a published artifact.
    /// </summary>
    /// <param name="store">The store the artifact was published into.</param>
    /// <returns>Success when the published manifest names this index; a classified failure otherwise.</returns>
    BuildResult Verify(Store.IArtifactStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        try
        {
            if (!store.Exists(ArtifactComponentPaths.Manifest))
            {
                return new BuildResult.VerificationFailed(
                    $"{ArtifactErrorKind.Integrity}: the store holds no {ArtifactComponentPaths.Manifest}",
                    Manifest.ArtifactId);
            }

            return Verify(store.GetComponent(ArtifactComponentPaths.Manifest), Manifest.ArtifactId);
        }
        catch (ArtifactException e)
        {
            return new BuildResult.VerificationFailed($"{e.Kind}: {e.Message}", Manifest.ArtifactId);
        }
    }
}
