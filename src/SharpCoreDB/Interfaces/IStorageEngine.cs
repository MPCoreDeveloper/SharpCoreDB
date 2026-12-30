// <copyright file="IStorageEngine.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Interfaces;

/// <summary>
/// Interface for storage engines that handle low-level data persistence.
/// Provides abstraction over different storage strategies (append-only, page-based, columnar).
/// </summary>
public interface IStorageEngine : IDisposable
{
    /// <summary>
    /// Gets the storage engine type.
    /// </summary>
    StorageEngineType EngineType { get; }

    /// <summary>
    /// Inserts a new record and returns the storage location reference.
    /// </summary>
    /// <param name="tableName">Name of the table.</param>
    /// <param name="data">Record data to insert.</param>
    /// <returns>Storage reference that can be used for retrieval.</returns>
    long Insert(string tableName, byte[] data);

    /// <summary>
    /// Inserts multiple records in a batch operation.
    /// </summary>
    /// <param name="tableName">Name of the table.</param>
    /// <param name="dataBlocks">List of records to insert.</param>
    /// <returns>Array of storage references.</returns>
    long[] InsertBatch(string tableName, List<byte[]> dataBlocks);

    /// <summary>
    /// Updates an existing record at the specified storage reference.
    /// </summary>
    /// <param name="tableName">Name of the table.</param>
    /// <param name="storageReference">Storage location of the record.</param>
    /// <param name="newData">New record data.</param>
    /// <returns>
    /// The record's storage reference after the update. When the update is in-place this is
    /// the same as <paramref name="storageReference"/>; when the engine relocated the record
    /// (e.g. the new data no longer fit), the returned reference differs and callers must
    /// re-point indexes to it.
    /// </returns>
    long Update(string tableName, long storageReference, byte[] newData);

    /// <summary>
    /// Attempts to overwrite a record in place at the given storage reference — no relocation,
    /// no new version, so the reference and every index entry stay valid. Returns true when the
    /// write succeeded in place; false when the new record does not fit the existing slot (or the
    /// engine does not support in-place updates), in which case callers must fall back to
    /// <see cref="Update"/>.
    /// </summary>
    bool TryUpdateInPlace(string tableName, long storageReference, byte[] newData);

    /// <summary>
    /// Same contract as <see cref="TryUpdateInPlace"/> for the common case where the caller has
    /// already read the existing record and guarantees <paramref name="newData"/> has the exact same
    /// byte length as the stored payload (e.g. an in-place field patch built from the existing row).
    /// Engines that can use the guarantee skip the extra length-prefix read; the default routes to
    /// <see cref="TryUpdateInPlace"/> so existing implementations keep working unchanged.
    /// </summary>
    bool TryUpdateInPlaceSameLength(string tableName, long storageReference, byte[] newData) =>
        TryUpdateInPlace(tableName, storageReference, newData);

    /// <summary>
    /// Seals one same-length in-place update payload for the table's data file exactly as
    /// <see cref="TryUpdateInPlaceSameLength"/> would before storing it, so a batch caller can seal its rows on
    /// worker threads (AES stays parallel) and hand them to <see cref="TryUpdateInPlaceSameLengthBatch"/>. The
    /// default returns the payload unchanged and only pairs with a batch method that returns false. Added
    /// 2026-12-17 (CRUD parity plan phase 1, cut 3).
    /// </summary>
    /// <param name="tableName">The table whose data file decides the encryption posture.</param>
    /// <param name="payload">The plaintext record payload.</param>
    byte[] SealInPlaceUpdatePayload(string tableName, byte[] payload) => payload;

    /// <summary>
    /// Span sibling of <see cref="SealInPlaceUpdatePayload(string, byte[])"/> (spec 019 T019): seals a
    /// plaintext slice of the batch-wide scratch directly into a fresh owned ciphertext array. Always returns
    /// a fresh array; the default copies the span and delegates to the array overload.
    /// </summary>
    /// <param name="tableName">The table whose data file decides the encryption posture.</param>
    /// <param name="payload">The plaintext record payload.</param>
    byte[] SealInPlaceUpdatePayload(string tableName, ReadOnlySpan<byte> payload) =>
        SealInPlaceUpdatePayload(tableName, payload.ToArray());

    /// <summary>
    /// Batch sibling of <see cref="TryUpdateInPlaceSameLength"/>: buffers (or writes, outside a transaction) a
    /// set of same-length in-place updates whose payloads were sealed with
    /// <see cref="SealInPlaceUpdatePayload"/> under ONE storage lock for the whole batch instead of one per
    /// record (CRUD parity plan phase 1, cut 3 — the measured appendLock hold tail of the contiguous UPDATE
    /// fast path). Returns false when the engine cannot take a batch (the default) or the storage rejects the
    /// set; nothing is written in that case, so the caller falls back to the per-row method.
    /// </summary>
    /// <param name="tableName">The table to update.</param>
    /// <param name="storageReferences">The record storage references, in batch order.</param>
    /// <param name="sealedRecords">The sealed payloads, aligned with <paramref name="storageReferences"/>.</param>
    bool TryUpdateInPlaceSameLengthBatch(string tableName, long[] storageReferences, byte[][] sealedRecords) => false;

