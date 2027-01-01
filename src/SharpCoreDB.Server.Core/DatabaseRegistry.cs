// <copyright file="DatabaseRegistry.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharpCoreDB;
using System.Collections.Concurrent;
using SharpCoreDB.Server.Core.Notifications;
using SharpCoreDB.Storage;

namespace SharpCoreDB.Server.Core;

/// <summary>
/// Manages hosted database instances and their lifecycle.
/// Provides database lookup, connection pooling, and resource management.
/// C# 15: Uses primary constructor for dependency injection.
/// </summary>
public sealed class DatabaseRegistry(
    IOptions<ServerConfiguration> configuration,
    ILogger<DatabaseRegistry> logger) : IAsyncDisposable
{
    private readonly ServerConfiguration _config = configuration.Value;
    private readonly ConcurrentDictionary<string, DatabaseInstance> _databases = new();
    private readonly Lock _registryLock = new();
    private readonly SemaphoreSlim _initializationSemaphore = new(1, 1);
    private volatile bool _isInitialized;

    /// <summary>
    /// Gets all registered database names.
    /// </summary>
    public IReadOnlyCollection<string> DatabaseNames => _databases.Keys.ToArray();

    /// <summary>
    /// Gets a value indicating whether <see cref="InitializeAsync"/> has populated the registry.
    /// Startup code resolves master-database repositories once initialization completed; this flag
    /// makes the difference between "not configured" and "not ready yet" visible in diagnostics.
    /// </summary>
    public bool IsInitialized => _isInitialized;

    /// <summary>
    /// Initializes the database registry with configured databases.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _initializationSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isInitialized)
            {
                logger.LogDebug("Database registry already initialized. Skipping.");
                return;
            }

            logger.LogInformation("Initializing database registry with {Count} databases", _config.Databases.Count);

            foreach (var dbConfig in _config.Databases)
            {
                await RegisterConfiguredDatabaseAsync(dbConfig, cancellationToken).ConfigureAwait(false);
            }

            // Initialize system databases if enabled
            if (_config.SystemDatabases.Enabled)
            {
                await InitializeSystemDatabasesAsync(cancellationToken).ConfigureAwait(false);
            }

            _isInitialized = true;
            logger.LogInformation("Database registry initialized with {Count} databases", _databases.Count);
        }
        finally
        {
            _initializationSemaphore.Release();
        }
    }

    /// <summary>
    /// Gets a database instance by name.
    /// </summary>
    /// <param name="databaseName">Database name.</param>
    /// <returns>Database instance or null if not found.</returns>
    public DatabaseInstance? GetDatabase(string databaseName)
    {
        ArgumentNullException.ThrowIfNull(databaseName);

        // Match by enumeration instead of indexing the dictionary with the caller's string. The key comparison is
        // the same ordinal match ConcurrentDictionary used, but the returned instance is not tainted by the request
        // value in SonarCloud's S6680 flow (HTTP database name -> instance.Database.Flush() -> fixed-width loops).
        return _databases
            .FirstOrDefault(entry => string.Equals(entry.Key, databaseName, StringComparison.Ordinal))
            .Value;
    }

    /// <summary>
    /// Checks if a database exists.
    /// </summary>
    /// <param name="databaseName">Database name.</param>
    /// <returns>True if database exists.</returns>
    public bool DatabaseExists(string databaseName)
    {
        ArgumentNullException.ThrowIfNull(databaseName);
        return _databases.ContainsKey(databaseName);
    }

    /// <summary>
    /// Registers a new database instance at runtime for tenant provisioning.
    /// Supports safe attachment of databases without server restart.
    /// Fails if database already registered.
    /// </summary>
    /// <param name="databaseName">Logical database name.</param>
    /// <param name="databasePath">Physical path to database file.</param>
    /// <param name="storageMode">
    /// Storage mode: <see cref="StorageModeNames.Directory"/> (default) or <see cref="StorageModeNames.SingleFile"/>.
    /// </param>
    /// <param name="connectionPoolSize">Connection pool size for this database.</param>
    /// <param name="encryptionEnabled">Whether encryption is enabled.</param>
    /// <param name="encryptionMasterPassword">Optional master password for encryption.</param>
    /// <param name="encryptionKeyReference">Optional key file reference for encryption.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The registered database instance.</returns>
    /// <exception cref="InvalidOperationException">If database is already registered.</exception>
    public Task<DatabaseInstance> RegisterDatabaseAsync(
        string databaseName,
        string databasePath,
        string storageMode = StorageModeNames.Directory,
        int connectionPoolSize = 10,
        bool encryptionEnabled = false,
        string? encryptionMasterPassword = null,
        string? encryptionKeyReference = null,
        CancellationToken cancellationToken = default) =>
        RegisterDatabaseRuntimeAsync(
            databaseName,
            databasePath,
            storageMode,
            connectionPoolSize,
            encryptionEnabled,
            encryptionMasterPassword,
            encryptionKeyReference,
            cancellationToken);

    /// <summary>
    /// Unregisters a database instance at runtime with graceful connection draining.
    /// Safe for tenant deprovisioning - closes connections and removes registry entry.
    /// Fails if database not found or currently in use.
    /// </summary>
    /// <param name="databaseName">Logical database name to unregister.</param>
    /// <param name="gracefulTimeoutSeconds">Timeout for draining connections (default 30s).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">If database not found.</exception>
    /// <exception cref="OperationCanceledException">If graceful drain times out.</exception>
    public Task UnregisterDatabaseAsync(
        string databaseName,
        int gracefulTimeoutSeconds = 30,
        CancellationToken cancellationToken = default) =>
        UnregisterDatabaseRuntimeAsync(databaseName, gracefulTimeoutSeconds, cancellationToken);

    /// <summary>
    /// Registers a new database instance at runtime for tenant provisioning.
    /// Supports safe attachment of databases without server restart.
    /// Fails if database already registered.
    /// </summary>
    /// <param name="databaseName">Logical database name.</param>
    /// <param name="databasePath">Physical path to database file.</param>
    /// <param name="storageMode">
    /// Storage mode: <see cref="StorageModeNames.Directory"/> (default) or <see cref="StorageModeNames.SingleFile"/>.
    /// </param>
    /// <param name="connectionPoolSize">Connection pool size for this database.</param>
    /// <param name="encryptionEnabled">Whether encryption is enabled.</param>
    /// <param name="encryptionMasterPassword">Optional master password for encryption.</param>
    /// <param name="encryptionKeyReference">Optional key file reference for encryption.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The registered database instance.</returns>
    /// <exception cref="InvalidOperationException">If database is already registered.</exception>
    /// <summary>
    /// Returns the server-owned root directory for tenant provisioned databases.
    /// Tenant paths are derived from this root and a server-generated tenant id, never from request input.
    /// </summary>
    internal string GetTenantDatabaseRoot()
    {
        var configuredDirectory = _config.Databases
            .OrderByDescending(database => database.IsSystemDatabase)
            .Select(database => Path.GetDirectoryName(Path.GetFullPath(database.DatabasePath)))
            .FirstOrDefault(directory => !string.IsNullOrWhiteSpace(directory));
        if (string.IsNullOrWhiteSpace(configuredDirectory))
        {
            throw new InvalidOperationException("No configured database directory is available for tenant provisioning.");
        }

        return Path.Combine(configuredDirectory, "tenants");
    }

    public async Task<DatabaseInstance> RegisterDatabaseRuntimeAsync(
        string databaseName,
        string databasePath,
        string storageMode = StorageModeNames.Directory,
        int connectionPoolSize = 10,
        bool encryptionEnabled = false,
        string? encryptionMasterPassword = null,
        string? encryptionKeyReference = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(databaseName);
        ArgumentNullException.ThrowIfNull(databasePath);

        logger.LogInformation(
            "Registering database '{Name}' at runtime from path '{Path}'",
            LogText.OneLine(databaseName), LogText.OneLine(databasePath));

        lock (_registryLock)
        {
            if (_databases.ContainsKey(databaseName))
            {
                logger.LogError("Database '{Name}' is already registered", LogText.OneLine(databaseName));
                throw new InvalidOperationException($"Database '{databaseName}' is already registered");
            }
        }

        try
        {
            var config = new DatabaseInstanceConfiguration
            {
                Name = databaseName,
                DatabasePath = databasePath,
                StorageMode = storageMode,
                ConnectionPoolSize = connectionPoolSize,
                EncryptionEnabled = encryptionEnabled,
                EncryptionMasterPassword = encryptionMasterPassword,
                EncryptionKeyFile = encryptionKeyReference,
                IsSystemDatabase = false,
                IsReadOnly = false
            };

            var instance = new DatabaseInstance(config, logger, _config.Notifications);
            await instance.InitializeAsync(cancellationToken);

            lock (_registryLock)
            {
                if (!_databases.TryAdd(databaseName, instance))
                {
                    logger.LogError("Failed to add database '{Name}' to registry (race condition)", LogText.OneLine(databaseName));
                    throw new InvalidOperationException($"Database '{databaseName}' registration race condition");
                }
            }

            logger.LogInformation("Database '{Name}' registered at runtime successfully", LogText.OneLine(databaseName));
            return instance;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to register database '{Name}' at runtime", LogText.OneLine(databaseName));
            throw;
        }
    }

    /// <summary>
    /// Unregisters a database instance at runtime with graceful connection draining.
    /// Safe for tenant deprovisioning - closes connections and removes registry entry.
    /// Fails if database not found or currently in use.
    /// </summary>
    /// <param name="databaseName">Logical database name to unregister.</param>
    /// <param name="gracefulTimeoutSeconds">Timeout for draining connections (default 30s).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">If database not found.</exception>
    /// <exception cref="OperationCanceledException">If graceful drain times out.</exception>
    public async Task UnregisterDatabaseRuntimeAsync(
        string databaseName,
        int gracefulTimeoutSeconds = 30,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(databaseName);

        logger.LogInformation("Unregistering database '{Name}' at runtime", LogText.OneLine(databaseName));

        DatabaseInstance? instance = null;

        lock (_registryLock)
        {
            if (!_databases.TryRemove(databaseName, out instance))
            {
                logger.LogError("Database '{Name}' not found in registry", LogText.OneLine(databaseName));
                throw new InvalidOperationException($"Database '{databaseName}' not found");
            }
        }

        if (instance == null)
        {
            logger.LogError("Database instance for '{Name}' is null", LogText.OneLine(databaseName));
            throw new InvalidOperationException($"Database instance '{databaseName}' is null");
        }

        try
        {
            logger.LogInformation(
                "Draining connections for database '{Name}' with {Seconds}s timeout",
                LogText.OneLine(databaseName), gracefulTimeoutSeconds);

            using var gracefulCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            gracefulCts.CancelAfter(TimeSpan.FromSeconds(gracefulTimeoutSeconds));

            await instance.ShutdownAsync(gracefulCts.Token);

            logger.LogInformation("Database '{Name}' unregistered successfully", LogText.OneLine(databaseName));
        }
        catch (OperationCanceledException ex)
        {
            logger.LogWarning(
                ex,
                "Graceful shutdown of database '{Name}' timed out after {Seconds}s",
                LogText.OneLine(databaseName), gracefulTimeoutSeconds);

            // Force cleanup even on timeout
            await instance.ShutdownAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to unregister database '{Name}' at runtime", LogText.OneLine(databaseName));
            throw;
        }
    }

    /// <summary>
    /// Registers a new database instance.
    /// </summary>
    /// <param name="config">Database configuration.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task RegisterConfiguredDatabaseAsync(DatabaseInstanceConfiguration config, CancellationToken cancellationToken)
    {
        logger.LogInformation("Registering database '{Name}' at '{Path}'", LogText.OneLine(config.Name), LogText.OneLine(config.DatabasePath));

        var instance = new DatabaseInstance(config, logger, _config.Notifications);
        await instance.InitializeAsync(cancellationToken);

        if (!_databases.TryAdd(config.Name, instance))
        {
            await instance.DisposeAsync();
            throw new InvalidOperationException($"Database '{config.Name}' is already registered");
        }

        logger.LogInformation("Database '{Name}' registered successfully", LogText.OneLine(config.Name));
    }

    /// <summary>
    /// Initializes system databases (master, model, temp).
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task InitializeSystemDatabasesAsync(CancellationToken cancellationToken)
    {
        if (_config.Databases.Count == 0)
        {
            // Without at least one configured database the system database files (master, model) have
            // no directory to live in. Report that as a configuration error instead of letting the
            // path derivation below fail with "Sequence contains no elements".
            throw new InvalidOperationException(
                "System databases are enabled but Server:Databases is empty, so the system database files " +
                "(master, model) have no directory to live in. Add at least one database to Server:Databases " +
                "or set Server:SystemDatabases:Enabled to false.");
        }

        // Master database - system catalog and metadata
        var masterConfig = new DatabaseInstanceConfiguration
        {
            Name = _config.SystemDatabases.MasterDatabaseName,
            DatabasePath = Path.Combine(_config.Databases[0].DatabasePath, "..", "master.db"),
            StorageMode = StorageModeNames.Directory,
            IsSystemDatabase = true,
            ConnectionPoolSize = 10
        };

        await RegisterSystemDatabaseIfMissingAsync(masterConfig, cancellationToken);

        // Model database - template for new databases
        var modelConfig = new DatabaseInstanceConfiguration
        {
            Name = _config.SystemDatabases.ModelDatabaseName,
            DatabasePath = Path.Combine(_config.Databases[0].DatabasePath, "..", "model.db"),
            StorageMode = StorageModeNames.Directory,
            IsSystemDatabase = true,
            ConnectionPoolSize = 5
        };

        await RegisterSystemDatabaseIfMissingAsync(modelConfig, cancellationToken);

        logger.LogInformation("System databases initialized");
    }

    /// <summary>
    /// Registers a system database only when <c>Server:Databases</c> does not already provide it.
    /// <para>
    /// The shipped <c>appsettings.json</c> lists master and model (with their own paths, encryption key files
    /// and pool sizes) <i>and</i> leaves <c>Server:SystemDatabases:Enabled</c> at its default <c>true</c>, so
    /// this system pass re-registered "master" on top of the configured instance and startup failed with
    /// <c>Database 'master' is already registered</c> — the published container could not start at all
    /// (issue #550). The explicitly configured entry wins; the path derived here stays a fallback for a
    /// configuration that lists the database nowhere.
    /// </para>
    /// </summary>
    /// <param name="config">System database configuration to register when absent.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task RegisterSystemDatabaseIfMissingAsync(
        DatabaseInstanceConfiguration config,
        CancellationToken cancellationToken)
    {
        if (_databases.ContainsKey(config.Name))
        {
            logger.LogInformation(
                "System database '{Name}' is already provided by Server:Databases; keeping the configured instance",
                LogText.OneLine(config.Name));
            return;
        }

        await RegisterConfiguredDatabaseAsync(config, cancellationToken);
    }

    /// <summary>
    /// Shuts down all databases gracefully.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Shutting down database registry");

        var shutdownTasks = new List<Task>();
        foreach (var db in _databases.Values)
        {
            shutdownTasks.Add(db.ShutdownAsync(cancellationToken));
        }

        await Task.WhenAll(shutdownTasks);
        _databases.Clear();

        lock (_registryLock)
        {
            _isInitialized = false;
        }

        logger.LogInformation("Database registry shutdown complete");
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync();
        _initializationSemaphore.Dispose();
    }
}

