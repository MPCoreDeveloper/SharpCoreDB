// <copyright file="FlatVectorComponent.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore vector.rs to_bytes/from_bytes.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

using System.Buffers.Binary;
using SharpCoreDB.Serialization;

/// <summary>
/// The sealed vector component: a struct-of-arrays of row ids and float32 rows.
/// </summary>
/// <remarks>
/// Layout, all little-endian: <c>[magic:8 "SCDBFLT1"][version:u32][dimensions:i32][count:i64]</c> then
/// <c>count</c> row ids (<c>i64</c>) then <c>count × dimensions</c> float32 values. Written by
/// <see cref="ShardWriter"/> and read by <see cref="OpenShard"/>; the reader validates the declared
/// count and dimensions against <see cref="ArtifactLimits"/> <b>before</b> it allocates, because both
/// are instructions to reserve memory.
/// </remarks>
public static class FlatVectorComponent
{
    /// <summary>The component's magic bytes.</summary>
    public static ReadOnlySpan<byte> Magic => "SCDBFLT1"u8;

    /// <summary>The component format version this reader understands.</summary>
    public const int Version = 1;

    /// <summary>Header size: 8 (magic) + 4 (version) + 4 (dimensions) + 8 (count).</summary>
    public const int HeaderSize = 8 + sizeof(uint) + sizeof(int) + sizeof(long);

    /// <summary>Serialize rows in the given order (order is content and is preserved).</summary>
    /// <param name="dimensions">Row dimensionality (must be positive).</param>
    /// <param name="ids">Row ids, one per row.</param>
    /// <param name="values">The rows, concatenated: <c>ids.Count × dimensions</c> floats.</param>
    /// <exception cref="ArtifactException">The arguments do not describe a rectangular matrix.</exception>
    public static byte[] Write(int dimensions, IReadOnlyList<long> ids, IReadOnlyList<float> values)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(values);

        if (dimensions <= 0)
        {
            throw ArtifactException.Invalid($"a flat vector component needs positive dimensions (got {dimensions})");
        }

        long expectedValues = CheckedBytes.CheckedSize(ids.Count, dimensions, "flat vector component");
        if (values.Count != expectedValues)
        {
            throw ArtifactException.Invalid(
                $"flat vector component holds {values.Count} values, {ids.Count} rows of {dimensions} need {expectedValues}");
        }

        long idBytes = CheckedBytes.CheckedSize(ids.Count, sizeof(long), "flat vector component ids");
        long floatBytes = CheckedBytes.CheckedSize(expectedValues, sizeof(float), "flat vector component values");
        long total = CheckedBytes.CheckedSize(HeaderSize + idBytes + floatBytes, 1, "flat vector component");

        var buffer = new byte[total];
        Span<byte> span = buffer;
        Magic.CopyTo(span);
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..], Version);
        BinaryPrimitives.WriteInt32LittleEndian(span[12..], dimensions);
        BinaryPrimitives.WriteInt64LittleEndian(span[16..], ids.Count);

        int cursor = HeaderSize;
        for (int i = 0; i < ids.Count; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(span[cursor..], ids[i]);
            cursor += sizeof(long);
        }

        for (int i = 0; i < expectedValues; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span[cursor..], BitConverter.SingleToInt32Bits(values[i]));
            cursor += sizeof(float);
        }

        return buffer;
    }

    /// <summary>
    /// Read a component, validating the declared shape before allocating anything.
    /// </summary>
    /// <exception cref="ArtifactException">The magic/version is wrong, a declared value is negative or
    /// over a limit, or the byte count disagrees with the header.</exception>
    public static FlatVectorComponentData Read(ReadOnlySpan<byte> bytes, ArtifactLimits limits)
    {
        try
        {
            return ReadCore(bytes, limits);
        }
        catch (InvalidBinaryRangeException e)
        {
            // One range failure class for the whole repository; the artifact taxonomy is what a caller
            // of this component branches on, so the exception is translated at this boundary.
            throw ArtifactException.Integrity(e.Message);
        }
    }

    private static FlatVectorComponentData ReadCore(ReadOnlySpan<byte> bytes, ArtifactLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);

        if (bytes.Length < HeaderSize)
        {
            throw ArtifactException.Integrity(
                $"flat vector component is {bytes.Length} bytes, shorter than its {HeaderSize}-byte header");
        }

        if (!bytes[..Magic.Length].SequenceEqual(Magic))
        {
            throw ArtifactException.Integrity("flat vector component has the wrong magic");
        }

        uint version = CheckedBytes.LeU32At(bytes, Magic.Length, "flat vector component version");
        if (version != Version)
        {
            throw ArtifactException.Unsupported(
                $"flat vector component version {version} is not the {Version} this reader understands");
        }

        int dimensions = CheckedBytes.LeI32At(bytes, 12, "flat vector component dimensions");
        if (dimensions <= 0)
        {
            throw ArtifactException.Invalid($"flat vector component declares {dimensions} dimensions");
        }

        if (dimensions > limits.MaxDimensions)
        {
            throw ArtifactException.Limit(
                $"flat vector component declares {dimensions} dimensions, limit is {limits.MaxDimensions}");
        }

        long count = CheckedBytes.LeI64At(bytes, 16, "flat vector component count");
        if (count < 0)
        {
            throw ArtifactException.Invalid($"flat vector component declares {count} rows");
        }

        if (count > limits.MaxChunks)
        {
            throw ArtifactException.Limit(
                $"flat vector component declares {count} rows, limit is {limits.MaxChunks}");
        }

        long idBytes = CheckedBytes.CheckedSize(count, sizeof(long), "flat vector component ids");
        long floatCount = CheckedBytes.CheckedSize(count, dimensions, "flat vector component values");
        long floatBytes = CheckedBytes.CheckedSize(floatCount, sizeof(float), "flat vector component values");
        long expected = CheckedBytes.CheckedSize(HeaderSize + idBytes + floatBytes, 1, "flat vector component");

        if (bytes.Length != expected)
        {
            throw ArtifactException.Integrity(
                $"flat vector component is {bytes.Length} bytes, its header describes {expected}");
        }

        var ids = new long[count];
        for (int i = 0; i < ids.Length; i++)
        {
            ids[i] = CheckedBytes.LeI64At(bytes, HeaderSize + ((long)i * sizeof(long)), $"flat vector component row {i} id");
        }

        float[] values = CheckedBytes.FloatsAt(bytes, HeaderSize + idBytes, (int)floatCount, "flat vector component values");

        return new FlatVectorComponentData(dimensions, ids, values);
    }
}

/// <summary>One decoded vector component: its dimensionality, row ids and concatenated rows.</summary>
public sealed record FlatVectorComponentData
{
    /// <summary>Initializes a decoded component.</summary>
    /// <param name="dimensions">The row dimensionality.</param>
    /// <param name="ids">The row ids in row order.</param>
    /// <param name="values">The concatenated rows.</param>
    public FlatVectorComponentData(int dimensions, long[] ids, float[] values)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(values);
        Dimensions = dimensions;
        Ids = ids;
        Values = values;
    }

    /// <summary>Gets the row dimensionality.</summary>
    public int Dimensions { get; }

    /// <summary>Gets the row ids in row order.</summary>
    public long[] Ids { get; }

    /// <summary>Gets the concatenated rows (<c>Ids.Length × Dimensions</c> values).</summary>
    public float[] Values { get; }

    /// <summary>Gets the number of rows.</summary>
    public long Count => Ids.LongLength;
}
