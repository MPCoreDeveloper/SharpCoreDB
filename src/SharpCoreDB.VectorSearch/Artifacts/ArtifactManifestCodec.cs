// <copyright file="ArtifactManifestCodec.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore canonical.rs + verify.rs.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

using System.Text.Json;

/// <summary>
/// The one place a manifest (and the two canonical documents it is built from) crosses between bytes
/// and objects.
/// </summary>
/// <remarks>
/// Parsing is a verification step, not a convenience: the parsed document is re-hashed and must
/// reproduce the id it was fetched under, so a document that loses a member, reorders an array or
/// carries a field this reader does not know is refused instead of silently half-honoured.
/// </remarks>
public static class ArtifactManifestCodec
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    /// <summary>The canonical bytes an artifact store records under <c>manifest.json</c>.</summary>
    public static byte[] ToBytes(ArtifactManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.CanonicalBytes();
    }

    /// <summary>
    /// Parse manifest bytes that were FETCHED from a store and prove they name the artifact they are
    /// claimed under.
    /// </summary>
    /// <param name="bytes">The fetched bytes.</param>
    /// <param name="expectedArtifactId">The id the manifest is claimed to carry.</param>
    /// <exception cref="ArtifactException">The bytes do not parse, or do not reproduce the id.</exception>
    public static ArtifactManifest FromBytes(ReadOnlySpan<byte> bytes, string expectedArtifactId)
    {
        ArgumentException.ThrowIfNullOrEmpty(expectedArtifactId);

        ArtifactManifest parsed = Deserialize<ArtifactManifest>(bytes, "manifest");

        ArtifactManifest recomputed;
        try
        {
            recomputed = parsed.WithComputedId();
        }
        catch (ArtifactException e)
        {
            throw ArtifactException.Integrity(
                $"manifest bytes do not describe a hashable artifact: {e.Message}");
        }

        if (!string.Equals(recomputed.ArtifactId, expectedArtifactId, StringComparison.Ordinal))
        {
            throw ArtifactException.Integrity(
                $"the parsed manifest hashes to {recomputed.ArtifactId}, not the expected artifact id " +
                $"{expectedArtifactId}; the document was not stored canonically");
        }

        return recomputed;
    }

    /// <summary>Parse a canonical build spec and prove it reproduces the logical id.</summary>
    /// <exception cref="ArtifactException">The bytes do not parse or do not reproduce the id.</exception>
    public static BuildSpec FromBuildSpecBytes(ReadOnlySpan<byte> bytes, string expectedIndexVersionId)
    {
        ArgumentException.ThrowIfNullOrEmpty(expectedIndexVersionId);

        BuildSpec spec = Deserialize<BuildSpec>(bytes, "build spec");
        string recomputed = spec.IndexVersionId();
        if (!string.Equals(recomputed, expectedIndexVersionId, StringComparison.Ordinal))
        {
            throw ArtifactException.Integrity(
                $"the sealed build spec hashes to {recomputed}, not the manifest's {expectedIndexVersionId}");
        }

        return spec;
    }

    /// <summary>Parse a canonical artifact build plan and prove it reproduces the plan hash.</summary>
    /// <exception cref="ArtifactException">The bytes do not parse or do not reproduce the hash.</exception>
    public static ArtifactBuildPlan FromBuildPlanBytes(ReadOnlySpan<byte> bytes, string expectedPlanSha256)
    {
        ArgumentException.ThrowIfNullOrEmpty(expectedPlanSha256);

        ArtifactBuildPlan plan = Deserialize<ArtifactBuildPlan>(bytes, "artifact build plan");
        string recomputed = plan.PlanSha256();
        if (!string.Equals(recomputed, expectedPlanSha256, StringComparison.Ordinal))
        {
            throw ArtifactException.Integrity(
                $"the sealed build plan hashes to {recomputed}, not the manifest's {expectedPlanSha256}");
        }

        return plan;
    }

    private static T Deserialize<T>(ReadOnlySpan<byte> bytes, string what)
    {
        if (bytes.IsEmpty)
        {
            throw ArtifactException.Integrity($"the {what} component is empty");
        }

        try
        {
            return JsonSerializer.Deserialize<T>(bytes, Options)
                ?? throw ArtifactException.Integrity($"the {what} component holds no document");
        }
        catch (JsonException e)
        {
            throw ArtifactException.Integrity($"the {what} component does not parse: {e.Message}");
        }
    }
}
