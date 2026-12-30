namespace SharpCoreDB.DataStructures;

using Microsoft.Extensions.ObjectPool;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Hybrid;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SharpCoreDB.Services;


/// <summary>
/// Implementation of ITable with SIMD-accelerated operations and batch insert optimization.
/// Split into partial classes for better organization:
/// - Table.cs: Core properties, fields, constructors
/// - Table.CRUD.cs: Insert, Select, Update, Delete operations
/// - Table.Serialization.cs: Type serialization and deserialization
/// - Table.Scanning.cs: SIMD-accelerated scanning methods
/// - Table.Indexing.cs: Hash index management and lazy loading
/// </summary>
public partial class Table : ITable, IDisposable
{
    /// <summary>
    /// Default constructor for Table.
    /// </summary>
    public Table() 
    {
        // ✅ NEW: Initialize dictionary pool for SELECT operations
        _dictPool = new DefaultObjectPool<Dictionary<string, object>>(
            new DictionaryPooledObjectPolicy(), 
            maximumRetained: 1000);
    }
    
    /// <summary>
    /// Initializes a new instance of the Table class with storage and readonly flag.
    /// </summary>
    /// <param name="storage">The storage instance to use for persistence.</param>
    /// <param name="isReadOnly">Whether this table is readonly.</param>
    /// <param name="config">Optional database configuration for optimization hints.</param>
    public Table(IStorage storage, bool isReadOnly = false, DatabaseConfig? config = null) : this()
    {
        (this.storage, this.isReadOnly) = (storage, isReadOnly);
        _config = config;
        // §4b: seed the persisted inline capacity from the config. It lives on the table (not only in _config) because
        // the reopen path deserializes the Table from metadata, where no config survives — see the property's docs.
        _fixedWidthInlineValueBytes = config?.FixedWidthInlineValueBytes ?? 0;

        // Fixed-width record layout (out-of-line overflow): opt-in, columnar mode only.
        // When enabled, records have a constant size per schema and variable-length values live in
        // the table's overflow arena — every UPDATE is an in-place overwrite.
        _fixedWidthRecords = config?.FixedWidthRecordLayout ?? false;

        // Apply compaction threshold from config if provided
        if (config is not null && config.ColumnarAutoCompactionThreshold > 0)
        {
            COMPACTION_THRESHOLD = config.ColumnarAutoCompactionThreshold;
        }
        
        if (!isReadOnly)
        {
            this.indexManager = new IndexManager();
            _ = Task.Run(ProcessIndexUpdatesAsync);
        }
    }

    private string name = string.Empty;

    /// <summary>
    /// Gets or sets the table name.
    /// </summary>
    public string Name
    {
        get => this.name;
        set
        {
            if (!string.Equals(this.name, value, StringComparison.Ordinal))
            {
                this.name = value;
                // The PK catalogue index name is derived from the table name (<table>_pkey); a rename must not leave
                // the warm PK name cache crediting the old catalogue name.
                this.InvalidateIndexUsageMap();
            }
        }
    }
    
    /// <summary>
    /// Gets or sets the column names.
    /// </summary>
    public List<string> Columns { get; set; } = [];
    
    /// <summary>
    /// Gets or sets the column data types.
    /// </summary>
    public List<DataType> ColumnTypes { get; set; } = [];
    
    /// <summary>
    /// Gets or sets the primary key column index (-1 if no primary key).
    /// </summary>
    public int PrimaryKeyIndex { get; set; } = -1;

    /// <inheritdoc />
    public SqlDialectKind SqlDialect => Services.DialectContext.Effective(_config?.SqlDialect ?? SqlDialectKind.Native);

    /// <summary>
    /// Gets or sets whether this table has an auto-generated internal <c>_rowid</c> column.
    /// When true, the first column is a ULID-based auto-generated primary key that is
    /// hidden from <c>SELECT *</c> results but queryable via <c>SELECT _rowid, ...</c>.
    /// </summary>
    /// <remarks>
    /// Set automatically during CREATE TABLE when no explicit PRIMARY KEY is defined.
    /// Persisted in metadata for correct behavior after database reload.
    /// </remarks>
    public bool HasInternalRowId { get; set; }
    
    /// <summary>
    /// Gets or sets which columns are auto-generated.
    /// </summary>
    public List<bool> IsAuto { get; set; } = [];

    /// <summary>Gets or sets the identity/auto-increment seed per column (parallel to <see cref="Columns"/>).</summary>
    public List<long> AutoIncrementSeeds { get; set; } = [];

    /// <summary>Gets or sets the identity/auto-increment step per column (parallel to <see cref="Columns"/>).</summary>
    public List<long> AutoIncrementSteps { get; set; } = [];

    /// <summary>
    /// Gets or sets which columns are NOT NULL.
    /// </summary>
    public List<bool> IsNotNull { get; set; } = [];

    /// <summary>
    /// Gets or sets the default values for columns.
    /// </summary>
    public List<object?> DefaultValues { get; set; } = [];

