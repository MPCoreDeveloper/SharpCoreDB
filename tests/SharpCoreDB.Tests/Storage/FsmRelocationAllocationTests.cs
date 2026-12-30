// <copyright file="FsmRelocationAllocationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.IO;
using System.Threading.Tasks;
using SharpCoreDB;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>
/// REGRESSION TESTS: single-file new-block allocation guard (issue #1146).
/// The guard must accept allocations from freed old-FSM pages below FsmBlockEnd and reject only
/// extents that actually overlap the current FSM block.
/// </summary>
public sealed class FsmRelocationAllocationTests : IDisposable
{
    private readonly string _testDbPath;

    public FsmRelocationAllocationTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), $"fsm_relocation_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", ".wal", ".lock", ".vacuum.tmp", ".backup" })
        {
            try
            {
                var path = _testDbPath + suffix;
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    /// <summary>
    /// Row 1 / I1 / I5: after FSM relocation, a small new block reuses the freed old-FSM extent below
    /// FsmBlockEnd, stays allocated in the bitmap, and round-trips after close and reopen.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FsmRelocation_NewSmallBlock_UsesFreedOldFsmPages_AndRoundtripsAfterReopen(bool encrypted)
    {
        var options = FsmRelocationOptions(encrypted);
        var smallPayload = new byte[] { 0x11, 0x22, 0x33, 0x44 };
        var largePayload = CreatePayload(2 * 1024 * 1024, seed: 5);
        ulong oldFsmOffset;
        long freePagesAfterSmallWrite;

        using (var provider = SingleFileStorageProvider.Open(_testDbPath, options))
        {
            Assert.True(provider.BlockRegistry.TryGetBlock(ScdbFileHeader.FSM_BLOCK_NAME, out var initialFsm));
            oldFsmOffset = initialFsm.Offset;

            await provider.WriteBlockAsync("large", largePayload);
            await provider.ForceFlushAsync();

            Assert.True(provider.BlockRegistry.TryGetBlock(ScdbFileHeader.FSM_BLOCK_NAME, out var relocatedFsm));
            Assert.True(
                relocatedFsm.Offset > oldFsmOffset,
                $"FSM must relocate above the old FSM block; old={oldFsmOffset}, new={relocatedFsm.Offset}");

            var freePagesBeforeSmallWrite = provider.GetStatistics().FreePages;
            await provider.WriteBlockAsync("small", smallPayload);

            Assert.True(provider.BlockRegistry.TryGetBlock("small", out var smallEntry));
            Assert.Equal(oldFsmOffset, smallEntry.Offset);
            Assert.True(smallEntry.Offset < relocatedFsm.Offset);

            freePagesAfterSmallWrite = provider.GetStatistics().FreePages;
            Assert.Equal(freePagesBeforeSmallWrite - 1, freePagesAfterSmallWrite);

            await provider.ForceFlushAsync();
        }

        using (var reopened = SingleFileStorageProvider.Open(_testDbPath, options))
        {
            Assert.True(reopened.BlockRegistry.TryGetBlock("small", out var reopenedEntry));
            Assert.Equal(oldFsmOffset, reopenedEntry.Offset);
            Assert.Equal(smallPayload, await reopened.ReadBlockAsync("small"));
            Assert.Equal(largePayload, await reopened.ReadBlockAsync("large"));
            Assert.Equal(freePagesAfterSmallWrite, reopened.GetStatistics().FreePages);
        }
    }

    /// <summary>
    /// Row 2 / I2: a second allocation after a small new block reused the old-FSM extent must not alias
    /// it; both blocks keep their distinct bytes after reopen.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FsmRelocation_AllocationBelowFsmBlockEnd_DoesNotAliasWithFollowingBlock(bool encrypted)
    {
        var options = FsmRelocationOptions(encrypted);
        var firstPayload = new byte[] { 0x10, 0x20, 0x30, 0x40 };
        var secondPayload = new byte[] { 0xA0, 0xB0, 0xC0, 0xD0 };
        var largePayload = CreatePayload(2 * 1024 * 1024, seed: 9);
        ulong oldFsmOffset;

        using (var provider = SingleFileStorageProvider.Open(_testDbPath, options))
        {
            Assert.True(provider.BlockRegistry.TryGetBlock(ScdbFileHeader.FSM_BLOCK_NAME, out var initialFsm));
            oldFsmOffset = initialFsm.Offset;

            await provider.WriteBlockAsync("large", largePayload);
            await provider.ForceFlushAsync();

            Assert.True(provider.BlockRegistry.TryGetBlock(ScdbFileHeader.FSM_BLOCK_NAME, out var relocatedFsm));
            Assert.True(relocatedFsm.Offset > oldFsmOffset);

            var freePagesBefore = provider.GetStatistics().FreePages;
            await provider.WriteBlockAsync("first", firstPayload);
            await provider.WriteBlockAsync("second", secondPayload);

            Assert.True(provider.BlockRegistry.TryGetBlock("first", out var firstEntry));
            Assert.True(provider.BlockRegistry.TryGetBlock("second", out var secondEntry));
            Assert.Equal(oldFsmOffset, firstEntry.Offset);
            Assert.NotEqual(firstEntry.Offset, secondEntry.Offset);
            Assert.NotEqual(
                firstEntry.Offset / (ulong)provider.PageSize,
                secondEntry.Offset / (ulong)provider.PageSize);
            Assert.Equal(freePagesBefore - 2, provider.GetStatistics().FreePages);

            await provider.ForceFlushAsync();
        }

        using (var reopened = SingleFileStorageProvider.Open(_testDbPath, options))
        {
            Assert.Equal(firstPayload, await reopened.ReadBlockAsync("first"));
            Assert.Equal(secondPayload, await reopened.ReadBlockAsync("second"));
            Assert.Equal(largePayload, await reopened.ReadBlockAsync("large"));
        }
    }

    /// <summary>
    /// Row 3 / I3: a new-block allocation extent that overlaps the current FSM block is rejected with
    /// InvalidDataException; no block entry is persisted and no pages leak.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteNewBlock_ExtentOverlappingFsmBlock_ThrowsInvalidDataException(bool encrypted)
    {
        var options = SmallFileOptions(encrypted);
        using (var provider = SingleFileStorageProvider.Open(_testDbPath, options))
        {
            var pageSize = provider.PageSize;
            Assert.True(provider.BlockRegistry.TryGetBlock(ScdbFileHeader.FSM_BLOCK_NAME, out var fsmEntry));

            var freePagesBeforeTamper = provider.GetStatistics().FreePages;
            var fsmPages = (int)(fsmEntry.Length / (ulong)pageSize);

            // Simulate an allocator that mismarks the current FSM pages as free: the next allocation
            // lands inside the FSM block and the write guard must reject it.
            provider.FsmManager.FreePages(fsmEntry.Offset, fsmPages);
            var freePagesAfterTamper = provider.GetStatistics().FreePages;
            Assert.Equal(freePagesBeforeTamper + fsmPages, freePagesAfterTamper);

            await Assert.ThrowsAsync<InvalidDataException>(
                () => provider.WriteBlockAsync("overlap", new byte[] { 1, 2, 3, 4 }));

            Assert.False(provider.BlockExists("overlap"));
            Assert.False(provider.BlockRegistry.TryGetBlock("overlap", out _));
            Assert.Equal(freePagesAfterTamper, provider.GetStatistics().FreePages);

            provider.FsmManager.ReserveRange(fsmEntry.Offset, fsmEntry.Length);
            Assert.Equal(freePagesBeforeTamper, provider.GetStatistics().FreePages);
            await provider.ForceFlushAsync();
        }

        using var reopened = SingleFileStorageProvider.Open(_testDbPath, options);
        Assert.False(reopened.BlockExists("overlap"));
    }

    /// <summary>
    /// Row 4 / I3: a new block whose extent ends exactly at the FSM block start is accepted and
    /// round-trips; the boundary is exclusive on the FSM side.
    /// </summary>
    [Fact]
    public async Task WriteNewBlock_ExtentAdjacentToFsmBlock_IsAccepted()
    {
        var options = SmallFileOptions(encrypted: false);
        options.BlockRegistrySizePages = 1; // tiny root registry → grows after ~42 entries

        var payload = CreatePayload(4096, seed: 3);
        var firstBlockPayload = CreatePayload(64, seed: 1);
        ulong oldRegistryOffset;
        ulong oldRegistryLength;
        ulong fsmOffset;

        using (var provider = SingleFileStorageProvider.Open(_testDbPath, options))
        {
            oldRegistryOffset = provider.RootRegistryOffset;
            oldRegistryLength = provider.RootRegistryLength;
            Assert.True(provider.BlockRegistry.TryGetBlock(ScdbFileHeader.FSM_BLOCK_NAME, out var fsmEntry));
            fsmOffset = fsmEntry.Offset;
            Assert.Equal(oldRegistryOffset + oldRegistryLength, fsmOffset);

            await provider.WriteBlockAsync("blk_0", firstBlockPayload);
            for (var i = 1; i < 50; i++)
            {
                await provider.WriteBlockAsync($"blk_{i}", CreatePayload(64, seed: 100 + i));
            }

            await provider.ForceFlushAsync();

            Assert.NotEqual(oldRegistryOffset, provider.RootRegistryOffset);
            Assert.True(provider.BlockRegistry.TryGetBlock(ScdbFileHeader.FSM_BLOCK_NAME, out var fsmAfterRegistryGrowth));
            Assert.Equal(fsmOffset, fsmAfterRegistryGrowth.Offset);
            Assert.Equal(oldRegistryOffset + oldRegistryLength, fsmAfterRegistryGrowth.Offset);

            var freePagesBefore = provider.GetStatistics().FreePages;
            await provider.WriteBlockAsync("adjacent", payload);

            Assert.True(provider.BlockRegistry.TryGetBlock("adjacent", out var adjacentEntry));
            Assert.Equal(oldRegistryOffset, adjacentEntry.Offset);
            Assert.Equal(fsmOffset, adjacentEntry.Offset + oldRegistryLength);
            Assert.Equal(freePagesBefore - 1, provider.GetStatistics().FreePages);

            await provider.ForceFlushAsync();
        }

        using var reopened = SingleFileStorageProvider.Open(_testDbPath, options);
        Assert.Equal(payload, await reopened.ReadBlockAsync("adjacent"));
        Assert.Equal(firstBlockPayload, await reopened.ReadBlockAsync("blk_0"));
    }

    /// <summary>
    /// Row 5 / I4: a zero-length new block allocates/frees zero pages, keeps offset 0, and reads back
    /// as zero bytes after reopen.
    /// </summary>
    [Fact]
    public async Task WriteNewBlock_ZeroLength_KeepsOffsetZero()
    {
        var options = SmallFileOptions(encrypted: false);
        var seedPayload = CreatePayload(64, seed: 11);
        long freePagesAfterSeed;

        using (var provider = SingleFileStorageProvider.Open(_testDbPath, options))
        {
            await provider.WriteBlockAsync("seed", seedPayload);
            freePagesAfterSeed = provider.GetStatistics().FreePages;

            await provider.WriteBlockAsync("empty", ReadOnlyMemory<byte>.Empty);

            Assert.True(provider.BlockRegistry.TryGetBlock("empty", out var emptyEntry));
            Assert.Equal(0UL, emptyEntry.Offset);
            Assert.Equal(0UL, emptyEntry.Length);
            Assert.Equal(freePagesAfterSeed, provider.GetStatistics().FreePages);

            await provider.ForceFlushAsync();
        }

        using var reopened = SingleFileStorageProvider.Open(_testDbPath, options);
        Assert.True(reopened.BlockRegistry.TryGetBlock("empty", out var reopenedEntry));
        Assert.Equal(0UL, reopenedEntry.Offset);
        Assert.Equal(0UL, reopenedEntry.Length);
        Assert.Equal(freePagesAfterSeed, reopened.GetStatistics().FreePages);

        var read = await reopened.ReadBlockAsync("empty");
        Assert.NotNull(read);
        Assert.Empty(read);
        Assert.Equal(seedPayload, await reopened.ReadBlockAsync("seed"));
    }

    private DatabaseOptions FsmRelocationOptions(bool encrypted) => new()
    {
        StorageMode = StorageMode.SingleFile,
        PageSize = 512,
        FsmSizePages = 1,
        WalBufferSizePages = 64,
        EnableMemoryMapping = false,
        EnableEncryption = encrypted,
        EncryptionKey = encrypted ? CreateEncryptionKey() : null,
        CreateImmediately = true,
    };

    private DatabaseOptions SmallFileOptions(bool encrypted)
    {
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            PageSize = 4096,
            WalBufferSizePages = 64,
            EnableMemoryMapping = false,
            EnableEncryption = encrypted,
            EncryptionKey = encrypted ? CreateEncryptionKey() : null,
            CreateImmediately = true,
        };
        return options;
    }

    private static byte[] CreateEncryptionKey()
    {
        var key = new byte[32];
        for (var i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(i + 1);
        }

        return key;
    }

    private static byte[] CreatePayload(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