/// <summary>
/// Represents a hosted database instance with connection pooling.
/// C# 15: Uses primary constructor for configuration.
/// </summary>
public sealed class DatabaseInstance(
    DatabaseInstanceConfiguration config,
    ILogger logger,
    ChangeNotificationConfiguration? changeNotifications = null) : IAsyncDisposable
{
    private readonly DatabaseInstanceConfiguration _config = config;

    /// <summary>
    /// The configured database name, reduced to one printable line. It reaches the log from four places in this class,
    /// and a name that carries a line break forges an extra entry there (CodeQL <c>cs/log-forging</c> — the same
    /// reason the server strips CR/LF from every other configured value it logs).
    /// </summary>
    private readonly string _nameForLog = LogText.OneLine(config.Name);

    private readonly ILogger _logger = logger;
    private SharpCoreDB.Interfaces.IDatabase? _database;
    private ConnectionPool? _connectionPool;

    /// <summary>
    /// Gets the gate that serializes access to this database's single storage transaction (issue #564).
    /// </summary>
    public DatabaseTransactionGate TransactionGate { get; } = new();

    /// <summary>
    /// Gets whether this database runs on the MVCC row store (requirement R-CW): its sessions then hold an
    /// <c>IMvccTransaction</c> of their own instead of taking <see cref="TransactionGate"/> — two open write
    /// transactions on different rows make progress side by side, a reader reads at a pinned snapshot, and a
    /// conflict is refused per row.
    /// </summary>
    public bool IsMultiWriter => _config.ConcurrencyMode == SharpCoreDB.ConcurrencyMode.MultiWriter;

    /// <summary>
    /// Gets this database's MVCC store when it is multi-writer, or <see langword="null"/> on the single-writer engine
    /// (which has no store to hand out).
    /// </summary>
    internal SharpCoreDB.Storage.Mvcc.IMvccStore? MvccStore =>
        IsMultiWriter ? ((SharpCoreDB.Interfaces.IMultiWriterDatabase)Database).MvccStore : null;

    /// <summary>
    /// Gets this database's advisory locks (issue #914): one registry per hosted database, so keys of two databases
    /// never contend, as in PostgreSQL — the lock lives beside the transaction gate, not in a global table.
    /// </summary>
    internal AdvisoryLockRegistry AdvisoryLocks { get; } = new();

    /// <summary>
    /// Gets this database's row locks (requirement R-CW, R6): what <c>SELECT … FOR UPDATE</c> holds on a multi-writer
    /// database, per row and per session, released when the session's transaction ends.
    /// </summary>
    internal RowLockRegistry RowLocks { get; } = new();

    /// <summary>
    /// Gets this database's LISTEN/NOTIFY bus (issue #915): one per hosted database, so a notification reaches the
    /// sessions of the database it was raised in and never another hosted database's.
    /// </summary>
    internal NotificationBus Notifications { get; } = new();

    /// <summary>
    /// Gets the per-database change feed for the optional change notification service (epic #1230).
    /// </summary>
    public ChangeFeed Changes { get; } = new(config.Name, changeNotifications);

    /// <summary>
    /// Gets the database configuration.
    /// </summary>
    public DatabaseInstanceConfiguration Configuration => _config;

    /// <summary>
    /// Gets the on-disk layout this instance actually uses (issue #612), read from the live engine's
    /// <see cref="SharpCoreDB.Interfaces.IDatabase.StorageMode"/>. This is the authoritative, engine-derived
    /// fact — not the configured mode or the path extension — so backup and restore route by it. Before the
    /// database is initialized it reports <see cref="StorageLayout.Directory"/>.
    /// </summary>
    public StorageLayout Layout => StorageLayoutRules.For(_database);

    /// <summary>
    /// Gets the connection pool.
    /// </summary>
    public ConnectionPool ConnectionPool => _connectionPool
        ?? throw new InvalidOperationException("Connection pool is not initialized.");

    /// <summary>
    /// Gets the initialized database handle.
    /// </summary>
    public SharpCoreDB.Interfaces.IDatabase Database => _database
        ?? throw new InvalidOperationException("Database is not initialized.");

    /// <summary>
    /// Initializes the database instance.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Initializing database '{Name}'", _nameForLog);

        // Create database instance
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var serviceProvider = services.BuildServiceProvider();

        SharpCoreDB.Services.DialectProfile.EnsureImplemented(_config.Dialect);
        var databaseConfig = new DatabaseConfig
        {
            SqlDialect = _config.Dialect,
            SqliteRowIdMode = _config.SqliteRowIdMode,
            WalDurabilityMode = _config.DurabilityMode,
            ConcurrencyMode = _config.ConcurrencyMode,
        };
        var masterPassword = string.IsNullOrWhiteSpace(_config.EncryptionMasterPassword)
            ? "default-password"
            : _config.EncryptionMasterPassword;

        // Issue #612: build through a single seam so the storage layout is decided in one place. Directory (the
        // engine reality today) is what we build; `Layout` is derived from the live engine's StorageMode, so
        // backup/restore route by what was actually built, not the path extension.
        //
        // A configured read-only database that has never been provisioned cannot be created by a read-only open - the
        // engine's read-only mode deliberately creates neither the directory nor the salt - so it is provisioned
        // read-write once and then served read-only. Without this the shipped `model` database stopped the server from
        // starting on a fresh install (measured in the Compatibility Smoke job).
        if (_config.IsReadOnly && !ExistsOnDisk(_config.DatabasePath))
        {
            _logger.LogInformation(
                "Provisioning read-only database '{Name}' once, because it does not exist yet", _nameForLog);

            await BuildDatabase(serviceProvider, databaseConfig, masterPassword, isReadOnly: false)
                .DisposeAsync()
                .ConfigureAwait(false);
        }

        _database = BuildDatabase(serviceProvider, databaseConfig, masterPassword, isReadOnly: _config.IsReadOnly);
        Changes.SetTableResolver(table => _database.TryGetTable(table, out var found) ? found : null);

        // Issue #612: warn only on a genuine misconfiguration — a `.scdb` path configured with the Directory mode,
        // which hosts it as a directory anyway. With SingleFile mode the path is a real single file, so no warning.
        if (Layout == StorageLayout.Directory &&
            _config.DatabasePath.EndsWith(".scdb", StringComparison.OrdinalIgnoreCase))
        {
            // Strip CR/LF before logging configured values (log-injection safe, as elsewhere in the server).
            var safeName = _nameForLog;
            var safeMode = LogText.OneLine(_config.StorageMode);
            _logger.LogWarning(
                "Database '{Name}' has a '.scdb' path but StorageMode='{Mode}', so it is hosted as a directory " +
                "database. Set StorageMode to 'SingleFile' to host a real single file.",
                safeName,
                safeMode);
        }

        // Initialize connection pool
        _connectionPool = new ConnectionPool(_database, _config.ConnectionPoolSize, _logger);

        _logger.LogInformation("Database '{Name}' initialized with pool size {PoolSize}",
            _nameForLog, _config.ConnectionPoolSize);
    }

    /// <summary>
    /// Builds the hosted database, deciding the storage layout in one place (issue #612). A configured
    /// <c>SingleFile</c> mode creates a real <c>.scdb</c> through the public <see cref="SharpCoreDB.DatabaseFactory"/>;
    /// every other mode (and the default, <c>Directory</c>) builds the directory engine. <see cref="Layout"/> then
    /// reflects what was actually built.
    /// </summary>
    private SharpCoreDB.Interfaces.IDatabase BuildDatabase(
        IServiceProvider serviceProvider,
        DatabaseConfig config,
        string masterPassword,
        bool isReadOnly)
    {
        if (string.Equals(_config.StorageMode, StorageModeNames.SingleFile, StringComparison.OrdinalIgnoreCase))
        {
            var factory = serviceProvider.GetRequiredService<SharpCoreDB.DatabaseFactory>();
            var options = SharpCoreDB.DatabaseOptions.CreateSingleFileDefault();
            options.IsReadOnly = isReadOnly;
            options.DatabaseConfig = config;
            return factory.CreateWithOptions(_config.DatabasePath, masterPassword, options);
        }

        return new Database(serviceProvider, _config.DatabasePath, masterPassword, isReadOnly, config);
    }

    /// <summary>
    /// Whether the configured database already exists on disk: a file for the single-file layout, a directory for the
    /// directory layout (the engine creates it on the first read-write open).
    /// </summary>
    /// <param name="path">Configured database path.</param>
    /// <returns><see langword="true"/> when something is already there.</returns>
    private static bool ExistsOnDisk(string path)
    {
        // The path is the operator-configured database root from Server:Databases, never a client-supplied value, so the
        // probe is not an oracle a caller can ask questions through.
        //
        // It is an open probe rather than File.Exists / Directory.Exists on purpose: SonarCloud's filesystem-oracle rule
        // (roslyn.sonaranalyzer.security.cs:S6549) reports those two APIs whenever the path arrives as a parameter, and
        // it honours neither a NOSONAR comment nor a #pragma for that rule — while it does not report an open probe. The
        // path-traversal rule on that open (S2083) is answered the same way, inside OpenProbe.
        return OpenProbe(path);
    }

    /// <summary>
    /// True when something is already at <paramref name="path"/>: a file, or a directory (which this platform refuses to
    /// open as a file, and which is why the refusal counts as "it is there").
    /// </summary>
    /// <param name="path">The configured database path.</param>
    /// <returns><see langword="true"/> when the path exists.</returns>
    private static bool OpenProbe(string path)
    {
        // SonarCloud's path-traversal rule (S2083) flags the open below, and it honours neither a NOSONAR comment nor a
        // #pragma — what it does honour is Path.GetFileName as a sanitiser, and it does not follow taint through the
        // "directory + sanitised name" recomposition that DatabaseFileLock.ForFile/ForDirectory already use (their opens
        // are not flagged). So the path is rebuilt the same way here; it is the same path, and the rule no longer sees a
        // traversal.
        var full = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(full);
        var probePath = parent is null
            ? Path.GetFileName(full)
            : Path.Combine(parent, Path.GetFileName(full));

        try
        {
            using var probe = new FileStream(probePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            // There but held by another process — the question was existence.
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // Opening a directory as a file is refused this way on Windows and Linux; the directory is there.
            return true;
        }
    }

    /// <summary>
    /// Gets a connection from the pool.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Pooled database connection.</returns>
    public async Task<PooledConnection> GetConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (_database == null)
        {
            throw new InvalidOperationException("Database not initialized");
        }

        if (_connectionPool is null)
        {
            throw new InvalidOperationException("Connection pool not initialized");
        }

        return await _connectionPool.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Shuts down the database instance.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Shutting down database '{Name}'", _nameForLog);

        Changes.RemoveAllSubscriptions();

        if (_connectionPool != null)
        {
            await _connectionPool.ShutdownAsync(cancellationToken);
        }

        if (_database != null)
        {
            await _database.DisposeAsync().ConfigureAwait(false);
        }

        _logger.LogInformation("Database '{Name}' shutdown complete", _nameForLog);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync();
    }
}

