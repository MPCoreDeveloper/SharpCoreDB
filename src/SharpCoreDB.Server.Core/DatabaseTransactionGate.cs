// <copyright file="DatabaseTransactionGate.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>
/// Serializes access to a database's single storage transaction (issue #564).
/// <para>
/// A session that begins a transaction takes no lock until its first write. That write takes <i>ownership</i> of
/// the gate and begins the engine's storage transaction; the owner then reads its own uncommitted writes normally.
/// Every other session (transaction or not) enters the gate for the duration of a single statement, so it never
/// observes uncommitted rows and never executes inside someone else's storage transaction. The owner releases the
/// gate on commit, rollback or session removal.
/// </para>
/// <para>
/// This is the tractable first slice of per-session isolation: two sessions can <c>BeginTransaction</c> at the same
/// time, and execution is serialized rather than blocked at <c>Begin</c>. The buffered/overlay variant that removes
/// the serialization window is deferred — the engine has no in-memory shadow database or reusable predicate
/// evaluator to serve read-your-writes without it (see <c>docs/server/PER_SESSION_TRANSACTION_ISOLATION.md</c>).
/// </para>
/// </summary>
public sealed class DatabaseTransactionGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private string? _owner;

    /// <summary>
    /// Gets the session that currently owns the database's storage transaction, or <c>null</c> when none is open.
    /// </summary>
    public string? Owner => Volatile.Read(ref _owner);

    /// <summary>
    /// Checks whether the given session is the current transaction owner.
    /// </summary>
    /// <param name="sessionId">Session identifier.</param>
    /// <returns><c>true</c> when the session owns the open storage transaction.</returns>
    public bool IsOwner(string sessionId) =>
        string.Equals(Owner, sessionId, StringComparison.Ordinal);

    /// <summary>
    /// Takes ownership of the database's storage transaction for a session, waiting up to <paramref name="timeout"/>.
    /// The caller is responsible for beginning the storage transaction and for calling
    /// <see cref="ReleaseOwnership"/> on commit/rollback/failure.
    /// </summary>
    /// <param name="sessionId">Session taking ownership.</param>
    /// <param name="timeout">Maximum wait for another owner to release.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>true</c> when ownership was taken; <c>false</c> on timeout.</returns>
    public async Task<bool> AcquireOwnershipAsync(string sessionId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);

        if (!await _semaphore.WaitAsync(timeout, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        Volatile.Write(ref _owner, sessionId);
        return true;
    }

    /// <summary>
    /// Enters the gate for a single non-owner statement, waiting up to <paramref name="timeout"/> for the owner to
    /// release. Always pair a <c>true</c> result with <see cref="Exit"/>.
    /// </summary>
    /// <param name="timeout">Maximum wait for the owner to release.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>true</c> when the gate was entered; <c>false</c> on timeout.</returns>
    public Task<bool> EnterAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _semaphore.WaitAsync(timeout, cancellationToken);

    /// <summary>
    /// Leaves the gate after a non-owner statement.
    /// </summary>
    public void Exit() => _semaphore.Release();

    /// <summary>
    /// Releases ownership held by <paramref name="sessionId"/>. Idempotent: a session that does not own the gate is
    /// ignored, so a removal path can always call it.
    /// </summary>
    /// <param name="sessionId">Session releasing ownership.</param>
    public void ReleaseOwnership(string sessionId)
    {
        if (string.Equals(Volatile.Read(ref _owner), sessionId, StringComparison.Ordinal))
        {
            Volatile.Write(ref _owner, null);
            _semaphore.Release();
        }
    }
}
