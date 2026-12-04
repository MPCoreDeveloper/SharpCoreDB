// <copyright file="HybridSearchEngine.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.HybridSearch;

using System.Globalization;
using SharpCoreDB.Diagnostics;
using SharpCoreDB.Search.Lexical;
using SharpCoreDB.VectorSearch;
using SharpCoreDB.VectorSearch.Fusion;

/// <summary>Per-leg knobs for a hybrid query.</summary>
public sealed record HybridSearchOptions
{
    /// <summary>How many candidates each leg contributes before fusion. Default 100.</summary>
    public int LegLimit { get; init; } = 100;

    /// <summary>Weight applied to the lexical leg's reciprocal rank (used when <see cref="FusionAlpha"/> is null).</summary>
    public double LexicalWeight { get; init; } = 1.0;

    /// <summary>Weight applied to the vector leg's reciprocal rank (used when <see cref="FusionAlpha"/> is null).</summary>
    public double VectorWeight { get; init; } = 1.0;

    /// <summary>
    /// When set, overrides <see cref="LexicalWeight"/>/<see cref="VectorWeight"/> as
    /// <c>(alpha, 1 - alpha)</c>. 0 = vector-only, 1 = lexical-only. A leg with weight 0 is not run.
    /// </summary>
    public double? FusionAlpha { get; init; }

    /// <summary>The RRF constant (60 is conventional).</summary>
    public double RrfK { get; init; } = 60.0;
}

/// <summary>One fused hit, with its per-leg provenance.</summary>
public sealed record HybridHit(
    long Id,
    double Score,
    int? LexicalRank,
    int? VectorRank,
    float? LexicalScore,
    float? VectorScore)
{
    /// <summary>
    /// Gets the raw fused key. It is the id as a string for a row-id leg, and a chunk id such as
    /// <c>s1#0</c> for an artifact-backed leg — in which case <see cref="Id"/> is 0 and this is the
    /// authoritative identifier.
    /// </summary>
    public string ChunkId { get; init; } = string.Empty;
}

/// <summary>The fused result plus how many candidates each leg produced, and why.</summary>
public sealed record HybridSearchResult(
    IReadOnlyList<HybridHit> Hits,
    int LexicalCandidateCount,
    int VectorCandidateCount)
{
    /// <summary>
    /// Gets the lexical leg's diagnostics, or null when the leg did not run (zero weight or no query).
    /// </summary>
    public CandidateDiagnostics? LexicalDiagnostics { get; init; }

    /// <summary>
    /// Gets the vector leg's diagnostics, or null when the leg did not run. Every in-process engine
    /// (flat, HNSW, DiskANN) implements <see cref="IVectorDiagnosable"/>, so a null here means the leg was
    /// skipped, not that the engine stayed silent.
    /// </summary>
    public CandidateDiagnostics? VectorDiagnostics { get; init; }
}

/// <summary>
/// Hybrid (lexical + vector) retrieval: run both legs, then fuse by rank.
/// </summary>
/// <remarks>
/// Either leg may be absent. A document that appears in both legs is promoted by RRF exactly because
/// two independent retrieval methods agreed on it — which is the whole point of the fusion, and why
/// the legs must stay independent (no adapter is allowed to hide fusion inside its own search).
/// </remarks>
public sealed class HybridSearchEngine
{
    private readonly FullTextIndex? _lexical;
    private readonly IVectorIndex? _vector;
    private readonly HybridSearchOptions _options;
    private readonly VectorSearchOptions? _vectorOptions;
    private readonly bool _optionsProvided;

    /// <summary>
    /// Initialize the engine over an optional lexical leg and an optional vector leg.
    /// </summary>
    /// <param name="lexical">The lexical leg, when any.</param>
    /// <param name="vector">The vector leg, when any.</param>
    /// <param name="options">Per-query knobs; defaults apply when null.</param>
    /// <param name="vectorOptions">
    /// The vector-search options whose <see cref="VectorSearchOptions.HybridFusionAlpha"/> is used as
    /// the default balance when no <paramref name="options"/> instance is supplied (an explicitly
    /// supplied <see cref="HybridSearchOptions"/> is authoritative, including its default weights).
    /// </param>
    public HybridSearchEngine(
        FullTextIndex? lexical = null,
        IVectorIndex? vector = null,
        HybridSearchOptions? options = null,
        VectorSearchOptions? vectorOptions = null)
    {
        if (lexical is null && vector is null)
        {
            throw new ArgumentException("a hybrid engine needs at least one leg (lexical or vector)");
        }

        _lexical = lexical;
        _vector = vector;
        _options = options ?? new HybridSearchOptions();
        _vectorOptions = vectorOptions;
        _optionsProvided = options is not null;
    }

