// <copyright file="RowLockRegistry.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>
/// Raised when a row-locking clause could not claim a row: another session holds it and the statement asked not to wait
/// (<c>NOWAIT</c>) or the bounded wait ran out. SQLSTATE <c>55P03</c> (lock_not_available), like the single-writer gate.
/// </summary>
internal sealed class PgRowLockedException(string table, string key)
    : Exception($"could not obtain lock on row \"{table}\" ({key}): it is locked by another transaction.");

/// <summary>
/// The row locks <c>SELECT … FOR UPDATE</c> holds on a multi-writer database (requirement R-CW, R6): a row claimed by a
/// session's open transaction, so two workers claim different rows instead of the whole database (the single-writer
/// engine has one gate for everything, which is what this replaces).
/// <para>
/// Per hosted database, beside <see cref="DatabaseInstance.TransactionGate"/>. A lock is the row — <c>(table, key)</c> —
/// and its owner is the session: a claim usually happens inside the session's transaction and is released when that
/// transaction ends (<see cref="ReleaseSession"/>, called from commit, rollback and session removal); in autocommit the
/// claim is checked but not remembered, because the transaction is the statement. One lock manager for every row of the
/// database, never one lock for the database.
/// </para>
/// </summary>
internal sealed class RowLockRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Table, string Key), string> _owners = [];
    private readonly Dictionary<string, HashSet<(string Table, string Key)>> _bySession = [];

    /// <summary>
    /// Tries to claim a row for <paramref name="sessionId"/> without waiting. A row held by another session answers
    /// <see langword="false"/>; a free row, or one this session already holds, is claimed and answers
    /// <see langword="true"/>.
    /// </summary>
    /// <param name="sessionId">The claiming session.</param>
    /// <param name="table">The table.</param>
    /// <param name="key">The row key (the primary key value as invariant text).</param>
    /// <param name="remember">Whether the claim outlives the statement — <see langword="true"/> inside an open
    /// transaction, <see langword="false"/> in autocommit (the transaction is the statement).</param>
    /// <returns><see langword="true"/> when the row is now this session's; <see langword="false"/> when another
    /// session holds it.</returns>
    public bool TryClaim(string sessionId, string table, string key, bool remember)
    {
        if (table.Length == 0 || key.Length == 0)
        {
            return true;
        }

        lock (_gate)
        {
            var row = (table, key);
            if (_owners.TryGetValue(row, out var owner) && !string.Equals(owner, sessionId, StringComparison.Ordinal))
            {
                return false;
            }

            if (remember)
            {
                _owners[row] = sessionId;
                if (!_bySession.TryGetValue(sessionId, out var held))
                {
                    held = [];
                    _bySession[sessionId] = held;
                }

                held.Add(row);
            }

            return true;
        }
    }

    /// <summary>
    /// Claims a row for <paramref name="sessionId"/>, waiting up to <paramref name="timeout"/> while another session
    /// holds it (the plain <c>FOR UPDATE</c> form). Returns <see langword="false"/> when the wait ran out.
    /// </summary>
    /// <param name="sessionId">The claiming session.</param>
    /// <param name="table">The table.</param>
    /// <param name="key">The row key.</param>
    /// <param name="remember">Whether the claim outlives the statement.</param>
    /// <param name="timeout">How long to wait for the holder.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when the row was claimed.</returns>
    public async Task<bool> WaitAsync(
        string sessionId,
        string table,
        string key,
        bool remember,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (TryClaim(sessionId, table, key, remember))
            {
                return true;
            }

            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            await Task.Delay(5, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Releases every row lock <paramref name="sessionId"/> holds. Idempotent.</summary>
    /// <param name="sessionId">The session whose transaction ended (or that vanished).</param>
    public void ReleaseSession(string sessionId)
    {
        lock (_gate)
        {
            if (_bySession.Remove(sessionId, out var held))
            {
                foreach (var row in held)
                {
                    if (_owners.TryGetValue(row, out var owner) && string.Equals(owner, sessionId, StringComparison.Ordinal))
                    {
                        _owners.Remove(row);
                    }
                }
            }
        }
    }
}
