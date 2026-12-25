// <copyright file="AdvisoryLockRegistry.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>
/// The PostgreSQL advisory locks of one hosted database (issue #914; the shared variants and
/// <c>pg_advisory_unlock_all</c> in #920). A key — a single 64-bit value (<c>pg_advisory_lock(key)</c>) or a pair of
/// 32-bit values (<c>pg_advisory_lock(high, low)</c>), two key spaces that never overlap
/// (<see cref="AdvisoryLockKey"/>) — is held either **exclusively** by one session or **shared** by any number of
/// sessions: an exclusive hold excludes every other session's holds of either kind, and a shared hold excludes
/// another session's exclusive hold. Locks come in two scopes: transaction-scoped (released by
/// <see cref="ReleaseTransaction"/>, which the transaction's end calls) and session-scoped (held until
/// <see cref="Unlock"/>, <see cref="UnlockShared"/>, <see cref="UnlockAllSession"/> or the session ends). A session
/// that asks again for a hold it already has just counts up, as in PostgreSQL; another session's try answers
/// <see langword="false"/> at once, and its blocking form waits in <see cref="AcquireAsync"/>.
/// <para>
/// The registry lives on the <see cref="DatabaseInstance"/> beside its transaction gate, so two hosted databases never
/// contend for the same key — PostgreSQL's per-database scope falls out of the object graph.
/// </para>
/// </summary>
internal sealed class AdvisoryLockRegistry
{
    private readonly Lock _sync = new();
    private readonly Dictionary<AdvisoryLockKey, LockEntry> _locks = [];
    private readonly Dictionary<AdvisoryLockKey, List<TaskCompletionSource<bool>>> _waiters = [];

    /// <summary>Gets how many keys are held, by any session, in either scope and either kind.</summary>
    public int HeldKeys
    {
        get
        {
            lock (_sync)
            {
                return _locks.Count;
            }
        }
    }

    /// <summary>
    /// Takes the key for <paramref name="sessionId"/> when it is free or already held by that session in a
    /// compatible way (<c>pg_try_advisory_*</c>): answers at once, never waits.
    /// </summary>
    /// <param name="sessionId">The asking session.</param>
    /// <param name="key">The advisory key, in its own key space.</param>
    /// <param name="sessionScoped">Session-scoped (<c>true</c>) or transaction-scoped (<c>false</c>).</param>
    /// <param name="shared">Shared (<c>true</c>, the <c>*_shared</c> forms) or exclusive (<c>false</c>).</param>
    /// <returns>Whether the session now holds the key.</returns>
    public bool TryAcquire(string sessionId, AdvisoryLockKey key, bool sessionScoped, bool shared = false)
    {
        lock (_sync)
        {
            return TryTakeLocked(sessionId, key, sessionScoped, shared);
        }
    }

