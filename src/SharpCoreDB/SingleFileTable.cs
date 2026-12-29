// <copyright file="SingleFileTable.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Optimizations;
using SharpCoreDB.Services;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Hybrid;
using SharpCoreDB.Storage.Scdb;
using StorageModeHybrid = SharpCoreDB.Storage.Hybrid.StorageMode;using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Runtime.InteropServices;

/// <summary>
/// Table implementation for single-file storage.
/// Uses an in-memory cache with explicit flush to the storage provider.
/// ✅ CRITICAL FIX: Transaction-aware cache to support proper rollback semantics.
/// </summary>
/// <summary>The outcome of <see cref="SingleFileTable.MigrateHiddenRowIdColumns"/>.</summary>
internal readonly record struct SingleFileRowIdMigration(
    bool SchemaChanged,
    int UlidRowIdsBackfilled,
    int VirtualRowIdsBackfilled);

public sealed class SingleFileTable(string tableName, IStorageProvider storageProvider) : ITable, ITableSchemaApplicator, IColumnDefaultSource
{
    /// <summary>Leading WHERE keyword used when normalizing a WHERE condition for lookup.</summary>
    private const string WhereKeywordPrefix = "WHERE ";

    /// <summary>
    /// AOT-safe JSON options for the row cache: source-generated resolver plus the
    /// polymorphic object converter (issue #343 / single-file support under Native AOT).
    /// Produces the exact same JSON as the previous reflection-based serializer.
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            TypeInfoResolver = SingleFileTableJsonContext.Default,
        };
        options.Converters.Add(PolymorphicObjectConverter.Instance);
        return options;
    }

    private readonly IStorageProvider _storageProvider = storageProvider ?? throw new ArgumentNullException(nameof(storageProvider));
    private readonly DatabaseConfig? _config;
    private readonly Lock _tableLock = new();

    /// <inheritdoc />
    /// <remarks>
    /// Tables reopened from table-directory metadata (and renamed copies) are built without the
    /// <see cref="DatabaseConfig"/>, so the dialect falls back to the storage provider's options; the provider is the
    /// single place a single-file database's configuration survives a reopen.
    /// </remarks>
    public SqlDialectKind SqlDialect =>
        Services.DialectContext.Effective(
            _config?.SqlDialect
            ?? (_storageProvider as SingleFileStorageProvider)?.Options.DatabaseConfig?.SqlDialect
            ?? SqlDialectKind.Native);
    private readonly string _dataBlockName = BlockNames.Table(tableName, "data");
    private readonly string _overflowBlockName = BlockNames.Table(tableName, "overflow");
    private List<Dictionary<string, object>> _rowCache = [];
    private bool _cacheLoaded;
    private long _virtualRowIdMaxCache = -1;

    // Fixed-width record layout (out-of-line overflow): binary records in the data block with
    // variable-length values in the overflow block. The on-disk format is detected on load; the
    // config flag only selects the format for NEW tables and triggers JSON → binary migration.
    private bool _fixedWidthRecords;
    private FixedWidthRecordLayout? _fixedWidthLayout;

    /// <summary>
    /// Inline payload capacity for variable-length slots (plan §4b). Like the fixed-width flag above this is part of
    /// the *record layout*, and this class is the one a reopened table is built as
    /// (<c>DatabaseExtensions.LoadTables</c>), so it must be forwarded there too — otherwise a table written with an
    /// inline layout is read with 5-byte slots and an inline slot decodes as an arena offset.
    /// </summary>
    private int _fixedWidthInlineValueBytes;

    /// <summary>Sets the inline payload capacity and invalidates the cached layout, which depends on it.</summary>
    internal void SetFixedWidthInlineValueBytes(int inlineValueBytes)
    {
        _fixedWidthInlineValueBytes = Math.Max(0, inlineValueBytes);
        _fixedWidthLayout = null;
    }

    /// <summary>
    /// Exposes the capacity to <see cref="ITable"/> so the table directory can persist it into the metadata entry when
    /// the table is created (see <c>TableDirectoryManager.CreateTable</c>). Read-only deliberately: the value is part of
    /// the record layout, so it is set once, by the constructors or by the reopen path.
    /// </summary>
    int ITable.FixedWidthInlineValueBytes => _fixedWidthInlineValueBytes;
    private SingleFileOverflowArena? _overflowArena;

    // Issue A1: primary-key hash index for O(1) point lookups (FindByPrimaryKey /
    // SELECT … WHERE pk = value / UpdateByPrimaryKey / DeleteByPrimaryKey). Keyed by the ordinal
    // string form of the PK column value (the same comparison FindByPrimaryKey already used).
    // Maintained incrementally on every row mutation and rebuilt on cache load / rollback.
    private readonly Dictionary<string, List<Dictionary<string, object>>> _pkIndex = new(StringComparer.Ordinal);

    /// <summary>
    /// The tuple form of every row's modelled primary-key columns (see <see cref="GetTupleKey"/>), for the
    /// single-file uniqueness check. Empty while the file predates the key-modelled marker.
    /// </summary>
    private readonly HashSet<string> _pkTupleKeys = new(StringComparer.Ordinal);

    /// <summary>
    /// The unique column lists this table enforces beyond its primary key — its declared <c>UNIQUE</c> constraints and its
    /// declared <c>UNIQUE</c> indexes — each with the tuple keys currently present (see <see cref="GetTupleKey(Dictionary{string, object}, int[])"/>).
    /// <para>
    /// Directory storage enforces uniqueness with real index objects; single-file storage has none, so the definitions live
    /// on the table and every write path checks them here. NULLs are distinct, as in SQLite: a tuple with a NULL part yields
    /// no key and cannot collide.
    /// </para>
    /// </summary>
    private readonly Dictionary<string, UniqueKeySet> _uniqueKeySets = new(StringComparer.Ordinal);

    /// <summary>Whether <see cref="_uniqueKeySets"/> reflects the current schema; cleared whenever a definition changes.</summary>
    private bool _uniqueKeySetsBuilt;

    /// <summary>One enforced unique column list: its column ordinals, its SQLite-shaped name and its present tuple keys.</summary>
    /// <param name="columns">The column ordinals the list spans.</param>
    /// <param name="columnNames">The declared column names of the list.</param>
    /// <param name="displayName">The name SQLite reports in <c>UNIQUE constraint failed: …</c>.</param>
    /// <param name="filter">
    /// The predicate of a filtered unique index (issue #936), or <see langword="null"/> for a list that constrains every
    /// row. A filtered set holds the keys of the rows that satisfy the predicate only, so a write is gated by the same
    /// predicate before it looks at <see cref="Keys"/> — a row the predicate excludes is not in the index at all.
    /// </param>
    private sealed class UniqueKeySet(int[] columns, string[] columnNames, string displayName, string? filter)
    {
        /// <summary>Gets the column ordinals the list spans.</summary>
        internal int[] Columns { get; } = columns;

        /// <summary>Gets the declared column names of the list, for matching an <c>ON CONFLICT</c> target.</summary>
        internal string[] ColumnNames { get; } = columnNames;

        /// <summary>Gets the name SQLite reports in <c>UNIQUE constraint failed: …</c>.</summary>
        internal string DisplayName { get; } = displayName;

        /// <summary>Gets the predicate that decides which rows this list covers, or <see langword="null"/> for all rows.</summary>
        internal string? Filter { get; } = filter;

        /// <summary>Gets the tuple keys currently present, so a write is an O(1) membership test.</summary>
        internal HashSet<string> Keys { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Whether <paramref name="row"/> is covered by this list: every row for a plain list, only the rows the
        /// predicate selects for a filtered one (issue #936).
        /// </summary>
        /// <param name="table">The table, for its predicate evaluator.</param>
        /// <param name="row">The row to test.</param>
        /// <returns><see langword="true"/> when the list constrains <paramref name="row"/>.</returns>
        internal bool Covers(SingleFileTable table, Dictionary<string, object> row) =>
            this.Filter is null || table.MatchesPredicate(row, this.Filter);
    }

    // Comparison operators in precedence order for simple-condition fast-path parsing
    // (must match EvaluateSingleCondition's ordering: >= before >, etc.).
    private static readonly string[] SingleFileConditionOperators = [">=", "<=", "!=", "<>", "=", ">", "<"];

    private bool _isDirty;
    private long _nextId = 1;
    private long _identityStep = 1;
    private int _identityColumnIndex = -1;

    // ✅ Transaction-aware cache snapshot for rollback support
    private List<Dictionary<string, object>>? _transactionSnapshot;
    private bool _isInTransaction;

    /// <summary>
    /// Initializes a new instance of the <see cref="SingleFileTable"/> class from table metadata.
    /// </summary>
    /// <param name="tableName">Table name.</param>
    /// <param name="storageProvider">Storage provider.</param>
    /// <param name="metadata">Table metadata entry.</param>
    public SingleFileTable(string tableName, IStorageProvider storageProvider, TableMetadataEntry metadata)
        : this(tableName, storageProvider)
    {
        PrimaryKeyIndex = metadata.PrimaryKeyIndex;
        LoadSchemaFromProvider(tableName);
        // ✅ REMOVED: InitializeColumnMetadata() — LoadSchemaFromProvider now handles IsAuto/IsNotNull
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SingleFileTable"/> class with database configuration.
    /// The config is used for type-mapping behavior (e.g. <see cref="DatabaseConfig.UseSqliteIntegerAffinity"/>)
    /// when columns are added via ALTER TABLE in single-file mode.
    /// </summary>
    /// <param name="tableName">Table name.</param>
    /// <param name="storageProvider">Storage provider.</param>
    /// <param name="config">Optional database configuration.</param>
    public SingleFileTable(string tableName, IStorageProvider storageProvider, DatabaseConfig? config)
        : this(tableName, storageProvider)
    {
        _config = config;
        _fixedWidthRecords = config?.FixedWidthRecordLayout ?? false;
        _fixedWidthInlineValueBytes = config?.FixedWidthInlineValueBytes ?? 0;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SingleFileTable"/> class with schema definition.
    /// </summary>
    /// <param name="tableName">Table name.</param>
    /// <param name="columns">Column names.</param>
    /// <param name="columnTypes">Column data types.</param>
    /// <param name="storageProvider">Storage provider.</param>
    public SingleFileTable(string tableName, List<string> columns, List<DataType> columnTypes, IStorageProvider storageProvider)
        : this(tableName, storageProvider)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(columnTypes);

        Columns = columns;
        ColumnTypes = columnTypes;
        InitializeColumnMetadata();
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SingleFileTable"/> class with full schema definition
    /// including primary key, NOT NULL, and AUTOINCREMENT constraints.
    /// </summary>
    /// <param name="tableName">Table name.</param>
    /// <param name="columns">Column names.</param>
    /// <param name="columnTypes">Column data types.</param>
    /// <param name="primaryKeyIndex">Index of the primary key column (-1 if none).</param>
    /// <param name="isNotNull">NOT NULL constraint per column.</param>
    /// <param name="isAuto">AUTOINCREMENT flag per column.</param>
    /// <param name="storageProvider">Storage provider.</param>
    public SingleFileTable(string tableName, List<string> columns, List<DataType> columnTypes,
        int primaryKeyIndex, List<bool> isNotNull, List<bool> isAuto, IStorageProvider storageProvider)
        : this(tableName, storageProvider)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(columnTypes);

        Columns = columns;
        ColumnTypes = columnTypes;
        PrimaryKeyIndex = primaryKeyIndex;

        // Defaults first, then the declared constraints. Up to 2.1.4 InitializeColumnMetadata() ran after the copy and
        // reset NOT NULL and AUTOINCREMENT to false for the session that created the table.
        InitializeColumnMetadata();

        IsNotNull.Clear();
        IsNotNull.AddRange(isNotNull);
        IsAuto.Clear();
        IsAuto.AddRange(isAuto);
    }

    /// <inheritdoc />
    public string Name { get; set; } = tableName;

    /// <inheritdoc />
    public List<string> Columns { get; set; } = [];

    /// <inheritdoc />
    public List<DataType> ColumnTypes { get; set; } = [];

    /// <inheritdoc />
    public string DataFile { get; set; } = storageProvider.RootPath;

    /// <inheritdoc />
    /// <summary>
    /// Gets or sets the column indexes of the table's primary key — every key column, in declaration order.
    /// Single-file storage records all of them (plan 009 D1): a composite key is a UNIQUE constraint over
    /// the tuple, and <see cref="PrimaryKeyIndex"/> keeps the last key column as the storage key, exactly as
    /// it behaved before composite keys were modelled.
    /// </summary>
    public List<int> PrimaryKeyColumnIndexes { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether this table's key columns were written by a version that
    /// models them (the <see cref="ColumnDefinitionEntry.KeyModelledFlag"/> marker). Only then is single-file
    /// PRIMARY KEY uniqueness enforced: an old file's key columns were never recorded, so enforcing there
    /// could reject legitimate rows.
    /// </summary>
    public bool KeysModelled { get; set; }

    public int PrimaryKeyIndex { get; set; } = -1;

    /// <summary>
    /// Gets the ordinals of the table's key columns: every declared key column when the file models them, else
    /// the single storage key. This is the metadata contract of issue #546, so a client can discover a composite
    /// key in single-file mode instead of only seeing the last key column.
    /// </summary>
    public IReadOnlyList<int> PrimaryKeyOrdinals
    {
        get
        {
            if (PrimaryKeyColumnIndexes.Count > 0)
            {
                return PrimaryKeyColumnIndexes;
            }

            return PrimaryKeyIndex >= 0 ? [PrimaryKeyIndex] : [];
        }
    }

    /// <inheritdoc />
    public bool HasInternalRowId { get; set; }

    /// <inheritdoc />
    /// <remarks>Single-file tables store this for schema compatibility with the shared DDL path;
    /// the actual value does not affect storage engine behaviour.</remarks>
    public StorageModeHybrid StorageMode { get; set; } = StorageModeHybrid.Columnar;

    /// <inheritdoc />
    /// <remarks>Single-file tables do not use a standalone B-tree PK index;
    /// the setter is accepted but the value is unused at runtime.</remarks>
    public IIndex<string, long> Index { get; set; } = new NullIndex();

    /// <inheritdoc />
    public List<string?> DefaultExpressions { get; set; } = [];

    /// <inheritdoc />
    /// <remarks>
    /// Attached by the SQL parser, which is what created the vector index in the first place: every row this table makes
    /// durable is reported to it, so an optimised query answers the table as it is now (issue #963).
    /// </remarks>
    public IVectorQueryOptimizer? VectorQueryOptimizer { get; set; }

    /// <inheritdoc />
    public string? CreateSql { get; set; }

    /// <summary>The cached vector-indexed column names, or <see langword="null"/> when they must be read again.</summary>
    private string[]? _vectorIndexColumnCache;

    /// <summary>
    /// The columns this table declared a vector index on (issue #963) — cached, and invalidated when the definitions
    /// change, so a table without a vector index pays one null check per write.
    /// </summary>
    /// <returns>The indexed column names; empty when the table declares no vector index.</returns>
    private string[] VectorIndexColumns() =>
        _vectorIndexColumnCache ??=
            VectorRowChangeNotifier.VectorIndexColumns(this._indexDefinitions);

    /// <summary>Reports a row this table just made durable to the live vector index (issue #963).</summary>
    /// <param name="row">The row as it now stands.</param>
    private void NotifyVectorRowChanged(Dictionary<string, object> row) =>
        VectorRowChangeNotifier.RowChanged(VectorQueryOptimizer, this, VectorIndexColumns(), row);

    /// <summary>Reports a row this table just deleted to the live vector index (issue #963).</summary>
    /// <param name="row">The deleted row as it was before the delete.</param>
    private void NotifyVectorRowRemoved(Dictionary<string, object> row) =>
        VectorRowChangeNotifier.RowRemoved(VectorQueryOptimizer, this, VectorIndexColumns(), row);

    /// <summary>
    /// Whether a statement's SET list moves a vector-indexed column (issue #963): an update that leaves every indexed
    /// vector alone needs no notification.
    /// </summary>
    /// <param name="updates">The statement's assignments.</param>
    /// <returns><see langword="true"/> when at least one vector-indexed column is assigned.</returns>
    private bool TouchesVectorIndexedColumn(IDictionary<string, object> updates) =>
        VectorRowChangeNotifier.Touches(VectorIndexColumns(), updates);

    /// <summary>
    /// Whether one assigned column is vector-indexed (issue #963) — the single-column form, for a computed column and a
    /// one-column batch update.
    /// </summary>
    /// <param name="columnName">The column the statement assigns.</param>
    /// <returns><see langword="true"/> when that column carries a declared vector index.</returns>
    private bool TouchesVectorIndexedColumn(string columnName)
    {
        string[] columns = VectorIndexColumns();
        for (int i = 0; i < columns.Length; i++)
        {
            if (string.Equals(columns[i], columnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public string? GetDeclaredColumnType(string columnName) => SqlPragma.DeclaredTypeOrNull(this, columnName);

    /// <inheritdoc />
    public List<string?> ColumnCheckExpressions { get; set; } = [];

    /// <summary>
    /// Gets or sets the computed-column expressions per column (null = plain column) for
    /// <c>GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]</c>; persisted in the catalog's
    /// <c>TableGeneratedColumns</c> entry so a reopen recomputes the same values (issue #789, item D2).
    /// </summary>
    public List<string?> GeneratedColumnExpressions { get; set; } = [];

    /// <summary>
    /// Gets or sets the per-column generation kinds (issue #874; see <see cref="DataStructures.ColumnGenerationKind"/>):
    /// the storage keyword of a computed column and the generation of an identity column. Persisted in the catalog's
    /// <c>TableColumnGenerationKinds</c> entry, because the table directory has no slot for it.
    /// </summary>
    public List<string?> ColumnGenerationKinds { get; set; } = [];

    /// <inheritdoc />
    public List<string> TableCheckConstraints { get; set; } = [];

    /// <summary>
    /// Gets or sets the declared names of the table-level CHECK constraints, parallel to
    /// <see cref="TableCheckConstraints"/> (a <see langword="null"/> entry is an unnamed constraint). Persisted in the
    /// catalog's <c>sys:catalog</c> block beside the expressions, so <c>DROP CONSTRAINT name</c> survives a reopen.
    /// </summary>
    public List<string?> TableCheckConstraintNames { get; set; } = [];

    /// <summary>
    /// Gets or sets the names a <c>CONSTRAINT name</c> prefix declares for the PRIMARY KEY, UNIQUE and FOREIGN KEY
    /// constraints, keyed by <c>PRIMARY_KEY</c>, <c>UNIQUE:a,b</c> or <c>FOREIGN_KEY:a,b</c> (issue #874). A constraint
    /// without an entry is reported under its deterministic name. Persisted with the table, and empty for a table
    /// written before the names were kept; the keys compare case-insensitively whatever map is assigned.
    /// </summary>
    public Dictionary<string, string> DeclaredConstraintNames
    {
        get;
        set => field = value is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(value, StringComparer.OrdinalIgnoreCase);
    } = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public List<bool> IsAuto { get; set; } = [];

    /// <summary>Gets or sets the identity/auto-increment seed per column.</summary>
    public List<long> AutoIncrementSeeds { get; set; } = [];

    /// <summary>Gets or sets the identity/auto-increment step per column.</summary>
    public List<long> AutoIncrementSteps { get; set; } = [];

    /// <summary>Applies persisted identity seed/step options and seeds the single-file generator.</summary>
    internal void ApplyIdentityOptions(IReadOnlyList<long>? seeds, IReadOnlyList<long>? steps)
    {
        AutoIncrementSeeds = seeds is null ? [] : [.. seeds];
        AutoIncrementSteps = steps is null ? [] : [.. steps];
        _identityColumnIndex = -1;
        for (int i = 0; i < IsAuto.Count; i++)
        {
            if (IsAuto[i])
            {
                _identityColumnIndex = i;
                break;
            }
        }

        if (_identityColumnIndex < 0)
        {
            return;
        }

        long seed = _identityColumnIndex < AutoIncrementSeeds.Count ? AutoIncrementSeeds[_identityColumnIndex] : 1;
        _identityStep = _identityColumnIndex < AutoIncrementSteps.Count ? AutoIncrementSteps[_identityColumnIndex] : 1;
        _nextId = seed;
    }

    /// <inheritdoc />
    public List<bool> IsNotNull { get; set; } = [];

    /// <inheritdoc />
    public List<object?> DefaultValues { get; set; } = [];

    /// <inheritdoc />
    public List<ForeignKeyConstraint> ForeignKeys { get; set; } = [];

    /// <inheritdoc />
    public List<List<string>> UniqueConstraints { get; set; } = [];

    /// <inheritdoc />
    public List<CollationType> ColumnCollations { get; set; } = [];

    /// <inheritdoc />
    public List<string?> ColumnLocaleNames { get; set; } = [];

    /// <summary>
    /// Gets or sets whether changes are automatically flushed to disk after each operation.
    /// </summary>
    public bool AutoFlush { get; set; } = true;

    /// <inheritdoc />
    public void Insert(Dictionary<string, object> row)
    {
        ArgumentNullException.ThrowIfNull(row);
        EnsureCacheLoaded();

        lock (_tableLock)
        {
            ApplyDefaults(row);
            ValidateNotNull(row, rowIndex: null);
            ValidateCheckConstraints(row);
            EnforceTupleUniqueness(row);
            EnforceUniqueKeySets(row);
            _rowCache.Add(row);
            ObserveVirtualRowId(row);
            IndexRow(row);
            _isDirty = true;
        }

        // ✅ CRITICAL FIX: Only flush if not in transaction
        if (AutoFlush && !_isInTransaction)
        {
            FlushCache();
        }

        // Issue #963: the row is durable, so a live vector index is told about it (best effort, and a no-op for a table
        // with no vector index).
        NotifyVectorRowChanged(row);
    }

    /// <inheritdoc />
    public long[] InsertBatch(List<Dictionary<string, object>> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0) return [];

        EnsureCacheLoaded();
        var positions = new long[rows.Count];

        lock (_tableLock)
        {
            // Every row is checked before any is cached, so a NOT NULL or duplicate-key violation leaves no
            // part of the batch behind. The duplicate check covers both the rows already held and the rows
            // of this statement (a key repeated inside it must fail too).
            HashSet<string>? batchKeys = KeysModelled && PrimaryKeyColumnIndexes.Count > 0
                ? new HashSet<string>(StringComparer.Ordinal)
                : null;
            AssignVirtualRowIds(rows);
            for (int i = 0; i < rows.Count; i++)
            {
                ApplyDefaults(rows[i]);
                ValidateNotNull(rows[i], rowIndex: i);
                ValidateCheckConstraints(rows[i]);

                if (batchKeys is not null)
                {
                    var tupleKey = GetTupleKey(rows[i]);
                    if (tupleKey is not null && (_pkTupleKeys.Contains(tupleKey) || !batchKeys.Add(tupleKey)))
                    {
                        var columns = string.Join(", ", PrimaryKeyColumnIndexes.Select(c => $"{Name}.{Columns[c]}"));
                        throw new InvalidOperationException($"UNIQUE constraint failed: {columns}");
                    }
                }
            }

            // The same pre-pass for the declared unique column lists, including a duplicate inside this statement.
            EnforceUniqueKeySetsForBatch(rows);

            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                _rowCache.Add(row);
                ObserveVirtualRowId(row);
                IndexRow(row);
                positions[i] = _rowCache.Count - 1;
            }

            _isDirty = true;
        }

        // ✅ CRITICAL FIX: Only flush if not in transaction
        if (AutoFlush && !_isInTransaction)
        {
            FlushCache();
        }

        // Issue #963: the rows are durable, so a live vector index is told about each of them.
        if (VectorQueryOptimizer is not null && VectorIndexColumns().Length > 0)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                NotifyVectorRowChanged(rows[i]);
            }
        }

        return positions;
    }

    /// <inheritdoc />
    public long[] InsertBatchFromBuffer(ReadOnlySpan<byte> encodedData, int rowCount)
    {
        if (rowCount < 0) throw new ArgumentOutOfRangeException(nameof(rowCount));
        if (rowCount == 0) return [];
        if (encodedData.IsEmpty) throw new ArgumentException("Encoded data buffer is empty", nameof(encodedData));

        var decoder = new BinaryRowDecoder(Columns, ColumnTypes);
        var rows = decoder.DecodeRows(encodedData, rowCount);
        return InsertBatch(rows);
    }

    /// <inheritdoc />
    public List<Dictionary<string, object>> Select(string? where = null, string? orderBy = null, bool asc = true)
        => Select(where, orderBy, asc, noEncrypt: false);

    /// <inheritdoc />
    public List<Dictionary<string, object>> Select(string? where, string? orderBy, bool asc, bool noEncrypt)
        => SelectCore(where, orderBy, asc, stripHidden: true);

    /// <summary>
    /// Selects rows including the hidden internal storage columns (<c>_rowid</c> and, in
    /// <see cref="SqliteRowIdMode.VirtualInteger"/> mode, <c>__scdb_vrowid</c>). Used only when the SQL
    /// statement explicitly names one of those columns.
    /// </summary>
    /// <param name="where">Optional WHERE clause.</param>
    /// <param name="orderBy">Optional ORDER BY column.</param>
    /// <param name="asc">Whether to order ascending.</param>
    /// <param name="noEncrypt">If true, bypasses encryption for this query.</param>
    /// <returns>The matching rows including hidden columns.</returns>
    public List<Dictionary<string, object>> SelectIncludingRowId(string? where, string? orderBy, bool asc, bool noEncrypt)
        => SelectCore(where, orderBy, asc, stripHidden: false);

    private List<Dictionary<string, object>> SelectCore(string? where, string? orderBy, bool asc, bool stripHidden)
    {
        EnsureCacheLoaded();

        lock (_tableLock)
        {
            // Issue A1 fast path: an exact `pk = value` equality resolves through the primary-key
            // hash index (O(1)) instead of a full cache scan. Candidates are still verified with
            // the full predicate so semantics are identical to the scan path.
            if (TryGetPkLookupResults(where, orderBy, asc, out var pkResults))
            {
                if (stripHidden)
                {
                    StripHiddenColumns(pkResults);
                }

                return pkResults;
            }

            // PERF: evaluate WHERE/ORDER BY against the cached rows (read-only) and
            // materialize (defensive-copy) only the surviving rows. Previously every
            // row was copied up-front, so a point lookup on a large cache copied the
            // whole table before filtering (O(N) dictionary allocations per query).
            IEnumerable<Dictionary<string, object>> source = ApplyCondition(_rowCache, where);

            if (!string.IsNullOrWhiteSpace(orderBy))
            {
                source = ApplyOrderBy(source, orderBy, asc);
            }

            var rows = source.Select(row => new Dictionary<string, object>(row)).ToList();
            if (stripHidden)
            {
                StripHiddenColumns(rows);
            }

            return rows;
        }
    }

    /// <summary>
    /// Gives every row of a batch its virtual SQLite rowid (<c>max + 1</c>, consecutive within the batch).
    /// </summary>
    private void AssignVirtualRowIds(List<Dictionary<string, object>> rows)
    {
        string? virtualRowIdColumn = Columns.Find(Constants.PersistenceConstants.IsVirtualRowIdColumnName);
        if (virtualRowIdColumn is null)
        {
            return;
        }

        long nextVirtualRowId = NextVirtualRowId();
        for (int i = 0; i < rows.Count; i++)
        {
            if (!rows[i].TryGetValue(virtualRowIdColumn, out var rowVirtual) || rowVirtual is null or DBNull)
            {
                rows[i][virtualRowIdColumn] = nextVirtualRowId++;
            }
        }
    }

    /// <summary>Removes the hidden storage columns from result rows for <c>SELECT *</c>.</summary>
    private void StripHiddenColumns(List<Dictionary<string, object>> rows)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            if (HasInternalRowId)
            {
                rows[i].Remove(Constants.PersistenceConstants.InternalRowIdColumnName);
            }

            rows[i].Remove(Constants.PersistenceConstants.VirtualRowIdColumnName);
        }
    }

    private bool TryGetPkLookupResults(string? where, string? orderBy, bool asc, out List<Dictionary<string, object>> results)
    {
        results = [];
        var condition = NormalizeWhereCondition(where);

        if (!IsPkIndexLookupSafe() || !TryParsePkEquality(condition, out var pkValue) || pkValue is null)
        {
            return false;
        }

        results = _pkIndex.TryGetValue(pkValue, out var candidates)
            ? candidates.Where(row => EvaluateCondition(row, condition))
                        .Select(row => new Dictionary<string, object>(row)).ToList()
            : [];

        if (!string.IsNullOrWhiteSpace(orderBy))
        {
            var comparer = GetOrderComparer(orderBy);
            results = asc
                ? [.. results.OrderBy(row => GetOrderKey(row, orderBy), comparer)]
                : [.. results.OrderByDescending(row => GetOrderKey(row, orderBy), comparer)];
        }

        return true;
    }

    private static string? NormalizeWhereCondition(string? where)
    {
        // Strip leading WHERE keyword if present
        var condition = where?.Trim();
        if (condition is not null && condition.StartsWith(WhereKeywordPrefix, StringComparison.OrdinalIgnoreCase))
        {
            condition = condition[6..].Trim();
        }

        return condition;
    }

    private IEnumerable<Dictionary<string, object>> ApplyCondition(
        IEnumerable<Dictionary<string, object>> rows, string? where)
    {
        var condition = NormalizeWhereCondition(where);
        if (string.IsNullOrWhiteSpace(condition))
        {
            return rows;
        }

        // Fast path: a simple "col op value" condition is parsed ONCE and
        // evaluated per row without per-row regex/IN/AND/OR parsing. A column that declares a non-binary
        // collation keeps the condition off it: the compiled predicate compares ordinally, so a NOCASE
        // column would miss the case-insensitive matches the declared collation promises.
        var fastPredicate = ConditionTouchesNonBinaryCollation(condition)
            ? null
            : TryCreateSimpleConditionPredicate(condition);
        return fastPredicate is not null
            ? rows.Where(fastPredicate)
            : rows.Where(row => EvaluateCondition(row, condition));
    }

    private IEnumerable<Dictionary<string, object>> ApplyOrderBy(
        IEnumerable<Dictionary<string, object>> rows, string orderBy, bool asc)
    {
        var comparer = GetOrderComparer(orderBy);
        return asc
            ? rows.OrderBy(row => GetOrderKey(row, orderBy), comparer)
            : rows.OrderByDescending(row => GetOrderKey(row, orderBy), comparer);
    }

    /// <summary>
    /// The comparer an ORDER BY on <paramref name="column"/> uses: the column's declared collation for text
    /// (single-file mode now persists it), NULLs first — the order SQLite sorts them in for both directions.
    /// </summary>
    /// <param name="column">The ORDER BY column.</param>
    /// <returns>The comparer for the row keys.</returns>
    private IComparer<object?> GetOrderComparer(string column) =>
        Comparer<object?>.Create((a, b) => CompareOrderKeys(a, b, column));

    /// <summary>Compares two ORDER BY keys, honouring the column's collation for text and NULLs-first.</summary>
    private int CompareOrderKeys(object? a, object? b, string column)
    {
        bool aNull = a is null or DBNull;
        bool bNull = b is null or DBNull;
        if (aNull && bNull)
        {
            return 0;
        }

        if (aNull || bNull)
        {
            return aNull ? -1 : 1;
        }

        if (a is string first && b is string second)
        {
            return CompareText(first, second, CollationForColumn(column));
        }

        return Comparer<object>.Default.Compare(a, b);
    }

    private static object? GetOrderKey(Dictionary<string, object> row, string orderBy)
        => row.TryGetValue(orderBy, out var value) ? value : null;

    /// <inheritdoc />
    public void Update(string? where, Dictionary<string, object> updates) => UpdateAffectedCount(where, updates);

    /// <summary>
    /// True when an UPDATE sets a key column: the storage key (always) or — when the file models its keys —
    /// any composite key column. Both the PK index and the tuple set have to follow such an update.
    /// </summary>
    private bool UpdatesTouchKeyColumn(Dictionary<string, object> updates) =>
        UpdatesTouchKeyColumn((IEnumerable<string>)updates.Keys);

    /// <summary>
    /// True when any of the update's column names is a key column: the storage key always, and — when the
    /// file models its keys — any composite key column. Both the PK index and the tuple set have to follow.
    /// </summary>
    private bool UpdatesTouchKeyColumn(IEnumerable<string> columnNames)
    {
        if (PrimaryKeyIndex < 0)
        {
            return false;
        }

        foreach (var column in columnNames)
        {
            if (string.Equals(column, Columns[PrimaryKeyIndex], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (KeysModelled &&
                PrimaryKeyColumnIndexes.Any(i => string.Equals(column, Columns[i], StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public int UpdateAffectedCount(string? where, Dictionary<string, object> updates) // NOSONAR:S3776 - single-pass single-file UPDATE with PK/hash/scan resolution + change bookkeeping; the SQL row store shares this path
    {
        ArgumentNullException.ThrowIfNull(updates);
        EnsureCacheLoaded();

        // Strip leading WHERE keyword if present
        var condition = where?.Trim();
        if (condition is not null && condition.StartsWith(WhereKeywordPrefix, StringComparison.OrdinalIgnoreCase))
        {
            condition = condition[6..].Trim();
        }

        return UpdateMatching(
            string.IsNullOrWhiteSpace(condition) ? static _ => true : row => EvaluateCondition(row, condition),
            updates);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Issue #674, step 2: the predicate form a parameterised UPDATE uses (the AST evaluator resolves the parameters, so
    /// no WHERE text exists). The same two-phase match/apply path as the WHERE-text overload.
    /// </remarks>
    public int UpdateAffectedCount(Func<Dictionary<string, object>, bool> rowPredicate, Dictionary<string, object> updates)
    {
        ArgumentNullException.ThrowIfNull(rowPredicate);
        ArgumentNullException.ThrowIfNull(updates);
        EnsureCacheLoaded();

        return UpdateMatching(rowPredicate, updates);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Issue #941: the row-limited UPDATE a T-SQL <c>UPDATE TOP (n)</c> is rewritten to — the same two-phase match and
    /// apply over the first <paramref name="rowLimit"/> matched rows.
    /// </remarks>
    public int UpdateAffectedCount(string? where, Dictionary<string, object> updates, int? rowLimit)
    {
        ArgumentNullException.ThrowIfNull(updates);
        if (rowLimit is null)
        {
            return UpdateAffectedCount(where, updates);
        }

        EnsureCacheLoaded();
        var condition = where?.Trim();
        if (condition is not null && condition.StartsWith(WhereKeywordPrefix, StringComparison.OrdinalIgnoreCase))
        {
            condition = condition[6..].Trim();
        }

        return UpdateMatching(
            string.IsNullOrWhiteSpace(condition) ? static _ => true : row => EvaluateCondition(row, condition),
            updates,
            rowLimit);
    }

    /// <inheritdoc />
    public int UpdateAffectedCount(Func<Dictionary<string, object>, bool> rowPredicate, Dictionary<string, object> updates, int? rowLimit)
    {
        ArgumentNullException.ThrowIfNull(rowPredicate);
        ArgumentNullException.ThrowIfNull(updates);
        if (rowLimit is null)
        {
            return UpdateAffectedCount(rowPredicate, updates);
        }

        EnsureCacheLoaded();
        return UpdateMatching(rowPredicate, updates, rowLimit);
    }

    /// <summary>
    /// Matches the cached rows with a predicate and applies <paramref name="updates"/> to them in two phases — every
    /// NOT NULL and key-move check runs before the first row is written, as SQLite's statement atomicity requires.
    /// </summary>
    /// <param name="rowPredicate">The predicate a row must satisfy.</param>
    /// <param name="updates">The column updates to apply.</param>
    /// <returns>The number of affected rows.</returns>
    private int UpdateMatching(Func<Dictionary<string, object>, bool> rowPredicate, Dictionary<string, object> updates, int? rowLimit = null)
    {
        bool updatesTouchPk = UpdatesTouchKeyColumn(updates);

        // SQLite raises NOT NULL only for a row the UPDATE actually changes, so it is checked at the first match,
        // before anything is written.
        var notNullViolation = FindNotNullViolation(updates);

        int affected;
        List<(Dictionary<string, object> Row, Dictionary<string, object> Values)>? matched = null;
        lock (_tableLock)
        {
            // Two phases, as SQLite's statement atomicity requires: every NOT NULL and key-move check runs
            // before the first row is written, so a rejected UPDATE leaves the table exactly as it was.
            matched = new List<(Dictionary<string, object> Row, Dictionary<string, object> Values)>();
            foreach (var row in _rowCache.Where(row => rowPredicate(row)))
            {
                // A row-limited UPDATE (T-SQL UPDATE TOP (n), issue #941) stops at its count.
                if (rowLimit is { } limit && matched.Count >= limit)
                {
                    break;
                }

                if (notNullViolation is not null)
                {
                    throw new InvalidOperationException($"Column '{notNullViolation}' cannot be NULL");
                }

                matched.Add((row, updates));
            }

            affected = ApplyMatchedUpdates(matched, updatesTouchPk);
        }

        // ✅ CRITICAL FIX: Only flush if not in transaction
        if (AutoFlush && _isDirty && !_isInTransaction)
        {
            FlushCache();
        }

        // Issue #963: the new row images are durable now, so a live vector index is told about them — an update that
        // leaves every indexed vector alone leaves the index right as it is.
        if (TouchesVectorIndexedColumn(updates) && matched is not null)
        {
            for (int i = 0; i < matched.Count; i++)
            {
                NotifyVectorRowChanged(matched[i].Row);
            }
        }

        return affected;
    }

    /// <inheritdoc />
    public int UpdateAffectedCount(
        string? where,
        Dictionary<string, object> updates,
        IReadOnlyList<KeyValuePair<string, Func<Dictionary<string, object>, object?>>> computed)
    {
        ArgumentNullException.ThrowIfNull(updates);
        ArgumentNullException.ThrowIfNull(computed);
        if (computed.Count == 0)
        {
            return UpdateAffectedCount(where, updates);
        }

        var condition = where?.Trim();
        if (condition is not null && condition.StartsWith(WhereKeywordPrefix, StringComparison.OrdinalIgnoreCase))
        {
            condition = condition[6..].Trim();
        }

        return UpdateComputed(
            string.IsNullOrWhiteSpace(condition) ? static _ => true : row => EvaluateCondition(row, condition),
            updates,
            computed);
    }

    /// <inheritdoc />
    public int UpdateAffectedCount(
        Func<Dictionary<string, object>, bool> rowPredicate,
        Dictionary<string, object> updates,
        IReadOnlyList<KeyValuePair<string, Func<Dictionary<string, object>, object?>>> computed)
    {
        ArgumentNullException.ThrowIfNull(rowPredicate);
        ArgumentNullException.ThrowIfNull(updates);
        ArgumentNullException.ThrowIfNull(computed);
        if (computed.Count == 0)
        {
            return UpdateAffectedCount(rowPredicate, updates);
        }

        return UpdateComputed(rowPredicate, updates, computed);
    }

    /// <summary>
    /// Computes every matched row's SET values, checks them, then writes them: the shared body of the WHERE-text and
    /// predicate overloads.
    /// </summary>
    private int UpdateComputed(
        Func<Dictionary<string, object>, bool> rowPredicate,
        Dictionary<string, object> updates,
        IReadOnlyList<KeyValuePair<string, Func<Dictionary<string, object>, object?>>> computed)
    {
        EnsureCacheLoaded();

        bool updatesTouchPk = UpdatesTouchKeyColumn(updates.Keys.Concat(computed.Select(c => c.Key)));

        int affected;
        List<(Dictionary<string, object> Row, Dictionary<string, object> Values)>? matched = null;
        lock (_tableLock)
        {
            // Every value is computed from the row as it was before the statement, and checked, before any row changes.
            matched = new List<(Dictionary<string, object> Row, Dictionary<string, object> Values)>();
            foreach (var row in _rowCache)
            {
                if (!rowPredicate(row))
                {
                    continue;
                }

                var values = new Dictionary<string, object>(updates);
                foreach (var (column, compute) in computed)
                {
                    values[column] = compute(row)!;
                }

                if (FindNotNullViolation(values) is { } notNullColumn)
                {
                    throw new InvalidOperationException($"Column '{notNullColumn}' cannot be NULL");
                }

                matched.Add((row, values));
            }

            affected = ApplyMatchedUpdates(matched, updatesTouchPk);
        }

        if (AutoFlush && _isDirty && !_isInTransaction)
        {
            FlushCache();
        }

        // Issue #963: the new row images are durable now, so a live vector index is told about them — including a
        // computed column, whose value the SET list may not name.
        if (VectorQueryOptimizer is not null && VectorIndexColumns().Length > 0)
        {
            bool touches = TouchesVectorIndexedColumn(updates);
            for (int i = 0; i < computed.Count && !touches; i++)
            {
                touches = TouchesVectorIndexedColumn(computed[i].Key);
            }

            if (touches && matched is not null)
            {
                for (int i = 0; i < matched.Count; i++)
                {
                    NotifyVectorRowChanged(matched[i].Row);
                }
            }
        }

        return affected;
    }

    /// <summary>
    /// Executes batch updates keyed by primary key value.
    /// </summary>
    /// <param name="updates">Dictionary of primary key to update values.</param>
    public void UpdateBatch(Dictionary<object, Dictionary<string, object>> updates) // NOSONAR:S3776 - per-row PK update loop with per-type patch/serialize fallback and index bookkeeping
    {
        ArgumentNullException.ThrowIfNull(updates);
        EnsureCacheLoaded();
        InvalidateVirtualRowIdCache();

        if (PrimaryKeyIndex < 0) return;

        var pkColumn = Columns[PrimaryKeyIndex];
        bool updatesTouchPk = updates.Values.Any(UpdatesTouchKeyColumn);
        List<Dictionary<string, object>>? changedRows = null;

        lock (_tableLock)
        {
            foreach (var row in _rowCache)
            {
                if (!row.TryGetValue(pkColumn, out var pkValue) || pkValue is null)
                {
                    continue;
                }

                if (!updates.TryGetValue(pkValue, out var rowUpdates))
                {
                    continue;
                }

                if (updatesTouchPk)
                {
                    // A moved key must not land on another row (plan 009 D1); the shared applier checks the
                    // prospective key set before writing and re-indexes afterwards.
                    ApplyMatchedUpdates([(row, rowUpdates)], true);
                }
                else
                {
                    // A CHECK constraint sees the row as the statement leaves it, and a rejected statement writes
                    // nothing (SQLite's statement atomicity) — so the prospective row is validated before the write.
                    // Issue #957: a declared json column is validated here too, whether or not the table has a CHECK.
                    if (HasCheckConstraints || JsonColumnGuard.JsonColumns(this).Count > 0)
                    {
                        var prospective = new Dictionary<string, object>(row);
                        foreach (var update in rowUpdates)
                        {
                            prospective[update.Key] = update.Value;
                        }

                        ValidateCheckConstraints(prospective);
                    }

                    foreach (var update in rowUpdates)
                    {
                        row[update.Key] = update.Value;
                    }

                    _isDirty = true;
                }

                // Only a row whose own update moves an indexed vector is reported to the live index (issue #963).
                if (TouchesVectorIndexedColumn(rowUpdates))
                {
                    (changedRows ??= []).Add(row);
                }
            }
        }

        // ✅ CRITICAL FIX: Only flush if not in transaction
        if (AutoFlush && _isDirty && !_isInTransaction)
        {
            FlushCache();
        }

        // Issue #963: the new row images are durable now (the flush above), so a live vector index is told about them.
        if (changedRows is not null)
        {
            for (int i = 0; i < changedRows.Count; i++)
            {
                NotifyVectorRowChanged(changedRows[i]);
            }
        }
    }

    /// <inheritdoc />
    public void Delete(string? where)
    {
        EnsureCacheLoaded();

        // Strip leading WHERE keyword if present
        var condition = where?.Trim();
        if (condition is not null && condition.StartsWith(WhereKeywordPrefix, StringComparison.OrdinalIgnoreCase))
        {
            condition = condition[6..].Trim();
        }

        List<Dictionary<string, object>>? deletedRows = null;
        lock (_tableLock)
        {
            InvalidateVirtualRowIdCache();
            if (string.IsNullOrWhiteSpace(condition))
            {
                if (VectorQueryOptimizer is not null && VectorIndexColumns().Length > 0)
                {
                    deletedRows = [.. _rowCache];
                }

                _rowCache.Clear();
                _pkIndex.Clear();
                _pkTupleKeys.Clear();
                foreach (var uniqueSet in _uniqueKeySets.Values)
                {
                    uniqueSet.Keys.Clear();
                }
            }
            else
            {
                // Remove matching rows while keeping the primary-key index in sync
                // (reverse iteration avoids index-shift issues).
                for (int i = _rowCache.Count - 1; i >= 0; i--)
                {
                    var row = _rowCache[i];
                    if (EvaluateCondition(row, condition))
                    {
                        (deletedRows ??= []).Add(row);
                        UnindexRow(row);
                        _rowCache.RemoveAt(i);
                    }
                }
            }

            _isDirty = true;
        }

        // ✅ CRITICAL FIX: Only flush if not in transaction
        if (AutoFlush && !_isInTransaction)
        {
            FlushCache();
        }

        // Issue #963: the rows are gone now, so a live vector index stops answering with them.
        if (deletedRows is not null)
        {
            for (int i = 0; i < deletedRows.Count; i++)
            {
                NotifyVectorRowRemoved(deletedRows[i]);
            }
        }
    }

    /// <inheritdoc />
    public List<Dictionary<string, object>> DeleteAffectedRows(string? where)
    {
        // Strip leading WHERE keyword if present
        var condition = where?.Trim();
        if (condition is not null && condition.StartsWith(WhereKeywordPrefix, StringComparison.OrdinalIgnoreCase))
        {
            condition = condition[6..].Trim();
        }

        return DeleteMatching(string.IsNullOrWhiteSpace(condition) ? null : row => EvaluateCondition(row, condition));
    }

    /// <inheritdoc />
    public List<Dictionary<string, object>> DeleteAffectedRows(Func<Dictionary<string, object>, bool> rowPredicate)
    {
        ArgumentNullException.ThrowIfNull(rowPredicate);
        return DeleteMatching(rowPredicate);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Issue #941: the row-limited DELETE a T-SQL <c>DELETE TOP (n)</c> is rewritten to — the same snapshot delete
    /// over the first <paramref name="rowLimit"/> matched rows.
    /// </remarks>
    public List<Dictionary<string, object>> DeleteAffectedRows(string? where, int? rowLimit)
    {
        if (rowLimit is null)
        {
            return DeleteAffectedRows(where);
        }

        var condition = where?.Trim();
        if (condition is not null && condition.StartsWith(WhereKeywordPrefix, StringComparison.OrdinalIgnoreCase))
        {
            condition = condition[6..].Trim();
        }

        return DeleteMatching(
            string.IsNullOrWhiteSpace(condition) ? null : row => EvaluateCondition(row, condition),
            rowLimit);
    }

    /// <inheritdoc />
    public List<Dictionary<string, object>> DeleteAffectedRows(Func<Dictionary<string, object>, bool> rowPredicate, int? rowLimit)
    {
        ArgumentNullException.ThrowIfNull(rowPredicate);
        return rowLimit is null ? DeleteMatching(rowPredicate) : DeleteMatching(rowPredicate, rowLimit);
    }

    /// <summary>Deletes the cached rows <paramref name="rowPredicate"/> matches (every row when null) and returns them.</summary>
    private List<Dictionary<string, object>> DeleteMatching(Func<Dictionary<string, object>, bool>? rowPredicate, int? rowLimit = null)
    {
        EnsureCacheLoaded();

        lock (_tableLock)
        {
            InvalidateVirtualRowIdCache();

            // Every match is found before the first row is removed, so a predicate that reads the table (a subquery)
            // sees it as it was before the statement.
            List<Dictionary<string, object>> toDelete = rowPredicate is null
                ? [.. _rowCache]
                : [.. _rowCache.Where(rowPredicate)];

            // A row-limited DELETE (T-SQL DELETE TOP (n), issue #941) removes at most its count.
            if (rowLimit is { } limit && toDelete.Count > limit)
            {
                toDelete = [.. toDelete.Take(Math.Max(0, limit))];
            }

            if (toDelete.Count > 0)
            {
                foreach (var row in toDelete)
                {
                    UnindexRow(row);
                    _rowCache.Remove(row);
                }

                _isDirty = true;
            }

            // ✅ CRITICAL FIX: Only flush if not in transaction
            if (AutoFlush && _isDirty && !_isInTransaction)
            {
                FlushCache();
            }

            // Issue #963: the rows are gone and durable, so a live vector index stops answering with them.
            if (toDelete.Count > 0)
            {
                for (int i = 0; i < toDelete.Count; i++)
                {
                    NotifyVectorRowRemoved(toDelete[i]);
                }
            }

            return toDelete;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✅ FIX (Known Issue 3): Point lookups now work in single-file mode via the in-memory
    /// row cache. The cache is transactional (rollback restores the pre-transaction snapshot),
    /// so lookups observe committed state consistently.
    /// </remarks>
    public Dictionary<string, object>? FindByPrimaryKey(object key)
    {
        EnsureCacheLoaded();
        if (PrimaryKeyIndex < 0)
        {
            return null;
        }

        var keyStr = key?.ToString();

        lock (_tableLock)
        {
            // Issue A1: O(1) primary-key hash index (was an O(N) cache scan).
            if (keyStr is not null && _pkIndex.TryGetValue(keyStr, out var rows) && rows.Count > 0)
            {
                return new Dictionary<string, object>(rows[0]);
            }
        }

        return null;
    }

    /// <inheritdoc />
    public List<Dictionary<string, object>> FindByIndex(string column, object value) => [];

    /// <inheritdoc />
    /// <remarks>
    /// ✅ FIX (Known Issue 3): Update by primary key now works in single-file mode.
    /// A key-column change is validated like every other UPDATE path (plan 009 D1): the prospective key must
    /// not land on another row, and the row becomes addressable only by its new value.
    /// </remarks>
    public bool UpdateByPrimaryKey(object key, Dictionary<string, object> updates)
    {
        ArgumentNullException.ThrowIfNull(updates);
        EnsureCacheLoaded();
        if (PrimaryKeyIndex < 0)
        {
            return false;
        }

        var keyStr = key?.ToString();
        bool found = false;
        Dictionary<string, object>? updatedRow = null;

        lock (_tableLock)
        {
            // Issue A1: O(1) primary-key hash index (was an O(N) cache scan).
            if (keyStr is not null && _pkIndex.TryGetValue(keyStr, out var rows) && rows.Count > 0)
            {
                var row = rows[0];
                ApplyMatchedUpdates([(row, updates)], UpdatesTouchKeyColumn(updates));
                found = true;
                if (TouchesVectorIndexedColumn(updates))
                {
                    updatedRow = row;
                }
            }
        }

        // ✅ CRITICAL FIX: Only flush if not in transaction (matches Update/Delete semantics)
        if (found && AutoFlush && !_isInTransaction)
        {
            FlushCache();
        }

        // Issue #963: the new row image is durable, so a live vector index is told about it.
        if (updatedRow is not null)
        {
            NotifyVectorRowChanged(updatedRow);
        }

        return found;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✅ FIX (Known Issue 3): Delete by primary key now works in single-file mode.
    /// </remarks>
    public bool DeleteByPrimaryKey(object key)
    {
        EnsureCacheLoaded();
        InvalidateVirtualRowIdCache();
        if (PrimaryKeyIndex < 0)
        {
            return false;
        }

        var keyStr = key?.ToString();
        bool found = false;
        Dictionary<string, object>? deletedRow = null;

        lock (_tableLock)
        {
            // Issue A1: O(1) primary-key hash index (was an O(N) cache scan).
            if (keyStr is not null && _pkIndex.TryGetValue(keyStr, out var rows) && rows.Count > 0)
            {
                var row = rows[0];
                UnindexRow(row, keyStr);
                _rowCache.Remove(row);
                _isDirty = true;
                found = true;
                deletedRow = row;
            }
        }

        // ✅ CRITICAL FIX: Only flush if not in transaction (matches Delete semantics)
        if (found && AutoFlush && !_isInTransaction)
        {
            FlushCache();
        }

        // Issue #963: the row is gone and durable, so a live vector index stops answering with it.
        if (deletedRow is not null)
        {
            NotifyVectorRowRemoved(deletedRow);
        }

        return found;
    }

    /// <summary>
    /// Flushes the in-memory row cache to the storage provider.
    /// </summary>
    public void FlushCache()
    {
        if (!_isDirty)
        {
            return;
        }

        List<Dictionary<string, object>> rowsToWrite;
        bool fixedWidthRecords;
        lock (_tableLock)
        {
            rowsToWrite = _rowCache.ToList();
            fixedWidthRecords = _fixedWidthRecords;
            _isDirty = false;
        }

        if (!fixedWidthRecords)
        {
            // Legacy JSON row format (write using WriteBlockAsync to properly track data length).
            // 2026-12-17: serialize the snapshot directly. The previous path cloned every row into a
            // Dictionary<string, object?> just to map DBNull -> null (~276 B per row), which on an autocommit
            // single-row INSERT of an n-row table is n clones per flush; PolymorphicObjectConverter now maps
            // DBNull to null itself, so the cached rows serialize as-is.
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(
                rowsToWrite,
                JsonOptions.GetTypeInfo<List<Dictionary<string, object>>>());
            WriteBlockOwnedOrCopy(_dataBlockName, jsonBytes);
            return;
        }

        // B6: binary fixed-width records + out-of-line overflow arena.
        var layout = _fixedWidthLayout ??= FixedWidthRecordLayout.Compute(ColumnTypes, _fixedWidthInlineValueBytes);
        var arena = _overflowArena ??= new SingleFileOverflowArena();

        var records = new List<byte[]>(rowsToWrite.Count);
        foreach (var row in rowsToWrite)
        {
            records.Add(FixedWidthCodec.SerializeRow(row, Columns, ColumnTypes, layout, arena));
        }

        // Sweep: values that changed (or rows that were deleted) leave their old blocks
        // unreferenced — free them so the free-list can reuse them in place on the next flush.
        var liveOffsets = new HashSet<long>();
        foreach (var record in records)
        {
            FixedWidthCodec.CollectVariableOffsets(record, layout, liveOffsets);
        }

        arena.FreeUnreferenced(liveOffsets);

        // Copy-on-compact the arena when its dead space grows (freed blocks that were not reused
        // in place). The records' variable slots are re-pointed through the compaction mapping.
        if (arena.TotalCount >= 32 && arena.LiveCount * 4 < arena.TotalCount)
        {
            var mapping = arena.Compact(liveOffsets);
            if (mapping.Count > 0)
            {
                var repointed = new List<byte[]>(records.Count);
                foreach (var record in records)
                {
                    repointed.Add(FixedWidthCodec.RepointVariableSlots(record, layout, mapping) ?? record);
                }

                records = repointed;
            }
        }

        int total = 0;
        foreach (var record in records)
        {
            total += 4 + record.Length;
        }

        var buffer = new byte[total];
        int position = 0;
        foreach (var record in records)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(position, 4), record.Length);
            record.CopyTo(buffer, position + 4);
            position += 4 + record.Length;
        }

        WriteBlockOwnedOrCopy(_dataBlockName, buffer);
        WriteBlockOwnedOrCopy(_overflowBlockName, arena.Serialize());
    }

    /// <summary>
    /// Hands a freshly built block buffer to the provider without a second full-size copy. The single-file
    /// provider takes ownership of the array (<see cref="SingleFileStorageProvider.WriteBlockOwnedAsync"/>);
    /// any other provider keeps the copy-on-write <c>WriteBlockAsync</c> contract.
    /// </summary>
    private void WriteBlockOwnedOrCopy(string blockName, byte[] data)
    {
        if (_storageProvider is SingleFileStorageProvider singleFile)
        {
            singleFile.WriteBlockOwnedAsync(blockName, data).GetAwaiter().GetResult();
        }
        else
        {
            _storageProvider.WriteBlockAsync(blockName, data).GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// Forces a reload of the row cache from storage, discarding any in-memory state.
    /// This is used after transaction commit/rollback to ensure queries see the persisted state.
    /// </summary>
    public void ReloadFromStorage()
    {
        lock (_tableLock)
        {
            _cacheLoaded = false;
            _rowCache.Clear();
            _isDirty = false;
            EnsureCacheLoaded();
        }
    }

    /// <inheritdoc />
    public void CreateHashIndex(string columnName) { }

    /// <inheritdoc />
    public void CreateHashIndex(string indexName, string columnName, bool isUnique = false) { }

    /// <inheritdoc />
    public bool HasHashIndex(string columnName) => false;

    /// <inheritdoc />
    public (int UniqueKeys, int TotalRows, double AvgRowsPerKey)? GetHashIndexStatistics(string columnName) => null;

    /// <inheritdoc />
    public void IncrementColumnUsage(string columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName)) return;
        _columnUsage[columnName] = _columnUsage.TryGetValue(columnName, out var count) ? count + 1 : 1;
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, long> GetColumnUsage() => new Dictionary<string, long>(_columnUsage);

    /// <inheritdoc />
    public void TrackAllColumnsUsage()
    {
        foreach (var column in Columns)
        {
            IncrementColumnUsage(column);
        }
    }

    /// <inheritdoc />
    public void TrackColumnUsage(string columnName) => IncrementColumnUsage(columnName);

    /// <inheritdoc />
    public bool RemoveHashIndex(string columnName) => false;

    /// <inheritdoc />
    public void ClearAllIndexes() { }

    /// <inheritdoc />
    public long GetCachedRowCount() => _rowCache.Count;

    /// <inheritdoc />
    public void RefreshRowCount() { }

    /// <inheritdoc />
    public void CreateBTreeIndex(string columnName) { }

    /// <inheritdoc />
    public void CreateBTreeIndex(string indexName, string columnName, bool isUnique = false) { }

    /// <inheritdoc />
    public bool HasBTreeIndex(string columnName) => false;

    /// <inheritdoc />
    public bool RemoveBTreeIndex(string columnName) => false;

    /// <inheritdoc />
    public void SetDatabase(Database database) { }

    /// <summary>
    /// B6: gets whether this table uses the fixed-width record layout. The on-disk format is
    /// detected when the cache is first loaded, so this is accurate even without the config flag.
    /// </summary>
    public bool IsFixedWidthRecords
    {
        get
        {
            EnsureCacheLoaded();
            return _fixedWidthRecords;
        }
    }

    /// <summary>Sets the fixed-width record layout flag (used by DDL to forward the database config).</summary>
    internal void SetFixedWidthRecords(bool value) => _fixedWidthRecords = value;

    /// <summary>
    /// B6: converts this table from the legacy JSON row format to the binary fixed-width record
    /// layout (out-of-line overflow arena). Returns the number of rows written.
    /// </summary>
    public int MigrateToFixedWidth()
    {
        lock (_tableLock)
        {
            EnsureCacheLoaded();
            if (_fixedWidthRecords)
            {
                return 0;
            }

            _fixedWidthRecords = true;
            _isDirty = true;
            FlushCache();
            return _rowCache.Count;
        }
    }

    /// <summary>
    /// Plan §8c for the single-file (<c>.scdb</c>) path: raises this table's inline capacity and rewrites every cached
    /// row through the new layout. The setter drops the cached layout, the flush re-serialises all rows and sweeps the
    /// arena's now-unreferenced blocks (a value that becomes inline leaves its old block free), and the new capacity is
    /// persisted in the table-directory entry so the next reopen reads with it instead of migrating again.
    /// Returns the number of rows rewritten, or <c>0</c> when there is nothing to raise.
    /// </summary>
    internal int MigrateToInlineCapacity(int newCapacity)
    {
        lock (_tableLock)
        {
            EnsureCacheLoaded();
            newCapacity = Math.Max(0, newCapacity);
            if (newCapacity <= _fixedWidthInlineValueBytes)
            {
                return 0;
            }

            SetFixedWidthInlineValueBytes(newCapacity);
            _isDirty = true;
            FlushCache();
            RebuildPkIndex();

            if (_storageProvider is SingleFileStorageProvider provider)
            {
                provider.TableDirectoryManager.UpdateTableMetadata(
                    Name, entry => UpdateEntryCapacity(entry, newCapacity));
                provider.TableDirectoryManager.Flush();
            }

            return _rowCache.Count;
        }
    }

    /// <summary>The metadata update applied after an inline-capacity migration; extracted so it reads as one step.</summary>
    private static TableMetadataEntry UpdateEntryCapacity(TableMetadataEntry entry, int capacity)
    {
        entry.FixedWidthInlineValueBytes = capacity;
        return entry;
    }

    private readonly Dictionary<string, long> _columnUsage = new(StringComparer.OrdinalIgnoreCase);

    private void EnsureCacheLoaded() // NOSONAR:S3776 - row-cache warm-up with per-region schema guards; must stay sequential to keep the JSON parse inside one lock
    {
        if (_cacheLoaded)
        {
            return;
        }

        lock (_tableLock)
        {
            if (_cacheLoaded)
            {
                return;
            }

            // Read through ReadBlockAsync so encryption AND block-level compression (#344)
            // are both transparently handled. GetReadStream returns the raw on-disk bytes
            // when encryption is off, which would hand compressed data (Brotli/GZip marker
            // bytes) to the JSON parser on reopen — breaking SELECT after reopen.
            var dataBytes = _storageProvider.ReadBlockAsync(_dataBlockName, CancellationToken.None).GetAwaiter().GetResult();
            if (dataBytes is null || dataBytes.Length == 0)
            {
                _rowCache = [];
                _cacheLoaded = true;
                RebuildPkIndex();
                return;
            }

            // Detect the on-disk format on the RAW bytes: the legacy JSON row array vs binary
            // fixed-width records. Trailing-null trimming is ONLY valid for the JSON format — a
            // binary record can legitimately end with 0x00 bytes (a variable slot whose arena
            // offset's most significant bytes are zero), so binary blocks are parsed untrimmed.
            if (IsFixedWidthDataBlock(dataBytes))
            {
                // Binary fixed-width records: the on-disk format is authoritative (even when the
                // config flag is off, reading must use the binary codec).
                _fixedWidthRecords = true;
                var overflowBytes = _storageProvider.ReadBlockAsync(_overflowBlockName, CancellationToken.None).GetAwaiter().GetResult();
                _overflowArena = SingleFileOverflowArena.Deserialize(overflowBytes);
                var layout = _fixedWidthLayout ??= FixedWidthRecordLayout.Compute(ColumnTypes, _fixedWidthInlineValueBytes);
                var binaryRows = new List<Dictionary<string, object>>();

                long position = 0;
                while (position + 4 <= dataBytes.Length)
                {
                    int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(dataBytes.AsSpan((int)position, 4));
                    if (length <= 0 || position + 4 + length > dataBytes.Length)
                    {
                        break; // truncated / corrupt
                    }

                    binaryRows.Add(FixedWidthCodec.DeserializeRow(
                        dataBytes.AsSpan((int)position + 4, length), Columns, ColumnTypes, layout, _overflowArena));
                    position += 4 + length;
                }

                _rowCache = binaryRows;
            }
            else
            {
                // Legacy JSON row format (trim historical trailing null padding first).
                var endIndex = dataBytes.Length;
                while (endIndex > 0 && dataBytes[endIndex - 1] == 0)
                {
                    endIndex--;
                }

                if (endIndex == 0)
                {
                    _rowCache = [];
                    _cacheLoaded = true;
                    RebuildPkIndex();
                    return;
                }

                var trimmedJsonBytes = dataBytes.AsSpan(0, endIndex);
                var rows = JsonSerializer.Deserialize(
                    trimmedJsonBytes,
                    JsonOptions.GetTypeInfo<List<Dictionary<string, object?>>>());
                _rowCache = rows?.Select(FromSerializableRow).ToList() ?? [];

                // Config opts into fixed-width: convert the in-memory rows to binary on next flush.
                if (_fixedWidthRecords)
                {
                    _isDirty = true;
                }
            }

            _cacheLoaded = true;
            RebuildPkIndex();
        }
    }

    /// <summary>
    /// Detects whether the data block holds binary fixed-width records (every record has exactly
    /// the fixed-width slot size) rather than the legacy JSON row array. The on-disk format is
    /// authoritative on reopen regardless of the config flag.
    /// </summary>
    private bool IsFixedWidthDataBlock(ReadOnlySpan<byte> data)
    {
        if (ColumnTypes is not { Count: > 0 })
        {
            return false;
        }

        var layout = _fixedWidthLayout ??= FixedWidthRecordLayout.Compute(ColumnTypes, _fixedWidthInlineValueBytes);
        long position = 0;
        bool any = false;

        while (position + 4 <= data.Length)
        {
            int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data.Slice((int)position, 4));
            if (length != layout.FixedSize || position + 4 + length > data.Length)
            {
                return false;
            }

            any = true;
            position += 4 + length;
        }

        return any;
    }

    private void LoadSchemaFromProvider(string tableName)
    {
        if (_storageProvider is not SingleFileStorageProvider provider)
        {
            return;
        }

        var columnDefs = provider.TableDirectoryManager.GetColumnDefinitionsWithDefaults(tableName);
        var columns = new List<string>(columnDefs.Count);
        var types = new List<DataType>(columnDefs.Count);
        var isAuto = new List<bool>(columnDefs.Count);
        var isNotNull = new List<bool>(columnDefs.Count);
        var collations = new List<CollationType>(columnDefs.Count);
        var primaryKeyColumns = new List<int>(2);
        var uniqueConstraints = new List<List<string>>();
        var defaultValues = new List<object?>(columnDefs.Count);
        var defaultExpressions = new List<string?>(columnDefs.Count);
        var checkExpressions = new List<string?>(columnDefs.Count);
        var localeNames = new List<string?>(columnDefs.Count);

        foreach (var persistedColumn in columnDefs)
        {
            var entry = persistedColumn.Entry;
            columns.Add(GetColumnName(entry));
            types.Add((DataType)entry.DataType);
            isAuto.Add((entry.Flags & (uint)ColumnFlags.AutoIncrement) != 0);
            isNotNull.Add((entry.Flags & (uint)ColumnFlags.NotNull) != 0);
            collations.Add(ColumnDefinitionEntry.GetCollation(entry));

            // A declared DEFAULT survives the reopen through the column entry's variable tail (issue #546), and so do
            // the column's CHECK expression and a LOCALE collation's culture — the same tail, which this format has
            // always reserved. A file written before them has a zero length there and reports neither.
            defaultValues.Add(persistedColumn.DefaultValue);
            defaultExpressions.Add(persistedColumn.DefaultExpression);
            checkExpressions.Add(persistedColumn.CheckExpression);
            localeNames.Add(persistedColumn.LocaleName);

            bool isPrimaryKeyColumn = (entry.Flags & (uint)ColumnFlags.PrimaryKey) != 0;
            if (isPrimaryKeyColumn)
            {
                primaryKeyColumns.Add(columns.Count - 1);
                PrimaryKeyIndex = columns.Count - 1;
            }
            else if ((entry.Flags & (uint)ColumnFlags.Unique) != 0)
            {
                // The parser writes Unique for a declared UNIQUE and for an inline PRIMARY KEY; the PrimaryKey flag
                // separates them, so a reopened file keeps the constraint metadata discovery reports (#546).
                uniqueConstraints.Add([columns[^1]]);
            }

            KeysModelled |= ColumnDefinitionEntry.IsKeyModelled(entry);
        }

        Columns = columns;
        ColumnTypes = types;
        IsAuto = isAuto;
        IsNotNull = isNotNull;
        ColumnCollations = collations;
        PrimaryKeyColumnIndexes = primaryKeyColumns;
        UniqueConstraints = uniqueConstraints;
        DefaultValues = defaultValues;
        DefaultExpressions = defaultExpressions;
        ColumnCheckExpressions = checkExpressions;
        ColumnLocaleNames = localeNames;

        // AUTO-ROWID: the hidden ULID key is persisted through the ordinary column flags; recognise the
        // injected shape on reopen so SELECT * hides it and metadata reports RowIdColumn = "_rowid".
        HasInternalRowId = columns.Count > 0 &&
            Constants.PersistenceConstants.IsInternalRowIdColumnName(columns[0]) &&
            types[0] == DataType.Ulid &&
            isAuto[0] &&
            primaryKeyColumns.Contains(0);
    }

    private void InitializeColumnMetadata()
    {
        IsAuto.Clear();
        IsNotNull.Clear();
        DefaultValues.Clear();
        ColumnCollations.Clear();
        ColumnLocaleNames.Clear();

        for (int i = 0; i < Columns.Count; i++)
        {
            IsAuto.Add(false);
            IsNotNull.Add(false);
            DefaultValues.Add(null);
            ColumnCollations.Add(CollationType.Binary);
            ColumnLocaleNames.Add(null);
        }
    }

    /// <summary>
    /// Whether this table is inside a transaction. Issue #969: the database's commit/rollback loops must skip a table
    /// that is not — a throw from one table stopped the whole rollback and left the storage transaction open.
    /// </summary>
    internal bool IsInTransaction => _isInTransaction;

    /// <summary>
    /// ✅ CRITICAL FIX: Begins a table-level transaction by creating a snapshot of the current cache.
    /// This allows rollback to restore the pre-transaction state.
    /// </summary>
    internal void BeginTransaction()
    {
        lock (_tableLock)
        {
            if (_isInTransaction)
            {
                throw new InvalidOperationException($"Table {Name} is already in a transaction");
            }

            EnsureCacheLoaded();
            // Deep copy the cache so rollback can restore the exact state
            _transactionSnapshot = _rowCache.Select(row => new Dictionary<string, object>(row)).ToList();
            _isInTransaction = true;
        }
    }

    /// <summary>
    /// ✅ CRITICAL FIX: Commits the transaction by flushing changes to storage and clearing the snapshot.
    /// </summary>
    internal void CommitTransaction()
    {
        lock (_tableLock)
        {
            if (!_isInTransaction)
            {
                throw new InvalidOperationException($"Table {Name} is not in a transaction");
            }

            // Flush all pending changes to storage
            if (_isDirty)
            {
                FlushCache();
            }

            _transactionSnapshot = null;
            _isInTransaction = false;
        }
    }

    /// <summary>
    /// ✅ CRITICAL FIX: Rolls back the transaction by restoring the cache from the snapshot.
    /// </summary>
    internal void RollbackTransaction()
    {
        lock (_tableLock)
        {
            if (!_isInTransaction)
            {
                throw new InvalidOperationException($"Table {Name} is not in a transaction");
            }

            // Restore the cache to the snapshot state
            if (_transactionSnapshot is not null)
            {
                _rowCache = _transactionSnapshot.Select(row => new Dictionary<string, object>(row)).ToList();
                RebuildPkIndex();
            }

            InvalidateVirtualRowIdCache();

            _transactionSnapshot = null;
            _isInTransaction = false;
            _isDirty = false; // Clear dirty flag since we discarded changes
        }
    }

    /// <summary>
    /// Re-persists the row cache after <see cref="RollbackTransaction"/> restored it.
    /// <para>
    /// Issue #546 follow-up: the rollback restored the in-memory cache, but a row inserted inside the
    /// transaction could already have reached the data block, so a reopen read it back — measured
    /// 2026-12-03 with the ADO.NET provider on a <c>.scdb</c> database: 1 row in the session after
    /// <c>Rollback()</c>, 2 rows after reopening. Writing the restored cache once, after the storage
    /// transaction has been rolled back, makes the block match the rolled-back state instead of
    /// whatever leaked out of the transaction.
    /// </para>
    /// </summary>
    internal void PersistRestoredStateAfterRollback()
    {
        lock (_tableLock)
        {
            if (_rowCache is null)
            {
                return;
            }

            _isDirty = true;
        }

        FlushCache();
    }

    /// <summary>Returns the ordinal string key for a row's primary key value, or null when the
    /// table has no PK / the value is null.</summary>
    private string? GetPkKey(Dictionary<string, object> row)
    {
        if (PrimaryKeyIndex < 0 || PrimaryKeyIndex >= Columns.Count)
            return null;

        if (row.TryGetValue(Columns[PrimaryKeyIndex], out var pkValue) && pkValue is not null)
        {
            return pkValue.ToString();
        }

        return null;
    }

    /// <summary>
    /// The tuple form of a row over a column list — those columns' canonical string forms joined by U+001F, or
    /// <c>null</c> when any of them is NULL (SQLite treats NULLs as distinct, so such a row cannot collide) or the
    /// list is empty.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <param name="columnIndexes">The ordinals to build the tuple over.</param>
    /// <returns>The tuple key, or <see langword="null"/> when the row has no comparable key.</returns>
    private string? GetTupleKey(Dictionary<string, object> row, IReadOnlyList<int> columnIndexes)
    {
        if (columnIndexes.Count == 0)
        {
            return null;
        }

        var parts = new string[columnIndexes.Count];
        for (int i = 0; i < parts.Length; i++)
        {
            int columnIndex = columnIndexes[i];
            if (columnIndex < 0 || columnIndex >= Columns.Count ||
                !row.TryGetValue(Columns[columnIndex], out var value) || value is null or DBNull)
            {
                return null;
            }

            parts[i] = CanonicalKeyPart(columnIndex, value);
        }

        return string.Join('\u001F', parts);
    }

    /// <summary>
    /// The composite primary-key form of a row, over <see cref="PrimaryKeyColumnIndexes"/> (see
    /// <see cref="GetTupleKey(Dictionary{string, object}, IReadOnlyList{int})"/>).
    /// </summary>
    private string? GetTupleKey(Dictionary<string, object> row) => this.GetTupleKey(row, PrimaryKeyColumnIndexes);

    /// <summary>
    /// The canonical form of one key-column value for the tuple key, under the column's declared collation
    /// (plan 009 D2): upper-invariant for <c>COLLATE NOCASE</c>, culture-upper for
    /// <c>COLLATE UNICODE</c>, trailing whitespace trimmed for <c>COLLATE RTRIM</c>, invariant text otherwise.
    /// Canonicalising here keeps the uniqueness set consistent with the collation-aware WHERE and ORDER BY
    /// evaluators — a NOCASE key rejects <c>'bb'</c> after <c>'BB'</c> just as <c>WHERE k = 'BB'</c> finds both.
    /// </summary>
    /// <param name="columnIndex">Index of the key column.</param>
    /// <param name="value">The row's value for that column.</param>
    /// <returns>The canonical key part.</returns>
    private string CanonicalKeyPart(int columnIndex, object value)
    {
        var text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        var collation = columnIndex < ColumnCollations.Count ? ColumnCollations[columnIndex] : CollationType.Binary;
        return collation switch
        {
            CollationType.NoCase => text.ToUpperInvariant(),
            CollationType.UnicodeCaseInsensitive => text.ToUpper(System.Globalization.CultureInfo.CurrentCulture),
            CollationType.RTrim => text.TrimEnd(),
            _ => text,
        };
    }

    /// <summary>
    /// Applies a fully validated multi-row UPDATE. The prospective primary-key tuple set is built first and
    /// every moved key is checked against it — a key move must not land on another row, including two matched
    /// rows moving onto the same key (plan 009 D1) — so a rejected statement writes nothing. The caller holds
    /// <see cref="_tableLock"/> and has already applied the NOT NULL checks; the CHECK constraints are evaluated
    /// here, on each prospective row, so every UPDATE entry point that reaches this applier is covered once.
    /// </summary>
    /// <param name="matched">Each matched row with the values the statement applies to it.</param>
    /// <param name="updatesTouchKey">Whether any applied column participates in the key.</param>
    /// <returns>The number of rows changed.</returns>
    private int ApplyMatchedUpdates(
        List<(Dictionary<string, object> Row, Dictionary<string, object> Values)> matched,
        bool updatesTouchKey)
    {
        InvalidateVirtualRowIdCache();
        // A computed column is recomputed per matched row from the row the statement would leave: give each match its
        // own values dictionary, so a shared SET dictionary cannot carry one row's computed value into the next.
        if (GeneratedColumnEvaluator.AnyGenerated(GeneratedColumnExpressions))
        {
            for (int i = 0; i < matched.Count; i++)
            {
                var (row, values) = matched[i];
                matched[i] = (row, WithGeneratedColumns(row, values));
            }
        }

        HashSet<string>? reserved = null;
        if (updatesTouchKey && KeysModelled && PrimaryKeyColumnIndexes.Count > 0)
        {
            reserved = new HashSet<string>(_pkTupleKeys, StringComparer.Ordinal);
            foreach (var (row, _) in matched)
            {
                if (GetTupleKey(row) is { } oldKey)
                {
                    reserved.Remove(oldKey);
                }
            }

            foreach (var (row, values) in matched)
            {
                var prospective = new Dictionary<string, object>(row);
                foreach (var update in values.Where(update => prospective.ContainsKey(update.Key)))
                {
                    prospective[update.Key] = update.Value;
                }

                // Add returns false when the key already belongs to an untouched row or an earlier move.
                if (GetTupleKey(prospective) is { } newKey && !reserved.Add(newKey))
                {
                    ThrowUniqueViolation();
                }
            }
        }

        // CHECK constraints see the row as the statement leaves it, and every match is validated before the first row
        // is written — the same statement-atomicity rule the key-move check above follows. One pass here covers every
        // UPDATE entry point that reaches this applier (WHERE-matched, computed-value, batch-by-key, by-primary-key).
        // Issue #957: the declared json column's validation rides on the same pass.
        if (HasCheckConstraints || JsonColumnGuard.JsonColumns(this).Count > 0)
        {
            foreach (var (row, values) in matched)
            {
                var candidate = new Dictionary<string, object>(row);
                foreach (var update in values)
                {
                    candidate[update.Key] = update.Value;
                }

                ValidateCheckConstraints(candidate);
            }
        }

        // The declared unique column lists are checked the same way: keys this statement frees first, then every
        // prospective row, so a move onto another row's key fails before anything is written.
        EnforceUniqueKeySetsForUpdate(matched);

        foreach (var (row, values) in matched)
        {
            string? oldPkKey = updatesTouchKey ? GetPkKey(row) : null;

            // With a declared unique list the row has to leave its old keys and take its new ones, whatever moved —
            // which covers both the primary-key map and the unique sets in one place.
            var reindex = _uniqueKeySets.Count > 0;
            if (reindex)
            {
                UnindexRow(row);
            }

            foreach (var update in values)
            {
                row[update.Key] = update.Value;
            }

            if (reindex)
            {
                IndexRow(row);
            }
            else if (oldPkKey is not null)
            {
                var newPkKey = GetPkKey(row);
                if (!string.Equals(oldPkKey, newPkKey, StringComparison.Ordinal))
                {
                    UnindexRow(row, oldPkKey);
                    IndexRow(row);
                }
            }

            _isDirty = true;
        }

        // The prospective set replaces the old one: it carries every untouched row's key plus each moved key.
        if (reserved is not null)
        {
            _pkTupleKeys.Clear();
            _pkTupleKeys.UnionWith(reserved);
        }

        return matched.Count;
    }

    /// <summary>Throws SQLite's UNIQUE error for the table's modelled key columns.</summary>
    private void ThrowUniqueViolation() =>
        throw new InvalidOperationException(
            $"UNIQUE constraint failed: {string.Join(", ", PrimaryKeyColumnIndexes.Select(i => $"{Name}.{Columns[i]}"))}");

    /// <summary>
    /// Enforces the modelled primary key (plan 009 D1): with the marker present, the key tuple must be
    /// unique — a composite key is a UNIQUE constraint over its columns, as SQLite enforces it in a rowid
    /// table. A file written before the marker carries no modelled key, so nothing is enforced there (its
    /// key columns were never recorded, and enforcing could reject legitimate rows).
    /// </summary>
    /// <param name="row">The row about to be added, or the updated row.</param>
    /// <param name="replacing">The tuple this row already occupied (an UPDATE that keeps its key), or null.</param>
    private void EnforceTupleUniqueness(Dictionary<string, object> row, string? replacing = null)
    {
        if (!KeysModelled || PrimaryKeyColumnIndexes.Count == 0)
        {
            return;
        }

        var key = GetTupleKey(row);
        if (key is null || string.Equals(key, replacing, StringComparison.Ordinal) || !_pkTupleKeys.Contains(key))
        {
            return;
        }

        ThrowUniqueViolation();
    }

    /// <summary>
    /// Enforces the declared unique column lists — a <c>UNIQUE</c> constraint or a declared <c>UNIQUE</c> index — on a row
    /// about to be inserted.
    /// </summary>
    /// <param name="row">The row, after defaults and CHECK validation.</param>
    private void EnforceUniqueKeySets(Dictionary<string, object> row)
    {
        EnsureUniqueKeySets();

        foreach (var set in _uniqueKeySets.Values)
        {
            if (!set.Covers(this, row))
            {
                continue; // issue #936: a filtered list does not cover a row its predicate excludes
            }

            var key = GetTupleKey(row, set.Columns);
            if (key is not null && set.Keys.Contains(key))
            {
                throw new InvalidOperationException($"UNIQUE constraint failed: {set.DisplayName}");
            }
        }
    }

    /// <summary>
    /// Enforces the declared unique column lists over a whole INSERT batch <b>before</b> any row is cached: a key already
    /// present and a key repeated inside the statement both fail, so a rejected batch leaves nothing behind.
    /// </summary>
    /// <param name="rows">The rows of the statement.</param>
    private void EnforceUniqueKeySetsForBatch(List<Dictionary<string, object>> rows)
    {
        EnsureUniqueKeySets();
        if (_uniqueKeySets.Count == 0 || rows.Count == 0)
        {
            return;
        }

        foreach (var set in _uniqueKeySets.Values)
        {
            HashSet<string>? added = null;
            foreach (var row in rows)
            {
                if (!set.Covers(this, row))
                {
                    continue; // issue #936: a filtered list does not cover a row its predicate excludes
                }

                var key = GetTupleKey(row, set.Columns);
                if (key is null)
                {
                    continue;
                }

                if (set.Keys.Contains(key) || !(added ??= new HashSet<string>(StringComparer.Ordinal)).Add(key))
                {
                    throw new InvalidOperationException($"UNIQUE constraint failed: {set.DisplayName}");
                }
            }
        }
    }

    /// <summary>
    /// Enforces the declared unique column lists over a validated multi-row UPDATE: every key the statement frees is
    /// released first, then each prospective row claims its key — the same statement-atomicity rule the primary-key move
    /// check follows, and the reason two matched rows cannot move onto one key.
    /// </summary>
    /// <param name="matched">Each matched row with the values the statement applies to it.</param>
    private void EnforceUniqueKeySetsForUpdate(
        List<(Dictionary<string, object> Row, Dictionary<string, object> Values)> matched)
    {
        EnsureUniqueKeySets();
        if (_uniqueKeySets.Count == 0 || matched.Count == 0)
        {
            return;
        }

        foreach (var set in _uniqueKeySets.Values)
        {
            var reserved = new HashSet<string>(set.Keys, StringComparer.Ordinal);
            foreach (var (row, _) in matched)
            {
                // Issue #936: only a row the predicate covers holds a key in the set.
                if (set.Covers(this, row) && GetTupleKey(row, set.Columns) is { } oldKey)
                {
                    reserved.Remove(oldKey);
                }
            }

            foreach (var (row, values) in matched)
            {
                var prospective = new Dictionary<string, object>(row);
                foreach (var update in values)
                {
                    prospective[update.Key] = update.Value;
                }

                if (set.Covers(this, prospective) &&
                    GetTupleKey(prospective, set.Columns) is { } newKey && !reserved.Add(newKey))
                {
                    throw new InvalidOperationException($"UNIQUE constraint failed: {set.DisplayName}");
                }
            }
        }
    }

    /// <summary>
    /// Checks that a <c>UNIQUE</c> index can be created over the current rows, without registering anything.
    /// </summary>
    /// <param name="columns">The index's columns, in declaration order.</param>
    /// <param name="filter">
    /// The predicate of a filtered index (issue #936), or <see langword="null"/> for an index over all rows. A filtered
    /// index only covers the rows the predicate selects, so only those rows can violate it.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// A column does not exist, or the rows already contain a duplicate. SQLite refuses the index in both cases, and creating
    /// it here would leave a constraint the table cannot vouch for.
    /// </exception>
    internal void VerifyUniqueIndexCanBeCreated(IReadOnlyList<string> columns, string? filter = null)
    {
        ArgumentNullException.ThrowIfNull(columns);
        EnsureCacheLoaded();

        lock (_tableLock)
        {
            var ordinals = ResolveColumns(columns, throwOnUnknownColumn: true);
            if (ordinals is null)
            {
                return;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in _rowCache)
            {
                if (filter is not null && !MatchesPredicate(row, filter))
                {
                    continue; // the predicate keeps this row out of the index
                }

                if (GetTupleKey(row, ordinals) is { } key && !seen.Add(key))
                {
                    throw new InvalidOperationException(
                        $"UNIQUE constraint failed: {string.Join(", ", ordinals.Select(i => $"{Name}.{Columns[i]}"))}");
                }
            }
        }
    }

    /// <summary>
    /// Whether inserting <paramref name="row"/> would violate the modelled primary key or a declared UNIQUE key set —
    /// what SQLite's <c>INSERT OR IGNORE</c> skips the row for.
    /// </summary>
    /// <param name="row">The row about to be inserted.</param>
    /// <returns><see langword="true"/> when the row conflicts with a row already stored.</returns>
    internal bool InsertWouldConflict(Dictionary<string, object> row)
    {
        ArgumentNullException.ThrowIfNull(row);
        EnsureCacheLoaded();

        lock (_tableLock)
        {
            if (KeysModelled && PrimaryKeyColumnIndexes.Count > 0 &&
                GetTupleKey(row) is { } tupleKey && _pkTupleKeys.Contains(tupleKey))
            {
                return true;
            }

            EnsureUniqueKeySets();
            foreach (var set in _uniqueKeySets.Values)
            {
                if (set.Covers(this, row) && GetTupleKey(row, set.Columns) is { } key && set.Keys.Contains(key))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Deletes every row <paramref name="row"/> conflicts with — the row holding the same primary-key tuple, or the row
    /// holding a declared UNIQUE key set of the new row — as SQLite's <c>INSERT OR REPLACE</c> does before it inserts.
    /// </summary>
    /// <param name="row">The row about to be inserted.</param>
    /// <returns>The number of rows removed.</returns>
    internal int DeleteRowsConflictingWithInsert(Dictionary<string, object> row)
    {
        ArgumentNullException.ThrowIfNull(row);
        EnsureCacheLoaded();

        int removed = 0;
        lock (_tableLock)
        {
            // Collected before anything is removed: the lookups read the sets the removal updates.
            List<Dictionary<string, object>> conflicts = [];
            if (KeysModelled && PrimaryKeyColumnIndexes.Count > 0 &&
                GetTupleKey(row) is { } tupleKey && _pkTupleKeys.Contains(tupleKey))
            {
                foreach (var existing in _rowCache.Where(existing => string.Equals(GetTupleKey(existing), tupleKey, StringComparison.Ordinal)))
                {
                    conflicts.Add(existing);
                }
            }

            EnsureUniqueKeySets();
            foreach (var set in _uniqueKeySets.Values)
            {
                if (!set.Covers(this, row))
                {
                    continue; // issue #936: a filtered list does not cover a row its predicate excludes
                }

                var key = GetTupleKey(row, set.Columns);
                if (key is null || !set.Keys.Contains(key))
                {
                    continue;
                }

                foreach (var existing in _rowCache.Where(existing => string.Equals(GetTupleKey(existing, set.Columns), key, StringComparison.Ordinal)))
                {
                    conflicts.Add(existing);
                }
            }

            if (conflicts.Count == 0)
            {
                return 0;
            }

            HashSet<Dictionary<string, object>> seen = new(ReferenceEqualityComparer.Instance);
            foreach (var existing in conflicts)
            {
                if (!seen.Add(existing))
                {
                    continue;
                }

                UnindexRow(existing);
                _rowCache.Remove(existing);
                removed++;
            }

            _isDirty = true;
        }

        if (AutoFlush && !_isInTransaction)
        {
            FlushCache();
        }

        return removed;
    }

    /// <summary>Drops the cached unique-key sets, so the next write rebuilds them from the current schema.</summary>
    internal void InvalidateUniqueKeySets() => _uniqueKeySetsBuilt = false;

    /// <summary>
    /// The primary-key key (<see cref="GetPkKey"/>) of the row <paramref name="row"/> conflicts with — the modelled
    /// primary-key tuple or a declared UNIQUE key set — or <see langword="null"/> when it conflicts with none.
    /// <c>ON CONFLICT DO NOTHING/DO UPDATE</c> use it to find the row to skip or update; it is the single-file form of
    /// <c>Table.TryGetConflictingUniquePrimaryKey</c>.
    /// </summary>
    /// <param name="row">The row about to be inserted.</param>
    /// <param name="conflictTargetColumns">The <c>ON CONFLICT (columns)</c> target, or empty for every conflict.</param>
    /// <returns>The conflicting row's primary-key key, or <see langword="null"/>.</returns>
    internal string? FindConflictingPrimaryKeyKey(
        Dictionary<string, object> row,
        IReadOnlyList<string>? conflictTargetColumns = null)
    {
        ArgumentNullException.ThrowIfNull(row);
        EnsureCacheLoaded();
        var targets = conflictTargetColumns ?? [];
        bool restrictToTarget = targets.Count > 0;

        lock (_tableLock)
        {
            if (FindConflictingKeyTuple(row, targets) is { } primaryKey)
            {
                return primaryKey;
            }

            return FindConflictingUniqueKey(row, restrictToTarget, targets);
        }
    }

    /// <summary>The <c>GetPkKey</c> of the row whose modelled primary-key tuple <paramref name="row"/> repeats, or null.</summary>
    /// <param name="row">The row about to be inserted.</param>
    /// <param name="targets">The conflict target columns, or empty for every key.</param>
    /// <returns>The conflicting row's primary-key key, or <see langword="null"/>.</returns>
    private string? FindConflictingKeyTuple(Dictionary<string, object> row, IReadOnlyList<string> targets)
    {
        if (!KeysModelled || PrimaryKeyColumnIndexes.Count == 0 ||
            !MatchesConflictTarget([.. PrimaryKeyColumnIndexes.Select(i => Columns[i])], targets))
        {
            return null;
        }

        if (GetTupleKey(row) is not { } tupleKey || !_pkTupleKeys.Contains(tupleKey))
        {
            return null;
        }

        return _rowCache
            .Where(existing => string.Equals(GetTupleKey(existing), tupleKey, StringComparison.Ordinal))
            .Select(existing => GetPkKey(existing))
            .FirstOrDefault();
    }

    /// <summary>The <c>GetPkKey</c> of the row whose declared UNIQUE key set <paramref name="row"/> repeats, or null.</summary>
    /// <param name="row">The row about to be inserted.</param>
    /// <param name="restrictToTarget">Whether the clause names conflict target columns.</param>
    /// <param name="targets">The conflict target columns.</param>
    /// <returns>The conflicting row's primary-key key, or <see langword="null"/>.</returns>
    private string? FindConflictingUniqueKey(
        Dictionary<string, object> row,
        bool restrictToTarget,
        IReadOnlyList<string> targets)
    {
        EnsureUniqueKeySets();
        foreach (var set in _uniqueKeySets.Values)
        {
            if (restrictToTarget && !MatchesConflictTarget(set.ColumnNames, targets))
            {
                continue;
            }

            if (!set.Covers(this, row))
            {
                continue; // issue #936: a filtered list does not cover a row its predicate excludes
            }

            var key = GetTupleKey(row, set.Columns);
            if (key is null || !set.Keys.Contains(key))
            {
                continue;
            }

            return _rowCache
                .Where(existing => string.Equals(GetTupleKey(existing, set.Columns), key, StringComparison.Ordinal))
                .Select(existing => GetPkKey(existing))
                .FirstOrDefault();
        }

        return null;
    }

    /// <summary>
    /// Whether a key column list matches an <c>ON CONFLICT (columns)</c> target: an empty target matches every key,
    /// otherwise the target lists exactly the key's columns in order (SQLite matches the conflict target's columns).
    /// </summary>
    /// <param name="columnNames">The key's column names.</param>
    /// <param name="targets">The conflict target's column names.</param>
    /// <returns><see langword="true"/> when a conflict on this key reacts to the clause.</returns>
    private static bool MatchesConflictTarget(IReadOnlyList<string> columnNames, IReadOnlyList<string> targets)
    {
        if (targets.Count == 0)
        {
            return true;
        }

        // The same columns in any order, as SQLite matches a target: ON CONFLICT (b, a) names PRIMARY KEY (a, b).
        return columnNames.Count == targets.Count &&
            columnNames.All(column => targets.Contains(column, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Rebuilds the enforced unique column lists from the schema's <c>UNIQUE</c> constraints and the declared unique
    /// indexes, filling each set from the rows currently held.
    /// </summary>
    private void EnsureUniqueKeySets()
    {
        if (_uniqueKeySetsBuilt)
        {
            return;
        }

        _uniqueKeySetsBuilt = true;
        _uniqueKeySets.Clear();

        var declared = new List<(IReadOnlyList<string> Columns, string? Filter)>();
        foreach (var constraint in UniqueConstraints)
        {
            declared.Add((constraint, null));
        }

        foreach (var definition in RegisteredIndexDefinitions)
        {
            if (definition.IsUnique && definition.Columns is { Count: > 0 } columns)
            {
                // Issue #936: a filtered UNIQUE index is a unique list over the rows its predicate selects.
                declared.Add((columns, string.IsNullOrWhiteSpace(definition.Filter) ? null : definition.Filter));
            }
        }

        foreach (var (columns, filter) in declared)
        {
            var ordinals = ResolveColumns(columns, throwOnUnknownColumn: false);
            if (ordinals is null)
            {
                continue;
            }

            var set = new UniqueKeySet(
                ordinals,
                [.. ordinals.Select(i => Columns[i])],
                string.Join(", ", ordinals.Select(i => $"{Name}.{Columns[i]}")),
                filter);

            foreach (var row in _rowCache)
            {
                if (!set.Covers(this, row))
                {
                    continue; // the predicate keeps this row out of the index
                }

                if (GetTupleKey(row, ordinals) is { } key)
                {
                    // A file written before this was enforced may already hold duplicates. The set describes what is there
                    // instead of making the database unopenable; every new write is checked strictly.
                    set.Keys.Add(key);
                }
            }

            // A filtered index and a plain one can span the same columns, so the set is keyed by what it actually
            // enforces; the display name stays the SQLite-shaped one for the error message.
            _uniqueKeySets[filter is null ? set.DisplayName : $"{set.DisplayName} WHERE {filter}"] = set;
        }
    }

    /// <summary>Resolves column names to ordinals, or returns <see langword="null"/> when one of them is unknown.</summary>
    /// <param name="columns">The column names.</param>
    /// <param name="throwOnUnknownColumn">Whether an unknown name throws instead of returning <see langword="null"/>.</param>
    private int[]? ResolveColumns(IReadOnlyList<string> columns, bool throwOnUnknownColumn)
    {
        var ordinals = new int[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            var index = Columns.FindIndex(column => string.Equals(column, columns[i], StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                if (throwOnUnknownColumn)
                {
                    throw new InvalidOperationException($"table {Name} has no column named {columns[i]}");
                }

                return null;
            }

            ordinals[i] = index;
        }

        return ordinals;
    }

    /// <summary>
    /// The last key value this table handed out or observed, so a copy can continue the sequence instead of restarting it.
    /// </summary>
    /// <remarks>
    /// Single-file storage keeps one generator per table; directory storage keeps one per auto column. This is the
    /// table-wide value, which is what a table-wide generator means.
    /// </remarks>
    internal long AutoIncrementLastUsed => _nextId - _identityStep;

    /// <summary>Raises the key generator so the next value it hands out is above <paramref name="lastUsed"/>.</summary>
    /// <param name="lastUsed">The last value the sequence has used.</param>
    internal void ApplyAutoIncrementLastUsed(long lastUsed)
    {
        if (_identityStep >= 0)
        {
            if (lastUsed + _identityStep >= _nextId)
            {
                _nextId = lastUsed + _identityStep;
            }
        }
        else if (lastUsed + _identityStep <= _nextId)
        {
            _nextId = lastUsed + _identityStep;
        }
    }

    /// <summary>
    /// Keeps the generator above the keys a row already carries (see <see cref="IndexRow"/>).
    /// </summary>
    /// <param name="row">The row entering the table.</param>
    private void ObserveAutoValues(Dictionary<string, object> row)
    {
        for (int i = 0; i < Columns.Count && i < ColumnTypes.Count; i++)
        {
            var generated = (IsAuto.Count > i && IsAuto[i]) || i == PrimaryKeyIndex;
            if (!generated || !row.TryGetValue(Columns[i], out var value) || value is null or DBNull)
            {
                continue;
            }

            var numeric = value switch
            {
                int intValue => intValue,
                long longValue => longValue,
                _ => (long?)null,
            };

            if (numeric is { } lastUsed)
            {
                long next = lastUsed + _identityStep;
                if (_identityStep >= 0 ? next > _nextId : next < _nextId)
                {
                    _nextId = next;
                }
            }
        }
    }

    /// <summary>Adds a row to the primary-key index (no-op without a PK or null PK).</summary>
    private void IndexRow(Dictionary<string, object> row)
    {
        // A row that arrives with an explicit key — a SQL INSERT that names the column, a logical copy, a reopened file —
        // must not be handed out again by the generator. It used to keep counting from 1 in that case, so the next
        // generated key collided with an existing row ("UNIQUE constraint failed") instead of continuing the sequence.
        ObserveAutoValues(row);

        var key = GetPkKey(row);
        if (key is not null)
        {
            if (!_pkIndex.TryGetValue(key, out var list))
            {
                list = new List<Dictionary<string, object>>(1);
                _pkIndex[key] = list;
            }

            list.Add(row);
        }

        var tupleKey = GetTupleKey(row);
        if (tupleKey is not null)
        {
            _pkTupleKeys.Add(tupleKey);
        }

        // The declared unique column lists are kept in step with the rows, so an INSERT is a membership test rather than
        // a scan (single-file storage has no index objects to do this for it).
        foreach (var set in _uniqueKeySets.Values)
        {
            if (!set.Covers(this, row))
            {
                continue; // issue #936: a row the predicate excludes holds no key in a filtered list
            }

            if (GetTupleKey(row, set.Columns) is { } uniqueKey)
            {
                set.Keys.Add(uniqueKey);
            }
        }
    }

    /// <summary>Removes a row from the primary-key index. <paramref name="key"/> is the key to
    /// remove under (defaults to the row's current PK key) — pass the OLD key when the row's PK
    /// value has already been changed.</summary>
    private void UnindexRow(Dictionary<string, object> row, string? key = null)
    {
        key ??= GetPkKey(row);
        if (key is not null && _pkIndex.TryGetValue(key, out var list))
        {
            list.Remove(row);
            if (list.Count == 0)
            {
                _pkIndex.Remove(key);
            }
        }

        var tupleKey = GetTupleKey(row);
        if (tupleKey is not null)
        {
            _pkTupleKeys.Remove(tupleKey);
        }

        foreach (var set in _uniqueKeySets.Values)
        {
            if (!set.Covers(this, row))
            {
                continue; // issue #936: a row the predicate excludes holds no key in a filtered list
            }

            if (GetTupleKey(row, set.Columns) is { } uniqueKey)
            {
                set.Keys.Remove(uniqueKey);
            }
        }
    }

    /// <summary>
    /// Rebuilds the row indexes — the primary-key map, its tuple set and the declared unique column lists — from the
    /// current row cache (cache load / rollback).
    /// </summary>
    private void RebuildPkIndex()
    {
        _pkIndex.Clear();
        _pkTupleKeys.Clear();
        foreach (var row in _rowCache)
        {
            IndexRow(row);
        }

        // The unique sets are derived from the same rows: drop and re-derive them, so a rollback cannot leave a key
        // belonging to a row that no longer exists.
        _uniqueKeySetsBuilt = false;
        EnsureUniqueKeySets();
    }

    /// <summary>
    /// Tries to parse an exact <c>pk = value</c> equality. Returns false for compound / range /
    /// special-syntax conditions (the caller falls back to the full scan).
    /// </summary>
    private bool TryParsePkEquality(string condition, out string? value)
    {
        value = null;
        if (PrimaryKeyIndex < 0 || string.IsNullOrWhiteSpace(condition))
            return false;

        var trimmed = condition.Trim();
        if (!IsSimplePkEqualityText(trimmed))
        {
            return false;
        }

        int eq = trimmed.IndexOf('=');
        if (eq <= 0 || trimmed.IndexOf('=', eq + 1) >= 0)
            return false;

        var col = trimmed[..eq].Trim().Trim('"', '[', ']', '`');
        if (!string.Equals(col, Columns[PrimaryKeyIndex], StringComparison.OrdinalIgnoreCase))
            return false;

        var val = trimmed[(eq + 1)..].Trim();
        if (val.Length == 0)
            return false;

        if ((val.StartsWith('\'') && val.EndsWith('\'')) ||
            (val.StartsWith('"') && val.EndsWith('"')))
        {
            val = SqlLiteralScanner.Unquote(val);
        }

        if (ColumnTypes[PrimaryKeyIndex] is DataType.Integer or DataType.Long)
        {
            var normalized = NormalizeNumericPrimaryKey(val);
            if (normalized is null)
            {
                return false;
            }

            val = normalized;
        }

        value = val;
        return true;
    }

    private static bool IsSimplePkEqualityText(string trimmed) =>
        !trimmed.Contains(" AND ", StringComparison.OrdinalIgnoreCase) &&
        !trimmed.Contains(" OR ", StringComparison.OrdinalIgnoreCase) &&
        !trimmed.Contains(" IN ", StringComparison.OrdinalIgnoreCase) &&
        !trimmed.Contains("LIKE", StringComparison.OrdinalIgnoreCase) &&
        !trimmed.Contains("BETWEEN", StringComparison.OrdinalIgnoreCase) &&
        !trimmed.Contains(" IS ", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Normalizes a numeric primary-key literal to the row's canonical ToString() form so <c>pk = 05</c> resolves the
    /// same index key ("5") as <c>pk = 5</c>, and SQLite's numeric affinity applies too: <c>pk = '1.0'</c> is the
    /// integer 1, so a quoted numeric literal normalizes to "1" instead of looking up the absent key "1.0". Returns
    /// <see langword="null"/> for a value that is not an integral number, leaving it to the full scan.
    /// </summary>
    private static string? NormalizeNumericPrimaryKey(string value)
    {
        var literal = SqlScalarExpression.ParseComparisonLiteral(value);
        if (literal is long longValue)
        {
            return longValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (literal is double realValue &&
            Math.Abs(realValue - Math.Truncate(realValue)) < 0.0000001 &&
            realValue >= long.MinValue && realValue <= long.MaxValue)
        {
            return ((long)realValue).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return null;
    }

    /// <summary>
    /// Whether the PK column's string form is a stable, canonical representation that can be
    /// compared against SQL literals for index lookups. String, Integer, Long, Boolean, Guid and
    /// Ulid are canonical; DateTime / Real / Decimal / Blob are not (culture / format), so those
    /// fall back to the full scan.
    /// </summary>
    private bool IsPkIndexLookupSafe()
    {
        if (PrimaryKeyIndex < 0 || PrimaryKeyIndex >= ColumnTypes.Count)
            return false;

        return ColumnTypes[PrimaryKeyIndex] is DataType.String or DataType.Integer or DataType.Long
            or DataType.Boolean or DataType.Guid or DataType.Ulid;
    }

    /// <summary>
    /// Enforces NOT NULL as the directory-mode table does. Up to 2.1.4 the single-file table never checked it, so a NULL
    /// went into a NOT NULL column.
    /// </summary>
    private void ValidateNotNull(Dictionary<string, object> row, int? rowIndex)
    {
        for (int i = 0; i < Columns.Count && i < IsNotNull.Count; i++)
        {
            if (IsNotNull[i] && (!row.TryGetValue(Columns[i], out var value) || value is null or DBNull))
            {
                throw new InvalidOperationException(rowIndex is null
                    ? $"Column '{Columns[i]}' cannot be NULL"
                    : $"Column '{Columns[i]}' cannot be NULL in row {rowIndex}");
            }
        }
    }

    /// <summary>
    /// Enforces the column-level and table-level CHECK constraints, as the directory-mode table does.
    /// <para>
    /// Up to 2.3.7 the single-file table evaluated neither: a <c>CREATE TABLE … CHECK (…)</c> parsed, was stored in the
    /// in-memory schema and never checked, so single-file storage accepted rows SQLite rejects — in the very session
    /// that declared the constraint, not only after a reopen. One resolver covers every write path (INSERT, batch
    /// INSERT and the shared UPDATE applier), so no path can silently skip it.
    /// </para>
    /// </summary>
    /// <param name="row">The row as it would be written.</param>
    private void ValidateCheckConstraints(Dictionary<string, object> row)
    {
        // Issue #957: a declared json column is TEXT whose value must be well-formed JSON — the tier-0 model's test,
        // on every write path, exactly as the directory-mode table does.
        SharpCoreDB.Services.JsonColumnGuard.ValidateRow(this, row);

        if (!HasCheckConstraints)
        {
            return;
        }

        for (int i = 0; i < ColumnCheckExpressions.Count && i < Columns.Count; i++)
        {
            var expression = ColumnCheckExpressions[i];
            if (expression is not null && !TypeConverter.EvaluateCheckConstraint(expression, row, ColumnTypes))
            {
                throw new InvalidOperationException($"CHECK constraint violation for column '{Columns[i]}'");
            }
        }

        var violatedExpression = TableCheckConstraints.FirstOrDefault(
            expression => !TypeConverter.EvaluateCheckConstraint(expression, row, ColumnTypes));
        if (violatedExpression is not null)
        {
            throw new InvalidOperationException($"Table CHECK constraint violation: {violatedExpression}");
        }
    }

    /// <summary>Whether this table declares any CHECK constraint. Allocates nothing.</summary>
    private bool HasCheckConstraints
    {
        get
        {
            if (TableCheckConstraints.Count > 0)
            {
                return true;
            }

            foreach (var expression in ColumnCheckExpressions) // NOSONAR:S3267 - write hot path: LINQ would allocate
            {
                if (expression is not null)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Returns the first NOT NULL column an UPDATE would set to NULL, or <c>null</c>.</summary>
    private string? FindNotNullViolation(Dictionary<string, object> updates)
    {
        foreach (var (column, value) in updates)
        {
            if (value is not (null or DBNull))
            {
                continue;
            }

            int index = Columns.FindIndex(c => c.Equals(column, StringComparison.OrdinalIgnoreCase));
            if (index >= 0 && index < IsNotNull.Count && IsNotNull[index])
            {
                return Columns[index];
            }
        }

        return null;
    }

    /// <summary>
    /// The declared default of the column at <paramref name="i"/>: its <c>DEFAULT</c> expression evaluated now, its
    /// constant <c>DEFAULT</c>, or NULL.
    /// </summary>
    private object DeclaredDefault(int i)
    {
        if (i < DefaultExpressions.Count && DefaultExpressions[i] is { } expression)
        {
            // A DEFAULT expression is evaluated per row, as SQLite does (issue #546).
            return TypeConverter.CoerceToType(TypeConverter.EvaluateDefaultExpression(expression, ColumnTypes[i]), ColumnTypes[i]);
        }

        if (DefaultValues.Count > i && DefaultValues[i] is { } declared)
        {
            // A folded constant default (`DEFAULT (2 * 3)`) arrives as the folded CLR type, which is
            // not necessarily the column's — the writer requires the column's own type (issue #546).
            return TypeConverter.CoerceToType(declared, ColumnTypes[i]);
        }

        return DBNull.Value;
    }

    /// <inheritdoc />
    /// <remarks>
    /// An auto or identity column, and an INTEGER/Long primary key (the rowid an INSERT generates), takes the next value
    /// of the table's generator, which the stored rows carry across a reopen; any other column its declared default.
    /// </remarks>
    object IColumnDefaultSource.ResolveColumnDefault(int ordinal)
    {
        bool generated = (IsAuto.Count > ordinal && IsAuto[ordinal]) ||
                         (ordinal == PrimaryKeyIndex && ColumnTypes[ordinal] is DataType.Integer or DataType.Long);
        if (!generated)
        {
            return DeclaredDefault(ordinal);
        }

        // The generator is restored from the stored rows when the cache loads.
        EnsureCacheLoaded();
        lock (_tableLock)
        {
            return GenerateAutoValue(ColumnTypes[ordinal], ordinal);
        }
    }

    private void ApplyDefaults(Dictionary<string, object> row)
    {
        bool columnAdded = false;
        for (int i = 0; i < Columns.Count; i++)
        {
            var col = Columns[i];
            if (Constants.PersistenceConstants.IsVirtualRowIdColumnName(col))
            {
                if (!row.TryGetValue(col, out var existingVirtual) || existingVirtual is null or DBNull)
                {
                    columnAdded |= !row.ContainsKey(col);
                    row[col] = NextVirtualRowId();
                }

                continue;
            }

            // Check IsAuto flag, with fallback to PrimaryKeyIndex for AUTO PK columns
            bool shouldAuto = (IsAuto.Count > i && IsAuto[i]) ||
                              (i == PrimaryKeyIndex && PrimaryKeyIndex >= 0);
            if (!row.TryGetValue(col, out var existing))
            {
                columnAdded = true;
                row[col] = shouldAuto ? GenerateAutoValue(ColumnTypes[i], i) : DeclaredDefault(i);
            }
            else if (shouldAuto && existing is null or DBNull)
            {
                // SQLite assigns a generated key for an explicit NULL: INSERT INTO t VALUES (NULL, 'x').
                // Directory storage does the same; single-file storage stored the NULL and failed NOT NULL.
                row[col] = GenerateAutoValue(ColumnTypes[i], i);
            }
        }

        // A column the statement omitted was appended after the supplied ones; SELECT * lists a row's keys in
        // insertion order, so put the row back in declared column order (directory storage already answers so).
        if (columnAdded)
        {
            RestoreDeclaredColumnOrder(row);
        }

        // Computed columns (`GENERATED ALWAYS AS (expr)`) are evaluated over the row the statement leaves — after
        // defaults and auto keys — so an expression can read them.
        if (GeneratedColumnEvaluator.AnyGenerated(GeneratedColumnExpressions))
        {
            GeneratedColumnEvaluator.Apply(Columns, GeneratedColumnExpressions, ColumnTypes, row);
        }
    }

    private void RestoreDeclaredColumnOrder(Dictionary<string, object> row)
    {
        var ordered = new List<KeyValuePair<string, object>>(row.Count);
        foreach (var column in Columns)
        {
            if (row.TryGetValue(column, out var value))
            {
                ordered.Add(new(column, value));
            }
        }

        foreach (var pair in row.Where(pair => !Columns.Contains(pair.Key, row.Comparer ?? StringComparer.Ordinal)))
        {
            ordered.Add(pair);
        }

        row.Clear();
        foreach (var pair in ordered)
        {
            row[pair.Key] = pair.Value;
        }
    }

    /// <summary>
    /// Returns the per-row SET values with every computed column added, evaluated over the row as the statement leaves
    /// it; answers <paramref name="updates"/> unchanged when the table declares no computed column.
    /// </summary>
    private Dictionary<string, object> WithGeneratedColumns(Dictionary<string, object> row, Dictionary<string, object> updates)
    {
        if (!GeneratedColumnEvaluator.AnyGenerated(GeneratedColumnExpressions))
        {
            return updates;
        }

        var prospective = new Dictionary<string, object>(row, row.Comparer);
        foreach (var (column, value) in updates)
        {
            prospective[column] = value;
        }

        GeneratedColumnEvaluator.Apply(Columns, GeneratedColumnExpressions, ColumnTypes, prospective);

        var values = new Dictionary<string, object>(updates, updates.Comparer);
        for (int i = 0; i < GeneratedColumnExpressions.Count && i < Columns.Count; i++)
        {
            if (string.IsNullOrEmpty(GeneratedColumnExpressions[i]))
            {
                continue;
            }

            var column = Columns[i];
            if (prospective.TryGetValue(column, out var computed))
            {
                values[column] = computed;
            }
        }

        return values;
    }

    private object GenerateAutoValue(DataType type, int columnIndex)
    {
        long step = columnIndex == _identityColumnIndex ? _identityStep : 1;
        long Next()
        {
            long value = _nextId;
            _nextId += step;
            return value;
        }

        return type switch
        {
            DataType.Ulid => Ulid.NewUlid(),
            DataType.Guid => Guid.NewGuid(),
            DataType.Integer => (int)Next(),
            DataType.Long => Next(),
            _ => Next(),
        };
    }

    /// <summary>
    /// The next SQLite-style virtual rowid for this table: <c>max(__scdb_vrowid) + 1</c>, or 1 when no row has
    /// one yet. The mapping is persisted per row, so a reopen computes the same next value.
    /// </summary>
    private long NextVirtualRowId()
    {
        EnsureCacheLoaded();
        return NextVirtualRowIdLocked();
    }

    private void ObserveVirtualRowId(Dictionary<string, object> row)
    {
        if (_virtualRowIdMaxCache < 0)
        {
            return;
        }

        string? column = Columns.Find(Constants.PersistenceConstants.IsVirtualRowIdColumnName);
        if (column is not null && row.TryGetValue(column, out var value) && value is not null and not DBNull &&
            long.TryParse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
                System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long id))
        {
            _virtualRowIdMaxCache = Math.Max(_virtualRowIdMaxCache, id);
        }
    }

    private void InvalidateVirtualRowIdCache() => _virtualRowIdMaxCache = -1;

    /// <inheritdoc />
    public void Flush() => FlushCache();

    /// <inheritdoc />
    /// <remarks>No-op for single-file tables: the storage provider handles all I/O.</remarks>
    public void InitializeStorageEngine() { }

    /// <inheritdoc />
    /// <remarks>
    /// Single-file storage has no physical index engine, but it does keep the <b>declared</b> index definitions (see
    /// <see cref="RegisteredIndexDefinitions"/>), so <c>CREATE INDEX IF NOT EXISTS</c> and <c>IndexExists()</c> answer
    /// the same thing in every handle instead of forgetting the index on the next open.
    /// </remarks>
    public bool HasIndex(string nameOrColumn)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nameOrColumn);

        lock (this._indexDefinitionLock)
        {
            foreach (var definition in this._indexDefinitions)
            {
                if (definition.Name is { } name && name.Equals(nameOrColumn, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if ((definition.Columns ?? []).Any(column => column.Equals(nameOrColumn, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <inheritdoc />
    public IReadOnlyList<PersistedIndexDto> RegisteredIndexDefinitions
    {
        get
        {
            lock (this._indexDefinitionLock)
            {
                return [.. this._indexDefinitions];
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// No physical index is built here (single-file storage has none), but a <c>VECTOR</c> definition mirrors its three
    /// <c>vector_index:*</c> keys so the metadata readers and the catalogue agree.
    /// </remarks>
    public void RegisterIndexDefinition(PersistedIndexDto definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name);

        lock (this._indexDefinitionLock)
        {
            this._indexDefinitions.RemoveAll(existing =>
                string.Equals(existing.Name, definition.Name, StringComparison.OrdinalIgnoreCase));
            this._indexDefinitions.Add(definition);
        }

        // A unique definition changes what the table enforces, so the derived sets are rebuilt on the next write.
        this.InvalidateUniqueKeySets();
        this._vectorIndexColumnCache = null; // issue #963: the set of vector-indexed columns may have changed

        if (definition.Kind == PersistedIndexDto.VectorKind && definition.Columns is { Count: > 0 } columns)
        {
            var column = columns[0];
            this.SetMetadata($"vector_index:{column}:name", definition.Name);
            this.SetMetadata($"vector_index:{column}:type", definition.Algorithm ?? "FLAT");
            if (!string.IsNullOrWhiteSpace(definition.Sql))
            {
                this.SetMetadata($"vector_index:{column}:sql", definition.Sql);
            }
        }
    }

    /// <inheritdoc />
    public bool RemoveIndexDefinition(string indexName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);

        PersistedIndexDto? removed;
        lock (this._indexDefinitionLock)
        {
            removed = this._indexDefinitions.FirstOrDefault(existing =>
                string.Equals(existing.Name, indexName, StringComparison.OrdinalIgnoreCase));

            if (removed is null)
            {
                return false;
            }

            this._indexDefinitions.Remove(removed);
            this._vectorIndexColumnCache = null; // issue #963: the set of vector-indexed columns may have changed
        }

        foreach (var column in removed.Columns ?? [])
        {
            this.RemoveMetadata($"vector_index:{column}:name");
            this.RemoveMetadata($"vector_index:{column}:type");
            this.RemoveMetadata($"vector_index:{column}:sql");
        }

        // A dropped unique definition is no longer enforced: the derived sets are rebuilt from what is left.
        this.InvalidateUniqueKeySets();

        return true;
    }

    /// <summary>
    /// Registers every persisted definition — the load path — so a reopened single-file database reports the same
    /// catalogue it had when the index was declared.
    /// </summary>
    /// <param name="definitions">The definitions read back from the catalog block.</param>
    internal void RestoreIndexDefinitions(IEnumerable<PersistedIndexDto>? definitions)
    {
        foreach (var definition in definitions ?? [])
        {
            this.RegisterIndexDefinition(definition);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Applies a DDL-parsed schema to this single-file table.
    /// The data file path and storage-engine-specific fields (StorageMode, Index) are
    /// stored for schema completeness but do not affect runtime behaviour since
    /// the storage provider manages all persistence.
    /// </remarks>
    public void ApplySchema(TableSchemaDefinition schema)
    {
        ArgumentNullException.ThrowIfNull(schema);

        Columns = schema.Columns;
        ColumnTypes = schema.ColumnTypes;
        IsAuto = schema.IsAuto;
        PrimaryKeyIndex = schema.PrimaryKeyIndex;
        HasInternalRowId = schema.HasInternalRowId;
        DataFile = schema.DataFilePath;
        StorageMode = schema.StorageMode;
        IsNotNull = schema.IsNotNull;
        DefaultValues = schema.DefaultValues;
        UniqueConstraints = schema.UniqueConstraints;
        ForeignKeys = schema.ForeignKeys;
        DefaultExpressions = schema.DefaultExpressions;
        ColumnCheckExpressions = schema.ColumnCheckExpressions;
        GeneratedColumnExpressions = schema.GeneratedColumnExpressions is null ? [] : [.. schema.GeneratedColumnExpressions];
        ColumnGenerationKinds = schema.ColumnGenerationKinds is null ? [] : [.. schema.ColumnGenerationKinds];
        TableCheckConstraints = schema.TableCheckConstraints;
        TableCheckConstraintNames = schema.TableCheckConstraintNames is null ? [] : [.. schema.TableCheckConstraintNames];
        ColumnCollations = schema.ColumnCollations;
        ColumnLocaleNames = schema.ColumnLocaleNames;
        ApplyIdentityOptions(schema.AutoIncrementSeeds, schema.AutoIncrementSteps);
    }

    /// <summary>
    /// Migrates a pre-existing keyless table to the hidden row identity columns of spec 010 (Phase 5): adds
    /// <c>_rowid</c> (ULID) when a legacy single-file table lacks it and, when requested, appends and backfills
    /// the persisted virtual integer rowid <c>__scdb_vrowid</c>.
    /// </summary>
    /// <param name="addVirtualIntegerRowId">Whether to add/backfill the virtual integer rowid mapping.</param>
    /// <returns>What changed and how many rows received a new hidden value.</returns>
    internal SingleFileRowIdMigration MigrateHiddenRowIdColumns(bool addVirtualIntegerRowId)
    {
        EnsureCacheLoaded();

        bool schemaChanged = false;
        int ulidBackfilled = 0;
        int virtualBackfilled = 0;

        lock (_tableLock)
        {
            bool keyless = HasInternalRowId || (PrimaryKeyIndex < 0 && PrimaryKeyColumnIndexes.Count == 0);
            if (!keyless)
            {
                return default;
            }

            if (!HasInternalRowId)
            {
                schemaChanged = AddLegacyRowIdColumnLocked(out ulidBackfilled);
            }

            if (addVirtualIntegerRowId)
            {
                schemaChanged |= EnsureVirtualRowIdColumnLocked();
                virtualBackfilled = BackfillVirtualRowIdsLocked();
            }

            if (schemaChanged)
            {
                _fixedWidthLayout = null;
                RebuildPkIndex();
            }

            if (schemaChanged || ulidBackfilled > 0 || virtualBackfilled > 0)
            {
                _isDirty = true;
                InvalidateVirtualRowIdCache();
            }
        }

        if (AutoFlush && !_isInTransaction)
        {
            FlushCache();
        }

        return new SingleFileRowIdMigration(schemaChanged, ulidBackfilled, virtualBackfilled);
    }

    /// <summary>
    /// Makes <paramref name="keyColumns"/> the table's primary key, as <c>CREATE TABLE … PRIMARY KEY</c> would have
    /// (<c>ALTER TABLE … ADD PRIMARY KEY</c>, issue #874 follow-up): the hidden <c>_rowid</c> and the virtual integer
    /// rowid leave the schema and every cached row, every key column is recorded (the last one is the storage key, as
    /// for a declared composite key) and made NOT NULL, and the key index is rebuilt. The caller has validated that the
    /// stored keys are unique and not NULL; the rows are rewritten on the next flush.
    /// </summary>
    /// <param name="keyColumns">The key columns, in key order.</param>
    internal void PromoteToPrimaryKey(IReadOnlyList<string> keyColumns)
    {
        ArgumentNullException.ThrowIfNull(keyColumns);

        EnsureCacheLoaded();
        lock (_tableLock)
        {
            if (!HasInternalRowId)
            {
                throw new InvalidOperationException($"multiple primary keys for table \"{Name}\" are not allowed");
            }

            RemoveHiddenColumnLocked(Constants.PersistenceConstants.VirtualRowIdColumnName);
            RemoveHiddenColumnLocked(Constants.PersistenceConstants.InternalRowIdColumnName);
            HasInternalRowId = false;

            var ordinals = keyColumns
                .Select(column => Columns.FindIndex(c => c.Equals(column, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            PrimaryKeyColumnIndexes = ordinals;
            PrimaryKeyIndex = ordinals[^1];
            KeysModelled = true;
            foreach (var ordinal in ordinals)
            {
                IsNotNull[ordinal] = true;
            }

            _fixedWidthLayout = null;
            InvalidateVirtualRowIdCache();
            RebuildPkIndex();
            _isDirty = true;
        }

        if (AutoFlush && !_isInTransaction)
        {
            FlushCache();
        }
    }

    /// <summary>
    /// Drops the table's primary key (<c>ALTER TABLE … DROP CONSTRAINT</c>, issue #874 follow-up): the table is stored as
    /// one created without a key — the hidden ULID <c>_rowid</c> returns at ordinal 0 with a new value per row and is the
    /// storage key again. The former key columns keep their values and their NOT NULL.
    /// </summary>
    internal void DemoteToRowIdKey()
    {
        EnsureCacheLoaded();
        lock (_tableLock)
        {
            if (HasInternalRowId)
            {
                throw new InvalidOperationException($"Table '{Name}' has no primary key to drop.");
            }

            PrimaryKeyColumnIndexes = [];
            PrimaryKeyIndex = -1;
            AddLegacyRowIdColumnLocked(out _);
            _fixedWidthLayout = null;
            InvalidateVirtualRowIdCache();
            RebuildPkIndex();
            _isDirty = true;
        }

        if (AutoFlush && !_isInTransaction)
        {
            FlushCache();
        }
    }

    /// <summary>Removes a hidden row-id column from every per-column list and every cached row.</summary>
    private void RemoveHiddenColumnLocked(string columnName)
    {
        int idx = Columns.FindIndex(c => c.Equals(columnName, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
        {
            return;
        }

        Columns.RemoveAt(idx);
        ColumnTypes.RemoveAt(idx);
        RemoveAtIfPresent(IsAuto, idx);
        RemoveAtIfPresent(AutoIncrementSeeds, idx);
        RemoveAtIfPresent(AutoIncrementSteps, idx);
        RemoveAtIfPresent(IsNotNull, idx);
        RemoveAtIfPresent(DefaultValues, idx);
        RemoveAtIfPresent(DefaultExpressions, idx);
        RemoveAtIfPresent(ColumnCheckExpressions, idx);
        RemoveAtIfPresent(GeneratedColumnExpressions, idx);
        RemoveAtIfPresent(ColumnGenerationKinds, idx);
        RemoveAtIfPresent(ColumnCollations, idx);
        RemoveAtIfPresent(ColumnLocaleNames, idx);
        PrimaryKeyColumnIndexes.Remove(idx);
        for (int i = 0; i < PrimaryKeyColumnIndexes.Count; i++)
        {
            if (PrimaryKeyColumnIndexes[i] > idx)
            {
                PrimaryKeyColumnIndexes[i]--;
            }
        }
        if (PrimaryKeyIndex > idx)
        {
            PrimaryKeyIndex--;
        }

        foreach (var row in _rowCache)
        {
            row.Remove(columnName);
        }
    }

    private static void RemoveAtIfPresent<T>(List<T> list, int idx)
    {
        if (idx < list.Count)
        {
            list.RemoveAt(idx);
        }
    }

    private bool AddLegacyRowIdColumnLocked(out int backfilled)
    {
        bool schemaChanged = false;
        if (Columns.FindIndex(c =>
                c.Equals(Constants.PersistenceConstants.InternalRowIdColumnName, StringComparison.OrdinalIgnoreCase)) < 0)
        {
            Columns.Insert(0, Constants.PersistenceConstants.InternalRowIdColumnName);
            ColumnTypes.Insert(0, DataType.Ulid);
            IsAuto.Insert(0, true);
            AutoIncrementSeeds.Insert(0, 1);
            AutoIncrementSteps.Insert(0, 1);
            IsNotNull.Insert(0, true);
            DefaultValues.Insert(0, null);
            DefaultExpressions.Insert(0, null);
            ColumnCheckExpressions.Insert(0, null);
            GeneratedColumnExpressions.Insert(0, null);
            if (ColumnGenerationKinds.Count > 0)
            {
                ColumnGenerationKinds.Insert(0, null);
            }
            ColumnCollations.Insert(0, CollationType.Binary);
            ColumnLocaleNames.Insert(0, null);
            for (int i = 0; i < PrimaryKeyColumnIndexes.Count; i++)
            {
                PrimaryKeyColumnIndexes[i]++;
            }

            PrimaryKeyColumnIndexes.Insert(0, 0);
            PrimaryKeyIndex = 0;
            KeysModelled = true;
            schemaChanged = true;
        }

        HasInternalRowId = true;
        backfilled = 0;
        foreach (var row in _rowCache)
        {
            if (!row.TryGetValue(Constants.PersistenceConstants.InternalRowIdColumnName, out var value) ||
                value is null or DBNull)
            {
                row[Constants.PersistenceConstants.InternalRowIdColumnName] = Ulid.NewUlid();
                backfilled++;
            }
        }

        return schemaChanged;
    }

    private bool EnsureVirtualRowIdColumnLocked()
    {
        if (Columns.Contains(Constants.PersistenceConstants.VirtualRowIdColumnName, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        Columns.Add(Constants.PersistenceConstants.VirtualRowIdColumnName);
        ColumnTypes.Add(DataType.Long);
        IsAuto.Add(true);
        IsNotNull.Add(true);
        DefaultValues.Add(null);
        DefaultExpressions.Add(null);
        ColumnCheckExpressions.Add(null);
        GeneratedColumnExpressions.Add(null);
        ColumnCollations.Add(CollationType.Binary);
        ColumnLocaleNames.Add(null);
        return true;
    }

    private int BackfillVirtualRowIdsLocked()
    {
        long next = NextVirtualRowIdLocked();
        int backfilled = 0;
        foreach (var row in _rowCache)
        {
            if (!row.TryGetValue(Constants.PersistenceConstants.VirtualRowIdColumnName, out var value) ||
                value is null or DBNull)
            {
                row[Constants.PersistenceConstants.VirtualRowIdColumnName] = next++;
                backfilled++;
            }
        }

        return backfilled;
    }

    private long NextVirtualRowIdLocked()
    {
        if (_virtualRowIdMaxCache < 0)
        {
            long max = 0;
            foreach (var row in _rowCache)
            {
                if (row.TryGetValue(Constants.PersistenceConstants.VirtualRowIdColumnName, out var value) &&
                    value is not null and not DBNull)
                {
                    max = Math.Max(max, Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            _virtualRowIdMaxCache = max;
        }

        return _virtualRowIdMaxCache + 1;
    }

    /// <inheritdoc />
    public void AddColumn(ColumnDefinition columnDef)
    {
        ArgumentNullException.ThrowIfNull(columnDef);

        // A column name is used once per table, case ignored, as SQLite answers "duplicate column name". Without this
        // check the table took a second column of the same name, and every statement naming it read the first.
        if (Columns.Contains(columnDef.Name, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Column '{columnDef.Name}' already exists in table '{Name}'");
        }

        EnsureCacheLoaded();

        // SQLite refuses a NOT NULL column without a default on a table that already holds rows, because the
        // existing rows would violate it immediately.
        if (columnDef.IsNotNull &&
            columnDef.DefaultValue is null &&
            columnDef.DefaultExpression is null &&
            _rowCache.Count > 0)
        {
            throw new InvalidOperationException(
                $"Cannot add the NOT NULL column '{columnDef.Name}' to a non-empty table without a default value.");
        }

        var dataType = ParseDataType(columnDef.DataType);

        Columns.Add(columnDef.Name);
        ColumnTypes.Add(dataType);
        IsAuto.Add(columnDef.IsAutoIncrement);
        AutoIncrementSeeds.Add(columnDef.AutoIncrementSeed);
        AutoIncrementSteps.Add(columnDef.AutoIncrementStep);
        IsNotNull.Add(columnDef.IsNotNull);
        DefaultValues.Add(columnDef.DefaultValue);
        DefaultExpressions.Add(columnDef.DefaultExpression);
        ColumnCheckExpressions.Add(columnDef.CheckExpression);
        GeneratedColumnExpressions.Add(columnDef.GeneratedExpression);
        DataStructures.ColumnGenerationKind.Pad(ColumnGenerationKinds, Columns.Count - 1);
        ColumnGenerationKinds.Add(columnDef.GenerationKind);
        ColumnCollations.Add(columnDef.Collation);
        ColumnLocaleNames.Add(columnDef.LocaleName);

        if (columnDef.IsPrimaryKey)
        {
            PrimaryKeyIndex = Columns.Count - 1;
        }

        if (columnDef.IsUnique)
        {
            UniqueConstraints.Add([columnDef.Name]);
            this.InvalidateUniqueKeySets();
        }

        // SQLite's ALTER TABLE ADD COLUMN gives every existing row the declared default (NULL without one).
        var existingValue = columnDef.DefaultExpression is { } expression
            ? TypeConverter.EvaluateDefaultExpression(expression, dataType) ?? DBNull.Value
            : columnDef.DefaultValue ?? DBNull.Value;
        foreach (var row in _rowCache)
        {
            if (!row.ContainsKey(columnDef.Name))
            {
                row[columnDef.Name] = existingValue;
            }
        }

        // The fixed-width layout is positional: a new column changes every record's shape.
        _fixedWidthLayout = null;
        _isDirty = true;

        if (AutoFlush)
        {
            FlushCache();
        }
    }

    /// <inheritdoc />
    public void DropColumn(string columnName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);

        EnsureCacheLoaded();

        lock (_tableLock)
        {
            var idx = Columns.FindIndex(c => c.Equals(columnName, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
                throw new InvalidOperationException($"Column '{columnName}' does not exist in table '{Name}'.");

            // Cannot drop the primary key column
            if (idx == PrimaryKeyIndex)
                throw new InvalidOperationException($"Cannot drop primary key column '{columnName}'.");

            // Update schema lists
            Columns.RemoveAt(idx);
            ColumnTypes.RemoveAt(idx);
            if (idx < IsAuto.Count) IsAuto.RemoveAt(idx);
            if (idx < AutoIncrementSeeds.Count) AutoIncrementSeeds.RemoveAt(idx);
            if (idx < AutoIncrementSteps.Count) AutoIncrementSteps.RemoveAt(idx);
            if (idx < IsNotNull.Count) IsNotNull.RemoveAt(idx);
            if (idx < DefaultValues.Count) DefaultValues.RemoveAt(idx);
            if (idx < DefaultExpressions.Count) DefaultExpressions.RemoveAt(idx);
            if (idx < ColumnCheckExpressions.Count) ColumnCheckExpressions.RemoveAt(idx);
            if (idx < GeneratedColumnExpressions.Count) GeneratedColumnExpressions.RemoveAt(idx);
            if (idx < ColumnGenerationKinds.Count) ColumnGenerationKinds.RemoveAt(idx);
            if (idx < ColumnCollations.Count) ColumnCollations.RemoveAt(idx);
            if (idx < ColumnLocaleNames.Count) ColumnLocaleNames.RemoveAt(idx);

            // Adjust primary key index
            if (PrimaryKeyIndex > idx)
                PrimaryKeyIndex--;

            // Remove the column from all cached rows
            foreach (var row in _rowCache)
            {
                var actualKey = row.Keys.FirstOrDefault(k => k.Equals(columnName, StringComparison.OrdinalIgnoreCase));
                if (actualKey is not null)
                    row.Remove(actualKey);
            }

            // Remove from unique constraints
            UniqueConstraints.RemoveAll(uc => uc.Any(c => c.Equals(columnName, StringComparison.OrdinalIgnoreCase)));
            this.InvalidateUniqueKeySets();

            // Remove from foreign keys
            ForeignKeys.RemoveAll(fk => fk.HasKeyColumn(columnName));

            // The fixed-width layout is positional: removing a column changes every record's shape.
            _fixedWidthLayout = null;
            _isDirty = true;
        }

        if (AutoFlush)
            FlushCache();
    }

    /// <inheritdoc />
    public void RenameColumn(string oldName, string newName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(oldName);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);

        EnsureCacheLoaded();

        lock (_tableLock)
        {
            var idx = Columns.FindIndex(c => c.Equals(oldName, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
                throw new InvalidOperationException($"Column '{oldName}' does not exist in table '{Name}'.");

            if (Columns.Any(c => c.Equals(newName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Column '{newName}' already exists in table '{Name}'.");

            Columns[idx] = newName;

            // Rename key in all cached rows
            foreach (var row in _rowCache)
            {
                var actualKey = row.Keys.FirstOrDefault(k => k.Equals(oldName, StringComparison.OrdinalIgnoreCase));
                if (actualKey is not null)
                {
                    var val = row[actualKey];
                    row.Remove(actualKey);
                    row[newName] = val;
                }
            }

            // Update unique constraints
            foreach (var uc in UniqueConstraints)
            {
                for (int i = 0; i < uc.Count; i++)
                    if (uc[i].Equals(oldName, StringComparison.OrdinalIgnoreCase))
                        uc[i] = newName;
            }

            // Update foreign keys
            foreach (var fk in ForeignKeys)
                fk.RenameKeyColumn(oldName, newName);

            // A renamed column keeps its ordinal, but the layout caches per-column metadata by name.
            _fixedWidthLayout = null;
            _isDirty = true;
        }

        if (AutoFlush)
            FlushCache();
    }

    /// <summary>
    /// Returns this table under a new name with its rows written to the new name's blocks — the data half of
    /// <c>ALTER TABLE … RENAME TO</c>. The caller re-keys the directory entry and removes the old blocks, so a
    /// reopen sees one table under the new name and none under the old (issue #546 follow-up: the rename used to
    /// change the in-memory dictionary only).
    /// </summary>
    /// <param name="newName">The new table name.</param>
    /// <returns>The renamed table. The source instance must not be used afterwards.</returns>
    internal SingleFileTable RenameTo(string newName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);

        EnsureCacheLoaded();

        lock (_tableLock)
        {
            var renamed = new SingleFileTable(newName, Columns, ColumnTypes, PrimaryKeyIndex, IsNotNull, IsAuto, _storageProvider)
            {
                HasInternalRowId = HasInternalRowId,
                KeysModelled = KeysModelled,
                PrimaryKeyColumnIndexes = PrimaryKeyColumnIndexes,
                UniqueConstraints = UniqueConstraints,
                ForeignKeys = ForeignKeys,
                ColumnCollations = ColumnCollations,
                ColumnLocaleNames = ColumnLocaleNames,
                DefaultValues = DefaultValues,
                DefaultExpressions = DefaultExpressions,
                ColumnCheckExpressions = ColumnCheckExpressions,
                GeneratedColumnExpressions = GeneratedColumnExpressions,
                ColumnGenerationKinds = ColumnGenerationKinds,
                TableCheckConstraints = TableCheckConstraints,

                // The declared constraint names move with the table (issue #874): without them the renamed table
                // reported the deterministic names until a reopen read the catalog again.
                TableCheckConstraintNames = TableCheckConstraintNames,
                DeclaredConstraintNames = DeclaredConstraintNames,
            };

            // The identity seed/step move with the table (the generator position is restored from _nextId below).
            renamed.ApplyIdentityOptions(AutoIncrementSeeds, AutoIncrementSteps);

            renamed.SetFixedWidthInlineValueBytes(_fixedWidthInlineValueBytes);
            renamed.SetFixedWidthRecords(_fixedWidthRecords);

            // The loaded rows move with the table; writing them under the new block names is what persists the rename.
            renamed._rowCache = _rowCache;
            renamed._cacheLoaded = true;
            renamed._fixedWidthLayout = _fixedWidthLayout;
            renamed._overflowArena = _overflowArena;
            renamed._nextId = _nextId;
            renamed._isDirty = true;

            // The key index is per instance: without a rebuild the renamed table answered every primary-key lookup
            // (WHERE id = 1, FindByPrimaryKey, a foreign key check) with no row, while a scan still found them all.
            renamed.RebuildPkIndex();

            foreach (var pair in _metadata)
            {
                renamed._metadata[pair.Key] = pair.Value;
            }

            renamed.FlushCache();
            return renamed;
        }
    }

    /// <inheritdoc />
    public void SetMetadata(string key, object value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);
        _metadata[key] = value;
    }

    /// <inheritdoc />
    public object? GetMetadata(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return _metadata.TryGetValue(key, out var value) ? value : null;
    }

    /// <inheritdoc />
    public bool RemoveMetadata(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return _metadata.Remove(key);
    }

    private readonly Dictionary<string, object> _metadata = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The index definitions this table declared — the persisted half of the index catalogue. Single-file storage builds
    /// no physical index, so the definition is the whole record; it is what keeps <c>information_schema.indexes</c> and
    /// <c>IndexExists()</c> stable across a reopen.
    /// </summary>
    private readonly List<PersistedIndexDto> _indexDefinitions = [];

    private readonly Lock _indexDefinitionLock = new();

    /// <summary>
    /// Resolves the engine type for a declared SQL type name (single-file ALTER TABLE ADD COLUMN).
    /// ✅ FIX (Known Issue 6): honours <see cref="DatabaseConfig.UseSqliteIntegerAffinity"/> and
    /// SQLite's affinity rules through <see cref="SqlTypeAffinity.Resolve"/>, the single
    /// implementation every DDL path shares — this used to be a third, drifting copy of the map.
    /// </summary>
    private DataType ParseDataType(string typeName)
        => SqlTypeAffinity.Resolve(typeName, _config?.UseSqliteIntegerAffinity ?? false);

    private static string GetColumnName(ColumnDefinitionEntry entry)
    {
        unsafe
        {
            ref var start = ref entry.ColumnName[0];
            var span = MemoryMarshal.CreateReadOnlySpan(ref start, ColumnDefinitionEntry.MAX_COLUMN_NAME_LENGTH + 1);
            var nullIndex = span.IndexOf((byte)0);
            if (nullIndex >= 0)
            {
                span = span[..nullIndex];
            }

            return Encoding.UTF8.GetString(span);
        }
    }

    /// <summary>
    /// Normalizes a column reference to the bare row-key form: strips alias qualifiers
    /// (e.g. b.Url to Url) and identifier quotes (", [, ], `).
    /// </summary>
    private static string NormalizeColumnName(string columnName)
    {
        var dotIndex = columnName.LastIndexOf('.');
        if (dotIndex >= 0 && dotIndex < columnName.Length - 1)
        {
            columnName = columnName[(dotIndex + 1)..];
        }

        return columnName.Trim('"', '[', ']', '`');
    }

    /// <summary>
    /// Fast-path predicate factory for a simple "col op value" WHERE condition.
    /// Parses the column/operator/value once per query and evaluates per row with the
    /// exact same type cascade as <see cref="EvaluateSingleCondition"/> (int → long →
    /// decimal → ordinal string compare), but WITHOUT the per-row regex (IS NULL / LIKE /
    /// BETWEEN), IN-predicate and AND/OR parsing that dominate single-file SELECT
    /// allocations. Returns null for anything that is not a simple comparison, in which
    /// case the caller falls back to the full <see cref="EvaluateCondition"/>.
    /// </summary>
    private static Func<Dictionary<string, object>, bool>? TryCreateSimpleConditionPredicate(string condition)
    {
        var trimmed = condition.Trim();

        // ✅ Issue #348: strip redundant outer parentheses so "(a = 1)" is parsed with the
        // bare column name ("a") instead of a malformed one ("(a").
        trimmed = SqlInPredicate.StripOuterParentheses(trimmed);

        // Conservative eligibility: reject any condition that the full evaluator handles
        // with dedicated syntax (AND/OR chains, IN lists, LIKE, BETWEEN, IS [NOT] NULL).
        // Rejecting is always safe — the fallback preserves existing behavior.
        if (trimmed.Contains(" AND ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains(" OR ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains(" IN ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("LIKE", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("BETWEEN", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains(" IS ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains('(') ||
            SqlScalarExpression.IsComputedCondition(trimmed))
        {
            // A computed operand (strftime('%Y', at) = '2026', id + 1 = 2, CURRENT_DATE) or ==: compiled here it became
            // a lookup of a column literally named "strftime('%Y', at)" or "id + 1" and matched no row.
            return null;
        }

        // Same operator order as EvaluateSingleCondition (>= before >, etc.).
        string? op = null;
        int opIndex = -1;
        foreach (var testOp in SingleFileConditionOperators)
        {
            opIndex = trimmed.IndexOf(testOp, StringComparison.Ordinal);
            if (opIndex >= 0)
            {
                op = testOp;
                break;
            }
        }

        if (op is null || opIndex <= 0)
        {
            return null;
        }

        // A column reference holds no whitespace outside its quotes: "NOT kind = 'r'" (issue #685) was compiled as a
        // lookup of a column named "NOT kind" and matched no row, before the evaluator could negate "kind = 'r'".
        if (SqlInPredicate.HasUnquotedWhitespace(trimmed.AsSpan(0, opIndex).Trim()))
        {
            return null;
        }

        // Unquoted with or without a qualifier: only a qualified name was unquoted here, so `[body] = 'x'` looked for a
        // column literally named "[body]" and matched no row, while `[t].[body] = 'x'` worked.
        var columnName = NormalizeColumnName(trimmed[..opIndex].Trim());

        if (columnName.Length == 0)
        {
            return null;
        }

        var rawValue = trimmed[(opIndex + op.Length)..].Trim();
        var valueStr = rawValue;
        if ((valueStr.StartsWith('\'') && valueStr.EndsWith('\'')) ||
            (valueStr.StartsWith('"') && valueStr.EndsWith('"')))
        {
            valueStr = SqlLiteralScanner.Unquote(valueStr);
        }

        if (valueStr.Length == 0)
        {
            return null;
        }

        var column = columnName;
        var literal = SqlScalarExpression.ParseComparisonLiteral(rawValue);
        var operatorStr = op;

        return row => EvaluateSimplePredicate(column, operatorStr, literal, row);
    }

    private static bool EvaluateSimplePredicate(string column, string op, object literal, Dictionary<string, object> row)
    {
        if (!row.TryGetValue(column, out var rowValue) || rowValue is null or DBNull)
        {
            return false;
        }

        // SQLite's comparison rules with the column's affinity: a numeric column converts a numeric-looking text literal
        // ('1.0' matches the integer 1, '5.0' the REAL 5.0), a text column converts a number to text.
        if (!SqlScalarExpression.TryCompareWithAffinity(
                rowValue,
                SqlScalarExpression.InferAffinityFromValue(rowValue),
                literal,
                SqlScalarExpression.CompareAffinity.None,
                false,
                out var comparison))
        {
            return false;
        }

        return op switch
        {
            "=" => comparison == 0,
            "!=" or "<>" => comparison != 0,
            ">" => comparison > 0,
            "<" => comparison < 0,
            ">=" => comparison >= 0,
            "<=" => comparison <= 0,
            _ => true
        };
    }

    /// <summary>
    /// The collation a condition/ORDER BY on <paramref name="column"/> uses: the column's declared collation
    /// (single-file mode persists it), binary when the column declares none.
    /// </summary>
    /// <param name="column">The column name as written in the statement.</param>
    /// <returns>The column's collation.</returns>
    private CollationType CollationForColumn(string column)
    {
        for (int i = 0; i < Columns.Count; i++)
        {
            if (!string.Equals(Columns[i], column, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return i < ColumnCollations.Count ? ColumnCollations[i] : CollationType.Binary;
        }

        return CollationType.Binary;
    }

    /// <summary>
    /// Compares two text values under a collation: ordinal for Binary (and Null), ordinal-ignore-case for
    /// NoCase, culture-ignore-case for UnicodeCaseInsensitive, and ordinal after trimming trailing whitespace
    /// for RTrim — SQLite's RTRIM, where <c>'abc ' = 'abc'</c>.
    /// </summary>
    /// <param name="a">The row's value.</param>
    /// <param name="b">The literal or bound value.</param>
    /// <param name="collation">The column's collation.</param>
    /// <returns>The comparison result, as <see cref="string.Compare(string, string, StringComparison)"/>.</returns>
    private static int CompareText(string a, string b, CollationType collation) =>
        collation switch
        {
            CollationType.NoCase => string.Compare(a, b, StringComparison.OrdinalIgnoreCase),
            CollationType.UnicodeCaseInsensitive => string.Compare(a, b, StringComparison.CurrentCultureIgnoreCase),
            CollationType.RTrim => string.CompareOrdinal(a.TrimEnd(), b.TrimEnd()),
            _ => string.CompareOrdinal(a, b),
        };

    /// <summary>
    /// True when the condition names a column that declares a non-binary collation. Such a condition must not
    /// take the compiled ordinal fast path, or a NOCASE column would miss the case-insensitive matches.
    /// </summary>
    /// <param name="condition">The WHERE condition text.</param>
    /// <returns>True when a non-binary column is referenced.</returns>
    private bool ConditionTouchesNonBinaryCollation(string condition)
    {
        for (int i = 0; i < Columns.Count && i < ColumnCollations.Count; i++)
        {
            if (ColumnCollations[i] != CollationType.Binary &&
                condition.Contains(Columns[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Public predicate evaluator for the server-side read-through overlay (issue #613); same semantics as the
    /// single-file query path's <c>EvaluateCondition</c>.
    /// </summary>
    /// <param name="row">The candidate row (column name → value).</param>
    /// <param name="where">The SQL WHERE clause, or <c>null</c>/empty to match every row.</param>
    /// <returns><c>true</c> when the row satisfies the predicate.</returns>
    public bool MatchesPredicate(Dictionary<string, object> row, string? where) =>
        string.IsNullOrWhiteSpace(where) || EvaluateCondition(row, where);

    private bool EvaluateCondition(Dictionary<string, object> row, string condition)
    {
        var trimmedCondition = condition.Trim();

        // ✅ Issue #348: strip redundant outer parentheses so "(a = 1 OR b = 2)" is split on
        // OR like the unparenthesized form instead of being treated as one condition with a
        // malformed column name ("(a").
        trimmedCondition = SqlInPredicate.StripOuterParentheses(trimmedCondition);

        // SQL three-valued NOT: NOT (comparison) is UNKNOWN when the comparison meets a NULL, so the row is not
        // returned — not the boolean complement of a NULL-as-false comparison.
        if (SqlInPredicate.TryParseNot(trimmedCondition, out var negatedInner))
        {
            return !SqlInPredicate.IsUnknown(row, negatedInner) && !EvaluateCondition(row, negatedInner);
        }

        // A single column reference is SQLite's truth test (`WHERE is_active`), optionally negated
        // (`WHERE NOT is_active`) — both are the shapes linq2db's SQLite dialect emits for a boolean property used
        // as a predicate. It has to be recognised on the whole condition, before the AND/OR split:
        // "price BETWEEN 10 AND 16" contains a bare "16" fragment that must keep going down the ordinary path.
        bool negatedTruthTest = false;
        var truthCandidate = trimmedCondition;
        if (truthCandidate.StartsWith("NOT", StringComparison.OrdinalIgnoreCase) &&
            truthCandidate.Length > "NOT".Length && char.IsWhiteSpace(truthCandidate["NOT".Length]))
        {
            negatedTruthTest = true;
            truthCandidate = truthCandidate["NOT".Length..].Trim();
        }

        if (IsBareColumnReference(truthCandidate))
        {
            var bareColumn = NormalizeColumnName(truthCandidate);
            bool truth = SqlBooleanValue.IsNameTrue(row, bareColumn);
            return negatedTruthTest ? !truth : truth;
        }

        // ✅ Parity: BETWEEN contains " AND " as part of its syntax; don't split on it.
        if (trimmedCondition.Contains("BETWEEN", StringComparison.OrdinalIgnoreCase))
        {
            return EvaluateSingleCondition(row, trimmedCondition);
        }

        // ✅ Issue #348: handle OR chains (e.g. col = @p0 OR col = @p1). Split on top-level
        // OR first — any matching branch makes the whole condition true.
        var orParts = SqlInPredicate.SplitTopLevelLogical(trimmedCondition, "OR");
        if (orParts.Count > 1)
        {
            return orParts.Any(part => EvaluateCondition(row, part));
        }

        var parts = SqlInPredicate.SplitTopLevelLogical(trimmedCondition, "AND");
        if (parts.Count > 1)
        {
            return parts.All(part => EvaluateCondition(row, part));
        }

        return EvaluateSingleCondition(row, trimmedCondition);
    }


    /// <summary>
    /// Matches a column reference as SQLite allows it to be written: bare, qualified (<c>t.col</c>), or quoted
    /// with double quotes, brackets or backticks — the last of which is what SQL generators emit for a
    /// single-table query (<c>[e].[name] LIKE 'a~_%' ESCAPE '~'</c>, linq2db's shape for string.StartsWith).
    /// </summary>
    private const string ColumnReferencePattern =
        @"(?:[A-Za-z_]\w*|\[[^\]]+\]|""[^""]+""|`[^`]+`)(?:\.(?:[A-Za-z_]\w*|\[[^\]]+\]|""[^""]+""|`[^`]+`))?";

    /// <summary>
    /// Returns <c>true</c> when the whole condition is one column reference — a bare, qualified or quoted
    /// identifier, never a literal or a number — so it can be evaluated as SQLite's truth test.
    /// </summary>
    /// <param name="condition">The condition text.</param>
    /// <returns><c>true</c> when it is a single column reference.</returns>
    private static bool IsBareColumnReference(string condition)
    {
        if (condition.Length == 0 || condition.Any(char.IsWhiteSpace))
        {
            return false;
        }

        if (!System.Text.RegularExpressions.Regex.IsMatch(
                condition, "^" + ColumnReferencePattern + "$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
        {
            return false;
        }

        var name = NormalizeColumnName(condition);
        return name.Length > 0 && !char.IsDigit(name[0]);
    }

    private bool EvaluateSingleCondition(Dictionary<string, object> row, string condition)
    {
        var trimmed = condition.Trim();

        // A computed operand (strftime, upper, length, CAST, …) is evaluated by the shared scalar evaluator; the
        // patterns below read the left operand as a column name and matched no row.
        if (SqlScalarExpression.TryEvaluateCondition(row, trimmed, out var computedMatch))
        {
            return computedMatch;
        }

        // ✅ Parity: support IS NULL / IS NOT NULL (previously ignored → all rows returned)
        var isNullMatch = System.Text.RegularExpressions.Regex.Match(
            trimmed, "^(?<col>" + ColumnReferencePattern + @")\s+IS\s+(?<neg>NOT\s+)?NULL$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (isNullMatch.Success)
        {
            var col = NormalizeColumnName(isNullMatch.Groups["col"].Value);
            var negated = isNullMatch.Groups["neg"].Success;
            var isNull = !row.TryGetValue(col, out var v) || v is null or DBNull;
            return negated ? !isNull : isNull;
        }

        // ✅ Parity: support LIKE / NOT LIKE with SQLite's optional ESCAPE clause (previously ignored, and the
        // pattern was re-implemented here rather than read from the shared matcher).
        var likeMatch = System.Text.RegularExpressions.Regex.Match(
            trimmed,
            "^(?<col>" + ColumnReferencePattern + @")\s+(?<neg>NOT\s+)?LIKE\s+'(?<pattern>[^']*)'(?:\s+ESCAPE\s+'(?<escape>.)')?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (likeMatch.Success)
        {
            var col = NormalizeColumnName(likeMatch.Groups["col"].Value);
            if (!row.TryGetValue(col, out var v) || v is null or DBNull)
            {
                return false;
            }

            var escapeGroup = likeMatch.Groups["escape"];
            char? escape = escapeGroup.Success && escapeGroup.Value.Length > 0 ? escapeGroup.Value[0] : null;
            var matched = SqlLikePattern.IsMatch(v.ToString() ?? string.Empty, likeMatch.Groups["pattern"].Value, escape);
            return likeMatch.Groups["neg"].Success ? !matched : matched;
        }

        // ✅ Parity: support BETWEEN (previously ignored)
        var betweenMatch = System.Text.RegularExpressions.Regex.Match(
            trimmed, "^(?<col>" + ColumnReferencePattern + @")\s+BETWEEN\s+(?<low>[^\s]+)\s+AND\s+(?<high>[^\s]+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (betweenMatch.Success)
        {
            var col = NormalizeColumnName(betweenMatch.Groups["col"].Value);
            // Read the bounds by name: in .NET the unnamed groups are numbered before the named ones, so
            // Groups[2]/Groups[3] were the high bound and the column — the comparison then matched the rows
            // that were outside the range.
            var lowStr = SqlLiteralScanner.Unquote(betweenMatch.Groups["low"].Value.Trim());
            var highStr = SqlLiteralScanner.Unquote(betweenMatch.Groups["high"].Value.Trim());
            if (!row.TryGetValue(col, out var rowVal) || rowVal is null or DBNull)
            {
                return false;
            }

            if (double.TryParse(rowVal.ToString(), out var valD) &&
                double.TryParse(lowStr, out var lowD) &&
                double.TryParse(highStr, out var highD))
            {
                return valD >= lowD && valD <= highD;
            }

            // Fallback: string comparison, honouring the column's declared collation (plan 009 D2).
            var textCollation = CollationForColumn(col);
            return CompareText(rowVal.ToString() ?? string.Empty, lowStr, textCollation) >= 0 &&
                   CompareText(rowVal.ToString() ?? string.Empty, highStr, textCollation) <= 0;
        }

        // ✅ Issue #339/#340: support IN / NOT IN lists, SQLite VALUES forms and tuple
        // predicates (previously not in the operator list, so the condition fell through
        // to "accept all rows"; the VALUES/tuple shapes returned 0 rows).
        if (SqlInPredicate.TryParsePredicate(trimmed, out var inPredicate))
        {
            return SqlInPredicate.MatchesWhere(row, inPredicate);
        }

        var operators = new[] { ">=", "<=", "!=", "<>", "=", ">", "<" };
        string? op = null;
        int opIndex = -1;

        foreach (var testOp in operators)
        {
            opIndex = condition.IndexOf(testOp, StringComparison.Ordinal);
            if (opIndex >= 0)
            {
                op = testOp;
                break;
            }
        }

        if (op == null || opIndex < 0)
        {
            // Issue #348 made this fail closed; it must fail *loudly*. An unrecognised predicate — `MATCH(x) AGAINST(y)`
            // is the shape a studio's keyword filter produces — silently matched no row, so a filter the engine cannot
            // answer looked like "no data". SQLite reports "no such function: MATCH"; do the same, and keep the two
            // table implementations (directory and single file) answering alike.
            // A computed value or a literal is SQLite's truth test: glob('a*', name) is 1 or 0, not a bool, and
            // WHERE 1 matches every row.
            if (SqlScalarExpression.TryParse(condition, out var predicate)
                && (!SqlScalarExpression.IsColumn(predicate) || SqlScalarExpression.Evaluate(predicate, row) is bool))
            {
                return SqlBooleanValue.IsTrue(SqlScalarExpression.Evaluate(predicate, row));
            }

            throw new InvalidOperationException($"WHERE predicate is not supported: {condition}");
        }

        var rawValue = condition[(opIndex + op.Length)..].Trim();

        // Normalize alias-qualified identifiers produced by EF Core SQL rewriting (e.g. b.Url -> Url) and quoted ones
        // (e.g. [id]) so row dictionary lookups succeed. Only a qualified name was unquoted here, so `[id] > 1` after an
        // AND matched no row.
        var columnName = NormalizeColumnName(condition[..opIndex].Trim());

        if (!row.TryGetValue(columnName, out var rowValue) || rowValue is null or DBNull)
        {
            return false;
        }

        // SQLite's comparison rules with the column's affinity: a numeric column converts a numeric-looking text
        // literal (an INTEGER 1 equals '1' and '1.0', a REAL 5.0 equals '5.0'), and a text column converts a number
        // to its text form. A REAL column used to fall through to a text comparison and miss 5.0 = '5.0'.
        var literal = SqlScalarExpression.ParseComparisonLiteral(rawValue);
        if (rowValue is string textValue)
        {
            var textComparison = CompareText(textValue, SqlScalarExpression.ToText(literal), CollationForColumn(columnName));
            return op switch
            {
                "=" => textComparison == 0,
                "!=" or "<>" => textComparison != 0,
                ">" => textComparison > 0,
                "<" => textComparison < 0,
                ">=" => textComparison >= 0,
                "<=" => textComparison <= 0,
                _ => true
            };
        }

        if (!SqlScalarExpression.TryCompareWithAffinity(
                rowValue,
                SqlScalarExpression.InferAffinityFromValue(rowValue),
                literal,
                SqlScalarExpression.CompareAffinity.None,
                false,
                out var comparison))
        {
            return false;
        }

        return op switch
        {
            "=" => comparison == 0,
            "!=" or "<>" => comparison != 0,
            ">" => comparison > 0,
            "<" => comparison < 0,
            ">=" => comparison >= 0,
            "<=" => comparison <= 0,
            _ => true
        };
    }

    private Dictionary<string, object> FromSerializableRow(Dictionary<string, object?> row)
    {
        var result = new Dictionary<string, object>(row.Count);
        foreach (var (key, value) in row)
        {
            if (value is null)
            {
                result[key] = DBNull.Value;
            }
            else if (value is JsonElement element)
            {
                // Type-aware first: a VECTOR column is written as a JSON float array (see
                // PolymorphicObjectConverter in SingleFileTableJsonContext), so it has to come back as the
                // float[] every other storage path returns, never as the JsonElement — the row below used to
                // hand the caller `[0.5,0.25]` as JSON for a VECTOR column. The raw text goes through the one
                // vector parser (VectorBinaryCodec), so a base64-string legacy payload reads back the same way.
                var vectorColumnIndex = Columns.IndexOf(key);
                if (vectorColumnIndex >= 0 && ColumnTypes[vectorColumnIndex] == DataType.Vector
                    && VectorBinaryCodec.TryParse(element.GetRawText(), out var vector))
                {
                    result[key] = vector;
                }
                else
                {
                    // Convert JsonElement to the appropriate CLR type. A ULID is stored as its 26-character
                    // string and restored to Ulid using the column's declared type.
                    result[key] = ConvertJsonElement(element, key, value);
                }
            }
            else
            {
                result[key] = value;
            }
        }

        return result;
    }

    /// <summary>Converts a non-vector JSON element back to its CLR value, restoring ULID and DATETIME columns to their CLR types.</summary>
    private object ConvertJsonElement(JsonElement element, string key, object fallback)
    {
        int typeIndex = Columns.IndexOf(key);
        DataType? columnType = typeIndex >= 0 && typeIndex < ColumnTypes.Count ? ColumnTypes[typeIndex] : null;
        bool isUlidColumn = columnType == DataType.Ulid;
        return element.ValueKind switch
        {
            JsonValueKind.Number => ConvertJsonNumber(element, columnType),
            JsonValueKind.String when isUlidColumn => ToUlid(element.GetString()),
            // issue #922: a DATETIME column comes back as a DateTime, as it does from every other layout. JSON holds
            // the value as its ISO text, so a reopened legacy-JSON row used to carry a string where the other
            // layouts carry a DateTime — and then a comparison with a timestamp parameter only matched the two
            // spellings by luck. The text is the UTC instant it denotes (SqlLiteralFormatter.TryParseUtc).
            JsonValueKind.String when columnType == DataType.DateTime &&
                                       Services.SqlLiteralFormatter.TryParseUtc(element.GetString() ?? string.Empty, out var instant) => instant,
            // byte[] values are serialized by System.Text.Json as base64 strings; restoring them as byte[] keeps a
            // BLOB column's type after the row cache is reloaded (for example after a transaction commits).
            JsonValueKind.String when columnType == DataType.Blob && TryDecodeBlob(element.GetString(), out var bytes) => bytes,
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => DBNull.Value,
            _ => fallback
        };
    }

    private bool IsUlidColumn(string key)
    {
        int typeIndex = Columns.IndexOf(key);
        return typeIndex >= 0 && typeIndex < ColumnTypes.Count && ColumnTypes[typeIndex] == DataType.Ulid;
    }

    private static Ulid ToUlid(string? text) =>
        Ulid.TryParse(text ?? string.Empty, out var parsed) && parsed is not null
            ? parsed
            : new Ulid(text ?? string.Empty);

    private static bool TryDecodeBlob(string? text, out byte[] bytes)
    {
        if (text is null)
        {
            bytes = [];
            return false;
        }

        try
        {
            bytes = Convert.FromBase64String(text);
            return true;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }

    private static object ConvertJsonNumber(JsonElement element, DataType? columnType)
    {
        // A REAL column keeps its double storage class even when the text is a whole number: JSON has no
        // int/double distinction, so 150.0 was read back as Int32 and typeof(r) answered integer after reopen.
        if (columnType == DataType.Real)
        {
            return element.GetDouble();
        }

        // A DECIMAL column keeps its exact value: JSON holds the decimal's own digits, and reading them as a double
        // brought 9.99 back as 9.990000000000000213 (a Double) after a reopen, and 7 as an Int32.
        if (columnType == DataType.Decimal && element.TryGetDecimal(out var decimalValue))
        {
            return TypeConverter.NormalizeDecimal(decimalValue);
        }

        if (element.TryGetInt32(out var intValue))
        {
            return intValue;
        }

        if (element.TryGetInt64(out var longValue))
        {
            return longValue;
        }

        // Get as double, but if it's a whole number, convert to long or int
        var doubleValue = element.GetDouble();

        // Check if it's a whole number
        if (Math.Abs(doubleValue % 1) < double.Epsilon)
        {
            var longVal = (long)doubleValue;
            if (longVal >= int.MinValue && longVal <= int.MaxValue)
            {
                return (int)longVal;
            }
            return longVal;
        }

        return doubleValue;
    }

    /// <summary>
    /// No-op index implementation used by <see cref="SingleFileTable"/> to satisfy the
    /// <see cref="ITable.Index"/> contract. Single-file tables do not use a standalone
    /// B-tree PK index; the storage provider manages data directly.
    /// </summary>
    private sealed class NullIndex : IIndex<string, long>
    {
        /// <inheritdoc />
        public void Insert(string key, long value) { }

        /// <inheritdoc />
        public (bool Found, long Value) Search(string key) => (false, 0);

        /// <inheritdoc />
        public bool Delete(string key) => false;

        /// <inheritdoc />
        public void Clear() { }
    }
}
