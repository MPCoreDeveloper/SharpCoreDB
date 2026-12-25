// <copyright file="PgAdvisoryLocks.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;

namespace SharpCoreDB.Server.Core;

/// <summary>The PostgreSQL advisory-lock function a statement calls (issue #914).</summary>
internal enum AdvisoryLockFunction
{
    /// <summary><c>pg_advisory_xact_lock(key)</c> — waits for the key; released when the transaction ends.</summary>
    XactLock,

    /// <summary><c>pg_try_advisory_xact_lock(key)</c> — answers at once; released when the transaction ends.</summary>
    TryXactLock,

    /// <summary><c>pg_advisory_lock(key)</c> — waits for the key; held until unlocked or the session ends.</summary>
    SessionLock,

    /// <summary><c>pg_try_advisory_lock(key)</c> — answers at once; held until unlocked or the session ends.</summary>
    TrySessionLock,

    /// <summary><c>pg_advisory_unlock(key)</c> — releases a session-scoped hold; answers whether this session had one.</summary>
    SessionUnlock,

    /// <summary><c>pg_advisory_xact_lock_shared(key)</c> — waits for a shared hold; released when the transaction ends (#920).</summary>
    XactLockShared,

    /// <summary><c>pg_try_advisory_xact_lock_shared(key)</c> — a shared hold answered at once; released when the transaction ends (#920).</summary>
    TryXactLockShared,

    /// <summary><c>pg_advisory_lock_shared(key)</c> — waits for a shared hold; held until unlocked or the session ends (#920).</summary>
    SessionLockShared,

    /// <summary><c>pg_try_advisory_lock_shared(key)</c> — a shared hold answered at once; held until unlocked or the session ends (#920).</summary>
    TrySessionLockShared,

    /// <summary><c>pg_advisory_unlock_shared(key)</c> — releases a shared session-scoped hold; answers whether this session had one (#920).</summary>
    SessionUnlockShared,

    /// <summary><c>pg_advisory_unlock_all()</c> — releases every session-scoped hold of the session, exclusive and shared; answers void (#920).</summary>
    UnlockAll,
}

/// <summary>
/// The key of an advisory lock (issue #914 and its follow-up). PostgreSQL keeps two key spaces that never overlap —
/// a single 64-bit key (<c>pg_advisory_lock(key)</c>) and a pair of 32-bit keys (<c>pg_advisory_lock(high, low)</c>):
/// with another session holding <c>pg_advisory_lock(42)</c>, <c>pg_try_advisory_lock(0, 42)</c> answers
/// <c>true</c> and <c>pg_advisory_unlock(42)</c> answers <c>false</c> (PostgreSQL 18.7, the reporter's check).
/// The form is therefore part of the key.
/// </summary>
/// <param name="IsPair">Whether the key is the two-int4 form.</param>
/// <param name="High">The single 64-bit key, or the pair's first int4.</param>
/// <param name="Low">The pair's second int4; 0 for the single form.</param>
internal readonly record struct AdvisoryLockKey(bool IsPair, long High, long Low)
{
    /// <summary>Creates a single 64-bit key (<c>pg_advisory_lock(key)</c>).</summary>
    /// <param name="key">The 64-bit key.</param>
    /// <returns>The key.</returns>
    public static AdvisoryLockKey Single(long key) => new(false, key, 0);

    /// <summary>Creates the two-int4 key (<c>pg_advisory_lock(high, low)</c>).</summary>
    /// <param name="high">The first int4.</param>
    /// <param name="low">The second int4.</param>
    /// <returns>The key.</returns>
    public static AdvisoryLockKey Pair(long high, long low) => new(true, high, low);
}

/// <summary>Where an advisory-lock call's key comes from (issue #914 and its follow-up).</summary>
internal enum AdvisoryKeyKind
{
    /// <summary>The statement's own integer literals, resolved while parsing.</summary>
    Literal,

    /// <summary>Bound parameters: <c>$1</c> (one key) or <c>$1, $2</c> (the int4 pair).</summary>
    Parameters,

