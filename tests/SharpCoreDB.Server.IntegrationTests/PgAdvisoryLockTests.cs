// <copyright file="PgAdvisoryLockTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #914, the SQL surface and its follow-up: which statements are advisory-lock calls, how the arguments name the
/// key (one bigint in its own key space, the int4 pair in theirs — the two never overlap, as the reporter checked on
/// PostgreSQL 18.7 — bound parameters <c>$n</c>, and <c>hashtext</c> / <c>hashtextextended</c> over a parameter or a
/// string literal), and what is left to the engine.
/// </summary>
public sealed class PgAdvisoryLockParsingTests
{
    [Theory]
    [InlineData("SELECT pg_try_advisory_xact_lock(42)", nameof(AdvisoryLockFunction.TryXactLock), "pg_try_advisory_xact_lock", true, false, 42L, 0L)]
    [InlineData("SELECT pg_advisory_xact_lock(42)", nameof(AdvisoryLockFunction.XactLock), "pg_advisory_xact_lock", false, false, 42L, 0L)]
    [InlineData("SELECT pg_try_advisory_lock(7)", nameof(AdvisoryLockFunction.TrySessionLock), "pg_try_advisory_lock", true, false, 7L, 0L)]
    [InlineData("SELECT pg_advisory_lock(-7)", nameof(AdvisoryLockFunction.SessionLock), "pg_advisory_lock", false, false, -7L, 0L)]
    [InlineData("SELECT pg_advisory_unlock(7)", nameof(AdvisoryLockFunction.SessionUnlock), "pg_advisory_unlock", true, false, 7L, 0L)]
    [InlineData("SELECT pg_advisory_xact_lock(1, 2)", nameof(AdvisoryLockFunction.XactLock), "pg_advisory_xact_lock", false, true, 1L, 2L)]
    [InlineData("SELECT pg_advisory_xact_lock(0, 42)", nameof(AdvisoryLockFunction.XactLock), "pg_advisory_xact_lock", false, true, 0L, 42L)]
    [InlineData("SELECT pg_advisory_xact_lock(1, -2)", nameof(AdvisoryLockFunction.XactLock), "pg_advisory_xact_lock", false, true, 1L, -2L)]
    [InlineData("SELECT pg_advisory_lock(9000000000000000001)", nameof(AdvisoryLockFunction.SessionLock), "pg_advisory_lock", false, false, 9000000000000000001L, 0L)]
    [InlineData("SELECT pg_try_advisory_xact_lock(42::bigint)", nameof(AdvisoryLockFunction.TryXactLock), "pg_try_advisory_xact_lock", true, false, 42L, 0L)]
    [InlineData("SELECT pg_try_advisory_xact_lock(CAST(42 AS bigint))", nameof(AdvisoryLockFunction.TryXactLock), "pg_try_advisory_xact_lock", true, false, 42L, 0L)]
    [InlineData("  select  PG_TRY_ADVISORY_XACT_LOCK ( 42 ) ; ", nameof(AdvisoryLockFunction.TryXactLock), "pg_try_advisory_xact_lock", true, false, 42L, 0L)]
    public void TryParse_RecognisesTheLiteralCalls(
        string sql,
        string function,
        string column,
        bool returnsBoolean,
        bool isPair,
        long high,
        long low)
    {
        Assert.True(PgAdvisoryLocks.TryParse(sql, out var call));

        Assert.Equal(Enum.Parse<AdvisoryLockFunction>(function), call.Function);
        Assert.Equal(column, call.ColumnName);
        Assert.Equal(returnsBoolean, call.ReturnsBoolean);
        Assert.Equal(AdvisoryKeyKind.Literal, call.Arguments.First.Kind);
        Assert.Equal(new AdvisoryLockKey(isPair, high, low), LiteralKey(call.Arguments));
        Assert.False(call.NeedsParameters);
    }

    /// <summary>The key a call made of two literal parts names, for the literal cases of the parsing tests.</summary>
    private static AdvisoryLockKey LiteralKey(AdvisoryKeyArguments arguments) =>
        arguments.Second is { } second
            ? AdvisoryLockKey.Pair(arguments.First.Literal, second.Literal)
            : AdvisoryLockKey.Single(arguments.First.Literal);

