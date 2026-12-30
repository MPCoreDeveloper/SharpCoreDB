// <copyright file="Storage.RecordReadCache.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.Constants;
using SharpCoreDB.Diagnostics;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

/// <summary>
/// Storage implementation - record read cache partial class (session 134).
/// <para>
/// A bounded, per-Storage cache of raw table-file pages, consulted by <c>ReadBytesFrom</c> for small
/// point-read records (the fixed-width PK lookup). The engine's point read used to pay one
/// <see cref="RandomAccess.Read(Microsoft.Win32.SafeHandles.SafeFileHandle, Span{byte}, long)"/> syscall per
/// row (measured 3.0-3.1 µs for the whole <c>ReadBytesFrom</c> call on the 144-byte encrypted record, of
/// which the syscall is the bulk), because the append-only record path had no read cache while SQLite
/// answers from its page cache. The page cache this class adds stores the file bytes exactly as they are on
/// disk — ciphertext for an at-rest encrypted file, decrypted per read by the existing record path — so it
/// changes no encryption property and costs one 4 KiB pread per ~28-36 records instead of one pread per
/// record.
/// </para>
/// <para>
/// <b>Correctness contract.</b> Each cached page is stamped with the file's cache generation. Every
/// mutating entry point on this Storage (the append, overwrite and tombstone writers, the buffered
/// commit paths, whole-file writes and <c>InvalidateFileHandles</c>) bumps that generation, so a page
/// loaded before a write is never served after it; a page loaded during a racing write carries the older
/// generation and is likewise treated as a miss. The cache is enabled only for a writable
/// <see cref="Storage"/> (<c>EnablePageCache</c> on, writer handle), which keeps a read-only handle that
/// lives beside a writer in the same process on the direct pread path — it can never hold a stale page,
/// because it never holds a page. The cache is scoped to this Storage instance, so it dies with the
/// database handle.
/// </para>
/// </summary>
public partial class Storage
{
    /// <summary>Whether point reads consult the record page cache (writer handle + <c>EnablePageCache</c>).</summary>
    private readonly bool recordReadCacheEnabled;

    /// <summary>Upper bound on cached pages across all paths of this Storage (the page cache capacity).</summary>
    private readonly int maxRecordReadCachePages;

    /// <summary>
    /// The widest page range a range-invalidation will mark page-by-page before falling back to a whole-file
    /// invalidation. A single append/overwrite touches one or two pages; tombstone batches fall back here.
    /// </summary>
    private const int MaxRangeInvalidationPages = 64;

    /// <summary>
    /// The most per-page invalidation stamps one file keeps before a whole-file invalidation resets the map.
    /// Keeps the stamp map bounded regardless of how many distinct pages a long-running table writes.
    /// </summary>
    private const int MaxTrackedInvalidations = 1024;

    /// <summary>Per-file read caches, keyed by the table file path the append engine resolved.</summary>
    private readonly ConcurrentDictionary<string, ReadCacheForPath> recordReadCaches = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Approximate count of cached pages, for the capacity bound (races only over-clear).</summary>
    private int recordReadCachePageCount;

    /// <summary>
    /// True once any page has been stored (or was stored before a capacity clear). Guards the invalidation
    /// entry points: <see cref="System.Collections.Concurrent.ConcurrentDictionary{TKey, TValue}.IsEmpty"/>
    /// acquires every lock of the dictionary (like <c>Count</c>), and the invalidation hooks run once per
    /// record on the buffered INSERT/UPDATE write path — a plain volatile flag keeps a cache that has not
    /// been used yet off that path completely.
    /// </summary>
    private volatile bool recordReadCachePopulated;

    /// <summary>One table file's read cache: a generation counter and the cached pages.</summary>
    private sealed class ReadCacheForPath
    {
        private long generation;

        /// <summary>Approximate count of this file's cached pages (races only over-clear).</summary>
        private int pageCount;

        /// <summary>Generation of the last whole-file invalidation; 0 means none yet.</summary>
        private long wholeFileInvalidation;

        /// <summary>Per-page invalidation stamps: page index → the generation at which that page was last written.</summary>
        private readonly ConcurrentDictionary<long, long> pageInvalidations = new();