    /// <summary><c>hashtext(text)</c> over a bound parameter or a string literal — a 32-bit key, the bigint form.</summary>
    Hashtext,

    /// <summary><c>hashtextextended(text, seed)</c> over a bound parameter or a string literal — a 64-bit key.</summary>
    HashtextExtended,
}

/// <summary>How an advisory-lock call names its key (issue #914 and its follow-up).</summary>
internal sealed record AdvisoryKeyArguments
{
    /// <summary>Gets where the key comes from.</summary>
    public required AdvisoryKeyKind Kind { get; init; }

    /// <summary>Gets the literal key, for <see cref="AdvisoryKeyKind.Literal"/>.</summary>
    public AdvisoryLockKey Literal { get; init; }

    /// <summary>Gets the 1-based index of the first bound parameter, for the parameter and hash forms.</summary>
    public int FirstParameter { get; init; }

    /// <summary>Gets the 1-based index of the second bound parameter of the int4 pair; 0 when there is none.</summary>
    public int SecondParameter { get; init; }

    /// <summary>Gets the literal text a hash reads, when the hash's argument is not a parameter.</summary>
    public string? Text { get; init; }

    /// <summary>Gets the seed of <c>hashtextextended</c>.</summary>
    public long Seed { get; init; }
}

/// <summary>One parsed advisory-lock call: the function, how its key is named, and the column name PostgreSQL reports.</summary>
/// <param name="Function">The function called.</param>
/// <param name="Arguments">How the key is named: literals, bound parameters or a hash of a text; <see langword="null"/> for <see cref="AdvisoryLockFunction.UnlockAll"/>, which takes none.</param>
/// <param name="ColumnName">The column name the function's one result row carries (the function's own name).</param>
internal sealed record AdvisoryLockCall(AdvisoryLockFunction Function, AdvisoryKeyArguments? Arguments, string ColumnName)
{
    /// <summary>Gets a value indicating whether the lock lives on the session's transaction.</summary>
    public bool TransactionScoped => Function is AdvisoryLockFunction.XactLock or AdvisoryLockFunction.TryXactLock
        or AdvisoryLockFunction.XactLockShared or AdvisoryLockFunction.TryXactLockShared;

    /// <summary>Gets a value indicating whether the hold is a shared one (the <c>*_shared</c> forms).</summary>
    public bool Shared => Function is AdvisoryLockFunction.XactLockShared or AdvisoryLockFunction.TryXactLockShared
        or AdvisoryLockFunction.SessionLockShared or AdvisoryLockFunction.TrySessionLockShared or AdvisoryLockFunction.SessionUnlockShared;

    /// <summary>Gets a value indicating whether the call answers <c>true</c>/<c>false</c>; the blocking forms and unlock-all answer void.</summary>
    public bool ReturnsBoolean => Function is not (AdvisoryLockFunction.XactLock or AdvisoryLockFunction.SessionLock
        or AdvisoryLockFunction.XactLockShared or AdvisoryLockFunction.SessionLockShared or AdvisoryLockFunction.UnlockAll);

    /// <summary>Gets a value indicating whether the key is only known once the portal's parameters are bound.</summary>
    public bool NeedsParameters => Arguments is { Kind: not AdvisoryKeyKind.Literal };
}

/// <summary>
/// Recognises the PostgreSQL advisory-lock statements — <c>SELECT pg_advisory_xact_lock(42)</c>,
/// <c>SELECT pg_try_advisory_xact_lock(42)</c>, <c>SELECT pg_advisory_lock(42)</c>,
/// <c>SELECT pg_try_advisory_lock(42)</c>, <c>SELECT pg_advisory_unlock(42)</c>, each with one bigint argument or the
/// <c>(int4, int4)</c> pair — and packs the key as PostgreSQL does (issue #914). Only the one-call <c>SELECT</c> form
/// is recognised: any other statement with these functions (a parameter, an expression, two calls in one projection)
/// goes to the engine unchanged, which reports it as the unknown function it is there.
/// </summary>
internal static class PgAdvisoryLocks
{
    /// <summary>PostgreSQL's <c>bool</c> type OID: the answer of the try and unlock forms.</summary>
    public const int BoolOid = 16;

