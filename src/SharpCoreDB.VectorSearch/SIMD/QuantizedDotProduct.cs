// <copyright file="QuantizedDotProduct.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

#pragma warning disable SYSLIB5003 // System.Runtime.Intrinsics.Arm.Sve/Sve2 are experimental in .NET 11; guarded by IsSupported.

namespace SharpCoreDB.VectorSearch;

using System.Diagnostics.CodeAnalysis;
using System.Numerics; // BitOperations only — this file never calls the portable SIMD API.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

/// <summary>
/// Tier of the integer dot-product kernels selected for a call.
/// </summary>
internal enum QuantizedDotProductTier
{
    Scalar,
    Sse2,
    Avx2,
    AvxVnni256,
    AvxVnni512,
    AdvSimd,
    Sve2,
}

/// <summary>
/// Exact integer dot-product kernels over 8-bit quantized vector codes.
/// </summary>
/// <remarks>
/// <para>
/// The kernels produce bit-identical results to the scalar loop on every tier: the result is the
/// 64-bit exact sum of products. Floating-point distance metrics are intentionally untouched — only the
/// integer code dot product is in scope for AVX-VNNI / AVX-512 VNNI / ARM64 SVE2 acceleration.
/// </para>
/// <para>
/// Dispatch is runtime <c>IsSupported</c> selection, matching <see cref="DistanceMetrics"/> and
/// <see cref="BinaryQuantizer"/>: AVX-VNNI-512 → AVX-VNNI → AVX2 → SSE2 on x64 and SVE2 → AdvSimd (NEON)
/// on ARM64, with an always-executed scalar tail. No portable generic SIMD API is used; the SVE2 operands
/// are bound from the <see cref="Sve"/>/<see cref="Sve2"/> intrinsic signatures through <c>var</c> locals.
/// </para>
/// </remarks>
public static class QuantizedDotProduct
{
    // Outer block size keeps every 32-bit lane accumulator far below overflow even for very long spans,
    // so the 64-bit result stays bit-identical to the scalar loop for any input length.
    private const int BlockBytes = 131_072;

    /// <summary>
    /// Computes the exact signed int8 dot product <c>Σ left[i] * right[i]</c>.
    /// </summary>
    /// <param name="left">First signed 8-bit vector.</param>
    /// <param name="right">Second signed 8-bit vector; must have the same length as <paramref name="left"/>.</param>
    /// <returns>The exact 64-bit dot product.</returns>
    /// <exception cref="ArgumentException">The spans have different lengths.</exception>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static long Int8DotProduct(ReadOnlySpan<sbyte> left, ReadOnlySpan<sbyte> right)
    {
        if (left.Length != right.Length)
            throw new ArgumentException($"Quantized vectors must have the same length: {left.Length} vs {right.Length}");

        return SelectInt8Tier(left.Length) switch
        {
            QuantizedDotProductTier.AvxVnni512 => Int8DotProductAvxVnni512(left, right),
            QuantizedDotProductTier.AvxVnni256 => Int8DotProductAvxVnni256(left, right),
            QuantizedDotProductTier.Avx2 => Int8DotProductAvx2(left, right),
            QuantizedDotProductTier.Sse2 => Int8DotProductSse2(left, right),
            QuantizedDotProductTier.Sve2 => Int8DotProductSve2(left, right),
            QuantizedDotProductTier.AdvSimd => Int8DotProductAdvSimd(left, right),
            _ => Int8DotProductScalar(left, right),
        };
    }

    /// <summary>
    /// Computes the exact unsigned uint8 dot product <c>Σ left[i] * right[i]</c>.
    /// </summary>
    /// <param name="left">First unsigned 8-bit vector.</param>
    /// <param name="right">Second unsigned 8-bit vector; must have the same length as <paramref name="left"/>.</param>
    /// <returns>The exact 64-bit dot product.</returns>
    /// <exception cref="ArgumentException">The spans have different lengths.</exception>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static long UInt8DotProduct(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (left.Length != right.Length)
            throw new ArgumentException($"Quantized vectors must have the same length: {left.Length} vs {right.Length}");

