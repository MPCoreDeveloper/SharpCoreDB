// <copyright file="Database.BatchUpdateTransaction.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

// ✅ RELOCATED: Moved from root to Database/Transactions/
// Original: SharpCoreDB/Database.BatchUpdateTransaction.cs
// New: SharpCoreDB/Database/Transactions/Database.BatchUpdateTransaction.cs
// Date: December 2025

namespace SharpCoreDB;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

/// <summary>
/// Database implementation - Batch UPDATE transaction support.
/// CRITICAL PERFORMANCE: 5-10x speedup for batch updates with deferred index updates.
/// 
/// Location: Database/Transactions/Database.BatchUpdateTransaction.cs
/// Purpose: Batch update transaction management with deferred index rebuilding
/// Performance: 5K updates from 2,172ms to ~400ms (5-10x faster)
/// 
/// Design:
/// - BeginBatchUpdate(): Starts transaction, defers all index updates
/// - Updates collected in memory, indexes marked dirty (not rebuilt)
/// - EndBatchUpdate(): Single WAL flush + bulk index rebuild
/// 
/// Performance Characteristics:
/// - Per-update: Skip index updates (save 80% overhead)
/// - Commit: Bulk index rebuild (5-10x faster than incremental)
/// - WAL: Single flush for entire batch (save 90% disk I/O)
/// </summary>
public partial class Database
{
    /// <summary>
    /// Shared batch transaction state keyed by normalized database path.
    /// This ensures that when EF Core (or any caller) obtains different Database instances
    /// for the same physical .scdb file (via connection pooling or per-operation creation),
    /// they all observe the same batch transaction state.
    /// </summary>
    private static readonly ConcurrentDictionary<string, BatchTransactionState> _batchStates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or creates the shared batch state for this database path.
    /// </summary>
    private BatchTransactionState GetBatchState()
    {
        var key = System.IO.Path.GetFullPath(_dbPath ?? string.Empty);
        return _batchStates.GetOrAdd(key, _ => new BatchTransactionState());
    }

    /// <summary>
    /// Internal mutable state for a single database's batch transaction.
    /// </summary>
    private sealed class BatchTransactionState
    {
        public bool IsActive;
        public readonly Dictionary<string, List<(object PrimaryKey, long StoragePosition)>> InsertedRows 
            = new(StringComparer.OrdinalIgnoreCase);
    }

    // Back-compat: expose the active flag via the shared state
    private bool _batchUpdateActive
    {
        get => GetBatchState().IsActive;
        set => GetBatchState().IsActive = value;
    }

    /// <summary>
    /// Records of rows inserted during batch mode (PK + storage position).
    /// </summary>
    private Dictionary<string, List<(object PrimaryKey, long StoragePosition)>> _batchInsertedRows 
        => GetBatchState().InsertedRows;

    /// <summary>
    /// Begins a batch UPDATE transaction.
    /// All index updates are deferred until EndBatchUpdate().
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void BeginBatchUpdate()
    {
        // Issue #927: on a multi-writer database the transaction lives on the MVCC store, not on the single-writer
        // batch-update path below — that path only touches `Table` instances and an `MvccTable` is not one, so every
        // statement in the transaction would autocommit and a rollback would silently undo nothing.
        if (ConcurrencyMode == ConcurrencyMode.MultiWriter)
        {
            BeginMvccBatchUpdate();
            return;
        }

        lock (_walLock)
        {
            if (_batchUpdateActive)
                throw new InvalidOperationException("Batch update already active. Call EndBatchUpdate() first.");

            if (isReadOnly)
                throw new ReadOnlyDatabaseException("Cannot begin batch update in readonly mode");

            foreach (var table in tables.Values)
            {
                if (table is Table t)
                {
                    t.BeginBatchUpdateMode();
                }
            }

            storage.BeginTransaction();
            _batchInsertedRows.Clear();
            _batchUpdateActive = true;
        }
    }

    /// <summary>
    /// Starts only the storage-level transaction without enabling full batch index deferral.
    /// Used by the EF provider for reliable transactional behavior while preserving
    /// the full optimization for direct Database.BeginBatchUpdate() callers.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void BeginStorageTransactionOnly()
    {
        if (ConcurrencyMode == ConcurrencyMode.MultiWriter)
        {
            BeginMvccBatchUpdate();   // issue #927: same transaction seam as BeginBatchUpdate on a multi-writer database
            return;
        }

        lock (_walLock)
        {
            if (_batchUpdateActive)
                throw new InvalidOperationException("Batch update already active.");

            if (isReadOnly)
                throw new ReadOnlyDatabaseException("Cannot begin transaction in readonly mode");

            storage.BeginTransaction();
            _batchInsertedRows.Clear();
            _batchUpdateActive = true;
        }
    }

    /// <summary>
    /// Commits a storage-only transaction (used by EF provider).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CommitStorageTransaction()
    {
        if (ConcurrencyMode == ConcurrencyMode.MultiWriter)
        {
            if (_mvccBatchTransaction is not null)
            {
                EndMvccBatchUpdate();
            }

            return;
        }

        lock (_walLock)
        {
            if (!_batchUpdateActive)
                return;

            storage.CommitAsync().GetAwaiter().GetResult();
            _batchUpdateActive = false;
        }
    }

    /// <summary>
    /// Rolls back a storage-only transaction (used by EF provider).
    /// Deletes recorded inserted rows by storage position first for reliable rollback.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RollbackStorageTransaction()
    {
        if (ConcurrencyMode == ConcurrencyMode.MultiWriter)
        {
            if (_mvccBatchTransaction is not null)
            {
                CancelMvccBatchUpdate();
            }

            return;
        }

        lock (_walLock)
        {
            if (!_batchUpdateActive)
                return;

            // Undo the inserts before the storage rollback discards the transaction buffer: the records
            // are already on disk, so an index-only removal is resurrected by the next reopen.
            RemoveInsertedRowsForRollback();

            storage.Rollback();
            _batchUpdateActive = false;
        }
    }

