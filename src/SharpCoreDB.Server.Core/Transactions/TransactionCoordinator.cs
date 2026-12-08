// <copyright file="TransactionCoordinator.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharpCoreDB;

namespace SharpCoreDB.Server.Core.Transactions;

/// <summary>
/// The write-buffer / read-through overlay for a per-session logical transaction (issue #613, slice 2). While a
/// transaction is open a single-row <c>INSERT</c> is buffered instead of applied; reads are answered from committed
/// state plus the buffer (via <c>Table/SingleFileTable.MatchesPredicate</c>). The buffer is flushed under the
/// database's storage transaction only when a read cannot be overlaid, or at commit.
/// </summary>
internal static class TransactionCoordinator
{
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Buffers a single-row INSERT for the open transaction. Returns <c>false</c> when the statement (or the schema
    /// needed to place its values) is not something the overlay can reproduce, so the caller materialises instead.
    /// </summary>
    /// <param name="session">The session holding the transaction.</param>
    /// <param name="database">The session's database.</param>
    /// <param name="sql">The INSERT statement.</param>
    /// <param name="parameters">Bound parameters.</param>
    /// <returns><c>true</c> when the statement was buffered.</returns>
    public static bool TryBufferInsert(ClientSession session, SharpCoreDB.Interfaces.IDatabase database, string sql, Dictionary<string, object?> parameters)
    {
        if (!StatementInspector.TryParseSingleRowInsert(sql, parameters, out var parsed))
        {
            return false;
        }

        IReadOnlyList<string>? columns = parsed.Columns;
        if (columns is null || columns.Count != parsed.Values.Count)
        {
            IReadOnlyList<SharpCoreDB.DataStructures.ColumnInfo> schema;
            try
            {
                schema = database.GetColumns(parsed.Table);
            }
            catch (Exception)
            {
                return false;
            }

            if (schema is null || schema.Count != parsed.Values.Count)
            {
                return false;
            }

            var names = new List<string>(schema.Count);
            foreach (var column in schema)
            {
                names.Add(column.Name);
            }

            columns = names;
        }

        session.PendingInserts ??= [];
        session.PendingInserts.Add(new BufferedInsert(sql, parameters, parsed.Table, columns, parsed.Values));
        return true;
    }

    /// <summary>Whether the session has buffered INSERTs for <paramref name="table"/>.</summary>
    /// <param name="session">The session.</param>
    /// <param name="table">The table to test.</param>
    /// <returns><c>true</c> when an overlay is needed for that table.</returns>
    public static bool HasPendingInsertsFor(ClientSession session, string table)
    {
        if (session.PendingInserts is not { Count: > 0 } pending)
        {
            return false;
        }

        return pending.Any(insert => string.Equals(insert.Table, table, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Flushes any buffered INSERTs into the database's storage transaction, taking ownership of the gate if needed.
    /// After this the session behaves like slice 1 (owner): the engine sees every write. Returns <c>false</c> when the
    /// gate could not be taken (another transaction is active).
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="connection">A pooled connection to the session's database.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>true</c> when the buffer is materialised; <c>false</c> on gate timeout.</returns>
    public static async Task<bool> MaterializeAsync(ClientSession session, PooledConnection connection, CancellationToken cancellationToken)
    {
        if (session.StorageTransactionOpen)
        {
            return true;
        }

        var gate = session.DatabaseInstance.TransactionGate;
        if (!gate.IsOwner(session.SessionId))
        {
            if (!await gate.AcquireOwnershipAsync(session.SessionId, GateTimeout, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            try
            {
                connection.Database.BeginStorageTransactionOnly();
            }
            catch
            {
                gate.ReleaseOwnership(session.SessionId);
                throw;
            }
        }

        session.StorageTransactionOpen = true;

        if (session.PendingInserts is { Count: > 0 } pending)
        {
            try
            {
                foreach (var insert in pending)
                {
                    await connection.Database.ExecuteSQLAsync(insert.Sql, insert.Parameters, cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                gate.ReleaseOwnership(session.SessionId);
                session.StorageTransactionOpen = false;
                throw;
            }

            pending.Clear();
        }

        return true;
    }

    /// <summary>
    /// Builds the extra rows a read must see for read-your-writes: the buffered INSERTs for <paramref name="table"/>
    /// that satisfy <paramref name="where"/>, projected to <paramref name="projection"/> (or the whole row for <c>*</c>).
    /// </summary>
    /// <param name="database">The session's database (to resolve the table's predicate semantics).</param>
    /// <param name="session">The session holding the transaction.</param>
    /// <param name="table">The queried table.</param>
    /// <param name="where">The WHERE clause, or <c>null</c>.</param>
    /// <param name="projection">The explicit projection, or <c>null</c> for <c>*</c>.</param>
    /// <returns>The rows to append to the committed result.</returns>
    public static List<Dictionary<string, object>> BuildOverlay(
        SharpCoreDB.Interfaces.IDatabase database,
        ClientSession session,
        string table,
        string? where,
        IReadOnlyList<string>? projection)
    {
        List<Dictionary<string, object>> extra = [];
        if (session.PendingInserts is not { Count: > 0 } pending)
        {
            return extra;
        }

        database.TryGetTable(table, out var tableObject);

        foreach (var insert in pending)
        {
            var row = BuildOverlayRow(insert, table, tableObject, where, projection);
            if (row is not null)
            {
                extra.Add(row);
            }
        }

        return extra;
    }

    private static Dictionary<string, object>? BuildOverlayRow(
        BufferedInsert insert,
        string table,
        SharpCoreDB.Interfaces.ITable? tableObject,
        string? where,
        IReadOnlyList<string>? projection)
    {
        if (!string.Equals(insert.Table, table, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        for (var k = 0; k < insert.Columns.Count; k++)
        {
            row[insert.Columns[k]] = insert.Values[k] ?? DBNull.Value;
        }

        if (tableObject is not null && !Matches(tableObject, row, where))
        {
            return null;
        }

        if (projection is null)
        {
            return row;
        }

        var projected = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in projection)
        {
            if (row.TryGetValue(column, out var value))
            {
                projected[column] = value;
            }
        }

        return projected;
    }

    private static bool Matches(SharpCoreDB.Interfaces.ITable table, Dictionary<string, object> row, string? where) =>
        table switch
        {
            SharpCoreDB.DataStructures.Table typed => typed.MatchesPredicate(row, where),
            SharpCoreDB.SingleFileTable typed => typed.MatchesPredicate(row, where),
            _ => true,
        };
}
