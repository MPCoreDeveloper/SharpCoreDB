namespace SharpCoreDB.DataStructures;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using SharpCoreDB.Services;

/// <summary>
/// Query scanning methods for Table - SIMD-accelerated row scanning.
/// </summary>
public partial class Table
{
    /// <summary>
    /// SIMD-accelerated row scanning for full table scans.
    /// FIXED: Now correctly handles length-prefixed records written by AppendBytes.
    /// Previously used legacy BinaryReader which didn't handle length prefixes.
    /// ✅ OPTIMIZED: Early WHERE predicate push-down skips full deserialization for non-matching rows.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private List<Dictionary<string, object>> ScanRowsWithSimd(byte[] data, string? where)
    {
        var results = new List<Dictionary<string, object>>();

        // ✅ PERF: Pre-parse a simple "col = 'val'" WHERE once so non-matching records
        // are skipped without deserializing unused columns. Only for STRING columns with
        // Binary collation — other collations require collation-aware EvaluateWhere.
        int earlyWhereColIdx = -1;
        string? earlyWhereValue = null;
        if (!string.IsNullOrEmpty(where) &&
            TryParseSimpleWhereClause(where, out var ewCol, out var ewValObj) &&
            ewValObj is string ewStr)
        {
            int idx = this.Columns.IndexOf(ewCol);
            if (idx >= 0 && idx < this.ColumnTypes.Count && this.ColumnTypes[idx] == DataType.String)
            {
                var collation = idx < this.ColumnCollations.Count
                    ? this.ColumnCollations[idx]
                    : CollationType.Binary;

                if (collation == CollationType.Binary)
                {
                    earlyWhereColIdx = idx;
                    earlyWhereValue = ewStr;
                }
            }
        }

        // Spec 019 T023 (#1136): compile the WHERE once per scan instead of re-tokenising/re-parsing it for every
        // decoded row. Conditions touching a declared collation or outside the compiled subset fall back to the
        // table's shared evaluator per row (only computed/collated shapes pay the legacy cost).
        Func<Dictionary<string, object>, bool> rowPredicate;
        if (string.IsNullOrEmpty(where))
        {
            rowPredicate = static _ => true;
        }
        else if (!TryCompileDictionaryWhere(where, out rowPredicate))
        {
            var predicateText = where;
            rowPredicate = row => EvaluateWhere(row, predicateText);
        }

        // CRITICAL FIX: Use same length-prefixed reading logic as ReadRowAtPosition
        // Storage.AppendBytes writes: [4-byte length][data]
        // So we need to read length prefix, then data, then repeat
        
        int filePosition = 0;
        ReadOnlySpan<byte> dataSpan = data.AsSpan();
        
        while (filePosition < dataSpan.Length)
        {
            // Read length prefix (4 bytes)
            if (filePosition + 4 > dataSpan.Length)
            {
                // Not enough bytes for length prefix - end of file
                break;
            }
            
            // ✅ C# 15: Range operator - extract length prefix span first
            var lengthSpan = dataSpan[filePosition..(filePosition + 4)];
            int recordLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(lengthSpan);

            if (recordLength < 0)
            {
                // Tombstoned (deleted) record: the prefix stores the negative slot size to skip.
                int slotSize = -recordLength;
                if (slotSize < 4)
                {
                    break;
                }

                filePosition += slotSize;
                continue;
            }

            // Sanity check: record length must be reasonable
            const int MaxRecordSize = 1_000_000_000; // 1 GB max per record
            if (recordLength > MaxRecordSize)
            {
                break;
            }
            
            if (recordLength == 0)
            {
                // Empty record (all NULL fields) - skip length prefix and continue
                filePosition += 4;
                continue;
            }
            
            // Check if we have enough data for the record
            if (filePosition + 4 + recordLength > dataSpan.Length)
            {
                // Incomplete record - end of file
                break;
            }
            
            // ✅ C# 15: Range operator for record data extraction
            int dataOffset = filePosition + 4;
            ReadOnlySpan<byte> recordData = dataSpan[dataOffset..(dataOffset + recordLength)];

            // ✅ PERF: Early WHERE check — read only columns 0..whereColIdx, then check predicate
            // before allocating a Dictionary. Saves ~4 column reads for non-matching rows.
            if (earlyWhereColIdx >= 0 && earlyWhereValue != null)
            {
                bool earlyMismatch = false;
                int checkOffset = 0;
                for (int ci = 0; ci <= earlyWhereColIdx && checkOffset < recordData.Length; ci++)
                {
                    int bytesRead;
                    object? val;
                    try
                    {
                        val = ReadTypedValueFromSpan(recordData[checkOffset..], this.ColumnTypes[ci], out bytesRead);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // Issue #981: an unreadable record fails the statement. Marking it as "does not match the
                        // early WHERE" dropped it from the result with no error.
                        throw new InvalidDataException(
                            $"Record at offset {filePosition} of table '{Name}' could not be decoded ({ex.Message}). The statement fails instead of returning a partial result (issue #981).",
                            ex);
                    }

                    checkOffset += bytesRead;
                    if (ci == earlyWhereColIdx)
                    {
                        var vs = val == DBNull.Value ? null : val?.ToString();
                        if (!string.Equals(vs, earlyWhereValue, StringComparison.Ordinal))
                            earlyMismatch = true;
                    }
                }

                if (earlyMismatch)
                {
                    filePosition += 4 + recordLength;
                    continue;
                }
            }

            // Parse the record into a row (only for WHERE-matching or no-simple-WHERE records)
            var row = new Dictionary<string, object>();
            int offset = 0;

            for (int i = 0; i < this.Columns.Count; i++)
            {
                try
                {
                    // ✅ C# 15: Range operator for typed value parsing
                    var value = ReadTypedValueFromSpan(recordData[offset..], this.ColumnTypes[i], out int bytesRead);
                    row[this.Columns[i]] = value;
                    offset += bytesRead;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Issue #981: an unreadable record fails the statement — `valid = false` dropped the row from the
                    // result with no error.
                    throw new InvalidDataException(
                        $"Record at offset {filePosition} of table '{Name}' could not be decoded ({ex.Message}). The statement fails instead of returning a partial result (issue #981).",
                        ex);
                }
            }

            // Add row to results if it matches the WHERE clause (compiled once above)
            if (rowPredicate(row))
            {
                results.Add(row);
            }
            
            // Move to next record (skip length prefix + data)
            filePosition += 4 + recordLength;
        }
        
        return results;
    }

