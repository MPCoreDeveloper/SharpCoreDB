// <copyright file="SingleFileBlockChecksumTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SharpCoreDB;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>
/// Pins the block checksum contract of <see cref="SingleFileStorageProvider.ReadBlockAsync"/>: a block whose bytes no
/// longer match the SHA-256 in its registry entry is reported as corruption (<see cref="ScdbCorruptionException"/>
/// naming the block) and the registry is left untouched. The read used to "self-heal" instead: it recomputed the
/// checksum from the bytes it had just read, rewrote the registry with it and returned those bytes, so a flipped bit on
/// disk became the new truth. The healthy-path tests cover every route that writes a block's bytes or moves it, so a
/// database that is not corrupt never trips the check.
/// </summary>
public sealed class SingleFileBlockChecksumTests : IDisposable
{
    private readonly List<string> _filesToCleanup = [];

    public void Dispose() => TempDatabaseFiles.DeleteAll(_filesToCleanup);

    // ========================================
    // A corrupt block fails loudly
    // ========================================

    [Theory]
    [InlineData(false, BlockCompressionMode.None)]
    [InlineData(false, BlockCompressionMode.Brotli)]
    [InlineData(true, BlockCompressionMode.None)]
    [InlineData(true, BlockCompressionMode.Brotli)]
    public async Task ReadBlockAsync_FlippedDataByteAfterReopen_ThrowsCorruptionNamingTheBlockAndKeepsRegistry(
        bool encrypted, BlockCompressionMode compression)
    {
        var path = NewPath("flip");
        var options = CreateOptions(encrypted, compression);
        var victim = Payload("victim", 3000);
        var bystander = Payload("bystander", 3000);

        long victimOffset;
        long registryOffset;
        int registryLength;
        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            await provider.WriteBlockAsync("victim", victim);
            await provider.WriteBlockAsync("bystander", bystander);
            await provider.ForceFlushAsync();

            victimOffset = provider.GetBlockMetadata("victim")!.Offset;
            registryOffset = (long)provider.RootRegistryOffset;
            registryLength = (int)provider.RootRegistryLength;
        }

        FlipByte(path, victimOffset + 17);
        var registryBefore = ReadRange(path, registryOffset, registryLength);

        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            var ex = await Assert.ThrowsAsync<ScdbCorruptionException>(() => provider.ReadBlockAsync("victim"));
            Assert.Equal("victim", ex.BlockName);
            Assert.Equal(victimOffset, ex.Offset);
            Assert.Contains("victim", ex.Message, StringComparison.Ordinal);

