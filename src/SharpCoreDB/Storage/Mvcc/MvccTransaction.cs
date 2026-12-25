// <copyright file="MvccTransaction.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Threading;

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>
/// The transaction handle <see cref="MvccStore"/> hands out (the <see cref="IMvccTransaction"/> callers see):
/// identity, the snapshot it reads at and the versions it has written but not committed (requirement R-CW,
/// <c>docs/storage/MVCC_ENGINE_DESIGN.md</c>). Every operation is delegated to the store that owns the log and the
/// version chains; the handle adds nothing but the caller's place in the LSN order. Different transactions are used
/// from different threads freely; one handle is used by one thread at a time.
/// </summary>
internal sealed class MvccTransaction : IMvccTransaction
{
    private readonly MvccStore _store;
    private int _disposed;

    internal MvccTransaction(MvccStore store, long txId, long snapshotLsn)
    {
        _store = store;
        TxId = txId;
        SnapshotLsn = snapshotLsn;
    }

    /// <inheritdoc />
    public long Id => TxId;

    /// <summary>Gets the transaction id — the store's own name for <see cref="Id"/>.</summary>
    internal long TxId { get; }

    /// <inheritdoc />
    public long SnapshotLsn { get; }

    /// <inheritdoc />
    public bool IsFinished => Finished;

    /// <summary>Gets the versions this transaction has written but not committed.</summary>
    internal List<MvccVersion> Writes { get; } = [];

    /// <summary>Gets or sets a value indicating whether the transaction has committed or rolled back.</summary>
    internal bool Finished { get; set; }

    /// <inheritdoc />
    public byte[]? Read(string table, string key) => _store.Read(this, table, key);

    /// <inheritdoc />
    public void Write(string table, string key, byte[]? value) => _store.Set(this, table, key, value);

    /// <inheritdoc />
    public IReadOnlyList<MvccRow> Scan(string table) => _store.Scan(this, table);

    /// <inheritdoc />
    public long Commit() => _store.Commit(this);

    /// <inheritdoc />
    public void Rollback() => _store.Rollback(this);

    /// <summary>Rolls an unfinished transaction back — the safe exit when its owner disposes it without committing.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0 || Finished)
        {
            return;
        }

        _store.Rollback(this);
    }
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