    [Fact]
    public void TryParse_TheTwoKeyForms_AreSeparateKeySpaces()
    {
        // PostgreSQL keeps the spaces apart: with pg_advisory_lock(42) held, pg_try_advisory_lock(0, 42) is free and
        // pg_advisory_unlock(42) answers false for the holder of (0, 42) (PostgreSQL 18.7, the reporter's check).
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_advisory_lock(0, 42)", out var pair));
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_advisory_lock(42)", out var single));

        Assert.NotEqual(LiteralKey(single.Arguments), LiteralKey(pair.Arguments));
        Assert.Equal(AdvisoryLockKey.Single(42), LiteralKey(single.Arguments));
        Assert.Equal(AdvisoryLockKey.Pair(0, 42), LiteralKey(pair.Arguments));
    }

    [Theory]
    [InlineData("SELECT pg_try_advisory_lock($1)", nameof(AdvisoryKeyKind.Parameter), 1, 0, null, 0L)]
    [InlineData("SELECT pg_advisory_xact_lock($2)", nameof(AdvisoryKeyKind.Parameter), 2, 0, null, 0L)]
    [InlineData("SELECT pg_advisory_xact_lock($1, $2)", nameof(AdvisoryKeyKind.Parameter), 1, 2, null, 0L)]
    [InlineData("SELECT pg_advisory_xact_lock($1::bigint)", nameof(AdvisoryKeyKind.Parameter), 1, 0, null, 0L)]
    [InlineData("SELECT pg_advisory_xact_lock(CAST($1 AS bigint))", nameof(AdvisoryKeyKind.Parameter), 1, 0, null, 0L)]
    [InlineData("SELECT pg_try_advisory_xact_lock(?)", nameof(AdvisoryKeyKind.Parameter), 1, 0, null, 0L)]
    [InlineData("SELECT pg_advisory_xact_lock(?, ?)", nameof(AdvisoryKeyKind.Parameter), 1, 2, null, 0L)]
    [InlineData("SELECT pg_advisory_xact_lock(CAST(? AS bigint))", nameof(AdvisoryKeyKind.Parameter), 1, 0, null, 0L)]
    [InlineData("SELECT pg_advisory_xact_lock(hashtext(?))", nameof(AdvisoryKeyKind.Hashtext), 1, 0, null, 0L)]
    [InlineData("SELECT pg_advisory_xact_lock(hashtext($1))", nameof(AdvisoryKeyKind.Hashtext), 1, 0, null, 0L)]
    [InlineData("SELECT pg_advisory_xact_lock(hashtext('job-42'))", nameof(AdvisoryKeyKind.Hashtext), 0, 0, "job-42", 0L)]
    [InlineData("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", nameof(AdvisoryKeyKind.HashtextExtended), 1, 0, null, 0L)]
    [InlineData("SELECT pg_advisory_xact_lock(hashtextextended('job-42', 42))", nameof(AdvisoryKeyKind.HashtextExtended), 0, 0, "job-42", 42L)]
    public void TryParse_RecognisesParametersAndHashes(
        string sql,
        string kind,
        int firstParameter,
        int secondParameter,
        string? text,
        long seed)
    {
        Assert.True(PgAdvisoryLocks.TryParse(sql, out var call));

        Assert.Equal(Enum.Parse<AdvisoryKeyKind>(kind), call.Arguments.First.Kind);
        Assert.Equal(firstParameter, ParameterOf(call.Arguments.First));
        Assert.Equal(secondParameter, call.Arguments.Second is { } second ? ParameterOf(second) : 0);
        Assert.Equal(text, call.Arguments.First.Text?.LiteralText);
        Assert.Equal(seed, call.Arguments.First.Seed);

        // A hash over a literal names its key already; a parameter (or a text built from one) waits for the bind.
        Assert.Equal(firstParameter != 0, call.NeedsParameters);
    }

