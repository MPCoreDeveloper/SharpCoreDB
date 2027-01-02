// <copyright file="Database.Core.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

// ✅ RELOCATED: This file was moved from root SharpCoreDB/ to Database/Core/ for better organization
// Original path: SharpCoreDB/Database.Core.cs
// New path: SharpCoreDB/Database/Core/Database.Core.cs
// Date: December 2025

namespace SharpCoreDB;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Core.Cache;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services.Cryptography;
using SharpCoreDB.Storage;
using System.Diagnostics.CodeAnalysis;
using SharpCoreDB.Storage.Engines;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

/// <summary>
/// Database implementation - Core partial class with fields and initialization.
/// Modern C# 15 with collection expressions, primary constructors, and async patterns.
/// 
/// Location: Database/Core/Database.Core.cs
/// Purpose: Core initialization, field declarations, Load/Save metadata, Dispose pattern
/// Dependencies: IStorage, IUserService, tables dictionary, caches
/// </summary>
public partial class Database : IDatabase, IDisposable, IAsyncDisposable, IUserStoreHost, IMultiWriterDatabase
{
    // Diagnostics: number of DELETE statements routed through the canonical structured batch path
    // (proves the scanner/batch fast paths are engaged; 0 means everything fell back to regex).
    private static long _canonicalDeleteStatements;
    public static long CanonicalDeleteStatementsParsed => Interlocked.Read(ref _canonicalDeleteStatements);

    private readonly IServiceProvider _serviceProvider;
    private readonly IStorage storage;
    private readonly IUserService userService;
    private readonly Dictionary<string, ITable> tables = new(StringComparer.OrdinalIgnoreCase);  // Case-insensitive for SQL compatibility
    private readonly string _dbPath;
    
    /// <summary>
    /// Gets the database path.
    /// </summary>
    public string DbPath => _dbPath;
    
    private readonly bool isReadOnly;
    private readonly DatabaseConfig? config;
    private readonly QueryCache? queryCache;
    private readonly PageCache? pageCache;
    private readonly Lock _walLock = new();  // ✅ C# 15: Lock type + target-typed new
    private readonly ConcurrentDictionary<string, CachedQueryPlan> _preparedPlans = new();
    private QueryPlanCache? planCache;  // ✅ Lazy-initialized query plan cache
    private SqlParser? _sharedSqlParser;  // ✅ Reusable SqlParser for compiled queries
    private IGraphRagProvider? _cachedGraphRagProvider;  // v2: cached DI resolution (avoids per-call GetService)
    private IVectorQueryOptimizer? _cachedVectorQueryOptimizer;  // resolved once, same reason

    /// <summary>
    /// v2 (Native AOT readiness): metadata JSON options. <see cref="AotJsonSerializer.Options"/> resolves the
    /// type metadata from the reflection resolver while reflection is enabled (identical JIT behavior) and
    /// from the source-generated contexts under Native AOT where reflection-based serialization is disabled —
    /// and every call site below asks it for a <c>JsonTypeInfo</c> instead of using the reflection-only
    /// <c>JsonSerializer</c> overloads (the IL2026 / IL3050 blockers).
    /// </summary>
    private static readonly JsonSerializerOptions MetadataJsonOptions = AotJsonSerializer.Options;
    
    // ✅ SCDB Phase 1: Storage provider abstraction
    // Null when using legacy directory-based storage (IStorage)
    // Non-null when using modern SCDB single-file storage
    private readonly IStorageProvider? _storageProvider;

    /// <summary>
    /// Test seam (issue #981): the single-file storage provider of this database, so a test can locate the table's
    /// data block and flip one of its bytes.
    /// </summary>
    internal IStorageProvider? StorageProviderForTests => _storageProvider;

    // Issue #767: master password (for crash-safe directory suite migration), the directory .crypto bootstrap
    // when present and the active crypto policy.
    private readonly string _masterPassword;
    private CryptoBootstrap? _directoryBootstrap;
    private CryptoPolicy _cryptoPolicy = CryptoPolicy.Default;

    // Issue #675: the process-level lock of a directory-layout database, so two processes cannot write one database.
    // Null for the single-file layout (its provider holds the lock) and for a lock-free read-only open.
    private DatabaseFileLock? _databaseFileLock;

    // Issue #1201: DatabaseFileLock is reference counted in-process, so the OS lock alone lets two read-write handles
    // for one directory coexist. This registry enforces the single-writer contract inside the process as well.
    private static readonly Lock InProcessDirectoryWriterGate = new();
    private static readonly Dictionary<string, int> InProcessDirectoryWriters = new(StringComparer.Ordinal);
    private string? _directoryWriterReservationKey;
    
    // ✅ UNIFIED: Replace GroupCommitWAL with IStorageEngine
    // This single abstraction handles all data persistence including WAL
    private readonly IStorageEngine? storageEngine;
    
    // ✅ OPTIONAL: GroupCommitWAL instance when UseGroupCommitWal is enabled
    private readonly Services.GroupCommitWAL? groupCommitWal;
    
    private readonly string _instanceId = Guid.NewGuid().ToString("N");
    
    private bool _disposed;  // ✅ C# 15: No explicit = false needed

    // Batch UPDATE transaction state is now in Database.BatchUpdateTransaction.cs
    // (shared per-dbPath via ConcurrentDictionary so all Database instances for the same file
    // observe the same batch transaction state – critical for EF Core provider).

    // Track if metadata needs to be flush
    private bool _metadataDirty;

    /// <summary>
    /// Diagnostic counter: how many times <see cref="SaveMetadata"/> has serialized and written the
    /// schema on this instance. Visible to the test assembly (<c>SharpCoreDB.Tests</c> via
    /// <c>InternalsVisibleTo</c>) so <c>DatabaseFlushMetadataTests</c> can prove that a data-only
    /// <see cref="Flush"/> does not rewrite the schema (issue #532). Not part of the public API.
    /// </summary>
    /// <summary>Number of metadata writes, so a test can assert that a read-only path does not save.</summary>
    internal int MetadataSaveCount { get; private set; }

    /// <summary>
    /// True when the schema (table/column/constraint set) changed since the last
    /// <see cref="SaveMetadata"/> persisted it. This is deliberately separate from
    /// <see cref="_metadataDirty"/>: the latter tracks pending <b>data</b> writes (set by INSERT/UPDATE/
    /// DELETE and consumed by the SELECT-visibility flush), whereas this flag tracks <b>schema</b>
    /// changes only. <see cref="Flush"/> consults it so a data-only flush no longer re-serializes every
    /// table's metadata (issue #532) — the schema is persisted eagerly on the DDL path by
    /// <see cref="ForceSave"/> and by the batch dispatcher, so this flag is normally already clear by
    /// the time a data-only flush runs. It remains the source of truth for
    /// <see cref="SaveMetadata"/>'s dirty gate and a safety net for any future schema path that defers
    /// the save.
    /// </summary>
    private bool _schemaDirty;

    // ✅ 1.9.5: ULID encoding generation of this database.
    // true  = created by 1.9.5+ (or already migrated) → ULIDs are spec-compliant.
    // false = created before 1.9.5 → may contain legacy-encoded ULIDs, see MigrateLegacyUlids().
    // Set during Load() based on the persisted "ulidSpec" metadata marker.
    private bool? _ulidSpec;

    // Last insert rowid tracking (SQLite compatibility).
    // Intentionally a plain field — AsyncLocal caused stale reads when EF
    // fires synchronous change-tracker notifications (SetStoreGeneratedValue)
    // after the first entity insert, branching the ExecutionContext so the
    // second insert's written value was invisible to the provider loop.
    // Access is serialized by the single-threaded EF save loop; no volatile needed.
    private long _lastInsertRowIdVal;

    /// <inheritdoc />
    public long GetLastInsertRowId() => Interlocked.Read(ref _lastInsertRowIdVal);

    /// <inheritdoc />
    public int GetLastChanges() => _sharedSqlParser?.LastChanges ?? 0;

