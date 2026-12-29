using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using SharpCoreDB.Interfaces;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Services;
using SharpCoreDB.Storage.Mvcc;

namespace SharpCoreDB.Data.Provider;

/// <summary>
/// Represents a connection to a SharpCoreDB database.
/// Connection string format: "Path=C:\data\mydb.scdb;Password=secret"
/// </summary>
public sealed class SharpCoreDBConnection : DbConnection
{
    private ConnectionState _state;
    private IDatabase? _database;
    private string _connectionString = string.Empty;
    private string? _dataSource;
    private string? _password;
    private bool _readOnly;
    private SqlDialectKind _dialect = SqlDialectKind.Native;
    private SqliteRowIdMode _sqliteRowIdMode = SqliteRowIdMode.NativeUlid;
    private ConcurrencyMode _concurrencyMode = ConcurrencyMode.SingleWriter;

    /// <summary>
    /// Set when this connection owns its database instance instead of borrowing a pooled one — a read-only connection
    /// does, so that every open reads the current data.
    /// </summary>
    private System.IDisposable? _ownedServices;

    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBConnection"/> class.
    /// </summary>
    public SharpCoreDBConnection()
    {
        _state = ConnectionState.Closed;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBConnection"/> class with a connection string.
    /// </summary>
    /// <param name="connectionString">Connection string in format: Path=..;Password=..</param>
    public SharpCoreDBConnection(string connectionString) : this()
    {
        ConnectionString = connectionString;
    }

    /// <summary>
    /// Gets or sets the connection string.
    /// </summary>
    [AllowNull]
    public override string ConnectionString
    {
        get => _connectionString;
        set
        {
            if (_state != ConnectionState.Closed)
                throw new InvalidOperationException("Cannot change connection string while connection is open.");

            _connectionString = value ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(value))
            {
                ParseConnectionString(value);
            }
        }
    }

    /// <summary>
    /// Gets the name of the current database (the database file path).
    /// </summary>
    public override string Database => _dataSource ?? string.Empty;

    /// <summary>
    /// Gets the data source (the database file path).
    /// </summary>
    public override string DataSource => _dataSource ?? string.Empty;

    /// <summary>
    /// Gets the password the pool is keyed by: the caller's password, or the "default" the provider opens with when
    /// none is given. Release uses the same value, so the reference count cannot leak on a password-less connection.
    /// </summary>
    private string PoolKeyPassword => _password ?? "default";

    /// <summary>
    /// Gets the server version.
    /// </summary>
    /// <remarks>
    /// This is the released version of the provider assembly, three components (<c>2.3.12</c>), not the
    /// <c>1.0.0</c> literal every release shipped with: a database tool displays the value and decides on it
    /// (issue #676).
    /// </remarks>
    public override string ServerVersion => $"SharpCoreDB {ProductVersion}";

    /// <summary>The released version of this assembly, in three components.</summary>
    private static readonly string ProductVersion =
        typeof(SharpCoreDBConnection).Assembly.GetName().Version is { } version
            ? version.ToString(3)
            : "0.0.0";

    private const string ColumnsCollectionName = "COLUMNS";
    private const string ColumnNameColumn = "COLUMN_NAME";
    private const string TableNameColumn = "TABLE_NAME";
    private const string StringProviderType = "String";

    /// <summary>
    /// Gets the current state of the connection.
    /// </summary>
    public override ConnectionState State => _state;

    /// <summary>
    /// Gets the underlying SharpCoreDB database instance.
    /// </summary>
    public IDatabase? DbInstance => _database;

    /// <summary>
    /// The multi-writer transaction this connection opened itself (issue #927). A multi-writer database runs each
    /// transaction on its MVCC store; the connection owns the handle, so a second connection never joins it, and every
    /// command on this connection runs inside <see cref="EnterMvccScope"/>.
    /// </summary>
    internal IMvccTransaction? MvccTransaction { get; set; }

    /// <summary>Gets a value indicating whether the open database is a multi-writer one.</summary>
    internal bool IsMultiWriterDatabase =>
        _database is IMultiWriterDatabase { ConcurrencyMode: ConcurrencyMode.MultiWriter };

    /// <summary>The open database's MVCC store, when it is a multi-writer database.</summary>
    internal IMvccStore? MvccStore => (_database as IMultiWriterDatabase)?.MvccStore;

    /// <summary>
    /// The ambient MVCC scope a command on this connection must run in, or <see langword="null"/> when the connection
    /// has no multi-writer transaction open.
    /// </summary>
    /// <returns>The scope, or <see langword="null"/>.</returns>
    internal IDisposable? EnterMvccScope() => MvccTransaction is { } transaction ? MvccContext.Use(transaction) : null;

