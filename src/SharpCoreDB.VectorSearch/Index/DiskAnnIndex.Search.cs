// <copyright file="DiskAnnIndex.Search.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.VectorSearch.Index;

using SharpCoreDB.Diagnostics;
using SharpCoreDB.VectorSearch;

/// <summary>Greedy beam search for <see cref="DiskAnnIndex"/>.</summary>
public sealed partial class DiskAnnIndex
{
    /// <summary>
    /// The factor a filtered search may widen its beam to before it stops (issue #965): the beam starts at
    /// <c>max(k, L_search)</c>, doubles per refill, and never passes <c>FilteredBeamCeilingFactor * k</c> (nor the
    /// live count, which is the most candidates there are).
    /// </summary>
    public const int FilteredBeamCeilingFactor = 64;

    // Per-thread traversal scratch: a query must not allocate its search state, and the buffers are
    // only ever live inside one search on a thread, so they cannot alias across searches.
    [ThreadStatic] private static PriorityQueue<int, float>? t_frontierScratch;
    [ThreadStatic] private static PriorityQueue<int, float>? t_bestScratch;
    [ThreadStatic] private static List<(int Slot, float Distance)>? t_hitsScratch;
    [ThreadStatic] private static HashSet<int>? t_hitSetScratch;
    // Visited marking uses a stamped int[] instead of a per-search HashSet. A beam search touches
    // its visited set once per neighbour it examines (~2,000 times per search at L_build=64/R=32),
    // and an array read is several times cheaper than hashing plus a bucket probe. The stamp is what
    // makes the reused array safe: an entry counts as visited only if it carries THIS search's id,
    // so stale marks from any earlier search (or from a differently sized index on the same thread)
    // are simply not equal to it. One array per thread, sized to the largest index that thread saw.
    [ThreadStatic] private static int[]? t_visitedStamp;
    [ThreadStatic] private static int t_visitedStampId;

    /// <inheritdoc />
    public IReadOnlyList<VectorSearchResult> Search(ReadOnlySpan<float> query, int k)
        => Search(query, k, _config.QuerySearchListSize);

    /// <summary>
    /// Searches with an explicit search-list (beam) size, overriding the configured floor. Raising
    /// the beam trades latency for recall without touching the graph; lowering it buys latency.
    /// </summary>
    /// <param name="query">The query vector. Length must equal <see cref="Dimensions"/>.</param>
    /// <param name="k">Maximum number of results to return.</param>
    /// <param name="searchListSize">Beam width for this query (must be positive).</param>
    /// <returns>Results ordered by ascending distance (closest first).</returns>
    public IReadOnlyList<VectorSearchResult> Search(ReadOnlySpan<float> query, int k, int searchListSize)
        => SearchCore(query, k, searchListSize, counters: null, out _, out _);

    /// <inheritdoc />
    /// <remarks>
    /// The predicated beam (issue #965). The traversal is the unfiltered one â€” the frontier still expands through
    /// rejected nodes, which is the whole point of a predicated search â€” and only the emission is filtered. When an
    /// attempt yields fewer than k accepted candidates and the frontier did not drain, the beam doubles up to
    /// <see cref="FilteredBeamCeilingFactor"/> times k (see <see cref="SearchFilteredCore"/>).
    /// </remarks>
    public IReadOnlyList<VectorSearchResult> Search(ReadOnlySpan<float> query, int k, IVectorCandidateFilter? filter)
        => filter is null
            ? Search(query, k)
            : SearchFilteredCore(query, k, _config.QuerySearchListSize, filter, counters: null);

    /// <summary>
    /// The beam search, with the diagnostics that explain its answer: how many distance computations it
    /// performed, how many nodes it marked visited, the beam width it used, and whether it ran out of
    /// graph (<see cref="CandidateDiagnostics.Exhausted"/> = true) or was cut by the beam (false).
    /// </summary>
    /// <param name="query">The query vector. Length must equal <see cref="Dimensions"/>.</param>
    /// <param name="k">Maximum number of results.</param>
    /// <param name="searchListSize">Beam width for this query; the configured floor when null.</param>
    /// <returns>The candidates plus their diagnostics.</returns>
    public CandidateBatch<VectorSearchResult> SearchDiagnosed(ReadOnlySpan<float> query, int k)
        => SearchDiagnosed(query, k, searchListSize: null);