    /// <summary>
    /// Sets the last insert rowid (called by insert operations).
    /// Internal method - not part of public API.
    /// </summary>
    internal void SetLastInsertRowId(long rowId) => Interlocked.Exchange(ref _lastInsertRowIdVal, rowId);
    
    /// <summary>
    /// Initializes a new instance of the <see cref="Database"/> class.
    /// ✅ REFACTORED: Uses IStorageEngine abstraction instead of hardcoded GroupCommitWAL
    /// ✅ SCDB Phase 1: Optionally accepts IStorageProvider for modern SCDB storage
    /// </summary>
    /// <param name="services">The service provider for dependency injection.</param>
    /// <param name="dbPath">The database directory path.</param>
    /// <param name="masterPassword">The master encryption password.</param>
    /// <param name="isReadOnly">Whether the database is readonly.</param>
    /// <param name="config">Optional database configuration.</param>
    /// <param name="storageProvider">Optional storage provider (for SCDB mode). If null, uses legacy IStorage.</param>
    public Database(
        IServiceProvider services, 
        string dbPath, 
        string masterPassword, 
        bool isReadOnly = false, 
        DatabaseConfig? config = null,
        IStorageProvider? storageProvider = null)
    {
        ArgumentNullException.ThrowIfNull(services);  // ✅ C# 15: Modern validation
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(masterPassword);

        _serviceProvider = services;
        _dbPath = Path.GetFullPath(dbPath);
        _masterPassword = masterPassword;
        this.isReadOnly = isReadOnly;
        this.config = config ?? DatabaseConfig.Default;
        SharpCoreDB.Services.DialectProfile.EnsureImplemented(this.config.SqlDialect);
        _storageProvider = storageProvider;  // ✅ SCDB Phase 1: Store storage provider

        // Requirement R-CW: the MVCC row store is the directory layout's; a single-file (.scdb) database keeps the
        // single-writer engine, so the mode is refused here instead of opening a database that could not honour it.
        if (this.config.ConcurrencyMode == ConcurrencyMode.MultiWriter && storageProvider is not null)
        {
            throw new NotSupportedException(
                "ConcurrencyMode.MultiWriter is available for the directory layout only — a single-file (.scdb) " +
                "database keeps the single-writer engine.");
        }

        // A read-only open must not touch the file system: it creates neither the directory nor the salt below. That is
        // what makes the mode safe to point at a read-only volume, and what lets a second, reader instance live beside a
        // writer in the same process.
        if (!isReadOnly)
        {
            Directory.CreateDirectory(_dbPath);
        }

        // Issue #675, directory layout: the same one-writer-per-database guarantee the single-file layout gets from its
        // lock. The lock file sits beside the directory (see DatabaseFileLock.ForDirectory), so it cannot make
        // Directory.Delete on an open database fail; a read-only open takes the shared holder when one exists and never
        // creates the file.
        // Requirement R-CW, phase 4 readiness: a multi-writer directory records its layout (and a single-writer open
        // of one is refused before anything is read or written), so the mode can never be lost into an empty database.
        // Checked before the lock is taken: a refusal must not leave the lock behind.
        EnsureConcurrencyLayout();

        try
        {
        AcquireDirectoryFileLock(isReadOnly, storageProvider);

        if (!isReadOnly && storageProvider is null)
        {
            // Issue #1289 follow-up: remove sibling temporary files a killed writer left behind.
            Services.AtomicFile.CleanupStaleTemporaryFiles(_dbPath);
        }

        var crypto = services.GetRequiredService<ICryptoService>();
        
        // SECURITY: Database-specific salt prevents rainbow table attacks. A directory with a .crypto bootstrap
        // (issue #767) unwraps its DEK from the bootstrap under the active policy instead of deriving the key
        // straight from .salt; legacy directories keep the .salt path.
        var dbSalt = GetDatabaseSalt(_dbPath, allowCreate: !isReadOnly);
        var masterKey = ResolveDirectoryKeyMaterial(_dbPath, masterPassword, dbSalt, crypto);
        
        // Initialize PageCache if enabled
        if (this.config.EnablePageCache)
        {
            pageCache = new(this.config.PageCacheCapacity, this.config.PageSize);  // ✅ C# 15: target-typed new
        }
        
        // ✅ UNIFIED: Create IStorage instance (underlying low-level storage with WAL)
        // Session 134: the record read cache is offered to writable handles only — a read-only handle beside a
        // writer cannot see that writer's invalidations (see Storage.RecordReadCache.cs).
        storage = new Services.Storage(crypto, masterKey, this.config, pageCache, enableRecordReadCache: !isReadOnly);
        userService = new UserService(crypto, storage, _dbPath);

        // Initialize query cache if enabled
        if (this.config.EnableQueryCache)
        {
            queryCache = new(this.config.QueryCacheSize);
        }

        // Issue #930: a commit a killed process left half applied is finished here — the commit log's end marker is the
        // single commit point, and a transaction that passed it has no rows to undo. Only an uncommitted transaction
        // falls through to the undo journal (issue #928): the rows it inserted are tombstoned here, before Load()
        // builds the indexes over them. Issue #1097: the transaction's durable DDL undo image is handled with the same
        // decision — a committed transaction discards it, an uncommitted one restores its files first so the row
        // journal runs against the layout the transaction began with.
        if (RecoverBatchCommitLog())
        {
            DiscardDdlUndoImage();
        }
        else
        {
            var ddlRestoredFiles = RecoverDdlUndoImage();
            RecoverBatchUndoJournal(ddlRestoredFiles);
        }

        // ✅ CRITICAL FIX: Load tables BEFORE initializing StorageEngine
        // This ensures tables dictionary is populated before any operations
        Load();

        // A persisted vector index is restored here, so the first vector query after a restart answers from the graph instead
        // of rebuilding it — and a graph whose vectors no longer match is discarded rather than trusted.
        RestoreVectorArtifacts();

        // ✅ UNIFIED: Create unified IStorageEngine that handles ALL persistence
        // StorageEngineFactory selects the optimal engine based on config
        // This engine internally uses IStorage and handles WAL properly
        if (!isReadOnly)
        {
            storageEngine = StorageEngineFactory.CreateEngine(
                this.config.StorageEngineType,
                this.config,
                storage,
                _dbPath);
            
            // ✅ OPTIONAL: Create GroupCommitWAL instance if UseGroupCommitWal is enabled
            // This provides instance-specific WAL files for concurrent database instances.
            // Requirement R-CW: a multi-writer database's WAL is its MVCC store log (<db>/mvcc.log) — every commit
            // writes its write set and a commit record carrying the transaction id and the commit LSN, checksummed and
            // flushed to disk before the commit is acknowledged, and recovery replays exactly that log. Opening the
            // single-writer WAL beside it would write records no durability depends on and that nothing replays.
            if (this.config.UseGroupCommitWal && ConcurrencyMode != ConcurrencyMode.MultiWriter)
            {
                groupCommitWal = new Services.GroupCommitWAL(
                    _dbPath,
                    this.config.WalDurabilityMode,
                    this.config.WalMaxBatchSize,
                    this.config.WalMaxBatchDelayMs,
                    _instanceId,
                    this.config.EnableAdaptiveWalBatching);
            }
        }
        
        // ✅ NOTE: Crash recovery is handled internally by each IStorageEngine implementation
        // AppendOnlyEngine and PageBasedEngine validate data integrity on startup
        }
        catch
        {
            _databaseFileLock?.Dispose();
            _databaseFileLock = null;
            ReleaseDirectoryWriterReservation();
            throw;
        }
    }

