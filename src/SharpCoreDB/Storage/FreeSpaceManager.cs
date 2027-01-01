// <copyright file="FreeSpaceManager.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage;

using SharpCoreDB.Services;
using SharpCoreDB.Storage.Scdb;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

// ✅ SCDB Phase 2: Public type alias for user-facing API
using Extent = SharpCoreDB.Storage.Scdb.FreeExtent;

/// <summary>
/// Free Space Map (FSM) for O(1) page allocation.
/// Uses two-level bitmap inspired by PostgreSQL.
/// L1: 1 bit per page (allocated/free)
/// L2: Extent map for large contiguous allocations.
/// Format: [FsmHeader(64B)] [L1 Bitmap(variable)] [L2 Extents(variable)]
/// </summary>
internal sealed class FreeSpaceManager : IDisposable
{
    private readonly SingleFileStorageProvider _provider;
    private ulong _fsmOffset;
    private ulong _fsmLength;

    /// <summary>Byte offset just past the FSM block = start of the data region (issue #345).</summary>
    internal ulong FsmBlockEnd => _fsmOffset + _fsmLength;

    /// <summary>Current length of the FSM block in bytes (issue #345).</summary>
    internal ulong FsmBlockLength => _fsmLength;

    /// <summary>Current offset of the FSM block in bytes (issue #345).</summary>
    internal ulong FsmBlockOffset => _fsmOffset;

    /// <summary>
    /// Updates the in-memory on-disk location of the FSM block after a grow/relocate.
    /// </summary>
    internal void UpdateLocation(ulong offset, ulong length)
    {
        lock (_allocationLock)
        {
            _fsmOffset = offset;
            _fsmLength = length;
        }
    }
    private readonly int _pageSize;
    private readonly BitArray _l1Bitmap; // 1 bit per page
    private readonly List<FreeExtent> _l2Extents; // Large free extents
    private readonly Lock _allocationLock = new();
    
    // ✅ SCDB Phase 2: ExtentAllocator for optimized extent allocation
    private ExtentAllocator _extentAllocator;
    
    private bool _isDirty;
    private bool _disposed;
    private ulong _totalPages;
    private ulong _freePages;

    // ✅ C# 15: Pre-allocation settings for optimal file growth - Phase 3 optimized.
    // The minimum file extension is defined in bytes and stays around 10 MB regardless of page size;
    // a fixed page count would grow linearly with page size (see issue #345).
    /// <summary>
    /// The default minimum file extension: <b>1 MiB</b>. It was <b>10 MiB</b> until the owner decision of 2026-09-24.
    /// <para>
    /// The 10 MiB value is why a small <c>.scdb</c> database used to be <b>14,7 MB whatever it held</b>: a fresh file is
    /// 1.037 pages and <see cref="AllocatePages"/> extends by
    /// <c>max(requiredPages, currentSize / 2, minExtensionPages)</c>, where 10 MiB is 2.560 pages at a 4 KiB page size —
    /// so the first extension that did not fit landed on 1.037 + 2.560 = 3.597 pages = <b>14.733.312 B</b>. At 1 MiB the
    /// minimum no longer binds on a fresh file (256 pages against the halving term's 518), so the halving term decides
    /// and the file lands on 1.555 pages = <b>6.369.280 B</b>.
    /// </para>
    /// <para>
    /// Any value at or below ~2 MiB produces that same small-file floor, because the halving term decides it; and a
    /// database larger than 20 MB was already governed by the halving term (it exceeds 10 MiB there), so this change
    /// trades <em>file size</em> for <em>more, smaller extension steps</em> below that size only. The historical value is
    /// one configuration line away (<c>DatabaseConfig.SingleFileMinExtensionBytes = 10 * 1024 * 1024</c>) and both ends
    /// are pinned by <c>SingleFileFileGrowthTests</c>. Exposed as a constant so the config documents one number, not
    /// two, and it is <b>not</b> part of the on-disk format: it is read per open and never changes how a file is read.
    /// </para>
    /// </summary>
    internal const long MinExtensionBytesDefault = 1L * 1024 * 1024;
    private const int EXTENSION_GROWTH_FACTOR = 2;     // Double size each time (exponential growth)
    private readonly long _minExtensionBytes;
    private ulong _preallocatedPages = 0;

