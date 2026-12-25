// <copyright file="PgAdvisoryLockTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #914, the SQL surface: which statements are advisory-lock calls, how the argument packs into the 64-bit key
/// (one bigint, the int4 pair, PostgreSQL's shared key space) and what is left to the engine.
/// </summary>
public sealed class PgAdvisoryLockParsingTests
{
    [Theory]
    [InlineData("SELECT pg_try_advisory_xact_lock(42)", nameof(AdvisoryLockFunction.TryXactLock), 42L, "pg_try_advisory_xact_lock", true)]
    [InlineData("SELECT pg_advisory_xact_lock(42)", nameof(AdvisoryLockFunction.XactLock), 42L, "pg_advisory_xact_lock", false)]
    [InlineData("SELECT pg_try_advisory_lock(7)", nameof(AdvisoryLockFunction.TrySessionLock), 7L, "pg_try_advisory_lock", true)]
    [InlineData("SELECT pg_advisory_lock(-7)", nameof(AdvisoryLockFunction.SessionLock), -7L, "pg_advisory_lock", false)]
    [InlineData("SELECT pg_advisory_unlock(7)", nameof(AdvisoryLockFunction.SessionUnlock), 7L, "pg_advisory_unlock", true)]
    [InlineData("SELECT pg_advisory_xact_lock(1, 2)", nameof(AdvisoryLockFunction.XactLock), 4294967298L, "pg_advisory_xact_lock", false)]
    [InlineData("SELECT pg_advisory_xact_lock(0, 42)", nameof(AdvisoryLockFunction.XactLock), 42L, "pg_advisory_xact_lock", false)]
    [InlineData("SELECT pg_advisory_xact_lock(1, -2)", nameof(AdvisoryLockFunction.XactLock), 8589934590L, "pg_advisory_xact_lock", false)]
    [InlineData("SELECT pg_advisory_lock(9000000000000000001)", nameof(AdvisoryLockFunction.SessionLock), 9000000000000000001L, "pg_advisory_lock", false)]
    [InlineData("SELECT pg_try_advisory_xact_lock(42::bigint)", nameof(AdvisoryLockFunction.TryXactLock), 42L, "pg_try_advisory_xact_lock", true)]
    [InlineData("SELECT pg_try_advisory_xact_lock(CAST(42 AS bigint))", nameof(AdvisoryLockFunction.TryXactLock), 42L, "pg_try_advisory_xact_lock", true)]
    [InlineData("  select  PG_TRY_ADVISORY_XACT_LOCK ( 42 ) ; ", nameof(AdvisoryLockFunction.TryXactLock), 42L, "pg_try_advisory_xact_lock", true)]
    public void TryParse_RecognisesTheCalls(
        string sql,
        string function,
        long key,
        string column,
        bool returnsBoolean)
    {
        Assert.True(PgAdvisoryLocks.TryParse(sql, out var call));

        Assert.Equal(Enum.Parse<AdvisoryLockFunction>(function), call.Function);
        Assert.Equal(key, call.Key);
        Assert.Equal(column, call.ColumnName);
        Assert.Equal(returnsBoolean, call.ReturnsBoolean);
    }

    [Fact]
    public void TryParse_TheTwoKeyPair_IsTheSameLockAsTheBigintForm()
    {
        // (0 << 32) | 42 == 42: PostgreSQL packs the int4 pair into the same 64-bit key space the bigint form uses.
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_advisory_lock(0, 42)", out var pair));
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_advisory_lock(42)", out var single));

        Assert.Equal(single.Key, pair.Key);
        Assert.Equal(single.TransactionScoped, pair.TransactionScoped);
    }

    [Theory]
    [InlineData("SELECT pg_advisory_lock_shared(42)")]
    [InlineData("SELECT pg_advisory_unlock_all()")]
    [InlineData("SELECT pg_advisory_lock($1)")]
    [InlineData("SELECT pg_advisory_lock(42), pg_advisory_unlock(42)")]
    [InlineData("SELECT pg_advisory_lock(42) + 1")]
    [InlineData("SELECT pg_advisory_lock()")]
    [InlineData("SELECT pg_advisory_lock(42")]
    [InlineData("SELECT pg_advisory_lock('forty-two')")]
    [InlineData("SELECT pg_advisory_xact_lock(1, 2147483648)")]
    [InlineData("SELECT pg_advisory_xact_lock(2147483648, 1)")]
    [InlineData("SELECT pg_advisory_xact_lock(1, 2, 3)")]
    [InlineData("SELECT 1")]
    [InlineData("SELECT count(*) FROM jobs")]
    [InlineData("SELECTX pg_advisory_lock(42)")]
    [InlineData("BEGIN")]
    [InlineData("")]
    public void TryParse_LeavesEverythingElseToTheEngine(string sql)
    {
        Assert.False(PgAdvisoryLocks.TryParse(sql, out _));
    }
}