    /// <summary>The first parameter a part reads: its own, or the first one inside the text of a hash.</summary>
    private static int ParameterOf(AdvisoryKeyPart part) => part.Kind == AdvisoryKeyKind.Parameter
        ? part.Parameter
        : part.Text?.Segments.FirstOrDefault(static segment => segment.Parameter != 0).Parameter ?? 0;

    [Theory]
    [InlineData("SELECT pg_try_advisory_lock(hashtext($1), hashtext($2))", nameof(AdvisoryKeyKind.Hashtext), nameof(AdvisoryKeyKind.Hashtext))]
    [InlineData("SELECT pg_try_advisory_lock(hashtext('jobs'), hashtext($1))", nameof(AdvisoryKeyKind.Hashtext), nameof(AdvisoryKeyKind.Hashtext))]
    [InlineData("SELECT pg_try_advisory_lock($1, hashtext($2))", nameof(AdvisoryKeyKind.Parameter), nameof(AdvisoryKeyKind.Hashtext))]
    [InlineData("SELECT pg_try_advisory_lock(7, $1)", nameof(AdvisoryKeyKind.Literal), nameof(AdvisoryKeyKind.Parameter))]
    public void TryParse_Pairs_CombineEveryPartForm(string sql, string first, string second)
    {
        // The reporter's finding 2: PostgreSQL takes a literal, a parameter or hashtext(…) for each half of the pair.
        Assert.True(PgAdvisoryLocks.TryParse(sql, out var call));

        Assert.Equal(Enum.Parse<AdvisoryKeyKind>(first), call.Arguments.First.Kind);
        Assert.NotNull(call.Arguments.Second);
        Assert.Equal(Enum.Parse<AdvisoryKeyKind>(second), call.Arguments.Second!.Kind);
    }

    [Theory]
    [InlineData("SELECT pg_try_advisory_lock(hashtextextended('jobs|' || $1 || '|run', 0))", 1)]
    [InlineData("SELECT pg_try_advisory_lock(hashtextextended('jobs|' || $1 || '|' || $2, 0))", 2)]
    [InlineData("SELECT pg_try_advisory_lock(hashtext('tenant:' || $1))", 1)]
    [InlineData("SELECT pg_try_advisory_lock(hashtextextended(? || '-x', 0))", 1)]
    public void TryParse_AHashOfAConcatenation_KeepsEveryParameter(string sql, int parameters)
    {
        // The reporter's finding 1: `'jobs|' || $1 || '|run'` read as one string hashed every value of $1 to the same
        // key, silently. The concatenation is a text source with its parameters in it.
        Assert.True(PgAdvisoryLocks.TryParse(sql, out var call));
        Assert.True(call.NeedsParameters);

        var source = call.Arguments.First.Text;
        Assert.NotNull(source);
        Assert.Equal(parameters, source!.Segments.Count(static segment => segment.Parameter != 0));
    }

    [Theory]
    [InlineData("SELECT pg_try_advisory_lock($1) AS locked", "locked")]
    [InlineData("SELECT pg_try_advisory_lock($1) AS \"Value\"", "Value")]
    [InlineData("SELECT pg_try_advisory_lock(42) locked", "locked")]
    public void TryParse_AColumnAlias_IsTheColumnsName(string sql, string column)
    {
        // EF Core's SqlQueryRaw<bool> writes `AS "Value"`; PostgreSQL also takes the bare form.
        Assert.True(PgAdvisoryLocks.TryParse(sql, out var call));
        Assert.Equal(column, call.ColumnName);
    }

