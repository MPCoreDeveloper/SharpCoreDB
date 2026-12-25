// <copyright file="MvccSessionTransactions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Storage.Mvcc;

namespace SharpCoreDB.Server.Core.Transactions;

/// <summary>
/// A server session's transactions on a multi-writer database (<c>ConcurrencyMode.MultiWriter</c>, requirement R-CW):
/// the host side of what the engine's <see cref="IMvccStore"/> offers. The store owns the versions, the commit LSNs and
/// the per-row first-committer-wins; this class owns the session's part — opening its transaction at <c>BEGIN</c>,
/// running a statement inside that transaction (or at a pinned snapshot for a reader, or as an autocommit statement
/// when no transaction is open) and ending it at <c>COMMIT</c> / <c>ROLLBACK</c>.
/// <para>
/// Nothing here takes the single-writer <see cref="DatabaseTransactionGate"/>: with the store, two open write
/// transactions no longer wait for each other, a reader never waits for a writer (R2), and a second writer of the
/// same row is refused by the row (<see cref="MvccWriteConflictException"/>) instead of blocking (R1, R3, R4).
/// </para>
/// </summary>
internal static class MvccSessionTransactions
{
    /// <summary>Opens the session's MVCC transaction (<c>BEGIN</c>) on the database's store and keeps it on the session.</summary>
    /// <param name="session">The session beginning a transaction.</param>
    public static void Begin(ClientSession session)
    {
        session.MvccTransaction = session.DatabaseInstance.MvccStore!.Begin();
    }

    /// <summary>
    /// Runs a writing statement: inside the session's own transaction when it has one, otherwise as an autocommit
    /// statement (the table's own transaction, committed when the statement ends).
    /// </summary>
    /// <typeparam name="T">The statement's result.</typeparam>
    /// <param name="session">The writing session.</param>
    /// <param name="run">Runs the statement.</param>
    /// <returns>The statement's result.</returns>
    public static async Task<T> WriteAsync<T>(ClientSession session, Func<Task<T>> run)
    {
        if (session.MvccTransaction is { } transaction)
        {
            using (MvccContext.Use(transaction))
            {
                return await run().ConfigureAwait(false);
            }
        }

        return await run().ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a reading statement: inside the session's own transaction when it has one (read-your-writes), otherwise at
    /// a pinned snapshot — the committed state of the moment, which no writer's open transaction can change and which
    /// no writer can block (R2).
    /// </summary>
    /// <typeparam name="T">The statement's result.</typeparam>
    /// <param name="session">The reading session.</param>
    /// <param name="run">Runs the statement.</param>
    /// <returns>The statement's result.</returns>
    public static async Task<T> ReadAsync<T>(ClientSession session, Func<Task<T>> run)
    {
        if (session.MvccTransaction is { } transaction)
        {
            using (MvccContext.Use(transaction))
            {
                return await run().ConfigureAwait(false);
            }
        }

        using var snapshot = session.DatabaseInstance.MvccStore!.AcquireSnapshot();
        using (MvccContext.Use(snapshot))
        {
            return await run().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs a synchronous statement with the same scoping as <see cref="ReadAsync{T}"/> / <see cref="WriteAsync{T}"/>:
    /// inside the session's own transaction when it has one, or — with no transaction open — at a pinned snapshot for a
    /// read and as an autocommit statement for a write.
    /// </summary>
    /// <typeparam name="T">The statement's result.</typeparam>
    /// <param name="session">The session running the statement.</param>
    /// <param name="write">Whether the statement writes.</param>
    /// <param name="run">Runs the statement.</param>
    /// <returns>The statement's result.</returns>
    public static T Run<T>(ClientSession session, bool write, Func<T> run)
    {
        if (session.MvccTransaction is { } transaction)
        {
            using (MvccContext.Use(transaction))
            {
                return run();
            }
        }

        if (write)
        {
            return run();
        }

        using var snapshot = session.DatabaseInstance.MvccStore!.AcquireSnapshot();
        using (MvccContext.Use(snapshot))
        {
            return run();
        }
    }

    /// <summary>
    /// Ends the session's MVCC transaction: commits it (or rolls it back), disposes the handle and clears it from the
    /// session. A commit that fails is rolled back before the failure is reported; a transaction that never committed
    /// is rolled back by the dispose, so a session that vanishes leaves no version behind.
    /// </summary>
    /// <param name="session">The session ending its transaction.</param>
    /// <param name="commit">Whether to commit (<see langword="true"/>) or roll back.</param>
    /// <returns><see langword="true"/> when the transaction committed; <see langword="false"/> when it rolled back.</returns>
    public static bool End(ClientSession session, bool commit)
    {
        if (session.MvccTransaction is not { } transaction)
        {
            return commit;
        }

        session.MvccTransaction = null;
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

            return commit;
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
}
