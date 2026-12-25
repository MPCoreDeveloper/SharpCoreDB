// <copyright file="MvccSnapshotLease.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Threading;

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>
/// The pinned read snapshot <see cref="MvccStore"/> hands out (the <see cref="IMvccSnapshot"/> callers see — phase
/// 2b-1 of requirement R-CW): an autocommit reader — a plain <c>SELECT</c>, requirement R2 — reads the state at the
/// moment of <see cref="MvccStore.AcquireSnapshot"/> and never waits for a writer. Until the lease is disposed the
/// store's oldest active snapshot never passes this one, so purge and checkpoint keep the versions it reads.
/// </summary>
internal sealed class MvccSnapshotLease : IMvccSnapshot
{
    private readonly MvccStore _store;
    private int _released;

    internal MvccSnapshotLease(MvccStore store, long leaseId, long commitLsn)
    {
        _store = store;
        Id = leaseId;
        SnapshotLsn = commitLsn;
    }

    /// <summary>Gets the lease's id in the store.</summary>
    public long Id { get; }

    /// <inheritdoc />
    public long SnapshotLsn { get; }

    /// <summary>Gets the commit LSN the lease pinned — the snapshot its reads use, under the store's own name.</summary>
    public long CommitLsn => SnapshotLsn;

    /// <inheritdoc />
    public byte[]? Read(string table, string key) => _store.ReadAt(SnapshotLsn, table, key);

    /// <inheritdoc />
    public IReadOnlyList<MvccRow> Scan(string table) => _store.ScanAt(SnapshotLsn, table);

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _store.ReleaseSnapshot(Id);
        }
    }
}