    /// <summary>
    /// Runs a <c>BEGIN</c> / <c>COMMIT</c> / <c>ROLLBACK</c> statement against the connection's own multi-writer
    /// transaction (issue #927) instead of the engine's single-writer batch-update path, which touched no
    /// <see cref="MvccTable"/> and silently undid nothing.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <param name="affected">The affected-row count to report (0).</param>
    /// <returns><see langword="true"/> when the statement was a transaction statement and has been executed here.</returns>
    internal bool TryHandleMvccTransactionStatement(string sql, out int affected)
    {
        affected = 0;
        if (!IsMultiWriterDatabase)
        {
            return false;
        }

        switch (SqlTransactionStatement.Classify(sql))
        {
            case SqlTransactionStatement.TransactionStatementKind.Begin:
                if (MvccTransaction is not null)
                {
                    throw new InvalidOperationException("A transaction is already active on this connection.");
                }

                MvccTransaction = MvccStore!.Begin();
                return true;

            case SqlTransactionStatement.TransactionStatementKind.Commit:
                EndMvccTransaction(commit: true);
                return true;

            case SqlTransactionStatement.TransactionStatementKind.Rollback:
                EndMvccTransaction(commit: false);
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Ends the connection's multi-writer transaction: commits it, or rolls it back. A commit that fails is rolled
    /// back before the failure is reported, and the handle is always released.
    /// </summary>
    /// <param name="commit">Whether to commit (<see langword="true"/>) or roll back.</param>
    internal void EndMvccTransaction(bool commit)
    {
        if (MvccTransaction is not { } transaction)
        {
            throw new InvalidOperationException(
                commit ? "No transaction is active on this connection to commit." : "No transaction is active on this connection to roll back.");
        }

        MvccTransaction = null;
        try
        {
            if (commit)
            {
                transaction.Commit();
            }
            else
            {
                transaction.Rollback();
            }
        }
        catch when (commit)
        {
            try
            {
                transaction.Rollback();
            }
            catch (Exception)
            {
                // The commit's failure is the one reported; a failed rollback must not replace it.
            }

            throw;
        }
        finally
        {
            transaction.Dispose();
        }
    }

    /// <summary>
    /// Gets how this connection opens the database (requirement R-CW): <see cref="ConcurrencyMode.SingleWriter"/>
    /// (the default) or <see cref="ConcurrencyMode.MultiWriter"/> (directory layout only, MVCC row store).
    /// Read from the connection string's <c>ConcurrencyMode</c> option.
    /// </summary>
    public ConcurrencyMode ConcurrencyMode => _concurrencyMode;

    /// <summary>
    /// Executes a parameterised batch of one canonical UPDATE or DELETE shape through the
    /// prepared-statement path: the database classifies the SQL template <b>once</b> and binds each row's
    /// parameters, instead of re-parsing a raw statement per row (measured ~4,7× the raw
    /// <c>ExecuteBatchSQL</c> path on the benchmark schema). Delegates to
    /// <see cref="IDatabase.ExecuteBatchPrepared"/>, so ADO.NET, Dapper and linq2DB callers can use the
    /// prepared path through the connection.
    /// </summary>
    /// <param name="sqlTemplate">The parameterised canonical UPDATE or DELETE template.</param>
    /// <param name="parameterSets">One parameter dictionary (keyed by <c>@name</c>) per row.</param>
    /// <returns>The number of rows matched, updated or deleted.</returns>
    public int ExecuteBatchPrepared(string sqlTemplate, IReadOnlyList<Dictionary<string, object?>> parameterSets)
    {
        if (_state != ConnectionState.Open || _database is null)
        {
            throw new InvalidOperationException("The connection must be open to execute a prepared batch.");
        }

        return _database.ExecuteBatchPrepared(sqlTemplate, parameterSets);
    }

    /// <summary>
    /// Changes the current database. Not supported by SharpCoreDB.
    /// </summary>
    public override void ChangeDatabase(string databaseName)
    {
        throw new NotSupportedException("SharpCoreDB does not support changing databases. Create a new connection instead.");
    }

    /// <summary>
    /// Opens the database connection.
    /// Uses a pool to share database instances across multiple connections,
    /// preventing file locking issues that occur when each connection creates its own instance.
    /// </summary>
    public override void Open()
    {
        if (_state == ConnectionState.Open)
            return;

        if (string.IsNullOrWhiteSpace(_dataSource))
            throw new InvalidOperationException("Connection string must specify a Path.");

        try
        {
            _state = ConnectionState.Connecting;

            // Issue #676 item 4: a path that exists but is not a SharpCoreDB database used to "open" without an error,
            // so a tool that listed a folder could not tell a database from a text file. The probe is read-only and
            // creates nothing; a path that does not exist yet is a database about to be created, and is let through.
            var identity = SharpCoreDB.Storage.DatabaseProbe.Identify(_dataSource);
            if (!identity.IsDatabase && !identity.MayCreate)
            {
                throw new SharpCoreDBException(
                    $"'{_dataSource}' is not a SharpCoreDB database. {identity.Detail}",
                    SharpCoreDBErrorCode.NotADatabase);
            }

            // A version this build would have to migrate cannot be migrated read-only, and saying so up front beats the
            // engine's migration refusal (issue #676 item 3's "format version not supported").
            if (identity.IsDatabase && !identity.IsFormatVersionSupported && _readOnly)
            {
                throw new SharpCoreDBException(
                    $"'{_dataSource}' is format version {identity.FormatVersion}, which a read-only connection cannot " +
                    $"migrate. {identity.Detail} Open it read-write once, or open it with another build.",
                    SharpCoreDBErrorCode.UnsupportedFormatVersion);
            }

            // Acquire database instance from pool (or create new one)
            var password = PoolKeyPassword;
            var config = BuildConfig();

            if (_readOnly)
            {
                // A read-only connection is deliberately not pooled. A pooled instance answers from the state it opened,
                // so a second open would hand back a stale snapshot once another instance has written. One fresh
                // instance per open costs a schema read and always shows the data as it is now.
                (_database, _ownedServices) = SharedDatabasePool.CreateUnpooled(
                    _dataSource, password, readOnly: true, config);
            }
            else
            {
                _database = SharedDatabasePool.Instance.AcquireInstance(
                    _dataSource,
                    password,
                    _connectionString,
                    _readOnly,
                    config);
            }

            _state = ConnectionState.Open;
        }
        catch (Exception ex)
        {
            _state = ConnectionState.Broken;

            // A refusal this provider already knows the cause of (issue #676 items 3 and 4) passes straight through: it
            // carries the code a tool branches on, and wrapping it would lose nothing but add a second prefix.
            if (ex is SharpCoreDBException alreadyCoded && alreadyCoded.Code != SharpCoreDBErrorCode.Unknown)
            {
                throw;
            }

            // A declared but unimplemented dialect profile (Phase 3/4) reports its actionable NotSupportedException
            // directly instead of being wrapped as an opaque open failure.
            if (ex is NotSupportedException)
            {
                throw;
            }

            // Provide clear error message if sqlite_master is mentioned
            if (ex.Message.Contains("sqlite_master", StringComparison.OrdinalIgnoreCase))
            {
                throw new SharpCoreDBException(
                    "SharpCoreDB is not SQLite. The error 'Table sqlite_master does not exist' indicates that " +
                    "some tooling or code is trying to query SQLite system tables. " +
                    "SharpCoreDB uses its own metadata system via IMetadataProvider. " +
                    $"Original error: {ex.Message}", ex);
            }

            throw new SharpCoreDBException(
                $"Failed to open connection to SharpCoreDB: {ex.Message}",
                ClassifyOpenFailure(ex),
                ex);
        }
    }

    /// <summary>
    /// Turns an open failure into the code a tool branches on (issue #676 item 3): a typed engine refusal wins, and the
    /// one case the engine cannot decide — an undecryptable database, which means "needs a password" when none was given
    /// and "wrong password" when one was — is decided here, because only the provider knows whether a password was
    /// supplied.
    /// </summary>
    /// <param name="exception">The failure raised by the pool or the engine.</param>
    /// <returns>The error code.</returns>
    private SharpCoreDBErrorCode ClassifyOpenFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case DatabaseInUseException:
                    return SharpCoreDBErrorCode.DatabaseInUse;
                case ReadOnlyDatabaseException:
                    return SharpCoreDBErrorCode.ReadOnlyViolation;
                case DatabasePasswordIncorrectException:
                    return string.IsNullOrWhiteSpace(_password)
                        ? SharpCoreDBErrorCode.PasswordRequired
                        : SharpCoreDBErrorCode.PasswordIncorrect;
                // The single-file layout decrypts its header and block registry before the metadata is read, so a wrong
                // password surfaces as a cryptographic failure rather than as the metadata message. Both mean the same
                // thing to the caller: the key derived from this password does not open this database.
                case System.Security.Cryptography.CryptographicException:
                    return string.IsNullOrWhiteSpace(_password)
                        ? SharpCoreDBErrorCode.PasswordRequired
                        : SharpCoreDBErrorCode.PasswordIncorrect;
                case UnsupportedDatabaseFormatException:
                    return SharpCoreDBErrorCode.UnsupportedFormatVersion;
                case SharpCoreDBException coded when coded.Code != SharpCoreDBErrorCode.Unknown:
                    return coded.Code;
                default:
                    break;
            }
        }

