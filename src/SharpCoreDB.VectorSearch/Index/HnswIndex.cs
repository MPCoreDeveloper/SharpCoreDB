// <copyright file="HnswIndex.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using SharpCoreDB.Diagnostics;
using SharpCoreDB.VectorSearch; // for VectorSearchOptions.BuildResult
using SharpCoreDB.VectorSearch.Artifacts;

/// <summary>
/// Hierarchical Navigable Small World (HNSW) approximate nearest neighbor index.
/// <para>
/// Algorithm based on "Efficient and robust approximate nearest neighbor search using
/// Hierarchical Navigable Small World graphs" (Malkov &amp; Yashunin, 2018).
/// </para>
/// <para>
/// Thread safety: concurrent reads are lock-free via <see cref="ConcurrentDictionary{TKey,TValue}"/>
/// and volatile neighbor arrays. Writes (Insert/Remove) are serialized via <see cref="Lock"/>.
/// </para>
/// </summary>
public sealed class HnswIndex : IVerifiableIndex, IVectorDiagnosable
{
    /// <summary>Engine id recorded in an artifact manifest.</summary>
    public const string EngineId = "hnsw";

    /// <summary>Engine revision (this pure-C# HNSW implementation).</summary>
    public const string EngineRevision = "1.0.0-csharp-hnsw";

    /// <summary>The envelope feature bit an HNSW artifact requires.</summary>
    public const string FeatureBit = ArtifactFeatures.Hnsw;

    private readonly ConcurrentDictionary<long, HnswNode> _nodes = new();
    private readonly HnswConfig _config;
    private readonly Lock _writeLock = new();
    private readonly Random _levelRng;

    private volatile HnswNode? _entryPoint;
    private volatile int _maxLevel;

    /// <summary>
    /// Munarium-inspired immutable manifest. Computed once on first access or after build.
    /// </summary>
    private ArtifactManifest? _manifest;

    /// <summary>
    /// Initializes a new HNSW index with the specified configuration.
    /// </summary>
    /// <param name="config">HNSW parameters (M, efConstruction, dimensions, etc.).</param>
    /// <param name="seed">Optional RNG seed for deterministic level assignment (testing).</param>
    public HnswIndex(HnswConfig config, int? seed = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();
        _config = config;
        // Non-security random source for HNSW level assignment; an optional deterministic
        // seed is honored so tests are reproducible.
        _levelRng = seed.HasValue ? new Random(seed.Value) : new Random(); // NOSONAR:S2245
    }

    /// <inheritdoc />
    public VectorIndexType IndexType => VectorIndexType.Hnsw;

    /// <inheritdoc />
    public int Count => _nodes.Count;

    /// <inheritdoc />
    public int Dimensions => _config.Dimensions;

    /// <inheritdoc />
    public DistanceFunction DistanceFunction => _config.DistanceFunction;

    /// <summary>Gets the current maximum layer in the graph.</summary>
    public int MaxLevel => _maxLevel;

    /// <summary>Gets the HNSW configuration for this index.</summary>
    public HnswConfig Config => _config;

    /// <inheritdoc />
    public ArtifactManifest Manifest
    {
        get
        {
            if (_manifest is null)
            {
                var parameters = new Dictionary<string, CanonicalParam>(StringComparer.Ordinal)
                {
                    ["M"] = _config.M,
                    ["EfConstruction"] = _config.EfConstruction,
                    ["EfSearch"] = _config.EfSearch,
                };

                _manifest = IndexArtifact.CreateManifest(
                    IndexType,
                    Dimensions,
                    Count,
                    DistanceFunction,
                    EngineId,
                    EngineRevision,
                    FeatureBit,
                    VectorKind.Approximate,
                    graphParameters: parameters,
                    buildParameters: parameters);
            }

            return _manifest;
        }
    }

