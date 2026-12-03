// <copyright file="CandidateDiagnostics.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore diagnostics.rs.
// </copyright>

namespace SharpCoreDB.Diagnostics;

/// <summary>
/// Why a candidate list looks the way it does: how many candidates were asked for, how many the engine
/// actually fetched, how many survived filtering, how much work it did, and whether it ran out of
/// material or was cut.
/// </summary>
/// <remarks>
/// "Why did this query return these ten?" is unanswerable from a bare result list. Without these
/// counters a caller cannot tell "the engine's beam was too narrow" from "the adapter truncated the
/// list" from "the index simply had fewer rows" — and the three have completely different fixes.
/// Every counter is nullable because a leg that does not measure something reports <c>null</c> rather
/// than a zero that would be read as "measured, and it was none".
/// </remarks>
public sealed record CandidateDiagnostics
{
    /// <summary>Gets how many results the caller asked for.</summary>
    public int? Requested { get; init; }

    /// <summary>Gets the engine's own candidate limit (the beam width or overfetch), when it has one.</summary>
    public int? CandidateLimit { get; init; }

    /// <summary>Gets how many candidates the engine produced before filtering.</summary>
    public int? Fetched { get; init; }

    /// <summary>Gets how many candidates survived filtering.</summary>
    public int? Accepted { get; init; }

    /// <summary>Gets how many candidates were dropped.</summary>
    public int? Rejected { get; init; }

    /// <summary>Gets why candidates were dropped, when any were.</summary>
    public string? RejectionReason { get; init; }

    /// <summary>Gets how many distance computations the search performed.</summary>
    public long? DistanceComputations { get; init; }

    /// <summary>Gets how many index entries the search examined.</summary>
    public long? Visited { get; init; }

    /// <summary>Gets how many times the engine had to widen or re-run to fill the request.</summary>
    public int? RefillCount { get; init; }

    /// <summary>Gets the engine's declared work limit for this query, when it has one.</summary>
    public int? WorkLimit { get; init; }

    /// <summary>Gets the search-list (beam) size the traversal used.</summary>
    public int? SearchList { get; init; }

    /// <summary>Gets how many query terms were analyzed into the plan.</summary>
    public int? Terms { get; init; }

    /// <summary>
    /// Gets whether the search ran out of material (true) or stopped because a limit was reached
    /// (false). Null when the leg cannot tell.
    /// </summary>
    public bool? Exhausted { get; init; }

    /// <summary>Gets the "nothing measured" instance.</summary>
    public static CandidateDiagnostics Empty { get; } = new();
}

/// <summary>
/// A leg's candidates together with the diagnostics that explain them — returned by the
/// <c>SearchDiagnosed</c> overloads, so the plain <c>Search</c> signatures stay allocation-free.
/// </summary>
/// <typeparam name="T">The candidate type (a vector result or a lexical hit).</typeparam>
public sealed record CandidateBatch<T>
{
    /// <summary>Initializes a batch with no diagnostics.</summary>
    /// <param name="candidates">The candidates.</param>
    public CandidateBatch(IReadOnlyList<T> candidates)
        : this(candidates, CandidateDiagnostics.Empty)
    {
    }

    /// <summary>Initializes a batch.</summary>
    /// <param name="candidates">The candidates.</param>
    /// <param name="diagnostics">The diagnostics that explain them.</param>
    public CandidateBatch(IReadOnlyList<T> candidates, CandidateDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(diagnostics);
        Candidates = candidates;
        Diagnostics = diagnostics;
    }

    /// <summary>Gets the candidates.</summary>
    public IReadOnlyList<T> Candidates { get; }

    /// <summary>Gets the diagnostics.</summary>
    public CandidateDiagnostics Diagnostics { get; }

    /// <summary>Gets the number of candidates.</summary>
    public int Count => Candidates.Count;
}
