// <copyright file="BlockCompressor.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using SharpCoreDB.Storage;
using SharpCoreDB.Compression;

/// <summary>
/// Compression/decompression for SingleFile block payloads.
/// AOT-safe: uses only BCL streams, no reflection.
/// </summary>
internal static class BlockCompressor
{
    /// <summary>
    /// Compresses data using the specified compression mode and level.
    /// Returns the original data if mode is None.
    /// </summary>
    public static byte[] Compress(
        ReadOnlySpan<byte> data,
        BlockCompressionMode mode,
        OptionalCompressionLevel level = OptionalCompressionLevel.Optimal)
    {
        if (mode == BlockCompressionMode.None) return data.ToArray();

#if NET11_0_OR_GREATER
        // Zstd uses the BCL's span-based encoder instead of the stream wrapper (plan §9 / round-3
        // research rec 8). This runs once per block above DatabaseOptions.CompressionThreshold on the
        // write path, and the stream shape allocated a MemoryStream, a ZstandardStream and their
        // internal buffers per call. Measured in a standalone probe on .NET 11 RC1 (2026-10-09):
        // 2.480 B per 4 KB block and 33.896 B per 64 KB block, against ~77 B / ~785 B — the returned
        // frame — for the encoder + pooled-destination shape below.
        //
        // The encoder is reused per thread through Reset(), which the same probe proved produces a
        // frame byte-identical to a fresh instance's. It is deliberately NOT claimed to be identical
        // to the stream wrapper's frame: at quality 5 the encoder's frame measured 77 B where the
        // stream's was 83 B on a 4 KB block, and 785 B where the stream's was 784 B on a 64 KB one —
        // so the sizes differ in either direction and the difference was measured, not decomposed.
        // Compatibility rests on both being valid Zstandard frames that Decompress reads, which is what
        // BlockCompressor_Zstd_BlockSizesAroundThreshold_RoundTrip and
        // BlockCompressor_Decompress_ReadsFramesWrittenByTheStreamWriter (tests/SharpCoreDB.Tests/
        // Storage/CompressionLevelTests.cs) pin.
        //
        // Failure of any premise falls back to the stream path below rather than to a wrong frame.
        if (mode == BlockCompressionMode.Zstd && TryCompressZstd(data, level, out byte[] frame))
        {
            return frame;
        }

        // GZip and Brotli follow the same shape (docs/net11/NET11_C15_AUDIT.md section 4.2, 2026-12-16).
        // Standalone probe on the GA runtime, 4 KB / 64 KB blocks, min of 5 rounds after warm-up: GZip
        // 9.632 -> 3.144 B/op and 148.040 -> 49.392 B/op (76,8 -> 71,0 us / 1.376,7 -> 1.354,7 us),
        // Brotli 9.488 -> 3.112 B/op and 147.732 -> 49.192 B/op (332,0 -> 171,3 us / 548,6 -> 498,7 us)
        // — the returned frame is the dominant term once the MemoryStream + stream pair is gone. The
        // GZip encoder is reused through Reset(); the
        // Brotli one-shot API has no Reset. Frames stay valid for the stream decoder and the BCL's own
        // streams: sizes differ from the stream output by at most a byte or two (probe: GZip quality 1
        // 4.116 vs 4.117, quality 6/9 same size; Brotli quality 1/4/11 same size), pinned by the
        // round-trip and cross-reader tests. Unlike Zstd, GetMaxCompressedLength(0) fits the empty
        // frame (GZip 25 >= 20 B, Brotli 2 >= 1 B), so a zero-length block takes the span path too.
        if (mode == BlockCompressionMode.GZip && TryCompressGZip(data, level, out byte[] gzipFrame))
        {
            return gzipFrame;
        }

        if (mode == BlockCompressionMode.Brotli && TryCompressBrotli(data, level, out byte[] brotliFrame))
        {
            return brotliFrame;
        }
#endif

        using var output = new MemoryStream(data.Length / 2);
        using (var compressor = CreateCompressor(output, mode, level))
        {
            compressor.Write(data);
        }
        return output.ToArray();
    }

