// <copyright file="MultiPoolSearchTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Search.Lexical;
using SharpCoreDB.VectorSearch;
using SharpCoreDB.VectorSearch.Fusion;
using Xunit;

namespace SharpCoreDB.HybridSearch.Tests;

/// <summary>
/// M4 wiring — the multi-pool merge is the production caller for the pool-merge and routing modules: it
/// records which domain produced each measurement, keeps the per-pool evidence, and tells the caller
/// when a merge had to fall back to ranks because the pools are not numerically comparable.
/// </summary>
public class MultiPoolSearchTests
{
    private const int Dimensions = 4;

    [Fact]
    public void Search_MergesTwoPools_AndReportsPerPoolEvidence()
    {
        var first = new FlatIndex(Dimensions, DistanceFunction.Cosine);
        first.Add(1, [1f, 0f, 0f, 0f]);
        first.Add(2, [0f, 1f, 0f, 0f]);

        var second = new FlatIndex(Dimensions, DistanceFunction.Cosine);
        second.Add(1, [0.9f, 0.1f, 0f, 0f]);
        second.Add(2, [0f, 0.9f, 0.1f, 0f]);

        MultiPoolSearchResult result = MultiPoolSearch.Search(
            [
                new PoolSearchRequest
                {
                    Pool = "warm",
                    Vector = first,
                    Query = "boston tea",
                    Embedding = [1f, 0f, 0f, 0f],
                    ProbeTexts = ["boston tea destroyed", "the tea harbour"],
                },
                new PoolSearchRequest
                {
                    Pool = "cold",
                    Vector = second,
                    Query = "boston tea",
                    Embedding = [1f, 0f, 0f, 0f],
                    ProbeTexts = ["a travel narrative about boston"],
                },
            ],
            limit: 4);

        Assert.Equal(2, result.Pools.Count);
        Assert.NotEmpty(result.Ranked);

        PoolSearchOutcome warm = result.Pools.Single(pool => pool.Pool == "warm");
        PoolSearchOutcome cold = result.Pools.Single(pool => pool.Pool == "cold");
        Assert.Equal(1.0, warm.Evidence.TermCoverage, 3);
        Assert.True(cold.Evidence.TermCoverage < warm.Evidence.TermCoverage, "the cold pool holds only one query term");
        Assert.False(result.Diagnostics.MixedDomain, "two cosine pools are numerically comparable");
        Assert.Equal(new[] { "vector/Cosine@1" }, result.Diagnostics.VectorDomains);
    }

    [Fact]
    public void Search_TwoIncomparablePools_IsReportedAsMixedDomain()
    {
        var cosine = new FlatIndex(Dimensions, DistanceFunction.Cosine);
        cosine.Add(1, [1f, 0f, 0f, 0f]);
        cosine.Add(2, [0f, 1f, 0f, 0f]);

        var euclidean = new FlatIndex(Dimensions, DistanceFunction.Euclidean);
        euclidean.Add(1, [1f, 0f, 0f, 0f]);
        euclidean.Add(2, [0f, 1f, 0f, 0f]);

        MultiPoolSearchResult result = MultiPoolSearch.Search(
            [
                new PoolSearchRequest { Pool = "cosine", Vector = cosine, Embedding = [1f, 0f, 0f, 0f] },
                new PoolSearchRequest { Pool = "euclidean", Vector = euclidean, Embedding = [1f, 0f, 0f, 0f] },
            ],
            limit: 4);

        Assert.True(result.Diagnostics.MixedDomain, "a cosine distance and an L2 distance are not comparable");
        Assert.Equal(2, result.Diagnostics.VectorDomains.Count);
        Assert.NotEmpty(result.Ranked);
    }

    [Fact]
    public void Search_WithLexicalOnlyPools_MergesTheirHits()
    {
        var first = new FullTextIndex();
        first.Add(1, "boston tea destroyed");
        first.Add(2, "a travel narrative");

        var second = new FullTextIndex();
        second.Add(7, "the boston harbour at dawn");

        MultiPoolSearchResult result = MultiPoolSearch.Search(
            [
                new PoolSearchRequest { Pool = "one", Lexical = first, Query = "boston tea" },
                new PoolSearchRequest { Pool = "two", Lexical = second, Query = "boston" },
            ],
            limit: 5);

        Assert.Contains(result.Ranked, hit => hit.ChunkId == "1");
        Assert.Contains(result.Ranked, hit => hit.ChunkId == "7");
        Assert.All(result.Pools, pool => Assert.Equal(MultiPoolSearch.LexicalDomain, pool.LexicalDomain));
    }

    [Fact]
    public void Search_WithNoPools_ReturnsAnEmptyRanking()
    {
        MultiPoolSearchResult result = MultiPoolSearch.Search([], limit: 3);

        Assert.Empty(result.Ranked);
        Assert.Empty(result.Pools);
    }
}