        /// <summary>Approximate number of tracked per-page invalidations (mutations are single-writer per file).</summary>
        private int invalidationCount;

        /// <summary>Gets the current generation; a cached page is valid only when its stamp equals this.</summary>
        public long Generation => Volatile.Read(ref this.generation);

        /// <summary>Invalidates every cached page of this file.</summary>
        public void Invalidate()
        {
            long stamp = Interlocked.Increment(ref this.generation);
            Volatile.Write(ref this.wholeFileInvalidation, stamp);
            this.pageInvalidations.Clear();
            this.invalidationCount = 0;
        }

        /// <summary>
        /// Invalidates only the pages in [<paramref name="startPage"/>, <paramref name="endPage"/>] (inclusive).
        /// A wide range, or a range tracked once too many pages are already marked, falls back to a whole-file
        /// invalidation so the per-page stamp map stays small and a storm of scattered writes never outgrows it.
        /// </summary>
        /// <param name="startPage">First page index to invalidate.</param>
        /// <param name="endPage">Last page index to invalidate (inclusive).</param>
        public void InvalidateRange(long startPage, long endPage)
        {
            if (endPage < startPage)
            {
                return;
            }

            long span = endPage - startPage + 1;
            if (span > MaxRangeInvalidationPages || this.invalidationCount > MaxTrackedInvalidations)
            {
                Invalidate();
                return;
            }

            long stamp = Interlocked.Increment(ref this.generation);
            for (long page = startPage; page <= endPage; page++)
            {
                if (this.pageInvalidations.TryAdd(page, stamp))
                {
                    this.invalidationCount++;
                }
                else
                {
                    this.pageInvalidations[page] = stamp;
                }
            }
        }

        /// <summary>
        /// Whether the cached page at <paramref name="pageIndex"/> loaded at <paramref name="loadedGeneration"/>
        /// is stale: a whole-file or range write bumped past the stamp it was loaded under.
        /// </summary>
        public bool IsStale(long pageIndex, long loadedGeneration)
        {
            if (Volatile.Read(ref this.wholeFileInvalidation) > loadedGeneration)
            {
                return true;
            }

            return this.pageInvalidations.TryGetValue(pageIndex, out long writtenGeneration) &&
                   writtenGeneration > loadedGeneration;
        }

        /// <summary>Gets the cached pages, keyed by page index.</summary>
        public ConcurrentDictionary<long, CachedRecordPage> Pages { get; } = new();

        /// <summary>Records that one more page was stored for this file.</summary>
        public void NotePageStored() => Interlocked.Increment(ref this.pageCount);

        /// <summary>
        /// Evicts the least-recently-used cached page of this file (Spec 019 T025, #1138) and returns the
        /// number dropped (0 or 1). Keeps the cache bounded page-by-page instead of clearing the whole file;
        /// buffers are left to the GC because a concurrent reader may still hold the evicted page.
        /// </summary>
        public int EvictLeastRecentlyUsed()
        {
            long victimPage = -1;
            long oldestAccess = long.MaxValue;
            foreach (var entry in Pages)
            {
                long access = Volatile.Read(ref entry.Value.LastAccess);
                if (access < oldestAccess)
                {
                    oldestAccess = access;
                    victimPage = entry.Key;
                }
            }

            if (victimPage < 0 || !Pages.TryRemove(victimPage, out _))
            {
                return 0;
            }

            Interlocked.Decrement(ref this.pageCount);
            DatabaseEventSource.Log.RecordRecordCacheEviction();
            return 1;
        }

        /// <summary>
        /// Drops every cached page of this file and returns the approximate number dropped, so the
        /// Storage-wide capacity counter stays close to the truth. Generations are left alone: an
        /// in-flight reader still validates whatever it holds.
        /// </summary>
        public int ClearPages()
        {
            int dropped = Interlocked.Exchange(ref this.pageCount, 0);
            Pages.Clear();
            if (dropped > 0)
            {
                DatabaseEventSource.Log.RecordRecordCacheEviction(dropped);
            }

            return dropped;
        }
    }