    /// <summary>
    /// Loads database metadata from disk and initializes tables.
    /// ✅ SCDB Phase 1: Uses IStorageProvider when available, falls back to IStorage for legacy mode
    /// ✅ FIX: Handles compressed metadata with auto-detection
    /// </summary>
    /// <summary>
    /// Loads database metadata.
    /// </summary>
    [SuppressMessage("Security", "S6549", Justification = "Database path is the user-configured storage root; derived metadata paths use fixed filenames.")]
    private void Load()
    {
        string? metaJson;
        bool metaExists;
        bool metaFileIsEmpty = false;
        // B5: set when auto-migration converts a legacy (1.x) table to the fixed-width layout.
        bool migratedAnyTable = false;
        
        if (_storageProvider is not null)
        {
            // ✅ SCDB Phase 1: Use modern storage provider (block-based)
            metaExists = _storageProvider.BlockExists("sys:metadata");
            
#if DEBUG
            System.Diagnostics.Debug.WriteLine($"[Load] Loading metadata from storage provider");
            System.Diagnostics.Debug.WriteLine($"[Load] Block exists: {metaExists}");
#endif
            
            if (metaExists)
            {
                var metaBytes = _storageProvider.ReadBlockAsync("sys:metadata").GetAwaiter().GetResult();
                if (metaBytes is not null)
                {
                    // ✅ FIX: Auto-detect and decompress if needed
                    metaBytes = DecompressMetadataIfNeeded(metaBytes);
                    
#if DEBUG
                    System.Diagnostics.Debug.WriteLine($"[Load] Metadata bytes after decompression: {metaBytes.Length}");
#endif
                    
                    metaJson = System.Text.Encoding.UTF8.GetString(metaBytes);
                }
                else
                {
                    metaJson = null;
                }
            }
            else
            {
                metaJson = null;
            }
        }
        else
        {
            // ✅ Legacy: Use IStorage (file-based)
            var metaPath = Path.Combine(_dbPath, PersistenceConstants.MetaFileName); // NOSONAR:S6549 - _dbPath is the user-configured storage root; derived paths use fixed filenames.
            metaExists = File.Exists(metaPath); // NOSONAR:S6549 - _dbPath is the user-configured storage root; derived paths use fixed filenames.
            
#if DEBUG
            System.Diagnostics.Debug.WriteLine($"[Load] Loading metadata from: {metaPath}");
            System.Diagnostics.Debug.WriteLine($"[Load] File exists: {metaExists}");
#endif
            if (metaExists)
            {
                try
                {
                    metaFileIsEmpty = new FileInfo(metaPath).Length == 0;
                }
                catch (IOException)
                {
                    // The read below reports the missing file; nothing to decide here.
                }
            }

            metaJson = storage.Read(metaPath);
        }

        // Issue #1289: a 0-byte meta.dat is a truncated write, not a password problem. Say so explicitly,
        // and do not fall through to the "new database" path when the metadata is unencrypted either.
        if (metaExists && metaFileIsEmpty)
        {
            throw new InvalidDataException(
                "The database metadata file 'meta.dat' exists but is empty (0 bytes), so the table definitions " +
                "cannot be read. The file was not written completely; restore meta.dat from a backup.");
        }

        // ✅ CRITICAL: If metadata file exists but cannot be decrypted, abort
        if (metaExists && metaJson is null)  // ✅ C# 15: is null pattern
        {
            // Typed so the provider can say "this database needs a password" rather than "the password is wrong"
            // (issue #676 item 3); the engine cannot tell the two apart because it always opens with a password.
            throw new DatabasePasswordIncorrectException(
                "Failed to decrypt database metadata. The master password may be incorrect or the database file is corrupted.");
        }
        
        // ✅ FIX: Handle empty/null metadata gracefully (valid for new databases)
        if (string.IsNullOrWhiteSpace(metaJson))
        {
            // ✅ 1.9.5: No metadata file at all → fresh 1.9.5+ database (spec ULIDs from birth).
            // Metadata exists but is empty → conservative: treat as pre-1.9.5 (may hold legacy ULIDs).
            _ulidSpec = !metaExists;

#if DEBUG
            System.Diagnostics.Debug.WriteLine("[Load] No metadata or empty metadata - new database");
#endif
            return;
        }

        // ✅ FIX: Handle empty JSON object or null literal (valid for new databases)
        var trimmedJson = metaJson.Trim();
        if (trimmedJson == "{}" || trimmedJson == "null" || trimmedJson == "[]")
        {
            // ✅ 1.9.5: Empty metadata without the ULID-spec marker → treat as pre-1.9.5 (conservative).
            _ulidSpec = !metaExists;

#if DEBUG
            System.Diagnostics.Debug.WriteLine($"[Load] Empty metadata structure: {trimmedJson}");
#endif
            return;
        }

#if DEBUG
        System.Diagnostics.Debug.WriteLine($"[Load] Metadata JSON length: {metaJson.Length}");
#endif

        Dictionary<string, object>? meta;
        try
        {
            meta = JsonSerializer.Deserialize(metaJson, MetadataJsonOptions.GetTypeInfo<Dictionary<string, object>>());
        }
        catch (JsonException ex)
        {
            // ✅ FIX: Improved error message with JSON preview for debugging
            var preview = metaJson.Length > 200 
                ? metaJson[..200] + "..." 
                : metaJson;
            
            throw new InvalidOperationException(
                $"Failed to parse database metadata JSON (length: {metaJson.Length}). " +
                $"The master password may be incorrect or the metadata is corrupted. " +
                $"JSON preview: {preview}", 
                ex);
        }
        catch (Exception ex)
        {
            // ✅ FIX: Catch other deserialization errors
            throw new InvalidOperationException(
                $"Failed to read database metadata (length: {metaJson.Length}). " +
                $"The master password may be incorrect or the metadata file is corrupted.", 
                ex);
        }
        
        // ✅ FIX: Handle null meta result
        if (meta is null)
        {
            // Metadata existed but could not be parsed → conservative pre-1.9.5 treatment.
            _ulidSpec = !metaExists;

#if DEBUG
            System.Diagnostics.Debug.WriteLine("[Load] Metadata deserialized to null");
#endif
            return;
        }

        // ✅ 1.9.5: Read the persisted ULID-spec marker. Databases created before 1.9.5 lack it,
        // so their stored ULID strings may use the legacy Base32 encoding (see MigrateLegacyUlids).
        _ulidSpec = ReadUlidSpecMarker(meta, metaExists);

        // Views and stored procedures are catalog objects, not tables: read them before the table block, whose early
        // returns below would otherwise drop the catalog of a database that holds only views.
        LoadCatalog(meta);

        if (meta.TryGetValue(PersistenceConstants.TablesKey, out var tablesObj) != true || tablesObj is null)
        {
#if DEBUG
            System.Diagnostics.Debug.WriteLine("[Load] No tables in metadata");
#endif
            return;
        }

        var tablesObjString = tablesObj.ToString();
        if (string.IsNullOrEmpty(tablesObjString))
        {
#if DEBUG
            System.Diagnostics.Debug.WriteLine("[Load] Empty tables object");
#endif
            return;
        }

        var tablesList = JsonSerializer.Deserialize(
            tablesObjString,
            MetadataJsonOptions.GetTypeInfo<List<Dictionary<string, object>>>());
        if (tablesList is null)
        {
#if DEBUG
            System.Diagnostics.Debug.WriteLine("[Load] Failed to deserialize tables list");
#endif
            return;
        }

#if DEBUG
        System.Diagnostics.Debug.WriteLine($"[Load] Loading {tablesList.Count} tables...");
#endif

        foreach (var tableDict in tablesList)
        {
            var table = JsonSerializer.Deserialize(
                JsonSerializer.Serialize(tableDict, MetadataJsonOptions.GetTypeInfo<Dictionary<string, object>>()),
                MetadataJsonOptions.GetTypeInfo<Table>());
            if (table is not null)  // ✅ C# 15: is not null pattern
            {
                if (ConcurrencyMode == ConcurrencyMode.MultiWriter)
                {
                    // A multi-writer database keeps its rows on the MVCC store: rebuild the table from the persisted
                    // descriptor instead of opening the single-writer record files (there are none to open).
                    var mvccTable = CreateMvccTable(table);
                    foreach (var definition in ReadIndexDefinitions(tableDict) ?? [])
                    {
                        // The declared indexes come back the way the single-writer path restores them; the map itself
                        // is rebuilt from the store's rows on the first lookup.
                        mvccTable.RegisterIndexDefinition(definition);
                    }

                    tables[table.Name] = mvccTable;
                    continue;
                }

                // The table's data file belongs to the directory that was opened, not to the location that was recorded
                // when the table was created. Metadata stores an absolute path, so a folder that was copied or moved
                // would otherwise point at the old directory: reading the original's file (or nothing, once it is gone)
                // — a copy that silently wrote into the database it was copied from.
                table.DataFile = ResolveDataFilePath(table.DataFile);

                // Backward compatibility: older metadata may not include StorageMode.
                // Infer PAGE_BASED when table data file uses the .pages convention.
                if (!tableDict.ContainsKey(nameof(Table.StorageMode)) &&
                    table.DataFile.EndsWith(".pages", StringComparison.OrdinalIgnoreCase))
                {
                    table.StorageMode = SharpCoreDB.Storage.Hybrid.StorageMode.PageBased;
                }

                table.SetStorage(storage);
                table.SetReadOnly(isReadOnly);
                // The deserialized table carries no DatabaseConfig; without it the dialect profile (spec 010) and other
                // config-driven table behaviour would silently fall back to their defaults after a reopen.
                table.SetConfig(config);

                // ✅ Phase 2: Set storage provider for delta-update optimization
                table.SetStorageProvider(_storageProvider);

                // ✅ NEW: Set database reference for last_insert_rowid() tracking
                table.SetDatabase(this);

                // ✅ FIX: Initialize storage engine for tables loaded from metadata
                // This ensures tables can read data from disk after database reopens
                if (!isReadOnly)
                {
                    table.InitializeStorageEngine();
                }

                // B5 (1.x → 2.0 record-format migration): the persisted fixed-width flag is now
                // authoritative — a legacy (1.x) table simply lacks it (variable-length records).
                // Opening a legacy table as fixed-width would misread its records, so when the
                // config opts into FixedWidthRecordLayout we AUTO-MIGRATE the legacy table instead.
                // Both Columnar and PageBased tables are migrated (PageBased tables are converted
                // to Columnar storage in-process first); read-only opens never rewrite data.
                if (!table.IsFixedWidthRecords && config is { FixedWidthRecordLayout: true })
                {
                    var storageMode = table.StorageMode;
                    if (!isReadOnly &&
                        (storageMode == SharpCoreDB.Storage.Hybrid.StorageMode.Columnar ||
                         storageMode == SharpCoreDB.Storage.Hybrid.StorageMode.PageBased))
                    {
                        table.MigrateToFixedWidth();
                        migratedAnyTable = true;
                    }
                }
                // §8c (2026-09-22): the same idea one layer in — an existing FIXED-WIDTH table whose stored inline
                // capacity is below the configured one is rewritten once, on the first writable open, so that "open it
                // and it upgrades" is true rather than half true (new tables got the capacity, existing ones kept
                // theirs). One-way: a config asking for a lower capacity never rewrites anything, and a read-only open
                // never does either — until the rewrite happens, the STORED capacity stays authoritative for reading,
                // which is what makes an interrupted or skipped upgrade harmless.
                // `config` is bound by the pattern instead of being tested and then re-read: the field is read
                // once, so no path can observe a null between the guard and the two uses below.
                else if (!isReadOnly &&
                         table.IsFixedWidthRecords &&
                         config is { } fixedWidthConfig &&
                         table.FixedWidthInlineValueBytes < fixedWidthConfig.FixedWidthInlineValueBytes &&
                         table.MigrateToInlineCapacity(fixedWidthConfig.FixedWidthInlineValueBytes) > 0)
                {
                    migratedAnyTable = true;
                }

                
                // ✅ CRITICAL FIX: Complete initialization of new DDL properties
                // Ensure lists have correct length
                while (table.IsAuto.Count < table.Columns.Count)
                {
                    table.IsAuto.Add(false);
                }
                while (table.AutoIncrementSeeds.Count < table.Columns.Count)
                {
                    table.AutoIncrementSeeds.Add(1);
                }
                while (table.AutoIncrementSteps.Count < table.Columns.Count)
                {
                    table.AutoIncrementSteps.Add(1);
                }
                while (table.IsNotNull.Count < table.Columns.Count)
                {
                    table.IsNotNull.Add(false);
                }
                while (table.DefaultValues.Count < table.Columns.Count)
                {
                    table.DefaultValues.Add(null);
                }
                // ✅ Phase 2: Backward compatible — missing default expressions default to null
                // REQUIRED: Table.Insert indexes DefaultExpressions[i] without bounds checks,
                // so this list MUST be padded to the column count after deserialization.
                while (table.DefaultExpressions.Count < table.Columns.Count)
                {
                    table.DefaultExpressions.Add(null);
                }

                // UNIQUE constraints are enforced through automatic unique indexes; tables created before they existed
                // get theirs here. Registration builds nothing, so rows stored earlier never block an open.
                table.EnsureUniqueConstraintIndexes();
                // ✅ Phase 2: Backward compatible — missing column check expressions default to null
                // REQUIRED: Table.Insert indexes ColumnCheckExpressions[i] without bounds checks,
                // so this list MUST be padded to the column count after deserialization.
                while (table.ColumnCheckExpressions.Count < table.Columns.Count)
                {
                    table.ColumnCheckExpressions.Add(null);
                }
                // Backward compatible — metadata written before computed columns existed carries none: pad the list so
                // it is parallel to the columns (null = plain column).
                while (table.GeneratedColumnExpressions.Count < table.Columns.Count)
                {
                    table.GeneratedColumnExpressions.Add(null);
                }
                // Issue #874: metadata written before the generation kinds existed carries none (null = nothing recorded).
                table.ColumnGenerationKinds ??= [];
                SharpCoreDB.DataStructures.ColumnGenerationKind.Pad(table.ColumnGenerationKinds, table.Columns.Count);
                // Backward compatible — metadata written before the names existed carries none: pad so the parallel
                // list matches the CHECK expressions (null = unnamed).
                while (table.TableCheckConstraintNames.Count < table.TableCheckConstraints.Count)
                {
                    table.TableCheckConstraintNames.Add(null);
                }
                // ✅ COLLATE Phase 1: Backward compatible — missing collations default to Binary
                while (table.ColumnCollations.Count < table.Columns.Count)
                {
                    table.ColumnCollations.Add(CollationType.Binary);
                }
                // Declared index definitions are replayed here — the same registration path the DDL uses — so the
                // catalogue and a UNIQUE index's enforcement come back with the table. The DTO carries them; the Table
                // itself has no settable property for them, so they are read from the metadata dictionary.
                table.RestoreIndexDefinitions(ReadIndexDefinitions(tableDict));
                // ✅ Phase 9: Backward compatible — missing locale names default to null
                while (table.ColumnLocaleNames.Count < table.Columns.Count)
                {
                    table.ColumnLocaleNames.Add(null);
                }
                
#if DEBUG
                System.Diagnostics.Debug.WriteLine($"[Load] Table {table.Name} reinitialized - Columns: {table.Columns.Count}, IsAuto: {table.IsAuto.Count}, IsNotNull: {table.IsNotNull.Count}");
                System.Diagnostics.Debug.WriteLine($"[Load] PrimaryKeyIndex: {table.PrimaryKeyIndex}");
#endif
                
                // ✅ CRITICAL FIX: Rebuild Primary Key index after deserialization
                if (table.PrimaryKeyIndex >= 0)
                {
#if DEBUG
                    System.Diagnostics.Debug.WriteLine($"[Load] Primary key column: {table.Columns[table.PrimaryKeyIndex]}");
                    System.Diagnostics.Debug.WriteLine($"[Load] Rebuilding Primary Key B-Tree index...");
#endif
                    
                    try
                    {
                        table.RebuildPrimaryKeyIndexFromDisk();
                        
#if DEBUG
                        System.Diagnostics.Debug.WriteLine("[Load] ✅ Primary Key index rebuilt successfully!");
#endif
                    }
                    catch (Exception ex)
                    {
#if DEBUG
                        System.Diagnostics.Debug.WriteLine($"[Load] ⚠️  WARNING: Failed to rebuild PK index: {ex.Message}");
#endif
                        // Continue loading - table will work but without index optimization
                        // Suppress unused variable warning for release builds
                        _ = ex;
                    }
                }

                // ✅ AUTO INCREMENT: Initialize counters from existing data if not in metadata
                table.InitializeAutoIncrementCountersFromData();

                tables[table.Name] = table;
#if DEBUG
                System.Diagnostics.Debug.WriteLine($"[Load] Loaded table: {table.Name}");
#endif
            }
        }
        
#if DEBUG
        System.Diagnostics.Debug.WriteLine($"[Load] Total tables loaded: {tables.Count}");
#endif

        // B5: persist the new record-format flags (and rebuilt indexes) when auto-migration
        // converted any legacy table during this load.
        // A read-only instance cannot persist a migration: the in-memory layout is upgraded so reads are correct, and the
        // next read-write open records it.
        if (!isReadOnly && migratedAnyTable)
        {
            SaveMetadata();
        }
    }