        // The pool refuses a second writer with a message rather than an exception type of its own, and that is the
        // other half of "another process (or connection) holds this database".
        return exception.Message.Contains("one writer per", StringComparison.OrdinalIgnoreCase) ||
               exception.Message.Contains("already open by another process", StringComparison.OrdinalIgnoreCase)
            ? SharpCoreDBErrorCode.DatabaseInUse
            : SharpCoreDBErrorCode.Unknown;
    }

    /// <summary>
    /// Asynchronously opens the database connection.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous open operation.</returns>
    public override Task OpenAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Open();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Closes the database connection.
    /// Releases the reference to the database instance in the pool.
    /// When all connections are closed, the instance is disposed and removed from the pool.
    /// </summary>
    public override void Close()
    {
        if (_state == ConnectionState.Closed)
            return;

        try
        {
            // A connection that goes away without committing rolls its multi-writer transaction back (issue #927), so
            // no version or row claim of an abandoned transaction is left behind.
            if (MvccTransaction is not null)
            {
                try
                {
                    EndMvccTransaction(commit: false);
                }
                catch (Exception)
                {
                    MvccTransaction = null;
                }
            }

            // Issue #1097: a connection that goes away with a single-writer transaction still open rolls it back, as
            // SQLite does when a connection with an open transaction closes. The transaction used to stay alive on
            // the pooled instance: the next BEGIN failed with "Batch update already active", and an uncommitted
            // UPDATE survived the close and was even kept by a later reopen.
            if (_database is { IsBatchUpdateActive: true })
            {
                try
                {
                    switch (_database)
                    {
                        case SharpCoreDB.Database directoryDatabase:
                            directoryDatabase.CancelBatchUpdateKeepingRecoveryImage();
                            break;
                        case SharpCoreDB.SingleFileDatabase singleFileDatabase:
                            singleFileDatabase.CancelBatchUpdateKeepingRecoveryImage();
                            break;
                        default:
                            _database.CancelBatchUpdate();
                            break;
                    }
                }
                catch (Exception)
                {
                    // The close still has to release the connection; the rollback failure surfaces on the next use.
                }
            }

            // Release the instance this connection holds: a read-only one owns its instance and disposes it here, so the
            // next open reads the data as it is then; a read-write one returns to the pool.
            if (_ownedServices is not null)
            {
                _database?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                _ownedServices.Dispose();
                _ownedServices = null;
            }
            else if (_database != null && !string.IsNullOrWhiteSpace(_dataSource))
            {
                SharedDatabasePool.Instance.ReleaseInstance(_dataSource, PoolKeyPassword, _readOnly, BuildConfig());
            }
            
            _database = null;
            _state = ConnectionState.Closed;
        }
        catch (Exception ex)
        {
            _state = ConnectionState.Broken;
            throw new SharpCoreDBException("Failed to close connection.", ex);
        }
    }

    /// <summary>
    /// Asynchronously closes the database connection.
    /// </summary>
    /// <returns>A task representing the asynchronous close operation.</returns>
    public override Task CloseAsync()
    {
        Close();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Begins a database transaction.
    /// </summary>
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
    {
        if (_state != ConnectionState.Open)
            throw new InvalidOperationException("Connection must be open to begin a transaction.");

        return new SharpCoreDBTransaction(this, isolationLevel);
    }

    /// <summary>
    /// Creates a new command associated with this connection.
    /// </summary>
    protected override DbCommand CreateDbCommand()
    {
        return new SharpCoreDBCommand
        {
            Connection = this
        };
    }

    /// <summary>
    /// Gets schema information for the database (for SSMS browsing).
    /// </summary>
    public override DataTable GetSchema()
    {
        return GetSchema("MetaDataCollections");
    }

    /// <summary>
    /// Gets schema information for a specific collection.
    /// </summary>
    public override DataTable GetSchema(string collectionName)
    {
        if (_state != ConnectionState.Open)
            throw new InvalidOperationException("Connection must be open to retrieve schema information.");

        return collectionName.ToUpperInvariant() switch
        {
            "METADATACOLLECTIONS" => GetMetaDataCollectionsSchema(),
            "TABLES" => GetTablesSchema(),
            ColumnsCollectionName => GetColumnsSchema(),
            // Issue #574: the provider exposed tables and columns only, so a schema tool could not see a foreign key
            // or a CHECK constraint and had to mark its generated DDL "approximate".
            "CONSTRAINTS" => GetConstraintsSchema(null),
            "FOREIGNKEYS" => GetForeignKeysSchema(null),
            "CHECKCONSTRAINTS" => GetCheckConstraintsSchema(null),
            "TABLESCRIPTS" => GetTableScriptsSchema(null),
            // Issues #570/#658: views and stored procedures are catalog objects, so the provider reports them too.
            "VIEWS" => GetViewsSchema(),
            "PROCEDURES" => GetProceduresSchema(),
            // Issue #676: a schema tool asks for these three before it asks for anything else, and all three used to throw
            // even though the engine could answer.
            "INDEXES" => GetIndexesSchema(null),
            "DATATYPES" => GetDataTypesSchema(),
            _ => throw new ArgumentException($"The requested collection '{collectionName}' is not defined.", nameof(collectionName))
        };
    }

    /// <summary>
    /// Gets schema information for a specific collection with restrictions.
    /// </summary>
    public override DataTable GetSchema(string collectionName, string?[] restrictionValues)
    {
        if (_state != ConnectionState.Open)
            throw new InvalidOperationException("Connection must be open to retrieve schema information.");

        var upper = collectionName.ToUpperInvariant();
        if (upper == ColumnsCollectionName)
        {
            // Issue #676: no restriction means every column in the database, not zero rows.
            var tableName = restrictionValues.Length > 0 ? restrictionValues[0] : null;
            return GetColumnsSchema(string.IsNullOrWhiteSpace(tableName) ? null : tableName);
        }

        if ((upper is "CONSTRAINTS" or "FOREIGNKEYS" or "CHECKCONSTRAINTS" or "TABLESCRIPTS" or "INDEXES") &&
            restrictionValues.Length > 0 &&
            !string.IsNullOrWhiteSpace(restrictionValues[0]))
        {
            var tableName = restrictionValues[0];
            return upper switch
            {
                "CONSTRAINTS" => GetConstraintsSchema(tableName),
                "FOREIGNKEYS" => GetForeignKeysSchema(tableName),
                "CHECKCONSTRAINTS" => GetCheckConstraintsSchema(tableName),
                "INDEXES" => GetIndexesSchema(tableName),
                _ => GetTableScriptsSchema(tableName),
            };
        }

        return GetSchema(collectionName);
    }

    private static DataTable GetMetaDataCollectionsSchema()
    {
        var table = new DataTable("MetaDataCollections");
        table.Columns.Add("CollectionName", typeof(string));
        table.Columns.Add("NumberOfRestrictions", typeof(int));
        table.Columns.Add("NumberOfIdentifierParts", typeof(int));

        table.Rows.Add("MetaDataCollections", 0, 0);
        table.Rows.Add("Tables", 1, 1);
        table.Rows.Add("Columns", 2, 2);
        // Issue #574: constraints and the round-trip script are part of the schema surface a tool walks.
        table.Rows.Add("Constraints", 1, 1);
        table.Rows.Add("ForeignKeys", 1, 1);
        table.Rows.Add("CheckConstraints", 1, 1);
        table.Rows.Add("TableScripts", 1, 1);
        // Issue #658: a procedure is a catalog object like a table, and a view had the same gap since #570 — a
        // schema tool walking MetaDataCollections saw neither, so its object tree stopped at tables.
        table.Rows.Add("Views", 0, 0);
        table.Rows.Add("Procedures", 0, 0);
        // Issue #676: a tool walks this list to discover what it may ask for; Indexes and DataTypes were missing from it,
        // which is why their absence went unnoticed until a tool asked for them by name.
        table.Rows.Add("Indexes", 1, 1);
        table.Rows.Add("DataTypes", 0, 0);

        return table;
    }

    private DataTable GetTablesSchema()
    {
        var table = new DataTable("Tables");
        table.Columns.Add(TableNameColumn, typeof(string));
        table.Columns.Add("TABLE_TYPE", typeof(string));

        if (_database is IMetadataProvider metadata)
        {
            try
            {
                foreach (var tbl in metadata.GetTables())
                {
                    table.Rows.Add(tbl.Name, tbl.Type);
                }
            }
            catch
            {
                // Ignore errors and return whatever was collected
            }
        }

        return table;
    }

    private static DataTable CreateColumnsTable()
    {
        var table = new DataTable("Columns");
        table.Columns.Add(TableNameColumn, typeof(string));
        table.Columns.Add(ColumnNameColumn, typeof(string));
        table.Columns.Add("DATA_TYPE", typeof(string));
        table.Columns.Add("ORDINAL_POSITION", typeof(int));
        table.Columns.Add("IS_NULLABLE", typeof(bool));
        // Issue #574: the same identity flags the embedded ColumnInfo already carries, so a schema tool does not have
        // to guess a key. ORDINAL_POSITION stays zero-based, as it has been since this collection existed.
        table.Columns.Add("IS_PRIMARY_KEY", typeof(bool));
        table.Columns.Add("IS_UNIQUE", typeof(bool));
        table.Columns.Add("IS_AUTO_INCREMENT", typeof(bool));
        table.Columns.Add("DEFAULT_VALUE", typeof(object));
        table.Columns.Add("DEFAULT_EXPRESSION", typeof(string));
        table.Columns.Add("COLLATION", typeof(string));

        return table;
    }

    /// <summary>
    /// Columns of one table, or of every table and view when <paramref name="tableName"/> is null (issue #676: with no
    /// restriction the collection returned zero rows, so a tool had to know every table name up front).
    /// </summary>
    private DataTable GetColumnsSchema(string? tableName = null)
    {
        var table = CreateColumnsTable();

        if (_database is not IMetadataProvider metadata)
        {
            return table;
        }

        foreach (var info in EnumerateTables(metadata, tableName))
        {
            try
            {
                foreach (var column in metadata.GetColumns(info.Name))
                {
                    table.Rows.Add(
                        column.Table,
                        column.Name,
                        column.DataType,
                        column.Ordinal,
                        column.IsNullable,
                        column.IsPrimaryKey,
                        column.IsUnique,
                        column.IsAutoIncrement,
                        column.DefaultValue,
                        column.DefaultExpression,
                        column.Collation);
                }
            }
            catch
            {
                // Ignore errors and return whatever was collected
            }
        }

        return table;
    }

    private static DataTable CreateIndexesTable()
    {
        var table = new DataTable("Indexes");
        table.Columns.Add(TableNameColumn, typeof(string));
        table.Columns.Add("INDEX_NAME", typeof(string));
        table.Columns.Add(ColumnNameColumn, typeof(string));
        table.Columns.Add("INDEX_TYPE", typeof(string));
        table.Columns.Add("IS_UNIQUE", typeof(bool));
        table.Columns.Add("IS_PRIMARY_KEY", typeof(bool));
        return table;
    }

    /// <summary>
    /// Indexes of one table, or of every table when <paramref name="tableName"/> is null. The data comes from the same
    /// catalogue <c>information_schema.indexes</c> answers from, so both surfaces agree.
    /// </summary>
    private DataTable GetIndexesSchema(string? tableName)
    {
        var table = CreateIndexesTable();

        if (_database is not IMetadataProvider metadata)
        {
            return table;
        }

        foreach (var info in EnumerateTables(metadata, tableName))
        {
            try
            {
                foreach (var index in metadata.GetIndexes(info.Name))
                {
                    table.Rows.Add(info.Name, index.Name, index.Column, index.Kind, index.IsUnique, index.IsPrimaryKey);
                }
            }
            catch
            {
                // Ignore errors and return whatever was collected
            }
        }

        return table;
    }

    /// <summary>
    /// The types the provider accepts in DDL, in the shape ADO.NET tools read (issue #676: the collection used to throw).
    /// The names are the SQL spellings the parser accepts; <c>DATA_TYPE</c> is the CLR type a reader hands back, and
    /// <c>COLUMN_SIZE</c> is 0 where the type has no bounded length.
    /// </summary>
    private static DataTable GetDataTypesSchema()
    {
        var table = new DataTable("DataTypes");
        table.Columns.Add("TYPE_NAME", typeof(string));
        table.Columns.Add("PROVIDER_TYPE", typeof(string));
        table.Columns.Add("DATA_TYPE", typeof(string));
        table.Columns.Add("COLUMN_SIZE", typeof(int));
        table.Columns.Add("CREATE_FORMAT", typeof(string));
        table.Columns.Add("IS_AUTOINCREMENTABLE", typeof(bool));
        table.Columns.Add("IS_CASE_SENSITIVE", typeof(bool));
        table.Columns.Add("IS_FIXED_LENGTH", typeof(bool));
        table.Columns.Add("IS_LONG", typeof(bool));
        table.Columns.Add("IS_NULLABLE", typeof(bool));
        table.Columns.Add("IS_UNSIGNED", typeof(bool));
        table.Columns.Add("LITERAL_PREFIX", typeof(string));
        table.Columns.Add("LITERAL_SUFFIX", typeof(string));
        table.Columns.Add("IS_SUPPORTED", typeof(bool));

        Add("INTEGER", "Int32", "System.Int32", "INTEGER", true, false, false, false, false, null);
        Add("BIGINT", "Int64", "System.Int64", "BIGINT", true, false, false, false, false, null);
        Add("REAL", "Double", "System.Double", "REAL", false, false, false, false, false, null);
        Add("DECIMAL", "Decimal", "System.Decimal", "DECIMAL", false, false, false, true, false, null);
        Add("BOOLEAN", "Boolean", "System.Boolean", "BOOLEAN", false, false, true, false, false, null);
        Add("TEXT", StringProviderType, "System.String", "TEXT", false, true, false, true, false, "'");
        Add("VARCHAR", StringProviderType, "System.String", "VARCHAR({0})", false, true, false, false, false, "'");
        Add("BLOB", "Blob", "System.Byte[]", "BLOB", false, false, false, true, false, "X'");
        Add("TIMESTAMP", "DateTime", "System.DateTime", "TIMESTAMP", false, false, false, false, false, "'");
        Add("UUID", "Guid", "System.Guid", "UUID", false, false, true, false, false, "'");
        Add("ULID", StringProviderType, "System.String", "ULID", false, true, true, false, false, "'");
        Add("VECTOR", StringProviderType, "System.Single[]", "VECTOR({0})", false, false, false, true, false, null);

        return table;

        void Add(
            string typeName, string providerType, string clrType, string createFormat, bool autoIncrementable,
            bool caseSensitive, bool fixedLength, bool isLong, bool nullable, string? literalPrefix)
        {
            // A literal suffix only exists where a prefix does: 'text', X'00' — nothing wraps an integer or a vector.
            var suffix = literalPrefix is null ? null : "'";
            table.Rows.Add(
                typeName, providerType, clrType, 0, createFormat, autoIncrementable, caseSensitive, fixedLength,
                isLong, nullable, false, literalPrefix, suffix, true);
        }
    }

    private static DataTable CreateConstraintsTable()
    {
        var table = new DataTable("Constraints");
        table.Columns.Add(TableNameColumn, typeof(string));
        table.Columns.Add("CONSTRAINT_NAME", typeof(string));
        table.Columns.Add("CONSTRAINT_TYPE", typeof(string));
        table.Columns.Add(ColumnsCollectionName, typeof(string));
        table.Columns.Add("EXPRESSION", typeof(string));
        table.Columns.Add("REFERENCED_TABLE_NAME", typeof(string));
        table.Columns.Add("REFERENCED_COLUMN_NAME", typeof(string));
        table.Columns.Add("REFERENCED_CONSTRAINT_NAME", typeof(string));
        table.Columns.Add("ON_UPDATE", typeof(string));
        table.Columns.Add("ON_DELETE", typeof(string));
        return table;
    }

    private DataTable GetConstraintsSchema(string? tableName = null)
    {
        var table = CreateConstraintsTable();
        if (_database is not IMetadataProvider metadata)
        {
            return table;
        }

        foreach (var info in EnumerateTables(metadata, tableName))
        {
            foreach (var constraint in metadata.GetConstraints(info.Name))
            {
                table.Rows.Add(
                    info.Name,
                    constraint.Name,
                    constraint.SqlName,
                    string.Join(", ", constraint.Columns),
                    constraint.Expression,
                    constraint.ReferencedTable,
                    constraint.ReferencedColumn,
                    constraint.ReferencedConstraint,
                    constraint.OnUpdate,
                    constraint.OnDelete);
            }
        }

        return table;
    }

    private static DataTable CreateForeignKeysTable()
    {
        var table = new DataTable("ForeignKeys");
        table.Columns.Add("CONSTRAINT_NAME", typeof(string));
        table.Columns.Add(TableNameColumn, typeof(string));
        table.Columns.Add(ColumnNameColumn, typeof(string));
        table.Columns.Add("REFERENCED_TABLE_NAME", typeof(string));
        table.Columns.Add("REFERENCED_COLUMN_NAME", typeof(string));
        table.Columns.Add("REFERENCED_CONSTRAINT_NAME", typeof(string));
        table.Columns.Add("ON_UPDATE", typeof(string));
        table.Columns.Add("ON_DELETE", typeof(string));
        return table;
    }

    private DataTable GetForeignKeysSchema(string? tableName = null)
    {
        var table = CreateForeignKeysTable();
        if (_database is not IMetadataProvider metadata)
        {
            return table;
        }

        foreach (var info in EnumerateTables(metadata, tableName))
        {
            foreach (var constraint in metadata.GetConstraints(info.Name))
            {
                if (constraint.Kind != ConstraintKind.ForeignKey)
                {
                    continue;
                }

                foreach (var column in constraint.Columns)
                {
                    table.Rows.Add(
                        constraint.Name,
                        info.Name,
                        column,
                        constraint.ReferencedTable,
                        constraint.ReferencedColumn,
                        constraint.ReferencedConstraint,
                        constraint.OnUpdate,
                        constraint.OnDelete);
                }
            }
        }

        return table;
    }

    private static DataTable CreateCheckConstraintsTable()
    {
        var table = new DataTable("CheckConstraints");
        table.Columns.Add("CONSTRAINT_NAME", typeof(string));
        table.Columns.Add(TableNameColumn, typeof(string));
        table.Columns.Add(ColumnNameColumn, typeof(string));
        table.Columns.Add("CHECK_EXPRESSION", typeof(string));
        return table;
    }

    private DataTable GetCheckConstraintsSchema(string? tableName = null)
    {
        var table = CreateCheckConstraintsTable();
        if (_database is not IMetadataProvider metadata)
        {
            return table;
        }

        foreach (var info in EnumerateTables(metadata, tableName))
        {
            foreach (var constraint in metadata.GetConstraints(info.Name))
            {
                if (constraint.Kind != ConstraintKind.Check)
                {
                    continue;
                }

                // A table-level check names no column; a column-level one names exactly the column it belongs to.
                table.Rows.Add(
                    constraint.Name,
                    info.Name,
                    constraint.Columns.Count == 1 ? constraint.Columns[0] : null,
                    constraint.Expression);
            }
        }

        return table;
    }

    private static DataTable CreateTableScriptsTable()
    {
        var table = new DataTable("TableScripts");
        table.Columns.Add(TableNameColumn, typeof(string));
        table.Columns.Add("CREATE_TABLE_SCRIPT", typeof(string));
        return table;
    }

    private DataTable GetTableScriptsSchema(string? tableName = null)
    {
        var table = CreateTableScriptsTable();
        if (_database is not IMetadataProvider metadata)
        {
            return table;
        }

        foreach (var info in EnumerateTables(metadata, tableName))
        {
            if (metadata.GetCreateTableScript(info.Name) is { } script)
            {
                table.Rows.Add(info.Name, script);
            }
        }

        return table;
    }

    /// <summary>
    /// Creates the <c>Views</c> collection: one row per view, with its definition and derived columns
    /// (issues #570/#658 — a schema tool walking <c>MetaDataCollections</c> could not see a view at all).
    /// </summary>
    /// <returns>An empty, correctly-shaped table.</returns>
    private static DataTable CreateViewsTable()
    {
        var table = new DataTable("Views");
        table.Columns.Add("VIEW_NAME", typeof(string));
        table.Columns.Add("IS_MATERIALIZED", typeof(bool));
        table.Columns.Add("DEFINITION", typeof(string));
        table.Columns.Add(ColumnsCollectionName, typeof(string));
        return table;
    }

    private DataTable GetViewsSchema()
    {
        var table = CreateViewsTable();
        if (_database is not IMetadataProvider metadata)
        {
            return table;
        }

        foreach (var view in metadata.GetViews())
        {
            var columns = new string[view.Columns.Count];
            for (var index = 0; index < view.Columns.Count; index++)
            {
                columns[index] = view.Columns[index].Name;
            }

            table.Rows.Add(view.Name, view.IsMaterialized, view.Definition, string.Join(", ", columns));
        }

        return table;
    }

    /// <summary>
    /// Creates the <c>Procedures</c> collection: one row per stored procedure (issue #658).
    /// </summary>
    /// <returns>An empty, correctly-shaped table.</returns>
    private static DataTable CreateProceduresTable()
    {
        var table = new DataTable("Procedures");
        table.Columns.Add("PROCEDURE_NAME", typeof(string));
        table.Columns.Add("PARAMETER_COUNT", typeof(int));
        table.Columns.Add("PARAMETERS", typeof(string));
        table.Columns.Add("BODY", typeof(string));
        return table;
    }

    private DataTable GetProceduresSchema()
    {
        var table = CreateProceduresTable();
        if (_database is not IMetadataProvider metadata)
        {
            return table;
        }

        foreach (var procedure in metadata.GetProcedures())
        {
            table.Rows.Add(
                procedure.Name,
                procedure.Parameters.Count,
                FormatProcedureParameters(procedure.Parameters),
                procedure.Body);
        }

        return table;
    }

    /// <summary>
    /// Formats a procedure's parameters the way <c>CREATE PROCEDURE</c> accepts them
    /// (<c>@p1 INTEGER IN, @p2 TEXT OUT</c>), so the column is DDL-ready rather than a presentation string.
    /// </summary>
    /// <param name="parameters">The declared parameters, in declaration order.</param>
    /// <returns>The comma-separated declaration, or an empty string when there are none.</returns>
    private static string FormatProcedureParameters(IReadOnlyList<ProcedureParameterInfo> parameters)
    {
        if (parameters.Count == 0)
        {
            return string.Empty;
        }

        var parts = new string[parameters.Count];
        for (var index = 0; index < parameters.Count; index++)
        {
            var parameter = parameters[index];
            var mode = parameter.Mode switch
            {
                ParameterMode.Out => "OUT",
                ParameterMode.InOut => "INOUT",
                _ => "IN",
            };

            parts[index] = $"{parameter.Name} {parameter.TypeName} {mode}";
        }

        return string.Join(", ", parts);
    }

    private static IEnumerable<TableInfo> EnumerateTables(IMetadataProvider metadata, string? tableName)
    {
        foreach (var info in metadata.GetTables())
        {
            if (string.IsNullOrWhiteSpace(tableName) ||
                info.Name.Equals(tableName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                yield return info;
            }
        }
    }

    private void ParseConnectionString(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            return;

        var builder = new SharpCoreDBConnectionStringBuilder { ConnectionString = connectionString };
        _dataSource = builder.Path;
        _password = builder.Password;
        _readOnly = builder.ReadOnly;
        _dialect = builder.Dialect;
        _sqliteRowIdMode = builder.SqliteRowIdMode;
        _concurrencyMode = builder.ConcurrencyMode;
    }

    private DatabaseConfig BuildConfig() => new()
    {
        SqlDialect = _dialect,
        SqliteRowIdMode = _sqliteRowIdMode,
        ConcurrencyMode = _concurrencyMode,
    };

    /// <summary>
    /// Disposes the connection.
    /// </summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Close();
        }
        base.Dispose(disposing);
    }
}
