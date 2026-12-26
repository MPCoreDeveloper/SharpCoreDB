// <copyright file="Database.Savepoints.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

using System;

/// <summary>
/// Savepoint bridge of the directory layout (issue #789, item E2): exposes the storage transaction-buffer snapshot to
/// <see cref="Services.SqlSavepointManager"/>, because a directory transaction is write-behind and its buffered state
/// is the only complete picture of the work done since the savepoint.
/// </summary>
public partial class Database
{
    /// <summary>Captures the storage transaction buffers for a savepoint.</summary>
    /// <returns>An opaque snapshot for <see cref="RestoreStorageSavepoint"/>.</returns>
    internal object CaptureStorageSavepoint() =>
        storage is Services.Storage storageImpl
            ? storageImpl.CaptureTransactionSavepoint()
            : new object();

    /// <summary>Restores the storage transaction buffers captured at a savepoint.</summary>
    /// <param name="state">The snapshot from <see cref="CaptureStorageSavepoint"/>.</param>
    internal void RestoreStorageSavepoint(object state)
    {
        if (storage is Services.Storage storageImpl && state is Services.Storage.TransactionSavepointState snapshot)
        {
            storageImpl.RestoreTransactionSavepoint(snapshot);
        }
    }

    /// <summary>
    /// The length of every table's data file at the savepoint (issue #995, the follow-up cases). A read inside the
    /// transaction flushes the write-behind appends to the file, and the storage snapshot the savepoint takes — the
    /// transaction buffers — no longer holds those rows afterwards, so restoring the buffers alone left them on disk
    /// and the following COMMIT wrote them. Truncating each file back to this length removes them again.
    /// </summary>
    /// <returns>Data file path → its length at the savepoint.</returns>
    internal Dictionary<string, long> CaptureSavepointFileLengths()
    {
        var lengths = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in tables.Values)
        {
            var dataFile = table.DataFile;
            if (!string.IsNullOrEmpty(dataFile) && File.Exists(dataFile))
            {
                lengths[dataFile] = new FileInfo(dataFile).Length;
            }
        }

        return lengths;
    }

    /// <summary>
    /// Truncates the table data files back to the lengths they had at the savepoint, and forgets the batch-insert
    /// records of the rows that reached the file after it (positions at or past the captured length), so a later
    /// rollback does not try to tombstone bytes that are no longer there.
    /// </summary>
    /// <param name="lengths">The lengths from <see cref="CaptureSavepointFileLengths"/>, or null.</param>
    internal void RestoreSavepointFileLengths(Dictionary<string, long>? lengths)
    {
        if (lengths is null || lengths.Count == 0)
        {
            return;
        }

        foreach (var (dataFile, length) in lengths)
        {
            try
            {
                if (!File.Exists(dataFile))
                {
                    continue;
                }

                if (new FileInfo(dataFile).Length <= length)
                {
                    continue;
                }

                using var stream = new FileStream(
                    dataFile, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                stream.SetLength(length);
                stream.Flush(flushToDisk: true);
            }
            catch (IOException)
            {
                // Best effort: the index rebuild that follows still drops the rolled-back rows from every lookup.
            }
            catch (UnauthorizedAccessException)
            {
                // Same: a read-only or locked file leaves the index rebuild as the guard.
            }
        }

        foreach (var table in tables.Values)
        {
            if (table.DataFile is { Length: > 0 } dataFile &&
                lengths.TryGetValue(dataFile, out var length) &&
                _batchInsertedRows.TryGetValue(table.Name, out var inserted))
            {
                inserted.RemoveAll(entry => entry.StoragePosition >= length);
            }
        }
    }

    /// <summary>
    /// Rebuilds every table's in-memory indexes after a savepoint restore (issue #995, the follow-up cases): the
    /// primary-key B-tree (which reserves a rolled-back key), the named B-trees with their covering payloads and the
    /// loaded hash indexes were maintained from the rows the transaction wrote, so a rolled-back key stayed reserved
    /// and a covering index answered with the rolled-back value until a reopen. This is the same rebuild the full
    /// ROLLBACK runs (issues #972 and #979), plus the primary-key index it rebuilds through the engine.
    /// </summary>
    internal void RebuildIndexesAfterSavepointRollback()
    {
        foreach (var table in tables.Values)
        {
            if (table is DataStructures.Table t)
            {
                t.RebuildPrimaryKeyIndexFromDisk();
                t.RebuildIndexesAfterRollback();
            }
        }
    }
}
