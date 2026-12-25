// <copyright file="MvccTransaction.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>
/// A transaction handle of <see cref="MvccStore"/>: identity, the snapshot it reads at and the versions it has written
/// but not committed (requirement R-CW, <c>docs/storage/MVCC_ENGINE_DESIGN.md</c>). Different transactions are used
/// from different threads freely; one handle is used by one thread at a time.
/// </summary>
internal sealed class MvccTransaction
{
    internal MvccTransaction(long txId, long snapshotLsn)
    {
        this.TxId = txId;
        this.SnapshotLsn = snapshotLsn;
    }

    /// <summary>Gets the transaction id.</summary>
    public long TxId { get; }

    /// <summary>Gets the snapshot: the committed watermark the transaction reads at.</summary>
    public long SnapshotLsn { get; }

    /// <summary>Gets the versions this transaction has written but not committed.</summary>
    internal List<MvccVersion> Writes { get; } = [];

    /// <summary>Gets or sets a value indicating whether the transaction has committed or rolled back.</summary>
    internal bool Finished { get; set; }
}

/// <summary>One version of a row: the value, the transaction that wrote it and its place in the LSN order.</summary>
internal sealed class MvccVersion
{
    /// <summary>Gets the table.</summary>
    public required string Table { get; init; }

    /// <summary>Gets the row key.</summary>
    public required string Key { get; init; }

    /// <summary>Gets the value, or <see langword="null"/> when the version deleted the row.</summary>
    public byte[]? Value { get; init; }

    /// <summary>Gets the id of the transaction that wrote the version.</summary>
    public required long BeginTx { get; init; }

    /// <summary>Gets or sets the commit LSN at which the version became visible.</summary>
    public long? BeginLsn { get; set; }

    /// <summary>Gets or sets the commit LSN at which a later version of the row superseded it.</summary>
    public long? EndLsn { get; set; }
}

/// <summary>
/// The row is owned by another open transaction: first-committer-wins, confined to that row (decision D1 in
/// <c>docs/storage/MVCC_ENGINE_DESIGN.md</c> §5). The caller retries the transaction; the database is never involved.
/// </summary>
internal sealed class MvccWriteConflictException(string table, string key, long ownerTxId)
    : Exception($"Row {table}.{key} is being written by open transaction {ownerTxId}; the conflict is that row.")
{
    /// <summary>Gets the table of the contested row.</summary>
    public string Table { get; } = table;

    /// <summary>Gets the key of the contested row.</summary>
    public string Key { get; } = key;
}