    /// <param name="minExtensionBytes">
    /// Minimum bytes added when the file has to grow; <c>0</c> (or negative) means
    /// <see cref="MinExtensionBytesDefault"/>. Read once per open, so a config change takes effect on the next open
    /// and never affects a file that is already open.
    /// </param>
    public FreeSpaceManager(SingleFileStorageProvider provider, ulong fsmOffset, ulong fsmLength, int pageSize,
        long minExtensionBytes = 0)
    {
        _provider = provider;
        _fsmOffset = fsmOffset;
        _fsmLength = fsmLength;
        _pageSize = pageSize;
        _minExtensionBytes = minExtensionBytes > 0 ? minExtensionBytes : MinExtensionBytesDefault;
        _l1Bitmap = new BitArray(1024 * 1024); // 1M pages = 4GB @ 4KB pages
        _l2Extents = new List<FreeExtent>();
        _totalPages = 0;
        _freePages = 0;

        // ✅ SCDB Phase 2: Initialize ExtentAllocator
        _extentAllocator = new ExtentAllocator
        {
            Strategy = AllocationStrategy.BestFit  // Default: minimize fragmentation
        };

        // Load existing FSM from disk
        LoadFsm();
    }

    // ========================================
    // ✅ SCDB Phase 2: Public API for page/extent allocation
    // ========================================

    /// <summary>
    /// Allocates a single page.
    /// </summary>
    /// <returns>Page ID of allocated page.</returns>
    public ulong AllocatePage()
    {
        var offset = AllocatePages(1);
        return offset / (ulong)_pageSize; // Convert byte offset to page ID
    }

    /// <summary>
    /// Allocates a contiguous extent of pages.
    /// ✅ SCDB Phase 2: Uses ExtentAllocator for optimized allocation.
    /// </summary>
    /// <param name="pageCount">Number of pages to allocate.</param>
    /// <returns>Extent representing the allocated pages.</returns>
    public Extent AllocateExtent(int pageCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageCount);