    /// <summary>
    /// Saves database metadata to disk.
    /// ✅ SCDB Phase 1: Uses IStorageProvider when available, falls back to IStorage for legacy mode
    /// ✅ FIX: Ensures immediate flush for durability
    /// ✅ FIX: Adds Brotli compression support (60-80% size reduction)
    /// </summary>
    private void SaveMetadata()
    {
        // Issue #1097: a schema change inside an open directory transaction saves the new metadata eagerly, so
        // capture the pre-transaction metadata bytes in the durable DDL undo image first (first snapshot wins).
        if (_batchUpdateActive && _storageProvider is null)
        {
            SnapshotDdlUndoFile(Path.Combine(_dbPath, PersistenceConstants.MetaFileName));
        }

        MetadataSaveCount++;

        // v2 (AOT readiness): strongly-typed DTO preserves the legacy anonymous-type JSON shape.
        var tablesList = tables.Values.OfType<Table>().Select(t => new TableMetadataDto
        {
            Name = t.Name,
            Columns = t.Columns,
            ColumnTypes = t.ColumnTypes,
            PrimaryKeyIndex = t.PrimaryKeyIndex,
            HasInternalRowId = t.HasInternalRowId,  // ✅ AUTO-ROWID: Persist internal _rowid flag
            DataFile = ToPersistedDataFile(t.DataFile),
            StorageMode = t.StorageMode,
            IsAuto = t.IsAuto,
            AutoIncrementSeeds = t.AutoIncrementSeeds,
            AutoIncrementSteps = t.AutoIncrementSteps,
            IsNotNull = t.IsNotNull,
            DefaultValues = t.DefaultValues,
            DefaultExpressions = t.DefaultExpressions,
            CreateSql = t.CreateSql,
            ColumnCheckExpressions = t.ColumnCheckExpressions,  // CHECK constraints: enforced after a reopen too
            GeneratedColumnExpressions = t.GeneratedColumnExpressions,
            ColumnGenerationKinds = t.ColumnGenerationKinds.Exists(static kind => kind is not null) ? t.ColumnGenerationKinds : null,
            TableCheckConstraints = t.TableCheckConstraints,
            TableCheckConstraintNames = t.TableCheckConstraintNames,
            DeclaredConstraintNames = t.DeclaredConstraintNames.Count > 0 ? t.DeclaredConstraintNames : null,
            ColumnLocaleNames = t.ColumnLocaleNames,  // the culture a LOCALE collation names, not just its type
            // Declared index definitions: an index — and with it a UNIQUE index's enforcement — survives a reopen.
            Indexes = t.RegisteredIndexDefinitions.Count > 0 ? [.. t.RegisteredIndexDefinitions] : null,
            UniqueConstraints = t.UniqueConstraints,
            ForeignKeys = t.ForeignKeys,  // Added for Phase 1.2
            ColumnCollations = t.ColumnCollations,  // ✅ COLLATE Phase 1: Persist per-column collation
            AutoIncrementCounters = t.AutoIncrementCounters,  // ✅ AUTO INCREMENT: Persist counter state
            IsFixedWidthRecords = t.IsFixedWidthRecords,  // B5: persist the record format (1.x → 2.0)
            // §4b: persist the inline capacity too — it is part of the same layout, and a reopened table without it
            // decoded every inlined value as an overflow offset (DBNull). Missing in older metadata = 0 = the
            // historical layout, so this is backward compatible.
            FixedWidthInlineValueBytes = t.FixedWidthInlineValueBytes,
        }).ToList();

        // A multi-writer database's tables are MvccTables: the schema travels in the same descriptor shape, so a
        // reopen rebuilds them (Database.CreateMvccTable) from what the DDL created.
        tablesList.AddRange(tables.Values.OfType<SharpCoreDB.Storage.Mvcc.MvccTable>().Select(mvcc => new TableMetadataDto
        {
            Name = mvcc.Name,
            Columns = [.. mvcc.Columns],
            ColumnTypes = [.. mvcc.ColumnTypes],
            PrimaryKeyIndex = mvcc.PrimaryKeyIndex,
            HasInternalRowId = mvcc.HasInternalRowId,
            DataFile = string.Empty,
            StorageMode = SharpCoreDB.Storage.Hybrid.StorageMode.Columnar,
            IsAuto = [.. mvcc.IsAuto],
            IsNotNull = [.. mvcc.IsNotNull],
            DefaultValues = [.. mvcc.DefaultValues],
            ColumnCollations = [.. mvcc.ColumnCollations],
            ColumnLocaleNames = [.. mvcc.ColumnLocaleNames],
            UniqueConstraints = [.. mvcc.UniqueConstraints],
            ForeignKeys = [.. mvcc.ForeignKeys],
            CreateSql = mvcc.CreateSql,
            // Declared indexes travel the way they do for a single-writer table: the definition survives a reopen,
            // the map is rebuilt from the store's rows on first lookup.
            Indexes = mvcc.RegisteredIndexDefinitions.Count > 0 ? [.. mvcc.RegisteredIndexDefinitions] : null,
        }));
        
        var meta = new Dictionary<string, object> { [PersistenceConstants.TablesKey] = tablesList };
        // ✅ 1.9.5: Persist the ULID-spec marker so reopened databases know whether they were created
        // by 1.9.5+ (spec-compliant ULIDs) or earlier (legacy ULIDs needing MigrateLegacyUlids()).
        meta[PersistenceConstants.UlidSpecMarkerKey] = _ulidSpec ?? true;

        // Views and stored procedures travel in the same document, so one save keeps the whole schema consistent and a
        // database with no catalog objects keeps writing the exact bytes it always did.
        var catalog = CaptureCatalog();
        if (HasCatalogContent(catalog))
        {
            meta[PersistenceConstants.CatalogKey] = catalog;
        }
        var metaJson = JsonSerializer.Serialize(meta, MetadataJsonOptions.GetTypeInfo<Dictionary<string, object>>());
        
        if (_storageProvider is not null)
        {
            // ✅ SCDB Phase 1: Use modern storage provider (block-based)
            var metaBytes = System.Text.Encoding.UTF8.GetBytes(metaJson);
            
            // ✅ FIX: Add compression support
            // Only compress for SingleFileStorageProvider (not for mock providers in tests)
            var provider = _storageProvider as SingleFileStorageProvider;
            var shouldCompress = provider?.Options?.CompressMetadata ?? false;
            var metadataLevel = provider?.Options?.MetadataCompressionLevel ?? SharpCoreDB.Compression.OptionalCompressionLevel.Fastest;

            if (shouldCompress && metaBytes.Length > 256)  // Only compress if worth it
            {
                metaBytes = CompressMetadata(metaBytes, metadataLevel);
#if DEBUG
                var originalSize = System.Text.Encoding.UTF8.GetByteCount(metaJson);
                var compressionRatio = (1.0 - ((double)metaBytes.Length / originalSize)) * 100;
                System.Diagnostics.Debug.WriteLine($"[SaveMetadata] Compressed {originalSize} → {metaBytes.Length} bytes ({compressionRatio:F1}% reduction) using {metadataLevel}");
#endif
            }
            
            _storageProvider.WriteBlockAsync("sys:metadata", metaBytes).GetAwaiter().GetResult();
            
            // ✅ FIX: Ensure metadata is flushed to disk immediately for durability
            // This fixes the reopen issue where metadata wasn't persisted on database creation
            _storageProvider.FlushAsync().GetAwaiter().GetResult();
            
#if DEBUG
            System.Diagnostics.Debug.WriteLine($"[SaveMetadata] Saved and flushed metadata ({metaBytes.Length} bytes)");
#endif
        }
        else
        {
            // ✅ Legacy: Use IStorage (file-based) - no compression
            storage.Write(Path.Combine(_dbPath, PersistenceConstants.MetaFileName), metaJson);
        }
        
        _metadataDirty = false;
        _schemaDirty = false;
    }