    /// <summary>PostgreSQL's <c>text</c> type OID: the (empty) answer of the blocking forms.</summary>
    public const int TextOid = 25;

    private static readonly (string Name, AdvisoryLockFunction Function)[] Functions =
    [
        // The longer names first: a name whose head matches an earlier entry is not this one (…_shared, …_all).
        ("pg_try_advisory_xact_lock_shared", AdvisoryLockFunction.TryXactLockShared),
        ("pg_advisory_xact_lock_shared", AdvisoryLockFunction.XactLockShared),
        ("pg_try_advisory_lock_shared", AdvisoryLockFunction.TrySessionLockShared),
        ("pg_advisory_lock_shared", AdvisoryLockFunction.SessionLockShared),
        ("pg_advisory_unlock_shared", AdvisoryLockFunction.SessionUnlockShared),
        ("pg_advisory_unlock_all", AdvisoryLockFunction.UnlockAll),
        ("pg_try_advisory_xact_lock", AdvisoryLockFunction.TryXactLock),
        ("pg_try_advisory_lock", AdvisoryLockFunction.TrySessionLock),
        ("pg_advisory_xact_lock", AdvisoryLockFunction.XactLock),
        ("pg_advisory_lock", AdvisoryLockFunction.SessionLock),
        ("pg_advisory_unlock", AdvisoryLockFunction.SessionUnlock),
    ];

    /// <summary>Parses one statement as an advisory-lock call.</summary>
    /// <param name="sql">The statement.</param>
    /// <param name="call">The call when the statement is one.</param>
    /// <returns>Whether the statement is an advisory-lock call.</returns>
    public static bool TryParse(string sql, out AdvisoryLockCall call)
    {
        call = null!;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return false;
        }