        lock (_allocationLock)
        {
            // ✅ Try to allocate from existing free extents first (O(log n))
            var existingExtent = _extentAllocator.Allocate(pageCount);
            
            if (existingExtent.HasValue)
            {
                // Found suitable extent, mark pages as allocated
                for (var i = 0UL; i < (ulong)pageCount; i++)
                {
                    _l1Bitmap.Set((int)(existingExtent.Value.StartPage + i), true);
                }
                
                _freePages -= (ulong)pageCount;
                _isDirty = true;
                
                return new Extent(existingExtent.Value.StartPage, (ulong)pageCount);
            }

            // No suitable extent found, allocate new pages
            var offset = AllocatePages(pageCount);
            var startPage = offset / (ulong)_pageSize;

            return new Extent(startPage, (ulong)pageCount);
        }
    }

    /// <summary>
    /// Frees a single page.
    /// </summary>
    /// <param name="pageId">Page ID to free.</param>
    public void FreePage(ulong pageId)
    {
        var offset = pageId * (ulong)_pageSize;
        FreePages(offset, 1);
    }

    /// <summary>
    /// Frees an extent of pages.
    /// ✅ SCDB Phase 2: Uses ExtentAllocator for coalescing.
    /// </summary>
    /// <param name="extent">Extent to free.</param>
    public void FreeExtent(Extent extent)
    {
        var offset = extent.StartPage * (ulong)_pageSize;
        FreePages(offset, (int)extent.Length);
        
        // ✅ Add to ExtentAllocator for future reuse
        lock (_allocationLock)
        {
            _extentAllocator.Free(extent);
            _isDirty = true;
        }
    }

    /// <summary>
    /// Gets comprehensive FSM statistics.
    /// ✅ SCDB Phase 2: Includes ExtentAllocator metrics.
    /// </summary>
    /// <returns>Statistics including fragmentation and extent information.</returns>
    public FsmStatistics GetDetailedStatistics()
    {
        lock (_allocationLock)
        {
            var usedPages = _totalPages - _freePages;
            // The persisted free extents (L2) are the authoritative free runs: _extentAllocator only sees
            // FreeExtent calls, while ordinary FreePages leaves free runs that are persisted in _l2Extents.
            var largestExtent = _l2Extents.Count > 0 ? _l2Extents.Max(e => e.Length) : 0Ul;
            var extentCount = _l2Extents.Count;

            // Calculate fragmentation percentage
            // Fragmentation = (1 - (largest_extent / free_pages)) * 100
            var fragmentation = 0.0;
            if (_freePages > 0)
            {
                fragmentation = (1.0 - ((double)largestExtent / (double)_freePages)) * 100.0;
                fragmentation = Math.Max(0, Math.Min(100, fragmentation)); // Clamp 0-100
            }

            return new FsmStatistics
            {
                TotalPages = (long)_totalPages,
                FreePages = (long)_freePages,
                UsedPages = (long)usedPages,
                FreeSpace = (long)_freePages * _pageSize,
                LargestExtent = (long)largestExtent,
                ExtentCount = extentCount,
                FragmentationPercent = fragmentation
            };
        }
    }

    public ulong AllocatePages(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);

        lock (_allocationLock)
        {
            // Try to find contiguous free pages
            var startPage = FindContiguousFreePages(count);
            
            if (startPage == ulong.MaxValue)
            {
                // No space found, extend file
                startPage = _totalPages;
                
                // ✅ Calculate extension size (grow exponentially)
                var requiredPages = (ulong)count;
                var currentSize = _totalPages;
                // Minimum extension is byte-based (issue #345): ~10 MB regardless of PageSize, overridable
                // through DatabaseConfig.SingleFileMinExtensionBytes (0 keeps this default).
                var minExtensionPages = (ulong)Math.Max(1, (int)(_minExtensionBytes / _pageSize));
                var extensionSize = Math.Max(
                    minExtensionPages,
                    Math.Max(requiredPages, currentSize / EXTENSION_GROWTH_FACTOR)
                );
                
                ExtendFile((int)extensionSize);
                _preallocatedPages = extensionSize - requiredPages;

#if DEBUG
                System.Diagnostics.Debug.WriteLine(
                    $"[FSM] Extended file by {extensionSize} pages " +
                    $"(requested: {count}, preallocated: {_preallocatedPages})");
#endif
            }

            // Mark pages as allocated
            for (var i = 0; i < count; i++)
            {
                _l1Bitmap.Set((int)(startPage + (ulong)i), true);
            }

            _freePages -= (ulong)count;
            _isDirty = true;

            return startPage * (ulong)_pageSize; // Return byte offset
        }
    }

    public void FreePages(ulong offset, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        if (count == 0)
        {
            // A zero-page free is the correct no-op for an EMPTY block, and empty blocks are legitimate now: the
            // single-file overflow block of a table whose values all fit inline has a zero-byte payload (plan §8c /
            // decision 8). Every caller derives `count` from a block length, so throwing here failed the free half of
            // rewriting such a block — after the allocate half had already been taught to skip zero pages.
            return;
        }

        var startPage = offset / (ulong)_pageSize;

        lock (_allocationLock)
        {
            // Mark pages as free
            for (var i = 0; i < count; i++)
            {
                _l1Bitmap.Set((int)(startPage + (ulong)i), false);
            }

            _freePages += (ulong)count;
            _isDirty = true;

            // Coalesce into extent if large
            if (count >= 16)
            {
                _l2Extents.Add(new FreeExtent(startPage, (ulong)count));
            }
        }
    }

    /// <summary>
    /// Marks the pages under a byte range as allocated when the map says they are free, and returns how many it had to
    /// mark. Used on open to reconcile the map with the block registry: the registry is persisted on its own schedule,
    /// so after an unclean exit it can reference pages that the map on disk still lists as free. Pages past the tracked
    /// end are brought into the map (unreferenced ones stay free). A map that tracks no pages is left alone.
    /// </summary>
    /// <param name="offset">Byte offset of the range.</param>
    /// <param name="length">Length of the range in bytes; zero does nothing.</param>
    /// <returns>The number of pages that were free and are now allocated.</returns>
    internal int ReserveRange(ulong offset, ulong length)
    {
        var pageSize = (ulong)_pageSize;
        var startPage = offset / pageSize;
        var endPage = (offset + length + pageSize - 1) / pageSize;

        lock (_allocationLock)
        {
            if (length == 0 || _totalPages == 0)
            {
                return 0;
            }

            if (endPage > _totalPages)
            {
                TrackPagesUpTo(endPage);
            }

            var reserved = 0;
            for (var page = startPage; page < endPage; page++)
            {
                if (_l1Bitmap.Get((int)page))
                {
                    continue;
                }

                _l1Bitmap.Set((int)page, true);
                _freePages = _freePages > 0 ? _freePages - 1 : 0;
                reserved++;
            }

            if (reserved > 0)
            {
                _l2Extents.RemoveAll(e => e.StartPage < endPage && startPage < e.StartPage + e.Length);
                _isDirty = true;
            }

            return reserved;
        }
    }

    /// <summary>Extends the tracked page count to <paramref name="endPage"/>; the new pages start free.</summary>
    private void TrackPagesUpTo(ulong endPage)
    {
        EnsureBitmapCapacity(endPage);

        for (var page = _totalPages; page < endPage; page++)
        {
            _l1Bitmap.Set((int)page, false);
        }

        _freePages += endPage - _totalPages;
        _totalPages = endPage;
        _isDirty = true;
    }

    public (long FreeSpace, long FreePages) GetStatistics()
    {
        lock (_allocationLock)
        {
            return ((long)_freePages * _pageSize, (long)_freePages);
        }
    }

    /// <summary>
    /// Flushes the FSM to disk.
    /// Format: [FreeSpaceMapHeader(64B)] [L1 Bitmap(bytes)] [L2 Extent Count(4B)] [FreeExtent1(16B)] ...
    /// </summary>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        if (!_isDirty) return;

        // Retry loop: if the FSM outgrows its current block we grow (relocate) and retry.
        for (var attempt = 0; attempt < 16; attempt++)
        {
            if (!TrySerializeFsmSnapshot(out var buffer, out var writeSize, out var totalSize))
            {
                return; // Not dirty anymore
            }

            if (buffer is null)
            {
                // Grow the FSM block first, then retry the flush on the next iteration.
                await _provider.GrowFsmBlockAsync(
                    totalSize + (_provider.IsMetadataEncrypted ? AesGcmEncryption.OverheadSize : 0),
                    cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                if (_provider.IsMetadataEncrypted)
                {
                    _provider.EncryptRegion(buffer.AsSpan(0, writeSize));
                }

                _provider.WriteAt((long)_fsmOffset, buffer.AsSpan(0, writeSize));

                var fileStream = GetFileStream();
                await fileStream.FlushAsync(cancellationToken);
                return;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: _provider.IsMetadataEncrypted);
            }
        }

        throw new InvalidOperationException("FSM could not be flushed after multiple growth attempts.");
    }

    private bool TrySerializeFsmSnapshot(out byte[]? buffer, out int writeSize, out int totalSize)
    {
        var metadataEncrypted = _provider.IsMetadataEncrypted;

        lock (_allocationLock)
        {
            if (!_isDirty)
            {
                buffer = null;
                writeSize = 0;
                totalSize = 0;
                return false;
            }

            // Calculate L1 bitmap size (1 bit per page, packed into bytes)
            var bitmapSizeBytes = (int)((_totalPages + 7) / 8);

            // Calculate L2 extent size
            var extentCount = _l2Extents.Count;
            var extentSizeBytes = extentCount * Scdb.FreeExtent.SIZE;

            // Total size
            totalSize = FreeSpaceMapHeader.SIZE + bitmapSizeBytes + sizeof(int) + extentSizeBytes;

            // Encrypted regions reserve the last OverheadSize bytes for the GCM nonce + tag.
            var usableSize = metadataEncrypted
                ? (int)_fsmLength - AesGcmEncryption.OverheadSize
                : (int)_fsmLength;

            if (totalSize > usableSize)
            {
                // FSM outgrew its block — grow (relocate) and retry (stays dirty).
                buffer = null;
                writeSize = 0;
                return true;
            }

            // Encrypted regions are written as a full fixed-size ciphertext blob so the
            // reader knows the exact cipher length; plaintext regions write used bytes.
            writeSize = metadataEncrypted ? (int)_fsmLength : totalSize;

            buffer = ArrayPool<byte>.Shared.Rent(writeSize);
            var span = buffer.AsSpan(0, writeSize);
            span.Clear();

            var header = new FreeSpaceMapHeader
            {
                Magic = FreeSpaceMapHeader.MAGIC,
                Version = FreeSpaceMapHeader.CURRENT_VERSION,
                TotalPages = _totalPages,
                FreePages = _freePages,
                LargestExtent = extentCount > 0 ? _l2Extents.Max(e => e.Length) : 0,
                BitmapOffset = FreeSpaceMapHeader.SIZE,
                ExtentMapOffset = (uint)(FreeSpaceMapHeader.SIZE + bitmapSizeBytes + sizeof(int))
            };

            MemoryMarshal.Write(span[..FreeSpaceMapHeader.SIZE], in header);

            // Write L1 bitmap
            var bitmapSpan = span.Slice(FreeSpaceMapHeader.SIZE, bitmapSizeBytes);
            SerializeBitmap(bitmapSpan);

            // Write L2 extent count
            var countOffset = FreeSpaceMapHeader.SIZE + bitmapSizeBytes;
            MemoryMarshal.Write(span[countOffset..], extentCount);

            // Write L2 extents
            var extentOffset = countOffset + sizeof(int);
            for (var i = 0; i < extentCount; i++)
            {
                var extent = _l2Extents[i];
                var extentSpan = span.Slice(extentOffset + (i * Scdb.FreeExtent.SIZE), Scdb.FreeExtent.SIZE);
                MemoryMarshal.Write(extentSpan, in extent);
            }

            _isDirty = false;
            return true;
        }
    }
    public void Dispose()
    {
        if (_disposed) return;

        try
        {
            if (_isDirty)
            {
                FlushAsync().GetAwaiter().GetResult();
            }
        }
        finally
        {
            _extentAllocator?.Dispose();  // ✅ SCDB Phase 2: Dispose ExtentAllocator
            _disposed = true;
        }
    }

    private ulong FindContiguousFreePages(int count)
    {
        // Scan L1 bitmap for contiguous free pages
        var consecutive = 0;
        var startPage = 0UL;

        for (var i = 0UL; i < _totalPages; i++)
        {
            if (!_l1Bitmap.Get((int)i))
            {
                if (consecutive == 0)
                {
                    startPage = i;
                }
                consecutive++;

                if (consecutive >= count)
                {
                    return startPage;
                }
            }
            else
            {
                consecutive = 0;
            }
        }

        return ulong.MaxValue; // Not found
    }

    private void ExtendFile(int pages)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pages);

        var newTotalPages = _totalPages + (ulong)pages;
        var newFileSize = (long)(newTotalPages * (ulong)_pageSize);
        EnsureBitmapCapacity(newTotalPages);
        
        // ✅ OPTIMIZED: Set file length explicitly (pre-allocates space on disk)
        // NOTE: SetLength may fail if MemoryMappedFile is active (Windows limitation)
        // In that case, file will grow on-demand when written to
        var fileStream = GetFileStream();
        try
        {
            fileStream.SetLength(newFileSize);
        }
        catch (IOException ex) when (ex.Message.Contains("user-mapped section"))
        {
            // Windows limitation: Cannot resize file with active memory mapping
            // File will grow on-demand when written to - this is acceptable
            // Log for debugging but don't fail the operation
            Debug.WriteLine($"[FSM] Could not pre-allocate file (MMF active): {ex.Message}");
        }
        
        // ✅ Update free space tracking
        for (ulong i = _totalPages; i < newTotalPages; i++)
        {
            _l1Bitmap.Set((int)i, false); // Mark as free
        }
        
        _freePages += (ulong)pages;
        _totalPages = newTotalPages;
        
