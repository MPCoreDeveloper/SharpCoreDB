// <copyright file="TsqlSessionPreamble.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;

/// <summary>
/// The T-SQL script preamble (spec 013 FR-8, issue #940): the <c>SET</c> options and <c>USE</c> that open nearly
/// every T-SQL script (SSMS "Generate Scripts", <c>dotnet ef migrations script</c>, DbUp/Flyway scripts, sqlcmd).
/// Each option gets an honest decision — accepted as a documented no-op, or refused with a message naming the option
/// and the profile. Nothing is accepted when it would change an answer.
/// </summary>
internal static class TsqlSessionPreamble
{
    /// <summary>The outcome of reading a preamble statement.</summary>
    /// <param name="Handled">Whether the statement is a preamble statement (the caller must not fall through).</param>
    /// <param name="Refusal">The message to throw, or <see langword="null"/> when the statement is accepted.</param>
    /// <param name="IdentityInsert">The <c>SET IDENTITY_INSERT &lt;table&gt; ON|OFF</c> the statement asks for, when it is one.</param>
    internal readonly record struct Outcome(bool Handled, string? Refusal, (string Table, bool On)? IdentityInsert = null);

    /// <summary>
    /// Options accepted as a no-op in both spellings: <c>NOCOUNT</c> (the ADO provider returns row counts; there is no
    /// TDS DONE message to suppress) and <c>XACT_ABORT</c> (a statement error already aborts the batch here).
    /// </summary>
    private static readonly HashSet<string> AcceptBoth = new(StringComparer.OrdinalIgnoreCase) { "NOCOUNT", "XACT_ABORT" };

    /// <summary>Options accepted as a no-op when <c>ON</c> and refused when <c>OFF</c>.</summary>
    private static readonly HashSet<string> AcceptOnOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        // `= NULL` never matches here (ANSI), and `"x"` is an identifier here — the OFF spellings describe behaviour
        // the engine cannot switch to.
        "ANSI_NULLS", "QUOTED_IDENTIFIER",