    /// <summary>
    /// Takes the key for <paramref name="sessionId"/>, waiting while it conflicts with another session's hold
    /// (<c>pg_advisory_*</c>): up to <paramref name="timeout"/> — then <see cref="PgTransactionBusyException"/>
    /// (SQLSTATE 55P03), the gate's own timeout and error — or <paramref name="cancellationToken"/> when the client
    /// is gone.
    /// </summary>
    /// <param name="sessionId">The asking session.</param>
    /// <param name="key">The advisory key, in its own key space.</param>
    /// <param name="sessionScoped">Session-scoped (<c>true</c>) or transaction-scoped (<c>false</c>).</param>
    /// <param name="shared">Shared (<c>true</c>, the <c>*_shared</c> forms) or exclusive (<c>false</c>).</param>
    /// <param name="timeout">How long to wait for the conflicting holders.</param>
    /// <param name="cancellationToken">The connection's cancellation.</param>
    /// <returns>A task that completes when the key is held.</returns>
    public async Task AcquireAsync(
        string sessionId,
        AdvisoryLockKey key,
        bool sessionScoped,
        bool shared,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (TryTakeLocked(sessionId, key, sessionScoped, shared))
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
                if (TryTakeLocked(sessionId, key, sessionScoped, shared))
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
    /// Releases one exclusive session-scoped hold of the key (<c>pg_advisory_unlock</c>): <see langword="true"/> when
    /// this session held one, <see langword="false"/> when it did not — a shared hold, or a hold that is only
    /// transaction-scoped, is not unlocked by this, as in PostgreSQL.
    /// </summary>
    /// <param name="sessionId">The session unlocking.</param>
    /// <param name="key">The advisory key, in its own key space.</param>
    /// <returns>Whether an exclusive session-scoped hold was released.</returns>
    public bool Unlock(string sessionId, AdvisoryLockKey key)
    {
        lock (_sync)
        {
            if (!_locks.TryGetValue(key, out var entry) || entry.Exclusive is not { } holder ||
                holder.SessionId != sessionId || holder.SessionCount == 0)
            {
                return false;
            }

            holder.SessionCount--;
            FinishUnlockLocked(key, entry);
            return true;
        }
    }

    /// <summary>
    /// Releases one shared session-scoped hold of the key (<c>pg_advisory_unlock_shared</c>): <see langword="true"/>
    /// when this session held one, <see langword="false"/> otherwise — an exclusive hold is not unlocked by this, as
    /// in PostgreSQL.
    /// </summary>
    /// <param name="sessionId">The session unlocking.</param>
    /// <param name="key">The advisory key, in its own key space.</param>
    /// <returns>Whether a shared session-scoped hold was released.</returns>
    public bool UnlockShared(string sessionId, AdvisoryLockKey key)
    {
        lock (_sync)
        {
            if (!_locks.TryGetValue(key, out var entry) || entry.Shared is not { } shared ||
                !shared.TryGetValue(sessionId, out var holder) || holder.SessionCount == 0)
            {
                return false;
            }

            holder.SessionCount--;
            FinishUnlockLocked(key, entry);
            return true;
        }
    }

    /// <summary>
    /// Drops every session-scoped hold the session has, exclusive or shared, on every key —
    /// <c>pg_advisory_unlock_all()</c> (issue #920). Transaction-scoped holds stay until the transaction ends, as in
    /// PostgreSQL.
    /// </summary>
    /// <param name="sessionId">The session releasing its session-scoped holds.</param>
    public void UnlockAllSession(string sessionId) => Release(sessionId, ReleaseMode.Session, allKeys: true);

    /// <summary>
    /// Drops the session's transaction-scoped holds, exclusive and shared alike: the transaction ended (commit,
    /// rollback or the implicit transaction of a statement). Session-scoped holds stay.
    /// </summary>
    /// <param name="sessionId">The session whose transaction ended.</param>
    public void ReleaseTransaction(string sessionId) => Release(sessionId, ReleaseMode.Transaction, allKeys: false);

    /// <summary>Drops every hold of the session, both scopes and both kinds — the session ended, so nothing may outlive it.</summary>
    /// <param name="sessionId">The session that ended.</param>
    public void ReleaseSession(string sessionId) => Release(sessionId, ReleaseMode.Everything, allKeys: false);

    /// <summary>
    /// Ends a hold: a key nothing holds any more leaves the table and its waiters are woken — and waiters wake on any
    /// release, so a shared waiter learns of an exclusive holder's departure too (they re-check and queue again, no
    /// wakeup is lost).
    /// </summary>
    private void FinishUnlockLocked(AdvisoryLockKey key, LockEntry entry)
    {
        entry.Prune();
        if (!entry.IsHeld)
        {
            _locks.Remove(key);
        }

        WakeLocked(key);
    }

    private void Release(string sessionId, ReleaseMode mode, bool allKeys)
    {
        lock (_sync)
        {
            List<AdvisoryLockKey>? wake = null;
            List<AdvisoryLockKey>? emptied = null;
            foreach (var (key, entry) in _locks)
            {
                var changed = false;
                if (allKeys || entry.Exclusive?.SessionId == sessionId)
                {
                    changed |= ReleaseFrom(entry.Exclusive, sessionId, mode);
                }

                if (entry.Shared is { } shared)
                {
                    foreach (var (sharedSession, holder) in shared)
                    {
                        if (allKeys || sharedSession == sessionId)
                        {
                            changed |= ReleaseFrom(holder, sessionId, mode);
                        }
                    }

                    changed |= shared.Count == 0;
                }

                if (!changed)
                {
                    continue;
                }

                entry.Prune();
                (wake ??= []).Add(key);
                if (!entry.IsHeld)
                {
                    (emptied ??= []).Add(key);
                }
            }

            if (emptied is not null)
            {
                foreach (var key in emptied)
                {
                    _locks.Remove(key);
                }
            }

            if (wake is not null)
            {
                foreach (var key in wake)
                {
                    WakeLocked(key);
                }
            }
        }
    }

    private static bool ReleaseFrom(Holder? holder, string sessionId, ReleaseMode mode)
    {
        if (holder is null || holder.SessionId != sessionId || !holder.IsHeld)
        {
            return false;
        }

        var changed = false;
        if (mode != ReleaseMode.Session && holder.TransactionCount > 0)
        {
            holder.TransactionCount = 0;
            changed = true;
        }

        if (mode != ReleaseMode.Transaction && holder.SessionCount > 0)
        {
            holder.SessionCount = 0;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Takes the key when nothing conflicts: an exclusive hold conflicts with every other session's hold of either
    /// kind; a shared hold conflicts only with another session's exclusive hold. A session's own holds never conflict
    /// with each other (its shared hold does not block its own upgrade — the other holders do).
    /// </summary>
    private bool TryTakeLocked(string sessionId, AdvisoryLockKey key, bool sessionScoped, bool shared)
    {
        if (!_locks.TryGetValue(key, out var entry))
        {
            entry = new LockEntry();
            _locks[key] = entry;
        }

        if (shared)
        {
            if (entry.Exclusive is { } exclusive && exclusive.SessionId != sessionId)
            {
                return false;
            }

            entry.Shared ??= new Dictionary<string, Holder>(StringComparer.Ordinal);
            if (!entry.Shared.TryGetValue(sessionId, out var sharedHolder))
            {
                sharedHolder = new Holder(sessionId);
                entry.Shared[sessionId] = sharedHolder;
            }

            if (sessionScoped)
            {
                sharedHolder.SessionCount++;
            }
            else
            {
                sharedHolder.TransactionCount++;
            }

            return true;
        }

        if (entry.Exclusive is { } held && held.SessionId != sessionId)
        {
            return false;
        }

        if (entry.Shared is { Count: > 0 } readers)
        {
            foreach (var reader in readers.Keys)
            {
                if (reader != sessionId)
                {
                    return false;
                }
            }
        }

        var holder = entry.Exclusive ??= new Holder(sessionId);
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

    /// <summary>Which holds a release ends: the transaction's, the session's, or both.</summary>
    private enum ReleaseMode
    {
        Transaction,
        Session,
        Everything,
    }

    /// <summary>What is held on one key: the exclusive holder, and the shared holders by session.</summary>
    private sealed class LockEntry
    {
        public Holder? Exclusive { get; set; }

        public Dictionary<string, Holder>? Shared { get; set; }

        public bool IsHeld => Exclusive is not null || Shared is { Count: > 0 };

        /// <summary>Forgets holders with no hold left, so a held key never carries an empty record.</summary>
        public void Prune()
        {
            if (Exclusive is { IsHeld: false })
            {
                Exclusive = null;
            }

            if (Shared is not { } shared)
            {
                return;
            }

            List<string>? done = null;
            foreach (var (sessionId, holder) in shared)
            {
                if (!holder.IsHeld)
                {
                    (done ??= []).Add(sessionId);
                }
            }

            if (done is null)
            {
                return;
            }

            foreach (var sessionId in done)
            {
                shared.Remove(sessionId);
            }

            if (shared.Count == 0)
            {
                Shared = null;
            }
        }
    }

    /// <summary>One session's holds on one key: how many holds of each scope it has taken.</summary>
    private sealed class Holder(string sessionId)
    {
        public string SessionId { get; } = sessionId;

        public int TransactionCount { get; set; }

        public int SessionCount { get; set; }

        public bool IsHeld => TransactionCount > 0 || SessionCount > 0;
    }
}