    [Theory]
    [InlineData("SELECT pg_advisory_lock_shared(42)", nameof(AdvisoryLockFunction.SessionLockShared), "pg_advisory_lock_shared", false, false)]
    [InlineData("SELECT pg_try_advisory_lock_shared(42)", nameof(AdvisoryLockFunction.TrySessionLockShared), "pg_try_advisory_lock_shared", true, false)]
    [InlineData("SELECT pg_advisory_xact_lock_shared(42)", nameof(AdvisoryLockFunction.XactLockShared), "pg_advisory_xact_lock_shared", false, true)]
    [InlineData("SELECT pg_try_advisory_xact_lock_shared($1)", nameof(AdvisoryLockFunction.TryXactLockShared), "pg_try_advisory_xact_lock_shared", true, true)]
    [InlineData("SELECT pg_advisory_unlock_shared(42)", nameof(AdvisoryLockFunction.SessionUnlockShared), "pg_advisory_unlock_shared", true, false)]
    public void TryParse_RecognisesTheSharedFunctions(
        string sql,
        string function,
        string column,
        bool returnsBoolean,
        bool transactionScoped)
    {
        Assert.True(PgAdvisoryLocks.TryParse(sql, out var call));

        Assert.Equal(Enum.Parse<AdvisoryLockFunction>(function), call.Function);
        Assert.Equal(column, call.ColumnName);
        Assert.Equal(returnsBoolean, call.ReturnsBoolean);
        Assert.Equal(transactionScoped, call.TransactionScoped);
        Assert.True(call.Shared);
    }

    [Fact]
    public void TryParse_RecognisesUnlockAll_AndRefusesItWithArguments()
    {
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_advisory_unlock_all()", out var call));

        Assert.Equal(AdvisoryLockFunction.UnlockAll, call.Function);
        Assert.Equal("pg_advisory_unlock_all", call.ColumnName);
        Assert.False(call.ReturnsBoolean); // PostgreSQL answers void
        Assert.Null(call.Arguments);       // the call names no key
        Assert.False(call.NeedsParameters);

        Assert.False(PgAdvisoryLocks.TryParse("SELECT pg_advisory_unlock_all(42)", out _));
    }

    [Theory]
    [InlineData("SELECT pg_advisory_unlock_all(42)")]
    [InlineData("SELECT pg_advisory_lock(42), pg_advisory_unlock(42)")]
    [InlineData("SELECT pg_advisory_lock(42) + 1")]
    [InlineData("SELECT pg_advisory_lock()")]
    [InlineData("SELECT pg_advisory_lock(42")]
    [InlineData("SELECT pg_advisory_lock('forty-two')")]
    [InlineData("SELECT pg_advisory_xact_lock(1, 2147483648)")]
    [InlineData("SELECT pg_advisory_xact_lock(2147483648, 1)")]
    [InlineData("SELECT pg_advisory_xact_lock(1, 2, 3)")]
    [InlineData("SELECT pg_advisory_lock($0)")]
    [InlineData("SELECT pg_advisory_lock(hashtext(42))")]
    [InlineData("SELECT pg_advisory_lock(hashtextextended($1))")]
    [InlineData("SELECT pg_advisory_lock(hashtextextended($1, $2))")]
    [InlineData("SELECT pg_advisory_lock(hashtext(upper($1)))")]
    [InlineData("SELECT pg_advisory_lock(42) AS")]
    [InlineData("SELECT 1")]
    [InlineData("SELECT count(*) FROM jobs")]
    [InlineData("SELECTX pg_advisory_lock(42)")]
    [InlineData("BEGIN")]
    [InlineData("")]
    public void TryParse_LeavesEverythingElseToTheEngine(string sql)
    {
        Assert.False(PgAdvisoryLocks.TryParse(sql, out _));
    }

    [Fact]
    public void UnsupportedCallMessage_NamesTheFunctionAndSaysTheArgumentsAreTheProblem()
    {
        // The reporter's note: "no such function" is misleading — the function exists and only its arguments differ.
        var message = PgAdvisoryLocks.UnsupportedCallMessage("SELECT pg_try_advisory_lock(hashtext(upper($1)))");

        Assert.NotNull(message);
        Assert.Contains("pg_try_advisory_lock", message);
        Assert.Contains("unsupported argument form", message);
        Assert.Null(PgAdvisoryLocks.UnsupportedCallMessage("SELECT count(*) FROM jobs"));
        Assert.Null(PgAdvisoryLocks.UnsupportedCallMessage("BEGIN"));
    }
}

