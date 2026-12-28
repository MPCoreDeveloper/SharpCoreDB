// <copyright file="Database.Batch.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

// ✅ RELOCATED: Moved from root to Database/Execution/
// Original: SharpCoreDB/Database.Batch.cs
// New: SharpCoreDB/Database/Execution/Database.Batch.cs
// Date: December 2025

namespace SharpCoreDB;

using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;

/// <summary>
/// Database implementation - Batch operations partial class.
/// CRITICAL PERFORMANCE: 680x improvement for bulk inserts!
/// 
/// Location: Database/Execution/Database.Batch.cs
/// Purpose: Batch SQL execution, bulk insert optimization
/// Features: INSERT statement batching, StreamingRowEncoder, transaction grouping
/// Performance: 10K inserts in &lt;50ms with optimized path
/// ✅ PHASE 2: Added SQL-free InsertBatch API for 40% faster inserts
/// ✅ PHASE 3: Added PreparedInsertStatement caching for identical schema reuse
/// </summary>
public partial class Database
{
    /// <summary>
    /// v2: Pre-compiled regex for batch UPDATE statement parsing.
    /// Previously a per-statement Regex cache lookup/creation was incurred for every statement.
    /// </summary>
    private static readonly Regex BatchUpdateRegex = new(
        @"UPDATE\s+(\w+)\s+SET\s+(.*?)\s+WHERE\s+(.*)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// v2: Pre-compiled regex for batch DELETE statement parsing.
    /// </summary>
    private static readonly Regex BatchDeleteRegex = new(
        @"DELETE\s+FROM\s+(\w+)\s+WHERE\s+(.*)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    #region Phase 3: Prepared Insert Statement Cache
    
    /// <summary>
    /// ✅ PHASE 3: Cache for prepared INSERT statements.
    /// Key: schema signature (tableName + columns), Value: prepared parser
    /// </summary>
    private readonly ConcurrentDictionary<string, PreparedInsertStatement> _insertStatementCache = new();

    /// <summary>
    /// ✅ PHASE 3: Prepared INSERT statement for fast repeated inserts.
    /// Caches table metadata and column indices to avoid repeated lookups.
    /// ✅ FIX: Thread-safe defensive copies prevent concurrent modification issues.
    /// </summary>
    public sealed class PreparedInsertStatement
    {
        /// <summary>Gets the table name.</summary>
        public string TableName { get; }
        
        /// <summary>Gets the column names (defensive copy).</summary>
        public List<string> Columns { get; }
        
        /// <summary>Gets the column types (defensive copy).</summary>
        public List<DataType> ColumnTypes { get; }
        
        /// <summary>Gets the column index map for O(1) lookups.</summary>
        public Dictionary<string, int> ColumnIndexMap { get; }
        
        /// <summary>Gets the schema key for cache lookup.</summary>
        public string SchemaKey { get; }
        
        internal PreparedInsertStatement(string tableName, List<string> columns, List<DataType> columnTypes)
        {
            TableName = tableName;
            
            // ✅ FIX: Make defensive copies to prevent concurrent modification issues
            // Don't hold references to table's mutable collections
            Columns = [.. columns];
            ColumnTypes = [.. columnTypes];
            
            // Pre-compute column index map for O(1) lookups
            ColumnIndexMap = new Dictionary<string, int>(columns.Count);
            for (int i = 0; i < Columns.Count; i++)
            {
                ColumnIndexMap[Columns[i]] = i;
            }
            
            // Create schema key for cache lookup
            SchemaKey = $"{tableName}:{string.Join(",", Columns)}";
        }

        /// <summary>
        /// Parses VALUES clause into a row dictionary using cached metadata.
        /// ✅ 40% faster than full ParseInsertStatement for repeated inserts.
        /// ✅ FIXED: Added bounds checking to prevent ArgumentOutOfRangeException.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public Dictionary<string, object> ParseValues(ReadOnlySpan<char> valuesClause)
        {
            var row = new Dictionary<string, object>(Columns.Count);

            // One splitter for both parsers (ValueRangeEnumerator): this method and ParseValuesToArray used to
            // carry identical copies of it, so a fix in one could silently miss the other.
            var ranges = new ValueRangeEnumerator(valuesClause);
            int valueIndex = 0;

            while (ranges.MoveNext(out int start, out int end))
            {
                // ✅ FIX: Strict bounds check before slicing to prevent ArgumentOutOfRangeException
                if (valueIndex < Columns.Count && valueIndex < ColumnTypes.Count && start < end)
                {
                    var valueSpan = valuesClause.Slice(start, end - start).Trim();
                    var value = ParseValueFastOrExpression(valueSpan, ColumnTypes[valueIndex]);
                    row[Columns[valueIndex]] = value ?? DBNull.Value;
                }

                // Counted even when it is not stored: a surplus value has to be reported, not dropped.
                valueIndex++;
            }

            // ✅ FIX: Verify we parsed all expected columns to catch malformed SQL early
            if (valueIndex != Columns.Count)
            {
                throw new InvalidOperationException(
                    $"Column count mismatch in INSERT VALUES: expected {Columns.Count} values, but parsed {valueIndex}. " +
                    $"Table '{TableName}' requires columns: {string.Join(", ", Columns)}");
            }

            return row;
        }

        /// <summary>
        /// Parses VALUES clause into a column-ordered <c>object[]</c> using cached metadata.
        /// Same semantics as <see cref="ParseValues"/> but avoids the per-row dictionary
        /// allocation — used by the dedicated SQL batch-INSERT path (columns are consumed in
        /// table column order, identical to <see cref="ParseValues"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public object[] ParseValuesToArray(ReadOnlySpan<char> valuesClause)
        {
            var values = new object[Columns.Count];

            // Same splitter as ParseValues (ValueRangeEnumerator) — the two bodies used to be copies of each other.
            var ranges = new ValueRangeEnumerator(valuesClause);
            int valueIndex = 0;

            while (ranges.MoveNext(out int start, out int end))
            {
                if (valueIndex < Columns.Count && valueIndex < ColumnTypes.Count && start < end)
                {
                    var valueSpan = valuesClause.Slice(start, end - start).Trim();
                    values[valueIndex] = ParseValueFastOrExpression(valueSpan, ColumnTypes[valueIndex]) ?? DBNull.Value;
                }

                // Counted even when it is not stored: a surplus value has to be reported, not dropped.
                valueIndex++;
            }

            // Verify we parsed all expected columns to catch malformed SQL early
            if (valueIndex != Columns.Count)
            {
                throw new InvalidOperationException(
                    $"Column count mismatch in INSERT VALUES: expected {Columns.Count} values, but parsed {valueIndex}. " +
                    $"Table '{TableName}' requires columns: {string.Join(", ", Columns)}");
            }

            return values;
        }

        /// <summary>
        /// Splits a VALUES clause into raw (untrimmed) value ranges at top-level commas, so
        /// <see cref="ParseValues"/> and <see cref="ParseValuesToArray"/> share one splitter instead of each carrying
        /// a copy of the loop (they had drifted into two identical bodies).
        /// <para>
        /// A quoted literal is skipped as a whole through <see cref="SqlLiteralScanner"/>, the single quote
        /// definition — a doubled quote is one quote and does not close the literal, a backslash is data — so a comma
        /// inside a value cannot split the row. A parenthesised list and a bracketed VECTOR literal
        /// (<c>[0.5, 0.25]</c>) stay together as well.
        /// </para>
        /// <para>
        /// A <c>ref struct</c> on purpose: the prepared-insert path must not allocate per row.
        /// </para>
        /// </summary>
        private ref struct ValueRangeEnumerator
        {
            private readonly ReadOnlySpan<char> _clause;
            private int _scan;
            private int _valueStart;
            private int _parenDepth;
            private int _bracketDepth;

            internal ValueRangeEnumerator(ReadOnlySpan<char> clause)
            {
                _clause = clause;
                _scan = 0;
                _valueStart = 0;
                _parenDepth = 0;
                _bracketDepth = 0;
            }

            /// <summary>
            /// Yields the next value as a <c>[start, end)</c> slice of the clause, or <c>false</c> once the clause is
            /// consumed. The text after the last top-level comma is yielded as the final value; an empty clause
            /// yields nothing.
            /// </summary>
            /// <param name="start">Start index of the value in the clause.</param>
            /// <param name="end">Index just past the value.</param>
            /// <returns><c>true</c> when a value was yielded.</returns>
            internal bool MoveNext(out int start, out int end)
            {
                int i = _scan;
                while (i < _clause.Length)
                {
                    char c = _clause[i];

                    if (c == '\'')
                    {
                        int closing = SqlLiteralScanner.FindClosingQuote(_clause, i, out _);
                        if (closing < 0)
                        {
                            _scan = _clause.Length;
                            break;   // unterminated literal: the rest of the clause cannot be split
                        }

                        i = closing + 1;
                        continue;
                    }

                    if (c == '(')
                    {
                        _parenDepth++;
                    }
                    else if (c == ')')
                    {
                        _parenDepth--;
                    }
                    else if (c == '[')
                    {
                        _bracketDepth++;
                    }
                    else if (c == ']' && _bracketDepth > 0)
                    {
                        _bracketDepth--;
                    }
                    else if (c == ',' && _parenDepth == 0 && _bracketDepth == 0)
                    {
                        start = _valueStart;
                        end = i;
                        _valueStart = i + 1;
                        _scan = i + 1;
                        return true;
                    }

                    i++;
                }

                _scan = _clause.Length;

                if (_valueStart < _clause.Length)
                {
                    start = _valueStart;
                    end = _clause.Length;
                    _valueStart = _clause.Length;
                    return true;
                }

                start = 0;
                end = 0;
                return false;
            }
        }

        /// <summary>
        /// Fast value parsing without string allocations where possible.
        /// </summary>
        /// <summary>
        /// SQLite truth of a boolean literal: <c>true</c>/<c>false</c> by name and any non-zero number is true — the
        /// same rules <c>SqlParser.ParseValue</c> applies, so the batch path and the single-statement path agree on a
        /// numeric boolean (<c>6</c> is true, <c>0</c> is false). Any other text stays the lenient <c>false</c>.
        /// </summary>
        private static bool ParseBooleanFast(ReadOnlySpan<char> value)
        {
            if (value.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (value.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number)
                && number != 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static object? ParseValueFast(ReadOnlySpan<char> value, DataType type)
        {
            if (value.IsEmpty || value.Equals("NULL", StringComparison.OrdinalIgnoreCase))
                return null;

            // Remove one pair of quotes if present, and collapse SQL quote doubling ('it''s' → it's) — the same
            // literal syntax SqlLiteralScanner and SqlParser.ParseValue read.
            string? unescaped = null;
            if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
            {
                value = value[1..^1];
                if (value.IndexOf("''") >= 0)
                {
                    unescaped = value.ToString().Replace("''", "'", StringComparison.Ordinal);
                    value = unescaped.AsSpan();
                }
            }
            
            return type switch
            {
                // A value that is a NUMBER but does not fit the column must not silently become 0: the
                // single-statement path (SqlParser.ParseValue -> ParseInt32Checked) already throws the
                // actionable message, and the batch path must agree — a silent 0 stores a value the
                // caller never wrote. Text that is not a number keeps the historical lenient 0.
                DataType.Integer => ParseIntegerForBatch(value, DataType.Integer),
                DataType.Long => ParseIntegerForBatch(value, DataType.Long),
                DataType.Real => double.TryParse(value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0.0,
                DataType.Decimal => decimal.TryParse(value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var m) ? m : 0m,
                DataType.Boolean => ParseBooleanFast(value),
                // issue #922: the UTC instant the text denotes ('…Z' / offsets included), not local time
                DataType.DateTime => SqlLiteralFormatter.TryParseUtc(value, out var dt) ? dt : DateTime.MinValue,
                DataType.String => value.ToString(),
                _ => value.ToString()
            };
        }

        /// <summary>
        /// Parses an INTEGER / BIGINT literal for the batch INSERT path. A value that is a <b>number</b> but
        /// does not fit the column's type throws the same actionable message the single-statement path
        /// (<c>SqlParser.ParseValue</c> → <c>ParseInt32Checked</c>) throws; text that is not a number keeps
        /// the historical lenient 0. Before this, a too-large value was stored as 0 — silent corruption.
        /// </summary>
        /// <param name="value">The literal text (quotes already removed).</param>
        /// <param name="type">The target column type (Integer or Long).</param>
        /// <returns>The parsed value, or 0 for non-numeric text.</returns>
        private static object ParseIntegerForBatch(ReadOnlySpan<char> value, DataType type)
        {
            if (type == DataType.Integer)
            {
                if (int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var intValue))
                {
                    return intValue;
                }

                if (IsNumericText(value))
                {
                    throw new InvalidOperationException(
                        $"Value '{value}' exceeds the Int32 range for an INTEGER column. " +
                        "Declare the column as BIGINT or LONG, or set " +
                        "DatabaseConfig.UseSqliteIntegerAffinity = true to map INTEGER to Int64 (SQLite behavior).");
                }

                return 0;
            }

            if (long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var longValue))
            {
                return longValue;
            }

            if (IsNumericText(value))
            {
                throw new InvalidOperationException(
                    $"Value '{value}' exceeds the Int64 range for a BIGINT column. " +
                    "Declare the column as DECIMAL to keep integral values beyond Int64.");
            }

            return 0L;
        }

        /// <summary>True when the text is a number of any numeric type (used to tell "too big" from "not a number").</summary>
        private static bool IsNumericText(ReadOnlySpan<char> value) =>
            long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _) ||
            decimal.TryParse(value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out _) ||
            double.TryParse(value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out _);

        /// <summary>
        /// Reads one VALUES element as SQLite does under option 2 of issue #525: a computed expression (constant
        /// arithmetic, a function of literals, a comparison) is evaluated, and a date/time column keeps an unquoted
        /// date as a date. Every other element — the overwhelming majority, a plain literal — takes the allocation-free
        /// literal fast path, so the bulk-insert shape pays nothing for the added capability.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static object? ParseValueFastOrExpression(ReadOnlySpan<char> value, DataType type) =>
            SharpCoreDB.Services.SqlParser.TryEvaluateValuesExpression(value, type, out var result) ? result : ParseValueFast(value, type);
    }

    /// <summary>
    /// ✅ PHASE 3: Prepares an INSERT statement for repeated execution.
    /// Use this when inserting many rows with the same schema.
    /// </summary>
    /// <param name="tableName">The table to prepare for.</param>
    /// <returns>A prepared statement that can parse values quickly.</returns>
    public PreparedInsertStatement? PrepareInsert(string tableName)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        
        if (!tables.TryGetValue(tableName, out var table))
            return null;
        
        var prepared = new PreparedInsertStatement(
            tableName, 
            table.Columns, 
            table.ColumnTypes);
        
        _insertStatementCache.TryAdd(prepared.SchemaKey, prepared);
        
        return prepared;
    }

    /// <summary>
    /// ✅ PHASE 3: Gets or creates a prepared INSERT statement from cache.
    /// ✅ AUTO-ROWID: Excludes internal _rowid from user-facing column mapping.
    /// </summary>
    private PreparedInsertStatement? GetOrCreatePreparedInsert(string tableName, List<string>? columns = null)
    {
        if (!tables.TryGetValue(tableName, out var table))
            return null;

        // ✅ AUTO-ROWID: When the table has an internal _rowid and no explicit columns
        // are specified, exclude _rowid from the prepared statement's user-facing columns.
        // This ensures INSERT VALUES (...) maps only to user-visible columns.
        var schemaColumns = columns ?? (table.Columns
            .Where(c => !SharpCoreDB.Services.SqlParser.IsHiddenStorageColumn(table, c))
            .ToList());

        var schemaKey = $"{tableName}:{string.Join(",", schemaColumns)}";

        return _insertStatementCache.GetOrAdd(schemaKey, _ =>
        {
            var columnTypes = new List<DataType>(schemaColumns.Count);
            foreach (var col in schemaColumns)
            {
                var idx = table.Columns.IndexOf(col);
                columnTypes.Add(idx >= 0 ? table.ColumnTypes[idx] : DataType.String);
            }

            return new PreparedInsertStatement(tableName, schemaColumns, columnTypes);
        });
    }

    #endregion

    #region SQL-Free Direct Insert API (Phase 2)
    
    /// <summary>
    /// ✅ PHASE 3: Zero-allocation batch insert using TypedRowBuffer.
    /// Fastest possible insert path - bypasses SQL parsing AND Dictionary allocations.
    /// Expected: 60% faster than ExecuteBatchSQL, 30% faster than InsertBatch.
    /// </summary>
    /// <param name="tableName">The table to insert into.</param>
    /// <param name="batchBuilder">The typed batch builder containing rows.</param>
    /// <returns>Array of storage positions for inserted rows.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public long[] InsertBatchTyped(string tableName, Optimizations.TypedRowBuffer.ColumnBufferBatchBuilder batchBuilder)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        ArgumentNullException.ThrowIfNull(batchBuilder);
        
        if (batchBuilder.RowCount == 0) return [];
        if (isReadOnly) throw new ReadOnlyDatabaseException("Cannot insert in readonly mode");
        if (!tables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException($"Table '{tableName}' does not exist");

        // Convert typed buffers to dictionaries for compatibility
        // (Future optimization: pass typed buffers directly to Table.InsertBatch)
        var rows = batchBuilder.GetRowsAsDictionaries();
        
        lock (_walLock)
        {
            storage.BeginTransaction();
            
            try
            {
                var positions = table.InsertBatch(rows);
                storage.CommitSync();
                return positions;
            }
            catch
            {
                storage.Rollback();
                throw;
            }
        }
    }

    /// <summary>
    /// ✅ PHASE 3: Creates a typed batch builder for high-performance inserts.
    /// Use this when inserting many rows to minimize allocations.
    /// </summary>
    /// <param name="tableName">The table to create the builder for.</param>
    /// <param name="estimatedRowCount">Estimated number of rows to insert.</param>
    /// <returns>A batch builder that can accumulate rows with minimal allocations.</returns>
    public Optimizations.TypedRowBuffer.ColumnBufferBatchBuilder? CreateTypedBatchBuilder(
        string tableName, 
        int estimatedRowCount = 1000)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        
        if (!tables.TryGetValue(tableName, out var table))
            return null;
        
        return new Optimizations.TypedRowBuffer.ColumnBufferBatchBuilder(
            table.Columns, 
            table.ColumnTypes, 
            estimatedRowCount);
    }

