// <copyright file="IVectorDiagnosable.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore diagnostics.rs.
// </copyright>

namespace SharpCoreDB.VectorSearch;

using SharpCoreDB.Diagnostics;

/// <summary>
/// A vector engine that can explain a result list: what it fetched, how much work it did and whether a
/// limit cut the list or it ran out of material.
/// </summary>
/// <remarks>
/// Deliberately separate from <see cref="IVectorIndex"/>: a caller that only needs distances should not
/// have to implement diagnostics, and a fusion layer can ask "does this leg explain itself?" with an
/// <c>is</c> check instead of assuming it does.
/// </remarks>
public interface IVectorDiagnosable
{
    /// <summary>Search, and report the diagnostics that explain the candidates.</summary>
    /// <param name="query">The query vector; its length must equal <see cref="IVectorIndex.Dimensions"/>.</param>
    /// <param name="k">The number of results to return.</param>
    /// <returns>The candidates plus their diagnostics.</returns>
    CandidateBatch<VectorSearchResult> SearchDiagnosed(ReadOnlySpan<float> query, int k);
}