    /// <summary>
    /// Compresses metadata using Brotli with the specified compression level.
    /// Format: [Magic: "BROT" (4 bytes)] [Compressed Data]
    /// </summary>
    internal static byte[] CompressMetadata(byte[] data, SharpCoreDB.Compression.OptionalCompressionLevel level)
    {
        using var output = new MemoryStream();
        
        // Write magic header for auto-detection
        output.Write("BROT"u8);
        
        // Map to BCL CompressionLevel
        var compressionLevel = level switch
        {
            SharpCoreDB.Compression.OptionalCompressionLevel.Fastest => CompressionLevel.Fastest,
            SharpCoreDB.Compression.OptionalCompressionLevel.SmallestSize => CompressionLevel.SmallestSize,
            _ => CompressionLevel.Optimal
        };

        // Compress with Brotli
        using (var brotli = new BrotliStream(output, compressionLevel, leaveOpen: true))
        {
            brotli.Write(data);
        }
        
        return output.ToArray();
    }

    /// <summary>
    /// Decompresses metadata if it has the Brotli magic header.
    /// Auto-detects compressed vs raw JSON.
    /// </summary>
    internal static byte[] DecompressMetadataIfNeeded(byte[] data)
    {
        // Check for Brotli magic header
        if (data.Length > 4 && 
            data[0] == (byte)'B' && 
            data[1] == (byte)'R' && 
            data[2] == (byte)'O' && 
            data[3] == (byte)'T')
        {
            // Compressed data - decompress
            using var input = new MemoryStream(data, 4, data.Length - 4); // Skip magic header
            using var brotli = new BrotliStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            brotli.CopyTo(output);
            return output.ToArray();
        }
        
        // Raw JSON - return as-is
        return data;
    }

