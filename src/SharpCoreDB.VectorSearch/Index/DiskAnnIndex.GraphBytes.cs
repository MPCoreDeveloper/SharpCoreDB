// <copyright file="DiskAnnIndex.GraphBytes.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore vector_diskann.rs to_bytes/from_bytes.
// </copyright>

namespace SharpCoreDB.VectorSearch.Index;

using System.Buffers.Binary;
using SharpCoreDB.Serialization;
using SharpCoreDB.VectorSearch;
using SharpCoreDB.VectorSearch.Artifacts;

/// <summary>
/// The sealed-graph codec for <see cref="DiskAnnIndex"/>: vectors, ids, adjacency and entry slot in one
/// deterministic document, so a built Vamana graph can travel inside an artifact instead of being
/// rebuilt on every open.
/// </summary>
/// <remarks>
/// <para>
/// Layout, all little-endian: <c>[magic:8 "SCDNDG01"][version:u32][dimensions:i32][distance:i32]
/// [maxNeighbors:i32][constructionList:i32][queryList:i32][alpha:f64][entrySlot:i32][rows:i32]</c>, then
/// per row <c>[id:i64][float32 × dimensions]</c>, then the adjacency with slots as row indices: per row
/// <c>[neighborCount:i32][slot:i32 × count]</c>.
/// </para>
/// <para>
/// The bytes are only meaningful if row order equals slot order, so the writer compacts first when the
/// index carries tombstones. Every declared count is checked against the remaining bytes before an
/// allocation.
/// </para>
/// </remarks>
public sealed partial class DiskAnnIndex
{
    /// <summary>The graph component's magic bytes — declared once in <see cref="VectorStorageFormat.DiskAnnMagic"/>.</summary>
    public static ReadOnlySpan<byte> GraphMagic => VectorStorageFormat.DiskAnnMagic;

    /// <summary>The graph component format version this reader understands.</summary>
    public const int GraphVersion = 1;

    /// <summary>Header size: 8 + 4 (version) + 4×3 (dims, distance, maxNeighbors) + 4×2 (lists) + 8 (alpha) + 4×2 (entry, rows).</summary>
    public const int GraphHeaderSize = 48;

