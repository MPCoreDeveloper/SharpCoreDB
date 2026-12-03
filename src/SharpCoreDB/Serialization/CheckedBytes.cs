// <copyright file="CheckedBytes.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore bytes.rs.
// </copyright>

namespace SharpCoreDB.Serialization;

using System.Buffers.Binary;

/// <summary>
/// Thrown when a declared length or offset does not describe a range inside the bytes it was read
/// from — including the overflow case, where the range wraps into a plausible one.
/// </summary>
public sealed class InvalidBinaryRangeException : Exception
{
    /// <summary>Initializes a new <see cref="InvalidBinaryRangeException"/>.</summary>
    /// <param name="message">What was being read and why it was refused.</param>
    public InvalidBinaryRangeException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Bounds-checked little-endian readers for untrusted bytes, shared by every binary format the
/// repository parses (vector components, record bodies and the lexical index blob).
/// </summary>
/// <remarks>
/// <para>
/// Every parser that reads a length or an offset routes the arithmetic through here.
/// <c>pos + len</c> computed unchecked wraps into a plausible range, so a declared length near
/// <see cref="ulong.MaxValue"/> becomes a small buffer holding the wrong bytes instead of a refusal.
/// </para>
/// <para>
/// One implementation, in the core assembly, because the vector and lexical packages both parse
/// untrusted binary and a second copy of this arithmetic is the one that would drift.
/// </para>
/// </remarks>
public static class CheckedBytes
{
    /// <summary>A bounds-checked sub-span of <paramref name="data"/>.</summary>
    /// <param name="data">The bytes being parsed.</param>
    /// <param name="offset">The start offset.</param>
    /// <param name="length">The length.</param>
    /// <param name="what">What is being read, for the refusal message.</param>
    /// <exception cref="InvalidBinaryRangeException">The range is negative, overflows, or lies past the end.</exception>
    public static ReadOnlySpan<byte> SliceAt(ReadOnlySpan<byte> data, long offset, long length, string what)
    {
        if (offset < 0)
        {
            throw new InvalidBinaryRangeException($"{what}: negative offset {offset}");
        }

        if (length < 0)
        {
            throw new InvalidBinaryRangeException($"{what}: negative length {length}");
        }

        long end = CheckedEnd(offset, length, what);
        if (end < 0 || end > data.Length)
        {
            throw new InvalidBinaryRangeException(
                $"{what}: needs bytes {offset}..{end}, past the end of {data.Length}");
        }

        return data.Slice((int)offset, (int)length);
    }

    /// <summary>A copy of a bounds-checked sub-span.</summary>
    /// <exception cref="InvalidBinaryRangeException">The range is negative, overflows, or lies past the end.</exception>
    public static byte[] ArrayAt(ReadOnlySpan<byte> data, long offset, int length, string what)
        => SliceAt(data, offset, length, what).ToArray();

    /// <summary>One little-endian <see cref="uint"/>.</summary>
    /// <exception cref="InvalidBinaryRangeException">The four bytes lie past the end.</exception>
    public static uint LeU32At(ReadOnlySpan<byte> data, long offset, string what)
        => BinaryPrimitives.ReadUInt32LittleEndian(SliceAt(data, offset, sizeof(uint), what));

    /// <summary>One little-endian <see cref="int"/>.</summary>
    /// <exception cref="InvalidBinaryRangeException">The four bytes lie past the end.</exception>
    public static int LeI32At(ReadOnlySpan<byte> data, long offset, string what)
        => BinaryPrimitives.ReadInt32LittleEndian(SliceAt(data, offset, sizeof(int), what));

    /// <summary>One little-endian <see cref="long"/>.</summary>
    /// <exception cref="InvalidBinaryRangeException">The eight bytes lie past the end.</exception>
    public static long LeI64At(ReadOnlySpan<byte> data, long offset, string what)
        => BinaryPrimitives.ReadInt64LittleEndian(SliceAt(data, offset, sizeof(long), what));

    /// <summary>
    /// <paramref name="count"/> little-endian float32 values, read element by element so the bytes
    /// mean the same thing on a big-endian host.
    /// </summary>
    /// <exception cref="InvalidBinaryRangeException">The values lie past the end.</exception>
    public static float[] FloatsAt(ReadOnlySpan<byte> data, long offset, int count, string what)
    {
        if (count < 0)
        {
            throw new InvalidBinaryRangeException($"{what}: negative float count {count}");
        }

        ReadOnlySpan<byte> slice = SliceAt(data, offset, (long)count * sizeof(float), what);
        var values = new float[count];
        for (int i = 0; i < count; i++)
        {
            values[i] = BitConverter.Int32BitsToSingle(
                BinaryPrimitives.ReadInt32LittleEndian(slice.Slice(i * sizeof(float), sizeof(float))));
        }

        return values;
    }

    /// <summary>
    /// A size product (<c>count * elementSize</c>) that cannot wrap. Called before any allocation, so
    /// a hostile declared count is a refusal rather than a small array holding the wrong data.
    /// </summary>
    /// <exception cref="InvalidBinaryRangeException">The product overflows.</exception>
    public static long CheckedSize(long count, long elementSize, string what)
    {
        if (count < 0 || elementSize < 0)
        {
            throw new InvalidBinaryRangeException(
                $"{what}: negative count {count} or element size {elementSize}");
        }

        try
        {
            return checked(count * elementSize);
        }
        catch (OverflowException)
        {
            throw new InvalidBinaryRangeException(
                $"{what}: {count} elements of {elementSize} bytes overflow the byte count");
        }
    }

    private static long CheckedEnd(long offset, long length, string what)
    {
        try
        {
            return checked(offset + length);
        }
        catch (OverflowException)
        {
            throw new InvalidBinaryRangeException($"{what}: {offset} + {length} overflows");
        }
    }
}