    /// <summary>Run the configured legs and fuse them.</summary>
    /// <param name="query">The lexical query (optional when only the vector leg is configured).</param>
    /// <param name="embedding">The query embedding (optional when only the lexical leg is configured).</param>
    /// <param name="k">Maximum fused hits to return.</param>
    public HybridSearchResult Search(string? query, float[]? embedding, int k)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);

        FusionWeights weights = ResolveWeights();

        IReadOnlyList<Candidate> lexicalCandidates = [];
        CandidateDiagnostics? lexicalDiagnostics = null;
        if (_lexical is not null && weights.Lexical > 0 && !string.IsNullOrWhiteSpace(query))
        {
            CandidateBatch<LexicalHit> batch = _lexical.SearchDiagnosed(query, _options.LegLimit);
            lexicalDiagnostics = batch.Diagnostics;

            var lexical = new List<Candidate>(batch.Count);
            foreach (LexicalHit hit in batch.Candidates)
            {
                lexical.Add(new Candidate(Key(hit.Id), hit.Score));
            }

            lexicalCandidates = lexical;
        }

        IReadOnlyList<Candidate> vectorCandidates = [];
        CandidateDiagnostics? vectorDiagnostics = null;
        if (_vector is not null && weights.Vector > 0 && embedding is not null)
        {
            IReadOnlyList<VectorSearchResult> vectorHits;
            if (_vector is IVectorDiagnosable diagnosable)
            {
                CandidateBatch<VectorSearchResult> batch = diagnosable.SearchDiagnosed(embedding, _options.LegLimit);
                vectorDiagnostics = batch.Diagnostics;
                vectorHits = batch.Candidates;
            }
            else
            {
                vectorHits = _vector.Search(embedding, _options.LegLimit);
            }

            var vector = new List<Candidate>(vectorHits.Count);
            foreach (VectorSearchResult hit in vectorHits)
            {
                vector.Add(new Candidate(Key(hit.Id), hit.Distance));
            }

            vectorCandidates = vector;
        }

        IReadOnlyList<FusedHit> fused = ReciprocalRankFusion.Fuse(lexicalCandidates, vectorCandidates, weights);

        var hits = new List<HybridHit>(Math.Min(k, fused.Count));
        foreach (FusedHit hit in fused)
        {
            if (hits.Count == k)
            {
                break;
            }

            // The fused key is a string on purpose (a sealed artifact keys its chunks "s1#0"); a leg
            // that uses numeric row ids keeps working, and one that does not is no longer an exception.
            long.TryParse(hit.ChunkId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long id);

            hits.Add(new HybridHit(
                id,
                hit.Score,
                hit.LexicalRank,
                hit.VectorRank,
                hit.LexicalScore,
                hit.VectorScore)
            {
                ChunkId = hit.ChunkId,
            });
        }

        return new HybridSearchResult(hits, lexicalCandidates.Count, vectorCandidates.Count)
        {
            LexicalDiagnostics = lexicalDiagnostics,
            VectorDiagnostics = vectorDiagnostics,
        };
    }

    /// <summary>
    /// Resolves the fusion weights: an explicit <see cref="HybridSearchOptions.FusionAlpha"/> wins;
    /// otherwise the ambient <see cref="VectorSearchOptions.HybridFusionAlpha"/> applies when the
    /// caller supplied no <see cref="HybridSearchOptions"/> instance at all; otherwise the explicit
    /// leg weights (or their defaults) are used.
    /// </summary>
    private FusionWeights ResolveWeights()
    {
        double? alpha = _options.FusionAlpha;
        if (alpha is null && _vectorOptions is not null && !_optionsProvided)
        {
            alpha = _vectorOptions.HybridFusionAlpha;
        }

        if (alpha is { } value)
        {
            if (!double.IsFinite(value) || value < 0.0 || value > 1.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(HybridSearchOptions.FusionAlpha),
                    value,
                    "fusion alpha must be finite and within [0, 1] (0 = vector-only, 1 = lexical-only)");
            }

            // 0 = vector-only, 1 = lexical-only: the two weights must sum to 1 so the scalar has the
            // meaning the options document gives it.
            return new FusionWeights(value, 1.0 - value, _options.RrfK);
        }

        double lexicalWeight = _options.LexicalWeight;
        double vectorWeight = _options.VectorWeight;
        if (!double.IsFinite(lexicalWeight) || lexicalWeight < 0.0 ||
            !double.IsFinite(vectorWeight) || vectorWeight < 0.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(HybridSearchOptions.LexicalWeight),
                $"leg weights must be finite and non-negative (lexical={lexicalWeight}, vector={vectorWeight})");
        }

        if (lexicalWeight == 0.0 && vectorWeight == 0.0)
        {
            throw new ArgumentException(
                "at least one of LexicalWeight and VectorWeight must be positive",
                nameof(HybridSearchOptions));
        }

        return new FusionWeights(lexicalWeight, vectorWeight, _options.RrfK);
    }

    private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);
}
