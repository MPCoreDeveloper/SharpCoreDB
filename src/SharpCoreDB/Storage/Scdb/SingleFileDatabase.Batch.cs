// <copyright file="SingleFileDatabase.Batch.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;

/// <summary>
/// Batch SQL execution for SingleFileDatabase.
/// ✅ CRITICAL FIX: Groups INSERTs into single transaction instead of per-statement
/// Previously: 1K statements = 1K separate SQL executions = 10x slower than LiteDB
/// Now: Batch transaction with INSERT grouping
/// </summary>
internal static class SingleFileDatabaseBatchExtension
{
    // ✅ NEW: Cache for prepared INSERT statements to avoid repeated parsing.
    // The key carries the table's COLUMN SIGNATURE, not just its name: this cache is static, so a
    // name-only key let two databases whose tables share a name but not a shape poison each other —
    // the second database's rows were mapped through the first's column list, which surfaced as
    // "Column 'name' cannot be NULL" on a perfectly valid INSERT (caught by the wider suite when two
    // single-file tests used `docs` with different columns). Including the columns and their types makes
    // the entry valid for exactly one shape; two databases with the same shape may still share it.
    private static readonly Dictionary<string, PreparedInsertStatement> _insertStatementCache = new();
    private static readonly object _cacheLock = new object();

    /// <summary>
    /// Characters that end the table name in an INSERT statement, as a static <see cref="SearchValues{T}"/>
    /// (audit #9, 2026-12-16): the collection expression it replaces allocated a fresh <c>char[4]</c> per
    /// INSERT statement.
    /// </summary>
    private static readonly SearchValues<char> InsertTableNameStopChars = SearchValues.Create(" (\t\n".AsSpan());

    /// <summary>Upper bound on cached shapes, so a schema-churning caller cannot grow it without limit.</summary>
    private const int InsertStatementCacheCapacity = 256;

    /// <summary>The cache key for a table's INSERT shape: name + ordered columns + their types.</summary>
    private static string InsertShapeKey(string tableName, List<string> columns, List<DataType> columnTypes) =>
        string.Concat(
            tableName,
            "\u001F",
            string.Join(",", columns),
            "\u001F",
            string.Join(",", columnTypes));

    /// <summary>
    /// Prepared INSERT statement metadata for fast repeated inserts.
    /// Caches column definitions to avoid repeated lookups.
    /// </summary>
    private class PreparedInsertStatement
    {
        public string TableName { get; set; } = string.Empty;
        public List<string> Columns { get; set; } = new();
        public List<DataType> ColumnTypes { get; set; } = new();
        public Dictionary<string, int> ColumnIndexMap { get; set; } = new();
    }

    // ✅ FIX: Static lock for cross-instance synchronization
    // Using reflection to get instance lock is unreliable - use static lock instead
    private static readonly Lock _staticBatchLock = new();