    /// <summary>
    /// Gets or sets the default expressions for columns (e.g., CURRENT_TIMESTAMP, NEWID()).
    /// </summary>
    public List<string?> DefaultExpressions { get; set; } = [];

    /// <inheritdoc />
    public string? CreateSql { get; set; }

    /// <inheritdoc />
    public string? GetDeclaredColumnType(string columnName) => SqlPragma.DeclaredTypeOrNull(this, columnName);

    /// <summary>
    /// Gets or sets the CHECK constraint expressions for columns.
    /// </summary>
    public List<string?> ColumnCheckExpressions { get; set; } = [];

    /// <summary>
    /// Gets or sets the computed-column expressions per column (null = plain column) for
    /// <c>GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]</c> — evaluated on every INSERT and UPDATE and persisted with the
    /// table on both storage layouts (issue #789, item D2).
    /// </summary>
    public List<string?> GeneratedColumnExpressions { get; set; } = [];

    /// <summary>
    /// Gets or sets the per-column generation kinds (issue #874; see <see cref="ColumnGenerationKind"/>): the storage
    /// keyword of a computed column and the generation of an identity column. Persisted in the table metadata; metadata
    /// written before it existed carries none, which reads as "nothing recorded".
    /// </summary>
    public List<string?> ColumnGenerationKinds { get; set; } = [];

    /// <summary>
    /// Gets or sets the table-level CHECK constraints.
    /// </summary>
    public List<string> TableCheckConstraints { get; set; } = [];

    /// <summary>
    /// Gets or sets the declared names of the table-level CHECK constraints, parallel to
    /// <see cref="TableCheckConstraints"/>: a named <c>CONSTRAINT c_chk CHECK (…)</c> or
    /// <c>ALTER TABLE … ADD CONSTRAINT c_chk CHECK (…)</c> keeps its name, and <see langword="null"/> marks an unnamed
    /// constraint (which the metadata contract reports under the deterministic <c>CHECK:table:n</c> scheme). Persisted
    /// with the table so <c>ALTER TABLE … DROP CONSTRAINT name</c> still resolves it after a reopen.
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

    /// <summary>
    /// Gets or sets the unique constraints for the table.
    /// </summary>
    public List<List<string>> UniqueConstraints { get; set; } = [];

    /// <summary>
    /// Gets or sets the per-column collation types.
    /// Follows the same per-column list pattern as <see cref="IsAuto"/>, <see cref="IsNotNull"/>, etc.
    /// Defaults to <see cref="CollationType.Binary"/> for all columns.
    /// ✅ COLLATE Phase 1: Backward compatible — missing entries default to Binary.
    /// </summary>
    public List<CollationType> ColumnCollations { get; set; } = [];

    /// <summary>
    /// Gets or sets the per-column locale names for <see cref="CollationType.Locale"/> columns.
    /// Null entries indicate no locale (non-Locale collation types).
    /// ✅ Phase 9: Parallel list to <see cref="ColumnCollations"/>.
    /// </summary>
    public List<string?> ColumnLocaleNames { get; set; } = [];

    /// <summary>
    /// Gets or sets the foreign key constraints.
    /// </summary>
    public List<ForeignKeyConstraint> ForeignKeys { get; set; } = [];

    /// <summary>
    /// Auto-increment counters for INTEGER columns with AUTO keyword.
    /// Dictionary maps column index to current counter value.
    /// Uses ConcurrentDictionary for thread-safe atomic increments.
    /// </summary>
    private readonly ConcurrentDictionary<int, long> _autoIncrementCounters = new();

    /// <summary>
    /// Gets or sets the persisted auto-increment counter values.
    /// This is used for metadata serialization/deserialization.
    /// </summary>
    public Dictionary<int, long> AutoIncrementCounters { get; set; } = [];

    /// <summary>
    /// Gets or sets the data file path.
    /// </summary>
    public string DataFile { get; set; } = string.Empty;
    
    /// <summary>
    /// Gets or sets the storage mode for this table (Columnar, PageBased, or Hybrid).
    /// Default is Columnar for backward compatibility.
    /// </summary>
    public StorageMode StorageMode { get; set; } = StorageMode.Columnar;
    
    /// <summary>
    /// Gets or sets the B-Tree index for primary key lookups.
    /// </summary>
    public IIndex<string, long> Index { get; set; } = new BTree<string, long>();

    /// <summary>
    /// Extensible key-value metadata store for optional features. Keys are case-insensitive.
    /// <para>
    /// The vector-index keys (<c>vector_index:*</c>) are a <b>derived projection</b> of the table's declared index
    /// definitions (<see cref="RegisteredIndexDefinitions"/>), which is what is persisted and what the metadata contract
    /// reports; they are kept for the extension module and for compatibility. Nothing else in this dictionary is
    /// persisted — use the schema members for anything that must survive a reopen.
    /// </para>
    /// </summary>
    public Dictionary<string, object> Metadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Sets a metadata value.</summary>
    public void SetMetadata(string key, object value) => Metadata[key] = value;

