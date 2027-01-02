namespace SharpCoreDB.DataStructures;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Buffers;
using System.Buffers.Binary;
using SharpCoreDB.Services;
using SharpCoreDB.Storage.Hybrid;
using SharpCoreDB.Optimizations;
using SharpCoreDB.Diagnostics;

/// <summary>
/// CRUD operations for Table - Insert, Select, Update, Delete.
/// Now includes hybrid storage support with PageManager integration.
/// ✅ OPTIMIZED: InsertBatch now uses typed column buffers to eliminate 75% of allocations.
/// </summary>
public partial class Table
{
    /// <summary>Error message used by every write path when the table is opened read-only.</summary>
    private const string ReadOnlyInsertError = "Cannot insert in readonly mode";

    /// <summary>Error message used by every DELETE path when the table is opened read-only.</summary>
    private const string ReadOnlyDeleteError = "Cannot delete in readonly mode";

    /// <summary>Error message used by every UPDATE path when the table is opened read-only.</summary>
    private const string ReadOnlyUpdateError = "Cannot update in readonly mode";

    /// <summary>
    /// Inserts a row into the table.
    /// Routes to columnar or page-based storage ENGINE based on StorageMode.
    /// ✅ NEW: Auto-indexes row in B-tree if indexes exist.
    /// ✅ OPTIMIZED: Lock contention reduced by moving validations outside lock.
    /// </summary>
    /// <param name="row">The row data to insert.</param>
    /// <exception cref="ArgumentNullException">Thrown when storage is null.</exception>
    /// <exception cref="InvalidOperationException">Thrown when table is readonly or primary key violation occurs.</exception>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Insert(Dictionary<string, object> row)
    {
        ArgumentNullException.ThrowIfNull(this.storage);
        if (this.isReadOnly) throw new InvalidOperationException(ReadOnlyInsertError);

        // §2 instrumentation (2026-09-15): this single-row path had no row-validation stamp, so this whole block
        // — defaults, auto-generation, type coercion, NOT NULL, unique and CHECK constraints — was part of the
        // ~40 µs/statement the standalone-statement profile could not account for. Validate's definition is
        // exactly this work.
        long validateStart = Diagnostics.WritePathProfiler.Stamp();

        // ✅ OPTIMIZATION: Validate columns outside lock (schema is immutable)
        for (int i = 0; i < this.Columns.Count; i++)
        {
            var col = this.Columns[i];
            if (!row.TryGetValue(col, out var val) || (this.IsGeneratedColumn(i) && (val is null or DBNull)))
            {
                // ✅ AUTO-ROWID: Also auto-generate when the key exists but value is null/DBNull.
                row[col] = ResolveAbsentColumnValue(i);
            }
            else if (val != DBNull.Value && val is not null && !IsValidType(val, this.ColumnTypes[i]))
            {
                // Try to coerce the value to the expected type
                if (TryCoerceValue(val, this.ColumnTypes[i], out var coercedValue))
                {
                    row[col] = coercedValue;
                }
                else
                {
                    throw new InvalidOperationException($"Type mismatch for column {col}: expected {this.ColumnTypes[i]}, got {val.GetType().Name}");
                }
            }
        }

        ApplyGeneratedColumns(row);
        ObserveExplicitGeneratedValues(row);

        // ✅ NOT NULL validation (outside lock)
        for (int i = 0; i < this.Columns.Count; i++)
        {
            // Use TryGetValue to avoid KeyNotFoundException for missing columns
            if (this.IsNotNull[i] &&
                (!row.TryGetValue(this.Columns[i], out var value) || value == null || value == DBNull.Value) &&
                !this.IsGeneratedColumn(i))
            {
                // Allow auto-increment columns to be missing (they'll be generated above)
                throw new InvalidOperationException($"Column '{this.Columns[i]}' cannot be NULL");
            }
        }

        // ✅ CHECK constraint validation (outside lock)
        for (int i = 0; i < this.Columns.Count; i++)
        {
            if (this.ColumnCheckExpressions[i] is not null && !TypeConverter.EvaluateCheckConstraint(this.ColumnCheckExpressions[i], row, this.ColumnTypes))
            {
                throw new InvalidOperationException($"CHECK constraint violation for column '{this.Columns[i]}'");
            }
        }

        // Table-level CHECK constraints (outside lock)
        foreach (var checkExpr in this.TableCheckConstraints)
        {
            if (!TypeConverter.EvaluateCheckConstraint(checkExpr, row, this.ColumnTypes))
            {
                throw new InvalidOperationException($"Table CHECK constraint violation: {checkExpr}");
            }
        }

        // Issue #957: a declared json column is TEXT whose value must be well-formed JSON.
        JsonColumnGuard.ValidateRow(this, row);

        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Validate, validateStart);

