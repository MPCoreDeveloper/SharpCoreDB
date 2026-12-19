// <copyright file="SqlInTableRewriter.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Text;

/// <summary>
/// Writes SQLite's <c>x IN name</c>, where <c>name</c> is a table or a common table expression, as
/// <c>x IN (SELECT * FROM name)</c>, the form every path of the engine reads.
/// <para>
/// The bare form was read differently by each path: the parser refused it, a directory-storage WHERE matched every row,
/// so <c>WITH c AS (…) DELETE FROM t WHERE a IN c</c> deleted the whole table, and single-file storage reported the
/// predicate as unsupported.
/// </para>
/// </summary>
internal static class SqlInTableRewriter
{
    /// <summary>
    /// Returns <paramref name="sql"/> with every <c>IN name</c> outside literals written as <c>IN (SELECT * FROM name)</c>,
    /// or the same instance when it holds none. Only a query or a DML statement is rewritten.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns>The rewritten statement, or <paramref name="sql"/> itself.</returns>
    internal static string Rewrite(string sql)
    {
        if (!sql.Contains(" IN ", StringComparison.OrdinalIgnoreCase) || !StartsWithQueryOrDml(sql))
        {
            return sql;
        }

        StringBuilder? builder = null;
        int copied = 0;
        int i = 0;
        Stack<bool>? positionCalls = null;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                int end = SqlParser.QuotedEnd(sql, i);
                if (end < 0)
                {
                    break;
                }

                i = end;
                continue;
            }

            if (c == '(')
            {
                positionCalls ??= new Stack<bool>();
                positionCalls.Push(IsPositionCall(sql, i));
                i++;
                continue;
            }

            if (c == ')')
            {
                if (positionCalls is { Count: > 0 })
                {
                    positionCalls.Pop();
                }

                i++;
                continue;
            }

            if (!IsInKeyword(sql, i))
            {
                i++;
                continue;
            }

            // ANSI SQL POSITION(needle IN haystack): the IN belongs to the function's syntax, not an IN-table
            // predicate — rewriting it to IN (SELECT * FROM haystack) turned the haystack into a table name.
            if (positionCalls is { Count: > 0 } && positionCalls.Peek())
            {
                i += 2;
                continue;
            }

            int nameStart = SkipWhitespace(sql, i + 2);
            int nameEnd = ReadName(sql, nameStart);
            if (nameEnd > nameStart && !IsKeyword(sql.AsSpan(nameStart, nameEnd - nameStart)))
            {
                builder ??= new StringBuilder(sql.Length + 32);
                builder.Append(sql, copied, nameStart - copied)
                    .Append("(SELECT * FROM ")
                    .Append(sql, nameStart, nameEnd - nameStart)
                    .Append(')');
                copied = nameEnd;
            }

            i = Math.Max(nameEnd, i + 2);
        }

        return builder is null ? sql : builder.Append(sql, copied, sql.Length - copied).ToString();
    }

    private static bool StartsWithQueryOrDml(string sql)
    {
        var text = sql.AsSpan().TrimStart();
        foreach (var word in (ReadOnlySpan<string>)["SELECT", "WITH", "DELETE", "UPDATE", "INSERT", "REPLACE"])
        {
            if (text.StartsWith(word, StringComparison.OrdinalIgnoreCase)
                && (text.Length == word.Length || !IsWordChar(text[word.Length])))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether the parenthesis at <paramref name="openParen"/> opens a <c>POSITION(…)</c> call.</summary>
    private static bool IsPositionCall(string sql, int openParen)
    {
        int i = openParen - 1;
        while (i >= 0 && char.IsWhiteSpace(sql[i]))
        {
            i--;
        }

        int end = i + 1;
        while (i >= 0 && IsWordChar(sql[i]))
        {
            i--;
        }

        return end - (i + 1) == "POSITION".Length &&
               sql.AsSpan(i + 1, end - i - 1).Equals("POSITION", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether the word <c>IN</c> starts at <paramref name="i"/>, with whitespace on both sides.</summary>
    private static bool IsInKeyword(string sql, int i) =>
        i > 0 && char.IsWhiteSpace(sql[i - 1]) &&
        i + 2 < sql.Length && char.IsWhiteSpace(sql[i + 2]) &&
        (sql[i] is 'I' or 'i') && (sql[i + 1] is 'N' or 'n');

    private static int SkipWhitespace(string sql, int i)
    {
        while (i < sql.Length && char.IsWhiteSpace(sql[i]))
        {
            i++;
        }

        return i;
    }

    /// <summary>
    /// Reads a table name at <paramref name="start"/>: a word or a quoted identifier, optionally qualified
    /// (<c>main.t</c>). Returns <paramref name="start"/> when none begins there.
    /// </summary>
    private static int ReadName(string sql, int start)
    {
        int i = ReadPart(sql, start);
        while (i > start && i + 1 < sql.Length && sql[i] == '.')
        {
            int next = ReadPart(sql, i + 1);
            if (next == i + 1)
            {
                return start;
            }

            i = next;
        }

        return i;
    }

    private static int ReadPart(string sql, int start)
    {
        if (start >= sql.Length)
        {
            return start;
        }

        char c = sql[start];
        if (c is '"' or '`' or '[')
        {
            int end = SqlParser.QuotedEnd(sql, start);
            return end < 0 ? start : end;
        }

        if (!char.IsLetter(c) && c != '_')
        {
            return start;
        }

        int i = start + 1;
        while (i < sql.Length && IsWordChar(sql[i]))
        {
            i++;
        }

        return i;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>Words that cannot name a table after IN: they start or continue an expression.</summary>
    private static bool IsKeyword(ReadOnlySpan<char> word) =>
        word.Equals("SELECT", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("VALUES", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("WITH", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("NULL", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("NOT", StringComparison.OrdinalIgnoreCase);
}