    /// <summary>
    /// Removes the rows an aborted transaction inserted — from the file first, then from the indexes.
    /// <para>
    /// Issue #546 follow-up: on append-only storage a rolled-back INSERT stays on disk, and a reopen
    /// rebuilds the primary-key index from the records, so the index-only rollback this used to do
    /// resurrected the "rolled back" row on the next open (measured 2026-12-03 with
    /// <c>transaction.Rollback()</c>: 0 rows in the session, 1 row after reopening). The recorded
    /// storage positions are tombstoned with the engine's own delete marker before the storage
    /// rollback discards the transaction buffer, so nothing is left for the reopen rebuild to find.
    /// </para>
    /// </summary>
    private void RemoveInsertedRowsForRollback()
    {
        foreach (var table in tables.Values)
        {
            if (table is not Table t ||
                !_batchInsertedRows.TryGetValue(t.Name ?? string.Empty, out var insertedRows) ||
                insertedRows.Count == 0)
            {
                continue;
            }

            var dataFile = t.DataFile;
            if (!string.IsNullOrEmpty(dataFile))
            {
                List<long> offsets = [];
                foreach (var (_, storagePosition) in insertedRows)
                {
                    if (storagePosition >= 0)
                    {
                        offsets.Add(storagePosition);
                    }
                }

                if (offsets.Count > 0)
                {
                    try
                    {
                        storage.TombstoneRecords(dataFile, [.. offsets]);
                    }
                    catch
                    {
                        // The storage rollback below is the fallback; a tombstone failure must not
                        // hide the rollback itself.
                    }
                }
            }

            foreach (var (pk, _) in insertedRows)
            {
                try
                {
                    // Use robust helper (index + logical cleanup)
                    t.RemovePrimaryKeyForRollback(pk);
                }
                catch
                {
                    t.ClearLogicalRowsForRollback();
                }
            }
        }

        _batchInsertedRows.Clear();
    }

    /// <summary>
    /// Ends the batch UPDATE transaction and commits changes.
    /// Performs single WAL flush + bulk index rebuild for optimal performance.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void EndBatchUpdate()
    {
        if (ConcurrencyMode == ConcurrencyMode.MultiWriter)
        {
            EndMvccBatchUpdate();   // issue #927: commit the MVCC transaction
            return;
        }

        lock (_walLock)
        {
            if (!_batchUpdateActive)
                throw new InvalidOperationException("No batch update active. Call BeginBatchUpdate() first.");

            try
            {
                storage.CommitAsync().GetAwaiter().GetResult();

                // Ensure data pages are flushed before index rebuild so subsequent
                // queries (including those after connection close) see the committed inserts.
                this.Flush();

                Dictionary<Table, HashSet<string>> dirtyIndexesByTable = [];  // ✅ C# 15: collection expression

                foreach (var table in tables.Values)
                {
                    if (table is Table t)
                    {
                        var dirtyIndexes = t.EndBatchUpdateMode();
                        if (dirtyIndexes.Count > 0)
                        {
                            dirtyIndexesByTable[t] = dirtyIndexes;
                        }
                    }
                }

                foreach (var (table, dirtyIndexes) in dirtyIndexesByTable)
                {
                    foreach (var indexName in dirtyIndexes)
                    {
                        table.RebuildIndex(indexName);
                    }
                }

                _batchUpdateActive = false;
            }
            catch
            {
                storage.Rollback();
                _batchUpdateActive = false;
                throw;
            }
        }
    }

    /// <summary>
    /// Cancels the active batch UPDATE transaction (rollback).
    /// All buffered changes are discarded.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CancelBatchUpdate()
    {
        if (ConcurrencyMode == ConcurrencyMode.MultiWriter)
        {
            CancelMvccBatchUpdate();   // issue #927: roll the MVCC transaction back — this is the ROLLBACK that used to do nothing
            return;
        }

        lock (_walLock)
        {
            if (!_batchUpdateActive)
                throw new InvalidOperationException("No batch update active.");

            try
            {
                // Same rule as the EF path: the file is the source of truth after a reopen, so the
                // inserted records are tombstoned before the buffer is discarded.
                RemoveInsertedRowsForRollback();

                // Now perform the storage-level rollback.
                storage.Rollback();

                foreach (var table in tables.Values)
                {
                    if (table is Table t)
                    {
                        t.CancelBatchUpdateMode();

                        // Final aggressive reset to ensure clean state.
                        try
                        {
                            t.ClearLogicalRowsForRollback();
                            t.InitializeStorageEngine();
                        }
                        catch { /* Intentionally empty */ }
                    }
                }

                _batchInsertedRows.Clear();
                _batchUpdateActive = false;
            }
            catch
            {
                _batchUpdateActive = false;
                throw;
            }
        }
    }

    /// <summary>
    /// Gets whether a batch UPDATE transaction is currently active.
    /// </summary>
    public bool IsBatchUpdateActive
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _batchUpdateActive || _mvccBatchTransaction is not null;
    }

    /// <summary>
    /// Records that a row with the given primary key was inserted during the current batch.
    /// Called by Table during insert when batch mode is active.
    /// </summary>
    internal void RecordBatchInsert(string tableName, object primaryKey, long storagePosition)
    {
        if (!_batchUpdateActive || primaryKey == null)
            return;

        if (!_batchInsertedRows.TryGetValue(tableName, out var rows))
        {
            rows = new List<(object, long)>();
            _batchInsertedRows[tableName] = rows;
        }
        rows.Add((primaryKey, storagePosition));
    }
}