    /// <summary>Gets a metadata value, or null if not found.</summary>
    public object? GetMetadata(string key) => Metadata.GetValueOrDefault(key);

    /// <summary>Removes a metadata entry.</summary>
    public bool RemoveMetadata(string key) => Metadata.Remove(key);

    // ✅ NEW: Cached row count to avoid expensive full table scans in GetDatabaseStatistics()
    // This is incremented on Insert and decremented on Delete
    private long _cachedRowCount = 0;

    private readonly Dictionary<string, HashIndex> hashIndexes = [];
    private readonly Dictionary<string, IndexMetadata> registeredIndexes = [];
    private readonly HashSet<string> loadedIndexes = [];
    private readonly HashSet<string> staleIndexes = [];
    
    // ✅ PERFORMANCE: Cache column name to index mapping for O(1) lookups
    private Dictionary<string, int>? _columnIndexCache;

    /// <summary>
    /// Gets or builds the column name to index cache for O(1) lookups.
    /// ✅ PERFORMANCE: Eliminates repeated O(n) IndexOf() calls in hot paths.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Dictionary<string, int> GetColumnIndexCache()
    {
        if (_columnIndexCache is null)
        {
            _columnIndexCache = new Dictionary<string, int>(Columns.Count);
            for (int i = 0; i < Columns.Count; i++)
            {
                _columnIndexCache[Columns[i]] = i;
            }
        }
        return _columnIndexCache;
    }
    
    // 🔥 CRITICAL FIX: Map index NAMES to COLUMN names for proper DROP INDEX support
    // SQL: CREATE INDEX idx_email ON users(email) 
    //      → indexNameToColumn["idx_email"] = "email"
    // SQL: DROP INDEX idx_email
    //      → lookup "idx_email" → find "email" → remove hash index on "email"
    private readonly Dictionary<string, string> indexNameToColumn = [];
    
    private IStorage? storage;
    
    // ✅ Phase 2: Storage provider reference for delta-update optimization
    // Used to access SingleFileStorageProvider.UpdateBlockAsync() for Single-File mode
    private IStorageProvider? _storageProvider;
    
    private readonly ReaderWriterLockSlim rwLock = new(LockRecursionPolicy.SupportsRecursion);

    private bool isReadOnly;
    private readonly IndexManager? indexManager;
    private readonly Channel<IndexUpdate> _indexQueue = Channel.CreateUnbounded<IndexUpdate>();

    // ✅ NEW: Storage engine routing for hybrid architecture
    private IStorageEngine? _storageEngine;
    private readonly Lock _engineLock = new();

    // ✅ NEW: DatabaseConfig for passing optimizations through to storage engines
    private DatabaseConfig? _config;

    // Fixed-width record layout (out-of-line overflow, SQLite-model) — opt-in via
    // DatabaseConfig.FixedWidthRecordLayout. Only takes effect for columnar/append-only tables.
    private bool _fixedWidthRecords;
    private FixedWidthRecordLayout? _fixedWidthLayout;
    private OverflowArena? _overflowArena;

    /// <summary>
    /// Cached highest hidden virtual rowid of this table, or -1 when unknown (issue #850). Advanced on
    /// single-row inserts and invalidated on explicit rowid changes, updates, deletes and schema rewrites so
    /// single-row INSERT does not scan the whole table per call while SQLite's <c>max + 1</c> semantics stay exact.
    /// </summary>
    private long _virtualRowIdMaxCache = -1;

    /// <summary>
    /// Gets or sets whether this table uses the fixed-width record layout (out-of-line overflow).
    /// Persisted in table metadata so a database created with the flag reopens correctly.
    /// </summary>
    public bool IsFixedWidthRecords // NOSONAR:S2292 - backing field is read/written directly across the Table.* partial files and metadata round-trip; auto-property would not remove the field
    {
        get => _fixedWidthRecords;
        set => _fixedWidthRecords = value;
    }

    /// <summary>
    /// Gets or sets the number of payload bytes a variable-length column may store <b>inline</b> in its fixed-width
    /// slot instead of writing them to the overflow arena (plan §4b).
    /// <para>
    /// <b>Persisted in table metadata</b>, exactly like <see cref="IsFixedWidthRecords"/>, because it is part of the
    /// record layout rather than a runtime preference: the reopen path rebuilds each table by JSON-deserializing the
    /// <see cref="Table"/> itself (<c>Database.Core.cs:385</c>), so <c>_config</c> does not survive the round-trip. A
    /// table that read its own records with an inline capacity and then came back without one returned <c>DBNull</c>
    /// for every inlined value, because the slot's inline marker (flag 2) was decoded as an overflow-arena offset.
    /// Setting this clears the cached layout, which is computed from it.
    /// </para>
    /// </summary>
    public int FixedWidthInlineValueBytes
    {
        get => _fixedWidthInlineValueBytes;
        set
        {
            _fixedWidthInlineValueBytes = value;
            _fixedWidthLayout = null; // the inline capacity is part of the computed layout
        }
    }

    private int _fixedWidthInlineValueBytes;