    /// <summary>
    /// A cached page: the raw file bytes, the generation they were loaded under and the last access timestamp
    /// for the per-file LRU eviction (Spec 019 T025).
    /// </summary>
    /// <param name="Buffer">The rented page buffer (ArrayPool.Shared; released at <c>CloseReadHandles</c>).</param>
    /// <param name="Length">The number of valid bytes (the last page of a file may be shorter than the page size).</param>
    /// <param name="Generation">The file's generation when the page was loaded.</param>
    private sealed class CachedRecordPage(byte[] buffer, int length, long generation)
    {
        public byte[] Buffer { get; } = buffer;
        public int Length { get; } = length;
        public long Generation { get; } = generation;
        public long LastAccess = System.Diagnostics.Stopwatch.GetTimestamp();

        public void Touch() => Volatile.Write(ref LastAccess, System.Diagnostics.Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// Bumps <paramref name="path"/>'s read-cache generation, making every page cached before this call a
    /// miss. Called by every mutating entry point on this Storage; a no-op while no page has been cached.
    /// </summary>
    /// <param name="path">The table file path.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InvalidateRecordReadCache(string path)
    {
        if (!this.recordReadCacheEnabled || !this.recordReadCachePopulated)
        {
            return;
        }

        if (this.recordReadCaches.TryGetValue(path, out var cache))
        {
            cache.Invalidate();
        }
    }

    /// <summary>Gets the range-invalidation generation for <paramref name="path"/> (test diagnostic).</summary>
    internal long RecordReadCacheGenerationForTests(string path) =>
        this.recordReadCaches.TryGetValue(path, out var cache) ? cache.Generation : 0;

    // Spec 019 T025 (#1138): batch writers invalidate their enclosing byte span once instead of once per
    // record. A wide span falls back to the pre-T025 whole-file O(1) invalidation; a sparse batch keeps its
    // bounded page range.
    private static void ExtendRecordRange(long startOffset, long endOffsetExclusive, ref long minStart, ref long maxEnd)
    {
        if (startOffset < minStart) minStart = startOffset;
        if (endOffsetExclusive > maxEnd) maxEnd = endOffsetExclusive;
    }

    private void InvalidateRecordReadCacheSpan(string path, long minStart, long maxEnd)
    {
        if (minStart != long.MaxValue)
        {
            InvalidateRecordReadCacheRange(path, minStart, maxEnd);
        }
    }

    private void InvalidateRecordReadCacheRanges(string path, ReadOnlySpan<long> offsets, int payloadBytes)
    {
        long minStart = long.MaxValue;
        long maxEnd = 0;
        foreach (long offset in offsets)
        {
            if (offset >= 0)
            {
                ExtendRecordRange(offset, offset + 4 + payloadBytes, ref minStart, ref maxEnd);
            }
        }

        InvalidateRecordReadCacheSpan(path, minStart, maxEnd);
    }

    private void InvalidateRecordReadCacheRanges(string path, long[] offsets, byte[][] records)
    {
        long minStart = long.MaxValue;
        long maxEnd = 0;
        for (int i = 0; i < offsets.Length; i++)
        {
            if (offsets[i] >= 0 && records[i] is { } record)
            {
                ExtendRecordRange(offsets[i], offsets[i] + 4 + record.Length, ref minStart, ref maxEnd);
            }
        }

        InvalidateRecordReadCacheSpan(path, minStart, maxEnd);
    }

    private void InvalidateRecordReadCacheRanges(string path, Dictionary<long, byte[]> records)
    {
        long minStart = long.MaxValue;
        long maxEnd = 0;
        foreach (var (offset, record) in records)
        {
            if (offset >= 0)
            {
                ExtendRecordRange(offset, offset + 4 + record.Length, ref minStart, ref maxEnd);
            }
        }

        InvalidateRecordReadCacheSpan(path, minStart, maxEnd);
    }

    private void InvalidateRecordReadCachePages(string path, HashSet<long> pageStarts, long pageBytes)
    {
        long minStart = long.MaxValue;
        long maxEnd = 0;
        foreach (long pageStart in pageStarts)
        {
            if (pageStart >= 0)
            {
                ExtendRecordRange(pageStart, pageStart + pageBytes, ref minStart, ref maxEnd);
            }
        }

        InvalidateRecordReadCacheSpan(path, minStart, maxEnd);
    }

    /// <summary>
    /// Invalidates only the cached pages that overlap the byte range [<paramref name="startOffset"/>,
    /// <paramref name="endOffsetExclusive"/>), leaving every other page of <paramref name="path"/> warm. Used by
    /// the append and in-place overwrite/tombstone writers, which know exactly which bytes they touch. A no-op
    /// while no page has been cached.
    /// </summary>
    /// <param name="path">The table file path.</param>
    /// <param name="startOffset">The first byte offset the write touches (inclusive).</param>
    /// <param name="endOffsetExclusive">One past the last byte offset the write touches.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InvalidateRecordReadCacheRange(string path, long startOffset, long endOffsetExclusive)
    {
        if (!this.recordReadCacheEnabled || !this.recordReadCachePopulated)
        {
            return;
        }

        if (this.recordReadCaches.TryGetValue(path, out var cache))
        {
            int pageSizeBytes = this.pageSize;
            if (pageSizeBytes <= 0 || endOffsetExclusive <= startOffset)
            {
                cache.Invalidate();
                return;
            }

            long startPage = startOffset / pageSizeBytes;
            long endPage = (endOffsetExclusive - 1) / pageSizeBytes;
            cache.InvalidateRange(startPage, endPage);
        }
    }

    /// <summary>
    /// Invalidates and drops <paramref name="path"/>'s cached pages outright — for a file that was replaced
    /// or removed (compaction, migration, DROP TABLE), where the old bytes will never match again.
    /// </summary>
    /// <param name="path">The table file path.</param>
    private void DropRecordReadCache(string path)
    {
        if (!this.recordReadCacheEnabled || !this.recordReadCachePopulated)
        {
            return;
        }

        if (this.recordReadCaches.TryRemove(path, out var cache))
        {
            cache.Invalidate();
            // Buffers are not returned to the pool here: a reader on another thread may still be reading a
            // page it took from Pages just before the drop. The GC reclaims them; disposal returns the rest.
            int dropped = cache.ClearPages();
            Interlocked.Add(ref this.recordReadCachePageCount, -dropped);
        }
    }

    /// <summary>
    /// Returns every cached page buffer to the shared pool and drops the caches — called from
    /// <c>CloseReadHandles</c> when the database is disposed, at which point no reader can still hold a page.
    /// </summary>
    private void ReleaseRecordReadCaches()
    {
        if (!this.recordReadCacheEnabled || !this.recordReadCachePopulated)
        {
            return;
        }

        foreach (var cache in this.recordReadCaches.Values)
        {
            foreach (var page in cache.Pages)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(page.Value.Buffer, clearArray: true);
            }

            cache.Pages.Clear();
        }

        this.recordReadCaches.Clear();
        this.recordReadCachePopulated = false;
        Interlocked.Exchange(ref this.recordReadCachePageCount, 0);
    }

