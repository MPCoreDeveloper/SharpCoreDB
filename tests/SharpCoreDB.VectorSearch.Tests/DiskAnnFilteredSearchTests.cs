// <copyright file="DiskAnnFilteredSearchTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch.Tests;

using SharpCoreDB.Diagnostics;
using SharpCoreDB.VectorSearch.Index;

/// <summary>
/// The filtered-search contract of issue #965 (§3 G6, §5 US5): a predicate over ids, evaluated by the graph and not
/// after a limited top-k. The corpus is a fixed random 8-dimensional set, so every number here is reproducible: the
/// recall the unfiltered graph meets is measured beside the recall the filtered one meets, and the two are compared
/// rather than a hand-picked constant.
/// </summary>
public sealed class DiskAnnFilteredSearchTests
{
    private const int Dimensions = 8;
    private const int SelectiveModulus = 10;

    [Fact]
    public void Search_WithTenPercentPredicate_ReturnsOnlyMatchingIds()
    {
        Corpus corpus = Corpus.Create(1000, seed: 42);
        using var graph = corpus.BuildGraph(DiskAnnConfig.Default(Dimensions));
        IVectorCandidateFilter filter = corpus.Every10th();

        IReadOnlyList<VectorSearchResult> results = graph.Search(corpus.Query(0), k: 10, filter);

        Assert.Equal(10, results.Count);
        Assert.All(results, result => Assert.Equal(0, result.Id % SelectiveModulus));
    }

    [Fact]
    public void Search_WithTenPercentPredicate_HoldsTheRecallGateTheUnfilteredGraphMeets()
    {
        Corpus corpus = Corpus.Create(1000, seed: 42);
        using var graph = corpus.BuildGraph(DiskAnnConfig.Default(Dimensions));
        IVectorCandidateFilter filter = corpus.Every10th();
        const int k = 10;
        const int queries = 30;

        double unfilteredRecall = 0;
        double filteredRecall = 0;
        for (int q = 0; q < queries; q++)
        {
            float[] query = corpus.Query(q);

            unfilteredRecall += Recall(
                graph.Search(query, k),
                corpus.ExactTopK(query, k, accept: null),
                k);
            filteredRecall += Recall(
                graph.Search(query, k, filter),
                corpus.ExactTopK(query, k, filter),
                k);
        }

        unfilteredRecall /= queries;
        filteredRecall /= queries;

        Assert.True(unfilteredRecall >= 0.9, $"the unfiltered gate itself was low: {unfilteredRecall:P2}");
        Assert.True(
            filteredRecall >= unfilteredRecall - 0.05,
            $"filtered recall@10 {filteredRecall:P2} fell outside the unfiltered gate {unfilteredRecall:P2}");
    }

    [Fact]
    public void Search_WithPredicateMatchingFewerThanK_ReturnsExactlyThoseRowsAndSaysWhy()
    {
        // 100 vectors and L_search = 100: the beam ceiling is the live count, so the predicated traversal provably
        // reaches every node and the answer is the exact filtered one — "fewer than k" cannot be an accident.
        Corpus corpus = Corpus.Create(100, seed: 7);
        using var graph = corpus.BuildGraph(DiskAnnConfig.Default(Dimensions));
        var filter = new IdSetFilter([3, 7]);

        CandidateBatch<VectorSearchResult> batch = graph.SearchDiagnosed(corpus.Query(0), k: 10, filter);

        Assert.Equal(new long[] { 3, 7 }, batch.Candidates.Select(c => c.Id).Order().ToArray());
        Assert.Equal(2, batch.Diagnostics.Accepted);
        Assert.True(batch.Diagnostics.Rejected > 0, "the filter rejections were not counted");
        Assert.Equal("filter", batch.Diagnostics.RejectionReason);
        Assert.True(batch.Diagnostics.Exhausted, "a drained frontier is the reason the answer is short");
    }