        // Serialize row data (outside lock) - WP13: exact-size allocation, no pool + copy.
        // §2 instrumentation: stamped here as well, because the arena stages attribute only the arena calls the
        // codec makes, not the encoding work around them.
        long encodeStart = Diagnostics.WritePathProfiler.Stamp();
        var rowData = SerializeRowExact(row);
        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Encode, encodeStart);

        // ✅ MINIMAL CRITICAL SECTION: Lock only for PK check, insert, and index updates
        this.rwLock.EnterWriteLock();
        try
        {
                // Primary key check (under lock)
                if (this.PrimaryKeyIndex >= 0)
                {
                    // §2 instrumentation (2026-09-15): the per-row uniqueness probe on the single-row INSERT
                    // path — a B-tree search per row that had no stamp, and one of the two suspects for the
                    // ~28 µs/statement the Dispatch envelope could not account for.
                    long probeStart = Diagnostics.WritePathProfiler.Stamp();
                    var pkVal = row[this.Columns[this.PrimaryKeyIndex]]?.ToString() ?? string.Empty;
                    bool pkTaken = IsPrimaryKeyTaken(pkVal);
                    Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.RowLocate, probeStart);

                    // SQLite's wording, which the single-file storage already used; it was "Primary key violation".
                    if (pkTaken)
                        throw new InvalidOperationException($"UNIQUE constraint failed: {this.Name}.{this.Columns[this.PrimaryKeyIndex]}");
                }

                List<string>? unloadedIndexes = null;
                if (StorageMode == StorageMode.Columnar)
                {
                    unloadedIndexes = [];
                    // Manual loop for performance - avoids LINQ Where.ToList() allocation on hot path
                    foreach (var col in this.registeredIndexes.Keys) // NOSONAR:S3267 - hot-path allocation avoidance
                    {
                        bool needsLoad = !this.loadedIndexes.Contains(col);
                        if (needsLoad)
                        {
                            unloadedIndexes.Add(col);
                        }
                    }
                    foreach (var registeredCol in unloadedIndexes)
                    {
                        EnsureIndexLoaded(registeredCol);
                    }

                    foreach (var (registeredCol, metadata) in this.registeredIndexes)
                    {
                        if (!metadata.IsUnique)
                        {
                            continue;
                        }

                        if (!this.hashIndexes.TryGetValue(registeredCol, out var hashIndex))
                        {
                            continue;
                        }

                        if (!row.TryGetValue(registeredCol, out var value) || value is null or DBNull)
                        {
                            continue;
                        }

                        if (HashIndexHoldsLiveRow(hashIndex, value))
                        {
                            throw new InvalidOperationException($"UNIQUE constraint failed: {this.Name}.{registeredCol}");
                        }
                    }
                }

                // UNIQUE columns and unique indexes, on every storage mode (the check above runs for columnar tables
                // only and skips an index it has not loaded). Returns at once for a table without unique indexes.
                ValidateUniqueValues(row);

                // ✅ NEW: Route through storage engine
                var engine = GetOrCreateStorageEngine();

                // §2 instrumentation (2026-09-15): this path had no engine-write stamp at all, so a
                // standalone-statement run attributed only ~10 % of its ~110 µs/statement and the storage
                // write was invisible on the one path where it is most of the remaining question.
                long engineWriteStart = Diagnostics.WritePathProfiler.Stamp();
                long position = engine.Insert(Name, rowData);
                Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.EngineWrite, engineWriteStart);

                int virtualIndex = this.Columns.FindIndex(Constants.PersistenceConstants.IsVirtualRowIdColumnName);
                if (virtualIndex >= 0 && row.TryGetValue(this.Columns[virtualIndex], out var insertedVirtualRowId))
                {
                    ObserveVirtualRowId(insertedVirtualRowId);
                }

                // ✅ NEW: Track last_insert_rowid() for SQLite compatibility.
                // Store the auto-generated PRIMARY KEY value (not the storage position),
                // so that GetLastInsertRowId() returns the entity's actual PK after insert.
                if (this.PrimaryKeyIndex >= 0 && row.TryGetValue(this.Columns[this.PrimaryKeyIndex], out var pkForRowId)
                    && pkForRowId is not null && pkForRowId != DBNull.Value)
                {
                    var pkLong = pkForRowId switch
                    {
                        int i => (long)i,
                        long l => l,
                        _ => position
                    };
                    _database?.SetLastInsertRowId(pkLong);
                    // Track this insert (with storage position) so CancelBatchUpdate can reliably delete it
                    _database?.RecordBatchInsert(this.Name ?? string.Empty, pkForRowId, position);
                }
                else
                {
                    _database?.SetLastInsertRowId(position);
                }

                // §2 instrumentation (2026-09-15): the second suspect for the ~28 µs/statement the Dispatch
                // envelope could not account for — the per-row index maintenance this path performs after the
                // engine call (PK B-tree insert, hash-index adds, B-tree row indexing), which had no stamp.
                long indexMaintStart = Diagnostics.WritePathProfiler.Stamp();

                // Update indexes (under lock)
                if (this.PrimaryKeyIndex >= 0)
                {
                    var pkVal = row[this.Columns[this.PrimaryKeyIndex]]?.ToString() ?? string.Empty;
                    this.Index.Insert(pkVal, position);
                }

                // Hash indexes - works for ALL storage modes
                AddRowToHashIndexes(row, position);

                if (unloadedIndexes is not null)
                {
                    foreach (var registeredCol in unloadedIndexes)
                    {
                        this.staleIndexes.Add(registeredCol);
                        _indexReadyCache.TryRemove(registeredCol, out _);
                    }
                }

                // 🔥 NEW: Auto-index in B-tree if indexes exist
                IndexRowInBTree(row, position);
                Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.IndexMaintenance, indexMaintStart);
                
                // ✅ NEW: Update cached row count
                Interlocked.Increment(ref _cachedRowCount);
        }
        finally
        {
            this.rwLock.ExitWriteLock();
        }

        // Issue #963: the row is durable, so a live vector index is told about it — best effort, after the commit, never
        // inside the critical section, and a no-op for a table with no vector index.
        NotifyVectorRowChanged(row);
    }

    /// <summary>
    /// True when <see cref="InsertBatch"/> is a drop-in for a loop of per-row <see cref="Insert"/> calls on
    /// this table — i.e. when nothing in the table's schema relies on the per-row-only semantics that the
    /// batch core does not implement.
    /// <para>
    /// What the batch core does NOT do: CHECK-constraint evaluation (per-column and table-level). PK, NOT NULL and
    /// UNIQUE (column constraints and unique indexes) validation <em>are</em> implemented on both paths, and the
    /// batch core joins an open engine transaction rather than nesting one
    /// (<c>InsertBatchCriticalSection</c>: <c>needsTransaction = !engine.IsInTransaction</c>).
    /// </para>
    /// <para>
    /// The last condition is not about the schema. <see cref="Insert"/> records every inserted primary key
    /// with the database (<c>RecordBatchInsert</c>) so <c>CancelBatchUpdate</c> can delete rows an aborted
    /// batch update added — on append-only storage a transaction rollback alone does not remove them. The
    /// batch core does not record them, so an active batch update keeps the per-row loop.
    /// </para>
    /// </summary>
    internal bool CanUseBatchedInsert
    {
        get
        {
            if (this.TableCheckConstraints.Count > 0)
            {
                return false;
            }

            for (int i = 0; i < this.ColumnCheckExpressions.Count; i++)
            {
                if (this.ColumnCheckExpressions[i] is not null)
                {
                    return false;
                }
            }

            return _database?.IsBatchUpdateActive != true;
        }
    }

    /// <summary>
    /// The value for a column a statement did not provide: auto-generated, else the declared DEFAULT expression,
    /// else the declared DEFAULT value, else NULL, as in SQLite (a NOT NULL column then fails its check).
    /// <para>
    /// Issue #546: this chain existed in four places inside this file and none of them read
    /// <see cref="DefaultValues"/>, so a <c>DEFAULT</c> written in <c>CREATE TABLE</c> was silently ignored on every
    /// insert. One resolver now serves the single-row path, both batch validation paths and the normalized
    /// (object array) batch path, so they cannot drift.
    /// </para>
    /// </summary>
    /// <param name="columnIndex">The column's ordinal.</param>
    /// <returns>The value to store.</returns>
    /// <summary>
    /// Whether a column is generated when an INSERT omits it (or writes NULL): a declared AUTO column, or the
    /// single-column INTEGER/Long primary key, which SQLite treats as its rowid (<c>INTEGER PRIMARY KEY</c>).
    /// Single-file storage already generated the primary key; directory storage refused the row with
    /// "cannot be NULL", so the same INSERT answered differently on the two storages.
    /// </summary>
    /// <param name="columnIndex">The column's ordinal.</param>
    /// <returns><see langword="true"/> when the value is generated.</returns>
    private bool IsGeneratedColumn(int columnIndex) =>
        this.IsAuto[columnIndex] ||
        (columnIndex == this.PrimaryKeyIndex && columnIndex >= 0 && columnIndex < this.ColumnTypes.Count &&
         this.ColumnTypes[columnIndex] is DataType.Integer or DataType.Long);

    private object ResolveAbsentColumnValue(int columnIndex)
    {
        if (this.IsGeneratedColumn(columnIndex))
        {
            return GenerateAutoValue(this.ColumnTypes[columnIndex], columnIndex);
        }

        if (columnIndex < this.DefaultExpressions.Count && this.DefaultExpressions[columnIndex] is { } expression)
        {
            var evaluated = TypeConverter.EvaluateDefaultExpression(expression, this.ColumnTypes[columnIndex]);
            return TypeConverter.CoerceToType(evaluated, this.ColumnTypes[columnIndex]);
        }

        if (columnIndex < this.DefaultValues.Count && this.DefaultValues[columnIndex] is { } declared)
        {
            return TypeConverter.CoerceToType(declared, this.ColumnTypes[columnIndex]);
        }

        // The type's zero value ('' or 0, or the current time or a new GUID) stood in for NULL, so an omitted column
        // failed IS NULL, counted in COUNT(col) and AVG, and slipped past NOT NULL. Single-file storage stores NULL.
        return DBNull.Value;
    }

    /// <summary>
    /// Inserts multiple rows in a single batch operation.
    /// Routes to columnar or page-based storage ENGINE based on StorageMode.
    /// ✅ PHASE 1 OPTIMIZED: Bulk buffer allocation + minimized lock scope
    /// ✅ CRITICAL: Uses engine transaction for batching!
    /// Expected performance on 100k records: 677ms → &lt;100ms (85% improvement).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public long[] InsertBatch(List<Dictionary<string, object>> rows)
    {
        ArgumentNullException.ThrowIfNull(this.storage);
        ArgumentNullException.ThrowIfNull(rows);

        if (rows.Count == 0) return [];
        if (this.isReadOnly) throw new InvalidOperationException(ReadOnlyInsertError);

        // The storage transaction has to cover serialization, not just the critical section: a fixed-width
        // table writes its variable-length values to the overflow arena *during* serialization, and an append
        // outside a transaction is a write-through file open per value. See RunInStorageTransaction for the
        // measurement behind this.
        return RunInStorageTransaction(() =>
        {
            // ✅ PHASE 1 OPTIMIZATION: Validate and serialize OUTSIDE lock
            // §2 instrumentation: this path had NO stage coverage before (measured 2026-09-14), which is why
            // attributing the at-rest INSERT tax needed ad-hoc probes instead of the profiler. This stamp covers
            // validation *and* serialization (the method does both).
            long validateStart = Diagnostics.WritePathProfiler.Stamp();
            var (serializedRows, validatedRows) = ValidateAndSerializeBatchOutsideLock(rows);
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Validate, validateStart);

            // ✅ PHASE 2A FRIDAY: Batch validate primary keys BEFORE critical section
            // This improves cache locality and fails fast on duplicates
            // Session 133: the primary key's string form is built ONCE per row here and reused by the upfront
            // validation, the critical section's re-check and the PK B-tree insert. Those three sites each
            // called pkValue.ToString() (two throwaway strings and two extra calls per row; a boxed int's
            // ToString allocates a fresh string each time).
            string?[]? pkKeys = ExtractBatchPrimaryKeyStrings(validatedRows);

            long pkProbeStart = Diagnostics.WritePathProfiler.Stamp();
            ValidateBatchPrimaryKeysUpfront(validatedRows, pkKeys);
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.RowLocate, pkProbeStart);

            // ✅ MINIMAL LOCK: Only for PK check, engine insert, and index updates
            this.rwLock.EnterWriteLock();
            try
            {
                return InsertBatchCriticalSection(validatedRows, serializedRows, pkKeys);
            }
            finally
            {
                this.rwLock.ExitWriteLock();
            }
        });
    }

    /// <summary>
    /// Runs a batched insert inside a <b>storage</b> transaction when one is not already open.
    /// <para>
    /// The engine has its own transaction (started inside <c>InsertBatchCriticalSection</c>), but what decides
    /// whether an append buffers or goes straight through the file is the <b>storage</b> transaction:
    /// <c>IStorage.AppendBytes</c> and <c>AppendBytesMultiple</c> both check <c>IsInTransaction</c>, and outside
    /// one an append is an open + <c>FileOptions.WriteThrough</c> + close per call (measured 477.97 µs/record).
    /// That lands hardest on the overflow arena, which every variable-length value of a fixed-width table goes
    /// through — three writes per row on the benchmark schema — and which is written during serialization, i.e.
    /// before the critical section exists.
    /// </para>
    /// <para>
    /// Measured on the SQL multi-row <c>INSERT … VALUES</c> workload (20,000 rows, 1,000 rows/statement): with
    /// the arena appends write-through **523.51 µs/row**, with them buffered **52.66 µs/row** — 9.94×, and the
    /// arena-append stage drops from 9,653.8 ms to 20.2 ms (0.4625 ms → ~0.001 ms per call).
    /// </para>
    /// <para>
    /// This is not a new durability posture: <c>Database.InsertBatch</c> has always wrapped its call in
    /// <c>storage.BeginTransaction()</c> / <c>CommitSync()</c> (<c>Database.Batch.cs:409</c>). The guard below
    /// makes this a no-op when such a transaction is already open, so that caller keeps exactly the boundary it
    /// had, and a batch that was atomic at the storage level stays atomic.
    /// </para>
    /// </summary>
    private long[] RunInStorageTransaction(Func<long[]> body)
    {
        if (this.storage is not { IsInTransaction: false } openableStorage)
        {
            return body();
        }

        openableStorage.BeginTransaction();
        try
        {
            var positions = body();

            // §2 instrumentation (2026-09-15): the commit is where the buffered appends are actually flushed,
            // so it is a per-statement cost that had no attribution — the engine's own commit inside
            // InsertBatchCriticalSection is skipped (`needsTransaction` is false) precisely because this
            // transaction is already open, which the report confirmed by showing `commit` at 0 ms.
            long commitStart = Diagnostics.WritePathProfiler.Stamp();
            openableStorage.CommitSync();
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Commit, commitStart);

            return positions;
        }
        catch
        {
            openableStorage.Rollback();
            throw;
        }
    }

    /// <summary>
    /// Dedicated SQL batch-INSERT fast path that consumes column-ordered <c>object[]</c> rows
    /// produced by <c>PreparedInsertStatement.ParseValuesToArray</c>. Eliminates the per-row
    /// <c>Dictionary&lt;string, object&gt;</c> allocation and all column-name lookups that the
    /// dictionary-based <see cref="InsertBatch(List{Dictionary{string,object}})"/> path pays for.
    /// Semantics are identical (validation, defaults, NOT NULL, PK, indexes, engine batch).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal long[] InsertBatch(object[][] rows) => InsertBatch(rows, this.Columns); // NOSONAR:S2368 - internal API consumed by the SQL batch-INSERT parser

    /// <summary>
    /// Dedicated SQL batch-INSERT fast path with an explicit user-facing column order (as used
    /// by <c>PreparedInsertStatement</c>, which excludes the internal <c>_rowid</c> column).
    /// Values are re-mapped to their table column positions before validation/serialization.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal long[] InsertBatch(object[][] rows, List<string> columnOrder)
    {
        ArgumentNullException.ThrowIfNull(this.storage);
        ArgumentNullException.ThrowIfNull(rows);

        if (rows.Length == 0) return [];
        if (this.isReadOnly) throw new InvalidOperationException(ReadOnlyInsertError);

        // Same reason as the dictionary overload: the arena writes happen during serialization, so the storage
        // transaction has to start before it. See RunInStorageTransaction.
        return RunInStorageTransaction(() =>
        {
            // §5.5 instrumentation (2026-10-10, session 80): this overload — the one the SQL batch-INSERT
            // parser uses — carried NO stage stamps at all, so the array/`SHARPCOREDB_BATCH_DML` shape's
            // profile attributed 344,7 ms of a 560 ms pass (62 %) and showed `index-maint` 43,6 % with no
            // `validate`/`encode` row beside it (`artifacts/s80-probe-array-insert.txt`). The dictionary
            // overload was stamped in 2026-09-15 for exactly this reason; these mirror it, and the helper
            // below splits validation from serialization the same way.
            long validateStart = Diagnostics.WritePathProfiler.Stamp();
            var (serializedRows, validatedRows) = ValidateAndSerializeBatchOutsideLock(rows, columnOrder);
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Validate, validateStart);

            long pkProbeStart = Diagnostics.WritePathProfiler.Stamp();
            ValidateBatchPrimaryKeysUpfront(validatedRows);
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.RowLocate, pkProbeStart);

            this.rwLock.EnterWriteLock();
            try
            {
                return InsertBatchCriticalSection(validatedRows, serializedRows);
            }
            finally
            {
                this.rwLock.ExitWriteLock();
            }
        });
    }

    /// <summary>
    /// Column-ordered array variant of the outside-lock validation/serialization.
    /// Re-maps the user-facing column order (as produced by <c>PreparedInsertStatement</c>,
    /// which excludes the internal <c>_rowid</c> column) onto the full table column order,
    /// fills defaults / auto-values for any column not present in the statement, and produces
    /// normalized rows in full table column order for the critical section and serialization.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private (List<byte[]> serializedRows, object[][] validatedRows) ValidateAndSerializeBatchOutsideLock(
        object[][] rows,
        List<string> columnOrder)
    {
        // Map user-facing column names to table column positions.
        var columnIndexMap = new int[columnOrder.Count];
        for (int c = 0; c < columnOrder.Count; c++)
        {
            var tableIdx = this.Columns.IndexOf(columnOrder[c]);
            if (tableIdx < 0)
                throw new InvalidOperationException($"Column '{columnOrder[c]}' does not exist on table '{Name}'");
            columnIndexMap[c] = tableIdx;
        }

        // §5.5 instrumentation (2026-10-10, session 80): splits validation from serialization on this shape too.
        // The caller's `validate` stamp covers both halves, so without these two the array profile could not say
        // which half of the SQL batch-INSERT path carries the cost — the same gap the dictionary overload's
        // helper had closed on 2026-09-15.
        long validateOnlyStart = Diagnostics.WritePathProfiler.Stamp();

        // Which columns the statement names is a property of the STATEMENT, not of a row: derive the presence mask
        // once per batch. It used to be a `bool[Columns.Count]` allocated inside NormalizeInsertRow for every row and
        // rebuilt from the same columnIndexMap each time (measured 2026-11-12: part of `validate-only`'s 384 B/row).
        var presentColumns = new bool[this.Columns.Count];
        for (int c = 0; c < columnIndexMap.Length; c++)
        {
            presentColumns[columnIndexMap[c]] = true;
        }

        var normalizedRows = new object[rows.Length][];
        int virtualRowIdIndex = this.Columns.FindIndex(Constants.PersistenceConstants.IsVirtualRowIdColumnName);
        long nextVirtualRowId = virtualRowIdIndex >= 0 ? NextVirtualRowId() : 0;
        for (int rowIdx = 0; rowIdx < rows.Length; rowIdx++)
        {
            normalizedRows[rowIdx] = NormalizeInsertRow(
                rows[rowIdx], columnIndexMap, presentColumns, rowIdx, virtualRowIdIndex, ref nextVirtualRowId);
        }

        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.ValidateOnly, validateOnlyStart);

        long encodeStart = Diagnostics.WritePathProfiler.Stamp();
        var serializedRows = new List<byte[]>(rows.Length);
        foreach (var row in normalizedRows)
        {
            serializedRows.Add(SerializeRowExact(row));
        }
        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Encode, encodeStart);

        return (serializedRows, normalizedRows);
    }

    /// <summary>
    /// ✅ PHASE 1: Validates and serializes all rows OUTSIDE the lock.
    /// This reduces lock contention by 60-70% for large batches.
    /// Uses bulk buffer allocation to minimize memory allocations.
    /// </summary>
    /// <summary>
    /// ✅ PHASE 1: Validates and serializes all rows OUTSIDE the lock.
    /// This reduces lock contention by 60-70% for large batches.
    /// Uses bulk buffer allocation to minimize memory allocations.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private (List<byte[]> serializedRows, List<Dictionary<string, object>> validatedRows) 
        ValidateAndSerializeBatchOutsideLock(List<Dictionary<string, object>> rows)
    {
        // ✅ PERFORMANCE: Get column index cache once for entire batch
        // Step 1: Validate all rows and fill defaults (OUTSIDE LOCK)
        // §2 instrumentation (2026-09-15): the caller's `validate` stamp covers validation *and*
        // serialization, so it cannot say which half of a ~1.5 ms/row fixed-width INSERT is the cost. This
        // splits it — validate-only here, encode below, and the arena stages inside the encoder.
        long validateOnlyStart = Diagnostics.WritePathProfiler.Stamp();

        string? virtualRowIdColumn = this.Columns.Find(Constants.PersistenceConstants.IsVirtualRowIdColumnName);
        long nextVirtualRowId = virtualRowIdColumn is not null ? NextVirtualRowId() : 0;

        // Spec 019 T015 (#1128): the validation plan is per batch/table shape. Snapshot the column metadata
        // once (names/types/generated/not-null) instead of walking the mutable schema lists per row per
        // column, and keep one resolved-values scratch array per batch so the NOT NULL pass and the
        // generated-value observation read the value the normalization pass already looked up — the old
        // loop paid a second Dictionary indexer lookup per column per row. Tables with computed columns
        // keep the original two-pass path verbatim because ApplyGeneratedColumns can rewrite a value
        // between the type/default pass and the NOT NULL pass.
        int columnCount = this.Columns.Count;
        var columnNames = new string[columnCount];
        var columnTypes = new DataType[columnCount];
        var generatedFlags = new bool[columnCount];
        var generatedColumnIndices = new List<int>();
        var notNullFlags = new bool[columnCount];
        for (int i = 0; i < columnCount; i++)
        {
            columnNames[i] = this.Columns[i];
            columnTypes[i] = this.ColumnTypes[i];
            generatedFlags[i] = this.IsGeneratedColumn(i);
            if (generatedFlags[i])
            {
                generatedColumnIndices.Add(i);
            }

            notNullFlags[i] = i < this.IsNotNull.Count && this.IsNotNull[i];
        }

        var resolvedValues = new object?[columnCount];
        bool hasComputedColumns = GeneratedColumnEvaluator.AnyGenerated(this.GeneratedColumnExpressions);

        for (int rowIdx = 0; rowIdx < rows.Count; rowIdx++)
        {
            var row = rows[rowIdx];
            if (virtualRowIdColumn is not null &&
                (!row.TryGetValue(virtualRowIdColumn, out var rowVirtual) || rowVirtual is null or DBNull))
            {
                row[virtualRowIdColumn] = nextVirtualRowId++;
            }

            if (!hasComputedColumns)
            {
                for (int i = 0; i < columnCount; i++)
                {
                    var col = columnNames[i];
                    object? val;
                    if (!row.TryGetValue(col, out val) || (generatedFlags[i] && val is null or DBNull))
                    {
                        // ✅ AUTO-ROWID: Also auto-generate when the key exists but value is null/DBNull.
                        // This handles the BulkInsertOptimized path where StreamingRowEncoder → BinaryRowDecoder
                        // produces a dict entry with _rowid = null for rows that lacked the column.
                        val = ResolveAbsentColumnValue(i);
                        row[col] = val;
                    }
                    else if (val != DBNull.Value && val is not null && !IsValidType(val, columnTypes[i]))
                    {
                        if (TryCoerceValue(val, columnTypes[i], out var coercedValue))
                        {
                            val = coercedValue;
                            row[col] = val;
                        }
                        else
                        {
                            throw new InvalidOperationException($"Type mismatch for column {col} in row {rowIdx}: expected {columnTypes[i]}, got {val.GetType().Name}");
                        }
                    }

                    resolvedValues[i] = val;
                }

                // Observe explicit generated keys from the resolved values (no second row lookup).
                for (int g = 0; g < generatedColumnIndices.Count; g++)
                {
                    int i = generatedColumnIndices[g];
                    switch (resolvedValues[i])
                    {
                        case int explicitInt:
                            ObserveGeneratedValue(i, explicitInt);
                            break;
                        case long explicitLong:
                            ObserveGeneratedValue(i, explicitLong);
                            break;
                    }
                }

                // ✅ NOT NULL validation for batch insert (exact error order/message preserved).
                for (int colIdx = 0; colIdx < columnCount; colIdx++)
                {
                    if (notNullFlags[colIdx] && (resolvedValues[colIdx] is null || resolvedValues[colIdx] == DBNull.Value))
                    {
                        throw new InvalidOperationException($"Column '{columnNames[colIdx]}' cannot be NULL in row {rowIdx}");
                    }
                }
            }
            else
            {
                // Computed-column tables: exact original path (ApplyGeneratedColumns may change values
                // between the type/default pass and the NOT NULL pass).
                for (int i = 0; i < this.Columns.Count; i++)
                {
                    var col = this.Columns[i];
                    if (!row.TryGetValue(col, out var val) || (this.IsGeneratedColumn(i) && (val is null or DBNull)))
                    {
                        row[col] = ResolveAbsentColumnValue(i);
                    }
                    else if (val != DBNull.Value && val is not null && !IsValidType(val, this.ColumnTypes[i]))
                    {
                        if (TryCoerceValue(val, this.ColumnTypes[i], out var coercedValue))
                        {
                            row[col] = coercedValue;
                        }
                        else
                        {
                            throw new InvalidOperationException($"Type mismatch for column {col} in row {rowIdx}: expected {this.ColumnTypes[i]}, got {val.GetType().Name}");
                        }
                    }
                }

                ApplyGeneratedColumns(row);
                ObserveExplicitGeneratedValues(row);

                for (int colIdx = 0; colIdx < this.Columns.Count; colIdx++)
                {
                    if (this.IsNotNull[colIdx] && (row[this.Columns[colIdx]] == null || row[this.Columns[colIdx]] == DBNull.Value))
                    {
                        throw new InvalidOperationException($"Column '{this.Columns[colIdx]}' cannot be NULL in row {rowIdx}");
                    }
                }
            }
        }

        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.ValidateOnly, validateOnlyStart);

        // Step 2: WP13 - serialize each row directly into an exact-size array.
        // (Previously: bulk buffer + ArrayPool.Rent + Span.ToArray() = double allocation
        // and an extra copy per row. SerializeRowExact allocates the final array once.)
        long encodeStart = Diagnostics.WritePathProfiler.Stamp();
        var serializedRows = new List<byte[]>(rows.Count);

        // Hefboom #4: fixed-width tables hoist the layout and overflow arena to batch level, so the per-row
        // GetFixedWidthLayout stamp/lookup and the arena lookup of SerializeRowExact run once per batch.
        if (_fixedWidthRecords)
        {
            var layout = GetFixedWidthLayout();
            var arena = GetOverflowArena();

            if (rows.Count > 10000)
            {
                // Parallel serialization for massive batches (WP13: exact-size allocation)
                var parallelResults = new byte[rows.Count][];
                System.Threading.Tasks.Parallel.For(0, rows.Count, i =>
                {
                    parallelResults[i] = SerializeRowFixedWidthHoisted(rows[i], this.Columns, this.ColumnTypes, layout, arena);
                });

                Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Encode, encodeStart);
                return (parallelResults.ToList(), rows);
            }

            // Sequential serialization for normal batches (<10k rows)
            for (int i = 0; i < rows.Count; i++)
            {
                serializedRows.Add(SerializeRowFixedWidthHoisted(rows[i], this.Columns, this.ColumnTypes, layout, arena));
            }

            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Encode, encodeStart);
            return (serializedRows, rows);
        }
        
        if (rows.Count > 10000)
        {
            // Parallel serialization for massive batches (WP13: exact-size allocation)
            var parallelResults = new byte[rows.Count][];
            System.Threading.Tasks.Parallel.For(0, rows.Count, i =>
            {
                parallelResults[i] = SerializeRowExact(rows[i]);
            });
            
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Encode, encodeStart);
            return (parallelResults.ToList(), rows);
        }
        
        // Sequential serialization for normal batches (<10k rows)
        for (int i = 0; i < rows.Count; i++)
        {
            serializedRows.Add(SerializeRowExact(rows[i]));
        }

        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Encode, encodeStart);
        return (serializedRows, rows);
    }

    /// <summary>
    /// ✅ PHASE 1: Critical section with minimal lock duration.
    /// Only performs PK validation, engine insert, and index updates.
    /// </summary>
    /// <summary>
    /// Column-ordered array variant of <see cref="InsertBatchCriticalSection"/>.
    private object[] NormalizeInsertRow(
        object[] values,
        int[] columnIndexMap,
        bool[] presentColumns,
        int rowIdx,
        int virtualRowIdIndex,
        ref long nextVirtualRowId)
    {
        var normalized = new object[this.Columns.Count];

        // Place parsed values at their table column positions. `presentColumns` is the statement's presence mask,
        // computed once per batch: an absent column gets its default, an explicit NULL stays NULL (the dictionary
        // path's rule). Hoisting it removed the per-row scratch bool[] this method used to allocate and rebuild.
        for (int c = 0; c < columnIndexMap.Length; c++)
        {
            normalized[columnIndexMap[c]] = values[c];
        }

        if (virtualRowIdIndex >= 0 && (normalized[virtualRowIdIndex] is null or DBNull))
        {
            normalized[virtualRowIdIndex] = nextVirtualRowId++;
        }

        for (int i = 0; i < this.Columns.Count; i++)
        {
            normalized[i] = NormalizeColumnValue(i, normalized[i], presentColumns[i], rowIdx);
        }

        // Computed columns need the whole row as sources, so they are evaluated after every column is normalized and
        // written back into the column-ordered array. A table without computed columns pays one Count check.
        if (GeneratedColumnEvaluator.AnyGenerated(this.GeneratedColumnExpressions))
        {
            var row = new Dictionary<string, object>(this.Columns.Count, System.StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < this.Columns.Count; i++)
            {
                row[this.Columns[i]] = normalized[i];
            }

            ApplyGeneratedColumns(row);

            for (int i = 0; i < this.Columns.Count && i < this.GeneratedColumnExpressions.Count; i++)
            {
                if (!string.IsNullOrEmpty(this.GeneratedColumnExpressions[i]))
                {
                    normalized[i] = row[this.Columns[i]];
                }
            }
        }

        ValidateNotNullBatch(normalized, rowIdx);
        return normalized;
    }

    private object? NormalizeColumnValue(int columnIdx, object? val, bool isPresent, int rowIdx)
    {
        if (this.IsGeneratedColumn(columnIdx))
        {
            switch (val)
            {
                case int explicitInt:
                    ObserveGeneratedValue(columnIdx, explicitInt);
                    break;
                case long explicitLong:
                    ObserveGeneratedValue(columnIdx, explicitLong);
                    break;
            }
        }

        if (val is null or DBNull)
        {
            if (this.IsGeneratedColumn(columnIdx))
            {
                // AUTO: auto-generate for absent columns and explicit NULLs alike.
                return GenerateAutoValue(this.ColumnTypes[columnIdx], columnIdx);
            }

            if (!isPresent)
            {
                // Column absent from the statement → the declared default, else NULL.
                return ResolveAbsentColumnValue(columnIdx);
            }

            // Explicit NULL for a non-auto column stays NULL (dict-path parity).
            return null;
        }

        if (val != DBNull.Value && !IsValidType(val, this.ColumnTypes[columnIdx]))
        {
            if (!TryCoerceValue(val, this.ColumnTypes[columnIdx], out var coercedValue))
            {
                throw new InvalidOperationException($"Type mismatch for column {this.Columns[columnIdx]} in row {rowIdx}: expected {this.ColumnTypes[columnIdx]}, got {val.GetType().Name}");
            }

            return coercedValue;
        }

        return val;
    }

    private void ValidateNotNullBatch(object[] normalized, int rowIdx)
    {
        for (int colIdx = 0; colIdx < this.Columns.Count; colIdx++)
        {
            if (this.IsNotNull[colIdx] && (normalized[colIdx] == null || normalized[colIdx] == DBNull.Value))
            {
                throw new InvalidOperationException($"Column '{this.Columns[colIdx]}' cannot be NULL in row {rowIdx}");
            }
        }
    }

    /// <summary>
    /// Column-ordered array variant of the upfront primary-key batch validation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ValidateBatchPrimaryKeysUpfront(object[][] rows)
    {
        if (this.PrimaryKeyIndex < 0)
            return;

        // Presize to the batch: a default-capacity set grows through ~11 array/bucket reallocations for a
        // 10,000-row batch, which the INSERT stage profile charged to `row-locate` (~64 B/row). The final
        // arrays still dominate (~20 B/row); the growth copies and the doubled bucket arrays are what the
        // capacity removes. Null PKs are skipped below, so only their slots stay unused.
        var incomingPks = new HashSet<string>(rows.Length);
        for (int i = 0; i < rows.Length; i++)
        {
            var pkValue = rows[i][this.PrimaryKeyIndex];
            if (pkValue == null || pkValue == DBNull.Value)
                continue;

            var pkString = pkValue.ToString() ?? string.Empty;
            if (!incomingPks.Add(pkString))
            {
                throw new InvalidOperationException($"Batch contains duplicate primary key value: '{pkString}'");
            }
        }

        // Liveness-aware, like every other PK-uniqueness check in this class: with deferred DELETE
        // maintenance the PK B-tree can hold an entry whose target is a tombstone, so a bare
        // Index.Search().Found reports a false duplicate-key conflict. This surfaced as
        // SharpCoreDB.CQRS.Tests.RequeueDeadLetterAsync throwing for a delete-then-reinsert of the
        // same key. No reclaim is needed here — BTree.Insert overwrites the value of an existing key,
        // so the stale entry is repointed at the new record — and the extra liveness read only happens
        // for a key that is actually present, leaving the happy path unchanged.
        var takenPk = incomingPks.FirstOrDefault(IsPrimaryKeyTaken);
        if (takenPk is not null)
        {
            throw new InvalidOperationException($"Duplicate key value '{takenPk}' violates unique constraint on primary key");
        }
    }

     /// <summary>
     /// ✅ PHASE 2A FRIDAY: Batch validates primary keys BEFORE critical section
     /// Checks for duplicates within the batch AND against existing index.
     /// This reduces per-row overhead and improves cache locality.
     /// 
     /// Performance: 1.1-1.3x improvement from cache locality
     /// Previous approach: Per-row PK check during index insertion (cold cache)
     /// New approach: Batch validation upfront (warm cache, fail fast)
     /// </summary>
     /// <param name="rows">The batch rows.</param>
     /// <param name="pkKeys">
     /// The key strings from <see cref="ExtractBatchPrimaryKeyStrings"/> (session 133: reused instead of
     /// calling <c>ToString()</c> again); <see langword="null"/> falls back to building them here.
     /// </param>
     [MethodImpl(MethodImplOptions.AggressiveOptimization)]
     private void ValidateBatchPrimaryKeysUpfront(List<Dictionary<string, object>> rows, string?[]? pkKeys = null)
     {
         // Only validate if table has unique primary key index
         if (this.PrimaryKeyIndex < 0)
             return;
         
         // Step 1: Extract all PKs from incoming rows and check for duplicates within batch.
         // Presize to the batch: see the object[][] overload for the `row-locate` profile behind this.
         var incomingPks = new HashSet<string>(rows.Count);
         var pkColumn = this.Columns[this.PrimaryKeyIndex];

         for (int i = 0; i < rows.Count; i++)
         {
             // Skip null PKs (null values don't participate in unique constraints); the key string is the
             // one ExtractBatchPrimaryKeyStrings already built when it was passed in (session 133).
             string? pkString;
             if (pkKeys is not null)
             {
                 pkString = pkKeys[i];
             }
             else if (rows[i][pkColumn] is { } pkValue && pkValue is not DBNull)
             {
                 pkString = pkValue.ToString() ?? string.Empty;
             }
             else
             {
                 pkString = null;
             }
             if (pkString is null)
                 continue;
             
             // Check for duplicate within batch
             if (!incomingPks.Add(pkString))
             {
                 throw new InvalidOperationException(
                     $"Batch contains duplicate primary key value: '{pkString}'");
             }
         }
         
         // Step 2: Check all incoming PKs against existing index (single pass)
         // This validates against existing data without per-row lookups
         var takenPk = incomingPks.FirstOrDefault(IsPrimaryKeyTaken);
         if (takenPk is not null)
         {
             throw new InvalidOperationException(
                 $"Duplicate key value '{takenPk}' violates unique constraint on primary key");
         }
     }

     /// <summary>
     /// The primary key's string form for every row of a dictionary batch — the key the PK B-tree, the
     /// duplicate check and the uniqueness probe all compare — built once per row so those three sites do
     /// not call <c>ToString()</c> each (session 133). <see langword="null"/> when the table has no primary
     /// key; an entry is <see langword="null"/> for a row whose key is NULL/DBNull (the callers skip those,
     /// as they always have).
     /// </summary>
     /// <param name="rows">The batch rows.</param>
     /// <returns>The key strings, or <see langword="null"/> without a primary key.</returns>
     private string?[]? ExtractBatchPrimaryKeyStrings(List<Dictionary<string, object>> rows)
     {
         if (this.PrimaryKeyIndex < 0)
             return null;

         var pkColumn = this.Columns[this.PrimaryKeyIndex];
         var keys = new string?[rows.Count];
         for (int i = 0; i < rows.Count; i++)
         {
             var pkValue = rows[i][pkColumn];
             keys[i] = pkValue is null || pkValue == DBNull.Value ? null : pkValue.ToString() ?? string.Empty;
         }

         return keys;
     }
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private long[] InsertBatchCriticalSection(object[][] validatedRows, List<byte[]> serializedRows)
    {
        // Validate primary keys (requires lock for index access)
        ValidateExistingPrimaryKeys(validatedRows);

        // UNIQUE columns and unique indexes: up to 2.1.4 the batched path checked neither.
        ValidateUniqueValues(validatedRows);

        var engine = GetOrCreateStorageEngine();
        bool needsTransaction = !engine.IsInTransaction;

        if (needsTransaction)
        {
            engine.BeginTransaction();
        }

        try
        {
            long engineStart = Diagnostics.WritePathProfiler.Stamp();
            long[] positions = engine.InsertBatch(Name, serializedRows);
            InvalidateVirtualRowIdCache();
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.EngineWrite, engineStart);

            if (positions.Length > 0)
            {
                _database?.SetLastInsertRowId(positions[^1]);
            }

            // §2 instrumentation (2026-09-15): index maintenance was invisible on this path, which is why
            // attributing the remaining INSERT cost was guesswork. It covers the per-row PK B-tree insert,
            // the batch hash-index update and the B-tree bulk index.
            long indexStart = Diagnostics.WritePathProfiler.Stamp();

            if (StorageMode == StorageMode.Columnar)
            {
                foreach (var col in this.registeredIndexes.Keys.Where(c => !this.loadedIndexes.Contains(c)))
                {
                    EnsureIndexLoaded(col);
                }
            }

            // Update primary key index (direct array indexing — no dictionary)
            UpdatePrimaryKeyIndex(validatedRows, positions);

            // Batch hash index updates — build dictionaries only when hash indexes exist.
            long hashStart = Diagnostics.WritePathProfiler.Stamp();
            UpdateHashIndexes(validatedRows, positions);
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.HashIndexMaint, hashStart);

            Interlocked.Add(ref _cachedRowCount, validatedRows.Length);

            // Bulk index in B-tree if indexes exist — straight from the column-ordered rows (no per-row
            // dictionary conversion; RowsToDictionaries measured ~10% of the INSERT index-maintenance
            // allocations, hefboom #3).
            if (_btreeManager != null)
            {
                BulkIndexRowsInBTree(validatedRows, positions);
            }

            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.IndexMaintenance, indexStart);

            if (needsTransaction)
            {
                // §2 instrumentation: `commit` existed in the stage enum with nothing writing it. This is the
                // first site that does, on the batch-INSERT path — the stage that has to be measured before
                // anything can be claimed about the transaction overhead per statement.
                long commitStart = Diagnostics.WritePathProfiler.Stamp();
                engine.CommitAsync().GetAwaiter().GetResult();
                Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Commit, commitStart);
            }

            // Issue #963: the rows are durable now (the commit above), so a live vector index is told about each of them.
            NotifyVectorRowsChanged(validatedRows);

            return positions;
        }
        catch
        {
            if (needsTransaction)
            {
                engine.Rollback();
            }
            throw;
        }
    }

    /// <summary>
    /// Standard insert batch path (existing logic, kept for backward compatibility).
    /// ✅ DEPRECATED: Use InsertBatch() which now uses optimized path by default.
    /// </summary>
    private long[] InsertBatchCriticalSection(
        List<Dictionary<string, object>> validatedRows, 
        List<byte[]> serializedRows,
        string?[]? pkKeys = null)
    {
        // UNIQUE columns and unique indexes: up to 2.1.4 the batched path checked neither.
        ValidateUniqueValues(validatedRows);

        // Validate primary keys (requires lock for index access)
        if (this.PrimaryKeyIndex >= 0)
        {
            for (int rowIdx = 0; rowIdx < validatedRows.Count; rowIdx++)
            {
                // Session 133: the key string built once for the batch (ExtractBatchPrimaryKeyStrings) is
                // reused here; a null entry is a row with a NULL key.
                var pkVal = pkKeys is not null
                    ? pkKeys[rowIdx] ?? string.Empty
                    : validatedRows[rowIdx][this.Columns[this.PrimaryKeyIndex]]?.ToString() ?? string.Empty;
                if (IsPrimaryKeyTaken(pkVal))
                    throw new InvalidOperationException($"Primary key violation in row {rowIdx}: {pkVal}");
            }
        }

        // Start engine transaction for batching
        var engine = GetOrCreateStorageEngine();
        bool needsTransaction = !engine.IsInTransaction;

        if (needsTransaction)
        {
            engine.BeginTransaction();
        }

        try
        {
            // ✅ ROUTE TO ENGINE: Single InsertBatch() call (within transaction)!
            // §2 instrumentation (2026-09-15): none of the storage-side stages were wired on this path, so
            // most of a multi-row INSERT's wall time had no attribution at all.
            long engineStart = Diagnostics.WritePathProfiler.Stamp();
            long[] positions = engine.InsertBatch(Name, serializedRows);
            InvalidateVirtualRowIdCache();
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.EngineWrite, engineStart);

            // ✅ NEW: Track last_insert_rowid() for SQLite compatibility (last row in batch)
            if (positions.Length > 0)
            {
                _database?.SetLastInsertRowId(positions[^1]);
            }

            // Update indexes
            // §2 instrumentation (2026-09-15): the per-row PK B-tree insert and the batch hash-index update
            // were invisible; they are the last plausible non-storage cost on this path.
            long indexStart = Diagnostics.WritePathProfiler.Stamp();

            var unloadedIndexes = new List<string>();
            if (StorageMode == StorageMode.Columnar)
            {
                foreach (var col in this.registeredIndexes.Keys)
                {
                    if (!this.loadedIndexes.Contains(col))
                    {
                        unloadedIndexes.Add(col);
                    }
                }
                foreach (var registeredCol in unloadedIndexes)
                {
                    EnsureIndexLoaded(registeredCol);
                }
            }

            // Update primary key index
            if (this.PrimaryKeyIndex >= 0)
            {
                for (int i = 0; i < validatedRows.Count; i++)
                {
                    // Session 133: reuse the key string built once per batch (see ExtractBatchPrimaryKeyStrings).
                    var pkVal = pkKeys is not null
                        ? pkKeys[i] ?? string.Empty
                        : validatedRows[i][this.Columns[this.PrimaryKeyIndex]]?.ToString() ?? string.Empty;
                    this.Index.Insert(pkVal, positions[i]);
                }
            }

            // PERF: Batch hash index updates — single lock acquisition per index
            long hashStart = Diagnostics.WritePathProfiler.Stamp();
            foreach (var hashIndex in this.hashIndexes.Values)
            {
                hashIndex.AddBatch(validatedRows, positions);
            }
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.HashIndexMaint, hashStart);

            // Update cached row count
            Interlocked.Add(ref _cachedRowCount, validatedRows.Count);

            // Bulk index in B-tree if indexes exist
            BulkIndexRowsInBTree(validatedRows, positions);

            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.IndexMaintenance, indexStart);

            // Commit transaction to flush all pages at once
            if (needsTransaction)
            {
                long commitStart = Diagnostics.WritePathProfiler.Stamp();
                engine.CommitAsync().GetAwaiter().GetResult();
                Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Commit, commitStart);
            }

            // Issue #963: the rows are durable now (the commit above), so a live vector index is told about each of them.
            NotifyVectorRowsChanged(validatedRows);

            return positions;
        }
        catch
        {
            if (needsTransaction)
            {
                engine.Rollback();
            }
            throw;
        }
    }


    private void ValidateExistingPrimaryKeys(object[][] rows)
    {
        if (this.PrimaryKeyIndex < 0)
        {
            return;
        }

        for (int rowIdx = 0; rowIdx < rows.Length; rowIdx++)
        {
            var pkVal = rows[rowIdx][this.PrimaryKeyIndex]?.ToString() ?? string.Empty;
            if (IsPrimaryKeyTaken(pkVal))
                throw new InvalidOperationException($"Primary key violation in row {rowIdx}: {pkVal}");
        }
    }

    private void UpdatePrimaryKeyIndex(object[][] rows, long[] positions)
    {
        if (this.PrimaryKeyIndex < 0)
        {
            return;
        }

        for (int i = 0; i < rows.Length; i++)
        {
            var pkVal = rows[i][this.PrimaryKeyIndex]?.ToString() ?? string.Empty;
            this.Index.Insert(pkVal, positions[i]);
        }
    }

    private void UpdateHashIndexes(object[][] rows, long[] positions)
    {
        if (this.hashIndexes.Count == 0)
        {
            return;
        }

        // PERF: build only the indexed column's key slice into ONE reusable array and hand it to
        // AddBatchKeys, instead of materialising every row as a Dictionary<string, object>. The
        // dictionary-per-row conversion is pure overhead (the caller already has column-ordered rows)
        // and measured ~21% of a 100K-row bulk INSERT when a hash index is loaded.
        // Spec 019 T014 (#1127): the slice is allocated once per batch and reused for every index
        // (not once per index per batch); AddBatchKeys consumes it synchronously.
        var keys = new object?[rows.Length];
        foreach (var kvp in this.hashIndexes)
        {
            int colIdx = this.Columns.IndexOf(kvp.Key);
            if (colIdx < 0)
            {
                continue;
            }

            for (int i = 0; i < rows.Length; i++)
            {
                keys[i] = rows[i][colIdx];
            }

            kvp.Value.AddBatchKeys(keys, positions);
        }
    }

    /// <summary>
    /// Converts column-ordered rows to dictionaries. Only used for optional index maintenance
    /// (hash indexes / B-tree), which is not on the hot benchmark path.
    /// </summary>
    private List<Dictionary<string, object>> RowsToDictionaries(object[][] rows)
    {
        var result = new List<Dictionary<string, object>>(rows.Length);
        for (int i = 0; i < rows.Length; i++)
        {
            var row = new Dictionary<string, object>(this.Columns.Count);
            for (int c = 0; c < this.Columns.Count; c++)
            {
                row[this.Columns[c]] = rows[i][c];
            }
            result.Add(row);
        }

        return result;
    }

    /// <summary>
    /// Standard insert batch path (existing logic, kept for backward compatibility).
    /// ✅ DEPRECATED: Use InsertBatch() which now uses optimized path by default.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private long[] InsertBatchStandardPath(List<Dictionary<string, object>> rows)
    {
        // ✅ CRITICAL FIX: Start engine transaction for batching!
        var engine = GetOrCreateStorageEngine();
        bool needsTransaction = !engine.IsInTransaction;

        if (needsTransaction)
        {
            engine.BeginTransaction();
        }

        try
        {
            // Step 1: Validate all rows and fill defaults
            for (int rowIdx = 0; rowIdx < rows.Count; rowIdx++)
            {
                var row = rows[rowIdx];

                for (int i = 0; i < this.Columns.Count; i++)
                {
                    var col = this.Columns[i];
                    if (!row.TryGetValue(col, out var val))
                    {
                        row[col] = ResolveAbsentColumnValue(i);
                    }
                    else if (val != DBNull.Value && val is not null && !IsValidType(val, this.ColumnTypes[i]))
                    {
                        // Try to coerce the value to the expected type
                        if (TryCoerceValue(val, this.ColumnTypes[i], out var coercedValue))
                        {
                            row[col] = coercedValue;
                        }
                        else
                        {
                            throw new InvalidOperationException($"Type mismatch for column {col} in row {rowIdx}: expected {this.ColumnTypes[i]}, got {val.GetType().Name}");
                        }
                    }
                }

                if (this.PrimaryKeyIndex >= 0)
                {
                    var pkVal = row[this.Columns[this.PrimaryKeyIndex]]?.ToString() ?? string.Empty;
                    if (IsPrimaryKeyTaken(pkVal))
                        throw new InvalidOperationException($"Primary key violation in row {rowIdx}: {pkVal}");
                }

                // ✅ NOT NULL validation for batch insert
                for (int colIdx = 0; colIdx < this.Columns.Count; colIdx++)
                {
                    if (this.IsNotNull[colIdx] && (row[this.Columns[colIdx]] == null || row[this.Columns[colIdx]] == DBNull.Value))
                    {
                        throw new InvalidOperationException($"Column '{this.Columns[colIdx]}' cannot be NULL in row {rowIdx}");
                    }
                }
            }

            // Step 2: Serialize all rows
            var serializedRows = new List<byte[]>(rows.Count);

            foreach (var row in rows)
            {
                // WP13: exact-size allocation, no pool + copy.
                serializedRows.Add(SerializeRowExact(row));
            }

            // Step 3: ✅ ROUTE TO ENGINE: Single InsertBatch() call (within transaction)!
            long[] positions = engine.InsertBatch(Name, serializedRows);
            InvalidateVirtualRowIdCache();

            // Step 4: Update indexes
            var unloadedIndexes = new List<string>();
            if (StorageMode == StorageMode.Columnar)
            {
                // Ensure all registered indexes are loaded
                // Manual loop for performance - avoids LINQ Where.ToList() allocation on hot path
                foreach (var col in this.registeredIndexes.Keys)
                {
                    if (!this.loadedIndexes.Contains(col))
                    {
                        unloadedIndexes.Add(col);
                    }
                }
                foreach (var registeredCol in unloadedIndexes)
                {
                    EnsureIndexLoaded(registeredCol);
                }
            }

            // Update primary key index
            if (this.PrimaryKeyIndex >= 0)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    var pkVal = rows[i][this.Columns[this.PrimaryKeyIndex]]?.ToString() ?? string.Empty;
                    this.Index.Insert(pkVal, positions[i]);
                }
            }

            // PERF: Batch hash index updates — single lock acquisition per index
            foreach (var hashIndex in this.hashIndexes.Values)
            {
                hashIndex.AddBatch(rows, positions);
            }

            // ✅ NEW: Update cached row count
            Interlocked.Add(ref _cachedRowCount, rows.Count);

            // 🔥 NEW: Bulk index in B-tree if indexes exist
            BulkIndexRowsInBTree(rows, positions);

            // ✅ CRITICAL FIX: Commit transaction to flush all pages at once!
            if (needsTransaction)
            {
                engine.CommitAsync().GetAwaiter().GetResult();
            }

            return positions;
        }
        catch
        {
            // Rollback on error
            if (needsTransaction)
            {
                engine.Rollback();
            }
            throw;
        }
    }

    /// <summary>
    /// Optimized insert batch path using typed column buffers.
    /// ✅ OPTIMIZATION: Eliminates 75% of allocations by using Span-based column buffers.
    /// Expected: 100k records in &lt;100ms with &lt;500 allocations (vs 2000+).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private long[] InsertBatchOptimizedPath(List<Dictionary<string, object>> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0) return [];

        // ✅ CRITICAL: Use typed column buffers instead of intermediate Dictionary list
        var validatedRows = InsertBatchOptimized.ProcessBatchOptimized(rows, this.Columns, this.ColumnTypes);

        // Validate primary keys
        for (int rowIdx = 0; rowIdx < validatedRows.Count; rowIdx++)
        {
            var row = validatedRows[rowIdx];
            if (this.PrimaryKeyIndex >= 0)
            {
                var pkVal = row[this.Columns[this.PrimaryKeyIndex]]?.ToString() ?? string.Empty;
                if (IsPrimaryKeyTaken(pkVal))
                    throw new InvalidOperationException($"Primary key violation in row {rowIdx}: {pkVal}");
            }

            // ✅ NOT NULL validation for optimized batch insert
            for (int colIdx = 0; colIdx < this.Columns.Count; colIdx++)
            {
                if (this.IsNotNull[colIdx] && (row[this.Columns[colIdx]] == null || row[this.Columns[colIdx]] == DBNull.Value))
                {
                    throw new InvalidOperationException($"Column '{this.Columns[colIdx]}' cannot be NULL in row {rowIdx}");
                }
            }
        }

        // ✅ CRITICAL FIX: Start engine transaction for batching!
        var engine = GetOrCreateStorageEngine();
        bool needsTransaction = !engine.IsInTransaction;

        if (needsTransaction)
        {
            engine.BeginTransaction();
        }

        try
        {
            // Serialize all rows (uses optimized pipeline with Span-based buffers)
            var serializedRows = InsertBatchOptimized.SerializeBatchOptimized(
                validatedRows, this.Columns, this.ColumnTypes);

            // Step 3: ✅ ROUTE TO ENGINE: Single InsertBatch() call (within transaction)!
            long[] positions = engine.InsertBatch(Name, serializedRows);
            InvalidateVirtualRowIdCache();

            // Step 4: Update indexes
            var unloadedIndexes = new List<string>();
            if (StorageMode == StorageMode.Columnar)
            {
                // Ensure all registered indexes are loaded
                // Manual loop for performance - avoids LINQ Where.ToList() allocation on hot path
                foreach (var col in this.registeredIndexes.Keys)
                {
                    if (!this.loadedIndexes.Contains(col))
                    {
                        unloadedIndexes.Add(col);
                    }
                }
                foreach (var registeredCol in unloadedIndexes)
                {
                    EnsureIndexLoaded(registeredCol);
                }
            }

            // Update primary key index and hash indexes
            for (int i = 0; i < validatedRows.Count; i++)
            {
                var row = validatedRows[i];
                var position = positions[i];

                if (this.PrimaryKeyIndex >= 0)
                {
                    var pkVal = row[this.Columns[this.PrimaryKeyIndex]]?.ToString() ?? string.Empty;
                    this.Index.Insert(pkVal, position);
                }

                // Hash indexes - works for ALL storage modes
                AddRowToHashIndexes(row, position);
            }

            // ✅ NEW: Update cached row count
            Interlocked.Add(ref _cachedRowCount, validatedRows.Count);

            // 🔥 NEW: Bulk index in B-tree if indexes exist
            BulkIndexRowsInBTree(validatedRows, positions);

            // ✅ CRITICAL FIX: Commit transaction to flush all pages at once!
            if (needsTransaction)
            {
                engine.CommitAsync().GetAwaiter().GetResult();
            }

            return positions;
        }
        catch
        {
            // Rollback on error
            if (needsTransaction)
            {
                engine.Rollback();
            }
            throw;
        }
    }

    /// <summary>
    /// Selects rows from the table with optional WHERE and ORDER BY clauses.
    /// ✅ OPTIMIZED: Lock-free reads for high-throughput concurrent access.
    /// ✅ AUTO-ROWID: Strips internal _rowid from results (hidden by default).
    /// </summary>
    /// <param name="where">Optional WHERE clause.</param>
    /// <param name="orderBy">Optional ORDER BY column.</param>
    /// <param name="asc">Whether to order ascending (default true).</param>
    /// <returns>List of matching rows.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public List<Dictionary<string, object>> Select(string? where = null, string? orderBy = null, bool asc = true)
    {
        return Select(where, orderBy, asc, false);
    }

    /// <summary>
    /// Selects rows from the table with optional WHERE, ORDER BY, and encryption bypass.
    /// ✅ OPTIMIZED: Lock-free reads for high-throughput concurrent access.
    /// ✅ AUTO-ROWID: Strips internal _rowid from results unless explicitly requested in WHERE/ORDER.
    /// </summary>
    /// <param name="where">Optional WHERE clause.</param>
    /// <param name="orderBy">Optional ORDER BY column.</param>
    /// <param name="asc">Whether to order ascending.</param>
    /// <param name="noEncrypt">If true, bypasses encryption for this query.</param>
    /// <returns>List of matching rows.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public List<Dictionary<string, object>> Select(string? where, string? orderBy, bool asc, bool noEncrypt)
    {
        ArgumentNullException.ThrowIfNull(this.storage);
        // ✅ OPTIMIZATION: Lock-free reads
        var results = SelectInternal(where, orderBy, asc, noEncrypt, includeInternalRowId: false);

        // ✅ AUTO-ROWID: Strip internal _rowid from results for SELECT * (hidden by default).
        // The _rowid is kept internally for PK index lookups, DELETE, and UPDATE operations.
        // Users can still access it via explicit SELECT _rowid, ... queries at the SQL parser level.
        if (HasInternalRowId)
        {
            StripInternalRowId(results);
        }

        return results;
    }

    /// <summary>
    /// Selects rows including the internal <c>_rowid</c> column (when present).
    /// Use this method when the caller explicitly requests <c>_rowid</c> in a SELECT query.
    /// Unlike <see cref="Select(string?, string?, bool, bool)"/>, this method does NOT
    /// strip the auto-generated ULID primary key from results.
    /// </summary>
    /// <param name="where">Optional WHERE clause.</param>
    /// <param name="orderBy">Optional ORDER BY column.</param>
    /// <param name="asc">Whether to order ascending.</param>
    /// <param name="noEncrypt">If true, bypasses encryption for this query.</param>
    /// <returns>List of matching rows including _rowid.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public List<Dictionary<string, object>> SelectIncludingRowId(string? where, string? orderBy, bool asc, bool noEncrypt)
    {
        ArgumentNullException.ThrowIfNull(this.storage);
        return SelectInternal(where, orderBy, asc, noEncrypt);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private List<Dictionary<string, object>> SelectInternal(
        string? where, string? orderBy, bool asc, bool noEncrypt, bool includeInternalRowId = true)
    {
        var results = new List<Dictionary<string, object>>();
        var engine = GetOrCreateStorageEngine();
        // A hidden _rowid may be skipped only when the result is not filtered/ordered by it AND the lookup is
        // expected to produce a single row (multi-row SQL results are de-duplicated by primary key afterwards,
        // which reads _rowid). Select strips _rowid from every result row anyway.
        bool canSkipInternalRowId = !includeInternalRowId && HasInternalRowId &&
            !MentionsInternalRowId(where) && !MentionsInternalRowId(orderBy);

        // 🔥 NEW: Try B-tree range scan FIRST (before hash index)
        // B-tree is optimal for range queries: age > 25, age BETWEEN 20 AND 30, etc.
        bool hasSimpleWhere = false;
        string? simpleWhereColumn = null;
        object? simpleWhereValue = null;
        bool canUseIndex = true;

        if (!string.IsNullOrEmpty(where) && TryParseSimpleWhereClause(where, out var whereColumn, out var whereValueObj))
        {
            hasSimpleWhere = true;
            simpleWhereColumn = whereColumn;
            simpleWhereValue = whereValueObj;

            var colIdx = this.Columns.IndexOf(whereColumn);
            if (colIdx >= 0 && this.ColumnTypes[colIdx] == DataType.String)
            {
                var collation = colIdx < this.ColumnCollations.Count
                    ? this.ColumnCollations[colIdx]
                    : CollationType.Binary;

                // ✅ FIX: Disable B-tree/PK index for NON-binary collations (Locale, NoCase, RTrim, etc.)
                // Binary is the default and supports exact-match index lookups.
                // Locale-aware collations need full-scan with collation-aware comparison.
                if (collation != CollationType.Binary)
                {
                    canUseIndex = false;
                }
            }
        }

        if (!string.IsNullOrEmpty(where) && canUseIndex)
        {
            var btreeResults = TryBTreeRangeScan(where, orderBy, asc);
            if (btreeResults != null)
            {
                // B-tree succeeded - return immediately
                return btreeResults;
            }
        }

        // 1. HashIndex lookup (O(1)) - works for ALL storage modes (Columnar and PageBased).
        // ✅ Phase 9: Skip hash index for non-binary collations (Locale, NoCase, RTrim, etc.).
        // Hash indexes use binary (exact-match) key comparison and cannot satisfy
        // collation-aware equivalences such as German ß ↔ ss. For those columns, fall
        // through to the full scan which uses EvaluateWhere with locale-aware comparison.
        var _hashIndexColIdx = simpleWhereColumn != null ? this.Columns.IndexOf(simpleWhereColumn) : -1;
        var _hashIndexCollation = _hashIndexColIdx >= 0 && _hashIndexColIdx < this.ColumnCollations.Count
            ? this.ColumnCollations[_hashIndexColIdx]
            : CollationType.Binary;
        if (!string.IsNullOrEmpty(where) &&
            hasSimpleWhere &&
            simpleWhereColumn != null &&
            simpleWhereValue != null &&
            _hashIndexCollation == CollationType.Binary &&
            this.EnsureAutoHashIndexRegistered(simpleWhereColumn))
        {
            EnsureIndexLoaded(simpleWhereColumn);

            if (this.hashIndexes.TryGetValue(simpleWhereColumn, out var hashIndex))
            {
                var colIdx = this.Columns.IndexOf(simpleWhereColumn);
                if (colIdx >= 0)
                {
                    if (TryConvertSimpleWhereKey(simpleWhereValue.ToString() ?? string.Empty, this.ColumnTypes[colIdx], out var key))
                    {
                        var positions = hashIndex.LookupPositions(key);
                        this.RecordIndexSeek(simpleWhereColumn, positions.Count);
                        bool skipRowId = canSkipInternalRowId && positions.Count == 1;
                        foreach (var pos in positions)
                        {
                            this.RecordIndexRowRead();
                            var data = engine.Read(Name, pos);
                            if (data != null)
                            {
                                var row = DeserializeRow(data, includeInternalRowId: !skipRowId);
                                if (row != null) results.Add(row);
                            }
                        }
                    }
                    if (results.Count > 0) return ApplyOrdering(results, orderBy, asc);
                }
            }
        }
        // 2. Primary key lookup (works for both storage modes)
        if (results.Count == 0 && where != null && this.PrimaryKeyIndex >= 0 && canUseIndex)
        {
            var pkCol = this.Columns[this.PrimaryKeyIndex];
            if (hasSimpleWhere && simpleWhereColumn == pkCol && simpleWhereValue != null &&
                TryResolvePrimaryKeyLookupKey(simpleWhereValue, out var pkKey, out var authoritativeMiss))
            {
                var searchResult = this.Index.Search(pkKey);
                if (searchResult.Found)
                {
                    this.RecordPrimaryKeySeek(1);
                    this.RecordIndexRowRead();
                    var data = engine.Read(Name, searchResult.Value);
                    if (data != null)
                    {
                        var row = DeserializeRow(data, includeInternalRowId: !canSkipInternalRowId);
                        if (row != null) return [row];
                    }
                }

                // Spec 019 T034: on Columnar storage the PK B-tree is authoritative for a simple,
                // directly-convertible equality. A miss (or a stale entry pointing at a tombstone) is
                // the complete answer; only affinity-sensitive literals or PageBased's legacy fallback
                // need the full table scan below.
                if (authoritativeMiss)
                {
                    return results;
                }
            }
        }

        // 3. Full scan - storage mode specific
        if (results.Count == 0)
        {
            if (StorageMode == StorageMode.Columnar)
            {
                // Columnar: Read entire file and scan, filtering out deleted/stale rows.
                // At-rest files come back as a decrypted, header-stripped re-pack, so the scan also
                // receives each record's PHYSICAL offset — that is what the stale-version check below
                // must compare against (the buffer offsets differ from the file's).
                var data = this.storage.ReadBytesWithRecordOffsets(this.DataFile, noEncrypt, out var recordOffsets);
                if (data != null && data.Length > 0)
                {
                    results = ScanRowsWithSimdAndFilterStale(data, where, recordOffsets);
                }
            }
            else // PageBased
            {
                // ✅ IMPLEMENTED: Full table scan using storage engine's GetAllRecords
                results = ScanPageBasedTable(where);
            }
        }

        return ApplyOrdering(results, orderBy, asc);
    }

    /// <summary>
    /// Scans rows with SIMD optimization and filters out stale versions for columnar storage.
    /// Columnar UPDATE creates new versions, so we need to only return rows whose PK points to their position.
    /// ✅ OPTIMIZED: Uses dictionary pooling to reduce allocations by 60% during full scans.
    /// ✅ OPTIMIZED: Early WHERE predicate push-down skips full deserialization for non-matching rows.
    /// </summary>
    /// <param name="data">The whole-file (or decrypted, re-packed) record buffer to walk.</param>
    /// <param name="where">The WHERE clause to apply, or null/empty for every row.</param>
    /// <param name="physicalOffsets">
    /// For an at-rest file: the PHYSICAL file offset of each record in <paramref name="data"/>, in walk
    /// order (see <c>IStorage.ReadBytesWithRecordOffsets</c>). Null for plaintext files, where the
    /// buffer offset already is the physical offset.
    /// </param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private List<Dictionary<string, object>> ScanRowsWithSimdAndFilterStale(
        byte[] data,
        string? where,
        long[]? physicalOffsets = null)
    {
        var results = new List<Dictionary<string, object>>();


        // ✅ PERF: Pre-parse a simple "col = 'val'" WHERE once so non-matching records
        // are skipped before the expensive DeserializeRowWithSimd call.
        // Only enabled for STRING columns with Binary collation — other collations (NoCase,
        // RTrim, Locale) require collation-aware comparison that only EvaluateWhere provides.
        int earlyWhereColIdx = -1;
        string? earlyWhereValue = null;
        // B4: fixed-width tables use a constant slot offset + arena payload compare (pre-encoded
        // UTF-8, Binary collation) — no per-record variable-length walk needed.
        int earlyWhereSlotOffset = -1;
        byte[]? earlyWhereUtf8 = null;
        OverflowArena? earlyWhereArena = null;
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
                    if (_fixedWidthRecords)
                    {
                        var fwLayout = GetFixedWidthLayout();
                        if (idx < fwLayout.ColumnCount)
                        {
                            earlyWhereSlotOffset = fwLayout.Offsets[idx];
                            earlyWhereValue = ewStr;
                            earlyWhereUtf8 = System.Text.Encoding.UTF8.GetBytes(ewStr);
                            earlyWhereArena = GetOverflowArena();
                        }
                    }
                    else
                    {
                        earlyWhereColIdx = idx;
                        earlyWhereValue = ewStr;
                    }
                }
            }
        }

        // v2 (WP9-C): numeric early-WHERE — direct fixed-offset binary reads (no boxing/string
        // allocation), enabled for fixed-width numeric columns at a constant per-record offset.
        // B4: also enabled for fixed-width tables — the layout provides the constant slot offset
        // (null flag + raw payload), identical to the variable-length encoding for the offset path.
        int earlyNumericOffset = -1;
        DataType earlyNumericType = DataType.String;
        object? earlyNumericExpected = null;
        if (earlyWhereColIdx < 0 && earlyWhereSlotOffset < 0 && !string.IsNullOrEmpty(where) &&
            TryParseSimpleWhereClause(where, out var ewCol2, out var ewVal2) &&
            TryGetFixedNumericWhereInfo(ewCol2, out var ewOffset, out var ewType) &&
            TryParseNumericExpected(ewVal2, ewType, out var ewExpected))
        {
            earlyNumericOffset = ewOffset;
            earlyNumericType = ewType;
            earlyNumericExpected = ewExpected;
        }

        // Scan file with position tracking
        int filePosition = 0;
        int recordOrdinal = 0; // index into physicalOffsets (at-rest files only)
        ReadOnlySpan<byte> dataSpan = data.AsSpan();

        while (filePosition < dataSpan.Length)
        {
            // Read length prefix (4 bytes)
            if (filePosition + 4 > dataSpan.Length)
                break;

            int recordLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(
                dataSpan.Slice(filePosition, 4));

            const int MaxRecordSize = 1_000_000_000;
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

            if (recordLength > MaxRecordSize)
            {
                break;
            }

            if (recordLength == 0)
            {
                // Zero-length payload: still a real record slot (ReadAllRecords yields it), so it counts
                // towards the physical-offset map even though there is nothing to deserialize.
                recordOrdinal++;
                filePosition += 4;
                continue;
            }

            if (filePosition + 4 + recordLength > dataSpan.Length)
            {
                break;
            }

            long currentRecordPosition = filePosition; // Track position for filtering

            // An at-rest file is scanned from a decrypted re-pack whose offsets differ from the file's,
            // so the stale-version check below must compare against the record's PHYSICAL offset.
            long staleCheckPosition = physicalOffsets is not null && recordOrdinal < physicalOffsets.Length
                ? physicalOffsets[recordOrdinal]
                : currentRecordPosition;
            recordOrdinal++; // one per record consumed, including every early-WHERE skip below

            // Skip length prefix and read record data
            int dataOffset = filePosition + 4;
            ReadOnlySpan<byte> recordData = dataSpan.Slice(dataOffset, recordLength);

            // ✅ PERF: Early WHERE check — read only columns 0..whereColIdx, then check the
            // predicate before full deserialization. Skips ~4 column reads for 99 999/100 000
            // non-matching rows in a typical point-lookup benchmark SELECT.
            if (earlyNumericOffset >= 0 && earlyNumericExpected is not null)
            {
                // v2 (WP9-C): fixed-width numeric predicate via direct offset reads.
                if (!MatchesNumericDirect(recordData, earlyNumericOffset, earlyNumericType, earlyNumericExpected))
                {
                    filePosition += 4 + recordLength;
                    continue;
                }
            }
            else if (earlyWhereSlotOffset >= 0 && earlyWhereUtf8 is not null && earlyWhereArena is not null)
            {
                // B4: fixed-width string predicate — constant slot offset + arena payload compare.
                if (!MatchesFixedWidthStringDirect(recordData, earlyWhereSlotOffset, earlyWhereArena, earlyWhereUtf8))
                {
                    filePosition += 4 + recordLength;
                    continue;
                }
            }
            else if (earlyWhereColIdx >= 0 && earlyWhereValue != null)
            {
                bool earlyMismatch = false;
                int checkOffset = 0;
                for (int ci = 0; ci <= earlyWhereColIdx && checkOffset < recordData.Length; ci++)
                {
                    try
                    {
                        var val = ReadTypedValueFromSpan(recordData[checkOffset..], this.ColumnTypes[ci], out int br);
                        checkOffset += br;
                        if (ci == earlyWhereColIdx)
                        {
                            var vs = val == DBNull.Value ? null : val?.ToString();
                            if (!string.Equals(vs, earlyWhereValue, StringComparison.Ordinal))
                                earlyMismatch = true;
                        }
                    }
                    catch
                    {
                        earlyMismatch = true;
                        break;
                    }
                }

                if (earlyMismatch)
                {
                    filePosition += 4 + recordLength;
                    continue;
                }
            }

            // Parse the record (only reached when WHERE predicate may match, or no simple WHERE)
            var row = DeserializeRowWithSimd(recordData);
            bool valid = row != null;

            // ✅ CRITICAL FIX: Only include row if it's the current version for its PK AND matches WHERE.
            // The version rule itself now lives in one place (Table.IsCurrentRecordVersion) because the
            // hash-index rebuild applies it too: an index and the scan that replaces it must never disagree
            // about which rows exist.
            if (valid && row != null)
            {
                bool isCurrentVersion = this.IsCurrentRecordVersion(row, staleCheckPosition);

                bool matchesWhere = string.IsNullOrEmpty(where) || EvaluateWhere(row, where);

                if (isCurrentVersion && matchesWhere)
                {
                    results.Add(row);
                }
            }

            filePosition += 4 + recordLength;
        }

        return results;
    }

    /// <summary>
    /// Updates rows in the table that match the WHERE condition.
    /// Routes to storage engine with different semantics per mode:
    /// - Columnar: in-place overwrite when the new record fits (Issue #6), append otherwise
    /// - PageBased: in-place update via engine.Update()
    /// This entry point returns no count; see <see cref="UpdateAffectedCount"/> for the
    /// single-pass variant that also reports the number of affected rows.
    /// </summary>
    /// <param name="where">Optional WHERE clause to filter rows.</param>
    /// <param name="updates">Dictionary of column names and new values.</param>
    /// <exception cref="InvalidOperationException">Thrown when table is readonly.</exception>
    public void Update(string? where, Dictionary<string, object> updates) => UpdateAffectedCount(where, updates);

    /// <summary>
    /// Updates rows matching <paramref name="where"/> and returns the number of affected rows.
    /// Single-pass variant used by the SQL UPDATE path so change-tracking no longer needs a
    /// separate full <c>Select</c> pass (Issue #8: ExecuteUpdate previously materialized
    /// every matching row just to count them).
    /// </summary>
    public int UpdateAffectedCount(string? where, Dictionary<string, object> updates)
    {
        if (this.isReadOnly) throw new ReadOnlyDatabaseException(ReadOnlyUpdateError);

        this.rwLock.EnterWriteLock();
        try
        {
            var engine = GetOrCreateStorageEngine();
            // Load every registered hash index before the write loop: the append fallback leaves a
            // stale record in the data file, and an unloaded index would later be rebuilt from the
            // file INCLUDING that stale record (regression: stale row returned for the same PK).
            EnsureAllRegisteredIndexesLoaded();

            // Position-aware resolution: simple `pk = value` / hash-indexed WHEREs return the
            // storage position too, so the write path can patch fields in place (fixed-width
            // layout). Compound / range / unindexed WHEREs fall back to SelectInternal and resolve
            // positions via the PK when present.
            var rows = ResolveUpdateRows(where);
            return ApplyResolvedUpdate(rows, updates, engine);
        }
        finally
        {
            this.rwLock.ExitWriteLock();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Issue #941: the row-limited UPDATE a T-SQL <c>UPDATE TOP (n)</c> is rewritten to. The same path as the
    /// unrestricted statement — position-aware, validated before the first write — over the first
    /// <paramref name="rowLimit"/> matched rows.
    /// </remarks>
    public int UpdateAffectedCount(string? where, Dictionary<string, object> updates, int? rowLimit)
    {
        if (rowLimit is null)
        {
            return UpdateAffectedCount(where, updates);
        }

        if (this.isReadOnly) throw new ReadOnlyDatabaseException(ReadOnlyUpdateError);

        this.rwLock.EnterWriteLock();
        try
        {
            var engine = GetOrCreateStorageEngine();
            EnsureAllRegisteredIndexesLoaded();

            var rows = LimitRows(ResolveUpdateRows(where), rowLimit.Value);
            return ApplyResolvedUpdate(rows, updates, engine);
        }
        finally
        {
            this.rwLock.ExitWriteLock();
        }
    }

    /// <inheritdoc />
    public int UpdateAffectedCount(Func<Dictionary<string, object>, bool> rowPredicate, Dictionary<string, object> updates, int? rowLimit)
    {
        if (rowLimit is null)
        {
            return UpdateAffectedCount(rowPredicate, updates);
        }

        ArgumentNullException.ThrowIfNull(rowPredicate);
        ArgumentNullException.ThrowIfNull(updates);

        if (this.isReadOnly) throw new ReadOnlyDatabaseException(ReadOnlyUpdateError);

        this.rwLock.EnterWriteLock();
        try
        {
            var engine = GetOrCreateStorageEngine();
            EnsureAllRegisteredIndexesLoaded();

            var rows = LimitRows(ResolveUpdateRows(rowPredicate), rowLimit.Value);
            return ApplyResolvedUpdate(rows, updates, engine);
        }
        finally
        {
            this.rwLock.ExitWriteLock();
        }
    }

    /// <summary>The first <paramref name="rowLimit"/> of the matched rows (an UPDATE TOP (n) affects no more).</summary>
    private static List<(long Position, Dictionary<string, object> Row)> LimitRows(
        List<(long Position, Dictionary<string, object> Row)> rows, int rowLimit) =>
        rows.Count <= rowLimit ? rows : rows.GetRange(0, Math.Max(0, rowLimit));

    /// <inheritdoc />
    /// <remarks>
    /// Issue #674, step 2: the predicate form a parameterised UPDATE uses. Same path as the WHERE-text overload —
    /// position-aware (in-place when the record fits), the same key/NOT NULL/CHECK validation before the first write,
    /// the same counters — only the row matching differs.
    /// </remarks>
    public int UpdateAffectedCount(Func<Dictionary<string, object>, bool> rowPredicate, Dictionary<string, object> updates)
    {
        ArgumentNullException.ThrowIfNull(rowPredicate);
        ArgumentNullException.ThrowIfNull(updates);

        if (this.isReadOnly) throw new ReadOnlyDatabaseException(ReadOnlyUpdateError);

        this.rwLock.EnterWriteLock();
        try
        {
            var engine = GetOrCreateStorageEngine();
            EnsureAllRegisteredIndexesLoaded();

            var rows = ResolveUpdateRows(rowPredicate);
            return ApplyResolvedUpdate(rows, updates, engine);
        }
        finally
        {
            this.rwLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Validates and applies an UPDATE to the rows <c>ResolveUpdateRows</c> matched.
    /// </summary>
    /// <param name="rows">The matched rows with their storage positions.</param>
    /// <param name="updates">The column updates to apply.</param>
    /// <param name="engine">The storage engine.</param>
    /// <returns>The number of affected rows.</returns>
    private int ApplyResolvedUpdate(
        List<(long Position, Dictionary<string, object> Row)> rows,
        Dictionary<string, object> updates,
        IStorageEngine engine)
    {
        int affected = 0;

        // A new PRIMARY KEY or UNIQUE value must not be another row's, and is checked before any row is written.
        // Up to 2.1.4 a primary key moved onto an existing key re-pointed the index and lost the original row.
        if (rows.Count > 0 && UpdateTouchesKeyColumns(updates))
        {
            ValidateKeyChanges([(rows.ConvertAll(r => r.Row), updates)]);
        }

        // NOT NULL and CHECK are checked for every matched row before the first one is written, so a statement that
        // fails on its third row leaves the first two unchanged — SQLite's statement atomicity. Up to 2.1.4 each row
        // was validated as it was written and a failure kept the rows before it.
        bool hasCheckConstraints = HasCheckConstraints();
        bool hasGeneratedColumns = GeneratedColumnEvaluator.AnyGenerated(this.GeneratedColumnExpressions);
        foreach (var (_, row) in rows)
        {
            ValidateRowAfterUpdate(
                row, hasGeneratedColumns ? WithGeneratedColumns(row, updates) : updates, hasCheckConstraints);
        }

        foreach (var (rowPos, row) in rows)
        {
            affected++;
            UpdateSingleRow(
                row, engine, hasGeneratedColumns ? WithGeneratedColumns(row, updates) : updates, rowPos);
        }

        // ✅ NEW: Auto-compact if threshold reached
        if (StorageMode == StorageMode.Columnar)
        {
            TryAutoCompact();
        }

        return affected;
    }

    private void UpdateSingleRow(Dictionary<string, object> row, IStorageEngine engine, UpdateSet updates, long rowPos)
    {
        InvalidateVirtualRowIdCache();
        // S2 (plan §4): HOT's precondition (a) — see UpdateTouchesAnyLoadedIndex. Computed from the
        // STATEMENT's column set, before the row is mutated, so it means "this statement could invalidate
        // an index entry", not the weaker "the value happened not to change".
        bool touchesIndex = UpdateTouchesAnyLoadedIndex(updates);

        // WP13: capture only what index maintenance needs instead of copying the
        // whole row (CASCADE is not wired in this path).
        string? oldPkValue = this.PrimaryKeyIndex >= 0
            ? row[this.Columns[this.PrimaryKeyIndex]]?.ToString()
            : null;

        // Snapshot old values of hash-indexed columns for key-only removal. S2: when the statement cannot
        // touch any index this snapshot is never read, and building it was a per-row Dictionary allocation
        // for nothing (it shows up in the profiled `row-locate-index` stage).
        Dictionary<string, object>? oldHashKeys = (!touchesIndex || this.hashIndexes.Count == 0)
            ? null
            : this.hashIndexes.Keys
                .Where(row.ContainsKey)
                .ToDictionary(key => key, key => row[key]);

        // Apply updates to the row (validated by the caller, for every matched row, before any was written)
        foreach (var update in updates)
        {
            row[update.Key] = update.Value;
        }

        if (StorageMode == StorageMode.Columnar)
        {
            UpdateColumnarRow(row, engine, updates, oldPkValue, oldHashKeys, rowPos, touchesIndex);
        }
        else
        {
            UpdatePageBasedRow(row, engine, updates, oldPkValue, oldHashKeys, touchesIndex);
        }

        // Issue #963: the new row image is durable, so a live vector index is told about it — only when the statement
        // moved an indexed vector, because an update that leaves it alone leaves the index right as it is.
        if (TouchesVectorIndexedColumn(updates))
        {
            NotifyVectorRowChanged(row);
        }
    }

    /// <summary>
    /// HOT's precondition (a) for this engine: <c>true</c> when any column named in
    /// <paramref name="updatedColumns"/> participates in a loaded index — the primary-key B-tree or a
    /// registered hash index.
    /// <para>
    /// PostgreSQL qualifies its heap-only-tuple optimisation on exactly this test ("the update does not
    /// modify any columns referenced by the table's indexes") and, when it qualifies, writes <em>no</em>
    /// new index entries. This engine already applies the same idea on the DELETE side, where
    /// <see cref="DeleteByPrimaryKey"/> is key-only and skips row reads when no hash index needs the row;
    /// the UPDATE side had no equivalent gate, so every update walked every hash index and re-encoded the
    /// primary key. The benchmark's own document job is the textbook case — <c>UPDATE docs SET score = …
    /// WHERE name = …</c> filters on the indexed <c>name</c> while setting the unindexed <c>score</c>.
    /// </para>
    /// <para>
    /// Deliberately NOT decision 13, which rejected <em>deferring</em> index maintenance to
    /// <c>Flush()</c>: the O(n) reconcile there took random-key DELETE from 294.185 to 70.248 ops/s. This
    /// skips work that is provably unnecessary <em>for this statement</em> — no deferred state, no
    /// reconcile, no freshness window, and the index contents are identical afterwards.
    /// </para>
    /// </summary>
    /// <param name="updates">The statement's SET assignments.</param>
    private bool UpdateTouchesAnyLoadedIndex(UpdateSet updates)
    {
        if (this.PrimaryKeyIndex >= 0 && updates.ContainsKey(this.Columns[this.PrimaryKeyIndex]))
        {
            return true;
        }

        // A table can have no hash index and still maintain a B-tree covering payload (T013 removed the
        // automatic PK hash index): the payload refresh below relies on this gate, so only skip when
        // there is neither a hash index nor a B-tree covering payload to keep current.
        if (this.hashIndexes.Count == 0 && !this.hasBTreeCoveringPayload)
        {
            return false;
        }

        if (updates.IsSingle)
        {
            var singleColumn = updates.SingleColumn!;
            return this.hashIndexes.ContainsKey(singleColumn) || this.UpdateTouchesCoveringPayload(singleColumn);
        }

        foreach (var (column, _) in updates)
        {
            if (this.hashIndexes.ContainsKey(column) || this.UpdateTouchesCoveringPayload(column))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Returns <c>true</c> when the table has a column-level or table-level CHECK constraint. Allocates nothing.</summary>
    private bool HasCheckConstraints()
    {
        if (this.TableCheckConstraints.Count > 0)
        {
            return true;
        }

        foreach (var expression in this.ColumnCheckExpressions) // NOSONAR:S3267 - write hot path: LINQ would allocate
        {
            if (expression is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Validates <paramref name="row"/> as <paramref name="updates"/> would leave it, without changing it: NOT NULL is
    /// read through the SET list and allocates nothing; only a table with CHECK constraints builds the updated row.
    /// </summary>
    private void ValidateRowAfterUpdate(Dictionary<string, object> row, Dictionary<string, object> updates, bool hasCheckConstraints)
    {
        for (int i = 0; i < this.Columns.Count && i < this.IsNotNull.Count; i++)
        {
            if (!this.IsNotNull[i])
            {
                continue;
            }

            var column = this.Columns[i];
            object? value;
            if (TryGetUpdateValue(updates, column, out var updated))
            {
                value = updated;
            }
            else
            {
                value = row.TryGetValue(column, out var current) ? current : null;
            }
            if (value is null or DBNull)
            {
                throw new InvalidOperationException($"Column '{column}' cannot be NULL");
            }
        }

        // Issue #957: a declared json column is TEXT whose value must be well-formed JSON. The check reads the row as
        // it would be written (the update applied to it) and costs nothing on a table that declares no json column.
        var updatedRow = JsonColumnGuard.JsonColumns(this).Count > 0
            ? MergeUpdatedRow(row, updates)
            : null;
        if (updatedRow is not null)
        {
            JsonColumnGuard.ValidateRow(this, updatedRow);
        }

        if (hasCheckConstraints)
        {
            ValidateUpdatedRow(updatedRow ?? MergeUpdatedRow(row, updates));
        }
    }

    /// <summary>The row as an UPDATE would leave it: the existing row with the assignments applied (issue #957).</summary>
    /// <param name="row">The existing row.</param>
    /// <param name="updates">The assignments.</param>
    /// <returns>The merged row.</returns>
    private static Dictionary<string, object> MergeUpdatedRow(
        Dictionary<string, object> row, Dictionary<string, object> updates)
    {
        var updatedRow = new Dictionary<string, object>(row, row.Comparer);
        foreach (var (column, value) in updates)
        {
            updatedRow[column] = value;
        }

        return updatedRow;
    }

    private void ValidateUpdatedRow(Dictionary<string, object> row)
    {
        // ✅ NOT NULL validation for UPDATE
        for (int i = 0; i < this.Columns.Count; i++)
        {
            // ✅ FIX: Bounds check for IsNotNull array
            if (i < this.IsNotNull.Count && this.IsNotNull[i] && (row[this.Columns[i]] == null || row[this.Columns[i]] == DBNull.Value))
            {
                throw new InvalidOperationException($"Column '{this.Columns[i]}' cannot be NULL");
            }
        }

        // ✅ CHECK constraint validation for UPDATE
        for (int i = 0; i < this.Columns.Count; i++)
        {
            if (i < this.ColumnCheckExpressions.Count && this.ColumnCheckExpressions[i] is not null
                && !TypeConverter.EvaluateCheckConstraint(this.ColumnCheckExpressions[i], row, this.ColumnTypes))
            {
                throw new InvalidOperationException($"CHECK constraint violation for column '{this.Columns[i]}'");
            }
        }

        // Table-level CHECK constraints for UPDATE
        foreach (var checkExpr in this.TableCheckConstraints)
        {
            if (!TypeConverter.EvaluateCheckConstraint(checkExpr, row, this.ColumnTypes))
            {
                throw new InvalidOperationException($"Table CHECK constraint violation: {checkExpr}");
            }
        }
    }

    /// <summary>
    /// Patches a single row in place when the existing record bytes can be located and every
    /// updated field fits its slot (fixed-size fields resolved at their actual offsets, or an
    /// unchanged-size trailing variable field); otherwise falls back to a full serialization.
    /// A same-length patch enables an in-place overwrite (Issue #6) so the file does not grow.
    /// </summary>
    private byte[] TryPatchOrSerializeRow(byte[]? existingData, UpdateSet updates, Dictionary<string, object> row)
    {
        if (existingData is { Length: > 0 })
        {
            var patched = _fixedWidthRecords
                ? TryOverwriteFixedWidthInPlace(existingData, updates)
                : TryOverwriteFieldsInPlaceActual(existingData, updates);

            if (patched is not null)
            {
                return patched;
            }
        }

        return SerializeRowExact(row);
    }

    private void UpdateColumnarRow(Dictionary<string, object> row, IStorageEngine engine, UpdateSet updates, string? oldPkValue, Dictionary<string, object>? oldHashKeys, long rowPos, bool touchesIndex)
    {
        // Fixed-width layout step: when the row's existing bytes can be located, patch
        // only the updated fields at their actual offsets (avoiding a full serialize
        // and re-serialize round trip and a full string re-encoding). A fixed-size field keeps
        // the record length unchanged, so the write is an in-place overwrite (Issue #6)
        // and the file does not grow. Falls back to full serialization when a field
        // cannot be patched in place (e.g. a variable-length field that changes size).
        byte[] rowData;
        byte[]? existingRecord = null;
        if (rowPos >= 0)
        {
            long locateStart = Diagnostics.WritePathProfiler.Stamp();
            var existingData = engine.Read(Name, rowPos);
            existingRecord = existingData;
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.RowLocate, locateStart);

            long patchStart = Diagnostics.WritePathProfiler.Stamp();
            rowData = TryPatchOrSerializeRow(existingData, updates, row);
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.InPlacePatch, patchStart);
        }
        else
        {
            long encodeStart = Diagnostics.WritePathProfiler.Stamp();
            rowData = SerializeRowExact(row);
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Encode, encodeStart);
        }

        // Issue #6: in-place UPDATE — overwrite the record in its existing slot when
        // the new record fits (fixed-width rows, or variable-width rows whose stored
        // length is unchanged). No new version is appended, the storage reference and
        // the PK index stay valid, and no stale version is left for compaction.
        long updateStart = Diagnostics.WritePathProfiler.Stamp();
        bool updatedInPlace = rowPos >= 0 && engine.TryUpdateInPlace(Name, rowPos, rowData);
        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.EngineWrite, updateStart);

        if (updatedInPlace)
        {
            if (touchesIndex)
            {
                long indexStart = Diagnostics.WritePathProfiler.Stamp();

                // Position unchanged: move hash entries in place (values may have changed).
                MoveHashIndexesInPlace(row, oldHashKeys, rowPos);
                RepointPrimaryKeyIfChanged(row, oldPkValue, rowPos);

                Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.IndexMaintenance, indexStart);
            }

            // S2 (plan §4): otherwise the statement named no indexed column, so every entry in this
            // table's indexes still holds the same key at the same position and is already correct —
            // skipping is not an optimisation of the work, it is the removal of work that had no effect.
            // (RepointPrimaryKeyIfChanged was in any case equivalent to its own early-out here.)
        }
        else
        {
            // Columnar fallback: append new version (old ref becomes stale) + re-point indexes.
            long appendStart = Diagnostics.WritePathProfiler.Stamp();
            long newPosition = engine.Insert(Name, rowData);
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.EngineWrite, appendStart);

            long indexStart = Diagnostics.WritePathProfiler.Stamp();

            if (this.PrimaryKeyIndex >= 0)
            {
                var pkVal = row[this.Columns[this.PrimaryKeyIndex]]?.ToString() ?? string.Empty;
                this.Index.Insert(pkVal, newPosition);
            }

            // The append moved the row, so EVERY loaded hash index must drop the entry that points at the
            // position we just left — not only the ones this statement itself touches. The in-place branch's
            // S2 shortcut ("the statement named no indexed column, so every entry still holds the same key at
            // the same position") is valid only while the position is unchanged; here a kept entry is a stale
            // one, and the next lookup on that column returned the superseded record (session 71:
            // SqlInPlaceUpdateTests.SqlUpdate_VariableWidth_GrowsWhenStoredLengthChanges_StillCorrect, which
            // stopped loading every column and so stopped masking it).
            var hashKeysAtOldPosition = oldHashKeys ?? CaptureHashKeysAt(existingRecord, rowPos, engine);

            foreach (var kvp in this.hashIndexes)
            {
                if (rowPos >= 0 && hashKeysAtOldPosition != null && hashKeysAtOldPosition.TryGetValue(kvp.Key, out var oldKey))
                {
                    kvp.Value.Remove(oldKey, rowPos); // Remove old ref
                }

                kvp.Value.Add(row, newPosition); // Add new ref
            }

            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.IndexMaintenance, indexStart);

            // ✅ Track updates for compaction (only the append path creates stale versions).
            Interlocked.Increment(ref _updatedRowCount);
        }
    }

    private void UpdatePageBasedRow(Dictionary<string, object> row, IStorageEngine engine, UpdateSet updates, string? oldPkValue, Dictionary<string, object>? oldHashKeys, bool touchesIndex)
    {
        // Page-based: In-place update (or relocation when the record grows).
        // WP11: overwrite only the updated fields at their cached fixed column
        // offsets when they fit; otherwise fall back to full serialization.
        if (this.PrimaryKeyIndex < 0)
        {
            return;
        }

        var pkVal = oldPkValue ?? string.Empty;

        // §6 instrumentation (2026-09-15): this method IS the PageBased UPDATE path, and the `--pk` profile
        // attributed only ~24 % of its time because the method had no stamps at all — engine-write,
        // index-maint, in-place-patch and encode all showed ZERO calls while ~34 µs/update sat in code the
        // report could not see. The append-only sibling (UpdateColumnarRow) was already instrumented.
        long locateStart = Diagnostics.WritePathProfiler.Stamp();
        var searchResult = this.Index.Search(pkVal);
        if (!searchResult.Found)
        {
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.RowLocate, locateStart);
            return;
        }

        long position = searchResult.Value;
        byte[]? existingData = engine.Read(Name, position);
        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.RowLocate, locateStart);

        byte[] rowData;

        // The WP11 patch attempt and the fallback serialization are stamped separately, so "did the in-place
        // path engage at all on PageBased?" is answerable from the report rather than by reading the code —
        // and a fallback that runs on every row is itself the finding.
        long patchStart = Diagnostics.WritePathProfiler.Stamp();
        if (existingData != null && TryOverwriteFieldsInPlace(existingData, updates) is { } patched)
        {
            rowData = patched;
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.InPlacePatch, patchStart);

            if (engine.SupportsDeltaUpdates)
            {
                // WP13: wire the schema-aware delta codec - record
                // delta savings when the engine advertises delta support.
                RecordDeltaUpdate(existingData, patched);
            }
        }
        else
        {
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.InPlacePatch, patchStart);

            long encodeStart = Diagnostics.WritePathProfiler.Stamp();
            rowData = SerializeRowExact(row);
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Encode, encodeStart);
        }

        long writeStart = Diagnostics.WritePathProfiler.Stamp();
        long newPosition = engine.Update(Name, position, rowData);
        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.EngineWrite, writeStart);

        if (newPosition != position)
        {
            // Record was relocated to another page (growing record on a
            // full page): re-point the PK index and rebuild hash indexes.
            var newPkVal = row[this.Columns[this.PrimaryKeyIndex]]?.ToString() ?? string.Empty;

            // Only reached on relocation, so this stage's call count IS the relocation count.
            long repointStart = Diagnostics.WritePathProfiler.Stamp();
            RepointIndexesAfterRelocation(position, newPosition, pkVal, newPkVal);
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.IndexMaintenance, repointStart);
        }
        else if (touchesIndex)
        {
            // In-place update keeps the position; move hash entries in place. S2 (plan §4): skipped
            // entirely when the statement named no indexed column — the entries are already correct.
            long hashStart = Diagnostics.WritePathProfiler.Stamp();
            MoveHashIndexesInPlace(row, oldHashKeys, position);
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.HashIndexMaint, hashStart);
        }
    }

    private void MoveHashIndexesInPlace(Dictionary<string, object> row, Dictionary<string, object>? oldHashKeys, long position)
    {
        foreach (var kvp in this.hashIndexes)
        {
            if (oldHashKeys != null && oldHashKeys.TryGetValue(kvp.Key, out var oldKey))
            {
                kvp.Value.Remove(oldKey, position);
            }

            kvp.Value.Add(row, position);
        }

        // Issue #932: an in-place update keeps the position, so the B-tree covering payloads of the row are refreshed
        // from the updated values in the same step.
        this.RefreshBTreeCoveringPayloads(row, position);
    }

    /// <summary>
    /// Captures the current value of every LOADED hash index's column from the record at
    /// <paramref name="position"/>, so an append-update can drop the entries that point at the position it
    /// leaves behind.
    /// <para>
    /// Needed because the single-row UPDATE captures those values only when the statement touches a loaded
    /// index (<c>oldHashKeys</c>, the S2 shortcut) — and that shortcut only holds while the position is
    /// unchanged. On the append fallback the position moves for every row, so the entries of columns the
    /// statement does NOT name would otherwise keep pointing at the superseded record.
    /// </para>
    /// </summary>
    /// <param name="existingRecord">The record bytes already read for the patch attempt, if any.</param>
    /// <param name="position">The record's storage position, or -1 when it is not known.</param>
    /// <param name="engine">The storage engine to read the record from when it was not read already.</param>
    /// <returns>The old key per loaded index, or null when there is nothing to capture.</returns>
    private Dictionary<string, object>? CaptureHashKeysAt(byte[]? existingRecord, long position, IStorageEngine engine)
    {
        if (this.hashIndexes.Count == 0 || position < 0)
        {
            return null;
        }

        var data = existingRecord ?? engine.Read(Name, position);
        if (data is null || data.Length == 0)
        {
            return null;
        }

        var oldRow = _fixedWidthRecords
            ? DeserializeRowFixedWidth(data)
            : DeserializeRowWithSimd(data.AsSpan());
        if (oldRow is null)
        {
            return null;
        }

        var keys = new Dictionary<string, object>(this.hashIndexes.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var column in this.hashIndexes.Keys)
        {
            if (oldRow.TryGetValue(column, out var value) && value is not null)
            {
                keys[column] = value;
            }
        }

        return keys;
    }

    private void RepointPrimaryKeyIfChanged(Dictionary<string, object> row, string? oldPkValue, long position)
    {
        // Re-point the PK index only when the PK value itself changed.
        if (this.PrimaryKeyIndex < 0)
        {
            return;
        }

        var newPkVal = row[this.Columns[this.PrimaryKeyIndex]]?.ToString() ?? string.Empty;
        if (string.Equals(newPkVal, oldPkValue, StringComparison.Ordinal))
        {
            return;
        }

        if (!string.IsNullOrEmpty(oldPkValue))
        {
            this.Index.Delete(oldPkValue);
        }

        if (!string.IsNullOrEmpty(newPkVal))
        {
            this.Index.Insert(newPkVal, position);
        }
    }
    /// <summary>
    /// Resolves the rows to update as (storage position, row) pairs. A simple <c>pk = value</c>
    /// WHERE is resolved through the primary-key B-tree directly (single search + one read); a
    /// simple <c>col = value</c> WHERE on an indexed binary-collation column resolves through the
    /// hash index. Everything else falls back to <see cref="SelectInternal"/> (positions resolved
    /// via the PK when present). The position lets the columnar write path patch fields in place
    /// (fixed-width layout) instead of appending a new version.
    /// </summary>
    private List<(long Position, Dictionary<string, object> Row)> ResolveUpdateRows(string? where) // NOSONAR:S3776 - sequential guarded index-resolution steps (PK -> hash -> scan); extracting branches would re-read/duplicate shared fallbacks
    {
        var engine = GetOrCreateStorageEngine();
        var result = new List<(long, Dictionary<string, object>)>();

        // Issue #7 fast path: simple `pk = value` — single search + one read.
        if (StorageMode != StorageMode.PageBased &&
            this.PrimaryKeyIndex >= 0 &&
            !string.IsNullOrEmpty(where) &&
            TryParseSimpleWhereClause(where, out var pkCol, out var pkVal) &&
            string.Equals(pkCol, this.Columns[this.PrimaryKeyIndex], StringComparison.OrdinalIgnoreCase))
        {
            var sr = this.Index.Search(pkVal?.ToString() ?? string.Empty);
            if (sr.Found)
            {
                var data = engine.Read(Name, sr.Value);
                if (data != null)
                {
                    var row = DeserializeRowFromSpan(data);
                    if (row != null)
                    {
                        result.Add((sr.Value, row));
                    }
                }
            }

            return result;
        }

        // Hash index fast path for a simple equality on an indexed binary-collation column.
        if (!string.IsNullOrEmpty(where) &&
            TryParseSimpleWhereClause(where, out var whereCol, out var whereVal) &&
            this.EnsureAutoHashIndexRegistered(whereCol))
        {
            var colIdx = this.Columns.IndexOf(whereCol);
            var collation = colIdx >= 0 && colIdx < this.ColumnCollations.Count
                ? this.ColumnCollations[colIdx]
                : CollationType.Binary;

            if (collation == CollationType.Binary)
            {
                EnsureIndexLoaded(whereCol);
                if (this.hashIndexes.TryGetValue(whereCol, out var hashIndex) && colIdx >= 0)
                {
                    if (TryConvertSimpleWhereKey(whereVal?.ToString() ?? string.Empty, this.ColumnTypes[colIdx], out var key))
                    {
                        foreach (var pos in hashIndex.LookupPositions(key))
                        {
                            var data = engine.Read(Name, pos);
                            if (data != null)
                            {
                                var row = DeserializeRowFromSpan(data);
                                if (row != null) result.Add((pos, row));
                            }
                        }

                        return result;
                    }
                }
            }
        }

        // Fallback: full SELECT (compound/range WHERE or no usable index). Resolve positions via
        // the PK when present so the write path can still attempt an in-place update.
        var rows = SelectInternal(where, orderBy: null, asc: true, noEncrypt: false);
        foreach (var row in rows)
        {
            long position = -1;
            if (this.PrimaryKeyIndex >= 0 &&
                row.TryGetValue(this.Columns[this.PrimaryKeyIndex], out var pkValue) &&
                pkValue != null)
            {
                var sr = this.Index.Search(pkValue.ToString() ?? string.Empty);
                if (sr.Found)
                {
                    position = sr.Value;
                }
            }

            result.Add((position, row));
        }

        return result;
    }

    /// <summary>
    /// Resolves the rows an UPDATE matches through a row predicate (issue #674, step 2: a parameterised UPDATE whose
    /// WHERE the AST evaluates, so no WHERE text exists). A full scan, with the storage position resolved via the primary
    /// key exactly like the text overload's fallback, so the write path can still patch fields in place.
    /// </summary>
    /// <param name="rowPredicate">The predicate a row must satisfy.</param>
    /// <returns>The matched rows with their storage positions.</returns>
    private List<(long Position, Dictionary<string, object> Row)> ResolveUpdateRows(
        Func<Dictionary<string, object>, bool> rowPredicate)
    {
        var result = new List<(long, Dictionary<string, object>)>();

        foreach (var row in SelectInternal(where: null, orderBy: null, asc: true, noEncrypt: false))
        {
            if (!rowPredicate(row))
            {
                continue;
            }

            long position = -1;
            if (this.PrimaryKeyIndex >= 0 &&
                row.TryGetValue(this.Columns[this.PrimaryKeyIndex], out var pkValue) &&
                pkValue != null)
            {
                var sr = this.Index.Search(pkValue.ToString() ?? string.Empty);
                if (sr.Found)
                {
                    position = sr.Value;
                }
            }

            result.Add((position, row));
        }

        return result;
    }

    /// <summary>
    /// Re-points indexes after the storage engine relocated a record to another page
    /// (a growing record on a full page). The PK index is re-pointed precisely; hash
    /// indexes are marked stale so they rebuild lazily on next use.
    /// </summary>
    /// <param name="oldPosition">The storage position before relocation.</param>
    /// <param name="newPosition">The storage position after relocation.</param>
    /// <param name="oldPkValue">The PK value before the update (may be null if the table has no PK).</param>
    /// <param name="newPkValue">The PK value after the update (may be null if the table has no PK).</param>
    private void RepointIndexesAfterRelocation(long oldPosition, long newPosition, string? oldPkValue, string? newPkValue, string? changedColumn = null) // NOSONAR:S1172 - oldPosition retained for call-site symmetry with relocation-reporting engines (all callers already hold it)
    {
        if (this.PrimaryKeyIndex >= 0)
        {
            if (!string.IsNullOrEmpty(oldPkValue))
            {
                this.Index.Delete(oldPkValue);
            }

            if (!string.IsNullOrEmpty(newPkValue))
            {
                this.Index.Insert(newPkValue, newPosition);
            }
        }

        // Hash indexes are keyed by (column value → positions); without the pre-update row
        // values a precise repoint is not possible, so invalidate for a lazy rebuild.
        // PERF (plan 9 priority 3, 2026-09-21): invalidating unconditionally threw away indexes the statement
        // cannot have changed, and the next indexed operation rebuilds each of those via
        // EnsureIndexLoaded — which on PageBased scans the whole table and full-decodes every row. Measured
        // on the fair-PK arm: 100,000 decodes for a 10,000-row UPDATE batch that only sets `score` while the
        // index is on `name`, i.e. 45 % of that arm's wall time for an index that cannot have gone stale.
        // Callers that know the statement's column set pass it here; every other caller keeps the previous
        // unconditional behaviour (changedColumn == null).
        foreach (var col in this.loadedIndexes)
        {
            if (changedColumn is not null && !string.Equals(col, changedColumn, StringComparison.Ordinal))
            {
                continue;
            }

            this.staleIndexes.Add(col);
            this._indexReadyCache.TryRemove(col, out _);
        }
    }

    /// <summary>
    /// Processes multiple UPDATE operations under a single write lock.
    /// PERF: Avoids N lock acquisitions + N SelectInternal calls when each WHERE targets
    /// a single row via an indexed column. Caches column metadata once for the batch.
    /// <para>
    /// Text adapter: the operation's key is resolved from its WHERE string inside the shared core,
    /// once per operation — the same single parse the PK branch and the registered-index branch used
    /// to perform separately. Callers that already hold the key as a typed value use
    /// <see cref="UpdateMultipleStructured"/> instead, which skips that parse entirely.
    /// </para>
    /// </summary>
    /// <param name="operations">List of (whereClause, updates) pairs.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void UpdateMultiple(List<(string where, Dictionary<string, object> updates)> operations)
    {
        if (operations.Count == 0) return;

        // §5.3 session 2 (2026-09-26): the per-batch normalization into the shared core's operation shape.
        // Both entry points re-list their caller's operations, so this stamp is on both — one List of one
        // five-part tuple per operation, and the only allocation either caller makes before the core starts.
        long batchPrepStart = Diagnostics.WritePathProfiler.Stamp();
        var structured = new List<(string Where, string? KeyColumn, object? KeyValue, string? KeyLiteral, UpdateSet Updates)>(operations.Count);
        foreach (var (where, updates) in operations)
        {
            structured.Add((where, null, null, null, new UpdateSet(updates)));
        }

        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.BatchPrep, batchPrepStart);

        UpdateMultipleCore(structured);
    }

    /// <summary>
    /// Batch UPDATE for a caller that has <b>already</b> put its operations in the shared core's own shape —
    /// the SQL batch dispatcher, whose classifier resolves a canonical statement's key and literal while it
    /// still has them as spans (session 76).
    /// <para>
    /// It exists so that the dispatcher's operations do not have to be re-listed, re-texted and re-parsed one
    /// layer below: <see cref="UpdateMultiple"/> (text adapter) and <see cref="UpdateMultipleStructured"/>
    /// (typed adapter) both normalize what their callers handed them, and this entry point is the one caller
    /// that needs no normalization at all. The batch-prep stage therefore stays empty on the SQL route — it
    /// stamps the two adapters' re-listing, which this path never performs.
    /// </para>
    /// </summary>
    /// <param name="operations">
    /// One (where text, key column, key value, raw key literal, updates) tuple per operation. A canonical
    /// statement from the classifier carries an empty where text with its key filled in; every other
    /// statement carries its where text with the key fields null, exactly as the text route always has.
    /// </param>
    /// <returns>The number of rows matched and updated.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int UpdateMultiplePrepared(
        IReadOnlyList<(string Where, string? KeyColumn, object? KeyValue, string? KeyLiteral, UpdateSet Updates)> operations)
    {
        ArgumentNullException.ThrowIfNull(operations);
        if (operations.Count == 0) return 0;

        return UpdateMultipleCore(operations);
    }

    /// <summary>
    /// SQL-free batch UPDATE — the UPDATE sibling of the INSERT fast path
    /// (<c>InsertBatch(object[][], columnOrder)</c>): the caller supplies the key column with its
    /// <b>already-typed</b> value plus the typed SET values, so the engine performs no statement
    /// classification, no WHERE-string rebuild and no literal-to-typed conversion per operation.
    /// </summary>
    /// <param name="operations">One (key column, typed key value, typed SET values) triple per operation.</param>
    /// <returns>The number of rows matched and updated.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int UpdateMultipleStructured(
        IReadOnlyList<(string KeyColumn, object? KeyValue, Dictionary<string, object> Updates)> operations)
    {
        ArgumentNullException.ThrowIfNull(operations);
        if (operations.Count == 0) return 0;

        // §5.3 session 2 (2026-09-26): see UpdateMultiple — same normalization, same stamp. The validation
        // runs inside the stamped region and is wrapped so a rejected operation cannot leave the profiler's
        // allocation checkpoint open (the report surfaces a leftover depth rather than hiding it).
        long batchPrepStart = Diagnostics.WritePathProfiler.Stamp();
        var structured = new List<(string Where, string? KeyColumn, object? KeyValue, string? KeyLiteral, UpdateSet Updates)>(operations.Count);
        try
        {
            foreach (var (keyColumn, keyValue, updates) in operations)
            {
                if (string.IsNullOrWhiteSpace(keyColumn))
                {
                    throw new ArgumentException("A key column is required for every batch UPDATE operation.", nameof(operations));
                }

                if (keyValue is null)
                {
                    throw new ArgumentException("A non-null key value is required for every batch UPDATE operation.", nameof(operations));
                }

                ArgumentNullException.ThrowIfNull(updates);
                structured.Add((string.Empty, keyColumn, keyValue, null, new UpdateSet(updates)));
            }
        }
        finally
        {
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.BatchPrep, batchPrepStart);
        }

        return UpdateMultipleCore(structured);
    }

    /// <summary>
    /// Shared UPDATE batch core. Every operation carries either a WHERE string (text callers) or an
    /// already-typed key (structured callers). The key is resolved <b>once</b> per operation — parsed
    /// out of the predicate text when that is what the caller had, taken as given otherwise — and both
    /// fast branches below read that single resolution, so no predicate is ever parsed twice.
    /// </summary>
    /// <param name="operations">
    /// One (where text, optional key column, optional typed key value, optional raw key literal, updates)
    /// per operation. The raw literal is carried <b>instead of</b> the predicate text by callers that have it
    /// (the SQL batch classifier, which reads it out of the statement as a span): the key resolution below
    /// then skips the text parse entirely, and the <c>SelectInternal</c> fallback rebuilds the identical
    /// predicate text from it — which is why it is kept rather than formatted back out of the value.
    /// </param>
    /// <returns>The number of rows matched and updated.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int UpdateMultipleCore(
        IReadOnlyList<(string Where, string? KeyColumn, object? KeyValue, string? KeyLiteral, UpdateSet Updates)> operations)
    {
        if (this.isReadOnly) throw new ReadOnlyDatabaseException(ReadOnlyUpdateError);
        if (operations.Count == 0) return 0;

        int updatedRows = 0;

        this.rwLock.EnterWriteLock();
        byte[]? pooledSnapshot = null;
        try
        {
            var engine = GetOrCreateStorageEngine();
            // Load every registered hash index before the write loop so the append fallback can
            // remove the stale record from all indexes (unloaded indexes would later be rebuilt
            // from the file INCLUDING the stale record).
            EnsureAllRegisteredIndexesLoaded();

            // Whole-file snapshot for the per-row fastPatch reads below. The DELETE path's helper refuses
            // encrypted files (it deserializes plaintext keys out of its snapshot); the UPDATE locate only
            // ever slices ONE record and hands it to the field patcher, so it can serve the same ciphertext
            // snapshot and decrypt that record on demand — which is what the default (encrypted)
            // configuration used to pay as a per-record read for every updated row.
            // A position that already has a buffered in-place overwrite in this transaction is NEVER served
            // from the snapshot (its disk bytes would be stale) — it falls back to the per-record read, which
            // honors the write-behind buffer.
            // §5.5 instrumentation (2026-09-21): this one call allocates the whole data file and was
            // invisible, so it read as per-operation cost spread over the batch below it.
            long snapshotStart = Diagnostics.WritePathProfiler.Stamp();
            var (wholeFile, wholeFileLength, wholeFileEncrypted) = TryLoadWholeFileForUpdatePatch(operations.Count, out pooledSnapshot);
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.RowSnapshot, snapshotStart);

            // B8: single-pass contiguous UPDATE — when every operation is a `pk = <literal>` match on a
            // plaintext fixed-width table with physically adjacent PK-ordered records, the old records
            // are read as ONE contiguous byte range and patched in memory (no per-row pread). Strictly
            // gated; any mismatch falls back to the generic per-row loop below.
            long contiguousStart = Diagnostics.WritePathProfiler.Stamp();
            bool handledContiguously = TryBulkUpdateContiguousFixedWidth(engine, operations);
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.RowLocate, contiguousStart);
            if (handledContiguously)
            {
                // The contiguous path reports success only after patching EVERY operation's record
                // (any miss or failed patch falls back), so its updated-row count is the op count.
                return operations.Count;
            }

            int appendedInBatch = 0; // only appends create stale versions that need compaction

            // Diagnostics (session 76, plan §5 item 2): only operations whose key the caller handed in skip
            // the predicate parse below, so counting them makes the routing observable from a test instead of
            // only from a profile. Accumulated in a local and published once per batch — the counter must not
            // put an atomic per operation into the loop it measures.
            long structuredOps = 0;

            // Key changes are validated for the whole batch before any operation is written (known issues §8/§9).
            ValidateBatchKeyChanges(operations);

            // U3 (2026-12-16, plan §5): while the key column is unchanged, the per-operation setup below
            // resolves the same PK match, the same auto-registered hash index and the same column index and
            // type, and the fast-patch gate's structural half re-scans the table constraints. Hoisting that
            // half out of the loop and caching the key-column resolution per key column removes the scan,
            // the list search and the lock-free index-ready lookup from the per-operation path.
            bool structuralFastPatchAllowed =
                (StorageMode == StorageMode.Columnar || _fixedWidthRecords) &&
                this.TableCheckConstraints.Count == 0 &&
                !HasColumnCheckConstraints();
            int primaryKeyIndex = this.PrimaryKeyIndex;
            string? primaryKeyColumn = primaryKeyIndex >= 0 ? this.Columns[primaryKeyIndex] : null;

            string? cachedKeyColumn = null;
            bool cachedKeyIsPk = false;
            bool cachedKeyHashContextResolved = false;
            bool cachedKeyHasHashIndexLookup = false;
            HashIndex? cachedKeyHashIndex = null;
            DataType cachedKeyColumnType = DataType.Integer;

            // U3: one reused row list instead of a fresh List per operation. Its entries are consumed by the
            // write loop below before the next operation starts, so the clear is enough to release them.
            var rows = new List<(long Position, Dictionary<string, object>? Row, byte[]? Raw)>(2);

            foreach (var (where, structuredKeyColumn, structuredKeyValue, structuredKeyLiteral, updates) in operations)
            {
                // §5.3 session 2 (2026-09-26): the per-operation head of this loop — key resolution, the
                // fast-patch gate and the touch-the-index scan — was the last per-operation region without a
                // stamp, which is why the batch pass attributed ~81 % of its wall time and the remainder only
                // had a name ("dispatch/per-operation glue"). It closes again right after that scan; the
                // locate, capture, patch, write and index stages below keep their own stamps.
                long opSetupStart = Diagnostics.WritePathProfiler.Stamp();

                // One key resolution per operation. Text callers get it from the predicate text —
                // the parse both fast branches below used to perform separately; structured callers
                // hand it in already typed, so nothing is parsed at all.
                string? keyColumn = structuredKeyColumn;
                object? keyValue = structuredKeyValue;
                if (keyColumn is null && !string.IsNullOrEmpty(where) &&
                    TryParseSimpleWhereClause(where, out var parsedKeyColumn, out var parsedKeyValue))
                {
                    keyColumn = parsedKeyColumn;
                    keyValue = parsedKeyValue;
                }

                if (structuredKeyColumn is not null)
                {
                    structuredOps++;
                }

                // B7: when the operation only touches non-indexed, non-PK columns on a table
                // without CHECK constraints, matching rows are patched directly on their raw bytes
                // (only the changed fields at their actual slot offsets) — no full-row
                // deserialization. This is the hot path for
                // `UPDATE t SET score = ... WHERE indexed_col = ...`.
                // §6 (2026-09-16): `_fixedWidthRecords` now joins this gate, and the engine needs no new primitive to
                // support it — the default IStorageEngine.TryUpdateInPlaceSameLength routes to TryUpdateInPlace,
                // which PageBasedEngine implements. The patch is length-preserving for a fixed-width record (fields
                // are written at their fixed slot offsets), so the write cannot relocate and the storage reference
                // stays valid, which is the property this gate was protecting. The Columnar half is unchanged: a
                // legacy variable-width patch may change the length, and that engine handles the case as it always has.
                // The gate consumes the SAME resolved key as the branches below (structured callers
                // carry no predicate text, so a gate that re-parsed `where` would silently send every
                // structured operation down the full deserialize/re-serialize fallback).
                bool fastPatch = structuralFastPatchAllowed &&
                    keyColumn is not null &&
                    !updates.ContainsKey(keyColumn) &&
                    (primaryKeyColumn is null || !updates.ContainsKey(primaryKeyColumn)) &&
                    !TouchesVectorIndexedColumn(updates);

                // The raw-byte patch writes the record in place without re-pointing hash indexes, so
                // when the update touches a hash-indexed column those entries must be re-pointed
                // explicitly (old key removed, new key added at the same position) after the write.
                // U3: the single-assignment form tests one column directly instead of walking a set.
                bool touchesHashIndexedColumn = false;
                if (this.hashIndexes.Count > 0)
                {
                    if (updates.IsSingle)
                    {
                        touchesHashIndexedColumn = this.hashIndexes.ContainsKey(updates.SingleColumn!);
                    }
                    else
                    {
                        foreach (var (updateKey, _) in updates) // NOSONAR:S3267 - multi-column SET is rare; LINQ would allocate per op in the batch-DML hot path
                        {
                            if (this.hashIndexes.ContainsKey(updateKey))
                            {
                                touchesHashIndexedColumn = true;
                                break;
                            }
                        }
                    }
                }

                Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.OpSetup, opSetupStart);

                // Resolve matching rows as (storage position, row, raw bytes) so the columnar
                // write path can patch fields in place even when the table has no primary key.
                // The position comes from the hash index / PK lookup already performed here; in
                // fast-patch mode the raw record bytes are kept instead of a deserialized row.
                // U3: the list is the loop-level buffer declared above; rows.Clear() starts this operation.
                rows.Clear();
                bool located = false;

                // Issue #7/#8 fast path (mirrors CollectDeleteRecords): a simple `pk = value` WHERE
                // on a table with a PK resolves through the PK B-tree directly (single search + one read)
                // instead of SelectInternal full-row materialization. When the key is not found the generic
                // machinery below still runs.
                // ⚠️ Kept relaxed (2026-09-16) — and it is only useful PAIRED with the `fastPatch` gate above, which
                // is why relaxing it alone measured as no change: with fastPatch false this route deserializes the
                // row anyway, so both together are what skip the re-serialize. The decision here is only how the row
                // is *located*, and the PageBased write arm already re-points indexes when a record relocates
                // (RepointIndexesAfterRelocation), so relocation was never this decision's business. Alone it changed
                // nothing measurable (30,037 vs 33,933 ops/s); paired with the fast patch it is the route that keeps
                // the record as raw bytes instead of materializing it.
                //
                // §5.5 (iii), session 74 (2026-09-27): this locate had no stage of its own, and it is the one the
                // `--pk` arm actually uses. The two branches below are mutually exclusive per operation — this PK
                // B-tree search (one search plus one record read) and the registered-hash-index lookup
                // (`RowLocateIndex` since 2026-09-21) — so one stamp opens here and closes after both, which is why
                // no operation can be counted twice. The batch-level `row-locate` reading (one call: the contiguous
                // attempt) stays comparable, and the `SelectInternal` fallback keeps the `row-locate` it already had.
                long locateIndexStart = Diagnostics.WritePathProfiler.Stamp();

                // U3: the key-column resolution (PK match, auto-registered hash index, column index and
                // type) is cached per key column and refreshed only when the column changes.
                if (!string.Equals(cachedKeyColumn, keyColumn, StringComparison.Ordinal))
                {
                    cachedKeyColumn = keyColumn;
                    cachedKeyIsPk = primaryKeyColumn is not null &&
                        keyColumn is not null &&
                        string.Equals(keyColumn, primaryKeyColumn, StringComparison.OrdinalIgnoreCase);
                    cachedKeyHashContextResolved = false;
                    cachedKeyHasHashIndexLookup = false;
                    cachedKeyHashIndex = null;
                }

                if (cachedKeyIsPk)
                {
                    var fastSearch = this.Index.Search(keyValue?.ToString() ?? string.Empty);
                    if (fastSearch.Found)
                    {
                        byte[]? fastData;
                        if (fastPatch && wholeFile != null &&
                            (this.storage is null || !this.storage.HasBufferedOverwriteAt(DataFile, fastSearch.Value)))
                        {
                            fastData = TrySlicePayloadFromFile(wholeFile, wholeFileLength, fastSearch.Value, wholeFileEncrypted);
                            if (fastData is null && wholeFileEncrypted)
                            {
                                // A storage implementation without DecryptRecordPayload, or a frame that will
                                // not open. The per-record read is the path the plaintext arm already uses;
                                // skipping the row instead would silently drop the update.
                                fastData = engine.Read(Name, fastSearch.Value);
                            }
                        }
                        else
                        {
                            fastData = engine.Read(Name, fastSearch.Value);
                        }

                        if (fastData != null)
                        {
                            located = true;
                            if (fastPatch)
                            {
                                rows.Add((fastSearch.Value, null, fastData));
                            }
                            else
                            {
                                rows.Add((fastSearch.Value, DeserializeRow(fastData), null));
                            }
                        }
                    }
                }

                if (!located && keyColumn is not null)
                {
                    // §5.5 instrumentation (2026-09-21; stamp opened above the PK branch since 2026-09-27): the
                    // registered-index lookup plus the record read/slice had no stamp at all, which is why §5.3
                    // could attribute only 39-61 % of the arm. The stamp opens above because either branch is the
                    // per-operation locate and only one of them can fire.
                    // U3: the auto-registration, index load, hash-index lookup and column-index resolution are
                    // the same for every operation on this key column, so they run once per key column.
                    if (!cachedKeyHashContextResolved)
                    {
                        cachedKeyHashContextResolved = true;
                        if (this.EnsureAutoHashIndexRegistered(keyColumn))
                        {
                            EnsureIndexLoaded(keyColumn);
                            if (this.hashIndexes.TryGetValue(keyColumn, out var hashIndex))
                            {
                                var colIdx = this.Columns.IndexOf(keyColumn);
                                if (colIdx >= 0)
                                {
                                    cachedKeyHashIndex = hashIndex;
                                    cachedKeyColumnType = this.ColumnTypes[colIdx];
                                    cachedKeyHasHashIndexLookup = true;
                                }
                            }
                        }
                    }

                    if (cachedKeyHasHashIndexLookup)
                    {
                        var key = CoerceStructuredKeyForHashLookup(
                            keyValue,
                            cachedKeyColumnType);

                        if (key != null)
                        {
                            located = true;
                            foreach (var pos in cachedKeyHashIndex!.LookupPositionsUnsafe(key))
                            {
                                byte[]? data;
                                if (fastPatch && wholeFile != null &&
                                    (this.storage is null || !this.storage.HasBufferedOverwriteAt(DataFile, pos)))
                                {
                                    data = TrySlicePayloadFromFile(wholeFile, wholeFileLength, pos, wholeFileEncrypted);
                                    if (data is null && wholeFileEncrypted)
                                    {
                                        data = engine.Read(Name, pos);
                                    }
                                }
                                else
                                {
                                    data = engine.Read(Name, pos);
                                }

                                if (data != null)
                                {
                                    if (fastPatch)
                                    {
                                        rows.Add((pos, null, data));
                                    }
                                    else
                                    {
                                        var row = DeserializeRow(data);
                                        if (row != null) rows.Add((pos, row, null));
                                    }
                                }
                            }
                        }
                    }
                }

                Diagnostics.WritePathProfiler.Add(
                    Diagnostics.WritePathProfiler.Stage.RowLocateIndex, locateIndexStart);

                if (!located)
                {
                    // §6 instrumentation (2026-09-15): the "full-row materialization plus a per-row re-search"
                    // §6 named by reading, and one of the two regions this engine's UPDATE arm left
                    // unattributed. ⚠️ The 2026-09-15 sentence that followed — "PageBased reaches here for every
                    // statement because its contiguous, PK-lookup and raw-byte fast paths are all gated away from
                    // it" — was true of the route the arm took then (`ResolveUpdateRows`, whose PK branch is still
                    // gated on `StorageMode != PageBased`, :2186); it is NOT true of this core since the SQL batch
                    // dispatcher began aggregating UPDATE statements into one call (`Database.Batch.cs:1401-1407`). The
                    // ungated PK branch above now serves the `--pk` arm, and this fallback's `row-locate` reads a
                    // call count of 1 there (the contiguous attempt only — session 74's profile). It still fires
                    // for compound/unindexed predicates and for tables without a primary key.
                    // Text callers already hold the predicate; a structured caller gets it built here —
                    // this branch is the only one that needs the string at all. A classifier-supplied
                    // literal is preferred over rebuilding from the value: `column = <raw literal>` is
                    // byte-for-byte the predicate the text route would have carried, so a statement whose
                    // key was claimed as structured reaches this fallback with exactly the text it would
                    // have had before (session 76) — including the quoting the literal arrived in.
                    string fallbackWhere;
                    if (where.Length > 0 || keyColumn is null)
                    {
                        fallbackWhere = where;
                    }
                    else if (structuredKeyLiteral is not null)
                    {
                        fallbackWhere = keyColumn + " = " + structuredKeyLiteral;
                    }
                    else
                    {
                        fallbackWhere = BuildStructuredWhereText(keyColumn, keyValue);
                    }
                    long locateStart = Diagnostics.WritePathProfiler.Stamp();
                    foreach (var row in SelectInternal(fallbackWhere, orderBy: null, asc: true, noEncrypt: false))
                    {
                        long position = -1;
                        if (this.PrimaryKeyIndex >= 0 &&
                            row.TryGetValue(this.Columns[this.PrimaryKeyIndex], out var pkValue) &&
                            pkValue != null)
                        {
                            var sr = this.Index.Search(pkValue.ToString() ?? string.Empty);
                            if (sr.Found)
                            {
                                position = sr.Value;
                            }
                        }

                        rows.Add((position, row, null));
                    }

                    Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.RowLocate, locateStart);
                }

                // Every located row is written in one of the branches below (the in-place patch falls
                // back to a full serialization when a field does not fit), so the located count is the
                // updated count — and it is the only single place both branches pass through.
                updatedRows += rows.Count;

                foreach (var (rowPosition, resolvedRow, rawData) in rows)
                {
                    // B7: fast patch — overwrite only the changed fields at their slot offsets in
                    // the existing record bytes (no full-row deserialization). The in-place write
                    // keeps the storage position, and since no indexed / PK column is touched the
                    // index entries stay valid.
                    Dictionary<string, object>? row = resolvedRow;
                    if (fastPatch && rowPosition >= 0 && rawData is { Length: > 0 })
                    {
                        // NOT NULL validation on the changed values only.
                        for (int i = 0; i < this.Columns.Count; i++)
                        {
                            if (i < this.IsNotNull.Count && this.IsNotNull[i] &&
                                updates.TryGetValue(this.Columns[i], out var newVal) &&
                                (newVal == null || newVal == DBNull.Value))
                            {
                                throw new InvalidOperationException($"Column '{this.Columns[i]}' cannot be NULL");
                            }
                        }

                        // §5.3 (2026-09-26): the values the index maintenance below needs are read from the
                        // record BEFORE the patch overwrites it. A fixed-width record's patch re-points the
                        // column's slot to its new overflow block and frees the block that held the old value,
                        // so afterwards the record no longer carries what the index has to remove. Reading the
                        // column here is also one column read instead of the whole-row decode this replaced
                        // (`row-decode` measured 10,000 calls / 623 B per row / 20,6 % of the profiled batch
                        // UPDATE pass on the default job — worklog, 2026-09-26). Stamped as `row-decode` on
                        // purpose: the bucket then compares the replacement against what it replaced.
                        List<(string Column, object? OldValue)>? indexedOldValues = null;
                        if (touchesHashIndexedColumn)
                        {
                            long captureStart = Diagnostics.WritePathProfiler.Stamp();
                            indexedOldValues = TryCaptureIndexedOldValues(rawData, updates);
                            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.RowDecode, captureStart);
                        }

                        long patchStart = Diagnostics.WritePathProfiler.Stamp();
                        // U2 (2026-12-16): the non-fixed-width record patches the per-operation buffer in
                        // place — the locate hands out a fresh array (TrySlicePayloadFromFile / the storage
                        // read both return a caller-owned copy), so the full-record copy is dropped.
                        byte[]? patched = _fixedWidthRecords
                            ? TryOverwriteFixedWidthInPlace(rawData, updates)
                            : TryOverwriteFieldsInPlaceActualInPlace(rawData, updates);
                        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.InPlacePatch, patchStart);

                        long writeStart = Diagnostics.WritePathProfiler.Stamp();
                        bool patchedInPlace = patched is not null &&
                            engine.TryUpdateInPlaceSameLength(Name, rowPosition, patched);
                        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.EngineWrite, writeStart);

                        if (patchedInPlace)
                        {
                            // The record was overwritten in place; when the update changed a hash-indexed
                            // column, re-point its entries (old key removed, new key added at the same
                            // position). Non-indexed updates skip this entirely.
                            //
                            // The old values come from the pre-patch capture above. When that could not walk the
                            // record (an unusual/corrupt layout) the whole-row decode is kept as the fallback, so
                            // index maintenance is never silently skipped — and only for an operation that does
                            // touch a hash-indexed column, exactly as before this change.
                            if (touchesHashIndexedColumn && indexedOldValues is null && !ReferenceEquals(patched, rawData))
                            {
                                // The pre-patch capture cannot come back empty for the in-place-buffer variant:
                                // pass 1 of the patch validated the same layout and column map the capture
                                // walks, and rawData now carries the new values. The whole-row fallback
                                // therefore only serves the non-mutating (fixed-width) patch.
                                indexedOldValues = TryDecodeIndexedOldValues(DeserializeRow(rawData), updates);
                            }

                            if (indexedOldValues is not null)
                            {
                                foreach (var (colName, oldVal) in indexedOldValues)
                                {
                                    if (!updates.TryGetValue(colName, out var newVal) ||
                                        !this.hashIndexes.TryGetValue(colName, out var hashIdx))
                                    {
                                        continue;
                                    }

                                    if (oldVal is not null)
                                    {
                                        long hashRemoveStart = Diagnostics.WritePathProfiler.Stamp();
                                        hashIdx.Remove(oldVal, rowPosition);
                                        Diagnostics.WritePathProfiler.Add(
                                            Diagnostics.WritePathProfiler.Stage.IndexMaintenance,
                                            hashRemoveStart);
                                    }

                                    // A NULL value has no index entry — the same rule the append fallback path
                                    // applies (`if (row.TryGetValue(key, out var newKey) && newKey is not null)`):
                                    // the superseded entry is dropped and nothing is added in its place.
                                    if (newVal is not null)
                                    {
                                        long hashAddStart = Diagnostics.WritePathProfiler.Stamp();
                                        hashIdx.Add(newVal, rowPosition);
                                        Diagnostics.WritePathProfiler.Add(
                                            Diagnostics.WritePathProfiler.Stage.IndexMaintenance,
                                            hashAddStart);
                                    }
                                }
                            }

                            continue;
                        }

                        // The patch did not fit (variable-length growth) or the engine refused the in-place
                        // write → full-row fallback below. When the patch already mutated the per-op buffer
                        // (U2), the pre-patch bytes come back from storage: the refused overwrite was neither
                        // written nor buffered, and the storage read returns a caller-owned copy. The
                        // non-mutating patch leaves rawData as the old record, so it needs no re-read.
                        var fallbackData = ReferenceEquals(patched, rawData)
                            ? engine.Read(Name, rowPosition) ?? rawData
                            : rawData;
                        row = DeserializeRow(fallbackData);
                        if (row is null) continue;
                    }

                    row ??= resolvedRow;
                    if (row is null) continue;
                    // v2: capture the old PK and indexed-column values BEFORE applying updates,
                    // avoiding a full row dictionary copy per row (WP3 allocation reduction).
                    object? oldPkValue = null;
                    if (this.PrimaryKeyIndex >= 0 && row.TryGetValue(this.Columns[this.PrimaryKeyIndex], out var pk))
                    {
                        oldPkValue = pk;
                    }

                    Dictionary<string, object?>? oldHashValues = null;
                    if (this.hashIndexes.Count > 0)
                    {
                        oldHashValues = new Dictionary<string, object?>(this.hashIndexes.Count, StringComparer.OrdinalIgnoreCase);
                        foreach (var key in this.hashIndexes.Keys)
                        {
                            if (row.TryGetValue(key, out var oldVal) && oldVal is not null)
                                oldHashValues[key] = oldVal;
                        }
                    }

                    foreach (var update in updates)
                        row[update.Key] = update.Value;

                    // NOT NULL validation
                    for (int i = 0; i < this.Columns.Count; i++)
                    {
                        if (i < this.IsNotNull.Count && this.IsNotNull[i] &&
                            (row[this.Columns[i]] == null || row[this.Columns[i]] == DBNull.Value))
                        {
                            throw new InvalidOperationException($"Column '{this.Columns[i]}' cannot be NULL");
                        }
                    }

                    // CHECK constraint validation
                    for (int i = 0; i < this.Columns.Count; i++)
                    {
                        if (i < this.ColumnCheckExpressions.Count && this.ColumnCheckExpressions[i] is not null
                            && !TypeConverter.EvaluateCheckConstraint(this.ColumnCheckExpressions[i], row, this.ColumnTypes))
                        {
                            throw new InvalidOperationException($"CHECK constraint violation for column '{this.Columns[i]}'");
                        }
                    }

                    // Table-level CHECK constraints
                    foreach (var checkExpr in this.TableCheckConstraints)
                    {
                        if (!TypeConverter.EvaluateCheckConstraint(checkExpr, row, this.ColumnTypes))
                        {
                            throw new InvalidOperationException($"Table CHECK constraint violation: {checkExpr}");
                        }
                    }

                    // Issue #957: a declared json column is TEXT whose value must be well-formed JSON.
                    JsonColumnGuard.ValidateRow(this, row);

                        // Serialize (WP13: exact-size allocation, no pool + copy). The columnar
                        // branch patches only the updated fields at their actual offsets instead.
                        byte[] rowData;

                        if (StorageMode == StorageMode.Columnar)
                        {
                            long oldPosition = rowPosition;
                            if (oldPosition < 0 && this.PrimaryKeyIndex >= 0)
                            {
                                var pkVal = oldPkValue?.ToString() ?? string.Empty;
                                var searchResult = this.Index.Search(pkVal);
                                if (searchResult.Found)
                                    oldPosition = searchResult.Value;
                            }

                            // Fixed-width layout step: patch only the updated fields at their actual
                            // offsets in the existing record (no deserialize → mutate → re-serialize
                            // round trip). A fixed-size field keeps the record length unchanged, so
                            // the write is an in-place overwrite (Issue #6) and the file does not
                            // grow. Falls back to full serialization when a field cannot be patched.
                            if (oldPosition >= 0)
                            {
                                var existingData = engine.Read(Name, oldPosition);
                                rowData = TryPatchOrSerializeRow(existingData, updates, row);
                            }
                            else
                            {
                                // Serialize (WP13: exact-size allocation, no pool + copy)
                                rowData = SerializeRowExact(row);
                            }

                            // Issue #6: in-place UPDATE — overwrite the record in its existing slot
                            // when the new record fits; the storage reference and PK index stay valid.
                            if (oldPosition >= 0 && engine.TryUpdateInPlace(Name, oldPosition, rowData))
                            {
                                // Position unchanged: move hash entries in place (values may have changed).
                                foreach (var hashIndex in this.hashIndexes)
                                {
                                    if (oldPosition >= 0 &&
                                        oldHashValues is not null &&
                                        oldHashValues.TryGetValue(hashIndex.Key, out var oldKey) &&
                                        oldKey is not null)
                                    {
                                        hashIndex.Value.Remove(oldKey, oldPosition);
                                    }

                                    if (row.TryGetValue(hashIndex.Key, out var newKey) && newKey is not null)
                                        hashIndex.Value.Add(newKey, oldPosition);
                                }

                                // Re-point the PK index only when the PK value itself changed.
                                if (this.PrimaryKeyIndex >= 0)
                                {
                                    var newPkVal = row[this.Columns[this.PrimaryKeyIndex]]?.ToString() ?? string.Empty;
                                    if (!string.Equals(newPkVal, oldPkValue?.ToString(), StringComparison.Ordinal))
                                    {
                                        if (oldPkValue?.ToString() is { Length: > 0 } oldPkString)
                                            this.Index.Delete(oldPkString);
                                        if (!string.IsNullOrEmpty(newPkVal))
                                            this.Index.Insert(newPkVal, oldPosition);
                                    }
                                }
                            }
                            else
                            {
                                // §6 instrumentation (2026-09-15): this is the PageBased update's actual write —
                                // the `else` of `TryUpdateInPlace`, i.e. append a new version and re-point the
                                // indexes. It was entirely unstamped, which is why that arm attributed only
                                // ~31 %: the Columnar branch above is skipped for PageBased, and the
                                // `fastPatch` branch's engine-write stamp (:2402) never runs on this engine
                                // either.
                                long writeStart = Diagnostics.WritePathProfiler.Stamp();
                                long newPosition = engine.Insert(Name, rowData);
                                Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.EngineWrite, writeStart);

                                if (this.PrimaryKeyIndex >= 0)
                                {
                                    long repointStart = Diagnostics.WritePathProfiler.Stamp();
                                    var pkVal = row[this.Columns[this.PrimaryKeyIndex]]?.ToString() ?? string.Empty;
                                    this.Index.Delete(pkVal);
                                    this.Index.Insert(pkVal, newPosition);
                                    Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.IndexMaintenance, repointStart);
                                }

                                foreach (var hashIndex in this.hashIndexes)
                                {
                                    if (oldPosition >= 0 &&
                                        oldHashValues is not null &&
                                        oldHashValues.TryGetValue(hashIndex.Key, out var oldKey) &&
                                        oldKey is not null)
                                    {
                                        hashIndex.Value.Remove(oldKey, oldPosition);
                                    }

                                    if (row.TryGetValue(hashIndex.Key, out var newKey) && newKey is not null)
                                        hashIndex.Value.Add(newKey, newPosition);
                                }

                                appendedInBatch++; // append fallback: stale version left for compaction
                            }
                        }
                        else // PageBased
                        {
                            // §2 instrumentation (2026-09-16): the two regions §6 named as unstamped on this route —
                            // the serialize and the page write. PageBased UPDATE attributes only ~45 % of its pass
                            // (209.7 ms of stages against a 470 ms pass, 46.98 µs/update) and the in-place machinery
                            // never fires here (zero calls for in-place-patch, engine-write, index-maint, encode), so
                            // what remains has to be split before it can be attacked.
                            long encodeStart = Diagnostics.WritePathProfiler.Stamp();
                            rowData = SerializeRowExact(row);
                            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Encode, encodeStart);

                            long position = rowPosition;
                            string? pkVal = this.PrimaryKeyIndex >= 0 ? oldPkValue?.ToString() : null;
                            if (position < 0 && this.PrimaryKeyIndex >= 0)
                            {
                                pkVal = oldPkValue?.ToString() ?? string.Empty;
                                var searchResult = this.Index.Search(pkVal);
                                if (searchResult.Found)
                                    position = searchResult.Value;
                            }

                            if (position >= 0)
                            {
                                // §2 instrumentation: the page write itself, which the fastPatch branch's
                                // engine-write stamp never covered because that branch is Columnar-only.
                                long pageWriteStart = Diagnostics.WritePathProfiler.Stamp();
                                long newPosition = engine.Update(Name, position, rowData);
                                Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.EngineWrite, pageWriteStart);

                                if (newPosition != position)
                                {
                                    // Record was relocated to another page: re-point the PK
                                    // index and rebuild hash indexes lazily.
                                    var newPkVal = row.TryGetValue(this.Columns[this.PrimaryKeyIndex], out var newPk)
                                        ? newPk?.ToString() ?? string.Empty
                                        : string.Empty;
                                    RepointIndexesAfterRelocation(position, newPosition, pkVal, newPkVal);
                                }
                                else
                                {
                                    // In-place update keeps the position; move hash entries in place.
                                    foreach (var hashIndex in this.hashIndexes)
                                    {
                                        if (oldHashValues is not null &&
                                            oldHashValues.TryGetValue(hashIndex.Key, out var oldKey) &&
                                            oldKey is not null)
                                        {
                                            hashIndex.Value.Remove(oldKey, position);
                                        }

                                        if (row.TryGetValue(hashIndex.Key, out var newKey) && newKey is not null)
                                            hashIndex.Value.Add(newKey, position);
                                    }
                                }
                            }
                        }

                        // Issue #963: the row image is durable, so a live vector index is told about it. The fast-patch
                        // branch above never reaches here: its gate excludes a statement that assigns an indexed vector.
                        if (TouchesVectorIndexedColumn(updates))
                        {
                            NotifyVectorRowChanged(row);
                        }
                }
            }

            if (StorageMode == StorageMode.Columnar && appendedInBatch > 0)
            {
                Interlocked.Add(ref _updatedRowCount, appendedInBatch);
                TryAutoCompact();
            }

            if (structuredOps > 0)
            {
                Interlocked.Add(ref _structuredUpdateOperations, structuredOps);
            }

            return updatedRows;
        }
        finally
        {
            ReturnWholeFileSnapshot(pooledSnapshot);
            this.rwLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// B8: number of UPDATE batches processed by the contiguous single-pass fast path (diagnostics
    /// used by tests to prove the path engages; zero means every batch fell back to the generic loop).
    /// </summary>
    public long BulkContiguousUpdateBatches => Interlocked.Read(ref _bulkContiguousUpdateBatches);

    private long _bulkContiguousUpdateBatches;

    /// <summary>
    /// Number of batch-UPDATE operations whose key the caller handed in already resolved (a structured key
    /// column plus value) instead of leaving it in the predicate text for this layer to parse — i.e. the
    /// operations the structured routes claim (session 76, plan §5 item 2). Published for the same reason
    /// <see cref="BulkContiguousUpdateBatches"/> is: a routing decision has to be observable from a test,
    /// not only from a profile, because both routes produce identical results by design.
    /// </summary>
    public long StructuredUpdateOperations => Interlocked.Read(ref _structuredUpdateOperations);

    private long _structuredUpdateOperations;

    /// <summary>
    /// Batches whose contiguous fixed-width span had its per-record AEAD opens run on
    /// <see cref="System.Threading.Tasks.Parallel.For"/>. Diagnostics only: the parallel branch is a
    /// performance change with identical bytes, so a test pins that it engaged on an encrypted batch rather
    /// than inferring it from a timing (the same reason <see cref="BulkContiguousUpdateBatches"/> is public).
    /// </summary>
    public long BulkContiguousParallelDecryptBatches => Interlocked.Read(ref _bulkContiguousParallelDecrypts);

    private long _bulkContiguousParallelDecrypts;

    /// <summary>
    /// Batches whose contiguous fixed-width overwrite sealed its records on
    /// <see cref="System.Threading.Tasks.Parallel.For"/> — the write-side half of the at-rest tax.
    /// Diagnostics only, for the same reason as <see cref="BulkContiguousParallelDecryptBatches"/>: the
    /// branch is a performance change with identical bytes, so a test pins that it engaged.
    /// </summary>
    public long BulkContiguousParallelEncryptBatches => Interlocked.Read(ref _bulkContiguousParallelEncrypts);

    private long _bulkContiguousParallelEncrypts;

    /// <summary>
    /// Record count from which the contiguous span's per-record AEAD opens run in parallel. The
    /// <see cref="System.Threading.Tasks.Parallel.For"/> overhead is ~10-50 µs per batch, so a small batch
    /// keeps the sequential loop (and the single-statement paths never reach this span at all).
    /// </summary>
    private const int ParallelDecryptRecordThreshold = 64;

    /// <summary>
    /// B8: single-pass contiguous UPDATE fast path for plaintext fixed-width tables. Requires every
    /// operation to be a simple <c>pk = &lt;numeric literal&gt;</c> match on the primary key, with keys
    /// strictly increasing AND records physically adjacent in the data file (the fixed-width layout
    /// makes the on-disk stride constant: <c>[4-byte length][FixedSize payload]</c>). When all
    /// conditions hold the target records are read as one contiguous byte range, patched in memory
    /// (field-level in-place patch, exactly like the generic row path) and written back through the
    /// same buffered same-length overwrite. Any mismatch returns <see langword="false"/> so the caller
    /// falls back to the generic per-row loop — no records are touched before the range is verified.
    /// </summary>
    private bool TryBulkUpdateContiguousFixedWidth(
        IStorageEngine engine,
        IReadOnlyList<(string Where, string? KeyColumn, object? KeyValue, string? KeyLiteral, UpdateSet Updates)> operations)
    {
        int count = operations.Count;
        if (count < 2)
        {
            return false;
        }

        // Issue #963: an operation that moves a vector-indexed column goes through the per-row loop below, which reports
        // the new row image to the live vector index — this raw in-place patch never deserializes a row.
        for (int i = 0; i < count; i++)
        {
            if (TouchesVectorIndexedColumn(operations[i].Updates))
            {
                return false;
            }
        }

        // Narrow, conservative gate: fixed-width columnar table with an explicit PK, no buffered
        // overwrites for this file, and no CHECK constraints (mirrors the generic fastPatch gate).
        // Per-record encryption does NOT disqualify the path: an encrypted fixed-width record keeps a
        // constant physical stride (its plaintext size plus [nonce(12)][tag(16)]), so the span is still
        // read in ONE range and each payload is decrypted in memory, while the write goes through
        // TryUpdateInPlaceSameLength — which encrypts on its own.
        if (!_fixedWidthRecords ||
            StorageMode != StorageMode.Columnar ||
            this.PrimaryKeyIndex < 0 ||
            this.TableCheckConstraints.Count > 0 ||
            HasColumnCheckConstraints() ||
            this.storage is null ||
            this.storage.HasBufferedOverwrite(DataFile) ||
            this.storage.HasBufferedAppends(DataFile))
        {
            return false;
        }

        bool encrypted = this.storage.AreRecordsEncrypted(DataFile);

        var pkName = this.Columns[this.PrimaryKeyIndex];
        var layout = GetFixedWidthLayout();
        long stride = 4L + layout.FixedSize;

        var positions = new long[count];
        var keys = new string[count];
        var keyValues = new long[count];
        var repointColumns = new List<int>?[count];
        long parsedPrev = 0;
        var columnIndexCache = GetColumnIndexCache();

        for (int i = 0; i < count; i++)
        {
            var (where, structuredKeyColumn, structuredKeyValue, _, updates) = operations[i];

            // Key resolution mirrors the shared UPDATE core: the structured key when the caller
            // supplied one (the SQL-free API), the parsed predicate otherwise (the text adapters).
            string whereCol;
            object? whereVal;
            if (structuredKeyColumn is not null)
            {
                whereCol = structuredKeyColumn;
                whereVal = structuredKeyValue;
            }
            else if (!string.IsNullOrEmpty(where) &&
                     TryParseSimpleWhereClause(where, out var parsedCol, out var parsedVal))
            {
                whereCol = parsedCol;
                whereVal = parsedVal;
            }
            else
            {
                return false;
            }

            if (!string.Equals(whereCol, pkName, StringComparison.OrdinalIgnoreCase) ||
                whereVal is null)
            {
                return false;
            }

            var keyStr = whereVal.ToString();
            if (string.IsNullOrEmpty(keyStr))
            {
                return false;
            }

            foreach (var (updateKey, _) in updates) // NOSONAR:S3267 - update sets are single-column here; LINQ would allocate per statement
            {
                // Resolve the column via the shared O(1) cache instead of an O(columns) scan per
                // statement (the --pk batch sends 10.000 statements, so the scan was 10.000 × columns
                // string compares). Unknown columns still fall back so the generic loop surfaces the error.
                if (!columnIndexCache.TryGetValue(updateKey, out int colIdx))
                {
                    return false;
                }

                // Updating the PK itself must fall back (the PK B-tree position must be re-pointed).
                if (colIdx == this.PrimaryKeyIndex)
                {
                    return false;
                }

                // Hash-indexed SET columns need their entries re-pointed after the in-place write.
                // Fixed-size values decode from the raw slot cheaply; variable-length (TEXT/BLOB)
                // indexed columns would need an overflow-arena read, so they fall back to the
                // generic per-row loop.
                if (this.hashIndexes.ContainsKey(this.Columns[colIdx]))
                {
                    if (layout.IsVariable[colIdx])
                    {
                        return false;
                    }

                    (repointColumns[i] ??= new List<int>(2)).Add(colIdx);
                }
            }

            // Strictly increasing numeric keys keep the physical records adjacent for fixed-width.
            if (!long.TryParse(keyStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long key))
            {
                return false;
            }

            if (i > 0 && key <= parsedPrev)
            {
                return false;
            }

            parsedPrev = key;
            keys[i] = keyStr;
            keyValues[i] = key;
        }

        // Resolve every target record's position through the PK B-tree and read + verify the whole
        // contiguous span (one range read) — shared by the UPDATE and DELETE contiguous fast paths.
        // On an encrypted file the UPDATE asks for the decrypted rows directly (cut 2, phase 1): each
        // AEAD frame is opened into the per-row buffer this method patches and the engine re-seals.
        var range = TryReadContiguousFixedWidthRecords(
            keys, keyValues, stride, layout, positions, encrypted, decryptIntoRowBuffers: true);
        if (!range.Success)
        {
            return false;
        }

        var raw = range.Raw;
        var batchPlaintext = range.Plaintext;

        // Re-point hash-index entries for every fixed-size indexed SET column with ONE lock
        // acquisition per index (mirrors the generic fastPatch path: old value decoded from the
        // pre-write record, new value at the same position). Per-row Remove/Add would take 2 locks
        // per row per index on the batch-DML hot path. The pre-patch values are captured while the
        // row buffer still holds the old record (PatchAndWriteRow below), which is also what makes
        // the encrypted path work without a plaintext range to read the old slots from.
        var indexedColumns = new List<int>();
        for (int i = 0; i < count; i++)
        {
            var repoints = repointColumns[i];
            if (repoints is null)
            {
                continue;
            }

            foreach (var colIdx in repoints.Where(colIdx => !indexedColumns.Contains(colIdx)))
            {
                indexedColumns.Add(colIdx);
            }
        }

        Dictionary<int, object?[]>? oldIndexedValues = null;
        if (indexedColumns.Count > 0)
        {
            oldIndexedValues = new Dictionary<int, object?[]>(indexedColumns.Count);
            foreach (var colIdx in indexedColumns)
            {
                oldIndexedValues[colIdx] = new object?[count];
            }
        }

        // Patch (and, on the encrypted path, seal) each record, then buffer the whole batch under ONE
        // storage lock (phase 1 cut 3). Spec 019 T019 (#1132): the encrypted path decrypts all frames into
        // ONE batch-wide plaintext scratch (`batchPlaintext`), patches each slice in place and seals it
        // into a fresh OWNED ciphertext array per row — the storage buffered-overwrite path retains only
        // the sealed array reference, never the scratch. The scratch is zeroed before it leaves this method
        // (including on every early return or exception). The plaintext path still allocates one owned payload
        // array per row because its storage retains the payload array itself (EncryptRecord is identity).
        var sealedRecords = new byte[count][];
        var rowPayloads = sealedRecords;

        bool PrepareRow(int i)
        {
            var repoints = repointColumns[i];
            if (batchPlaintext is not null)
            {
                var payloadSpan = batchPlaintext.AsSpan(i * layout.FixedSize, layout.FixedSize);
                if (repoints is not null && oldIndexedValues is not null)
                {
                    foreach (var colIdx in repoints)
                    {
                        var oldSlot = payloadSpan.Slice(layout.Offsets[colIdx], layout.SlotSizes[colIdx]);
                        oldIndexedValues[colIdx][i] = ReadTypedValueFromSpan(oldSlot, this.ColumnTypes[colIdx], out _);
                    }
                }

                if (!TryOverwriteFixedWidthInPlaceSpan(payloadSpan, operations[i].Updates))
                {
                    return false;
                }

                sealedRecords[i] = engine.SealInPlaceUpdatePayload(Name, payloadSpan);
                return sealedRecords[i] is not null;
            }

            var payload = new byte[layout.FixedSize];
            raw!.AsSpan((int)(i * stride) + 4, layout.FixedSize).CopyTo(payload);
            if (repoints is not null && oldIndexedValues is not null)
            {
                foreach (var colIdx in repoints)
                {
                    var oldSlot = payload.AsSpan(layout.Offsets[colIdx], layout.SlotSizes[colIdx]);
                    oldIndexedValues[colIdx][i] = ReadTypedValueFromSpan(oldSlot, this.ColumnTypes[colIdx], out _);
                }
            }

            if (!TryOverwriteFixedWidthInPlaceSpan(payload, operations[i].Updates))
            {
                return false;
            }

            sealedRecords[i] = engine.SealInPlaceUpdatePayload(Name, payload);
            return sealedRecords[i] is not null;
        }

        bool parallelSeal = encrypted && count >= ParallelDecryptRecordThreshold;
        try
        {
            if (parallelSeal)
            {
                // The write-side half of the at-rest tax: each row owns its payload buffer and its storage
                // offset, the AEAD seal runs before the storage buffer lock, and the buffer's base-length
                // cache is resolved inside that lock (Storage.Append.cs), so the seals run across cores.
                int failed = 0;
                System.Threading.Tasks.Parallel.For(0, count, i =>
                {
                    if (Volatile.Read(ref failed) != 0)
                    {
                        return;
                    }

                    if (!PrepareRow(i))
                    {
                        Volatile.Write(ref failed, 1);
                    }
                });

                if (Volatile.Read(ref failed) != 0)
                {
                    return false;
                }
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    if (!PrepareRow(i))
                    {
                        return false;
                    }
                }
            }

            // One lock acquisition for the whole batch. When the engine cannot buffer a batch (a mock or a
            // non-append-only engine), fall back to the per-row calls — the plaintext slices are still intact
            // in the scratch (or the owned payload arrays on the plaintext path).
            if (!engine.TryUpdateInPlaceSameLengthBatch(Name, positions, sealedRecords))
            {
                for (int i = 0; i < count; i++)
                {
                    var fallbackPayload = batchPlaintext is not null
                        ? batchPlaintext.AsSpan(i * layout.FixedSize, layout.FixedSize).ToArray()
                        : rowPayloads[i];
                    if (!engine.TryUpdateInPlaceSameLength(Name, positions[i], fallbackPayload))
                    {
                        return false;
                    }
                }
            }
        }
        finally
        {
            if (batchPlaintext is not null)
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(batchPlaintext);
            }
        }

        if (parallelSeal)
        {
            Interlocked.Increment(ref _bulkContiguousParallelEncrypts);
        }

        foreach (var colIdx in indexedColumns)
        {
            var colName = this.Columns[colIdx];
            if (!this.hashIndexes.TryGetValue(colName, out var hashIdx))
            {
                continue;
            }

            var oldKeys = oldIndexedValues![colIdx];
            var newKeys = new object?[count];
            for (int i = 0; i < count; i++)
            {
                var repoints = repointColumns[i];
                if (repoints is null || !repoints.Contains(colIdx))
                {
                    continue;
                }

                newKeys[i] = operations[i].Updates[colName];
            }

            hashIdx.RemoveBatchKeys(oldKeys, positions);
            hashIdx.AddBatchKeys(newKeys, positions);
        }

        Interlocked.Increment(ref _bulkContiguousUpdateBatches);
        return true;
    }

    /// <summary>
    /// True when any column carries a CHECK expression (the batch fast-patch path is disabled in
    /// that case because a CHECK may read non-updated columns).
    /// </summary>
    private bool HasColumnCheckConstraints()
    {
        var expressions = this.ColumnCheckExpressions;
        if (expressions is null || expressions.Count == 0)
        {
            return false;
        }

        foreach (var expr in expressions) // NOSONAR:S3267 - LINQ would allocate per call; this runs per UPDATE op in the batch-DML hot path
        {
            if (expr is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when the column has an index created explicitly via <c>CREATE INDEX</c> (the
    /// index-name → column map is only populated for named indexes). Used to gate the direct
    /// hash-index point lookup on trusted, fully-maintained indexes.
    /// </summary>
    private bool HasExplicitNamedIndex(string column)
    {
        foreach (var (_, indexedColumn) in this.indexNameToColumn)
        {
            if (string.Equals(indexedColumn, column, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// WP12: shared delete core used by every delete path (<see cref="Delete"/>, DeleteMultiple,
    /// <see cref="DeleteByPrimaryKey"/>). Performs physical engine deletes, primary-key B-tree
    /// cleanup, key-only hash-index cleanup (single lock per index) and row-count bookkeeping.
    /// </summary>
    /// <param name="recordsToDelete">The storage positions and their deserialized rows.</param>
    private void DeleteRecordsCore(List<(long storagePosition, Dictionary<string, object> row)> recordsToDelete) // NOSONAR:S3776 - per-engine physical delete, PK cleanup, key-only hash removal and compaction bookkeeping are distinct but share the batch; extraction would force intermediate lists
    {
        if (recordsToDelete.Count == 0)
            return;

        InvalidateVirtualRowIdCache();
        var engine = GetOrCreateStorageEngine();

        // Physical deletes (PageBased marks slots deleted; Columnar/AppendOnly are logical).
        if (StorageMode == StorageMode.PageBased)
        {
            long pageDeleteStart = WritePathProfiler.Stamp();
            foreach (var (storagePosition, _) in recordsToDelete)
                engine.Delete(Name, storagePosition);
            WritePathProfiler.Add(WritePathProfiler.Stage.EngineWrite, pageDeleteStart);
        }
        else if (StorageMode != StorageMode.Columnar)
        {
            // Legacy logical-delete accounting (Columnar deletes are tracked in the branch below,
            // which decides between an immediate durable tombstone and deferred flush compaction).
            Interlocked.Add(ref _pendingLogicalDeletes, recordsToDelete.Count);
        }

        // Primary-key B-tree cleanup: bulk-delete in descending key order (one pass through the
        // rightmost leaf path instead of arbitrary per-row order → fewer separator promotions).
        long indexStart = WritePathProfiler.Stamp();
        bool deferIndexMaintenance = DeferDeleteIndexMaintenance;
        if (this.PrimaryKeyIndex >= 0)
        {
            var pkCol = this.Columns[this.PrimaryKeyIndex];
            var pkKeys = new List<string>(recordsToDelete.Count);
            foreach (var (_, row) in recordsToDelete)
            {
                if (row.TryGetValue(pkCol, out var pkValue) && pkValue != null)
                {
                    pkKeys.Add(pkValue.ToString() ?? string.Empty);
                }
            }

            if (deferIndexMaintenance)
            {
                // Deferred DELETE: the tombstone is the durable truth. Skip the per-key B-tree
                // removal entirely and mark the PK index stale; it is rebuilt from the data file
                // (skipping tombstones) at the next committed-data boundary or reopen. Point
                // lookups tolerate a tombstoned position (null read) and uniqueness verifies
                // liveness, so the stale entries are invisible to readers.
                MarkPrimaryKeyIndexStale(pkKeys.Count);
            }
            else if (pkKeys.Count > 0)
            {
                this.Index.DeleteBulk(pkKeys);
            }
        }

        // Storage positions of the deleted rows — needed both for the (optional) hash-index cleanup
        // below and for the durable tombstone write that follows.
        var positions = new long[recordsToDelete.Count];
        for (int i = 0; i < recordsToDelete.Count; i++)
        {
            positions[i] = recordsToDelete[i].storagePosition;
        }

        // Key-only hash-index cleanup: extract each indexed column's key once per row and remove all
        // positions in a single lock per index. When deferring, the removal is skipped entirely — the
        // hash index keeps stale entries pointing at tombstones (point lookups skip them via a null
        // read, and the index is rebuilt on reopen). It is deliberately NOT marked stale, because the
        // next DELETE's EnsureAllRegisteredIndexesLoaded would otherwise rebuild it O(n) per delete.
        if (!deferIndexMaintenance)
        {
            foreach (var kvp in this.hashIndexes)
            {
                if (!this.loadedIndexes.Contains(kvp.Key))
                    continue;

                var keys = new object?[recordsToDelete.Count];
                for (int i = 0; i < recordsToDelete.Count; i++)
                {
                    recordsToDelete[i].row.TryGetValue(kvp.Key, out keys[i]);
                }

                kvp.Value.RemoveBatchKeys(keys, positions);
            }
        }
        else
        {
            // Issue #932: the covering payload of a deleted row is dropped right away — a payload must never answer for
            // a tombstoned record, however long the index maintenance itself is deferred.
            this.DropDeletedCoveringPayloads(recordsToDelete);
        }

        WritePathProfiler.Add(WritePathProfiler.Stage.IndexMaintenance, indexStart);

        // Unloaded indexes rebuild lazily (columnar only - page-based indexes stay in sync).
        if (StorageMode == StorageMode.Columnar)
        {
            foreach (var col in this.registeredIndexes.Keys)
            {
                if (!this.loadedIndexes.Contains(col))
                {
                    this.staleIndexes.Add(col);
                    _indexReadyCache.TryRemove(col, out _);
                }
            }

            if (this.storage is { IsInTransaction: true })
            {
                // Transactional delete: buffer the physical offsets so the in-place marker is
                // applied at COMMIT (rollback discards the buffer). Durable in O(delete) — the
                // flush-time full-file rewrite is no longer needed for transactional deletes.
                long bufferStart = WritePathProfiler.Stamp();
                foreach (var position in positions.Where(static position => position >= 0))
                {
                    this.storage.BufferTombstoneForCommit(DataFile, position);
                }

                WritePathProfiler.Add(WritePathProfiler.Stage.EngineWrite, bufferStart);
            }
            else
            {
                // Durable DELETE: physically mark the removed records so a reopen skips them.
                long tombstoneStart = WritePathProfiler.Stamp();
                TombstoneDeletedPositions(positions);
                WritePathProfiler.Add(WritePathProfiler.Stage.EngineWrite, tombstoneStart);

                // Legacy variable-length (non-fixed-width) columnar tables keep older stale versions
                // of a key in the file (UPDATE appends a new version). Tombstoning only the newest
                // version would let an older stale version win the reopen index rebuild ("keep the
                // latest position per key") and resurrect the deleted row — purge the remaining
                // records that carry a deleted key too.
                if (StorageMode == StorageMode.Columnar && !_fixedWidthRecords && PrimaryKeyIndex >= 0)
                {
                    TombstoneRemainingVersionsOfDeletedKeys(recordsToDelete);
                }
            }

            TryAutoCompact();
        }

        Interlocked.Add(ref _cachedRowCount, -recordsToDelete.Count);

        // Bound the deferred-DELETE staleness: once the tombstones are durable (outside a transaction)
        // and the pending count crossed the configured threshold, rebuild the PK B-tree now.
        RebuildPrimaryKeyIndexIfThresholdExceeded();

        // Issue #963: the rows are gone now, so a live vector index stops answering with them — one notification per
        // deleted row, after the tombstone is durable, and a no-op for a table with no vector index.
        if (VectorQueryOptimizer is not null && VectorIndexColumns().Length > 0)
        {
            for (int i = 0; i < recordsToDelete.Count; i++)
            {
                NotifyVectorRowRemoved(recordsToDelete[i].row);
            }
        }
    }

    /// <summary>
    /// Legacy (variable-length) columnar tables append a new row version on every UPDATE, leaving
    /// older stale versions of the same key in the data file. A durable DELETE tombstones only the
    /// newest version; an older stale version would then win the reopen index rebuild and resurrect
    /// the deleted row. This scans the file once and tombstones every remaining (non-tombstoned)
    /// record whose primary key was just deleted. Fixed-width tables are unaffected (their UPDATEs
    /// are in-place overwrites, so at most one live version per key exists).
    /// </summary>
    private void TombstoneRemainingVersionsOfDeletedKeys(List<(long storagePosition, Dictionary<string, object> row)> recordsToDelete)
    {
        if (this.storage is null || recordsToDelete.Count == 0)
        {
            return;
        }

        var pkCol = this.Columns[this.PrimaryKeyIndex];
        var deletedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, row) in recordsToDelete)
        {
            if (row.TryGetValue(pkCol, out var pkValue) && pkValue != null)
            {
                deletedKeys.Add(pkValue.ToString() ?? string.Empty);
            }
        }

        if (deletedKeys.Count == 0 || !File.Exists(DataFile))
        {
            return;
        }

        List<long>? remainingPositions = null;
        if (!this.storage.AreRecordsEncrypted(DataFile))
        {
            remainingPositions = ScanLegacyPlaintextRemainingKeys(DataFile, deletedKeys);
        }

        remainingPositions ??= ScanLegacyRemainingKeysViaStorage(DataFile, deletedKeys);
        if (remainingPositions is { Count: > 0 })
        {
            TombstoneDeletedPositions(remainingPositions.ToArray());
        }
    }

    /// <summary>
    /// Single buffered pass over a plaintext legacy data file: parse the length-prefixed record
    /// stream inline (skipping tombstone markers) and decode only the PK column. Returns the
    /// physical offsets of records whose PK is in <paramref name="deletedKeys"/>, or
    /// <see langword="null"/> when the raw layout could not be parsed safely (the caller then falls
    /// back to the storage-layer scan, which understands per-record encryption).
    /// </summary>
    private List<long>? ScanLegacyPlaintextRemainingKeys(string dataFile, HashSet<string> deletedKeys)
    {
        var matches = new List<long>();
        try
        {
            using var fs = new FileStream(
                dataFile, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);

            Span<byte> lengthBuf = stackalloc byte[4];
            long position = 0;
            while (fs.Position < fs.Length)
            {
                if (fs.Read(lengthBuf) < 4)
                {
                    break;
                }

                int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(lengthBuf);
                if (length < 0)
                {
                    int slotSize = -length;
                    if (slotSize < 4 || position + slotSize > fs.Length)
                    {
                        break;
                    }

                    fs.Seek(slotSize - 4, SeekOrigin.Current);
                    position += slotSize;
                    continue;
                }

                if (length == 0)
                {
                    // Valid zero-length record (empty payload): nothing to read, keep scanning.
                    position += 4;
                    continue;
                }

                if (position + 4 + length > fs.Length)
                {
                    break;
                }

                byte[] recordData = new byte[length];
                if (fs.Read(recordData) < length)
                {
                    break;
                }

                if (TryReadPrimaryKeyFromLegacyRecord(recordData, out var pkStr) && deletedKeys.Contains(pkStr))
                {
                    matches.Add(position);
                }

                position += 4 + length;
            }
        }
        catch (IOException)
        {
            return null;
        }

        return matches;
    }

    /// <summary>
    /// Storage-layer scan used for encrypted per-record data files (and as the fallback when the
    /// plaintext raw scan is unavailable): iterates the records through
    /// <c>storage.ReadAllRecords</c>, which decrypts payloads and already skips tombstone markers.
    /// </summary>
    private List<long> ScanLegacyRemainingKeysViaStorage(string dataFile, HashSet<string> deletedKeys)
    {
        var matches = new List<long>();
        foreach (var (recordOffset, recordData) in this.storage.ReadAllRecords(dataFile))
        {
            if (TryReadPrimaryKeyFromLegacyRecord(recordData, out var pkStr) && deletedKeys.Contains(pkStr))
            {
                matches.Add(recordOffset);
            }
        }

        return matches;
    }

    /// <summary>
    /// Walks a legacy variable-length record and returns the value of the primary-key column
    /// (the same layout walk used by the reopen index rebuild).
    /// </summary>
    private bool TryReadPrimaryKeyFromLegacyRecord(byte[] recordData, out string? pkValue)
    {
        pkValue = null;
        try
        {
            int offset = 0;
            for (int i = 0; i < Columns.Count && offset < recordData.Length; i++)
            {
                var value = ReadTypedValueFromSpan(recordData.AsSpan(offset), ColumnTypes[i], out int bytesRead);
                if (i == PrimaryKeyIndex && value != null)
                {
                    pkValue = value.ToString();
                    return true;
                }

                offset += bytesRead;
            }
        }
        catch
        {
            // Corrupt / unexpected record — mirror the index-rebuild tolerance.
        }

        return false;
    }

    /// <summary>
    /// Deletes rows from the table that match the WHERE condition.
    /// Routes through storage engine with different semantics:
    /// - Columnar: Logical delete (remove from indexes, physical delete during compaction)
    /// - PageBased: Physical delete via engine.Delete() (marks slot as deleted)
    /// ✅ OPTIMIZED: Uses snapshot-based iteration (70-80% faster for batch deletes)
    /// </summary>
    /// <param name="where">Optional WHERE clause to filter rows to delete.</param>
    /// <exception cref="InvalidOperationException">Thrown when table is readonly.</exception>
    public void Delete(string? where)
    {
        DeleteAffected(where);
    }

    /// <summary>
    /// Deletes rows matching <paramref name="where"/> and returns the number of affected rows.
    /// Issue #7: a simple `pk = value` WHERE is resolved through the primary-key index directly
    /// (single search + one read) instead of going through <see cref="SelectInternal"/>, which
    /// deserialized the full row set only to re-search the index for every row. The SQL DELETE
    /// path also previously materialized matching rows twice (once in ExecuteDelete and once
    /// here); callers use this method to delete once and get the affected count for free.
    /// </summary>
    public int DeleteAffected(string? where)
    {
        if (this.isReadOnly) throw new InvalidOperationException(ReadOnlyDeleteError);

        this.rwLock.EnterWriteLock();
        try
        {
            var records = CollectDeleteRecords(where);
            DeleteRecordsCore(records);
            return records.Count;
        }
        finally
        {
            this.rwLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Deletes rows matching <paramref name="where"/> and returns the affected (pre-delete) rows.
    /// Single-pass version of <see cref="DeleteAffected"/> used by the SQL DELETE path so RETURNING
    /// + affected-count no longer need a separate full <c>Select</c> pass (Issue #8: the SQL
    /// DELETE path previously materialized matching rows twice — once in ExecuteDelete and once in
    /// <see cref="Delete"/>). The returned rows are the exact rows that were deleted.
    /// </summary>
    public List<Dictionary<string, object>> DeleteAffectedRows(string? where) =>
        DeleteCollected(() => CollectDeleteRecords(where));

    /// <inheritdoc />
    public List<Dictionary<string, object>> DeleteAffectedRows(Func<Dictionary<string, object>, bool> rowPredicate)
    {
        ArgumentNullException.ThrowIfNull(rowPredicate);
        return DeleteCollected(() => CollectDeleteRecords(rowPredicate));
    }

    /// <inheritdoc />
    /// <remarks>
    /// Issue #941: the row-limited DELETE a T-SQL <c>DELETE TOP (n)</c> is rewritten to — the same snapshot delete
    /// over the first <paramref name="rowLimit"/> matched records.
    /// </remarks>
    public List<Dictionary<string, object>> DeleteAffectedRows(string? where, int? rowLimit) =>
        rowLimit is null
            ? DeleteAffectedRows(where)
            : DeleteCollected(() => [.. CollectDeleteRecords(where).Take(Math.Max(0, rowLimit.Value))]);

    /// <inheritdoc />
    public List<Dictionary<string, object>> DeleteAffectedRows(Func<Dictionary<string, object>, bool> rowPredicate, int? rowLimit) =>
        rowLimit is null
            ? DeleteAffectedRows(rowPredicate)
            : DeleteCollected(() => [.. CollectDeleteRecords(rowPredicate).Take(Math.Max(0, rowLimit.Value))]);

    /// <summary>Deletes the records <paramref name="collect"/> resolves under the write lock and returns their rows.</summary>
    private List<Dictionary<string, object>> DeleteCollected(
        Func<List<(long storagePosition, Dictionary<string, object> row)>> collect)
    {
        if (this.isReadOnly) throw new InvalidOperationException(ReadOnlyDeleteError);

        this.rwLock.EnterWriteLock();
        try
        {
            var records = collect();
            DeleteRecordsCore(records);

            var rows = new List<Dictionary<string, object>>(records.Count);
            foreach (var (_, row) in records)
            {
                rows.Add(row);
            }

            return rows;
        }
        finally
        {
            this.rwLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Collects the storage positions and rows to delete for <paramref name="rowPredicate"/> without deleting anything:
    /// the predicate form, for a DELETE whose WHERE the AST evaluator answers (a subquery).
    /// </summary>
    private List<(long storagePosition, Dictionary<string, object> row)> CollectDeleteRecords(
        Func<Dictionary<string, object>, bool> rowPredicate)
    {
        var engine = GetOrCreateStorageEngine();
        EnsureAllRegisteredIndexesLoaded();

        var recordsToDelete = new List<(long storagePosition, Dictionary<string, object> row)>();
        if (StorageMode != StorageMode.PageBased && this.PrimaryKeyIndex >= 0)
        {
            // Columnar with a key (the declared one or the hidden _rowid): the rows as SelectInternal reads them, each
            // located through the key index, as the WHERE-text overload's fallback does.
            foreach (var (position, row) in ResolveUpdateRows(rowPredicate))
            {
                if (position >= 0)
                {
                    recordsToDelete.Add((position, row));
                }
            }

            return recordsToDelete;
        }

        foreach (var (storageRef, data) in engine.GetAllRecords(Name))
        {
            var row = DeserializeRowFromSpan(data);
            if (row != null && rowPredicate(row))
            {
                recordsToDelete.Add((storageRef, row));
            }
        }

        return recordsToDelete;
    }

    /// <summary>
    /// Collects the storage positions + rows to delete for <paramref name="where"/> without
    /// deleting anything. Issue #7 fast path: a simple `pk = value` WHERE on a columnar table
    /// with a PK is resolved via the primary-key B-tree directly (no SelectInternal, no full-row
    /// materialization, no redundant re-search). When the key is not found the generic machinery
    /// below runs (collation-aware evaluation may still match), so correctness is unchanged.
    /// </summary>
    private List<(long storagePosition, Dictionary<string, object> row)> CollectDeleteRecords(string? where)
    {
        var engine = GetOrCreateStorageEngine();
        // Load every registered hash index before the delete so DeleteRecordsCore can remove the
        // deleted positions from all of them (an unloaded index would later be rebuilt from the
        // file INCLUDING the logically-deleted record, resurrecting it in hash lookups).
        EnsureAllRegisteredIndexesLoaded();

        // ✅ OPTIMIZATION: Snapshot-based deletion (Option 1)
        // Capture ALL storage references BEFORE any deletions
        // This prevents mid-scan invalidation and eliminates exception overhead
        // Performance: 50-70% faster for batch deletes, single table scan

        var recordsToDelete = new List<(long storagePosition, Dictionary<string, object> row)>();

        // ✅ Issue #7 fast path: simple "pk = value" WHERE — the PK B-tree search is the complete
        // resolution (a primary key has at most one row), so when it hits we skip everything below.
        bool fastPathHit = false;
        if (StorageMode != StorageMode.PageBased && this.PrimaryKeyIndex >= 0 &&
            TryParseSimpleWhereClause(where, out var fastCol, out var fastVal) &&
            string.Equals(fastCol, this.Columns[this.PrimaryKeyIndex], StringComparison.OrdinalIgnoreCase))
        {
            var searchResult = this.Index.Search(fastVal?.ToString() ?? string.Empty);
            if (searchResult.Found)
            {
                var data = engine.Read(Name, searchResult.Value);
                if (data != null)
                {
                    var row = DeserializeRowFromSpan(data);
                    if (row != null)
                    {
                        recordsToDelete.Add((searchResult.Value, row));
                        fastPathHit = true;
                    }
                }
            }
        }

        if (fastPathHit)
        {
            return recordsToDelete;
        }

        if (StorageMode == StorageMode.PageBased)
        {
            // PageBased: Collect storage references upfront
                foreach (var (storageRef, data) in engine.GetAllRecords(Name))
                {
                    var row = DeserializeRowFromSpan(data);
                    if (row != null && (string.IsNullOrEmpty(where) || EvaluateSimpleWhere(row, where)))
                    {
                        recordsToDelete.Add((storageRef, row));
                    }
                }
            }
            else if (this.PrimaryKeyIndex >= 0)
            {
                // Columnar with PK: Use SelectInternal + PK index to locate storage positions.
                // IMPORTANT: Use SelectInternal (not public Select) to preserve _rowid column
                // when it's the PK, so the PK lookup below can find the storage position.
                var rows = SelectInternal(where, orderBy: null, asc: true, noEncrypt: false);
                foreach (var row in rows)
                {
                    long storagePosition = -1;

                    var pkCol = this.Columns[this.PrimaryKeyIndex];
                    if (row.TryGetValue(pkCol, out var pkValue) && pkValue != null)
                    {
                        var pkStr = pkValue.ToString() ?? string.Empty;
                        var searchResult = this.Index.Search(pkStr);
                        if (searchResult.Found)
                        {
                            storagePosition = searchResult.Value;
                        }
                    }

                    if (storagePosition >= 0)
                    {
                        recordsToDelete.Add((storagePosition, row));
                    }
                }
            }
            else
            {
                // Columnar without PK: try hash index fast path first, fall back to full scan.
                // ✅ PERF: eliminates the O(n²) full-scan when deleting rows by an indexed column
                // (e.g. a WHERE on an indexed TEXT column like 'name').
                bool scannedViaIndex = false;

                if (!string.IsNullOrEmpty(where) &&
                    TryParseSimpleWhereClause(where, out var deleteWhereCol, out var deleteWhereVal) &&
                    this.EnsureAutoHashIndexRegistered(deleteWhereCol))
                {
                    EnsureIndexLoaded(deleteWhereCol);
                    if (this.hashIndexes.TryGetValue(deleteWhereCol, out var deleteHashIndex))
                    {
                        var colIdx = this.Columns.IndexOf(deleteWhereCol);
                        if (colIdx >= 0)
                        {
                            if (TryConvertSimpleWhereKey(
                                deleteWhereVal?.ToString() ?? string.Empty,
                                this.ColumnTypes[colIdx],
                                out var key))
                            {
                                foreach (var pos in deleteHashIndex.LookupPositions(key))
                                {
                                    var data = engine.Read(Name, pos);
                                    if (data != null)
                                    {
                                        var row = DeserializeRowFromSpan(data);
                                        if (row != null) recordsToDelete.Add((pos, row));
                                    }
                                }
                                scannedViaIndex = true;
                            }
                        }
                    }
                }

                    if (!scannedViaIndex)
                    {
                        // Full scan fallback (no index or compound WHERE clause)
                        foreach (var (storageRef, data) in engine.GetAllRecords(Name))
                        {
                            var row = DeserializeRowFromSpan(data);
                            if (row != null && (string.IsNullOrEmpty(where) || EvaluateSimpleWhere(row, where)))
                            {
                                recordsToDelete.Add((storageRef, row));
                            }
                        }
                    }
                }

            return recordsToDelete;
        }

    /// <summary>
    /// Deletes rows matching multiple WHERE conditions under a single write lock.
    /// PERF: Avoids N lock acquisitions when called from ExecuteBatchSQL with N DELETE statements.
    /// Each condition is resolved via the hash index fast path when possible.
    /// </summary>
    /// <param name="whereConditions">List of WHERE clause strings (one per DELETE statement).</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void DeleteMultiple(List<string> whereConditions)
    {
        if (this.isReadOnly) throw new InvalidOperationException(ReadOnlyDeleteError);
        if (whereConditions.Count == 0) return;

        this.rwLock.EnterWriteLock();
        try
        {
            var engine = GetOrCreateStorageEngine();
            // Load every registered hash index before the delete loop (same reason as
            // CollectDeleteRecords: stale file records must be removed from every index).
            EnsureAllRegisteredIndexesLoaded();

            // B9: single-pass contiguous DELETE — mirror of the UPDATE fast path: when every
            // condition is a strictly ascending `pk = <literal>` match on a plaintext fixed-width
            // table with physically adjacent records, the rows are removed from every index in one
            // pass (no per-row pread or full-row deserialization). Falls back to the generic loop.
            if (TryBulkDeleteContiguousFixedWidth(whereConditions))
            {
                return;
            }

            var recordsToDelete = new List<(long storagePosition, Dictionary<string, object> row)>();

            foreach (var where in whereConditions)
            {
                // Issue #7 fast path (mirrors CollectDeleteRecords): a simple `pk = value` WHERE on
                // a columnar table with a PK is resolved via the PK B-tree directly (single search +
                // one read) instead of SelectInternal (full-row materialization) + a per-row PK
                // re-search. When the key is not found the generic machinery below still runs.
                if (StorageMode != StorageMode.PageBased &&
                    this.PrimaryKeyIndex >= 0 &&
                    !string.IsNullOrEmpty(where) &&
                    TryParseSimpleWhereClause(where, out var fastPkCol, out var fastPkVal) &&
                    string.Equals(fastPkCol, this.Columns[this.PrimaryKeyIndex], StringComparison.OrdinalIgnoreCase))
                {
                    var fastSearch = this.Index.Search(fastPkVal?.ToString() ?? string.Empty);
                    if (fastSearch.Found)
                    {
                        var fastData = engine.Read(Name, fastSearch.Value);
                        if (fastData != null)
                        {
                            var fastRow = DeserializeRowFromSpan(fastData);
                            if (fastRow != null)
                            {
                                recordsToDelete.Add((fastSearch.Value, fastRow));
                            }
                        }

                        continue;
                    }
                }

                // Try hash index fast path
                if (!string.IsNullOrEmpty(where) &&
                    TryParseSimpleWhereClause(where, out var col, out var val) &&
                    this.EnsureAutoHashIndexRegistered(col))
                {
                    EnsureIndexLoaded(col);
                    if (this.hashIndexes.TryGetValue(col, out var hashIndex))
                    {
                        var colIdx = this.Columns.IndexOf(col);
                        if (colIdx >= 0)
                        {
                            if (TryConvertSimpleWhereKey(
                                val?.ToString() ?? string.Empty,
                                this.ColumnTypes[colIdx],
                                out var key))
                            {
                                foreach (var pos in hashIndex.LookupPositionsUnsafe(key))
                                {
                                    var data = engine.Read(Name, pos);
                                    if (data != null)
                                    {
                                        var row = DeserializeRowFromSpan(data);
                                        if (row != null) recordsToDelete.Add((pos, row));
                                    }
                                }
                                continue;
                            }
                        }
                    }
                }

                // Fallback: PK path or full scan for this condition
                if (this.PrimaryKeyIndex >= 0)
                {
                    var rows = SelectInternal(where, orderBy: null, asc: true, noEncrypt: false);
                    var pkCol = this.Columns[this.PrimaryKeyIndex];
                    foreach (var row in rows)
                    {
                        if (row.TryGetValue(pkCol, out var pkValue) && pkValue != null)
                        {
                            var searchResult = this.Index.Search(pkValue.ToString() ?? string.Empty);
                            if (searchResult.Found)
                                recordsToDelete.Add((searchResult.Value, row));
                        }
                    }
                }
                else
                {
                    foreach (var (storageRef, data) in engine.GetAllRecords(Name))
                    {
                        var row = DeserializeRowFromSpan(data);
                        if (row != null && (string.IsNullOrEmpty(where) || EvaluateSimpleWhere(row, where)))
                            recordsToDelete.Add((storageRef, row));
                    }
                }
            }

            if (recordsToDelete.Count == 0) return;

            // ✅ WP12: unified delete core - engine deletes, PK and key-only hash index cleanup.
            DeleteRecordsCore(recordsToDelete);
        }
        finally
        {
            this.rwLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Structured variant of <see cref="DeleteMultiple"/> used by the SQL batch dispatcher for
    /// canonical single-row DELETE statements (`DELETE FROM t WHERE col = literal`, as detected by
    /// the canonical-DML scanner). The WHERE column and raw literal are already known, so the
    /// per-statement `col = literal` string rebuild and the second <see cref="TryParseSimpleWhereClause"/>
    /// pass are skipped on the hot path. Semantics mirror <see cref="DeleteMultiple"/> exactly
    /// (PK fast path → hash-index fast path → generic fallback with a lazily rebuilt WHERE string,
    /// only reached for unusual shapes).
    /// </summary>
    /// <param name="conditions">Column name and RAW literal value (quotes as written in SQL).</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void DeleteMultipleKeys(List<(string Column, string Literal)> conditions)
    {
        if (this.isReadOnly) throw new InvalidOperationException(ReadOnlyDeleteError);
        if (conditions.Count == 0) return;

        this.rwLock.EnterWriteLock();
        byte[]? pooledSnapshot = null;
        try
        {
            var engine = GetOrCreateStorageEngine();
            EnsureAllRegisteredIndexesLoaded();

            // B9 single-pass contiguous DELETE consumes WHERE strings; attempt it (without touching
            // anything) only when every condition is a literal on the PK column, like the caller.
            if (this.PrimaryKeyIndex >= 0 && AllPkLiteralConditions(conditions))
            {
                var wheres = new List<string>(conditions.Count);
                foreach (var (col, literal) in conditions)
                {
                    wheres.Add(col + " = " + literal);
                }

                if (TryBulkDeleteContiguousFixedWidth(wheres))
                {
                    return;
                }
            }

            // B1: decode only the columns the delete core touches (PK + loaded hash-index columns).
            int[] deleteKeyColumns = BuildDeleteKeyColumns();

            // A1/U5: when the (plaintext, legacy variable-length) data file is small enough AND the batch is
            // large enough to amortise the copy, read it ONCE from a pooled buffer and resolve every target
            // from memory instead of one pread pair per deleted row.
            var (wholeFile, wholeFileLength) = TryLoadWholeFileForRowAccess(conditions.Count, out pooledSnapshot);

            var recordsToDelete = new List<(long storagePosition, Dictionary<string, object> row)>();

            // Sequential ascending-INTEGER-PK batch resolution (legacy variable-length layout): one
            // decode pass with an early exit instead of one B-tree search + row decode per target.
            if (TryResolvePkBatchSequentially(conditions, wholeFile, wholeFileLength, deleteKeyColumns, out var sequentialRecords))
            {
                recordsToDelete = sequentialRecords;
            }
            else
            {
                foreach (var (col, literal) in conditions)
                {
                string value = UnquoteSqlLiteral(literal);

                // Issue #7 PK fast path (structured: no WHERE-string re-parse).
                if (StorageMode != StorageMode.PageBased &&
                    this.PrimaryKeyIndex >= 0 &&
                    string.Equals(col, this.Columns[this.PrimaryKeyIndex], StringComparison.OrdinalIgnoreCase))
                {
                    var fastSearch = this.Index.Search(value);
                    if (fastSearch.Found)
                    {
                        Dictionary<string, object>? fastRow = null;
                        if (wholeFile != null)
                        {
                            fastRow = DeserializeDeleteKeyRowFromFile(wholeFile, wholeFileLength, fastSearch.Value, deleteKeyColumns);
                        }
                        else
                        {
                            var fastData = engine.Read(Name, fastSearch.Value);
                            if (fastData != null)
                            {
                                fastRow = DeserializeDeleteKeyRow(fastData, deleteKeyColumns) ?? DeserializeRowFromSpan(fastData);
                            }
                        }

                        if (fastRow != null)
                        {
                            recordsToDelete.Add((fastSearch.Value, fastRow));
                        }

                        continue;
                    }
                }
                // Hash index fast path.
                if (this.EnsureAutoHashIndexRegistered(col))
                {
                    EnsureIndexLoaded(col);
                    if (this.hashIndexes.TryGetValue(col, out var hashIndex))
                    {
                        var colIdx = this.Columns.IndexOf(col);
                        if (colIdx >= 0)
                        {
                            if (TryConvertSimpleWhereKey(value, this.ColumnTypes[colIdx], out var key))
                            {
                                // W1: when this is the ONLY index the delete core must maintain (no
                                // PK tree, a single loaded hash index whose key is the condition
                                // value itself, no secondary B-tree manager), the position can be
                                // removed with the already-known key — no per-row engine.Read or row
                                // decode is needed for index cleanup.
                                bool keyOnlyRow =
                                    this.PrimaryKeyIndex < 0 &&
                                    this.hashIndexes.Count == 1 &&
                                    _btreeManager is null &&
                                    this.registeredIndexes.Count == 1;

                                if (keyOnlyRow)
                                {
                                    foreach (var pos in hashIndex.LookupPositionsUnsafe(key))
                                    {
                                        recordsToDelete.Add((pos, new Dictionary<string, object>(1)
                                        {
                                            [col] = key
                                        }));
                                    }

                                    continue;
                                }

                                foreach (var pos in hashIndex.LookupPositionsUnsafe(key))
                                {
                                    Dictionary<string, object>? row = null;
                                    if (wholeFile != null)
                                    {
                                        row = DeserializeDeleteKeyRowFromFile(wholeFile, wholeFileLength, pos, deleteKeyColumns);
                                    }
                                    else
                                    {
                                        var data = engine.Read(Name, pos);
                                        if (data != null)
                                        {
                                            row = DeserializeDeleteKeyRow(data, deleteKeyColumns) ?? DeserializeRowFromSpan(data);
                                        }
                                    }

                                    if (row != null) recordsToDelete.Add((pos, row));
                                }

                                continue;
                            }
                        }
                    }
                }

                // Generic fallback (rare for canonical shapes): rebuild the WHERE string exactly as
                // the caller would have and mirror DeleteMultiple.
                string where = col + " = " + literal;
                if (this.PrimaryKeyIndex >= 0)
                {
                    var rows = SelectInternal(where, orderBy: null, asc: true, noEncrypt: false);
                    var pkCol = this.Columns[this.PrimaryKeyIndex];
                    foreach (var row in rows)
                    {
                        if (row.TryGetValue(pkCol, out var pkValue) && pkValue != null)
                        {
                            var searchResult = this.Index.Search(pkValue.ToString() ?? string.Empty);
                            if (searchResult.Found)
                                recordsToDelete.Add((searchResult.Value, row));
                        }
                    }
                }
                else
                {
                    foreach (var (storageRef, data) in engine.GetAllRecords(Name))
                    {
                        var row = DeserializeRowFromSpan(data);
                        if (row != null && (string.IsNullOrEmpty(where) || EvaluateSimpleWhere(row, where)))
                            recordsToDelete.Add((storageRef, row));
                    }
                }
                }
            }

            if (recordsToDelete.Count == 0) return;

            DeleteRecordsCore(recordsToDelete);
        }
        finally
        {
            ReturnWholeFileSnapshot(pooledSnapshot);
            this.rwLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// The structured entry of the canonical batch DELETE route (hefboom #2): every operation is a canonical
    /// <c>DELETE FROM &lt;t&gt; WHERE &lt;pk&gt; = &lt;literal&gt;</c> whose literal the classifier kept as a span into
    /// its statement — no per-statement string was materialised. The contiguous fast path parses the keys
    /// straight off those spans; only a batch the fast path declines materialises the string form (once per
    /// operation) and takes the existing structured-keys route. The write lock is released between the two
    /// phases because that route acquires it itself; callers hold the database-level batch lock, so no
    /// writer can interleave.
    /// </summary>
    internal void DeleteMultipleKeysStructured(IReadOnlyList<Database.BatchDeleteOperation> ops)
    {
        if (this.isReadOnly) throw new InvalidOperationException(ReadOnlyDeleteError);
        if (ops.Count == 0) return;

        bool handled = false;
        this.rwLock.EnterWriteLock();
        try
        {
            // The engine must exist before the registered indexes load; the instance itself is fetched per call
            // through GetOrCreateStorageEngine.
            _ = GetOrCreateStorageEngine();
            EnsureAllRegisteredIndexesLoaded();

            if (this.PrimaryKeyIndex >= 0 && AllStructuredPkConditions(ops))
            {
                handled = TryBulkDeleteContiguousFixedWidthStructured(ops);
            }
        }
        finally
        {
            this.rwLock.ExitWriteLock();
        }

        if (!handled)
        {
            // The batch the contiguous path declined: materialise the string form once per operation and
            // take the existing structured-keys route (its own lock acquisition).
            var conditions = new List<(string Column, string Literal)>(ops.Count);
            foreach (var op in ops)
            {
                conditions.Add((op.Column ?? string.Empty, op.MaterializeLiteral()));
            }

            DeleteMultipleKeys(conditions);
        }
    }

    /// <summary>
    /// The structured twin of <see cref="AllPkLiteralConditions"/>: true when every canonical operation
    /// targets the PK column — the contiguous fast path's precondition.
    /// </summary>
    private bool AllStructuredPkConditions(IReadOnlyList<Database.BatchDeleteOperation> ops)
    {
        var pkCol = this.Columns[this.PrimaryKeyIndex];
        return ops.All(op => op.Column is not null &&
                             string.Equals(op.Column, pkCol, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Returns true when the file is physically PK-ordered (strictly ascending keys, no tombstone or
    /// zero-length anomalies) from offset 0 up to <paramref name="firstSearch"/>. This is the
    /// pre-pass guard for the sequential PK batch scan: only a proven-ordered file lets the
    /// forward-only main pass skip the rows before the first target — an unordered file could
    /// otherwise place a later target before the first target's position.
    /// </summary>
    private bool IsFilePkOrderedUpTo(byte[] wholeFile, int wholeFileLength, string pkCol, long firstSearch)
    {
        var pkWantedPre = new[] { this.PrimaryKeyIndex };
        long walk = 0;
        long prev = long.MinValue;
        while (walk + 4 <= wholeFileLength && walk < firstSearch)
        {
            if (!TryAdvancePkOrderedWalk(wholeFile, wholeFileLength, pkWantedPre, pkCol, ref walk, ref prev))
            {
                return false; // physically unordered or malformed file -> per-row resolution
            }
        }

        return true;
    }

    /// <summary>
    /// Advances <paramref name="walk"/> over one physical record (or tombstone marker) of a
    /// variable-length file, verifying the decoded PK keeps ascending order. Returns false when
    /// the file is malformed (a zero length) or proves physically unordered.
    /// </summary>
    private bool TryAdvancePkOrderedWalk(byte[] wholeFile, int wholeFileLength, int[] pkWanted, string pkCol, ref long walk, ref long prev)
    {
        int len = BinaryPrimitives.ReadInt32LittleEndian(wholeFile.AsSpan((int)walk, 4));
        if (len > 0 && walk + 4 + len <= wholeFileLength)
        {
            var r = DeserializeDeleteKeyRow(wholeFile.AsSpan((int)walk + 4, len), pkWanted);
            if (r != null && r.TryGetValue(pkCol, out var v) && v is not null && v is not DBNull)
            {
                long pk = Convert.ToInt64(v, CultureInfo.InvariantCulture);
                if (pk < prev)
                {
                    return false; // physically unordered file -> per-row resolution
                }

                prev = pk;
            }

            walk += 4 + len;
            return true;
        }

        if (len == 0)
        {
            return false;
        }

        // Tombstone marker: the negative value already encodes the whole slot span
        // (4-byte prefix + payload), so skipping by |len| lands exactly on the next
        // record's prefix.
        walk += Math.Abs(len);
        return true;
    }

    /// <summary>
    /// Sequential ascending-INTEGER-PK batch resolution for the legacy (variable-length, plaintext,
    /// Columnar) DELETE path. When every condition is a strictly-ascending literal on an INTEGER PK
    /// and the physical byte range between the first and last target is compact (≤ 2 MB), all
    /// targets are resolved with a single decode pass starting at the first target's position
    /// instead of one B-tree search + row decode per target (the per-target cost of the issue-#7
    /// fast path). The pass early-exits as soon as every target matched while the file has proven
    /// physically PK-ordered; if an out-of-order row is seen the scan continues to EOF so the
    /// result stays identical to the per-row search path. Handled batches return true with the
    /// matched records (possibly empty); any shape/type/layout deviation returns false so the
    /// caller falls back to the existing per-condition resolution.
    /// </summary>
    private bool TryResolvePkBatchSequentially(
        List<(string Column, string Literal)> conditions,
        byte[]? wholeFile,
        int wholeFileLength,
        int[] deleteKeyColumns,
        out List<(long storagePosition, Dictionary<string, object> row)> records)
    {
        records = [];

        if (StorageMode == StorageMode.PageBased || wholeFile is null || _fixedWidthRecords)
        {
            return false;
        }

        if (this.PrimaryKeyIndex < 0 || this.ColumnTypes[this.PrimaryKeyIndex] != DataType.Integer || conditions.Count < 32)
        {
            return false;
        }

        // All conditions must target the PK column with strictly ascending, duplicate-free integer
        // literals (numeric ordering equals the INTEGER PK key ordering).
        var targets = new long[conditions.Count];
        for (int i = 0; i < conditions.Count; i++)
        {
            var (col, literal) = conditions[i];
            if (!string.Equals(col, this.Columns[this.PrimaryKeyIndex], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var value = UnquoteSqlLiteral(literal).Trim();
            if (!long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
            {
                return false;
            }

            if (i > 0 && parsed <= targets[i - 1])
            {
                return false;
            }

            targets[i] = parsed;
        }

        // Bound the worst-case scan to a compact physical region: locate the first and last target
        // through the PK B-tree and require their byte distance to stay below 2 MB. Sparse or
        // full-file-spanning target sets stay on the per-row search path.
        var firstSearch = this.Index.Search(targets[0].ToString(CultureInfo.InvariantCulture));
        var lastSearch = this.Index.Search(targets[^1].ToString(CultureInfo.InvariantCulture));
        if (!firstSearch.Found || !lastSearch.Found || lastSearch.Value - firstSearch.Value > 2 * 1024 * 1024)
        {
            return false;
        }

        string pkCol = this.Columns[this.PrimaryKeyIndex];

        // Pre-pass: verify the file is physically PK-ordered from offset 0 up to the first
        // target's position. Only then may the main pass skip those leading rows — an unordered
        // file could otherwise place a later target *before* the first target's position, which a
        // forward-only scan would never see. Any disorder falls back to the per-row path.
        if (!IsFilePkOrderedUpTo(wholeFile, wholeFileLength, pkCol, firstSearch.Value))
        {
            return false;
        }

        var remaining = new HashSet<long>(targets); // set-based matching keeps unordered files correct
        int matchedCount = 0;
        long previousPk = long.MinValue;
        bool ordered = true;
        var pkWanted = new[] { this.PrimaryKeyIndex };

        long position = firstSearch.Value;
        while (position + 4 <= wholeFileLength)
        {
            int recordLength = BinaryPrimitives.ReadInt32LittleEndian(wholeFile.AsSpan((int)position, 4));
            int advance;
            if (recordLength > 0 && position + 4 + recordLength <= wholeFileLength)
            {
                advance = 4 + recordLength;

                var pkRow = DeserializeDeleteKeyRow(wholeFile.AsSpan((int)position + 4, recordLength), pkWanted);
                if (pkRow != null && pkRow.TryGetValue(pkCol, out var pkValue) && pkValue is not null && pkValue is not DBNull)
                {
                    long pk = Convert.ToInt64(pkValue, CultureInfo.InvariantCulture);
                    if (pk < previousPk)
                    {
                        ordered = false;
                    }

                    previousPk = pk;

                    if (remaining.Remove(pk))
                    {
                        matchedCount++;
                        var row = DeserializeDeleteKeyRowFromFile(wholeFile, wholeFileLength, position, deleteKeyColumns);
                        if (row != null)
                        {
                            records.Add((position, row));
                        }
                    }
                }
            }
            else
            {
                // Tombstoned record (negative prefix) or truncated tail. The marker encodes the whole
                // slot span (4-byte prefix + payload) as its magnitude, so |recordLength| skips
                // exactly to the next record's prefix; a zero-length prefix cannot be walked safely.
                if (recordLength == 0)
                {
                    return false;
                }

                advance = Math.Abs(recordLength);
                if (advance <= 4)
                {
                    return false;
                }
            }

            if (ordered && matchedCount == targets.Length)
            {
                break; // early exit: monotonically ordered file, every target resolved
            }

            position += advance;
        }

        return true;
    }

    private bool AllPkLiteralConditions(List<(string Column, string Literal)> conditions)
    {
        var pkCol = this.Columns[this.PrimaryKeyIndex];
        foreach (var (col, _) in conditions)
        {
            if (!string.Equals(col, pkCol, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Mirrors the value normalization of <see cref="TryParseSimpleWhereClause"/> (trim whitespace,
    /// then trim enclosing <c>'</c>/<c>"</c> quotes) on a raw SQL literal.
    /// <para>
    /// Two callers: the structured DELETE/UPDATE routes, which normalize the literal a canonical batch
    /// statement carried, and the SQL batch classifier itself (session 76), which needs the same
    /// normalized value to hand the UPDATE core as a structured key — one normalization, not a second
    /// one written against the scanner.
    /// </para>
    /// </summary>
    internal static string UnquoteSqlLiteral(string raw)
    {
        // Session 79 (plan §5.5 (ii) residual): return the caller's own instance when the trim removed
        // nothing. The trim is always a *subspan* of `raw`, so equal lengths prove the raw string already
        // was the trimmed value — content-identical, and it stops the per-statement second copy a numeric
        // predicate literal ("id = 5000" → "5000") used to pay. Measured at 32 B/statement on the fair-PK
        // arm before this change.
        var trimmed = raw.AsSpan().Trim();
        var unquoted = trimmed.Trim("'\"".AsSpan());
        return unquoted.Length == raw.Length ? raw : unquoted.ToString();
    }

    /// <summary>
    /// B1: column indexes a delete target actually needs — the PK value (B-tree cleanup) plus every
    /// loaded hash-index column (key-only hash cleanup). Ascending, de-duplicated.
    /// </summary>
    private int[] BuildDeleteKeyColumns()
    {
        var list = new List<int>(4);
        if (this.PrimaryKeyIndex >= 0)
        {
            list.Add(this.PrimaryKeyIndex);
        }

        foreach (var kvp in this.hashIndexes)
        {
            int colIdx = this.Columns.IndexOf(kvp.Key);
            if (colIdx >= 0 && !list.Contains(colIdx))
            {
                list.Add(colIdx);
            }
        }

        list.Sort();
        return list.ToArray();
    }

    /// <summary>
    /// B1: decodes only the columns listed in <paramref name="wanted"/> (ascending) from a legacy
    /// variable-length serialized row, skipping the unneeded columns' payload parsing entirely.
    /// Returns a minimal dictionary (pk + hash-index columns only) so <see cref="DeleteRecordsCore"/>
    /// performs the identical PK/hash lookups without materializing the full row. Returns null for
    /// fixed-width layouts (those go through the fixed-width codec) or corrupt rows — callers fall
    /// back to full-row deserialization in that case.
    /// </summary>
    private Dictionary<string, object>? DeserializeDeleteKeyRow(byte[] data, int[] wanted)
    {
        if (data == null)
        {
            return null;
        }

        return DeserializeDeleteKeyRow(data.AsSpan(), wanted);
    }

    /// <summary>
    /// B1: decodes only the columns listed in <paramref name="wanted"/> (ascending) from a legacy
    /// variable-length serialized row, skipping the unneeded columns' payload parsing entirely.
    /// Returns a minimal dictionary (pk + hash-index columns only) so <see cref="DeleteRecordsCore"/>
    /// performs the identical PK/hash lookups without materializing the full row. Returns null for
    /// fixed-width layouts (those go through the fixed-width codec) or corrupt rows — callers fall
    /// back to full-row deserialization in that case.
    /// </summary>
    private Dictionary<string, object>? DeserializeDeleteKeyRow(ReadOnlySpan<byte> span, int[] wanted)
    {
        if (_fixedWidthRecords || span.IsEmpty || wanted.Length == 0)
        {
            return null;
        }

        int offset = 0;
        Dictionary<string, object>? row = null;
        int wi = 0;

        for (int i = 0; i < Columns.Count; i++)
        {
            if (offset >= span.Length)
            {
                return null;
            }

            int size = ReadColumnEncodedSize(span, offset, ColumnTypes[i]);
            if (size <= 0 || offset + size > span.Length)
            {
                return null; // corrupt / unexpected layout → full-row fallback
            }

            if (wi < wanted.Length && wanted[wi] == i)
            {
                var value = ReadTypedValueFromSpan(span.Slice(offset), ColumnTypes[i], out _);
                row ??= new Dictionary<string, object>(wanted.Length);
                row[Columns[i]] = value;
                wi++;
            }

            offset += size;
        }

        return row;
    }

    // A1: whole-file delete resolution reads the (small) data file once instead of one pread pair
    // per deleted row. Guarded to plaintext legacy variable-length files below this size.
    private const long WholeFileDeleteResolutionLimitBytes = 32 * 1024 * 1024;

    /// <summary>
    /// Smallest batch for which a whole-file snapshot is taken regardless of file size (U5/D1, 2026-12-16).
    /// The snapshot copies the data file once and replaces one storage read per updated/deleted row; below
    /// the break-even count the copy costs more than the reads it saves.
    /// </summary>
    private const int WholeFileSnapshotMinOperations = 64;

    /// <summary>
    /// Bytes of file per operation the batch must touch for a snapshot to break even (U5/D1, 2026-12-16).
    /// Measured on the 100k-row default job: a 12.6 MB snapshot costs ~2–5 ms while a per-record storage read
    /// costs ~2–5 µs, so break-even is roughly one operation per 4 096 bytes of file. The threshold is
    /// <c>max(64, fileLength / 4096)</c>: a one-row UPDATE/DELETE on a big table stays on per-record reads
    /// (no multi-megabyte copy for one record), while a 10 000-row batch on the same table keeps its snapshot.
    /// </summary>
    private const int WholeFileSnapshotBytesPerOperation = 4096;

    /// <summary>The minimum batch size for a whole-file snapshot of a file of <paramref name="fileLength"/> bytes.</summary>
    private static int WholeFileSnapshotMinOperationsFor(long fileLength) =>
        (int)Math.Max(WholeFileSnapshotMinOperations, fileLength / WholeFileSnapshotBytesPerOperation);

    /// <summary>
    /// Loads the whole data file into a pooled buffer when the snapshot can pay off, returning
    /// <c>(null, 0)</c> otherwise (fixed-width layout, encrypted where the caller cannot use it, too large, too
    /// small a batch, or the pooled range read failed). <paramref name="pooledSnapshot"/> carries the buffer
    /// the caller must return with <see cref="ReturnWholeFileSnapshot"/>.
    /// </summary>
    private (byte[]? Buffer, int Length) TryLoadWholeFileForRowAccess(int operationCount, out byte[]? pooledSnapshot)
    {
        pooledSnapshot = null;
        if (_fixedWidthRecords ||
            this.storage is null ||
            this.storage.AreRecordsEncrypted(DataFile))
        {
            return (null, 0);
        }

        var fi = new System.IO.FileInfo(DataFile);
        if (!fi.Exists || fi.Length <= 0 || fi.Length > WholeFileDeleteResolutionLimitBytes)
        {
            return (null, 0);
        }

        int fileLength = (int)fi.Length;
        if (operationCount < WholeFileSnapshotMinOperationsFor(fileLength))
        {
            return (null, 0);
        }

        byte[] rented = RentWholeFileSnapshot(fileLength);
        if (this.storage.ReadBytesRange(DataFile, 0, fileLength, rented))
        {
            pooledSnapshot = rented;
            return (rented, fileLength);
        }

        ReturnWholeFileSnapshot(rented);

        // A storage without the caller-buffer overload (or a failed range read) keeps the allocating path.
        var bytes = this.storage.ReadBytesRange(DataFile, 0, fileLength);
        return bytes is null ? (null, 0) : (bytes, fileLength);
    }

    /// <summary>
    /// One reusable whole-file buffer for the batch UPDATE/DELETE snapshot (U5/D1). <see cref="ArrayPool{T}.Shared"/> is
    /// deliberately not used: it trims its buckets on a Gen2 collection, so warm-up rent → <c>GC.Collect()</c> → rent
    /// allocated a fresh buffer — exactly what <c>WholeFileSnapshotTests.LargeBatchUpdate_ReusesThePooledSnapshot</c>
    /// caught (2.6 MB allocated on a 1.2 MB file). The batch paths need one snapshot at a time, so a single slot handed
    /// over with <see cref="Interlocked.Exchange(ref byte[]?, byte[]?)"/> replaces the pool and survives a GC.
    /// </summary>
    private static byte[]? _wholeFileSnapshotBuffer;

    /// <summary>
    /// Rents the whole-file snapshot buffer: the cached one when it is large enough (and was returned), a new array
    /// otherwise. Pair with <see cref="ReturnWholeFileSnapshot"/>.
    /// </summary>
    private static byte[] RentWholeFileSnapshot(int length)
    {
        var cached = System.Threading.Interlocked.Exchange(ref _wholeFileSnapshotBuffer, null);
        return cached is not null && cached.Length >= length ? cached : new byte[length];
    }

    /// <summary>Returns a pooled whole-file snapshot (U5/D1) to the single-slot cache.</summary>
    private static void ReturnWholeFileSnapshot(byte[]? pooledSnapshot)
    {
        if (pooledSnapshot is null)
        {
            return;
        }

        // Keep the largest buffer seen; a concurrent batch that loses the race drops its copy to the GC.
        var current = System.Threading.Volatile.Read(ref _wholeFileSnapshotBuffer);
        if (current is not null && current.Length >= pooledSnapshot.Length)
        {
            return;
        }

        System.Threading.Interlocked.Exchange(ref _wholeFileSnapshotBuffer, pooledSnapshot);
    }

    private Dictionary<string, object>? DeserializeDeleteKeyRowFromFile(byte[] wholeFile, int wholeFileLength, long position, int[] wanted)
    {
        if (position < 0 || position + 4 > wholeFileLength)
        {
            return null;
        }

        int recordLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(wholeFile.AsSpan((int)position, 4));
        if (recordLength <= 0 || position + 4 + recordLength > wholeFileLength)
        {
            return null;
        }

        return DeserializeDeleteKeyRow(wholeFile.AsSpan((int)position + 4, recordLength), wanted);
    }

    /// <summary>
    /// Copies the payload of the record at <paramref name="position"/> out of a whole-file snapshot,
    /// decrypting it when the snapshot holds ciphertext. Returns null when the position/length is not fully
    /// contained in the snapshot, or when an encrypted payload cannot be decrypted — the caller falls back to
    /// the per-record read in both cases.
    /// <para>
    /// The encrypted half is what the PK-less UPDATE route needed: an encrypted file used to get no snapshot
    /// at all (<see cref="TryLoadWholeFileForRowAccess"/> refuses it), so every update paid a per-record read
    /// while the plaintext arm read the file once. The 4-byte prefix is the stored (ciphertext) length even in
    /// an encrypted file, so the sliced bytes are a complete AEAD frame and
    /// <see cref="IStorage.DecryptRecordPayload(byte[])"/> returns the plaintext the field patcher needs — the same
    /// treatment the contiguous fixed-width path already gives encrypted spans
    /// (<c>TryReadContiguousFixedWidthRecords</c>).
    /// </para>
    /// </summary>
    private byte[]? TrySlicePayloadFromFile(byte[] wholeFile, int wholeFileLength, long position, bool encrypted)
    {
        if (position < 0 || position + 4 > wholeFileLength)
        {
            return null;
        }

        int recordLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(wholeFile.AsSpan((int)position, 4));
        if (recordLength <= 0 || position + 4 + recordLength > wholeFileLength)
        {
            return null;
        }

        int payloadOffset = (int)position + 4;
        if (encrypted)
        {
            // §5.3 tail (2026-09-22): decrypt the frame where it lies in the snapshot instead of copying it into a
            // right-sized array first. The plaintext array below is still allocated (it becomes the caller's record
            // bytes), but the ciphertext copy that preceded every AEAD open is gone — one allocation per record
            // instead of two, which is what the profile's B/call for row-locate-index was charging for.
            var decrypted = this.storage?.DecryptRecordPayload(wholeFile, payloadOffset, recordLength);
            if (decrypted is not null)
            {
                return decrypted;
            }

            // A storage implementation without the range overload: copy, then decrypt — the pre-2026-09-22 route.
        }

        var payload = new byte[recordLength];
        wholeFile.AsSpan(payloadOffset, recordLength).CopyTo(payload);

        return encrypted ? this.storage?.DecryptRecordPayload(payload) : payload;
    }

    /// <summary>
    /// Copies the AEAD frame of the <paramref name="index"/>-th record out of a contiguous range read into its own
    /// array — the fallback used when the storage has no range overload for
    /// <see cref="IStorage.DecryptRecordPayload(byte[], int, int)"/>. The range overload replaced this per-record
    /// copy on the encrypted contiguous path; the fallback keeps alternative storages working unchanged.
    /// </summary>
    private static byte[] SliceCipher(byte[] physical, int index, long physicalStride, int frameLength)
    {
        var cipher = new byte[frameLength];
        physical.AsSpan((int)(index * physicalStride) + 4, frameLength).CopyTo(cipher);
        return cipher;
    }

    /// <summary>
    /// Whole-file snapshot for the UPDATE fast-patch locate, ENCRYPTED files included.
    /// <para>
    /// <see cref="TryLoadWholeFileForRowAccess"/> deliberately refuses encrypted files because its other
    /// caller (the DELETE key resolution) deserializes plaintext keys straight out of its snapshot and
    /// ciphertext would mis-read every key. The UPDATE locate only ever slices one record and hands it to the
    /// field patcher, so it can serve the same ciphertext snapshot and decrypt that record on demand. This is
    /// what makes the snapshot usable on the default (encrypted) configuration, which is the one that pays the
    /// per-record read today. Fixed-width records stay excluded — their contiguous path owns that case — and
    /// the size limit keeps the snapshot bounded, falling back to the per-record read beyond it.
    /// </para>
    /// </summary>
    private (byte[]? Snapshot, int Length, bool Encrypted) TryLoadWholeFileForUpdatePatch(int operationCount, out byte[]? pooledSnapshot)
    {
        pooledSnapshot = null;
        if (_fixedWidthRecords || this.storage is null)
        {
            return (null, 0, false);
        }

        var fi = new System.IO.FileInfo(DataFile);
        if (!fi.Exists || fi.Length <= 0 || fi.Length > WholeFileDeleteResolutionLimitBytes)
        {
            return (null, 0, false);
        }

        int fileLength = (int)fi.Length;
        if (operationCount < WholeFileSnapshotMinOperationsFor(fileLength))
        {
            return (null, 0, false);
        }

        bool encrypted = this.storage.AreRecordsEncrypted(DataFile);
        byte[] rented = RentWholeFileSnapshot(fileLength);
        if (this.storage.ReadBytesRange(DataFile, 0, fileLength, rented))
        {
            pooledSnapshot = rented;
            return (rented, fileLength, encrypted);
        }

        ReturnWholeFileSnapshot(rented);

        // A storage without the caller-buffer overload (or a failed range read) keeps the allocating path.
        var bytes = this.storage.ReadBytesRange(DataFile, 0, fileLength);
        return bytes is null ? (null, 0, false) : (bytes, fileLength, encrypted);
    }

    /// <summary>
    /// Shared B8/B9 probe: locates the FIRST key through the PK B-tree, requires the records to be
    /// physically adjacent at the fixed-width stride, reads the whole contiguous span through the
    /// storage layer's cached handle and verifies every record by its 4-byte length prefix AND its
    /// decoded PK slot (equal to the batch key). It deliberately avoids one B-tree search per key:
    /// with the whole span already in memory, decoding each record's fixed-width PK slot (~100 ns)
    /// is two orders of magnitude cheaper than ~10K tree searches and rejects the same batches
    /// (gaps/tombstones surface as prefix mismatches; a record whose PK differs from the requested
    /// key falls back like the old per-key search miss). For an encrypted file the same range read
    /// returns ciphertext, which is decrypted per record through
    /// <c>IStorage.DecryptRecordPayload</c> and repacked as a plaintext span, so the caller's
    /// slicing is identical in both modes. Returns the raw span bytes, or <see langword="null"/> so
    /// the caller falls back to the generic per-row loop — nothing is modified before this succeeds.
    /// </summary>
    private ContiguousRecordRange TryReadContiguousFixedWidthRecords(
        string[] keys,
        long[] keyValues,
        long stride,
        FixedWidthRecordLayout layout,
        long[] positions,
        bool encrypted,
        bool decryptIntoRowBuffers = false)
    {
        int count = keys.Length;
        int pkIdx = this.PrimaryKeyIndex;
        if (pkIdx < 0)
        {
            return default;
        }

        var pkType = this.ColumnTypes[pkIdx];

        var first = this.Index.Search(keys[0]);
        if (!first.Found)
        {
            return default;
        }

        // Physical distance between two records: the plaintext stride, plus the GCM frame
        // ([nonce(12)][tag(16)]) per record when the file is encrypted. Still constant, because a
        // fixed-width record's plaintext length never changes — which is what keeps the equal-length
        // in-place overwrite valid on the write side.
        long basePosition = first.Value;
        long physicalStride = encrypted ? stride + AesGcmEncryption.OverheadSize : stride;
        long expected = basePosition;
        for (int i = 0; i < count; i++)
        {
            positions[i] = expected;
            expected += physicalStride;
        }

        long totalBytes = stride * count;
        long physicalBytes = physicalStride * count;
        if (totalBytes <= 0 || totalBytes > int.MaxValue || physicalBytes > int.MaxValue)
        {
            return default;
        }

        var physical = this.storage.ReadBytesRange(DataFile, basePosition, (int)physicalBytes);
        if (physical is null || physical.Length < physicalBytes)
        {
            return default;
        }

        if (encrypted && decryptIntoRowBuffers)
        {
            // Spec 019 T019 (#1132): the encrypted bulk UPDATE decrypts all frames into ONE batch-wide
            // plaintext scratch (one allocation instead of one plaintext array per row; phase 1 cut 2 had
            // already removed the second decrypt/temporary array). The caller patches each slice in that
            // scratch and seals it into a fresh OWNED ciphertext array per row — the storage buffered-overwrite
            // path retains the sealed array reference, never the scratch. The scratch is cleared by the caller
            // after the write (or on any early return).
            var plaintextRange = new byte[checked(count * layout.FixedSize)];

            bool DecryptRecordIntoPlaintextSlice(int i)
            {
                int prefix = BinaryPrimitives.ReadInt32LittleEndian(physical.AsSpan((int)(i * physicalStride), 4));
                if (prefix != layout.FixedSize + AesGcmEncryption.OverheadSize)
                {
                    return false; // tombstoned slot or layout mismatch -> generic per-row path
                }

                int destOffset = i * layout.FixedSize;
                if (!this.storage.TryDecryptRecordPayload(physical, (int)(i * physicalStride) + 4, prefix, plaintextRange, destOffset))
                {
                    // Storage without the destination overload (a mock) or a frame the destination path
                    // rejected: keep the array overload as the fallback so the batch behaves as before.
                    var plain = this.storage.DecryptRecordPayload(physical, (int)(i * physicalStride) + 4, prefix)
                        ?? this.storage.DecryptRecordPayload(SliceCipher(physical, i, physicalStride, prefix));
                    if (plain is null || plain.Length != layout.FixedSize)
                    {
                        return false;
                    }

                    plain.CopyTo(plaintextRange, destOffset);
                }

                var buffer = plaintextRange.AsSpan(destOffset, layout.FixedSize);
                var pkSlot = buffer.Slice(layout.Offsets[pkIdx], layout.SlotSizes[pkIdx]);
                if (!PrimaryKeySlotMatches(pkSlot, pkType, keyValues[i], keys[i]))
                {
                    return false; // record PK differs from the requested key -> generic per-row path
                }

                return true;
            }

            if (count >= ParallelDecryptRecordThreshold)
            {
                int failed = 0;
                System.Threading.Tasks.Parallel.For(0, count, i =>
                {
                    if (Volatile.Read(ref failed) != 0)
                    {
                        return;
                    }

                    if (!DecryptRecordIntoPlaintextSlice(i))
                    {
                        Volatile.Write(ref failed, 1);
                    }
                });

                if (Volatile.Read(ref failed) != 0)
                {
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintextRange);
                    return default;
                }

                Interlocked.Increment(ref _bulkContiguousParallelDecrypts);
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    if (!DecryptRecordIntoPlaintextSlice(i))
                    {
                        System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintextRange);
                        return default;
                    }
                }
            }

            return new ContiguousRecordRange { Plaintext = plaintextRange };
        }

        byte[] raw;
        if (encrypted)
        {
            // Repack the ciphertext span into a plaintext-laid-out buffer so every caller keeps
            // slicing with the plaintext stride (i * stride + 4 + offset): ONE I/O read, one AEAD
            // open per record, all in memory. A prefix that does not match the encrypted fixed-width
            // layout (tombstone, mixed legacy file) or a payload that fails to decrypt rejects the
            // whole batch — nothing has been modified yet.
            raw = new byte[totalBytes];

            // Each record reads a DISJOINT ciphertext slice and writes a DISJOINT plaintext slice, and the
            // storage's AesGcmEncryption keeps one cipher per thread with an Interlocked-derived nonce, so
            // the loop is safe to run concurrently. The crypto share was measured at ~52 % of the at-rest
            // UPDATE arm (tax 2,10×, --pk 2026-11-29), which is what this parallel branch exists for.
            bool DecryptRecordAt(int i)
            {
                int prefix = BinaryPrimitives.ReadInt32LittleEndian(
                    physical.AsSpan((int)(i * physicalStride), 4));
                if (prefix != layout.FixedSize + AesGcmEncryption.OverheadSize)
                {
                    return false; // tombstoned slot or layout mismatch -> generic per-row path
                }

                var target = raw.AsSpan((int)(i * stride));

                // Decrypt straight into the repacked plaintext range (destination overload with offset): the
                // frame's plaintext length is exactly layout.FixedSize (the stored prefix carries the +28-byte
                // AEAD overhead), so the repack loop allocates ONE batch-wide range instead of one plaintext
                // array per record plus a copy — the UPDATE arm's row buffers already take this shape, and the
                // at-rest DELETE row-locate measured most of its allocation here. A storage without the
                // destination overload (a mock) keeps the array overload + copy as the fallback.
                if (this.storage.TryDecryptRecordPayload(physical, (int)(i * physicalStride) + 4, prefix, raw, (int)(i * stride) + 4))
                {
                    BinaryPrimitives.WriteInt32LittleEndian(target, layout.FixedSize);
                    return true;
                }

                var plain = this.storage.DecryptRecordPayload(physical, (int)(i * physicalStride) + 4, prefix)
                    ?? this.storage.DecryptRecordPayload(SliceCipher(physical, i, physicalStride, prefix));
                if (plain is null || plain.Length != layout.FixedSize)
                {
                    return false;
                }

                BinaryPrimitives.WriteInt32LittleEndian(target, layout.FixedSize);
                plain.CopyTo(target[4..]);
                return true;
            }

            if (count >= ParallelDecryptRecordThreshold)
            {
                int failed = 0;
                System.Threading.Tasks.Parallel.For(0, count, i =>
                {
                    // Latch a rejection instead of returning from a worker: the whole batch must reject as
                    // one (the sequential contract), and an early worker exit would leave half-written work.
                    if (Volatile.Read(ref failed) != 0)
                    {
                        return;
                    }

                    if (!DecryptRecordAt(i))
                    {
                        Volatile.Write(ref failed, 1);
                    }
                });

                if (Volatile.Read(ref failed) != 0)
                {
                    return default;
                }

                Interlocked.Increment(ref _bulkContiguousParallelDecrypts);
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    if (!DecryptRecordAt(i))
                    {
                        return default;
                    }
                }
            }
        }
        else
        {
            raw = physical;
        }

        for (int i = 0; i < count; i++)
        {
            var record = raw.AsSpan((int)(i * stride), 4 + layout.FixedSize);
            int prefix = BinaryPrimitives.ReadInt32LittleEndian(record);
            if (prefix != layout.FixedSize)
            {
                return default; // tombstoned slot or layout mismatch -> generic per-row path
            }

            var pkSlot = record.Slice(4 + layout.Offsets[pkIdx], layout.SlotSizes[pkIdx]);
            if (!PrimaryKeySlotMatches(pkSlot, pkType, keyValues[i], keys[i]))
            {
                return default; // record PK differs from the requested key -> generic per-row path
            }
        }

        return new ContiguousRecordRange { Raw = raw };
    }

    /// <summary>
    /// What <see cref="TryReadContiguousFixedWidthRecords"/> produced: either the plaintext-laid-out range
    /// (<see cref="Raw"/> — plaintext files and the encrypted DELETE path, which still repacks into a
    /// plaintext range) or one decrypted record buffer per row (<see cref="Rows"/> — the encrypted bulk
    /// UPDATE path, which opens each AEAD frame straight into the buffer it patches and seals).
    /// <see cref="Success"/> is false when the batch must fall back to the generic per-row loop; nothing
    /// has been modified in that case.
    /// </summary>
    private readonly struct ContiguousRecordRange
    {
        public byte[]? Raw { get; init; }

        /// <summary>Batch-wide plaintext scratch for the encrypted UPDATE path (T019); owned by the caller.</summary>
        public byte[]? Plaintext { get; init; }

        public bool Success => Raw is not null || Plaintext is not null;
    }

    /// <summary>
    /// PK-slot verification for the contiguous fixed-width fast path. Integer/Long/RowRef slots are
    /// compared numerically against the key the caller already parsed (no box and no
    /// <c>ToString()</c> per record — the boxed value plus its string were two allocations per row);
    /// every other PK type keeps the string compare the generic route uses. A null slot or a numeric
    /// slot whose payload cannot equal the requested key (e.g. an integer PK slot holding a value
    /// outside <see cref="int"/> range) returns <see langword="false"/>, so the caller falls back to
    /// the generic per-row loop exactly as before.
    /// </summary>
    private static bool PrimaryKeySlotMatches(ReadOnlySpan<byte> pkSlot, DataType pkType, long keyValue, string key)
    {
        if (pkSlot.IsEmpty || pkSlot[0] == 0)
        {
            return false;
        }

        if (pkType == DataType.Integer && pkSlot.Length >= 5)
        {
            return IsCanonicalKeyText(key, keyValue) &&
                BinaryPrimitives.ReadInt32LittleEndian(pkSlot[1..]) == keyValue;
        }

        if (pkType is DataType.Long or DataType.RowRef && pkSlot.Length >= 9)
        {
            return IsCanonicalKeyText(key, keyValue) &&
                BinaryPrimitives.ReadInt64LittleEndian(pkSlot[1..]) == keyValue;
        }

        var pkValue = ReadTypedValueFromSpan(pkSlot, pkType, out _);
        return pkValue is not null && pkValue is not System.DBNull &&
            string.Equals(pkValue.ToString(), key, StringComparison.Ordinal);
    }

    /// <summary>
    /// True when <paramref name="key"/> is plain canonical decimal for <paramref name="value"/> — no
    /// whitespace, no <c>+</c>, no leading zeros (only <c>"0"</c> itself), <c>-</c> only in front of a
    /// negative value. The numeric compare replaces <c>pkValue.ToString() == key</c>, and a text like
    /// <c>"05"</c> or <c>" 5"</c> that the old compare rejected must still reject the batch so the
    /// generic per-row route keeps its behaviour. Allocation-free, checked per record.
    /// </summary>
    private static bool IsCanonicalKeyText(string key, long value)
    {
        var span = key.AsSpan();
        if (value < 0)
        {
            if (span.Length < 2 || span[0] != '-')
            {
                return false;
            }

            span = span[1..];
        }

        ulong magnitude = value < 0 ? (ulong)(-(value + 1)) + 1UL : (ulong)value;
        int digits = 1;
        while (magnitude >= 10)
        {
            magnitude /= 10;
            digits++;
        }

        if (span.Length != digits || (digits > 1 && span[0] == '0'))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// B9: number of DELETE batches processed by the contiguous single-pass fast path (diagnostics
    /// used by tests to prove the path engages; zero means every batch fell back to the generic loop).
    /// </summary>
    public long BulkContiguousDeleteBatches => Interlocked.Read(ref _bulkContiguousDeleteBatches);

    /// <summary>
    /// Whether this table's deletes defer hash-index maintenance (<c>EnableDeferredDeleteIndexes</c>, product
    /// default: true). Diagnostics only — it is the condition that decides whether a batch delete's row payloads
    /// are ever read, so a test can assert which side of it a delete ran on instead of inferring it.
    /// </summary>
    public bool DeferredDeleteIndexesEnabled => DeferDeleteIndexMaintenance;

    private bool DeferDeleteIndexMaintenance =>
        _config?.EnableDeferredDeleteIndexes == true && _config?.EnableSlotReuse != true;

    private long _bulkContiguousDeleteBatches;

    /// <summary>
    /// B9: single-pass contiguous DELETE for plaintext fixed-width tables (mirror of the UPDATE fast
    /// path). Requires strictly ascending <c>pk = &lt;numeric literal&gt;</c> conditions whose records are
    /// physically adjacent; when the shape holds, the target records are read as one contiguous byte
    /// range and every PK / loaded hash-index entry is removed in one pass (the physical rows are
    /// reclaimed lazily by compaction exactly like the generic delete path). Any mismatch returns
    /// <see langword="false"/> and the caller falls back to the generic per-condition loop — nothing
    /// is removed before the range is verified.
    /// </summary>
    private bool TryBulkDeleteContiguousFixedWidth(List<string> whereConditions)
    {
        int count = whereConditions.Count;
        if (count < 2)
        {
            return false;
        }

        if (!TryGetBulkDeleteFixedWidthContext(out var layout, out var stride))
        {
            return false;
        }

        var pkName = this.Columns[this.PrimaryKeyIndex];
        var positions = new long[count];
        var keys = new string[count];
        var keyValues = new long[count];
        long parsedPrev = 0;

        for (int i = 0; i < count; i++)
        {
            var where = whereConditions[i];
            if (string.IsNullOrEmpty(where) ||
                !TryParseSimpleWhereClause(where, out var whereCol, out var whereVal) ||
                !string.Equals(whereCol, pkName, StringComparison.OrdinalIgnoreCase) ||
                whereVal is null)
            {
                return false;
            }

            var keyStr = whereVal.ToString();
            if (string.IsNullOrEmpty(keyStr) ||
                !long.TryParse(keyStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long key))
            {
                return false;
            }

            if (i > 0 && key <= parsedPrev)
            {
                return false;
            }

            parsedPrev = key;
            keys[i] = keyStr;
            keyValues[i] = key;
        }

        return TryBulkDeleteContiguousFixedWidthResolved(keys, keyValues, layout, stride, positions);
    }

    /// <summary>
    /// The structured twin of <see cref="TryBulkDeleteContiguousFixedWidth"/> for a canonical batch the SQL
    /// classifier carried as (column, statement, literal offset) — no where-string was built and no re-parse
    /// happens. The literal's value half is gated and normalised exactly as the text route's
    /// <c>TryParseSimpleWhereClause</c> would (<see cref="IsSimpleWhereValueSpan"/>, then
    /// <see cref="SqlLiteralScanner.Unquote"/>); the key string the B-tree verification needs is the only
    /// per-operation allocation, and a plain numeric literal parses straight off the span.
    /// </summary>
    private bool TryBulkDeleteContiguousFixedWidthStructured(IReadOnlyList<Database.BatchDeleteOperation> ops)
    {
        int count = ops.Count;
        if (count < 2)
        {
            return false;
        }

        if (!TryGetBulkDeleteFixedWidthContext(out var layout, out var stride))
        {
            return false;
        }

        var pkName = this.Columns[this.PrimaryKeyIndex];
        var positions = new long[count];
        var keys = new string[count];
        var keyValues = new long[count];
        long parsedPrev = 0;

        for (int i = 0; i < count; i++)
        {
            var op = ops[i];
            if (op.Column is null ||
                !string.Equals(op.Column, pkName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            ReadOnlySpan<char> literalSpan = op.LiteralSpan;
            if (!IsSimpleWhereValueSpan(literalSpan))
            {
                return false;
            }

            long key;
            string keyStr;
            if (long.TryParse(literalSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out key))
            {
                // A plain numeric literal (the common shape) parses straight off the span — no string.
                keyStr = literalSpan.ToString();
            }
            else
            {
                // A quoted literal: the text route unquotes via SqlLiteralScanner before parsing.
                keyStr = SqlLiteralScanner.Unquote(literalSpan.ToString());
                if (string.IsNullOrEmpty(keyStr) ||
                    !long.TryParse(keyStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out key))
                {
                    return false;
                }
            }

            if (i > 0 && key <= parsedPrev)
            {
                return false;
            }

            parsedPrev = key;
            keys[i] = keyStr;
            keyValues[i] = key;
        }

        return TryBulkDeleteContiguousFixedWidthResolved(keys, keyValues, layout, stride, positions);
    }

    /// <summary>
    /// The shared safety gate of the two contiguous DELETE entry points: fixed-width columnar table with an
    /// explicit PK and no buffered overwrites or appends. Per-record encryption is allowed — the span is
    /// read as one ciphertext range and repacked through DecryptRecordPayload (see
    /// TryReadContiguousFixedWidthRecords); the delete itself only removes index entries and writes a
    /// length-prefix marker, so no record payload is ever rewritten. DeleteMultiple loads every registered
    /// hash index before calling this.
    /// </summary>
    private bool TryGetBulkDeleteFixedWidthContext(out FixedWidthRecordLayout layout, out long stride)
    {
        layout = default;
        stride = 0;
        if (!_fixedWidthRecords ||
            StorageMode != StorageMode.Columnar ||
            this.PrimaryKeyIndex < 0 ||
            this.storage is null ||
            this.storage.HasBufferedOverwrite(DataFile) ||
            this.storage.HasBufferedAppends(DataFile))
        {
            return false;
        }

        layout = GetFixedWidthLayout();
        stride = 4L + layout.FixedSize;
        return true;
    }

    /// <summary>
    /// The shared tail of the two contiguous DELETE entry points: everything from the deferred-index
    /// decision through the target resolution, index maintenance and tombstone buffering.
    /// </summary>
    private bool TryBulkDeleteContiguousFixedWidthResolved(string[] keys, long[] keyValues, FixedWidthRecordLayout layout, long stride, long[] positions)
    {
        int count = keys.Length;
        bool encrypted = this.storage.AreRecordsEncrypted(DataFile);

        // Index maintenance — and under the product default it is SKIPPED here too, exactly as DeleteRecordsCore
        // skips it. Measured on this path (2026-09-16, --pk DELETE arm, 10,000 statements, profiled pass):
        // the PK bulk removal and the per-row hash decode+removal are 42.6 % and 26.9 % of the attributed time
        // — 3.63 and 2.29 µs/delete — while `EnableDeferredDeleteIndexes` (default: on) declares both optional.
        // The tombstone is the durable truth: a point lookup treats a tombstoned position as a null read,
        // insert-time uniqueness verifies the stored position is live before rejecting a re-INSERT, and the PK
        // B-tree is rebuilt from the data file (skipping tombstones) at the next committed-data boundary or on
        // reopen. Skipping the hash removal is deliberately NOT paired with marking the hash index stale, for the
        // reason DeleteRecordsCore gives: the next DELETE's EnsureAllRegisteredIndexesLoaded would otherwise
        // rebuild it O(n) per delete.
        bool deferIndexMaintenance = DeferDeleteIndexMaintenance;

        // Resolve every target record's position through the PK B-tree and verify the span — shared by the
        // UPDATE and DELETE contiguous fast paths. §2 instrumentation: this fast path bypassed
        // DeleteRecordsCore entirely (measured 2026-09-14: the profiler recorded nothing for a 10K-row
        // DELETE while 100% of the wall time was spent here).
        long deleteLocateStart = WritePathProfiler.Stamp();
        byte[]? raw;
        bool located;
        if (encrypted && deferIndexMaintenance)
        {
            // Phase 3 (CRUD parity plan): the deferred-index default does not need the row payloads at all —
            // only the offsets to tombstone. Each key is resolved through the PK B-tree and every resolved
            // offset is verified with the record's 4-byte length prefix (a live encrypted fixed-width
            // record). Any disagreement — a stale deferred-index entry pointing at a tombstone, keys that
            // are not physically adjacent, a prefix of the wrong size — falls back to the decrypt-and-verify
            // path, whose verdict decides the batch exactly as before.
            raw = null;
            located = TryResolveDeferredDeleteTargets(keys, stride, layout, positions);
            if (!located)
            {
                var fallbackRange = TryReadContiguousFixedWidthRecords(
                    keys, keyValues, stride, layout, positions, encrypted);
                located = fallbackRange.Success;
                raw = fallbackRange.Raw;
            }
        }
        else
        {
            // The eager path decodes the old indexed columns from the plaintext-laid-out range below.
            var deleteRange = TryReadContiguousFixedWidthRecords(keys, keyValues, stride, layout, positions, encrypted);
            located = deleteRange.Success;
            raw = deleteRange.Raw;
        }

        WritePathProfiler.Add(WritePathProfiler.Stage.RowLocate, deleteLocateStart);
        if (!located)
        {
            return false;
        }

        long deletePkIndexStart = WritePathProfiler.Stamp();
        if (deferIndexMaintenance)
        {
            MarkPrimaryKeyIndexStale(keys.Length);
        }
        else
        {
            this.Index.DeleteBulk(keys);
        }

        WritePathProfiler.Add(WritePathProfiler.Stage.IndexMaintenance, deletePkIndexStart);

        if (!deferIndexMaintenance)
        {
            // Remove every loaded hash-index entry, decoding only the indexed columns from the raw fixed-width
            // records (no full-row deserialization). Variable values resolve through the overflow arena,
            // mirroring the fixed-width codec used by the generic path.
            var arena = GetOverflowArena();
            foreach (var (colName, hashIdx) in this.hashIndexes)
            {
                int colIdx = -1;
                for (int c = 0; c < this.Columns.Count; c++)
                {
                    if (this.Columns[c].Equals(colName, StringComparison.OrdinalIgnoreCase))
                    {
                        colIdx = c;
                        break;
                    }
                }

                if (colIdx < 0)
                {
                    continue;
                }

                var type = this.ColumnTypes[colIdx];
                var decoded = new object?[count];

                // §2 split: the DECODE (per row, per index — an arena read per variable value) is measured
                // separately from the REMOVAL, because they have completely different fixes.
                long decodeStart = WritePathProfiler.Stamp();
                for (int i = 0; i < count; i++)
                {
                    var payload = raw!.AsSpan((int)(i * stride) + 4, layout.FixedSize);
                    var slot = payload.Slice(layout.Offsets[colIdx], layout.SlotSizes[colIdx]);
                    if (layout.IsVariable[colIdx])
                    {
                        if (slot[0] == 0)
                        {
                            decoded[i] = null;
                            continue;
                        }

                        // §4b: the slot may carry the payload inline (flag 2) rather than an arena offset, so this
                        // goes through the shared reader instead of reading an offset unconditionally.
                        decoded[i] = FixedWidthCodec.TryReadVariableSlot(slot, layout, type, arena, out var variableValue)
                            ? variableValue
                            : null;
                    }
                    else
                    {
                        decoded[i] = ReadTypedValueFromSpan(slot, type, out _);
                    }
                }

                WritePathProfiler.Add(WritePathProfiler.Stage.IndexDecode, decodeStart);

                long removeStart = WritePathProfiler.Stamp();
                hashIdx.RemoveBatchKeys(decoded, positions);
                WritePathProfiler.Add(WritePathProfiler.Stage.IndexMaintenance, removeStart);
            }
        }

        if (this.storage is { IsInTransaction: true })
        {
            // Transactional delete: buffer the physical offsets so the in-place marker is applied at
            // COMMIT (see DeleteRecordsCore — rollback discards the buffer). Every record this fast path
            // admits was verified to carry the same stored payload length (FixedSize, plus the GCM overhead
            // on an encrypted file), so the batch is handed over with that slot size and the commit writes
            // only the touched pages instead of reading the whole data file back to resolve each length.
            long deleteBufferStart = WritePathProfiler.Stamp();
            int storedPayloadLength = layout.FixedSize + (encrypted ? AesGcmEncryption.OverheadSize : 0);
            var livePositions = new long[count];
            int liveCount = 0;
            for (int i = 0; i < count; i++)
            {
                if (positions[i] >= 0)
                {
                    livePositions[liveCount++] = positions[i];
                }
            }

            if (liveCount == count)
            {
                this.storage.BufferTombstonesForCommit(DataFile, livePositions, storedPayloadLength);
            }
            else if (liveCount > 0)
            {
                Array.Resize(ref livePositions, liveCount);
                this.storage.BufferTombstonesForCommit(DataFile, livePositions, storedPayloadLength);
            }

            WritePathProfiler.Add(WritePathProfiler.Stage.EngineWrite, deleteBufferStart);
        }
        else
        {
            // Durable DELETE: physically mark the removed records so a reopen skips them.
            long deleteTombstoneStart = WritePathProfiler.Stamp();
            TombstoneDeletedPositions(positions);
            WritePathProfiler.Add(WritePathProfiler.Stage.EngineWrite, deleteTombstoneStart);
        }

        Interlocked.Add(ref _cachedRowCount, -count);
        Interlocked.Increment(ref _bulkContiguousDeleteBatches);
        return true;
    }

    /// <summary>
    /// Phase 3 (CRUD parity plan): the non-decrypt proof for the encrypted, deferred-index contiguous DELETE.
    /// Resolves every key through the PK B-tree and verifies the resulting span with the length prefixes:
    /// each key must resolve to a position; the positions must be the constant encrypted fixed-width stride
    /// apart (keys that are not physically adjacent fall back); and every 4-byte length prefix must equal
    /// <c>FixedSize + GCM overhead</c> — the durable witness of a live encrypted record. A tombstone (negative
    /// prefix), a gap or a foreign layout fails the prefix check, which is what turns a stale deferred-index
    /// entry into a fallback instead of a wrong tombstone. On success <paramref name="positions"/> holds the
    /// index-resolved offsets and no payload byte was decrypted; on failure the caller runs the
    /// decrypt-and-verify path, so the batch's outcome is unchanged. Nothing is modified here.
    /// </summary>
    private bool TryResolveDeferredDeleteTargets(
        string[] keys,
        long stride,
        FixedWidthRecordLayout layout,
        long[] positions)
    {
        int count = keys.Length;
        long physicalStride = stride + AesGcmEncryption.OverheadSize;
        long basePosition = -1;

        for (int i = 0; i < count; i++)
        {
            var hit = this.Index.Search(keys[i]);
            if (!hit.Found || hit.Value < 0)
            {
                return false;
            }

            if (i == 0)
            {
                basePosition = hit.Value;
            }
            else if (hit.Value != basePosition + i * physicalStride)
            {
                return false; // keys are not physically adjacent at the fixed-width stride
            }

            positions[i] = hit.Value;
        }

        long physicalBytes = physicalStride * count;
        if (basePosition < 0 || physicalBytes <= 0 || physicalBytes > int.MaxValue)
        {
            return false;
        }

        var physical = this.storage.ReadBytesRange(DataFile, basePosition, (int)physicalBytes);
        if (physical is null || physical.Length < physicalBytes)
        {
            return false;
        }

        int expectedPrefix = layout.FixedSize + AesGcmEncryption.OverheadSize;
        for (int i = 0; i < count; i++)
        {
            if (BinaryPrimitives.ReadInt32LittleEndian(physical.AsSpan((int)(i * physicalStride), 4)) != expectedPrefix)
            {
                return false; // tombstoned slot / gap / foreign layout -> decrypt-and-verify fallback
            }
        }

        return true;
    }

    /// <summary>
    /// Finds a single row by primary key value, bypassing SQL parsing entirely.
    /// Uses B-tree PK index for O(log n) lookup + single storage read.
    /// </summary>
    /// <param name="key">The primary key value.</param>
    /// <returns>The matching row or null if not found or no PK is defined.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Dictionary<string, object>? FindByPrimaryKey(object key)
    {
        ArgumentNullException.ThrowIfNull(key);

        if (this.PrimaryKeyIndex < 0)
            return null;

        var engine = GetOrCreateStorageEngine();
        var pkStr = key.ToString() ?? string.Empty;
        var searchResult = this.Index.Search(pkStr);

        if (!searchResult.Found)
            return null;

        var data = engine.Read(Name, searchResult.Value);
        if (data == null || IsPendingTombstone(searchResult.Value))
            return null;

        return DeserializeRow(data);
    }

    /// <summary>Whether the record at <paramref name="position"/> waits for its commit-time tombstone.</summary>
    /// <param name="position">The physical record position.</param>
    /// <returns><see langword="true"/> when the row was deleted inside the open transaction and its marker is applied at commit.</returns>
    private bool IsPendingTombstone(long position) =>
        position >= 0 && this.storage?.IsTombstonePending(DataFile, position) == true;

    /// <summary>
    /// Whether a hash index really holds a live row for <paramref name="value"/>. Under deferred DELETE index maintenance
    /// (<see cref="DatabaseConfig.EnableDeferredDeleteIndexes"/>, the default) a deleted row's entry stays in the index
    /// until the next rebuild while its record reads as a tombstone — or, inside a transaction, waits for its commit-time
    /// tombstone — so a row deleted in the same statement (INSERT OR REPLACE) does not stay a duplicate key.
    /// </summary>
    /// <param name="hashIndex">The index.</param>
    /// <param name="value">The key value to probe.</param>
    /// <returns><see langword="true"/> when at least one indexed position still holds a readable row.</returns>
    private bool HashIndexHoldsLiveRow(HashIndex hashIndex, object value)
    {
        if (!hashIndex.ContainsKey(value))
        {
            return false;
        }

        var engine = GetOrCreateStorageEngine();
        return hashIndex.LookupPositions(value).Any(position =>
            position >= 0 && !IsPendingTombstone(position) && engine.Read(Name, position) != null);
    }

    /// <summary>
    /// Removes the dead positions a unique hash index still maps to <paramref name="value"/> — rows deleted under
    /// deferred index maintenance — so the index can accept a new row with that key.
    /// </summary>
    /// <param name="hashIndex">The unique index.</param>
    /// <param name="value">The key value.</param>
    private void PurgeDeadHashIndexEntries(HashIndex hashIndex, object value)
    {
        var deadPositions = new List<long>();
        var engine = GetOrCreateStorageEngine();
        foreach (var position in hashIndex.LookupPositions(value).Where(position =>
                     position < 0 || IsPendingTombstone(position) || engine.Read(Name, position) == null))
        {
            deadPositions.Add(position);
        }

        if (deadPositions.Count == 0)
        {
            return;
        }

        var keys = new object?[deadPositions.Count];
        Array.Fill(keys, value);
        hashIndex.RemoveBatchKeys(keys, [.. deadPositions]);
    }

    /// <summary>
    /// Adds <paramref name="row"/> to every hash index at <paramref name="position"/>, first dropping the dead entries a
    /// unique index may still hold for the row's key (see <see cref="PurgeDeadHashIndexEntries"/>).
    /// </summary>
    /// <param name="row">The inserted row.</param>
    /// <param name="position">The row's storage position.</param>
    private void AddRowToHashIndexes(Dictionary<string, object> row, long position)
    {
        foreach (var (indexedColumn, hashIndex) in this.hashIndexes)
        {
            if (row.TryGetValue(indexedColumn, out var indexedValue) && indexedValue is not null and not DBNull &&
                this.registeredIndexes.TryGetValue(indexedColumn, out var indexMetadata) && indexMetadata.IsUnique &&
                hashIndex.ContainsKey(indexedValue) && !HashIndexHoldsLiveRow(hashIndex, indexedValue))
            {
                // Deferred DELETE kept the deleted row's entry in a unique index: drop the dead positions so the key can
                // be claimed again (INSERT OR REPLACE, or a DELETE and an INSERT of one key in one transaction).
                PurgeDeadHashIndexEntries(hashIndex, indexedValue);
            }

            hashIndex.Add(row, position);
        }
    }

    /// <summary>
    /// Finds rows matching a value in the specified indexed column, bypassing SQL parsing.
    /// Uses hash index for O(1) lookup + storage reads.
    /// Requires a hash index on the column (call CreateHashIndex first).
    /// </summary>
    /// <param name="column">The indexed column name.</param>
    /// <param name="value">The value to search for.</param>
    /// <returns>Matching rows, or empty list if no index or no matches.</returns>
    public List<Dictionary<string, object>> FindByIndex(string column, object value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        ArgumentNullException.ThrowIfNull(value);

        var results = new List<Dictionary<string, object>>();

        if (!this.registeredIndexes.ContainsKey(column))
        {
            // Spec 019 T013 (#1126): the automatic PK hash index is gone; FindByIndex on the primary-key
            // column keeps its result contract by reading the authoritative PK B-tree instead. An explicit
            // CREATE INDEX on the PK column is registered and takes the normal hash-index path below.
            if (this.PrimaryKeyIndex >= 0 &&
                this.PrimaryKeyIndex < this.Columns.Count &&
                string.Equals(column, this.Columns[this.PrimaryKeyIndex], StringComparison.OrdinalIgnoreCase))
            {
                var pkRow = this.FindByPrimaryKey(value);
                if (pkRow is not null)
                {
                    this.RecordPrimaryKeySeek(1);
                    this.RecordIndexRowRead();
                    results.Add(pkRow);
                }
            }

            return results;
        }

        EnsureIndexLoaded(column);

        if (!this.hashIndexes.TryGetValue(column, out var hashIndex))
            return results;

        var colIdx = this.Columns.IndexOf(column);
        if (colIdx < 0)
            return results;

        var engine = GetOrCreateStorageEngine();
        var key = ParseValueForHashLookup(value.ToString() ?? string.Empty, this.ColumnTypes[colIdx]);

        if (key is null)
            return results;

        var positions = hashIndex.LookupPositions(key);
        this.RecordIndexSeek(column, positions.Count);
        foreach (var pos in positions)
        {
            if (IsPendingTombstone(pos))
            {
                continue; // deleted in the open transaction: its marker is applied at commit
            }

            this.RecordIndexRowRead();
            var data = engine.Read(Name, pos);
            if (data != null)
            {
                var row = DeserializeRow(data);
                if (row != null)
                    results.Add(row);
            }
        }

        return results;
    }

    /// <summary>
    /// Spec 019 T034: converts a simple primary-key equality value into the exact string key the PK B-tree
    /// stores, and reports whether a B-tree miss is authoritative. SQLite-affinity literals that need the
    /// full predicate (for example <c>id = '1.0'</c> or <c>id = 'abc'</c> on INTEGER) return false so the
    /// legacy evaluator keeps its answer. PageBased keeps the legacy scan fallback because its legacy
    /// relocation paths are historically allowed to leave an index entry stale.
    /// </summary>
    /// <param name="value">The value half of <c>pk = value</c> (parameter or unquoted literal).</param>
    /// <param name="indexKey">The string key stored in the PK B-tree.</param>
    /// <param name="authoritativeMiss">Whether not finding a live row at this key is conclusive.</param>
    /// <returns>True when the key can be searched in the PK B-tree.</returns>
    private bool TryResolvePrimaryKeyLookupKey(object value, out string indexKey, out bool authoritativeMiss)
    {
        indexKey = string.Empty;
        authoritativeMiss = false;
        if (this.PrimaryKeyIndex < 0 || this.PrimaryKeyIndex >= this.ColumnTypes.Count)
        {
            return false;
        }

        var type = this.ColumnTypes[this.PrimaryKeyIndex];
        if (type == DataType.String)
        {
            var collation = this.PrimaryKeyIndex < this.ColumnCollations.Count
                ? this.ColumnCollations[this.PrimaryKeyIndex]
                : CollationType.Binary;
            if (collation != CollationType.Binary)
            {
                return false; // collation-aware lookup keeps the legacy route
            }

            indexKey = value.ToString() ?? string.Empty;
            authoritativeMiss = this.StorageMode != StorageMode.PageBased;
            return true;
        }

        if (type is DataType.Integer or DataType.Long or DataType.Real or DataType.Boolean)
        {
            // A parameter already carrying the value type that populates the PK B-tree prints exactly like
            // that row value, so no re-parse and no second key string are needed on the hot path
            // (ReadPathAllocationTests' point-read ceiling counts every byte). Cross-type values (for
            // example bool against an INTEGER column) still take the affinity conversion below.
            bool directPrimitive =
                ((type is DataType.Integer or DataType.Long) && value is int or long) ||
                (type == DataType.Real && value is double or int or long) ||
                (type == DataType.Boolean && value is bool);
            if (directPrimitive)
            {
                indexKey = value.ToString() ?? string.Empty;
                authoritativeMiss = this.StorageMode != StorageMode.PageBased;
                return true;
            }

            if (!TryConvertSimpleWhereKey(value.ToString() ?? string.Empty, type, out var converted))
            {
                return false; // affinity-sensitive literal: the full predicate decides
            }

            indexKey = converted.ToString() ?? string.Empty;
            authoritativeMiss = this.StorageMode != StorageMode.PageBased;
            return true;
        }

        indexKey = value.ToString() ?? string.Empty;
        return indexKey.Length > 0;
    }

    /// <summary>
    /// B8: direct hash-index point lookup for the simple-SELECT fast path
    /// (<c>SELECT … FROM t WHERE indexed_col = @param|literal</c>). Bypasses the WHERE-string
    /// round trip (build a string → parse it again → re-detect the index route). Mirrors
    /// <c>SelectInternal</c>'s indexed path: read lock + <c>EnsureIndexLoaded</c> + binary
    /// collation only. Returns false when the caller must fall back to the full scan / WHERE
    /// machinery (no usable index on the column, or a non-binary collation).
    /// </summary>
    internal bool TrySelectIndexedPointLookup(
        string column, object value, out List<Dictionary<string, object>> results, bool includeInternalRowId = true)
    {
        results = [];

        // Primary-key point lookup (CRUD parity READ slice): the PK B-tree is authoritative for PK columns.
        // The legacy SelectInternal route for `WHERE pk = value` builds the predicate text, re-parses it,
        // probes the auto hash index, then the PK B-tree, and only a miss falls back to a full scan that
        // finds nothing. For a live row both indexes resolve the same current position; for a tombstoned or
        // missing key the result is an empty list either way (the B-tree lookup tolerates stale entries: a
        // null read). This branch mirrors that outcome directly from the B-tree and skips the text,
        // auto-hash-index machinery and the dedup/ordering wrappers the legacy chain pays per read.
        // Spec 019 T034: for a directly-convertible key on Columnar storage, a B-tree miss or tombstoned
        // slot is answered as empty here instead of making SelectInternal perform a full table scan.
        if (this.PrimaryKeyIndex >= 0 &&
            string.Equals(column, this.Columns[this.PrimaryKeyIndex], StringComparison.OrdinalIgnoreCase))
        {
            if (!TryResolvePrimaryKeyLookupKey(value, out var pkKey, out var authoritativeMiss))
            {
                return false; // collation-aware or affinity-sensitive lookup keeps the legacy route
            }

            var pkSearch = this.Index.Search(pkKey);
            if (!pkSearch.Found)
            {
                if (authoritativeMiss)
                {
                    return true; // results is already the empty list
                }

                return false; // PageBased/non-direct lookup: let the legacy chain answer
            }

            var pkEngine = GetOrCreateStorageEngine();
            this.RecordPrimaryKeySeek(1);
            this.RecordIndexRowRead();
            var pkData = pkEngine.Read(Name, pkSearch.Value);
            if (pkData == null)
            {
                if (authoritativeMiss)
                {
                    return true; // stale B-tree entry (tombstone / superseded slot) answered as empty
                }

                return false; // legacy decides
            }

            bool skipPkRowId = !includeInternalRowId && HasInternalRowId;
            var pkRow = DeserializeRow(pkData, includeInternalRowId: !skipPkRowId);
            if (pkRow == null)
            {
                if (authoritativeMiss)
                {
                    return true;
                }

                return false;
            }

            results.Add(pkRow);
            return true;
        }

        // Only hash indexes created explicitly via CREATE INDEX are trusted for a direct
        // point lookup. Auto-registered indexes (primary key / fixed-width layout) can be
        // stale or incomplete; those columns fall back to SelectInternal, which probes the
        // B-tree and full scan.
        if (!HasExplicitNamedIndex(column))
        {
            return false;
        }

        // Upgradeable read lock, matching SelectWithLock: the first index load inside
        // EnsureIndexLoaded upgrades to a write lock (a plain read lock would deadlock).
        this.rwLock.EnterUpgradeableReadLock();
        try
        {
            if (!this.registeredIndexes.ContainsKey(column))
            {
                return false;
            }

            EnsureIndexLoaded(column);
            if (!this.hashIndexes.TryGetValue(column, out var hashIndex))
            {
                return false;
            }

            var colIdx = this.Columns.IndexOf(column);
            if (colIdx < 0)
            {
                return false;
            }

            // The hash index is only used for binary collation (mirrors SelectInternal).
            var collation = colIdx < this.ColumnCollations.Count ? this.ColumnCollations[colIdx] : CollationType.Binary;
            if (collation != CollationType.Binary)
            {
                return false;
            }

            if (!TryConvertSimpleWhereKey(value?.ToString() ?? string.Empty, this.ColumnTypes[colIdx], out var key))
            {
                return false; // a literal that needs SQLite's affinity rules: the WHERE path owns the answer
            }

            var engine = GetOrCreateStorageEngine();
            var positions = hashIndex.LookupPositionsUnsafe(key);
            this.RecordIndexSeek(column, positions.Count);
            bool skipRowId = !includeInternalRowId && HasInternalRowId && positions.Count == 1;
            foreach (var pos in positions)
            {
                this.RecordIndexRowRead();
                var data = engine.Read(Name, pos);
                if (data != null)
                {
                    var row = DeserializeRow(data, includeInternalRowId: !skipRowId);
                    if (row != null)
                    {
                        results.Add(row);
                    }
                }
            }

            return true;
        }
        finally
        {
            this.rwLock.ExitUpgradeableReadLock();
        }
    }

    internal bool TryGetConflictingUniquePrimaryKey(
        Dictionary<string, object> row,
        List<string>? conflictTargetColumns,
        out object? conflictingPrimaryKey)
    {
        ArgumentNullException.ThrowIfNull(row);

        conflictingPrimaryKey = null;
        if (this.PrimaryKeyIndex < 0)
            return false;

        var primaryKeyColumn = this.Columns[this.PrimaryKeyIndex];
        row.TryGetValue(primaryKeyColumn, out var currentPrimaryKeyValue);
        var targetedColumns = conflictTargetColumns ?? [];
        bool restrictToTarget = targetedColumns.Count > 0;

        var uniqueColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var uniqueConstraint in this.UniqueConstraints)
        {
            if (uniqueConstraint.Count == 1)
            {
                var uniqueColumn = uniqueConstraint[0];
                if (!restrictToTarget || targetedColumns.Contains(uniqueColumn, StringComparer.OrdinalIgnoreCase))
                {
                    if (!row.TryGetValue(uniqueColumn, out var uniqueValue) || uniqueValue is null or DBNull)
                        continue;

                    uniqueColumns.Add(uniqueColumn);
                }
            }
        }

        this.rwLock.EnterReadLock();
        try
        {
            foreach (var (columnName, metadata) in this.registeredIndexes)
            {
                if (metadata.IsUnique &&
                    (!restrictToTarget || targetedColumns.Contains(columnName, StringComparer.OrdinalIgnoreCase)))
                {
                    uniqueColumns.Add(columnName);
                }
            }
        }
        finally
        {
            this.rwLock.ExitReadLock();
        }

        uniqueColumns.Remove(primaryKeyColumn);

        foreach (var uniqueColumn in uniqueColumns)
        {
            if (!row.TryGetValue(uniqueColumn, out var uniqueValue) || uniqueValue is null or DBNull)
                continue;

            var matches = FindByIndex(uniqueColumn, uniqueValue);
            foreach (var match in matches)
            {
                if (!TryResolveConflictingPrimaryKey(match, primaryKeyColumn, currentPrimaryKeyValue, out conflictingPrimaryKey))
                    continue;

                return true;
            }
        }

        // A composite UNIQUE constraint and a composite UNIQUE index are the same key to ON CONFLICT (issue #910).
        foreach (var uniqueConstraint in CompositeUniqueConstraints())
        {
            // The same columns in any order, as SQLite matches a target: ON CONFLICT (b, a) names UNIQUE (a, b).
            if (restrictToTarget &&
                (uniqueConstraint.Count != targetedColumns.Count ||
                 !uniqueConstraint.TrueForAll(column => targetedColumns.Contains(column, StringComparer.OrdinalIgnoreCase))))
                continue;

            if (!TryFindCompositeUniqueConflict(row, uniqueConstraint, primaryKeyColumn, currentPrimaryKeyValue, out conflictingPrimaryKey))
                continue;

            return true;
        }

        return false;
    }

    private bool TryFindCompositeUniqueConflict(
        Dictionary<string, object> row,
        List<string> uniqueConstraint,
        string primaryKeyColumn,
        object? currentPrimaryKeyValue,
        out object? conflictingPrimaryKey)
    {
        conflictingPrimaryKey = null;

        foreach (var constraintColumn in uniqueConstraint)
        {
            if (!row.TryGetValue(constraintColumn, out var value) || value is null or DBNull)
                return false;
        }

        var seedColumn = uniqueConstraint[0];
        var seedValue = row[seedColumn];
        var candidateRows = FindByIndex(seedColumn, seedValue);
        foreach (var candidateRow in candidateRows)
        {
            bool allColumnsMatch = true;
            foreach (var constraintColumn in uniqueConstraint)
            {
                candidateRow.TryGetValue(constraintColumn, out var existingValue);
                row.TryGetValue(constraintColumn, out var incomingValue);

                if (!SqlParser.AreValuesEqual(existingValue, incomingValue))
                {
                    allColumnsMatch = false;
                    break;
                }
            }

            if (!allColumnsMatch)
                continue;

            if (!TryResolveConflictingPrimaryKey(candidateRow, primaryKeyColumn, currentPrimaryKeyValue, out conflictingPrimaryKey))
                continue;

            return true;
        }

        return false;
    }

    private static bool TryResolveConflictingPrimaryKey(
        Dictionary<string, object> existingRow,
        string primaryKeyColumn,
        object? currentPrimaryKeyValue,
        out object? conflictingPrimaryKey)
    {
        conflictingPrimaryKey = null;

        if (!existingRow.TryGetValue(primaryKeyColumn, out var existingPrimaryKeyValue) || existingPrimaryKeyValue is null or DBNull)
            return false;

        if (currentPrimaryKeyValue is not null && currentPrimaryKeyValue is not DBNull)
        {
            var samePrimaryKey = string.Equals(
                existingPrimaryKeyValue.ToString(),
                currentPrimaryKeyValue.ToString(),
                StringComparison.OrdinalIgnoreCase);

            if (samePrimaryKey)
                return false;
        }

        conflictingPrimaryKey = existingPrimaryKeyValue;
        return true;
    }

    /// <summary>
    /// Updates a single row identified by primary key, bypassing SQL parsing entirely.
    /// Uses B-tree PK index for O(log n) lookup, then in-place or append update.
    /// </summary>
    /// <param name="key">The primary key value.</param>
    /// <param name="updates">The column updates to apply.</param>
    /// <returns>True if a row was found and updated, false otherwise.</returns>
    public bool UpdateByPrimaryKey(object key, Dictionary<string, object> updates)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(updates);

        if (this.isReadOnly)
            throw new ReadOnlyDatabaseException(ReadOnlyUpdateError);

        if (this.PrimaryKeyIndex < 0)
            return false;

        InvalidateVirtualRowIdCache();
        this.rwLock.EnterWriteLock();
        try
        {
            var engine = GetOrCreateStorageEngine();
            var pkStr = key.ToString() ?? string.Empty;
            var searchResult = this.Index.Search(pkStr);

            if (!searchResult.Found)
                return false;

            long storagePosition = searchResult.Value;
            var data = engine.Read(Name, storagePosition);
            if (data == null)
                return false;

            var row = DeserializeRow(data);
            if (row == null)
                return false;

            if (UpdateTouchesKeyColumns(updates))
            {
                ValidateKeyChanges([([row], updates)]);
            }

            // WP13: capture only what index maintenance needs instead of copying the whole row.
            Dictionary<string, object>? oldHashKeys = null;
            foreach (var kvp in this.hashIndexes) // NOSONAR:S3267 - deliberate: LINQ Select/Where would allocate per point-update on the hot path
            {
                if (row.TryGetValue(kvp.Key, out var oldVal))
                {
                    oldHashKeys ??= new Dictionary<string, object>();
                    oldHashKeys[kvp.Key] = oldVal;
                }
            }

            // Apply updates
            foreach (var update in updates)
            {
                row[update.Key] = update.Value;
            }

            // Computed columns follow the row as the update leaves it, as the single-file point update already did: an
            // upsert's DO UPDATE (which lands here) left them stale, and a value handed in for one is not kept.
            ApplyGeneratedColumns(row);

            // NOT NULL validation
            for (int i = 0; i < this.Columns.Count; i++)
            {
                if (i < this.IsNotNull.Count && this.IsNotNull[i] &&
                    (row[this.Columns[i]] == null || row[this.Columns[i]] == DBNull.Value))
                {
                    throw new InvalidOperationException($"Column '{this.Columns[i]}' cannot be NULL");
                }
            }

            // CHECK constraint validation
            for (int i = 0; i < this.Columns.Count; i++)
            {
                if (i < this.ColumnCheckExpressions.Count && this.ColumnCheckExpressions[i] is not null
                    && !TypeConverter.EvaluateCheckConstraint(this.ColumnCheckExpressions[i], row, this.ColumnTypes))
                {
                    throw new InvalidOperationException($"CHECK constraint violation for column '{this.Columns[i]}'");
                }
            }

            // Issue #957: a declared json column is TEXT whose value must be well-formed JSON.
            JsonColumnGuard.ValidateRow(this, row);

            // Serialize the updated row. When the table has no computed generated columns, try an
            // in-place patch of just the SET fields (Issue #6) so the columnar slot is overwritten
            // without a new version. A computed column that depends on a SET column must be re-encoded
            // in full, which the field patcher does not do, so such tables keep the full serialization.
            bool hasComputedColumns = GeneratedColumnEvaluator.AnyGenerated(this.GeneratedColumnExpressions);
            bool canPatchInPlace = !hasComputedColumns && StorageMode == StorageMode.Columnar;
            var updateSet = (UpdateSet)updates;
            var rowData = canPatchInPlace
                ? TryPatchOrSerializeRow(data, updateSet, row)
                : SerializeRowExact(row);

            // An update may change the key itself (ON CONFLICT … DO UPDATE SET id = …): the row is then filed under its
            // new key. It was filed under the old one, so the row could no longer be found and read as deleted.
            var newPkStr = row[this.Columns[this.PrimaryKeyIndex]]?.ToString() ?? string.Empty;
            bool keyChanged = !string.Equals(newPkStr, pkStr, StringComparison.Ordinal);

            if (StorageMode == StorageMode.Columnar)
            {
                // Issue #6: overwrite the existing slot when the patched record still fits (same stored
                // length), which keeps the PK/hash entries valid and avoids a stale version + a later
                // compaction pass. A record that changed size falls back to the append below.
                bool updatedInPlace = canPatchInPlace
                    && engine.TryUpdateInPlace(Name, storagePosition, rowData);

                long newPosition;
                if (updatedInPlace)
                {
                    newPosition = storagePosition;
                    if (keyChanged)
                    {
                        this.Index.Delete(pkStr);
                        this.Index.Insert(newPkStr, newPosition);
                    }
                }
                else
                {
                    if (keyChanged)
                    {
                        // The superseded version still carries the old key. A reopen reads every record, so without a
                        // tombstone the row came back under its old key beside the moved one (ON CONFLICT … DO UPDATE
                        // SET id = …). The delete core writes the tombstone and drops the old key; the hash entries move below.
                        var oldVersion = oldHashKeys is null
                            ? new Dictionary<string, object>(1)
                            : new Dictionary<string, object>(oldHashKeys);
                        oldVersion[this.Columns[this.PrimaryKeyIndex]] = key;
                        DeleteRecordsCore([(storagePosition, oldVersion)]);
                    }

                    newPosition = engine.Insert(Name, rowData);
                    this.Index.Insert(newPkStr, newPosition);
                }

                foreach (var kvp in this.hashIndexes)
                {
                    if (oldHashKeys != null && oldHashKeys.TryGetValue(kvp.Key, out var oldKey))
                    {
                        kvp.Value.Remove(oldKey, storagePosition);
                    }
                    kvp.Value.Add(row, newPosition);
                }
            }
            else
            {
                long newPosition = engine.Update(Name, storagePosition, rowData);

                if (newPosition != storagePosition)
                {
                    // Record was relocated to another page: re-point the PK index and
                    // rebuild hash indexes lazily.
                    RepointIndexesAfterRelocation(storagePosition, newPosition, pkStr, newPkStr);
                }
                else
                {
                    if (keyChanged)
                    {
                        this.Index.Delete(pkStr);
                        this.Index.Insert(newPkStr, storagePosition);
                    }

                    foreach (var kvp in this.hashIndexes)
                    {
                        if (oldHashKeys != null && oldHashKeys.TryGetValue(kvp.Key, out var oldKey))
                        {
                            kvp.Value.Remove(oldKey, storagePosition);
                        }
                        kvp.Value.Add(row, storagePosition);
                    }
                }
            }

            if (StorageMode == StorageMode.Columnar)
            {
                TryAutoCompact();
            }

            // Issue #963: the point update is durable, so a live vector index is told about the new row image.
            if (TouchesVectorIndexedColumn(updates))
            {
                NotifyVectorRowChanged(row);
            }

            return true;
        }
        finally
        {
            this.rwLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Deletes a single row identified by primary key, bypassing SQL parsing entirely.
    /// Uses B-tree PK index for O(log n) lookup, then direct storage delete.
    /// </summary>
    /// <param name="key">The primary key value.</param>
    /// <returns>True if a row was found and deleted, false otherwise.</returns>
    public bool DeleteByPrimaryKey(object key)
    {
        ArgumentNullException.ThrowIfNull(key);

        if (this.isReadOnly)
            throw new InvalidOperationException(ReadOnlyDeleteError);

        if (this.PrimaryKeyIndex < 0)
            return false;

        this.rwLock.EnterWriteLock();
        try
        {
            var engine = GetOrCreateStorageEngine();
            var pkStr = key.ToString() ?? string.Empty;
            var searchResult = this.Index.Search(pkStr);

            if (!searchResult.Found)
                return false;

            long storagePosition = searchResult.Value;

            // WP12: read the row only when loaded hash indexes need their indexed column
            // values. A PK delete without loaded hash indexes is key-only: no storage read.
            Dictionary<string, object> row;
            bool needsRow = false;
            foreach (var kvp in this.hashIndexes)
            {
                if (this.loadedIndexes.Contains(kvp.Key))
                {
                    needsRow = true;
                    break;
                }
            }

            if (needsRow)
            {
                var data = engine.Read(Name, storagePosition);
                var rowObj = data != null ? DeserializeRow(data) : null;
                row = rowObj ?? new Dictionary<string, object>(1) { [this.Columns[this.PrimaryKeyIndex]] = key };
            }
            else
            {
                // Key-only: only the primary-key value is needed for the PK B-tree cleanup.
                row = new Dictionary<string, object>(1) { [this.Columns[this.PrimaryKeyIndex]] = key };
            }

            // ✅ WP12: unified delete core - engine delete, PK and key-only hash index cleanup.
            DeleteRecordsCore(new List<(long storagePosition, Dictionary<string, object> row)> { (storagePosition, row) });
            return true;
        }
        finally
        {
            this.rwLock.ExitWriteLock();
        }
    }

    /// <summary>
 /// ✅ NEW: Inserts multiple rows from binary-encoded buffer (zero-allocation path).
 /// Uses StreamingRowEncoder format to avoid Dictionary materialization.
 /// Expected: 40-60% faster than InsertBatch() for large batches (10K+ rows).
 /// ✅ FIXED: Avoid double locking - decode rows inside lock, call internal methods directly.
 /// </summary>
 /// <param name="encodedData">Binary-encoded row data from StreamingRowEncoder.</param>
 /// <param name="rowCount">Number of rows encoded in the buffer.</param>
 /// <returns>Array of file positions where each row was written.</returns>
 [MethodImpl(MethodImplOptions.AggressiveOptimization)]
 public long[] InsertBatchFromBuffer(ReadOnlySpan<byte> encodedData, int rowCount)
 {
     ArgumentNullException.ThrowIfNull(this.storage);

     if (rowCount == 0) return [];
     if (this.isReadOnly) throw new InvalidOperationException(ReadOnlyInsertError);

     // ✅ FIX: Decode OUTSIDE the lock, then call optimized path which handles its own locking
     // Decode binary data to Dictionary rows using BinaryRowDecoder
     var decoder = new Optimizations.BinaryRowDecoder(this.Columns, this.ColumnTypes);
     var rows = decoder.DecodeRows(encodedData, rowCount);

     // ✅ FIX: Call InsertBatch which handles locking internally
     // InsertBatch already uses rwLock.EnterWriteLock(), no need for double-locking
     return InsertBatch(rows);
 }

    /// <summary>
    /// The next SQLite-style virtual rowid for this table: <c>max(__scdb_vrowid) + 1</c>, or 1 when no row has
    /// one yet. The hidden integer is persisted per row, so a reopen computes the same next value.
    /// </summary>
    internal long NextVirtualRowId()
    {
        if (_virtualRowIdMaxCache < 0)
        {
            long max = 0;
            var rows = SelectIncludingRowId(where: null, orderBy: null, asc: true, noEncrypt: false);
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].TryGetValue(Constants.PersistenceConstants.VirtualRowIdColumnName, out var value) &&
                    value is not null and not DBNull)
                {
                    max = Math.Max(max, Convert.ToInt64(value, CultureInfo.InvariantCulture));
                }
            }

            _virtualRowIdMaxCache = max;
        }

        return _virtualRowIdMaxCache + 1;
    }

    /// <summary>Records a virtual rowid written by an insert so the cached maximum stays exact (issue #850).</summary>
    private void ObserveVirtualRowId(object? value)
    {
        if (_virtualRowIdMaxCache >= 0 && value is not null and not DBNull &&
            long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out long id))
        {
            _virtualRowIdMaxCache = Math.Max(_virtualRowIdMaxCache, id);
        }
    }

    /// <summary>Forgets the cached virtual rowid maximum; the next allocation scans the table once (issue #850).</summary>
    internal void InvalidateVirtualRowIdCache()
    {
        _virtualRowIdMaxCache = -1;

        // Issue #957: a write that reaches here rewrote a row — an in-place UPDATE moves neither the row count nor the
        // append counters, so the JSON path indexes' own stamp cannot notice it; their buckets are dropped instead and
        // rebuilt from the rows on the next lookup.
        this.InvalidateJsonPathIndexes();
    }

    /// <summary>Whether a WHERE/ORDER fragment names the internal <c>_rowid</c> column.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MentionsInternalRowId(string? text) =>
        !string.IsNullOrEmpty(text) &&
        text.Contains(Constants.PersistenceConstants.InternalRowIdColumnName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Strips the internal <c>_rowid</c> column from result rows.
    /// Called after SELECT operations when <see cref="HasInternalRowId"/> is true,
    /// ensuring the auto-generated ULID primary key remains hidden from user-facing
    /// results (SQLite rowid pattern).
    /// </summary>
    /// <param name="results">The result rows to strip _rowid from. Modified in-place.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StripInternalRowId(List<Dictionary<string, object>> results)
    {
        for (int i = 0; i < results.Count; i++)
        {
            results[i].Remove(Constants.PersistenceConstants.InternalRowIdColumnName);
            results[i].Remove(Constants.PersistenceConstants.VirtualRowIdColumnName);
        }
    }
}