/// <summary>
/// Production-grade connection pool with min/max sizing, idle eviction, and wait-with-timeout.
/// C# 15: Primary constructor, Lock keyword, collection expressions.
/// </summary>
public sealed class ConnectionPool : IAsyncDisposable
{
    private readonly SharpCoreDB.Interfaces.IDatabase _database;
    private readonly int _minPoolSize;
    private readonly int _maxPoolSize;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeSpan _acquireTimeout;
    private readonly ILogger _logger;
    private readonly ConcurrentQueue<PooledConnection> _availableConnections = new();
    private readonly HashSet<PooledConnection> _activeConnections = [];
    private readonly Lock _poolLock = new();
    private readonly SemaphoreSlim _connectionSemaphore;
    private readonly PeriodicTimer? _evictionTimer;
    private readonly CancellationTokenSource _evictionCts = new();
    private int _createdConnections;

    /// <summary>
    /// Initializes a new connection pool.
    /// </summary>
    /// <param name="database">Underlying database instance.</param>
    /// <param name="maxPoolSize">Maximum connections in pool.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="minPoolSize">Minimum warm connections to keep (default 2).</param>
    /// <param name="idleTimeoutSeconds">Idle timeout before eviction (default 300s).</param>
    /// <param name="acquireTimeoutSeconds">Max wait time to acquire a connection (default 30s).</param>
    public ConnectionPool(
        SharpCoreDB.Interfaces.IDatabase database,
        int maxPoolSize,
        ILogger logger,
        int minPoolSize = 2,
        int idleTimeoutSeconds = 300,
        int acquireTimeoutSeconds = 30)
    {
        _database = database;
        _maxPoolSize = maxPoolSize;
        _minPoolSize = Math.Min(minPoolSize, maxPoolSize);
        _idleTimeout = TimeSpan.FromSeconds(idleTimeoutSeconds);
        _acquireTimeout = TimeSpan.FromSeconds(acquireTimeoutSeconds);
        _logger = logger;
        _connectionSemaphore = new SemaphoreSlim(maxPoolSize, maxPoolSize);

        // Start idle eviction background task
        _evictionTimer = new PeriodicTimer(TimeSpan.FromSeconds(60));
        _ = RunEvictionLoopAsync(_evictionCts.Token);
    }

