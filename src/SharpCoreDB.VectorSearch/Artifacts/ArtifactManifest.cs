// <copyright file="ArtifactManifest.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore model.rs + canonical.rs.
// </copyright>

using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace SharpCoreDB.VectorSearch.Artifacts;

/// <summary>
/// Immutable manifest for a vector/search index artifact. Version 2 carries the logical
/// <see cref="BuildSpec"/> hash, the physical <see cref="ArtifactBuildPlan"/> hash, engines,
/// components, counts, reader range and probes; <see cref="ArtifactId"/> is the SHA-256 of the
/// canonical document.
/// </summary>
/// <remarks>
/// The two identities are deliberately different. <see cref="IndexVersionId"/> is
/// <c>idx2-</c> + the canonical <see cref="BuildSpec"/> hash and excludes the engine, its revision,
/// the envelope format and every physical knob, so an engine upgrade does not invalidate a session's
/// pin. <see cref="ArtifactId"/> is the hash of this manifest and therefore covers the physical plan
/// and the sealed content. A manifest with <see cref="ManifestVersion"/> 1 keeps the legacy flat
/// shape for manifests created before the v2 transition.
/// </remarks>
public sealed record ArtifactManifest
{
    /// <summary>Gets the manifest format version (1 = legacy flat, 2 = logical/physical split).</summary>
    public int ManifestVersion { get; init; } = 1;

    /// <summary>Gets the artifact format version a reader must support.</summary>
    public int FormatVersion { get; init; } = 1;

    /// <summary>Gets the logical index version derived from the <see cref="BuildSpec"/> (engine-independent).</summary>
    public string IndexVersionId { get; init; } = string.Empty;

    /// <summary>Gets the physical content identifier = SHA256(canonical JSON of this manifest).</summary>
    [JsonIgnore]
    public string ArtifactId { get; private init; } = string.Empty;

    /// <summary>Gets the lowercase-hex SHA-256 of the canonical build spec.</summary>
    public string BuildSpecSha256 { get; init; } = string.Empty;

    /// <summary>Gets the lowercase-hex SHA-256 of the canonical artifact build plan.</summary>
    public string ArtifactPlanSha256 { get; init; } = string.Empty;

    /// <summary>Gets the engines that produced the artifact, with their roles and revisions.</summary>
    public IReadOnlyList<EngineRef> Engines { get; init; } = [];

    /// <summary>Gets the sealed components (empty for an in-memory index manifest).</summary>
    public IReadOnlyList<ArtifactComponent> Components { get; init; } = [];

    /// <summary>Gets the range map, when the artifact has one.</summary>
    public ArtifactRangeMapRef? RangeMap { get; init; }

    /// <summary>Gets the content counts.</summary>
    public ArtifactCounts Counts { get; init; } = new();

    /// <summary>Gets the reader envelope and required feature bits.</summary>
    public ReaderRange Reader { get; init; } = new();

    /// <summary>Gets the semantic probes; a checksum match is not proof the index answers.</summary>
    public IReadOnlyList<ArtifactProbe> Probes { get; init; } = [];

    /// <summary>Gets the vector dimensions (v1 convenience; <see cref="Counts"/> is authoritative in v2).</summary>
    public int Dimensions { get; init; }

    /// <summary>Gets the number of vectors/documents (v1 convenience; <see cref="Counts"/> is authoritative in v2).</summary>
    public long Count { get; init; }

    /// <summary>Gets the index type.</summary>
    public VectorIndexType IndexType { get; init; }

    /// <summary>Gets the distance function used.</summary>
    public DistanceFunction DistanceFunction { get; init; }

    /// <summary>Gets physical build parameters carried from v1 (the v2 plan is authoritative).</summary>
    public Dictionary<string, CanonicalParam> BuildParams { get; init; } = new();

    /// <summary>Gets the creation timestamp (UTC) — audit-only, never part of identity.</summary>
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Gets the logical corpus document; it is hashed into <see cref="BuildSpecSha256"/> and is not serialized.</summary>
    [JsonIgnore]
    public BuildSpec? BuildSpec { get; init; }

    /// <summary>Gets the physical build plan; it is hashed into <see cref="ArtifactPlanSha256"/> and is not serialized.</summary>
    [JsonIgnore]
    public ArtifactBuildPlan? BuildPlan { get; init; }

    /// <summary>
    /// Computes the v2 identities from the attached <see cref="BuildSpec"/> and
    /// <see cref="ArtifactBuildPlan"/>, or from their recorded hashes when a manifest was reloaded
    /// from storage. The audit timestamp and the id itself are pinned out of the hash.
    /// </summary>
    /// <exception cref="ArtifactException">The manifest has no logical spec or physical plan.</exception>
    public ArtifactManifest WithComputedIds()
    {
        BuildSpec?.Validate();
        BuildPlan?.Validate();

        string specHash = BuildSpec is not null
            ? CanonicalJson.CanonicalSha256(BuildSpec)
            : BuildSpecSha256 ?? string.Empty;
        if (specHash.Length != 64)
        {
            throw ArtifactException.Invalid(
                $"a v2 manifest needs a 64-char build-spec hash (got {specHash.Length}); " +
                "attach a BuildSpec or copy BuildSpecSha256 from the sealed manifest");
        }

        string planHash = BuildPlan is not null
            ? CanonicalJson.CanonicalSha256(BuildPlan)
            : ArtifactPlanSha256 ?? string.Empty;
        if (planHash.Length != 64)
        {
            throw ArtifactException.Invalid(
                $"a v2 manifest needs a 64-char artifact-plan hash (got {planHash.Length}); " +
                "attach an ArtifactBuildPlan or copy ArtifactPlanSha256 from the sealed manifest");
        }

        ArtifactManifest hashed = this with
        {
            ManifestVersion = 2,
            BuildSpecSha256 = specHash,
            ArtifactPlanSha256 = planHash,
            IndexVersionId = "idx2-" + specHash,
            ArtifactId = string.Empty,
            CreatedAtUtc = default,
        };

        return hashed with { ArtifactId = CanonicalJson.CanonicalSha256(hashed) };
    }

    /// <summary>
    /// Computes the id using the manifest's own version: v2 delegates to <see cref="WithComputedIds"/>,
    /// a legacy v1 manifest keeps the flat algorithm (over the current field set).
    /// </summary>
    public ArtifactManifest WithComputedId()
    {
        if (ManifestVersion >= 2 ||
            BuildSpec is not null ||
            BuildPlan is not null ||
            !string.IsNullOrEmpty(BuildSpecSha256))
        {
            return WithComputedIds();
        }

        var canonical = this with { ArtifactId = string.Empty, CreatedAtUtc = default };
        return this with { ArtifactId = CanonicalJson.CanonicalSha256(canonical) };
    }

    /// <summary>Canonical bytes the artifact id hashes (id and timestamp pinned out).</summary>
    public byte[] CanonicalBytes()
        => CanonicalJson.CanonicalBytes(this with { ArtifactId = string.Empty, CreatedAtUtc = default });

    /// <summary>
    /// Verifies that this manifest matches the provided canonical bytes (integrity check).
    /// Returns true only on a perfect match.
    /// </summary>
    public bool Verify(byte[] expectedManifestBytes)
    {
        ArgumentNullException.ThrowIfNull(expectedManifestBytes);
        return CryptographicOperations.FixedTimeEquals(CanonicalBytes(), expectedManifestBytes);
    }
}