/// <summary>
/// Issue #914 follow-up, resolving the key once the portal's parameters are bound: a literal is its own key, a bound
/// parameter names the key it holds, <c>hashtext</c> and <c>hashtextextended</c> are PostgreSQL's hashes (the
/// vectors are from PostgreSQL 18.7), and a parameter that is missing or not an integer is refused before any lock
/// is taken.
/// </summary>
public sealed class AdvisoryLockResolutionTests
{
    private static Dictionary<string, object?> Parameters(params object?[] values)
    {
        // As the portal keys them: the first parameter ($1) under "0", the second ($2) under "1", ...
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var i = 0; i < values.Length; i++)
        {
            parameters[i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = values[i];
        }

        return parameters;
    }

    [Fact]
    public void ALiteral_ResolvesToItsOwnKey()
    {
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_advisory_xact_lock(0, 42)", out var call));

        Assert.True(PgAdvisoryLocks.TryResolveKey(call, null, out var key, out var code, out var message));

        Assert.Equal(AdvisoryLockKey.Pair(0, 42), key);
        Assert.Null(code);
        Assert.Null(message);
    }

    [Fact]
    public void ABoundParameter_NamesTheKey_ForTheBigintAndThePairForm()
    {
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_try_advisory_lock($1)", out var single));
        Assert.True(PgAdvisoryLocks.TryResolveKey(single, Parameters(4242L), out var key, out _, out _));
        Assert.Equal(AdvisoryLockKey.Single(4242), key);

        // The raw protocol binds text: the number arrives as a string and is read as one.
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_try_advisory_lock($1, $2)", out var pair));
        Assert.True(PgAdvisoryLocks.TryResolveKey(pair, Parameters("0", 42), out var pairKey, out _, out _));
        Assert.Equal(AdvisoryLockKey.Pair(0, 42), pairKey);
    }

    [Fact]
    public void AnUnboundParameter_IsRefusedWith42P02()
    {
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_try_advisory_lock($1)", out var call));

        Assert.False(PgAdvisoryLocks.TryResolveKey(call, null, out _, out var code, out var message));
        Assert.Equal("42P02", code);
        Assert.Contains("$1", message);
    }

    [Fact]
    public void ANonIntegerValue_IsRefusedWith22P02()
    {
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_try_advisory_lock($1)", out var call));

        Assert.False(PgAdvisoryLocks.TryResolveKey(call, Parameters("not-a-number"), out _, out var code, out var message));
        Assert.Equal("22P02", code);
        Assert.Contains("$1", message);
    }

    [Fact]
    public void APairParameterBeyondInt4_IsRefusedWith22003()
    {
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_try_advisory_lock($1, $2)", out var call));

        Assert.False(PgAdvisoryLocks.TryResolveKey(call, Parameters(2147483648L, 1), out _, out var code, out _));
        Assert.Equal("22003", code);
    }

    [Fact]
    public void HashtextOverAParameter_IsPostgreSQLsHash()
    {
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_advisory_xact_lock(hashtext($1))", out var call));

        Assert.True(PgAdvisoryLocks.TryResolveKey(call, Parameters("job-42"), out var key, out _, out _));

        Assert.Equal(AdvisoryLockKey.Single(-959650134L), key); // PostgreSQL 18.7: hashtext('job-42')
    }

    [Fact]
    public void HashtextextendedOverAParameter_IsPostgreSQLsHash()
    {
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", out var call));

        Assert.True(PgAdvisoryLocks.TryResolveKey(call, Parameters("job-42"), out var key, out _, out _));

        Assert.Equal(AdvisoryLockKey.Single(8579768768522938026L), key); // PostgreSQL 18.7: hashtextextended('job-42', 0)
    }

    [Fact]
    public void HashtextOverALiteral_NeedsNoParameters()
    {
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_advisory_xact_lock(hashtext('abc'))", out var call));

        Assert.True(PgAdvisoryLocks.TryResolveKey(call, null, out var key, out _, out _));

        Assert.Equal(AdvisoryLockKey.Single(-785388649L), key); // PostgreSQL 18.7: hashtext('abc')
    }

