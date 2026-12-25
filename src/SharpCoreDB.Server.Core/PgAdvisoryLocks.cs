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

/// <summary>Where one key — or one half of the int4 pair — of an advisory-lock call comes from (issue #914 and its follow-up).</summary>
internal enum AdvisoryKeyKind
{
    /// <summary>An integer literal, resolved while parsing.</summary>
    Literal,

    /// <summary>A bound parameter (<c>$n</c> or the portal's <c>?</c>): its bound value is the key.</summary>
    Parameter,

    /// <summary><c>hashtext(text)</c> — a 32-bit key, usable alone or as either half of the int4 pair.</summary>
    Hashtext,

    /// <summary><c>hashtextextended(text, seed)</c> — a 64-bit key (the bigint form).</summary>
    HashtextExtended,
}

/// <summary>
/// One piece of the text a hash reads: literal characters, or a bound parameter. A <c>||</c> concatenation has several
/// pieces — <c>hashtextextended('jobs|' || $1 || '|run', 0)</c> is how a tenant and a name build one key.
/// </summary>
/// <param name="Literal">The literal text, when the piece is text.</param>
/// <param name="Parameter">The 1-based parameter number, when the piece is a parameter; 0 otherwise.</param>
internal readonly record struct AdvisoryTextSegment(string? Literal, int Parameter)
{
    /// <summary>A literal piece.</summary>
    /// <param name="literal">The text.</param>
    /// <returns>The segment.</returns>
    public static AdvisoryTextSegment Text(string literal) => new(literal, 0);

    /// <summary>A parameter piece.</summary>
    /// <param name="number">The 1-based parameter number.</param>
    /// <returns>The segment.</returns>
    public static AdvisoryTextSegment OfParameter(int number) => new(null, number);
}

/// <summary>The text a hash reads: one literal, one parameter, or a <c>||</c> concatenation of them.</summary>
/// <param name="Segments">The pieces, in the order they concatenate.</param>
internal sealed record AdvisoryTextSource(IReadOnlyList<AdvisoryTextSegment> Segments)
{
    /// <summary>Gets a value indicating whether any piece is a bound parameter.</summary>
    public bool NeedsParameters => Segments.Any(static segment => segment.Parameter != 0);

    /// <summary>Gets the text of a source that is one literal, or <see langword="null"/> when it reads a parameter.</summary>
    public string? LiteralText => Segments is [{ Parameter: 0 } single] ? single.Literal : null;
}

/// <summary>Where one key — or one half of the int4 pair — comes from: its form and the value it names.</summary>
internal sealed record AdvisoryKeyPart
{
    /// <summary>Gets where the part comes from.</summary>
    public required AdvisoryKeyKind Kind { get; init; }

    /// <summary>Gets the literal value, for <see cref="AdvisoryKeyKind.Literal"/>.</summary>
    public long Literal { get; init; }

    /// <summary>Gets the 1-based parameter number, for <see cref="AdvisoryKeyKind.Parameter"/>.</summary>
    public int Parameter { get; init; }

    /// <summary>Gets the text a hash reads, for <see cref="AdvisoryKeyKind.Hashtext"/> and <see cref="AdvisoryKeyKind.HashtextExtended"/>.</summary>
    public AdvisoryTextSource? Text { get; init; }

    /// <summary>Gets the seed of <c>hashtextextended</c>.</summary>
    public long Seed { get; init; }

    /// <summary>Gets a value indicating whether this part is only known once the portal's parameters are bound.</summary>
    public bool NeedsParameters => Kind switch
    {
        AdvisoryKeyKind.Literal => false,
        AdvisoryKeyKind.Parameter => true,
        _ => Text?.NeedsParameters ?? false,
    };
}

/// <summary>
/// How an advisory-lock call names its key (issue #914 and its follow-up): one <see cref="First"/> part, or — the
/// int4 pair — a <see cref="Second"/> as well. Each half of the pair is any part: a literal, a bound parameter, or
/// <c>hashtext(…)</c>, as PostgreSQL accepts them (<c>pg_try_advisory_lock(hashtext($1), hashtext($2))</c>,
/// <c>pg_try_advisory_lock(7, $1)</c>).
/// </summary>
internal sealed record AdvisoryKeyArguments
{
    /// <summary>Gets the single key, or the pair's first int4.</summary>
    public required AdvisoryKeyPart First { get; init; }

    /// <summary>Gets the pair's second int4, or <see langword="null"/> for the single-key forms.</summary>
    public AdvisoryKeyPart? Second { get; init; }

