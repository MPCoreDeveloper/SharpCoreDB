// <copyright file="DiskAnnIndex.Incremental.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore vector_diskann.rs incremental insert.
// </copyright>

namespace SharpCoreDB.VectorSearch.Index;

using SharpCoreDB.VectorSearch;

/// <summary>
/// Incremental maintenance of a built Vamana graph: a new vector is linked into the existing graph
/// instead of invalidating it, and a deletion tombstones a slot and only forces a rebuild once the
/// tombstones outnumber the live rows by enough to matter.
/// </summary>
/// <remarks>
/// <para>
/// The insert is exactly DiskANN's: search the graph for the new vector's neighbourhood, robust-prune
/// that neighbourhood into the new node's edges, then add the reverse edge to each chosen neighbour and
/// prune each of those lists once. Only the touched lists change, so an insert costs a beam search plus
/// a handful of prunes rather than a full rebuild.
/// </para>
/// <para>
/// A rebuilt graph object is published instead of mutating the one readers hold: a concurrent search
/// keeps the snapshot it captured and therefore never sees a half-linked node. The neighbour array is
/// sized to the storage capacity, so an insert never has to copy it.
/// </para>
/// </remarks>
public sealed partial class DiskAnnIndex
{
    /// <summary>
    /// How many tombstones may accumulate before the graph is rebuilt (10 % of the live rows, with a
    /// floor so a small index does not rebuild on every delete).
    /// </summary>
    private int TombstoneRebuildThreshold => Math.Max(64, _liveCount / 10);

    /// <summary>
    /// Link a freshly appended slot into the graph that is already published.
    /// </summary>
    /// <param name="newSlot">The slot of the new vector (already written to the store).</param>
    private void InsertSlotIntoGraph(int newSlot)
    {
        Graph graph = _graph
            ?? throw new InvalidOperationException("an incremental insert needs a published graph");

        int r = _config.MaxNeighbors;

        if (graph.EntrySlot < 0)
        {
            // The first live vector becomes the entry point; there is nothing to link to yet.
            _graph = new Graph(graph.NeighborSlots, newSlot, _length);
            return;
        }

        // 1. The new vector's neighbourhood in the current graph (the new slot is excluded because it
        //    is not reachable yet).
        List<(int Slot, float Distance)> hits = GreedySearchCore(
            SlotVector(newSlot),
            _config.ConstructionSearchListSize,
            graph,
            excludeSlot: newSlot);

        // 2. Its own edges: robust prune of the neighbourhood it found.
        var candidates = new List<(int Slot, float Distance)>(hits.Count);
        foreach ((int slot, float distance) in hits)
        {
            if (slot != newSlot)
            {
                candidates.Add((slot, distance));
            }
        }

        List<int> pruned = RobustPrune(newSlot, candidates, _config.Alpha, r);
        List<int> newList = graph.NeighborSlots[newSlot] ??= new List<int>(r);
        newList.Clear();
        foreach (int slot in pruned)
        {
            newList.Add(slot);
        }

        // 3. The reverse edges. Each chosen neighbour gets the new node and is pruned once if it
        //    overflows; iterating `pruned` (not a set) keeps the order deterministic.
        foreach (int target in pruned)
        {
            List<int> list = graph.NeighborSlots[target] ??= new List<int>(r);
            if (list.Contains(newSlot))
            {
                continue;
            }

            list.Add(newSlot);
            if (list.Count <= r)
            {
                continue;
            }

            var targetCandidates = new List<(int Slot, float Distance)>(list.Count);
            foreach (int slot in list)
            {
                targetCandidates.Add((slot, DistanceSlotToSlot(target, slot)));
            }

            List<int> targetPruned = RobustPrune(target, targetCandidates, _config.Alpha, r);
            list.Clear();
            foreach (int slot in targetPruned)
            {
                list.Add(slot);
            }
        }

        // Publish the new snapshot: same neighbour arrays, one more row, same entry point.
        _graph = new Graph(graph.NeighborSlots, graph.EntrySlot, _length);
    }
}