    /// <summary>
    /// Deletes a record at the specified storage reference.
    /// </summary>
    /// <param name="tableName">Name of the table.</param>
    /// <param name="storageReference">Storage location of the record.</param>
    void Delete(string tableName, long storageReference);

    /// <summary>
    /// Reads a record from the specified storage reference.
    /// </summary>
    /// <param name="tableName">Name of the table.</param>
    /// <param name="storageReference">Storage location of the record.</param>
    /// <returns>The record data, or null if not found or deleted.</returns>
    byte[]? Read(string tableName, long storageReference);

    /// <summary>
    /// Gets all records for a table (for full table scans).
    /// Returns an enumerable of (storageReference, data) tuples.
    /// This allows SELECT to iterate all rows without creating duplicate PageManager instances.
    /// </summary>
    /// <param name="tableName">Name of the table to scan.</param>
    /// <returns>Enumerable of (storage reference, record data) for all active records in the table.</returns>
    IEnumerable<(long storageReference, byte[] data)> GetAllRecords(string tableName);

    /// <summary>
    /// Begins a transaction for batched operations.
    /// </summary>
    void BeginTransaction();

    /// <summary>
    /// Commits the current transaction.
    /// </summary>
    /// <returns>Task representing the commit operation.</returns>
    Task CommitAsync();

    /// <summary>
    /// Rolls back the current transaction.
    /// </summary>
    void Rollback();

    /// <summary>
    /// Gets whether currently in a transaction.
    /// </summary>
    bool IsInTransaction { get; }

    /// <summary>
    /// Flushes any buffered data to disk without committing transaction.
    /// </summary>
    void Flush();

    /// <summary>
    /// Gets whether the storage engine supports delta-updates (Phase 3.3).
    /// </summary>
    bool SupportsDeltaUpdates { get; }

    /// <summary>
    /// Gets performance metrics for this storage engine.
    /// </summary>
    /// <returns>Performance metrics.</returns>
    StorageEngineMetrics GetMetrics();
}

/// <summary>
/// Types of storage engines available.
/// ✅ Supports Auto for intelligent workload-based selection!
/// </summary>
public enum StorageEngineType
{
    /// <summary>Append-only storage with sequential writes.</summary>
    AppendOnly = 0,

    /// <summary>
    /// Page-based storage with in-place updates.
    /// ✅ Optimized with O(1) free list, LRU cache (10.5x faster), async flushing (3-5x fewer I/O).
    /// Best for: OLTP workloads, random updates, databases >10K records.
    /// </summary>
    PageBased = 1,

    /// <summary>
    /// Columnar storage for analytical workloads.
    /// Best for: Heavy aggregations (GROUP BY, SUM, AVG), scans, read-heavy queries.
    /// Performance: 5-10x faster SELECT with column pruning.
    /// </summary>
    Columnar = 2,

    /// <summary>
    /// Auto-select storage engine based on DatabaseConfig.WorkloadHint.
    /// - WorkloadHint.Analytics/ReadHeavy → Columnar
    /// - WorkloadHint.WriteHeavy/General → PageBased
    /// The optimal storage engine is chosen at database creation time.
    /// </summary>
    Auto = 99
}

/// <summary>
/// Performance metrics for a storage engine.
/// </summary>
public record StorageEngineMetrics
{
    /// <summary>Gets or initializes total number of inserts.</summary>
    public long TotalInserts { get; init; }

    /// <summary>Gets or initializes total number of updates.</summary>
    public long TotalUpdates { get; init; }

    /// <summary>Gets or initializes total number of deletes.</summary>
    public long TotalDeletes { get; init; }

    /// <summary>Gets or initializes total number of reads.</summary>
    public long TotalReads { get; init; }

    /// <summary>Gets or initializes total bytes written.</summary>
    public long BytesWritten { get; init; }

    /// <summary>Gets or initializes total bytes read.</summary>
    public long BytesRead { get; init; }

    /// <summary>Gets or initializes average insert time in microseconds.</summary>
    public double AvgInsertTimeMicros { get; init; }

    /// <summary>Gets or initializes average update time in microseconds.</summary>
    public double AvgUpdateTimeMicros { get; init; }

    /// <summary>Gets or initializes average delete time in microseconds.</summary>
    public double AvgDeleteTimeMicros { get; init; }

    /// <summary>Gets or initializes average read time in microseconds.</summary>
    public double AvgReadTimeMicros { get; init; }
    
    /// <summary>Gets or initializes total delta updates (Phase 3.3).</summary>
    public long TotalDeltaUpdates { get; init; }
    
    /// <summary>Gets or initializes total bytes saved by delta encoding.</summary>
    public long BytesSavedByDeltas { get; init; }
    
    /// <summary>Gets or initializes average delta compression ratio (0-1).</summary>
    public double AvgDeltaCompressionRatio { get; init; }

    /// <summary>Gets or initializes custom engine-specific metrics.</summary>
    public Dictionary<string, object>? CustomMetrics { get; init; }
}
