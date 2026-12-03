// <copyright file="ShardResults.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore shard.rs + diagnostics.rs.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

/// <summary>
/// One candidate a sealed shard returns: the stable chunk id, the vector row it came from and its
/// distance. The chunk id — not the row id — is what a caller can act on, and the row id is kept so a
/// caller can correlate a hit with the vector component.
/// </summary>
/// <param name="ChunkId">The stable chunk id from the records component.</param>
/// <param name="VectorId">The row id inside the vector component.</param>
/// <param name="Distance">The distance (lower is closer for every supported metric).</param>
public readonly record struct ShardCandidate(string ChunkId, long VectorId, float Distance);

/// <summary>
/// One lexical candidate a sealed shard returns: the stable chunk id, the row id the lexical index
/// scored and its BM25 score (higher is better, unlike a distance).
/// </summary>
/// <param name="ChunkId">The stable chunk id from the records component.</param>
/// <param name="DocumentId">The row id inside the lexical component.</param>
/// <param name="Score">The BM25 score.</param>
public readonly record struct LexicalShardCandidate(string ChunkId, long DocumentId, float Score);

/// <summary>
/// The outcome of one sealed probe.
/// </summary>
/// <remarks>
/// A failing probe is a result, not an exception, so a caller can list what an artifact broke; the open
/// path converts a failure into <see cref="ArtifactErrorKind.Integrity"/> and refuses the artifact. A
/// probe <b>kind</b> the shard cannot run at all is a different class — it throws
/// <see cref="ArtifactErrorKind.Unsupported"/> instead of pretending the artifact answered.
/// </remarks>
/// <param name="ProbeId">The probe id from the manifest.</param>
/// <param name="Kind">The probe kind.</param>
/// <param name="Ok">Whether the probe observed what it expected.</param>
/// <param name="Detail">Why it failed, or what it observed.</param>
public sealed record ProbeResult(string ProbeId, ProbeKind Kind, bool Ok, string? Detail);