    /// <summary>
    /// Serves a small length-prefixed record wholly contained in one cached page: reads the 4-byte length
    /// prefix and the payload from the page (decrypting into the returned array when the file is an
    /// at-rest encrypted one), exactly as the single-pread path in <c>ReadBytesFrom</c> does.
    /// Returns false when the cache cannot answer — the record straddles a page boundary or is too large
    /// for one page, the file is shorter than the offset, or the page cannot be loaded — and the caller
    /// then runs the direct pread path unchanged.
    /// </summary>
    /// <param name="path">The table file path.</param>
    /// <param name="offset">The physical file offset of the record's 4-byte length prefix.</param>
    /// <param name="result">The plaintext record payload, or null when the record could not be decrypted.</param>
    /// <returns>True when the cache handled the read (result may be null); false on a cache miss.</returns>
    private bool TryReadRecordFromCache(string path, long offset, out byte[]? result)
    {
        result = null;

        int pageSizeBytes = this.pageSize;
        if (pageSizeBytes <= 0 || offset < 0)
        {
            return false;
        }

        var cache = this.recordReadCaches.GetOrAdd(path, static _ => new ReadCacheForPath());
        long generation = cache.Generation;
        long pageIndex = offset / pageSizeBytes;
        int inPage = (int)(offset - (pageIndex * pageSizeBytes));

        bool cacheHit = cache.Pages.TryGetValue(pageIndex, out var page) && !cache.IsStale(pageIndex, page.Generation);
        if (!cacheHit)
        {
            DatabaseEventSource.Log.RecordRecordCacheMiss();
            if (!this.TryLoadRecordPage(cache, path, pageIndex, generation, out page))
            {
                return false;
            }
        }
        else
        {
            DatabaseEventSource.Log.RecordRecordCacheHit();
        }

        page.Touch();
        var buffer = page.Buffer;
        int valid = page.Length;
        if (inPage < 0 || inPage + 4 > valid)
        {
            return false;
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(inPage, 4));
        if (length <= 0 || length > MaxRecordSize)
        {
            return false;
        }

        if (inPage + 4 + length > valid)
        {
            return false; // straddles the page boundary (or the cached tail was short) — the pread path decides
        }

        var payload = buffer.AsSpan(inPage + 4, length);
        if (UseRecordEncryption && FileHasEncryptedHeader(path))
        {
            const int nonceAndTag = CryptoConstants.GCM_NONCE_SIZE + CryptoConstants.GCM_TAG_SIZE;
            int cipherLength = length - nonceAndTag;
            if (cipherLength < 0)
            {
                return false;
            }

            var plaintext = new byte[cipherLength];
            if (!this.crypto.TryDecrypt(this.key, payload, plaintext))
            {
                return false;
            }

            result = plaintext;
            return true;
        }

        var plain = new byte[length];
        payload.CopyTo(plain.AsSpan());
        result = plain;
        return true;
    }

