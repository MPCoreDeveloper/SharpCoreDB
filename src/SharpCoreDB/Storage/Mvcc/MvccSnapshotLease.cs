// <copyright file="MvccSnapshotLease.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Threading;

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>
/// A pinned read snapshot of <see cref="MvccStore"/> (phase 2b-1 of requirement R-CW): an autocommit reader — a plain
/// <c>SELECT</c>, requirement R2 — reads the state at the moment of <see cref="MvccStore.AcquireSnapshot"/> and never
/// waits for a writer. Until the lease is disposed the store's oldest active snapshot never passes this one, so purge
/// and checkpoint keep the versions it reads.
/// </summary>
internal sealed class MvccSnapshotLease : IDisposable
{
    private readonly MvccStore _store;
    private int _released;

    internal MvccSnapshotLease(MvccStore store, long leaseId, long commitLsn)
    {
        _store = store;
        Id = leaseId;
        CommitLsn = commitLsn;
    }

    /// <summary>Gets the lease's id in the store.</summary>
    public long Id { get; }

    /// <summary>Gets the commit LSN the lease pinned — the snapshot its reads use.</summary>
    public long CommitLsn { get; }

    /// <summary>Reads a row as this snapshot sees it (the visibility rule of <see cref="MvccStore.Read"/>, no own writes).</summary>
    /// <param name="table">The table.</param>
    /// <param name="key">The row key.</param>
    /// <returns>The visible value, or <see langword="null"/> when the row does not exist for this snapshot.</returns>
    public byte[]? Read(string table, string key) => _store.ReadAt(CommitLsn, table, key);

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _store.ReleaseSnapshot(Id);
        }
    }
}
