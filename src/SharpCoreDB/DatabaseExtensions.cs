// <copyright file="DatabaseExtensions.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Scdb;
using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// Extension methods for configuring SharpCoreDB services.
/// Modern C# 15 with improved service registration patterns.
/// </summary>
public static class DatabaseExtensions
{
    /// <summary>
    /// Adds SharpCoreDB services to the service collection.
    /// </summary>
    public static IServiceCollection AddSharpCoreDB(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<ICryptoService, CryptoService>();
        services.AddTransient<DatabaseFactory>();
        services.AddSingleton<SharpCoreDB.Services.WalManager>();

        return services;
    }
}

/// <summary>
/// Factory for creating Database instances with dependency injection.
/// Modern C# 15 primary constructor pattern with enhanced storage mode support.
/// </summary>
public partial class DatabaseFactory(IServiceProvider services)
{
    /// <summary>
    /// Creates a new Database instance (legacy method, backward compatible).
    /// </summary>
    public IDatabase Create(
        string dbPath, 
        string masterPassword, 
        bool isReadOnly = false, 
        DatabaseConfig? config = null, 
        SecurityConfig? securityConfig = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(masterPassword);
        
        var options = DetectStorageMode(dbPath, config);
        options.IsReadOnly = isReadOnly;
        
        return CreateWithOptions(dbPath, masterPassword, options);
    }

    /// <summary>
    /// Creates a new Database instance with DatabaseOptions (new API).
    /// Supports both directory and single-file storage modes.
    /// </summary>
    public IDatabase CreateWithOptions(string dbPath, string masterPassword, DatabaseOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(masterPassword);
        ArgumentNullException.ThrowIfNull(options);
        
        options.Validate();

        if (dbPath.EndsWith(".scdb", StringComparison.OrdinalIgnoreCase))
        {
            options.StorageMode = StorageMode.SingleFile;
        }

        return options.StorageMode switch
        {
            StorageMode.SingleFile => CreateSingleFileDatabase(
            dbPath,
            masterPassword,
            options,
            services.GetService<ICryptoService>(),
            services.GetService<IVectorQueryOptimizer>()?.CreateScoped(dbPath)),
            StorageMode.Directory => CreateDirectoryDatabase(dbPath, masterPassword, options),
            _ => throw new ArgumentException($"Invalid storage mode: {options.StorageMode}")
        };
    }

    private IDatabase CreateDirectoryDatabase(string dbPath, string masterPassword, DatabaseOptions options)
    {
        var config = options.DatabaseConfig ?? DatabaseConfig.Default;
        options.DatabaseConfig = config;
        DatabaseCryptoPolicyScope.Set(options.CryptoPolicy);
        try
        {
            if (!options.IsReadOnly && options.CryptoPolicy.UseFormatV3)
            {
                Services.Cryptography.CryptoMigrationRunner.EnsureDirectoryBootstrap(
                    dbPath, masterPassword, options.CryptoPolicy);
            }

            return new Database(services, dbPath, masterPassword, options.IsReadOnly, config);
        }
        finally
        {
            DatabaseCryptoPolicyScope.Set(null);
        }
    }

    private static IDatabase CreateSingleFileDatabase(
        string dbPath,
        string masterPassword,
        DatabaseOptions options,
        ICryptoService? cryptoService,
        IVectorQueryOptimizer? vectorOptimizer)
    {
        // Requirement R-CW: the MVCC row store is the directory layout's; a single-file (.scdb) database keeps the
        // single-writer engine, so the mode is refused here instead of silently opening a SingleFileDatabase that
        // ignores it (the Database constructor carries the same refusal for a single-file storage provider).
        if (options.DatabaseConfig?.ConcurrencyMode == ConcurrencyMode.MultiWriter)
        {
            throw new NotSupportedException(
                "ConcurrencyMode.MultiWriter is available for the directory layout only — a single-file (.scdb) " +
                "database keeps the single-writer engine.");
        }

        if (options.DatabaseConfig is not null)
        {
            options.EnableMemoryMapping = options.DatabaseConfig.UseMemoryMapping;
        }
        options.WalBufferSizePages = options.WalBufferSizePages > 0 ? options.WalBufferSizePages : 2048;
        options.FileShareMode = System.IO.FileShare.ReadWrite;

        // The password the caller handed the factory is the one the file is encrypted with (or will be, when the options
        // enable encryption). Without this an existing encrypted .scdb could not be opened with its password alone: the
        // provider would see no key material and refuse. A raw-key caller keeps its key — the password is only filled in
        // when no key was supplied.
        if (options.EncryptionKey is null && string.IsNullOrWhiteSpace(options.EncryptionPassword))
        {
            options.EncryptionPassword = masterPassword;
        }

        // A password that encrypts nothing is the defect behind GHSA-86xv-48fp-47r6: `factory.Create("app.scdb",
        // password)` wrote the file in plain text and then opened it with any password, because EnableEncryption stayed
        // at its default false while the password only sat in EncryptionPassword. Supplying key material is the
        // statement of intent, so it enables encryption; DatabaseConfig.NoEncryptMode stays the explicit opt-out.
        var wantsPlaintext = options.DatabaseConfig?.NoEncryptMode == true;
        if (!wantsPlaintext &&
            !options.AllowPlaintextFileWithPassword &&
            (options.EncryptionKey is not null || !string.IsNullOrWhiteSpace(options.EncryptionPassword)))
        {
            options.EnableEncryption = true;
        }

        var provider = SingleFileStorageProvider.Open(dbPath, options);
        return new SingleFileDatabase(
            provider,
            dbPath,
            masterPassword,
            options,
            cryptoService,
            vectorOptimizer);
    }

    private static DatabaseOptions DetectStorageMode(string dbPath, DatabaseConfig? config)
    {
        var isSingleFile = dbPath.EndsWith(".scdb", StringComparison.OrdinalIgnoreCase) ||
                           File.Exists(dbPath) && !Directory.Exists(dbPath);

        var options = isSingleFile
            ? DatabaseOptions.CreateSingleFileDefault()
            : DatabaseOptions.CreateDirectoryDefault();

        if (config != null)
        {
            options.DatabaseConfig = config;
            options.EnableMemoryMapping = config.UseMemoryMapping;
            options.WalBufferSizePages = config.WalBufferSize / options.PageSize;
        }

        return options;
    }
}

/// <summary>
/// Database implementation for single-file (.scdb) storage.
/// Wraps SingleFileStorageProvider and provides IDatabase interface.
/// <para>
/// SQL support: DML and SELECT are routed through the shared <c>SqlParser</c> engine, which means single-file mode
/// supports the same SELECT feature set as directory mode: aggregates (COUNT, SUM, AVG, MIN, MAX), GROUP BY, JOINs,
/// subqueries, DISTINCT, LIMIT, ORDER BY and WHERE operators (=, &lt;&gt;, &lt;, &gt;, &lt;=, &gt;=, IN, LIKE,
/// IS NULL / IS NOT NULL, BETWEEN). DDL (CREATE/DROP/ALTER TABLE, CREATE/DROP INDEX, CREATE/DROP VIEW, CREATE/DROP
/// PROCEDURE) uses an internal regex path for tables and the shared parser for the catalog objects, which are persisted
/// in the <c>sys:catalog</c> block.
/// </para>
/// <para>
/// Remaining intentionally-unimplemented features: <c>TRIGGER</c> (ignored, as in directory mode) and per-statement
/// <c>STORAGE = COLUMNAR</c> hints (directory-mode only). See <c>docs/storage/SINGLE_FILE_SQL_LIMITATIONS.md</c> for
/// the complete support matrix.
/// </para>
/// </summary>
internal sealed class SingleFileDatabase : IDatabase, IMetadataProvider, IDisposable, IUserStoreHost
{
    private readonly IStorageProvider _storageProvider;

    /// <summary>
    /// Test seam (issue #981): the single-file storage provider of this database, so a test can locate the table's
    /// data block and flip one of its bytes.
    /// </summary>
    internal IStorageProvider StorageProviderForTests => _storageProvider;
    private readonly string _dbPath;
    private readonly DatabaseOptions _options;
    private readonly Dictionary<string, ITable> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly TableDirectoryManager _tableDirectoryManager;

    /// <summary>State of a single-file table dropped inside the open transaction (issue #1097).</summary>
    private sealed class DroppedSingleFileTable
    {
        public required ITable Table { get; init; }

        public TableMetadataEntry? DirectoryEntry { get; init; }

        public SingleFileCatalog.TableCatalogEntry? CatalogEntry { get; init; }

        public bool Recreated { get; set; }
    }

    /// <summary>
    /// The tables dropped inside the open transaction, kept alive until COMMIT for ROLLBACK (issue #974), with the
    /// directory and catalog entries a re-creation under the same name replaces (issue #1097).
    /// </summary>
    private readonly Dictionary<string, DroppedSingleFileTable> _transactionDroppedTables = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The database's catalog objects (views, stored procedures, table-level CHECK constraints), persisted in the
    /// <c>sys:catalog</c> block. Nothing here is a table, which is why none of it can live in the table directory.
    /// </summary>
    private readonly SingleFileCatalog _catalog;
    private readonly Services.QueryCache _queryCache;

    /// <summary>
    /// Parsed-plan cache for single-file SELECTs (2026-12-17): the shared <see cref="Services.SqlParser"/> keeps only
    /// tokenized parts in <see cref="_queryCache"/>, so a parameterised call re-tokenized and — because a template with a
    /// parameter takes the AST path — reparsed the statement with <c>EnhancedSqlParser</c> on every execution. The probe
    /// measured 207 KB and 359 µs per parameterised point lookup on single-file storage versus 2.7 KB / 11.8 µs for the
    /// literal form. Sourcing the plan from <see cref="Services.QueryPlanCache"/> lets <c>SqlParser.ExecuteQuery(plan, …)</c>
    /// hit the same <c>SimpleSelectPlan</c> fast path directory storage uses, and at worst reuses the tokenized parts.
    /// </summary>
    private readonly Services.QueryPlanCache _planCache;

    /// <summary>Where this database's user store lives — the <c>sys:users</c> block of the file.</summary>
    private readonly Services.IUserStoreBacking _userStoreBacking;

    /// <summary>The credential logic, shared with directory storage; only the backing store differs.</summary>
    private readonly Services.UserService _userService;

    /// <summary>
    /// The vector-search optimizer, scoped to this database — single-file storage had none attached at all, so a vector
    /// query there always scanned. Resolved by the factory, which is the only place a service provider exists, or
    /// installed by the host through <see cref="SetVectorQueryOptimizer"/> (issue #1056 finding 3).
    /// </summary>
    private IVectorQueryOptimizer? _vectorOptimizer;

    /// <summary>
    /// The fingerprint of the vectors each live index was <b>built</b> from, keyed by artifact block name — see
    /// <c>Database.VectorArtifacts</c> for why a graph may not be re-stamped with the current row set.
    /// </summary>
    private readonly Dictionary<string, byte[]> _vectorIndexFingerprints = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The key-sequence high-water marks already written to the catalog block, so a flush writes only what changed.
    /// </summary>
    private readonly Dictionary<string, long> _persistedAutoIncrement = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, CachedQueryPlan> _preparedPlans = new(StringComparer.Ordinal);
    private readonly Lock _batchUpdateLock = new();

    /// <summary>
    /// Serialises statements of this database — the single-file layout's counterpart of the directory layout's
    /// per-database WAL lock. Held for a whole statement in <see cref="ExecuteSQL(string, Dictionary{string, object?})"/>
    /// (issue #909); reentrant, so a statement that runs another one keeps one critical section.
    /// </summary>
    private readonly Lock _statementLock = new();
    private static readonly Lock _batchLogLock = new();
    private bool _isBatchUpdateActive;

    // Shared SqlParser for DML + SELECT in single-file mode.`r`n    // DDL (CREATE / DROP TABLE) is intentionally handled by the regex path in this class because`r`n    // SqlParser.DDL.cs operates on directory-mode Table instances and is not compatible with`r`n    // SingleFileTable.
    private Services.SqlParser? _sqlParser;

    private string GetBatchLogPath()
    {
        var configuredPath = Environment.GetEnvironmentVariable("SHARPCOREDB_BATCH_LOG_PATH");
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return configuredPath;
        }

        var tempDirectory = Path.Combine(Path.GetTempPath(), "SharpCoreDB");
        Directory.CreateDirectory(tempDirectory);

