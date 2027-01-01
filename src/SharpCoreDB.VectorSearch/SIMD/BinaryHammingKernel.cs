// <copyright file="BinaryHammingKernel.cs" company="MPCoreDeveloper">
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
/// Exact Hamming distance (XOR + popcount) over binary-quantized vectors.
/// Multi-tier: AVX2 → SVE2 → AdvSimd (NEON) → ulong popcount → scalar byte tail.
/// SVE2 and NEON tiers are a measured addition for ARM64; the vectorized results are bit-identical to
/// the scalar byte loop because popcount is exact and commutative.
/// </summary>
internal static class BinaryHammingKernel
{
    // Below 64 bytes the ulong popcount loop is faster than the vector setup on ARM64 (measured in the
    // ratio table in docs/performance/SIMD_VNNI_SVE2.md); 64 is the crossover used by the dispatcher.
    private const int VectorMinBytes = 64;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long HammingDistance(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length)
            throw new ArgumentException($"Binary vectors must have same length: {a.Length} vs {b.Length}");

        int len = a.Length;
        if (len == 0)
            return 0;

        if (Avx2.IsSupported && len >= 32)
            return HammingDistanceAvx2(a, b);

        if (AdvSimd.IsSupported && len >= VectorMinBytes)
        {
            // SVE2 only beats fixed-width NEON once the scalable vector is wider than NEON's 16 bytes;
            // on 128-bit SVE hardware NEON is the measured faster ARM64 tier for popcount.
            if (Sve2.IsSupported &&
                Sve.Count8BitElements(SveMaskPattern.All) > 16 &&
                len >= (int)Sve.Count8BitElements(SveMaskPattern.All))
            {
                return HammingDistanceSve2(a, b);
            }

            return HammingDistanceAdvSimd(a, b);
        }

        if (Sve2.IsSupported && len >= VectorMinBytes)
        {
            int sveBytes = (int)Sve.Count8BitElements(SveMaskPattern.All);
            if (len >= sveBytes)
                return HammingDistanceSve2(a, b);
        }

        return HammingDistanceScalarWide(a, b);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long HammingDistanceAvx2(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int len = a.Length;
        long total = 0;
        int i = 0;
        int simdLimit = len - (len % 32);

        if (Avx2.IsSupported && simdLimit > 0)
        {
            ref byte refA = ref MemoryMarshal.GetReference(a);
            ref byte refB = ref MemoryMarshal.GetReference(b);
            for (; i < simdLimit; i += 32)
            {
                var va = Vector256.LoadUnsafe(ref Unsafe.Add(ref refA, i));
                var vb = Vector256.LoadUnsafe(ref Unsafe.Add(ref refB, i));
                var xored = Avx2.Xor(va, vb).AsUInt64();
                total += BitOperations.PopCount(xored.GetElement(0));
                total += BitOperations.PopCount(xored.GetElement(1));
                total += BitOperations.PopCount(xored.GetElement(2));
                total += BitOperations.PopCount(xored.GetElement(3));
            }
        }

        return total + HammingDistanceScalarWide(a[i..], b[i..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SuppressMessage("Security", "S6640:Avoid using this unsafe code block", Justification = "SVE2 LoadVector has pointer-only overloads in .NET 11; the pointer is fixed over the bounds-checked span and never escapes.")]
    internal static unsafe long HammingDistanceSve2(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int len = a.Length;
        long total = 0;
        int i = 0;

        if (Sve2.IsSupported)
        {
            int sveBytes = (int)Sve.Count8BitElements(SveMaskPattern.All);
            int simdLimit = len - (len % sveBytes);
            if (simdLimit > 0)
            {
                const int batchChunks = 16; // 16 x 8 bits = 128 < 255, so the byte lanes cannot wrap.
                int batchBytes = sveBytes * batchChunks;
                var mask = Sve.CreateTrueMaskByte(SveMaskPattern.All);
                fixed (byte* pA = a)
                fixed (byte* pB = b)
                {
                    while (i < simdLimit)
                    {
                        int batchEnd = Math.Min(simdLimit, i + batchBytes);
                        var acc = Sve.PopCount(Sve.Xor(Sve.LoadVector(mask, pA + i), Sve.LoadVector(mask, pB + i)));
                        i += sveBytes;
                        for (; i < batchEnd; i += sveBytes)
                        {
                            var popCounts = Sve.PopCount(Sve.Xor(Sve.LoadVector(mask, pA + i), Sve.LoadVector(mask, pB + i)));
                            acc = Sve.Add(acc, popCounts);
                        }

                        total += (long)Sve.AddAcross(acc)[0];
                    }
                }
            }
        }

        return total + HammingDistanceScalarWide(a[i..], b[i..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long HammingDistanceAdvSimd(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int len = a.Length;
        long total = 0;
        int i = 0;
        int simdLimit = len - (len % 16);

        if (AdvSimd.IsSupported && simdLimit > 0)
        {
            ref byte refA = ref MemoryMarshal.GetReference(a);
            ref byte refB = ref MemoryMarshal.GetReference(b);
            for (; i < simdLimit; i += 16)
            {
                var va = Vector128.LoadUnsafe(ref refA, (nuint)i);
                var vb = Vector128.LoadUnsafe(ref refB, (nuint)i);
                var popCounts = AdvSimd.PopCount(AdvSimd.Xor(va, vb));
                total += (long)AdvSimd.Arm64.AddAcross(popCounts).ToScalar();
            }
        }

        return total + HammingDistanceScalarWide(a[i..], b[i..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long HammingDistanceScalarBytes(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        long total = 0;
        for (int i = 0; i < a.Length; i++)
            total += BitOperations.PopCount((uint)(a[i] ^ b[i]));
        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static long HammingDistanceScalarWide(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int len = a.Length;
        int i = 0;
        long total = 0;

        int ulongEnd = len - (len % 8);
        if (ulongEnd > 0)
        {
            var aLongs = MemoryMarshal.Cast<byte, ulong>(a[..ulongEnd]);
            var bLongs = MemoryMarshal.Cast<byte, ulong>(b[..ulongEnd]);
            for (int j = 0; j < aLongs.Length; j++)
                total += BitOperations.PopCount(aLongs[j] ^ bLongs[j]);
            i = ulongEnd;
        }

        for (; i < len; i++)
            total += BitOperations.PopCount((uint)(a[i] ^ b[i]));
        return total;
    }
}

#pragma warning restore SYSLIB5003