    /// <summary>
    /// Optimized batch SQL execution with transaction grouping.
    /// Parses INSERT statements, groups them by table, and executes as single transaction.
    /// ✅ FIX: Uses static lock to ensure proper serialization across concurrent calls.
    /// ✅ PERFORMANCE: Disables auto-flush during batch, single flush at end.
    /// </summary>
    public static void ExecuteBatchSQLOptimized(
        SingleFileDatabase database, 
        IEnumerable<string> sqlStatements)
    {
        ArgumentNullException.ThrowIfNull(sqlStatements);
        
        var statements = sqlStatements as string[] ?? [.. sqlStatements];
        if (statements.Length == 0) return;
        statements = SqlQualifiedNames.Normalize(statements);

        // ✅ FIX: Use static lock instead of reflection-based instance lock
        // Reflection could fail silently, creating a new lock each time (no synchronization!)
        lock (_staticBatchLock)
        {
            var storageProvider = database.StorageProvider;
            // Issue #343: direct internal accessor instead of reflection + dynamic dispatch,
            // which fail under Native AOT / trimming.
            var tableDirectoryManager = database.TableDirectoryManager;

            var isInTransactionBefore = storageProvider.IsInTransaction;
            
            // ✅ Phase 4.2: Begin BlockRegistry batch to defer all flushes until end
            if (storageProvider is SingleFileStorageProvider singleFileProvider)
            {
                var blockRegistry = singleFileProvider.BlockRegistry;
                
                blockRegistry?.BeginBatch();
            }
            
            // ✅ PERFORMANCE: Collect all tables and disable auto-flush during batch
            var tablesToFlush = new HashSet<SingleFileTable>();
            var originalAutoFlushStates = new Dictionary<SingleFileTable, bool>();
            
            foreach (var table in database.Tables.Values)
            {
                if (table is SingleFileTable sft)
                {
                    originalAutoFlushStates[sft] = sft.AutoFlush;
                    sft.AutoFlush = false;
                    tablesToFlush.Add(sft);
                }
            }
            
            try
            {
                // Only start transaction if not already in one
                if (!isInTransactionBefore)
                {
                    storageProvider.BeginTransaction();
                }
                
                // ✅ Group INSERT statements by table for batch processing
                Dictionary<string, List<Dictionary<string, object>>> insertsByTable = new();
                // ✅ PHASE 2: Group UPDATE statements by table and primary key for batch processing
                Dictionary<string, Dictionary<object, Dictionary<string, object>>> updatesByTable = new();
                List<string> otherStatements = new();

                // Issue #1059: the grouped executor runs inserts, then updates, then every statement no fast path
                // claimed — in that fixed order, not the caller's. That is only safe for a homogeneous batch: a
                // [DELETE …, INSERT …] batch used to insert first and delete afterwards (so the DELETE removed the
                // row it should have preceded, or the INSERT hit the key the DELETE was meant to free).
                bool sawInsert = false, sawUpdate = false, sawOther = false;

                foreach (var sql in statements)
                {
                    var trimmed = sql.Trim();
                    var upperTrimmed = trimmed.ToUpperInvariant();
                    
                    // Check if it's an INSERT statement
                    if (upperTrimmed.StartsWith("INSERT INTO", StringComparison.OrdinalIgnoreCase))
                    {
                        // Parse INSERT and group by table
                        var parsed = ParseInsertStatement(database, trimmed);
                        if (parsed.HasValue)
                        {
                            var (tableName, row) = parsed.Value;
                            
                            if (!insertsByTable.TryGetValue(tableName, out var rows))
                            {
                                rows = new List<Dictionary<string, object>>();
                                insertsByTable[tableName] = rows;
                            }
                            
                            rows.Add(row);
                            sawInsert = true;
                        }
                        else
                        {
                            otherStatements.Add(sql);
                            sawOther = true;
                        }
                    }
                    // ✅ PHASE 2: Check if it's an UPDATE statement
                    else if (upperTrimmed.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase))
                    {
                        // Parse UPDATE and group by table + primary key
                        var parsed = ParseUpdateStatement(database, trimmed);
                        if (parsed.HasValue)
                        {
                            var (tableName, pkValue, updates) = parsed.Value;
                            
                            if (!updatesByTable.TryGetValue(tableName, out var tableUpdates))
                            {
                                tableUpdates = new Dictionary<object, Dictionary<string, object>>();
                                updatesByTable[tableName] = tableUpdates;
                            }
                            
                            // ✅ Merge updates for same primary key (last update wins)
                            if (!tableUpdates.TryGetValue(pkValue, out var existingUpdates))
                            {
                                existingUpdates = new Dictionary<string, object>();
                                tableUpdates[pkValue] = existingUpdates;
                            }
                            
                            foreach (var kvp in updates)
                            {
                                existingUpdates[kvp.Key] = kvp.Value;
                            }

                            sawUpdate = true;
                        }
                        else
                        {
                            otherStatements.Add(sql);
                            sawOther = true;
                        }
                    }
                    else
                    {
                        otherStatements.Add(sql);
                        sawOther = true;
                    }
                }

                // Issue #1059: a mixed batch runs its statements one by one, in the caller's order — the grouped
                // executor below reorders them (inserts, then updates, then everything else). A homogeneous batch
                // keeps the grouped fast path it always had.
                bool isHomogeneousBatch =
                    (sawInsert ? 1 : 0) + (sawUpdate ? 1 : 0) + (sawOther ? 1 : 0) <= 1;

                if (!isHomogeneousBatch)
                {
                    foreach (var sql in statements)
                    {
                        database.ExecuteSQL(sql, null);
                    }
                }
                else
                {
                    // Execute batch inserts per table
                    // ✅ PERFORMANCE: AutoFlush already disabled - no per-op flush
                    foreach (var (tableName, rows) in insertsByTable)
                    {
                        if (database.Tables.TryGetValue(tableName, out var table))
                        {
                            table.InsertBatch(rows);
                        }
                    }

                    // ✅ PHASE 2: Execute batch updates per table (O(n) instead of O(n*m))
                    foreach (var (tableName, tableUpdates) in updatesByTable)
                    {
                        if (database.Tables.TryGetValue(tableName, out var table) && table is SingleFileTable sft)
                        {
                            sft.UpdateBatch(tableUpdates);
                        }
                    }

                    // Execute remaining statements (DELETEs, etc.)
                    // ✅ PERFORMANCE: AutoFlush disabled - no per-op flush
                    if (otherStatements.Count > 0)
                    {
                        foreach (var sql in otherStatements)
                        {
                            database.ExecuteSQL(sql, null);
                        }
                    }
                }
                
                // ✅ PERFORMANCE: Flush ALL modified table caches ONCE at end of batch
                foreach (var sft in tablesToFlush)
                {
                    sft.FlushCache();
                }
                
                // Only commit if we started the transaction
                if (!isInTransactionBefore)
                {
                    storageProvider.CommitTransactionAsync().GetAwaiter().GetResult();
                    tableDirectoryManager?.Flush();
                }
            }
            catch
            {
                try
                {
                    if (!isInTransactionBefore)
                    {
                        storageProvider.RollbackTransaction();

                        // Issue #928: a failed batch leaves no completed transaction, so its crash image must not stay
                        // behind — an image left here would later undo commits made after this one.
                        (storageProvider as SingleFileStorageProvider)?.DiscardTransactionUndoImage();
                    }
                }
                catch { /* Intentionally empty */ }
                throw;
            }
            finally
            {
                // ✅ PERFORMANCE: Restore original AutoFlush states
                foreach (var (sft, wasAutoFlush) in originalAutoFlushStates)
                {
                    sft.AutoFlush = wasAutoFlush;
                }
                
                // ✅ Phase 4.2: End BlockRegistry batch - triggers single flush for all updates
                if (storageProvider is SingleFileStorageProvider sfProvider)
                {
                    var blockRegistry = sfProvider.BlockRegistry;
                    
                    blockRegistry?.EndBatchAsync(System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                }
            }
        }
    }

