// <copyright file="ILexicalComponentReader.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore lexical.rs.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

/// <summary>One lexical hit inside a sealed shard: the document row id and its score (higher is better).</summary>
/// <param name="DocumentId">The row id the lexical index scored.</param>
/// <param name="Score">The BM25 score.</param>
public readonly record struct LexicalCandidate(long DocumentId, float Score);

/// <summary>
/// A serialized lexical component, as a caller hands it to <see cref="ShardWriter.AddLexical"/>.
/// </summary>
/// <remarks>
/// The bytes are opaque here on purpose: the lexical format belongs to the search package, and the
/// artifact layer only hashes and verifies it. The counts are the caller's declaration, and the opener
/// checks them against the component it loads.
/// </remarks>
public sealed record LexicalComponent
{
    /// <summary>Gets the serialized component bytes.</summary>
    public required byte[] Bytes { get; init; }

    /// <summary>Gets the number of documents (rows) the component describes.</summary>
    public long Documents { get; init; }

    /// <summary>Gets the number of distinct indexed terms.</summary>
    public long Terms { get; init; }
}

/// <summary>
/// A reader for a sealed lexical component. The artifact layer depends on this interface instead of on
/// the lexical package, so a shard can verify and expose a lexical leg without either package
/// referencing the other; the implementation lives where the codec does.
/// </summary>
public interface ILexicalComponentReader
{
    /// <summary>Gets the number of documents the component holds.</summary>
    int DocumentCount { get; }

    /// <summary>Score the component for a query.</summary>
    /// <param name="query">The raw query text.</param>
    /// <param name="k">Maximum number of hits.</param>
    /// <returns>The hits, best first.</returns>
    IReadOnlyList<LexicalCandidate> Search(string query, int k);
}
