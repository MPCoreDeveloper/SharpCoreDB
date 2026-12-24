// <copyright file="FailedLoginThrottle.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Collections.Concurrent;

namespace SharpCoreDB.Server.Core.Security;

/// <summary>
/// Per-principal failure throttle for password authentication.
/// </summary>
/// <remarks>
/// The server rate-limits requests per client IP, which does not stop a distributed or slow password guess:
/// one attempt every two seconds from many addresses stays under the request limit forever. This throttle
/// counts failures per principal name so a single account is locked for a short period after repeated
/// failures, and it is deliberately instance-scoped: the server registers it as a singleton, while a test
/// constructs its own instance and therefore starts with a clean slate.
/// </remarks>
public sealed class FailedLoginThrottle(TimeProvider? timeProvider = null)
{
    /// <summary>Failures allowed inside <see cref="DefaultWindow"/> before the principal is locked out.</summary>
    public const int DefaultMaxFailures = 5;

    /// <summary>Period after which an earlier failure no longer counts.</summary>
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(5);

    /// <summary>Period a principal is refused after <see cref="DefaultMaxFailures"/> failures.</summary>
    public static readonly TimeSpan DefaultLockout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Upper bound on tracked principals. A failed login for an unknown user still allocates an entry, so an
    /// unbounded dictionary would let an attacker with many usernames grow server memory.
    /// </summary>
    public const int MaxTrackedPrincipals = 10_000;

    private readonly ConcurrentDictionary<string, AttemptWindow> _windows = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>Gets the number of principals currently tracked (diagnostics and tests).</summary>
    public int TrackedPrincipalCount => _windows.Count;

    /// <summary>
    /// Gets the decision for <paramref name="principal"/> at the current time without recording anything.
    /// </summary>
    /// <param name="principal">Login name being authenticated.</param>
    /// <returns>Whether an attempt may proceed, and for how many seconds a refusal lasts.</returns>
    public FailedLoginDecision Evaluate(string principal)
    {
        if (string.IsNullOrWhiteSpace(principal))
        {
            return FailedLoginDecision.Allowed;
        }

        if (!_windows.TryGetValue(Normalize(principal), out var window))
        {
            return FailedLoginDecision.Allowed;
        }

        lock (window)
        {
            return EvaluateCore(window, NowTicks());
        }
    }

    /// <summary>
    /// Records a failed authentication attempt for <paramref name="principal"/>.
    /// </summary>
    /// <param name="principal">Login name that failed.</param>
    public void RecordFailure(string principal)
    {
        if (string.IsNullOrWhiteSpace(principal))
        {
            return;
        }

        var window = _windows.GetOrAdd(Normalize(principal), static _ => new AttemptWindow());
        lock (window)
        {
            var now = NowTicks();
            if (window.WindowStartTicks == 0 || now - window.WindowStartTicks >= DefaultWindow.Ticks)
            {
                window.WindowStartTicks = now;
                window.Failures = 0;
            }

            window.Failures++;
            if (window.Failures >= DefaultMaxFailures)
            {
                window.LockedUntilTicks = now + DefaultLockout.Ticks;
                window.Failures = 0;
                window.WindowStartTicks = 0;
            }
        }

        PruneWhenFull();
    }

    /// <summary>
    /// Clears the failure history for <paramref name="principal"/> after a successful authentication.
    /// </summary>
    /// <param name="principal">Login name that authenticated.</param>
    public void RecordSuccess(string principal)
    {
        if (string.IsNullOrWhiteSpace(principal))
        {
            return;
        }

        _windows.TryRemove(Normalize(principal), out _);
    }

    private static FailedLoginDecision EvaluateCore(AttemptWindow window, long now)
    {
        if (window.LockedUntilTicks > now)
        {
            var remaining = TimeSpan.FromTicks(window.LockedUntilTicks - now);
            return new FailedLoginDecision(false, (int)Math.Ceiling(remaining.TotalSeconds));
        }

        if (window.WindowStartTicks != 0 && now - window.WindowStartTicks >= DefaultWindow.Ticks)
        {
            // Window expired: forget the earlier failures so a slow guesser is not rewarded with a lockout.
            window.Failures = 0;
            window.WindowStartTicks = 0;
        }

        return FailedLoginDecision.Allowed;
    }

    /// <summary>
    /// Drops entries that can no longer deny an attempt once the dictionary reaches its bound. Entries for a
    /// principal that is currently locked out are kept, so eviction never releases an active lockout.
    /// </summary>
    private void PruneWhenFull()
    {
        if (_windows.Count <= MaxTrackedPrincipals)
        {
            return;
        }

        var now = NowTicks();
        foreach (var (key, window) in _windows)
        {
            lock (window)
            {
                var lockedOut = window.LockedUntilTicks > now;
                var windowExpired =
                    window.WindowStartTicks == 0 || now - window.WindowStartTicks >= DefaultWindow.Ticks;

                if (!lockedOut && windowExpired)
                {
                    _windows.TryRemove(key, out _);
                }
            }
        }
    }

    private long NowTicks() => _timeProvider.GetUtcNow().UtcTicks;

    private static string Normalize(string principal) => principal.Trim().ToLowerInvariant();

    private sealed class AttemptWindow
    {
        public int Failures;
        public long WindowStartTicks;
        public long LockedUntilTicks;
    }
}

/// <summary>
/// Outcome of a throttle evaluation.
/// </summary>
/// <param name="IsAllowed">Whether the authentication attempt may proceed.</param>
/// <param name="RetryAfterSeconds">Seconds the caller has to wait when <paramref name="IsAllowed"/> is false.</param>
public readonly record struct FailedLoginDecision(bool IsAllowed, int RetryAfterSeconds)
{
    /// <summary>Gets a decision that allows the attempt.</summary>
    public static FailedLoginDecision Allowed => new(true, 0);
}
