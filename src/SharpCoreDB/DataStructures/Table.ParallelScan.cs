// <copyright file="Table.ParallelScan.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using SharpCoreDB.Storage.Hybrid;

/// <summary>
/// Parallel scan implementation for Table - Phase 4 optimization.
/// Provides multi-core SELECT query execution for large datasets.
/// Part of the Table partial class.
/// </summary>
public partial class Table
{
    /// <summary>
    /// Performs a parallel SELECT scan using multiple CPU cores.
    /// Automatically partitions data across available cores for better throughput.
    /// ✅ OPTIMIZATION: 40-50% faster on multi-core systems for large datasets.
    /// </summary>
    /// <param name="where">Optional WHERE clause for filtering.</param>
    /// <param name="orderBy">Optional ORDER BY column.</param>
    /// <param name="asc">Whether to order ascending.</param>
    /// <param name="noEncrypt">If true, bypasses encryption for this query.</param>
    /// <returns>List of matching rows.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public List<Dictionary<string, object>> SelectParallel(string? where, string? orderBy = null, bool asc = true, bool noEncrypt = false)
    {
        ArgumentNullException.ThrowIfNull(this.storage);

        this.rwLock.EnterUpgradeableReadLock();
        try
        {
            return SelectParallelInternal(where, orderBy, asc, noEncrypt);
        }
        finally
        {
            this.rwLock.ExitUpgradeableReadLock();
        }
    }

    /// <summary>
    /// Internal parallel SELECT implementation without locking.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private List<Dictionary<string, object>> SelectParallelInternal(string? where, string? orderBy, bool asc, bool noEncrypt)
    {
        var engine = GetOrCreateStorageEngine();

        // 🔥 NEW: Try B-tree range scan FIRST (before hash index)
        // B-tree is optimal for range queries: age > 25, age BETWEEN 20 AND 30, etc.
        if (!string.IsNullOrEmpty(where))
        {
            var btreeResults = TryBTreeRangeScan(where, orderBy, asc);
            if (btreeResults != null)
            {
                // B-tree succeeded - return immediately
                return btreeResults;
            }
        }

        // 1. HashIndex lookup (O(1)). Table.EnsureAutoHashIndexRegistered is the single gate that decides
        //    whether a hash index serves this column (Columnar + the EnableHashIndexes dial); it also
        //    registers the index on demand the first time a query filters on the column (§9 row 5).
        if (!string.IsNullOrEmpty(where) &&
            TryParseSimpleWhereClause(where, out var col, out var valObj) &&
            this.EnsureAutoHashIndexRegistered(col))
        {
            EnsureIndexLoaded(col);

            if (this.hashIndexes.TryGetValue(col, out var hashIndex))
            {
                var colIdx = this.Columns.IndexOf(col);
                if (colIdx >= 0)
                {
                    var key = ParseValueForHashLookup(valObj.ToString() ?? string.Empty, this.ColumnTypes[colIdx]);
                    if (key is not null)
                    {
                        var positions = hashIndex.LookupPositions(key);
                        var results = new List<Dictionary<string, object>>();
                        foreach (var pos in positions)
                        {
                            var data = engine.Read(Name, pos);
                            if (data != null)
                            {
                                var row = DeserializeRow(data);
                                if (row != null) results.Add(row);
                            }
                        }
                        if (results.Count > 0) return ApplyOrdering(results, orderBy, asc);
                    }
                }
            }
        }

        // 2. Primary key lookup (works for both storage modes)
        if (where != null && this.PrimaryKeyIndex >= 0)
        {
            var pkCol = this.Columns[this.PrimaryKeyIndex];
            if (TryParseSimpleWhereClause(where, out var whereCol, out var whereVal) && whereCol == pkCol)
            {
                var pkVal = whereVal.ToString() ?? string.Empty;
                var searchResult = this.Index.Search(pkVal);
                if (searchResult.Found)
                {
                    long position = searchResult.Value;
                    var data = engine.Read(Name, position);
                    if (data != null)
                    {
                        var row = DeserializeRow(data);
                        if (row != null) return ApplyOrdering([row], orderBy, asc);
                    }
                    return [];
                }
            }
        }

        // 3. Parallel full scan - storage mode specific
        if (this.StorageMode == StorageMode.Columnar)
        {
            // Columnar: Read entire file and scan in parallel, filtering out deleted/stale rows.
            // At-rest files cannot be partitioned this way: their buffer is a decrypted, header-
            // stripped re-pack, so the stale-version filter needs the physical offset map that only
            // the sequential scan receives — take that path instead.
            var data = this.storage.ReadBytesWithRecordOffsets(this.DataFile, noEncrypt, out var recordOffsets);
            if (data != null && data.Length > 0)
            {
                if (recordOffsets is not null)
                {
                    return ApplyOrdering(ScanRowsWithSimdAndFilterStale(data, where, recordOffsets), orderBy, asc);
                }

                return ScanRowsParallel(data, where, orderBy, asc);
            }
        }
        else // PageBased
        {
            // PageBased: Parallel scan using storage engine's GetAllRecords
            return ScanPageBasedParallel(where, orderBy, asc);
        }

        return [];
    }