            // Not healed: a second read fails the same way, and the other block is unaffected.
            await Assert.ThrowsAsync<ScdbCorruptionException>(() => provider.ReadBlockAsync("victim"));
            Assert.Equal(bystander, await provider.ReadBlockAsync("bystander"));
        }

        Assert.Equal(registryBefore, ReadRange(path, registryOffset, registryLength));

        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            await Assert.ThrowsAsync<ScdbCorruptionException>(() => provider.ReadBlockAsync("victim"));
        }
    }

    // ========================================
    // A healthy database never trips the check
    // ========================================

    [Theory]
    [InlineData(false, BlockCompressionMode.None)]
    [InlineData(false, BlockCompressionMode.Brotli)]
    [InlineData(false, BlockCompressionMode.GZip)]
    [InlineData(true, BlockCompressionMode.None)]
    [InlineData(true, BlockCompressionMode.Brotli)]
    public async Task ReadBlockAsync_HealthyWriteFlushReopenVacuum_ReadsEveryBlockExactly(
        bool encrypted, BlockCompressionMode compression)
    {
        var path = NewPath("healthy");
        var options = CreateOptions(encrypted, compression);
        var expected = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            for (var i = 0; i < 8; i++)
            {
                expected[$"b{i}"] = Payload($"b{i}", 500 + (i * 900));
                await provider.WriteBlockAsync($"b{i}", expected[$"b{i}"]);

                // Read-your-writes, before the write-behind worker has persisted anything.
                Assert.Equal(expected[$"b{i}"], await provider.ReadBlockAsync($"b{i}"));
            }

            // Grow (relocates), shrink (in place), delete, and a new block that may reuse the freed pages.
            expected["b1"] = Payload("b1-grown", 20_000);
            await provider.WriteBlockAsync("b1", expected["b1"]);
            expected["b6"] = Payload("b6-shrunk", 40);
            await provider.WriteBlockAsync("b6", expected["b6"]);
            await provider.DeleteBlockAsync("b3");
            expected.Remove("b3");
            expected["fresh"] = Payload("fresh", 2500);
            await provider.WriteBlockAsync("fresh", expected["fresh"]);

            await AssertAllAsync(provider, expected);
            await provider.ForceFlushAsync();
            await AssertAllAsync(provider, expected);
        }

        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            await AssertAllAsync(provider, expected);

            var incremental = await provider.VacuumAsync(VacuumMode.Incremental);
            Assert.True(incremental.Success, incremental.ErrorMessage);
            await AssertAllAsync(provider, expected);

            var full = await provider.VacuumAsync(VacuumMode.Full);
            Assert.True(full.Success, full.ErrorMessage);
            await AssertAllAsync(provider, expected);

            expected["after-vacuum"] = Payload("after-vacuum", 7000);
            await provider.WriteBlockAsync("after-vacuum", expected["after-vacuum"]);
            await provider.ForceFlushAsync();
        }

        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            await AssertAllAsync(provider, expected);
        }
    }

    [Fact]
    public async Task ReadBlockAsync_AfterDelete_ReturnsNull()
    {
        var path = NewPath("delete");
        using var provider = SingleFileStorageProvider.Open(path, CreateOptions(false, BlockCompressionMode.None));

        await provider.WriteBlockAsync("gone", Payload("gone", 3000));
        await provider.ForceFlushAsync();
        Assert.NotNull(await provider.ReadBlockAsync("gone")); // puts the entry in the metadata cache

        await provider.DeleteBlockAsync("gone");

        Assert.False(provider.BlockExists("gone"));
        Assert.Null(await provider.ReadBlockAsync("gone"));
    }

    [Fact]
    public async Task DeleteBlockAsync_WhileWriteIsQueued_BlockStaysDeletedAndPagesAreNotClobbered()
    {
        var path = NewPath("delete-queued");
        var options = CreateOptions(false, BlockCompressionMode.None);
        var survivor = Payload("survivor", 4000);

        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            for (var round = 0; round < 20; round++)
            {
                // The write is still queued when the delete frees its pages; the next block may be given those pages.
                await provider.WriteBlockAsync("doomed", Payload($"doomed-{round}", 4000));
                await provider.DeleteBlockAsync("doomed");
                await provider.WriteBlockAsync($"survivor{round}", survivor);
            }

            await provider.ForceFlushAsync();
            Assert.False(provider.BlockExists("doomed"));
        }

        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            Assert.False(provider.BlockExists("doomed"));
            for (var round = 0; round < 20; round++)
            {
                Assert.Equal(survivor, await provider.ReadBlockAsync($"survivor{round}"));
            }
        }
    }

    [Fact]
    public async Task VacuumIncremental_MovedBlockThenFreedPagesReused_ReadsMovedBlock()
    {
        var path = NewPath("vacuum-move");
        var options = CreateOptions(false, BlockCompressionMode.None);
        var mover = Payload("mover", 3000);

        using var provider = SingleFileStorageProvider.Open(path, options);

        await provider.WriteBlockAsync("hole", Payload("hole", 9000));
        await provider.WriteBlockAsync("mover", mover);
        await provider.ForceFlushAsync();
        await provider.DeleteBlockAsync("hole");
        await provider.ForceFlushAsync();
        Assert.Equal(mover, await provider.ReadBlockAsync("mover")); // caches the entry at its old offset

        var result = await provider.VacuumAsync(VacuumMode.Incremental);
        Assert.True(result.Success, result.ErrorMessage);

        // Fill the free space, including the pages the moved block left behind.
        for (var i = 0; i < 6; i++)
        {
            await provider.WriteBlockAsync($"filler{i}", Payload($"filler{i}", 3000));
        }

        await provider.ForceFlushAsync();
        Assert.Equal(mover, await provider.ReadBlockAsync("mover"));
    }

    [Fact]
    public async Task UpdateBlockAsync_DeltaWrites_KeepTheChecksumValidAcrossReopen()
    {
        var path = NewPath("delta");
        var options = CreateOptions(false, BlockCompressionMode.None);
        var data = Payload("delta", 9000);

        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            await provider.WriteBlockAsync("delta", data);

            // Issued straight after the queued write: the delta must land on top of it, not under it.
            var patch = Encoding.UTF8.GetBytes("PATCHED");
            await provider.UpdateBlockAsync("delta", 100, patch);
            patch.CopyTo(data, 100);
            Assert.Equal(data, await provider.ReadBlockAsync("delta"));

            data[5000] = (byte)'#';
            data[8000] = (byte)'#';
            await provider.UpdateBlockAsync("delta", data, [(5000, 1), (8000, 1)]);
            Assert.Equal(data, await provider.ReadBlockAsync("delta"));

            await provider.ForceFlushAsync();
        }

        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            Assert.Equal(data, await provider.ReadBlockAsync("delta"));
        }
    }

    [Fact]
    public async Task GetWriteStream_RawOverwrite_KeepsTheChecksumValidAcrossReopen()
    {
        var path = NewPath("stream");
        var options = CreateOptions(false, BlockCompressionMode.None);
        var data = Payload("stream", 3000);

        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            await provider.WriteBlockAsync("raw", data);

            var replacement = Payload("STREAM", 3000);
            using (var stream = provider.GetWriteStream("raw"))
            {
                stream.Write(replacement, 0, replacement.Length);
            }

            data = replacement;
            Assert.Equal(data, await provider.ReadBlockAsync("raw"));
            await provider.ForceFlushAsync();
        }

        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            Assert.Equal(data, await provider.ReadBlockAsync("raw"));
        }
    }

    [Fact]
    public async Task ReadBlockAsync_ConcurrentRewrites_NeverSeesAnUnwrittenBlock()
    {
        var path = NewPath("concurrent");
        using var provider = SingleFileStorageProvider.Open(path, CreateOptions(false, BlockCompressionMode.None));

        await provider.WriteBlockAsync("hot", Payload("hot-0", 600));
        using var done = new CancellationTokenSource();

        var writer = Task.Run(async () =>
        {
            try
            {
                for (var i = 1; i <= 300; i++)
                {
                    // Growing payloads relocate the block, so its registry entry points at pages not yet written.
                    await provider.WriteBlockAsync("hot", Payload($"hot-{i}", 600 + (i * 97)));
                }
            }
            finally
            {
                done.Cancel();
            }
        });

        var reads = 0;
        while (!done.IsCancellationRequested)
        {
            var data = await provider.ReadBlockAsync("hot");
            Assert.NotNull(data);
            Assert.StartsWith("hot-", Encoding.UTF8.GetString(data!, 0, 4), StringComparison.Ordinal);
            reads++;
        }

        await writer;
        Assert.True(reads > 0);
    }

    // ========================================
    // Issue #899: raw writes clear the Compressed flag
    // ========================================

    [Fact]
    public async Task UpdateBlockAsync_OnCompressedBlock_ClearsCompressedFlag_AndReadDoesNotDecompressRawBytes()
    {
        var path = NewPath("delta-compressed");
        var options = CreateOptions(false, BlockCompressionMode.Brotli);
        var data = RepeatablePayload(9000);

        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            await provider.WriteBlockAsync("cmp", data);
            await provider.ForceFlushAsync();
            var stored = provider.GetBlockMetadata("cmp")!;
            Assert.True(stored.Size < data.Length, $"payload should compress (stored {stored.Size} of {data.Length})");
            Assert.Equal(data, await provider.ReadBlockAsync("cmp"));

            // A delta write stores raw bytes; before the fix the Compressed flag stayed set and the next read tried
            // to Brotli-decompress them.
            var patch = Encoding.UTF8.GetBytes("PATCH");
            await provider.UpdateBlockAsync("cmp", 8, patch);

            var read = await provider.ReadBlockAsync("cmp");
            Assert.NotNull(read);
            Assert.Equal(patch, read!.AsSpan(8, patch.Length).ToArray());

            await provider.ForceFlushAsync();
        }

        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            var read = await provider.ReadBlockAsync("cmp");
            Assert.NotNull(read);
            Assert.Equal(Encoding.UTF8.GetBytes("PATCH"), read!.AsSpan(8, 5).ToArray());
        }
    }

    [Fact]
    public async Task GetWriteStream_RawOverwrite_OnCompressedBlock_ClearsCompressedFlag_AndReadsRawBytes()
    {
        var path = NewPath("stream-compressed");
        var options = CreateOptions(false, BlockCompressionMode.Brotli);
        var data = RepeatablePayload(9000);

        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            await provider.WriteBlockAsync("cmp", data);
            await provider.ForceFlushAsync();
            var stored = provider.GetBlockMetadata("cmp")!;
            Assert.True(stored.Size < data.Length, "payload should compress");

            // The stream overwrites the stored (compressed) bytes with raw bytes of exactly the stored length.
            var replacement = Payload("RAW-STREAM", (int)stored.Size);
            using (var stream = provider.GetWriteStream("cmp"))
            {
                stream.Write(replacement, 0, replacement.Length);
            }

            Assert.Equal(replacement, await provider.ReadBlockAsync("cmp"));
            await provider.ForceFlushAsync();
        }

        using (var provider = SingleFileStorageProvider.Open(path, options))
        {
            var stored = provider.GetBlockMetadata("cmp")!;
            Assert.Equal(stored.Size, (long)stored.Size);
            var read = await provider.ReadBlockAsync("cmp");
            Assert.NotNull(read);
            Assert.Equal("RAW-STREAM", Encoding.UTF8.GetString(read!, 0, 10));
        }
    }

    // ========================================
    // Issue #903: checksum validation hashes the stored bytes
    // ========================================

    [Theory]
    [InlineData(true, BlockCompressionMode.None)]
    [InlineData(true, BlockCompressionMode.Brotli)]
    [InlineData(false, BlockCompressionMode.Brotli)]
    public async Task CorruptionDetector_EncryptedOrCompressedBlocks_ReportsNoChecksumMismatch(
        bool encrypted, BlockCompressionMode compression)
    {
        var path = NewPath("detector");
        var options = CreateOptions(encrypted, compression);
        using var provider = SingleFileStorageProvider.Open(path, options);
        await provider.WriteBlockAsync("secret", RepeatablePayload(6000));
        await provider.ForceFlushAsync();

        using var detector = new CorruptionDetector(provider, ValidationMode.Standard);
        var report = await detector.ValidateAsync();

        // The registry checksum covers the stored (encrypted/compressed) bytes; the detector used to hash the
        // decrypted block instead and reported a healthy encrypted block as corrupt.
        Assert.False(report.IsCorrupted);
        Assert.DoesNotContain(report.Issues, static i => i.Type == IssueType.ChecksumMismatch);
    }

    // ========================================
    // Issue #904: a no-op incremental vacuum returns its allocation
    // ========================================

    [Fact]
    public async Task VacuumIncremental_RepeatedNoOpRuns_DoNotLeakFreePages()
    {
        var path = NewPath("vacuum-noop");
        using var provider = SingleFileStorageProvider.Open(path, CreateOptions(false, BlockCompressionMode.None));
        await provider.WriteBlockAsync("b", Payload("b", 3000));
        await provider.ForceFlushAsync();

        var warmup = await provider.VacuumAsync(VacuumMode.Incremental);
        Assert.True(warmup.Success, warmup.ErrorMessage);
        var before = provider.GetStatistics();

        for (var round = 0; round < 5; round++)
        {
            // Dirty the block again (the incremental vacuum only inspects dirty blocks); it already sits at the
            // earliest free position, so no run can move it — each one used to leak the page it allocated.
            await provider.UpdateBlockAsync("b", 0, new byte[] { (byte)('A' + round) });
            var result = await provider.VacuumAsync(VacuumMode.Incremental);
            Assert.True(result.Success, result.ErrorMessage);
        }

        var after = provider.GetStatistics();
        Assert.Equal(before.FreePages, after.FreePages);
        Assert.Equal(before.PageCount, after.PageCount);
    }

    // ========================================
    // Issue #905: a read stream takes the write-batch lock
    // ========================================

    [Fact]
    public async Task GetReadStream_WhileDeltaWritesRun_ReadsExactlyItsBlock()
    {
        var path = NewPath("stream-lock");
        using var provider = SingleFileStorageProvider.Open(path, CreateOptions(false, BlockCompressionMode.None));
        var content = Payload("read-target", 2000);
        await provider.WriteBlockAsync("target", content);
        await provider.WriteBlockAsync("noise", Payload("noise", 4000));
        await provider.ForceFlushAsync();

        using var done = new CancellationTokenSource();
        var writer = Task.Run(async () =>
        {
            try
            {
                for (var i = 0; i < 400; i++)
                {
                    await provider.UpdateBlockAsync("noise", i % 3000, new byte[] { (byte)i });
                }
            }
            finally
            {
                done.Cancel();
            }
        });

        var reads = 0;
        using (var stream = provider.GetReadStream("target")!)
        {
            while (true)
            {
                stream.Position = 0;
                var buffer = new byte[content.Length];
                var offset = 0;
                while (offset < buffer.Length)
                {
                    var n = stream.Read(buffer, offset, buffer.Length - offset);
                    if (n == 0)
                    {
                        break;
                    }

                    offset += n;
                }

                // The stream moves the shared FileStream position and reads its range; without the lock a delta
                // write can interleave into that range and the read returns foreign bytes.
                Assert.Equal(content, buffer);
                reads++;
                if (done.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        await writer;
        Assert.True(reads > 0);
    }

    // ========================================
    // Issue #906: a registry snapshot never persists a block whose bytes are still queued
    // ========================================

    [Fact]
    public async Task RegistrySnapshot_SkipsQueuedBlocksUntilTheWorkerCommitsThem()
    {
        var path = NewPath("registry-pending");
        using var provider = SingleFileStorageProvider.Open(path, CreateOptions(false, BlockCompressionMode.None));
        using var registry = new BlockRegistry(provider);

        var committed = BlockEntry.WithName("committed", new BlockEntry
        {
            BlockType = (uint)SharpCoreDB.Storage.Scdb.BlockType.TableData,
            Offset = 16384,
            Length = 128
        });
        var pending = BlockEntry.WithName("pending", new BlockEntry
        {
            BlockType = (uint)SharpCoreDB.Storage.Scdb.BlockType.TableData,
            Offset = 32768,
            Length = 256
        });

        registry.AddOrUpdateBlock("committed", committed);
        registry.AddPendingBlock("pending", pending);
        Assert.True(registry.TryGetBlock("pending", out _)); // visible in memory at once

        await registry.FlushAsync();
        registry.Reload(provider.RootRegistryOffset, provider.RootRegistryLength);

        Assert.True(registry.TryGetBlock("committed", out _));
        Assert.False(registry.TryGetBlock("pending", out _)); // queued bytes are not persisted

        // The worker's commit (bytes on disk) makes the entry snapshot-able.
        registry.AddOrUpdateBlock("pending", pending);
        await registry.FlushAsync();
        registry.Reload(provider.RootRegistryOffset, provider.RootRegistryLength);

        Assert.True(registry.TryGetBlock("pending", out _));
    }

    // ========================================
    // Helpers
    // ========================================

    private string NewPath(string label)
    {
        var path = Path.Combine(Path.GetTempPath(), $"scdb_checksum_{label}_{Guid.NewGuid():N}.scdb");
        _filesToCleanup.Add(path);
        return path;
    }

    private static DatabaseOptions CreateOptions(bool encrypted, BlockCompressionMode compression)
    {
        var options = DatabaseOptions.CreateSingleFileDefault();
        options.PageSize = 4096;
        options.EnableMemoryMapping = false;
        options.BlockCompression = compression;
        options.CompressionThreshold = 64;
        if (encrypted)
        {
            options.EnableEncryption = true;
            options.EncryptionKey = FixedKey;
        }

        return options;
    }

    private static readonly byte[] FixedKey = SHA256.HashData(Encoding.UTF8.GetBytes("checksum-tests-key"));

    /// <summary>A payload that starts with <paramref name="label"/> and mixes in varied bytes so compression does not
    /// shrink it to a few bytes.</summary>
    private static byte[] Payload(string label, int length)
    {
        var bytes = new byte[length];
        var seed = Encoding.UTF8.GetBytes(label + ":");
        for (var i = 0; i < length; i++)
        {
            bytes[i] = i < seed.Length ? seed[i] : (byte)('a' + ((i * 31 + label.Length) % 26));
        }

        return bytes;
    }

    /// <summary>A payload of one repeated 64-byte pseudo-random block: compressible, yet large enough compressed to
    /// take a small raw delta.</summary>
    private static byte[] RepeatablePayload(int length)
    {
        var seed = new byte[64];
        new Random(42).NextBytes(seed);
        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
        {
            bytes[i] = seed[i % seed.Length];
        }

        return bytes;
    }

    private static async Task AssertAllAsync(SingleFileStorageProvider provider, Dictionary<string, byte[]> expected)
    {
        foreach (var (name, bytes) in expected)
        {
            Assert.Equal(bytes, await provider.ReadBlockAsync(name));
        }
    }

    private static void FlipByte(string path, long position)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        fs.Position = position;
        var b = fs.ReadByte();
        fs.Position = position;
        fs.WriteByte((byte)(b ^ 0x01));
    }

    private static byte[] ReadRange(string path, long position, int length)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buffer = new byte[length];
        fs.Position = position;
        fs.ReadExactly(buffer);
        return buffer;
    }
}