        var pathBytes = Encoding.UTF8.GetBytes(_dbPath);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pathBytes)).ToLowerInvariant();
        return Path.Combine(tempDirectory, $"sfd_batch_{hash}.log");
    }

    // Opt-in single-file batch/debug log. The default is NO disk I/O on the hot path —
    // an unconditional FileStream + StreamWriter per ExecuteQuery/ExecuteSQL/BatchUpdate
    // call was a major single-file performance and allocation regression (per-op file
    // open/write/close plus string allocations), the same class of bug v2.0 removed from
    // directory mode. Enable with SHARPCOREDB_BATCH_LOG=1 (and optionally
    // SHARPCOREDB_BATCH_LOG_PATH to redirect the log file).
    private static bool? _batchLogEnabled;

    private static bool IsBatchLogEnabled()
    {
        if (_batchLogEnabled is not null)
        {
            return _batchLogEnabled.Value;
        }

        var flag = Environment.GetEnvironmentVariable("SHARPCOREDB_BATCH_LOG");
        var path = Environment.GetEnvironmentVariable("SHARPCOREDB_BATCH_LOG_PATH");
        _batchLogEnabled = string.Equals(flag, "1", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(path);
        return _batchLogEnabled.Value;
    }

    private void WriteBatchLog(string message)
    {
        if (!IsBatchLogEnabled())
        {
            return;
        }

        lock (_batchLogLock)
        {
            var logPath = GetBatchLogPath();
            using var stream = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream, Encoding.UTF8);
            writer.Write(message);
        }
    }

    public SingleFileDatabase(
        IStorageProvider storageProvider,
        string dbPath,
        string masterPassword,
        DatabaseOptions options,
        ICryptoService? cryptoService = null,
        IVectorQueryOptimizer? vectorOptimizer = null)
    {
        _storageProvider = storageProvider ?? throw new ArgumentNullException(nameof(storageProvider));
        _dbPath = dbPath ?? throw new ArgumentNullException(nameof(dbPath));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _tableDirectoryManager = ((SingleFileStorageProvider)storageProvider).TableDirectoryManager;
        _catalog = SingleFileCatalog.Load(storageProvider);
        _queryCache = new Services.QueryCache(options.DatabaseConfig?.QueryCacheSize ?? 1024);
        _planCache = new Services.QueryPlanCache(
            options.DatabaseConfig?.CompiledPlanCacheCapacity ?? BufferConstants.DEFAULT_QUERY_CACHE_SIZE);
        _vectorOptimizer = vectorOptimizer;

        // The user store lives in a block of the file (sys:users), encrypted with it like everything else, so the
        // credential logic is the same UserService a directory database uses — only the backing store differs.
        _userStoreBacking = new Services.BlockUserStoreBacking(storageProvider);
        _userService = new Services.UserService(cryptoService ?? new Services.CryptoService(), _userStoreBacking);

        LoadTables();

        // A vector index stored in this file is restored here, so the first vector query after a restart uses it instead of
        // scanning — and one built from other vectors is discarded rather than trusted.
        RestoreVectorArtifacts();
    }

    /// <summary>
    /// Internal accessor for the table directory manager (issue #343: AOT-safe batch flushing
    /// without reflection + dynamic dispatch, which fail under Native AOT / trimming).
    /// </summary>
    internal TableDirectoryManager TableDirectoryManager => _tableDirectoryManager;

    public Dictionary<string, ITable> Tables => _tables;
    public string DbPath => _dbPath;
    public DatabaseOptions Options => _options;
    public IStorageProvider StorageProvider => _storageProvider;

    /// <inheritdoc />
    /// <remarks>
    /// Issue #1056 finding 3: a host running several single-file databases gives each one its own scoped optimizer here
    /// instead of sharing the process-wide one the DI container holds. A parser this handle has not created yet picks
    /// the optimizer up when <see cref="GetSqlParser"/> builds it.
    /// </remarks>
    public void SetVectorQueryOptimizer(IVectorQueryOptimizer? optimizer)
    {
        _vectorOptimizer = optimizer;
        if (_sqlParser is null)
        {
            return;
        }

        _sqlParser.SetVectorQueryOptimizer(optimizer);
        if (optimizer is not null)
        {
            // The parser builds an index; this database persists it, so it records which rows the build consumed.
            _sqlParser.VectorIndexBuiltCallback = this.OnVectorIndexBuilt;
        }
    }

    private long _lastInsertRowId;
    
    public long GetLastInsertRowId() => _lastInsertRowId;
    internal void SetLastInsertRowId(long rowId) => _lastInsertRowId = rowId;

    /// <inheritdoc />
    public int GetLastChanges() => _sqlParser?.LastChanges ?? 0;

    /// <summary>
    /// Returns (or lazily creates) the shared <see cref="Services.SqlParser"/> that handles DML and SELECT statements for this single-file database.
    /// </summary>
    private Services.SqlParser GetSqlParser()
    {
        if (_sqlParser is null)
        {
            _sqlParser = new Services.SqlParser(
                _tables,
                _dbPath,
                isReadOnly: _options.IsReadOnly,
                queryCache: _queryCache,
                config: _options.DatabaseConfig);
            _sqlParser.HostDatabase = this;

            // Views and stored procedures are restored here rather than at open time: a handle that only reads tables
            // never creates a parser, and a client's metadata route opens one of those per call.
            CatalogSnapshot.Restore(_catalog.ToDocument(), _sqlParser);

            // The vector optimizer is attached at the same moment: it is optional (a package), and a handle that never runs a
            // query should not pay for it either.
            if (_vectorOptimizer is not null)
            {
                _sqlParser.SetVectorQueryOptimizer(_vectorOptimizer);

                // The parser builds an index; this database persists it, so it records which rows the build consumed.
                _sqlParser.VectorIndexBuiltCallback = this.OnVectorIndexBuilt;
            }
        }

        return _sqlParser;
    }

    /// <summary>
    /// Writes an artifact for every live vector index into a block of this file, and clears the ones whose index is gone.
    /// </summary>
    /// <remarks>
    /// Runs on flush and on close, where the index is complete. Single-file storage had no vector acceleration at all before
    /// this (no optimizer was attached), so the artifact is also the only way it can exist across a restart.
    /// </remarks>
    private void PersistVectorArtifacts()
    {
        if (_vectorOptimizer is null)
        {
            return;
        }

        foreach (var (tableName, table) in _tables)
        {
            foreach (var definition in table.RegisteredIndexDefinitions)
            {
                if (definition.Kind != PersistedIndexDto.VectorKind ||
                    definition.Columns is not { Count: > 0 } columns ||
                    string.IsNullOrWhiteSpace(columns[0]))
                {
                    continue;
                }

                var columnName = columns[0];
                var blockName = VectorArtifactBlockName(tableName, columnName);
                var rows = table.Select();

                // Only a graph built from exactly these vectors may be persisted; see Database.VectorArtifacts for the reason.
                // Issue #963 (T027): a graph the write path kept in step is current by construction, so it is persisted
                // with the rows it now describes.
                bool keptInStep = _vectorOptimizer.IsIndexInStep(table, tableName, columnName);
                if (!keptInStep &&
                    (!_vectorIndexFingerprints.TryGetValue(blockName, out var builtFrom) ||
                     !builtFrom.AsSpan().SequenceEqual(VectorIndexArtifact.ComputeFingerprint(rows, columnName))))
                {
                    _vectorIndexFingerprints.Remove(blockName);
                    _storageProvider.DeleteBlockAsync(blockName).GetAwaiter().GetResult();
                    continue;
                }

                if (_vectorOptimizer.TrySerializeIndex(tableName, columnName) is not { } payload)
                {
                    // Issue #963: nothing live to persist any more (an index a write dropped, or one with no stored form):
                    // an artifact this handle wrote earlier must not be restored by the next open.
                    if (_vectorIndexFingerprints.Remove(blockName))
                    {
                        _storageProvider.DeleteBlockAsync(blockName).GetAwaiter().GetResult();
                    }

                    continue;
                }

                var algorithm = definition.Algorithm ?? "HNSW";
                var artifact = VectorIndexArtifact.Create(
                    algorithm,
                    _vectorOptimizer.DescribeEngine(algorithm),
                    definition.Parameters,
                    columnName,
                    rows,
                    payload);

                _storageProvider.WriteBlockAsync(VectorArtifactBlockName(tableName, columnName), artifact.ToBytes())
                    .GetAwaiter().GetResult();
            }
        }

        _storageProvider.FlushAsync().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Restores the artifacts whose vectors still match, and discards the rest.
    /// </summary>
    private void RestoreVectorArtifacts()
    {
        if (_vectorOptimizer is null)
        {
            return;
        }

        foreach (var (tableName, table) in _tables)
        {
            foreach (var definition in table.RegisteredIndexDefinitions)
            {
                if (definition.Kind != PersistedIndexDto.VectorKind ||
                    definition.Columns is not { Count: > 0 } columns ||
                    string.IsNullOrWhiteSpace(columns[0]))
                {
                    continue;
                }

                var columnName = columns[0];
                var blockName = VectorArtifactBlockName(tableName, columnName);
                if (!_storageProvider.BlockExists(blockName))
                {
                    continue;
                }

                var bytes = _storageProvider.ReadBlockAsync(blockName).GetAwaiter().GetResult();
                if (bytes is not { Length: > 0 })
                {
                    continue;
                }

                var artifact = VectorIndexArtifact.TryParse(bytes);
                var algorithm = definition.Algorithm ?? "HNSW";
                if (artifact is null ||
                    !artifact.Matches(table.Select(), columnName) ||
                    !artifact.MatchesDefinition(algorithm, definition.Parameters, _vectorOptimizer.DescribeEngine(algorithm)))
                {
                    // Not this table's vectors any more: drop it rather than answer from a graph that is no longer true.
                    _storageProvider.DeleteBlockAsync(blockName).GetAwaiter().GetResult();
                    continue;
                }

                _vectorOptimizer.LoadIndex(table, tableName, columnName, artifact.IndexType, artifact.Payload);

                // Remember what the restored graph describes, so the close-time pass can tell whether it is still true.
                _vectorIndexFingerprints[VectorArtifactBlockName(tableName, columnName)] = artifact.Fingerprint;
            }
        }
    }

    private static string VectorArtifactBlockName(string tableName, string columnName) =>
        BlockNames.VectorArtifact(tableName, columnName);

    /// <summary>
    /// Records which vectors an index was just built from, so a later persistence pass can tell whether it is still true.
    /// </summary>
    /// <param name="tableName">The table the index belongs to.</param>
    /// <param name="columnName">The indexed VECTOR column.</param>
    private void OnVectorIndexBuilt(string tableName, string columnName)
    {
        if (_tables.TryGetValue(tableName, out var table))
        {
            _vectorIndexFingerprints[VectorArtifactBlockName(tableName, columnName)] =
                VectorIndexArtifact.ComputeFingerprint(table.Select(), columnName);
        }
    }

    /// <inheritdoc />
    public bool TryGetTable(string tableName, out ITable table)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        return _tables.TryGetValue(tableName, out table);
    }

    /// <inheritdoc />
    public IReadOnlyList<TableInfo> GetTables()
    {
        List<TableInfo> list = new(_tables.Count);
        foreach (var kvp in _tables)
        {
            list.Add(MetadataProjection.DescribeTable(kvp.Key, kvp.Value));
        }

        // Issue #570: views are catalog objects too, listed here with their type; GetColumns answers their columns.
        foreach (var view in GetViews())
        {
            list.Add(new TableInfo { Name = view.Name, Type = "VIEW" });
        }

        return list;
    }

    /// <inheritdoc />
    public IReadOnlyList<ColumnInfo> GetColumns(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        if (!_tables.TryGetValue(tableName, out var table))
            return ColumnsOfView(tableName);

        return MetadataProjection.DescribeColumns(tableName, table, includeHidden: false);
    }

    /// <inheritdoc />
    public IReadOnlyList<IndexDescriptor> GetIndexes(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        // Single-file storage fell back to the interface's empty default, so its indexes never reached gRPC GetSchema
        // or the PostgreSQL-wire pg_class, pg_index and pg_indexes. A view has no index of its own.
        return _tables.TryGetValue(tableName, out var table) ? MetadataProjection.DescribeIndexes(tableName, table) : [];
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetSchemas() => GetSqlParser().GetSchemaNames();

    /// <inheritdoc />
    public IReadOnlyList<ViewInfo> GetViews()
    {
        List<ViewInfo> views = [];
        foreach (var definition in GetSqlParser().GetRegisteredViews())
        {
            views.Add(new ViewInfo
            {
                Name = definition.Name,
                Definition = definition.SelectQuery,
                IsMaterialized = definition.IsMaterialized,
                Columns = Services.SqlViewColumns.Describe(definition.Name, definition.SelectQuery, ResolveBaseColumns, definition.Columns),
            });
        }

        return views;
    }

    /// <summary>
    /// Gets the stored procedures of this database (issue #658). The registry lives in the <c>sys:catalog</c> block and
    /// is re-seeded when the parser is created, so a client's per-call metadata handle reports the procedures the
    /// creating session declared — on this layout as on directory storage.
    /// </summary>
    /// <returns>One record per procedure, ordered by name; empty when the database declares none.</returns>
    public IReadOnlyList<ProcedureInfo> GetProcedures() =>
        MetadataProjection.DescribeProcedures(GetSqlParser().GetRegisteredProcedures());

    /// <summary>
    /// Gets the sequences of this database (issue #874). The registry lives in the <c>sys:catalog</c> block and is
    /// re-seeded when the parser is created, so this layout reports the same sequences and current values as
    /// directory storage, after a reopen too.
    /// </summary>
    /// <returns>One record per sequence, ordered by name; empty when the database declares none.</returns>
    public IReadOnlyList<SequenceInfo> GetSequences() =>
        MetadataProjection.DescribeSequences(GetSqlParser().GetRegisteredSequences());

    private IReadOnlyList<ColumnInfo> ColumnsOfView(string tableName)
    {
        return GetViews()
            .Where(view => view.Name.Equals(tableName, StringComparison.OrdinalIgnoreCase))
            .Select(view => view.Columns)
            .FirstOrDefault() ?? [];
    }

    private IReadOnlyList<ColumnInfo> ResolveBaseColumns(string tableName) =>
        _tables.TryGetValue(tableName, out var baseTable)
            ? MetadataProjection.DescribeColumns(tableName, baseTable, includeHidden: false)
            : [];

    /// <inheritdoc />
    public IReadOnlyList<ConstraintDescriptor> GetConstraints(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        if (!_tables.TryGetValue(tableName, out var table))
            return [];

        var info = MetadataProjection.DescribeTable(tableName, table);
        var columns = MetadataProjection.DescribeColumns(tableName, table, includeHidden: false);
        return TableConstraints.Read(info, columns, table, GetTables(), LookupTable);
    }

    /// <summary>Resolves a live table by name, so a foreign key reports the declared name of the key it references.</summary>
    /// <param name="name">The table name.</param>
    /// <returns>The table, or <see langword="null"/>.</returns>
    private ITable? LookupTable(string name) => _tables.TryGetValue(name, out var found) ? found : null;

    /// <inheritdoc />
    public string? GetCreateTableScript(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        if (!_tables.TryGetValue(tableName, out var table))
            return null;

        var info = MetadataProjection.DescribeTable(tableName, table);
        var columns = MetadataProjection.DescribeColumns(tableName, table, includeHidden: false);
        var constraints = TableConstraints.Read(info, columns, table, GetTables(), LookupTable);
        return TableDdlGenerator.CreateTable(info, columns, constraints);
    }

    public IDatabase Initialize(string dbPath, string masterPassword) => this;

    public void ExecuteBatchSQL(IEnumerable<string> sqlStatements)
    {
        SingleFileDatabaseBatchExtension.ExecuteBatchSQLOptimized(this, sqlStatements);
    }

    public Task ExecuteBatchSQLAsync(IEnumerable<string> sqlStatements, CancellationToken cancellationToken = default)
    {
        SingleFileDatabaseBatchExtension.ExecuteBatchSQLOptimized(this, sqlStatements);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Executes a parameterised batch of ONE canonical statement shape (a prepared statement) on single-file storage
    /// (issue #1061).
    /// </summary>
    /// <param name="sqlTemplate">The parameterised canonical UPDATE or DELETE template.</param>
    /// <param name="parameterSets">One parameter dictionary (keyed by <c>@name</c>) per row.</param>
    /// <returns>The number of rows matched, updated or deleted.</returns>
    /// <remarks>
    /// Issue #1061: this method threw <see cref="NotSupportedException"/> on a <c>.scdb</c> database, and the alternative
    /// the message pointed at — <see cref="ExecuteBatchSQL(IEnumerable{string})"/> — cannot carry parameters. The
    /// template is classified by the same <see cref="Database.ClassifyPreparedBatchTemplate"/> the directory layout
    /// reads, so the same templates are accepted and refused with the same messages, and the parameter sets are
    /// validated before the first statement runs. Single-file storage keeps no per-column index to patch: each set runs
    /// the template through the parameterised statement path, and the whole batch commits once (inside the caller's
    /// transaction when one is already open, see <see cref="IDatabase.IsBatchUpdateActive"/>).
    /// </remarks>
    public int ExecuteBatchPrepared(string sqlTemplate, IReadOnlyList<Dictionary<string, object?>> parameterSets)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sqlTemplate);
        ArgumentNullException.ThrowIfNull(parameterSets);
        if (parameterSets.Count == 0)
        {
            return 0;
        }

        var template = Database.ClassifyPreparedBatchTemplate(sqlTemplate);
        if (!_tables.ContainsKey(template.TableName))
        {
            throw new InvalidOperationException($"Table '{template.TableName}' does not exist.");
        }

        ValidatePreparedBatchParameterSets(template, parameterSets);

        // The batch is one transaction: when the caller already holds one the batch joins it (as on directory storage,
        // where RunInBatchTransaction opens an outer transaction only when there is none), otherwise it commits once.
        bool ownsTransaction = !_isBatchUpdateActive;
        if (ownsTransaction)
        {
            BeginBatchUpdate();
        }

        try
        {
            int affected = 0;
            foreach (var parameters in parameterSets)
            {
                ExecuteSQL(sqlTemplate, parameters);
                affected += GetLastChanges();
            }

            if (ownsTransaction)
            {
                EndBatchUpdate();
            }

            return affected;
        }
        catch
        {
            if (ownsTransaction)
            {
                CancelBatchUpdate();
            }

            throw;
        }
    }

    /// <summary>
    /// Refuses a parameter set that does not carry the template's parameters, before any statement of the batch runs
    /// (the directory layout's contract, issue #1061).
    /// </summary>
    /// <param name="template">The classified template.</param>
    /// <param name="parameterSets">The parameter sets the caller passed.</param>
    /// <exception cref="ArgumentException">A parameter set is missing a parameter the template needs.</exception>
    private static void ValidatePreparedBatchParameterSets(
        Database.PreparedBatchTemplate template, IReadOnlyList<Dictionary<string, object?>> parameterSets)
    {
        foreach (var parameters in parameterSets)
        {
            ArgumentNullException.ThrowIfNull(parameters);
            if (template.IsDelete)
            {
                if (!parameters.ContainsKey(template.WhereParam))
                {
                    throw new ArgumentException($"A parameter set is missing '{template.WhereParam}'.", nameof(parameterSets));
                }

                continue;
            }

            if (!parameters.ContainsKey(template.SetParam) || !parameters.ContainsKey(template.WhereParam))
            {
                throw new ArgumentException(
                    $"A parameter set is missing '{template.SetParam}' or '{template.WhereParam}'.",
                    nameof(parameterSets));
            }
        }
    }

    public void CreateUser(string username, string password) => _userService.CreateUser(username, password);

    public bool Login(string username, string password) => _userService.Login(username, password);

    /// <inheritdoc />
    public bool UserExists(string username) => _userService.UserExists(username);

    /// <inheritdoc />
    public IReadOnlyList<string> GetUsers() => _userService.GetUsers();

    /// <inheritdoc />
    public bool DeleteUser(string username) => _userService.DeleteUser(username);

    /// <inheritdoc />
    public bool ChangeUserPassword(string username, string currentPassword, string newPassword) =>
        _userService.ChangeUserPassword(username, currentPassword, newPassword);

    /// <summary>
    /// The user store document, as stored in the <c>sys:users</c> block.
    /// </summary>
    /// <returns>The plaintext JSON, or <see langword="null"/> when the database has no users.</returns>
    /// <remarks>Used by a migration, which carries the user store into the target database in either layout.</remarks>
    internal string? ReadUserStoreJson() => _userStoreBacking.ReadJson();

    /// <summary>Replaces the user store document.</summary>
    /// <param name="json">The plaintext JSON; <see langword="null"/> or empty is ignored.</param>
    internal void WriteUserStoreJson(string? json)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            _userStoreBacking.WriteJson(json);
        }
    }

    /// <inheritdoc />
    string? IUserStoreHost.ReadUserStoreJson() => this.ReadUserStoreJson();

    /// <inheritdoc />
    void IUserStoreHost.WriteUserStoreJson(string? json) => this.WriteUserStoreJson(json);

    /// <summary>
    /// Prepares a SQL statement for efficient repeated execution in single-file mode.
    /// </summary>
    /// <param name="sql">The SQL statement to prepare.</param>
    /// <returns>A prepared statement instance.</returns>
    public SharpCoreDB.DataStructures.PreparedStatement Prepare(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        sql = SqlStatementText.Normalize(sql);

        if (!_preparedPlans.TryGetValue(sql, out var plan))
        {
            plan = new CachedQueryPlan(sql, SqlLiteralScanner.SplitStatement(sql));
            _preparedPlans[sql] = plan;
        }

        CompiledQueryPlan? compiledPlan = null;
        if (sql.Trim().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                // Expression-tree compilation (Lambda.Compile) does not exist under Native AOT, and
                // QueryCompiler.Compile says so with [RequiresDynamicCode]. The guard is both what the AOT
                // analyzer needs to see and the truth of the path: where dynamic code is unsupported the
                // non-compiled query execution is used, which is exactly what Compile falls back to anyway.
                if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
                {
                    compiledPlan = QueryCompiler.Compile(sql);
                }
            }
            catch
            {
                compiledPlan = null;
            }
        }

        return new SharpCoreDB.DataStructures.PreparedStatement(sql, plan, compiledPlan);
    }

    /// <summary>
    /// Executes a prepared statement with parameters in single-file mode.
    /// </summary>
    /// <param name="stmt">The prepared statement.</param>
    /// <param name="parameters">The parameters to bind.</param>
    public void ExecutePrepared(SharpCoreDB.DataStructures.PreparedStatement stmt, Dictionary<string, object?> parameters)
    {
        ArgumentNullException.ThrowIfNull(stmt);
        ArgumentNullException.ThrowIfNull(parameters);

        ExecuteSQL(BindPreparedSql(stmt.Sql, parameters));
    }

    /// <summary>
    /// Executes a prepared statement asynchronously with parameters in single-file mode.
    /// </summary>
    /// <param name="stmt">The prepared statement.</param>
    /// <param name="parameters">The parameters to bind.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public Task ExecutePreparedAsync(SharpCoreDB.DataStructures.PreparedStatement stmt, Dictionary<string, object?> parameters, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ExecutePrepared(stmt, parameters);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Executes a simple point-lookup SELECT and returns <see cref="SharpCoreDB.DataStructures.StructRow"/> results,
    /// the same shape the directory layout answers (issue #1061).
    /// </summary>
    /// <param name="sql">The SQL query.</param>
    /// <param name="parameters">The parameters to bind.</param>
    /// <returns>The matching rows as struct rows.</returns>
    /// <remarks>
    /// Issue #1061: this method was left to <see cref="IDatabase"/>'s default, which throws
    /// <see cref="NotSupportedException"/> — an API documented as storage-agnostic that only failed at runtime on a
    /// <c>.scdb</c> database. The statement is classified through the same plan cache and the same
    /// <see cref="Services.SqlParser.ExecuteQueryStruct(CachedQueryPlan, Dictionary{string, object?}?)"/> the directory
    /// layout uses, and the single-file layout answers it from its decoded row cache (see
    /// <see cref="DataStructures.SingleFileStructRows"/>); the unsupported shapes (an <c>ORDER BY</c> plan, a query
    /// outside the simple SELECT shape) still throw exactly as they do on directory storage.
    /// </remarks>
    public DataStructures.StructRowQueryEnumerable ExecuteQueryStruct(
        string sql, Dictionary<string, object?>? parameters = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        // A comment is whitespace (SqlComments); the plan's tokenized parts must not see one.
        sql = SqlStatementText.Normalize(sql);
        var parser = GetSqlParser();
        if (_options.DatabaseConfig?.EnableCompiledPlanCache == false)
        {
            return parser.ExecuteQueryStruct(
                new CachedQueryPlan(sql, SqlLiteralScanner.SplitStatement(sql)), parameters);
        }

        var key = Services.QueryPlanCache.BuildKey(sql, parameters);
        var entry = _planCache.GetOrAdd(key, sql, static (entryKey, statement) =>
            new Services.QueryPlanCache.CacheEntry
            {
                Key = entryKey,
                CachedPlan = new CachedQueryPlan(statement, SqlLiteralScanner.SplitStatement(statement)),
            });
        return parser.ExecuteQueryStruct(entry.CachedPlan, parameters);
    }

    [Obsolete("SingleFileDatabase.ExecuteQuery routes DML/SELECT through SqlParser. DDL (CREATE/DROP TABLE) uses a regex path with full compatibility for standard syntax. For advanced DDL features (STORAGE mode, complex indexes), prefer the directory-mode Database class.")]
    public List<Dictionary<string, object>> ExecuteQuery(string sql, Dictionary<string, object?>? parameters = null)
    {
        // A comment is whitespace (SqlComments); a statement that is nothing but comments returns no rows.
        sql = SqlStatementText.Normalize(sql);
        if (sql is { Length: 0 })
        {
            return [];
        }

        if (IsBatchLogEnabled())
        {
            WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] ExecuteQuery: {sql.Substring(0, Math.Min(100, sql.Length))}\n");
        }

        // PERF: case-insensitive span checks — the previous sql.Trim().ToUpperInvariant()
        // allocated an upper-cased copy of the SQL on every single-file query.
        ReadOnlySpan<char> sqlSpan = sql;

        if (sqlSpan.Contains("FROM STORAGE", StringComparison.OrdinalIgnoreCase) || sqlSpan.Contains("FROM[STORAGE]", StringComparison.OrdinalIgnoreCase))
        {
            var stats = GetStorageStatistics();
            return
            [
                new Dictionary<string, object>
                {
                    ["TotalSize"] = stats.TotalSize,
                    ["UsedSpace"] = stats.UsedSpace,
                    ["FreeSpace"] = stats.FreeSpace,
                    ["FragmentationPercent"] = stats.FragmentationPercent,
                    ["BlockCount"] = stats.BlockCount
                }
            ];
        }

        // PRAGMA table_info(tableName) — SQLite's schema probe, used by FluentMigrator ColumnExists /
        // DefaultValueExists. Answered by SqlPragma, the same implementation directory storage uses, so both
        // layouts report the same rows for the same DDL (issue #546).
        // index_list, index_info and foreign_key_list too. sqlite_master / sqlite_schema queries (FluentMigrator's
        // IndexExists among them) are SELECTs: the parser answers them below, as in directory storage.
        // Issue #935 (FR-2): the single-file layout answers a schema PRAGMA here, before the parser's preprocessor would
        // see the statement, so the T-SQL conflict matrix is applied on this path too (PRAGMA, LIMIT, RETURNING, ...).
        if (Services.DialectContext.Effective(_options.DatabaseConfig?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.TSql)
        {
            Services.TsqlForeignSyntax.Refuse(sql);
        }

        if (GetSqlParser().TryExecuteSchemaPragma(sql, out var pragmaRows))
        {
            return pragmaRows;
        }

        // A SELECT, or a DML statement whose rows come back through RETURNING (INSERT/UPDATE/DELETE … RETURNING): the
        // parser answers both and leaves the rows in the pending result set, the same route a SELECT takes. A
        // DELETE … RETURNING with a subquery took this branch only because the subquery's text held SELECT;
        // `INSERT OR REPLACE … VALUES (…) RETURNING …` has no SELECT and was refused as "Query not supported in
        // single-file mode".
        var trimmedSql = sqlSpan.TrimStart();
        if (sqlSpan.Contains("SELECT", StringComparison.OrdinalIgnoreCase) ||
            sqlSpan.Contains("RETURNING", StringComparison.OrdinalIgnoreCase) ||
            (Services.DialectContext.Effective(_options.DatabaseConfig?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.TSql &&
             (sqlSpan.Contains("OUTPUT", StringComparison.OrdinalIgnoreCase) ||
              sqlSpan.Contains("sp_helpindex", StringComparison.OrdinalIgnoreCase))) ||
            trimmedSql.StartsWith("VALUES", StringComparison.OrdinalIgnoreCase) ||
            trimmedSql.StartsWith('('))
        {
            // Issue #674: a named-parameter SELECT travels as its TEMPLATE plus the dictionary — the parser resolves the
            // parameters by name and binds only for the shapes that still need it (a JOIN, a subquery, `?`,
            // IN (VALUES (…)), an unparseable statement, or a WITH CTE, which the parser answers from the text). A
            // positional `?` keeps the binder: it numbers the placeholders.
            var useTemplate = parameters is { Count: > 0 }
                && !sql.Contains('?', StringComparison.Ordinal)
                && !StartsWithWithKeyword(sql);
            var selectSql = useTemplate ? sql : BindPreparedSql(sql, parameters);
            var results = ExecuteSelectInternal(selectSql, parameters);
            if (IsBatchLogEnabled())
            {
                WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] ExecuteQuery returned {results.Count} rows");
                WriteBatchLog(results.Count > 0 ? ", result set contains data\n" : ", result set is empty\n");
            }

            return results;
        }

        throw new NotSupportedException($"Query not supported in single-file mode: {sql}");
    }

    [Obsolete("SingleFileDatabase.ExecuteQuery routes DML/SELECT through SqlParser. DDL (CREATE/DROP TABLE) uses a regex path. For advanced DDL features prefer the directory-mode Database class.")]
    public List<Dictionary<string, object>> ExecuteQuery(string sql, Dictionary<string, object?> parameters, bool noEncrypt) 
        => ExecuteQuery(sql, parameters);

    public bool IsBatchUpdateActive => _isBatchUpdateActive;

    /// <summary>
    /// Starts a storage-level transaction for the server's per-session transaction gate. The single-file layout
    /// implements its transaction through the batch-update path so table caches, DDL and the file undo log commit or
    /// roll back together.
    /// </summary>
    public void BeginStorageTransactionOnly() => BeginBatchUpdate();

    /// <summary>Commits the storage-level transaction started by <see cref="BeginStorageTransactionOnly"/>.</summary>
    public void CommitStorageTransaction()
    {
        if (IsBatchUpdateActive)
        {
            EndBatchUpdate();
        }
    }

    /// <summary>Rolls back the storage-level transaction; idempotent when no transaction is active.</summary>
    public void RollbackStorageTransaction()
    {
        if (IsBatchUpdateActive)
        {
            CancelBatchUpdate();
        }
    }

    public (long Hits, long Misses, double HitRate, int Count) GetQueryCacheStatistics() 
        => _queryCache.GetStatistics();

    public void ClearQueryCache()
    {
        _queryCache.Clear();
    }

    public void BeginBatchUpdate()
    {
        lock (_batchUpdateLock)
        {
            if (_isBatchUpdateActive)
            {
                throw new InvalidOperationException("Batch update is already active");
            }

            WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] BeginBatchUpdate: Starting transaction\n");

            // ✅ CRITICAL FIX: Begin transaction on all tables before starting storage transaction
            foreach (var table in _tables.Values)
            {
                if (table is SingleFileTable sft)
                {
                    sft.BeginTransaction();
                }
            }

            _storageProvider.BeginTransaction();
            _isBatchUpdateActive = true;
            Services.DdlTransactionLog.For(this).Clear();   // issue #974 (D1): a new transaction starts with an empty DDL undo log
            _transactionDroppedTables.Clear();              // issue #1097: dropped-table names belong to the transaction
        }
    }

    public void EndBatchUpdate()
    {
        lock (_batchUpdateLock)
        {
            if (!_isBatchUpdateActive)
            {
                throw new InvalidOperationException("No active batch update to end");
            }

            try
            {
                WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] EndBatchUpdate: Committing transaction, table count = {_tables.Count}\n");

                // ✅ CRITICAL FIX: Commit all tables BEFORE committing storage transaction
                // This flushes pending changes to storage
                foreach (var table in _tables.Values)
                {
                    if (table is SingleFileTable sft)
                    {
                        WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] EndBatchUpdate: Committing table {sft.Name}\n");
                        sft.CommitTransaction();
                    }
                }

                _storageProvider.CommitTransactionAsync().GetAwaiter().GetResult();
                _tableDirectoryManager.Flush();

                WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] EndBatchUpdate: Transaction committed, reloading {_tables.Count} tables\n");

                // ✅ After commit, force-reload all table caches from storage
                // so subsequent queries see the committed data
                foreach (var table in _tables.Values)
                {
                    if (table is SingleFileTable sft)
                    {
                        WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] EndBatchUpdate: Reloading table {sft.Name}, current rows = {sft.GetCachedRowCount()}\n");
                        sft.ReloadFromStorage();
                        WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] EndBatchUpdate: After reload table {sft.Name}, rows = {sft.GetCachedRowCount()}\n");
                    }
                }

                Services.DdlTransactionLog.For(this).Commit();   // issue #974 (D1): the schema changes committed with the rows
                _transactionDroppedTables.Clear();   // issue #1097: the dropped-table names belong to the transaction
                _isBatchUpdateActive = false;
            }
            catch
            {
                WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] EndBatchUpdate: ERROR during commit, rolling back\n");
                Services.DdlTransactionLog.For(this).RollbackAll();   // issue #974 (D1): the commit did not happen, so neither does its DDL
                _transactionDroppedTables.Clear();   // issue #1097: the dropped-table names belong to the transaction

                // Rollback all tables. Issue #969: a table that is not in the transaction is skipped — a throw here
                // stopped the loop before the storage rollback and left the connection inside the transaction, so
                // later writes reported success and were gone after the reopen.
                try
                {
                    foreach (var table in _tables.Values)
                    {
                        if (table is SingleFileTable sft && sft.IsInTransaction)
                        {
                            sft.RollbackTransaction();
                        }
                    }

                    RollbackStorageProviderTransaction();
                    PersistRollbackAfterFailedCommit();
                }
                finally
                {
                    _isBatchUpdateActive = false;
                }

                throw;
            }
        }
    }

    /// <summary>
    /// After a failed single-file commit: make the file match the rolled-back tables and drop the transaction's crash
    /// image (issue #928), so the transaction's writes are not visible on the next open and no image goes stale.
    /// </summary>
    private void PersistRollbackAfterFailedCommit()
    {
        foreach (var table in _tables.Values)
        {
            if (table is SingleFileTable sft)
            {
                sft.PersistRestoredStateAfterRollback();
            }
        }

        if (_storageProvider is SharpCoreDB.Storage.SingleFileStorageProvider singleFileProvider)
        {
            // Issue #970: the restored rows reach the disk (drained, registry persisted, file handed to the OS) before
            // the undo log goes — a kill before this line must find a file the next open can read.
            singleFileProvider.FlushRolledBackState();
            singleFileProvider.DiscardTransactionUndoImage();
        }
    }

    /// <summary>
    /// Rolls the storage transaction back. On the single-file layout the undo log keeps capturing, because the caller
    /// writes (and flushes) the restored state right after this call and only then drops the log (issue #970): a kill
    /// in that window must still be undoable from the log's pre-images.
    /// </summary>
    private void RollbackStorageProviderTransaction()
    {
        if (_storageProvider is SharpCoreDB.Storage.SingleFileStorageProvider singleFileProvider)
        {
            singleFileProvider.RollbackTransactionKeepingUndoCapture();
        }
        else
        {
            _storageProvider.RollbackTransaction();
        }
    }

    public void CancelBatchUpdate() => CancelBatchUpdateCore(keepRecoveryImage: false);

    /// <summary>
    /// Rolls back the transaction a closed connection (or a disposed handle) left open while keeping the
    /// transaction's undo image (issue #1097): the next open replays it harmlessly, which is the crash-recovery
    /// contract of issue #928 that treats a disposed handle as a killed process. A SQL <c>ROLLBACK</c> still
    /// clears the image through <see cref="CancelBatchUpdate"/>.
    /// </summary>
    internal void CancelBatchUpdateKeepingRecoveryImage() => CancelBatchUpdateCore(keepRecoveryImage: true);

    private void CancelBatchUpdateCore(bool keepRecoveryImage)
    {
        lock (_batchUpdateLock)
        {
            if (!_isBatchUpdateActive)
            {
                throw new InvalidOperationException("No active batch update to cancel");
            }

            WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] CancelBatchUpdate: Rolling back transaction\n");

            try
            {
                // Issue #974 (D1): the transaction's DDL is undone first — a table dropped since the transaction began
                // is back in the catalogue before its cache and the file are restored below, and a table created since
                // then leaves it before the row restore runs over the tables.
                Services.DdlTransactionLog.For(this).RollbackAll();
                _transactionDroppedTables.Clear();   // issue #1097: the dropped-table names belong to the transaction

                // ✅ CRITICAL FIX: Rollback all tables BEFORE rolling back storage transaction
                // This restores the cache to pre-transaction state. Issue #969: a table that is not in the
                // transaction is skipped — a throw from one table stopped the whole rollback and left the
                // connection inside the transaction.
                foreach (var table in _tables.Values)
                {
                    if (table is SingleFileTable sft && sft.IsInTransaction)
                    {
                        WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] CancelBatchUpdate: Rolling back table {sft.Name}\n");
                        sft.RollbackTransaction();
                    }
                }

                RollbackStorageProviderTransaction();

                // The rollback above restored each table's in-memory cache; make the file match it, because a
                // row inserted inside the transaction may already have reached the data block (issue #546).
                foreach (var table in _tables.Values)
                {
                    if (table is SingleFileTable sft)
                    {
                        sft.PersistRestoredStateAfterRollback();
                    }
                }

                if (_storageProvider is SharpCoreDB.Storage.SingleFileStorageProvider singleFileProvider)
                {
                    // Issue #970: ROLLBACK returns with the restored state on disk — the queued restore writes drained,
                    // the registry persisted, the file handed to the OS. The review measured a file the next open could
                    // not read (10 of 10) when the process died right here or the connection closed inside the next
                    // transaction; both now find the restored state instead of a half-applied restore.
                    singleFileProvider.FlushRolledBackState();

                    // Issue #928: the file matches the rolled-back state now, so the transaction's crash image is no
                    // longer an undo — drop it, or a later open would restore this pre-transaction state over later
                    // commits. A close keeps it instead (issue #1097): the next open's replay restores the same
                    // pre-transaction pages, which is harmless and preserves the #928 crash-recovery contract.
                    if (!keepRecoveryImage)
                    {
                        singleFileProvider.DiscardTransactionUndoImage();
                    }
                }
            }
            finally
            {
                // Issue #969: the connection is out of the transaction whatever happened above — a flag left up made
                // the next BEGIN answer "Batch update is already active" while the old log was still in force.
                _isBatchUpdateActive = false;
            }
        }
    }

    public List<Dictionary<string, object>> ExecuteCompiled(CompiledQueryPlan plan, Dictionary<string, object?>? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if ((parameters is null || parameters.Count == 0) && plan.ParameterNames.Count == 0)
        {
            var executor = new Services.CompiledQueryExecutor(_tables);
            return executor.Execute(plan);
        }

        return ExecuteQuery(BindPreparedSql(plan.Sql, parameters));
    }

    public List<Dictionary<string, object>> ExecuteCompiledQuery(DataStructures.PreparedStatement stmt, Dictionary<string, object?>? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(stmt);

        if (stmt.CompiledPlan is not null && (parameters is null || parameters.Count == 0) && stmt.CompiledPlan.ParameterNames.Count == 0)
        {
            var executor = new Services.CompiledQueryExecutor(_tables);
            return executor.Execute(stmt.CompiledPlan);
        }

        if (stmt.CompiledPlan is not null)
        {
            return ExecuteCompiled(stmt.CompiledPlan, parameters);
        }

        return ExecuteQuery(BindPreparedSql(stmt.Sql, parameters));
    }

    public void Flush()
    {
        // Flush all table row caches to storage before flushing the provider to disk
        foreach (var table in _tables.Values)
        {
            if (table is SingleFileTable sft)
            {
                sft.FlushCache();
            }
        }

        PersistAutoIncrementCounters();
        PersistVectorArtifacts();

        _storageProvider.FlushAsync().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Persists each table's key-sequence high-water mark into the catalog block.
    /// </summary>
    /// <remarks>
    /// Single-file storage keeps a table's generator in memory — the table directory has no slot for it — so without this the
    /// sequence restarted from the surviving rows on the next open, handing a deleted key out again, which
    /// <c>AUTOINCREMENT</c> promises never to do. It runs on flush and on close, and writes only when a value changed, so an
    /// ordinary flush pays nothing.
    /// </remarks>
    private void PersistAutoIncrementCounters()
    {
        var changed = false;

        foreach (var (tableName, table) in _tables)
        {
            if (table is not SingleFileTable singleFileTable)
            {
                continue;
            }

            var lastUsed = singleFileTable.AutoIncrementLastUsed;
            if (lastUsed <= 0 ||
                (_persistedAutoIncrement.TryGetValue(tableName, out var known) && known == lastUsed))
            {
                continue;
            }

            _catalog.SetTableAutoIncrement(tableName, lastUsed);
            _persistedAutoIncrement[tableName] = lastUsed;
            changed = true;
        }

        if (changed)
        {
            _catalog.Save();
        }
    }

    public void ForceSave()
    {
        Flush();
    }

    /// <inheritdoc />
    public Dictionary<string, object>? FindByPrimaryKey(string tableName, object key)
    {
        if (!_tables.TryGetValue(tableName, out var table))
            return null;
        return table.FindByPrimaryKey(key);
    }

    /// <inheritdoc />
    public List<Dictionary<string, object>> FindByIndex(string tableName, string column, object value)
    {
        if (!_tables.TryGetValue(tableName, out var table))
            return [];
        return table.FindByIndex(column, value);
    }

    /// <inheritdoc />
    public bool UpdateByPrimaryKey(string tableName, object key, Dictionary<string, object> updates)
    {
        if (!_tables.TryGetValue(tableName, out var table))
            return false;
        return table.UpdateByPrimaryKey(key, updates);
    }

    /// <inheritdoc />
    public bool DeleteByPrimaryKey(string tableName, object key)
    {
        if (!_tables.TryGetValue(tableName, out var table))
            return false;
        return table.DeleteByPrimaryKey(key);
    }

    public Task<VacuumResult> VacuumAsync(VacuumMode mode = VacuumMode.Quick, CancellationToken cancellationToken = default)
        => _storageProvider.VacuumAsync(mode, cancellationToken);

    /// <inheritdoc />
    public Task<EncryptionRotationResult> ChangeEncryptionPasswordAsync(string newPassword, CancellationToken cancellationToken = default)
        => ((SingleFileStorageProvider)_storageProvider).ChangeEncryptionPasswordAsync(newPassword, cancellationToken);

    /// <inheritdoc />
    public Task<EncryptionRotationResult> RotateEncryptionKeyAsync(byte[]? newKey = null, string? newPassword = null, CancellationToken cancellationToken = default)
        => ((SingleFileStorageProvider)_storageProvider).RotateEncryptionKeyAsync(newKey, newPassword, cancellationToken);

    public StorageMode StorageMode => _storageProvider.Mode;
    public StorageStatistics GetStorageStatistics() => _storageProvider.GetStatistics();

    /// <inheritdoc />
    public bool NeedsLegacyUlidMigration()
    {
        return _storageProvider is SingleFileStorageProvider provider && !provider.SupportsSpecUlids;
    }

    /// <summary>
    /// Migrates the keyless tables of the single-file database (spec 010 Phase 5): adds the hidden ULID
    /// <c>_rowid</c> to legacy keyless tables that lack it and, when requested, appends/backfills
    /// <c>__scdb_vrowid</c>, persisting the schema and rows.
    /// </summary>
    /// <param name="options">Migration options.</param>
    /// <returns>The migration report.</returns>
    /// <exception cref="InvalidOperationException">The database is read-only.</exception>
    internal RowIdMigrationReport MigrateKeylessRowIds(RowIdMigrationOptions? options = null)
    {
        if (_options.IsReadOnly)
        {
            throw new InvalidOperationException("Cannot migrate rowid columns in a read-only database.");
        }

        options ??= new RowIdMigrationOptions();
        int scanned = 0;
        int migrated = 0;
        int ulidBackfilled = 0;
        int virtualBackfilled = 0;
        var migratedTables = new List<string>();

        foreach (var table in _tables.Values.OfType<SingleFileTable>())
        {
            scanned++;
            var result = table.MigrateHiddenRowIdColumns(options.AddVirtualIntegerRowId);
            if (result.SchemaChanged)
            {
                PersistSingleFileSchema(table);
            }

            ulidBackfilled += result.UlidRowIdsBackfilled;
            virtualBackfilled += result.VirtualRowIdsBackfilled;
            if (result.SchemaChanged || result.UlidRowIdsBackfilled > 0 || result.VirtualRowIdsBackfilled > 0)
            {
                migrated++;
                migratedTables.Add(table.Name);
            }
        }

        return new RowIdMigrationReport
        {
            TablesScanned = scanned,
            TablesMigrated = migrated,
            UlidRowIdsBackfilled = ulidBackfilled,
            VirtualRowIdsBackfilled = virtualBackfilled,
            MigratedTables = migratedTables,
        };
    }

    /// <inheritdoc />
    public int MigrateLegacyUlids()
    {
        if (_options.IsReadOnly)
        {
            throw new InvalidOperationException("Cannot migrate ULIDs in a read-only database.");
        }

        if (!NeedsLegacyUlidMigration())
        {
            return 0;
        }

        int converted = 0;
        foreach (var table in _tables.Values.OfType<SingleFileTable>())
        {
            converted += MigrateSingleFileTableUlids(table);
        }

        // Permanently mark the file as spec-compliant so the migration runs exactly once.
        ((SingleFileStorageProvider)_storageProvider).MarkSpecUlids();
        return converted;
    }

    /// <inheritdoc />
    public int MigrateTableToFixedWidth(string tableName)
    {
        if (_options.IsReadOnly)
        {
            throw new InvalidOperationException("Cannot migrate a table in a read-only database.");
        }

        if (!_tables.TryGetValue(tableName, out var table))
        {
            throw new InvalidOperationException($"Unknown table: {tableName}");
        }

        if (table is not SingleFileTable sft)
        {
            throw new NotSupportedException(
                $"Table '{tableName}' does not support the fixed-width record layout.");
        }

        return sft.MigrateToFixedWidth();
    }

    /// <summary>
    /// Rewrites every ULID value of a single-file table from the legacy encoding to the spec encoding.
    /// </summary>
    /// <param name="table">The table to migrate.</param>
    /// <returns>The number of rows rewritten.</returns>
    private static int MigrateSingleFileTableUlids(SingleFileTable table)
    {
        List<int> ulidColumns = new(table.Columns.Count);
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (table.ColumnTypes[i] == DataType.Ulid)
            {
                ulidColumns.Add(i);
            }
        }

        if (ulidColumns.Count == 0)
        {
            return 0;
        }

        var rows = table.Select();
        int converted = 0;

        foreach (var row in rows)
        {
            var updates = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (int columnIndex in ulidColumns)
            {
                string columnName = table.Columns[columnIndex];
                if (!row.TryGetValue(columnName, out var value) || value is null || value == DBNull.Value)
                {
                    continue;
                }

                // ULID columns deserialize to Ulid records; plain TEXT mirrors come back as strings.
                string text = value switch
                {
                    string s => s,
                    Ulid u => u.Value,
                    _ => string.Empty,
                };

                if (text.Length != 26)
                {
                    continue;
                }

                if (Ulid.TryFromLegacy(text, out var upgraded) && upgraded is not null && upgraded.Value != text)
                {
                    updates[columnName] = upgraded.Value;
                }
            }

            if (updates.Count == 0)
            {
                continue;
            }

            // Replace the row via delete + insert so the PK index stays consistent even when the
            // primary key itself is a ULID whose text changes (the 128-bit value stays identical).
            if (table.PrimaryKeyIndex >= 0)
            {
                string pkColumn = table.Columns[table.PrimaryKeyIndex];
                if (row.TryGetValue(pkColumn, out var pkValue) && pkValue is not null && pkValue != DBNull.Value
                    && !table.DeleteByPrimaryKey(pkValue))
                {
                    throw new InvalidOperationException(
                        $"ULID migration failed: could not locate row by primary key '{pkColumn}' in table '{table.Name}'.");
                }
            }

            foreach (var kvp in updates)
            {
                row[kvp.Key] = kvp.Value;
            }

            table.Insert(row);
            converted++;
        }

        return converted;
    }

    public void Dispose()
    {
        if (_storageProvider is IAsyncDisposable)
        {
            // Delegate to DisposeAsync to ensure storage provider is properly awaited
            Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();
        }
        else if (_storageProvider is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        // ✅ FIX: Flush all table caches before disposing storage provider
        // This ensures dirty data is persisted to disk before shutdown
        foreach (var table in _tables.Values)
        {
            if (table is SingleFileTable sft)
            {
                sft.FlushCache();
            }
        }

        // The key sequence's high-water mark lives in memory only, so it has to be written on the way out.
        PersistAutoIncrementCounters();

        // And the built vector indexes: their serialized form is the only copy, and the storage is still open here.
        PersistVectorArtifacts();

        // IStorageProvider always implements IAsyncDisposable, so the sync-dispose fallback was dead code.
        await _storageProvider.DisposeAsync().ConfigureAwait(false);
    }

    private void LoadTables()
    {
        var tableDirManager = ((SingleFileStorageProvider)_storageProvider).TableDirectoryManager;
        
        foreach (var tableName in tableDirManager.GetTableNames())
        {
            var metadata = tableDirManager.GetTableMetadata(tableName);
            if (metadata != null)
            {
                var table = new SingleFileTable(tableName, _storageProvider, metadata.Value);
                // A table-level CHECK has no slot in the table directory, so it travels in the database catalog: without
                // this a reopened table kept every other constraint and silently dropped its table checks.
                table.TableCheckConstraints = [.. _catalog.GetTableChecks(tableName)];
                table.TableCheckConstraintNames = [.. _catalog.GetTableCheckNames(tableName)];
                while (table.TableCheckConstraintNames.Count < table.TableCheckConstraints.Count)
                {
                    table.TableCheckConstraintNames.Add(null);
                }
                // The declared PRIMARY KEY / UNIQUE / FOREIGN KEY names travel in the catalog too (issue #874); a file
                // written before they were kept has none, and its constraints keep their deterministic names.
                table.DeclaredConstraintNames = new Dictionary<string, string>(_catalog.GetTableConstraintNames(tableName));
                // Computed-column expressions live in the catalog block as well (the table directory has no slot), so
                // a reopened table recomputes the same values; pad the list so it is parallel to the columns.
                table.GeneratedColumnExpressions = [.. _catalog.GetTableGeneratedColumns(tableName)];
                while (table.GeneratedColumnExpressions.Count < table.Columns.Count)
                {
                    table.GeneratedColumnExpressions.Add(null);
                }
                // Issue #874: the computed-column storage keywords and identity generations travel the same way; a
                // catalog written before them has none, which reads as "nothing recorded".
                table.ColumnGenerationKinds = [.. _catalog.GetTableColumnGenerationKinds(tableName)];
                SharpCoreDB.DataStructures.ColumnGenerationKind.Pad(table.ColumnGenerationKinds, table.Columns.Count);
                // Declared indexes come back the same way, replayed through the DDL's own registration path.
                table.RestoreIndexDefinitions(_catalog.GetTableIndexes(tableName));
                // And the declared UNIQUE column lists: without them a reopened single-file table enforced the key of its
                // CREATE TABLE session only, because the table directory has no slot for a UNIQUE constraint.
                table.CreateSql = _catalog.GetTableSql(tableName);
                var uniqueConstraints = _catalog.GetTableUniques(tableName);
                if (uniqueConstraints.Count > 0)
                {
                    table.UniqueConstraints = [.. uniqueConstraints];
                    table.InvalidateUniqueKeySets();
                }

                // And the foreign keys, which the table directory has no slot for either: a reopened table enforced none.
                var foreignKeys = _catalog.GetTableForeignKeys(tableName);
                if (foreignKeys.Count > 0)
                {
                    table.ForeignKeys = [.. foreignKeys];
                }

                table.ApplyIdentityOptions(
                    _catalog.GetTableIdentitySeeds(tableName),
                    _catalog.GetTableIdentitySteps(tableName));
                // The key sequence's high-water mark: without it a key deleted from the top of the range would be handed out
                // again by the next open (see DatabaseCatalogDto.TableAutoIncrement).
                if (_catalog.GetTableAutoIncrement(tableName) is { } lastUsed)
                {
                    table.ApplyAutoIncrementLastUsed(lastUsed);
                    _persistedAutoIncrement[tableName] = lastUsed;
                }
                // B6: forward the database config's fixed-width flag on reopen too — a legacy JSON
                // table opened with FixedWidthRecordLayout is auto-migrated on first load. (The
                // on-disk binary format is still authoritative for reading regardless of config.)
                table.SetFixedWidthRecords(_options.DatabaseConfig?.FixedWidthRecordLayout ?? false);
                // §4b: the inline capacity is part of the record layout, and the STORED value is authoritative — it is
                // persisted in the table metadata entry (carved out of the entry's reserved area, so a file written
                // before the field existed reads 0 there, which is the layout its records actually have). Taking it
                // from `_options.DatabaseConfig` instead is what broke singlefile-fixedwidth reopen: a
                // config-vs-records disagreement makes IsFixedWidthDataBlock's record-length test fail, the block is
                // then treated as legacy JSON and EnsureCacheLoaded throws on a binary record.
                table.SetFixedWidthInlineValueBytes(metadata.Value.FixedWidthInlineValueBytes);
                // §8c (2026-09-22): the auto-upgrade the multi-file path does beside its format migration — an
                // existing table stored at a LOWER capacity than the caller configured is rewritten once, here, on a
                // writable open, and the new capacity lands in this entry so the next open finds nothing to do. A
                // read-only database never rewrites, and a config asking for a lower capacity never rewrites either.
                if (!_options.IsReadOnly
                    && _options.DatabaseConfig is { FixedWidthInlineValueBytes: var configuredCapacity }
                    && metadata.Value.FixedWidthInlineValueBytes < configuredCapacity)
                {
                    table.MigrateToInlineCapacity(configuredCapacity);
                }

                _tables[tableName] = table;
            }
        }
    }

    public void ExecuteSQL(string sql)
    {
        ExecuteSQL(sql, null);
    }

    public void ExecuteSQL(string sql, Dictionary<string, object?> parameters)
    {
        // One statement is one critical section per database (issue #909). The single-file layout had no statement-level
        // lock at all: the only lock was SingleFileTable._tableLock, taken per call, so `INSERT … ON CONFLICT DO UPDATE`
        // — which finds the conflicting row, computes `SET n = n + EXCLUDED.n` and writes it back in three calls into
        // the table — let two connections read the same row and both write n + 1: twenty acknowledged upserts left
        // SUM(n) between 2 and 16. The directory layout has had this from the start (Database.Execution locks its
        // per-database WAL lock around the whole statement), and docs/manual/database.md §3.5 states it for both.
        // The lock is reentrant, so a statement that runs another one (a T-SQL batch, a catalog DDL that runs its DML)
        // keeps the same critical section.
        lock (_statementLock)
        {
            ExecuteSQLCore(sql, parameters);
        }
    }

    private void ExecuteSQLCore(string sql, Dictionary<string, object?> parameters)
    {
        if (Services.DialectContext.Effective(_options.DatabaseConfig?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.TSql &&
            TsqlBatchSplitter.TrySplit(sql, out var batches))
        {
            foreach (var batch in batches)
            {
                ExecuteSQL(batch, parameters);
            }

            return;
        }

        // A comment is whitespace (SqlComments): the readers below never see one.
        sql = SqlStatementText.Normalize(sql);
        if (sql is { Length: 0 })
        {
            return;
        }

        // Issue #935 (FR-2): the single-file layout parses DDL/DML itself before the parser's preprocessor runs, so the
        // T-SQL conflict matrix is applied here too — one scan, the same refusal messages as the parser path.
        if (Services.DialectContext.Effective(_options.DatabaseConfig?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.TSql)
        {
            Services.TsqlForeignSyntax.Refuse(sql);

            // Issue #941: T-SQL SELECT ... INTO <table> is a table creation (CTAS). It is routed to the table creator
            // below, which runs the query, creates the table from its result columns and inserts the rows; left to
            // the DML parser it had no table factory on this layout.
            if (sql.AsSpan().TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                sql = Services.TsqlQuerySyntax.RewriteSelectInto(sql);
            }
        }

        // Transaction statements (BEGIN / START TRANSACTION / COMMIT / ROLLBACK) drive the transaction engine directly:
        // they are not DDL/DML, and routing them through the parser ended in "Unsupported SQL statement: BEGIN".
        if (SqlTransactionStatement.TryExecute(sql, this))
        {
            return;
        }

        // MERGE INTO … USING … ON … WHEN [NOT] MATCHED THEN … (ANSI SQL item D7) runs through its own reader.
        if (SqlMergeStatement.TryExecute(sql, this))
        {
            return;
        }

        // PERF: case-insensitive span checks — the previous sql.Trim().ToUpperInvariant() allocated an
        // upper-cased copy of the whole statement on every single-file ExecuteSQL (144 B for a no-op).
        ReadOnlySpan<char> sqlSpan = sql.AsSpan().Trim();

        if (sqlSpan.StartsWith("CREATE TABLE", StringComparison.OrdinalIgnoreCase))
        {
            ExecuteCreateTableInternal(sql);
            return;
        }

        if (sqlSpan.StartsWith("DROP TABLE", StringComparison.OrdinalIgnoreCase))
        {
            ExecuteDropTableInternal(sql);
            return;
        }

        // CREATE INDEX / DROP INDEX — track in-memory so IndexExists() queries work. SQL Server's index kind is part
        // of the prefix (CREATE [UNIQUE] [NON]CLUSTERED INDEX, issue #931): without these, the statement fell through
        // to the DML path, whose parser accepted it and registered the index on a table object this path never
        // persisted — the index was gone after a reopen.
        if (sqlSpan.StartsWith("CREATE UNIQUE INDEX", StringComparison.OrdinalIgnoreCase)
            || sqlSpan.StartsWith("CREATE INDEX", StringComparison.OrdinalIgnoreCase)
            || sqlSpan.StartsWith("CREATE NONCLUSTERED INDEX", StringComparison.OrdinalIgnoreCase)
            || sqlSpan.StartsWith("CREATE UNIQUE NONCLUSTERED INDEX", StringComparison.OrdinalIgnoreCase)
            || sqlSpan.StartsWith("CREATE CLUSTERED INDEX", StringComparison.OrdinalIgnoreCase)
            || sqlSpan.StartsWith("CREATE UNIQUE CLUSTERED INDEX", StringComparison.OrdinalIgnoreCase))
        {
            ExecuteCreateIndexInternal(sql);
            return;
        }

        if (sqlSpan.StartsWith("DROP INDEX", StringComparison.OrdinalIgnoreCase))
        {
            ExecuteDropIndexInternal(sql);
            return;
        }

        // Issue #957: CREATE JSON INDEX name ON table(column) FOR ('$.path') — the JSON path index. Single-file storage
        // has no index engine, so the declaration is recorded in the catalog block (as CREATE INDEX is), which is what
        // information_schema.indexes and the reopened handle report; the query scans.
        if (sqlSpan.StartsWith("CREATE JSON INDEX", StringComparison.OrdinalIgnoreCase))
        {
            ExecuteCreateJsonIndexInternal(sql);
            return;
        }

        // CREATE VIEW / CREATE MATERIALIZED VIEW / DROP VIEW and the procedure pair are catalog DDL: the parser owns
        // the registries, and the result is persisted to the catalog block straight after the statement, so the next
        // handle — which is what a studio's metadata route opens — sees it.
        if (ExecuteCatalogDdl(sqlSpan, sql))
        {
            return;
        }

        if (sqlSpan.StartsWith("ALTER TABLE", StringComparison.OrdinalIgnoreCase))
        {
            ExecuteAlterTableInternal(sql);
            return;
        }

        // Issue #934: SQL Server's index maintenance statement — REBUILD/REORGANIZE are documented no-ops, DISABLE /
        // REENABLE / SET are refused by name and a missing table or index is refused (IndexMaintenanceSql).
        if (sqlSpan.StartsWith("ALTER INDEX", StringComparison.OrdinalIgnoreCase))
        {
            ExecuteAlterIndexInternal(sql);
            return;
        }

        ExecuteDMLInternal(sql, parameters);
    }

    public Task ExecuteSQLAsync(string sql, CancellationToken cancellationToken = default)
    {
        ExecuteSQL(sql);
        return Task.CompletedTask;
    }

    public Task ExecuteSQLAsync(string sql, Dictionary<string, object?> parameters, CancellationToken cancellationToken = default)
    {
        ExecuteSQL(sql, parameters);
        return Task.CompletedTask;
    }

    private static readonly Regex ReferentialActionRegex = new(
        @"ON\s+(DELETE|UPDATE)\s+(CASCADE|RESTRICT|SET\s+NULL|NO\s+ACTION)",
        RegexOptions.IgnoreCase,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Reads the <c>ON DELETE</c> / <c>ON UPDATE</c> actions of a foreign-key definition.
    /// <para>
    /// Single-file storage ignored both clauses, so the same DDL produced a foreign key with a different referential
    /// rule per layout and a script generated from metadata could not reproduce the constraint (issue #574). The
    /// default is <see cref="FkAction.Restrict"/>, which is what the directory parser records for a definition
    /// without an <c>ON</c> clause.
    /// </para>
    /// </summary>
    /// <param name="definition">The column or table definition that carries the clause.</param>
    /// <param name="foreignKey">The foreign key to fill in.</param>
    private static void ApplyReferentialActions(string definition, ForeignKeyConstraint foreignKey)
    {
        foreignKey.OnDelete = FkAction.Restrict;
        foreignKey.OnUpdate = FkAction.Restrict;

        foreach (var groups in ReferentialActionRegex.Matches(definition).Select(static match => match.Groups))
        {
            // Collapse the whitespace the pattern allows (`SET   NULL`) without a second, untimed Regex call: the
            // static Regex.Replace overload has no timeout, which is what rule S6444 flags (and what a bounded
            // budget on attacker-shaped input is about). Split on any whitespace instead.
            var actionText = string.Join(
                ' ',
                groups[2].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

            var action = actionText.ToUpperInvariant() switch
            {
                "CASCADE" => FkAction.Cascade,
                "SET NULL" => FkAction.SetNull,
                "NO ACTION" => FkAction.NoAction,
                _ => FkAction.Restrict,
            };

            if (groups[1].Value.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
            {
                foreignKey.OnDelete = action;
            }
            else
            {
                foreignKey.OnUpdate = action;
            }
        }
    }

    /// <summary>
    /// One SQL identifier token for the single-file DDL patterns: a quoted name — <c>"…"</c>, <c>[…]</c>, <c>`…`</c>
    /// or <c>'…'</c>, which may hold spaces — or a bare word. The old <c>["'`\[]?(\w+)["'`\]]?</c> form cut a quoted
    /// name at its first space, so <c>DROP TABLE "my table"</c> looked up <c>my</c> and a re-create failed with
    /// "already exists" (issue #778).
    /// </summary>
    private const string SingleFileIdentifierPattern = @"""[^""]*""|\[[^\]]*\]|`[^`]*`|'[^']*'|\w+";

    /// <summary>
    /// A table name that may carry a schema qualifier (<c>s1.x</c> — issue #789, item D11): the bare identifier
    /// pattern plus an optional <c>.name</c> part.
    /// </summary>
    private const string SingleFileQualifiedNamePattern = SingleFileIdentifierPattern + @"(?:\.\w+)?";

    /// <summary>The <c>ALTER TABLE name</c> prefix every single-file ALTER pattern starts with; the name is group 1.</summary>
    private const string SingleFileAlterTablePrefix = @"ALTER\s+TABLE\s+(" + SingleFileQualifiedNamePattern + ")";


    /// <summary>
    /// A table name, schema-qualified or not: <c>sales.orders</c> did not match <see cref="SingleFileIdentifierPattern"/>,
    /// so <c>CREATE INDEX i ON sales.orders (c)</c> silently created no index.
    /// </summary>
    private const string SingleFileQualifiedIdentifierPattern =
        "(?:" + SingleFileIdentifierPattern + @")(?:\.(?:" + SingleFileIdentifierPattern + "))?";

    /// <summary>The registered name of a table matched by <see cref="SingleFileQualifiedIdentifierPattern"/>.</summary>
    private static string UnquoteSingleFileTableName(string token) =>
        token.StartsWith('\'') ? UnquoteSingleFileIdentifier(token) : QualifiedName.Normalize(token);

    /// <summary>Strips the quoting from a token matched by <see cref="SingleFileIdentifierPattern"/>.</summary>
    /// <param name="token">The matched identifier token.</param>
    /// <returns>The bare name.</returns>
    private static string UnquoteSingleFileIdentifier(string token)
    {
        var text = token.AsSpan();
        if (text.Length >= 2 && text[0] == '\'' && text[^1] == '\'')
        {
            return text[1..^1].ToString();
        }

        return SqlIdentifierScanner.IdentifierText(text);
    }

    /// <summary>Matches a leading <c>CONSTRAINT name</c> on a table-constraint definition.</summary>
    private static readonly Regex SingleFileConstraintNameRegex = new(
        @"^\s*CONSTRAINT\s+(" + SingleFileIdentifierPattern + @")\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Drops a leading <c>CONSTRAINT name</c> from a table-constraint definition and reports the name — the single-file
    /// twin of the directory parser's <c>StripConstraintName</c>, so a named constraint is not read as a column.
    /// </summary>
    /// <param name="definition">The trimmed column definition.</param>
    /// <param name="constraintName">The declared name, or <see langword="null"/> when the definition carries none.</param>
    /// <returns>The definition without the <c>CONSTRAINT name</c> prefix.</returns>
    private static string StripSingleFileConstraintName(string definition, out string? constraintName)
    {
        var match = SingleFileConstraintNameRegex.Match(definition);
        if (!match.Success)
        {
            constraintName = null;
            return definition;
        }

        constraintName = UnquoteSingleFileIdentifier(match.Groups[1].Value);
        return definition[match.Length..];
    }

    private void ExecuteCreateTableInternal(string sql)
    {
        // CREATE TABLE name AS SELECT … (CTAS): run the query, create the table from its result columns and insert the
        // result rows; the parenthesis-only path below refused the statement.
        if (SqlParser.TryReadCreateTableAsSelect(sql, out var ctasTableName, out bool ctasIfNotExists, out var ctasSelect))
        {
            if (_tables.ContainsKey(ctasTableName))
            {
                if (ctasIfNotExists)
                {
                    return;
                }

                throw new InvalidOperationException($"Table '{ctasTableName}' already exists.");
            }

            ExecuteCreateTableAsSelectInternal(ctasTableName, ctasSelect);
            return;
        }

        // ✅ Support IF NOT EXISTS and quoted table names (e.g. "__SharpMigrations"); a quoted name may hold spaces.
        var ifNotExistsRegex = new Regex(
            @"CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(" + SingleFileQualifiedNamePattern + @")\s*\((.*)\)",
            RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

        var match = ifNotExistsRegex.Match(sql);
        if (!match.Success)
        {
            throw new InvalidOperationException($"Invalid CREATE TABLE syntax: {sql}");
        }

        var tableName = UnquoteSingleFileIdentifier(match.Groups[1].Value);

        // IF NOT EXISTS: skip when the table already exists; without it a duplicate CREATE TABLE is an error,
        // the way SQLite answers "table t already exists". Replacing the catalog entry silently left the old
        // table's data block in place, so the new column metadata and the stored rows disagreed.
        if (_tables.ContainsKey(tableName))
        {
            if (sql.Contains("IF NOT EXISTS", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            throw new InvalidOperationException($"Table '{tableName}' already exists.");
        }

        var columnDefs = match.Groups[2].Value.Trim();

        var columns = new List<string>();
        var columnTypes = new List<DataType>();
        var isAuto = new List<bool>();
        var autoIncrementSeeds = new List<long>();
        var autoIncrementSteps = new List<long>();
        var isNotNull = new List<bool>();
        var isUnique = new List<bool>();
        var columnCollations = new List<CollationType>();
        var primaryKeyIndex = -1;
        var primaryKeyIndexes = new List<int>(2);

        var foreignKeys = new List<ForeignKeyConstraint>();
        var uniqueConstraints = new List<List<string>>();
        var columnCheckExpressions = new List<string?>();
        var generatedExpressions = new List<string?>();
        var generationKinds = new List<string?>();
        var tableCheckConstraints = new List<string>();
        var tableCheckConstraintNames = new List<string?>();
        var defaultValues = new List<object?>();
        var defaultExpressions = new List<string?>();

        var colIndex = 0;
        // ✅ Use quote-aware splitting to handle DEFAULT values containing commas
        foreach (var colDef in SplitColumnDefinitions(columnDefs))
        {
            var trimmed = colDef.Trim();
            // A table constraint may carry a name (`CONSTRAINT nc_chk CHECK (…)`, `CONSTRAINT nc_pk PRIMARY KEY (id)`):
            // read it and drop it, as directory storage does. Before this the single-file parser read such a definition
            // as a column called CONSTRAINT whose type was the constraint name (item D4 of the ANSI audit).
            trimmed = StripSingleFileConstraintName(trimmed, out var constraintName);

            // Issue #939: the same normalisation directory storage applies — `PRIMARY KEY CLUSTERED ([Id] ASC)
            // WITH (PAD_INDEX = OFF, …) ON [PRIMARY]` becomes `PRIMARY KEY (Id)` before the readers below run.
            trimmed = Services.TableConstraintClause.Normalize(trimmed);
            var upper = trimmed.ToUpperInvariant();

            // Skip table-level constraints (FOREIGN KEY, CHECK, PRIMARY KEY as table constraint)
            if (upper.StartsWith("CHECK"))
            {
                // A table-level CHECK used to be dropped outright, so the constraint vanished on single-file storage
                // while directory storage kept it — the same DDL described two different tables (issue #574).
                tableCheckConstraints.Add(trimmed);
                tableCheckConstraintNames.Add(string.IsNullOrWhiteSpace(constraintName) ? null : constraintName);
                continue;
            }

            // Handle table-level FOREIGN KEY
            if (upper.StartsWith("FOREIGN KEY"))
            {
                // The shared reader takes every column of a composite key (FOREIGN KEY (x, y) REFERENCES p (a, b)); the
                // regex this replaces matched one bare name per list, so a composite key was dropped without an error.
                if (SqlForeignKeyClause.TryReadTableConstraint(
                        trimmed, out var keyColumns, out var referencedTable, out var referencedColumns, out _))
                {
                    var unknownKeyColumn = keyColumns.FirstOrDefault(
                        keyColumn => !columns.Contains(keyColumn, StringComparer.OrdinalIgnoreCase));
                    if (unknownKeyColumn is not null)
                    {
                        throw new InvalidOperationException($"unknown column \"{unknownKeyColumn}\" in foreign key definition");
                    }

                    var tableForeignKey = new ForeignKeyConstraint { ReferencedTable = referencedTable };
                    if (referencedColumns.Count == 0)
                    {
                        tableForeignKey.SetColumnsReferencingPrimaryKey(keyColumns); // `REFERENCES p`: the parent's key
                    }
                    else
                    {
                        tableForeignKey.SetColumns(keyColumns, referencedColumns);
                    }

                    ApplyReferentialActions(trimmed, tableForeignKey);
                    foreignKeys.Add(tableForeignKey);
                }
                continue;
            }

            // Handle table-level PRIMARY KEY(col) — extract column name and mark it
            // ✅ Support quoted column names: PRIMARY KEY ("Version")
            if (upper.StartsWith("PRIMARY KEY"))
            {
                var pkMatch = Regex.Match(trimmed, @"PRIMARY\s+KEY\s*\(\s*([^)]+)\s*\)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
                if (pkMatch.Success)
                {
                    var pkColsStr = pkMatch.Groups[1].Value;
                    var pkCols = pkColsStr.Split(',').Select(c => c.Trim().Trim('"', '`', '[', ']', '\'')).ToArray();

                    // Plan 009 D1: every key column is recorded — a composite key is a UNIQUE over its columns,
                    // as SQLite enforces it — and the last key column stays the storage key (PrimaryKeyIndex),
                    // which is exactly what this form did before composite keys were modelled.
                    foreach (var pkColName in pkCols)
                    {
                        var idx = columns.FindIndex(c => c.Equals(pkColName, StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0)
                        {
                            primaryKeyIndexes.Add(idx);
                            primaryKeyIndex = idx;
                        }
                    }
                }
                continue;
            }

            // Handle table-level UNIQUE (col1, col2, ...)
            if (upper.StartsWith(UniqueKeyword))
            {
                var uniqueMatch = Regex.Match(trimmed, @"UNIQUE\s*\(\s*([^)]+)\s*\)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
                if (uniqueMatch.Success)
                {
                    var colsStr = uniqueMatch.Groups[1].Value;
                    var cols = colsStr.Split(',').Select(c => c.Trim().Trim('"', '`', '[', ']', '\'')).ToList();
                    uniqueConstraints.Add(cols);
                }
                continue;
            }

            // The column name is one identifier token, read as directory storage reads it: a quoted name may hold a
            // space or a doubled quote ("a b", "a""b", [a b], `a b`). The whitespace split this replaces cut "a b" at
            // its space, so the table got a column called `"a` and every statement that named the column missed it.
            if (!SqlIdentifierScanner.TryReadIdentifier(trimmed, 0, out int nameStart, out int nameEnd))
                continue;

            var colName = SqlIdentifierScanner.IdentifierText(trimmed.AsSpan(nameStart, nameEnd - nameStart)).Trim('\'');
            var definition = trimmed[nameEnd..];
            var parts = definition.Split([' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);

            // The constraint words are read from the definition after the name, so a column called `unique_id` or
            // "not null" is not taken for a UNIQUE or NOT NULL column.
            upper = definition.ToUpperInvariant();

            // A column may have no type (`CREATE TABLE t(x)`, `x PRIMARY KEY`, `x DEFAULT 5`): SQLite gives it BLOB
            // affinity, as the directory storage does. A definition of one word used to be skipped, so the table was
            // created without the column, and a constraint word was read as the type.
            var typeStr = parts.Length >= 1 && !IsColumnConstraintWord(parts[0]) ? parts[0].ToUpperInvariant() : string.Empty;

            columns.Add(colName);

            // ✅ One shared affinity resolver (see SqlTypeAffinity) instead of a local copy: DOUBLE and
            // FLOAT resolve to REAL and INT/SMALLINT to INTEGER, as SQLite's affinity rules require.
            // The opt-in is honoured here: this legacy path used to hardcode `false`, so
            // `UseSqliteIntegerAffinity = true` had no effect in single-file mode while the overflow
            // message told the caller to set it.
            columnTypes.Add(SqlTypeAffinity.Resolve(typeStr, useSqliteIntegerAffinity: _options.DatabaseConfig?.UseSqliteIntegerAffinity ?? false));

            // `name TEXT COLLATE NOCASE` is parsed and persisted (plan 009 D2): the collation travels in the
            // free bits 8-11 of the column flags, and a file written before this keeps zero there, which
            // decodes to BINARY — the behaviour those files had.
            columnCollations.Add(ParseDeclaredCollation(upper));

            // Parse column constraints from the full definition string
            var isPrimary = upper.Contains("PRIMARY") && upper.Contains("KEY");
            bool allowTsqlIdentity = Services.DialectContext.Effective(_options.DatabaseConfig?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.TSql;
            bool hasIdentity = SqlIdentityClause.TryRead(
                trimmed,
                allowTsqlIdentity,
                out long identitySeed,
                out long identityStep);
            var autoInc = upper.Contains("AUTOINCREMENT") || upper.Contains("AUTO_INCREMENT") || upper.Contains("AUTO ") ||
                          upper.TrimEnd().EndsWith("AUTO", StringComparison.Ordinal) || hasIdentity;
            var notNull = upper.Contains("NOT NULL") || isPrimary; // PRIMARY KEY implies NOT NULL
            var unique = upper.Contains(UniqueKeyword) || isPrimary; // PRIMARY KEY implies UNIQUE

            // Check for column-level FOREIGN KEY
            var fkIndex = upper.IndexOf("REFERENCES", StringComparison.OrdinalIgnoreCase);
            if (fkIndex >= 0)
            {
                var fkPart = definition.Substring(fkIndex);
                if (SqlForeignKeyClause.TryReadReferences(fkPart, 0, out var referencedTable, out var referencedColumns, out _))
                {
                    // A column-level key is one column, so it references one column (SQLite: "foreign key on x should
                    // reference only one column of table p"), or none — `REFERENCES p` references p's primary key.
                    if (referencedColumns.Count > 1)
                    {
                        throw new InvalidOperationException(
                            $"foreign key on {colName} should reference only one column of table {referencedTable}");
                    }

                    var columnForeignKey = new ForeignKeyConstraint
                    {
                        ColumnName = colName,
                        ReferencedTable = referencedTable,
                        ReferencedColumn = referencedColumns.Count == 1 ? referencedColumns[0] : string.Empty
                    };

                    ApplyReferentialActions(trimmed, columnForeignKey);
                    foreignKeys.Add(columnForeignKey);
                }
            }

            // Check for column-level CHECK — read by the same balanced-parenthesis reader directory storage uses. The
            // regex this replaces (`CHECK\s*\((.+?)\)`) stopped at the first ')', so `CHECK (length(code) = 3)` was
            // stored as `length(code` and the table rejected every row: the same DDL described two different tables.
            columnCheckExpressions.Add(SqlCheckClause.TryRead(trimmed));
            // `GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]` — a computed column evaluated on every write (item D2).
            generatedExpressions.Add(SqlCheckClause.TryReadGeneratedExpression(trimmed));
            // Issue #874: the storage keyword of a computed column and the generation of an identity column.
            generationKinds.Add(SharpCoreDB.DataStructures.ColumnGenerationKind.Read(trimmed, allowTsqlIdentity));

            isAuto.Add(autoInc);

            long autoIncrementSeed = 1;
            if (autoInc && hasIdentity)
            {
                autoIncrementSeed = identitySeed;
            }

            autoIncrementSeeds.Add(autoIncrementSeed);

            long autoIncrementStep = 1;
            if (autoInc && hasIdentity)
            {
                autoIncrementStep = identityStep;
            }

            autoIncrementSteps.Add(autoIncrementStep);
            isNotNull.Add(notNull);
            isUnique.Add(unique);

            // The declared DEFAULT, read by the same shared reader directory storage uses (issue #546).
            SqlDefaultClause.TryRead(trimmed, out var declaredDefault, out var declaredDefaultExpression);
            defaultValues.Add(declaredDefault);
            defaultExpressions.Add(declaredDefaultExpression);

            // A declared column-level UNIQUE is recorded as a constraint, not only as a flag: the flag cannot be
            // told apart from an inline PRIMARY KEY's implied uniqueness after reopen, so the constraint list is
            // what metadata discovery reports (issue #546) and what a future enforcement pass will read. The
            // composite `UNIQUE (a, b)` form is recorded where it is parsed (table-level branch above).
            if (unique && !isPrimary)
            {
                uniqueConstraints.Add([colName]);
            }

            if (isPrimary)
            {
                primaryKeyIndex = colIndex;
                primaryKeyIndexes.Add(colIndex);
            }

            colIndex++;
        }

        // AUTO-ROWID parity with directory storage: a keyless single-file table receives the same hidden
        // ULID `_rowid` primary key at ordinal 0. It is generated on insert and hidden from SELECT *; the
        // ULID value persists with the row and is restored on reopen.
        bool hasInternalRowId = false;
        if (primaryKeyIndex < 0)
        {
            columns.Insert(0, SharpCoreDB.Constants.PersistenceConstants.InternalRowIdColumnName);
            columnTypes.Insert(0, DataType.Ulid);
            isAuto.Insert(0, true);
            isNotNull.Insert(0, true);
            autoIncrementSeeds.Insert(0, 1);
            autoIncrementSteps.Insert(0, 1);
            columnCollations.Insert(0, CollationType.Binary);
            defaultValues.Insert(0, null);
            defaultExpressions.Insert(0, null);
            columnCheckExpressions.Insert(0, null);
            generatedExpressions.Insert(0, null);
            generationKinds.Insert(0, null);
            primaryKeyIndex = 0;
            primaryKeyIndexes.Insert(0, 0);
            hasInternalRowId = true;

            // SQLite rowid compatibility: the persisted virtual integer rowid mapping, appended last so the
            // user columns keep their ordinals. Hidden from SELECT *, metadata and PRAGMA table_info.
            if (_options.DatabaseConfig?.SqliteRowIdMode == SqliteRowIdMode.VirtualInteger)
            {
                columns.Add(SharpCoreDB.Constants.PersistenceConstants.VirtualRowIdColumnName);
                columnTypes.Add(DataType.Long);
                isAuto.Add(true);
                autoIncrementSeeds.Add(1);
                autoIncrementSteps.Add(1);
                isNotNull.Add(true);
                columnCollations.Add(CollationType.Binary);
                defaultValues.Add(null);
                defaultExpressions.Add(null);
                columnCheckExpressions.Add(null);
                generatedExpressions.Add(null);
                generationKinds.Add(null);
            }
        }

        var table = new SingleFileTable(tableName, columns, columnTypes, primaryKeyIndex, isNotNull, isAuto, _storageProvider)
        {
            HasInternalRowId = hasInternalRowId,
        };
        // Plan 009 D1: record every key column and mark the file as key-modelled, so a reopen enforces the
        // same uniqueness it enforced on the session that created it. A file written before the marker keeps
        // zero there and stays unenforced — its key columns were never recorded.
        table.PrimaryKeyColumnIndexes = primaryKeyIndexes;
        table.KeysModelled = primaryKeyIndexes.Count > 0;
        table.ForeignKeys = foreignKeys;
        table.ColumnCheckExpressions = columnCheckExpressions;
        table.GeneratedColumnExpressions = generatedExpressions;
        table.ColumnGenerationKinds = generationKinds;
        table.ApplyIdentityOptions(autoIncrementSeeds, autoIncrementSteps);
        table.TableCheckConstraints = tableCheckConstraints;
        table.TableCheckConstraintNames = tableCheckConstraintNames;
        table.UniqueConstraints = uniqueConstraints;
        table.ColumnCollations = columnCollations;
        table.DefaultValues = defaultValues;
        table.DefaultExpressions = defaultExpressions;
        // B6: forward the database config's fixed-width flag so new single-file tables store
        // binary fixed-width records (with the overflow block) instead of JSON rows.
        table.SetFixedWidthRecords(_options.DatabaseConfig?.FixedWidthRecordLayout ?? false);
        // §4b/§8c (2026-09-22): and the inline capacity WITH it. Until now this construction site — the one a SQL
        // `CREATE TABLE` goes through — forwarded only the fixed-width flag, so a new single-file table always started
        // at the historical capacity 0 and stored that in its directory entry: this storage mode never got the inline
        // layout, and therefore never the 20–33 % INSERT win it buys, no matter what the caller configured. The
        // multi-file path has taken the capacity from the config all along, so this also makes the two modes agree.
        table.SetFixedWidthInlineValueBytes(_options.DatabaseConfig?.FixedWidthInlineValueBytes ?? 0);
        table.CreateSql = SqliteSchemaText.Normalize(sql);
        DeclaredConstraintNames.Capture(table);

        // Issue #1097: a table dropped earlier in the same transaction and re-created here under the same name.
        // Its kept artifacts are cleared so the new table starts empty; the old block bytes are captured first, so
        // ROLLBACK can put them back (in-process rollback restores what the undo actions write — the storage undo
        // log is only replayed on the next open after a kill). The drop's commit teardown sees the name claimed and
        // leaves the new table alone.
        byte[]?[]? replacedDropBlocks = null;
        if (_isBatchUpdateActive && _transactionDroppedTables.TryGetValue(tableName, out var replacedDrop))
        {
            replacedDrop.Recreated = true;
            replacedDropBlocks = this.CaptureSingleFileTableArtifacts(tableName);
            this.DeleteSingleFileTableArtifacts(tableName);
        }

        _tables[tableName] = table;

        // Issue #969: a table created inside a transaction joins it. Without this it had no snapshot and its
        // CommitTransaction/RollbackTransaction threw "Table u is not in a transaction" — which stopped the commit,
        // left the storage transaction open, and made the later writes (which reported success) disappear on reopen.
        if (_isBatchUpdateActive)
        {
            table.BeginTransaction();
        }

        // Register table schema with the directory manager so it persists on disk
        var columnEntries = BuildColumnEntries(table);
        _tableDirectoryManager.CreateTable(table, 0, columnEntries, [], defaultValues, defaultExpressions);
        _tableDirectoryManager.Flush();

        // A table-level CHECK has no slot in the table directory, so it is catalog data in single-file mode; the same
        // entry now also carries the declared index definitions.
        PersistTableCatalog(tableName, table);

        // Issue #974 (D1): a CREATE TABLE inside an open transaction joins it — ROLLBACK removes the table again, as
        // SQLite undoes it. Outside a transaction there is nothing to undo.
        if (_isBatchUpdateActive)
        {
            var restoreBlocks = replacedDropBlocks;
            Services.DdlTransactionLog.For(this).Record(undo: () =>
            {
                this.RemoveCreatedSingleFileTable(tableName, table);
                if (restoreBlocks is not null)
                {
                    this.RestoreSingleFileTableArtifacts(tableName, restoreBlocks);
                }
            });
        }
    }

    /// <summary>
    /// Reads the bytes of a single-file table's name-keyed blocks (data, overflow, columns, indexes) before a
    /// re-creation under the same name replaces them (issue #1097). A block that does not exist is recorded as
    /// <see langword="null"/> so the rollback does not leave a block the old table never had.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>One entry per artifact suffix, in the order <see cref="SingleFileTableArtifactSuffixes"/>.</returns>
    private byte[]?[] CaptureSingleFileTableArtifacts(string tableName)
    {
        var captured = new byte[]?[SingleFileTableArtifactSuffixes.Length];
        for (int i = 0; i < SingleFileTableArtifactSuffixes.Length; i++)
        {
            var blockName = BlockNames.Table(tableName, SingleFileTableArtifactSuffixes[i]);
            if (_storageProvider.BlockExists(blockName))
            {
                captured[i] = _storageProvider.ReadBlockAsync(blockName).GetAwaiter().GetResult();
            }
        }

        return captured;
    }

    /// <summary>Puts back the blocks <see cref="CaptureSingleFileTableArtifacts"/> read (issue #1097).</summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="captured">The captured bytes, one per suffix.</param>
    private void RestoreSingleFileTableArtifacts(string tableName, byte[]?[] captured)
    {
        for (int i = 0; i < SingleFileTableArtifactSuffixes.Length; i++)
        {
            var blockName = BlockNames.Table(tableName, SingleFileTableArtifactSuffixes[i]);
            if (captured[i] is { } bytes)
            {
                _storageProvider.WriteBlockAsync(blockName, bytes).GetAwaiter().GetResult();
            }
            else if (_storageProvider.BlockExists(blockName))
            {
                _storageProvider.DeleteBlockAsync(blockName).GetAwaiter().GetResult();
            }
        }
    }

    private static readonly string[] SingleFileTableArtifactSuffixes = ["data", "overflow", "columns", "indexes"];

    /// <summary>
    /// Removes a table whose CREATE TABLE was rolled back: the catalogue entry, the table directory entry, the
    /// name-keyed blocks and the catalog record (issue #974, decision D1) — the same teardown DROP TABLE performs.
    /// </summary>
    /// <param name="tableName">The table's name.</param>
    /// <param name="table">The table object the rolled-back statement created.</param>
    private void RemoveCreatedSingleFileTable(string tableName, ITable table)
    {
        if (_tables.TryGetValue(tableName, out var current) && ReferenceEquals(current, table))
        {
            _tables.Remove(tableName);
        }

        this.DeleteSingleFileTableArtifacts(tableName);
    }

    /// <summary>
    /// Removes a table's single-file artifacts: its directory entry, its name-keyed blocks and its catalog record.
    /// </summary>
    /// <param name="tableName">The table's name.</param>
    private void DeleteSingleFileTableArtifacts(string tableName)
    {
        _tableDirectoryManager.DeleteTable(tableName);
        _tableDirectoryManager.Flush();

        // Issue #919: the table's name-keyed blocks are the table. Deleting only the directory entry and the
        // catalog left `table:<name>:data` (and the overflow, column and index blocks) in the file, so a table
        // created again under the same name read the dropped rows back. Deleted after the directory is flushed,
        // so a crash between the two cannot leave the directory pointing at a deleted block.
        foreach (var suffix in new[] { "data", "overflow", "columns", "indexes" })
        {
            var blockName = BlockNames.Table(tableName, suffix);
            if (_storageProvider.BlockExists(blockName))
            {
                _storageProvider.DeleteBlockAsync(blockName).GetAwaiter().GetResult();
            }
        }

        // The table's table-level CHECK expressions go with it; a view that referenced it stays, as in SQLite.
        _catalog.RemoveTable(tableName);
        _catalog.Save();
    }

    /// <summary>
    /// Builds the persisted column entries from the live table — the one place the single-file schema becomes
    /// directory bytes, shared by <c>CREATE TABLE</c> and every <c>ALTER TABLE</c> that rewrites the column block.
    /// </summary>
    /// <param name="table">The table whose current schema is persisted.</param>
    /// <returns>One entry per column, in ordinal order.</returns>
    /// <summary>Runs a single-file CTAS query, creates the table from its result columns and inserts its rows.</summary>
    private void ExecuteCreateTableAsSelectInternal(string tableName, string selectSql)
    {
        var rows = ExecuteQuery(selectSql);
        var columnNames = rows.Count > 0 ? [.. rows[0].Keys] : SqlParser.DeriveSelectColumnNames(selectSql);
        if (columnNames.Count == 0)
        {
            throw new InvalidOperationException($"CREATE TABLE '{tableName}' AS SELECT has no columns to create.");
        }

        var definitions = columnNames.Select(name =>
            $"{TableDdlGenerator.QuoteIdentifier(name)} {SqlParser.InferSelectColumnType(rows, name)}");
        var createSql = $"CREATE TABLE {TableDdlGenerator.QuoteIdentifier(tableName)} ({string.Join(", ", definitions)})";
        ExecuteCreateTableInternal(createSql);
        if (!_tables.TryGetValue(tableName, out var table))
        {
            throw new InvalidOperationException($"Table {tableName} was not created.");
        }

        // The generated statement is not the caller's: a CTAS table keeps no CREATE text, as in directory storage.
        table.CreateSql = null;
        _catalog.SetTableSql(tableName, null);
        _catalog.Save();

        foreach (var row in rows)
        {
            var newRow = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var columnName in columnNames)
            {
                if (row.TryGetValue(columnName, out var value))
                {
                    newRow[columnName] = value;
                }
            }

            table.Insert(newRow);
        }
    }

    private static List<ColumnDefinitionEntry> BuildColumnEntries(SingleFileTable table)
    {
        var keyColumns = table.PrimaryKeyColumnIndexes;
        var columnEntries = new List<ColumnDefinitionEntry>(table.Columns.Count);

        for (int i = 0; i < table.Columns.Count; i++)
        {
            var flags = ColumnFlags.None;
            if (keyColumns.Contains(i)) flags |= ColumnFlags.PrimaryKey;
            if (i < table.IsAuto.Count && table.IsAuto[i]) flags |= ColumnFlags.AutoIncrement;
            if (i < table.IsNotNull.Count && table.IsNotNull[i]) flags |= ColumnFlags.NotNull;

            // The CREATE parser writes Unique for a declared UNIQUE and for an inline PRIMARY KEY; the reopen path
            // separates them with the PrimaryKey flag (LoadSchemaFromProvider), so the marker is preserved here.
            if (keyColumns.Contains(i) ||
                table.UniqueConstraints.Any(uc => uc.Count == 1 && uc[0].Equals(table.Columns[i], StringComparison.OrdinalIgnoreCase)))
            {
                flags |= ColumnFlags.Unique;
            }

            var entry = new ColumnDefinitionEntry
            {
                DataType = (uint)table.ColumnTypes[i],
                Flags = (uint)flags,
                // Both tail lengths are filled in by TableDirectoryManager.StoreColumnDefinitions, which encodes the
                // declared DEFAULT and the column's CHECK/locale into the variable tail (see ColumnSchemaTailCodec).
                DefaultValueLength = 0,
                CheckLength = 0
            };

            SetColumnName(ref entry, table.Columns[i]);
            ColumnDefinitionEntry.SetCollation(
                ref entry,
                i < table.ColumnCollations.Count ? table.ColumnCollations[i] : CollationType.Binary);

            if (keyColumns.Contains(i))
            {
                ColumnDefinitionEntry.MarkKeyModelled(ref entry);
            }

            columnEntries.Add(entry);
        }

        return columnEntries;
    }

    /// <summary>
    /// Persists a single-file table's schema after an <c>ALTER TABLE</c>: the rows are flushed so the data block uses
    /// the new shape, then the column block and the directory entry are rewritten. Without this the ALTER changed the
    /// in-memory table only and a reopen lost it (issue #546 follow-up).
    /// </summary>
    /// <param name="table">The table whose altered schema is persisted.</param>
    private void PersistSingleFileSchema(SingleFileTable table)
    {
        table.Flush();
        _tableDirectoryManager.UpdateColumnDefinitions(
            table, BuildColumnEntries(table), table.DefaultValues, table.DefaultExpressions);
        _tableDirectoryManager.Flush();

        // The column checks and locale names travel in the column tail (rewritten just above) while a table-level CHECK
        // and the index definitions live in the catalog — rewriting one without the other would let an ALTER drop half
        // the constraints.
        PersistTableCatalog(table.Name, table);
    }

    /// <summary>
    /// Reads a column definition's declared collation (`… COLLATE NOCASE`) for the single-file DDL. Only the
    /// names SharpCoreDB defines are recognised; anything else — including an absent clause — is BINARY, which
    /// is also what a file written before the collation was persisted decodes to.
    /// </summary>
    /// <param name="upperColumnDefinition">The column definition, upper-cased.</param>
    /// <returns>The declared collation.</returns>
    /// <summary>
    /// Characters that end a collation name in a column definition, as a static <see cref="SearchValues{T}"/>
    /// (audit #9, 2026-12-16): the collection expression it replaces allocated a fresh <c>char[6]</c> per
    /// column definition, and the scan now reads the definition as a span without slicing it into strings.
    /// </summary>
    private static readonly SearchValues<char> CollationNameStopChars = SearchValues.Create(" \n\r\t,)".AsSpan());

    /// <summary>Whether a column definition's second word starts a constraint, so the column has no declared type.</summary>
    private static bool IsColumnConstraintWord(string word) =>
        ColumnConstraintWords.Contains(word);

    /// <summary>The words that start a column constraint.</summary>
    private static readonly System.Collections.Frozen.FrozenSet<string> ColumnConstraintWords = System.Collections.Frozen.FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "PRIMARY", "NOT", "NULL", "DEFAULT", UniqueKeyword, "CHECK", "REFERENCES", "COLLATE", "CONSTRAINT", "GENERATED", "AS");

    /// <summary>The UNIQUE keyword, a constraint word of a column definition.</summary>
    private const string UniqueKeyword = "UNIQUE";

    private static CollationType ParseDeclaredCollation(string upperColumnDefinition)
    {
        int at = upperColumnDefinition.IndexOf("COLLATE", StringComparison.Ordinal);
        if (at < 0)
        {
            return CollationType.Binary;
        }

        var rest = upperColumnDefinition.AsSpan(at + "COLLATE".Length).TrimStart();
        int end = rest.IndexOfAny(CollationNameStopChars);
        var name = (end < 0 ? rest : rest[..end]).Trim();

        if (name.SequenceEqual("NOCASE"))
        {
            return CollationType.NoCase;
        }

        if (name.SequenceEqual("RTRIM"))
        {
            return CollationType.RTrim;
        }

        return CollationType.Binary;
    }

    /// <summary>
    /// Splits a SQL column definition string by commas, respecting quoted strings, brackets, and parentheses.
    /// Handles DEFAULT values containing commas inside string literals correctly.
    /// </summary>
    private static List<string> SplitColumnDefinitions(string definitions)
    {
        var items = new List<string>();
        var current = new System.Text.StringBuilder();
        int depth = 0;
        bool inSingleQuotes = false;
        bool inDoubleQuotes = false;
        bool inBrackets = false;
        bool inBackticks = false;

        for (int i = 0; i < definitions.Length; i++)
        {
            char c = definitions[i];

            if (c == '\'' && !inDoubleQuotes && !inBrackets && !inBackticks)
            {
                // Handle escaped single quote ''
                if (inSingleQuotes && i + 1 < definitions.Length && definitions[i + 1] == '\'')
                {
                    current.Append(c);
                    current.Append(definitions[++i]);
                    continue;
                }
                inSingleQuotes = !inSingleQuotes;
                current.Append(c);
                continue;
            }

            if (c == '"' && !inSingleQuotes && !inBrackets && !inBackticks)
            {
                inDoubleQuotes = !inDoubleQuotes;
                current.Append(c);
                continue;
            }

            if (c == '[' && !inSingleQuotes && !inDoubleQuotes && !inBackticks)
            {
                inBrackets = true;
                current.Append(c);
                continue;
            }

            if (c == ']' && inBrackets)
            {
                inBrackets = false;
                current.Append(c);
                continue;
            }

            if (c == '`' && !inSingleQuotes && !inDoubleQuotes && !inBrackets)
            {
                inBackticks = !inBackticks;
                current.Append(c);
                continue;
            }

            if (!inSingleQuotes && !inDoubleQuotes && !inBrackets && !inBackticks)
            {
                if (c == '(') depth++;
                else if (c == ')') depth--;
                else if (c == ',' && depth == 0)
                {
                    var item = current.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(item)) items.Add(item);
                    current.Clear();
                    continue;
                }
            }

            current.Append(c);
        }

        var last = current.ToString().Trim();
        if (!string.IsNullOrWhiteSpace(last)) items.Add(last);
        return items;
    }

    private static unsafe void SetColumnName(ref ColumnDefinitionEntry entry, string name)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var length = Math.Min(nameBytes.Length, ColumnDefinitionEntry.MAX_COLUMN_NAME_LENGTH);
        fixed (byte* ptr = entry.ColumnName)
        {
            var span = new Span<byte>(ptr, ColumnDefinitionEntry.MAX_COLUMN_NAME_LENGTH + 1);
            span.Clear();
            nameBytes.AsSpan(0, length).CopyTo(span);
        }
    }

    private void ExecuteDMLInternal(string sql, Dictionary<string, object?>? parameters)
    {
        var parser = GetSqlParser();
        if (parameters is { Count: > 0 })
            parser.Execute(sql, parameters);
        else
            parser.Execute(sql);

        // A `NEXT VALUE FOR` advanced a sequence: its position is catalog state, and this layout only writes the catalog
        // block on demand — persist it now, or a reopen restarts the sequence from its declared START WITH.
        if (parser.ConsumeSequenceChange())
        {
            PersistCatalog();
        }
    }

    /// <summary>
    /// Executes the catalog DDL single-file storage keeps outside the table directory — <c>CREATE [MATERIALIZED]
    /// VIEW</c>, <c>DROP VIEW</c>, <c>CREATE PROCEDURE</c>, <c>DROP PROCEDURE</c>, <c>CREATE TRIGGER</c> and
    /// <c>DROP TRIGGER</c> — and persists the registries immediately, so a second handle on the same file sees the
    /// object. Triggers used to be silently ignored on this path (<c>return;</c> before the parser saw them), so
    /// single-file storage had them neither in the catalogue nor at DML time (issue #785).
    /// </summary>
    /// <param name="trimmedSql">The trimmed statement, for case-insensitive prefix matching.</param>
    /// <param name="sql">The statement as written.</param>
    /// <returns><see langword="true"/> when the statement was a catalog statement and has been executed.</returns>
    private bool ExecuteCatalogDdl(ReadOnlySpan<char> trimmedSql, string sql)
    {
        var isView = trimmedSql.StartsWith("CREATE VIEW", StringComparison.OrdinalIgnoreCase)
            || trimmedSql.StartsWith("CREATE MATERIALIZED", StringComparison.OrdinalIgnoreCase)
            || trimmedSql.StartsWith("DROP VIEW", StringComparison.OrdinalIgnoreCase);
        var isProcedure = trimmedSql.StartsWith("CREATE PROCEDURE", StringComparison.OrdinalIgnoreCase)
            || trimmedSql.StartsWith("DROP PROCEDURE", StringComparison.OrdinalIgnoreCase);
        var isTrigger = trimmedSql.StartsWith("CREATE TRIGGER", StringComparison.OrdinalIgnoreCase)
            || trimmedSql.StartsWith("DROP TRIGGER", StringComparison.OrdinalIgnoreCase);

        // A vector index is a catalog object too: the parser registers the definition on the table, and the catalog
        // block is what makes it survive this handle (single-file storage has no table-directory slot for it).
        var isVectorIndex = trimmedSql.StartsWith("CREATE VECTOR", StringComparison.OrdinalIgnoreCase)
            || trimmedSql.StartsWith("DROP VECTOR", StringComparison.OrdinalIgnoreCase);

        // A sequence is a parser-registry object like a view: persisted to the catalog block straight after the
        // statement, so a reopened handle sees it and its current value.
        var isSequence = trimmedSql.StartsWith("CREATE SEQUENCE", StringComparison.OrdinalIgnoreCase)
            || trimmedSql.StartsWith("DROP SEQUENCE", StringComparison.OrdinalIgnoreCase);

        // A schema is the same kind of catalog object: persisted right after the statement so a reopened handle
        // lists it in information_schema.schemata.
        var isSchema = trimmedSql.StartsWith("CREATE SCHEMA", StringComparison.OrdinalIgnoreCase)
            || trimmedSql.StartsWith("DROP SCHEMA", StringComparison.OrdinalIgnoreCase);

        if (!isView && !isProcedure && !isTrigger && !isVectorIndex && !isSequence && !isSchema)
        {
            return false;
        }

        // DROP SCHEMA … CASCADE drops the schema's tables first: the parser's DROP TABLE deletes a directory-mode
        // data file, while a single-file table lives inside the database file — it must go through this layout's
        // own drop path, or the cascade would try to delete the .scdb file itself.
        // A schema only its tables implied (CREATE TABLE s.x without CREATE SCHEMA s, issue #874) is gone with them:
        // the parser has nothing left to drop and would report it missing.
        bool droppedImpliedSchema = isSchema && trimmedSql.StartsWith("DROP SCHEMA", StringComparison.OrdinalIgnoreCase)
            && DropSingleFileSchemaTables(sql);

        // Issue #974 follow-up (D1): a view statement inside an open transaction joins it. The parser owns the view
        // registry but its DDL hook keys on the directory layout's database, so the single-file layout records the
        // undo here: the view the statement replaced (or null) comes back and the catalog block is rewritten.
        string? viewDdlName = isView && _isBatchUpdateActive ? TryReadViewDdlName(sql) : null;
        ViewDefinition? previousView = viewDdlName is null ? null : GetSqlParser().TryGetView(viewDdlName);

        if (!droppedImpliedSchema)
        {
            ExecuteDMLInternal(sql, null);
        }

        if (isVectorIndex)
        {
            PersistAllTableCatalogs();
        }
        else
        {
            PersistCatalog();
        }

        if (viewDdlName is not null)
        {
            var restoredView = previousView;
            var viewNameForUndo = viewDdlName;
            Services.DdlTransactionLog.For(this).Record(undo: () =>
            {
                var undoParser = GetSqlParser();
                if (restoredView is null)
                {
                    undoParser.RemoveViewForUndo(viewNameForUndo);
                }
                else
                {
                    undoParser.RegisterPersistedView(
                        restoredView.Name, restoredView.SelectQuery, restoredView.IsMaterialized,
                        restoredView.Columns, restoredView.WithCheckOption);
                }

                PersistCatalog();
            });
        }

        return true;
    }

    /// <summary>
    /// Reads the view name of a <c>CREATE [MATERIALIZED] VIEW [IF NOT EXISTS] name</c> or <c>DROP VIEW [IF EXISTS]
    /// name</c> statement (issue #974 follow-up: the undo of a view DDL needs the name of the view).
    /// </summary>
    /// <param name="sql">The statement as written.</param>
    /// <returns>The unquoted view name, or <see langword="null"/> when the statement is not one of the two.</returns>
    private static string? TryReadViewDdlName(string sql)
    {
        var tokens = Services.SqlStatementTokenizer.Tokenize(sql);
        int index = 0;
        if (tokens.Count == 0)
        {
            return null;
        }

        bool isCreate = tokens[index].Equals("CREATE", StringComparison.OrdinalIgnoreCase);
        if (!isCreate && !tokens[index].Equals("DROP", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        index++;
        if (isCreate && index < tokens.Count && tokens[index].Equals("MATERIALIZED", StringComparison.OrdinalIgnoreCase))
        {
            index++;
        }

        if (index >= tokens.Count || !tokens[index].Equals("VIEW", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        index++;
        if (index + 1 < tokens.Count && tokens[index].Equals("IF", StringComparison.OrdinalIgnoreCase))
        {
            index += 2; // IF [NOT] EXISTS
        }

        return index < tokens.Count ? tokens[index].Trim('"', '`', '[', ']') : null;
    }

    /// <summary>
    /// Drops the single-file tables under the schema named by a <c>DROP SCHEMA … CASCADE</c> statement, before the
    /// parser removes the schema itself (see <see cref="ExecuteCatalogDdl"/>).
    /// </summary>
    /// <param name="sql">The DROP SCHEMA statement as written.</param>
    /// <returns>
    /// <see langword="true"/> when the schema existed only through the tables just dropped (it was never created with
    /// <c>CREATE SCHEMA</c>), so nothing is left for the parser to drop.
    /// </returns>
    private bool DropSingleFileSchemaTables(string sql)
    {
        var tokens = Services.SqlStatementTokenizer.Tokenize(sql);
        int index = 2;
        if (index + 1 < tokens.Count && tokens[index].Equals("IF", StringComparison.OrdinalIgnoreCase)
            && tokens[index + 1].Equals("EXISTS", StringComparison.OrdinalIgnoreCase))
        {
            index += 2;
        }

        if (index >= tokens.Count ||
            !tokens.Exists(static token => token.Equals("CASCADE", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var schema = tokens[index].Trim('"', '`', '[', ']');
        List<string> tableNames = [.. _tables.Keys.Where(key =>
            key.StartsWith(schema + ".", StringComparison.OrdinalIgnoreCase))];
        bool created = GetSqlParser().GetRegisteredSchemas().Contains(schema, StringComparer.OrdinalIgnoreCase);
        foreach (var tableName in tableNames)
        {
            ExecuteDropTableInternal($"DROP TABLE {tableName}");
        }

        return tableNames.Count > 0 && !created;
    }

    /// <summary>
    /// Rewrites every table's catalog entries — table-level CHECK expressions and declared index definitions — and
    /// flushes the block. Used by the DDL a parser handles without naming its table here (vector index create/drop), so
    /// the catalogue cannot silently miss a change.
    /// </summary>
    private void PersistAllTableCatalogs()
    {
        foreach (var (tableName, table) in _tables)
        {
            _catalog.SetTableChecks(tableName, table.TableCheckConstraints);
            _catalog.SetTableGeneratedColumns(tableName, GetGeneratedColumnExpressions(table));
            _catalog.SetTableColumnGenerationKinds(tableName, table.ColumnGenerationKinds);
            _catalog.SetTableIndexes(tableName, table.RegisteredIndexDefinitions);
        }

        _catalog.Save();
    }

    /// <summary>
    /// Gets the computed-column expressions of a live table, whichever table implementation it is, for the catalog block.
    /// </summary>
    /// <param name="table">The live table.</param>
    /// <returns>The per-column expressions (null = plain column).</returns>
    private static IReadOnlyList<string?> GetGeneratedColumnExpressions(ITable table) => table switch
    {
        SingleFileTable singleFileTable => singleFileTable.GeneratedColumnExpressions,
        SharpCoreDB.DataStructures.Table directoryTable => directoryTable.GeneratedColumnExpressions,
        _ => [],
    };

    /// <summary>
    /// Gets the stored procedures this database holds, for the logical copy (<see cref="LogicalDatabaseCopy"/>) — the
    /// metadata contract exposes views but not procedure bodies.
    /// </summary>
    /// <returns>The procedure definitions, in name order.</returns>
    internal IReadOnlyList<Services.StoredProcedureDefinition> GetRegisteredProcedureDefinitions() =>
        GetSqlParser().GetRegisteredProcedures();

    /// <summary>
    /// Writes the parser's view and procedure registries to the catalog block.
    /// </summary>
    /// <remarks>
    /// The parser's registries are authoritative whenever a parser exists (it is the only thing that can change them),
    /// so a capture cannot drop an object this handle did not touch. The table-level CHECK section is left untouched —
    /// it is maintained by the table DDL paths.
    /// </remarks>
    /// <summary>
    /// Issue #974 follow-up (D1): rewrites the catalog block after a rolled-back view DDL restored the parser's
    /// registry, so the next handle reads the undone state.
    /// </summary>
    internal void PersistCatalogForDdlUndo() => PersistCatalog();

    private void PersistCatalog()
    {
        if (_sqlParser is null)
        {
            return;
        }

        var captured = CatalogSnapshot.Capture(_sqlParser, null);
        _catalog.SetViews(captured.Views ?? []);
        _catalog.SetProcedures(captured.Procedures ?? []);
        _catalog.SetTriggers(captured.Triggers ?? []);
        _catalog.SetSequences(captured.Sequences ?? []);
        _catalog.SetSchemas(captured.Schemas ?? []);
        _catalog.Save();
    }
    private void ExecuteDropTableInternal(string sql)
    {
        // Support both quoted and unquoted table names: DROP TABLE IF EXISTS "users_tracking", "my table"
        var regex = new Regex(
            @"DROP\s+TABLE\s+(?:IF\s+EXISTS\s+)?(" + SingleFileQualifiedNamePattern + ")",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

        var match = regex.Match(sql);
        if (!match.Success)
        {
            // IF EXISTS means we should not throw
            if (sql.Contains("IF EXISTS", StringComparison.OrdinalIgnoreCase))
                return;
            throw new InvalidOperationException($"Invalid DROP TABLE syntax: {sql}");
        }

        var tableName = UnquoteSingleFileIdentifier(match.Groups[1].Value);

        if (_tables.TryGetValue(tableName, out var table))
        {
            // A table another table's foreign key references is not dropped, as directory storage answers; without this
            // check single-file storage dropped it and left the child's key pointing at a table that no longer exists.
            foreach (var (otherName, other) in _tables)
            {
                if (otherName.Equals(tableName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var reference = other.ForeignKeys.FirstOrDefault(
                    fk => fk.ReferencedTable.Equals(tableName, StringComparison.OrdinalIgnoreCase));
                if (reference is not null)
                {
                    throw new InvalidOperationException(
                        $"Cannot drop table '{tableName}' because it is referenced by foreign key in table '{otherName}' " +
                        $"(column '{string.Join(", ", reference.KeyColumns)}')");
                }
            }

            // Issue #974 (D1): a DROP TABLE inside an open transaction joins it. The table leaves the catalogue now
            // (every later statement of the transaction sees it gone, as SQLite does), while its data, directory entry
            // and catalog record stay until COMMIT: a ROLLBACK puts the table back, a COMMIT removes them.
            if (_isBatchUpdateActive)
            {
                _tables.Remove(tableName);

                // Issue #1097: remember the dropped table's directory and catalog entries: a CREATE of the same
                // name in this transaction replaces them, and ROLLBACK has to put them back.
                var droppedState = new DroppedSingleFileTable
                {
                    Table = table,
                    DirectoryEntry = _tableDirectoryManager.GetTableMetadata(tableName),
                    CatalogEntry = _catalog.CaptureTableEntry(tableName),
                };
                _transactionDroppedTables[tableName] = droppedState;

                Services.DdlTransactionLog.For(this).Record(
                    undo: () =>
                    {
                        _tables[tableName] = table;
                        if (droppedState.Recreated)
                        {
                            if (droppedState.DirectoryEntry is { } directoryEntry)
                            {
                                _tableDirectoryManager.RestoreTableMetadata(tableName, directoryEntry);
                            }

                            if (droppedState.CatalogEntry is { } catalogEntry)
                            {
                                _catalog.RestoreTableEntry(tableName, catalogEntry);
                            }

                            // In-process rollback restores what the undo actions write — persist the restored entries.
                            _tableDirectoryManager.Flush();
                            _catalog.Save();
                        }
                    },
                    commit: () =>
                    {
                        // Issue #1097: when the transaction re-created a table under the same name, the artifacts
                        // belong to the new table now — deleting them here deleted the re-created table.
                        if (droppedState.Recreated)
                        {
                            return;
                        }

                        this.DeleteSingleFileTableArtifacts(tableName);
                    });
                return;
            }

            if (table is SingleFileTable sft)
            {
                sft.FlushCache(); // Ensure pending data is flushed before removal
            }
            _tables.Remove(tableName);
            this.DeleteSingleFileTableArtifacts(tableName);
        }
    }

    /// <summary>
    /// Executes <c>CREATE JSON INDEX [IF NOT EXISTS] name ON table(column) FOR ('$.path')</c> on single-file storage
    /// (issue #957). The statement is read by the same reader the directory parser uses
    /// (<see cref="SqlParser.ParseCreateJsonIndex"/>), so both layouts accept and refuse the same statements; the
    /// declaration is recorded and the catalog block rewritten, so the next handle reports it.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    private void ExecuteCreateJsonIndexInternal(string sql)
    {
        var (indexName, tableName, columnName, path, ifNotExists) = SqlParser.ParseCreateJsonIndex(sql);
        if (!_tables.TryGetValue(tableName, out var table))
        {
            throw new InvalidOperationException($"Table {tableName} does not exist");
        }

        if (!table.Columns.Contains(columnName, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Column '{columnName}' does not exist in table '{tableName}'");
        }

        if (ifNotExists && table.RegisteredIndexDefinitions.Any(existing =>
            existing.Name is { } declared && declared.Equals(indexName, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var previousDefinition = table.RegisteredIndexDefinitions.FirstOrDefault(
            existing => string.Equals(existing.Name, indexName, StringComparison.OrdinalIgnoreCase));

        table.RegisterIndexDefinition(new PersistedIndexDto
        {
            Name = indexName,
            Columns = [columnName],
            Kind = PersistedIndexDto.JsonKind,
            Path = path,
            IsUnique = false,
            Sql = sql,
        });

        PersistTableCatalog(tableName, table);

        // Issue #974 follow-up (D1): a CREATE JSON INDEX inside an open transaction joins it — ROLLBACK drops the
        // declaration again (or puts back the one it replaced) and rewrites the catalog entry.
        if (_isBatchUpdateActive)
        {
            Services.DdlTransactionLog.For(this).Record(undo: () =>
            {
                table.RemoveIndexDefinition(indexName);
                if (previousDefinition is not null)
                {
                    table.RegisterIndexDefinition(previousDefinition);
                }

                PersistTableCatalog(tableName, table);
            });
        }
    }

    private void ExecuteCreateIndexInternal(string sql)
    {
        // SQL Server spells the index kind between UNIQUE and INDEX (CREATE [UNIQUE] [NON]CLUSTERED INDEX, issue #931):
        // a CLUSTERED index is refused with the message the parser gives too, and NONCLUSTERED is accepted.
        if (Regex.IsMatch(sql, @"CREATE\s+(?:UNIQUE\s+)?CLUSTERED\s+INDEX\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
        {
            throw new InvalidOperationException(CreateIndexInclude.ClusteredNotSupported);
        }

        // CREATE [UNIQUE] [NONCLUSTERED] INDEX [IF NOT EXISTS] indexName ON tableName (columns); names may be quoted,
        // spaces included. The clauses after the column list (USING, INCLUDE) are read by CreateIndexInclude, like the
        // parser path does.
        var m = Regex.Match(sql,
            @"CREATE\s+(?:UNIQUE\s+)?(?:NONCLUSTERED\s+)?INDEX\s+(?:IF\s+NOT\s+EXISTS\s+)?(" + SingleFileIdentifierPattern + @")\s+ON\s+(" + SingleFileQualifiedIdentifierPattern + @")(?:\s+USING\s+(" + SingleFileIdentifierPattern + @"))?\s*\(([^)]+)\)",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (!m.Success) return;

        var indexName = UnquoteSingleFileIdentifier(m.Groups[1].Value);
        var tableName = UnquoteSingleFileTableName(m.Groups[2].Value);

        // The character right after the closing parenthesis of the key column list: the start of the trailing clauses.
        var afterColumns = m.Groups[4].Index + m.Groups[4].Length + 1;
        var tail = CreateIndexInclude.ReadTrailingClauses(
            sql.AsSpan(), afterColumns, m.Groups[3].Success, indexName);

        var methodText = m.Groups[3].Success ? UnquoteSingleFileIdentifier(m.Groups[3].Value) : tail.Method;
        var kind = methodText is null ? PersistedIndexDto.HashKind : CreateIndexMethod.ToKind(methodText);
        var unique = Regex.IsMatch(sql, @"CREATE\s+UNIQUE\s+(?:NONCLUSTERED\s+)?INDEX", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

        if (!_tables.TryGetValue(tableName, out var table))
        {
            // SQLite refuses to index a table that is not there; recording the name anyway is how this path used to
            // describe an index over nothing.
            throw new InvalidOperationException($"Table '{tableName}' does not exist");
        }

        // Every column of the index, not just the first: a composite index is what makes a composite UNIQUE index
        // enforceable, and recording only `a` for `ON t(a, b)` described a different index than the one declared.
        var columns = m.Groups[4].Value
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(static column => SqlIdentifierScanner.IdentifierText(column.Trim().AsSpan().Trim('\'')))
            .Where(static column => column.Length > 0)
            .ToList();

        if (columns.Count == 0)
        {
            return;
        }

        if (unique && table is SingleFileTable singleFileTable)
        {
            // Single-file storage has no index objects, so the table itself enforces a unique column list. That is only
            // honest if it holds for the rows already there — SQLite refuses the same way, and a constraint the data
            // already violates is exactly the silent lie this storage used to tell. Issue #936: a filtered UNIQUE index
            // only constrains the rows its predicate selects, so only those rows are compared.
            singleFileTable.VerifyUniqueIndexCanBeCreated(columns, tail.Filter);
        }

        CreateIndexInclude.Validate(table, tableName, indexName, columns, tail.IncludedColumns);

        // Issue #934: DROP_EXISTING = ON removes the declared definition first, so a re-run of a script really recreates
        // the index instead of only replacing the record.
        var previousDefinition = table.RegisteredIndexDefinitions.FirstOrDefault(
            existing => string.Equals(existing.Name, indexName, StringComparison.OrdinalIgnoreCase));
        if (tail.DropExisting)
        {
            table.RemoveIndexDefinition(indexName);
        }

        table.RegisterIndexDefinition(new PersistedIndexDto
        {
            Name = indexName,
            Columns = columns,
            Kind = kind,
            IsUnique = unique,
            IncludedColumns = tail.IncludedColumns.Count > 0 ? tail.IncludedColumns : null,
            Filter = tail.Filter,
            Sql = sql,
        });

        PersistTableCatalog(tableName, table);

        // Issue #974 follow-up (D1): a CREATE INDEX inside an open transaction joins it — ROLLBACK drops the index
        // again (or puts back the declaration it replaced) and rewrites the catalog entry.
        if (_isBatchUpdateActive)
        {
            Services.DdlTransactionLog.For(this).Record(undo: () =>
            {
                table.RemoveIndexDefinition(indexName);
                if (previousDefinition is not null)
                {
                    table.RegisterIndexDefinition(previousDefinition);
                }

                PersistTableCatalog(tableName, table);
            });
        }
    }

    private void ExecuteDropIndexInternal(string sql)
    {
        // DROP INDEX [IF EXISTS] indexName [ON tableName] — quoted or bare, a quoted name may hold spaces. The ON table
        // is T-SQL's spelling (issue #934): it is validated so a wrong table name cannot drop an index that lives on
        // another table (IndexMaintenanceSql, the same reader the parser path uses).
        var m = Regex.Match(sql,
            @"DROP\s+INDEX\s+(?:IF\s+EXISTS\s+)?(" + SingleFileIdentifierPattern + @")(?:\s+ON\s+(" + SingleFileQualifiedIdentifierPattern + @"))?",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (!m.Success)
        {
            return;
        }

        var indexName = UnquoteSingleFileIdentifier(m.Groups[1].Value);
        var ifExists = sql.Contains("IF EXISTS", StringComparison.OrdinalIgnoreCase);

        if (m.Groups[2].Success &&
            Services.DialectContext.Effective(_options.DatabaseConfig?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.TSql)
        {
            var onTable = UnquoteSingleFileTableName(m.Groups[2].Value);
            if (!_tables.TryGetValue(onTable, out var owner))
            {
                throw IndexMaintenanceSql.MissingTable(onTable);
            }

            var droppedOnTable = owner.RegisteredIndexDefinitions.FirstOrDefault(
                existing => string.Equals(existing.Name, indexName, StringComparison.OrdinalIgnoreCase));
            if (!owner.RemoveIndexDefinition(indexName))
            {
                if (!ifExists)
                {
                    throw IndexMaintenanceSql.MissingIndexOnTable(indexName, onTable);
                }

                return;
            }

            PersistTableCatalog(onTable, owner);

            // Issue #974 follow-up (D1): a DROP INDEX inside an open transaction joins it — ROLLBACK puts the
            // declaration back and rewrites the catalog entry.
            if (_isBatchUpdateActive && droppedOnTable is not null)
            {
                var restore = droppedOnTable;
                Services.DdlTransactionLog.For(this).Record(undo: () =>
                {
                    owner.RegisterIndexDefinition(restore);
                    PersistTableCatalog(onTable, owner);
                });
            }

            return;
        }

        foreach (var (tableName, table) in _tables)
        {
            var droppedOnTable = table.RegisteredIndexDefinitions.FirstOrDefault(
                existing => string.Equals(existing.Name, indexName, StringComparison.OrdinalIgnoreCase));
            if (!table.RemoveIndexDefinition(indexName))
            {
                continue;
            }

            PersistTableCatalog(tableName, table);

            // Issue #974 follow-up (D1): a DROP INDEX inside an open transaction joins it — ROLLBACK puts the
            // declaration back and rewrites the catalog entry.
            if (_isBatchUpdateActive && droppedOnTable is not null)
            {
                var restore = droppedOnTable;
                Services.DdlTransactionLog.For(this).Record(undo: () =>
                {
                    table.RegisterIndexDefinition(restore);
                    PersistTableCatalog(tableName, table);
                });
            }

            return;
        }

        if (!ifExists)
        {
            throw new InvalidOperationException($"{indexName} is not a table index.");
        }
    }

    /// <summary>
    /// Executes <c>ALTER INDEX { ix | ALL } ON table { REBUILD | REORGANIZE | DISABLE | REENABLE | SET }</c> (issue
    /// #934) — the single-file half of <see cref="IndexMaintenanceSql.ApplyAlterIndex"/>.
    /// </summary>
    private void ExecuteAlterIndexInternal(string sql) =>
        IndexMaintenanceSql.ApplyAlterIndex(sql, name => _tables.TryGetValue(name, out var table) ? table : null);

    /// <summary>
    /// Writes a table's catalog entries — its table-level CHECK expressions and its declared index definitions — so a
    /// second handle sees the same schema, in the same way for every DDL that changes either.
    /// </summary>
    /// <param name="tableName">The table whose entries changed.</param>
    /// <param name="table">The live table.</param>
    private void PersistTableCatalog(string tableName, ITable table)
    {
        _catalog.SetTableChecks(tableName, table.TableCheckConstraints);
        _catalog.SetTableCheckNames(tableName, TableConstraintAlterations.TryGetCheckNames(table) ?? []);
        _catalog.SetTableConstraintNames(tableName, DeclaredConstraintNames.TryGet(table) ?? new Dictionary<string, string>());
        _catalog.SetTableGeneratedColumns(tableName, GetGeneratedColumnExpressions(table));
        _catalog.SetTableColumnGenerationKinds(tableName, table.ColumnGenerationKinds);
        _catalog.SetTableIndexes(tableName, table.RegisteredIndexDefinitions);
        _catalog.SetTableUniques(tableName, table.UniqueConstraints);
        _catalog.SetTableSql(tableName, table.CreateSql);
        _catalog.SetTableForeignKeys(tableName, table.ForeignKeys);
        if (table is SingleFileTable singleFileTable)
        {
            _catalog.SetTableIdentity(tableName, singleFileTable.AutoIncrementSeeds, singleFileTable.AutoIncrementSteps);
        }

        _catalog.Save();
    }

    private void ExecuteAlterTableInternal(string sql)
    {
        // The table's stored CREATE TABLE text follows the statement, as SQLite's sqlite_schema.sql does. It is read
        // before the statement runs: RENAME TO registers the table under its new name as another object.
        var names = SqliteSchemaText.AlteredTableNames(sql);
        var createSql = names is { } before && _tables.TryGetValue(before.Before, out var original) ? original.CreateSql : null;

        ExecuteAlterTableStatement(sql);

        if (names is { } after && _tables.TryGetValue(after.After, out var altered))
        {
            altered.CreateSql = SqliteSchemaText.ApplyAlter(SqliteSchemaText.AlterBase(createSql, altered.CreateSql), sql);
            _catalog.SetTableSql(after.After, altered.CreateSql);
            _catalog.Save();
        }
    }

    private void ExecuteAlterTableStatement(string sql)
    {
        // Every pattern takes a schema-qualified table name (`sales.orders`) as well as a bare one: with the bare
        // identifier pattern alone, no branch matched a qualified name and the ALTER was silently ignored (issue #874).
        // ALTER TABLE tableName RENAME TO newName — table and column names are identifiers, quoted or bare.
        var renameTo = Regex.Match(sql,
            SingleFileAlterTablePrefix + @"\s+RENAME\s+TO\s+(" + SingleFileQualifiedNamePattern + ")",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (renameTo.Success)
        {
            var oldName = UnquoteSingleFileIdentifier(renameTo.Groups[1].Value);
            // An unqualified target stays in the table's schema, as PostgreSQL renames (issue #874).
            var newName = DataStructures.QualifiedName.RenameTarget(oldName, UnquoteSingleFileIdentifier(renameTo.Groups[2].Value));
            if (_tables.TryGetValue(oldName, out var tblToRename))
            {
                if (tblToRename is SingleFileTable singleFileTable)
                {
                    // A rename persists: the blocks are name-keyed, so they move with the table and the old name's
                    // blocks are removed (issue #546 follow-up: this used to change the in-memory dictionary only).
                    RenameSingleFileTable(oldName, newName, singleFileTable);
                }
                else
                {
                    _tables.Remove(oldName);
                    tblToRename.Name = newName;
                    _tables[newName] = tblToRename;
                }

                // The children's foreign keys follow the parent to its new name, and are saved with their tables.
                foreach (var child in ForeignKeyRenames.TableRenamed(_tables.Values, oldName, newName))
                {
                    PersistTableCatalog(child.Name, child);
                }
            }
            return;
        }

        // ALTER TABLE tableName RENAME COLUMN oldCol TO newCol
        var renameCol = Regex.Match(sql,
            SingleFileAlterTablePrefix + @"\s+RENAME\s+COLUMN\s+(" + SingleFileIdentifierPattern + @")\s+TO\s+(" + SingleFileIdentifierPattern + ")",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (renameCol.Success)
        {
            var tableName = UnquoteSingleFileIdentifier(renameCol.Groups[1].Value);
            var oldCol = UnquoteSingleFileIdentifier(renameCol.Groups[2].Value);
            var newCol = UnquoteSingleFileIdentifier(renameCol.Groups[3].Value);
            if (_tables.TryGetValue(tableName, out var tbl))
            {
                tbl.RenameColumn(oldCol, newCol);
                DeclaredConstraintNames.Synchronize(tbl, oldCol, newCol);
                if (tbl is SingleFileTable singleFile)
                {
                    PersistSingleFileSchema(singleFile);
                }

                // The table's own foreign keys and the keys that reference the column follow it, saved with their tables.
                foreach (var changed in ForeignKeyRenames.ColumnRenamed(_tables.Values, tbl, tableName, oldCol, newCol))
                {
                    PersistTableCatalog(changed.Name, changed);
                }
            }
            return;
        }

        // ALTER TABLE tableName ALTER [COLUMN] colName SET DEFAULT <value> | DROP DEFAULT
        var alterDefault = Regex.Match(sql,
            SingleFileAlterTablePrefix + @"\s+ALTER\s+(?:COLUMN\s+)?(" + SingleFileIdentifierPattern + @")\s+(?:(?:SET\s+DEFAULT(?<value>[^;]+))|(?:DROP\s+DEFAULT))\s*;?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
        if (alterDefault.Success)
        {
            var tableName = UnquoteSingleFileIdentifier(alterDefault.Groups[1].Value);
            var colName = UnquoteSingleFileIdentifier(alterDefault.Groups[2].Value);
            if (!_tables.TryGetValue(tableName, out var defaultTable))
            {
                throw new InvalidOperationException($"Table {tableName} does not exist");
            }

            var defaultText = alterDefault.Groups["value"].Success ? alterDefault.Groups["value"].Value.Trim() : null;
            SqlDefaultClause.ApplyColumnDefault(defaultTable, tableName, colName, defaultText);
            if (defaultTable is SingleFileTable singleFileDefaults)
            {
                PersistSingleFileSchema(singleFileDefaults);
            }

            return;
        }

        // ALTER TABLE tableName ADD [CONSTRAINT name] UNIQUE (…) | PRIMARY KEY (…) | FOREIGN KEY (…) REFERENCES p [(…)] …
        // — read by the reader the directory parser shares, so both layouts accept and refuse the same statements.
        var addKey = Regex.Match(sql,
            SingleFileAlterTablePrefix + @"\s+ADD\s+(?<definition>.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
        if (addKey.Success && TableKeyAlterations.TryRead(addKey.Groups["definition"].Value, out var addedKey))
        {
            var tableName = UnquoteSingleFileIdentifier(addKey.Groups[1].Value);
            if (!_tables.TryGetValue(tableName, out var keyTable))
            {
                throw new InvalidOperationException($"Table {tableName} does not exist");
            }

            TableKeyAlterations.Add(_tables, keyTable, tableName, addedKey!);
            if (keyTable is SingleFileTable singleFileKey)
            {
                PersistSingleFileSchema(singleFileKey);
            }

            return;
        }

        // ALTER TABLE tableName ADD [CONSTRAINT name] CHECK (expr)
        var addConstraint = Regex.Match(sql,
            SingleFileAlterTablePrefix + @"\s+ADD\s+(?:CONSTRAINT\s+(?<name>" + SingleFileIdentifierPattern + @")\s+)?CHECK\s*(?<clause>\(.*\))\s*;?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
        if (addConstraint.Success)
        {
            var tableName = UnquoteSingleFileIdentifier(addConstraint.Groups[1].Value);
            if (!_tables.TryGetValue(tableName, out var constraintTable))
            {
                throw new InvalidOperationException($"Table {tableName} does not exist");
            }

            var expression = SqlCheckClause.TryRead("CHECK " + addConstraint.Groups["clause"].Value)
                ?? throw new InvalidOperationException($"Unsupported ALTER TABLE operation: {sql}");
            var declaredName = addConstraint.Groups["name"].Success
                ? UnquoteSingleFileIdentifier(addConstraint.Groups["name"].Value)
                : null;

            TableConstraintAlterations.AddCheckConstraint(constraintTable, tableName, declaredName, expression);
            if (constraintTable is SingleFileTable singleFileConstraint)
            {
                PersistSingleFileSchema(singleFileConstraint);
            }

            return;
        }

        // ALTER TABLE tableName ADD [COLUMN] colName TYPE ... [constraints]. Without COLUMN, a definition opening with a
        // table-constraint word (`ADD CONSTRAINT uq UNIQUE (c)`, `ADD PRIMARY KEY (…)`) is not a column: it falls through
        // to the unsupported-operation error instead of adding a column called CONSTRAINT, PRIMARY or UNIQUE.
        var addCol = Regex.Match(sql,
            SingleFileAlterTablePrefix + @"\s+ADD\s+(?:COLUMN\s+|(?!(?:CONSTRAINT|PRIMARY|UNIQUE|FOREIGN|CHECK)\b))(?<definition>[^;]+)\s*;?\s*$",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (addCol.Success)
        {
            var tableName = UnquoteSingleFileIdentifier(addCol.Groups[1].Value);
            if (_tables.TryGetValue(tableName, out var tbl))
            {
                var addedColumn = ParseAddedColumn(addCol.Groups["definition"].Value);
                tbl.AddColumn(addedColumn);
                if (tbl is SingleFileTable singleFile)
                {
                    PersistSingleFileSchema(singleFile);
                }

                // Issue #974 (D1): ALTER TABLE … ADD COLUMN inside an open transaction joins it — ROLLBACK removes
                // the column from the schema, the cached rows and the persisted columns again, as SQLite undoes it.
                if (_isBatchUpdateActive)
                {
                    Services.DdlTransactionLog.For(this).Record(undo: () =>
                    {
                        tbl.DropColumn(addedColumn.Name);
                        DeclaredConstraintNames.Synchronize(tbl);
                        if (tbl is SingleFileTable undoneTable)
                        {
                            PersistSingleFileSchema(undoneTable);
                        }
                    });
                }
            }
            return;
        }

        // ALTER TABLE tableName DROP CONSTRAINT [IF EXISTS] name [CASCADE | RESTRICT]
        var dropConstraint = Regex.Match(sql,
            SingleFileAlterTablePrefix + @"\s+DROP\s+CONSTRAINT\s+(?<ifExists>IF\s+EXISTS\s+)?(?<name>" + SingleFileIdentifierPattern + @")(?:\s+(?<behavior>CASCADE|RESTRICT))?\s*;?\s*$",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (dropConstraint.Success)
        {
            var tableName = UnquoteSingleFileIdentifier(dropConstraint.Groups[1].Value);
            if (!_tables.TryGetValue(tableName, out var constraintTable))
            {
                throw new InvalidOperationException($"Table {tableName} does not exist");
            }

            var cascaded = TableKeyAlterations.DropConstraint(
                _tables,
                constraintTable,
                tableName,
                UnquoteSingleFileIdentifier(dropConstraint.Groups["name"].Value),
                dropConstraint.Groups["ifExists"].Success,
                dropConstraint.Groups["behavior"].Value.Equals("CASCADE", StringComparison.OrdinalIgnoreCase));
            if (constraintTable is SingleFileTable singleFileDropped)
            {
                PersistSingleFileSchema(singleFileDropped);
            }

            // CASCADE dropped the referencing foreign keys of other tables: they and their recorded text are saved too.
            foreach (var child in cascaded)
            {
                PersistTableCatalog(child.Name, child);
            }

            return;
        }

        // ALTER TABLE tableName DROP [COLUMN] colName
        var dropCol = Regex.Match(sql,
            SingleFileAlterTablePrefix + @"\s+DROP\s+(?:COLUMN\s+)?(" + SingleFileIdentifierPattern + ")",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (dropCol.Success)
        {
            var tableName = UnquoteSingleFileIdentifier(dropCol.Groups[1].Value);
            var colName = UnquoteSingleFileIdentifier(dropCol.Groups[2].Value);
            if (_tables.TryGetValue(tableName, out var tbl))
            {
                tbl.DropColumn(colName);
                DeclaredConstraintNames.Synchronize(tbl);
                if (tbl is SingleFileTable singleFile)
                {
                    PersistSingleFileSchema(singleFile);
                }
            }
            return;
        }

        throw new InvalidOperationException($"Unsupported ALTER TABLE operation: {sql}");
    }

    /// <summary>
    /// Parses the column definition of an <c>ALTER TABLE … ADD COLUMN</c>: name, type, and the constraints the
    /// single-file DDL understands — <c>NOT NULL</c>, <c>UNIQUE</c>, <c>AUTO</c>, <c>PRIMARY KEY</c>, <c>COLLATE</c>
    /// and <c>DEFAULT</c> (through the shared <see cref="SqlDefaultClause"/> reader). Up to this change only the name
    /// and type were read, so the added column lost every constraint (issue #546 follow-up).
    /// </summary>
    /// <param name="definition">The text after <c>ADD [COLUMN]</c>.</param>
    /// <returns>The parsed column definition.</returns>
    private ColumnDefinition ParseAddedColumn(string definition)
    {
        var trimmed = definition.Trim();

        // The column name is one identifier token: a quoted name may hold spaces ("my col" TEXT), which splitting on
        // spaces cut in two (issue #778). The type is the first word after the name.
        if (!SqlIdentifierScanner.TryReadIdentifier(trimmed.AsSpan(), 0, out int nameStart, out int nameEnd))
        {
            throw new InvalidOperationException(
                $"ALTER TABLE … ADD COLUMN needs a name and a type: {definition}");
        }

        var name = UnquoteSingleFileIdentifier(trimmed[nameStart..nameEnd]);
        // The type is optional, as in CREATE TABLE: `ADD c` gives a column with no declared type (BLOB affinity).
        var tokens = trimmed[nameEnd..].Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var declaredType = tokens.Length > 0 && !IsColumnConstraintWord(tokens[0]) ? tokens[0] : string.Empty;

        var upper = trimmed.ToUpperInvariant();
        SqlDefaultClause.TryRead(trimmed, out var defaultValue, out var defaultExpression);
        bool allowTsqlIdentity = Services.DialectContext.Effective(_options.DatabaseConfig?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.TSql;
        bool hasIdentity = SqlIdentityClause.TryRead(trimmed, allowTsqlIdentity, out long identitySeed, out long identityStep);

        return new ColumnDefinition
        {
            Name = name,
            DataType = SqlTypeAffinity.Resolve(declaredType, useSqliteIntegerAffinity: false).ToString(),
            IsAutoIncrement = upper.Contains("AUTO", StringComparison.Ordinal) || hasIdentity,
            AutoIncrementSeed = identitySeed,
            AutoIncrementStep = identityStep,
            GenerationKind = SharpCoreDB.DataStructures.ColumnGenerationKind.Read(trimmed, allowTsqlIdentity),
            IsNotNull = upper.Contains("NOT NULL", StringComparison.Ordinal),
            IsPrimaryKey = upper.Contains("PRIMARY", StringComparison.Ordinal) &&
                           upper.Contains("KEY", StringComparison.Ordinal),
            IsUnique = upper.Contains(UniqueKeyword, StringComparison.Ordinal),
            DefaultValue = defaultValue,
            DefaultExpression = defaultExpression,
            Collation = ParseDeclaredCollation(upper),
        };
    }

    /// <summary>
    /// Persists <c>ALTER TABLE … RENAME TO</c> for a single-file table: the name-keyed column and index blocks are
    /// copied, the rows are written under the new name, the directory entry is re-keyed and the old blocks removed.
    /// </summary>
    /// <param name="oldName">Current table name.</param>
    /// <param name="newName">New table name.</param>
    /// <param name="table">The live table.</param>
    /// <summary>Migrates this single-file database to <paramref name="targetSuite"/> crash-safely (issue #767).</summary>
    /// <param name="targetSuite">The target AEAD suite.</param>
    /// <param name="options">Migration options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The migration result.</returns>
    public Task<Services.Cryptography.CryptoMigrationResult> UpgradeCryptoSuiteAsync(
        Services.Cryptography.AeadSuiteId targetSuite,
        Services.Cryptography.CryptoMigrationOptions? options = null,
        CancellationToken cancellationToken = default) =>
        _storageProvider is Storage.SingleFileStorageProvider single
            ? single.UpgradeCryptoSuiteAsync(
                targetSuite,
                options ?? new Services.Cryptography.CryptoMigrationOptions(),
                cancellationToken)
            : Task.FromResult(Services.Cryptography.CryptoMigrationResult.Fail(
                targetSuite, "This storage provider does not support crypto suite migration."));

    /// <summary>Gets the cryptographic-agility information of this single-file database (issue #767).</summary>
    /// <returns>The crypto information of the database.</returns>
    public Services.Cryptography.CryptoInfo GetCryptoInfo() =>
        _storageProvider is Storage.SingleFileStorageProvider single
            ? single.GetCryptoInfo()
            : Services.Cryptography.CryptoInfo.Legacy(
                1,
                isPasswordMode: true,
                _options.CryptoPolicy ?? Services.Cryptography.CryptoPolicy.Default);

    private void RenameSingleFileTable(string oldName, string newName, SingleFileTable table)
    {
        if (_tables.ContainsKey(newName))
        {
            throw new InvalidOperationException($"Table '{newName}' already exists.");
        }

        // Column and index blocks are name-keyed and unchanged by a rename; copy them byte-for-byte.
        CopyBlock(oldName, newName, "columns");
        CopyBlock(oldName, newName, "indexes");

        // Rows (and the overflow arena) move through the table, which owns the row serialization.
        var renamed = table.RenameTo(newName);

        // Issue #1097: a rename builds a new table object, so the open transaction's snapshot and flag move with it
        // (otherwise COMMIT failed with "Table <new> is not in a transaction" and ROLLBACK left the update in place).
        renamed.TakeTransactionFrom(table);

        _tableDirectoryManager.RenameTable(oldName, newName);
        _tableDirectoryManager.Flush();

        // The catalog's table-level CHECK entry is keyed by name too.
        _catalog.RenameTable(oldName, newName);
        _catalog.Save();

        // Only the renamed table should remain: drop the old name's blocks.
        foreach (var suffix in new[] { "data", "overflow", "columns", "indexes" })
        {
            var oldBlock = BlockNames.Table(oldName, suffix);
            if (_storageProvider.BlockExists(oldBlock))
            {
                _storageProvider.DeleteBlockAsync(oldBlock).GetAwaiter().GetResult();
            }
        }

        _tables.Remove(oldName);
        _tables[newName] = renamed;

        // Issue #1097: a rename inside an open transaction joins the DDL log — ROLLBACK moves the table back under
        // its old name (carrying the transaction state again), as SQLite undoes it.
        if (_isBatchUpdateActive)
        {
            Services.DdlTransactionLog.For(this).Record(undo: () => this.RenameSingleFileTable(newName, oldName, renamed));
        }
    }

    private void CopyBlock(string oldTableName, string newTableName, string suffix)
    {
        var oldBlock = BlockNames.Table(oldTableName, suffix);
        if (!_storageProvider.BlockExists(oldBlock))
        {
            return;
        }

        var bytes = _storageProvider.ReadBlockAsync(oldBlock).GetAwaiter().GetResult() ?? [];
        _storageProvider.WriteBlockAsync(BlockNames.Table(newTableName, suffix), bytes).GetAwaiter().GetResult();
    }

    private void ExecuteDeleteInternal(string sql)
    {
        // The target is read by the same reader the live parser uses (SqlDmlTarget, issue #908): the WHERE is optional
        // (2026-09-27, session 73), a row alias is read and normalised away, and anything left over after the statement
        // is refused instead of being ignored. This method has no caller anywhere in the repository.
        var target = Services.SqlDmlTarget.ParseDelete(sql);

        var tableName = Services.SqlIdentifierScanner.IdentifierText(target.TableToken.AsSpan()).Trim('\'');
        if (!_tables.TryGetValue(tableName, out var table))
        {
            throw new InvalidOperationException($"Table '{tableName}' not found");
        }

        table.Delete(target.Tail);
    }

    private List<Dictionary<string, object>> ExecuteSelectInternal(string sql, Dictionary<string, object?>? parameters)
    {
        var parser = GetSqlParser();
        if (_options.DatabaseConfig?.EnableCompiledPlanCache == false)
        {
            var uncached = parser.ExecuteQuery(sql, parameters);
            PersistCatalogIfSequenceAdvanced(parser);
            return uncached;
        }

        // 2026-12-17: reuse the directory path's cached-plan route. The plan holds the tokenized parts and the
        // lazily-built SimpleSelectPlan, so a repeated point lookup executes through the fast path instead of
        // reparsing the statement with EnhancedSqlParser on every call (207 KB/call for a parameterised lookup).
        var key = Services.QueryPlanCache.BuildKey(sql, parameters);
        var entry = _planCache.GetOrAdd(key, sql, static (entryKey, statement) =>
            new Services.QueryPlanCache.CacheEntry
            {
                Key = entryKey,
                CachedPlan = new CachedQueryPlan(statement, SqlLiteralScanner.SplitStatement(statement)),
            });
        var rows = parser.ExecuteQuery(entry.CachedPlan, parameters);
        PersistCatalogIfSequenceAdvanced(parser);
        return rows;
    }

    /// <summary>
    /// Persists the catalog when a <c>NEXT VALUE FOR</c>, <c>nextval()</c> or <c>setval()</c> advanced a sequence. A
    /// SELECT can advance one too (<c>SELECT NEXT VALUE FOR seq</c>), and this layout only writes its catalog block on
    /// demand: without this a reopen reported, and restarted from, the value before the SELECT (issue #874).
    /// </summary>
    /// <param name="parser">The parser the statement ran on.</param>
    private void PersistCatalogIfSequenceAdvanced(SqlParser parser)
    {
        if (parser.ConsumeSequenceChange())
        {
            PersistCatalog();
        }
    }

    private bool EvaluateWhereClause(Dictionary<string, object> row, string whereClause)
    {
        var condition = whereClause.Trim();

        // ✅ FIX: Support AND/OR logic for complex WHERE clauses
        // Split by AND (case-insensitive)
        var andParts = System.Text.RegularExpressions.Regex.Split(condition, @"\s+AND\s+", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (andParts.Length > 1)
        {
            // All AND conditions must be true
            return andParts.All(part => EvaluateSingleCondition(row, part.Trim()));
        }

        // Split by OR (case-insensitive)
        var orParts = System.Text.RegularExpressions.Regex.Split(condition, @"\s+OR\s+", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (orParts.Length > 1)
        {
            // At least one OR condition must be true
            return orParts.Any(part => EvaluateSingleCondition(row, part.Trim()));
        }

        // Single condition
        return EvaluateSingleCondition(row, condition);
    }

    private bool EvaluateSingleCondition(Dictionary<string, object> row, string condition)
    {
        string[] operators = [">=", "<=", "!=", "<>", "=", ">", "<"];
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
            return false;
        }

        var columnName = condition.Substring(0, opIndex).Trim();
        var valueStr = condition.Substring(opIndex + op.Length).Trim();

        if (!row.TryGetValue(columnName, out var rowValue))
        {
            return false;
        }

        if (valueStr.StartsWith('\'') && valueStr.EndsWith('\''))
        {
            valueStr = SqlLiteralScanner.Unquote(valueStr);
        }

        if (rowValue is int intVal && int.TryParse(valueStr, out var intCompare))
        {
            return op switch
            {
                "=" => intVal == intCompare,
                "!=" or "<>" => intVal != intCompare,
                ">" => intVal > intCompare,
                "<" => intVal < intCompare,
                ">=" => intVal >= intCompare,
                "<=" => intVal <= intCompare,
                _ => true
            };
        }

        if (rowValue is long longVal && long.TryParse(valueStr, out var longCompare))
        {
            return op switch
            {
                "=" => longVal == longCompare,
                "!=" or "<>" => longVal != longCompare,
                ">" => longVal > longCompare,
                "<" => longVal < longCompare,
                ">=" => longVal >= longCompare,
                "<=" => longVal <= longCompare,
                _ => true
            };
        }

        var comparison = string.Compare(rowValue.ToString(), valueStr, StringComparison.Ordinal);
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

    private static object ParseValue(string valueStr)
    {
        valueStr = valueStr.Trim();
        
        if ((valueStr.StartsWith('\'') && valueStr.EndsWith('\'')) ||
            (valueStr.StartsWith('"') && valueStr.EndsWith('"')))
        {
            return SqlLiteralScanner.Unquote(valueStr);
        }
        
        if (int.TryParse(valueStr, out var intVal))
            return intVal;
        
        if (decimal.TryParse(valueStr, out var decVal))
            return decVal;
        
        return valueStr;
    }

    /// <summary>
    /// True when the statement starts with the <c>WITH</c> keyword (a CTE). The parser's CTE handler reads the statement
    /// text, so a parameterised CTE keeps the binder.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns><c>true</c> when the first keyword is <c>WITH</c>.</returns>
    private static bool StartsWithWithKeyword(string sql)
    {
        var span = sql.AsSpan().TrimStart();
        if (span.Length < 4 || !span[..4].Equals("WITH", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return span.Length == 4 || !char.IsLetterOrDigit(span[4]) && span[4] != '_';
    }

    private static string BindPreparedSql(string sql, Dictionary<string, object?>? parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        if (parameters is null || parameters.Count == 0)
        {
            return sql;
        }

        // ✅ Issue #339: delegate to ParameterBinder.Bind — the single source of truth for
        // parameter binding. The previous local implementation did not normalize keys, so
        // '@p0' (EF Core convention) failed to resolve against names extracted without the
        // '@' prefix, and single-file IN (@p0, @p1) queries threw "Missing required parameter".
        return Services.ParameterBinder.Bind(sql, parameters);
    }
}

