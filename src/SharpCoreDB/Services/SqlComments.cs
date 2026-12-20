// <copyright file="SqlComments.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using System.Text;

/// <summary>
/// Removes SQL comments from a statement, the way SQLite reads them: a <c>-- …</c> comment runs to the end of its
/// line, a <c>/* … */</c> comment to its closer or to the end of the text, and either one is whitespace.
/// </summary>
/// <remarks>
/// The statement readers take a statement apart word by word and never knew about comments, so a trailing
/// <c>-- note</c> was read as part of the WHERE clause ("no such column: note"), <c>a /* c */ = 1</c> matched every
/// row, a leading comment was an "Unsupported SQL statement" and <c>SET b = 'z' /* c */</c> stored the comment text.
/// Each comment becomes one space before any reader sees the statement. Quoted text is copied unchanged: a
/// <c>--</c> or <c>/*</c> inside a string literal or a quoted name (<c>'…'</c>, <c>"…"</c>, <c>`…`</c>,
/// <c>[…]</c>) is data, not a comment.
/// </remarks>
internal static class SqlComments
{
    /// <summary>
    /// Returns <paramref name="sql"/> with every comment replaced by one space and the ends trimmed; the same
    /// instance when it holds no comment marker.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns>The statement without comments.</returns>
    internal static string Strip(string sql)
    {
        if (string.IsNullOrEmpty(sql)
            || (!sql.Contains("--", StringComparison.Ordinal) && !sql.Contains("/*", StringComparison.Ordinal)))
        {
            return sql;
        }

        var text = new StringBuilder(sql.Length);
        bool removed = false;
        int i = 0;
        while (i < sql.Length)
        {
            int next = SkipQuoted(sql, i);
            if (next > i)
            {
                text.Append(sql, i, next - i);
                i = next;
                continue;
            }

            next = SkipComment(sql, i);
            if (next > i)
            {
                text.Append(' ');
                removed = true;
                i = next;
                continue;
            }

            text.Append(sql[i]);
            i++;
        }

        return removed ? text.ToString().Trim() : sql;
    }

    /// <summary>
    /// The index after the quoted text that opens at <paramref name="i"/>, or <paramref name="i"/> when none does. A
    /// quote that is never closed runs to the end of the text.
    /// </summary>
    private static int SkipQuoted(string sql, int i)
    {
        char c = sql[i];
        if (c is '\'' or '"' or '`')
        {
            int closing = SqlLiteralScanner.FindClosingQuote(sql, i, out _);
            return closing < 0 ? sql.Length : closing + 1;
        }

        if (c == '[')
        {
            int closing = sql.IndexOf(']', i + 1);
            return closing < 0 ? sql.Length : closing + 1;
        }

        return i;
    }

    /// <summary>
    /// The index after the comment that opens at <paramref name="i"/>, or <paramref name="i"/> when none does. A line
    /// comment stops before its line break, so the break still separates the words around it.
    /// </summary>
    private static int SkipComment(string sql, int i)
    {
        if (i + 1 >= sql.Length)
        {
            return i;
        }

        if (sql[i] == '-' && sql[i + 1] == '-')
        {
            int end = sql.IndexOfAny(LineBreaks, i + 2);
            return end < 0 ? sql.Length : end;
        }

        if (sql[i] == '/' && sql[i + 1] == '*')
        {
            int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
            return end < 0 ? sql.Length : end + 2;
        }

        return i;
    }

    private static readonly char[] LineBreaks = ['\n', '\r'];
}
