// <copyright file="TsqlQuerySyntax.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Linq;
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
    /// Rewrites every <c>SELECT … TOP</c> clause in the statement — at any nesting depth, never inside a string
    /// literal or a bracketed name — into the engine's paging clause placed at the end of that SELECT's own scope:
    /// <c>TOP n</c> → <c>LIMIT n</c>, <c>TOP n PERCENT</c> → <c>FETCH FIRST n PERCENT ROWS ONLY</c> and
    /// <c>TOP n WITH TIES</c> → <c>FETCH FIRST n ROWS WITH TIES</c>. A <c>TOP</c> in a subquery therefore lands on the
    /// subquery (<c>… IN (SELECT … LIMIT n)</c>), not on the outer statement, and a <c>TOP</c> on one arm of a set
    /// operation is wrapped in parentheses so the limit stays on that arm.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns>The statement rewritten.</returns>
    /// <exception cref="InvalidOperationException">A <c>TOP n WITH TIES</c> with no <c>ORDER BY</c> in its scope.</exception>
    internal static string RewriteTop(string sql)
    {
        if (sql.IndexOf("TOP", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return sql;
        }

        var edits = new List<(int Start, int Length, string Replacement)>();
        for (int i = 0; i < sql.Length;)
        {
            char c = sql[i];
            if (c is '\'' or '"')
            {
                int close = SqlLiteralScanner.FindClosingQuote(sql.AsSpan(), i, out _);
                i = close < 0 ? sql.Length : close + 1;
                continue;
            }

            if (c == '[')
            {
                int close = sql.IndexOf(']', i + 1);
                i = close < 0 ? sql.Length : close + 1;
                continue;
            }

            if (IsKeywordAt(sql, i, "SELECT")
                && TryReadTopAfterSelect(sql, i, out int topStart, out int topEnd, out string paging, out int scopeEnd))
            {
                bool wrap = scopeEnd < sql.Length && sql[scopeEnd] != ')' && sql[scopeEnd] != ';';
                int removeEnd = SkipWhitespace(sql, topEnd);
                edits.Add((topStart, removeEnd - topStart, string.Empty));
                edits.Add((scopeEnd, 0, " " + paging + (wrap ? ") " : string.Empty)));
                if (wrap)
                {
                    edits.Add((i, 0, "("));
                }
            }

            i++;
        }

        return ApplyEdits(sql, edits);
    }

    /// <summary>
    /// The index where the query expression that starts at <paramref name="selectStart"/> ends: the <c>)</c> that
    /// closes its parentheses, a <c>;</c>, a set operator (<c>UNION</c>/<c>INTERSECT</c>/<c>EXCEPT</c>) at the same
    /// depth, or the end of the statement.
    /// </summary>
    private static int SelectScopeEnd(string sql, int selectStart)
    {
        int depth = 0;
        for (int i = selectStart; i < sql.Length;)
        {
            char c = sql[i];
            if (c is '\'' or '"')
            {
                int close = SqlLiteralScanner.FindClosingQuote(sql.AsSpan(), i, out _);
                if (close < 0)
                {
                    return sql.Length;
                }

                i = close + 1;
                continue;
            }

            if (c == '[')
            {
                int close = sql.IndexOf(']', i + 1);
                if (close < 0)
                {
                    return sql.Length;
                }

                i = close + 1;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                if (depth == 0)
                {
                    return i;
                }

                depth--;
            }
            else if (depth == 0
                && (c == ';' || IsKeywordAt(sql, i, "UNION") || IsKeywordAt(sql, i, "INTERSECT") || IsKeywordAt(sql, i, "EXCEPT")))
            {
                return i;
            }

            i++;
        }

        return sql.Length;
    }

    /// <summary>Applies the edits from the end so earlier offsets stay valid (insertions at one offset keep their order).</summary>
    private static string ApplyEdits(string sql, List<(int Start, int Length, string Replacement)> edits)
    {
        if (edits.Count == 0)
        {
            return sql;
        }

        var builder = new StringBuilder(sql);
        foreach (var edit in edits.OrderByDescending(static e => e.Start))
        {
            builder.Remove(edit.Start, edit.Length);
            builder.Insert(edit.Start, edit.Replacement);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Reads <c>[DISTINCT|ALL] TOP ( n ) [PERCENT] [WITH TIES]</c> after the <c>SELECT</c> at
    /// <paramref name="selectStart"/> and returns the paging clause that replaces it, with the end of that SELECT's
    /// scope. False when the SELECT carries no TOP.
    /// </summary>
    private static bool TryReadTopAfterSelect(
        string sql, int selectStart, out int topStart, out int topEnd, out string paging, out int scopeEnd)
    {
        topStart = 0;
        topEnd = 0;
        paging = string.Empty;
        scopeEnd = selectStart;

        int at = SkipWhitespace(sql, selectStart + "SELECT".Length);
        if (IsKeywordAt(sql, at, "DISTINCT") || IsKeywordAt(sql, at, "ALL"))
        {
            at = SkipWhitespace(sql, at + (IsKeywordAt(sql, at, "DISTINCT") ? "DISTINCT".Length : "ALL".Length));
        }

        topStart = at;
        if (!TryReadTopClause(sql, at, out int afterTop, out int count))
        {
            return false;
        }

        bool percent = IsKeywordAt(sql, SkipWhitespace(sql, afterTop), "PERCENT");
        if (percent)
        {
            afterTop = SkipWhitespace(sql, afterTop) + "PERCENT".Length;
        }

        bool ties = false;
        int withAt = SkipWhitespace(sql, afterTop);
        if (IsKeywordAt(sql, withAt, "WITH"))
        {
            int tiesAt = SkipWhitespace(sql, withAt + "WITH".Length);
            if (IsKeywordAt(sql, tiesAt, "TIES"))
            {
                ties = true;
                afterTop = tiesAt + "TIES".Length;
            }
        }

        topEnd = afterTop;
        scopeEnd = SelectScopeEnd(sql, selectStart);
        if (ties && !HasTopLevelOrderBy(sql[topEnd..scopeEnd]))
        {
            // SQL Server's own refusal: WITH TIES needs the ordering that defines the tie.
            throw new InvalidOperationException(
                "A TOP N WITH TIES clause is not allowed without a corresponding ORDER BY clause.");
        }

        paging = percent
            ? $"FETCH FIRST {count} PERCENT ROWS " + (ties ? "WITH TIES" : "ONLY")
            : ties ? $"FETCH FIRST {count} ROWS WITH TIES" : $"LIMIT {count}";
        return true;
    }

    /// <summary>
    /// Rewrites T-SQL's row-limited DML into the engine's spelling: <c>UPDATE TOP (n) t SET …</c> →
    /// <c>UPDATE t SET … LIMIT n</c> and <c>DELETE TOP (n) FROM t …</c> → <c>DELETE FROM t … LIMIT n</c> (a
    /// <c>DELETE TOP (n) t …</c> without <c>FROM</c> gains it). Only the statement's own opening verb is read, so a
    /// <c>TOP</c> in a subquery or in a select list is untouched, and a <c>TOP n PERCENT</c> on DML is left for the
    /// parser to refuse rather than being rewritten into an absolute count.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns>The statement rewritten.</returns>
    internal static string RewriteTopOnDml(string sql)
    {
        int start = SkipWhitespace(sql, 0);
        if (IsKeywordAt(sql, start, "UPDATE"))
        {
            if (TryReadTopClause(sql, start + "UPDATE".Length, out int afterTop, out int count))
            {
                return WithTrailingLimit(sql[..start] + "UPDATE " + sql[afterTop..].TrimStart(), count);
            }
        }
        else if (IsKeywordAt(sql, start, "DELETE"))
        {
            if (TryReadTopClause(sql, start + "DELETE".Length, out int afterTop, out int count))
            {
                string rest = sql[afterTop..].TrimStart();
                return WithTrailingLimit(
                    sql[..start] + "DELETE " + (IsKeywordAt(rest, 0, "FROM") ? rest : "FROM " + rest), count);
            }
        }

        return sql;
    }

    /// <summary>Appends <c>LIMIT &lt;n&gt;</c> to the statement, keeping a trailing semicolon last.</summary>
    private static string WithTrailingLimit(string statement, int count)
    {
        string trimmed = statement.TrimEnd();
        bool semicolon = trimmed.EndsWith(';');
        if (semicolon)
        {
            trimmed = trimmed[..^1].TrimEnd();
        }

        return trimmed + " LIMIT " + count.ToString(System.Globalization.CultureInfo.InvariantCulture) + (semicolon ? ";" : string.Empty);
    }

    /// <summary>Reads <c>TOP ( n )</c> or <c>TOP n</c> at <paramref name="index"/>; false when there is none.</summary>
    private static bool TryReadTopClause(string sql, int index, out int afterTop, out int count)
    {
        afterTop = index;
        count = 0;
        int at = SkipWhitespace(sql, index);
        if (!IsKeywordAt(sql, at, "TOP"))
        {
            return false;
        }

        at = SkipWhitespace(sql, at + "TOP".Length);
        bool parenthesised = at < sql.Length && sql[at] == '(';
        if (parenthesised)
        {
            at = SkipWhitespace(sql, at + 1);
        }

        int digits = at;
        while (at < sql.Length && char.IsAsciiDigit(sql[at]))
        {
            at++;
        }

        if (at == digits || !int.TryParse(sql.AsSpan(digits, at - digits), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out count))
        {
            return false;
        }

        if (parenthesised)
        {
            at = SkipWhitespace(sql, at);
            if (at >= sql.Length || sql[at] != ')')
            {
                return false;
            }

            at++;
        }

        afterTop = at;
        return true;
    }

    /// <summary>
    /// Rewrites T-SQL's <c>CROSS APPLY</c> and <c>OUTER APPLY</c> into the engine's lateral joins:
    /// <c>CROSS JOIN LATERAL ( … ) x</c> and <c>LEFT JOIN LATERAL ( … ) x ON 1 = 1</c>, which the SELECT executor
    /// already evaluates per outer row (the OUTER form keeps an unmatched left row with NULLs). Only an applied
    /// subquery (<c>APPLY ( … )</c>) is rewritten — APPLY over a table-valued function or a bare table has no lateral
    /// equivalent here and is left for the parser to refuse. Quoted regions and bracketed names are copied verbatim.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns>The statement rewritten.</returns>
    internal static string RewriteApply(string sql)
    {
        if (sql.IndexOf("APPLY", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return sql;
        }

        var builder = new StringBuilder(sql.Length + 16);
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"')
            {
                int close = SqlLiteralScanner.FindClosingQuote(sql.AsSpan(), i, out _);
                int end = close < 0 ? sql.Length : close + 1;
                builder.Append(sql, i, end - i);
                i = end;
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

            if (IsKeywordAt(sql, i, "CROSS")
                && NextIsApply(sql, i + "CROSS".Length, out int afterCrossApply)
                && AppliedSourceEnd(sql, afterCrossApply) > 0)
            {
                builder.Append("CROSS JOIN LATERAL");
                i = afterCrossApply;
                continue;
            }

            if (IsKeywordAt(sql, i, "OUTER")
                && NextIsApply(sql, i + "OUTER".Length, out int afterOuterApply)
                && AppliedSourceEnd(sql, afterOuterApply) is int sourceEnd and > 0)
            {
                builder.Append("LEFT JOIN LATERAL");
                builder.Append(sql, afterOuterApply, sourceEnd - afterOuterApply);
                builder.Append(" ON 1 = 1");
                i = sourceEnd;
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

    /// <summary>
    /// Whether the statement carries a top-level <c>ORDER BY</c> — the clause SQL Server requires before
    /// <c>TOP n WITH TIES</c> may be used. An <c>ORDER BY</c> inside a subquery, a literal or a bracketed name is not
    /// the statement's own.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns><see langword="true"/> when a top-level <c>ORDER BY</c> is present.</returns>
    internal static bool HasTopLevelOrderBy(string sql)
    {
        int depth = 0;
        for (int i = 0; i < sql.Length;)
        {
            char c = sql[i];
            if (c is '\'' or '"')
            {
                int close = SqlLiteralScanner.FindClosingQuote(sql.AsSpan(), i, out _);
                if (close < 0)
                {
                    return false;
                }

                i = close + 1;
                continue;
            }

            if (c == '[')
            {
                int close = sql.IndexOf(']', i + 1);
                if (close < 0)
                {
                    return false;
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

            if (depth == 0 && IsKeywordAt(sql, i, "ORDER"))
            {
                int next = SkipWhitespace(sql, i + "ORDER".Length);
                if (IsKeywordAt(sql, next, "BY"))
                {
                    return true;
                }
            }

            i++;
        }

        return false;
    }

    /// <summary>Whether the keyword <c>APPLY</c> follows <paramref name="index"/> (after whitespace).</summary>
    private static bool NextIsApply(string sql, int index, out int afterApply)
    {
        afterApply = SkipWhitespace(sql, index);
        if (!IsKeywordAt(sql, afterApply, "APPLY"))
        {
            return false;
        }

        afterApply += "APPLY".Length;
        return true;
    }

    /// <summary>
    /// The index just past the applied table expression — an applied subquery with its optional alias and optional
    /// column list (<c>(SELECT …) x</c>, <c>(SELECT …) AS x(a, b)</c>) — or -1 when APPLY is not applied to a
    /// subquery.
    /// </summary>
    private static int AppliedSourceEnd(string sql, int afterApply)
    {
        int open = SkipWhitespace(sql, afterApply);
        if (open >= sql.Length || sql[open] != '(')
        {
            return -1;
        }

        int close = FindMatchingParen(sql, open);
        if (close < 0)
        {
            return -1;
        }

        int end = close + 1;
        int aliasStart = SkipWhitespace(sql, end);
        if (IsKeywordAt(sql, aliasStart, "AS"))
        {
            aliasStart = SkipWhitespace(sql, aliasStart + "AS".Length);
        }

        int aliasEnd = ReadNameEnd(sql, aliasStart);
        if (aliasEnd <= aliasStart)
        {
            return end;
        }

        end = aliasEnd;
        int columns = SkipWhitespace(sql, end);
        if (columns < sql.Length && sql[columns] == '(')
        {
            int columnsClose = FindMatchingParen(sql, columns);
            if (columnsClose > 0)
            {
                end = columnsClose + 1;
            }
        }

        return end;
    }

    /// <summary>The closing parenthesis that matches <paramref name="open"/>, honouring literals and nested pairs.</summary>
    private static int FindMatchingParen(string sql, int open)
    {
        int depth = 0;
        for (int i = open; i < sql.Length;)
        {
            char c = sql[i];
            if (c is '\'' or '"')
            {
                int close = SqlLiteralScanner.FindClosingQuote(sql.AsSpan(), i, out _);
                if (close < 0)
                {
                    return -1;
                }

                i = close + 1;
                continue;
            }

            if (c == '[')
            {
                int close = sql.IndexOf(']', i + 1);
                if (close < 0)
                {
                    return -1;
                }

                i = close + 1;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }

            i++;
        }

        return -1;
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
