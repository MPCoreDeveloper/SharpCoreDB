using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using SharpCoreDB.Storage.Mvcc;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace SharpCoreDB.EntityFrameworkCore.Storage;

/// <summary>
/// Represents a SharpCoreDB database connection for Entity Framework Core.
/// Modern C# 15 implementation with improved resource management.
/// <para>
/// The database engine behind the connection is the process-wide one of <see cref="SharedDatabasePool"/> (issue #918):
/// one engine per file, shared with every other connection of this process — EF Core contexts and ADO.NET connections
/// alike — so two live <c>DbContext</c> instances share the engine's statement lock, caches and WAL instead of writing
/// one file as two engines.
/// </para>
/// </summary>
public class SharpCoreDBConnection : DbConnection
{
    private readonly ConnectionStringBuilder _connectionStringBuilder;
    private IDatabase? _database;
    private IDisposable? _ownedServices;
    private ConnectionState _state = ConnectionState.Closed;

    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBConnection"/> class.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="connectionString">The connection string.</param>
    public SharpCoreDBConnection(IServiceProvider services, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(services); // ? C# 15
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString); // ? C# 15

        _connectionStringBuilder = new ConnectionStringBuilder(connectionString);
        ConnectionString = connectionString;
    }

    /// <summary>
    /// Gets the password the shared pool is keyed by: the caller's password, or the "default" the provider opens with
    /// when none is given. Release uses the same value, so the reference count cannot leak on a password-less
    /// connection.
    /// </summary>
    private string PoolKeyPassword => _connectionStringBuilder.Password ?? "default";

    /// <inheritdoc />
    [AllowNull]
    public override string ConnectionString { get; set; }

    /// <inheritdoc />
    public override string Database => _connectionStringBuilder.DataSource;

    /// <inheritdoc />
    public override string DataSource => _connectionStringBuilder.DataSource;

    /// <inheritdoc />
    public override string ServerVersion => "1.0.0";

    /// <inheritdoc />
    public override ConnectionState State => _state;

    /// <summary>
    /// Gets the underlying SharpCoreDB database instance.
    /// </summary>
    public IDatabase? DbInstance => _database;

    /// <summary>
    /// The multi-writer transaction this connection opened itself (issue #927/#929). A multi-writer database runs each
    /// transaction on its MVCC store; the connection owns the handle, so a second context never joins it, and every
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
    /// transaction (issue #927/#929) instead of the engine's single-writer batch-update path, which touched no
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

    /// <inheritdoc />
    public override void ChangeDatabase(string databaseName)
    {
        throw new NotSupportedException("SharpCoreDB does not support changing databases.");
    }

    /// <inheritdoc />
    public override void Close()
    {
        if (_state == ConnectionState.Closed)
            return;

        // A connection that goes away without committing rolls its multi-writer transaction back (issue #927), so no
        // version or row claim of an abandoned transaction is left behind.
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

        ReleaseDatabase();
        _state = ConnectionState.Closed;
    }

    private DatabaseConfig BuildDatabaseConfig() => new()
    {
        SqlDialect = _connectionStringBuilder.Dialect,
        SqliteRowIdMode = _connectionStringBuilder.SqliteRowIdMode,
        // Issue #929: the connection string's ConcurrencyMode reaches DatabaseConfig.ConcurrencyMode the way the
        // ADO.NET provider has carried it since 2.3.19. Without it a multi-writer request was parsed and dropped:
        // a new database opened as SingleWriter, and the shared pool keyed it as SingleWriter too.
        ConcurrencyMode = _connectionStringBuilder.ConcurrencyMode,
    };

    /// <summary>
    /// Forces the connection to release its current Database instance.
    /// Used aggressively by the EF transaction to ensure the next operation
    /// gets a fresh Database that sees the committed/rolled-back storage state.
    /// </summary>
    internal void ResetDatabaseInstance() => ReleaseDatabase();

    /// <summary>
    /// Gives the engine back: a borrowed pooled instance is released (issue #918 — the shared pool disposes it when the
    /// last connection lets go), an owned one — a read-only open — is disposed here. The field is cleared, so the next
    /// <see cref="Open"/> acquires again rather than using an instance another connection may have released.
    /// </summary>
    private void ReleaseDatabase()
    {
        if (_database is null)
        {
            return;
        }

        if (_ownedServices is not null)
        {
            _database.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _ownedServices.Dispose();
            _ownedServices = null;
        }
        else if (!string.IsNullOrWhiteSpace(_connectionStringBuilder.DataSource))
        {
            SharedDatabasePool.Instance.ReleaseInstance(
                _connectionStringBuilder.DataSource, PoolKeyPassword, _connectionStringBuilder.ReadOnly, BuildDatabaseConfig());
        }

        _database = null;
    }

    /// <inheritdoc />
    public override void Open()
    {
        if (_state == ConnectionState.Open)
            return;

        _database = AcquireOpenDatabase();
        _state = ConnectionState.Open;
    }

    /// <inheritdoc />
    public override async Task OpenAsync(CancellationToken cancellationToken = default)
    {
        if (_state == ConnectionState.Open)
            return;

        cancellationToken.ThrowIfCancellationRequested();
        _database = await Task.Run(AcquireOpenDatabase, cancellationToken).ConfigureAwait(false);
        _state = ConnectionState.Open;
    }

    /// <summary>
    /// Takes the engine for an open (issue #918): the process-wide instance of <see cref="SharedDatabasePool"/> for a
    /// read-write connection — the same pool the ADO.NET provider uses, so a file has one engine however many contexts
    /// are open — and a fresh, unpooled instance for a read-only connection, so a reader always sees the data as it is
    /// now. <c>Cache=Shared</c> needs no special case: the shared pool is always the engine.
    /// </summary>
    private IDatabase AcquireOpenDatabase()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(_connectionStringBuilder.DataSource, nameof(DataSource)); // ? C# 15

        if (_connectionStringBuilder.ReadOnly)
        {
            var (database, services) = SharedDatabasePool.CreateUnpooled(
                _connectionStringBuilder.DataSource, PoolKeyPassword, readOnly: true, BuildDatabaseConfig());
            _ownedServices = services;
            return database;
        }

        return SharedDatabasePool.Instance.AcquireInstance(
            _connectionStringBuilder.DataSource,
            PoolKeyPassword,
            ConnectionString,
            readOnly: false,
            BuildDatabaseConfig());
    }

    /// <inheritdoc />
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
    {
        if (_state != ConnectionState.Open)
            throw new InvalidOperationException("Connection must be open to begin a transaction.");

        return new SharpCoreDBDbTransaction(this, isolationLevel);
    }

    /// <inheritdoc />
    protected override DbCommand CreateDbCommand() => new SharpCoreDBCommand(this); // ? C# 15: expression-bodied

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Close();
        }

        base.Dispose(disposing);
    }
}