    [Fact]
    public void Search_WithPredicateMatchingNothing_ReturnsZeroRows()
    {
        Corpus corpus = Corpus.Create(100, seed: 7);
        using var graph = corpus.BuildGraph(DiskAnnConfig.Default(Dimensions));

        CandidateBatch<VectorSearchResult> batch = graph.SearchDiagnosed(corpus.Query(0), k: 10, new IdSetFilter([]));

        Assert.Empty(batch.Candidates);
        Assert.Equal(0, batch.Diagnostics.Accepted);
        Assert.True(batch.Diagnostics.Rejected > 0);
        Assert.Equal("filter", batch.Diagnostics.RejectionReason);
    }

    [Fact]
    public void Search_Unfiltered_IsByteIdenticalToTodayAndToAFilterThatRejectsNothing()
    {
        Corpus corpus = Corpus.Create(200, seed: 11);
        using var graph = corpus.BuildGraph(DiskAnnConfig.Default(Dimensions));
        float[] query = corpus.Query(0);

        IReadOnlyList<VectorSearchResult> unfiltered = graph.Search(query, 10);
        IReadOnlyList<VectorSearchResult> viaNull = graph.Search(query, 10, filter: null);
        IReadOnlyList<VectorSearchResult> viaAcceptAll = graph.Search(query, 10, new IdSetFilter(corpus.AllIds()));
        CandidateBatch<VectorSearchResult> diagnosed = graph.SearchDiagnosed(query, 10, filter: null);

        // Issue #965's acceptance: an unfiltered query is byte-for-byte what it was — and a filter that rejects
        // nothing is the same traversal, not merely a similar answer.
        Assert.Equal(unfiltered, viaNull);
        Assert.Equal(unfiltered, viaAcceptAll);
        Assert.Equal(unfiltered, diagnosed.Candidates);
    }

    [Fact]
    public void SearchDiagnosed_WithSelectivePredicate_ReportsSearchListRefillsAndFilterRejections()
    {
        // L_search = 10 with k = 10: the first attempt fills 10 hits of which ~1 survives a 10% predicate, so the
        // beam has to widen — which is the policy this test pins.
        Corpus corpus = Corpus.Create(1000, seed: 42);
        using var graph = corpus.BuildGraph(NarrowBeamConfig());
        IVectorCandidateFilter filter = corpus.Every10th();

        CandidateBatch<VectorSearchResult> batch = graph.SearchDiagnosed(corpus.Query(0), k: 10, filter);

        Assert.Equal(10, batch.Count);
        Assert.All(batch.Candidates, result => Assert.Equal(0, result.Id % SelectiveModulus));
        Assert.True(batch.Diagnostics.RefillCount > 0, "a 10% predicate on a 10-wide beam cannot fill k at once");
        Assert.True(batch.Diagnostics.SearchList > 10, $"the beam did not widen: {batch.Diagnostics.SearchList}");
        Assert.Equal("filter", batch.Diagnostics.RejectionReason);
        Assert.True(batch.Diagnostics.Rejected > 0);
        Assert.True(batch.Diagnostics.DistanceComputations > 0);
    }

    [Fact]
    public void Search_WithAMaxCandidatesBudget_StopsAtTheBudget()
    {
        Corpus corpus = Corpus.Create(1000, seed: 42);
        using var graph = corpus.BuildGraph(DiskAnnConfig.Default(Dimensions));
        var budgeted = new IdSetFilter(corpus.AllIds(), maxCandidates: 5);

        CandidateBatch<VectorSearchResult> batch = graph.SearchDiagnosed(corpus.Query(0), k: 10, budgeted);

        // The work bound is a limit, not a promise: at most one accepted candidate per tested id, so 5 tested ids
        // cannot produce 10 results — and the diagnostics carry the limit that cut the answer.
        Assert.True(batch.Count <= 5, $"the budget let {batch.Count} candidates through");
        Assert.Equal(5, batch.Diagnostics.WorkLimit);
    }


