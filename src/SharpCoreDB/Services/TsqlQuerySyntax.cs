// <copyright file="TsqlQuerySyntax.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Text;

/// <summary>
/// Issue #941 (spec 013 FR-9): the T-SQL query spellings the engine can answer as a quote-aware rewrite of the
/// statement text — <c>N'…'</c> literals and <c>SELECT … INTO &lt;table&gt;</c>. Both walk the statement rather than
/// run a regular expression over it, so an <c>N'</c> or an <c>INTO</c> inside a string literal, a bracketed name or a
/// nested query is left alone, and both are idempotent (a second pass finds nothing to rewrite).
/// </summary>
internal static class TsqlQuerySyntax
{
    /// <summary>SQL Server's refusal for a local temporary table, which this engine has no equivalent for.</summary>
    /// <param name="name">The temporary table name as written, <c>#stage</c>.</param>
    /// <returns>The refusal message.</returns>
    internal static string TempTableRefusal(string name) =>
        $"SELECT ... INTO {name}: local temporary tables are not supported under the T-SQL profile — the name '{name}' is a session-scoped temporary table in SQL Server.";

    /// <summary>
    /// Drops the <c>N</c> prefix of a T-SQL Unicode string literal: SQL Server's <c>N'abc'</c> is a string literal and
    /// the engine's text type is the same, so <c>N'abc'</c> and <c>'abc'</c> mean one value. Every quoted region is
    /// copied verbatim, so an <c>N</c> just before a quote inside a literal and a bracketed name that starts with N
    /// are untouched.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns>The statement with the prefixes dropped.</returns>
    internal static string RewriteUnicodeLiterals(string sql)
    {
        if (sql.IndexOf("N'", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return sql;
        }

        var builder = new StringBuilder(sql.Length);
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"')
            {
                int close = SqlLiteralScanner.FindClosingQuote(sql.AsSpan(), i, out _);
                if (close < 0)
                {
                    builder.Append(sql, i, sql.Length - i);
                    break;
                }

                builder.Append(sql, i, close - i + 1);
                i = close + 1;
                continue;
            }

            if (c == '[')
            {
                int close = sql.IndexOf(']', i + 1);
                int end = close < 0 ? sql.Length : close + 1;
                builder.Append(sql, i, end - i);
                i = end;
                continue;
            }

            if (c is 'N' or 'n' && i + 1 < sql.Length && sql[i + 1] == '\'' && !IsIdentifierChar(Previous(sql, i)))
            {
                // The prefix is dropped; the literal that follows is copied by the loop.
                i++;
                continue;
            }

            builder.Append(c);
            i++;
        }

        return builder.ToString();
    }

    /// <summary>
    /// Rewrites <c>SELECT &lt;list&gt; INTO &lt;table&gt; &lt;rest&gt;</c> into the engine's
    /// <c>CREATE TABLE &lt;table&gt; AS SELECT &lt;list&gt; &lt;rest&gt;</c>. The <c>INTO</c> clause is looked for at
    /// the statement's own level only (not inside a literal, a name or a parenthesis), and an <c>INTO #name</c> is
    /// refused: the engine has no temporary tables.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns>The statement rewritten, or the input when it is not a <c>SELECT … INTO</c>.</returns>
    /// <exception cref="InvalidOperationException">The statement names a temporary table (<c>#name</c>).</exception>
    internal static string RewriteSelectInto(string sql)
    {
        int select = SkipWhitespace(sql, 0);
        if (!sql.AsSpan(select).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            || (select + 6 < sql.Length && IsIdentifierChar(sql[select + 6])))
        {
            return sql;
        }

        int intoStart = -1;
        int intoEnd = -1;
        int depth = 0;
        for (int i = select + 6; i < sql.Length;)
        {
            char c = sql[i];
            if (c is '\'' or '"')
            {
                int close = SqlLiteralScanner.FindClosingQuote(sql.AsSpan(), i, out _);
                if (close < 0)
                {
                    return sql;
                }

                i = close + 1;
                continue;
            }

            if (c == '[')
            {
                int close = sql.IndexOf(']', i + 1);
                if (close < 0)
                {
                    return sql;
                }

                i = close + 1;
                continue;
            }

            if (c is '(' or ')')
            {
                depth += c == '(' ? 1 : -1;
                i++;
                continue;
            }

            if (depth == 0 && IsKeywordAt(sql, i, "INTO"))
            {
                intoStart = i;
                intoEnd = i + 4;
                break;
            }

            i++;
        }

        if (intoStart < 0)
        {
            return sql;
        }

        int nameStart = SkipWhitespace(sql, intoEnd);
        int nameEnd = ReadNameEnd(sql, nameStart);
        if (nameEnd <= nameStart)
        {
            return sql;
        }

        string name = sql[nameStart..nameEnd];
        if (name.StartsWith('#'))
        {
            throw new InvalidOperationException(TempTableRefusal(name));
        }

        string head = sql[..intoStart].TrimEnd();
        string tail = sql[nameEnd..];
        return $"CREATE TABLE {name} AS {head}{tail}";
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' or '@' or '#';

    private static char Previous(string sql, int index) => index > 0 ? sql[index - 1] : ' ';

    private static int SkipWhitespace(string sql, int index)
    {
        while (index < sql.Length && char.IsWhiteSpace(sql[index]))
        {
            index++;
        }

        return index;
    }

    /// <summary>Whether <paramref name="keyword"/> stands at <paramref name="index"/> as a whole word.</summary>
    private static bool IsKeywordAt(string sql, int index, string keyword) =>
        index + keyword.Length <= sql.Length
        && sql.AsSpan(index, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase)
        && (index == 0 || !IsIdentifierChar(sql[index - 1]))
        && (index + keyword.Length == sql.Length || !IsIdentifierChar(sql[index + keyword.Length]));

    /// <summary>The index just past the table name that starts at <paramref name="start"/>.</summary>
    private static int ReadNameEnd(string sql, int start)
    {
        if (start >= sql.Length)
        {
            return start;
        }

        char first = sql[start];
        if (first == '[')
        {
            int close = sql.IndexOf(']', start + 1);
            return close < 0 ? start : ReadPartEnd(sql, close + 1);
        }

        if (first == '"')
        {
            int close = SqlLiteralScanner.FindClosingQuote(sql.AsSpan(), start, out _);
            return close < 0 ? start : ReadPartEnd(sql, close + 1);
        }

        int end = start;
        while (end < sql.Length && (IsIdentifierChar(sql[end]) || sql[end] == '.'))
        {
            end++;
        }

        return end;
    }

    /// <summary>Continues a schema-qualified name past a quoted part: <c>[dbo].[t]</c>, <c>"dbo"."t"</c>, <c>dbo.[t]</c>.</summary>
    private static int ReadPartEnd(string sql, int index)
    {
        while (index < sql.Length && sql[index] == '.')
        {
            int next = ReadNameEnd(sql, index + 1);
            if (next <= index + 1)
            {
                break;
            }

            index = next;
        }

        return index;
    }
}