    /// <summary>
    /// ✅ PHASE 2: SQL-free direct insert API - bypasses SQL parsing entirely.
    /// 40% faster than ExecuteBatchSQL for bulk inserts.
    /// </summary>
    /// <param name="tableName">The table to insert into.</param>
    /// <param name="rows">The rows to insert as dictionaries.</param>
    /// <returns>Array of storage positions for inserted rows.</returns>
    /// <exception cref="InvalidOperationException">Thrown when table doesn't exist or database is readonly.</exception>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public long[] InsertBatch(string tableName, List<Dictionary<string, object>> rows)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        ArgumentNullException.ThrowIfNull(rows);
        
        if (rows.Count == 0) return [];
        if (isReadOnly) throw new ReadOnlyDatabaseException("Cannot insert in readonly mode");
        if (!tables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException($"Table '{tableName}' does not exist");

        lock (_walLock)
        {
            storage.BeginTransaction();
            
            try
            {
                var positions = table.InsertBatch(rows);
                storage.CommitSync();
                return positions;
            }
            catch
            {
                storage.Rollback();
                throw;
            }
        }
    }

    /// <summary>
    /// ✅ SQL-free, <b>dictionary-free</b> batch INSERT with an explicit column order — the public form of the
    /// engine path behind <c>ExecuteBatchSQL</c>'s INSERT fast path. Each row is a column-ordered
    /// <c>object[]</c> aligned with <paramref name="columns"/>, so no per-row <c>Dictionary</c> is allocated and
    /// no column name is looked up: the engine re-maps the user-facing order onto the table's positions, applies
    /// defaults / AUTO values and validates exactly as the dictionary overload does.
    /// <para>
    /// Why it exists: <c>Database.InsertBatch(table, List&lt;Dictionary&lt;string, object&gt;&gt;)</c> builds one
    /// dictionary per row and the engine then does one name-based lookup per column per row, while the internal
    /// path the SQL batch parser uses (<c>Table.InsertBatch(object[][], columnOrder)</c>) is "explicitly
    /// dictionary-free" — so the fastest INSERT the engine has was not reachable from the public API.
    /// </para>
    /// <para>
    /// New optional API — the dictionary overload and the SQL path are untouched. See
    /// docs/performance/WORKLOG.md session 48 for the measurement this exists for.
    /// </para>
    /// </summary>
    /// <param name="tableName">The table to insert into.</param>
    /// <param name="rows">Column-ordered rows, each aligned with <paramref name="columns"/>.</param>
    /// <param name="columns">The user-facing column order (the internal <c>_rowid</c> column must not be listed).</param>
    /// <returns>Array of storage positions for inserted rows.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the table doesn't exist or the database is readonly.</exception>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public long[] InsertBatch(string tableName, IReadOnlyList<object[]> rows, IReadOnlyList<string> columns)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(columns);

        if (rows.Count == 0) return [];
        if (isReadOnly) throw new ReadOnlyDatabaseException("Cannot insert in readonly mode");
        if (!tables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException($"Table '{tableName}' does not exist");
        if (table is not DataStructures.Table concreteTable)
            throw new NotSupportedException(
                $"The dictionary-free batch INSERT path requires a SharpCoreDB table; '{tableName}' is a {table.GetType().Name}.");

        // The engine's fast path takes arrays; a caller that already holds them is not copied.
        object[][] rowArrays = rows as object[][] ?? [.. rows];
        List<string> columnOrder = columns as List<string> ?? [.. columns];

        lock (_walLock)
        {
            storage.BeginTransaction();

            try
            {
                var positions = concreteTable.InsertBatch(rowArrays, columnOrder);
                storage.CommitSync();
                return positions;
            }
            catch
            {
                storage.Rollback();
                throw;
            }
        }
    }

    /// <summary>
    /// ✅ PHASE 2: SQL-free direct insert API (async version).
    /// 40% faster than ExecuteBatchSQLAsync for bulk inserts.
    /// </summary>
    /// <param name="tableName">The table to insert into.</param>
    /// <param name="rows">The rows to insert as dictionaries.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Array of storage positions for inserted rows.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public async Task<long[]> InsertBatchAsync(
        string tableName, 
        List<Dictionary<string, object>> rows, 
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        ArgumentNullException.ThrowIfNull(rows);
        
        if (rows.Count == 0) return [];
        if (isReadOnly) throw new ReadOnlyDatabaseException("Cannot insert in readonly mode");
        if (!tables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException($"Table '{tableName}' does not exist");

        return await Task.Run(() =>
        {
            lock (_walLock)
            {
                storage.BeginTransaction();
                
                try
                {
                    var positions = table.InsertBatch(rows);
                    storage.CommitSync();
                    return positions;
                }
                catch
                {
                    storage.Rollback();
                    throw;
                }
            }
        }, cancellationToken);
    }

    /// <summary>
    /// ✅ PHASE 2: SQL-free single row insert API.
    /// Direct insert without SQL parsing overhead.
    /// </summary>
    /// <param name="tableName">The table to insert into.</param>
    /// <param name="row">The row to insert.</param>
    /// <returns>Storage position of inserted row.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public long Insert(string tableName, Dictionary<string, object> row)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        ArgumentNullException.ThrowIfNull(row);
        
        if (isReadOnly) throw new ReadOnlyDatabaseException("Cannot insert in readonly mode");
        if (!tables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException($"Table '{tableName}' does not exist");

        lock (_walLock)
        {
            storage.BeginTransaction();
            
            try
            {
                table.Insert(row);
                storage.CommitSync();
                
                // Return -1 as we can't easily get position from ITable interface
                // Caller can use InsertBatch for position tracking
                return -1;
            }
            catch
            {
                storage.Rollback();
                throw;
            }
        }
    }

    #endregion

    #region SQL-Free Direct Update/Delete Batch API (Phase 2 sibling of InsertBatch)

