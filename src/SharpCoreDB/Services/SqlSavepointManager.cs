// <copyright file="SqlSavepointManager.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

/// <summary>
/// Savepoints for the SQL transaction statements (issue #789, section E / item E2): <c>SAVEPOINT</c>,
/// <c>RELEASE SAVEPOINT</c> and <c>ROLLBACK TO SAVEPOINT</c> inside an active transaction, on both storage layouts.
/// <para>
/// Neither storage engine has nested transactions or an undo log, so a savepoint is a snapshot taken per layout:
/// on the directory layout it copies the storage transaction buffers (<see cref="Storage.CaptureTransactionSavepoint"/>),
/// which hold the write-behind appends, overwrites and tombstones of the transaction; on single-file storage it copies
/// every table's visible rows and restores them (delete all, re-insert the snapshot). The snapshot lives only for the
/// transaction and is discarded by commit, rollback or <c>RELEASE SAVEPOINT</c>. Savepoints with the same name stack:
/// rolling back or releasing reaches the most recent one; rolling back to a savepoint keeps it and discards the
/// savepoints defined after it.
/// </para>
/// </summary>
internal static class SqlSavepointManager
{
    private sealed class Snapshot
    {
        public required string Name { get; init; }

        /// <summary>Directory layout: the storage transaction buffers, which hold all write-behind work.</summary>
        public object? StorageState { get; init; }

        /// <summary>Directory layout: each table data file's length at the savepoint (issue #995 follow-up cases).</summary>
        public Dictionary<string, long>? DirectoryFileLengths { get; init; }

        /// <summary>Single-file layout: the visible rows of every table (the row cache is authoritative there).</summary>
        public List<(string TableName, List<Dictionary<string, object>> Rows)>? Tables { get; init; }

        /// <summary>The DDL undo-log mark of the savepoint (issue #974): a CREATE / ALTER / DROP TABLE after the savepoint is undone by ROLLBACK TO it.</summary>
        public int DdlMark { get; init; }
    }

    private sealed class State
    {
        public List<Snapshot> Savepoints { get; } = [];
    }

    private static readonly ConditionalWeakTable<IDatabase, State> States = [];

    /// <summary>Discards every savepoint of the database — called when its transaction ends.</summary>
    /// <param name="database">The database whose transaction ended.</param>
    internal static void Reset(IDatabase database)
    {
        if (States.TryGetValue(database, out var state))
        {
            state.Savepoints.Clear();
        }
    }

    /// <summary>Defines a savepoint with a snapshot of every table's rows.</summary>
    /// <param name="database">The database with the active transaction.</param>
    /// <param name="name">The savepoint name.</param>
    internal static void Savepoint(IDatabase database, string name)
    {
        RequireTransaction(database, "SAVEPOINT");
        var ddlMark = DdlTransactionLog.For(database).Mark();
        var snapshot = database is Database directoryDatabase
            ? new Snapshot
            {
                Name = name,
                StorageState = directoryDatabase.CaptureStorageSavepoint(),
                DirectoryFileLengths = directoryDatabase.CaptureSavepointFileLengths(),
                DdlMark = ddlMark,
            }
            : new Snapshot { Name = name, Tables = CaptureTables(database), DdlMark = ddlMark };
        GetState(database).Savepoints.Add(snapshot);
    }

    /// <summary>Releases a savepoint and every savepoint defined after it.</summary>
    /// <param name="database">The database with the active transaction.</param>
    /// <param name="name">The savepoint name.</param>
    internal static void Release(IDatabase database, string name)
    {
        RequireTransaction(database, "RELEASE SAVEPOINT");
        var savepoints = GetState(database).Savepoints;
        int index = FindLatest(savepoints, name);
        if (index < 0)
        {
            throw UnknownSavepoint(name);
        }

        savepoints.RemoveRange(index, savepoints.Count - index);
    }

