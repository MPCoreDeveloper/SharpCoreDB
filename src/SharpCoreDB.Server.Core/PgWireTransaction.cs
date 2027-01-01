// <copyright file="PgWireTransaction.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core;

using SharpCoreDB.Server.Core.Notifications;

/// <summary>A transaction-control statement of the PostgreSQL wire protocol.</summary>
internal enum PgTransactionCommand
{
    /// <summary>Not a transaction-control statement.</summary>
    None,

    /// <summary><c>BEGIN</c> or <c>START TRANSACTION</c>.</summary>
    Begin,

    /// <summary><c>COMMIT</c> or <c>END</c>.</summary>
    Commit,

    /// <summary><c>ROLLBACK</c> or <c>ABORT</c>.</summary>
    Rollback,

    /// <summary><c>SAVEPOINT</c>, <c>RELEASE</c> or <c>ROLLBACK TO</c>, which the server does not support.</summary>
    Savepoint,
}

/// <summary>
/// Raised when a statement could not enter the database's transaction gate in time, because another session's
/// transaction held it (SQLSTATE 55P03, lock_not_available).
/// </summary>
internal sealed class PgTransactionBusyException()
    : Exception("Another transaction is active on this database. Retry after it commits or rolls back.");

/// <summary>
/// One PostgreSQL wire connection's part in the database's transaction model (issue #564), as the gRPC endpoint
/// takes part: <c>BEGIN</c> opens a session transaction, its first write takes ownership of the database's single
/// storage transaction, and <c>COMMIT</c> or <c>ROLLBACK</c> ends it and releases the gate; every other statement
/// enters the gate for its own run, so it neither reads another session's uncommitted rows nor runs inside its
/// storage transaction.
/// <para>
/// On top of that it keeps what PostgreSQL's protocol needs: a statement that fails in a transaction fails the
/// transaction until it ends (<see cref="Failed"/>); statements a client sends together, several in one simple query
/// or several Executes before a Sync, run in one implicit transaction that commits when they all succeed and rolls
/// back when one fails (<see cref="Implicit"/>); after an error in the extended protocol the messages up to Sync are
/// discarded (<see cref="DiscardUntilSync"/>); and ReadyForQuery reports the status (<see cref="Status"/>).
/// </para>
/// </summary>
/// <param name="session">The connection's session.</param>
internal sealed class PgWireTransaction(ClientSession session)
{
    /// <summary>
    /// How long a statement waits for another session's transaction before failing, as on gRPC — and how long a
    /// blocking advisory lock waits for its holder (issue #914), so the two waits answer alike.
    /// </summary>
    internal static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(10);

    private static readonly char[] Whitespace = [' ', '\t', '\r', '\n'];

    private readonly List<(string Channel, string Payload)> _pendingNotifications = [];

    /// <summary>Gets the connection's run-time settings and read-only state, which a transaction's end resets in part.</summary>
    public PgWireSessionSettings Settings { get; } = new();

    /// <summary>Gets a value indicating whether a transaction block is open, explicit or implicit.</summary>
    public bool InTransaction => session.HasActiveTransaction;

    /// <summary>Gets a value indicating whether a statement failed in the open transaction.</summary>
    public bool Failed { get; private set; }

    /// <summary>
    /// Queues a NOTIFY for the open transaction (issue #915): it is published when the transaction commits and dropped
    /// when it rolls back or the connection closes, as PostgreSQL does. Outside a transaction the caller publishes at
    /// once instead.
    /// </summary>
    /// <param name="channel">The channel notified.</param>
    /// <param name="payload">The payload, empty when none was given.</param>
    public void QueueNotification(string channel, string payload) => _pendingNotifications.Add((channel, payload));

    /// <summary>Gets a value indicating whether the open transaction is implicit, ending with its query or Sync.</summary>
    public bool Implicit { get; private set; }

    /// <summary>Gets or sets a value indicating whether extended-protocol messages are discarded until Sync.</summary>
    public bool DiscardUntilSync { get; set; }

    /// <summary>Gets the status ReadyForQuery reports: I idle, T in a transaction, E in a failed transaction.</summary>
    public char Status
    {
        get
        {
            if (!session.HasActiveTransaction)
            {
                return 'I';
            }

            return Failed ? 'E' : 'T';
        }
    }

