// <copyright file="IMvccStore.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>
/// The multi-version row store of requirement R-CW (design in <c>docs/storage/MVCC_ENGINE_DESIGN.md</c>): the engine's
/// contract for concurrent transactions on one database. A transaction reads at the snapshot it began with and writes
/// row versions; the conflict is the row (<see cref="MvccWriteConflictException"/>), never the store; a reader pins a
/// snapshot (<see cref="IMvccSnapshot"/>) and never waits for a writer. <see cref="MvccStore"/> is the disk-backed
/// implementation — depend on this interface and take the instance through DI
/// (<see cref="MvccServiceCollectionExtensions.AddMvccStore(Microsoft.Extensions.DependencyInjection.IServiceCollection, string)"/>).
/// </summary>
public interface IMvccStore : IDisposable
{
    /// <summary>Gets the highest commit LSN — the snapshot a transaction begun now takes.</summary>
    long LastCommitLsn { get; }

    /// <summary>Gets how many versions the store holds (live and superseded; <see cref="Checkpoint"/> drops the superseded ones).</summary>
    int VersionCount { get; }

    /// <summary>Gets the number of open transactions.</summary>
    int OpenTransactions { get; }

    /// <summary>
    /// Gets the oldest snapshot anything may still read: the lowest snapshot of an open transaction or a snapshot
    /// lease, or the last commit LSN when neither exists (design §4: the horizon purge and checkpoint respect).
    /// </summary>
    long OldestActiveSnapshot { get; }

    /// <summary>
    /// Whether a transaction or a snapshot lease is open on the store (issue #1017: DDL is exclusive — design §5
    /// decision 4; <see cref="DropTable"/> refuses on the same condition).
    /// A default implementation keeps the member an API-compatible addition to the published 2.3.20 interface
    /// (CP0006: adding an abstract member to a public interface breaks a consumer that implements it); a store that
    /// tracks open transactions and snapshot leases, <see cref="MvccStore"/>, overrides it.
    /// </summary>
    bool HasOpenTransactionOrSnapshot => false;

    /// <summary>Begins a transaction: its snapshot is the committed watermark now. Never waits for a writer.</summary>
    /// <returns>The transaction; disposing one that has not finished rolls it back.</returns>
    IMvccTransaction Begin();

    /// <summary>
    /// Pins a read snapshot without opening a transaction (an autocommit reader): it reads the state at the moment of
    /// the call and keeps the versions it can see alive until it is disposed. Never waits for a writer.
    /// </summary>
    /// <returns>The snapshot.</returns>
    IMvccSnapshot AcquireSnapshot();

    /// <summary>Drops the versions no snapshot can see any more (design §4); the log keeps its records until the next checkpoint.</summary>
    /// <returns>How many versions were dropped.</returns>
    int Purge();

    /// <summary>Compacts the log to the live state, keeping what an open snapshot reads (design §4).</summary>
    /// <returns>The commit LSN the checkpoint was written at — the new watermark.</returns>
    long Checkpoint();

    /// <summary>
    /// Drops a table's rows, durably: a drop record — the table name at the next commit LSN — reaches the log and the
    /// disk before the table's version chains and row claims are removed, so a reopen of the log never resurrects the
    /// rows. DDL is exclusive (design §5 decision 4): the drop is refused while a transaction or a snapshot is open.
    /// </summary>
    /// <param name="table">The table to drop.</param>
    /// <returns>The commit LSN the drop was written at.</returns>
    /// <exception cref="InvalidOperationException">A transaction or a snapshot lease is still open.</exception>
    long DropTable(string table);
}
