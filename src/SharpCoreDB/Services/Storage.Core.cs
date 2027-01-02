// <copyright file="Storage.Core.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.Core.Cache;
using SharpCoreDB.Core.File;
using SharpCoreDB.Interfaces;
using System;
using System.Buffers;
using System.Runtime.CompilerServices;

/// <summary>
/// Storage implementation - Core partial class with fields and initialization.
/// Provides encrypted file storage with transaction support and page caching.
/// </summary>
public partial class Storage : IStorage
{
    private readonly ICryptoService crypto;
    private readonly byte[] key;
    private readonly bool noEncryption;
    private readonly PageCache? pageCache;
    private readonly int pageSize;
    private readonly ArrayPool<byte> bufferPool;

    // ✅ Buffered append mode (opt-in): DatabaseConfig.EnableBufferedAppends routes single-row appends
    // outside a transaction through the same in-memory buffer the transaction path uses, so N rows cost
    // ONE open/write/close per flush boundary instead of one write-through open/close PER ROW (measured
    // ~512 µs -> ~4.5 µs per 64-byte row for the write itself). Off by default: the trade is the
    // durability window, see DatabaseConfig.EnableBufferedAppends for the full contract.
    private readonly bool enableBufferedAppends;

    /// <summary>
    /// True when appends made OUTSIDE a transaction are buffered instead of written through — the explicit
    /// <see cref="DatabaseConfig.EnableBufferedAppends"/> opt-in, and only that. All buffered appends share one
    /// buffer, the same threshold/interval bounds and the same flush boundaries.
    /// <para>
    /// <b>Deliberately NOT derived from <see cref="DatabaseConfig.WalDurabilityMode"/> (reversed 2026-09-16).</b>
    /// For one day, A1 (2026-09-15) made <c>Async</c> disable write-through for table appends too, on the
    /// reasoning that a caller who asked for asynchronous WAL writes should not still pay a synchronous write
    /// per record. That coupling was measured and removed, because <c>Async</c> is set by six presets spanning
    /// opposite regimes — <c>BulkImport</c> but also the mixed-OLTP, analytics, read-heavy, mobile and
    /// write-once-logging configurations — so it cannot distinguish an append that will never be read from one
    /// that will be. A one-variable A/B on the same build (tuned <c>--pk</c> arm, medians of 3, isolated) shows
    /// what getting it wrong costs: with buffering engaged, <b>UPDATE 230,722 → 356,135 (+54 %)</b>,
    /// <b>DELETE 168,804 → 216,909 (+28 %)</b>, <b>INSERT 81,344 → 99,575 (+22 %)</b>, READ flat, while
    /// SQLite's own reference moved under 5 %. Buffering costs on every phase of a workload that reads between
    /// appends — the deferred bytes must be made visible to the next read, so the buffer buys a deferred flush
    /// and loses the batching it was meant to win. The bulk win is real and is kept where it belongs: callers
    /// that append without reading in between opt in through
    /// <see cref="DatabaseConfig.EnableBufferedAppends"/>, and the bulk-oriented presets do so.
    /// </para>
    /// </summary>
    private bool BuffersAppends => enableBufferedAppends;
    private readonly long appendBufferFlushThresholdBytes;
    private readonly int appendBufferFlushIntervalMs;
    