    /// <summary>
    /// Decompresses data using the specified compression mode.
    /// Returns the original data if mode is None.
    /// </summary>
    /// <remarks>
    /// Deliberately still stream-based for Zstd, GZip and Brotli. A span-based decoder needs a destination
    /// size up front, and <c>ZstandardDecoder.TryGetMaxDecompressedLength</c> is not usable for the
    /// frames already on disk: for a stream-written frame it answers with the 128 KiB window bound
    /// rather than the block's content size (probe, RC.1: a 4 KB block written by this class's stream
    /// path reports 131.072). Reading is not the write path this plan measures, so the growth-on-demand
    /// MemoryStream stays until a reader-shaped measurement justifies the change.
    /// </remarks>
    public static byte[] Decompress(ReadOnlySpan<byte> data, BlockCompressionMode mode)
    {
        if (mode == BlockCompressionMode.None) return data.ToArray();

        using var input = new MemoryStream(data.ToArray());
        using var decompressor = CreateDecompressor(input, mode);
        using var output = new MemoryStream();
        decompressor.CopyTo(output);
        return output.ToArray();
    }

    private static Stream CreateCompressor(Stream output, BlockCompressionMode mode, OptionalCompressionLevel level) => mode switch
    {
        BlockCompressionMode.Brotli => new BrotliStream(output, ToBcl(level), leaveOpen: false),
        BlockCompressionMode.GZip => new GZipStream(output, ToBcl(level), leaveOpen: false),
#if NET11_0_OR_GREATER
        BlockCompressionMode.Zstd => new ZstandardStream(output, ZstdOptions(level), leaveOpen: false),
#else
        BlockCompressionMode.Zstd => throw new PlatformNotSupportedException(
            "Zstd compression requires .NET 11 or later. Current runtime: " + Environment.Version),
#endif
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private static Stream CreateDecompressor(Stream input, BlockCompressionMode mode) => mode switch
    {
        BlockCompressionMode.Brotli => new BrotliStream(input, CompressionMode.Decompress, leaveOpen: false),
        BlockCompressionMode.GZip => new GZipStream(input, CompressionMode.Decompress, leaveOpen: false),
#if NET11_0_OR_GREATER
        BlockCompressionMode.Zstd => new ZstandardStream(input, CompressionMode.Decompress, leaveOpen: false),
#else
        BlockCompressionMode.Zstd => throw new PlatformNotSupportedException(
            "Zstd decompression requires .NET 11 or later. Current runtime: " + Environment.Version),
#endif
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    /// <summary>
    /// Maps OptionalCompressionLevel to BCL CompressionLevel.
    /// </summary>
    private static CompressionLevel ToBcl(OptionalCompressionLevel level) =>
        level switch
        {
            OptionalCompressionLevel.Fastest => CompressionLevel.Fastest,
            OptionalCompressionLevel.SmallestSize => CompressionLevel.SmallestSize,
            _ => CompressionLevel.Optimal
        };

#if NET11_0_OR_GREATER
    /// <summary>
    /// This thread's reusable Zstd encoder, or <c>null</c> when the span path has not run yet.
    /// </summary>
    /// <remarks>
    /// <c>Reset()</c> carries an instance to its next frame and keeps the options it was built with
    /// (proved on RC.1: a reset instance's frame is byte-identical to a fresh instance's), so the
    /// encoder is rebuilt only when a caller asks for a different <see cref="OptionalCompressionLevel"/>.
    /// Thread-static is the same single-writer-per-handle assumption the storage layer's cached file
    /// handles already make, and it keeps the reuse lock-free.
    /// </remarks>
    [ThreadStatic]
    private static ZstandardEncoder? _zstdEncoder;

    /// <summary>The level <see cref="_zstdEncoder"/> was constructed with, or <c>null</c> when unused.</summary>
    [ThreadStatic]
    private static OptionalCompressionLevel? _zstdEncoderLevel;

    /// <summary>
    /// Compresses <paramref name="data"/> with a reused encoder and a pooled destination.
    /// </summary>
    /// <returns>
    /// <c>false</c> — leaving <paramref name="frame"/> empty — when the encoder did not finish in one
    /// call, so <see cref="Compress"/> can take its stream path instead of publishing a frame that
    /// might be truncated.
    /// </returns>
    private static bool TryCompressZstd(ReadOnlySpan<byte> data, OptionalCompressionLevel level, out byte[] frame)
    {
        frame = [];

        // Empty input keeps the stream path: it produces the valid empty frame, and sizing a pooled
        // buffer for zero bytes buys nothing.
        if (data.IsEmpty) return false;

        int capacity = checked((int)ZstandardEncoder.GetMaxCompressedLength(data.Length));
        byte[] destination = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            ZstandardEncoder encoder = GetZstdEncoder(level);
            OperationStatus status = encoder.Compress(
                data,
                destination.AsSpan(0, capacity),
                out int consumed,
                out int written,
                isFinalBlock: true);

            if (status != OperationStatus.Done || consumed != data.Length)
            {
                // Unreachable in practice: GetMaxCompressedLength is an upper bound (probe measured
                // 4.174 B of capacity for a 4 KB block that produced 84 B), and isFinalBlock: true
                // ends the frame in one call. It exists so a future sizing change cannot become a
                // corrupt block on disk.
                return false;
            }

            frame = destination.AsSpan(0, written).ToArray();
            return true;
        }
        finally
        {
            // Returned even when the frame was published: the returned array is a copy.
            ArrayPool<byte>.Shared.Return(destination);
        }
    }

    /// <summary>
    /// Returns this thread's Zstd encoder for <paramref name="level"/>, reset for a new frame.
    /// </summary>
    private static ZstandardEncoder GetZstdEncoder(OptionalCompressionLevel level)
    {
        if (_zstdEncoder is null || _zstdEncoderLevel != level)
        {
            _zstdEncoder?.Dispose();
            _zstdEncoder = new ZstandardEncoder(ZstdOptions(level));
            _zstdEncoderLevel = level;
        }
        else
        {
            _zstdEncoder.Reset();
        }

        return _zstdEncoder;
    }

    /// <summary>
    /// Builds Zstandard compression options for the net11.0 native Zstandard path.
    /// <see cref="OptionalCompressionLevel"/> is mapped onto Zstandard's quality scale (1 = fastest,
    /// 22 = best ratio), and a frame checksum is appended so corruption is detected on read.
    /// </summary>
    private static ZstandardCompressionOptions ZstdOptions(OptionalCompressionLevel level) =>
        new()
        {
            Quality = level switch
            {
                OptionalCompressionLevel.Fastest => 1,
                OptionalCompressionLevel.SmallestSize => 19,
                _ => 5, // Optimal: balanced, above zstd's default level 3
            },
            AppendChecksum = true,
        };

    /// <summary>
    /// This thread's reusable GZip encoder, or <c>null</c> when the span path has not run yet.
    /// </summary>
    /// <remarks>
    /// Same single-writer-per-handle assumption as <see cref="_zstdEncoder"/>; <c>Reset()</c> carries the
    /// instance to its next frame and keeps the quality it was built with, so the encoder is rebuilt only
    /// when a caller asks for a different <see cref="OptionalCompressionLevel"/>.
    /// </remarks>
    [ThreadStatic]
    private static GZipEncoder? _gzipEncoder;

    /// <summary>The level <see cref="_gzipEncoder"/> was constructed with.</summary>
    [ThreadStatic]
    private static OptionalCompressionLevel? _gzipEncoderLevel;

    /// <summary>
    /// Compresses <paramref name="data"/> with the .NET 11 span-based GZip encoder and a pooled destination.
    /// </summary>
    /// <returns>
    /// <c>false</c> — leaving <paramref name="frame"/> empty — when the encoder did not finish in one
    /// call or the bound does not fit an <see cref="int"/>, so <see cref="Compress"/> can take its
    /// stream path instead of publishing a frame that might be truncated.
    /// </returns>
    private static bool TryCompressGZip(ReadOnlySpan<byte> data, OptionalCompressionLevel level, out byte[] frame)
    {
        frame = [];

        long maxLength = GZipEncoder.GetMaxCompressedLength(data.Length);
        if (maxLength > int.MaxValue)
        {
            return false;
        }

        int capacity = checked((int)maxLength);
        byte[] destination = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            GZipEncoder encoder = GetGZipEncoder(level);
            OperationStatus status = encoder.Compress(
                data,
                destination.AsSpan(0, capacity),
                out int consumed,
                out int written,
                isFinalBlock: true);

            if (status != OperationStatus.Done || consumed != data.Length)
            {
                return false;
            }

            frame = destination.AsSpan(0, written).ToArray();
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(destination);
        }
    }