    /// <summary>Gets a value indicating whether any part is only known once the portal's parameters are bound.</summary>
    public bool NeedsParameters => First.NeedsParameters || (Second?.NeedsParameters ?? false);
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
    public bool NeedsParameters => Arguments?.NeedsParameters ?? false;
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

            if (close < 0)
            {
                return false;
            }

            // A trailing column alias (`… AS "Value"`, the shape EF Core's SqlQueryRaw<bool> writes, or the bare
            // `… locked` PostgreSQL also accepts): the alias is the column name the row description reports.
            if (!TryReadAlias(afterName[(close + 1)..], out var columnName))
            {
                return false;
            }

            columnName ??= name;

            // pg_advisory_unlock_all() takes no key: it is the call only when its parentheses are empty.
            if (function == AdvisoryLockFunction.UnlockAll)
            {
                if (afterName[1..close].Trim().Length != 0)
                {
                    return false;
                }

                call = new AdvisoryLockCall(function, null, columnName);
                return true;
            }

            if (!TryParseArguments(afterName[1..close], out var arguments))
            {
                return false;
            }

            call = new AdvisoryLockCall(function, arguments, columnName);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Reads the optional column alias after the call's closing parenthesis: nothing, <c>AS name</c> or a bare
    /// <c>name</c> (a word or a double-quoted identifier). Answers <see langword="false"/> for anything else, so a
    /// statement that goes on with <c>+ 1</c> or another call is not mistaken for this one.
    /// </summary>
    /// <param name="text">The text after the closing parenthesis.</param>
    /// <param name="alias">The alias as an identifier value (quotes removed), or <see langword="null"/> when there is none.</param>
    private static bool TryReadAlias(string text, out string? alias)
    {
        alias = null;
        var rest = text.Trim();
        if (rest.Length == 0)
        {
            return true;
        }

        if (rest.Equals("AS", StringComparison.OrdinalIgnoreCase))
        {
            return false;   // a bare `AS` is not an alias
        }

        if (rest.StartsWith("AS", StringComparison.OrdinalIgnoreCase) &&
            rest.Length > 2 && char.IsWhiteSpace(rest[2]))
        {
            rest = rest[2..].TrimStart();
        }

        if (rest.Length == 0)
        {
            return false;   // a bare `AS` with nothing after it
        }

        if (rest[0] == '"')
        {
            if (rest.Length < 3 || rest[^1] != '"')
            {
                return false;
            }

            alias = rest[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal);
            return alias.Length > 0;
        }

        if (!char.IsLetter(rest[0]) && rest[0] != '_')
        {
            return false;
        }

        foreach (var c in rest)
        {
            if (!char.IsLetterOrDigit(c) && c != '_')
            {
                return false;
            }
        }

        alias = rest;
        return true;
    }

    /// <summary>
    /// Reads the call's argument list into <see cref="AdvisoryKeyArguments"/>: one key, or the int4 pair, where each
    /// part is an integer literal, a bound parameter (<c>$n</c> / <c>?</c>) or <c>hashtext(text)</c> /
    /// <c>hashtextextended(text, seed)</c>. The two key spaces stay apart, and the halves of a pair combine freely —
    /// <c>hashtext($1), hashtext($2)</c>, <c>7, $1</c>, <c>hashtext('jobs'), $2</c>. Casts around a value are ignored:
    /// <c>42::bigint</c>, and the <c>CAST(42 AS bigint)</c> the endpoint's own cast rewrite (<see cref="PgWireCasts"/>)
    /// makes of it before the statement arrives here.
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
        if (!TryParseKeyPart(StripCasts(parts[0]), ref nextQuestion, out var first))
        {
            return false;
        }

        if (parts.Count == 1)
        {
            parsed = new AdvisoryKeyArguments { First = first };
            return true;
        }

        if (!TryParseKeyPart(StripCasts(parts[1]), ref nextQuestion, out var second))
        {
            return false;
        }

        // The two-key form takes two int4 values: a literal outside the int4 range, or a hashtextextended (a bigint),
        // is not a function PostgreSQL has, so the statement is left to the engine like any other unknown signature.
        if (!FitsPairPart(first) || !FitsPairPart(second))
        {
            return false;
        }