    /// <summary>Restores the rows captured by a savepoint; the savepoint stays defined.</summary>
    /// <param name="database">The database with the active transaction.</param>
    /// <param name="name">The savepoint name.</param>
    internal static void RollbackTo(IDatabase database, string name)
    {
        RequireTransaction(database, "ROLLBACK TO SAVEPOINT");
        var savepoints = GetState(database).Savepoints;
        int index = FindLatest(savepoints, name);
        if (index < 0)
        {
            throw UnknownSavepoint(name);
        }

        var snapshot = savepoints[index];

        // Issue #974 (D1): DDL made after the savepoint is undone first — a table created since then leaves the
        // catalogue before the rows are restored over it, and a dropped table is back before its rows are.
        DdlTransactionLog.For(database).RollbackTo(snapshot.DdlMark);

        if (snapshot.StorageState is not null && database is Database directoryDatabase)
        {
            directoryDatabase.RestoreStorageSavepoint(snapshot.StorageState);

            // Issue #995 (follow-up cases): a read inside the transaction flushed the write-behind appends to the
            // file, so restoring the buffers alone left those rows on disk and the following COMMIT wrote them.
            // Truncate each data file back to the length it had at the savepoint, then rebuild the indexes from what
            // is left — the in-memory indexes were maintained from the writes the restore just undid, which kept a
            // rolled-back key reserved and let a covering index answer with the rolled-back value.
            directoryDatabase.RestoreSavepointFileLengths(snapshot.DirectoryFileLengths);
            directoryDatabase.RebuildIndexesAfterSavepointRollback();
        }
        else
        {
            Restore(database, snapshot.Tables ?? []);
        }

        savepoints.RemoveRange(index + 1, savepoints.Count - index - 1);
    }

    private static State GetState(IDatabase database) => States.GetOrCreateValue(database);

    private static void RequireTransaction(IDatabase database, string statement)
    {
        if (!database.IsBatchUpdateActive)
        {
            throw new InvalidOperationException(
                $"{statement} requires an active transaction; run BEGIN (or START TRANSACTION) first.");
        }
    }

    private static InvalidOperationException UnknownSavepoint(string name) =>
        new($"SAVEPOINT '{name}' does not exist.");

    private static int FindLatest(List<Snapshot> savepoints, string name)
    {
        for (int index = savepoints.Count - 1; index >= 0; index--)
        {
            if (savepoints[index].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>
    /// Flushes the uncommitted batch rows into the tables. Directory storage buffers rows inserted in a batch update
    /// and only its SELECT path flushes them before reading, so a snapshot taken through the table API would miss
    /// them (and a restore could not delete them) without this.
    /// </summary>
    private static void Flush(IDatabase database)
    {
        if (database is Database directoryDatabase)
        {
            directoryDatabase.Flush();
        }
        else if (database is SingleFileDatabase singleFileDatabase)
        {
            singleFileDatabase.Flush();
        }
    }

    private static List<(string TableName, List<Dictionary<string, object>> Rows)> CaptureTables(IDatabase database)
    {
        Flush(database);
        List<(string TableName, List<Dictionary<string, object>> Rows)> snapshot = [];
        foreach (var tableName in database.GetTables().Select(info => info.Name))
        {
            if (!database.TryGetTable(tableName, out var table))
            {
                continue;
            }

            var rows = table.Select(null);
            var copies = new List<Dictionary<string, object>>(rows.Count);
            foreach (var row in rows)
            {
                copies.Add(new Dictionary<string, object>(row, row.Comparer));
            }

            snapshot.Add((tableName, copies));
        }

        return snapshot;
    }

    private static void Restore(
        IDatabase database, List<(string TableName, List<Dictionary<string, object>> Rows)> snapshot)
    {
        Flush(database);
        foreach (var (tableName, rows) in snapshot)
        {
            if (!database.TryGetTable(tableName, out var table))
            {
                continue;
            }

            table.Delete(null);
            if (rows.Count > 0)
            {
                table.InsertBatch(rows);
            }
        }
    }
}
