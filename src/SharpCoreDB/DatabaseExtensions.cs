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
public class DatabaseFactory(IServiceProvider services)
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
            StorageMode.SingleFile => CreateSingleFileDatabase(dbPath, masterPassword, options),
            StorageMode.Directory => CreateDirectoryDatabase(dbPath, masterPassword, options),
            _ => throw new ArgumentException($"Invalid storage mode: {options.StorageMode}")
        };
    }

    private IDatabase CreateDirectoryDatabase(string dbPath, string masterPassword, DatabaseOptions options)
    {
        var config = options.DatabaseConfig ?? DatabaseConfig.Default;
        options.DatabaseConfig = config;
        return new Database(services, dbPath, masterPassword, options.IsReadOnly, config);
    }

    private static IDatabase CreateSingleFileDatabase(string dbPath, string masterPassword, DatabaseOptions options)
    {
        if (options.DatabaseConfig is not null)
        {
            options.EnableMemoryMapping = options.DatabaseConfig.UseMemoryMapping;
        }
        options.WalBufferSizePages = options.WalBufferSizePages > 0 ? options.WalBufferSizePages : 2048;
        options.FileShareMode = System.IO.FileShare.ReadWrite;
        var provider = SingleFileStorageProvider.Open(dbPath, options);
        return new SingleFileDatabase(provider, dbPath, masterPassword, options);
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
/// <b>SQL support:</b> DML and SELECT are routed through the shared <c>SqlParser</c> engine,
/// which means single-file mode supports the same SELECT feature set as directory mode:
/// aggregates (COUNT, SUM, AVG, MIN, MAX), GROUP BY, JOINs, subqueries, DISTINCT, LIMIT,
/// ORDER BY and WHERE operators (=, <>, <, >, <=, >=, IN, LIKE, IS NULL /
/// IS NOT NULL, BETWEEN). DDL (CREATE/DROP/ALTER TABLE, CREATE/DROP INDEX) uses an internal
/// regex path with full parity for common operations.
/// </para>
/// <para>
/// Remaining intentionally-unimplemented features: <c>CREATE VIEW</c> / <c>TRIGGER</c> and
/// per-statement <c>STORAGE = COLUMNAR</c> hints (directory-mode only). See
/// <c>docs/storage/SINGLE_FILE_SQL_LIMITATIONS.md</c> for the complete support matrix.
/// </para>
/// </summary>
internal sealed class SingleFileDatabase : IDatabase, IMetadataProvider, IDisposable, IAsyncDisposable
{
    private readonly IStorageProvider _storageProvider;
    private readonly string _dbPath;
    private readonly DatabaseOptions _options;
    private readonly Dictionary<string, ITable> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly TableDirectoryManager _tableDirectoryManager;
    private readonly Services.QueryCache _queryCache;
    private readonly Dictionary<string, CachedQueryPlan> _preparedPlans = new(StringComparer.Ordinal);
    private readonly Lock _batchUpdateLock = new();
    private static readonly Lock _batchLogLock = new();
    private bool _isBatchUpdateActive;
    private readonly Dictionary<string, IndexRegistryEntry> _indexRegistry = new(StringComparer.OrdinalIgnoreCase);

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

    // Compiled ONCE (not per query): the previous Regex.Match(sql, pattern, ...) call here
    // created a new Regex instance for EVERY single-file SELECT — a per-operation allocation
    // of several hundred bytes on the single-file hot path.
    private static readonly Regex PragmaTableInfoRegex = new(
        @"^PRAGMA\s+table_info\s*\(\s*[""'`\[]?(\w+)[""'`\]]?\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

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

    public SingleFileDatabase(IStorageProvider storageProvider, string dbPath, string masterPassword, DatabaseOptions options)
    {
        _storageProvider = storageProvider ?? throw new ArgumentNullException(nameof(storageProvider));
        _dbPath = dbPath ?? throw new ArgumentNullException(nameof(dbPath));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _tableDirectoryManager = ((SingleFileStorageProvider)storageProvider).TableDirectoryManager;
        _queryCache = new Services.QueryCache(options.DatabaseConfig?.QueryCacheSize ?? 1024);
        
        LoadTables();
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
        return _sqlParser ??= new Services.SqlParser(
            _tables,
            _dbPath,
            isReadOnly: _options.IsReadOnly,
            queryCache: _queryCache,
            config: _options.DatabaseConfig);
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
        if (_tables.Count == 0)
            return [];

        List<TableInfo> list = new(_tables.Count);
        foreach (var kvp in _tables)
        {
            list.Add(new TableInfo
            {
                Name = kvp.Key,
                Type = "TABLE"
            });
        }

        return list;
    }

    /// <inheritdoc />
    public IReadOnlyList<ColumnInfo> GetColumns(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        if (!_tables.TryGetValue(tableName, out var table))
            return [];

        var columns = table.Columns;
        var types = table.ColumnTypes;
        var collations = table.ColumnCollations;
        List<ColumnInfo> list = new(columns.Count);

        for (int i = 0; i < columns.Count; i++)
        {
            var collation = i < collations.Count ? collations[i] : CollationType.Binary;

            list.Add(new ColumnInfo
            {
                Table = tableName,
                Name = columns[i],
                DataType = types[i].ToString(),
                Ordinal = i,
                IsNullable = true,
                Collation = collation == CollationType.Binary ? null : collation.ToString().ToUpperInvariant()
            });
        }

        return list;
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
    /// The prepared-batch path is a multi-file (directory) storage optimisation; single-file storage
    /// keeps the raw <see cref="ExecuteBatchSQL(IEnumerable{string})"/> path.
    /// </summary>
    public int ExecuteBatchPrepared(string sqlTemplate, IReadOnlyList<Dictionary<string, object?>> parameterSets) =>
        throw new NotSupportedException(
            "ExecuteBatchPrepared is supported on multi-file (directory) storage; in single-file mode use ExecuteBatchSQL with raw SQL.");

    public void CreateUser(string username, string password) => throw new NotSupportedException("User management is not supported in single-file mode");
    public bool Login(string username, string password) => false;

    /// <summary>
    /// Prepares a SQL statement for efficient repeated execution in single-file mode.
    /// </summary>
    /// <param name="sql">The SQL statement to prepare.</param>
    /// <returns>A prepared statement instance.</returns>
    public SharpCoreDB.DataStructures.PreparedStatement Prepare(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        if (!_preparedPlans.TryGetValue(sql, out var plan))
        {
            plan = new CachedQueryPlan(sql, sql.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));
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

    [Obsolete("SingleFileDatabase.ExecuteQuery routes DML/SELECT through SqlParser. DDL (CREATE/DROP TABLE) uses a regex path with full compatibility for standard syntax. For advanced DDL features (STORAGE mode, complex indexes), prefer the directory-mode Database class.")]
    public List<Dictionary<string, object>> ExecuteQuery(string sql, Dictionary<string, object?>? parameters = null)
    {
        WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] ExecuteQuery: {sql.Substring(0, Math.Min(100, sql.Length))}\n");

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

        // PRAGMA table_info(tableName) — used by FluentMigrator ColumnExists / DefaultValueExists
        var pragmaMatch = PragmaTableInfoRegex.Match(sql.Trim());
        if (pragmaMatch.Success)
        {
            return ExecutePragmaTableInfo(pragmaMatch.Groups[1].Value);
        }

        // sqlite_master index queries — used by FluentMigrator IndexExists
        if (sqlSpan.Contains("SQLITE_MASTER", StringComparison.OrdinalIgnoreCase) || sqlSpan.Contains("SQLITE_SCHEMA", StringComparison.OrdinalIgnoreCase))
        {
            return ExecuteSqliteMasterQuery(sql);
        }

        if (sqlSpan.Contains("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            // Bind parameters before executing SELECT to support parameterized queries
            var boundSql = BindPreparedSql(sql, parameters);
            var results = ExecuteSelectInternal(boundSql, parameters);
            WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] ExecuteQuery returned {results.Count} rows");
            if (results.Count > 0 && results[0].Count > 0)
            {
                var firstRow = results[0];
                var firstKey = firstRow.Keys.First();
                var firstValue = firstRow[firstKey];
                WriteBatchLog($", first row first value: key={firstKey}, value={firstValue}\n");
            }
            else
            {
                WriteBatchLog("\n");
            }
            return results;
        }

        throw new NotSupportedException($"Query not supported in single-file mode: {sql}");
    }

    [Obsolete("SingleFileDatabase.ExecuteQuery routes DML/SELECT through SqlParser. DDL (CREATE/DROP TABLE) uses a regex path. For advanced DDL features prefer the directory-mode Database class.")]
    public List<Dictionary<string, object>> ExecuteQuery(string sql, Dictionary<string, object?> parameters, bool noEncrypt) 
        => ExecuteQuery(sql, parameters);

    public bool IsBatchUpdateActive => _isBatchUpdateActive;
    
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

                _isBatchUpdateActive = false;
            }
            catch
            {
                WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] EndBatchUpdate: ERROR during commit, rolling back\n");

                // Rollback all tables
                foreach (var table in _tables.Values)
                {
                    if (table is SingleFileTable sft)
                    {
                        sft.RollbackTransaction();
                    }
                }

                _storageProvider.RollbackTransaction();
                _isBatchUpdateActive = false;
                throw;
            }
        }
    }

    public void CancelBatchUpdate()
    {
        lock (_batchUpdateLock)
        {
            if (!_isBatchUpdateActive)
            {
                throw new InvalidOperationException("No active batch update to cancel");
            }

            WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] CancelBatchUpdate: Rolling back transaction\n");

            // ✅ CRITICAL FIX: Rollback all tables BEFORE rolling back storage transaction
            // This restores the cache to pre-transaction state
            foreach (var table in _tables.Values)
            {
                if (table is SingleFileTable sft)
                {
                    WriteBatchLog($"[{DateTime.Now:HH:mm:ss.fff}] CancelBatchUpdate: Rolling back table {sft.Name}\n");
                    sft.RollbackTransaction();
                }
            }

            _storageProvider.RollbackTransaction();
            _isBatchUpdateActive = false;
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

        _storageProvider.FlushAsync().GetAwaiter().GetResult();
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
        var upperSql = sql.Trim().ToUpperInvariant();

        if (upperSql.StartsWith("CREATE TABLE"))
        {
            ExecuteCreateTableInternal(sql);
            return;
        }

        if (upperSql.StartsWith("DROP TABLE"))
        {
            ExecuteDropTableInternal(sql);
            return;
        }

        // SharpCoreDB does not support triggers — silently ignore CREATE/DROP TRIGGER
        if (upperSql.StartsWith("CREATE TRIGGER") || upperSql.StartsWith("DROP TRIGGER"))
        {
            return;
        }

        // CREATE INDEX / DROP INDEX — track in-memory so IndexExists() queries work
        if (upperSql.StartsWith("CREATE UNIQUE INDEX") || upperSql.StartsWith("CREATE INDEX"))
        {
            ExecuteCreateIndexInternal(sql);
            return;
        }

        if (upperSql.StartsWith("DROP INDEX"))
        {
            ExecuteDropIndexInternal(sql);
            return;
        }

        if (upperSql.StartsWith("ALTER TABLE"))
        {
            ExecuteAlterTableInternal(sql);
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

    private void ExecuteCreateTableInternal(string sql)
    {
        // ✅ Support IF NOT EXISTS and quoted table names (e.g. "__SharpMigrations")
        var ifNotExistsRegex = new Regex(
            @"CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?[""'`\[]?(\w+)[""'`\]]?\s*\((.*)\)",
            RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

        var match = ifNotExistsRegex.Match(sql);
        if (!match.Success)
        {
            throw new InvalidOperationException($"Invalid CREATE TABLE syntax: {sql}");
        }

        var tableName = match.Groups[1].Value.Trim();

        // IF NOT EXISTS: skip when table already exists
        if (sql.Contains("IF NOT EXISTS", StringComparison.OrdinalIgnoreCase) && _tables.ContainsKey(tableName))
        {
            return;
        }

        var columnDefs = match.Groups[2].Value.Trim();

        var columns = new List<string>();
        var columnTypes = new List<DataType>();
        var isAuto = new List<bool>();
        var isNotNull = new List<bool>();
        var isUnique = new List<bool>();
        var columnCollations = new List<CollationType>();
        var primaryKeyIndex = -1;
        var primaryKeyIndexes = new List<int>(2);

        var foreignKeys = new List<ForeignKeyConstraint>();
        var uniqueConstraints = new List<List<string>>();
        var columnCheckExpressions = new List<string?>();
        var tableCheckConstraints = new List<string>();

        var colIndex = 0;
        // ✅ Use quote-aware splitting to handle DEFAULT values containing commas
        foreach (var colDef in SplitColumnDefinitions(columnDefs))
        {
            var trimmed = colDef.Trim();
            var upper = trimmed.ToUpperInvariant();

            // Skip table-level constraints (FOREIGN KEY, CHECK, PRIMARY KEY as table constraint)
            if (upper.StartsWith("CHECK"))
            {
                continue;
            }

            // Handle table-level FOREIGN KEY
            if (upper.StartsWith("FOREIGN KEY"))
            {
                var fkMatch = Regex.Match(trimmed, @"FOREIGN\s+KEY\s*\(\s*[""'`\[]?(\w+)[""'`\]]?\s*\)\s+REFERENCES\s+[""'`\[]?(\w+)[""'`\]]?\s*\(\s*[""'`\[]?(\w+)[""'`\]]?\s*\)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
                if (fkMatch.Success)
                {
                    foreignKeys.Add(new ForeignKeyConstraint
                    {
                        ColumnName = fkMatch.Groups[1].Value,
                        ReferencedTable = fkMatch.Groups[2].Value,
                        ReferencedColumn = fkMatch.Groups[3].Value
                    });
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
            if (upper.StartsWith("UNIQUE"))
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

            var parts = trimmed.Split([' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                continue;

            // ✅ Strip surrounding quotes from column names (e.g. "Version" → Version)
            var colName = parts[0].Trim('"', '`', '[', ']', '\'');
            var typeStr = parts[1].ToUpperInvariant();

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
            var autoInc = upper.Contains("AUTOINCREMENT") || upper.Contains("AUTO_INCREMENT") || upper.Contains("AUTO ");
            var notNull = upper.Contains("NOT NULL") || isPrimary; // PRIMARY KEY implies NOT NULL
            var unique = upper.Contains("UNIQUE") || isPrimary; // PRIMARY KEY implies UNIQUE

            // Check for column-level FOREIGN KEY
            var fkIndex = upper.IndexOf("REFERENCES", StringComparison.OrdinalIgnoreCase);
            if (fkIndex >= 0)
            {
                var fkPart = trimmed.Substring(fkIndex);
                var fkMatch = Regex.Match(fkPart, @"REFERENCES\s+[""'`\[]?(\w+)[""'`\]]?\s*\(\s*[""'`\[]?(\w+)[""'`\]]?\s*\)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
                if (fkMatch.Success)
                {
                    foreignKeys.Add(new ForeignKeyConstraint
                    {
                        ColumnName = colName,
                        ReferencedTable = fkMatch.Groups[1].Value,
                        ReferencedColumn = fkMatch.Groups[2].Value
                    });
                }
            }

            // Check for column-level CHECK
            var checkIndex = upper.IndexOf("CHECK", StringComparison.OrdinalIgnoreCase);
            if (checkIndex >= 0)
            {
                var checkPart = trimmed.Substring(checkIndex);
                var checkMatch = Regex.Match(checkPart, @"CHECK\s*\(\s*(.+?)\s*\)", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
                if (checkMatch.Success)
                {
                    columnCheckExpressions.Add(checkMatch.Groups[1].Value.Trim());
                }
                else
                {
                    columnCheckExpressions.Add(null);
                }
            }
            else
            {
                columnCheckExpressions.Add(null);
            }

            isAuto.Add(autoInc);
            isNotNull.Add(notNull);
            isUnique.Add(unique);

            if (isPrimary)
            {
                primaryKeyIndex = colIndex;
                primaryKeyIndexes.Add(colIndex);
            }

            colIndex++;
        }

        var table = new SingleFileTable(tableName, columns, columnTypes, primaryKeyIndex, isNotNull, isAuto, _storageProvider);
        // Plan 009 D1: record every key column and mark the file as key-modelled, so a reopen enforces the
        // same uniqueness it enforced on the session that created it. A file written before the marker keeps
        // zero there and stays unenforced — its key columns were never recorded.
        table.PrimaryKeyColumnIndexes = primaryKeyIndexes;
        table.KeysModelled = primaryKeyIndexes.Count > 0;
        table.ForeignKeys = foreignKeys;
        table.ColumnCheckExpressions = columnCheckExpressions;
        table.TableCheckConstraints = tableCheckConstraints;
        table.UniqueConstraints = uniqueConstraints;
        table.ColumnCollations = columnCollations;
        // B6: forward the database config's fixed-width flag so new single-file tables store
        // binary fixed-width records (with the overflow block) instead of JSON rows.
        table.SetFixedWidthRecords(_options.DatabaseConfig?.FixedWidthRecordLayout ?? false);
        // §4b/§8c (2026-09-22): and the inline capacity WITH it. Until now this construction site — the one a SQL
        // `CREATE TABLE` goes through — forwarded only the fixed-width flag, so a new single-file table always started
        // at the historical capacity 0 and stored that in its directory entry: this storage mode never got the inline
        // layout, and therefore never the 20–33 % INSERT win it buys, no matter what the caller configured. The
        // multi-file path has taken the capacity from the config all along, so this also makes the two modes agree.
        table.SetFixedWidthInlineValueBytes(_options.DatabaseConfig?.FixedWidthInlineValueBytes ?? 0);
        _tables[tableName] = table;

        // Register table schema with the directory manager so it persists on disk
        var columnEntries = new List<ColumnDefinitionEntry>(columns.Count);
        for (int i = 0; i < columns.Count; i++)
        {
            var flags = ColumnFlags.None;
            if (primaryKeyIndexes.Contains(i)) flags |= ColumnFlags.PrimaryKey;
            if (i < isAuto.Count && isAuto[i]) flags |= ColumnFlags.AutoIncrement;
            if (i < isNotNull.Count && isNotNull[i]) flags |= ColumnFlags.NotNull;
            if (i < isUnique.Count && isUnique[i]) flags |= ColumnFlags.Unique;

            var entry = new ColumnDefinitionEntry
            {
                DataType = (uint)columnTypes[i],
                Flags = (uint)flags,
                DefaultValueLength = 0,
                CheckLength = 0
            };
            SetColumnName(ref entry, columns[i]);
            ColumnDefinitionEntry.SetCollation(ref entry, i < columnCollations.Count ? columnCollations[i] : CollationType.Binary);
            if (primaryKeyIndexes.Contains(i))
            {
                ColumnDefinitionEntry.MarkKeyModelled(ref entry);
            }

            columnEntries.Add(entry);
        }

        _tableDirectoryManager.CreateTable(table, 0, columnEntries, []);
        _tableDirectoryManager.Flush();
    }

    /// <summary>
    /// Reads a column definition's declared collation (`… COLLATE NOCASE`) for the single-file DDL. Only the
    /// names SharpCoreDB defines are recognised; anything else — including an absent clause — is BINARY, which
    /// is also what a file written before the collation was persisted decodes to.
    /// </summary>
    /// <param name="upperColumnDefinition">The column definition, upper-cased.</param>
    /// <returns>The declared collation.</returns>
    private static CollationType ParseDeclaredCollation(string upperColumnDefinition)
    {
        int at = upperColumnDefinition.IndexOf("COLLATE", StringComparison.Ordinal);
        if (at < 0)
        {
            return CollationType.Binary;
        }

        var rest = upperColumnDefinition[(at + "COLLATE".Length)..].TrimStart();
        int end = rest.IndexOfAny([' ', '\n', '\r', '\t', ',', ')']);
        var name = (end < 0 ? rest : rest[..end]).Trim();

        return name switch
        {
            "NOCASE" => CollationType.NoCase,
            "RTRIM" => CollationType.RTrim,
            _ => CollationType.Binary,
        };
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
    }
    private void ExecuteDropTableInternal(string sql)
    {
        // Support both quoted and unquoted table names: DROP TABLE IF EXISTS "users_tracking"
        var regex = new Regex(
            @"DROP\s+TABLE\s+(?:IF\s+EXISTS\s+)?[""'`\[\]]?(\w+)[""'`\[\]]?",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

        var match = regex.Match(sql);
        if (!match.Success)
        {
            // IF EXISTS means we should not throw
            if (sql.Contains("IF EXISTS", StringComparison.OrdinalIgnoreCase))
                return;
            throw new InvalidOperationException($"Invalid DROP TABLE syntax: {sql}");
        }

        var tableName = match.Groups[1].Value.Trim();

        if (_tables.TryGetValue(tableName, out var table))
        {
            if (table is SingleFileTable sft)
            {
                sft.FlushCache(); // Ensure pending data is flushed before removal
            }
            _tables.Remove(tableName);
            _tableDirectoryManager.DeleteTable(tableName);
            _tableDirectoryManager.Flush();
        }
    }

    private void ExecuteCreateIndexInternal(string sql)
    {
        // CREATE [UNIQUE] INDEX [IF NOT EXISTS] indexName ON tableName (columns)
        var m = Regex.Match(sql,
            @"CREATE\s+(?:UNIQUE\s+)?INDEX\s+(?:IF\s+NOT\s+EXISTS\s+)?[""'`\[]?(\w+)[""'`\]]?\s+ON\s+[""'`\[]?(\w+)[""'`\]]?\s*\(([^)]+)\)",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (!m.Success) return;

        var indexName = m.Groups[1].Value;
        var tableName = m.Groups[2].Value;
        var unique = Regex.IsMatch(sql, @"CREATE\s+UNIQUE\s+INDEX", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

        _indexRegistry[indexName] = new IndexRegistryEntry(indexName, tableName, unique);
    }

    private void ExecuteDropIndexInternal(string sql)
    {
        // DROP INDEX [IF EXISTS] indexName
        var m = Regex.Match(sql,
            @"DROP\s+INDEX\s+(?:IF\s+EXISTS\s+)?[""'`\[]?(\w+)[""'`\]]?",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (m.Success)
            _indexRegistry.Remove(m.Groups[1].Value);
    }

    private void ExecuteAlterTableInternal(string sql)
    {
        // ALTER TABLE tableName RENAME TO newName
        var renameTo = Regex.Match(sql,
            @"ALTER\s+TABLE\s+[""'`\[]?(\w+)[""'`\]]?\s+RENAME\s+TO\s+[""'`\[]?(\w+)[""'`\]]?",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (renameTo.Success)
        {
            var oldName = renameTo.Groups[1].Value;
            var newName = renameTo.Groups[2].Value;
            if (_tables.TryGetValue(oldName, out var tbl))
            {
                _tables.Remove(oldName);
                _tables[newName] = tbl;
            }
            return;
        }

        // ALTER TABLE tableName RENAME COLUMN oldCol TO newCol
        var renameCol = Regex.Match(sql,
            @"ALTER\s+TABLE\s+[""'`\[]?(\w+)[""'`\]]?\s+RENAME\s+COLUMN\s+[""'`\[]?(\w+)[""'`\]]?\s+TO\s+[""'`\[]?(\w+)[""'`\]]?",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (renameCol.Success)
        {
            var tableName = renameCol.Groups[1].Value;
            var oldCol = renameCol.Groups[2].Value;
            var newCol = renameCol.Groups[3].Value;
            if (_tables.TryGetValue(tableName, out var tbl))
                tbl.RenameColumn(oldCol, newCol);
            return;
        }

        // ALTER TABLE tableName ADD [COLUMN] colName TYPE ...
        var addCol = Regex.Match(sql,
            @"ALTER\s+TABLE\s+[""'`\[]?(\w+)[""'`\]]?\s+ADD\s+(?:COLUMN\s+)?[""'`\[]?(\w+)[""'`\]]?\s+(\w+)",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (addCol.Success)
        {
            var tableName = addCol.Groups[1].Value;
            var colName = addCol.Groups[2].Value;
            var typeStr = addCol.Groups[3].Value.ToUpperInvariant();

            // ✅ One shared affinity resolver (see SqlTypeAffinity) instead of a local copy. This legacy
            // path never read the UseSqliteIntegerAffinity opt-in, so integer affinity keeps its
            // historical Int32 mapping here.
            var dataType = SqlTypeAffinity.Resolve(typeStr, useSqliteIntegerAffinity: false);
            if (_tables.TryGetValue(tableName, out var tbl))
            {
                tbl.AddColumn(new ColumnDefinition { Name = colName, DataType = dataType.ToString() });
            }
            return;
        }

        // ALTER TABLE tableName DROP [COLUMN] colName
        var dropCol = Regex.Match(sql,
            @"ALTER\s+TABLE\s+[""'`\[]?(\w+)[""'`\]]?\s+DROP\s+(?:COLUMN\s+)?[""'`\[]?(\w+)[""'`\]]?",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (dropCol.Success)
        {
            var tableName = dropCol.Groups[1].Value;
            var colName = dropCol.Groups[2].Value;
            if (_tables.TryGetValue(tableName, out var tbl))
                tbl.DropColumn(colName);
            return;
        }
    }

    private List<Dictionary<string, object>> ExecutePragmaTableInfo(string tableName)
    {
        var result = new List<Dictionary<string, object>>();
        if (!_tables.TryGetValue(tableName, out var table))
            return result;

        for (int i = 0; i < table.Columns.Count; i++)
        {
            var colName = table.Columns[i];
            var dataType = i < table.ColumnTypes.Count ? table.ColumnTypes[i] : DataType.String;
            var notNull = i < table.IsNotNull.Count && table.IsNotNull[i];
            var isPk = table.PrimaryKeyIndex == i;
            var dflt = (object?)null;
            if (table.DefaultValues is { Count: > 0 } && i < table.DefaultValues.Count)
                dflt = table.DefaultValues[i];

            result.Add(new Dictionary<string, object>
            {
                ["cid"] = i,
                ["name"] = colName,
                ["type"] = DataTypeToSqlName(dataType),
                ["notnull"] = notNull ? 1 : 0,
                ["dflt_value"] = dflt ?? DBNull.Value,
                ["pk"] = isPk ? 1 : 0
            });
        }

        return result;
    }

    private List<Dictionary<string, object>> ExecuteSqliteMasterQuery(string sql)
    {
        // Only handle: SELECT ... FROM sqlite_master WHERE type = 'index' AND name = '...'
        var nameMatch = Regex.Match(sql, @"name\s*=\s*'([^']+)'", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (!nameMatch.Success)
            return [];

        var indexName = nameMatch.Groups[1].Value;
        if (_indexRegistry.TryGetValue(indexName, out var entry))
        {
            return [new Dictionary<string, object> { ["name"] = entry.Name, ["tbl_name"] = entry.TableName, ["type"] = "index" }];
        }

        return [];
    }

    private static string DataTypeToSqlName(DataType dt) => dt switch
    {
        DataType.Integer => "INTEGER",
        DataType.Long => "BIGINT",
        DataType.Real => "REAL",
        DataType.Decimal => "DECIMAL",
        DataType.DateTime => "DATETIME",
        DataType.Blob => "BLOB",
        DataType.Boolean => "BOOLEAN",
        DataType.Guid => "TEXT",
        _ => "TEXT"
    };

    private void ExecuteDeleteInternal(string sql)
    {
        // WHERE is optional here too (2026-09-27, session 73), matching the live parser DeleteRegex. This
        // method has no caller anywhere in the repository at that date, so it is fixed for consistency.
        var regex = new Regex(
            @"DELETE\s+FROM\s+[""'`\[]?(\w+)[""'`\]]?(?:\s+WHERE\s+(.*))?",
            RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
        
        var match = regex.Match(sql);
        if (!match.Success)
        {
            throw new InvalidOperationException($"Invalid DELETE syntax: {sql}");
        }

        var tableName = match.Groups[1].Value.Trim();
        var whereClause = match.Groups[2].Success ? match.Groups[2].Value.Trim() : string.Empty;
        
        if (!_tables.TryGetValue(tableName, out var table))
        {
            throw new InvalidOperationException($"Table '{tableName}' not found");
        }

        table.Delete(whereClause);
    }

    private List<Dictionary<string, object>> ExecuteSelectInternal(string sql, Dictionary<string, object?>? parameters)
    {
        var parser = GetSqlParser();
        return parser.ExecuteQuery(sql, parameters);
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

/// <summary>
/// Tracks a created index in the single-file database for IndexExists() queries.
/// </summary>
internal sealed record IndexRegistryEntry(string Name, string TableName, bool IsUnique);