    /// <inheritdoc />
    public BuildResult Verify(ArtifactManifest expectedManifest)
    {
        ArgumentNullException.ThrowIfNull(expectedManifest);
        return IndexArtifact.Verify(Manifest, expectedManifest);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Returns the CANONICAL bytes whose SHA-256 is the artifact id — the same document
    /// <see cref="ArtifactManifest.CanonicalBytes"/> hashes and <see cref="ArtifactVerifier.VerifyManifestBytes"/>
    /// checks on the open path. A plain <c>JsonSerializer.Serialize</c> here would emit a different
    /// document (pretty-printed, with the live audit timestamp, without the pinned audit fields), so the
    /// manifest this index wrote could never pass the library's own verification.
    /// </remarks>
    public byte[] SerializeManifest() => Manifest.CanonicalBytes();

    /// <inheritdoc />
    public long EstimatedMemoryBytes
    {
        get
        {
            long total = 256; // Base overhead
            foreach (var (_, node) in _nodes)
            {
                total += node.EstimatedBytes;
            }

            return total;
        }
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Add(long id, ReadOnlySpan<float> vector)
    {
        _manifest = null;
        if (vector.Length != _config.Dimensions)
        {
            throw new ArgumentException(
                $"Vector has {vector.Length} dimensions, index requires {_config.Dimensions}");
        }

        int nodeLevel = RandomLevel();
        var newNode = new HnswNode(id, vector, nodeLevel);

        lock (_writeLock)
        {
            if (!_nodes.TryAdd(id, newNode))
            {
                throw new ArgumentException($"Vector with id {id} already exists in the index");
            }

            var ep = _entryPoint;

            // First node — becomes entry point
            if (ep is null)
            {
                _entryPoint = newNode;
                _maxLevel = nodeLevel;
                return;
            }

            float[] queryVec = newNode.Vector;

            // Phase 1: Greedy traverse from top to the node's insertion layer
            var currentBest = ep;
            float currentDist = ComputeDistance(queryVec, ep.Vector);

            for (int layer = _maxLevel; layer > nodeLevel; layer--)
            {
                (currentBest, currentDist) = GreedyClosest(queryVec, currentBest, currentDist, layer);
            }

            // Phase 2: Insert at each layer from nodeLevel down to 0
            for (int layer = Math.Min(nodeLevel, _maxLevel); layer >= 0; layer--)
            {
                int maxConn = layer == 0 ? _config.EffectiveMaxM0 : _config.M;

                // Search for candidates at this layer
                var candidates = SearchLayer(queryVec, currentBest, _config.EfConstruction, layer, counters: null, out _);

                // Select best neighbors
                var selectedIds = SelectNeighbors(queryVec, candidates, maxConn);

                // Set this node's neighbors at this layer
                SetNeighbors(newNode, layer, selectedIds);

                // Bidirectional: add this node as neighbor to each selected node
                foreach (long neighborId in selectedIds)
                {
                    if (_nodes.TryGetValue(neighborId, out var neighborNode))
                    {
                        AddNeighborBidirectional(neighborNode, newNode.Id, queryVec, layer, maxConn);
                    }
                }

                // Update traversal start for next layer down
                if (candidates.Count > 0)
                {
                    if (_nodes.TryGetValue(candidates[0].Id, out var closest))
                    {
                        currentBest = closest;
                        currentDist = candidates[0].Distance;
                    }
                }
            }

            // Update entry point if new node has a higher level
            if (nodeLevel > _maxLevel)
            {
                _maxLevel = nodeLevel;
                _entryPoint = newNode;
            }
        }
    }

    /// <inheritdoc />
    public bool Remove(long id)
    {
        _manifest = null;
        lock (_writeLock)
        {
            if (!_nodes.TryRemove(id, out var removedNode))
                return false;

            // Remove this node from all neighbors' connection lists
            for (int layer = 0; layer <= removedNode.MaxLayer; layer++)
            {
                long[] neighbors = removedNode.Neighbors[layer];
                foreach (long neighborId in neighbors)
                {
                    if (_nodes.TryGetValue(neighborId, out var neighborNode))
                    {
                        RemoveFromNeighborList(neighborNode, id, layer);
                    }
                }
            }

            // If we removed the entry point, pick a new one
            if (_entryPoint?.Id == id)
            {
                _entryPoint = null;
                _maxLevel = 0;

                // Find the node with the highest layer to become new entry
                foreach (var (_, node) in _nodes)
                {
                    if (node.MaxLayer > _maxLevel || _entryPoint is null)
                    {
                        _maxLevel = node.MaxLayer;
                        _entryPoint = node;
                    }
                }
            }

            return true;
        }
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public IReadOnlyList<VectorSearchResult> Search(ReadOnlySpan<float> query, int k)
        => SearchCore(query, k, counters: null, out _, out _);

    /// <inheritdoc />
    /// <remarks>
    /// Decided in issue #965: HNSW refuses a filtered search explicitly. Its descent is one greedy list per layer —
    /// there is no refill loop that could widen the beam, so dropping the rejected ids out of the top-k would return
    /// a shorter answer than k without saying so, which is the rule this epic refuses. The caller takes the scan path
    /// (recorded in the spec's edge cases) until a predicated HNSW beam exists.
    /// </remarks>
    /// <exception cref="NotSupportedException">A filter was given: HNSW cannot evaluate one (issue #965).</exception>
    public IReadOnlyList<VectorSearchResult> Search(ReadOnlySpan<float> query, int k, IVectorCandidateFilter? filter)
        => filter is null
            ? Search(query, k)
            : throw new NotSupportedException(
                "HnswIndex does not support a filtered vector search (issue #965); the caller must scan.");

    /// <summary>
    /// The graph search, with the diagnostics that explain its answer: the ef it used, the nodes it
    /// visited, the distances it computed, and whether layer 0 drained or the beam cut the list.
    /// </summary>
    /// <param name="query">The query vector. Length must equal <see cref="Dimensions"/>.</param>
    /// <param name="k">Maximum number of results.</param>
    /// <returns>The candidates plus their diagnostics.</returns>
    public CandidateBatch<VectorSearchResult> SearchDiagnosed(ReadOnlySpan<float> query, int k)
    {
        var counters = new HnswSearchCounters();
        IReadOnlyList<VectorSearchResult> results = SearchCore(query, k, counters, out int fetched, out int rejected);
        int ef = Math.Max(_config.EfSearch, k);

        return new CandidateBatch<VectorSearchResult>(
            results,
            new CandidateDiagnostics
            {
                Requested = k,
                CandidateLimit = ef,
                Fetched = fetched,
                Accepted = results.Count,
                Rejected = rejected,
                RejectionReason = rejected > 0 ? "rank_cutoff" : null,
                DistanceComputations = counters.DistanceComputations,
                Visited = counters.Visited,
                SearchList = ef,
                Exhausted = counters.FrontierDrained,
            });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private IReadOnlyList<VectorSearchResult> SearchCore(
        ReadOnlySpan<float> query,
        int k,
        HnswSearchCounters? counters,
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

        var ep = _entryPoint;
        if (ep is null)
        {
            // Nothing to search: exhausted rather than cut.
            counters?.MarkDrained();
            return [];
        }

        float[] queryArr = query.ToArray();

        // Phase 1: Greedy traverse from top layer to layer 1
        var currentBest = ep;
        float currentDist = ComputeDistance(queryArr, ep.Vector);
        counters?.CountDistance();

        for (int layer = _maxLevel; layer > 0; layer--)
        {
            (currentBest, currentDist) = GreedyClosest(queryArr, currentBest, currentDist, layer, counters);
        }

        // Phase 2: Search layer 0 with ef = max(efSearch, k)
        int ef = Math.Max(_config.EfSearch, k);
        var candidates = SearchLayer(queryArr, currentBest, ef, layer: 0, counters, out bool drained);
        if (counters is not null)
        {
            counters.FrontierDrained = drained;
        }

        fetched = candidates.Count;

        // Return top-k from candidates
        int resultCount = Math.Min(k, candidates.Count);
        rejected = fetched - resultCount;

        var results = new VectorSearchResult[resultCount];
        for (int i = 0; i < resultCount; i++)
        {
            results[i] = candidates[i];
        }

        return results;
    }

    /// <inheritdoc />
    public void Clear()
    {
        lock (_writeLock)
        {
            _nodes.Clear();
            _entryPoint = null;
            _maxLevel = 0;
            _manifest = null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Clear();
    }

    // ──────────────────────────────────────────────────────────────────
    // Persistence: Snapshot / Restore for serialization
    // ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates a read-only snapshot of the graph for serialization.
    /// </summary>
    public HnswSnapshot GetSnapshot()
    {
        var nodes = new List<HnswNodeSnapshot>(_nodes.Count);
        foreach (var (_, node) in _nodes)
        {
            nodes.Add(new HnswNodeSnapshot(node.Id, node.Vector, node.MaxLayer, node.Neighbors));
        }

        return new HnswSnapshot(_entryPoint?.Id ?? -1, nodes);
    }

    /// <summary>
    /// Restores a node directly into the graph during deserialization.
    /// Bypasses the normal insert algorithm — assumes neighbor lists are already correct.
    /// </summary>
    /// <param name="id">Node identifier.</param>
    /// <param name="vector">Vector data.</param>
    /// <param name="maxLayer">Maximum layer for this node.</param>
    /// <param name="neighbors">Pre-built neighbor arrays per layer.</param>
    /// <param name="isEntryPoint">Whether this node is the graph entry point.</param>
    public void RestoreNode(long id, float[] vector, int maxLayer, long[][] neighbors, bool isEntryPoint)
    {
        _manifest = null;
        var node = new HnswNode(id, vector, maxLayer);
        node.Neighbors = neighbors;
        _nodes[id] = node;

        if (isEntryPoint || _entryPoint is null)
        {
            _entryPoint = node;
            if (maxLayer > _maxLevel)
                _maxLevel = maxLayer;
        }

        if (maxLayer > _maxLevel)
            _maxLevel = maxLayer;
    }

    // ──────────────────────────────────────────────────────────────────
    // Private: Core HNSW algorithm methods
    // ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// Greedy traversal at a single layer — walks to the closest node to the query.
    /// Returns the closest node and its distance.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private (HnswNode Node, float Distance) GreedyClosest(
        float[] query, HnswNode startNode, float startDist, int layer, HnswSearchCounters? counters = null)
    {
        var current = startNode;
        float currentDist = startDist;
        bool improved = true;

        while (improved)
        {
            improved = false;
            long[] neighbors = current.Neighbors.Length > layer
                ? current.Neighbors[layer]
                : [];

            foreach (long neighborId in neighbors)
            {
                if (_nodes.TryGetValue(neighborId, out var neighborNode))
                {
                    float dist = ComputeDistance(query, neighborNode.Vector);
                    counters?.CountDistance();
                    counters?.Visit();
                    if (dist < currentDist)
                    {
                        current = neighborNode;
                        currentDist = dist;
                        improved = true;
                    }
                }
            }
        }

        return (current, currentDist);
    }

    /// <summary>
    /// Searches a single layer for the ef nearest neighbors to the query vector.
    /// Uses a priority-queue-based beam search (candidate set + result set).
    /// Returns results sorted by ascending distance.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private List<VectorSearchResult> SearchLayer(
        float[] query,
        HnswNode entryNode,
        int ef,
        int layer,
        HnswSearchCounters? counters,
        out bool drained)
    {
        var visited = new HashSet<long> { entryNode.Id };
        float entryDist = ComputeDistance(query, entryNode.Vector);
        counters?.CountDistance();
        counters?.Visit();

        // Candidates: min-heap (closest first for expansion)
        var candidates = new PriorityQueue<long, float>();
        candidates.Enqueue(entryNode.Id, entryDist);

        // Results: max-heap via TopKHeap (worst at root for easy eviction)
        var results = new TopKHeap(ef);
        results.TryAdd(entryNode.Id, entryDist);

        while (candidates.Count > 0)
        {
            candidates.TryDequeue(out long candidateId, out float candidateDist);

            // If the closest candidate is farther than the worst result, we're done
            if (candidateDist > results.WorstDistance)
                break;

            if (!_nodes.TryGetValue(candidateId, out var candidateNode))
                continue;

            long[] neighbors = candidateNode.Neighbors.Length > layer
                ? candidateNode.Neighbors[layer]
                : [];

            foreach (long neighborId in neighbors)
            {
                if (!visited.Add(neighborId))
                    continue;

                counters?.Visit();

                if (!_nodes.TryGetValue(neighborId, out var neighborNode))
                    continue;

                float dist = ComputeDistance(query, neighborNode.Vector);
                counters?.CountDistance();

                // Add to results if there's room or it's better than the worst
                if (results.Count < ef || dist < results.WorstDistance)
                {
                    candidates.Enqueue(neighborId, dist);
                    results.TryAdd(neighborId, dist);
                }
            }
        }

        // The loop ends either because the candidate queue drained (the graph is exhausted) or because
        // the closest remaining candidate was worse than the worst result (the beam cut the list).
        drained = candidates.Count == 0;

        return [.. results.ToSortedArray()];
    }

    /// <summary>
    /// Selects the best neighbors from a candidate list using the simple heuristic:
    /// pick the closest maxConn candidates.
    /// </summary>
    private static long[] SelectNeighbors(
        float[] query, List<VectorSearchResult> candidates, int maxConn)
    {
        int count = Math.Min(candidates.Count, maxConn);
        var selected = new long[count];

        for (int i = 0; i < count; i++)
        {
            selected[i] = candidates[i].Id;
        }

        return selected;
    }

    /// <summary>
    /// Sets the neighbor list for a node at a specific layer (atomic replace).
    /// </summary>
    private static void SetNeighbors(HnswNode node, int layer, long[] neighborIds)
    {
        var neighbors = node.Neighbors;
        if (layer < neighbors.Length)
        {
            // Clone the outer array, replace the target layer, atomic swap
            var updated = new long[neighbors.Length][];
            Array.Copy(neighbors, updated, neighbors.Length);
            updated[layer] = neighborIds;
            node.Neighbors = updated;
        }
    }

    /// <summary>
    /// Adds a new neighbor to an existing node's connection list at the given layer.
    /// If the neighbor list exceeds maxConn, prunes the farthest connection.
    /// </summary>
    private void AddNeighborBidirectional(
        HnswNode node, long newNeighborId, float[] newNeighborVec, int layer, int maxConn)
    {
        var neighbors = node.Neighbors;
        if (layer >= neighbors.Length)
            return;

        long[] currentNeighbors = neighbors[layer];

        // Check if already connected
        if (Array.IndexOf(currentNeighbors, newNeighborId) >= 0)
            return;

        if (currentNeighbors.Length < maxConn)
        {
            // Room available — just append
            var expanded = new long[currentNeighbors.Length + 1];
            Array.Copy(currentNeighbors, expanded, currentNeighbors.Length);
            expanded[^1] = newNeighborId;
            SetNeighbors(node, layer, expanded);
        }
        else
        {
            // Full — evaluate whether new neighbor is better than the worst existing one
            float newDist = ComputeDistance(node.Vector, newNeighborVec);
            float worstDist = 0f;
            int worstIdx = -1;

            for (int i = 0; i < currentNeighbors.Length; i++)
            {
                if (_nodes.TryGetValue(currentNeighbors[i], out var existing))
                {
                    float dist = ComputeDistance(node.Vector, existing.Vector);
                    if (dist > worstDist)
                    {
                        worstDist = dist;
                        worstIdx = i;
                    }
                }
                else
                {
                    // Stale reference — replace it
                    worstIdx = i;
                    worstDist = float.MaxValue;
                }
            }

            if (worstIdx >= 0 && newDist < worstDist)
            {
                var replaced = new long[currentNeighbors.Length];
                Array.Copy(currentNeighbors, replaced, currentNeighbors.Length);
                replaced[worstIdx] = newNeighborId;
                SetNeighbors(node, layer, replaced);
            }
        }
    }

    /// <summary>
    /// Removes a node ID from another node's neighbor list at the given layer.
    /// </summary>
    private static void RemoveFromNeighborList(HnswNode node, long removeId, int layer)
    {
        var neighbors = node.Neighbors;
        if (layer >= neighbors.Length)
            return;

        long[] currentNeighbors = neighbors[layer];
        int idx = Array.IndexOf(currentNeighbors, removeId);
        if (idx < 0)
            return;

        // Build new array without the removed ID
        var updated = new long[currentNeighbors.Length - 1];
        int dest = 0;
        for (int i = 0; i < currentNeighbors.Length; i++)
        {
            if (i != idx)
            {
                updated[dest++] = currentNeighbors[i];
            }
        }

        SetNeighbors(node, layer, updated);
    }

    /// <summary>
    /// Generates a random layer for a new node using the standard HNSW probability
    /// distribution: floor(-ln(uniform) × levelMultiplier).
    /// </summary>
    private int RandomLevel()
    {
        double r;
        lock (_levelRng)
        {
            r = _levelRng.NextDouble();
        }

        // Avoid log(0)
        if (r < double.Epsilon)
            r = double.Epsilon;

        return (int)(-Math.Log(r) * _config.EffectiveLevelMultiplier);
    }

    /// <summary>
    /// Computes distance between two vectors using the configured distance function.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float ComputeDistance(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        return DistanceMetrics.Compute(a, b, _config.DistanceFunction);
    }

    /// <summary>
    /// Per-query work counters. A class so the search mutates one instance and the plain path passes
    /// null and allocates nothing.
    /// </summary>
    private sealed class HnswSearchCounters
    {
        /// <summary>Gets the number of distances computed.</summary>
        public long DistanceComputations { get; private set; }

        /// <summary>Gets the number of nodes examined.</summary>
        public long Visited { get; private set; }

        /// <summary>Gets or sets a value indicating whether layer 0 drained instead of being cut.</summary>
        public bool FrontierDrained { get; set; }

        /// <summary>Count one distance computation.</summary>
        public void CountDistance() => DistanceComputations++;

        /// <summary>Count one examined node.</summary>
        public void Visit() => Visited++;

        /// <summary>Record that there was nothing to search.</summary>
        public void MarkDrained() => FrontierDrained = true;
    }
}