        var text = sql.Trim().TrimEnd(';').TrimEnd();
        if (!text.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rest = text[6..];
        if (rest.Length == 0 || !char.IsWhiteSpace(rest[0]))
        {
            return false;
        }

        rest = rest.TrimStart();
        foreach (var (name, function) in Functions)
        {
            if (!rest.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Another function whose name starts with this one (…_shared, …_lock_all): the statement is not ours.
            var afterName = rest[name.Length..].TrimStart();
            if (afterName.Length == 0 || afterName[0] != '(')
            {
                return false;
            }

            // The call's own closing parenthesis, by depth: the arguments may carry a CAST(… AS …) of their own.
            var depth = 0;
            var close = -1;
            for (var i = 0; i < afterName.Length; i++)
            {
                if (afterName[i] == '(')
                {
                    depth++;
                }
                else if (afterName[i] == ')')
                {
                    depth--;
                    if (depth == 0)
                    {
                        close = i;
                        break;
                    }
                }
            }

            if (close < 0 || afterName[(close + 1)..].Trim().Length != 0)
            {
                return false;
            }

            // pg_advisory_unlock_all() takes no key: it is the call only when its parentheses are empty.
            if (function == AdvisoryLockFunction.UnlockAll)
            {
                if (afterName[1..close].Trim().Length != 0)
                {
                    return false;
                }

                call = new AdvisoryLockCall(function, null, name);
                return true;
            }

            if (!TryParseArguments(afterName[1..close], out var arguments))
            {
                return false;
            }

            call = new AdvisoryLockCall(function, arguments, name);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Reads the call's argument list into <see cref="AdvisoryKeyArguments"/>: integer literals (one bigint key, or
    /// the int4 pair — the two key spaces stay apart), <c>$n</c> bound parameters (one key, or the pair as
    /// <c>$1, $2</c>), or <c>hashtext(text)</c> / <c>hashtextextended(text, seed)</c> over a parameter or a string
    /// literal. Casts around a value are ignored: <c>42::bigint</c>, and the <c>CAST(42 AS bigint)</c> the endpoint's
    /// own cast rewrite (<see cref="PgWireCasts"/>) makes of it before the statement arrives here.
    /// </summary>
    private static bool TryParseArguments(string arguments, out AdvisoryKeyArguments parsed)
    {
        parsed = null!;
        var parts = SplitArguments(arguments);
        if (parts.Count is < 1 or > 2)
        {
            return false;
        }

        // The extended protocol hands the hook the statement with its '$n' markers already translated to '?' (the
        // engine's placeholder, and the portal's parameters keyed by their number): a '?' is the next parameter.
        var nextQuestion = 1;
        var first = StripCasts(parts[0]);
        if (parts.Count == 2)
        {
            var second = StripCasts(parts[1]);
            if (TryParseInteger(first, out var high) && TryParseInteger(second, out var low))
            {
                if (high is < int.MinValue or > int.MaxValue || low is < int.MinValue or > int.MaxValue)
                {
                    return false;
                }

                parsed = new AdvisoryKeyArguments { Kind = AdvisoryKeyKind.Literal, Literal = AdvisoryLockKey.Pair(high, low) };
                return true;
            }

            if (TryParseParameter(first, ref nextQuestion, out var highParameter) && TryParseParameter(second, ref nextQuestion, out var lowParameter))
            {
                parsed = new AdvisoryKeyArguments { Kind = AdvisoryKeyKind.Parameters, FirstParameter = highParameter, SecondParameter = lowParameter };
                return true;
            }

            return false;
        }

        if (TryParseParameter(first, ref nextQuestion, out var parameter))
        {
            parsed = new AdvisoryKeyArguments { Kind = AdvisoryKeyKind.Parameters, FirstParameter = parameter };
            return true;
        }

        if (TryParseHash(first, ref nextQuestion, out parsed))
        {
            return true;
        }

        if (TryParseInteger(first, out var single))
        {
            parsed = new AdvisoryKeyArguments { Kind = AdvisoryKeyKind.Literal, Literal = AdvisoryLockKey.Single(single) };
            return true;
        }

        return false;
    }

    /// <summary>Reads <c>hashtext(text)</c> or <c>hashtextextended(text, seed)</c> over a parameter or a literal.</summary>
    private static bool TryParseHash(string text, ref int nextQuestion, out AdvisoryKeyArguments parsed)
    {
        parsed = null!;
        if (TryFunctionCall(text, "hashtext", out var inner))
        {
            if (!TryParseTextSource(inner, ref nextQuestion, out var parameter, out var literal))
            {
                return false;
            }

            parsed = new AdvisoryKeyArguments { Kind = AdvisoryKeyKind.Hashtext, FirstParameter = parameter, Text = literal };
            return true;
        }

        if (!TryFunctionCall(text, "hashtextextended", out inner))
        {
            return false;
        }

        var parts = SplitArguments(inner);
        if (parts.Count != 2 || !TryParseTextSource(parts[0], ref nextQuestion, out var textParameter, out var textLiteral) ||
            !TryParseInteger(StripCasts(parts[1]), out var seed))
        {
            return false;
        }

        parsed = new AdvisoryKeyArguments { Kind = AdvisoryKeyKind.HashtextExtended, FirstParameter = textParameter, Text = textLiteral, Seed = seed };
        return true;
    }

    /// <summary>A text argument of a hash: a bound parameter or a single-quoted literal (<c>''</c> is a quote).</summary>
    private static bool TryParseTextSource(string text, ref int nextQuestion, out int parameter, out string? literal)
    {
        parameter = 0;
        literal = null;
        var part = StripCasts(text);
        if (TryParseParameter(part, ref nextQuestion, out parameter))
        {
            return true;
        }

        if (part.Length >= 2 && part[0] == '\'' && part[^1] == '\'')
        {
            literal = part[1..^1].Replace("''", "'", StringComparison.Ordinal);
            return true;
        }

        return false;
    }

    /// <summary>Reads a positional parameter: <c>$n</c> (1-based), or a <c>?</c> marker — the next parameter in order.</summary>
    private static bool TryParseParameter(string text, ref int nextQuestion, out int parameter)
    {
        parameter = 0;
        if (text == "?")
        {
            parameter = nextQuestion++;
            return true;
        }

        return text.Length >= 2 && text[0] == '$' &&
            int.TryParse(text[1..], NumberStyles.None, CultureInfo.InvariantCulture, out parameter) && parameter > 0;
    }

    private static bool TryParseInteger(string text, out long value) =>
        long.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);

    /// <summary>Reads <c>name(arguments)</c> when the closing parenthesis ends the text.</summary>
    private static bool TryFunctionCall(string text, string name, out string arguments)
    {
        arguments = string.Empty;
        if (!text.StartsWith(name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var afterName = text[name.Length..].TrimStart();
        if (afterName.Length < 2 || afterName[0] != '(')
        {
            return false;
        }

        var depth = 0;
        for (var i = 0; i < afterName.Length; i++)
        {
            if (afterName[i] == '(')
            {
                depth++;
            }
            else if (afterName[i] == ')')
            {
                depth--;
                if (depth == 0)
                {
                    if (afterName[(i + 1)..].Trim().Length != 0)
                    {
                        return false;
                    }

                    arguments = afterName[1..i];
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Splits an argument list on its top-level commas, honouring parentheses and single-quoted strings.</summary>
    private static List<string> SplitArguments(string arguments)
    {
        List<string> parts = [];
        var depth = 0;
        var inString = false;
        var start = 0;
        for (var i = 0; i < arguments.Length; i++)
        {
            var c = arguments[i];
            if (c == '\'')
            {
                inString = !inString;
            }
            else if (!inString && c == '(')
            {
                depth++;
            }
            else if (!inString && c == ')')
            {
                depth--;
            }
            else if (!inString && depth == 0 && c == ',')
            {
                parts.Add(arguments[(start..i)].Trim());
                start = i + 1;
            }
        }

        parts.Add(arguments[start..].Trim());
        return parts;
    }

    /// <summary>Strips the casts around a value: <c>CAST(x AS t)</c> and <c>x::t</c> both answer <c>x</c>.</summary>
    private static string StripCasts(string text)
    {
        var part = text.Trim();
        while (true)
        {
            if (TryFunctionCall(part, "CAST", out var inner))
            {
                var asIndex = inner.LastIndexOf(" AS ", StringComparison.OrdinalIgnoreCase);
                if (asIndex < 0)
                {
                    return part;
                }

                part = inner[..asIndex].Trim();
                continue;
            }

            var cast = part.IndexOf("::", StringComparison.Ordinal);
            if (cast < 0)
            {
                return part;
            }

            part = part[..cast].Trim();
        }
    }

    /// <summary>
    /// Resolves the call's key once the portal's parameters are bound (issue #914 follow-up): the literal as parsed,
    /// the bound parameter(s) as bound, or the hash of the text. A parameter that was not bound is <c>42P02</c>
    /// ("there is no parameter $n"), a bound value that is not an integer <c>22P02</c>, a NULL key <c>22004</c>, and
    /// a value outside the int4 range of the pair form <c>22003</c>.
    /// </summary>
    /// <param name="call">The parsed call.</param>
    /// <param name="parameters">The portal's bound parameters, keyed by the parameter's number as text.</param>
    /// <param name="key">The key when resolved.</param>
    /// <param name="errorCode">The SQLSTATE when the key cannot be resolved.</param>
    /// <param name="errorMessage">Why, when the key cannot be resolved.</param>
    /// <returns>Whether the key was resolved.</returns>
    public static bool TryResolveKey(
        AdvisoryLockCall call,
        IReadOnlyDictionary<string, object?>? parameters,
        out AdvisoryLockKey key,
        out string? errorCode,
        out string? errorMessage)
    {
        key = default;
        errorCode = null;
        errorMessage = null;
        if (call.Arguments is not { } arguments)
        {
            // pg_advisory_unlock_all() names no key; the handler answers it without resolving one.
            return true;
        }

        switch (arguments.Kind)
        {
            case AdvisoryKeyKind.Literal:
                key = arguments.Literal;
                return true;

            case AdvisoryKeyKind.Parameters:
                if (!TryParameterLong(arguments.FirstParameter, parameters, out var first, out errorCode, out errorMessage))
                {
                    return false;
                }

                if (arguments.SecondParameter == 0)
                {
                    key = AdvisoryLockKey.Single(first);
                    return true;
                }

                if (!TryParameterLong(arguments.SecondParameter, parameters, out var second, out errorCode, out errorMessage))
                {
                    return false;
                }

                if (first is < int.MinValue or > int.MaxValue || second is < int.MinValue or > int.MaxValue)
                {
                    errorCode = "22003";
                    errorMessage = "the two-key form of an advisory lock takes two int4 values";
                    return false;
                }

                key = AdvisoryLockKey.Pair(first, second);
                return true;

            default:
                if (!TryText(arguments, parameters, out var text, out errorCode, out errorMessage))
                {
                    return false;
                }

                key = AdvisoryLockKey.Single(arguments.Kind == AdvisoryKeyKind.Hashtext
                    ? PgHash.Text(text)
                    : PgHash.TextExtended(text, arguments.Seed));
                return true;
        }
    }

    /// <summary>
    /// The portal's key for the 1-based parameter <paramref name="number"/>: the handler binds the extended protocol's
    /// parameters 0-based (<c>$1</c> is <c>"0"</c>), which is what the engine's <c>?</c> placeholders read.
    /// </summary>
    private static string PortalKey(int number) => (number - 1).ToString(CultureInfo.InvariantCulture);

    private static bool TryParameterLong(
        int number,
        IReadOnlyDictionary<string, object?>? parameters,
        out long value,
        out string? errorCode,
        out string? errorMessage)
    {
        value = 0;
        errorCode = null;
        errorMessage = null;
        if (parameters is null || !parameters.TryGetValue(PortalKey(number), out var bound))
        {
            errorCode = "42P02";
            errorMessage = $"there is no parameter ${number}";
            return false;
        }

        if (bound is null)
        {
            errorCode = "22004";
            errorMessage = $"the advisory-lock key ${number} must not be null";
            return false;
        }

        try
        {
            value = bound switch
            {
                long l => l,
                int i => i,
                short s => s,
                byte b => b,
                sbyte sb => sb,
                uint ui => ui,
                ushort us => us,
                ulong ul when ul <= long.MaxValue => (long)ul,
                decimal d when d == decimal.Truncate(d) && d >= long.MinValue && d <= long.MaxValue => (long)d,
                string text => long.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture),
                _ => throw new FormatException(),
            };
            return true;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            errorCode = "22P02";
            errorMessage = $"the advisory-lock key ${number} must be an integer";
            return false;
        }
    }

    private static bool TryText(
        AdvisoryKeyArguments arguments,
        IReadOnlyDictionary<string, object?>? parameters,
        out string text,
        out string? errorCode,
        out string? errorMessage)
    {
        text = arguments.Text ?? string.Empty;
        errorCode = null;
        errorMessage = null;
        if (arguments.FirstParameter == 0)
        {
            return true;
        }

        if (parameters is null || !parameters.TryGetValue(PortalKey(arguments.FirstParameter), out var bound))
        {
            errorCode = "42P02";
            errorMessage = $"there is no parameter ${arguments.FirstParameter}";
            return false;
        }

        if (bound is null)
        {
            errorCode = "22004";
            errorMessage = $"the text to hash in ${arguments.FirstParameter} must not be null";
            return false;
        }

        text = bound as string ?? Convert.ToString(bound, CultureInfo.InvariantCulture) ?? string.Empty;
        return true;
    }
}