        // The engine always behaves as ON for these five: padding, warnings, arithmetic aborts, NULL concatenation
        // and numeric rounding errors. An OFF that changes results is refused rather than silently ignored.
        "ANSI_PADDING", "ANSI_WARNINGS", "ARITHABORT", "CONCAT_NULL_YIELDS_NULL", "NUMERIC_ROUNDABORT",
    };

    private const string Profile = "T-SQL profile";

    /// <summary>Reads a preamble statement: <c>SET &lt;option&gt; ON|OFF</c>, <c>SET STATISTICS IO|TIME ON|OFF</c>,
    /// <c>SET DATEFORMAT …</c> or <c>USE &lt;database&gt;</c>.</summary>
    /// <param name="sql">The statement text (trimmed, without its terminator).</param>
    /// <param name="currentDatabase">The database <c>DB_NAME()</c> reports, for <c>USE</c>.</param>
    /// <returns>The outcome; <see cref="Outcome.Handled"/> is <see langword="false"/> for anything else, so
    /// <c>SET @var = …</c>, <c>SET TRANSACTION ISOLATION LEVEL …</c> and every other statement keep their own path.</returns>
    internal static Outcome Decide(string sql, string currentDatabase)
    {
        var tokens = Tokenize(sql);
        if (tokens.Count == 0)
        {
            return new Outcome(false, null);
        }

        if (tokens[0].Equals("USE", StringComparison.OrdinalIgnoreCase))
        {
            return DecideUse(tokens, currentDatabase);
        }

        return tokens[0].Equals("SET", StringComparison.OrdinalIgnoreCase)
            ? DecideSet(tokens)
            : new Outcome(false, null);
    }

    private static Outcome DecideUse(List<string> tokens, string currentDatabase)
    {
        if (tokens.Count < 2)
        {
            return new Outcome(true, "Invalid T-SQL USE statement: a database name is required.");
        }

        string name = tokens[1];

        // SQL Server's message for a database it does not have (Msg 911) — confirmed against a live server in T017.
        return name.Equals(currentDatabase, StringComparison.OrdinalIgnoreCase)
            ? new Outcome(true, null)
            : new Outcome(true, $"Database '{name}' does not exist. Make sure that the name is entered correctly.");
    }

    private static Outcome DecideSet(List<string> tokens)
    {
        if (tokens.Count < 2)
        {
            return new Outcome(false, null);
        }

        string option = tokens[1].ToUpperInvariant();
        if (option == "TRANSACTION")
        {
            return new Outcome(false, null); // SET TRANSACTION ISOLATION LEVEL … stays with the ANSI path
        }

        if (option == "IDENTITY_INSERT")
        {
            return DecideIdentityInsert(tokens);
        }

        if (option == "STATISTICS")
        {
            bool known = tokens.Count >= 4
                && (tokens[2].Equals("IO", StringComparison.OrdinalIgnoreCase) || tokens[2].Equals("TIME", StringComparison.OrdinalIgnoreCase))
                && TryReadOnOff(tokens[3], out _);
            return known
                ? new Outcome(true, null)
                : new Outcome(true, $"SET {string.Join(' ', tokens.GetRange(1, tokens.Count - 1))} is not accepted in the {Profile}.");
        }

        if (option == "DATEFORMAT")
        {
            string format = tokens.Count > 2 ? tokens[2] : string.Empty;
            return format.Equals("ymd", StringComparison.OrdinalIgnoreCase)
                ? new Outcome(true, null)
                : new Outcome(true,
                    $"SET DATEFORMAT {format} is not accepted in the {Profile}: dates are converted as ISO yyyy-mm-dd " +
                    "(SET DATEFORMAT ymd).");
        }

        if (!TryReadOnOff(tokens.Count > 2 ? tokens[2] : string.Empty, out bool on))
        {
            return new Outcome(true, $"SET {tokens[1]} is not an option this engine models; it is refused in the {Profile}.");
        }

        if (AcceptBoth.Contains(option))
        {
            return new Outcome(true, null);
        }

        if (AcceptOnOnly.Contains(option))
        {
            return on
                ? new Outcome(true, null)
                : new Outcome(true, $"SET {option} OFF is not accepted in the {Profile}: the engine always behaves as {option} ON.");
        }

        return new Outcome(true, $"SET {tokens[1]} is not an option this engine models; it is refused in the {Profile}.");
    }

    /// <summary>
    /// Reads <c>SET IDENTITY_INSERT &lt;table&gt; ON|OFF</c> (issue #940): the table name may be bracketed, quoted or
    /// schema-qualified (<c>[dbo].[Statuses]</c>), so everything between the option and the final <c>ON</c>/<c>OFF</c>
    /// token is the name. The caller validates the table and keeps the per-session state.
    /// </summary>
    private static Outcome DecideIdentityInsert(List<string> tokens)
    {
        const string invalid = "Invalid SET IDENTITY_INSERT statement: SET IDENTITY_INSERT <table> ON|OFF.";
        if (tokens.Count < 4 || !TryReadOnOff(tokens[^1], out bool on))
        {
            return new Outcome(true, invalid);
        }

        string table = string.Join(string.Empty, tokens.GetRange(2, tokens.Count - 3));
        return table.Length == 0 ? new Outcome(true, invalid) : new Outcome(true, null, (table, on));
    }

    private static bool TryReadOnOff(string token, out bool on)
    {
        if (token.Equals("ON", StringComparison.OrdinalIgnoreCase))
        {
            on = true;
            return true;
        }

        on = false;
        return token.Equals("OFF", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Splits the statement into tokens; a quoted or bracketed identifier is one token, unquoted.</summary>
    /// <param name="sql">The statement text.</param>
    /// <returns>The tokens in order.</returns>
    private static List<string> Tokenize(string sql)
    {
        List<string> tokens = [];
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c is '[' or '"' or '\'' or '`')
            {
                char close = c == '[' ? ']' : c;
                int end = sql.IndexOf(close, i + 1);
                if (end < 0)
                {
                    end = sql.Length;
                }

                tokens.Add(sql[(i + 1)..end]);
                i = end + 1;
                continue;
            }

            int start = i;
            while (i < sql.Length && !char.IsWhiteSpace(sql[i]) && sql[i] is not ('[' or '"' or '\'' or '`'))
            {
                i++;
            }

            tokens.Add(sql[start..i]);
        }

        return tokens;
    }
}
