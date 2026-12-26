// <copyright file="SqlTextScan.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;

/// <summary>
/// The one place the T-SQL text rewriters read a statement with: skipping whitespace, stepping over a quoted literal
/// or a quoted/bracketed name, finding a parenthesis pair, and matching a keyword as a whole word. Every rewriter
/// (<see cref="TsqlQuerySyntax"/>, <see cref="TsqlTableHints"/>, <see cref="TsqlSessionPreamble"/>) uses these so the
/// three cannot disagree about where a literal ends or what counts as a word boundary.
/// </summary>
internal static class SqlTextScan
{
    /// <summary>The index of the first non-whitespace character at or after <paramref name="index"/>.</summary>
    /// <param name="text">The statement text.</param>
    /// <param name="index">Where to start.</param>
    /// <returns>The index, or <c>text.Length</c> when only whitespace follows.</returns>
    internal static int SkipWhitespace(string text, int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }

        return index;
    }

    /// <summary>Whether <paramref name="c"/> continues a bare word (a keyword's boundary is anything else).</summary>
    /// <param name="c">The character.</param>
    /// <returns><see langword="true"/> for a letter, digit or underscore.</returns>
    internal static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>
    /// Whether <paramref name="c"/> continues an identifier or qualified name — a word character or one of the
    /// quoting and qualification characters (<c>$ @ # . " ` [ ]</c>).
    /// </summary>
    /// <param name="c">The character.</param>
    /// <returns><see langword="true"/> when the character is part of a name.</returns>
    internal static bool IsNameChar(char c) =>
        IsWordChar(c) || c is '$' or '@' or '#' or '.' or '"' or '`' or '[' or ']';

    /// <summary>Whether <paramref name="keyword"/> stands at <paramref name="index"/> as a whole word.</summary>
    /// <param name="text">The statement text.</param>
    /// <param name="index">Where to look.</param>
    /// <param name="keyword">The keyword, in any case.</param>
    /// <returns><see langword="true"/> when the keyword matches with word boundaries on both sides.</returns>
    internal static bool IsKeywordAt(string text, int index, string keyword) =>
        index >= 0
        && index + keyword.Length <= text.Length
        && text.AsSpan(index, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase)
        && (index == 0 || !IsWordChar(text[index - 1]))
        && (index + keyword.Length == text.Length || !IsWordChar(text[index + keyword.Length]));

    /// <summary>
    /// Steps over a quoted literal (<c>'…'</c>), a double-quoted or backtick-quoted name, or a bracketed name
    /// (<c>[…]</c>) that starts at <paramref name="index"/>.
    /// </summary>
    /// <param name="text">The statement text.</param>
    /// <param name="index">Where to look.</param>
    /// <param name="next">The index just past the literal or name; <c>text.Length</c> when it is unterminated.</param>
    /// <returns><see langword="false"/> when no quoted region starts at <paramref name="index"/>.</returns>
    internal static bool TrySkipQuoted(string text, int index, out int next)
    {
        char c = text[index];
        if (c is '\'' or '"' or '`')
        {
            int close = SqlLiteralScanner.FindClosingQuote(text.AsSpan(), index, out _);
            next = close < 0 ? text.Length : close + 1;
            return true;
        }

        if (c == '[')
        {
            int close = text.IndexOf(']', index + 1);
            next = close < 0 ? text.Length : close + 1;
            return true;
        }

        next = index;
        return false;
    }

    /// <summary>
    /// The closing parenthesis that matches <paramref name="open"/>, honouring literals, quoted names and nesting.
    /// </summary>
    /// <param name="text">The statement text.</param>
    /// <param name="open">The index of the opening parenthesis.</param>
    /// <returns>The index of the matching <c>)</c>; -1 when there is none or a literal is unterminated.</returns>
    internal static int FindMatchingParen(string text, int open)
    {
        int depth = 0;
        for (int i = open; i < text.Length;)
        {
            if (TrySkipQuoted(text, i, out int next))
            {
                if (next <= i)
                {
                    return -1;
                }

                i = next;
                continue;
            }

            if (text[i] == '(')
            {
                depth++;
            }
            else if (text[i] == ')')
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
}