#if DEBUG
        Debug.WriteLine(
            $"[FSM] Extended file to {newFileSize} bytes " +
            $"({newTotalPages} pages, {_freePages} free)");
#endif
    }

    /// <summary>
    /// Loads FSM from disk.
    /// For full-at-rest encrypted files the whole region is read and decrypted in place;
    /// a decryption failure (wrong key / tampered region) is rethrown.
    /// </summary>
    private void LoadFsm()
    {
        try
        {
            var fileStream = GetFileStream();

            // Encrypted region: read the full region, decrypt in place, then parse.
            if (_provider.IsMetadataEncrypted)
            {
                LoadFsmFromEncryptedRegion(fileStream);
                return;
            }
            
            if (fileStream.Length < (long)(_fsmOffset + FreeSpaceMapHeader.SIZE))
            {
                RecoverFromUnreadableFsm(fileStream);
                return;
            }

            // Read header
            fileStream.Position = (long)_fsmOffset;
            Span<byte> headerBuffer = stackalloc byte[FreeSpaceMapHeader.SIZE];
            fileStream.ReadExactly(headerBuffer);
            
            var header = MemoryMarshal.Read<FreeSpaceMapHeader>(headerBuffer);
            
            if (!header.IsValid)
            {
                RecoverFromUnreadableFsm(fileStream);
                return;
            }

            _totalPages = header.TotalPages;
            _freePages = header.FreePages;
            EnsureBitmapCapacity(Math.Max(_totalPages, GetFilePageCount(fileStream)));

            // Extra defensive: re-mark all declared allocated pages in the in-memory bitmap.
            // This guarantees the metadata reservation (including BlockRegistry area) is respected
            // even if deserialize/trailing-bits logic or file visibility under Release+coverage+Linux
            // did not fully apply the initial bitmap written in InitializeNewFile.
            // Directly prevents the first AllocatePages from returning a registry page (the root of the BREG bytes read-back).
            if (_freePages == 0 && _totalPages > 0)
            {
                for (int i = 0; i < (int)_totalPages; i++)
                {
                    _l1Bitmap.Set(i, true);
                }
            }

            // Read L1 bitmap
            var bitmapSizeBytes = (int)((_totalPages + 7) / 8);
            var bitmapBuffer = ArrayPool<byte>.Shared.Rent(bitmapSizeBytes);
            try
            {
                var bitmapSpan = bitmapBuffer.AsSpan(0, bitmapSizeBytes);
                fileStream.ReadExactly(bitmapSpan);
                DeserializeBitmap(bitmapSpan);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bitmapBuffer);
            }

            // Read L2 extent count
            Span<byte> countBuffer = stackalloc byte[sizeof(int)];
            fileStream.ReadExactly(countBuffer);
            var extentCount = MemoryMarshal.Read<int>(countBuffer);

            // Read L2 extents
            if (extentCount > 0)
            {
                var extentBufferSize = extentCount * Scdb.FreeExtent.SIZE;
                var extentBuffer = ArrayPool<byte>.Shared.Rent(extentBufferSize);
                try
                {
                    var extentSpan = extentBuffer.AsSpan(0, extentBufferSize);
                    fileStream.ReadExactly(extentSpan);

                    for (var i = 0; i < extentCount; i++)
                    {
                        var offset = i * Scdb.FreeExtent.SIZE;
                        var extent = MemoryMarshal.Read<Scdb.FreeExtent>(extentSpan[offset..]);
                        _l2Extents.Add(extent);
                    }
                }

                finally
                {
                    ArrayPool<byte>.Shared.Return(extentBuffer);
                }
            }

            ReserveUntrackedFilePages(fileStream);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Wrong key or tampered region — fail loudly rather than silently starting empty.
            _totalPages = 0;
            _freePages = 0;
            _l1Bitmap.Length = 1024 * 1024;
            _l2Extents.Clear();
            throw;
        }
        catch (Exception)
        {
            RecoverFromUnreadableFsm(GetFileStream());
        }
    }

    /// <summary>
    /// Reads and decrypts the whole FSM region, then parses the header, L1 bitmap and extents.
    /// GCM authentication failures (wrong key / tampered region) propagate to the caller.
    /// </summary>
    private void LoadFsmFromEncryptedRegion(System.IO.FileStream fileStream)
    {
        var regionSize = checked((int)_fsmLength);
        if (fileStream.Length < (long)(_fsmOffset + (ulong)regionSize))
        {
            RecoverFromUnreadableFsm(fileStream);
            return;
        }

        var regionBuffer = ArrayPool<byte>.Shared.Rent(regionSize);
        try
        {
            var regionSpan = regionBuffer.AsSpan(0, regionSize);
            fileStream.Position = (long)_fsmOffset;
            fileStream.ReadExactly(regionSpan);

            // An all-zero region means the FSM was never initialized.
            if (regionSpan.IndexOfAnyExcept((byte)0) < 0)
            {
                RecoverFromUnreadableFsm(fileStream);
                return;
            }

            // Decrypt in place. Throws AuthenticationTagMismatchException (a
            // CryptographicException) when the key is wrong or the region was tampered with.
            _provider.DecryptRegion(regionSpan);

            var header = MemoryMarshal.Read<FreeSpaceMapHeader>(regionSpan[..FreeSpaceMapHeader.SIZE]);
            if (!header.IsValid)
            {
                RecoverFromUnreadableFsm(fileStream);
                return;
            }

            _totalPages = header.TotalPages;
            _freePages = header.FreePages;
            EnsureBitmapCapacity(Math.Max(_totalPages, GetFilePageCount(fileStream)));

            // Defensive re-mark (mirrors the plaintext path): guarantee the metadata
            // reservation (including the registry area) is respected.
            if (_freePages == 0 && _totalPages > 0)
            {
                for (var i = 0; i < (int)_totalPages; i++)
                {
                    _l1Bitmap.Set(i, true);
                }
            }

            // Read L1 bitmap
            var bitmapSizeBytes = (int)((_totalPages + 7) / 8);
            if (FreeSpaceMapHeader.SIZE + bitmapSizeBytes + sizeof(int) <= regionSpan.Length)
            {
                DeserializeBitmap(regionSpan.Slice(FreeSpaceMapHeader.SIZE, bitmapSizeBytes));
            }

            // Read L2 extent count + extents
            var countOffset = FreeSpaceMapHeader.SIZE + bitmapSizeBytes;
            var extentCount = MemoryMarshal.Read<int>(regionSpan[countOffset..]);
            for (var i = 0; i < extentCount; i++)
            {
                var offset = countOffset + sizeof(int) + (i * Scdb.FreeExtent.SIZE);
                if (offset + Scdb.FreeExtent.SIZE > regionSpan.Length)
                {
                    break;
                }

                _l2Extents.Add(MemoryMarshal.Read<Scdb.FreeExtent>(regionSpan[offset..]));
            }

            ReserveUntrackedFilePages(fileStream);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(regionBuffer);
        }
    }

    /// <summary>
    /// Reloads the FSM from disk (used after a full VACUUM or key-rotation file swap).
    /// </summary>
    internal void Reload(ulong fsmOffset, ulong fsmLength)
    {
        lock (_allocationLock)
        {
            _totalPages = 0;
            _freePages = 0;
            _l1Bitmap.Length = 1024 * 1024;
            _l2Extents.Clear();
            _extentAllocator = new ExtentAllocator { Strategy = AllocationStrategy.BestFit };
            _isDirty = false;
            _fsmOffset = fsmOffset;
            _fsmLength = fsmLength > 0 ? fsmLength : _fsmLength;
        }

        LoadFsm();
    }

    private void SerializeBitmap(Span<byte> destination)
    {
        var limit = (int)Math.Min(Math.Min(_totalPages, (ulong)_l1Bitmap.Length), (ulong)destination.Length * 8);
        for (var i = 0; i < limit; i++)
        {
            var byteIndex = i / 8;
            var bitIndex = i % 8;
            
            if (_l1Bitmap.Get(i))
            {
                destination[byteIndex] |= (byte)(1 << bitIndex);
            }
        }
    }

    private void DeserializeBitmap(ReadOnlySpan<byte> source)
    {
        var limit = (int)Math.Min(Math.Min(_totalPages, (ulong)_l1Bitmap.Length), (ulong)source.Length * 8);
        for (var i = 0; i < limit; i++)
        {
            var byteIndex = i / 8;
            var bitIndex = i % 8;
            
            var isSet = (source[byteIndex] & (1 << bitIndex)) != 0;
            _l1Bitmap.Set(i, isSet);
        }
    }

    private ulong GetFilePageCount(System.IO.FileStream fileStream)
        => ((ulong)fileStream.Length + (ulong)_pageSize - 1) / (ulong)_pageSize;

    private void RecoverFromUnreadableFsm(System.IO.FileStream fileStream)
    {
        // Conservatively reserve the existing file when its free-space map cannot be read.
        _totalPages = GetFilePageCount(fileStream);
        _freePages = 0;
        EnsureBitmapCapacity(_totalPages);
        for (var i = 0; i < (int)_totalPages; i++)
        {
            _l1Bitmap.Set(i, true);
        }
        _l2Extents.Clear();
    }

    private void ReserveUntrackedFilePages(System.IO.FileStream fileStream)
    {
        var filePages = GetFilePageCount(fileStream);
        for (var page = _totalPages; page < filePages; page++)
        {
            _l1Bitmap.Set((int)page, true);
        }

        if (filePages > _totalPages)
        {
            _totalPages = filePages;
            _isDirty = true;
        }
    }

    private void EnsureBitmapCapacity(ulong pages)
    {
        var required = checked((int)pages);
        if (required > _l1Bitmap.Length)
        {
            _l1Bitmap.Length = (int)Math.Min(int.MaxValue, Math.Max((long)required, (long)_l1Bitmap.Length * 2));
        }
    }

    private System.IO.FileStream GetFileStream()
    {
        return _provider.GetInternalFileStream();
    }

    internal bool IsDirty => _isDirty;
}

