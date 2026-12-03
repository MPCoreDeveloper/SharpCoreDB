// <copyright file="SealedArtifact.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore shard.rs SealedArtifact.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

using SharpCoreDB.VectorSearch.Store;

/// <summary>
/// A sealed artifact: the manifest and the components <see cref="ShardWriter.Seal"/> already wrote.
/// </summary>
/// <remarks>
/// The manifest is deliberately <b>not</b> published by <see cref="ShardWriter.Seal"/>: it is the last
/// byte of an artifact, and its presence is what makes the artifact complete. Until
/// <see cref="PublishManifest"/> runs, the components are staging data and
/// <see cref="OpenShard.Open"/> refuses the artifact rather than serving a half-written one.
/// </remarks>
public sealed record SealedArtifact
{
    /// <summary>Gets the manifest whose id names the sealed content.</summary>
    public required ArtifactManifest Manifest { get; init; }

    /// <summary>Gets the component paths that were written, in the order they were written.</summary>
    public IReadOnlyList<string> Components { get; init; } = [];

    /// <summary>Gets the physical content id (SHA-256 of the canonical manifest).</summary>
    public string ArtifactId => Manifest.ArtifactId;

    /// <summary>Gets the logical index version derived from the build spec.</summary>
    public string IndexVersionId => Manifest.IndexVersionId;

    /// <summary>Gets the canonical manifest bytes an artifact store records under <c>manifest.json</c>.</summary>
    public byte[] ManifestBytes() => Manifest.CanonicalBytes();

    /// <summary>Publish the manifest, last of all, so the artifact becomes openable in one step.</summary>
    /// <param name="store">The store the components were sealed into.</param>
    public void PublishManifest(IArtifactStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        store.PutComponent(ArtifactComponentPaths.Manifest, Manifest.CanonicalBytes());
    }
}