    /// <summary>
    /// Loads one page-aligned block of <paramref name="path"/> through the cached read handle and stores it
    /// under the generation it was loaded with (a page loaded during a concurrent write keeps the older
    /// stamp and is therefore never served to a reader of the newer generation).
    /// </summary>
    /// <param name="cache">The path's read cache.</param>
    /// <param name="path">The table file path.</param>
    /// <param name="pageIndex">The page index to load.</param>
    /// <param name="generation">The generation read before the load.</param>
    /// <param name="page">The loaded page.</param>
    /// <returns>True when a page was loaded; false at or past end of file or on an I/O failure.</returns>
    private bool TryLoadRecordPage(
        ReadCacheForPath cache, string path, long pageIndex, long generation, out CachedRecordPage page)
    {
        page = default;
        int pageSizeBytes = this.pageSize;
        long pageStart = pageIndex * pageSizeBytes;
        // Rented, not allocated: the buffer belongs to the cache until CloseReadHandles returns it to the
        // shared pool, so a process that opens and closes databases reuses the same page buffers instead of
        // promoting a fresh 4 KiB array per page into the older generations every time.
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(pageSizeBytes);
        int read;
        try
        {
            read = RandomAccess.Read(GetOrOpenReadHandle(path), buffer.AsSpan(0, pageSizeBytes), pageStart);
        }
        catch
        {
            // Handle may have been closed concurrently — evict and retry once, like ReadBytesFrom does.
            _readHandleCache.TryRemove(path, out _);
            try
            {
                read = RandomAccess.Read(GetOrOpenReadHandle(path), buffer.AsSpan(0, pageSizeBytes), pageStart);
            }
            catch
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                return false;
            }
        }

        if (read <= 0)
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            return false;
        }

        page = new CachedRecordPage(buffer, read, generation);
        // Publish the "cache has pages" flag BEFORE the page becomes reachable, so a concurrent mutation that
        // starts after this store sees it and bumps the generation (a mutation that already passed its check
        // is a pread-path race the cache does not make worse).
        this.recordReadCachePopulated = true;
        cache.Pages[pageIndex] = page;
        cache.NotePageStored();

        if (Interlocked.Increment(ref this.recordReadCachePageCount) > this.maxRecordReadCachePages)
        {
            // Bounded like the page cache it borrows its capacity from; Spec 019 T025 (#1138): evict only the
            // least-recently-used page of this file instead of clearing every warm page of it or the whole
            // database. Generations stay as they are, so an in-flight reader still validates what it holds.
            int evicted = cache.EvictLeastRecentlyUsed();
            if (evicted > 0)
            {
                Interlocked.Add(ref this.recordReadCachePageCount, -evicted);
            }
        }

        return true;
    }
}
