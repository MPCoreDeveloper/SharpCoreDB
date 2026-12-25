// <copyright file="MvccWriteConflictException.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>
/// The row is owned by another open transaction, or was committed by another transaction after this one's snapshot:
/// first-committer-wins, confined to that row (decision D1 in <c>docs/storage/MVCC_ENGINE_DESIGN.md</c> §5). Nothing
/// waits and no deadlock is possible; the refused transaction keeps every other row it wrote. The caller retries the
/// transaction — mapping the refusal to a retryable SQLSTATE (<c>40001</c>) is a host policy, not the store's.
/// </summary>
/// <param name="table">The table of the contested row.</param>
/// <param name="key">The key of the contested row.</param>
/// <param name="ownerTxId">The open transaction that owns the row, or the transaction that committed the newer version.</param>
/// <param name="committed">
/// Whether <paramref name="ownerTxId"/> has already committed a version of the row after the writer's snapshot
/// (issue #917: the check used to look at open holders only, so a transaction with an older snapshot overwrote a
/// committed write).
/// </param>
public sealed class MvccWriteConflictException(string table, string key, long ownerTxId, bool committed = false)
    : Exception(committed
        ? $"Row {table}.{key} was changed by transaction {ownerTxId} after this transaction's snapshot; the conflict is that row."
        : $"Row {table}.{key} is being written by open transaction {ownerTxId}; the conflict is that row.")
{
    /// <summary>Gets the table of the contested row.</summary>
    public string Table { get; } = table;

    /// <summary>Gets the key of the contested row.</summary>
    public string Key { get; } = key;

    /// <summary>Gets the transaction that owns the row, or committed the newer version of it.</summary>
    public long OwnerTransactionId { get; } = ownerTxId;

    /// <summary>Gets a value indicating whether the conflict is a version committed after the writer's snapshot.</summary>
    public bool OwnerCommitted { get; } = committed;
}