    /// <summary>
    /// Determines if a SQL command changes the database schema.
    /// </summary>
    /// <param name="sql">The SQL command.</param>
    /// <returns>True if schema-changing command.</returns>
    private static bool IsSchemaChangingCommand(string sql)
    {
        // §2 instrumentation (2026-09-16): stamped to settle whether this per-statement post-dispatch test is part of
        // the single-row-statement profile's unattributed 26.2 µs. It should be negligible — this is already the
        // span-based replacement for a per-statement ToUpperInvariant — and the measurement decides, not the reading.
        long classifyStart = SharpCoreDB.Diagnostics.WritePathProfiler.Stamp();

        // Span-based ordinal check — the previous TrimStart().ToUpperInvariant() allocated a full
        // uppercased copy of the statement on every ExecuteSQL call (measured as part of the
        // per-statement SQL overhead; the statement text itself is already case-preserved).
        var span = sql.AsSpan().TrimStart();
        var result = IsSchemaChangingStart(span);

        SharpCoreDB.Diagnostics.WritePathProfiler.Add(
            SharpCoreDB.Diagnostics.WritePathProfiler.Stage.Classify, classifyStart);
        return result;
    }

    /// <summary>
    /// Whether a statement whose leading whitespace is already removed changes the schema: <c>CREATE </c>,
    /// <c>ALTER </c> or <c>DROP </c>.
    /// <para>
    /// The batch dispatchers' pre-scan (session 130) calls this once per statement for the whole batch instead of
    /// re-trimming every statement after the classified batch ran; the single-statement path
    /// (<see cref="IsSchemaChangingCommand"/>) keeps its own profiler stamp around the same test.
    /// </para>
    /// </summary>
    /// <param name="trimmedStart">The statement with its leading whitespace removed.</param>
    /// <returns>True if the statement changes the schema.</returns>
    internal static bool IsSchemaChangingStart(ReadOnlySpan<char> trimmedStart) =>
        Services.SqlIdentifierScanner.TrySkipKeyword(trimmedStart, 0, "CREATE", out _)
        || Services.SqlIdentifierScanner.TrySkipKeyword(trimmedStart, 0, "ALTER", out _)
        || Services.SqlIdentifierScanner.TrySkipKeyword(trimmedStart, 0, "DROP", out _);

