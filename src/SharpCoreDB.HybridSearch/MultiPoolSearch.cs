// <copyright file="MultiPoolSearch.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore routing.rs + fusion.rs fuse_pools.
// </copyright>

namespace SharpCoreDB.HybridSearch;

using System.Globalization;
using SharpCoreDB.Search.Lexical;
using SharpCoreDB.VectorSearch;
using SharpCoreDB.VectorSearch.Fusion;
using SharpCoreDB.VectorSearch.Routing;

/// <summary>One pool (one engine pair over one corpus) and the probe sample that describes it.</summary>
public sealed record PoolSearchRequest
{
    /// <summary>Gets the pool's stable name, used in diagnostics.</summary>
    public required string Pool { get; init; }

    /// <summary>Gets the pool's lexical leg, when it has one.</summary>
    public FullTextIndex? Lexical { get; init; }

    /// <summary>Gets the pool's vector leg, when it has one.</summary>
    public IVectorIndex? Vector { get; init; }

    /// <summary>Gets the query text for the lexical leg.</summary>
    public string? Query { get; init; }

    /// <summary>Gets the query embedding for the vector leg.</summary>
    public float[]? Embedding { get; init; }

    /// <summary>
    /// Gets a bounded sample of the pool's passages. Routing evidence is computed over these, because
    /// "does this pool hold the answer" is a question about the corpus, not about one result list.
    /// </summary>
    public IReadOnlyList<string> ProbeTexts { get; init; } = [];
}

/// <summary>How one pool answered, and what its probe sample looks like.</summary>
public sealed record PoolSearchOutcome(
    string Pool,
    IReadOnlyList<string> ChunkIds,
    RoutingEvidence Evidence,
    string LexicalDomain,
    string VectorDomain);

/// <summary>The merged ranking over every pool, plus why it looks the way it does.</summary>
public sealed record MultiPoolSearchResult(
    IReadOnlyList<(string ChunkId, double Score)> Ranked,
    IReadOnlyList<PoolSearchOutcome> Pools,
    PoolMergeDiagnostics Diagnostics);

/// <summary>
/// Search several pools (engines over different corpora or stores) and merge them.
/// </summary>
/// <remarks>
/// This is the production caller the pool-merge and routing modules did not have: each pool runs its
/// own legs, every measurement carries the domain that produced it, and <see cref="PoolMerge"/> decides
/// whether raw magnitudes are comparable or whether the merge must fall back to per-pool ranks. The
/// routing evidence rides along, so a caller can see which pool actually holds the query's vocabulary
/// instead of guessing from one result list.
/// </remarks>
public static class MultiPoolSearch
{
    /// <summary>The lexical measurement domain recorded for a BM25 pool.</summary>
    public const string LexicalDomain = "bm25@1";

    /// <summary>Run every pool's legs and merge the candidates.</summary>
    /// <param name="pools">The pools to search.</param>
    /// <param name="limit">Maximum number of ranked chunk ids to return.</param>
    /// <param name="weights">Optional per-leg weights passed to the merge.</param>
    public static MultiPoolSearchResult Search(
        IReadOnlyList<PoolSearchRequest> pools,
        int limit,
        PoolMergeWeights? weights = null)
    {
        ArgumentNullException.ThrowIfNull(pools);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        var candidates = new List<PoolCandidate>();
        var chunkIds = new List<string>();
        var outcomes = new List<PoolSearchOutcome>(pools.Count);

        foreach (PoolSearchRequest pool in pools)
        {
            ArgumentNullException.ThrowIfNull(pool);

            // Each leg runs once; the measurements are built from its own results.
            var lexicalHits = new List<LexicalHit>();
            if (pool.Lexical is not null && !string.IsNullOrWhiteSpace(pool.Query))
            {
                lexicalHits.AddRange(pool.Lexical.Search(pool.Query, limit));
            }

            var vectorHits = new List<VectorSearchResult>();
            if (pool.Vector is not null && pool.Embedding is not null)
            {
                vectorHits.AddRange(pool.Vector.Search(pool.Embedding, limit));
            }

            string vectorDomain = VectorDomain(pool.Vector);

            foreach (LexicalHit hit in lexicalHits)
            {
                candidates.Add(new PoolCandidate(
                    pool.Pool,
                    candidates.Count,
                    Key(hit.Id),
                    new Measure(LexicalDomain, hit.Score),
                    null));
                chunkIds.Add(Key(hit.Id));
            }

            foreach (VectorSearchResult hit in vectorHits)
            {
                candidates.Add(new PoolCandidate(
                    pool.Pool,
                    candidates.Count,
                    Key(hit.Id),
                    null,
                    new Measure(vectorDomain, hit.Distance)));
                chunkIds.Add(Key(hit.Id));
            }

            RoutingEvidence evidence = RoutingEvidenceBuilder.Build(
                RoutingSignals.ContentTerms(pool.Query ?? string.Empty),
                RoutingSignals.QueryPhrases(pool.Query ?? string.Empty),
                pool.ProbeTexts);

            var poolChunkIds = new List<string>(lexicalHits.Count + vectorHits.Count);
            foreach (LexicalHit hit in lexicalHits)
            {
                poolChunkIds.Add(Key(hit.Id));
            }

            foreach (VectorSearchResult hit in vectorHits)
            {
                poolChunkIds.Add(Key(hit.Id));
            }

            outcomes.Add(new PoolSearchOutcome(pool.Pool, poolChunkIds, evidence, LexicalDomain, vectorDomain));
        }

        PoolMergeOutcome merged = PoolMerge.FusePools(candidates, limit, weights);

        var ranked = new List<(string ChunkId, double Score)>(merged.Ranked.Count);
        foreach ((int ordinal, double score) in merged.Ranked)
        {
            if (ordinal >= 0 && ordinal < chunkIds.Count)
            {
                ranked.Add((chunkIds[ordinal], score));
            }
        }

        return new MultiPoolSearchResult(ranked, outcomes, merged.Diagnostics);
    }

    private static string VectorDomain(IVectorIndex? vector)
        => vector is null ? "none" : $"vector/{vector.DistanceFunction}@1";

    private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);
}