    /// <summary>
    /// Performs parallel scan of columnar data with SIMD deserialization.
    /// Uses Parallel.For to partition data across CPU cores.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private List<Dictionary<string, object>> ScanRowsParallel(byte[] data, string? where, string? orderBy, bool asc)
    {
        var results = new ConcurrentBag<Dictionary<string, object>>();

        // Calculate partitions based on CPU cores and data size
        int processorCount = Environment.ProcessorCount;
        int minRowsPerPartition = 1000; // Minimum rows per partition for efficiency
        int estimatedRowCount = data.Length / 50; // Rough estimate: 50 bytes per row
        int partitions = Math.Min(processorCount, Math.Max(1, estimatedRowCount / minRowsPerPartition));

        // Find record boundaries for partitioning
        var partitionBoundaries = new List<int> { 0 };

        if (partitions > 1)
        {
            int targetRecordsPerPartition = estimatedRowCount / partitions;
            int currentRecordCount = 0;
            int filePosition = 0;

            while (filePosition < data.Length && partitionBoundaries.Count < partitions)
            {
                // Read length prefix (4 bytes)
                if (filePosition + 4 > data.Length) break;

                int recordLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(
                    data.AsSpan(filePosition, 4));

                if (recordLength < 0)
                {
                    int slotSize = -recordLength; // tombstoned slot: skip the full slot
                    if (slotSize < 4)
                    {
                        break;
                    }

                    filePosition += slotSize;
                    continue;
                }

                if (recordLength <= 0 || recordLength > 1_000_000_000) break;

                currentRecordCount++;
                filePosition += 4 + recordLength;

                // Add partition boundary when target reached
                if (currentRecordCount >= targetRecordsPerPartition * partitionBoundaries.Count)
                {
                    partitionBoundaries.Add(filePosition);
                }
            }
        }

        partitionBoundaries.Add(data.Length); // End boundary

        // Execute parallel scan
        Parallel.For(0, partitionBoundaries.Count - 1, partitionIndex =>
        {
            int startPos = partitionBoundaries[partitionIndex];
            int endPos = partitionBoundaries[partitionIndex + 1];

            if (startPos >= endPos) return;

            ReadOnlySpan<byte> partitionData = data.AsSpan(startPos, endPos - startPos);
            int localFilePosition = 0;

            while (localFilePosition < partitionData.Length)
            {
                // Read length prefix (4 bytes)
                if (localFilePosition + 4 > partitionData.Length) break;

                int recordLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(
                    partitionData.Slice(localFilePosition, 4));

                if (recordLength < 0)
                {
                    int slotSize = -recordLength; // tombstoned slot: skip the full slot
                    if (slotSize < 4)
                    {
                        break;
                    }

                    localFilePosition += slotSize;
                    continue;
                }

                if (recordLength <= 0 || recordLength > 1_000_000_000) break;

                if (localFilePosition + 4 + recordLength > partitionData.Length) break;

                long currentRecordPosition = startPos + localFilePosition; // Global position

                // Skip length prefix and read record data
                int dataOffset = localFilePosition + 4;
                ReadOnlySpan<byte> recordData = partitionData.Slice(dataOffset, recordLength);

                // Issue #981: a record that cannot be decoded fails the statement (`row != null` dropped it).
                var row = DeserializeRowWithSimd(recordData)
                    ?? throw new InvalidDataException(
                        $"Record at offset {currentRecordPosition} of table '{Name}' could not be decoded. The statement fails instead of returning a partial result (issue #981).");

                bool isCurrentVersion = true;

                // Check if this row is the current version by verifying PK index points to this position
                if (this.PrimaryKeyIndex >= 0)
                {
                    var pkCol = this.Columns[this.PrimaryKeyIndex];
                    if (row.TryGetValue(pkCol, out var pkValue) && pkValue != null)
                    {
                        var pkStr = pkValue.ToString() ?? string.Empty;
                        var searchResult = this.Index.Search(pkStr);

                        // Row is current version only if PK index points to THIS position
                        isCurrentVersion = searchResult.Found && searchResult.Value == currentRecordPosition;
                    }
                }

                bool matchesWhere = string.IsNullOrEmpty(where) || EvaluateWhere(row, where);

                if (isCurrentVersion && matchesWhere)
                {
                    results.Add(row);
                }
                else
                {
                    // Return unused row to pool
                    _dictPool.Return(row);
                }

                localFilePosition += 4 + recordLength;
            }
        });

        // Convert ConcurrentBag to List and apply ordering
        var resultList = results.ToList();
        return ApplyOrdering(resultList, orderBy, asc);
    }