    [Fact]
    public void AHashOfAConcatenation_ResolvesPerBoundValue()
    {
        // The reporter's finding 1, fixed: `hashtextextended('jobs|' || $1 || '|run', 0)` over two different values of
        // $1 names two different keys (before, both resolved to the hash of the expression text).
        Assert.True(PgAdvisoryLocks.TryParse(
            "SELECT pg_try_advisory_lock(hashtextextended('jobs|' || $1 || '|run', 0))", out var call));
        Assert.True(call.NeedsParameters);

        Assert.True(PgAdvisoryLocks.TryResolveKey(call, Parameters("t1"), out var first, out _, out _));
        Assert.True(PgAdvisoryLocks.TryResolveKey(call, Parameters("t2"), out var second, out _, out _));

        Assert.Equal(AdvisoryLockKey.Single(PgHash.TextExtended("jobs|t1|run", 0)), first);
        Assert.Equal(AdvisoryLockKey.Single(PgHash.TextExtended("jobs|t2|run", 0)), second);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void AConcatenationOfLiteralsOnly_NeedsNoParameters()
    {
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_advisory_xact_lock(hashtext('jobs' || ':' || 'run'))", out var call));
        Assert.False(call.NeedsParameters);

        Assert.True(PgAdvisoryLocks.TryResolveKey(call, null, out var key, out _, out _));
        Assert.Equal(AdvisoryLockKey.Single(PgHash.Text("jobs:run")), key);
    }

    [Fact]
    public void APairOfHashes_ResolvesBothHalves()
    {
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_try_advisory_lock(hashtext($1), hashtext($2))", out var call));

        Assert.True(PgAdvisoryLocks.TryResolveKey(call, Parameters("jobs", "t1"), out var key, out _, out _));

        Assert.Equal(AdvisoryLockKey.Pair(PgHash.Text("jobs"), PgHash.Text("t1")), key);
    }

    [Fact]
    public void AMixedPair_ResolvesTheLiteralAndTheParameter()
    {
        Assert.True(PgAdvisoryLocks.TryParse("SELECT pg_try_advisory_lock(7, $1)", out var call));

        Assert.True(PgAdvisoryLocks.TryResolveKey(call, Parameters(42), out var key, out _, out _));
        Assert.Equal(AdvisoryLockKey.Pair(7, 42), key);
    }

    [Fact]
    public void AConcatenatedParameter_ThatIsNotBound_IsRefusedWith42P02()
    {
        Assert.True(PgAdvisoryLocks.TryParse(
            "SELECT pg_try_advisory_lock(hashtextextended('jobs|' || $1, 0))", out var call));

        Assert.False(PgAdvisoryLocks.TryResolveKey(call, null, out _, out var code, out var message));
        Assert.Equal("42P02", code);
        Assert.Contains("$1", message);
    }
}

/// <summary>
/// Issue #914, the registry itself: try answers at once, a second session's try is refused, a holder's own call is
/// re-entrant, the unlock answers only for a session-scoped hold, and the two release points drop the right scope —
/// plus the waiting form: woken by the release, timed out with the gate's error, or cancelled. The two key forms are
/// separate keys: <c>(0, 42)</c> never contends with <c>42</c>.
/// </summary>
public sealed class AdvisoryLockRegistryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static AdvisoryLockKey Key(long key) => AdvisoryLockKey.Single(key);

    [Fact]
    public void TryAcquire_IsFirstCome_AndReentrantForItsHolder()
    {
        var registry = new AdvisoryLockRegistry();

        Assert.True(registry.TryAcquire("a", Key(1), sessionScoped: false));
        Assert.False(registry.TryAcquire("b", Key(1), sessionScoped: false));
        Assert.True(registry.TryAcquire("a", Key(1), sessionScoped: false)); // its own lock again: counts up
        Assert.True(registry.TryAcquire("b", Key(2), sessionScoped: false)); // another key is untouched
        Assert.Equal(2, registry.HeldKeys);
    }

