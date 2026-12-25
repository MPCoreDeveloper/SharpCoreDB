// <copyright file="IMvccTransaction.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>
/// One transaction on an <see cref="IMvccStore"/>: it reads at its snapshot (<see cref="SnapshotLsn"/> — its own
/// uncommitted writes first, then the committed state at that snapshot), writes row versions and commits or rolls
/// back. A write of a row another open transaction already owns throws <see cref="MvccWriteConflictException"/> naming
/// that row; nothing waits, so no deadlock is possible. One handle is used by one thread at a time; different
/// transactions are used from different threads freely. Disposing a transaction that has not finished rolls it back.
/// </summary>
public interface IMvccTransaction : IDisposable
{
    /// <summary>Gets the transaction id.</summary>
    long Id { get; }

    /// <summary>Gets the snapshot: the committed watermark the transaction reads at.</summary>
    long SnapshotLsn { get; }

    /// <summary>Gets a value indicating whether the transaction has committed or rolled back.</summary>
    bool IsFinished { get; }

    /// <summary>Reads a row as this transaction sees it: its own uncommitted write first, then the version at its snapshot.</summary>
    /// <param name="table">The table.</param>
    /// <param name="key">The row key.</param>
    /// <returns>The visible value, or <see langword="null"/> when the row does not exist for this transaction.</returns>
    byte[]? Read(string table, string key);

    /// <summary>
    /// Writes a row version: a new version, never an in-place change. A <see langword="null"/> value deletes the row.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="key">The row key.</param>
    /// <param name="value">The value, or <see langword="null"/> to delete the row.</param>
    /// <exception cref="MvccWriteConflictException">Another open transaction already owns the row.</exception>
    void Write(string table, string key, byte[]? value);

    /// <summary>Every row of a table this transaction sees: its own uncommitted writes first, then its snapshot.</summary>
    /// <param name="table">The table to scan.</param>
    /// <returns>The visible rows — key and value bytes.</returns>
    IReadOnlyList<MvccRow> Scan(string table);

    /// <summary>
    /// Commits the transaction: its write set and a commit record reach the log and the disk before anything becomes
    /// visible. When this returns the commit is durable — a process killed before it leaves nothing visible after a reopen.
    /// </summary>
    /// <returns>The commit LSN.</returns>
    long Commit();

    /// <summary>Rolls the transaction back: its versions are dropped and its row claims released.</summary>
    void Rollback();
}