    /// <summary>
    /// Parses an INSERT statement and returns (tableName, row) tuple.
    /// Uses cache for repeated inserts to same table.
    /// </summary>
    private static (string tableName, Dictionary<string, object> row)? ParseInsertStatement(
        SingleFileDatabase database, 
        string sql)
    {
        try
        {
            // Audit #9 (2026-12-16): the INTO probe reads the statement directly instead of an upper-cased copy
            // of the whole statement (a full-string allocation per INSERT), and the table-name scan uses a
            // static SearchValues needle set instead of a fresh char[4] per statement.
            var intoIndex = sql.IndexOf("INTO", StringComparison.OrdinalIgnoreCase);

            if (intoIndex < 0) return null;

            // Extract table name
            var afterInto = sql[(intoIndex + 4)..].Trim();
            var tableNameEnd = afterInto.AsSpan().IndexOfAny(InsertTableNameStopChars);
            if (tableNameEnd < 0) return null;

            var tableName = afterInto[..tableNameEnd].Trim();
            if (!database.Tables.TryGetValue(tableName, out var table) ||
                SharpCoreDB.Services.GeneratedColumnWrites.HasWriteRestrictedColumns(table))
            {
                // A generated column: the statement path checks the column list and leaves it out of an implicit one.
                return null;
            }

            // Try to get cached metadata for this table SHAPE (name + columns + types — see the field's note:
            // a name-only key mixed two databases' schemas).
            var shapeKey = InsertShapeKey(tableName, table.Columns, table.ColumnTypes);
            PreparedInsertStatement? cachedStmt;
            lock (_cacheLock)
            {
                _insertStatementCache.TryGetValue(shapeKey, out cachedStmt);
            }

            // If not cached, create and cache it
            if (cachedStmt == null)
            {
                cachedStmt = new PreparedInsertStatement
                {
                    TableName = tableName,
                    Columns = new List<string>(table.Columns),
                    ColumnTypes = new List<DataType>(table.ColumnTypes),
                    ColumnIndexMap = table.Columns
                        .Select((col, idx) => (col, idx))
                        .ToDictionary(x => x.col, x => x.idx)
                };

                lock (_cacheLock)
                {
                    if (_insertStatementCache.Count >= InsertStatementCacheCapacity)
                    {
                        _insertStatementCache.Clear();
                    }

                    _insertStatementCache[shapeKey] = cachedStmt;
                }
            }

            // Extract column list if present (must come BEFORE VALUES keyword)
            List<string>? insertColumns = null;
            var rest = afterInto;
            
            // ✅ FIX: Only treat '(' as column list if it comes BEFORE VALUES
            var valuesPosition = afterInto.IndexOf("VALUES", StringComparison.OrdinalIgnoreCase);
            var colStart = afterInto.IndexOf('(');
            
            if (colStart >= 0 && (valuesPosition < 0 || colStart < valuesPosition))
            {
                // Column list exists before VALUES clause
                var colEnd = afterInto.IndexOf(')', colStart);
                if (colEnd > colStart)
                {
                    var colStr = afterInto[(colStart + 1)..colEnd];
                    insertColumns = [.. Services.SqlInPredicate.SplitTopLevelComma(colStr).Select(c => c.Trim())];
                    rest = afterInto[(colEnd + 1)..];
                }
            }

            // Extract VALUES clause
            var valuesStart = rest.IndexOf("VALUES", StringComparison.OrdinalIgnoreCase);
            if (valuesStart < 0) return null;
            
            var valuesStr = rest[(valuesStart + 6)..].Trim();
            if (!valuesStr.StartsWith('(')) return null;
            
            // Issue #1059: the VALUES clause must be exactly ONE parenthesised tuple and the end of the statement.
            // `LastIndexOf(')')` used to be taken as the end of the tuple, so on
            // `… VALUES ('d', 'new4') ON CONFLICT (id) DO UPDATE SET …` it picked the closing parenthesis of the
            // conflict target and stored the tail of the statement as the last value (`new4') ON CONFLICT (id`),
            // while dropping the conflict clause entirely. A second tuple (`… VALUES (…), (…)`) was mangled the same
            // way. Both shapes now fall through to the statement path (null), which reads them correctly.
            var valuesEnd = FindValuesTupleEnd(valuesStr);
            if (valuesEnd <= 0) return null;

            var valuesTail = valuesStr[(valuesEnd + 1)..].Trim();
            if (valuesTail.Length > 0 && valuesTail != ";") return null;
            
            valuesStr = valuesStr[1..valuesEnd];
            
            // Parse values using cached metadata
            var values = ParseValueList(valuesStr);
            
            Dictionary<string, object> row = new();
            
            if (insertColumns is null)
            {
                // No column list: map to table columns in order (using cached metadata)
                for (int i = 0; i < Math.Min(values.Count, cachedStmt.Columns.Count); i++)
                {
                    var col = cachedStmt.Columns[i];
                    var type = cachedStmt.ColumnTypes[i];
                    var parsedValue = SqlParser.ParseValue(values[i], type) ?? DBNull.Value;
                    row[col] = parsedValue;
                }
            }
            else
            {
                // Column list provided (using cached index map for O(1) lookups)
                for (int i = 0; i < insertColumns.Count && i < values.Count; i++)
                {
                    var col = insertColumns[i];
                    if (cachedStmt.ColumnIndexMap.TryGetValue(col, out int colIndex))
                    {
                        var type = cachedStmt.ColumnTypes[colIndex];
                        row[col] = SqlParser.ParseValue(values[i], type) ?? DBNull.Value;
                    }
                }
            }

            return (tableName, row);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Finds the <c>)</c> that closes the VALUES tuple <paramref name="valuesStr"/> opens with — quotes honoured, so a
    /// literal holding a parenthesis cannot end it early (issue #1059).
    /// </summary>
    /// <param name="valuesStr">The text after <c>VALUES</c>, starting with the tuple's <c>(</c>.</param>
    /// <returns>The index of the matching <c>)</c>, or -1 when the tuple is not closed.</returns>
    private static int FindValuesTupleEnd(ReadOnlySpan<char> valuesStr)
    {
        int depth = 0;
        int i = 0;
        while (i < valuesStr.Length)
        {
            char c = valuesStr[i];

            // A quoted literal is one value: its parentheses and commas are data (SqlLiteralScanner is the single
            // quote definition, so '' is one quote and does not close the literal).
            if (c == '\'')
            {
                int closing = SqlLiteralScanner.FindClosingQuote(valuesStr, i, out _);
                if (closing < 0)
                {
                    return -1;
                }

                i = closing + 1;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }

            i++;
        }

        return -1;
    }

    /// <summary>
    /// Parses a VALUES list using optimized string analysis.
    /// ✅ NEW: Uses Span<char> and vectorized operations for better cache locality.
    /// ✅ OPTIMIZATION: Reduces allocations through span-based parsing.
    /// </summary>
    private static List<string> ParseValueList(string valuesStr)
    {
        // Pre-allocate assuming average 5-10 values per statement
        var values = new List<string>(Math.Max(5, valuesStr.Length / 20));
        var span = valuesStr.AsSpan();
        
        int start = 0;
        int inParens = 0;  // ✅ FIX: Use int for parenthesis depth
        int inBrackets = 0; // bracketed literals ([0.5, 0.25] — a VECTOR value) never split
        
        // ✅ OPTIMIZATION: Use span-based iteration to avoid repeated string allocations
        int i = 0;
        while (i < span.Length)
        {
            char c = span[i];
            
            // A quoted literal is skipped as a whole: SqlLiteralScanner is the single quote definition ('' is one
            // quote and does not close the literal; a backslash is data), so a comma inside a value cannot split it.
            if (c == '\'')
            {
                int closing = SqlLiteralScanner.FindClosingQuote(span, i, out _);
                if (closing < 0)
                {
                    break;
                }

                i = closing + 1;
                continue;
            }

            // Handle parenthesis depth
            if (c == '(')
            {
                inParens++;
            }
            else if (c == ')')
            {
                inParens--;
            }
            else if (c == '[')
            {
                inBrackets++;
            }
            else if (c == ']' && inBrackets > 0)
            {
                inBrackets--;
            }
            // Check for value delimiter
            else if (c == ',' && inParens == 0 && inBrackets == 0)
            {
                // Extract value using span (zero-copy until ToString)
                var valueSpan = span[start..i].Trim();
                if (valueSpan.Length > 0)
                {
                    values.Add(TrimQuotes(valueSpan));
                }
                start = i + 1;
            }

            i++;
        }
        
        // Handle last value
        if (start < span.Length)
        {
            var valueSpan = span[start..].Trim();
            if (valueSpan.Length > 0)
            {
                values.Add(TrimQuotes(valueSpan));
            }
        }
        
        return values;
    }

    /// <summary>
    /// Removes surrounding single quotes from a span without allocation.
    /// ✅ SIMD-FRIENDLY: Works with spans, no intermediate string allocation.
    /// </summary>
    private static string TrimQuotes(ReadOnlySpan<char> value)
    {
        // Check if both ends have quotes
        if (value.Length >= 2 && value[0] == '\'' && value[value.Length - 1] == '\'')
        {
            var inner = value[1..^1];

            // SQL quote doubling is one quote of data: 'it''s' → it's.
            return inner.IndexOf("''") >= 0
                ? inner.ToString().Replace("''", "'", StringComparison.Ordinal)
                : inner.ToString();
        }
        
        // Check if only start has quote
        if (value.Length >= 1 && value[0] == '\'')
        {
            return value[1..].ToString();
        }
        
        // Check if only end has quote  
        if (value.Length >= 1 && value[value.Length - 1] == '\'')
        {
            return value[..^1].ToString();
        }
        
        return value.ToString();
    }
    
    /// <summary>
    /// ✅ PHASE 2: Parses an UPDATE statement and returns (tableName, primaryKeyValue, updates) tuple.
    /// Format: UPDATE table SET col1 = val1, col2 = val2 WHERE pk_column = pk_value
    /// Only supports simple primary key equality WHERE clauses.
    /// </summary>
    private static (string tableName, object pkValue, Dictionary<string, object> updates)? ParseUpdateStatement(
        SingleFileDatabase database,
        string sql)
    {
        try
        {
            // Pattern: UPDATE table SET assignments WHERE pk_col = pk_val
            var upperSql = sql.ToUpperInvariant();
            
            // Find UPDATE keyword
            var updateIdx = upperSql.IndexOf("UPDATE", StringComparison.OrdinalIgnoreCase);
            if (updateIdx < 0) return null;
            
            // Find SET keyword
            var setIdx = upperSql.IndexOf(" SET ", StringComparison.OrdinalIgnoreCase);
            if (setIdx < 0) return null;
            
            // Find WHERE keyword
            var whereIdx = upperSql.IndexOf(" WHERE ", StringComparison.OrdinalIgnoreCase);
            if (whereIdx < 0) return null;
            
            // Extract table name (between UPDATE and SET)
            var tableName = sql[(updateIdx + 6)..setIdx].Trim();
            if (!database.Tables.TryGetValue(tableName, out var table) ||
                SharpCoreDB.Services.GeneratedColumnWrites.HasWriteRestrictedColumns(table))
            {
                // A generated column: the statement path refuses a SET of it and recomputes it from the new row.
                return null;
            }
            
            // Extract SET clause (between SET and WHERE)
            var setClause = sql[(setIdx + 5)..whereIdx].Trim();
            
            // Extract WHERE clause (after WHERE)
            var whereClause = sql[(whereIdx + 7)..].Trim();
            
            // Parse WHERE clause - must be simple "pk_col = pk_value"
            var equalsIdx = whereClause.IndexOf('=');
            if (equalsIdx < 0) return null;
            
            var whereCol = whereClause[..equalsIdx].Trim();
            var whereValueStr = whereClause[(equalsIdx + 1)..].Trim();
            
            // ✅ Verify WHERE column is the primary key (first column for SingleFileTable)
            var pkColumn = table.Columns[0];
            if (!string.Equals(whereCol, pkColumn, StringComparison.OrdinalIgnoreCase))
            {
                // Not a simple PK-based UPDATE - fall back to slow path
                return null;
            }
            
            // Parse the primary key value
            var pkType = table.ColumnTypes[0];
            var pkValue = SqlParser.ParseValue(TrimQuotes(whereValueStr.AsSpan()), pkType);
            if (pkValue is null)
            {
                return null;
            }
            
            // Parse SET assignments
            var updates = new Dictionary<string, object>();
            foreach (var assignment in Services.SqlInPredicate.SplitTopLevelComma(setClause))
            {
                var parts = assignment.Split('=');
                if (parts.Length != 2) continue;
                
                var colName = parts[0].Trim();
                var valueStr = parts[1].Trim();
                
                // Find column type
                var colIdx = table.Columns.IndexOf(colName);
                if (colIdx < 0) continue;
                
                if (Services.SqlSetDefault.IsDefaultKeyword(valueStr))
                {
                    // `SET id = DEFAULT` draws the column's default on the statement path (SqlSetDefault).
                    return null;
                }

                var colType = table.ColumnTypes[colIdx];
                var value = SqlParser.ParseValue(TrimQuotes(valueStr.AsSpan()), colType);
                if (value is not null)
                {
                    updates[colName] = value;
                }
            }
            
            if (updates.Count == 0)
            {
                return null;
            }
            
            return (tableName, pkValue, updates);
        }
        catch
        {
            return null;
        }
    }
}