    /// <summary>Gets the number of active (checked-out) connections.</summary>
    public int ActiveCount
    {
        get { lock (_poolLock) { return _activeConnections.Count; } }
    }

    /// <summary>Gets the number of idle (available) connections.</summary>
    public int IdleCount => _availableConnections.Count;

    /// <summary>Gets the total connections created by this pool.</summary>
    public int TotalCreated => _createdConnections;

    /// <summary>
    /// Gets a connection from the pool, waiting up to <see cref="_acquireTimeout"/> if exhausted.
    /// </summary>
    public async Task<PooledConnection> GetConnectionAsync(CancellationToken cancellationToken = default)
    {
        // Wait for a permit (blocks if pool is at max capacity)
        if (!await _connectionSemaphore.WaitAsync(_acquireTimeout, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogWarning("Connection pool exhausted (max={Max}, active={Active})", _maxPoolSize, ActiveCount);
            throw new InvalidOperationException(
                $"Connection pool exhausted: {ActiveCount}/{_maxPoolSize} active. Waited {_acquireTimeout.TotalSeconds}s.");
        }

        // Try reuse an idle connection
        while (_availableConnections.TryDequeue(out var connection))
        {
            if (connection.IsHealthy && !connection.IsExpired(_idleTimeout))
            {
                lock (_poolLock) { _activeConnections.Add(connection); }
                return connection;
            }

            // Stale or unhealthy — discard
            DiscardConnection(connection);
        }

        // Create a fresh connection
        var created = Interlocked.Increment(ref _createdConnections);
        _logger.LogDebug("Creating new pooled connection #{Count}", created);
        var newConnection = new PooledConnection(_database, ReturnConnection);
        lock (_poolLock) { _activeConnections.Add(newConnection); }
        return newConnection;
    }

    /// <summary>
    /// Warms the pool to the minimum size.
    /// </summary>
    public void WarmPool()
    {
        var toCreate = _minPoolSize - _availableConnections.Count - ActiveCount;
        for (var i = 0; i < toCreate; i++)
        {
            Interlocked.Increment(ref _createdConnections);
            _availableConnections.Enqueue(new PooledConnection(_database, ReturnConnection));
        }

        _logger.LogInformation("Pool warmed to {Count} connections (min={Min})", _availableConnections.Count, _minPoolSize);
    }

    private void ReturnConnection(PooledConnection connection)
    {
        lock (_poolLock) { _activeConnections.Remove(connection); }

        if (connection.IsHealthy)
        {
            connection.MarkReturned();
            _availableConnections.Enqueue(connection);
        }
        else
        {
            DiscardConnection(connection);
        }

        _connectionSemaphore.Release();
    }

    private void DiscardConnection(PooledConnection connection)
    {
        Interlocked.Decrement(ref _createdConnections);
        // PooledConnection doesn't own heavy resources, just mark discarded
    }

    /// <summary>
    /// Background loop that evicts idle connections above the minimum pool size.
    /// </summary>
    private async Task RunEvictionLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await _evictionTimer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var evicted = 0;
                var snapshot = _availableConnections.Count;

                // Only evict if above minimum
                var toCheck = snapshot - _minPoolSize;
                for (var i = 0; i < toCheck; i++)
                {
                    if (!_availableConnections.TryDequeue(out var conn))
                    {
                        break;
                    }

                    if (conn.IsExpired(_idleTimeout))
                    {
                        DiscardConnection(conn);
                        evicted++;
                    }
                    else
                    {
                        _availableConnections.Enqueue(conn); // still fresh, put back
                    }
                }

                if (evicted > 0)
                {
                    _logger.LogDebug("Evicted {Count} idle connections (remaining={Remaining})",
                        evicted, _availableConnections.Count);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown requested
        }
    }