    /// <summary>
    /// Resolves the directory content key: the <c>.crypto</c> bootstrap (issue #767) when present (policy-validated,
    /// password wrap unwrapped), otherwise the legacy <c>.salt</c> derivation.
    /// </summary>
    private byte[] ResolveDirectoryKeyMaterial(
        string dbPath, string masterPassword, string dbSalt, ICryptoService crypto)
    {
        _cryptoPolicy = DatabaseCryptoPolicyScope.Pending ?? _cryptoPolicy;
        var cryptoPath = Path.Combine(Path.GetFullPath(dbPath), ".crypto");
        if (!File.Exists(cryptoPath))
        {
            return crypto.DeriveKey(masterPassword, dbSalt);
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(cryptoPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Failed to read the .crypto bootstrap: {ex.Message}", ex);
        }

        var bootstrap = CryptoBootstrap.Parse(bytes);
        _cryptoPolicy.ValidateRead(bootstrap.AeadSuite, cryptoPath, migration: _cryptoPolicy.AllowRevokedForMigration);
        var wrap = bootstrap.Wraps.FirstOrDefault(static candidate =>
            candidate.Salt.Length > 0 && candidate.WrappedKey.Length > 0)
            ?? throw new InvalidDataException("The .crypto bootstrap has no usable password wrap.");
        try
        {
            var dek = CryptoEnvelope.UnwrapPasswordWrap(bootstrap, wrap, masterPassword);
            _directoryBootstrap = bootstrap;
            return dek;
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException(
                "The password could not unwrap the directory data key (wrong password or tampered .crypto bootstrap).",
                ex);
        }
    }

    /// <summary>
    /// Gets or creates the database-specific salt for key derivation.
    /// </summary>
    /// <param name="dbPath">The database path.</param>
    /// <summary>
    /// Reads the database's salt, creating it when <paramref name="allowCreate"/> permits.
    /// </summary>
    /// <remarks>
    /// A read-only open passes <paramref name="allowCreate"/> = false: it never writes, so a database whose salt is
    /// missing is reported instead of being given a new one — a fresh salt derives a different key and would make the
    /// data unreadable rather than readable.
    /// </remarks>
    /// <param name="dbPath">The database directory.</param>
    /// <param name="allowCreate">Whether a missing salt may be created.</param>
    /// <returns>Base64-encoded salt string.</returns>
    private static string GetDatabaseSalt(string dbPath, bool allowCreate)
    {
        var saltFilePath = Path.Combine(Path.GetFullPath(dbPath), ".salt");
        
        try
        {
            if (File.Exists(saltFilePath))
            {
                var saltBytes = File.ReadAllBytes(saltFilePath);
                
                if (saltBytes.Length == CryptoConstants.DATABASE_SALT_SIZE)
                    return Convert.ToBase64String(saltBytes);
            }

            if (!allowCreate)
            {
                throw new InvalidOperationException(
                    $"The database at '{dbPath}' has no valid .salt file, so its key cannot be derived. Open it " +
                    "read-write once (the salt is created on the first open), or restore .salt from a backup. " +
                    "A read-only open never writes.");
            }
            
            var newSalt = new byte[CryptoConstants.DATABASE_SALT_SIZE];
            RandomNumberGenerator.Fill(newSalt);
            
            Services.AtomicFile.WriteAllBytes(saltFilePath, newSalt);
            File.SetAttributes(saltFilePath, FileAttributes.Hidden);
            
            return Convert.ToBase64String(newSalt);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Failed to create database salt file: {ex.Message}. Ensure directory is writable.", ex);
        }
    }

    /// <inheritdoc />
    public void CreateUser(string username, string password) => userService.CreateUser(username, password);

    /// <inheritdoc />
    public bool Login(string username, string password) => userService.Login(username, password);

    /// <inheritdoc />
    public bool UserExists(string username) => userService.UserExists(username);

    /// <inheritdoc />
    public IReadOnlyList<string> GetUsers() => userService.GetUsers();

    /// <inheritdoc />
    public bool DeleteUser(string username) => userService.DeleteUser(username);

    /// <inheritdoc />
    public bool ChangeUserPassword(string username, string currentPassword, string newPassword) =>
        userService.ChangeUserPassword(username, currentPassword, newPassword);

    /// <inheritdoc />
    public IDatabase Initialize(string dbPath, string masterPassword) => this;

    /// <summary>Gets what protects this database (issue #767): suites, key id, wraps and policy.</summary>
    /// <returns>The crypto information of the database.</returns>
    public SharpCoreDB.Services.Cryptography.CryptoInfo GetCryptoInfo()
    {
        if (_storageProvider is Storage.SingleFileStorageProvider single)
        {
            return single.GetCryptoInfo();
        }

        if (_directoryBootstrap is not null)
        {
            return CryptoInfo.FromBootstrap(_directoryBootstrap, _cryptoPolicy);
        }

        return CryptoInfo.Legacy(keyId: 1, isPasswordMode: true, _cryptoPolicy);
    }

    /// <summary>
    /// Migrates this directory database to <paramref name="targetSuite"/> crash-safely (issue #767): the data is
    /// logically copied into a sibling temp directory with a target-suite <c>.crypto</c> bootstrap, verified and
    /// swapped in with the original kept as <c>.backup</c>.
    /// </summary>
    /// <param name="targetSuite">The target AEAD suite.</param>
    /// <param name="options">Migration options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The migration result.</returns>
    public Task<CryptoMigrationResult> UpgradeCryptoSuiteAsync(
        AeadSuiteId targetSuite,
        CryptoMigrationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new CryptoMigrationOptions();
        var request = new DirectoryMigrationRequest(
            this,
            _dbPath,
            _masterPassword,
            _cryptoPolicy,
            targetSuite,
            options,
            (tempPath, password, policy) =>
            {
                DatabaseCryptoPolicyScope.Set(policy);
                try
                {
                    return new Database(_serviceProvider, tempPath, password, isReadOnly: false, config);
                }
                finally
                {
                    DatabaseCryptoPolicyScope.Set(null);
                }
            },
            BeforeSwap: Dispose);
        return CryptoMigrationRunner.MigrateDirectoryAsync(request, cancellationToken);
    }

    /// <inheritdoc />
    public void Flush()
    {
        if (isReadOnly)
            return;

        // §5.3 session 2 (2026-09-26): this call is the caller's explicit durability boundary, and on the
        // default-job UPDATE pass it sits INSIDE the timed window (the harness stops its clock after it), with
        // no stamp of its own — so a batch-level flush was indistinguishable from per-operation glue there.
        long dbFlushStart = Diagnostics.WritePathProfiler.Stamp();
        try
        {
            // ✅ CRITICAL: Flush WAL batch buffer FIRST
            // Rows 101-200 may still be queued in the batch buffer waiting for batch completion
            // Must flush them before storage engine
            // §5.3 session 2 (2026-09-26): the plan's §2 recorded `wal-flush` as having no writer anywhere;
            // this is its first one, and it separates the WAL-batch-buffer half of an explicit flush from the
            // table/engine half below (which `db-flush` covers).
            long walFlushStart = Diagnostics.WritePathProfiler.Stamp();
            FlushBatchWalBuffer();
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.WalFlush, walFlushStart);
            
            // ✅ CRITICAL: Flush BOTH storage engine AND all table data
            // Storage engine handles low-level persistence, but table data lives in memory
            // Must flush tables to disk before calling storageEngine.Flush()
            foreach (var table in tables.Values)
            {
                try
                {
                    table.Flush();  // Persist in-memory table data
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Flush] WARNING: Failed to flush table {table.Name}: {ex.Message}");
                    _ = ex;
                }
            }
            
            // ✅ SCDB Phase 1: Flush storage provider if using SCDB mode
            if (_storageProvider is not null)
            {
                _storageProvider.FlushAsync().GetAwaiter().GetResult();
            }
            
            // Then flush storage engine (handles any remaining WAL/transaction buffers)
            if (storageEngine is not null)
            {
                storageEngine.Flush();
            }
            
            // Issue #532: only serialize the schema when it actually changed. A data-only flush used to
            // call SaveMetadata() unconditionally, paying a full TableMetadataDto build + JSON
            // serialization + meta.dat rewrite on every per-row durability barrier (~1.45 ms/op NTFS,
            // ~25 ms/op ReFS). The DDL path persists the schema eagerly through ForceSave(), so
            // _schemaDirty is clear here on a data-only flush and this branch is skipped. The data
            // flush above (WAL batch buffer, tables, storage provider, storage engine) is unchanged, so
            // durability is untouched.
            if (_schemaDirty)
            {
                SaveMetadata();
            }
            _metadataDirty = false;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to flush database changes: {ex.Message}", ex);
        }
        finally
        {
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.DbFlush, dbFlushStart);
        }

        // After the data and schema are on disk, and deliberately outside the DbFlush measurement: serializing a vector index
        // is not part of the write path this profiler guards, and on a database without one it is a single null check.
        PersistVectorArtifacts();
    }

    /// <inheritdoc />
    public void ForceSave()
    {
        if (isReadOnly)
            return;

        try
        {
#if DEBUG
            System.Diagnostics.Debug.WriteLine("[ForceSave] Flushing storage engine...");
#endif
            
            // ✅ SCDB Phase 1: Flush storage provider if using SCDB mode
            if (_storageProvider is not null)
            {
                _storageProvider.FlushAsync().GetAwaiter().GetResult();
            }
            
            // ✅ UNIFIED: Delegate to IStorageEngine for guaranteed persistence
            // IStorageEngine.Flush() handles all engine types consistently
            if (storageEngine is not null)
            {
                storageEngine.Flush();
            }
            else
            {
                // Fallback: manually flush all tables
                foreach (var table in tables.Values)
                {
                    try
                    {
                        table.Flush();
#if DEBUG
                        System.Diagnostics.Debug.WriteLine($"[ForceSave] Flushed table: {table.Name}");
#endif
                    }
                    catch (Exception ex)
                    {
#if DEBUG
                        System.Diagnostics.Debug.WriteLine($"[ForceSave] WARNING: Failed to flush table {table.Name}: {ex.Message}");
#endif
                        _ = ex;
                    }
                }
            }
            
            SaveMetadata();
            
#if DEBUG
            System.Diagnostics.Debug.WriteLine("[ForceSave] Metadata saved successfully!");
#endif
        }
        catch (Exception ex)
        {
#if DEBUG
            System.Diagnostics.Debug.WriteLine($"[ForceSave] ERROR: {ex.Message}");
#endif
            throw new InvalidOperationException($"Failed to force save database: {ex.Message}", ex);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes the database asynchronously, properly awaiting storage provider shutdown.
    /// Use <c>await using</c> to avoid the sync-over-async hang in single-file disposal paths.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;

        RollbackOpenBatchTransactionOnDispose();
        PersistBeforeDispose();

        if (_storageProvider is not null)
        {
            await _storageProvider.DisposeAsync().ConfigureAwait(false);
        }

        ReleaseManagedResources();

        _disposed = true;
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes the database and releases all resources.
    /// </summary>
    /// <param name="disposing">True if disposing managed resources.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;

        if (disposing)
        {
            RollbackOpenBatchTransactionOnDispose();
            PersistBeforeDispose();

            // ✅ SCDB Phase 1: Dispose storage provider if using SCDB mode
            _storageProvider?.Dispose();

            ReleaseManagedResources();
        }

        _disposed = true;
    }

    /// <summary>
    /// Rolls back a single-writer transaction still open when the database is disposed (issue #1097): closing a
    /// database with an open transaction discards its uncommitted writes, as SQLite rolls back the transaction of a
    /// closed connection. The transaction's active flag is shared by database path, so leaving it behind made the
    /// next open refuse <c>BEGIN</c> with "Batch update already active" and kept the uncommitted rows in the file.
    /// </summary>
    private void RollbackOpenBatchTransactionOnDispose()
    {
        if (!_batchUpdateActive)
        {
            return;
        }

        try
        {
            // Issue #1160: a successful rollback at dispose discards the recovery image, as SQL ROLLBACK does.
            CancelBatchUpdate();
        }
        catch (Exception)
        {
            // Dispose must still release the handles; a failed rollback must not hide the disposal.
        }
    }

    /// <summary>
    /// Writes the vector artifacts and the metadata one last time, while the storage is still open.
    /// </summary>
    private void PersistBeforeDispose()
    {
        if (isReadOnly)
        {
            return;
        }

        try
        {
            // The index is complete here and the storage is still open, so the artifact can be written before the
            // handles close.
            PersistVectorArtifacts();
            SaveMetadata();
        }
        catch (Exception ex)
        {
#if DEBUG
            System.Diagnostics.Debug.WriteLine($"[SharpCoreDB] Failed to save metadata during dispose: {ex.Message}");
#endif
            _ = ex;
        }
    }

    /// <summary>
    /// Releases everything this instance holds open: the cached table-file handles, the storage engine and WAL, the
    /// caches, and every table's storage engine.
    /// <para>
    /// Both <see cref="Dispose(bool)"/> and <see cref="DisposeAsync"/> run this, because issue #663 was exactly the
    /// two paths having drifted apart: the async path never closed the cached <c>&lt;table&gt;.dat</c> handles, so a
    /// directory database stayed locked after <c>DisposeAsync</c> and could not be renamed — which is what
    /// <see cref="DatabaseFactory.ChangePassword"/> does on a directory layout.
    /// </para>
    /// </summary>
    private void ReleaseManagedResources()
    {
        // Close the cached read/write handles first so the table flush below starts from a clean slate.
        (storage as Services.Storage)?.CloseReadHandles();

        // ✅ UNIFIED: Dispose storage engine if available
        // This ensures all resources are released properly
        storageEngine?.Dispose();
        groupCommitWal?.Dispose();  // ✅ Dispose GroupCommitWAL if it was created
        DisposeMvccStore();  // requirement R-CW: the multi-writer store's log, when this database opened one
        CloseBatchUndoJournal(deleteFile: false);  // issue #928: releases the handle; an uncommitted journal stays for the next open
        pageCache?.Clear(false, null);
        queryCache?.Clear();
        ClearPlanCache();  // ✅ Clear query plan cache on disposal

        // ✅ B6: flush + release each table's storage engine so pending page-based writes are
        // persisted. A single INSERT/UPDATE never flushes the page cache, so without this a
        // reopened PageBased table returned zero rows (data loss on dispose).
        foreach (var table in tables.Values.OfType<Table>())
        {
            try { table.Dispose(); } catch { /* best-effort */ }
        }

        // ✅ Close the handles again: a table's dispose compacts deferred deletes and flushes its engine, and that
        // flush goes through the same cached write handles — so a handle can be re-opened during the loop above and
        // must not outlive the dispose. This is what keeps `<table>.dat`/`<table>.ovf` free for a directory rename.
        (storage as Services.Storage)?.CloseReadHandles();

        // Issue #675: the database is closed, so the process-level lock goes with it. Released last, after every table
        // and storage engine above, so another process cannot take the database while this one is still flushing.
        _databaseFileLock?.Dispose();
        _databaseFileLock = null;

        ReleaseDirectoryWriterReservation();
    }

    private void AcquireDirectoryFileLock(bool isReadOnly, IStorageProvider? storageProvider)
    {
        if (storageProvider is not null)
        {
            return;
        }

        if (!isReadOnly && this.config.ConcurrencyMode != ConcurrencyMode.MultiWriter)
        {
            ReserveDirectoryWriterSlot();
        }

        _databaseFileLock = DatabaseFileLock.Acquire(
            DatabaseFileLock.ForDirectory(_dbPath),
            _dbPath,
            mayCreate: !isReadOnly);
    }

    private void ReleaseDirectoryWriterReservation()
    {
        if (_directoryWriterReservationKey is { } reservationKey)
        {
            _directoryWriterReservationKey = null;
            lock (InProcessDirectoryWriterGate)
            {
                InProcessDirectoryWriters.Remove(reservationKey);
            }
        }
    }

    private void ReserveDirectoryWriterSlot()
    {
        var fullPath = Path.GetFullPath(_dbPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var key = OperatingSystem.IsLinux() ? fullPath : fullPath.ToLowerInvariant();

        lock (InProcessDirectoryWriterGate)
        {
            if (InProcessDirectoryWriters.ContainsKey(key))
            {
                throw new DatabaseInUseException(
                    $"The database '{_dbPath}' is already open read-write in this process. SharpCoreDB allows one " +
                    "writer per database at a time; close the existing handle before opening another one.");
            }

            InProcessDirectoryWriters[key] = 1;
            _directoryWriterReservationKey = key;
        }
    }

    /// <summary>
    /// Executes a simple point-lookup SELECT and returns zero-allocation <see cref="StructRow"/>
    /// results (struct enumerable — foreach on the returned value is allocation-free). Avoids
    /// per-row Dictionary allocations and value boxing (~200 B → ~20 B per row). Supports the
    /// simple "SELECT [*|col] FROM t [WHERE col = @param|'literal'] [LIMIT n]" shape; more complex
    /// queries throw <see cref="NotSupportedException"/>.
    /// </summary>
    public DataStructures.StructRowQueryEnumerable ExecuteQueryStruct(string sql, Dictionary<string, object?>? parameters = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        var entry = GetOrAddPlan(sql, parameters, SqlCommandType.SELECT);
        var sqlParser = GetSharedSqlParser();

        if (entry is not null)
        {
            return sqlParser.ExecuteQueryStruct(entry.CachedPlan, parameters);
        }

        var parts = SqlLiteralScanner.SplitStatement(sql);
        return sqlParser.ExecuteQueryStruct(new CachedQueryPlan(sql, parts), parameters);
    }

    /// <summary>
    /// Backward compatible ExecuteQuery that routes simple SELECT * to StructRow for speed.
    /// </summary>
    [Obsolete("Limited SQL support (no ORDER BY, LIMIT, JOIN). Use ExecuteQuery(string, Dictionary<string, object?>?) from Database.Execution which routes through SqlParser for full SQL support.")]
    public List<Dictionary<string, object>> ExecuteQuery(string sql)
    {
        return ExecuteQuery(sql, parameters: null, noEncrypt: false);
    }
}