    [Fact]
    public void FlatIndex_WithFilter_ReturnsOnlyMatchingIds()
    {
        Corpus corpus = Corpus.Create(200, seed: 11);
        using var flat = new FlatIndex(Dimensions, DistanceFunction.Cosine);
        for (int id = 0; id < corpus.Vectors.Count; id++)
        {
            flat.Add(id, corpus.Vectors[id]);
        }

        float[] query = corpus.Query(0);
        IVectorCandidateFilter filter = corpus.Every10th();

        IReadOnlyList<VectorSearchResult> results = flat.Search(query, k: 10, filter);

        // FlatIndex scans everything, so its filtered answer is the exact oracle of the filtered ranking (issue #965).
        Assert.Equal(corpus.ExactTopK(query, 10, filter).Select(r => r.Id), results.Select(r => r.Id));
        Assert.All(results, result => Assert.Equal(0, result.Id % SelectiveModulus));
    }

    [Fact]
    public void HnswIndex_WithFilter_ThrowsNotSupportedException()
    {
        // Decided in issue #965 and recorded in the spec's edge cases: HNSW refuses a filter instead of returning a
        // post-filtered answer shorter than k, and the caller takes the scan path.
        using var hnsw = new HnswIndex(
            new HnswConfig { Dimensions = Dimensions, M = 8, EfConstruction = 32, EfSearch = 32 });
        for (int i = 0; i < 20; i++)
        {
            var vector = new float[Dimensions];
            vector[i % Dimensions] = 1f;
            hnsw.Add(i, vector);
        }

        var query = new float[Dimensions];
        query[0] = 1f;

        Assert.Throws<NotSupportedException>(() => hnsw.Search(query, 5, new IdSetFilter([0, 1])));
        Assert.NotEmpty(hnsw.Search(query, 5, filter: null));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void Search_WithFilter_MatchesTheExactFilteredRanking(int queryIndex)
    {
        Corpus corpus = Corpus.Create(100, seed: 7);
        using var graph = corpus.BuildGraph(DiskAnnConfig.Default(Dimensions));
        float[] query = corpus.Query(queryIndex);
        IVectorCandidateFilter filter = corpus.Every10th();

        IReadOnlyList<VectorSearchResult> results = graph.Search(query, k: 8, filter);

        Assert.Equal(corpus.ExactTopK(query, 8, filter).Select(r => r.Id), results.Select(r => r.Id));
    }

    /// <summary>
    /// The narrowest beam the configuration allows (L_search = 10), so a selective predicate has to widen before it
    /// can fill k (issue #965).
    /// </summary>
    /// <returns>The graph configuration.</returns>
    private static DiskAnnConfig NarrowBeamConfig() => new()
    {
        Dimensions = Dimensions,
        MaxNeighbors = 32,
        ConstructionSearchListSize = 200,
        QuerySearchListSize = 10,
        TargetRecall = 0.95,
    };

    private static double Recall(
        IReadOnlyList<VectorSearchResult> actual, IReadOnlyList<VectorSearchResult> exact, int k)
    {
        if (exact.Count == 0)
        {
            return 1.0;
        }

        var exactIds = exact.Select(r => r.Id).ToHashSet();
        int found = actual.Take(k).Count(r => exactIds.Contains(r.Id));
        return (double)found / exact.Count;
    }

    /// <summary>
    /// A filter over an explicit id set (issue #965): the shape a key-set predicate is reduced to before the index
    /// sees it.
    /// </summary>
    /// <param name="ids">The ids the predicate accepts.</param>
    /// <param name="maxCandidates">The optional work bound.</param>
    private sealed class IdSetFilter(IEnumerable<long> ids, int? maxCandidates = null) : IVectorCandidateFilter
    {
        private readonly HashSet<long> _ids = [.. ids];

        /// <inheritdoc />
        public int? MaxCandidates => maxCandidates;

        /// <inheritdoc />
        public bool Accept(long id) => _ids.Contains(id);
    }


    /// <summary>
    /// A deterministic random corpus with its query vectors, plus the exact ranking the graph is measured against.
    /// </summary>
    private sealed class Corpus
    {
        private readonly float[][] _vectors;
        private readonly float[][] _queries;

        private Corpus(float[][] vectors, float[][] queries)
        {
            _vectors = vectors;
            _queries = queries;
        }

        /// <summary>Gets the vectors in id order (id = index).</summary>
        public IReadOnlyList<float[]> Vectors => _vectors;

        /// <summary>Builds a corpus of <paramref name="count"/> vectors from one seed.</summary>
        /// <param name="count">The number of vectors.</param>
        /// <param name="seed">The random seed, so two runs agree.</param>
        /// <returns>The corpus.</returns>
        public static Corpus Create(int count, int seed)
        {
            var rng = new Random(seed);
            float[][] vectors = new float[count][];
            for (int i = 0; i < count; i++)
            {
                vectors[i] = RandomVector(rng);
            }

            float[][] queries = new float[64][];
            for (int q = 0; q < queries.Length; q++)
            {
                queries[q] = RandomVector(rng);
            }

            return new Corpus(vectors, queries);
        }

        /// <summary>Builds a graph over the corpus with the given configuration.</summary>
        /// <param name="config">The graph configuration.</param>
        /// <returns>The built index.</returns>
        public DiskAnnIndex BuildGraph(DiskAnnConfig config)
        {
            var index = new DiskAnnIndex(config);
            for (int id = 0; id < _vectors.Length; id++)
            {
                index.Add(id, _vectors[id]);
            }

            return index;
        }

        /// <summary>Gets the query vector at <paramref name="index"/>.</summary>
        /// <param name="index">The query index.</param>
        /// <returns>The query vector.</returns>
        public float[] Query(int index) => _queries[index % _queries.Length];

        /// <summary>Gets the 10% selective predicate: the ids a modulus of ten accepts.</summary>
        /// <returns>The filter.</returns>
        public IVectorCandidateFilter Every10th() => new IdSetFilter(
            Enumerable.Range(0, _vectors.Length)
                .Where(id => id % SelectiveModulus == 0)
                .Select(id => (long)id));

        /// <summary>Gets the ids of every vector in the corpus.</summary>
        /// <returns>The ids.</returns>
        public IEnumerable<long> AllIds() => Enumerable.Range(0, _vectors.Length).Select(id => (long)id);

        /// <summary>
        /// The exact top-k of a query — over all vectors, or only those <paramref name="accept"/> accepts — computed
        /// straight from <see cref="DistanceMetrics"/>, so the oracle shares no code with either index's filter.
        /// </summary>
        /// <param name="query">The query vector.</param>
        /// <param name="k">The number of results.</param>
        /// <param name="accept">The filter the exact answer is restricted to, or null for all ids.</param>
        /// <returns>The exact ranking, nearest first.</returns>
        public IReadOnlyList<VectorSearchResult> ExactTopK(float[] query, int k, IVectorCandidateFilter? accept) =>
            [.. _vectors
                .Select((vector, id) => (Id: (long)id, Accepted: accept is null || accept.Accept(id), Vector: vector))
                .Where(candidate => candidate.Accepted)
                .Select(candidate => new VectorSearchResult(
                    candidate.Id,
                    DistanceMetrics.Compute(query, candidate.Vector, DistanceFunction.Cosine)))
                .OrderBy(result => result.Distance)
                .ThenBy(result => result.Id)
                .Take(k)];

        private static float[] RandomVector(Random rng)
        {
            var vector = new float[Dimensions];
            for (int d = 0; d < Dimensions; d++)
            {
                vector[d] = ((float)rng.NextDouble() * 2) - 1;
            }

            return vector;
        }
    }
}

