using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;

namespace SharpCoreDB.EntityFrameworkCore.Storage;

/// <summary>
/// Represents a transaction for SharpCoreDB that wraps EF Core transaction semantics.
/// Implements <see cref="IInfrastructure{DbTransaction}"/> so EF Core relational
/// command execution can retrieve the underlying <see cref="DbTransaction"/>.
/// </summary>
public class SharpCoreDBTransaction : IDbContextTransaction, IInfrastructure<DbTransaction>
{
    private readonly IRelationalConnection _connection;
    private readonly DbTransaction _dbTransaction;
    private readonly IDiagnosticsLogger<DbLoggerCategory.Database.Connection> _logger;
    private readonly bool _ownsOpen;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the SharpCoreDBTransaction class.
    /// </summary>
    /// <param name="connection">The connection the transaction runs on.</param>
    /// <param name="dbTransaction">The underlying store transaction.</param>
    /// <param name="logger">The connection logger.</param>
    /// <param name="transactionId">The transaction's id, or a new one.</param>
    /// <param name="ownsOpen">
    /// Whether this transaction holds the connection open it was begun with: <see cref="SharpCoreDBRelationalConnection.BeginTransaction()"/>
    /// opens the connection and passes <see langword="true"/>, so disposing the transaction closes it again — the pair
    /// EF Core's own relational transaction keeps. Adopting an existing transaction (<c>UseTransaction</c>) does not
    /// open anything and passes <see langword="false"/>.
    /// </param>
    public SharpCoreDBTransaction(
        IRelationalConnection connection,
        DbTransaction dbTransaction,
        IDiagnosticsLogger<DbLoggerCategory.Database.Connection> logger,
        Guid? transactionId = null,
        bool ownsOpen = false)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _dbTransaction = dbTransaction ?? throw new ArgumentNullException(nameof(dbTransaction));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _ownsOpen = ownsOpen;
        TransactionId = transactionId ?? Guid.NewGuid();
    }

    /// <inheritdoc />
    public Guid TransactionId { get; }

    /// <inheritdoc />
    /// <remarks>
    /// Exposes the underlying <see cref="DbTransaction"/> so EF Core relational
    /// infrastructure can associate commands with this transaction.
    /// </remarks>
    DbTransaction IInfrastructure<DbTransaction>.Instance => _dbTransaction;

    /// <inheritdoc />
    public void Commit()
    {
        _dbTransaction.Commit();
    }

    /// <inheritdoc />
    public Task CommitAsync(CancellationToken cancellationToken = default)
    {
        return _dbTransaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public void Rollback()
    {
        _dbTransaction.Rollback();
    }

    /// <inheritdoc />
    public Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        return _dbTransaction.RollbackAsync(cancellationToken);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_disposed)
        {
            _dbTransaction.Dispose();

            // The open BeginTransaction/Async added to the connection's open count is closed with the transaction, so
            // a context that ends its transaction lets the connection go (and with it the shared database engine once
            // no other connection holds it — issue #918).
            if (_ownsOpen)
            {
                _connection.Close();
            }

            _disposed = true;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            await _dbTransaction.DisposeAsync().ConfigureAwait(false);

            if (_ownsOpen)
            {
                await _connection.CloseAsync().ConfigureAwait(false);
            }

            _disposed = true;
        }
    }
}