    /// <summary>
    /// Serialize the built graph (vectors + adjacency) as a sealed component.
    /// </summary>
    /// <remarks>
    /// Deterministic for the same build: rows are written in slot order after a compaction, so two
    /// builds of the same corpus produce the same bytes.
    /// </remarks>
    public byte[] ToGraphBytes()
    {
        lock (_writeLock)
        {
            if (IsQuantized)
            {
                // Issue #966: the v1 component has no room for the codes or the calibration, and reading it back would
                // build an exact graph under a manifest that says sq8 — a silent lie about what the artifact answers
                // with. Refusing keeps the two apart until the component grows a version for it.
                throw ArtifactException.Unsupported(
                    $"a diskann graph with quantization = '{_config.Quantization.ToManifestName()}' cannot travel " +
                    $"in the v{GraphVersion} graph component: its codes and calibration would be dropped on the way back");
            }

            if (TombstoneCount > 0)
            {
                // Row order must equal slot order for the adjacency to mean anything.
                Compact();
            }

            EnsureBuilt();

            int dimensions = _config.Dimensions;
            Graph graph = _graph ?? throw new InvalidOperationException("the graph could not be built");

            using var stream = new MemoryStream();
            stream.Write(GraphMagic);

            long alphaBits = BitConverter.DoubleToInt64Bits(_config.Alpha);
            WriteI32(stream, GraphVersion);
            WriteI32(stream, dimensions);
            WriteI32(stream, (int)_config.DistanceFunction);
            WriteI32(stream, _config.MaxNeighbors);
            WriteI32(stream, _config.ConstructionSearchListSize);
            WriteI32(stream, _config.QuerySearchListSize);
            WriteI64(stream, alphaBits);
            WriteI32(stream, graph.EntrySlot);

            int rows = _length;
            WriteI32(stream, rows);

            for (int slot = 0; slot < rows; slot++)
            {
                WriteI64(stream, _ids[slot]);
                Span<byte> node = stackalloc byte[dimensions * sizeof(float)];
                ReadOnlySpan<float> vector = SlotVector(slot);
                for (int d = 0; d < dimensions; d++)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(
                        node[(d * sizeof(float))..],
                        BitConverter.SingleToInt32Bits(vector[d]));
                }

                stream.Write(node);
            }

            for (int slot = 0; slot < rows; slot++)
            {
                List<int> neighbors = graph.NeighborSlots[slot] ?? [];
                WriteI32(stream, neighbors.Count);
                foreach (int neighbor in neighbors)
                {
                    WriteI32(stream, neighbor);
                }
            }

            return stream.ToArray();
        }
    }

    private static void WriteI32(Stream stream, int value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteI64(Stream stream, long value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    /// <summary>
    /// Reconstruct an index from a sealed graph component: vectors, ids, adjacency and entry slot.
    /// </summary>
    /// <param name="bytes">The component bytes.</param>
    /// <exception cref="ArtifactException">The bytes are not a DiskANN graph, or a declared value is
    /// inconsistent with them.</exception>
    public static DiskAnnIndex FromGraphBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < GraphHeaderSize)
        {
            throw ArtifactException.Integrity(
                $"diskann graph component is {bytes.Length} bytes, shorter than its {GraphHeaderSize}-byte header");
        }

        if (!bytes[..GraphMagic.Length].SequenceEqual(GraphMagic))
        {
            throw ArtifactException.Integrity("diskann graph component has the wrong magic");
        }

        uint version = CheckedBytes.LeU32At(bytes, 8, "diskann graph version");
        if (version != GraphVersion)
        {
            throw ArtifactException.Unsupported(
                $"diskann graph component version {version} is not the {GraphVersion} this reader understands");
        }

        int dimensions = CheckedBytes.LeI32At(bytes, 12, "diskann graph dimensions");
        if (dimensions <= 0)
        {
            throw ArtifactException.Invalid($"diskann graph component declares {dimensions} dimensions");
        }

        int distance = CheckedBytes.LeI32At(bytes, 16, "diskann graph distance function");
        if (!Enum.IsDefined(typeof(DistanceFunction), distance))
        {
            throw ArtifactException.Invalid($"diskann graph component declares distance function {distance}");
        }

        int maxNeighbors = CheckedBytes.LeI32At(bytes, 20, "diskann graph max neighbors");
        int constructionList = CheckedBytes.LeI32At(bytes, 24, "diskann graph construction list");
        int queryList = CheckedBytes.LeI32At(bytes, 28, "diskann graph query list");
        if (maxNeighbors <= 0 || constructionList <= 0 || queryList <= 0)
        {
            throw ArtifactException.Invalid("diskann graph component declares a non-positive graph parameter");
        }

        double alpha = BitConverter.Int64BitsToDouble(CheckedBytes.LeI64At(bytes, 32, "diskann graph alpha"));
        int entrySlot = CheckedBytes.LeI32At(bytes, 40, "diskann graph entry slot");
        int rows = CheckedBytes.LeI32At(bytes, 44, "diskann graph row count");

        if (rows < 0)
        {
            throw ArtifactException.Invalid($"diskann graph component declares {rows} rows");
        }

        if (entrySlot < 0 || (rows > 0 && entrySlot >= rows))
        {
            throw ArtifactException.Invalid(
                $"diskann graph component declares entry slot {entrySlot} for {rows} rows");
        }

        long rowBytes = CheckedBytes.CheckedSize(
            rows,
            sizeof(long) + ((long)dimensions * sizeof(float)),
            "diskann graph rows");
        if (rowBytes > bytes.Length - GraphHeaderSize)
        {
            throw ArtifactException.Integrity(
                $"diskann graph component declares {rows} rows, more than its {bytes.Length} bytes hold");
        }

        var config = new DiskAnnConfig
        {
            Dimensions = dimensions,
            DistanceFunction = (DistanceFunction)distance,
            MaxNeighbors = maxNeighbors,
            ConstructionSearchListSize = constructionList,
            QuerySearchListSize = queryList,
            Alpha = alpha,
        };

        var index = new DiskAnnIndex(config);

        int capacity = Math.Max(4, rows);
        var data = new float[(long)capacity * dimensions];
        var ids = new long[capacity];
        var seen = new HashSet<long>();

        long cursor = GraphHeaderSize;
        for (int slot = 0; slot < rows; slot++)
        {
            long id = CheckedBytes.LeI64At(bytes, cursor, $"diskann graph row {slot} id");
            cursor += sizeof(long);

            if (!seen.Add(id))
            {
                throw ArtifactException.Integrity($"diskann graph component holds duplicate id {id}");
            }

            ids[slot] = id;
            for (int d = 0; d < dimensions; d++)
            {
                int bits = CheckedBytes.LeI32At(bytes, cursor, $"diskann graph row {slot} value {d}");
                cursor += sizeof(int);
                data[(slot * dimensions) + d] = BitConverter.Int32BitsToSingle(bits);
            }
        }

        var neighborSlots = new List<int>[capacity];
        for (int slot = 0; slot < rows; slot++)
        {
            int count = CheckedBytes.LeI32At(bytes, cursor, $"diskann graph row {slot} neighbor count");
            cursor += sizeof(int);

            if (count < 0 || count > (bytes.Length - cursor) / sizeof(int))
            {
                throw ArtifactException.Integrity(
                    $"diskann graph row {slot} declares {count} neighbors, more than its remaining bytes allow");
            }

            var list = new List<int>(count);
            for (int n = 0; n < count; n++)
            {
                int neighbor = CheckedBytes.LeI32At(bytes, cursor, $"diskann graph row {slot} neighbor {n}");
                cursor += sizeof(int);

                if (neighbor < 0 || neighbor >= rows)
                {
                    throw ArtifactException.Integrity(
                        $"diskann graph row {slot} points at slot {neighbor}, outside 0..{rows - 1}");
                }

                list.Add(neighbor);
            }

            neighborSlots[slot] = list;
        }

        if (cursor != bytes.Length)
        {
            throw ArtifactException.Integrity(
                $"diskann graph component has {bytes.Length - cursor} trailing bytes");
        }

        index._data = data;
        index._ids = ids;
        index._capacity = capacity;
        index._length = rows;
        index._liveCount = rows;
        index._idToSlot.Clear();
        for (int slot = 0; slot < rows; slot++)
        {
            index._idToSlot[ids[slot]] = slot;
        }

        index._graph = new Graph(neighborSlots, entrySlot, rows);
        index._manifest = null;
        index._tombstones = 0;
        index.GraphBuildCount = 1;

        return index;
    }
}
