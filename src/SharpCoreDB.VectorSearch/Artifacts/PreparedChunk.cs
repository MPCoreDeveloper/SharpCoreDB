// <copyright file="PreparedChunk.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore shard.rs PreparedChunk.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

/// <summary>
/// One chunk handed to <see cref="ShardWriter"/>, before it is sealed into records and a vector
/// component. Carries the embedding (when the artifact has a vector leg) and an optional metadata map,
/// so a hit can answer "which source revision, page or language" from the artifact alone.
/// </summary>
public sealed record PreparedChunk
{
    /// <summary>Gets the stable chunk id; the shard refuses a duplicate.</summary>
    public required string ChunkId { get; init; }

    /// <summary>Gets the stable source id.</summary>
    public required string SourceId { get; init; }

    /// <summary>Gets the logical, artifact-relative source path.</summary>
    public required string SourcePath { get; init; }

    /// <summary>Gets the optional node id (e.g. a graph node).</summary>
    public string? NodeId { get; init; }

    /// <summary>Gets the chunk's ordinal within its source.</summary>
    public uint Ordinal { get; init; }

    /// <summary>Gets the chunk text.</summary>
    public required string Text { get; init; }

    /// <summary>
    /// Gets the lowercase-hex SHA-256 of <see cref="Text"/>. Computed from <see cref="Text"/> when it
    /// is left null, so a caller cannot record a hash that does not describe the bytes it sealed.
    /// </summary>
    public string? TextSha256 { get; init; }

    /// <summary>Gets the embedding, or null for a records-only artifact.</summary>
    public IReadOnlyList<float>? Embedding { get; init; }

    /// <summary>Gets optional per-chunk metadata; keys are sorted when sealed, so the bytes are stable.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}