    /// <summary>
    /// ✅ SQL-free batch UPDATE — the UPDATE sibling of <see cref="InsertBatch(string, List{Dictionary{string,object}})"/>:
    /// the caller supplies each target's key column with its <b>already-typed</b> value plus the typed SET
    /// values, so the engine performs no statement classification, no WHERE-string rebuild and no
    /// literal-to-typed conversion per operation.
    /// <para>
    /// Each operation is a (key column, typed key value, typed values) triple. The key column must be the
    /// table's primary key or carry a registered index for the batch to resolve through the engine's direct
    /// locate paths; any other column still updates correctly through the predicate fallback, whose text is
    /// built once per operation and only when that fallback is actually reached. Key columns are matched
    /// case-sensitively against the registered indexes, exactly as the SQL batch dispatcher's canonical path
    /// matches them.
    /// </para>
    /// <para>
    /// New optional API — the SQL batch path (<see cref="ExecuteBatchSQL"/>) is untouched. See
    /// docs/performance/WORKLOG.md session 45 for the comparison this exists for.
    /// </para>
    /// </summary>
    /// <param name="tableName">The table to update.</param>
    /// <param name="operations">One (key column, typed key value, typed values) triple per target row.</param>
    /// <returns>The number of rows updated.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the table does not exist or the database is readonly.</exception>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public int UpdateBatch(
        string tableName,
        IReadOnlyList<(string KeyColumn, object? KeyValue, Dictionary<string, object> Values)> operations)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        ArgumentNullException.ThrowIfNull(operations);

        if (operations.Count == 0) return 0;
        if (isReadOnly) throw new ReadOnlyDatabaseException("Cannot update in readonly mode");
        if (!tables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException($"Table '{tableName}' does not exist");
        if (table is not DataStructures.Table concreteTable)
            throw new NotSupportedException(
                $"The SQL-free batch UPDATE path requires a SharpCoreDB table; '{tableName}' is a {table.GetType().Name}.");

        lock (_walLock)
        {
            return RunInBatchTransaction(() => concreteTable.UpdateMultipleStructured(operations));
        }
    }

    /// <summary>
    /// ✅ SQL-free batch DELETE — the DELETE sibling of <see cref="InsertBatch(string, List{Dictionary{string,object}})"/>:
    /// each target is a (key column, <b>already-typed</b> key value) pair, so no statement is scanned, no
    /// literal is unquoted and no text is converted back to the column's type.
    /// <para>
    /// The key column must be the primary key or carry a registered index for the batch to stay text-free;
    /// any other column still deletes correctly through the predicate fallback.
    /// </para>
    /// <para>New optional API — the SQL batch path is untouched.</para>
    /// </summary>
    /// <param name="tableName">The table to delete from.</param>
    /// <param name="keys">One (key column, typed key value) pair per delete target.</param>
    /// <returns>The number of rows deleted.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the table does not exist or the database is readonly.</exception>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public int DeleteBatch(string tableName, IReadOnlyList<(string KeyColumn, object? KeyValue)> keys)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        ArgumentNullException.ThrowIfNull(keys);

        if (keys.Count == 0) return 0;
        if (isReadOnly) throw new ReadOnlyDatabaseException("Cannot delete in readonly mode");
        if (!tables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException($"Table '{tableName}' does not exist");
        if (table is not DataStructures.Table concreteTable)
            throw new NotSupportedException(
                $"The SQL-free batch DELETE path requires a SharpCoreDB table; '{tableName}' is a {table.GetType().Name}.");

        lock (_walLock)
        {
            return RunInBatchTransaction(() => concreteTable.DeleteBatchStructured(keys));
        }
    }

    #endregion

    /// <summary>
    /// Runs a SQL-free batch DML call under the same transaction contract as <see cref="ExecuteBatchSQL"/>:
    /// an outer transaction is opened only when the caller does not already hold one, and the single
    /// durability point is the commit plus the buffered-append flush — the same pair the SQL batch path pays,
    /// so a comparison between the two paths compares the paths rather than the commits.
    /// </summary>
    private int RunInBatchTransaction(Func<int> body)
    {
        var isInTransactionBefore = storage.IsInTransaction;

        if (!isInTransactionBefore)
        {
            storage.BeginTransaction();
        }

        try
        {
            int affected = body();

            if (!isInTransactionBefore)
            {
                long commitStart = Diagnostics.WritePathProfiler.Stamp();
                storage.CommitSync();
                Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Commit, commitStart);

                long commitBufferStart = Diagnostics.WritePathProfiler.Stamp();
                storage.FlushTransactionBuffer();
                Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.CommitBuffer, commitBufferStart);
            }

            return affected;
        }
        catch
        {
            if (!isInTransactionBefore)
            {
                storage.Rollback();
            }

            throw;
        }
    }

    /// <summary>
    /// Detects if a SQL statement is a plain INSERT INTO. A statement with a conflict clause (INSERT OR
    /// REPLACE|IGNORE|… INTO or REPLACE INTO) is deliberately not one: the batch fast paths write rows as they are and
    /// cannot apply the clause, so those statements go through the general dispatcher (which can).
    /// </summary>
    private static bool IsInsertStatement(string sql)
    {
        // Any SQL whitespace may separate the keywords — a line break or a tab after INSERT must not change the
        // classification.
        var statement = sql.AsSpan();
        return SqlIdentifierScanner.TrySkipKeyword(statement, 0, "INSERT", out int afterInsert)
            && SqlIdentifierScanner.TrySkipKeyword(statement, afterInsert, "INTO", out _);
    }

    /// <summary>
    /// Phase-2 fast parse: matches exactly the canonical single-row DML shape
    /// <c>UPDATE &lt;table&gt; SET &lt;col&gt; = &lt;literal&gt; WHERE &lt;col&gt; = &lt;literal&gt;</c>
    /// (and <c>DELETE FROM &lt;table&gt; WHERE &lt;col&gt; = &lt;literal&gt;</c>) with a quotes-aware
    /// span scan — no regex. Any deviation (multi-column SET, other operators, top-level commas,
    /// missing WHERE, trailing semicolons, unterminated strings) returns false so the caller falls
    /// back to the general regex path. Returns raw literal text (quotes included) so the caller
    /// still converts via <see cref="SqlParser.ParseValue"/>.
    /// </summary>
    private static bool TryScanCanonicalDml( // NOSONAR:S3776 - defensive canonical-shape scanner; each guard rejects a deviation to the regex fallback and must stay sequential to stay allocation-free
        string sql,
        out ReadOnlySpan<char> table,
        out ReadOnlySpan<char> setCol,
        out ReadOnlySpan<char> setValRaw,
        out ReadOnlySpan<char> whereCol,
        out ReadOnlySpan<char> whereValRaw,
        out int valueStart)
    {
        // U1 (2026-12-16): the scanner returns spans into `sql` instead of five materialised strings; the
        // callers resolve the table/column names against the registry's own strings (no copy) and only
        // materialise a literal or an unmatched spelling when they actually need it.
        table = default;
        setCol = default;
        setValRaw = default;
        whereCol = default;
        whereValRaw = default;
        valueStart = 0;

        // The scanner walks the trimmed span; the batch classifier's prefix memo needs the literal's
        // ABSOLUTE start within `sql`, so the leading whitespace the Trim removed is reported back too.
        var raw = sql.AsSpan();
        var s = raw.Trim();
        if (s.Length == 0)
        {
            return false;
        }

        int leading = raw.Length - raw.TrimStart().Length;

        int i = 0;

        // verb: UPDATE or DELETE
        bool isUpdate;
        if (s[i] is 'U' or 'u')
        {
            isUpdate = true;
            if (!TryConsumeKeyword(s, ref i, KwUpdate) || !TryConsumeWhitespace(s, ref i))
            {
                return false;
            }
        }
        else if (s[i] is 'D' or 'd')
        {
            isUpdate = false;
            if (!TryConsumeKeyword(s, ref i, KwDelete) || !TryConsumeWhitespace(s, ref i))
            {
                return false;
            }

            if (!TryConsumeKeyword(s, ref i, KwFrom) || !TryConsumeWhitespace(s, ref i))
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        // table name: simple identifier up to the next whitespace
        int tableStart = i;
        if (!TryReadSimpleIdent(s, ref i, out var tableSpan) || tableSpan.IsEmpty)
        {
            return false;
        }

        table = s[tableStart..i];

        if (isUpdate)
        {
            if (!TryConsumeWhitespace(s, ref i) || !TryConsumeKeyword(s, ref i, KwSet) || !TryConsumeWhitespace(s, ref i))
            {
                return false;
            }

            // single SET column: <ident> = <literal>
            int setColStart = i;
            if (!TryReadSimpleIdent(s, ref i, out var setColSpan) || setColSpan.IsEmpty)
            {
                return false;
            }

            setCol = s[setColStart..i];

            if (!TrySkipWsAndEquals(s, ref i))
            {
                return false;
            }

            // set literal: read quotes-aware up to a top-level WHERE keyword
            int setValStart = i;
            if (!TryReadLiteralUntilWhere(s, ref i, out var setValSpan))
            {
                return false;
            }

            setValRaw = s[setValStart..(setValStart + setValSpan.Length)];

            // TryReadLiteralUntilWhere advanced i to just after "WHERE"; skip the whitespace
            // before the WHERE column.
            if (!TryConsumeWhitespace(s, ref i))
            {
                return false;
            }
        }
        else
        {
            // DELETE: consume the whitespace after the table name, then the WHERE keyword, then
            // the whitespace before the WHERE column. (Missing before — every canonical DELETE fell
            // back to the regex path, bypassing the structured batch-DELETE fast paths.)
            if (!TryConsumeWhitespace(s, ref i) ||
                !TryConsumeKeyword(s, ref i, KwWhere) ||
                !TryConsumeWhitespace(s, ref i))
            {
                return false;
            }
        }

        // WHERE <col> = <literal> (to end of statement)
        int whereColStart = i;
        if (!TryReadSimpleIdent(s, ref i, out var whereColSpan) || whereColSpan.IsEmpty)
        {
            return false;
        }

        whereCol = s[whereColStart..i];

        if (!TrySkipWsAndEquals(s, ref i))
        {
            return false;
        }

        int v0 = i;
        valueStart = leading + v0;
        return TryReadValueTail(s, v0, out whereValRaw);
    }

    /// <summary>
    /// Validates the value tail of a canonical statement starting at <paramref name="v0"/>: quotes are
    /// honoured through <see cref="SqlLiteralScanner"/>'s rules, a trailing semicolon rejects the shape, and
    /// the trimmed remainder must not be empty. Shared by the full scanner and the batch classifier's
    /// prefix-memo fast path, so a memoised statement is validated by exactly the same rules.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadValueTail(ReadOnlySpan<char> s, int v0, out ReadOnlySpan<char> literal)
    {
        int i = v0;
        while (i < s.Length)
        {
            char ch = s[i];

            if (ch is '\'' or '"')
            {
                // SqlLiteralScanner is the one quote definition (doubling honoured, a backslash is data), so these
                // canonical-shape scanners do not carry a second copy of the rules.
                if (!TrySkipLiteral(s, ref i))
                {
                    literal = default;
                    return false; // unterminated string literal
                }

                continue;
            }

            if (ch == ';')
            {
                literal = default;
                return false; // trailing semicolon not part of the canonical shape
            }

            i++;
        }

        literal = s[v0..].Trim();
        return !literal.IsEmpty;
    }

    /// <summary>
    /// Finds the ordinal-equal column in <paramref name="columns"/> without materialising the scanned span
    /// (the same match <c>List&lt;string&gt;.IndexOf</c> performs on the string it used to allocate).
    /// </summary>
    /// <param name="columns">The table's column names.</param>
    /// <param name="name">The scanned column identifier.</param>
    /// <returns>The column index, or <c>-1</c> when no column matches.</returns>
    private static int IndexOfColumnOrdinal(List<string> columns, ReadOnlySpan<char> name)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            if (columns[i].AsSpan().Equals(name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Resolves a scanned column identifier to the table's own column string when the spelling matches
    /// ordinally (the common case — the registry string is reused, no allocation), otherwise materialises
    /// the scanned spelling so the downstream resolver sees exactly what it always saw.
    /// </summary>
    /// <param name="columns">The table's column names.</param>
    /// <param name="name">The scanned column identifier.</param>
    /// <returns>The column name string.</returns>
    private static string ResolveColumnName(List<string> columns, ReadOnlySpan<char> name)
    {
        int index = IndexOfColumnOrdinal(columns, name);
        return index >= 0 ? columns[index] : name.ToString();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryConsumeWhitespace(ReadOnlySpan<char> s, ref int i)
    {
        int start = i;
        while (i < s.Length && char.IsWhiteSpace(s[i]))
        {
            i++;
        }

        return i > start;
    }

    /// <summary>
    /// Skips the quoted literal that starts at <paramref name="i"/>, leaving <paramref name="i"/> just past its
    /// closing quote. Returns <c>false</c> when the literal is unterminated. The quote rules themselves live in
    /// <see cref="SqlLiteralScanner"/>, so the canonical-shape scanners call this instead of re-implementing them.
    /// </summary>
    /// <param name="s">The statement text.</param>
    /// <param name="i">Index of the opening quote; advanced past the closing quote on success.</param>
    /// <returns><c>true</c> when a complete literal was skipped.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TrySkipLiteral(ReadOnlySpan<char> s, ref int i)
    {
        int closing = SqlLiteralScanner.FindClosingQuote(s, i, out _);
        if (closing < 0)
        {
            return false;
        }

        i = closing + 1;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryConsumeKeyword(ReadOnlySpan<char> s, ref int i, in KeywordPattern keyword)
    {
        int len = keyword.Length;
        if (i + len > s.Length)
        {
            return false;
        }

        ReadOnlySpan<char> slice = s.Slice(i, len);

        // Exact-spelling fast path: two unaligned word loads (measured ≈3,5× the span SequenceEqual).
        // The reads stay inside the statement when the span holds at least eight more chars — every
        // canonical keyword is followed by whitespace and more, and anything shorter takes the
        // case-insensitive compare below, so no read ever crosses the span's end.
        bool matched = i + 8 <= s.Length && keyword.MatchesExact(slice);
        if (!matched && !slice.Equals(keyword.Text.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // word boundary: next char must be whitespace (or end)
        if (i + len < s.Length && !char.IsWhiteSpace(s[i + len]))
        {
            return false;
        }

        i += len;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadSimpleIdent(ReadOnlySpan<char> s, ref int i, out ReadOnlySpan<char> ident)
    {
        ident = default;
        int start = i;
        while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != '=' && s[i] != '(' && s[i] != ')')
        {
            i++;
        }

        if (i == start)
        {
            return false;
        }

        ident = s[start..i];
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TrySkipWsAndEquals(ReadOnlySpan<char> s, ref int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i]))
        {
            i++;
        }

        if (i >= s.Length || s[i] != '=')
        {
            return false;
        }

        i++;
        while (i < s.Length && char.IsWhiteSpace(s[i]))
        {
            i++;
        }

        return true;
    }

    /// <summary>
    /// Reads a value literal from <paramref name="i"/> up to a top-level <c>WHERE</c> keyword
    /// (or the end of the span), respecting single/double-quoted strings. Returns false when the
    /// value contains a top-level comma (multi-column SET), an unterminated string or a trailing
    /// semicolon, or when no WHERE keyword follows. On success <paramref name="i"/> is left after
    /// the WHERE keyword.
    /// </summary>
    private static bool TryReadLiteralUntilWhere(ReadOnlySpan<char> s, ref int i, out ReadOnlySpan<char> value)
    {
        value = default;
        int v0 = i;

        while (i < s.Length)
        {
            char ch = s[i];

            if (ch is '\'' or '"')
            {
                if (!TrySkipLiteral(s, ref i))
                {
                    return false; // unterminated string literal -> not canonical
                }

                continue;
            }

            if (ch == ',')
            {
                return false; // multi-column SET clause -> not canonical
            }

            if (ch == ';')
            {
                return false;
            }

            if (char.IsWhiteSpace(ch))
            {
                // boundary check for the WHERE keyword (must follow whitespace)
                int j = i;
                while (j < s.Length && char.IsWhiteSpace(s[j]))
                {
                    j++;
                }

                if (j + 5 <= s.Length &&
                    s.Slice(j, 5).Equals("WHERE".AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                    (j + 5 == s.Length || char.IsWhiteSpace(s[j + 5])))
                {
                    // value ends at the last non-whitespace before the WHERE keyword
                    int end = i;
                    while (end > v0 && char.IsWhiteSpace(s[end - 1]))
                    {
                        end--;
                    }

                    value = s[v0..end];
                    i = j + 5; // position after "WHERE"
                    return !value.IsEmpty;
                }
            }

            i++;
        }

        return false; // canonical UPDATE must have a WHERE clause
    }

    /// <summary>
    /// Per-batch memo of the last canonical UPDATE shape the classifier resolved: the table, the SET column
    /// (name, ordinal, type) and the WHERE column (when its scanned spelling matched a column ordinally) with
    /// the bare-identifier verdict. A batch's statements normally differ only in their two literals, so the
    /// span-keyed table lookup and the column scans become one span compare each. Only the PREVIOUS
    /// statement's resolution is held: nothing is keyed by SQL text and nothing outlives the classification
    /// call (the statement is still scanned every time).
    /// </summary>
    private struct UpdateShapeMemo
    {
        /// <summary>Gets or sets the registry's table name the last lookup resolved.</summary>
        public string? TableName;

        /// <summary>Gets or sets the resolved table.</summary>
        public ITable? Table;

        /// <summary>Gets or sets the SET column's registered name.</summary>
        public string? SetColumnName;

        /// <summary>Gets or sets the SET column's ordinal.</summary>
        public int SetColumnIndex;

        /// <summary>Gets or sets the WHERE column's registered name, or null when the last WHERE spelling was not an ordinal column match.</summary>
        public string? WhereColumnName;

        /// <summary>Gets or sets a value indicating whether the memoised WHERE column spelling is a bare identifier.</summary>
        public bool WhereColumnBare;
    }

    /// <summary>
    /// Per-batch memo of the last canonical DELETE shape the classifier resolved: the table, the WHERE column and
    /// the verified statement prefix up to the key literal. A batch's DELETE statements normally differ only in
    /// their literal, so the whole prefix is re-verified with ONE vectorized span compare
    /// (<see cref="ReadOnlySpan{T}.SequenceEqual{T}(ReadOnlySpan{T}, ReadOnlySpan{T})"/> — SIMD under the hood)
    /// instead of the sequential keyword scan, and the resolved table and column come out of the memo. Only the
    /// PREVIOUS statement's shape is held: a mismatch falls back to the full scanner, so the memo can never
    /// misclassify — it can only be conservative (a differing case or spelling re-runs the scan).
    /// </summary>
    private struct CanonicalDeleteShapeMemo
    {
        /// <summary>Gets or sets the resolved table of the last canonical DELETE.</summary>
        public ITable? Table;

        /// <summary>Gets or sets the registry's table name the last lookup resolved (the batch's grouping key).</summary>
        public string TableName;

        /// <summary>Gets or sets the WHERE column's registered name.</summary>
        public string? WhereColumn;

        /// <summary>Gets or sets the verified statement prefix (verb, table, WHERE column and '='), a view into the last statement's text.</summary>
        public ReadOnlyMemory<char> Prefix;

        /// <summary>Gets or sets the prefix's length in chars — the absolute offset where the key literal starts.</summary>
        public int PrefixLength;

        /// <summary>
        /// Gets or sets the bucket's table key, so the per-statement dictionary lookup in
        /// <see cref="DeletesByTable"/> collapses to one reference compare (the same pattern the UPDATE
        /// classifier's <c>lastUpdateTable</c>/<c>lastUpdateList</c> memoises, session 127).
        /// </summary>
        public string? BucketTableName;

        /// <summary>Gets or sets the DELETE bucket the last statement was appended to.</summary>
        public BatchOperationList<BatchDeleteOperation>? Bucket;
    }

    /// <summary>
    /// One classified batch DELETE operation. A canonical statement
    /// (<c>DELETE FROM &lt;t&gt; WHERE &lt;col&gt; = &lt;literal&gt;</c>) carries the resolved column name and a
    /// reference to its own statement text with the literal's start offset — the literal itself is never
    /// materialised, so a same-shape batch allocates no per-statement string in the classifier (the last
    /// per-statement allocation of the <c>parse</c> stage). Every other statement carries its predicate
    /// text (<see cref="Where"/>), exactly as the previous tuple form did.
    /// </summary>
    internal readonly struct BatchDeleteOperation
    {
        /// <summary>Gets the predicate text for the text route, empty for a canonical statement.</summary>
        public readonly string Where;

        /// <summary>Gets the resolved WHERE column name for a canonical statement, null for the text route.</summary>
        public readonly string? Column;

        /// <summary>Gets the statement text the literal lives in (canonical statements only).</summary>
        public readonly string? Statement;

        /// <summary>Gets the literal's start offset inside <see cref="Statement"/>.</summary>
        public readonly int LiteralStart;

        public BatchDeleteOperation(string where, string? column, string? statement, int literalStart)
        {
            Where = where;
            Column = column;
            Statement = statement;
            LiteralStart = literalStart;
        }

        /// <summary>Gets whether this is a canonical single-row DELETE (structured key, no WHERE text).</summary>
        public readonly bool IsCanonical => Column is not null;

        /// <summary>
        /// Gets the literal as a span (canonical only). The scanner's literal was trimmed at classification
        /// time; Trim() re-applies that normalisation so the span equals the string the previous
        /// <c>Literal</c> field held.
        /// </summary>
        public readonly ReadOnlySpan<char> LiteralSpan => Statement.AsSpan(LiteralStart).Trim();

        /// <summary>Materialises the literal string — used only by the fallback routes.</summary>
        public readonly string MaterializeLiteral() => LiteralSpan.ToString();
    }

    /// <summary>
    /// Attempts to parse an UPDATE statement for batch execution.
    /// Extracts the table name and the operation in the shared UPDATE core's own shape.
    /// </summary>
    /// <param name="sql">The SQL statement to parse.</param>
    /// <param name="shape">The per-batch canonical-shape memo (in/out).</param>
    /// <param name="tableName">The parsed table name — the batch's grouping key.</param>
    /// <param name="operation">
    /// The classified operation. A canonical statement carries its resolved key (column, value, raw literal)
    /// with an empty <c>Where</c>; every other statement carries its predicate text with the key fields null.
    /// </param>
    /// <returns>True if the statement was successfully parsed as an UPDATE.</returns>
    private bool TryParseUpdateForBatch(
        string sql,
        ref UpdateShapeMemo shape,
        out string tableName,
        out (string Where, string? KeyColumn, object? KeyValue, string? KeyLiteral, DataStructures.UpdateSet Updates) operation)
    {
        tableName = string.Empty;
        operation = (string.Empty, null, null, null, default);

        // Phase-2 fast path: canonical single-column shape
        // `UPDATE <table> SET <col> = <literal> WHERE <col> = <literal>` — regex-free. A canonical DELETE has no SET
        // column and is never an UPDATE.
        if (TryScanCanonicalDml(sql, out var fastTable, out var setCol, out var setValRaw, out var whereCol, out var whereValRaw, out _) &&
            setCol.Length > 0)
        {
            // U1 (2026-12-16): the table and column lookups run on the scanned spans and the operation
            // carries the registry's own name strings, so neither the table name nor the SET/WHERE column
            // names are materialised per statement (≈78 B of the parse stage's remaining string copies).
            //
            // Session 127: a batch repeats one shape (only the two literals change), so the span-keyed table
            // lookup and the SET-column scan collapse to one span compare each when the scanned shape matches
            // the previous statement's resolution. The statement is still scanned every time; nothing is
            // keyed by SQL text or kept beyond this classification pass.
            ITable fastTableMeta;
            int colIdx;
            if (shape.Table is not null &&
                fastTable.Equals(shape.TableName.AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                setCol.Equals(shape.SetColumnName.AsSpan(), StringComparison.Ordinal))
            {
                fastTableMeta = shape.Table;
                colIdx = shape.SetColumnIndex;
            }
            else
            {
                if (!tables.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(fastTable, out fastTableMeta) ||
                    GeneratedColumnWrites.HasWriteRestrictedColumns(fastTableMeta))
                {
                    // A generated column: the statement path refuses a SET of it and recomputes it from the new row.
                    return false;
                }

                colIdx = IndexOfColumnOrdinal(fastTableMeta.Columns, setCol);
                if (colIdx < 0)
                {
                    return false;
                }

                shape.Table = fastTableMeta;
                shape.TableName = fastTableMeta.Name;
                shape.SetColumnName = fastTableMeta.Columns[colIdx];
                shape.SetColumnIndex = colIdx;
                shape.WhereColumnName = null;
                shape.WhereColumnBare = false;
            }

            // Span fast path for a plain numeric literal: one span parse instead of IsPlainSetLiteral's probe
            // plus ParseValue's string parse, and no SET literal string at all (the profiled `parse` stage
            // was 50 % of the SQL UPDATE arm at 120 B/statement, session 126). A parsed plain numeric literal
            // is certain not to be a computed value, so the computed gate is skipped with it. Everything else
            // — quoted text, NULL, a hex literal, an expression, another column type — keeps the text route.
            if (!SqlParser.TryParsePlainNumericLiteral(setValRaw, fastTableMeta.ColumnTypes[colIdx], out var parsed))
            {
                string setValText = setValRaw.ToString();
                if (SqlSetDefault.IsDefaultKeyword(setValText) || SqlParser.IsComputedSetValue(setValText, fastTableMeta.Columns, out _))
                {
                    // A computed SET value (`SET n = n + 1`) is evaluated per row by the shared parser's UPDATE path,
                    // and `SET id = DEFAULT` draws the column's default there (SqlSetDefault).
                    return false;
                }

                parsed = SqlParser.ParseValue(setValText, fastTableMeta.ColumnTypes[colIdx]);
            }

            // U1 (2026-12-16, plan §5): a canonical statement has exactly one assignment, so it is carried
            // inline in UpdateSet instead of a per-statement Dictionary — the profiled `parse` stage measured
            // that dictionary at ≈220 B of the 487 B per statement, the largest piece of the stage.
            var updates = new DataStructures.UpdateSet(fastTableMeta.Columns[colIdx], parsed ?? DBNull.Value);
            tableName = fastTableMeta.Name;

            // The WHERE key is resolved HERE, while the statement is still spans (session 76, plan §5 item 2):
            // the text route built `col = literal` and the UPDATE core split that string back into its two
            // halves, so the classifier pays the split it already knows the answer to and the core re-parses
            // it — ≈500 B and ≈2 µs per statement on both `--pk` engines (the largest single stage of the arm).
            //
            // Claimed only when the text resolver would have produced the SAME key: a bare column name (it
            // normalizes quoted/bracketed/alias-qualified ones) and a value half it accepts
            // (Table.IsSimpleWhereValueSpan — the shared definition, not a copy of it). Anything else keeps
            // the predicate text and the text route's exact behaviour.
            string whereColName;
            bool whereColBare;
            if (shape.WhereColumnName is not null &&
                whereCol.Equals(shape.WhereColumnName.AsSpan(), StringComparison.Ordinal))
            {
                whereColName = shape.WhereColumnName;
                whereColBare = shape.WhereColumnBare;
            }
            else
            {
                whereColName = ResolveColumnName(fastTableMeta.Columns, whereCol);
                whereColBare = IsBareColumnIdent(whereCol);
                if (IndexOfColumnOrdinal(fastTableMeta.Columns, whereCol) >= 0)
                {
                    shape.WhereColumnName = whereColName;
                    shape.WhereColumnBare = whereColBare;
                }
                else
                {
                    shape.WhereColumnName = null;
                    shape.WhereColumnBare = false;
                }
            }

            string whereValText = whereValRaw.ToString();
            if (whereColBare && DataStructures.Table.IsSimpleWhereValueSpan(whereValRaw))
            {
                // Raw literal kept as the predicate's text half so the core's SelectInternal fallback gets
                // byte-for-byte the string the text route would have carried; the value is the same
                // normalization (Table.UnquoteSqlLiteral) the core would have computed out of it.
                operation = (
                    string.Empty,
                    whereColName,
                    DataStructures.Table.UnquoteSqlLiteral(whereValText),
                    whereValText,
                    updates);
                return true;
            }

            // Not a key the text resolver would have taken (empty value, an '=' or a compound token inside the
            // literal, a quoted or qualified column name): the predicate text is built and the core resolves
            // it exactly as it always has.
            operation = (whereColName + " = " + whereValText, null, null, null, updates);
            return true;
        }

        // Fallback: general regex path for non-canonical UPDATE statements.
        var span = sql.AsSpan().Trim();
        if (span.Length < 6 || !span[..6].Equals("UPDATE", StringComparison.OrdinalIgnoreCase))
            return false;

        // Use regex to extract parts: UPDATE <table> SET <sets> WHERE <where>
        var match = BatchUpdateRegex.Match(sql);

        if (!match.Success)
            return false;

        tableName = match.Groups[1].Value;
        var where = match.Groups[3].Value.Trim();
        var setClause = match.Groups[2].Value;

        if (!tables.TryGetValue(tableName, out var table) || GeneratedColumnWrites.HasWriteRestrictedColumns(table))
            return false;

        // Parse SET clause: "col1 = val1, col2 = val2". Split top-level so a vector literal
        // (`SET embedding = [0.5, 0.25]`) stays one assignment.
        var fallbackUpdates = new Dictionary<string, object>();
        var setParts = SqlInPredicate.SplitTopLevelComma(setClause);
        foreach (var setPart in setParts)
        {
            var eqIdx = setPart.IndexOf('=');
            if (eqIdx < 0) return false;

            var colName = setPart[..eqIdx].Trim();
            var valStr = setPart[(eqIdx + 1)..].Trim();

            var fallbackColIdx = table.Columns.IndexOf(colName);
            if (fallbackColIdx < 0 || SqlSetDefault.IsDefaultKeyword(valStr) || SqlParser.IsComputedSetValue(valStr, table.Columns, out _)) return false;

            var fallbackParsed = SqlParser.ParseValue(valStr, table.ColumnTypes[fallbackColIdx]);
            fallbackUpdates[colName] = fallbackParsed ?? DBNull.Value;
        }

        if (fallbackUpdates.Count == 0)
        {
            return false;
        }

        operation = (where, null, null, null, new DataStructures.UpdateSet(fallbackUpdates));
        return true;
    }

    /// <summary>
    /// True when a scanned identifier is already in the form the table layer matches its column names against:
    /// no alias qualifier and no quoting or bracketing. <see cref="DataStructures.Table.TryParseSimpleWhereClause"/>
    /// strips those before the PK/index lookups ever see the name, so a structured key carries only the bare
    /// form — a column this returns false for stays on the text route, where that normalization still happens.
    /// </summary>
    /// <summary>
    /// The characters that make a scanned identifier quoted or qualified rather than a bare column name, as a
    /// static <see cref="SearchValues{T}"/> (audit #9, 2026-12-16) — the needle set is no longer built per call.
    /// </summary>
    private static readonly SearchValues<char> BareColumnStopChars = SearchValues.Create(".\"[]`".AsSpan());

    // The canonical-shape keywords, pre-packaged as unaligned word reads for TryConsumeKeyword's exact-spelling
    // fast path. Precomputed once at type-init; the pattern struct carries the masked head (first up-to-four
    // chars), tail (chars four and five) and the original spelling for the case-insensitive fallback.
    private static readonly KeywordPattern KwUpdate = new("UPDATE");
    private static readonly KeywordPattern KwDelete = new("DELETE");
    private static readonly KeywordPattern KwFrom = new("FROM");
    private static readonly KeywordPattern KwWhere = new("WHERE");
    private static readonly KeywordPattern KwSet = new("SET");

    /// <summary>
    /// A canonical-scan keyword pre-packaged as two unaligned word reads. The exact spelling is compared with
    /// <c>Unsafe.ReadUnaligned</c> (measured ≈3,5× the span <c>SequenceEqual</c> it replaces, micro-bench
    /// 2026-12-23); any mismatch falls back to the original case-insensitive compare in
    /// <see cref="TryConsumeKeyword"/>, so a case-differing spelling still classifies exactly as before.
    /// </summary>
    private readonly struct KeywordPattern
    {
        private readonly ulong _head;
        private readonly ulong _headMask;
        private readonly uint _tail;
        private readonly uint _tailMask;

        /// <summary>Gets the keyword's spelling, for the case-insensitive fallback.</summary>
        public readonly string Text;

        /// <summary>Gets the keyword's length in chars.</summary>
        public readonly int Length;

        public KeywordPattern(string text)
        {
            Text = text;
            Length = text.Length;
            _head = 0;
            _tail = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (i < 4)
                {
                    _head |= (ulong)text[i] << (i * 16);
                }
                else if (i < 6)
                {
                    _tail |= (uint)text[i] << ((i - 4) * 16);
                }
            }

            _headMask = text.Length >= 4 ? ulong.MaxValue : (1UL << (text.Length * 16)) - 1;
            uint tailMask;
            if (text.Length <= 4)
            {
                tailMask = 0u;
            }
            else if (text.Length == 5)
            {
                tailMask = 0xFFFFu;
            }
            else
            {
                tailMask = uint.MaxValue;
            }

            _tailMask = tailMask;
        }

        /// <summary>
        /// Compares <paramref name="slice"/> (at least <see cref="Length"/> chars, eight bytes readable after its
        /// start — the caller guarantees that) against the keyword's exact spelling with two unaligned loads.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool MatchesExact(ReadOnlySpan<char> slice)
        {
            ref char start = ref MemoryMarshal.GetReference(slice);
            return (Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref start)) & _headMask) == _head &&
                   (_tailMask == 0 ||
                    (Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref start, 4))) & _tailMask) == _tail);
        }
    }

    private static bool IsBareColumnIdent(ReadOnlySpan<char> ident) =>
        ident.IndexOfAny(BareColumnStopChars) < 0;

    /// <summary>
    /// The DELETE classifier's prefix-memo probe: true when the statement matches the memoised canonical shape — its
    /// prefix up to the key literal is byte-identical to the memo's (one vectorized span SequenceEqual) and the
    /// literal tail passes the canonical validation — filling the memo's resolved column name and the literal's
    /// start offset. A miss means the full scanner must run; the memo can never misclassify.
    /// </summary>
    private static bool TryMatchDeletePrefixMemo(string sql, in CanonicalDeleteShapeMemo memo, out string? whereColumn, out int literalStart)
    {
        whereColumn = null;
        literalStart = 0;
        if (memo.Table is null)
        {
            return false;
        }

        var fastSpan = sql.AsSpan();
        int fastPrefix = memo.PrefixLength;
        if (fastSpan.Length < fastPrefix || !fastSpan[..fastPrefix].SequenceEqual(memo.Prefix.Span))
        {
            return false;
        }

        if (!TryReadValueTail(fastSpan, fastPrefix, out _))
        {
            return false;
        }

        whereColumn = memo.WhereColumn;
        literalStart = fastPrefix;
        return true;
    }

    /// <summary>
    /// Attempts to parse a DELETE statement for batch execution.
    /// Extracts the table name and WHERE clause.
    /// </summary>
    /// <param name="sql">The SQL statement to parse.</param>
    /// <param name="memo">The per-batch canonical-DELETE prefix memo (in/out).</param>
    /// <param name="tableName">The parsed table name.</param>
    /// <param name="where">The parsed WHERE clause.</param>
    /// <param name="whereColumn">The resolved WHERE column name for a canonical statement.</param>
    /// <param name="statement">The statement text the literal lives in (canonical only — the literal is never materialised).</param>
    /// <param name="literalStart">The literal's start offset inside <paramref name="statement"/> (canonical only).</param>
    /// <returns>True if the statement was successfully parsed as a DELETE.</returns>
    private bool TryParseDeleteForBatch(string sql, ref CanonicalDeleteShapeMemo memo, out string tableName, out string where, out string? whereColumn, out string? statement, out int literalStart)
    {
        tableName = string.Empty;
        where = string.Empty;
        whereColumn = null;
        statement = null;
        literalStart = 0;

        // Prefix-memo fast path: a batch repeats one canonical DELETE shape, so the statement text up to the
        // key literal is byte-identical across statements. One vectorized span SequenceEqual (SIMD) verifies
        // that prefix instead of the sequential keyword scan, and the resolved table + column come from the
        // memo. Any deviation — a different case, spelling, table or column, or a rejected literal tail —
        // falls back to the full scanner below, so the memo can never misclassify.
        if (TryMatchDeletePrefixMemo(sql, memo, out whereColumn, out literalStart))
        {
            tableName = memo.TableName;
            statement = sql;
            System.Threading.Interlocked.Increment(ref _canonicalDeleteStatements);
            return true;
        }

        // Phase-2 fast path: canonical single-row shape
        // `DELETE FROM <table> WHERE <col> = <literal>` — regex-free. The scanner accepts the canonical UPDATE shape
        // too, so a statement it read as an UPDATE (a SET column was found) is never a DELETE. Up to 2.1.4 this did not
        // check, and an UPDATE the UPDATE classifier declined — a quoted SET column such as `SET "n" = 5`, which linq2db
        // and EF Core write — was executed here as `DELETE ... WHERE <col> = <literal>`: the batch deleted the rows it
        // was asked to update.
        if (TryScanCanonicalDml(sql, out var fastTable, out var scannedSetColumn, out _, out var whereCol, out _, out var valueStart) &&
            scannedSetColumn.Length == 0)
        {
            if (!tables.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(fastTable, out var fastTableMeta))
            {
                return false;
            }

            tableName = fastTableMeta.Name;
            whereColumn = ResolveColumnName(fastTableMeta.Columns, whereCol);
            // Where stays empty for canonical statements; the literal is carried as (statement, offset) so
            // no string is materialised per statement (the last per-statement allocation of the parse stage).

            // Remember this shape so the next same-shape statement takes the prefix fast path above. The
            // prefix is a view into this statement's own text (no copy); the absolute value start the
            // scanner reported marks where the next statement's literal begins.
            memo.Table = fastTableMeta;
            memo.TableName = tableName;
            memo.WhereColumn = whereColumn;
            memo.Prefix = sql.AsMemory(0, valueStart);
            memo.PrefixLength = valueStart;
            statement = sql;
            literalStart = valueStart;
            System.Threading.Interlocked.Increment(ref _canonicalDeleteStatements);
            return true;
        }

        // Fallback: general regex path for non-canonical DELETE statements.
        var span = sql.AsSpan().Trim();
        if (span.Length < 6 || !span[..6].Equals("DELETE", StringComparison.OrdinalIgnoreCase))
            return false;

        // Use regex: DELETE FROM <table> WHERE <where>
        var match = BatchDeleteRegex.Match(sql);

        if (!match.Success)
            return false;

        tableName = match.Groups[1].Value;
        where = match.Groups[2].Value.Trim();

        return tables.ContainsKey(tableName) && !string.IsNullOrWhiteSpace(where);
    }

    /// <summary>
    /// Executes a parameterised batch of ONE canonical statement shape (a prepared statement): the
    /// template is classified <b>once</b> by <see cref="TryScanCanonicalDml"/>, then each row binds its
    /// parameters into the shared <c>UpdateMultiplePrepared</c> core — no per-statement scan, no
    /// <c>ParseValue</c> (the values are already typed), no per-row predicate string. This is the
    /// prepared path the raw-SQL batch cannot take; it is measured separately (the <c>--pk-prepared</c>
    /// benchmark arm). The template must be a canonical
    /// <c>UPDATE &lt;t&gt; SET &lt;col&gt; = @setParam WHERE &lt;key&gt; = @whereParam</c> or
    /// <c>DELETE FROM &lt;t&gt; WHERE &lt;key&gt; = @whereParam</c>; for a DELETE the typed key goes
    /// straight into <c>DeleteBatchStructured</c>, the same resolver the SQL batch DELETE path runs.
    /// </summary>
    /// <summary>
    /// A prepared-batch template, classified once: the table, the SET half (empty for a DELETE), the two parameter
    /// names and whether the verb is a DELETE (issue #1061).
    /// </summary>
    /// <param name="TableName">The table the template names.</param>
    /// <param name="SetColumn">The column the template assigns, or the empty string for a DELETE.</param>
    /// <param name="SetParam">The SET parameter (<c>@name</c>), or the empty string for a DELETE.</param>
    /// <param name="WhereColumn">The column the template's WHERE compares.</param>
    /// <param name="WhereParam">The WHERE parameter (<c>@name</c>).</param>
    /// <param name="IsDelete">Whether the template is a DELETE.</param>
    internal readonly record struct PreparedBatchTemplate(
        string TableName,
        string SetColumn,
        string SetParam,
        string WhereColumn,
        string WhereParam,
        bool IsDelete);

    /// <summary>
    /// Classifies a prepared-batch template: the canonical shape, the two parameter names and the verb (issue #1061).
    /// Both storage layouts read it, so a template the directory layout accepts is accepted on single-file storage too
    /// and a refused one is refused with the same message.
    /// </summary>
    /// <param name="sqlTemplate">The canonical UPDATE or DELETE template.</param>
    /// <returns>The classified template.</returns>
    /// <exception cref="ArgumentException">
    /// The template is not a canonical UPDATE/DELETE, or its SET or WHERE value is not an <c>@parameter</c>.
    /// </exception>
    internal static PreparedBatchTemplate ClassifyPreparedBatchTemplate(string sqlTemplate)
    {
        // Classify the SHAPE once — TryScanCanonicalDml reads `@score` / `@id` as the value halves.
        // Both canonical verbs are accepted: UPDATE leaves a SET half, DELETE leaves it empty.
        if (!TryScanCanonicalDml(sqlTemplate, out var tableSpan, out var setColSpan, out var setValSpan, out var whereColSpan, out var whereValSpan, out _))
        {
            throw new ArgumentException(
                "The template must be a canonical UPDATE <t> SET <col> = <lit> WHERE <key> = <lit> " +
                "or DELETE FROM <t> WHERE <key> = <lit>.", nameof(sqlTemplate));
        }

        var whereParam = whereValSpan.ToString(); // e.g. "@id"
        if (whereParam.Length < 2 || whereParam[0] != '@')
        {
            throw new ArgumentException("The WHERE value must be a parameter (@name).", nameof(sqlTemplate));
        }

        bool isDelete = setColSpan.Length == 0;
        var setParam = isDelete ? string.Empty : setValSpan.ToString(); // e.g. "@score"
        if (!isDelete && (setParam.Length < 2 || setParam[0] != '@'))
        {
            throw new ArgumentException("The SET value must be a parameter (@name).", nameof(sqlTemplate));
        }

        return new PreparedBatchTemplate(
            tableSpan.ToString(),
            isDelete ? string.Empty : setColSpan.ToString(),
            setParam,
            whereColSpan.ToString(),
            whereParam,
            isDelete);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public int ExecuteBatchPrepared(string sqlTemplate, IReadOnlyList<Dictionary<string, object?>> parameterSets)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sqlTemplate);
        ArgumentNullException.ThrowIfNull(parameterSets);
        if (parameterSets.Count == 0)
        {
            return 0;
        }

        var template = ClassifyPreparedBatchTemplate(sqlTemplate);
        var whereParam = template.WhereParam; // e.g. "@id"
        bool isDelete = template.IsDelete;
        var setParam = template.SetParam; // e.g. "@score"

        if (!tables.TryGetValue(template.TableName, out var table) ||
            table is not DataStructures.Table concrete)
        {
            throw new InvalidOperationException($"Table '{template.TableName}' does not exist.");
        }

        // U1: the column names are the table's own strings when the template spells them exactly (no copy);
        // an unmatched spelling keeps the template's text so the core resolves it as it always did.
        string setCol = isDelete ? string.Empty : ResolveColumnName(concrete.Columns, template.SetColumn.AsSpan());
        string whereCol = ResolveColumnName(concrete.Columns, template.WhereColumn.AsSpan());

        // A table with a generated column: the template may not assign one (SQLite's "cannot UPDATE generated column"),
        // and every other UPDATE runs through the statement path, which recomputes the generated values from the new
        // row — the prepared core patches the one assigned field and would leave them stale.
        if (!isDelete && GeneratedColumnWrites.HasWriteRestrictedColumns(concrete))
        {
            return ExecuteBatchPreparedThroughStatements(sqlTemplate, setCol, parameterSets, concrete);
        }

        // DELETE FROM <t> WHERE <key> = @whereParam — the DELETE twin of the UPDATE prepared path. The
        // canonical scanner leaves setCol/setValRaw empty for a DELETE, so the verb is unambiguous here.
        // The typed key goes straight into DeleteBatchStructured, whose PK / hash-index / contiguous
        // resolvers are exactly the ones the SQL batch DELETE path runs — the classification is paid once
        // for the whole batch instead of once per statement.
        if (isDelete)
        {
            var keys = new List<(string KeyColumn, object? KeyValue)>(parameterSets.Count);
            foreach (var parameters in parameterSets)
            {
                ArgumentNullException.ThrowIfNull(parameters);
                if (!parameters.TryGetValue(whereParam, out var whereValue))
                {
                    throw new ArgumentException($"A parameter set is missing '{whereParam}'.", nameof(parameterSets));
                }

                keys.Add((whereCol, whereValue));
            }

            return RunInBatchTransaction(() => concrete.DeleteBatchStructured(keys));
        }

        var ops = new List<(string Where, string? KeyColumn, object? KeyValue, string? KeyLiteral, DataStructures.UpdateSet Updates)>(parameterSets.Count);
        foreach (var parameters in parameterSets)
        {
            ArgumentNullException.ThrowIfNull(parameters);
            if (!parameters.TryGetValue(setParam, out var setValue) ||
                !parameters.TryGetValue(whereParam, out var whereValue))
            {
                throw new ArgumentException($"A parameter set is missing '{setParam}' or '{whereParam}'.", nameof(parameterSets));
            }

            // U1: one prepared UPDATE sets one column, so the assignment is carried inline (no dictionary).
            var updates = new DataStructures.UpdateSet(setCol, setValue ?? DBNull.Value);
            ops.Add((string.Empty, whereCol, whereValue, null, updates));
        }

        return RunInBatchTransaction(() => concrete.UpdateMultiplePrepared(ops));
    }

    /// <summary>
    /// <see cref="ExecuteBatchPrepared"/> for a table with a generated column: the template is refused when it assigns
    /// one, and otherwise each parameter set runs through the parameterised statement path in one transaction, so the
    /// generated values are recomputed from each updated row.
    /// </summary>
    /// <returns>The number of rows updated.</returns>
    private int ExecuteBatchPreparedThroughStatements(
        string sqlTemplate,
        string setColumn,
        IReadOnlyList<Dictionary<string, object?>> parameterSets,
        ITable table)
    {
        if (GeneratedColumnWrites.GeneratedColumnNamed(table, setColumn) is { } generated)
        {
            throw new InvalidOperationException(GeneratedColumnWrites.UpdateRefusal(
                generated, DialectContext.Effective(config?.SqlDialect ?? SqlDialectKind.Native)));
        }

        if (GeneratedColumnWrites.IdentityAlwaysColumnNamed(table, setColumn) is { } identity)
        {
            throw new InvalidOperationException(GeneratedColumnWrites.IdentityUpdateRefusal(identity));
        }

        return RunInBatchTransaction(() =>
        {
            int affected = 0;
            foreach (var parameters in parameterSets)
            {
                ArgumentNullException.ThrowIfNull(parameters);
                ExecuteSQL(sqlTemplate, parameters);
                affected += GetLastChanges();
            }

            return affected;
        });
    }

    /// <summary>
    /// The leading-verb pre-scan both batch dispatchers run before classification: whether any statement is a
    /// SELECT (the whole batch then takes the per-statement path) and whether any statement changes the schema
    /// (the classified path sets the schema-dirty flag and saves the metadata once at the end, where the
    /// per-statement path lets each DDL statement do it for itself).
    /// <para>
    /// One span-only pass with one profiler stamp replaces the two per-statement scans the dispatchers used to
    /// make: the SELECT <c>Any</c> before classification and the <c>IsSchemaChangingCommand</c> <c>Any</c> at the
    /// end of <see cref="ExecuteClassifiedBatch"/>, which re-trimmed every statement of a canonical UPDATE batch
    /// even though a canonical statement can never be a schema change (session 130, Lever C).
    /// </para>
    /// </summary>
    /// <param name="statements">The batch, already materialised to an array.</param>
    /// <returns>Whether the batch holds a SELECT, and whether it holds a schema-changing command.</returns>
    private static (bool HasSelect, bool HasSchemaChange) PreScanBatchStatements(string[] statements)
    {
        long preScanStart = Diagnostics.WritePathProfiler.Stamp();
        bool hasSelect = false;
        bool hasSchemaChange = false;
        foreach (var sql in statements)
        {
            // The same trimmed prefix the SELECT scan has always read; the schema test matches the trimmed start
            // of IsSchemaChangingCommand (a trailing trim does not change a StartsWith).
            var trimmed = sql.AsSpan().Trim();
            if (trimmed.Length >= 6 && trimmed[..6].Equals("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                // The SELECT route returns before classification, so the schema verdict is never read.
                hasSelect = true;
                break;
            }

            if (!hasSchemaChange && IsSchemaChangingStart(trimmed))
            {
                hasSchemaChange = true;
            }
        }

        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Classify, preScanStart);
        return (hasSelect, hasSchemaChange);
    }

    /// <summary>
    /// ✅ PHASE 3: Optimized batch SQL execution with prepared statement caching.
    /// Uses cached parsers for repeated INSERT schemas, reducing parsing overhead by ~40%.
    /// ✅ FIX: Always use outer transaction to prevent concurrent write corruption.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void ExecuteBatchSQL(IEnumerable<string> sqlStatements) // NOSONAR:S3776 - grouped multi-table batch dispatcher (INSERT fast path / UPDATE / DELETE / fallback) under one transaction; extraction would fragment the single-lock contract
    {
        ArgumentNullException.ThrowIfNull(sqlStatements);
        
        var statements = sqlStatements as string[] ?? [.. sqlStatements];
        if (statements.Length == 0) return;
        statements = SqlQualifiedNames.Normalize(statements);

        var (hasSelect, hasSchemaChange) = PreScanBatchStatements(statements);
        if (hasSelect)
        {
            foreach (var sql in statements)
            {
                ExecuteSQL(sql);
            }
            return;
        }

        // ✅ PERF: one classification pass, shared by both dispatchers (session 75). The sync and async
        // batch dispatchers used to carry their own copy of this loop and they had drifted apart: the
        // async twin still classified through the dictionary-based `ParseInsertStatement` and inserted
        // one dictionary row at a time, so the same batch cost 2,9× the classification time and
        // allocated 6,2× per statement (plan §5.5 (ii), session 73). One implementation, two callers.
        var batch = ClassifyBatchStatements(statements);

        // A mixed batch keeps the caller's statement order (SQLite semantics). The grouped executor runs
        // inserts -> updates -> deletes, so [DELETE ..., INSERT ...] would delete the row it just inserted;
        // only a homogeneous batch may take that path (2026-11-13).
        if (!batch.IsHomogeneous)
        {
            foreach (var sql in statements)
            {
                ExecuteSQL(sql);
            }
            return;
        }

        lock (_walLock)
        {
            // ✅ CRITICAL FIX: ALWAYS start outer transaction to prevent concurrent write corruption
            // Previous bug: Only started transaction for non-inserts, allowing concurrent InsertBatch
            // calls to overlap and corrupt block data with checksum mismatches.
            // Solution: Always use outer transaction to ensure ACID isolation.
            var isInTransactionBefore = storage.IsInTransaction;
            
            if (!isInTransactionBefore)
            {
                storage.BeginTransaction();
            }
            
            try
            {
                // The DML half is shared with the async dispatcher — one implementation, so the two cannot
                // drift apart again (session 75: they had, and the async twin paid 2,9× the classification
                // time and 6,2× the allocation per statement for it — plan §5.5 (ii)).
                ExecuteClassifiedBatch(batch, hasSchemaChange);
                
                // Only commit if we started the transaction
                if (!isInTransactionBefore)
                {
                    // Split (2026-09-21): `commit` now measures CommitSync alone, and the
                    // buffer flush gets its own stage — the pair is the largest single cost on the encrypted
                    // default-job UPDATE arm and the two halves have to be told apart before either is attacked.
                    // The Add order matters: Add closes the checkpoint its Stamp opened, so each pair stays closed.
                    long commitStart = Diagnostics.WritePathProfiler.Stamp();
                    storage.CommitSync();
                    Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Commit, commitStart);

                    long commitBufferStart = Diagnostics.WritePathProfiler.Stamp();
                    storage.FlushTransactionBuffer();
                    Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.CommitBuffer, commitBufferStart);
                }
                
                // ✅ FIX: refresh the inserted tables' row counts from disk (visibility) and mark the
                // metadata dirty so ExecuteCompiledQuery flushes before reading. Both live in the shared
                // helper — the async dispatcher had neither before session 75: it inserted and committed.
                FinishClassifiedBatch(batch);
            }
            catch
            {
                if (!isInTransactionBefore)
                {
                    storage.Rollback();
                }
                throw;
            }
        }
    }

    /// <summary>
    /// The INSERT rows of one table-and-column-shape, in the order that statement's list declared them.
    /// </summary>
    private sealed class InsertBucket(string tableName, PreparedInsertStatement prepared)
    {
        /// <summary>Gets the table the rows belong to.</summary>
        public string TableName { get; } = tableName;

        /// <summary>
        /// Gets the prepared statement whose schema key is this bucket's key, so two shapes of one table
        /// never share a bucket — and therefore never share a column order. A permuted or partial explicit
        /// column list is legal SQLite and assigns by name, so sharing one order would write wrong rows.
        /// </summary>
        public PreparedInsertStatement Prepared { get; } = prepared;

        /// <summary>Gets the column-ordered rows.</summary>
        public List<object[]> Rows { get; } = [];
    }

    /// <summary>
    /// One classification pass over a batch: the INSERT rows grouped by table and column shape, the grouped
    /// UPDATE and DELETE operations per table, and the statements no fast path claimed.
    /// </summary>
    private sealed class BatchClassification
    {
        /// <summary>Gets the INSERT rows, keyed by the prepared statement's schema key.</summary>
        public Dictionary<string, InsertBucket> InsertsByShape { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Gets the UPDATE operations, grouped per table, already in the shared UPDATE core's operation shape
        /// so the dispatcher hands the list straight over (session 76 — plan §5 item 2).
        /// <para>
        /// A canonical statement (<c>UPDATE &lt;t&gt; SET &lt;c&gt; = &lt;lit&gt; WHERE &lt;c&gt; = &lt;lit&gt;</c>)
        /// carries its pre-resolved key column, key value and raw literal with an empty <c>Where</c>, exactly as
        /// the DELETE bucket below does since B3 — so the table layer skips the per-statement WHERE rebuild
        /// <b>and</b> the parse of the predicate it was handed. Every other statement keeps the text route it
        /// has always taken (non-empty <c>Where</c>, key fields null).
        /// </para>
        /// </summary>
        public Dictionary<string, BatchOperationList<(string Where, string? KeyColumn, object? KeyValue, string? KeyLiteral, DataStructures.UpdateSet Updates)>> UpdatesByTable { get; } = [];

        /// <summary>
        /// Gets the DELETE operations, grouped per table. Canonical statements carry the resolved column and a
        /// reference to the statement with the literal's start offset (no per-statement string); every other
        /// statement carries its WHERE text.
        /// </summary>
        public Dictionary<string, BatchOperationList<BatchDeleteOperation>> DeletesByTable { get; } = [];

        /// <summary>Gets the statements no batch fast path claimed; the shared parser runs them.</summary>
        public List<string> NonInserts { get; } = [];

        /// <summary>
        /// Gets whether the batch holds exactly one kind of statement (all INSERTs, or all UPDATEs, or all
        /// DELETEs, or only unclaimed statements).
        /// <para>
        /// The grouped executor runs its buckets in a fixed order — inserts, then updates, then deletes —
        /// so it may only be used for a homogeneous batch. SQLite applies the statements of a batch in the
        /// order they were given, and a mixed batch such as <c>[DELETE ..., INSERT ...]</c> would otherwise
        /// delete the row it had just inserted (found 2026-11-13 through the projection checkpoint store,
        /// whose save is exactly that shape).
        /// </para>
        /// </summary>
        public bool IsHomogeneous
        {
            get
            {
                var kinds = 0;
                if (InsertsByShape.Count > 0) { kinds++; }
                if (UpdatesByTable.Count > 0) { kinds++; }
                if (DeletesByTable.Count > 0) { kinds++; }
                if (NonInserts.Count > 0) { kinds++; }
                return kinds == 1;
            }
        }
    }

    /// <summary>
    /// Threshold at which the batch classifier fans out over worker threads (session 130, Lever B): the
    /// session-130 probe on the 12-core box measured 1024-statement chunks at 37-39 % of the sequential wall
    /// time for 10,000 statements (512 and 1024 equal within noise, 2048-statement chunks 58 %). Below the
    /// threshold the sequential pass stays: the per-chunk task overhead would dominate a few hundred statements.
    /// </summary>
    private const int ParallelClassificationThreshold = 2048;

    /// <summary>Statements per worker chunk in <see cref="ClassifyBatchStatementsParallel"/>.</summary>
    private const int ParallelClassificationChunkSize = 1024;

    /// <summary>
    /// Classifies a batch of statements into the four buckets both batch dispatchers execute. Extracted
    /// (2026-09-27, session 75) so the sync and async dispatchers cannot drift apart again — their two
    /// copies had, and the async one still classified through the dictionary-based
    /// <c>ParseInsertStatement</c> and inserted one dictionary row at a time, which cost the same batch
    /// 2,9× the classification time and 6,2× the allocation per statement (plan §5.5 (ii), session 73).
    /// <para>
    /// A batch of at least <see cref="ParallelClassificationThreshold"/> statements is classified in contiguous
    /// chunks on worker threads (session 130, Lever B) and merged in chunk order; smaller batches — and
    /// everything on a single-core box — take the sequential pass, which is the same code path per chunk.
    /// </para>
    /// </summary>
    /// <param name="statements">The batch, already materialised to an array.</param>
    /// <returns>The classification, with the <c>parse</c> stage stamped per statement (once per chunk when parallel).</returns>
    private BatchClassification ClassifyBatchStatements(string[] statements)
    {
        if (statements.Length < ParallelClassificationThreshold || Environment.ProcessorCount < 2)
        {
            return ClassifyBatchStatementsRange(statements, 0, statements.Length, stampPerStatement: true);
        }

        return ClassifyBatchStatementsParallel(statements);
    }

    /// <summary>
    /// Classifies <paramref name="statements"/> in contiguous chunks on worker threads — each chunk runs
    /// <see cref="ClassifyBatchStatementsRange"/> into its own classification, with its own prepared-statement
    /// dictionary and shape memo, so no classifier state is shared between chunks — and merges them in chunk
    /// order (<see cref="MergeClassifications"/>). The chunks' reads of the table registry and of a table's
    /// columns are the same read-only lookups the sequential pass makes; concurrent DDL during a classification
    /// was and remains outside the batch dispatcher's contract.
    /// <para>
    /// The profiler's <c>parse</c> stage is stamped once per chunk here instead of once per statement: an
    /// enabled profiler takes a process-wide allocation checkpoint and an atomic add per stamp, which parallel
    /// chunks would contend on (and a diagnostic run is not the benchmark).
    /// </para>
    /// </summary>
    /// <param name="statements">The batch, already materialised to an array.</param>
    /// <returns>The merged classification.</returns>
    private BatchClassification ClassifyBatchStatementsParallel(string[] statements)
    {
        const int chunkSize = ParallelClassificationChunkSize;
        int chunkCount = (statements.Length + chunkSize - 1) / chunkSize;
        var chunks = new BatchClassification[chunkCount];
        try
        {
            Parallel.For(
                0,
                chunkCount,
                new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
                chunkIndex =>
                {
                    int start = chunkIndex * chunkSize;
                    int length = Math.Min(chunkSize, statements.Length - start);
                    chunks[chunkIndex] = ClassifyBatchStatementsRange(statements, start, length, stampPerStatement: false);
                });
        }
        catch (AggregateException aggregate) when (aggregate.InnerExceptions.Count == 1)
        {
            // Keep the sequential classifier's exception contract: one failing statement throws that
            // statement's exception, not a Parallel.For wrapper around it.
            ExceptionDispatchInfo.Throw(aggregate.InnerExceptions[0]);
            throw;
        }

        return MergeClassifications(chunks);
    }

    /// <summary>
    /// The classifier over one contiguous range of the batch — the sequential pass when the range is the whole
    /// batch, and one worker's share of a parallel classification otherwise (session 130, Lever B).
    /// </summary>
    /// <param name="statements">The batch, already materialised to an array.</param>
    /// <param name="start">The first statement index of the range.</param>
    /// <param name="length">The number of statements in the range.</param>
    /// <param name="stampPerStatement">
    /// Whether the profiler's <c>parse</c> stage is stamped per statement (the sequential pass) or once for the
    /// whole range (a parallel chunk — see <see cref="ClassifyBatchStatementsParallel"/>).
    /// </param>
    /// <returns>The classification of the range.</returns>
    private BatchClassification ClassifyBatchStatementsRange(string[] statements, int start, int length, bool stampPerStatement)
    {
        var batch = new BatchClassification();

        // ✅ PHASE 3: Track prepared statement per table for fast repeated parsing
        Dictionary<string, PreparedInsertStatement?> preparedStatements = [];

        // Session 127: per-batch memo of the last canonical UPDATE shape and its bucket, so a batch of
        // same-shape statements resolves the table, the two columns and the bucket once.
        UpdateShapeMemo updateShape = default;
        string? lastUpdateTable = null;
        BatchOperationList<(string, string?, object?, string?, DataStructures.UpdateSet)>? lastUpdateList = null;

        // Perf #882-style: per-batch memo of the last canonical DELETE shape with its verified statement
        // prefix, so a batch of same-shape DELETE statements re-verifies the prefix with one vectorized
        // span compare instead of re-scanning and re-resolving per statement.
        CanonicalDeleteShapeMemo deleteMemo = default;

        // Session 130 (Lever C): the four statement kinds a classification can hold. Once two of them have been
        // seen the batch cannot be homogeneous — the grouped executor is off the table and the dispatcher runs
        // the statements one by one — so the buckets built so far are released and the rest of the batch is not
        // classified at all. The kinds only ever accumulate, so stopping at the second one reaches the same
        // IsHomogeneous verdict the full pass would have reached, without its work.
        bool sawInsert = false, sawUpdate = false, sawDelete = false, sawNonInsert = false;

        long rangeParseStart = stampPerStatement ? 0L : Diagnostics.WritePathProfiler.Stamp();
        for (int i = start; i < start + length; i++)
        {
            var sql = statements[i];
            // §2 instrumentation (2026-09-14): the batch dispatcher's own cost — statement classification and
            // the per-table parse passes below — was invisible, so a stage report looked complete while a
            // large share of the wall time was spent here. Only the classification, not the DML (which the
            // table layer stamps itself), so nothing is double counted.
            long batchParseStart = stampPerStatement ? Diagnostics.WritePathProfiler.Stamp() : 0L;

            // Verb dispatch (perf #882-style): the first non-whitespace character decides which classifier
            // scans the statement. A DELETE used to pay the UPDATE classifier's full canonical scan first
            // (the scanner reads it as "UPDATE with an empty SET column" and declines), so every canonical
            // DELETE was scanned twice before the DELETE classifier ever saw it.
            ReadOnlySpan<char> verbSpan = sql.AsSpan().TrimStart();
            char verb = verbSpan.Length > 0 ? verbSpan[0] : '\0';
            if (verb is 'D' or 'd')
            {
                ClassifyDeleteStatement(sql, batch, length, ref deleteMemo, ref sawDelete, ref sawNonInsert);
            }
            else if (IsInsertStatement(sql))
            {
                // ✅ PHASE 3: Fast path — parse directly into column-ordered object[] rows
                var parsed = ParseInsertStatementFastToArray(sql, preparedStatements);
                if (parsed.HasValue)
                {
                    var (bucketKey, tableName, prepared, values) = parsed.Value;

                    if (!batch.InsertsByShape.TryGetValue(bucketKey, out var bucket))
                    {
                        bucket = new InsertBucket(tableName, prepared);
                        batch.InsertsByShape[bucketKey] = bucket;
                    }

                    bucket.Rows.Add(values);
                    sawInsert = true;
                }
                else
                {
                    batch.NonInserts.Add(sql);
                    sawNonInsert = true;
                }
            }
            else if (TryParseUpdateForBatch(sql, ref updateShape, out var updTableName, out var updOperation))
            {
                if (!string.Equals(updTableName, lastUpdateTable, StringComparison.Ordinal))
                {
                    if (!batch.UpdatesByTable.TryGetValue(updTableName, out var updList))
                    {
                        // Capacity hint = the range's statement count: this table's bucket can never hold more,
                        // and on a homogeneous sequential batch it is exactly what the bucket ends up needing
                        // (session 79); a parallel chunk hints its own chunk length instead of the whole batch.
                        updList = new BatchOperationList<(string, string?, object?, string?, DataStructures.UpdateSet)>(length);
                        batch.UpdatesByTable[updTableName] = updList;
                    }

                    lastUpdateTable = updTableName;
                    lastUpdateList = updList;
                }

                lastUpdateList!.Add(updOperation);
                sawUpdate = true;
            }
            else if (TryParseDeleteForBatch(sql, ref deleteMemo, out var delTableName, out var delWhere, out var delCol, out var delStatement, out var delLiteralStart))
            {
                if (!batch.DeletesByTable.TryGetValue(delTableName, out var delList))
                {
                    delList = new BatchOperationList<BatchDeleteOperation>(length);
                    batch.DeletesByTable[delTableName] = delList;
                }

                delList.Add(new BatchDeleteOperation(delWhere, delCol, delStatement, delLiteralStart));
                sawDelete = true;
            }
            else
            {
                batch.NonInserts.Add(sql);
                sawNonInsert = true;
            }

            if (stampPerStatement)
            {
                Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Parse, batchParseStart);
            }

            if ((sawInsert ? 1 : 0) + (sawUpdate ? 1 : 0) + (sawDelete ? 1 : 0) + (sawNonInsert ? 1 : 0) >= 2)
            {
                // Mixed batch: two kinds are present, so IsHomogeneous reads false and the dispatcher runs the
                // statements one by one; the rented arrays go back to the pool now rather than lingering until
                // GC, and the remaining statements are left unclassified — their buckets would be discarded too.
                ReleaseRentedBuckets(batch);
                break;
            }
        }

        if (!stampPerStatement)
        {
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Parse, rangeParseStart);
        }

        return batch;
    }

    /// <summary>
    /// Classifies one DELETE-verb statement into the batch's DELETE bucket (verb dispatch: a DELETE never pays the
    /// UPDATE classifier's scan). The bucket memo collapses the per-statement dictionary lookup to one reference
    /// compare (the same pattern the UPDATE classifier's lastUpdateTable/lastUpdateList memoises, session 127).
    /// </summary>
    private void ClassifyDeleteStatement(
        string sql,
        BatchClassification batch,
        int length,
        ref CanonicalDeleteShapeMemo deleteMemo,
        ref bool sawDelete,
        ref bool sawNonInsert)
    {
        if (TryParseDeleteForBatch(sql, ref deleteMemo, out var delTableName, out var delWhere, out var delCol, out var delStatement, out var delLiteralStart))
        {
            // The memo hands back the registry's own table-name string, so the per-statement dictionary
            // lookup collapses to one reference compare.
            if (!ReferenceEquals(deleteMemo.BucketTableName, delTableName))
            {
                if (!batch.DeletesByTable.TryGetValue(delTableName, out var delList))
                {
                    delList = new BatchOperationList<BatchDeleteOperation>(length);
                    batch.DeletesByTable[delTableName] = delList;
                }

                deleteMemo.BucketTableName = delTableName;
                deleteMemo.Bucket = delList;
            }

            deleteMemo.Bucket!.Add(new BatchDeleteOperation(delWhere, delCol, delStatement, delLiteralStart));
            sawDelete = true;
        }
        else
        {
            batch.NonInserts.Add(sql);
            sawNonInsert = true;
        }
    }

    /// <summary>
    /// Merges the per-chunk classifications of <see cref="ClassifyBatchStatementsParallel"/> into the one
    /// classification the dispatcher consumes, in chunk order so the caller's statement order is preserved
    /// (session 130, Lever B).
    /// <para>
    /// INSERT buckets are keyed by their schema key: the first chunk's <see cref="InsertBucket.Prepared"/> is
    /// kept — the key fixes the column list, and <c>_insertStatementCache</c> hands out one prepared statement
    /// per key — and the rows are appended in chunk order. UPDATE and DELETE buckets and <c>NonInserts</c> are
    /// appended in chunk order, and each chunk's rented bucket is released once it was copied. A chunk that
    /// stopped early on a mixed batch left its released (empty) buckets in its dictionaries on purpose: the
    /// merged dictionary keeps the key, so <see cref="BatchClassification.IsHomogeneous"/> still counts that
    /// kind and reads false exactly as the sequential pass would.
    /// </para>
    /// </summary>
    /// <param name="chunks">The per-chunk classifications, in statement order.</param>
    /// <returns>The merged classification.</returns>
    private static BatchClassification MergeClassifications(BatchClassification[] chunks)
    {
        var merged = new BatchClassification();
        foreach (var chunk in chunks)
        {
            foreach (var (key, bucket) in chunk.InsertsByShape)
            {
                if (!merged.InsertsByShape.TryGetValue(key, out var target))
                {
                    target = new InsertBucket(bucket.TableName, bucket.Prepared);
                    merged.InsertsByShape[key] = target;
                    target.Rows.Capacity = bucket.Rows.Count;
                }

                target.Rows.AddRange(bucket.Rows);
            }

            foreach (var (tableName, ops) in chunk.UpdatesByTable)
            {
                if (!merged.UpdatesByTable.TryGetValue(tableName, out var target))
                {
                    target = new BatchOperationList<(string, string?, object?, string?, DataStructures.UpdateSet)>(ops.Count);
                    merged.UpdatesByTable[tableName] = target;
                }

                target.AddRange(ops);
                ops.Release();
            }

            foreach (var (tableName, deletes) in chunk.DeletesByTable)
            {
                if (!merged.DeletesByTable.TryGetValue(tableName, out var target))
                {
                    target = new BatchOperationList<BatchDeleteOperation>(deletes.Count);
                    merged.DeletesByTable[tableName] = target;
                }

                target.AddRange(deletes);
                deletes.Release();
            }

            if (chunk.NonInserts.Count > 0)
            {
                merged.NonInserts.AddRange(chunk.NonInserts);
            }
        }

        return merged;
    }

    /// <summary>
    /// Returns the backing arrays of the classified UPDATE and DELETE buckets to <see cref="ArrayPool{T}"/>.
    /// The executor calls <see cref="BatchOperationList{T}.Release"/> for every bucket it runs; a classification
    /// that stopped early because the batch is mixed (session 130) never reaches the executor, so it returns the
    /// arrays here. The buckets stay in their dictionaries (empty after release), which is what keeps
    /// <see cref="BatchClassification.IsHomogeneous"/> reading false.
    /// </summary>
    /// <param name="batch">The classification that stopped early.</param>
    private static void ReleaseRentedBuckets(BatchClassification batch)
    {
        foreach (var ops in batch.UpdatesByTable.Values)
        {
            ops.Release();
        }

        foreach (var deletes in batch.DeletesByTable.Values)
        {
            deletes.Release();
        }
    }

    /// <summary>
    /// Executes a classified batch: the INSERT rows (column-ordered arrays), the grouped UPDATEs and
    /// DELETEs, then the statements no fast path claimed, through the shared parser. Both batch dispatchers
    /// call this inside the write lock and inside their own transaction — the caller owns begin, commit and
    /// rollback, and calls <see cref="FinishClassifiedBatch"/> once the commit succeeded.
    /// </summary>
    /// <param name="batch">The classification to execute.</param>
    /// <param name="hasSchemaChange">
    /// Whether the batch holds a schema-changing command, as the dispatcher's pre-scan decided: the classified
    /// path sets the schema-dirty flag and saves the metadata once at the end instead of re-testing every
    /// statement for it.
    /// </param>
    private void ExecuteClassifiedBatch(BatchClassification batch, bool hasSchemaChange)
    {
        foreach (var bucket in batch.InsertsByShape.Values)
        {
            if (!tables.TryGetValue(bucket.TableName, out var table))
            {
                continue;
            }

            if (table is DataStructures.Table concreteInsert)
            {
                // Dedicated fast path: column-ordered object[] rows (no dictionaries). The prepared
                // statement carries the statement's own column order — the table layer re-maps those names
                // to table positions, so a permuted or partial list is assigned by name, as SQLite does.
                concreteInsert.InsertBatch(bucket.Rows.ToArray(), bucket.Prepared.Columns);
            }
            else
            {
                // Fallback for other ITable implementations
                table.InsertBatch(RowsToDictionaryList(table, bucket.Rows));
            }
        }

        // ✅ PERF: Batch UPDATE — single lock per table instead of per-statement
        foreach (var (tableName, ops) in batch.UpdatesByTable)
        {
            try
            {
                if (tables.TryGetValue(tableName, out var tbl) && tbl is DataStructures.Table concreteUpdate)
                {
                    // The classifier already builds the core's operation shape and resolves a canonical
                    // statement's key, so the list is handed straight over: no re-listing, no WHERE rebuild and
                    // no second parse of a predicate the classifier had already split (session 76).
                    concreteUpdate.UpdateMultiplePrepared(ops);
                }
            }
            finally
            {
                // The bucket is ArrayPool-backed (session 79): it goes back even when the table lookup
                // failed or the update threw, or the pool would keep this batch's operations alive.
                ops.Release();
            }
        }

        // ✅ PERF: Batch DELETE — single lock per table instead of per-statement
        foreach (var (tableName, deletes) in batch.DeletesByTable)
        {
            try
            {
                if (tables.TryGetValue(tableName, out var tbl) && tbl is DataStructures.Table concreteDelete)
                {
                    // Canonical batches go through the structured path: the literal is still a span into its
                    // statement (no per-statement string was materialised), so the table layer parses the key
                    // straight off it — no WHERE rebuild and no re-parse. NOSONAR:S125 - prose description:
                    // any non-canonical statement forces the string form for the whole table, not
                    // commented-out code.
                    bool allCanonical = true;
                    foreach (var op in deletes)
                    {
                        if (!op.IsCanonical)
                        {
                            allCanonical = false;
                            break;
                        }
                    }

                    if (allCanonical)
                    {
                        concreteDelete.DeleteMultipleKeysStructured(deletes);
                    }
                    else
                    {
                        var wheres = new List<string>(deletes.Count);
                        foreach (var op in deletes)
                        {
                            wheres.Add(op.Where.Length > 0 ? op.Where : op.Column + " = " + op.MaterializeLiteral());
                        }

                        concreteDelete.DeleteMultiple(wheres);
                    }
                }
            }
            finally
            {
                // ArrayPool-backed bucket (session 79) — returned even when the table lookup failed.
                deletes.Release();
            }
        }

        if (batch.NonInserts.Count > 0)
        {
            var sqlParser = GetSharedSqlParser();

            foreach (var sql in batch.NonInserts)
            {
                sqlParser.Execute(sql, null);
            }
        }

        if (!isReadOnly && hasSchemaChange)
        {
            _schemaDirty = true;
            SaveMetadata();
        }
    }

    /// <summary>
    /// The bookkeeping both dispatchers owe once the DML and the commit are done: refresh the inserted
    /// tables' row counts from disk so the rows are visible, and mark the metadata dirty so the
    /// compiled-query path flushes before it reads. Shared (2026-09-27, session 75) — the async dispatcher
    /// had neither, so a batch through it left the count and the dirty flag stale.
    /// </summary>
    /// <param name="batch">The classification that was executed.</param>
    private void FinishClassifiedBatch(BatchClassification batch)
    {
        if (batch.InsertsByShape.Count > 0)
        {
            // ✅ FIX: Force tables to refresh row count from disk to ensure visibility. A table can own
            // several shapes, so refresh each table once.
            HashSet<string> refreshed = new(StringComparer.OrdinalIgnoreCase);
            foreach (var tableName in batch.InsertsByShape.Values.Select(bucket => bucket.TableName))
            {
                if (refreshed.Add(tableName) && tables.TryGetValue(tableName, out var table))
                {
                    table.RefreshRowCount();
                }
            }
        }

        // ✅ FIX: Set metadata dirty flag to ensure ExecuteCompiledQuery flushes before reading
        if (batch.InsertsByShape.Count > 0 || batch.NonInserts.Count > 0)
        {
            _metadataDirty = true;
        }
    }

    /// <summary>
    /// Splits the parenthesised column list of an INSERT statement into its column names, stripping
    /// SQLite's optional quoting (<c>"c"</c>, <c>[c]</c>, <c>`c`</c>).
    /// </summary>
    /// <param name="list">The text between the parentheses.</param>
    /// <returns>The names, or <c>null</c> for an empty name or an empty list — the caller then sends the
    /// whole statement to the general parser instead of mis-mapping it here.</returns>
    private static List<string>? ParseColumnList(ReadOnlySpan<char> list)
    {
        List<string> columns = [];
        int nameStart = 0;

        for (int i = 0; i <= list.Length; i++)
        {
            if (i != list.Length && list[i] != ',')
            {
                continue;
            }

            var column = list[nameStart..i].Trim().ToString();
            if (column.Length == 0)
            {
                return null;
            }

            if (column.Length >= 2 &&
                ((column[0] == '"' && column[^1] == '"') ||
                 (column[0] == '[' && column[^1] == ']') ||
                 (column[0] == '`' && column[^1] == '`')))
            {
                column = column[1..^1];
            }

            columns.Add(column);
            nameStart = i + 1;
        }

        return columns.Count == 0 ? null : columns;
    }

    /// <summary>
    /// Converts column-ordered object[] rows to dictionaries. Fallback for ITable
    /// implementations that do not expose the dedicated array-based InsertBatch fast path.
    /// </summary>
    private static List<Dictionary<string, object>> RowsToDictionaryList(SharpCoreDB.Interfaces.ITable table, List<object[]> rows)
    {
        var result = new List<Dictionary<string, object>>(rows.Count);
        var columns = table.Columns;
        foreach (var values in rows)
        {
            var row = new Dictionary<string, object>(values.Length);
            for (int i = 0; i < values.Length; i++)
            {
                row[columns[i]] = values[i];
            }
            result.Add(row);
        }

        return result;
    }

    /// <summary>
    /// ✅ PHASE 3: Fast INSERT parsing using prepared statement cache.
    /// Reuses cached table metadata and column indices for repeated inserts.
    /// ✅ FIX: Added error handling and validation to prevent concurrent execution issues.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private (string tableName, Dictionary<string, object> row)? ParseInsertStatementFast(
        string sql, 
        Dictionary<string, PreparedInsertStatement?> preparedCache)
    {
        try
        {
            // The target is read through the shared identifier scanner: any whitespace between the keywords,
            // and a newline/tab between the name and the column list, are legal SQL — the previous "up to the
            // next space" scan read the table name into the string literal's first space.
            var insertSql = sql.AsSpan();
            if (!SqlIdentifierScanner.TryFindInsertTarget(insertSql, out int tableStart, out int tableEnd))
            {
                return null;
            }

            var tableName = SqlIdentifierScanner.IdentifierText(insertSql[tableStart..tableEnd]);

            if (!tables.ContainsKey(tableName))
                return null;

            // ✅ PHASE 3: Get or create prepared statement from cache
            // ✅ FIX: Lock cache access per table to prevent concurrent modification during creation
            if (!preparedCache.TryGetValue(tableName, out var prepared))
            {
                prepared = GetOrCreatePreparedInsert(tableName);
                preparedCache[tableName] = prepared;
            }
            
            if (prepared == null)
            {
                // Fall back to original parsing
                return ParseInsertStatement(sql);
            }

            // Find VALUES clause
            var rest = insertSql[tableEnd..];
            var valuesIdx = rest.IndexOf("VALUES", StringComparison.OrdinalIgnoreCase);
            if (valuesIdx < 0) return null;

            var valuesClause = rest.Slice(valuesIdx + "VALUES".Length).Trim();
            
            // Remove outer parentheses
            if (valuesClause.Length > 2 && valuesClause[0] == '(' && valuesClause[^1] == ')')
            {
                valuesClause = valuesClause[1..^1];
            }
            
            // ✅ FIX: Validate valuesClause before parsing to catch malformed SQL early
            if (valuesClause.IsEmpty || valuesClause.IsWhiteSpace())
            {
                return null; // Let fallback handle it
            }
            
            // ✅ PHASE 3: Use prepared statement's fast parser
            var row = prepared.ParseValues(valuesClause);
            
            return (tableName, row);
        }
        catch (Exception ex) // NOSONAR:S1481 - exception variable is used in #if DEBUG logging
        {
            // ✅ FIX: Log parsing failures for debugging concurrent issues
#if DEBUG
            Console.WriteLine($"[ParseInsertStatementFast] Failed to parse '{sql}': {ex.Message}");
#endif
            // Fall back to original parsing on any error
            return ParseInsertStatement(sql);
        }
    }

    /// <summary>
    /// Fast INSERT parsing that produces a column-ordered <c>object[]</c> instead of a dictionary.
    /// Used by the dedicated SQL batch-INSERT fast path (<see cref="ExecuteBatchSQL"/>).
    /// </summary>
    /// <param name="sql">The INSERT statement.</param>
    /// <param name="preparedCache">The per-batch prepared-statement cache, filled on first use.</param>
    /// <returns>
    /// The bucket key (the prepared statement's schema key, unique per table <em>and</em> column shape),
    /// the table name, the prepared statement whose column order the values are in, and the values.
    /// </returns>
    /// <remarks>
    /// An explicit column list (<c>INSERT INTO t (b, a) VALUES (…)</c>) is read and kept as the value order:
    /// SQLite assigns VALUES by name, so ignoring the list wrote a permuted or partial one positionally
    /// against the table's own column order — a silent wrong row rather than an error. Measured before the
    /// fix (session 75): <c>INSERT INTO shapes (score, id, name) VALUES (9.5, 1, 'perm')</c> stored
    /// <c>id=0 name=1 score=0</c>. The table layer re-maps the list's names to table positions
    /// (<c>Table.InsertBatch(rows, columnOrder)</c>), so the values only have to stay in the statement's
    /// order, and a shape of its own keeps a bucket of its own.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private (string bucketKey, string tableName, PreparedInsertStatement prepared, object[] values)? ParseInsertStatementFastToArray(
        string sql,
        Dictionary<string, PreparedInsertStatement?> preparedCache)
    {
        try
        {
            var insertSql = sql.AsSpan();
            if (!SqlIdentifierScanner.TryFindInsertTarget(insertSql, out int tableStart, out int tableEnd))
            {
                return null;
            }

            var tableName = SqlIdentifierScanner.IdentifierText(insertSql[tableStart..tableEnd]);
            if (!tables.TryGetValue(tableName, out var targetTable) || GeneratedColumnWrites.HasWriteRestrictedColumns(targetTable))
                return null; // a generated column: the statement path checks the column list and leaves it out of an implicit one

            // Find the VALUES clause, and before it the optional explicit column list. Only parsed when
            // it is present, so a list-less batch allocates nothing extra.
            var rest = insertSql.Slice(tableEnd);
            var valuesIdx = rest.IndexOf("VALUES", StringComparison.OrdinalIgnoreCase);
            if (valuesIdx < 0) return null;

            List<string>? statementColumns = null;
            var beforeValues = rest[..valuesIdx];
            int listOpen = beforeValues.IndexOf('(');
            if (listOpen >= 0)
            {
                int listClose = beforeValues.LastIndexOf(')');
                if (listClose <= listOpen)
                {
                    return null;
                }

                statementColumns = ParseColumnList(beforeValues[(listOpen + 1)..listClose]);
                if (statementColumns is null)
                {
                    return null;
                }
            }

            PreparedInsertStatement? prepared;
            if (statementColumns is null)
            {
                if (!preparedCache.TryGetValue(tableName, out prepared))
                {
                    prepared = GetOrCreatePreparedInsert(tableName);
                    preparedCache[tableName] = prepared;
                }
            }
            else
            {
                // A shape of its own. The global prepared-statement cache is keyed by the schema key
                // ("table:col,col,…"), so it already separates shapes and there is no second key format to
                // keep in sync here; the returned statement's SchemaKey is the bucket key.
                prepared = GetOrCreatePreparedInsert(tableName, statementColumns);
            }

            if (prepared == null)
            {
                return null;
            }

            var valuesClause = rest.Slice(valuesIdx + "VALUES".Length).Trim();

            // Remove outer parentheses
            if (valuesClause.Length > 2 && valuesClause[0] == '(' && valuesClause[^1] == ')')
            {
                valuesClause = valuesClause[1..^1];
            }

            if (valuesClause.IsEmpty || valuesClause.IsWhiteSpace())
            {
                return null;
            }

            var values = prepared.ParseValuesToArray(valuesClause);
            return (prepared.SchemaKey, tableName, prepared, values);
        }
        catch
        {
            // Fall back to the generic path on any parse error
            return null;
        }
    }

    /// <summary>
    /// Parses an INSERT statement to extract table name and row data.
    /// </summary>
    private (string tableName, Dictionary<string, object> row)? ParseInsertStatement(string sql)
    {
        try
        {
            if (!SqlIdentifierScanner.TryFindInsertTarget(sql, out int tableStart, out int tableEnd))
            {
                return null;
            }

            var tableName = SqlIdentifierScanner.IdentifierText(sql.AsSpan(tableStart, tableEnd - tableStart));

            if (!tables.ContainsKey(tableName))
                return null;
            
            var rest = sql[tableEnd..];
            List<string>? insertColumns = null;
            
            if (rest.TrimStart().StartsWith('('))
            {
                var colStart = rest.IndexOf('(') + 1;
                var colEnd = rest.IndexOf(')', colStart);
                var colStr = rest[colStart..colEnd];
                insertColumns = [.. SqlInPredicate.SplitTopLevelComma(colStr).Select(c => SqlIdentifierScanner.IdentifierText(c.Trim()))];
                rest = rest[(colEnd + 1)..];
            }

            var valuesStart = rest.IndexOf("VALUES", StringComparison.OrdinalIgnoreCase) + "VALUES".Length;
            var valuesStr = rest[valuesStart..].Trim().TrimStart('(').TrimEnd(')');

            // Keep the quotes: SqlParser.ParseValue reads literal syntax (one pair off, '' collapsed). Trimming
            // them here stripped every edge quote and left the doubling in place, so a value ending in a quote
            // lost it — known issue 7's shape.
            var values = SqlInPredicate.SplitTopLevelComma(valuesStr).Select(v => v.Trim()).ToList();
            
            Dictionary<string, object> row = [];
            var table = tables[tableName];

            if (insertColumns is null)
            {
                int valueIdx = 0;
                for (int i = 0; i < table.Columns.Count; i++)
                {
                    var col = table.Columns[i];

                    // Skip the hidden storage columns (_rowid and, in VirtualInteger mode, __scdb_vrowid);
                    // they are generated by the table's insert path.
                    if (SharpCoreDB.Services.SqlParser.IsHiddenStorageColumn(table, col))
                        continue;

                    var type = table.ColumnTypes[i];
                    var parsedValue = SqlParser.ParseValue(values[valueIdx], type) ?? DBNull.Value;
                    row[col] = parsedValue;
                    valueIdx++;
                }
            }
            else
            {
                for (int i = 0; i < insertColumns.Count; i++)
                {
                    var col = insertColumns[i];
                    var idx = table.Columns.IndexOf(col);
                    var type = table.ColumnTypes[idx];
                    row[col] = SqlParser.ParseValue(values[i], type) ?? DBNull.Value;
                }
            }

            return (tableName, row);
        }
        catch
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task ExecuteBatchSQLAsync(IEnumerable<string> sqlStatements, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sqlStatements);
        
        var statements = sqlStatements as string[] ?? [.. sqlStatements];
        if (statements.Length == 0) return;
        statements = SqlQualifiedNames.Normalize(statements);

        var (hasSelect, hasSchemaChange) = PreScanBatchStatements(statements);
        if (hasSelect)
        {
            foreach (var sql in statements)
            {
                await ExecuteSQLAsync(sql, cancellationToken);
            }
            return;
        }

        // §5.5 (ii) follow-up (session 75): this dispatcher used to classify with the dictionary-based
        // `ParseInsertStatement` and insert one dictionary row at a time, so the same batch cost 2,9× the
        // classification time and 6,2× the allocation per statement (session 73). It runs the sync
        // dispatcher's DML half now — the one shared classifier and the one shared executor.
        var batch = ClassifyBatchStatements(statements);

        // Same ordering contract as the sync dispatcher: a mixed batch is applied in the order given,
        // because the grouped executor's fixed bucket order is only valid for one kind of statement.
        if (!batch.IsHomogeneous)
        {
            foreach (var sql in statements)
            {
                await ExecuteSQLAsync(sql, cancellationToken).ConfigureAwait(false);
            }
            return;
        }

        bool startedTransaction = false;
        Task commitTask = Task.CompletedTask;
        long commitStart = 0;
        lock (_walLock)
        {
            // Same transaction contract as the sync dispatcher (and as RunInBatchTransaction): open an outer
            // transaction only when the caller does not already hold one, and then commit — and roll back —
            // only what this call started. Before session 75 this method called BeginTransaction()
            // unconditionally, and every provider throws "Transaction already in progress" on a second begin,
            // so an async batch inside a caller's transaction failed where the sync sibling worked.
            var isInTransactionBefore = storage.IsInTransaction;
            startedTransaction = !isInTransactionBefore;

            if (startedTransaction)
            {
                storage.BeginTransaction();
            }

            try
            {
                ExecuteClassifiedBatch(batch, hasSchemaChange);

                // §5.5 instrumentation (2026-09-27): the async commit, from the launch to the await. This path
                // has no separate transaction-buffer flush, so it has no CommitBuffer twin of the sync one.
                if (startedTransaction)
                {
                    commitStart = SharpCoreDB.Diagnostics.WritePathProfiler.Stamp();
                    commitTask = storage.CommitAsync();
                }
            }
            catch
            {
                if (startedTransaction)
                {
                    storage.Rollback();
                }

                throw;
            }
        }

        await commitTask;

        if (startedTransaction)
        {
            SharpCoreDB.Diagnostics.WritePathProfiler.Add(SharpCoreDB.Diagnostics.WritePathProfiler.Stage.Commit, commitStart);
        }

        FinishClassifiedBatch(batch);
    }

    /// <summary>
    /// Bulk insert operation optimized for large data imports (10K-1M rows).
    /// </summary>
    public async Task BulkInsertAsync(
        string tableName, 
        List<Dictionary<string, object>> rows, 
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        ArgumentNullException.ThrowIfNull(rows);
        
        if (rows.Count == 0) return;
        if (isReadOnly) throw new ReadOnlyDatabaseException("Cannot insert in readonly mode");
        if (!tables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException($"Table '{tableName}' does not exist");

        if ((config?.UseOptimizedInsertPath ?? false) || rows.Count > 5000)
        {
            await BulkInsertOptimizedInternalAsync(tableName, rows, table, cancellationToken);
            return;
        }

        int batchSize = (config?.HighSpeedInsertMode ?? false)
            ? config.GroupCommitSize
            : 100;

        await Task.Run(() =>
        {
            lock (_walLock)
            {
                storage.BeginTransaction();
                
                try
                {
                    for (int i = 0; i < rows.Count; i += batchSize)
                    {
                        int remaining = rows.Count - i;
                        int chunkSize = Math.Min(batchSize, remaining);
                        var chunk = rows.GetRange(i, chunkSize);
                        
                        table.InsertBatch(chunk);
                        
                        if ((config?.HighSpeedInsertMode ?? false) && 
                            (i + chunkSize) % (config?.GroupCommitSize ?? 1000) == 0)
                        {
                            storage.FlushTransactionBuffer();
                        }
                    }
                    
                    storage.CommitAsync().GetAwaiter().GetResult();
                }
                catch
                {
                    storage.Rollback();
                    throw;
                }
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Optimized bulk insert with StreamingRowEncoder (zero-allocation).
    /// ✅ FIXED: Added progress tracking and infinite loop protection.
    /// </summary>
    private async Task BulkInsertOptimizedInternalAsync(
        string tableName,
        List<Dictionary<string, object>> rows,
        ITable table,
        CancellationToken cancellationToken)
    {
        _ = tableName;
        
        await Task.Run(() =>
        {
            lock (_walLock)
            {
                storage.BeginTransaction();
                
                try
                {
                    using var encoder = new Optimizations.StreamingRowEncoder(
                        table.Columns,
                        table.ColumnTypes,
                        64 * 1024);

                    List<long> allPositions = new(rows.Count);
                    
                    // ✅ FIX: Track progress to detect infinite loops
                    int totalRowsProcessed = 0;
                    int batchCount = 0;
                    const int MAX_BATCHES = 10000; // Safety limit

                    for (int i = 0; i < rows.Count; i++)
                    {
                        var row = rows[i];
                        
                        if (!encoder.EncodeRow(row))
                        {
                            // Buffer full - flush batch
                            var batchData = encoder.GetBatchData();
                            var batchRowCount = encoder.GetRowCount();
                            
                            if (batchRowCount > 0)
                            {
                                long[] positions = table.InsertBatchFromBuffer(batchData, batchRowCount);
                                allPositions.AddRange(positions);
                                totalRowsProcessed += batchRowCount;
                                batchCount++;
                                
#if DEBUG
                                if (batchCount % 10 == 0)
                                {
                                    Console.WriteLine($"[BulkInsertOptimized] Batch {batchCount}: {totalRowsProcessed}/{rows.Count} rows processed");
                                }
#endif
                                
                                // ✅ SAFETY: Infinite loop protection
                                if (batchCount > MAX_BATCHES)
                                {
                                    throw new InvalidOperationException(
                                        $"Infinite loop detected: {batchCount} batches processed but only {totalRowsProcessed} rows completed out of {rows.Count}");
                                }
                            }
                            
                            encoder.Reset();
                            
                            // Re-encode current row after reset
                            if (!encoder.EncodeRow(row))
                            {
                                throw new InvalidOperationException(
                                    $"Row {i} is too large to fit in batch buffer (max 64KB)");
                            }
                        }
                    }

                    // Flush final batch
                    if (encoder.GetRowCount() > 0)
                    {
                        var batchData = encoder.GetBatchData();
                        var batchRowCount = encoder.GetRowCount();
                        
                        long[] positions = table.InsertBatchFromBuffer(batchData, batchRowCount);
                        allPositions.AddRange(positions);
                        totalRowsProcessed += batchRowCount;
                        // Note: batchCount not incremented here as it's only used for progress tracking above
                    }
                    
#if DEBUG
                    Console.WriteLine($"[BulkInsertOptimized] Complete: {batchCount} batches, {totalRowsProcessed} rows, {allPositions.Count} positions");
#endif
                    
                    // ✅ VERIFICATION: Ensure all rows were processed
                    if (totalRowsProcessed != rows.Count)
                    {
                        Console.WriteLine($"⚠️  Warning: Expected {rows.Count} rows but processed {totalRowsProcessed}");
                    }
                    
                    storage.CommitAsync().GetAwaiter().GetResult();
                }
                catch
                {
                    storage.Rollback();
                    throw;
                }
            }
        }, cancellationToken);
    }
}