    /// <summary>
    /// Returns this thread's GZip encoder for <paramref name="level"/>, reset for a new frame.
    /// </summary>
    private static GZipEncoder GetGZipEncoder(OptionalCompressionLevel level)
    {
        if (_gzipEncoder is null || _gzipEncoderLevel != level)
        {
            _gzipEncoder?.Dispose();
            _gzipEncoder = new GZipEncoder(ToGZipQuality(level));
            _gzipEncoderLevel = level;
        }
        else
        {
            _gzipEncoder.Reset();
        }

        return _gzipEncoder;
    }

    /// <summary>Maps <see cref="OptionalCompressionLevel"/> to GZipEncoder's zlib quality scale (0-9).</summary>
    private static int ToGZipQuality(OptionalCompressionLevel level) =>
        level switch
        {
            OptionalCompressionLevel.Fastest => 1,
            OptionalCompressionLevel.SmallestSize => 9,
            _ => 6, // Optimal: zlib's default level, the size GZipStream(CompressionLevel.Optimal) produces
        };

    /// <summary>
    /// Brotli window log2 used by the span path; matches the default window of <see cref="BrotliStream"/>.
    /// </summary>
    private const int BrotliWindowLog2 = 22;

    /// <summary>
    /// Compresses <paramref name="data"/> with the .NET 11 one-shot <see cref="BrotliEncoder"/> and a pooled destination.
    /// </summary>
    /// <remarks>
    /// <see cref="BrotliEncoder"/> has no <c>Reset()</c>, so unlike Zstd and GZip there is no reusable
    /// thread-static instance: <c>TryCompress</c> builds its own encoder state per call, exactly as a
    /// <see cref="BrotliStream"/> would. The lever here is the pooled destination and the removed
    /// MemoryStream + stream pair, not encoder reuse.
    /// </remarks>
    /// <returns>
    /// <c>false</c> — leaving <paramref name="frame"/> empty — when the encoder refused the buffer, so
    /// <see cref="Compress"/> can take its stream path instead.
    /// </returns>
    private static bool TryCompressBrotli(ReadOnlySpan<byte> data, OptionalCompressionLevel level, out byte[] frame)
    {
        frame = [];

        int capacity = BrotliEncoder.GetMaxCompressedLength(data.Length);
        byte[] destination = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            if (!BrotliEncoder.TryCompress(
                    data,
                    destination.AsSpan(0, capacity),
                    out int written,
                    ToBrotliQuality(level),
                    BrotliWindowLog2))
            {
                return false;
            }

            frame = destination.AsSpan(0, written).ToArray();
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(destination);
        }
    }

    /// <summary>Maps <see cref="OptionalCompressionLevel"/> to Brotli's quality scale (0-11).</summary>
    private static int ToBrotliQuality(OptionalCompressionLevel level) =>
        level switch
        {
            OptionalCompressionLevel.Fastest => 1,
            OptionalCompressionLevel.SmallestSize => 11,
            _ => 4, // Optimal: the quality BrotliStream maps CompressionLevel.Optimal to
        };
#endif
}