    [Fact]
    public void TheTwoKeyForms_NeverContend()
    {
        var registry = new AdvisoryLockRegistry();

        Assert.True(registry.TryAcquire("a", AdvisoryLockKey.Single(42), sessionScoped: true));
        Assert.True(registry.TryAcquire("b", AdvisoryLockKey.Pair(0, 42), sessionScoped: true)); // PostgreSQL: another lock
        Assert.False(registry.TryAcquire("b", AdvisoryLockKey.Single(42), sessionScoped: true));

        // Unlocking the other form of the same numbers answers false and takes nothing (PostgreSQL 18.7).
        Assert.False(registry.Unlock("b", AdvisoryLockKey.Single(42)));
        Assert.True(registry.Unlock("b", AdvisoryLockKey.Pair(0, 42)));
        Assert.False(registry.TryAcquire("b", AdvisoryLockKey.Single(42), sessionScoped: true));
    }

    [Fact]
    public void ReleaseTransaction_FreesTransactionScopedHoldsOnly()
    {
        var registry = new AdvisoryLockRegistry();
        Assert.True(registry.TryAcquire("a", Key(1), sessionScoped: false));
        Assert.True(registry.TryAcquire("a", Key(2), sessionScoped: true));

        registry.ReleaseTransaction("a");

        Assert.True(registry.TryAcquire("b", Key(1), sessionScoped: false)); // the transaction's lock is free
        Assert.False(registry.TryAcquire("b", Key(2), sessionScoped: true)); // the session's lock is not
    }

    [Fact]
    public void Unlock_ReleasesOneSessionScopedHold_AndAnswersFalseOtherwise()
    {
        var registry = new AdvisoryLockRegistry();
        Assert.False(registry.Unlock("a", Key(5))); // nothing held

        Assert.True(registry.TryAcquire("a", Key(5), sessionScoped: true));
        Assert.True(registry.TryAcquire("a", Key(5), sessionScoped: true)); // twice: two holds
        Assert.True(registry.Unlock("a", Key(5))); // one released, still held
        Assert.False(registry.TryAcquire("b", Key(5), sessionScoped: true));
        Assert.True(registry.Unlock("a", Key(5))); // the last one
        Assert.False(registry.Unlock("a", Key(5)));
        Assert.True(registry.TryAcquire("b", Key(5), sessionScoped: true));
    }

    [Fact]
    public void Unlock_DoesNotReleaseATransactionScopedHold()
    {
        var registry = new AdvisoryLockRegistry();
        Assert.True(registry.TryAcquire("a", Key(6), sessionScoped: false));

        Assert.False(registry.Unlock("a", Key(6)));
        Assert.False(registry.TryAcquire("b", Key(6), sessionScoped: false));
    }

    [Fact]
    public void ReleaseSession_FreesBothScopes()
    {
        var registry = new AdvisoryLockRegistry();
        Assert.True(registry.TryAcquire("a", Key(1), sessionScoped: false));
        Assert.True(registry.TryAcquire("a", Key(2), sessionScoped: true));

        registry.ReleaseSession("a");

        Assert.Equal(0, registry.HeldKeys);
        Assert.True(registry.TryAcquire("b", Key(1), sessionScoped: false));
        Assert.True(registry.TryAcquire("b", Key(2), sessionScoped: true));
    }

    [Fact]
    public async Task AcquireAsync_WaitsForTheHolder_ThenTakesTheKey()
    {
        var registry = new AdvisoryLockRegistry();
        Assert.True(registry.TryAcquire("a", Key(7), sessionScoped: true));

        var waiting = registry.AcquireAsync("b", Key(7), sessionScoped: false, shared: false, TimeSpan.FromSeconds(5), Token);
        await Task.Delay(100, Token);
        Assert.False(waiting.IsCompleted);

        Assert.True(registry.Unlock("a", Key(7)));
        await waiting.WaitAsync(TimeSpan.FromSeconds(5), Token);

        Assert.False(registry.TryAcquire("c", Key(7), sessionScoped: false)); // b took it when woken
        registry.ReleaseTransaction("b");
        Assert.True(registry.TryAcquire("c", Key(7), sessionScoped: false));
    }

    [Fact]
    public async Task AcquireAsync_TimesOutWithTheGateBusyError()
    {
        var registry = new AdvisoryLockRegistry();
        Assert.True(registry.TryAcquire("a", Key(8), sessionScoped: true));

        await Assert.ThrowsAsync<PgTransactionBusyException>(() =>
            registry.AcquireAsync("b", Key(8), sessionScoped: false, shared: false, TimeSpan.FromMilliseconds(150), Token));
    }

