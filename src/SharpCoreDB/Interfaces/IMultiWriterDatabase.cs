// <copyright file="IMultiWriterDatabase.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Interfaces;

using SharpCoreDB.Storage.Mvcc;

/// <summary>
/// A database whose tables live on the MVCC row store (<see cref="ConcurrencyMode.MultiWriter"/>): the engine-side
/// contract a host uses to open transactions and snapshots (requirement R-CW,
/// <c>docs/storage/MVCC_ENGINE_DESIGN.md</c>). The engine owns the store and the tables; who holds which transaction
/// — a session registry, a retry policy, row locks — is the host's business and stays in the host.
/// </summary>
public interface IMultiWriterDatabase
{
    /// <summary>
    /// Gets how this database admits writer transactions. A host checks this before asking for
    /// <see cref="MvccStore"/>: a single-writer database has no MVCC store.
    /// </summary>
    ConcurrencyMode ConcurrencyMode { get; }

    /// <summary>
    /// Gets the database's MVCC row store: the transactions (<see cref="IMvccStore.Begin"/>) and snapshot leases
    /// (<see cref="IMvccStore.AcquireSnapshot"/>) a host opens per session and per statement.
    /// </summary>
    /// <exception cref="InvalidOperationException">The database is not <see cref="ConcurrencyMode.MultiWriter"/>.</exception>
    IMvccStore MvccStore { get; }
}
