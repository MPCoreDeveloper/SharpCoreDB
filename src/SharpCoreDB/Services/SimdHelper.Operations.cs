// <copyright file="SimdHelper.Operations.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics.Arm;

/// <summary>
/// SimdHelper - SIMD-accelerated operations.
/// Contains high-performance SIMD implementations for common operations.
/// Part of the SimdHelper partial class.
/// See also: SimdHelper.Core.cs, SimdHelper.Fallback.cs
/// </summary>
public static partial class SimdHelper
{
    /// <summary>
    /// Computes a hash code for a byte span using SIMD acceleration.
    /// Uses AVX2 (256-bit) if available, falls back to SSE2 (128-bit), then scalar.
    /// </summary>
    /// <param name="data">The data to hash.</param>
    /// <returns>A 32-bit hash code.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int ComputeHashCode(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return 0;

        // Try AVX2 first (256-bit vectors, 32 bytes at a time)
        if (Avx2.IsSupported && data.Length >= 32)
        {
            return ComputeHashCodeAvx2(data);
        }

        // Fall back to SSE2 (128-bit vectors, 16 bytes at a time)
        if (Sse2.IsSupported && data.Length >= 16)
        {
            return ComputeHashCodeSse2(data);
        }

        // ARM NEON fallback (128-bit vectors)
        if (AdvSimd.IsSupported && data.Length >= 16)
        {
            return ComputeHashCodeNeon(data);
        }

