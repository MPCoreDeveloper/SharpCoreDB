// <copyright file="MvccContext.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Threading;

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>
/// The ambient MVCC context of the current async flow: the transaction — or the pinned reader snapshot — the
/// statements running now belong to. <see cref="SharpCoreDB.Interfaces.ITable"/> carries no transaction parameter, so
/// a table on the store reads and writes through this scope: whoever owns the unit of work (the engine's transaction
/// scope, or a server's session manager) opens it around a statement:
/// <code>
/// using (MvccContext.Use(transaction))
/// {
///     // statements here read and write inside the transaction
/// }
/// </code>
/// With no scope a write is an autocommit transaction of its own and a read looks through a fresh snapshot. The
/// scope flows with the async context, so it never leaks to another session's statements on the same thread pool.
/// </summary>
public static class MvccContext
{
    private static readonly AsyncLocal<IMvccTransaction?> AmbientTransaction = new();
    private static readonly AsyncLocal<IMvccSnapshot?> AmbientSnapshot = new();

    /// <summary>Gets the transaction the current flow runs in, or <see langword="null"/> (autocommit).</summary>
    public static IMvccTransaction? CurrentTransaction => AmbientTransaction.Value;

    /// <summary>Gets the pinned reader snapshot of the current flow, or <see langword="null"/>.</summary>
    public static IMvccSnapshot? CurrentSnapshot => AmbientSnapshot.Value;

    /// <summary>Runs the calling flow in <paramref name="transaction"/> until the returned scope is disposed.</summary>
    /// <param name="transaction">The transaction.</param>
    /// <returns>The scope that restores the previous context.</returns>
    public static IDisposable Use(IMvccTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var previous = AmbientTransaction.Value;
        AmbientTransaction.Value = transaction;
        return new Scope(() => AmbientTransaction.Value = previous);
    }

    /// <summary>Runs the calling flow at <paramref name="snapshot"/> until the returned scope is disposed.</summary>
    /// <param name="snapshot">The pinned reader snapshot.</param>
    /// <returns>The scope that restores the previous context.</returns>
    public static IDisposable Use(IMvccSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var previous = AmbientSnapshot.Value;
        AmbientSnapshot.Value = snapshot;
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
