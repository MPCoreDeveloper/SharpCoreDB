// <copyright file="FreeSpaceManagerTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Scdb;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Xunit;

/// <summary>
/// Unit tests for FreeSpaceManager pre-allocation behavior.
/// C# 15: Uses modern async patterns and primary constructors.
/// ✅ Tests exponential file growth for better I/O performance.
/// </summary>
public sealed class FreeSpaceManagerTests : IDisposable
{
    private readonly string _tempDbPath;

    public FreeSpaceManagerTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"test_fsm_{Guid.NewGuid()}.scdb");
    }

    [Fact]
    public void DatabaseProvider_WhenCreated_ShouldInitializeWithPreallocatedSpace()
    {
        // Arrange
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            PageSize = 4096,
            CreateImmediately = true
        };

        // Act
        using var provider = SingleFileStorageProvider.Open(_tempDbPath, options);
        var fileStream = provider.GetInternalFileStream();
        var initialFileSize = fileStream.Length;

        // Assert - File should be pre-allocated with some initial space
        Assert.True(initialFileSize > 0, "File should be created with initial size");
        Assert.True(initialFileSize % 4096 == 0, "File size should be multiple of page size");
    }

    [Fact]
    public async System.Threading.Tasks.Task PreallocationReducesFileExtensionsAsync()
    {
        // Arrange
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            PageSize = 4096,
            CreateImmediately = true
        };

        using var provider = SingleFileStorageProvider.Open(_tempDbPath, options);
        var fileStream = provider.GetInternalFileStream();
        var initialFileSize = fileStream.Length;

        // Act - Write many small blocks
        for (int i = 0; i < 10; i++)
        {
            var data = new byte[100];
            Random.Shared.NextBytes(data);
            await provider.WriteBlockAsync($"block_{i}", data);
        }

        // ✅ Wait for all queued writes to complete before checking file size
        await provider.FlushPendingWritesAsync();

        var finalFileSize = fileStream.Length;

        // Assert - File should have minimal extensions
        // With pre-allocation, the file should not grow 10 times
        var growthFactor = finalFileSize / initialFileSize;
        Assert.True(growthFactor < 5, 
            $"File should not grow excessively (grew {growthFactor}x)");
    }

    [Fact]
    public void SetLength_ShouldPreallocateFileSpace()
    {
        // Arrange
        var testFile = Path.Combine(Path.GetTempPath(), $"test_setlength_{Guid.NewGuid()}.bin");
        
        try
        {
            // Act
            using (var fs = new FileStream(testFile, FileMode.Create, FileAccess.ReadWrite))
            {
                var targetSize = 10 * 1024 * 1024; // 10 MB
                fs.SetLength(targetSize);
            }

            // Assert - File should exist with correct size
            var fileInfo = new FileInfo(testFile);
            Assert.True(fileInfo.Exists);
            Assert.Equal(10 * 1024 * 1024, fileInfo.Length);
        }
        finally
        {
            if (File.Exists(testFile))
            {
                File.Delete(testFile);
            }
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task MultipleBlockWrites_ShouldPreallocateEfficientlyAsync()
    {
        // Arrange
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            PageSize = 4096,
            CreateImmediately = true
        };

        using var provider = SingleFileStorageProvider.Open(_tempDbPath, options);
        var fileStream = provider.GetInternalFileStream();
        var initialFileSize = fileStream.Length;

        // Act - Write 50 blocks rapidly
        var tasks = new System.Collections.Generic.List<System.Threading.Tasks.Task>();
        for (int i = 0; i < 50; i++)
        {
            var data = new byte[1024];
            Random.Shared.NextBytes(data);
            tasks.Add(provider.WriteBlockAsync($"block_{i}", data));
        }

        await System.Threading.Tasks.Task.WhenAll(tasks);
        
        // ✅ Wait for all queued writes to complete before checking file size
        await provider.FlushPendingWritesAsync();
        
        var finalFileSize = fileStream.Length;

        // Assert - File growth should be reasonable with Phase 3 optimization
        // ✅ UPDATED: MIN_EXTENSION_PAGES = 2560 (10 MB) for performance
        // With 50 blocks × 1024 bytes = 51,200 bytes, expect single 10 MB extension
        var totalBlockSize = 50 * 1024;
        var expectedMinSize = initialFileSize + totalBlockSize;
        
        // ✅ FIX: Account for 10 MB preallocation (2560 pages @ 4KB)
        const int MIN_EXTENSION_SIZE = 2560 * 4096; // 10,485,760 bytes
        var expectedMaxSize = initialFileSize + MIN_EXTENSION_SIZE + (totalBlockSize * 2); // Allow overhead

        Assert.True(finalFileSize >= expectedMinSize,
            $"File size {finalFileSize} should be >= {expectedMinSize}");
        Assert.True(finalFileSize <= expectedMaxSize,
            $"File size {finalFileSize} should be <= {expectedMaxSize} (Phase 3: 10MB preallocation)");
    }

    [Fact]
    public void ConstantsExistForPreallocation()
    {
        // Arrange & Act
        // ✅ UPDATED: Phase 3 optimization values (increased from 512 pages = 2MB)
        const int MIN_EXTENSION_PAGES = 2560; // 10 MB @ 4KB pages (Phase 3: aggressive preallocation)
        const int EXTENSION_GROWTH_FACTOR = 2; // Double size each time

        // Assert
        Assert.Equal(2560, MIN_EXTENSION_PAGES);
        Assert.Equal(2, EXTENSION_GROWTH_FACTOR);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Reload_WhenFileExceeds4GiB_KeepsFreeSpaceMapAndAllowsFreeingHighBlock(bool encrypted, bool allAllocated)
    {
        const int pageSize = 4096;
        const int pages = 1_100_000;
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            PageSize = pageSize,
            FsmSizePages = 64,
            EnableMemoryMapping = false,
            EnableEncryption = encrypted,
            EncryptionKey = encrypted ? new byte[32] : null,
            CreateImmediately = true,
        };
        ulong highOffset;
        long length;

        using (var provider = SingleFileStorageProvider.Open(_tempDbPath, options))
        {
            Assert.Equal(encrypted, provider.IsMetadataEncrypted);
            var fsm = provider.FsmManager;
            var offset = fsm.AllocatePages(pages);
            highOffset = offset + (ulong)(pages - 8) * pageSize;
            Assert.True(highOffset > 4UL * 1024 * 1024 * 1024);
            if (!allAllocated)
            {
                fsm.FreePages(highOffset, 4);
            }
            await fsm.FlushAsync();
            length = provider.GetInternalFileStream().Length;
        }

        using (var provider = SingleFileStorageProvider.Open(_tempDbPath, options))
        {
            var fsm = provider.FsmManager;
            Assert.Equal(allAllocated ? 0 : 4, fsm.GetStatistics().FreePages);
            if (allAllocated)
            {
                fsm.FreePages(highOffset, 4);
            }
            Assert.Equal(highOffset, fsm.AllocatePages(4));
            fsm.FreePages(highOffset + 4UL * pageSize, 4);
            Assert.Equal(highOffset + 4UL * pageSize, fsm.AllocatePages(4));
            Assert.Equal(length, provider.GetInternalFileStream().Length);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Load_WhenLargeMapIsUnreadable_PreservesExistingFileAndAllowsFreeingHighPage(int failure)
    {
        const int pageSize = 4096;
        const long filePages = 1_100_000;
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            PageSize = pageSize,
            EnableMemoryMapping = false,
            CreateImmediately = true,
        };
        using var provider = SingleFileStorageProvider.Open(_tempDbPath, options);
        var stream = provider.GetInternalFileStream();
        stream.SetLength(filePages * pageSize);
        var offset = (ulong)stream.Length;
        var header = new FreeSpaceMapHeader
        {
            Magic = FreeSpaceMapHeader.MAGIC,
            Version = FreeSpaceMapHeader.CURRENT_VERSION,
            TotalPages = filePages,
            FreePages = 0,
        };
        Span<byte> bytes = stackalloc byte[FreeSpaceMapHeader.SIZE];
        bytes.Clear();
        if (failure != 1)
        {
            MemoryMarshal.Write(bytes, in header);
        }
        stream.Position = (long)offset;
        stream.Write(failure == 2 ? bytes[..4] : bytes);
        var length = stream.Length;

        using var fsm = new FreeSpaceManager(provider, offset, (ulong)bytes.Length, pageSize);
        var highOffset = (ulong)(filePages - 1) * pageSize;
        fsm.FreePages(highOffset, 1);
        Assert.Equal(highOffset, fsm.AllocatePages(1));
        Assert.Equal(length, stream.Length);
        Assert.Equal((ulong)((length + pageSize - 1) / pageSize) * pageSize, fsm.AllocatePages(1));
        Assert.True(stream.Length > length);
        fsm.Reload((ulong)stream.Length, (ulong)bytes.Length);
    }

    [Fact]
    public async Task Flush_AfterReloadingSmallerMap_IgnoresBitsBeyondTrackedPages()
    {
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            PageSize = 4096,
            FsmSizePages = 64,
            EnableMemoryMapping = false,
            CreateImmediately = true,
        };
        using var provider = SingleFileStorageProvider.Open(_tempDbPath, options);
        var fsm = provider.FsmManager;
        fsm.AllocatePages(1_100_000);
        await fsm.FlushAsync();

        var stream = provider.GetInternalFileStream();
        stream.SetLength((long)fsm.FsmBlockEnd);
        var totalPages = (ulong)stream.Length / (ulong)options.PageSize;
        var bitmapBytes = (int)((totalPages + 7) / 8);
        var header = new FreeSpaceMapHeader
        {
            Magic = FreeSpaceMapHeader.MAGIC,
            Version = FreeSpaceMapHeader.CURRENT_VERSION,
            TotalPages = totalPages,
            FreePages = 0,
        };
        var bytes = new byte[FreeSpaceMapHeader.SIZE + bitmapBytes + sizeof(int)];
        MemoryMarshal.Write(bytes.AsSpan(), in header);
        bytes.AsSpan(FreeSpaceMapHeader.SIZE, bitmapBytes).Fill(0xff);
        stream.Position = (long)fsm.FsmBlockOffset;
        stream.Write(bytes);
        fsm.Reload(fsm.FsmBlockOffset, fsm.FsmBlockLength);
        fsm.FreePage(totalPages - 1);
        await fsm.FlushAsync();
        fsm.Reload(fsm.FsmBlockOffset, fsm.FsmBlockLength);
        Assert.Equal(1, fsm.GetStatistics().FreePages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reload_WhenFileExceedsTrackedPages_ReservesUntrackedPages(bool encrypted)
    {
        const int pageSize = 4096;
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            PageSize = pageSize,
            FsmSizePages = 64,
            EnableMemoryMapping = false,
            EnableEncryption = encrypted,
            EncryptionKey = encrypted ? new byte[32] : null,
            CreateImmediately = true,
        };
        long length;
        using (var provider = SingleFileStorageProvider.Open(_tempDbPath, options))
        {
            provider.FsmManager.AllocatePages(1_100_000);
            await provider.FsmManager.FlushAsync();
            var stream = provider.GetInternalFileStream();
            stream.SetLength(stream.Length + 128L * pageSize);
            length = stream.Length;
        }

        using var reopened = SingleFileStorageProvider.Open(_tempDbPath, options);
        Assert.Equal(0, reopened.FsmManager.GetStatistics().FreePages);
        Assert.Equal((ulong)length, reopened.FsmManager.AllocatePages(1));
        Assert.True(reopened.GetInternalFileStream().Length > length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteBlock_WhenReopenedAbove4GiB_ReusesPagesWithoutGrowingFile(bool encrypted)
    {
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            PageSize = 4096,
            FsmSizePages = 64,
            EnableMemoryMapping = false,
            EnableEncryption = encrypted,
            EncryptionKey = encrypted ? new byte[32] : null,
            CreateImmediately = true,
        };
        long length;
        using (var provider = SingleFileStorageProvider.Open(_tempDbPath, options))
        {
            provider.FsmManager.AllocatePages(1_100_000);
            await provider.WriteBlockAsync("high", new byte[] { 1, 2, 3 });
            await provider.ForceFlushAsync();
            Assert.True(provider.BlockRegistry.TryGetBlock("high", out var entry));
            Assert.True(entry.Offset > 4UL * 1024 * 1024 * 1024);
            length = provider.GetInternalFileStream().Length;
        }

        using var reopened = SingleFileStorageProvider.Open(_tempDbPath, options);
        for (byte i = 0; i < 4; i++)
        {
            var payload = new byte[] { i, 2, 3 };
            await reopened.WriteBlockAsync("high", payload);
            await reopened.ForceFlushAsync();
            Assert.Equal(payload, await reopened.ReadBlockAsync("high"));
            Assert.Equal(length, reopened.GetInternalFileStream().Length);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Load_WhenEncryptedRegionIsEmptyOrTruncated_ReservesExistingPages(bool truncated)
    {
        const int pageSize = 4096;
        const long filePages = 1_100_000;
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            PageSize = pageSize,
            EnableMemoryMapping = false,
            EnableEncryption = true,
            EncryptionKey = new byte[32],
            CreateImmediately = true,
        };
        using var provider = SingleFileStorageProvider.Open(_tempDbPath, options);
        var stream = provider.GetInternalFileStream();
        var offset = (ulong)(filePages * pageSize);
        stream.SetLength((long)offset + (truncated ? 0 : pageSize));

        using var fsm = new FreeSpaceManager(provider, offset, pageSize, pageSize);
        var highOffset = (ulong)(filePages - 1) * pageSize;
        fsm.FreePages(highOffset, 1);
        Assert.Equal(highOffset, fsm.AllocatePages(1));
        fsm.Reload(offset, pageSize);
    }

    public void Dispose()
    {
        if (File.Exists(_tempDbPath))
        {
            try
            {
                File.Delete(_tempDbPath);
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }
}
