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
}

/// <summary>One parsed advisory-lock call: the function, the 64-bit key and the column name PostgreSQL reports.</summary>
/// <param name="Function">The function called.</param>
/// <param name="Key">The 64-bit key: the bigint argument, or <c>(high &lt;&lt; 32) | (uint)low</c> of the int4 pair.</param>
/// <param name="ColumnName">The column name the function's one result row carries (the function's own name).</param>
internal sealed record AdvisoryLockCall(AdvisoryLockFunction Function, long Key, string ColumnName)
{
    /// <summary>Gets a value indicating whether the lock lives on the session's transaction.</summary>
    public bool TransactionScoped => Function is AdvisoryLockFunction.XactLock or AdvisoryLockFunction.TryXactLock;

    /// <summary>Gets a value indicating whether the call answers <c>true</c>/<c>false</c>; the two blocking forms answer void.</summary>
    public bool ReturnsBoolean => Function is not (AdvisoryLockFunction.XactLock or AdvisoryLockFunction.SessionLock);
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

            if (!TryParseKey(afterName[1..close], out var key))
            {
                return false;
            }

            call = new AdvisoryLockCall(function, key, name);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Packs the arguments: one bigint as it stands, or two int4 halves as <c>(high &lt;&lt; 32) | (uint)low</c> — the
    /// same 64-bit key space PostgreSQL uses, so <c>pg_advisory_lock(42)</c> and <c>pg_advisory_lock(0, 42)</c> are
    /// the same lock. A cast around the literal is ignored: <c>42::bigint</c>, and the <c>CAST(42 AS bigint)</c> the
    /// endpoint's own cast rewrite (<see cref="PgWireCasts"/>) makes of it before the statement arrives here.
    /// </summary>
    private static bool TryParseKey(string arguments, out long key)
    {
        key = 0;
        var parts = arguments.Split(',');
        if (parts.Length is < 1 or > 2)
        {
            return false;
        }

        if (parts.Length == 1)
        {
            return TryParseInteger(parts[0], out key);
        }

        if (!TryParseInteger(parts[0], out var high) || high is < int.MinValue or > int.MaxValue)
        {
            return false;
        }

        if (!TryParseInteger(parts[1], out var low) || low is < int.MinValue or > int.MaxValue)
        {
            return false;
        }

        key = (high << 32) | (uint)low;
        return true;
    }

    private static bool TryParseInteger(string text, out long value)
    {
        value = 0;
        var part = text.Trim();
        if (part.StartsWith("CAST(", StringComparison.OrdinalIgnoreCase) && part.EndsWith(')'))
        {
            var inner = part[5..^1];
            var asIndex = inner.LastIndexOf(" AS ", StringComparison.OrdinalIgnoreCase);
            if (asIndex < 0)
            {
                return false;
            }

            part = inner[..asIndex].Trim();
        }

        var cast = part.IndexOf("::", StringComparison.Ordinal);
        if (cast >= 0)
        {
            part = part[..cast].Trim();
        }

        return long.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }
}