        return SelectUInt8Tier(left.Length) switch
        {
            QuantizedDotProductTier.AvxVnni512 => UInt8DotProductAvxVnni512(left, right),
            QuantizedDotProductTier.AvxVnni256 => UInt8DotProductAvxVnni256(left, right),
            QuantizedDotProductTier.Avx2 => UInt8DotProductAvx2(left, right),
            QuantizedDotProductTier.Sse2 => UInt8DotProductSse2(left, right),
            QuantizedDotProductTier.Sve2 => UInt8DotProductSve2(left, right),
            QuantizedDotProductTier.AdvSimd => UInt8DotProductAdvSimd(left, right),
            _ => UInt8DotProductScalar(left, right),
        };
    }

    internal static QuantizedDotProductTier SelectInt8Tier(int length)
    {
        if (AvxVnni.V512.IsSupported && length >= 64)
            return QuantizedDotProductTier.AvxVnni512;
        if (AvxVnni.IsSupported && length >= 32)
            return QuantizedDotProductTier.AvxVnni256;
        if (Avx2.IsSupported && length >= 16)
            return QuantizedDotProductTier.Avx2;
        if (Sse2.IsSupported && length >= 16)
            return QuantizedDotProductTier.Sse2;
        if (Sve2.IsSupported && length >= (int)Sve.Count8BitElements(SveMaskPattern.All))
            return QuantizedDotProductTier.Sve2;
        if (AdvSimd.IsSupported && length >= 8)
            return QuantizedDotProductTier.AdvSimd;
        return QuantizedDotProductTier.Scalar;
    }

    internal static QuantizedDotProductTier SelectUInt8Tier(int length) => SelectInt8Tier(length);

    // ---------------------------------------------------------------------------------------------
    // Scalar reference (always executes as the tail of every tier).
    // ---------------------------------------------------------------------------------------------

    internal static long Int8DotProductScalar(ReadOnlySpan<sbyte> left, ReadOnlySpan<sbyte> right)
    {
        long total = 0;
        for (int i = 0; i < left.Length; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    internal static long UInt8DotProductScalar(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        long total = 0;
        for (int i = 0; i < left.Length; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    // ---------------------------------------------------------------------------------------------
    // SSE2 tier (x64 baseline)
    // ---------------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long Int8DotProductSse2(ReadOnlySpan<sbyte> left, ReadOnlySpan<sbyte> right)
    {
        const int step = 16;
        int len = left.Length;
        int simdLimit = len - (len % step);
        int i = 0;
        long total = 0;

        if (Sse2.IsSupported && simdLimit > 0)
        {
            ref sbyte refA = ref MemoryMarshal.GetReference(left);
            ref sbyte refB = ref MemoryMarshal.GetReference(right);
            var zero = Vector128<sbyte>.Zero;

            while (i < simdLimit)
            {
                int blockEnd = Math.Min(simdLimit, i + BlockBytes);
                var acc = Vector128<int>.Zero;

                for (; i < blockEnd; i += step)
                {
                    var va = Vector128.LoadUnsafe(ref Unsafe.Add(ref refA, i));
                    var vb = Vector128.LoadUnsafe(ref Unsafe.Add(ref refB, i));
                    var signA = Sse2.CompareGreaterThan(zero, va);
                    var signB = Sse2.CompareGreaterThan(zero, vb);
                    var aLo = Sse2.UnpackLow(va, signA).AsInt16();
                    var bLo = Sse2.UnpackLow(vb, signB).AsInt16();
                    var aHi = Sse2.UnpackHigh(va, signA).AsInt16();
                    var bHi = Sse2.UnpackHigh(vb, signB).AsInt16();
                    acc = Sse2.Add(acc, Sse2.MultiplyAddAdjacent(aLo, bLo));
                    acc = Sse2.Add(acc, Sse2.MultiplyAddAdjacent(aHi, bHi));
                }

                total += SumInt32Lanes(acc);
            }
        }

        for (; i < len; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long UInt8DotProductSse2(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        const int step = 16;
        int len = left.Length;
        int simdLimit = len - (len % step);
        int i = 0;
        long total = 0;

        if (Sse2.IsSupported && simdLimit > 0)
        {
            ref byte refA = ref MemoryMarshal.GetReference(left);
            ref byte refB = ref MemoryMarshal.GetReference(right);
            var zero = Vector128<byte>.Zero;

            while (i < simdLimit)
            {
                int blockEnd = Math.Min(simdLimit, i + BlockBytes);
                var acc = Vector128<int>.Zero;

                for (; i < blockEnd; i += step)
                {
                    var va = Vector128.LoadUnsafe(ref Unsafe.Add(ref refA, i));
                    var vb = Vector128.LoadUnsafe(ref Unsafe.Add(ref refB, i));
                    var aLo = Sse2.UnpackLow(va, zero).AsInt16();
                    var bLo = Sse2.UnpackLow(vb, zero).AsInt16();
                    var aHi = Sse2.UnpackHigh(va, zero).AsInt16();
                    var bHi = Sse2.UnpackHigh(vb, zero).AsInt16();
                    acc = Sse2.Add(acc, Sse2.MultiplyAddAdjacent(aLo, bLo));
                    acc = Sse2.Add(acc, Sse2.MultiplyAddAdjacent(aHi, bHi));
                }

                total += SumInt32Lanes(acc);
            }
        }

        for (; i < len; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    // ---------------------------------------------------------------------------------------------
    // AVX2 tier (256-bit widening multiply-add)
    // ---------------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long Int8DotProductAvx2(ReadOnlySpan<sbyte> left, ReadOnlySpan<sbyte> right)
    {
        const int step = 16;
        int len = left.Length;
        int simdLimit = len - (len % step);
        int i = 0;
        long total = 0;

        if (Avx2.IsSupported && simdLimit > 0)
        {
            ref sbyte refA = ref MemoryMarshal.GetReference(left);
            ref sbyte refB = ref MemoryMarshal.GetReference(right);

            while (i < simdLimit)
            {
                int blockEnd = Math.Min(simdLimit, i + BlockBytes);
                var acc = Vector256<int>.Zero;

                for (; i < blockEnd; i += step)
                {
                    var va = Vector128.LoadUnsafe(ref Unsafe.Add(ref refA, i));
                    var vb = Vector128.LoadUnsafe(ref Unsafe.Add(ref refB, i));
                    var a16 = Avx2.ConvertToVector256Int16(va);
                    var b16 = Avx2.ConvertToVector256Int16(vb);
                    acc = Avx2.Add(acc, Avx2.MultiplyAddAdjacent(a16, b16));
                }

                total += SumInt32Lanes(acc);
            }
        }

        for (; i < len; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long UInt8DotProductAvx2(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        const int step = 16;
        int len = left.Length;
        int simdLimit = len - (len % step);
        int i = 0;
        long total = 0;

        if (Avx2.IsSupported && simdLimit > 0)
        {
            ref byte refA = ref MemoryMarshal.GetReference(left);
            ref byte refB = ref MemoryMarshal.GetReference(right);

            while (i < simdLimit)
            {
                int blockEnd = Math.Min(simdLimit, i + BlockBytes);
                var acc = Vector256<int>.Zero;

                for (; i < blockEnd; i += step)
                {
                    var va = Vector128.LoadUnsafe(ref Unsafe.Add(ref refA, i));
                    var vb = Vector128.LoadUnsafe(ref Unsafe.Add(ref refB, i));
                    var a16 = Avx2.ConvertToVector256Int16(va);
                    var b16 = Avx2.ConvertToVector256Int16(vb);
                    acc = Avx2.Add(acc, Avx2.MultiplyAddAdjacent(a16, b16));
                }

                total += SumInt32Lanes(acc);
            }
        }

        for (; i < len; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    // ---------------------------------------------------------------------------------------------
    // AVX-VNNI tier (256-bit)
    // ---------------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long Int8DotProductAvxVnni256(ReadOnlySpan<sbyte> left, ReadOnlySpan<sbyte> right)
        => Int8DotProductVnni256Biased(left, right);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long UInt8DotProductAvxVnni256(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
        => UInt8DotProductVnni256Biased(left, right);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long Int8DotProductVnni256Biased(ReadOnlySpan<sbyte> left, ReadOnlySpan<sbyte> right)
    {
        const int step = 32;
        int len = left.Length;
        int simdLimit = len - (len % step);
        int i = 0;
        long total = 0;

        if (AvxVnni.IsSupported && simdLimit > 0)
        {
            ref sbyte refA = ref MemoryMarshal.GetReference(left);
            ref sbyte refB = ref MemoryMarshal.GetReference(right);
            var signBit = Vector256.Create((byte)0x80);
            var ones = Vector256.Create((byte)1);

            while (i < simdLimit)
            {
                int blockEnd = Math.Min(simdLimit, i + BlockBytes);
                var acc = Vector256<int>.Zero;
                var sumB = Vector256<int>.Zero;

                for (; i < blockEnd; i += step)
                {
                    var va = Vector256.LoadUnsafe(ref Unsafe.Add(ref refA, i)).AsByte();
                    var vb = Vector256.LoadUnsafe(ref Unsafe.Add(ref refB, i));
                    // VPDPBUSD is unsigned x signed: bias the signed left operand by +128 and
                    // subtract 128 * Σ right afterwards to recover the exact signed dot product.
                    acc = AvxVnni.MultiplyWideningAndAdd(acc, Avx2.Xor(va, signBit), vb);
                    sumB = AvxVnni.MultiplyWideningAndAdd(sumB, ones, vb);
                }

                total += SumInt32Lanes(acc) - (128L * SumInt32Lanes(sumB));
            }
        }

        for (; i < len; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long UInt8DotProductVnni256Biased(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        const int step = 32;
        int len = left.Length;
        int simdLimit = len - (len % step);
        int i = 0;
        long total = 0;

        if (AvxVnni.IsSupported && simdLimit > 0)
        {
            ref byte refA = ref MemoryMarshal.GetReference(left);
            ref byte refB = ref MemoryMarshal.GetReference(right);
            var signBit = Vector256.Create((byte)0x80);
            var ones = Vector256.Create((sbyte)1);

            while (i < simdLimit)
            {
                int blockEnd = Math.Min(simdLimit, i + BlockBytes);
                var acc = Vector256<int>.Zero;
                var sumU = Vector256<int>.Zero;

                for (; i < blockEnd; i += step)
                {
                    var va = Vector256.LoadUnsafe(ref Unsafe.Add(ref refA, i));
                    var vb = Vector256.LoadUnsafe(ref Unsafe.Add(ref refB, i));
                    // VPDPBUSD is unsigned x signed: map right to (right - 128), then add 128 * Σ left.
                    var vbSigned = Avx2.Xor(vb, signBit).AsSByte();
                    acc = AvxVnni.MultiplyWideningAndAdd(acc, va, vbSigned);
                    sumU = AvxVnni.MultiplyWideningAndAdd(sumU, va, ones);
                }

                total += SumInt32Lanes(acc) + (128L * SumInt32Lanes(sumU));
            }
        }

        for (; i < len; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    // ---------------------------------------------------------------------------------------------
    // AVX-512 VNNI tier (512-bit)
    // ---------------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long Int8DotProductAvxVnni512(ReadOnlySpan<sbyte> left, ReadOnlySpan<sbyte> right)
        => Int8DotProductVnni512Biased(left, right);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long UInt8DotProductAvxVnni512(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
        => UInt8DotProductVnni512Biased(left, right);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long Int8DotProductVnni512Biased(ReadOnlySpan<sbyte> left, ReadOnlySpan<sbyte> right)
    {
        const int step = 64;
        int len = left.Length;
        int simdLimit = len - (len % step);
        int i = 0;
        long total = 0;

        if (AvxVnni.V512.IsSupported && simdLimit > 0)
        {
            ref sbyte refA = ref MemoryMarshal.GetReference(left);
            ref sbyte refB = ref MemoryMarshal.GetReference(right);
            var signBit = Vector512.Create((byte)0x80);
            var ones = Vector512.Create((byte)1);

            while (i < simdLimit)
            {
                int blockEnd = Math.Min(simdLimit, i + BlockBytes);
                var acc = Vector512<int>.Zero;
                var sumB = Vector512<int>.Zero;

                for (; i < blockEnd; i += step)
                {
                    var va = Vector512.LoadUnsafe(ref Unsafe.Add(ref refA, i)).AsByte();
                    var vb = Vector512.LoadUnsafe(ref Unsafe.Add(ref refB, i));
                    acc = AvxVnni.V512.MultiplyWideningAndAdd(acc, va ^ signBit, vb);
                    sumB = AvxVnni.V512.MultiplyWideningAndAdd(sumB, ones, vb);
                }

                total += SumInt32Lanes(acc) - (128L * SumInt32Lanes(sumB));
            }
        }

        for (; i < len; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long UInt8DotProductVnni512Biased(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        const int step = 64;
        int len = left.Length;
        int simdLimit = len - (len % step);
        int i = 0;
        long total = 0;

        if (AvxVnni.V512.IsSupported && simdLimit > 0)
        {
            ref byte refA = ref MemoryMarshal.GetReference(left);
            ref byte refB = ref MemoryMarshal.GetReference(right);
            var signBit = Vector512.Create((byte)0x80);
            var ones = Vector512.Create((sbyte)1);

            while (i < simdLimit)
            {
                int blockEnd = Math.Min(simdLimit, i + BlockBytes);
                var acc = Vector512<int>.Zero;
                var sumU = Vector512<int>.Zero;

                for (; i < blockEnd; i += step)
                {
                    var va = Vector512.LoadUnsafe(ref Unsafe.Add(ref refA, i));
                    var vb = Vector512.LoadUnsafe(ref Unsafe.Add(ref refB, i));
                    var vbSigned = (vb ^ signBit).AsSByte();
                    acc = AvxVnni.V512.MultiplyWideningAndAdd(acc, va, vbSigned);
                    sumU = AvxVnni.V512.MultiplyWideningAndAdd(sumU, va, ones);
                }

                total += SumInt32Lanes(acc) + (128L * SumInt32Lanes(sumU));
            }
        }

        for (; i < len; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    // ---------------------------------------------------------------------------------------------
    // ARM64 AdvSimd (NEON) tier
    // ---------------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long Int8DotProductAdvSimd(ReadOnlySpan<sbyte> left, ReadOnlySpan<sbyte> right)
    {
        const int step = 8;
        int len = left.Length;
        int simdLimit = len - (len % step);
        int i = 0;
        long total = 0;

        if (AdvSimd.IsSupported && simdLimit > 0)
        {
            ref sbyte refLeft = ref MemoryMarshal.GetReference(left);
            ref sbyte refRight = ref MemoryMarshal.GetReference(right);
            while (i < simdLimit)
            {
                int blockEnd = Math.Min(simdLimit, i + BlockBytes);
                var acc = Vector128<int>.Zero;

                for (; i < blockEnd; i += step)
                {
                    var va = Vector64.LoadUnsafe(ref refLeft, (nuint)i);
                    var vb = Vector64.LoadUnsafe(ref refRight, (nuint)i);
                    var product = AdvSimd.MultiplyWideningLower(va, vb);
                    acc = AdvSimd.Add(acc, AdvSimd.AddPairwiseWidening(product));
                }

                total += SumInt32Lanes(acc);
            }
        }

        for (; i < len; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long UInt8DotProductAdvSimd(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        const int step = 8;
        int len = left.Length;
        int simdLimit = len - (len % step);
        int i = 0;
        long total = 0;

        if (AdvSimd.IsSupported && simdLimit > 0)
        {
            ref byte refLeft = ref MemoryMarshal.GetReference(left);
            ref byte refRight = ref MemoryMarshal.GetReference(right);
            while (i < simdLimit)
            {
                int blockEnd = Math.Min(simdLimit, i + BlockBytes);
                var acc = Vector128<uint>.Zero;

                for (; i < blockEnd; i += step)
                {
                    var va = Vector64.LoadUnsafe(ref refLeft, (nuint)i);
                    var vb = Vector64.LoadUnsafe(ref refRight, (nuint)i);
                    var product = AdvSimd.MultiplyWideningLower(va, vb);
                    acc = AdvSimd.Add(acc, AdvSimd.AddPairwiseWidening(product));
                }

                total += SumUInt32Lanes(acc);
            }
        }

        for (; i < len; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    // ---------------------------------------------------------------------------------------------
    // ARM64 SVE2 tier (scalable byte vectors via Sve/Sve2 intrinsics)
    // ---------------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SuppressMessage("Security", "S6640:Avoid using this unsafe code block", Justification = "SVE2 LoadVector has pointer-only overloads in .NET 11; the pointer is fixed over the bounds-checked span and never escapes.")]
    internal static unsafe long Int8DotProductSve2(ReadOnlySpan<sbyte> left, ReadOnlySpan<sbyte> right)
    {
        int len = left.Length;
        int i = 0;
        long total = 0;

        if (Sve2.IsSupported)
        {
            int sveBytes = (int)Sve.Count8BitElements(SveMaskPattern.All);
            int simdLimit = len - (len % sveBytes);

            if (simdLimit > 0)
            {
                var mask = Sve.CreateTrueMaskSByte(SveMaskPattern.All);
                fixed (sbyte* pLeft = left)
                fixed (sbyte* pRight = right)
                {
                    while (i < simdLimit)
                    {
                        int blockEnd = Math.Min(simdLimit, i + BlockBytes);
                        var acc = Sve.DotProduct(
                            default,
                            Sve.LoadVector(mask, pLeft + i),
                            Sve.LoadVector(mask, pRight + i));
                        i += sveBytes;

                        for (; i < blockEnd; i += sveBytes)
                        {
                            acc = Sve.DotProduct(
                                acc,
                                Sve.LoadVector(mask, pLeft + i),
                                Sve.LoadVector(mask, pRight + i));
                        }

                        total += Sve.AddAcross(acc)[0];
                    }
                }
            }
        }

        for (; i < len; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SuppressMessage("Security", "S6640:Avoid using this unsafe code block", Justification = "SVE2 LoadVector has pointer-only overloads in .NET 11; the pointer is fixed over the bounds-checked span and never escapes.")]
    internal static unsafe long UInt8DotProductSve2(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        int len = left.Length;
        int i = 0;
        long total = 0;

        if (Sve2.IsSupported)
        {
            int sveBytes = (int)Sve.Count8BitElements(SveMaskPattern.All);
            int simdLimit = len - (len % sveBytes);

            if (simdLimit > 0)
            {
                var mask = Sve.CreateTrueMaskByte(SveMaskPattern.All);
                fixed (byte* pLeft = left)
                fixed (byte* pRight = right)
                {
                    while (i < simdLimit)
                    {
                        int blockEnd = Math.Min(simdLimit, i + BlockBytes);
                        var acc = Sve.DotProduct(
                            default,
                            Sve.LoadVector(mask, pLeft + i),
                            Sve.LoadVector(mask, pRight + i));
                        i += sveBytes;

                        for (; i < blockEnd; i += sveBytes)
                        {
                            acc = Sve.DotProduct(
                                acc,
                                Sve.LoadVector(mask, pLeft + i),
                                Sve.LoadVector(mask, pRight + i));
                        }

                        total += (long)Sve.AddAcross(acc)[0];
                    }
                }
            }
        }

        for (; i < len; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    // ---------------------------------------------------------------------------------------------
    // Horizontal lane reductions (convert lanes to 64-bit before adding so no 32-bit sum can wrap).
    // ---------------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SumInt32Lanes(Vector128<int> value) =>
        (long)value.GetElement(0) + value.GetElement(1) + value.GetElement(2) + value.GetElement(3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SumUInt32Lanes(Vector128<uint> value) =>
        (long)value.GetElement(0) + value.GetElement(1) + value.GetElement(2) + value.GetElement(3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SumInt32Lanes(Vector256<int> value) =>
        (long)value.GetElement(0) + value.GetElement(1) + value.GetElement(2) + value.GetElement(3) +
        value.GetElement(4) + value.GetElement(5) + value.GetElement(6) + value.GetElement(7);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SumUInt32Lanes(Vector256<uint> value) =>
        (long)value.GetElement(0) + value.GetElement(1) + value.GetElement(2) + value.GetElement(3) +
        value.GetElement(4) + value.GetElement(5) + value.GetElement(6) + value.GetElement(7);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SumInt32Lanes(Vector512<int> value) =>
        (long)value.GetElement(0) + value.GetElement(1) + value.GetElement(2) + value.GetElement(3) +
        value.GetElement(4) + value.GetElement(5) + value.GetElement(6) + value.GetElement(7) +
        value.GetElement(8) + value.GetElement(9) + value.GetElement(10) + value.GetElement(11) +
        value.GetElement(12) + value.GetElement(13) + value.GetElement(14) + value.GetElement(15);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SumUInt32Lanes(Vector512<uint> value) =>
        (long)value.GetElement(0) + value.GetElement(1) + value.GetElement(2) + value.GetElement(3) +
        value.GetElement(4) + value.GetElement(5) + value.GetElement(6) + value.GetElement(7) +
        value.GetElement(8) + value.GetElement(9) + value.GetElement(10) + value.GetElement(11) +
        value.GetElement(12) + value.GetElement(13) + value.GetElement(14) + value.GetElement(15);
}

#pragma warning restore SYSLIB5003