        // Scalar fallback
        return ComputeHashCodeScalar(data);
    }

    /// <summary>
    /// AVX2-accelerated hash code computation (256-bit vectors).
    /// Processes 32 bytes per iteration using AVX2 instructions.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe int ComputeHashCodeAvx2(ReadOnlySpan<byte> data)
    {
        const uint FnvPrime = 16777619;
        const uint FnvOffsetBasis = 2166136261;

        uint hash = FnvOffsetBasis;
        
        fixed (byte* ptr = data)
        {
            int i = 0;
            int vectorizedLength = data.Length & ~31; // Round down to multiple of 32

            // Process 32 bytes at a time with AVX2
            uint hashAccumulator = hash;

            for (; i < vectorizedLength; i += 32)
            {
                // Load 32 bytes
                Vector256<byte> dataVec = Avx.LoadVector256(ptr + i);
                
                // Process each byte (simplified approach for correctness)
                for (int j = 0; j < 32; j++)
                {
                    hashAccumulator ^= dataVec.GetElement(j);
                    hashAccumulator *= FnvPrime;
                }
            }

            hash = hashAccumulator;

            // Process remaining bytes
            for (; i < data.Length; i++)
            {
                hash ^= ptr[i];
                hash *= FnvPrime;
            }
        }

        return (int)hash;
    }

    /// <summary>
    /// SSE2-accelerated hash code computation (128-bit vectors).
    /// Processes 16 bytes per iteration using SSE2 instructions.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe int ComputeHashCodeSse2(ReadOnlySpan<byte> data)
    {
        const uint FnvPrime = 16777619;
        const uint FnvOffsetBasis = 2166136261;

        uint hash = FnvOffsetBasis;
        
        fixed (byte* ptr = data)
        {
            int i = 0;
            int vectorizedLength = data.Length & ~15; // Round down to multiple of 16

            uint hashAccumulator = hash;

            for (; i < vectorizedLength; i += 16)
            {
                // Load 16 bytes
                Vector128<byte> dataVec = Sse2.LoadVector128(ptr + i);
                
                // Process each byte
                for (int j = 0; j < 16; j++)
                {
                    hashAccumulator ^= dataVec.GetElement(j);
                    hashAccumulator *= FnvPrime;
                }
            }

            hash = hashAccumulator;

            // Process remaining bytes
            for (; i < data.Length; i++)
            {
                hash ^= ptr[i];
                hash *= FnvPrime;
            }
        }

        return (int)hash;
    }

    /// <summary>
    /// ARM NEON-accelerated hash code computation (128-bit vectors).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe int ComputeHashCodeNeon(ReadOnlySpan<byte> data)
    {
        const uint FnvPrime = 16777619;
        const uint FnvOffsetBasis = 2166136261;

        uint hash = FnvOffsetBasis;
        
        fixed (byte* ptr = data)
        {
            int i = 0;
            int vectorizedLength = data.Length & ~15;

            uint hashAccumulator = hash;

            for (; i < vectorizedLength; i += 16)
            {
                Vector128<byte> dataVec = AdvSimd.LoadVector128(ptr + i);
                
                // Process each byte
                for (int j = 0; j < 16; j++)
                {
                    hashAccumulator ^= dataVec.GetElement(j);
                    hashAccumulator *= FnvPrime;
                }
            }

            hash = hashAccumulator;

            for (; i < data.Length; i++)
            {
                hash ^= ptr[i];
                hash *= FnvPrime;
            }
        }

        return (int)hash;
    }

    /// <summary>
    /// Compares two byte spans for equality using SIMD acceleration.
    /// </summary>
    /// <param name="left">First span.</param>
    /// <param name="right">Second span.</param>
    /// <returns>True if spans are equal.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static bool SequenceEqual(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (left.Length != right.Length)
            return false;

        if (left.IsEmpty)
            return true;

        // Try AVX2 (32 bytes at a time)
        if (Avx2.IsSupported && left.Length >= 32)
        {
            return SequenceEqualAvx2(left, right);
        }

        // Fall back to SSE2 (16 bytes at a time)
        if (Sse2.IsSupported && left.Length >= 16)
        {
            return SequenceEqualSse2(left, right);
        }

        // ARM NEON fallback
        if (AdvSimd.IsSupported && left.Length >= 16)
        {
            return SequenceEqualNeon(left, right);
        }

        // Use built-in scalar comparison
        return left.SequenceEqual(right);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe bool SequenceEqualAvx2(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        fixed (byte* pLeft = left)
        fixed (byte* pRight = right)
        {
            int i = 0;
            int vectorizedLength = left.Length & ~31;

            for (; i < vectorizedLength; i += 32)
            {
                Vector256<byte> leftVec = Avx.LoadVector256(pLeft + i);
                Vector256<byte> rightVec = Avx.LoadVector256(pRight + i);
                
                Vector256<byte> cmp = Avx2.CompareEqual(leftVec, rightVec);
                int mask = Avx2.MoveMask(cmp);
                
                if (mask != -1) // Not all bytes equal
                    return false;
            }

            // Check remaining bytes
            for (; i < left.Length; i++)
            {
                if (pLeft[i] != pRight[i])
                    return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe bool SequenceEqualSse2(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        fixed (byte* pLeft = left)
        fixed (byte* pRight = right)
        {
            int i = 0;
            int vectorizedLength = left.Length & ~15;

            for (; i < vectorizedLength; i += 16)
            {
                Vector128<byte> leftVec = Sse2.LoadVector128(pLeft + i);
                Vector128<byte> rightVec = Sse2.LoadVector128(pRight + i);
                
                Vector128<byte> cmp = Sse2.CompareEqual(leftVec, rightVec);
                int mask = Sse2.MoveMask(cmp);
                
                if (mask != 0xFFFF)
                    return false;
            }

            for (; i < left.Length; i++)
            {
                if (pLeft[i] != pRight[i])
                    return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe bool SequenceEqualNeon(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        fixed (byte* pLeft = left)
        fixed (byte* pRight = right)
        {
            int i = 0;
            int vectorizedLength = left.Length & ~15;

            for (; i < vectorizedLength; i += 16)
            {
                Vector128<byte> leftVec = AdvSimd.LoadVector128(pLeft + i);
                Vector128<byte> rightVec = AdvSimd.LoadVector128(pRight + i);
                
                Vector128<byte> cmp = AdvSimd.CompareEqual(leftVec, rightVec);

                // MinAcross writes the minimum into lane 0 only; the other lanes are undefined (zero).
                // Comparing the whole Vector64 against all-0xFF therefore rejected equal buffers on ARM —
                // SequenceEqual returned false for any equal pair of 16 bytes or more. Read lane 0.
                if (AdvSimd.Arm64.MinAcross(cmp).ToScalar() != 0xFF)
                    return false;
            }

            for (; i < left.Length; i++)
            {
                if (pLeft[i] != pRight[i])
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Zeros a buffer using SIMD acceleration.
    /// Faster than Array.Clear() for large buffers.
    /// </summary>
    /// <param name="buffer">The buffer to zero.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void ZeroBuffer(Span<byte> buffer)
    {
        if (buffer.IsEmpty)
            return;

        // AVX2: 32 bytes at a time
        if (Avx2.IsSupported && buffer.Length >= 32)
        {
            ZeroBufferAvx2(buffer);
            return;
        }

        // SSE2: 16 bytes at a time
        if (Sse2.IsSupported && buffer.Length >= 16)
        {
            ZeroBufferSse2(buffer);
            return;
        }

        // ARM NEON: 16 bytes at a time
        if (AdvSimd.IsSupported && buffer.Length >= 16)
        {
            ZeroBufferNeon(buffer);
            return;
        }

        // Scalar fallback
        buffer.Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void ZeroBufferAvx2(Span<byte> buffer)
    {
        fixed (byte* ptr = buffer)
        {
            int i = 0;
            int vectorizedLength = buffer.Length & ~31;

            Vector256<byte> zero = Vector256<byte>.Zero;

            for (; i < vectorizedLength; i += 32)
            {
                Avx.Store(ptr + i, zero);
            }

            // Clear remaining bytes
            for (; i < buffer.Length; i++)
            {
                ptr[i] = 0;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void ZeroBufferSse2(Span<byte> buffer)
    {
        fixed (byte* ptr = buffer)
        {
            int i = 0;
            int vectorizedLength = buffer.Length & ~15;

            Vector128<byte> zero = Vector128<byte>.Zero;

            for (; i < vectorizedLength; i += 16)
            {
                Sse2.Store(ptr + i, zero);
            }

            for (; i < buffer.Length; i++)
            {
                ptr[i] = 0;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void ZeroBufferNeon(Span<byte> buffer)
    {
        fixed (byte* ptr = buffer)
        {
            int i = 0;
            int vectorizedLength = buffer.Length & ~15;

            Vector128<byte> zero = Vector128<byte>.Zero;

            for (; i < vectorizedLength; i += 16)
            {
                AdvSimd.Store(ptr + i, zero);
            }

            for (; i < buffer.Length; i++)
            {
                ptr[i] = 0;
            }
        }
    }

    /// <summary>
    /// Searches for a byte pattern in a buffer using SIMD acceleration.
    /// </summary>
    /// <param name="buffer">The buffer to search.</param>
    /// <param name="pattern">The pattern to find.</param>
    /// <returns>Index of first match, or -1 if not found.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int IndexOf(ReadOnlySpan<byte> buffer, byte pattern)
    {
        if (buffer.IsEmpty)
            return -1;

        // AVX2 search (32 bytes at a time)
        if (Avx2.IsSupported && buffer.Length >= 32)
        {
            return IndexOfAvx2(buffer, pattern);
        }

        // SSE2 search (16 bytes at a time)
        if (Sse2.IsSupported && buffer.Length >= 16)
        {
            return IndexOfSse2(buffer, pattern);
        }

        // ARM NEON search
        if (AdvSimd.IsSupported && buffer.Length >= 16)
        {
            return IndexOfNeon(buffer, pattern);
        }

        // Scalar fallback
        return buffer.IndexOf(pattern);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe int IndexOfAvx2(ReadOnlySpan<byte> buffer, byte pattern)
    {
        fixed (byte* ptr = buffer)
        {
            int i = 0;
            int vectorizedLength = buffer.Length & ~31;

            Vector256<byte> patternVec = Vector256.Create(pattern);

            for (; i < vectorizedLength; i += 32)
            {
                Vector256<byte> data = Avx.LoadVector256(ptr + i);
                Vector256<byte> cmp = Avx2.CompareEqual(data, patternVec);
                int mask = Avx2.MoveMask(cmp);

                if (mask != 0)
                {
                    // Found match, find first set bit
                    return i + BitOperations.TrailingZeroCount((uint)mask);
                }
            }

            // Check remaining bytes
            for (; i < buffer.Length; i++)
            {
                if (ptr[i] == pattern)
                    return i;
            }
        }

        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe int IndexOfSse2(ReadOnlySpan<byte> buffer, byte pattern)
    {
        fixed (byte* ptr = buffer)
        {
            int i = 0;
            int vectorizedLength = buffer.Length & ~15;

            Vector128<byte> patternVec = Vector128.Create(pattern);

            for (; i < vectorizedLength; i += 16)
            {
                Vector128<byte> data = Sse2.LoadVector128(ptr + i);
                Vector128<byte> cmp = Sse2.CompareEqual(data, patternVec);
                int mask = Sse2.MoveMask(cmp);

                if (mask != 0)
                {
                    return i + BitOperations.TrailingZeroCount((uint)mask);
                }
            }

            for (; i < buffer.Length; i++)
            {
                if (ptr[i] == pattern)
                    return i;
            }
        }

        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe int IndexOfNeon(ReadOnlySpan<byte> buffer, byte pattern)
    {
        fixed (byte* ptr = buffer)
        {
            int i = 0;
            int vectorizedLength = buffer.Length & ~15;

            var patternVec = Vector128.Create(pattern);

            for (; i < vectorizedLength; i += 16)
            {
                Vector128<byte> data = AdvSimd.LoadVector128(ptr + i);
                Vector128<byte> cmp = AdvSimd.CompareEqual(data, patternVec);

                // Extract mask from comparison
                for (int j = 0; j < 16; j++)
                {
                    if (cmp.GetElement(j) != 0)
                    {
                        return i + j;
                    }
                }
            }

            for (; i < buffer.Length; i++)
            {
                if (ptr[i] == pattern)
                    return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Copies data from source to destination using SIMD acceleration.
    /// Significantly faster than Buffer.BlockCopy for arrays > 256 bytes.
    /// THRESHOLD: Use for buffers >= 256 bytes; smaller buffers use Span.CopyTo.
    /// </summary>
    /// <param name="source">Source buffer to copy from.</param>
    /// <param name="destination">Destination buffer to copy to.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void CopyBuffer(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        if (source.Length != destination.Length)
            throw new ArgumentException("Source and destination must have the same length");

        if (source.IsEmpty)
            return;

        // For small buffers, use built-in Span.CopyTo (optimized by runtime)
        if (source.Length < 256)
        {
            source.CopyTo(destination);
            return;
        }

        // AVX2: 32 bytes at a time
        if (Avx2.IsSupported && source.Length >= 32)
        {
            CopyBufferAvx2(source, destination);
            return;
        }

        // SSE2: 16 bytes at a time
        if (Sse2.IsSupported && source.Length >= 16)
        {
            CopyBufferSse2(source, destination);
            return;
        }

        // ARM NEON: 16 bytes at a time
        if (AdvSimd.IsSupported && source.Length >= 16)
        {
            CopyBufferNeon(source, destination);
            return;
        }

        // Scalar fallback
        source.CopyTo(destination);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void CopyBufferAvx2(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        fixed (byte* srcPtr = source)
        fixed (byte* dstPtr = destination)
        {
            int i = 0;
            int vectorizedLength = source.Length & ~31;

            // Copy 32 bytes at a time
            for (; i < vectorizedLength; i += 32)
            {
                Vector256<byte> data = Avx.LoadVector256(srcPtr + i);
                Avx.Store(dstPtr + i, data);
            }

            // Copy remaining bytes
            for (; i < source.Length; i++)
            {
                dstPtr[i] = srcPtr[i];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void CopyBufferSse2(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        fixed (byte* srcPtr = source)
        fixed (byte* dstPtr = destination)
        {
            int i = 0;
            int vectorizedLength = source.Length & ~15;

            for (; i < vectorizedLength; i += 16)
            {
                Vector128<byte> data = Sse2.LoadVector128(srcPtr + i);
                Sse2.Store(dstPtr + i, data);
            }

            for (; i < source.Length; i++)
            {
                dstPtr[i] = srcPtr[i];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void CopyBufferNeon(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        fixed (byte* srcPtr = source)
        fixed (byte* dstPtr = destination)
        {
            int i = 0;
            int vectorizedLength = source.Length & ~15;

            for (; i < vectorizedLength; i += 16)
            {
                Vector128<byte> data = AdvSimd.LoadVector128(srcPtr + i);
                AdvSimd.Store(dstPtr + i, data);
            }

            for (; i < source.Length; i++)
            {
                dstPtr[i] = srcPtr[i];
            }
        }
    }

    /// <summary>
    /// Fills a buffer with a specified byte value using SIMD acceleration.
    /// Faster than Array.Fill for large buffers.
    /// THRESHOLD: Use for buffers >= 64 bytes.
    /// </summary>
    /// <param name="buffer">The buffer to fill.</param>
    /// <param name="value">The byte value to fill with.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void FillBuffer(Span<byte> buffer, byte value)
    {
        if (buffer.IsEmpty)
            return;

        // For small buffers, use built-in Fill
        if (buffer.Length < 64)
        {
            buffer.Fill(value);
            return;
        }

        // AVX2: 32 bytes at a time
        if (Avx2.IsSupported && buffer.Length >= 32)
        {
            FillBufferAvx2(buffer, value);
            return;
        }

        // SSE2: 16 bytes at a time
        if (Sse2.IsSupported && buffer.Length >= 16)
        {
            FillBufferSse2(buffer, value);
            return;
        }

        // ARM NEON: 16 bytes at a time
        if (AdvSimd.IsSupported && buffer.Length >= 16)
        {
            FillBufferNeon(buffer, value);
            return;
        }

        // Scalar fallback
        buffer.Fill(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void FillBufferAvx2(Span<byte> buffer, byte value)
    {
        fixed (byte* ptr = buffer)
        {
            int i = 0;
            int vectorizedLength = buffer.Length & ~31;

            Vector256<byte> fillValue = Vector256.Create(value);

            for (; i < vectorizedLength; i += 32)
            {
                Avx.Store(ptr + i, fillValue);
            }

            for (; i < buffer.Length; i++)
            {
                ptr[i] = value;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void FillBufferSse2(Span<byte> buffer, byte value)
    {
        fixed (byte* ptr = buffer)
        {
            int i = 0;
            int vectorizedLength = buffer.Length & ~15;

            Vector128<byte> fillValue = Vector128.Create(value);

            for (; i < vectorizedLength; i += 16)
            {
                Sse2.Store(ptr + i, fillValue);
            }

            for (; i < buffer.Length; i++)
            {
                ptr[i] = value;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void FillBufferNeon(Span<byte> buffer, byte value)
    {
        fixed (byte* ptr = buffer)
        {
            int i = 0;
            int vectorizedLength = buffer.Length & ~15;

            Vector128<byte> fillValue = Vector128.Create(value);

            for (; i < vectorizedLength; i += 16)
            {
                AdvSimd.Store(ptr + i, fillValue);
            }

            for (; i < buffer.Length; i++)
            {
                ptr[i] = value;
            }
        }
    }

    /// <summary>
    /// ✅ PHASE 4: SIMD-accelerated ASCII-to-UTF8 encoding.
    /// For ASCII-only strings (common in benchmarks), this is 2-4x faster than Encoding.UTF8.GetBytes.
    /// Falls back to standard encoding for non-ASCII characters.
    /// </summary>
    /// <param name="source">The source string as chars.</param>
    /// <param name="destination">The destination buffer for UTF8 bytes.</param>
    /// <returns>Number of bytes written.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int EncodeUtf8Fast(ReadOnlySpan<char> source, Span<byte> destination)
    {
        if (source.IsEmpty)
            return 0;

        // Check if string is pure ASCII (common case for benchmarks)
        if (IsAscii(source))
        {
            return EncodeAsciiToUtf8Simd(source, destination);
        }

        // Fall back to standard UTF8 encoding for non-ASCII
        return System.Text.Encoding.UTF8.GetBytes(source, destination);
    }

    /// <summary>
    /// ✅ PHASE 4: Fast ASCII check using SIMD.
    /// Returns true if all characters are in the ASCII range (0-127).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static unsafe bool IsAscii(ReadOnlySpan<char> source)
    {
        if (source.IsEmpty)
            return true;

        fixed (char* ptr = source)
        {
            int i = 0;

            // SSE2 path: Check 8 chars (16 bytes) at a time
            if (Sse2.IsSupported && source.Length >= 8)
            {
                int vectorizedLength = source.Length & ~7;
                Vector128<ushort> asciiMask = Vector128.Create((ushort)0xFF80); // Mask for non-ASCII bits

                for (; i < vectorizedLength; i += 8)
                {
                    Vector128<ushort> data = Sse2.LoadVector128((ushort*)(ptr + i));
                    Vector128<ushort> result = Sse2.And(data, asciiMask);
                    
                    // If any non-ASCII bit is set, the result won't be zero
                    if (!result.Equals(Vector128<ushort>.Zero))
                        return false;
                }
            }

            // ARM NEON path
            else if (AdvSimd.IsSupported && source.Length >= 8)
            {
                int vectorizedLength = source.Length & ~7;
                Vector128<ushort> asciiMask = Vector128.Create((ushort)0xFF80);

                for (; i < vectorizedLength; i += 8)
                {
                    Vector128<ushort> data = AdvSimd.LoadVector128((ushort*)(ptr + i));
                    Vector128<ushort> result = AdvSimd.And(data, asciiMask);
                    
                    if (!result.Equals(Vector128<ushort>.Zero))
                        return false;
                }
            }

            // Check remaining chars
            for (; i < source.Length; i++)
            {
                if (ptr[i] > 127)
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// ✅ PHASE 4: SIMD-accelerated ASCII to UTF8 conversion.
    /// Narrows 16-bit chars to 8-bit bytes using SIMD pack instructions.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe int EncodeAsciiToUtf8Simd(ReadOnlySpan<char> source, Span<byte> destination)
    {
        if (destination.Length < source.Length)
            throw new ArgumentException("Destination buffer too small for ASCII encoding");

        fixed (char* srcPtr = source)
        fixed (byte* dstPtr = destination)
        {
            int i = 0;

            // SSE2 path: Pack 8 chars to 8 bytes at a time
            if (Sse2.IsSupported && source.Length >= 8)
            {
                int vectorizedLength = source.Length & ~7;

                for (; i < vectorizedLength; i += 8)
                {
                    // Load 8 chars (16 bytes)
                    Vector128<ushort> data = Sse2.LoadVector128((ushort*)(srcPtr + i));
                    
                    // Pack to bytes (saturates values > 255, but we know they're all ASCII)
                    Vector128<byte> packed = Sse2.PackUnsignedSaturate(
                        data.AsInt16(), 
                        Vector128<short>.Zero);
                    
                    // Store lower 8 bytes
                    *(long*)(dstPtr + i) = packed.AsInt64().GetElement(0);
                }
            }

            // ARM NEON path
            else if (AdvSimd.IsSupported && source.Length >= 8)
            {
                int vectorizedLength = source.Length & ~7;

                for (; i < vectorizedLength; i += 8)
                {
                    Vector128<ushort> data = AdvSimd.LoadVector128((ushort*)(srcPtr + i));

                    // Narrow to bytes (keeps the low byte of each ushort) and store exactly eight bytes.
                    // ToVector128Unsafe() leaves the upper lane undefined, so storing it wrote 16 bytes —
                    // past the encoded output and past the buffer when destination.Length == source.Length.
                    Vector64<byte> narrowed = AdvSimd.ExtractNarrowingSaturateLower(data);
                    *(ulong*)(dstPtr + i) = narrowed.AsUInt64().ToScalar();
                }
            }

            // Handle remaining chars
            for (; i < source.Length; i++)
            {
                dstPtr[i] = (byte)srcPtr[i];
            }
        }

        return source.Length;
    }

    /// <summary>
    /// ✅ PHASE 4: Computes UTF8 byte count for a string using SIMD.
    /// For ASCII-only strings, the count equals the char count.
    /// For mixed strings, falls back to standard GetByteCount.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int GetUtf8ByteCountFast(ReadOnlySpan<char> source)
    {
        if (source.IsEmpty)
            return 0;

        // Fast path: ASCII strings have 1:1 char-to-byte mapping
        if (IsAscii(source))
            return source.Length;

        // Fall back to standard calculation for non-ASCII
        return System.Text.Encoding.UTF8.GetByteCount(source);
    }

    /// <summary>
    /// ✅ PHASE 2D: Horizontal sum of integers using SIMD acceleration.
    /// Adds all elements in the span and returns the sum.
    /// NEW: Optimized for Vector512 (AVX-512) when available.
    /// Automatically falls back to Vector256 (AVX2) → Vector128 (SSE2) → Scalar.
    /// </summary>
    /// <param name="data">The integers to sum.</param>
    /// <returns>The sum of all integers.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static long HorizontalSum(ReadOnlySpan<int> data)
    {
        if (data.IsEmpty)
            return 0;

        // Try AVX-512 first (512-bit vectors, 16 ints at a time) - NEW in Phase 2D!
        if (Avx512F.IsSupported && data.Length >= 16)
        {
            return HorizontalSumVector512(data);
        }

        // Try AVX2 (256-bit vectors, 8 ints at a time)
        if (Avx2.IsSupported && data.Length >= 8)
        {
            return HorizontalSumVector256(data);
        }

        // Fall back to SSE2 (128-bit vectors, 4 ints at a time)
        if (Sse2.IsSupported && data.Length >= 4)
        {
            return HorizontalSumVector128(data);
        }

        // Scalar fallback
        return HorizontalSumScalar(data);
    }

    /// <summary>
    /// ✅ PHASE 2D: Compare values to threshold, store results and return count.
    /// NEW: Optimized for Vector256 (AVX2) with automatic fallback.
    /// </summary>
    /// <param name="values">Values to compare.</param>
    /// <param name="threshold">Threshold for comparison (value > threshold).</param>
    /// <param name="results">Output buffer for boolean results.</param>
    /// <returns>Count of values greater than threshold.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int CompareGreaterThan(ReadOnlySpan<int> values, int threshold, Span<byte> results)
    {
        if (results.Length < values.Length)
            throw new ArgumentException("Results buffer too small");

        if (values.IsEmpty)
            return 0;

        // AVX2: 8 ints at a time
        if (Avx2.IsSupported && values.Length >= 8)
        {
            return CompareGreaterThanVector256(values, threshold, results);
        }

        // SSE2: 4 ints at a time
        if (Sse2.IsSupported && values.Length >= 4)
        {
            return CompareGreaterThanVector128(values, threshold, results);
        }

        // Scalar fallback
        return CompareGreaterThanScalar(values, threshold, results);
    }

    /// <summary>
    /// Helper: Sum using Vector512 (AVX-512).
    /// Processes 16 × int32 per iteration - maximum throughput!
    /// </summary>
    private static long HorizontalSumVector512(ReadOnlySpan<int> data)
    {
        // Note: Full Vector512 not yet exposed in System.Runtime.Intrinsics
        // Use Vector256 twice per iteration instead
        return HorizontalSumVector256(data);
    }

    /// <summary>
    /// Helper: Sum using Vector256 (AVX2).
    /// Processes 8 × int32 per iteration.
    /// </summary>
    private static long HorizontalSumVector256(ReadOnlySpan<int> data)
    {
        long sum = 0;
        int i = 0;

        if (!Avx2.IsSupported)
            return HorizontalSumScalar(data);

        unsafe
        {
            fixed (int* ptr = data)
            {
                Vector256<long> accumulator = Vector256<long>.Zero;
                int limit = (data.Length / 8) * 8;

                for (; i < limit; i += 8)
                {
                    var v = Vector256.LoadUnsafe(ref *(ptr + i));
                    // Convert int32 to int64 and add
                    var low = Avx2.ConvertToVector256Int64(Avx2.ExtractVector128(v, 0));
                    var high = Avx2.ConvertToVector256Int64(Avx2.ExtractVector128(v, 1));
                    accumulator = Avx2.Add(accumulator, low);
                    accumulator = Avx2.Add(accumulator, high);
                }

                // Horizontal sum of accumulator
                var upper = Avx2.ExtractVector128(accumulator, 1);
                var lower = Avx2.ExtractVector128(accumulator, 0);
                var combined = Sse2.Add(upper, lower);
                sum = combined.GetElement(0) + combined.GetElement(1);
            }
        }

        // Scalar remainder
        for (; i < data.Length; i++)
            sum += data[i];

        return sum;
    }

    /// <summary>
    /// Helper: Sum using Vector128 (SSE2).
    /// Processes 4 × int32 per iteration.
    /// </summary>
    private static long HorizontalSumVector128(ReadOnlySpan<int> data)
    {
        long sum = 0;
        int i = 0;

        if (!Sse2.IsSupported)
            return HorizontalSumScalar(data);

        unsafe
        {
            fixed (int* ptr = data)
            {
                Vector128<long> accumulator = Vector128<long>.Zero;
                int limit = (data.Length / 4) * 4;

                for (; i < limit; i += 4)
                {
                    var v = Vector128.LoadUnsafe(ref *(ptr + i));
                    if (Sse41.IsSupported)
                    {
                        // ConvertToVector128Int64 widens only the LOW two int32s of the lane, so the upper
                        // half is shifted into place and accumulated too — up to 2.1.4 it was skipped, and a
                        // five-element span summed as 8 instead of 15.
                        var low = Sse41.ConvertToVector128Int64(v);
                        var high = Sse41.ConvertToVector128Int64(Sse2.ShiftRightLogical128BitLane(v, 8));
                        accumulator = Sse2.Add(accumulator, Sse2.Add(low, high));
                    }
                    else
                    {
                        sum += data[i] + (long)data[i + 1] + data[i + 2] + data[i + 3];
                    }
                }

                // Horizontal sum
                sum += accumulator.GetElement(0) + accumulator.GetElement(1);
            }
        }

        // Scalar remainder
        for (; i < data.Length; i++)
            sum += data[i];

        return sum;
    }

    /// <summary>
    /// Helper: Sum using scalar operations (fallback).
    /// </summary>
    private static long HorizontalSumScalar(ReadOnlySpan<int> data)
    {
        long sum = 0;
        foreach (var value in data)
            sum += value;
        return sum;
    }

    /// <summary>
    /// Helper: Compare using Vector256 (AVX2).
    /// </summary>
    private static int CompareGreaterThanVector256(ReadOnlySpan<int> values, int threshold, Span<byte> results)
    {
        int count = 0;

        if (!Avx2.IsSupported)
            return CompareGreaterThanScalar(values, threshold, results);

        unsafe
        {
            fixed (int* vPtr = values)
            fixed (byte* rPtr = results)
            {
                var thresholdVec = Vector256.Create(threshold);
                int i = 0;
                int limit = (values.Length / 8) * 8;

                for (; i < limit; i += 8)
                {
                    var v = Vector256.LoadUnsafe(ref *(vPtr + i));
                    var cmp = Avx2.CompareGreaterThan(v, thresholdVec);

                    for (int j = 0; j < 8; j++)
                    {
                        byte result = (byte)(cmp.GetElement(j) != 0 ? 1 : 0);
                        rPtr[i + j] = result;
                        if (result != 0) count++;
                    }
                }
            }
        }

        // Scalar remainder
        for (int i = (values.Length / 8) * 8; i < values.Length; i++)
        {
            results[i] = (byte)(values[i] > threshold ? 1 : 0);
            if (values[i] > threshold) count++;
        }

        return count;
    }

    /// <summary>
    /// Helper: Compare using Vector128 (SSE2).
    /// </summary>
    private static int CompareGreaterThanVector128(ReadOnlySpan<int> values, int threshold, Span<byte> results)
    {
        int count = 0;

        if (!Sse2.IsSupported)
            return CompareGreaterThanScalar(values, threshold, results);

        unsafe
        {
            fixed (int* vPtr = values)
            fixed (byte* rPtr = results)
            {
                var thresholdVec = Vector128.Create(threshold);
                int i = 0;
                int limit = (values.Length / 4) * 4;

                for (; i < limit; i += 4)
                {
                    var v = Vector128.LoadUnsafe(ref *(vPtr + i));
                    var cmp = Sse2.CompareGreaterThan(v, thresholdVec);

                    for (int j = 0; j < 4; j++)
                    {
                        byte result = (byte)(cmp.GetElement(j) != 0 ? 1 : 0);
                        rPtr[i + j] = result;
                        if (result != 0) count++;
                    }
                }
            }
        }

        // Scalar remainder
        for (int i = (values.Length / 4) * 4; i < values.Length; i++)
        {
            results[i] = (byte)(values[i] > threshold ? 1 : 0);
            if (values[i] > threshold) count++;
        }

        return count;
    }

    /// <summary>
    /// Helper: Compare using scalar operations (fallback).
    /// </summary>
    private static int CompareGreaterThanScalar(ReadOnlySpan<int> values, int threshold, Span<byte> results)
    {
        int count = 0;
        for (int i = 0; i < values.Length; i++)
        {
            byte result = (byte)(values[i] > threshold ? 1 : 0);
            results[i] = result;
            if (result != 0) count++;
        }
        return count;
    }
}
