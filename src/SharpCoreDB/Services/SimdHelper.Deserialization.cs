// <copyright file="SimdHelper.Deserialization.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics.Arm;

/// <summary>
/// SIMD-accelerated deserialization operations for SharpCoreDB.
/// Provides batch deserialization of numeric types using AVX2/AVX512/SSE2/NEON.
/// Part of the SimdHelper partial class.
/// </summary>
public static partial class SimdHelper
{
    /// <summary>
    /// Buffer pool for temporary arrays used in SIMD deserialization.
    /// Reduces allocations during batch operations.
    /// </summary>
    private static readonly ArrayPool<byte> _tempBufferPool = ArrayPool<byte>.Shared;

    /// <summary>
    /// Deserializes a batch of int32 values.
    /// <para>
    /// Wire layout, identical on every platform: <c>1 flag byte per item, then its 4 value bytes</c>. A flag of
    /// 0 means NULL and consumes only its flag byte — no value bytes follow, so a producer never writes them.
    /// The method returns the bytes consumed and stops at a truncated item (the flag is consumed, the partial
    /// value is not) instead of throwing.
    /// </para>
    /// <para>
    /// Up to 2.2.1 the AVX2/SSE2 paths read a different layout (the batch's flags first, then the values)
    /// while the scalar tail read this one, so the same buffer meant different things depending on the CPU.
    /// Neither layout had a producer in the repository; the per-item layout is what the other readers use and
    /// the only one this method now implements.
    /// </para>
    /// </summary>
    /// <param name="data">Binary data holding the flagged values.</param>
    /// <param name="results">Destination span; its length is the number of items to read.</param>
    /// <returns>The number of bytes consumed from <paramref name="data"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int DeserializeBatchInt32(ReadOnlySpan<byte> data, Span<int> results)
    {
        int bytesConsumed = 0;
        for (int i = 0; i < results.Length; i++)
        {
            if (data.Length < bytesConsumed + 1)
            {
                break;
            }

            byte isNull = data[bytesConsumed++];
            if (isNull == 0)
            {
                results[i] = 0;
                continue;
            }

            if (data.Length < bytesConsumed + 4)
            {
                break;
            }

            results[i] = BitConverter.ToInt32(data.Slice(bytesConsumed, 4));
            bytesConsumed += 4;
        }

        return bytesConsumed;
    }

    /// <summary>
    /// Deserializes a batch of int64 values.
    /// <para>
    /// Wire layout, identical on every platform: <c>1 flag byte per item, then its 8 value bytes</c>. A flag of
    /// 0 means NULL and consumes only its flag byte. Stops at a truncated item instead of throwing.
    /// </para>
    /// <para>
    /// Up to 2.2.1 the AVX2/SSE2 blocks stepped by a fixed 9 bytes per item (so a NULL kept its eight value
    /// bytes reserved) while the scalar tail consumed only the flag — the same buffer parsed differently per
    /// CPU. Unified on the scalar layout on 2026-11-30.
    /// </para>
    /// </summary>
    /// <param name="data">Binary data holding the flagged values.</param>
    /// <param name="results">Destination span; its length is the number of items to read.</param>
    /// <returns>The number of bytes consumed from <paramref name="data"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int DeserializeBatchInt64(ReadOnlySpan<byte> data, Span<long> results)
    {
        int bytesConsumed = 0;
        for (int i = 0; i < results.Length; i++)
        {
            if (data.Length < bytesConsumed + 1)
            {
                break;
            }

            byte isNull = data[bytesConsumed++];
            if (isNull == 0)
            {
                results[i] = 0;
                continue;
            }

            if (data.Length < bytesConsumed + 8)
            {
                break;
            }

            results[i] = BitConverter.ToInt64(data.Slice(bytesConsumed, 8));
            bytesConsumed += 8;
        }

        return bytesConsumed;
    }

    /// <summary>
    /// Deserializes a batch of double values.
    /// <para>
    /// Wire layout, identical on every platform: <c>1 flag byte per item, then its 8 value bytes</c>. A flag of
    /// 0 means NULL and consumes only its flag byte. Stops at a truncated item instead of throwing.
    /// </para>
    /// <para>
    /// Up to 2.2.1 the AVX2/SSE2 paths read a different layout (the batch's flags first, then the values) while
    /// the scalar tail read this one — the same buffer meant different things depending on the CPU, and the
    /// vector paths also ignored the null flags. Fixed on 2026-11-30 after the macOS runner failed the
    /// layout test that had only ever run on x64.
    /// </para>
    /// </summary>
    /// <param name="data">Binary data holding the flagged values.</param>
    /// <param name="results">Destination span; its length is the number of items to read.</param>
    /// <returns>The number of bytes consumed from <paramref name="data"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int DeserializeBatchDouble(ReadOnlySpan<byte> data, Span<double> results)
    {
        int bytesConsumed = 0;
        for (int i = 0; i < results.Length; i++)
        {
            if (data.Length < bytesConsumed + 1)
            {
                break;
            }

            byte isNull = data[bytesConsumed++];
            if (isNull == 0)
            {
                results[i] = 0.0;
                continue;
            }

            if (data.Length < bytesConsumed + 8)
            {
                break;
            }

            results[i] = BitConverter.ToDouble(data.Slice(bytesConsumed, 8));
            bytesConsumed += 8;
        }

        return bytesConsumed;
    }

    /// <summary>
    /// Deserializes a batch of decimal values.
    /// Note: Decimals are complex (4 int32 components), so we use optimized scalar processing.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int DeserializeBatchDecimal(ReadOnlySpan<byte> data, Span<decimal> results)
    {
        if (results.Length == 0) return 0;

        int bytesConsumed = 0;
        Span<int> bits = stackalloc int[4]; // ✅ Move outside loop to avoid stack overflow

        for (int i = 0; i < results.Length; i++)
        {
            if (data.Length < bytesConsumed + 1) break;

            byte isNull = data[bytesConsumed++];
            if (isNull == 0)
            {
                results[i] = 0m;
            }
            else
            {
                if (data.Length < bytesConsumed + 16) break;

                // Read 4 int32 components of decimal
                for (int j = 0; j < 4; j++)
                {
                    bits[j] = BitConverter.ToInt32(data.Slice(bytesConsumed + j * 4, 4));
                }

                results[i] = new decimal(bits);
                bytesConsumed += 16;
            }
        }

        return bytesConsumed;
    }

    /// <summary>
    /// Rents a temporary buffer from the pool for SIMD operations.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte[] RentTempBuffer(int minimumSize)
    {
        return _tempBufferPool.Rent(minimumSize);
    }

    /// <summary>
    /// Returns a temporary buffer to the pool.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ReturnTempBuffer(byte[] buffer)
    {
        _tempBufferPool.Return(buffer, clearArray: false);
    }
}
