// <copyright file="AdvisoryLockRegistry.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>
/// The PostgreSQL advisory locks of one hosted database (issue #914). A key — a single 64-bit value
/// (<c>pg_advisory_lock(key)</c>) or a pair of 32-bit values (<c>pg_advisory_lock(high, low)</c>), two key spaces that
/// never overlap (<see cref="AdvisoryLockKey"/>) — is held by one session at a time. Locks come in two scopes:
/// transaction-scoped (released by <see cref="ReleaseTransaction"/>, which the transaction's end calls) and
/// session-scoped (held until <see cref="Unlock"/> or the session ends). A session that asks again for a key it
/// already holds just counts up, as in PostgreSQL; another session's try answers <see langword="false"/> at once, and
/// its blocking form waits in <see cref="AcquireAsync"/>.
/// <para>
/// The registry lives on the <see cref="DatabaseInstance"/> beside its transaction gate, so two hosted databases never
/// contend for the same key — PostgreSQL's per-database scope falls out of the object graph.
/// </para>
/// </summary>
internal sealed class AdvisoryLockRegistry
{
    private readonly Lock _sync = new();
    private readonly Dictionary<AdvisoryLockKey, Holder> _holders = [];
    private readonly Dictionary<AdvisoryLockKey, List<TaskCompletionSource<bool>>> _waiters = [];

    /// <summary>Gets how many keys are held, by any session and in either scope.</summary>
    public int HeldKeys
    {
        get
        {
            lock (_sync)
            {
                return _holders.Count;
            }
        }
    }

    /// <summary>
    /// Takes the key for <paramref name="sessionId"/> when it is free or already held by that session
    /// (<c>pg_try_advisory_*</c>): answers at once, never waits.
    /// </summary>
    /// <param name="sessionId">The asking session.</param>
    /// <param name="key">The advisory key, in its own key space.</param>
    /// <param name="sessionScoped">Session-scoped (<c>true</c>) or transaction-scoped (<c>false</c>).</param>
    /// <returns>Whether the session now holds the key.</returns>
    public bool TryAcquire(string sessionId, AdvisoryLockKey key, bool sessionScoped)
    {
        lock (_sync)
        {
            return TryTakeLocked(sessionId, key, sessionScoped);
        }
    }

    /// <summary>
    /// Takes the key for <paramref name="sessionId"/>, waiting while another session holds it (<c>pg_advisory_*</c>):
    /// up to <paramref name="timeout"/> — then <see cref="PgTransactionBusyException"/> (SQLSTATE 55P03), the gate's
    /// own timeout and error, so a waiting lock and a waiting statement answer alike — or
    /// <paramref name="cancellationToken"/> when the client is gone.
    /// </summary>
    /// <param name="sessionId">The asking session.</param>
    /// <param name="key">The advisory key, in its own key space.</param>
    /// <param name="sessionScoped">Session-scoped (<c>true</c>) or transaction-scoped (<c>false</c>).</param>
    /// <param name="timeout">How long to wait for the holder.</param>
    /// <param name="cancellationToken">The connection's cancellation.</param>
    /// <returns>A task that completes when the key is held.</returns>
    public async Task AcquireAsync(
        string sessionId,
        AdvisoryLockKey key,
        bool sessionScoped,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (TryTakeLocked(sessionId, key, sessionScoped))
            {
                return;
            }
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        while (true)
        {
            Task waiter;
            lock (_sync)
            {
                if (TryTakeLocked(sessionId, key, sessionScoped))
                {
                    return;
                }

                var source = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!_waiters.TryGetValue(key, out var waiting))
                {
                    waiting = [];
                    _waiters[key] = waiting;
                }

                waiting.Add(source);
                waiter = source.Task;
            }

            try
            {
                await waiter.WaitAsync(timeoutSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw new PgTransactionBusyException();
            }
        }
    }

    /// <summary>
    /// Releases one session-scoped hold of the key (<c>pg_advisory_unlock</c>): <see langword="true"/> when this
    /// session held one, <see langword="false"/> when it did not — a key held only as a transaction-scoped lock is
    /// not unlocked by this, as in PostgreSQL.
    /// </summary>
    /// <param name="sessionId">The session unlocking.</param>
    /// <param name="key">The advisory key, in its own key space — unlocking the other form of the same numbers answers <see langword="false"/>.</param>
    /// <returns>Whether a session-scoped hold was released.</returns>
    public bool Unlock(string sessionId, AdvisoryLockKey key)
    {
        lock (_sync)
        {
            if (!_holders.TryGetValue(key, out var holder) || holder.SessionId != sessionId || holder.SessionCount == 0)
            {
                return false;
            }

            holder.SessionCount--;
            if (!holder.IsHeld)
            {
                _holders.Remove(key);
                WakeLocked(key);
            }

            return true;
        }
    }

    /// <summary>
    /// Drops the session's transaction-scoped holds: the transaction ended (commit, rollback or the implicit
    /// transaction of a statement). Session-scoped holds stay.
    /// </summary>
    /// <param name="sessionId">The session whose transaction ended.</param>
    public void ReleaseTransaction(string sessionId) => Release(sessionId, bothScopes: false);

    /// <summary>Drops every hold of the session, both scopes — the session ended, so nothing may outlive it.</summary>
    /// <param name="sessionId">The session that ended.</param>
    public void ReleaseSession(string sessionId) => Release(sessionId, bothScopes: true);

    private void Release(string sessionId, bool bothScopes)
    {
        lock (_sync)
        {
            List<AdvisoryLockKey>? freed = null;
            foreach (var (key, holder) in _holders)
            {
                if (holder.SessionId != sessionId)
                {
                    continue;
                }

                holder.TransactionCount = 0;
                if (bothScopes)
                {
                    holder.SessionCount = 0;
                }

                if (!holder.IsHeld)
                {
                    (freed ??= []).Add(key);
                }
            }

            if (freed is null)
            {
                return;
            }

            foreach (var key in freed)
            {
                _holders.Remove(key);
                WakeLocked(key);
            }
        }
    }

    private bool TryTakeLocked(string sessionId, AdvisoryLockKey key, bool sessionScoped)
    {
        if (_holders.TryGetValue(key, out var holder))
        {
            if (holder.SessionId != sessionId)
            {
                return false;
            }
        }
        else
        {
            holder = new Holder(sessionId);
            _holders[key] = holder;
        }

        if (sessionScoped)
        {
            holder.SessionCount++;
        }
        else
        {
            holder.TransactionCount++;
        }

        return true;
    }

    /// <summary>Wakes every waiter of the key: each re-checks and takes the key or queues again — no wakeup is lost.</summary>
    private void WakeLocked(AdvisoryLockKey key)
    {
        if (_waiters.Remove(key, out var waiting))
        {
            foreach (var waiter in waiting)
            {
                waiter.TrySetResult(true);
            }
        }
    }

    private sealed class Holder(string sessionId)
    {
        public string SessionId { get; } = sessionId;

        public int TransactionCount { get; set; }

        public int SessionCount { get; set; }

        public bool IsHeld => TransactionCount > 0 || SessionCount > 0;
    }
}
