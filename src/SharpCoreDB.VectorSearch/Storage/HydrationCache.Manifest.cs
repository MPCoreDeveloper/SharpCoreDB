// <copyright file="HydrationCache.Manifest.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore hydrate.rs manifest-aware fetch.
// </copyright>

namespace SharpCoreDB.VectorSearch.Storage;

using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Store;

/// <summary>
/// Manifest-aware hydration: fetch the artifact's manifest, verify and validate it, then fetch exactly
/// the components it names — the cache can now refuse an artifact before downloading it.
/// </summary>
public sealed partial class HydrationCache
{
    /// <summary>
    /// Hydrate an artifact straight from an artifact store, verifying its manifest first.
    /// </summary>
    /// <param name="store">The store the components live in.</param>
    /// <param name="key">The residency key.</param>
    /// <param name="expectedArtifactId">The artifact id the caller believes it is fetching.</param>
    /// <param name="capabilities">The reader envelope; defaults to <see cref="ReaderCapabilities.V1"/>.</param>
    /// <param name="limits">Limits applied before a component is read; defaults to <see cref="ArtifactLimits.Default"/>.</param>
    /// <param name="residencyClass">How hard eviction should work to keep it.</param>
    /// <exception cref="ArtifactException">A manifest/component is missing, the manifest is not the
    /// artifact claimed, the artifact exceeds a limit, or this reader cannot serve it.</exception>
    public ResidentArtifact Hydrate(
        IArtifactStore store,
        ArtifactCacheKey key,
        string expectedArtifactId,
        ReaderCapabilities? capabilities = null,
        ArtifactLimits? limits = null,
        ResidencyClass residencyClass = ResidencyClass.Opportunistic)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrEmpty(expectedArtifactId);

        capabilities ??= ReaderCapabilities.V1();
        limits ??= ArtifactLimits.Default;

        // 1. The manifest, from the bytes that were FETCHED — before anything else is read.
        if (!store.Exists(ArtifactComponentPaths.Manifest))
        {
            throw ArtifactException.Integrity(
                $"required component {ArtifactComponentPaths.Manifest} is missing");
        }

        byte[] manifestBytes = store.GetComponent(ArtifactComponentPaths.Manifest);
        ArtifactVerifier.VerifyManifestBytes(manifestBytes, expectedArtifactId);
        ArtifactManifest manifest = ArtifactManifestCodec.FromBytes(manifestBytes, expectedArtifactId);

        // 2. Limits and capabilities BEFORE a component is fetched or allocated.
        ArtifactVerifier.ValidateManifest(manifest, limits, capabilities);

        // 3. Existence and the per-component limit here; length and hash verification stay in
        //    HydrateCore, so every byte is checked exactly once and a mismatch quarantines.
        var components = new List<ComponentBytes>(manifest.Components.Count);
        foreach (ArtifactComponent component in manifest.Components)
        {
            if (!store.Exists(component.Path))
            {
                // Absence is not corruption: no byte of this component was checked, so the key must
                // not be quarantined for it.
                throw ArtifactException.Integrity($"required component {component.Path} is missing");
            }

            long length = store.HeadComponent(component.Path);
            if (length > limits.MaxComponentBytes)
            {
                throw ArtifactException.Limit(
                    $"component {component.Path} is {length} bytes, limit is {limits.MaxComponentBytes}");
            }

            components.Add(new ComponentBytes(component, store.GetComponent(component.Path)));
        }

        return Hydrate(key, () => components, residencyClass);
    }
}