    /// <summary>
    /// Compares two rows for equality using SIMD-accelerated byte comparison.
    /// Used for duplicate detection and WHERE clause evaluation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool CompareRows(Dictionary<string, object> row1, Dictionary<string, object> row2)
    {
        if (row1.Count != row2.Count)
            return false;

        foreach (var kvp in row1)
        {
            if (!row2.TryGetValue(kvp.Key, out var value2))
                return false;

            // SIMD: Use vectorized comparison for byte arrays
            if (kvp.Value is byte[] bytes1 && value2 is byte[] bytes2)
            {
                if (!SimdHelper.SequenceEqual(bytes1, bytes2))
                    return false;
            }
            else if (!Equals(kvp.Value, value2))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Searches for a pattern in serialized row data using SIMD acceleration.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int FindPatternInRowData(ReadOnlySpan<byte> rowData, byte pattern)
    {
        return SimdHelper.IndexOf(rowData, pattern);
    }

    /// <summary>
    /// Evaluates <paramref name="where"/> against a row with this table's WHERE semantics — the evaluator
    /// <c>ExecuteQuery</c> uses. <c>Database.ExecuteQueryFast</c> calls it for its StructRow scan.
    /// </summary>
    internal bool MatchesWhere(Dictionary<string, object> row, string? where) => EvaluateWhere(row, where);

    /// <summary>Compiles a WHERE clause once per scan into a StructRow predicate (T023).</summary>
    internal bool TryCompileStructWhere(
        string? where,
        Dictionary<string, int> columnIndexMap,
        out Func<StructRow, bool> predicate) =>
        WhereEvaluator.TryCompileStructPredicate(where, columnIndexMap, out predicate);

    /// <summary>Compiles a WHERE clause once per scan into a dictionary-row predicate (T023).</summary>
    internal bool TryCompileDictionaryWhere(string? where, out Func<Dictionary<string, object>, bool> predicate) =>
        WhereEvaluator.TryCompileDictionaryPredicate(where, out predicate);

    /// <summary>
    /// Public predicate evaluator for the server-side read-through overlay (issue #613): evaluates
    /// <paramref name="where"/> against <paramref name="row"/> with the same semantics as <c>ExecuteQuery</c>.
    /// </summary>
    /// <param name="row">The candidate row (column name → value).</param>
    /// <param name="where">The SQL WHERE clause, or <c>null</c>/empty to match every row.</param>
    /// <returns><c>true</c> when the row satisfies the predicate.</returns>
    public bool MatchesPredicate(Dictionary<string, object> row, string? where) => EvaluateWhere(row, where);

    /// <summary>
    /// Evaluates <paramref name="where"/> against <paramref name="row"/>: the shared <c>SqlWhereEvaluator</c> that
    /// the multi-writer table calls too, so a predicate means the same in either layout (phase 2b-2 slice 7).
    /// </summary>
    private bool EvaluateWhere(Dictionary<string, object> row, string? where) => WhereEvaluator.Matches(row, where);

    /// <summary>The shared WHERE evaluator over this table's own schema (column order, collations, locales).</summary>
    private SqlWhereEvaluator WhereEvaluator =>
        _whereEvaluator ??= new SqlWhereEvaluator(() => Columns, () => ColumnCollations, () => ColumnLocaleNames);

    private SqlWhereEvaluator? _whereEvaluator;

}