    [Fact]
    public async Task AcquireAsync_HonoursCancellation()
    {
        var registry = new AdvisoryLockRegistry();
        Assert.True(registry.TryAcquire("a", Key(9), sessionScoped: true));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            registry.AcquireAsync("b", Key(9), sessionScoped: false, shared: false, TimeSpan.FromSeconds(5), cancellation.Token));
    }

    [Fact]
    public async Task AcquireAsync_SameSessionIsReentrant_AndAnswersAtOnce()
    {
        var registry = new AdvisoryLockRegistry();
        await registry.AcquireAsync("a", Key(10), sessionScoped: false, shared: false, TimeSpan.FromSeconds(1), Token);
        await registry.AcquireAsync("a", Key(10), sessionScoped: false, shared: false, TimeSpan.FromSeconds(1), Token); // its own key: no wait

        Assert.False(registry.TryAcquire("b", Key(10), sessionScoped: false));
    }

    [Fact]
    public void SharedHolds_Coexist_AndExcludeAnExclusiveHold()
    {
        var registry = new AdvisoryLockRegistry();

        Assert.True(registry.TryAcquire("a", Key(11), sessionScoped: true, shared: true));
        Assert.True(registry.TryAcquire("b", Key(11), sessionScoped: true, shared: true)); // two readers at once
        Assert.False(registry.TryAcquire("c", Key(11), sessionScoped: false));            // an exclusive hold waits for them

        // Releasing one reader still blocks the exclusive holder; the last reader frees the key.
        Assert.True(registry.UnlockShared("a", Key(11)));
        Assert.False(registry.TryAcquire("c", Key(11), sessionScoped: false));
        Assert.True(registry.UnlockShared("b", Key(11)));
        Assert.True(registry.TryAcquire("c", Key(11), sessionScoped: false));
    }

    [Fact]
    public void AnExclusiveHold_ExcludesSharedHolds_AndEachUnlockFormReleasesItsOwnKindOnly()
    {
        var registry = new AdvisoryLockRegistry();

        Assert.True(registry.TryAcquire("a", Key(12), sessionScoped: true));
        Assert.False(registry.TryAcquire("b", Key(12), sessionScoped: true, shared: true));

        Assert.False(registry.UnlockShared("a", Key(12))); // an exclusive hold is not unlocked by unlock_shared
        Assert.True(registry.Unlock("a", Key(12)));
        Assert.True(registry.TryAcquire("b", Key(12), sessionScoped: true, shared: true));
        Assert.False(registry.Unlock("b", Key(12)));       // a shared hold is not unlocked by unlock
        Assert.True(registry.UnlockShared("b", Key(12)));
    }

    [Fact]
    public void UnlockAll_ReleasesTheSessionsSessionHolds_AndLeavesTheTransactionsHolds()
    {
        var registry = new AdvisoryLockRegistry();
        Assert.True(registry.TryAcquire("a", Key(13), sessionScoped: true));
        Assert.True(registry.TryAcquire("a", Key(13), sessionScoped: false));
        Assert.True(registry.TryAcquire("a", Key(14), sessionScoped: true, shared: true));
        Assert.True(registry.TryAcquire("a", Key(15), sessionScoped: false, shared: true));

        registry.UnlockAllSession("a");

        Assert.False(registry.UnlockShared("a", Key(14)));                      // the session-scoped shared hold is gone
        Assert.True(registry.TryAcquire("b", Key(14), sessionScoped: true));    // so a reader's key is free again
        Assert.False(registry.TryAcquire("b", Key(13), sessionScoped: false));  // the transaction's exclusive hold stays
        Assert.False(registry.TryAcquire("b", Key(15), sessionScoped: false));  // the transaction's shared hold too

        registry.ReleaseTransaction("a");
        Assert.True(registry.TryAcquire("b", Key(13), sessionScoped: false));
        Assert.True(registry.TryAcquire("b", Key(15), sessionScoped: false));
    }
}
