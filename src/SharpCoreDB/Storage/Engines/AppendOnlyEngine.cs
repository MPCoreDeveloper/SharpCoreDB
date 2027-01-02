// <copyright file="AppendOnlyEngine.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage.Engines;

using SharpCoreDB.Interfaces;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

/// <summary>
/// Append-only storage engine that wraps the existing Storage implementation.
/// Optimized for high-throughput sequential writes with minimal overhead.
/// </summary>
public class AppendOnlyEngine : IStorageEngine
{
    private readonly IStorage storage;
    private readonly string databasePath;
    private readonly ConcurrentDictionary<string, string> tableFilePaths = new();
    
    // Performance metrics
    private long totalInserts;
    private long totalUpdates;
    private long totalDeletes;
    private long totalReads;
    private long bytesWritten;
    private long bytesRead;
    private long insertTicks;
    private long updateTicks;
    private long deleteTicks;
    private long readTicks;

    /// <summary>
    /// Initializes a new instance of the <see cref="AppendOnlyEngine"/> class.
    /// </summary>
    /// <param name="storage">The underlying storage implementation.</param>
    /// <param name="databasePath">Path to the database directory.</param>
    [SuppressMessage("Security", "S6549", Justification = "databasePath is the user-configured storage root.")]
    public AppendOnlyEngine(IStorage storage, string databasePath)
    {
        this.storage = storage ?? throw new ArgumentNullException(nameof(storage));
        this.databasePath = Path.GetFullPath(databasePath ?? throw new ArgumentNullException(nameof(databasePath)));
        
        if (!Directory.Exists(databasePath)) // NOSONAR:S6549 - databasePath is the user-configured storage root.
        {
            Directory.CreateDirectory(databasePath); // NOSONAR:S6549 - databasePath is the user-configured storage root.
        }
    }

    /// <inheritdoc />
    public StorageEngineType EngineType => StorageEngineType.AppendOnly;

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long Insert(string tableName, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);

        var filePath = GetTableFilePath(tableName);
        var offset = storage.AppendBytes(filePath, data);

        Interlocked.Increment(ref totalInserts);
        Interlocked.Add(ref bytesWritten, data.Length);