    // Transaction support
    private readonly TransactionBuffer transactionBuffer;
    private readonly Lock transactionLock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="Storage"/> class.
    /// </summary>
    /// <param name="crypto">The crypto service.</param>
    /// <param name="key">The encryption key.</param>
    /// <param name="config">Optional database configuration.</param>
    /// <param name="pageCache">Optional page cache for high-performance caching.</param>
    public Storage(ICryptoService crypto, byte[] key, DatabaseConfig? config = null, PageCache? pageCache = null)
        : this(crypto, key, config, pageCache, enableRecordReadCache: false)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Storage"/> class, optionally enabling the record read cache.
    /// </summary>
    /// <param name="crypto">The crypto service.</param>
    /// <param name="key">The encryption key.</param>
    /// <param name="config">Optional database configuration.</param>
    /// <param name="pageCache">Optional page cache for high-performance caching.</param>
    /// <param name="enableRecordReadCache">
    /// Whether point reads may be served from the record page cache (see Storage.RecordReadCache.cs). The
    /// database passes true for a writable handle only: a read-only handle can live beside a writer in the
    /// same process, and a cache of its own could not see that writer's invalidation.
    /// </param>
    public Storage(
        ICryptoService crypto,
        byte[] key,
        DatabaseConfig? config,
        PageCache? pageCache,
        bool enableRecordReadCache)
    {
        this.crypto = crypto;
        this.key = key;
        this.noEncryption = config?.NoEncryptMode ?? false;
        // Diagnostic dial (session 134): SHARPCOREDB_RECORD_READ_CACHE=0 turns the record read cache off
        // for an A/B against itself; unset (the product default) leaves it on.
        this.recordReadCacheEnabled = enableRecordReadCache && (config?.EnablePageCache ?? false)
            && !string.Equals(Environment.GetEnvironmentVariable("SHARPCOREDB_RECORD_READ_CACHE"), "0", StringComparison.Ordinal);
        this.maxRecordReadCachePages = Math.Max(16, config?.PageCacheCapacity ?? 0);
        // ✅ Known Issue 1 FIX (opt-in): per-record at-rest encryption is gated behind
        // DatabaseConfig.EnableAtRestRecordEncryption (default false) for full backward
        // compatibility with existing databases and storage-engine behavior.
        this.enableAtRestRecordEncryption = (config?.EnableAtRestRecordEncryption ?? false) && !this.noEncryption;
        this.pageCache = pageCache;
        this.pageSize = config?.PageSize ?? 4096;
        this.bufferPool = ArrayPool<byte>.Shared;

        // ✅ Opt-in buffered appends (default false). Registered last so the encryption flags above are
        // already final when the append path starts consulting them.
        this.enableBufferedAppends = config?.EnableBufferedAppends ?? false;
        this.enableSlotReuse = config?.EnableSlotReuse ?? false;
        this.appendBufferFlushThresholdBytes = Math.Max(0, config?.AppendBufferFlushThresholdBytes ?? 1024 * 1024);
        this.appendBufferFlushIntervalMs = Math.Max(0, config?.AppendBufferFlushIntervalMs ?? 10);

        // §5 item 2 (A1), REVERSED the next day on measurement — see BuffersAppends for the numbers. A1 made
        // `WalDurabilityMode = Async` disable write-through for table appends. On a workload that reads between
        // appends that cost 22-54 % on every phase, and `Async` turned out to be set by six presets spanning
        // opposite regimes, so it was never a usable signal for "this append will not be read back".
        // `WalDurabilityMode` means the WAL again; table-append buffering is requested explicitly.
        
        // Initialize batch encryption configuration
        this.enableBatchEncryption = (config?.EnableBatchEncryption ?? false) && !this.noEncryption;
        this.batchEncryptionSizeKB = config?.BatchEncryptionSizeKB ?? 64;
        
        // Initialize transaction buffer in FULL_WRITE mode (legacy compatible)
        this.transactionBuffer = new TransactionBuffer(
            this, 
            mode: TransactionBuffer.BufferMode.FULL_WRITE,
            pageSize: this.pageSize, 
            maxBufferSize: 8 * 1024 * 1024, 
            autoFlush: true);
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void BeginTransaction()
    {
        lock (this.transactionLock)
        {
            // ✅ Buffered-append safety: appends made OUTSIDE this transaction must not share the
            // transaction's buffer, because Rollback() clears that buffer — it would silently discard
            // rows the caller already got a position for. Flushing first gives the transaction a
            // durable prefix. (No-op whenever nothing is pending, i.e. always in the default mode.)
            FlushBufferedAppends();

            this.transactionBuffer.BeginTransaction();
        }
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public async Task CommitAsync()
    {
        lock (this.transactionLock)
        {
            if (!this.transactionBuffer.IsInTransaction)
            {
                throw new InvalidOperationException("No active transaction to commit");
            }
            
            // ✅ CRITICAL FIX: Flush buffered appends BEFORE closing transaction!
            FlushBufferedAppendsAndOverwrites();
            
            // Flush all buffered writes to disk
            this.transactionBuffer.Flush();
        }
        
        await Task.Yield();
    }

    /// <inheritdoc />
    /// <summary>
    /// Synchronous commit — identical work to <see cref="CommitAsync"/> but without the
    /// <c>Task.Yield()</c> thread-pool hop, eliminating scheduler overhead in hot sync paths.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void CommitSync()
    {
        lock (this.transactionLock)
        {
            if (!this.transactionBuffer.IsInTransaction)
            {
                throw new InvalidOperationException("No active transaction to commit");
            }
            
            FlushBufferedAppendsAndOverwrites();
            this.transactionBuffer.Flush();
        }
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Rollback()
    {
        lock (this.transactionLock)
        {
            this.transactionBuffer.Clear();
        }
    }

    /// <inheritdoc />
    public bool IsInTransaction
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            // B7: lock-free bool read (atomic in .NET). The transaction lock guards writes; a
            // stale-by-one-frame read is harmless on this hot path (per-row update check).
            return this.transactionBuffer.IsInTransaction;
        }
    }

    /// <summary>
    /// Computes a unique page ID based on file path and position.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ComputePageId(string path, long position)
    {
        int pathHash = path.GetHashCode();
        int pageNumber = (int)(position / this.pageSize);
        return HashCode.Combine(pathHash, pageNumber);
    }
}
