// <copyright file="ArtifactBuildPlan.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore model.rs ArtifactBuildPlan.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

/// <summary>Which leg an engine serves.</summary>
public enum EngineRole
{
    /// <summary>The lexical/BM25 leg.</summary>
    Lexical,

    /// <summary>The vector leg.</summary>
    Vector,

    /// <summary>The records/chunk bodies.</summary>
    Records,
}

/// <summary>An engine identity as recorded in a manifest.</summary>
public sealed record EngineRef
{
    /// <summary>Gets the role.</summary>
    public EngineRole Role { get; init; }

    /// <summary>Gets the engine id.</summary>
    public string EngineId { get; init; } = string.Empty;

    /// <summary>Gets the pinned engine revision.</summary>
    public string EngineRevision { get; init; } = string.Empty;
}

/// <summary>Whether a vector engine is the exact oracle or an approximate graph.</summary>
public enum VectorKind
{
    /// <summary>Exact search; the correctness oracle.</summary>
    Exact,

    /// <summary>Approximate search; requires a recall gate against the exact oracle.</summary>
    Approximate,
}

/// <summary>The artifact envelope: its format version and the feature bits a reader must understand.</summary>
public sealed record Envelope
{
    /// <summary>Gets the envelope format version.</summary>
    public int FormatVersion { get; init; } = 1;

    /// <summary>Gets the sorted, deduplicated feature bits.</summary>
    public IReadOnlyList<string> FeatureBits { get; init; } = [];
}

/// <summary>The lexical engine and its physical settings.</summary>
public sealed record LexicalEngine
{
    /// <summary>Gets the engine id (or <c>none</c>).</summary>
    public string EngineId { get; init; } = "none";

    /// <summary>Gets the pinned engine revision.</summary>
    public string EngineRevision { get; init; } = "none";

    /// <summary>Gets whether positions are indexed.</summary>
    public bool Positions { get; init; }

    /// <summary>Gets the segment count, when the engine has one.</summary>
    public int? Segments { get; init; }

    /// <summary>Gets the compression setting, when any.</summary>
    public string? Compression { get; init; }
}

/// <summary>The vector engine and its physical settings.</summary>
public sealed record VectorEngine
{
    /// <summary>Gets the engine id.</summary>
    public string EngineId { get; init; } = "none";

    /// <summary>Gets the pinned engine revision.</summary>
    public string EngineRevision { get; init; } = "none";

    /// <summary>Gets whether the engine is exact or approximate.</summary>
    public VectorKind Kind { get; init; }

    /// <summary>Gets the quantization setting, when any.</summary>
    public string? Quantization { get; init; }

    /// <summary>Gets the graph parameters, when the engine builds a graph.</summary>
    public IReadOnlyDictionary<string, CanonicalParam>? Graph { get; init; }

    /// <summary>Gets the rescore depth, when the engine supports one.</summary>
    public int? RescoreDepth { get; init; }
}

/// <summary>The records format.</summary>
public sealed record RecordsFormat
{
    /// <summary>Gets the format id.</summary>
    public string Format { get; init; } = "none";

    /// <summary>Gets the compression setting, when any.</summary>
    public string? Compression { get; init; }
}

/// <summary>A range-map plan.</summary>
public sealed record RangeMapPlan
{
    /// <summary>Gets the block size.</summary>
    public long BlockBytes { get; init; }

    /// <summary>Gets the hash algorithm.</summary>
    public string HashAlgorithm { get; init; } = "sha256";
}

/// <summary>One physical-setting decision, with the reason and the evidence that chose it.</summary>
public sealed record ShaperDecision
{
    /// <summary>Gets the setting name.</summary>
    public string Setting { get; init; } = string.Empty;

    /// <summary>Gets the chosen value.</summary>
    public CanonicalParam Chosen { get; init; } = new CanonicalParam.Null();

    /// <summary>Gets why it was chosen.</summary>
    public string Because { get; init; } = string.Empty;

    /// <summary>Gets the decision threshold, when the choice was thresholded.</summary>
    public CanonicalParam? Threshold { get; init; }

    /// <summary>Gets the observed value, when the choice was measured.</summary>
    public CanonicalParam? Observed { get; init; }
}

/// <summary>How the physical settings were chosen; recorded so a build policy is auditable.</summary>
public sealed record Shaper
{
    /// <summary>Gets the shaper policy version.</summary>
    public int PolicyVersion { get; init; } = 1;

    /// <summary>Gets the decisions.</summary>
    public IReadOnlyList<ShaperDecision> Decisions { get; init; } = [];
}

/// <summary>
/// The <b>physical</b> realization of a <see cref="BuildSpec"/>: engines and revisions, envelope,
/// records format and the evidence behind each physical knob. Its hash is part of the manifest,
/// so an engine upgrade produces a new <c>artifact_id</c> for the same <c>index_version_id</c>.
/// </summary>
public sealed record ArtifactBuildPlan
{
    /// <summary>Gets the plan format version.</summary>
    public int PlanVersion { get; init; } = 1;

    /// <summary>Gets the artifact envelope.</summary>
    public Envelope Envelope { get; init; } = new();

    /// <summary>Gets the lexical engine.</summary>
    public LexicalEngine Lexical { get; init; } = new();

    /// <summary>Gets the vector engine, or null for a lexical-only corpus.</summary>
    public VectorEngine? Vector { get; init; }

    /// <summary>Gets the records format.</summary>
    public RecordsFormat Records { get; init; } = new();

    /// <summary>Gets the range-map plan, when one is built.</summary>
    public RangeMapPlan? RangeMap { get; init; }

    /// <summary>Gets the shaper decisions.</summary>
    public Shaper Shaper { get; init; } = new();

    /// <summary>The physical identity: SHA-256 of the canonical plan.</summary>
    public string PlanSha256() => CanonicalJson.CanonicalSha256(this);

    /// <summary>Validates the plan before it is hashed.</summary>
    /// <exception cref="ArtifactException">The plan contradicts itself.</exception>
    public void Validate()
    {
        if (PlanVersion <= 0)
        {
            throw ArtifactException.Invalid($"artifact plan version {PlanVersion} is not positive");
        }

        if (Envelope.FormatVersion <= 0)
        {
            throw ArtifactException.Invalid($"envelope format version {Envelope.FormatVersion} is not positive");
        }

        if (Vector is { } vector && string.IsNullOrWhiteSpace(vector.EngineId))
        {
            throw ArtifactException.Invalid("artifact plan declares a vector engine with no id");
        }
    }
}

