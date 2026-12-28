// <copyright file="IVectorIndex.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch;

/// <summary>
/// Interface for vector similarity search indexes.
/// Implementations must be safe for concurrent reads.
/// </summary>
public interface IVectorIndex : IDisposable
{
    /// <summary>Gets the index type.</summary>
    VectorIndexType IndexType { get; }

    /// <summary>Gets the number of vectors currently in the index.</summary>
    int Count { get; }

    /// <summary>Gets the vector dimensionality this index was created for.</summary>
    int Dimensions { get; }

    /// <summary>Gets the distance function used by this index.</summary>
    DistanceFunction DistanceFunction { get; }

    /// <summary>
    /// Adds a vector to the index.
    /// </summary>
    /// <param name="id">Unique row identifier (storage reference).</param>
    /// <param name="vector">The vector data. Length must equal <see cref="Dimensions"/>.</param>
    void Add(long id, ReadOnlySpan<float> vector);

    /// <summary>
    /// Removes a vector from the index by its row identifier.
    /// </summary>
    /// <param name="id">The row identifier to remove.</param>
    /// <returns>True if the vector was found and removed.</returns>
    bool Remove(long id);

    /// <summary>
    /// Searches for the k nearest neighbors to the query vector.
    /// </summary>
    /// <param name="query">The query vector. Length must equal <see cref="Dimensions"/>.</param>
    /// <param name="k">Maximum number of results to return.</param>
    /// <returns>Results ordered by ascending distance (closest first).</returns>
    IReadOnlyList<VectorSearchResult> Search(ReadOnlySpan<float> query, int k);

    /// <summary>
    /// Searches for the k nearest neighbors whose id <paramref name="filter"/> accepts (issue #965) — the filtered
    /// form of <see cref="Search(ReadOnlySpan{float}, int)"/>.
    /// </summary>
    /// <param name="query">The query vector. Length must equal <see cref="Dimensions"/>.</param>
    /// <param name="k">Maximum number of results to return.</param>
    /// <param name="filter">
    /// The predicate over index ids, or <see langword="null"/> for an unfiltered search — which answers exactly as
    /// <see cref="Search(ReadOnlySpan{float}, int)"/> does.
    /// </param>
    /// <returns>
    /// Results ordered by ascending distance (closest first), all of them accepted by <paramref name="filter"/>. Fewer
    /// than <paramref name="k"/> when the predicate matches fewer rows: a filtered search says so through its
    /// diagnostics rather than post-filtering a limited top-k, which would drop matching rows.
    /// </returns>
    /// <remarks>
    /// A default interface member, so an index written before issue #965 keeps compiling: it answers an unfiltered
    /// search as before and refuses a filter with <see cref="NotSupportedException"/>, which the caller reads as
    /// "take the scan path". Post-filtering an already limited top-k is <b>not</b> an acceptable fallback: it returns
    /// fewer rows than asked for without saying so.
    /// </remarks>
    /// <exception cref="NotSupportedException">This index cannot evaluate a filter.</exception>
    IReadOnlyList<VectorSearchResult> Search(ReadOnlySpan<float> query, int k, IVectorCandidateFilter? filter)
        => filter is null
            ? Search(query, k)
            : throw new NotSupportedException(
                $"{GetType().Name} does not support a filtered vector search (issue #965); the caller must scan.");

    /// <summary>
    /// Removes all vectors from the index.
    /// </summary>
    void Clear();

    /// <summary>
    /// Gets estimated memory usage in bytes.
    /// </summary>
    long EstimatedMemoryBytes { get; }
}

/// <summary>
/// The predicate a filtered vector search applies while it traverses (issue #965): a decision per index id, not per
/// row.
/// </summary>
/// <remarks>
/// <para>
/// The predicate is expressed in the index's own id space, so the caller resolves its SQL predicate to ids once,
/// before the search — the index never sees a column or a row. That is what lets a graph search evaluate the
/// predicate without reading a row: <c>WHERE collection_id = 7</c> becomes "the ids of collection 7".
/// </para>
/// <para>
/// The kernel contract is <see cref="Accept"/>: a candidate it rejects is not emitted, but the traversal still
/// expands through it — a selective predicate is only reachable through the nodes it rejects.
/// <see cref="MaxCandidates"/> is the optional work bound: the most ids a search may test, after which it stops and
/// reports what it accepted.
/// </para>
/// </remarks>
public interface IVectorCandidateFilter
{
    /// <summary>
    /// Gets the most candidate ids a search may test through <see cref="Accept"/>, or <see langword="null"/> for no
    /// bound.
    /// </summary>
    /// <remarks>
    /// Optional: the default is <see langword="null"/> (no bound), so an implementation only has to state the
    /// predicate. A bound is a work limit, not a correctness one — an answer cut by it is shorter than it could be,
    /// and the diagnostics report the limit (<see cref="SharpCoreDB.Diagnostics.CandidateDiagnostics.WorkLimit"/>).
    /// </remarks>
    int? MaxCandidates => null;

    /// <summary>
    /// Decides whether a candidate may be emitted by the search.
    /// </summary>
    /// <param name="id">The index id of the candidate vector.</param>
    /// <returns><see langword="true"/> when the candidate matches the predicate.</returns>
    bool Accept(long id);
}

/// <summary>
/// A single result from a vector similarity search.
/// </summary>
/// <param name="Id">The row identifier of the matched vector.</param>
/// <param name="Distance">The computed distance (lower = more similar for all supported metrics).</param>
public readonly record struct VectorSearchResult(long Id, float Distance) : IComparable<VectorSearchResult>
{
    /// <inheritdoc />
    public int CompareTo(VectorSearchResult other) => Distance.CompareTo(other.Distance);
}