    /// <summary>
    /// Classifies a statement as transaction control, by its leading keywords.
    /// </summary>
    /// <param name="sql">One statement.</param>
    /// <returns>The command, or <see cref="PgTransactionCommand.None"/>.</returns>
    public static PgTransactionCommand Classify(string sql)
    {
        var words = sql.Trim().TrimEnd(';').Split(Whitespace, 4, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return PgTransactionCommand.None;
        }

        var first = words[0].ToUpperInvariant();
        var second = words.Length > 1 ? words[1].ToUpperInvariant() : string.Empty;
        var third = words.Length > 2 ? words[2].ToUpperInvariant() : string.Empty;
        return first switch
        {
            "BEGIN" => PgTransactionCommand.Begin,
            "START" when second == "TRANSACTION" => PgTransactionCommand.Begin,
            "COMMIT" or "END" => PgTransactionCommand.Commit,
            "ROLLBACK" or "ABORT" when second == "TO" || (second is "TRANSACTION" or "WORK" && third == "TO") => PgTransactionCommand.Savepoint,
            "ROLLBACK" or "ABORT" => PgTransactionCommand.Rollback,
            "SAVEPOINT" or "RELEASE" => PgTransactionCommand.Savepoint,
            _ => PgTransactionCommand.None,
        };
    }

    /// <summary>
    /// Opens an explicit transaction, or makes the open implicit one explicit (a <c>BEGIN</c> inside a query of several
    /// statements keeps the statements before it, as PostgreSQL does).
    /// </summary>
    public void BeginExplicit()
    {
        if (!session.HasActiveTransaction)
        {
            Start();
        }

        Implicit = false;
    }

    /// <summary>
    /// Opens an implicit transaction for statements sent together, unless a transaction is already open.
    /// </summary>
    public void BeginImplicit()
    {
        if (!session.HasActiveTransaction)
        {
            Start();
            Implicit = true;
        }
    }

    /// <summary>
    /// Records that a statement failed: an open transaction is failed until it ends.
    /// </summary>
    public void MarkFailed()
    {
        if (session.HasActiveTransaction)
        {
            Failed = true;
        }
    }

    /// <summary>
    /// Ends an implicit transaction: commits it, or rolls it back when a statement in it failed. An explicit one stays.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the transaction has ended.</returns>
    public async Task EndImplicitAsync(CancellationToken cancellationToken)
    {
        if (Implicit)
        {
            _ = await EndAsync(commit: true, cancellationToken).ConfigureAwait(false);
        }

        // A single-statement query runs with no implicit transaction object at all, yet its transaction-scoped
        // advisory locks (issue #914) end with it too: with no explicit transaction open, the statement's end is the
        // transaction's end.
        if (!session.HasActiveTransaction)
        {
            session.DatabaseInstance.AdvisoryLocks.ReleaseTransaction(session.SessionId);
        }
    }

    /// <summary>
    /// Ends the open transaction: commits or rolls back the storage transaction it owns and releases the gate. A
    /// failed transaction is rolled back even when asked to commit, as PostgreSQL does. With no transaction open it
    /// does nothing.
    /// </summary>
    /// <param name="commit">Whether to commit.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>true</c> when the transaction committed; <c>false</c> when it rolled back.</returns>
    public async Task<bool> EndAsync(bool commit, CancellationToken cancellationToken)
    {
        var committed = commit && !Failed;
        var gate = session.DatabaseInstance.TransactionGate;
        try
        {
            if (session.DatabaseInstance.IsMultiWriter)
            {
                // Requirement R-CW: the session's own MVCC transaction ends — commit or rollback — with no gate and no
                // storage transaction to hand back.
                Transactions.MvccSessionTransactions.End(session, committed);
            }
            else if (session.HasActiveTransaction && (session.StorageTransactionOpen || gate.IsOwner(session.SessionId)))
            {
                await using var connection = await session.DatabaseInstance.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (committed)
                    {
                        connection.Database.CommitStorageTransaction();
                    }
                    else
                    {
                        connection.Database.RollbackStorageTransaction();
                    }
                }
                catch when (committed)
                {
                    RollBackAfterFailedCommit(connection);
                    throw;
                }
                finally
                {
                    gate.ReleaseOwnership(session.SessionId);
                }
            }

            // Issue #915: a NOTIFY queued in this transaction is published only when the transaction commits; a
            // rollback (or a failed transaction rolled back by COMMIT) drops it without a trace.
            if (committed)
            {
                PublishPendingNotifications();
                ChangeCapture.PublishPending(session);
            }
            else
            {
                ChangeCapture.DiscardPending(session);
            }
        }
        finally
        {
            ChangeCapture.DiscardPending(session);
            _pendingNotifications.Clear();
            session.PendingInserts = null;
            session.StorageTransactionOpen = false;
            session.ActiveTransactionId = null;
            Failed = false;
            Implicit = false;
            Settings.EndTransaction();

            // Issue #914: the transaction's advisory locks go with it — commit and rollback alike, and the failed
            // transaction a rollback keeps, since this is the one end every path reaches.
            if (!session.HasActiveTransaction)
            {
                session.DatabaseInstance.AdvisoryLocks.ReleaseTransaction(session.SessionId);
                // Requirement R-CW (R6): the row locks a SELECT … FOR UPDATE held are the transaction's too.
                session.DatabaseInstance.RowLocks.ReleaseSession(session.SessionId);
            }
        }