        return offset;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public long[] InsertBatch(string tableName, List<byte[]> dataBlocks)
    {
        ArgumentNullException.ThrowIfNull(dataBlocks);

        if (dataBlocks.Count == 0)
            return Array.Empty<long>();

        var filePath = GetTableFilePath(tableName);
        var offsets = storage.AppendBytesMultiple(filePath, dataBlocks);

        Interlocked.Add(ref totalInserts, dataBlocks.Count);

        long batchBytes = 0;
        foreach (var block in dataBlocks)
        {
            batchBytes += block.Length;
        }
        Interlocked.Add(ref bytesWritten, batchBytes);

        return offsets;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long Update(string tableName, long storageReference, byte[] newData)
    {
        ArgumentNullException.ThrowIfNull(newData);

        // Append-only: append new version, old ref becomes stale.
        // The returned offset is the new storage reference; callers must re-point indexes.
        var filePath = GetTableFilePath(tableName);
        long newReference = storage.AppendBytes(filePath, newData);

        Interlocked.Increment(ref totalUpdates);
        Interlocked.Add(ref bytesWritten, newData.Length);

        return newReference;
    }
    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool TryUpdateInPlace(string tableName, long storageReference, byte[] newData)
    {
        ArgumentNullException.ThrowIfNull(newData);

        // Overwrites [length][data] at the existing offset when the new record fits the slot
        // (same stored length) — no new version, so the reference and all index entries stay valid.
        var filePath = GetTableFilePath(tableName);
        bool overwritten = storage.OverwriteRecordAt(filePath, storageReference, newData);

        if (overwritten)
        {
            Interlocked.Increment(ref totalUpdates);
            Interlocked.Add(ref bytesWritten, newData.Length);
        }

        return overwritten;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool TryUpdateInPlaceSameLength(string tableName, long storageReference, byte[] newData)
    {
        ArgumentNullException.ThrowIfNull(newData);

        // Caller guarantees newData has the same payload length as the stored record (in-place field
        // patch), so the storage layer skips the length-prefix read/verification.
        var filePath = GetTableFilePath(tableName);
        bool overwritten = storage.OverwriteRecordAtSameLength(filePath, storageReference, newData);

        if (overwritten)
        {
            Interlocked.Increment(ref totalUpdates);
            Interlocked.Add(ref bytesWritten, newData.Length);
        }

        return overwritten;
    }



    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public byte[] SealInPlaceUpdatePayload(string tableName, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        // Same sealing decision the per-row in-place overwrite makes (Storage.OverwriteRecordAtSameLength).
        var filePath = GetTableFilePath(tableName);
        return storage.SealInPlaceOverwritePayload(filePath, payload);
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public byte[] SealInPlaceUpdatePayload(string tableName, ReadOnlySpan<byte> payload)
    {
        // Span sibling (spec 019 T019): no plaintext array per row — the storage seals the slice straight
        // into its own ciphertext frame (or a fresh owned copy when the file is not encrypted).
        var filePath = GetTableFilePath(tableName);
        return storage.SealInPlaceOverwritePayload(filePath, payload);
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool TryUpdateInPlaceSameLengthBatch(string tableName, long[] storageReferences, byte[][] sealedRecords)
    {
        ArgumentNullException.ThrowIfNull(storageReferences);
        ArgumentNullException.ThrowIfNull(sealedRecords);
        if (storageReferences.Length != sealedRecords.Length)
        {
            return false;
        }

        if (storageReferences.Length == 0)
        {
            return true;
        }

        var filePath = GetTableFilePath(tableName);
        if (!storage.TryBufferInPlaceOverwrites(filePath, storageReferences, sealedRecords))
        {
            return false;
        }

        // Same counters the per-row method advances. The byte figure is the buffered payload length — the
        // plaintext length plus the GCM overhead on an encrypted file.
        long bytes = 0;
        for (int i = 0; i < sealedRecords.Length; i++)
        {
            bytes += sealedRecords[i].Length;
        }

        Interlocked.Add(ref totalUpdates, sealedRecords.Length);
        Interlocked.Add(ref bytesWritten, bytes);
        return true;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Delete(string tableName, long storageReference)
    {
        // Append-only: logical delete only (index layer handles removal)
        // Physical space reclaimed during compaction
        Interlocked.Increment(ref totalDeletes);
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte[]? Read(string tableName, long storageReference)
    {
        var filePath = GetTableFilePath(tableName);
        var data = storage.ReadBytesFrom(filePath, storageReference);

        Interlocked.Increment(ref totalReads);

        if (data != null)
        {
            Interlocked.Add(ref bytesRead, data.Length);
        }

        return data;
    }

    /// <inheritdoc />
    public IEnumerable<(long storageReference, byte[] data)> GetAllRecords(string tableName)
    {
        // AppendOnly engine doesn't maintain a record index
        // For full table scan, we need to read the entire file sequentially
        // This is a simplified implementation - production would need better record delimiting
        
        var filePath = GetTableFilePath(tableName);
        
        if (!File.Exists(filePath))
        {
            yield break;
        }
        
        // At-rest file: the records are ciphertext behind an 8-byte magic header, and the decrypted
        // buffer walk below would yield BUFFER offsets — while every caller (index rebuilds, the
        // StructRow SIMD/numeric paths) resolves records through this engine by PHYSICAL offset, so a
        // buffer offset makes each row look like a superseded version and gets filtered away.
        // ReadAllRecords yields (physical offset, decrypted payload) pairs with tombstones skipped.
        if (storage.AreRecordsEncrypted(filePath))
        {
            foreach (var (recordOffset, recordData) in storage.ReadAllRecords(filePath))
            {
                yield return (recordOffset, recordData);
            }

            yield break;
        }

        // Read entire file
        var allData = storage.ReadBytes(filePath, noEncrypt: false);
        if (allData == null || allData.Length == 0)
        {
            yield break;
        }
        
        // Parse length-prefixed records
        long position = 0;
        while (position < allData.Length)
        {
            // Check if we have at least 4 bytes for length prefix
            if (position + 4 > allData.Length)
            {
                break;
            }
            
            // Read record length (4 bytes, little-endian)
            int recordLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(
                allData.AsSpan((int)position, 4));

            if (recordLength < 0)
            {
                // Tombstoned (deleted) record: the prefix stores the negative slot size to skip.
                int slotSize = -recordLength;
                if (slotSize < 4)
                {
                    break;
                }

                position += slotSize;
                continue;
            }

            if (recordLength == 0 || position + 4 + recordLength > allData.Length)
            {
                break; // Invalid or incomplete record
            }
            
            // Extract record data (skip 4-byte length prefix)
            var recordData = new byte[recordLength];
            Array.Copy(allData, position + 4, recordData, 0, recordLength);
            
            yield return (position, recordData);
            
            // Move to next record
            position += 4 + recordLength;
        }
    }

    /// <inheritdoc />
    public void BeginTransaction()
    {
        storage.BeginTransaction();
    }

    /// <inheritdoc />
    public async Task CommitAsync()
    {
        await storage.CommitAsync();
    }

    /// <inheritdoc />
    public void Rollback()
    {
        storage.Rollback();
    }

    /// <inheritdoc />
    public bool IsInTransaction => storage.IsInTransaction;

    /// <inheritdoc />
    public void Flush()
    {
        storage.FlushTransactionBuffer();
    }

    /// <inheritdoc />
    public bool SupportsDeltaUpdates => false; // Append-only doesn't support in-place delta updates

    /// <inheritdoc />
    public StorageEngineMetrics GetMetrics()
    {
        var totalOps = totalInserts + totalUpdates + totalDeletes + totalReads;
        var ticksPerMicrosecond = (double)Stopwatch.Frequency / 1_000_000.0;
        
        return new StorageEngineMetrics
        {
            TotalInserts = Interlocked.Read(ref totalInserts),
            TotalUpdates = Interlocked.Read(ref totalUpdates),
            TotalDeletes = Interlocked.Read(ref totalDeletes),
            TotalReads = Interlocked.Read(ref totalReads),
            BytesWritten = Interlocked.Read(ref bytesWritten),
            BytesRead = Interlocked.Read(ref bytesRead),
            AvgInsertTimeMicros = totalInserts > 0 
                ? (Interlocked.Read(ref insertTicks) / ticksPerMicrosecond / totalInserts) 
                : 0,
            AvgUpdateTimeMicros = totalUpdates > 0 
                ? (Interlocked.Read(ref updateTicks) / ticksPerMicrosecond / totalUpdates) 
                : 0,
            AvgDeleteTimeMicros = totalDeletes > 0 
                ? (Interlocked.Read(ref deleteTicks) / ticksPerMicrosecond / totalDeletes) 
                : 0,
            AvgReadTimeMicros = totalReads > 0 
                ? (Interlocked.Read(ref readTicks) / ticksPerMicrosecond / totalReads) 
                : 0,
            CustomMetrics = new Dictionary<string, object>
            {
                ["EngineType"] = "AppendOnly",
                ["TotalOperations"] = totalOps,
                ["WriteAmplification"] = totalUpdates + totalDeletes > 0 
                    ? (double)(totalInserts + totalUpdates) / totalInserts 
                    : 1.0
            }
        };
    }

    /// <summary>
    /// Gets or creates the file path for a table.
    /// ✅ FIXED: Use .dat extension to match PersistenceConstants.TableFileExtension
    /// This ensures data written by AppendOnly engine can be read by Table.Select()
    /// </summary>
    private string GetTableFilePath(string tableName)
    {
        // PERF (CRUD parity READ slice 3): a capturing lambda in GetOrAdd allocates a closure + delegate on
        // EVERY call (the lambda reads this.databasePath), and this method runs on every point read through
        // Read -> GetTableFilePath. A TryGetValue fast path plus the static state overload allocates only
        // on the first call per table name.
        if (tableFilePaths.TryGetValue(tableName, out var cached))
        {
            return cached;
        }

        return tableFilePaths.GetOrAdd(
            tableName,
            static (name, dbPath) => Path.Combine(dbPath, name + ".dat"),
            databasePath);
    }

    /// <summary>
    /// Compacts a table by removing deleted and stale versions.
    /// Only active rows (positions from the caller's active list) are kept.
    /// </summary>
    /// <param name="tableName">The table to compact.</param>
    /// <param name="activePositions">List of positions for active rows (from primary key index).</param>
    /// <returns>Number of bytes reclaimed.</returns>
    public long CompactTable(string tableName, List<long> activePositions)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        ArgumentNullException.ThrowIfNull(activePositions);
        
        var filePath = GetTableFilePath(tableName);

        // ✅ Buffered append mode: rows appended this session may still be in memory. This method READS
        // the file and then REPLACES it, so the buffer must be on disk first — flushing it afterwards
        // would append the same rows a second time into the rewritten file. (No-op by default.)
        storage.FlushPendingAppends();

        if (!File.Exists(filePath))
        {
            return 0; // No file to compact
        }
        
        var originalSize = new FileInfo(filePath).Length;
        
        // Read entire file
        var allData = storage.ReadBytes(filePath, noEncrypt: false);
        if (allData == null || allData.Length == 0)
        {
            return 0;
        }
        
        // Create set for O(1) lookup
        var activeSet = new HashSet<long>(activePositions);
        
        // Collect active rows
        var activeRows = new List<byte[]>();
        var newPositions = new Dictionary<long, long>(); // old position -> new position
        
        // At-rest files: the ReadBytes buffer above is a decrypted, header-stripped re-pack whose offsets
        // are NOT the file's — so `activeSet` (physical positions, as the indexes store them) could never
        // match the buffer walk below and compaction silently dropped nearly every row. Collect from the
        // records' PHYSICAL offsets instead; the temp file below is brand-new, and Storage encrypts
        // brand-new files, so the compacted file keeps the at-rest format.
        bool encryptedFile = storage.AreRecordsEncrypted(filePath);
        if (encryptedFile)
        {
            CollectActiveRowsFromEncryptedFile(filePath, activeSet, activeRows, newPositions);
        }

        long position = 0;
        long newPosition = 0;
        
        while (!encryptedFile && position < allData.Length)
        {
            if (position + 4 > allData.Length)
                break;
            
            int recordLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(
                allData.AsSpan((int)position, 4));

            if (recordLength < 0)
            {
                // Tombstoned (deleted) record: the prefix stores the negative slot size to skip.
                int slotSize = -recordLength;
                if (slotSize < 4)
                {
                    break;
                }

                position += slotSize;
                continue;
            }

            if (recordLength == 0 || position + 4 + recordLength > allData.Length)
                break;

            // Check if this position is active
            if (activeSet.Contains(position))
            {
                // Extract record data
                var recordData = new byte[recordLength];
                Array.Copy(allData, position + 4, recordData, 0, recordLength);
                activeRows.Add(recordData);
                
                // Track position mapping for index updates
                newPositions[position] = newPosition;
                newPosition += 4 + recordLength; // length prefix + data
            }
            
            position += 4 + recordLength;
        }
        
        // Write compacted data to temp file
        var tempPath = filePath + ".compact.tmp";
        
        try
        {
            // Delete temp file if it exists
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
            
            // Write active rows to temp file
            if (activeRows.Count > 0)
            {
                storage.AppendBytesMultiple(tempPath, activeRows);

                // ✅ Buffered append mode: the swap below moves the temp file into place, so the rows must
                // be on disk first (a buffered append would leave the temp file missing, and the pending
                // rows would later flush into a path that no longer exists).
                storage.FlushPendingAppends();
            }
            else
            {
                // Create empty file
                File.WriteAllBytes(tempPath, Array.Empty<byte>());
            }
            
            // Drop cached handles before the rename: on Windows MoveFileEx refuses to replace a file that is
            // still open, and the old cached handles would keep reading the replaced file (issue #1289).
            storage.InvalidateFileHandles(filePath);

            // Replace original file with compacted file in one rename: a kill before the rename keeps the
            // original file instead of leaving the table without a data file (issue #1289).
            File.Move(tempPath, filePath, overwrite: true);
            
            var newSize = new FileInfo(filePath).Length;
            var bytesReclaimed = originalSize - newSize;
            
            return bytesReclaimed;
        }
        catch
        {
            // Cleanup temp file on error
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* Ignore */ }
            }
            throw;
        }
    }

    /// <summary>
    /// Collects the active records of an at-rest table file for compaction, pairing every decrypted
    /// payload with the PHYSICAL offset of its length prefix (the unit <see cref="IStorage.ReadAllRecords"/>
    /// reports, the unit the indexes store, and the key of the old→new position mapping the caller
    /// applies to those indexes) — and skipping tombstoned slots.
    /// </summary>
    private void CollectActiveRowsFromEncryptedFile(
        string filePath,
        HashSet<long> activeSet,
        List<byte[]> activeRows,
        Dictionary<long, long> newPositions)
    {
        long newPosition = 0;
        foreach (var (recordOffset, recordData) in storage.ReadAllRecords(filePath))
        {
            if (!activeSet.Contains(recordOffset))
            {
                continue;
            }

            activeRows.Add(recordData);
            newPositions[recordOffset] = newPosition;
            newPosition += 4 + recordData.Length; // length prefix + payload
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes resources.
    /// </summary>
    /// <param name="disposing">True if disposing managed resources.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Storage is managed externally, don't dispose it
        }
    }
}