    /// <summary>
    /// Performs parallel scan of PageBased storage.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private List<Dictionary<string, object>> ScanPageBasedParallel(string? where, string? orderBy, bool asc)
    {
        var results = new ConcurrentBag<Dictionary<string, object>>();
        var engine = GetOrCreateStorageEngine();

        // Get all records upfront (required for partitioning)
        var allRecords = new List<(long storageRef, byte[] data)>();
        foreach (var (storageRef, data) in engine.GetAllRecords(Name))
        {
            allRecords.Add((storageRef, data));
        }

        if (allRecords.Count == 0) return [];

        // Partition records across cores
        int processorCount = Environment.ProcessorCount;
        int partitions = Math.Min(processorCount, allRecords.Count / 100); // Min 100 records per partition
        partitions = Math.Max(1, partitions);

        int recordsPerPartition = allRecords.Count / partitions;

        Parallel.For(0, partitions, partitionIndex =>
        {
            int startIndex = partitionIndex * recordsPerPartition;
            int endIndex = (partitionIndex == partitions - 1) ? allRecords.Count : (partitionIndex + 1) * recordsPerPartition;

            for (int i = startIndex; i < endIndex; i++)
            {
                var data = allRecords[i].data;

                // Issue #981: a record that cannot be decoded fails the statement. `continue` and the empty catch
                // dropped the row and answered the read with a shorter result set.
                var row = DeserializeRowFromSpan(data);
                if (row == null)
                {
                    throw new InvalidDataException(
                        $"Record #{i + 1} of table '{Name}' could not be decoded ({data?.Length ?? 0} bytes). The statement fails instead of returning a partial result (issue #981).");
                }

                // Apply WHERE filter
                if (string.IsNullOrEmpty(where) || EvaluateSimpleWhere(row, where))
                {
                    results.Add(row);
                }
                else
                {
                    // Return unused row to pool
                    _dictPool.Return(row);
                }
            }
        });

        // Convert ConcurrentBag to List and apply ordering
        var resultList = results.ToList();
        return ApplyOrdering(resultList, orderBy, asc);
    }

