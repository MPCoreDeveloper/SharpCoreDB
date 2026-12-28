// <copyright file="DiskAnnIndex.Store.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.VectorSearch.Index;

using SharpCoreDB.VectorSearch;
using SharpCoreDB.VectorSearch.Artifacts;

/// <summary>Vector store, lifecycle and manifest for <see cref="DiskAnnIndex"/>.</summary>
public sealed partial class DiskAnnIndex
{
    /// <inheritdoc />
    public ArtifactManifest Manifest
    {
        get
        {
            if (_manifest is null)
            {
                var parameters = new Dictionary<string, CanonicalParam>(StringComparer.Ordinal)
                {
                    ["MaxNeighbors"] = _config.MaxNeighbors,
                    ["ConstructionSearchListSize"] = _config.ConstructionSearchListSize,
                    ["QuerySearchListSize"] = _config.QuerySearchListSize,
                    ["Alpha"] = CanonicalParam.Ratio(_config.Alpha),
                    ["TargetRecall"] = CanonicalParam.Ratio(_config.TargetRecall),
                    ["BuildPasses"] = _config.BuildPasses,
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
                    buildParameters: parameters,
                    // Issue #966: the quantization and the rescore depth are physical knobs of the traversal, so they
                    // are recorded in the plan and two quantized builds are two artifacts. The unquantized default
                    // records neither (both null), which is exactly what a manifest created before this change
                    // carried — its artifact id does not move.
                    quantization: _config.Quantization.ToManifestName(),
                    rescoreDepth: IsQuantized ? _config.RescoreDepth : null);
            }

            return _manifest;
        }
    }

    /// <inheritdoc />
    public void Add(long id, ReadOnlySpan<float> vector)
    {
        if (vector.Length != _config.Dimensions)
        {
            throw new ArgumentException(
                $"Vector has {vector.Length} dimensions, index requires {_config.Dimensions}");
        }

        for (int i = 0; i < vector.Length; i++)
        {
            if (!float.IsFinite(vector[i]))
            {
                throw new ArgumentException($"Vector for id {id} holds a non-finite value at index {i}");
            }
        }

        lock (_writeLock)
        {
            if (_idToSlot.TryGetValue(id, out int existing))
            {
                vector.CopyTo(_data.AsSpan(existing * _config.Dimensions, _config.Dimensions));

                // Issue #966: the code has to follow the vector, or the traversal would keep measuring the old row.
                WriteCode(existing, vector);
                Invalidate();
                return;
            }

            if (_length == _capacity)
            {
                Grow();
            }

            int slot = _length;
            vector.CopyTo(_data.AsSpan(slot * _config.Dimensions, _config.Dimensions));
            WriteCode(slot, vector);
            _ids[slot] = id;
            _idToSlot[id] = slot;
            _length++;
            _liveCount++;
            _manifest = null;

            if (_graph is null)
            {
                // Nothing built yet: the next search builds the graph over everything, including this row.
                return;
            }

            InsertSlotIntoGraph(slot);
        }
    }

    /// <inheritdoc />
    public bool Remove(long id)
    {
        lock (_writeLock)
        {
            if (!_idToSlot.Remove(id, out int slot))
            {
                return false;
            }

            _ids[slot] = Tombstone;
            _liveCount--;
            _manifest = null;
            _tombstones++;

            // A tombstoned slot stays in the graph's edges (traversal skips it when it builds results),
            // so a few deletes cost nothing. Past the first threshold the graph is rebuilt from the live
            // rows; past the second the storage itself is rewritten, because a churned index would
            // otherwise keep every dead slot.
            if (_graph is not null && _tombstones > TombstoneRebuildThreshold)
            {
                _graph = null;
                _tombstones = 0;
            }

            if (TombstoneCount > 2 * TombstoneRebuildThreshold)
            {
                Compact();
            }

            return true;
        }
    }

    /// <inheritdoc />
    public void Clear()
    {
        lock (_writeLock)
        {
            _idToSlot.Clear();
            _capacity = 4;
            _data = new float[_capacity * _config.Dimensions];
            _ids = new long[_capacity];
            _length = 0;
            _liveCount = 0;
            _graph = null;
            _manifest = null;
            _tombstones = 0;

            // Issue #966: the codes described vectors that are gone; the next build re-calibrates from scratch.
            _quantized = null;
        }
    }

    /// <inheritdoc />
    public void Dispose() => Clear();

    private void Invalidate()
    {
        _graph = null;
        _manifest = null;
    }

    private void Grow()
    {
        int newCapacity = _capacity * 2;
        var newData = new float[newCapacity * _config.Dimensions];
        var newIds = new long[newCapacity];
        Array.Copy(_data, newData, (long)_length * _config.Dimensions);
        Array.Copy(_ids, newIds, _length);
        _data = newData;
        _ids = newIds;

        // Issue #966: the code store is capacity-sized for the same reason the vector store is, so a slot appended
        // after the grow has somewhere to write its code.
        if (_quantized is { } quantized)
        {
            int dimensions = _config.Dimensions;
            var grownCodes = new byte[newCapacity * dimensions];
            Array.Copy(quantized.Codes, grownCodes, (long)_length * dimensions);
            _quantized = new QuantizedVectors(quantized.Quantizer, grownCodes);
        }

        // The published graph's neighbour array is capacity-sized, so it has to grow with the store or
        // an incremental insert would have nowhere to put the new slot's edges.
        if (_graph is { } graph)
        {
            var grownSlots = new List<int>[newCapacity];
            Array.Copy(graph.NeighborSlots, grownSlots, graph.NeighborSlots.Length);
            _graph = new Graph(grownSlots, graph.EntrySlot, graph.Length);
        }

        _capacity = newCapacity;
    }
}
