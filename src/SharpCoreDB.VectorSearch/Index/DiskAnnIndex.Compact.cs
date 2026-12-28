// <copyright file="DiskAnnIndex.Compact.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.VectorSearch.Index;

using SharpCoreDB.VectorSearch;

/// <summary>
/// Physical compaction of a <see cref="DiskAnnIndex"/>: rewrite the store without tombstoned slots.
/// </summary>
/// <remarks>
/// A delete tombstones a slot so a concurrent scan never sees a shifted row, and the graph is rebuilt
/// once the tombstones outnumber the live rows by enough to matter — but neither reclaims the arrays, so
/// a heavily churned index keeps its dead slots forever. Compaction rewrites the struct-of-arrays with
/// only the live rows, preserving every id and its vector; slots change, so the id-to-slot map and the
/// graph are rebuilt from scratch.
/// </remarks>
public sealed partial class DiskAnnIndex
{
    /// <summary>Gets the number of tombstoned slots still occupying storage.</summary>
    public int TombstoneCount => _length - _liveCount;

    /// <summary>
    /// Rewrite the store without tombstones. Ids and vectors are preserved; the graph is invalidated
    /// and rebuilt lazily on the next search.
    /// </summary>
    /// <returns>The number of slots that were removed.</returns>
    public int Compact()
    {
        lock (_writeLock)
        {
            int removed = _length - _liveCount;
            if (removed == 0)
            {
                return 0;
            }

            int dimensions = _config.Dimensions;
            var compactedIds = new long[_liveCount];
            var compactedData = new float[_liveCount * dimensions];

            int target = 0;
            for (int slot = 0; slot < _length; slot++)
            {
                if (_ids[slot] == Tombstone)
                {
                    continue;
                }

                Array.Copy(_data, slot * dimensions, compactedData, target * dimensions, dimensions);
                compactedIds[target] = _ids[slot];
                target++;
            }

            _ids = compactedIds;
            _data = compactedData;
            _length = _liveCount;
            _capacity = Math.Max(4, _liveCount);

            // Slots moved, so the id-to-slot map has to be rebuilt from the compacted order.
            _idToSlot.Clear();
            for (int slot = 0; slot < _ids.Length; slot++)
            {
                _idToSlot[_ids[slot]] = slot;
            }

            _graph = null;
            _manifest = null;
            _tombstones = 0;

            // Issue #966: every slot moved, so every code did too. Dropping the store makes the next build re-calibrate
            // on the compacted rows instead of traversing codes that describe other vectors.
            _quantized = null;

            return removed;
        }
    }
}
