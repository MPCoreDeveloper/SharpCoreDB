// <copyright file="ForJsonClause.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using static SharpCoreDB.Services.SqlTextScan;

/// <summary>
/// Issue #1029: SQL Server's <c>FOR JSON PATH</c> / <c>FOR JSON AUTO</c> clause is refused <b>by name</b>. No profile
/// serializes a result set to JSON yet, and the engine's SELECT path reads a trailing clause it does not know as
/// nothing at all — under the T-SQL profile the clause used to surface as parse noise and under <c>Native</c> /
/// <c>Postgres</c> the statement quietly answered the plain rows. The scan is quote-aware: a string literal or a
/// quoted/bracketed name that happens to spell the phrase is data, not the clause.
/// </summary>
internal static class ForJsonClause
{
    /// <summary>The T-SQL profile's refusal: the clause is a T-SQL construct this engine does not answer yet.</summary>
    /// <param name="clause">The clause as written: <c>FOR JSON</c>, plus its <c>PATH</c> or <c>AUTO</c> word.</param>
    /// <returns>The refusal message.</returns>
    internal static string TsqlRefusal(string clause) =>
        $"{clause} is not supported under the T-SQL profile yet: this engine does not serialize a result set to " +
        "JSON. Serialize the rows in the client, or read stored JSON text with JSON_VALUE / JSON_QUERY.";

    /// <summary>The refusal outside the T-SQL profile, where <c>FOR JSON</c> is not a spelling of the engine.</summary>
    /// <param name="clause">The clause as written.</param>
    /// <returns>The refusal message.</returns>
    internal static string ForeignRefusal(string clause) =>
        $"{clause} is a T-SQL spelling and is not supported by this engine: this engine does not serialize a result " +
        "set to JSON. Serialize the rows in the client.";

    /// <summary>Refuses a <c>FOR JSON</c> clause in <paramref name="sql"/> (issue #1029).</summary>
    /// <param name="sql">The statement text (comments already stripped by the caller).</param>
    /// <param name="tsqlProfile">Whether the T-SQL profile is active, for the wording.</param>
    /// <exception cref="InvalidOperationException">The statement carries a <c>FOR JSON</c> clause.</exception>
    internal static void Refuse(string sql, bool tsqlProfile)
    {
        if (sql.IndexOf("FOR", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return;
        }

        for (int i = 0; i < sql.Length;)
        {
            if (TrySkipQuoted(sql, i, out int next))
            {
                i = next;
                continue;
            }

            if (!IsKeywordAt(sql, i, "FOR"))
            {
                i++;
                continue;
            }

            int jsonAt = SkipWhitespace(sql, i + "FOR".Length);
            if (!IsKeywordAt(sql, jsonAt, "JSON"))
            {
                i += "FOR".Length;
                continue;
            }

            int modeAt = SkipWhitespace(sql, jsonAt + "JSON".Length);
            string? mode = IsKeywordAt(sql, modeAt, "PATH") ? "PATH"
                : IsKeywordAt(sql, modeAt, "AUTO") ? "AUTO"
                : null;
            string clause = mode is null ? "FOR JSON" : "FOR JSON " + mode;
            throw new InvalidOperationException(tsqlProfile ? TsqlRefusal(clause) : ForeignRefusal(clause));
        }
    }
}