/// <summary>
/// Issue #914, the registry itself: try answers at once, a second session's try is refused, a holder's own call is
/// re-entrant, the unlock answers only for a session-scoped hold, and the two release points drop the right scope —
/// plus the waiting form: woken by the release, timed out with the gate's error, or cancelled.
/// </summary>
public sealed class AdvisoryLockRegistryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void TryAcquire_IsFirstCome_AndReentrantForItsHolder()
    {
        var registry = new AdvisoryLockRegistry();

        Assert.True(registry.TryAcquire("a", 1, sessionScoped: false));
        Assert.False(registry.TryAcquire("b", 1, sessionScoped: false));
        Assert.True(registry.TryAcquire("a", 1, sessionScoped: false)); // its own lock again: counts up
        Assert.True(registry.TryAcquire("b", 2, sessionScoped: false)); // another key is untouched
        Assert.Equal(2, registry.HeldKeys);
    }

    [Fact]
    public void ReleaseTransaction_FreesTransactionScopedHoldsOnly()
    {
        var registry = new AdvisoryLockRegistry();
        Assert.True(registry.TryAcquire("a", 1, sessionScoped: false));
        Assert.True(registry.TryAcquire("a", 2, sessionScoped: true));

        registry.ReleaseTransaction("a");

        Assert.True(registry.TryAcquire("b", 1, sessionScoped: false)); // the transaction's lock is free
        Assert.False(registry.TryAcquire("b", 2, sessionScoped: true)); // the session's lock is not
    }

    [Fact]
    public void Unlock_ReleasesOneSessionScopedHold_AndAnswersFalseOtherwise()
    {
        var registry = new AdvisoryLockRegistry();
        Assert.False(registry.Unlock("a", 5)); // nothing held

        Assert.True(registry.TryAcquire("a", 5, sessionScoped: true));
        Assert.True(registry.TryAcquire("a", 5, sessionScoped: true)); // twice: two holds
        Assert.True(registry.Unlock("a", 5)); // one released, still held
        Assert.False(registry.TryAcquire("b", 5, sessionScoped: true));
        Assert.True(registry.Unlock("a", 5)); // the last one
        Assert.False(registry.Unlock("a", 5));
        Assert.True(registry.TryAcquire("b", 5, sessionScoped: true));
    }

    [Fact]
    public void Unlock_DoesNotReleaseATransactionScopedHold()
    {
        var registry = new AdvisoryLockRegistry();
        Assert.True(registry.TryAcquire("a", 6, sessionScoped: false));

        Assert.False(registry.Unlock("a", 6));
        Assert.False(registry.TryAcquire("b", 6, sessionScoped: false));
    }

    [Fact]
    public void ReleaseSession_FreesBothScopes()
    {
        var registry = new AdvisoryLockRegistry();
        Assert.True(registry.TryAcquire("a", 1, sessionScoped: false));
        Assert.True(registry.TryAcquire("a", 2, sessionScoped: true));

        registry.ReleaseSession("a");

        Assert.Equal(0, registry.HeldKeys);
        Assert.True(registry.TryAcquire("b", 1, sessionScoped: false));
        Assert.True(registry.TryAcquire("b", 2, sessionScoped: true));
    }

    [Fact]
    public async Task AcquireAsync_WaitsForTheHolder_ThenTakesTheKey()
    {
        var registry = new AdvisoryLockRegistry();
        Assert.True(registry.TryAcquire("a", 7, sessionScoped: true));

        var waiting = registry.AcquireAsync("b", 7, sessionScoped: false, TimeSpan.FromSeconds(5), Token);
        await Task.Delay(100, Token);
        Assert.False(waiting.IsCompleted);

        Assert.True(registry.Unlock("a", 7));
        await waiting.WaitAsync(TimeSpan.FromSeconds(5), Token);

        Assert.False(registry.TryAcquire("c", 7, sessionScoped: false)); // b took it when woken
        registry.ReleaseTransaction("b");
        Assert.True(registry.TryAcquire("c", 7, sessionScoped: false));
    }

    [Fact]
    public async Task AcquireAsync_TimesOutWithTheGateBusyError()
    {
        var registry = new AdvisoryLockRegistry();
        Assert.True(registry.TryAcquire("a", 8, sessionScoped: true));

        await Assert.ThrowsAsync<PgTransactionBusyException>(() =>
            registry.AcquireAsync("b", 8, sessionScoped: false, TimeSpan.FromMilliseconds(150), Token));
    }

    [Fact]
    public async Task AcquireAsync_HonoursCancellation()
    {
        var registry = new AdvisoryLockRegistry();
        Assert.True(registry.TryAcquire("a", 9, sessionScoped: true));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            registry.AcquireAsync("b", 9, sessionScoped: false, TimeSpan.FromSeconds(5), cancellation.Token));
    }

    [Fact]
    public async Task AcquireAsync_SameSessionIsReentrant_AndAnswersAtOnce()
    {
        var registry = new AdvisoryLockRegistry();
        await registry.AcquireAsync("a", 10, sessionScoped: false, TimeSpan.FromSeconds(1), Token);
        await registry.AcquireAsync("a", 10, sessionScoped: false, TimeSpan.FromSeconds(1), Token); // its own key: no wait

        Assert.False(registry.TryAcquire("b", 10, sessionScoped: false));
    }
}
