// <copyright file="ArtifactProbe.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore model.rs Probe.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

/// <summary>What a probe exercises.</summary>
public enum ProbeKind
{
    /// <summary>A lexical query.</summary>
    Lexical,

    /// <summary>A vector query.</summary>
    Vector,

    /// <summary>A record lookup.</summary>
    Record,
}

/// <summary>What a probe expects to see.</summary>
public sealed record ProbeExpectation
{
    /// <summary>Gets the chunk ids the probe expects, in order.</summary>
    public IReadOnlyList<string> ChunkIds { get; init; } = [];

    /// <summary>Gets the optional SHA-256 of the canonical result, when an exact result is expected.</summary>
    public string? ResultSha256 { get; init; }
}

/// <summary>
/// A semantic probe: it turns "the hashes matched" into "the index answers". A correctly transferred
/// but wrongly built artifact passes every checksum; a probe is the only thing that catches it.
/// </summary>
public sealed record ArtifactProbe
{
    /// <summary>Gets the probe id.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>Gets the probe kind.</summary>
    public ProbeKind Kind { get; init; }

    /// <summary>Gets the query text or vector description, when the kind needs one.</summary>
    public string? Query { get; init; }

    /// <summary>Gets the expectation.</summary>
    public ProbeExpectation Expect { get; init; } = new();

    /// <summary>Validates the probe before it is sealed into a manifest.</summary>
    /// <exception cref="ArtifactException">The probe cannot be executed.</exception>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id))
        {
            throw ArtifactException.Invalid("artifact probe has an empty id");
        }

        if (Expect.ChunkIds.Count == 0 && string.IsNullOrEmpty(Expect.ResultSha256))
        {
            throw ArtifactException.Invalid(
                $"artifact probe {Id} expects neither chunk ids nor a result hash");
        }

        if (Expect.ResultSha256 is { Length: > 0 } hash && hash.Length != 64)
        {
            throw ArtifactException.Invalid(
                $"artifact probe {Id} declares a {hash.Length}-char result sha256 (expected 64)");
        }
    }

    /// <summary>
    /// The <see cref="ProbeExpectation.ResultSha256"/> of a record probe: the canonical SHA-256 of the
    /// resolved records, in probe order. The opener uses this same helper, so a writer cannot record a
    /// hash the reader would compute differently.
    /// </summary>
    public static string HashRecords(IEnumerable<Records.ChunkRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        return CanonicalJson.CanonicalSha256(records.ToArray());
    }

    /// <summary>
    /// The <see cref="ProbeExpectation.ResultSha256"/> of a vector probe: the canonical SHA-256 of the
    /// ordered chunk ids the query returns.
    /// </summary>
    public static string HashChunkIds(IEnumerable<string> chunkIds)
    {
        ArgumentNullException.ThrowIfNull(chunkIds);
        return CanonicalJson.CanonicalSha256(chunkIds.ToArray());
    }
}