    /// <summary>
    /// B6: gets the number of overflow-arena blocks reused in place via the free-list (diagnostics).
    /// Freed blocks of the same payload length are overwritten in place instead of appended, so the
    /// <c>.ovf</c> stops growing during same-length variable-column updates.
    /// </summary>
    public int OverflowArenaBlockReuses => _overflowArena?.BlockReuses ?? 0;

    /// <summary>
    /// B6: gets the number of freed arena blocks currently tracked for in-place reuse (diagnostics).
    /// </summary>
    public int OverflowArenaFreeBlockCount => _overflowArena?.FreeBlockCount ?? 0;

    // ✅ NEW: Compaction tracking for columnar storage
    private long _deletedRowCount = 0;
    private long _updatedRowCount = 0;
    private long COMPACTION_THRESHOLD = 1000; // Default; can be overridden by DatabaseConfig

    // Logical deletes awaiting physical compaction at flush (durable DELETE across reopen).
    private long _pendingLogicalDeletes = 0;

    // ✅ NEW: Dictionary pooling for SELECT operations (Phase 1 optimization)
    // Reduces allocations by 60% during full table scans
    private readonly ObjectPool<Dictionary<string, object>> _dictPool;

    // v2: cached StructRow variable-length schema (built once, invalidated on DDL).
    private VariableLengthSchema? _cachedVariableSchema;

    // ✅ NEW: Database reference for last_insert_rowid() tracking
    private Database? _database;

    /// <summary>
    /// Sets the storage instance for this table.
    /// </summary>
    /// <param name="storage">The storage instance.</param>
    public void SetStorage(IStorage storage) => this.storage = storage;
    
    /// <summary>
    /// ✅ Phase 2: Sets the storage provider for delta-update optimization.
    /// </summary>
    /// <param name="storageProvider">The storage provider instance (nullable for directory-based storage).</param>
    public void SetStorageProvider(IStorageProvider? storageProvider) => _storageProvider = storageProvider;
    
    /// <summary>
    /// Sets the configuration for this table. A table reopened from directory metadata is deserialized without the
    /// <see cref="DatabaseConfig"/> it was created with, so the load loop hands it over here — the dialect profile
    /// (spec 010) and the other config-driven table behaviour would otherwise fall back to their defaults after a
    /// reopen.
    /// </summary>
    /// <param name="config">The database configuration.</param>
    public void SetConfig(DatabaseConfig? config) => _config = config;

    /// <summary>
    /// Sets the readonly flag for this table.
    /// </summary>
    /// <param name="isReadOnly">True if readonly.</param>
    public void SetReadOnly(bool isReadOnly) => this.isReadOnly = isReadOnly;


    /// <summary>
    /// Sets the database instance for last_insert_rowid() tracking.
    /// </summary>
    /// <param name="database">The database instance.</param>
    public void SetDatabase(object? database) => _database = database as Database;

    /// <summary>
    /// Sets the auto-compaction threshold for columnar storage.
    /// Set to 0 or less to disable auto-compaction.
    /// </summary>
    /// <param name="threshold">Number of updates+deletes to trigger compaction.</param>
    public void SetCompactionThreshold(long threshold)
    {
        COMPACTION_THRESHOLD = threshold <= 0 ? long.MaxValue : threshold;
    }

    /// <summary>
    /// Gets the collation type for a specific column.
    /// Returns null if column not found.
    /// </summary>
    /// <param name="columnName">The column name.</param>
    /// <returns>The collation type, or null if column doesn't exist.</returns>
    public CollationType? GetColumnCollation(string columnName)
    {
        int colIdx = this.Columns.IndexOf(columnName);
        if (colIdx < 0)
            return null;

        if (colIdx < this.ColumnCollations.Count)
            return this.ColumnCollations[colIdx];

        return CollationType.Binary;
    }

    /// <summary>
    /// Gets the cached row count (O(1) operation).
    /// Returns -1 if cache is not initialized (call RefreshRowCount() first).
    /// ✅ PERFORMANCE: Avoids expensive full table scan in GetDatabaseStatistics()
    /// </summary>
    /// <returns>Number of rows in the table, or -1 if not cached.</returns>
    public long GetCachedRowCount()
    {
        return _cachedRowCount;
    }

    /// <summary>
    /// Refreshes the cached row count by doing a full table scan.
    /// Call this once after loading the table from disk.
    /// </summary>
    public void RefreshRowCount()
    {
        try
        {
            _cachedRowCount = Select().Count;
        }
        catch
        {
            _cachedRowCount = 0;
        }
    }

    /// <summary>
    /// Builds a StructRowSchema for zero-copy SELECT operations.
    /// </summary>
    /// <returns>The schema describing column layout for StructRow.</returns>
    public StructRowSchema BuildStructRowSchema()
    {
        var offsets = new int[Columns.Count];
        int currentOffset = 0;

        for (int i = 0; i < Columns.Count; i++)
        {
            offsets[i] = currentOffset;
            currentOffset += GetColumnSize(ColumnTypes[i]);
        }

        return new StructRowSchema(Columns.ToArray(), ColumnTypes.ToArray(), offsets, currentOffset);
    }