        parsed = new AdvisoryKeyArguments { First = first, Second = second };
        return true;
    }

    /// <summary>Whether a part can be one half of the int4 pair: any form but an out-of-range literal or a bigint hash.</summary>
    private static bool FitsPairPart(AdvisoryKeyPart part) => part.Kind switch
    {
        AdvisoryKeyKind.Literal => part.Literal is >= int.MinValue and <= int.MaxValue,
        AdvisoryKeyKind.HashtextExtended => false,
        _ => true,
    };

    /// <summary>One key — or one half of the pair: an integer literal, a bound parameter, or a hash of text.</summary>
    private static bool TryParseKeyPart(string text, ref int nextQuestion, out AdvisoryKeyPart part)
    {
        part = null!;
        if (TryParseHash(text, ref nextQuestion, out part))
        {
            return true;
        }

        if (TryParseParameter(text, ref nextQuestion, out var parameter))
        {
            part = new AdvisoryKeyPart { Kind = AdvisoryKeyKind.Parameter, Parameter = parameter };
            return true;
        }

        if (TryParseInteger(text, out var literal))
        {
            part = new AdvisoryKeyPart { Kind = AdvisoryKeyKind.Literal, Literal = literal };
            return true;
        }

        return false;
    }

    /// <summary>Reads <c>hashtext(text)</c> or <c>hashtextextended(text, seed)</c> over a text source.</summary>
    private static bool TryParseHash(string text, ref int nextQuestion, out AdvisoryKeyPart part)
    {
        part = null!;
        if (TryFunctionCall(text, "hashtext", out var inner))
        {
            if (!TryParseTextSource(inner, ref nextQuestion, out var source))
            {
                return false;
            }

            part = new AdvisoryKeyPart { Kind = AdvisoryKeyKind.Hashtext, Text = source };
            return true;
        }

        if (!TryFunctionCall(text, "hashtextextended", out inner))
        {
            return false;
        }

        var parts = SplitArguments(inner);
        if (parts.Count != 2 || !TryParseTextSource(StripCasts(parts[0]), ref nextQuestion, out var textSource) ||
            !TryParseInteger(StripCasts(parts[1]), out var seed))
        {
            return false;
        }

        part = new AdvisoryKeyPart { Kind = AdvisoryKeyKind.HashtextExtended, Text = textSource, Seed = seed };
        return true;
    }

    /// <summary>
    /// A text argument of a hash: one single-quoted literal (<c>''</c> is a quote inside it), one bound parameter, or a
    /// <c>||</c> concatenation of them. The literal has to be one complete literal — the opening quote's closing quote
    /// at the very end — or <c>'jobs|' || $1 || '|run'</c> would be read as one string and every value of <c>$1</c>
    /// would hash to the same key without an error (issue #914 follow-up, the reporter's finding 1).
    /// </summary>
    private static bool TryParseTextSource(string text, ref int nextQuestion, out AdvisoryTextSource source)
    {
        source = null!;
        List<AdvisoryTextSegment> segments = [];
        foreach (var piece in SplitConcatenation(text))
        {
            var operand = StripCasts(piece);
            if (TryParseParameter(operand, ref nextQuestion, out var parameter))
            {
                segments.Add(AdvisoryTextSegment.OfParameter(parameter));
            }
            else if (TryParseStringLiteral(operand, out var literal))
            {
                segments.Add(AdvisoryTextSegment.Text(literal));
            }
            else
            {
                return false;
            }
        }

        if (segments.Count == 0)
        {
            return false;
        }

        source = new AdvisoryTextSource(segments);
        return true;
    }

    /// <summary>
    /// One complete single-quoted string literal: <c>''</c> inside it is a quote, and the closing quote must be the
    /// last character. <c>'a' || 'b'</c> and <c>'a' + 1</c> are not literals.
    /// </summary>
    private static bool TryParseStringLiteral(string text, out string literal)
    {
        literal = string.Empty;
        if (text.Length < 2 || text[0] != '\'')
        {
            return false;
        }

        var value = new System.Text.StringBuilder(text.Length);
        for (var i = 1; i < text.Length; i++)
        {
            if (text[i] != '\'')
            {
                value.Append(text[i]);
                continue;
            }

            if (i + 1 < text.Length && text[i + 1] == '\'')
            {
                value.Append('\'');
                i++;
                continue;
            }

            if (i != text.Length - 1)
            {
                return false;   // the literal closes before the text ends: it is part of an expression
            }

            literal = value.ToString();
            return true;
        }

        return false;   // unterminated
    }

    /// <summary>Splits a text source on its top-level <c>||</c> concatenation operators, honouring quotes and parentheses.</summary>
    private static List<string> SplitConcatenation(string text)
    {
        List<string> pieces = [];
        var depth = 0;
        var inString = false;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\'')
            {
                if (inString && i + 1 < text.Length && text[i + 1] == '\'')
                {
                    i++;
                    continue;
                }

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
            else if (!inString && depth == 0 && c == '|' && i + 1 < text.Length && text[i + 1] == '|')
            {
                pieces.Add(text[start..i].Trim());
                i++;
                start = i + 1;
            }
        }

        pieces.Add(text[start..].Trim());
        return pieces;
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
                if (inString && i + 1 < arguments.Length && arguments[i + 1] == '\'')
                {
                    i++;   // '' inside a literal is one quote of data, not the end of the literal
                    continue;
                }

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

        if (!TryResolvePart(arguments.First, parameters, out var first, out errorCode, out errorMessage))
        {
            return false;
        }

        if (arguments.Second is not { } secondPart)
        {
            key = AdvisoryLockKey.Single(first);
            return true;
        }

        if (!TryResolvePart(secondPart, parameters, out var second, out errorCode, out errorMessage))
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
    }

    /// <summary>Resolves one key — or one half of the pair — to the integer it names (issue #914 follow-up).</summary>
    private static bool TryResolvePart(
        AdvisoryKeyPart part,
        IReadOnlyDictionary<string, object?>? parameters,
        out long value,
        out string? errorCode,
        out string? errorMessage)
    {
        errorCode = null;
        errorMessage = null;
        switch (part.Kind)
        {
            case AdvisoryKeyKind.Literal:
                value = part.Literal;
                return true;

            case AdvisoryKeyKind.Parameter:
                return TryParameterLong(part.Parameter, parameters, out value, out errorCode, out errorMessage);

            default:
                if (!TryText(part.Text, parameters, out var text, out errorCode, out errorMessage))
                {
                    value = 0;
                    return false;
                }

                value = part.Kind == AdvisoryKeyKind.Hashtext
                    ? PgHash.Text(text)
                    : PgHash.TextExtended(text, part.Seed);
                return true;
        }
    }

    /// <summary>
    /// The message a client gets for an advisory-lock statement whose arguments this parser does not accept, or
    /// <see langword="null"/> when the statement is not such a call. The engine would answer "no such function", which
    /// is misleading — the function exists and only its argument form is unsupported (issue #914 follow-up).
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <returns>The error message, or <see langword="null"/>.</returns>
    public static string? UnsupportedCallMessage(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return null;
        }

        var text = sql.Trim().TrimEnd(';').TrimEnd();
        if (!text.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = text[6..].TrimStart();
        foreach (var (name, _) in Functions)
        {
            if (rest.StartsWith(name, StringComparison.OrdinalIgnoreCase) &&
                rest[name.Length..].TrimStart() is { Length: > 0 } after && after[0] == '(')
            {
                return $"{name}: unsupported argument form. Supported are one bigint key or an int4 pair, where each "
                    + "part is an integer literal, a bound parameter ($n), hashtext(text) or hashtextextended(text, seed), "
                    + "and the text of a hash may be a literal or a parameter concatenated with ||.";
            }
        }

        return null;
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

    /// <summary>
    /// The text a hash reads: the literal pieces and the bound parameters of the source, in order. A parameter that was
    /// not bound is <c>42P02</c>, a NULL one <c>22004</c>.
    /// </summary>
    private static bool TryText(
        AdvisoryTextSource? source,
        IReadOnlyDictionary<string, object?>? parameters,
        out string text,
        out string? errorCode,
        out string? errorMessage)
    {
        text = string.Empty;
        errorCode = null;
        errorMessage = null;
        if (source is null)
        {
            return true;
        }

        if (!source.NeedsParameters)
        {
            // A single literal, or several literals concatenated — no parameter to wait for.
            text = source.LiteralText
                ?? string.Concat(source.Segments.Select(static segment => segment.Literal));
            return true;
        }

        var builder = new System.Text.StringBuilder();
        foreach (var segment in source.Segments)
        {
            if (segment.Parameter == 0)
            {
                builder.Append(segment.Literal);
                continue;
            }

            if (parameters is null || !parameters.TryGetValue(PortalKey(segment.Parameter), out var bound))
            {
                errorCode = "42P02";
                errorMessage = $"there is no parameter ${segment.Parameter}";
                return false;
            }

            if (bound is null)
            {
                errorCode = "22004";
                errorMessage = $"the text to hash in ${segment.Parameter} must not be null";
                return false;
            }

            builder.Append(bound as string ?? Convert.ToString(bound, CultureInfo.InvariantCulture) ?? string.Empty);
        }

        text = builder.ToString();
        return true;
    }
}