    /// <summary>
    /// The beam search, with the diagnostics that explain its answer: how many distance computations it
    /// performed, how many nodes it marked visited, the beam width it used, and whether it ran out of
    /// graph (<see cref="CandidateDiagnostics.Exhausted"/> = true) or was cut by the beam (false).
    /// </summary>
    /// <param name="query">The query vector. Length must equal <see cref="Dimensions"/>.</param>
    /// <param name="k">Maximum number of results.</param>
    /// <param name="searchListSize">Beam width for this query; the configured floor when null.</param>
    /// <returns>The candidates plus their diagnostics.</returns>
    public CandidateBatch<VectorSearchResult> SearchDiagnosed(ReadOnlySpan<float> query, int k, int? searchListSize)
    {
        var counters = new SearchCounters();
        int beamRequest = searchListSize ?? _config.QuerySearchListSize;
        IReadOnlyList<VectorSearchResult> results = SearchCore(query, k, beamRequest, counters, out int fetched, out int rejected);

        return new CandidateBatch<VectorSearchResult>(
            results,
            new CandidateDiagnostics
            {
                Requested = k,
                CandidateLimit = Math.Max(k, beamRequest),
                Fetched = fetched,
                Accepted = results.Count,
                Rejected = rejected,
                RejectionReason = rejected > 0 ? "tombstone" : null,
                DistanceComputations = counters.DistanceComputations,
                Visited = counters.Visited,
                SearchList = Math.Max(k, beamRequest),
                Exhausted = counters.FrontierDrained,
            });
    }

    /// <summary>
    /// The predicated beam search, with the diagnostics that explain its answer (issue #965): how many candidates the
    /// filter rejected (<see cref="CandidateDiagnostics.Rejected"/> with
    /// <see cref="CandidateDiagnostics.RejectionReason"/> = <c>filter</c>), the beam it settled on
    /// (<see cref="CandidateDiagnostics.SearchList"/>), how many times it widened
    /// (<see cref="CandidateDiagnostics.RefillCount"/>) and whether it ran out of graph
    /// (<see cref="CandidateDiagnostics.Exhausted"/>). An answer shorter than <paramref name="k"/> is explained by
    /// those counters, never silent.
    /// </summary>
    /// <param name="query">The query vector. Length must equal <see cref="Dimensions"/>.</param>
    /// <param name="k">Maximum number of results.</param>
    /// <param name="filter">The predicate over index ids, or <see langword="null"/> for the unfiltered diagnostics.</param>
    /// <param name="searchListSize">Beam width for this query; the configured floor when null.</param>
    /// <returns>The candidates plus their diagnostics.</returns>
    public CandidateBatch<VectorSearchResult> SearchDiagnosed(
        ReadOnlySpan<float> query, int k, IVectorCandidateFilter? filter, int? searchListSize = null)
    {
        if (filter is null)
        {
            return SearchDiagnosed(query, k, searchListSize);
        }

        var counters = new SearchCounters();
        int beamRequest = searchListSize ?? _config.QuerySearchListSize;
        IReadOnlyList<VectorSearchResult> results = SearchFilteredCore(query, k, beamRequest, filter, counters);

        return new CandidateBatch<VectorSearchResult>(
            results,
            new CandidateDiagnostics
            {
                Requested = k,
                CandidateLimit = counters.BeamUsed,
                Fetched = counters.Fetched,
                Accepted = results.Count,
                Rejected = counters.Rejected,
                // A filtered search names the filter first: that is what a shorter answer has to be explained by.
                // Only a search whose filter rejected nothing leaves the older reason in place.
                RejectionReason = counters.Rejected > 0
                    ? "filter"
                    : counters.TombstoneRejected > 0 ? "tombstone" : null,
                DistanceComputations = counters.DistanceComputations,
                Visited = counters.Visited,
                RefillCount = counters.Refills,
                WorkLimit = filter.MaxCandidates,
                SearchList = counters.BeamUsed,
                Exhausted = counters.FrontierDrained,
            });
    }