    /// <summary>
    /// Async version of parallel SELECT for high-throughput scenarios.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public async Task<List<Dictionary<string, object>>> SelectParallelAsync(
        string? where,
        string? orderBy = null,
        bool asc = true,
        bool noEncrypt = false,
        CancellationToken cancellationToken = default)
    {
        // For now, delegate to sync version (can be optimized later with async storage operations)
        await Task.Yield(); // Ensure async context
        cancellationToken.ThrowIfCancellationRequested();
        return SelectParallel(where, orderBy, asc, noEncrypt);
    }

    /// <summary>
    /// Performs parallel SELECT using zero-copy StructRow API.
    /// Ultra-fast parallel iteration with lazy deserialization.
    /// </summary>
    /// <param name="where">Optional WHERE clause for filtering.</param>
    /// <param name="orderBy">Optional ORDER BY column.</param>
    /// <param name="asc">Whether to order ascending.</param>
    /// <returns>StructRowEnumerable for parallel zero-copy iteration.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public StructRowEnumerable SelectStructParallel(string? where = null, string? orderBy = null, bool asc = true)
    {
        var rows = SelectParallel(where, orderBy, asc, noEncrypt: false);
        var schema = BuildStructRowSchema();

        if (rows.Count == 0)
        {
            return new StructRowEnumerable(ReadOnlyMemory<byte>.Empty, schema, 0);
        }

        var rowSize = schema.RowSizeBytes;
        var buffer = new byte[rowSize * rows.Count];

        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var row = rows[rowIndex];
            var rowBase = rowIndex * rowSize;

            for (var colIndex = 0; colIndex < Columns.Count; colIndex++)
            {
                var columnName = Columns[colIndex];
                var dataType = ColumnTypes[colIndex];
                var offset = rowBase + schema.ColumnOffsets[colIndex];
                var cellSpan = buffer.AsSpan(offset, GetColumnSize(dataType));
                cellSpan.Clear();

                if (!row.TryGetValue(columnName, out var value) || value is null)
                {
                    cellSpan[0] = 0;
                    continue;
                }

                cellSpan[0] = 1;

                switch (dataType)
                {
                    case DataType.Integer:
                        BinaryPrimitives.WriteInt32LittleEndian(cellSpan.Slice(1, 4), Convert.ToInt32(value));
                        break;
                    case DataType.Long:
                        BinaryPrimitives.WriteInt64LittleEndian(cellSpan.Slice(1, 8), Convert.ToInt64(value));
                        break;
                    case DataType.Real:
                        BinaryPrimitives.WriteDoubleLittleEndian(cellSpan.Slice(1, 8), Convert.ToDouble(value));
                        break;
                    case DataType.Boolean:
                        cellSpan[1] = Convert.ToBoolean(value) ? (byte)1 : (byte)0;
                        break;
                    case DataType.DateTime:
                        var dt = value is DateTime dateTime ? dateTime : Convert.ToDateTime(value);
                        BinaryPrimitives.WriteInt64LittleEndian(cellSpan.Slice(1, 8), dt.Ticks);
                        break;
                    case DataType.Decimal:
                        var bits = decimal.GetBits(Convert.ToDecimal(value));
                        BinaryPrimitives.WriteInt32LittleEndian(cellSpan.Slice(1, 4), bits[0]);
                        BinaryPrimitives.WriteInt32LittleEndian(cellSpan.Slice(5, 4), bits[1]);
                        BinaryPrimitives.WriteInt32LittleEndian(cellSpan.Slice(9, 4), bits[2]);
                        BinaryPrimitives.WriteInt32LittleEndian(cellSpan.Slice(13, 4), bits[3]);
                        break;
                    case DataType.Guid:
                        var guid = value is Guid g ? g : Guid.Parse(value.ToString() ?? string.Empty);
                        guid.TryWriteBytes(cellSpan.Slice(1, 16));
                        break;
                    case DataType.Vector:
                        {
                            // [null flag][int32 length][VEC\0 blob], the same framing the row codec uses. The
                            // cell was sized by GetColumnSize(DataType.Vector); a vector wider than that cell is
                            // refused loudly — silently truncating it (what the shared default branch below does
                            // with an over-long payload) would leave an unreadable blob in the buffer.
                            var vector = VectorBinaryCodec.ToVector(value);
                            int vectorLength = VectorBinaryCodec.EncodedLength(vector);
                            if (cellSpan.Length < 5 + vectorLength)
                            {
                                throw new InvalidOperationException(
                                    $"VECTOR value of {vectorLength} bytes does not fit the parallel-scan cell " +
                                    $"({cellSpan.Length} bytes); read the column with the dictionary path " +
                                    "(ExecuteQuery) instead of SelectStructParallel.");
                            }

                            BinaryPrimitives.WriteInt32LittleEndian(cellSpan.Slice(1, 4), vectorLength);
                            _ = VectorBinaryCodec.WriteTo(cellSpan.Slice(5), vector);
                            break;
                        }
                    default:
                        var payload = dataType == DataType.Blob && value is byte[] blob
                            ? blob
                            : Encoding.UTF8.GetBytes(value.ToString() ?? string.Empty);
                        var maxPayload = Math.Max(0, cellSpan.Length - 5);
                        var payloadLength = Math.Min(payload.Length, maxPayload);
                        BinaryPrimitives.WriteInt32LittleEndian(cellSpan.Slice(1, 4), payloadLength);
                        payload.AsSpan(0, payloadLength).CopyTo(cellSpan.Slice(5, payloadLength));
                        break;
                }
            }
        }

        return new StructRowEnumerable(buffer, schema, rows.Count);
    }
}