        return committed;
    }

    /// <summary>
    /// Runs one statement under the database's transaction gate: a write in a transaction takes ownership of the
    /// storage transaction (and keeps it until the transaction ends); the owner runs as it is; any other statement
    /// enters the gate for its run, waiting for another session's transaction to end.
    /// </summary>
    /// <typeparam name="T">The statement's result.</typeparam>
    /// <param name="connection">A pooled connection to the session's database.</param>
    /// <param name="write">Whether the statement writes.</param>
    /// <param name="run">Runs the statement.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The statement's result.</returns>
    /// <exception cref="PgTransactionBusyException">Another session's transaction held the gate past the timeout.</exception>
    public async Task<T> RunAsync<T>(PooledConnection connection, bool write, Func<T> run, CancellationToken cancellationToken)
    {
        if (session.DatabaseInstance.IsMultiWriter)
        {
            // Requirement R-CW: no gate — the statement runs inside the session's own transaction, or at a pinned
            // snapshot when it only reads, or as an autocommit statement when it writes with no transaction open.
            return Transactions.MvccSessionTransactions.Run(session, write, run);
        }

        var gate = session.DatabaseInstance.TransactionGate;
        if (session.HasActiveTransaction && write)
        {
            if (!await Transactions.TransactionCoordinator.MaterializeAsync(session, connection, cancellationToken).ConfigureAwait(false))
            {
                throw new PgTransactionBusyException();
            }

            return run();
        }

        if (gate.IsOwner(session.SessionId))
        {
            return run();
        }

        if (!await gate.EnterAsync(GateTimeout, cancellationToken).ConfigureAwait(false))
        {
            throw new PgTransactionBusyException();
        }

        try
        {
            return run();
        }
        finally
        {
            gate.Exit();
        }
    }

    /// <summary>
    /// Drops every advisory lock the session holds, both scopes (issue #914): the connection is gone, so nothing it
    /// locked may outlive it — the session-scoped locks a transaction's end leaves in place included.
    /// </summary>
    public void ReleaseAdvisoryLocks()
    {
        session.DatabaseInstance.AdvisoryLocks.ReleaseSession(session.SessionId);
    }

    /// <summary>
    /// Publishes the NOTIFY statements the committed transaction queued (issue #915), in order, with the session's
    /// pid (the backend key data value) as the notifying backend.
    /// </summary>
    private void PublishPendingNotifications()
    {
        if (_pendingNotifications.Count == 0)
        {
            return;
        }

        var bus = session.DatabaseInstance.Notifications;
        var processId = session.SessionId.GetHashCode();
        foreach (var (channel, payload) in _pendingNotifications)
        {
            bus.Publish(processId, channel, payload);
        }
    }

    /// <summary>Rolls back after a failed commit; the commit's failure is the one reported, not a failed rollback's.</summary>
    private static void RollBackAfterFailedCommit(PooledConnection connection)
    {
        try
        {
            connection.Database.RollbackStorageTransaction();
        }
        catch (Exception)
        {
            // The commit's failure is the one to report.
        }
    }

    private void Start()
    {
        session.ActiveTransactionId = Guid.NewGuid().ToString();
        session.PendingInserts = null;
        session.StorageTransactionOpen = false;
        Failed = false;

        if (session.DatabaseInstance.IsMultiWriter)
        {
            // Requirement R-CW: BEGIN opens the session's own transaction on the MVCC store; its snapshot is the
            // committed watermark of this moment.
            Transactions.MvccSessionTransactions.Begin(session);
        }
    }
}