    /// <summary>
    /// The predicated beam search (issue #965). The traversal is <see cref="SearchCore"/>'s, unchanged: the frontier
    /// expands through the nodes the filter rejects, because a selective predicate is only reachable through them.
    /// Only the emission is filtered, and the answer is refilled by widening the beam: it starts at
    /// <c>max(k, L_search)</c>, doubles after each attempt that produced fewer than k accepted candidates, and stops
    /// at k accepted, at a spent work budget (<see cref="IVectorCandidateFilter.MaxCandidates"/>), at a drained
    /// frontier (nothing more is reachable) or at <c>min(liveCount, FilteredBeamCeilingFactor * k)</c>.
    /// </summary>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Maximum number of results.</param>
    /// <param name="searchListSize">The configured beam floor.</param>
    /// <param name="filter">The predicate over index ids.</param>
    /// <param name="counters">
    /// The work counters, or <see langword="null"/> on the plain path â€” which then allocates one, because the refill
    /// loop needs the "did the frontier drain" answer to know whether widening can still find anything.
    /// </param>
    /// <returns>The accepted candidates ordered by ascending distance.</returns>
    private IReadOnlyList<VectorSearchResult> SearchFilteredCore(
        ReadOnlySpan<float> query,
        int k,
        int searchListSize,
        IVectorCandidateFilter filter,
        SearchCounters? counters)
    {
        if (query.Length != _config.Dimensions)
        {
            throw new ArgumentException(
                $"Query vector has {query.Length} dimensions, index requires {_config.Dimensions}");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(searchListSize);
        ArgumentNullException.ThrowIfNull(filter);

        SearchCounters traversal = counters ?? new SearchCounters();

        if (_liveCount == 0)
        {
            // An empty index is exhausted rather than cut: there was nothing to find.
            traversal.MarkDrained();
            return [];
        }

        Graph? graph = _graph;
        if (graph is null)
        {
            EnsureBuilt();
            graph = _graph;
        }

        if (graph is null || graph.EntrySlot < 0)
        {
            traversal.MarkDrained();
            return [];
        }

        int beam = Math.Max(k, searchListSize);
        int ceiling = FilteredBeamCeiling(k, beam);
        int tested = 0;
        bool budgetSpent = false;
        VectorSearchResult[] results = [];

        while (true)
        {
            traversal.BeamUsed = beam;
            int rejectedByFilter = 0;
            int rejectedByTombstone = 0;

            List<(int Slot, float Distance)> hits = GreedySearchCore(query, beam, graph, excludeSlot: -1, traversal);
            ApplyRescore(query, hits, traversal);
            var accepted = new List<VectorSearchResult>(Math.Min(k, hits.Count));

            foreach ((int slot, float distance) in hits)
            {
                if (accepted.Count == k)
                {
                    break;
                }

                long id = _ids[slot];
                if (id == Tombstone)
                {
                    rejectedByTombstone++;
                    continue;
                }

                if (filter.MaxCandidates is { } maxCandidates && tested >= maxCandidates)
                {
                    budgetSpent = true;
                    break;
                }

                tested++;
                if (!filter.Accept(id))
                {
                    rejectedByFilter++;
                    continue;
                }

                accepted.Add(new VectorSearchResult(id, distance));
            }

            // The answer is copied out of the per-thread traversal scratch: the next attempt reuses it.
            results = [.. accepted];
            traversal.Fetched = hits.Count;
            traversal.Rejected = rejectedByFilter;
            traversal.TombstoneRejected = rejectedByTombstone;

            // k accepted is the answer; a spent budget, a drained frontier or the ceiling means a refill cannot add
            // anything â€” the shorter answer is then the true one and the diagnostics say which of the three it was.
            if (accepted.Count >= k || budgetSpent || traversal.FrontierDrained || beam >= ceiling)
            {
                break;
            }

            beam = (int)Math.Min(ceiling, (long)beam * 2);
            traversal.Refills++;
        }

        return results;
    }

    /// <summary>
    /// The widest beam a filtered search may widen to (issue #965): <see cref="FilteredBeamCeilingFactor"/> times k,
    /// capped at the live count and never below the beam it starts with.
    /// </summary>
    /// <param name="k">The number of results asked for.</param>
    /// <param name="beam">The beam the search starts at.</param>
    /// <returns>The beam ceiling for this query.</returns>
    private int FilteredBeamCeiling(int k, int beam)
    {
        long factorCeiling = (long)FilteredBeamCeilingFactor * k;
        long capped = Math.Min(_liveCount, factorCeiling);
        return (int)Math.Max(beam, capped);
    }

    /// <summary>
    /// The beam search itself. <paramref name="counters"/> is null on the plain path, so a normal query
    /// allocates nothing for diagnostics it will not read.
    /// </summary>
    private IReadOnlyList<VectorSearchResult> SearchCore(
        ReadOnlySpan<float> query,
        int k,
        int searchListSize,
        SearchCounters? counters,
        out int fetched,
        out int rejected)
    {
        fetched = 0;
        rejected = 0;
        if (query.Length != _config.Dimensions)
        {
            throw new ArgumentException(
                $"Query vector has {query.Length} dimensions, index requires {_config.Dimensions}");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(searchListSize);

        if (_liveCount == 0)
        {
            // An empty index is exhausted rather than cut: there was nothing to find.
            counters?.MarkDrained();
            return [];
        }

        Graph? graph = _graph;
        if (graph is null)
        {
            EnsureBuilt();
            graph = _graph;
        }

        if (graph is null || graph.EntrySlot < 0)
        {
            counters?.MarkDrained();
            return [];
        }

        // The effective beam is the query floor, widened when the caller asks for more than the floor.
        int beam = Math.Max(k, searchListSize);
        List<(int Slot, float Distance)> hits = GreedySearchCore(query, beam, graph, excludeSlot: -1, counters);

        // Issue #966: a quantized traversal ordered these candidates by their approximate distance, so the best
        // rescore_depth of them are re-measured at full precision before the answer is cut to k.
        ApplyRescore(query, hits, counters);

        int take = Math.Min(k, hits.Count);
        var results = new VectorSearchResult[take];
        int produced = 0;

        foreach ((int slot, float distance) in hits)
        {
            if (produced == take)
            {
                break;
            }

            long id = _ids[slot];
            if (id == Tombstone)
            {
                continue;
            }

            results[produced++] = new VectorSearchResult(id, distance);
        }

        // What the traversal produced, and how many of those rows were removed before publication.
        fetched = hits.Count;
        rejected = hits.Count - produced;

        if (produced == take)
        {
            return results;
        }

        var trimmed = new VectorSearchResult[produced];
        Array.Copy(results, trimmed, produced);
        return trimmed;
    }

    /// <summary>
    /// Greedy beam search from the entry point over the frozen graph. Works entirely in slots.
    /// </summary>
    /// <remarks>
    /// The returned list is per-thread scratch, valid until the next search on this thread; callers
    /// consume it immediately (both call sites do).
    /// </remarks>
    private List<(int Slot, float Distance)> GreedySearchCore(
        ReadOnlySpan<float> query,
        int beam,
        Graph graph,
        int excludeSlot,
        SearchCounters? counters = null)
    {
        List<(int Slot, float Distance)> hits = t_hitsScratch ??= [];
        hits.Clear();

        // Membership set of the same hits, so callers can test "was this slot already returned?"
        // in O(1) instead of rescanning the list.
        HashSet<int> hitSet = t_hitSetScratch ??= [];
        hitSet.Clear();

        if (graph.EntrySlot < 0 || graph.NeighborSlots.Length == 0 || excludeSlot == graph.EntrySlot)
        {
            return hits;
        }

        // Traversal state is per-THREAD scratch, cleared and reused: a search must not allocate its
        // search state. One search at a time per thread, so the buffers cannot alias.
        int[] visitedStamp = t_visitedStamp ??= [];
        if (visitedStamp.Length < graph.NeighborSlots.Length)
        {
            visitedStamp = new int[graph.NeighborSlots.Length];
            t_visitedStamp = visitedStamp;
            t_visitedStampId = 0;
        }

        int stamp = ++t_visitedStampId;
        if (stamp == int.MaxValue)
        {
            // A wrap would make stale marks look current, so start over on a cleared array.
            Array.Clear(visitedStamp);
            t_visitedStampId = stamp = 1;
        }

        visitedStamp[graph.EntrySlot] = stamp;
        counters?.Visit();

        PriorityQueue<int, float> frontier = t_frontierScratch ??= new PriorityQueue<int, float>();
        frontier.Clear();

        PriorityQueue<int, float> best = t_bestScratch ??= new PriorityQueue<int, float>();
        best.Clear();

        // Cosine evaluates every neighbour against the SAME query, so the query's squared norm is
        // hoisted out of the traversal: one reduction instead of one per candidate, and the
        // accumulation order is unchanged so the distances are bit-identical.
        bool cosine = _config.DistanceFunction == DistanceFunction.Cosine;
        float querySquaredNorm = cosine ? DistanceMetrics.SquaredNorm(query) : 0f;

        // Issue #966: a quantized index traverses the byte codes instead of the float32 vectors. The snapshot is
        // read once, so one traversal never mixes the two — and an unquantized index pays one null check.
        QuantizedVectors? quantized = _quantized;

        float entryDistance = quantized is null
            ? DistanceTo(query, graph.EntrySlot, cosine, querySquaredNorm)
            : QuantizedDistanceTo(query, graph.EntrySlot, quantized);
        counters?.CountDistance();
        frontier.Enqueue(graph.EntrySlot, entryDistance);
        best.Enqueue(graph.EntrySlot, -entryDistance);

        while (frontier.TryPeek(out int current, out float currentDistance))
        {
            // Once the closest unexpanded node is worse than the beam's worst hit, no improvement is possible.
            if (best.Count >= beam && best.TryPeek(out _, out float negativeWorst) && currentDistance > -negativeWorst)
            {
                break;
            }

            frontier.Dequeue();

            foreach (int neighbor in graph.NeighborSlots[current])
            {
                if (neighbor == excludeSlot || visitedStamp[neighbor] == stamp)
                {
                    continue;
                }

                visitedStamp[neighbor] = stamp;
                counters?.Visit();

                float distance = quantized is null
                    ? DistanceTo(query, neighbor, cosine, querySquaredNorm)
                    : QuantizedDistanceTo(query, neighbor, quantized);
                counters?.CountDistance();
                if (best.Count < beam)
                {
                    frontier.Enqueue(neighbor, distance);
                    best.Enqueue(neighbor, -distance);
                }
                else
                {
                    best.TryPeek(out _, out float worst);
                    if (distance < -worst)
                    {
                        frontier.Enqueue(neighbor, distance);
                        best.Enqueue(neighbor, -distance);
                        best.Dequeue();
                    }
                }
            }
        }

        while (best.TryDequeue(out int slot, out float negativeDistance))
        {
            hits.Add((slot, -negativeDistance));
            hitSet.Add(slot);
        }
        // The loop ends either because the frontier drained (nothing better is reachable: the beam
        // exhausted the graph) or because the beam bound was hit (the beam cut the list).
        if (counters is not null)
        {
            counters.FrontierDrained = frontier.Count == 0;
        }

        hits.Sort(static (a, b) =>
        {
            int byDistance = a.Distance.CompareTo(b.Distance);
            return byDistance != 0 ? byDistance : a.Slot.CompareTo(b.Slot);
        });

        return hits;
    }

    /// <summary>Greedy search whose query is an indexed vector (used during construction).</summary>
    private List<(int Slot, float Distance)> GreedySearchSlot(int slot, int beam, List<int>[] neighborSlots, int entrySlot)
    {
        var query = _data.AsSpan(slot * _config.Dimensions, _config.Dimensions);
        return GreedySearchCore(query, beam, new Graph(neighborSlots, entrySlot, _length), slot);
    }

    /// <summary>
    /// Per-query work counters. A class (not a struct) so the traversal mutates one instance and the
    /// plain search path can pass null and allocate nothing.
    /// </summary>
    private sealed class SearchCounters
    {
        /// <summary>Gets the number of distances computed.</summary>
        public long DistanceComputations { get; private set; }

        /// <summary>Gets the number of nodes marked visited (the entry point included).</summary>
        public long Visited { get; private set; }

        /// <summary>Gets or sets a value indicating whether the traversal drained the frontier.</summary>
        public bool FrontierDrained { get; set; }

        /// <summary>Gets or sets the beam width the last filtered attempt used (issue #965).</summary>
        public int BeamUsed { get; set; }

        /// <summary>Gets or sets how many candidates the last filtered attempt's traversal produced (issue #965).</summary>
        public int Fetched { get; set; }

        /// <summary>Gets or sets how many candidates the filter rejected in the last filtered attempt (issue #965).</summary>
        public int Rejected { get; set; }

        /// <summary>Gets or sets how many tombstoned candidates the last filtered attempt skipped (issue #965).</summary>
        public int TombstoneRejected { get; set; }

        /// <summary>Gets or sets how many times a filtered search doubled its beam and ran the traversal again.</summary>
        public int Refills { get; set; }

        /// <summary>Count one distance computation.</summary>
        public void CountDistance() => DistanceComputations++;

        /// <summary>Count one visited node.</summary>
        public void Visit() => Visited++;

        /// <summary>Record that there was nothing to traverse at all.</summary>
        public void MarkDrained() => FrontierDrained = true;
    }
}