    /// <summary>
    /// <summary>
    /// Applies a parsed DDL schema to this table instance.
    /// Called by <c>SqlParser.ExecuteCreateTable</c> to bulk-set all schema properties
    /// in a single call, removing the need for individual property setters on <see cref="ITable"/>.
    /// </summary>
    /// <param name="schema">The schema definition from DDL parsing.</param>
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
        AutoIncrementSeeds = schema.AutoIncrementSeeds is null ? [] : [.. schema.AutoIncrementSeeds];
        AutoIncrementSteps = schema.AutoIncrementSteps is null ? [] : [.. schema.AutoIncrementSteps];
        TableCheckConstraints = schema.TableCheckConstraints;
        TableCheckConstraintNames = schema.TableCheckConstraintNames is null ? [] : [.. schema.TableCheckConstraintNames];
        ColumnCollations = schema.ColumnCollations;
        ColumnLocaleNames = schema.ColumnLocaleNames;

        // v2: schema changed — invalidate the cached StructRow schema.
        _cachedVariableSchema = null;

        // Initialise primary key B-tree with correct collation
        if (PrimaryKeyIndex >= 0)
        {
            var pkCollation = PrimaryKeyIndex < ColumnCollations.Count
                ? ColumnCollations[PrimaryKeyIndex]
                : CollationType.Binary;
            Index = new BTree<string, long>(pkCollation);
        }
    }

    /// <summary>
    /// Adds a new column to the table schema.
    /// Used for ALTER TABLE ADD COLUMN operations.
    /// </summary>
    /// <param name="columnDef">The column definition to add.</param>
    /// <exception cref="ArgumentException">Thrown when column name already exists or invalid definition.</exception>
    public void AddColumn(ColumnDefinition columnDef)
    {
        ArgumentNullException.ThrowIfNull(columnDef);

        // Validate column name doesn't exist. Column names are case-insensitive, as in SQLite: `ADD COLUMN B` on a
        // table with `b` is a duplicate.
        if (Columns.Contains(columnDef.Name, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Column '{columnDef.Name}' already exists in table '{Name}'");
        }

        var columnType = ParseDataType(columnDef.DataType);
        if (columnType == DataType.RowRef && !ForeignKeys.Any(fk => fk.ColumnName == columnDef.Name))
        {
            throw new InvalidOperationException(
                $"ROWREF column '{columnDef.Name}' requires a FOREIGN KEY constraint.");
        }

        // Add to schema lists
        Columns.Add(columnDef.Name);
        ColumnTypes.Add(columnType);
        IsAuto.Add(columnDef.IsAutoIncrement);
        AutoIncrementSeeds.Add(columnDef.AutoIncrementSeed);
        AutoIncrementSteps.Add(columnDef.AutoIncrementStep);
        IsNotNull.Add(columnDef.IsNotNull);
        DefaultValues.Add(columnDef.DefaultValue);
        DefaultExpressions.Add(columnDef.DefaultExpression);
        ColumnCheckExpressions.Add(columnDef.CheckExpression);
        GeneratedColumnExpressions.Add(columnDef.GeneratedExpression);
        ColumnGenerationKind.Pad(ColumnGenerationKinds, Columns.Count - 1);
        ColumnGenerationKinds.Add(columnDef.GenerationKind);
        ColumnCollations.Add(columnDef.Collation); // ✅ COLLATE Phase 1
        ColumnLocaleNames.Add(columnDef.LocaleName); // ✅ Phase 9: Add locale name for LOCALE collations

        // v2: schema changed — invalidate the cached StructRow schema.
        _cachedVariableSchema = null;

        // The column-name → ordinal cache is keyed by the schema: kept, a row serialized under the new column set threw
        // KeyNotFoundException for the added column (ComputeExactRowSize), which is what the next INSERT did after
        // ALTER TABLE … ADD COLUMN on a legacy-layout table.
        _columnIndexCache = null;

        // The fixed-width record layout is positional: a new column changes every record's width, so the
        // cached layout must be recomputed or the next read decodes the old records with the new column
        // list and throws IndexOutOfRangeException (issue #546 follow-up).
        _fixedWidthLayout = null;

        // The catalogue index names/map depend on the schema; drop the warm cache so the next lookup rebuilds it.
        this.InvalidateIndexUsageMap();

        // Handle UNIQUE constraint
        if (columnDef.IsUnique)
        {
            UniqueConstraints.Add([columnDef.Name]);
        }

        // Note: Foreign keys would be handled separately in Phase 1.2
        // For now, just schema changes
    }

    /// <inheritdoc />
    public void DropColumn(string columnName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);

        var idx = Columns.FindIndex(c => c.Equals(columnName, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
            throw new InvalidOperationException($"Column '{columnName}' does not exist in table '{Name}'.");

        if (idx == PrimaryKeyIndex)
            throw new InvalidOperationException($"Cannot drop primary key column '{columnName}'.");

        RemoveColumnSchemaAt(idx);

        // A dropped column changes every record's width; the cached positional layout and the column-name → ordinal
        // cache (which would still resolve the dropped column and shift the ones after it) have to go with it.
        _fixedWidthLayout = null;
        _cachedVariableSchema = null;
        _columnIndexCache = null;
        this.InvalidateIndexUsageMap();

        UniqueConstraints.RemoveAll(uc => uc.Any(c => c.Equals(columnName, StringComparison.OrdinalIgnoreCase)));
        ForeignKeys.RemoveAll(fk => fk.HasKeyColumn(columnName));
    }

    /// <summary>
    /// Resolves the engine type for a declared SQL type name (ALTER TABLE ADD COLUMN).
    /// ✅ FIX (Known Issue 6): honours <see cref="DatabaseConfig.UseSqliteIntegerAffinity"/> and
    /// SQLite's affinity rules through <see cref="SqlTypeAffinity.Resolve"/>, the single
    /// implementation every DDL path shares — this used to be a second, drifting copy of the map.
    /// </summary>
    private DataType ParseDataType(string typeStr)
        => SqlTypeAffinity.Resolve(typeStr, _config?.UseSqliteIntegerAffinity ?? false);

    /// <summary>
    /// Rebuilds the Primary Key B-Tree index from disk by scanning all rows in the data file
    /// (or the storage engine's page files for PageBased tables).
    /// ✅ CRITICAL FIX: Properly handles multi-version rows by keeping the latest position (highest offset).
    /// ✅ COLLATE Phase 4: Initializes BTree with primary key column collation.
    /// ✅ Issue #404: PageBased tables store their rows inside the engine's page files (.pages),
    /// not in <see cref="DataFile"/> as length-prefixed records, so the index is rebuilt from the
    /// engine's record enumeration. Without this branch the PK index stayed empty after a reopen
    /// and FindByPrimaryKey returned null for every row even though Select() saw all of them.
    /// </summary>
    public void RebuildPrimaryKeyIndexFromDisk()
    {
        if (PrimaryKeyIndex < 0)
        {
            return; // No primary key, nothing to rebuild
        }

        // PageBased: rows live in engine-managed page files; rebuild through the storage engine.
        if (StorageMode == StorageMode.PageBased)
        {
            RebuildPageBasedPrimaryKeyIndexFromDisk();
            return;
        }

        if (storage == null)
        {
            throw new InvalidOperationException("Storage must be set before rebuilding index");
        }

#if DEBUG
        System.Diagnostics.Debug.WriteLine($"[RebuildPrimaryKeyIndexFromDisk] Starting rebuild for table: {Name}");
        System.Diagnostics.Debug.WriteLine($"[RebuildPrimaryKeyIndexFromDisk] DataFile: {DataFile}");
        System.Diagnostics.Debug.WriteLine($"[RebuildPrimaryKeyIndexFromDisk] PK column: {Columns[PrimaryKeyIndex]}");
#endif

        // ✅ COLLATE Phase 4: Get primary key column collation
        var pkCollation = PrimaryKeyIndex < ColumnCollations.Count 
            ? ColumnCollations[PrimaryKeyIndex] 
            : CollationType.Binary;

        // Clear existing index and initialize with collation
        Index = new BTree<string, long>(pkCollation);

        // ✅ Known Issue 1 FIX: Use ReadAllRecords (physical-offset aware) instead of parsing a
        // rejoined plaintext buffer. For encrypted per-record files the physical file offset of
        // the 4-byte length prefix differs from the plaintext-buffer offset (8-byte magic header
        // plus 28 bytes AES-GCM overhead per record). The B-tree stores the physical offset so
        // that FindByPrimaryKey -> storage.ReadBytesFrom(position) resolves the correct record
        // for both legacy plaintext and new encrypted files.
        int recordsIndexed = 0;

        foreach (var (recordOffset, recordData) in storage.ReadAllRecords(DataFile))
        {
            // Parse just enough to get the primary key value
            try
            {
                var pkStr = ExtractPrimaryKeyStringFromRecord(recordData);

                if (pkStr is not null)
                {
                    // Only add if this key doesn't exist yet (handles UPDATE versions - keep latest)
                    var existing = Index.Search(pkStr);
                    if (!existing.Found)
                    {
                        Index.Insert(pkStr, recordOffset);
                        recordsIndexed++;
                    }
                    else
                    {
                        // Update to newer position (later in file = newer version)
                        Index.Delete(pkStr);
                        Index.Insert(pkStr, recordOffset);
                    }
                }
            }
            catch
            {
                // Skip corrupted records
            }
        }

#if DEBUG
        System.Diagnostics.Debug.WriteLine($"[RebuildPrimaryKeyIndexFromDisk] ✅ Indexed {recordsIndexed} records");
#endif
    }

    /// <summary>
    /// Rebuilds the Primary Key B-Tree index for a PageBased table from the storage engine's
    /// records. PageBased rows are stored in engine-managed page files (.pages), so this method
    /// enumerates them through <see cref="GetOrCreateStorageEngine"/> instead of parsing
    /// <see cref="DataFile"/> as length-prefixed records. The B-tree stores the engine storage
    /// reference (encoded page + slot), which is exactly what <c>FindByPrimaryKey</c> resolves
    /// through <c>IStorageEngine.Read</c>.
    /// ✅ Issue #404: fixes FindByPrimaryKey returning null after reopen for PageBased tables.
    /// </summary>
    private void RebuildPageBasedPrimaryKeyIndexFromDisk()
    {
        var pkCollation = PrimaryKeyIndex < ColumnCollations.Count
            ? ColumnCollations[PrimaryKeyIndex]
            : CollationType.Binary;

        // Clear existing index and initialize with collation
        Index = new BTree<string, long>(pkCollation);

        var engine = GetOrCreateStorageEngine();

        int recordsIndexed = 0;
        foreach (var (storageReference, recordData) in engine.GetAllRecords(Name))
        {
            // Parse just enough to get the primary key value
            try
            {
                var pkStr = ExtractPrimaryKeyStringFromRecord(recordData);
                if (pkStr is not null)
                {
                    // PageBased UPDATE/DELETE keep the storage reference up to date (in-place or
                    // page-local relocation), so each PK maps to exactly one live record. If the
                    // same PK is ever seen twice, keep the latest reference for consistency.
                    var existing = Index.Search(pkStr);
                    if (!existing.Found)
                    {
                        Index.Insert(pkStr, storageReference);
                        recordsIndexed++;
                    }
                    else
                    {
                        Index.Delete(pkStr);
                        Index.Insert(pkStr, storageReference);
                    }
                }
            }
            catch
            {
                // Skip corrupted records
            }
        }

#if DEBUG
        System.Diagnostics.Debug.WriteLine($"[RebuildPageBasedPrimaryKeyIndexFromDisk] ✅ Indexed {recordsIndexed} records for table: {Name}");
#endif
    }

    /// <summary>
    /// Extracts the primary key column value from a serialized record as the B-tree key string.
    /// Handles both the variable-length layout and the fixed-width (+ overflow arena) layout.
    /// Returns null when the record is malformed or the PK column value is missing.
    /// </summary>
    private string? ExtractPrimaryKeyStringFromRecord(byte[] recordData)
    {
        if (_fixedWidthRecords)
        {
            // Fixed-width layout: variable columns reference the overflow arena, so the
            // record must be deserialized through the fixed-width codec (a raw walk would
            // misread the 5-byte variable slots as length-prefixed values).
            var fwRow = DeserializeRowFixedWidth(recordData.AsSpan());
            if (fwRow.TryGetValue(Columns[PrimaryKeyIndex], out var fwPk) && fwPk is not null)
            {
                return fwPk.ToString();
            }

            return null;
        }

        return ExtractPrimaryKeyLegacy(recordData);
    }

    /// <summary>
    /// Extracts the primary key value from a legacy variable-length record by walking the
    /// length-prefixed column values, decoding only the PK column.
    /// </summary>
    private string? ExtractPrimaryKeyLegacy(byte[] recordData)
    {
        var row = new Dictionary<string, object>();
        int offset = 0;

        for (int i = 0; i < Columns.Count; i++)
        {
            if (offset >= recordData.Length)
            {
                break;
            }

            var value = ReadTypedValueFromSpan(recordData.AsSpan(offset), ColumnTypes[i], out int bytesRead);

            // Only store PK column, we don't need the rest for index rebuild
            if (i == PrimaryKeyIndex)
            {
                row[Columns[i]] = value;
            }

            offset += bytesRead;
        }

        // Extract PK value
        if (row.TryGetValue(Columns[PrimaryKeyIndex], out var pkValue) && pkValue != null)
        {
            return pkValue.ToString() ?? string.Empty;
        }

        return null;
    }

    /// <summary>
    /// Disposes the table and releases all resources including locks and index managers.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Drops the storage-level cached handles and per-path memos for this table's data file. Called by
    /// DROP TABLE right before it deletes the file: a cached read handle is opened with FileShare.Delete, so
    /// the delete succeeds while the handle keeps the deleted file alive on Windows and a later read at the
    /// same path still serves the old bytes (measured: DROP TABLE t + CREATE TABLE t + INSERT answered the
    /// dropped row). Point reads only; a no-op for storages that cache nothing.
    /// </summary>
    internal void InvalidateDataFileHandles()
    {
        var file = DataFile;
        if (!string.IsNullOrEmpty(file))
        {
            storage?.InvalidateFileHandles(file);
        }
    }

    /// <summary>
    /// Flushes all pending writes to disk.
    /// Ensures INSERT/UPDATE/DELETE operations are persisted.
    /// </summary>
    public void Flush()
    {
        if (isReadOnly || storage == null)
        {
#if DEBUG
            System.Diagnostics.Debug.WriteLine($"[Table.Flush] Skipping flush for table {Name} (readonly={isReadOnly}, storage={storage == null})");
#endif
            return;
        }

#if DEBUG
        System.Diagnostics.Debug.WriteLine($"[Table.Flush] Flushing table: {Name}");
        System.Diagnostics.Debug.WriteLine($"[Table.Flush] DataFile: {DataFile}");
        System.Diagnostics.Debug.WriteLine($"[Table.Flush] StorageMode: {StorageMode}");
        System.Diagnostics.Debug.WriteLine($"[Table.Flush] StorageEngine: {(_storageEngine != null ? _storageEngine.GetType().Name : "NULL")}");
#endif

        try
        {
            // Flush storage engine if present
            if (_storageEngine != null)
            {
#if DEBUG
                System.Diagnostics.Debug.WriteLine($"[Table.Flush] Calling StorageEngine.Flush()...");
#endif
                _storageEngine.Flush();
#if DEBUG
                System.Diagnostics.Debug.WriteLine($"[Table.Flush] Storage engine flushed for table: {Name}");
#endif
            }
            else
            {
#if DEBUG
                System.Diagnostics.Debug.WriteLine($"[Table.Flush] WARNING: No storage engine to flush for table {Name}!");
                System.Diagnostics.Debug.WriteLine($"[Table.Flush] Attempting direct storage write for backward compatibility...");
#endif
                
                // ✅ FALLBACK: If no storage engine, try to flush via storage directly
                // This handles legacy columnar tables that don't use storage engines
                if (storage != null && File.Exists(DataFile))
                {
                    // Force storage to commit any buffered writes
                    if (storage.IsInTransaction)
                    {
                        storage.FlushTransactionBuffer();
                    }
#if DEBUG
                    System.Diagnostics.Debug.WriteLine($"[Table.Flush] Flushed storage transaction buffer");
#endif
                }
            }
            
            // Transactional deletes (which are intentionally NOT tombstoned at delete time so a
            // rollback stays correct) become durable by compacting against the current PK once the
            // owning transaction has committed. No-op when there are no deferred transactional
            // deletes, so non-transactional DELETE keeps the O(delete) tombstone path.
            CompactPendingDeletes();

            // NOTE: a deferred DELETE (default on) is deliberately NOT reconciled here. The reconcile
            // is a full O(n) rebuild of the PK B-tree, so running it at every Flush costs far more
            // than the per-key maintenance the deferral skipped — measured: DELETE raw 222,752 ->
            // 70,248 ops/s on the random-key workload. The bounded alternative (removing only the
            // stale keys) costs about the same as the eager path, so it would not restore the win
            // either. The staleness is instead bounded by DeferredDeleteIndexThreshold (a high
            // default, so the rebuild is rare) and reconciled for free by the reopen rebuild.

            // Flush indexes
            if (indexManager != null)
            {
                foreach (var index in hashIndexes.Values)
                {
                    // Hash indexes are in-memory only, no flush needed
                }
#if DEBUG
                System.Diagnostics.Debug.WriteLine($"[Table.Flush] Indexes flushed for table: {Name}");
#endif
            }
            
#if DEBUG
            System.Diagnostics.Debug.WriteLine($"[Table.Flush] ✅ Flush completed for table: {Name}");
            
            // Check file size after flush
            if (File.Exists(DataFile))
            {
                var fileInfo = new FileInfo(DataFile);
                System.Diagnostics.Debug.WriteLine($"[Table.Flush] DataFile size: {fileInfo.Length} bytes");
            }
            else
            {
                System.Diagnostics.Debug.WriteLine($"[Table.Flush] WARNING: DataFile does not exist: {DataFile}");
            }
#endif
        }
        catch (Exception ex)
        {
#if DEBUG
            System.Diagnostics.Debug.WriteLine($"[Table.Flush] ERROR flushing table {Name}: {ex.Message}");
            System.Diagnostics.Debug.WriteLine($"[Table.Flush] Stack trace: {ex.StackTrace}");
#endif
            throw new InvalidOperationException($"Failed to flush table {Name}: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Disposes the table resources.
    /// </summary>
    /// <param name="disposing">True if disposing managed resources.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Transactional deletes deferred past their commit flush (e.g. dispose-without-flush
            // flows) are compacted here; no-op when none are pending.
            CompactPendingDeletes();

            // Dispose storage engine first
            DisposeStorageEngine();
            
            this.indexManager?.Dispose();
            _indexQueue.Writer.Complete();
            this.rwLock.Dispose();
        }
    }
}

/// <summary>
/// Custom pooled object policy for Dictionary&lt;string, object&gt; that clears the dictionary before reuse.
/// This reduces allocations during SELECT operations by reusing dictionary instances.
/// </summary>
internal class DictionaryPooledObjectPolicy : IPooledObjectPolicy<Dictionary<string, object>>
{
    public Dictionary<string, object> Create()
    {
        return new Dictionary<string, object>();
    }

    public bool Return(Dictionary<string, object> obj)
    {
        obj.Clear();
        return true;
    }
}