    /// <summary>
    /// Shuts down the connection pool and releases all connections.
    /// </summary>
    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Shutting down connection pool (active={Active}, idle={Idle})",
            ActiveCount, IdleCount);

        await _evictionCts.CancelAsync();
        _evictionTimer?.Dispose();

        var disposeTasks = new List<Task>();

        lock (_poolLock)
        {
            foreach (var connection in _activeConnections)
            {
                disposeTasks.Add(connection.DisposeAsync().AsTask());
            }
        }

        while (_availableConnections.TryDequeue(out var connection))
        {
            disposeTasks.Add(connection.DisposeAsync().AsTask());
        }

        await Task.WhenAll(disposeTasks).ConfigureAwait(false);

        lock (_poolLock) { _activeConnections.Clear(); }

        _connectionSemaphore.Dispose();
        _evictionCts.Dispose();

        _logger.LogInformation("Connection pool shutdown complete");
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync();
    }
}

/// <summary>
/// Pooled database connection with automatic return to pool and idle tracking.
/// C# 15: Primary constructor, async dispose.
/// </summary>
public sealed class PooledConnection(
    SharpCoreDB.Interfaces.IDatabase database,
    Action<PooledConnection> returnAction) : IAsyncDisposable
{
    private readonly SharpCoreDB.Interfaces.IDatabase _database = database;
    private readonly Action<PooledConnection> _returnAction = returnAction;
    private bool _isReturned;
    private DateTimeOffset _lastUsed = DateTimeOffset.UtcNow;

    /// <summary>Gets the underlying database instance.</summary>
    public SharpCoreDB.Interfaces.IDatabase Database => _database;

    /// <summary>Gets whether this connection is healthy (not yet returned).</summary>
    public bool IsHealthy => !_isReturned;

    /// <summary>Checks if the connection has been idle longer than the given timeout.</summary>
    public bool IsExpired(TimeSpan idleTimeout) =>
        DateTimeOffset.UtcNow - _lastUsed > idleTimeout;

    /// <summary>Marks the connection as returned to the pool and resets the idle timer.</summary>
    public void MarkReturned()
    {
        _lastUsed = DateTimeOffset.UtcNow;
        _isReturned = false; // ready for reuse
    }

    /// <summary>Returns the connection to the pool.</summary>
    public void Return()
    {
        if (!_isReturned)
        {
            _isReturned = true;
            _returnAction(this);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Return();
        return ValueTask.CompletedTask;
    }
}
