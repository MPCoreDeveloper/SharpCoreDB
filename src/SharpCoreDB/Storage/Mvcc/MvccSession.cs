// <copyright file="MvccSession.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Threading;

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>
/// The ambient MVCC context of the current flow (phase 2b-2 of requirement R-CW): the transaction — or the pinned
/// reader snapshot — the statements running now belong to. <see cref="MvccTable"/> reads and writes through it,
/// because <see cref="SharpCoreDB.Interfaces.ITable"/> carries no transaction parameter; the transaction scope (the
/// engine's, and later the server's session) opens the scope around a statement. An operation with no scope runs in
/// a transaction of its own and commits it at once (autocommit), or reads through a snapshot lease.
/// </summary>
internal static class MvccSession
{
    private static readonly AsyncLocal<MvccTransaction?> AmbientTransaction = new();
    private static readonly AsyncLocal<MvccSnapshotLease?> AmbientSnapshot = new();

    /// <summary>Gets the transaction the current flow runs in, or <see langword="null"/> (autocommit).</summary>
    public static MvccTransaction? CurrentTransaction => AmbientTransaction.Value;

    /// <summary>Gets the pinned reader snapshot of the current flow, or <see langword="null"/>.</summary>
    public static MvccSnapshotLease? CurrentSnapshot => AmbientSnapshot.Value;

    /// <summary>Runs the calling flow in <paramref name="transaction"/> until the returned scope is disposed.</summary>
    /// <param name="transaction">The transaction.</param>
    /// <returns>The scope that restores the previous context.</returns>
    public static IDisposable Use(MvccTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var previous = AmbientTransaction.Value;
        AmbientTransaction.Value = transaction;
        return new Scope(() => AmbientTransaction.Value = previous);
    }

    /// <summary>Runs the calling flow at <paramref name="lease"/> until the returned scope is disposed.</summary>
    /// <param name="lease">The pinned reader snapshot.</param>
    /// <returns>The scope that restores the previous context.</returns>
    public static IDisposable Use(MvccSnapshotLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var previous = AmbientSnapshot.Value;
        AmbientSnapshot.Value = lease;
        return new Scope(() => AmbientSnapshot.Value = previous);
    }

    private sealed class Scope(Action restore) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                restore();
            }
        }
    }
}