/// <summary>
/// Simple BitArray implementation (substitute for System.Collections.BitArray).
/// </summary>
internal sealed class BitArray
{
    private int[] _array;
    private int _length;

    public BitArray(int length)
    {
        _length = length;
        _array = new int[(int)(((long)length + 31) / 32)];
    }

    public int Length
    {
        get => _length;
        set
        {
            if (value > _length)
            {
                Array.Resize(ref _array, (int)(((long)value + 31) / 32));
            }
            _length = value;
        }
    }

    public bool Get(int index)
    {
        if (index < 0 || index >= _length)
        {
            throw new ArgumentOutOfRangeException(nameof(index), $"Index {index} is out of range [0, {_length})");
        }

        var arrayIndex = index / 32;
        var bitIndex = index % 32;
        return (_array[arrayIndex] & (1 << bitIndex)) != 0;
    }

    public void Set(int index, bool value)
    {
        if (index < 0 || index >= _length)
        {
            throw new ArgumentOutOfRangeException(nameof(index), $"Index {index} is out of range [0, {_length})");
        }

        var arrayIndex = index / 32;
        var bitIndex = index % 32;

        if (value)
        {
            _array[arrayIndex] |= (1 << bitIndex);
        }
        else
        {
            _array[arrayIndex] &= ~(1 << bitIndex);
        }
    }
}
