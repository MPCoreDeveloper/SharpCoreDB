// <copyright file="DdlTransactionLog.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System.Runtime.CompilerServices;

/// <summary>
/// Undo log for DDL executed inside an open transaction (issue #974, outside review E.3 — owner decision D1: DDL joins
/// the transaction, as SQLite does, on both storage layouts).
/// <para>
/// The row-level undo of a transaction is the storage engine's (write-behind buffers on the directory layout, the row
/// snapshot on single-file storage), but a schema change is not a row: <c>CREATE TABLE</c>, <c>DROP TABLE</c> and
/// <c>ALTER TABLE</c> change the table catalogue and the files behind it. Every such change records an undo action (and,
/// when the work has to wait for the commit point, a commit action) here while a transaction is active; <c>ROLLBACK</c>
/// runs the undo actions in reverse order, <c>COMMIT</c> runs the commit actions in the order they were recorded, and
/// <c>ROLLBACK TO SAVEPOINT</c> unwinds to the mark a savepoint took.
/// </para>
/// </summary>
internal sealed class DdlTransactionLog
{
    private sealed class Entry
    {
        public Action? Undo { get; init; }

        public Action? Commit { get; init; }
    }

    private static readonly ConditionalWeakTable<IDatabase, DdlTransactionLog> Logs = [];

    private readonly List<Entry> entries = [];

    /// <summary>Gets the log of <paramref name="database"/> (one per database instance, like the savepoint state).</summary>
    /// <param name="database">The database the DDL runs on.</param>
    /// <returns>The log, empty when the database has none yet.</returns>
    internal static DdlTransactionLog For(IDatabase database) => Logs.GetOrCreateValue(database);

    /// <summary>Gets the number of recorded DDL steps.</summary>
    internal int Count => this.entries.Count;

    /// <summary>
    /// Records one DDL step of the open transaction.
    /// </summary>
    /// <param name="undo">Runs on <c>ROLLBACK</c> (and on <c>ROLLBACK TO SAVEPOINT</c> past the step).</param>
    /// <param name="commit">Runs on <c>COMMIT</c>: the work that must wait for the commit point (deleting a dropped table's file, for one).</param>
    internal void Record(Action? undo, Action? commit = null) =>
        this.entries.Add(new Entry { Undo = undo, Commit = commit });

    /// <summary>Takes the mark a savepoint restores to.</summary>
    /// <returns>The number of recorded steps at this point.</returns>
    internal int Mark() => this.entries.Count;

    /// <summary>Runs the undo actions recorded after <paramref name="mark"/>, newest first, and forgets them.</summary>
    /// <param name="mark">The mark from <see cref="Mark"/>.</param>
    internal void RollbackTo(int mark)
    {
        if (mark < 0)
        {
            mark = 0;
        }

        for (int i = this.entries.Count - 1; i >= mark; i--)
        {
            this.entries[i].Undo?.Invoke();
        }

        if (mark < this.entries.Count)
        {
            this.entries.RemoveRange(mark, this.entries.Count - mark);
        }
    }

    /// <summary>Runs every undo action, newest first, and empties the log.</summary>
    internal void RollbackAll() => this.RollbackTo(0);

    /// <summary>Runs every commit action in the order recorded and empties the log.</summary>
    internal void Commit()
    {
        foreach (var entry in this.entries)
        {
            entry.Commit?.Invoke();
        }

        this.entries.Clear();
    }

    /// <summary>Drops every recorded step without running anything (a transaction that ends without DDL).</summary>
    internal void Clear() => this.entries.Clear();
}
