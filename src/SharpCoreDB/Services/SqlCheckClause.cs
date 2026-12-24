// <copyright file="SqlCheckClause.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

/// <summary>
/// Reads the expression of a column-level <c>CHECK</c> clause out of a column's DDL definition — one reader for both
/// storage layouts.
/// <para>
/// Directory storage walked the parentheses by hand while single-file storage used the regex
/// <c>CHECK\s*\((.+?)\)</c>, which stops at the <em>first</em> closing parenthesis: <c>CHECK (length(code) = 3)</c> was
/// stored as <c>length(code</c>, so the table rejected every row and the same DDL described two different tables. The
/// scan below is depth- and quote-aware, so a nested call and a <c>')'</c> inside a string literal both stay part of
/// the expression.
/// </para>
/// </summary>
internal static class SqlCheckClause
{
    private const string Keyword = "CHECK";

    /// <summary>
    /// Reads the parenthesized expression of the first <c>CHECK</c> clause in a definition.
    /// </summary>
    /// <param name="definition">A column definition, e.g. <c>code TEXT CHECK (length(code) = 3)</c>.</param>
    /// <returns>The expression between the parentheses, or <see langword="null"/> when the definition declares none.</returns>
    internal static string? TryRead(string definition)
    {
        if (string.IsNullOrWhiteSpace(definition))
        {
            return null;
        }

        var keywordIndex = FindKeyword(definition, Keyword);
        if (keywordIndex < 0)
        {
            return null;
        }

        var open = definition.IndexOf('(', keywordIndex + Keyword.Length);
        return open < 0 ? null : ReadBalanced(definition, open);
    }

    /// <summary>
    /// Finds the first occurrence of <paramref name="keyword"/> in a column definition that stands on its own — a
    /// column *named* <c>check_date</c> is not a CHECK clause, and <c>GENERATEDX</c> is not GENERATED.
    /// </summary>
    /// <param name="definition">The column definition.</param>
    /// <param name="keyword">The keyword to find.</param>
    /// <returns>The keyword's index, or <c>-1</c>.</returns>
    private static int FindKeyword(string definition, string keyword)
    {
        for (var index = definition.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
             index >= 0;
             index = definition.IndexOf(keyword, index + keyword.Length, StringComparison.OrdinalIgnoreCase))
        {
            if (index > 0 && (char.IsLetterOrDigit(definition[index - 1]) || definition[index - 1] == '_'))
            {
                continue;
            }

            int afterKeyword = index + keyword.Length;
            if (afterKeyword < definition.Length &&
                (char.IsLetterOrDigit(definition[afterKeyword]) || definition[afterKeyword] == '_'))
            {
                continue;
            }

            return index;
        }

        return -1;
    }

    /// <summary>
    /// Reads the parenthesized expression of a <c>GENERATED ALWAYS AS (…)</c> column clause — the computed-column
    /// expression of ANSI SQL (issue #789, item D2). <c>GENERATED … AS IDENTITY</c> has no parenthesis and answers
    /// <see langword="null"/>, so the identity spelling stays the generated-key mechanism.
    /// </summary>
    /// <param name="definition">A column definition, e.g. <c>b INTEGER GENERATED ALWAYS AS (a * 2) STORED</c>.</param>
    /// <returns>The expression between the parentheses, or <see langword="null"/> when the definition declares none.</returns>
    internal static string? TryReadGeneratedExpression(string definition)
    {
        var open = FindGeneratedExpressionOpen(definition);
        return open < 0 ? null : ReadBalanced(definition, open);
    }

    /// <summary>
    /// Reads the storage keyword written after a computed column's expression — <c>STORED</c> or <c>VIRTUAL</c> — so
    /// metadata and generated DDL can reproduce the clause exactly as declared (issue #874). Evaluation is the same for
    /// both keywords; the keyword is recorded, not interpreted.
    /// </summary>
    /// <param name="definition">A column definition, e.g. <c>b INTEGER GENERATED ALWAYS AS (a * 2) STORED</c>.</param>
    /// <returns><c>STORED</c>, <c>VIRTUAL</c>, or <see langword="null"/> when the column is not a computed column or
    /// declares no storage keyword.</returns>
    internal static string? TryReadGeneratedStorage(string definition)
    {
        var open = FindGeneratedExpressionOpen(definition);
        if (open < 0)
        {
            return null;
        }

        var close = FindBalancedClose(definition, open);
        if (close < 0)
        {
            return null;
        }

        var rest = definition.AsSpan(close + 1).TrimStart();
        if (StartsWithWord(rest, "STORED"))
        {
            return "STORED";
        }

        return StartsWithWord(rest, "VIRTUAL") ? "VIRTUAL" : null;
    }

    /// <summary>
    /// Finds the opening parenthesis of a computed column's expression: <c>GENERATED ALWAYS AS (</c> or SQLite's
    /// shorthand <c>AS (</c>. <c>GENERATED … AS IDENTITY</c> is not a computed column and answers <c>-1</c>.
    /// </summary>
    private static int FindGeneratedExpressionOpen(string definition)
    {
        if (string.IsNullOrWhiteSpace(definition))
        {
            return -1;
        }

        var generatedIndex = FindKeyword(definition, "GENERATED");
        if (generatedIndex < 0)
        {
            return FindShorthandExpressionOpen(definition);
        }

        var asIndex = definition.IndexOf("AS", generatedIndex + "GENERATED".Length, StringComparison.OrdinalIgnoreCase);
        if (asIndex < 0)
        {
            return -1;
        }

        if (asIndex > 0 && (char.IsLetterOrDigit(definition[asIndex - 1]) || definition[asIndex - 1] == '_'))
        {
            return -1;
        }

        var open = definition.IndexOf('(', asIndex + 2);
        if (open < 0)
        {
            return -1;
        }

        // Only whitespace may sit between AS and the parenthesis; `AS IDENTITY` (or anything else) is not a
        // computed-column expression.
        return definition[(asIndex + 2)..open].Trim().Length != 0 ? -1 : open;
    }

    /// <summary>
    /// The opening parenthesis of SQLite's shorthand computed column, <c>c INTEGER AS (expr)</c> without
    /// <c>GENERATED ALWAYS</c>, or <c>-1</c>.
    /// </summary>
    private static int FindShorthandExpressionOpen(string definition)
    {
        var shorthandAs = FindTopLevelAs(definition);
        if (shorthandAs < 0)
        {
            return -1;
        }

        int open = shorthandAs + "AS".Length;
        while (open < definition.Length && char.IsWhiteSpace(definition[open]))
        {
            open++;
        }

        return open < definition.Length && definition[open] == '(' ? open : -1;
    }

    private static bool StartsWithWord(ReadOnlySpan<char> text, string word) =>
        text.StartsWith(word, StringComparison.OrdinalIgnoreCase) &&
        (text.Length == word.Length || !(char.IsLetterOrDigit(text[word.Length]) || text[word.Length] == '_'));

    /// <summary>Finds a top-level <c>AS</c> keyword, skipping quoted text and parenthesized type arguments.</summary>
    private static int FindTopLevelAs(string definition)
    {
        int depth = 0;
        char quote = '\0';
        int i = 0;
        while (i < definition.Length)
        {
            char current = definition[i];
            if (quote != '\0')
            {
                if (current == quote)
                {
                    if (quote is '\'' or '"' && i + 1 < definition.Length && definition[i + 1] == quote)
                    {
                        i += 2;
                        continue;
                    }

                    quote = '\0';
                }

                i++;
                continue;
            }

            if (current is '\'' or '"' or '`')
            {
                quote = current;
                i++;
                continue;
            }

            if (current == '[')
            {
                quote = ']';
                i++;
                continue;
            }

            if (current == '(')
            {
                depth++;
                i++;
                continue;
            }

            if (current == ')')
            {
                depth = Math.Max(0, depth - 1);
                i++;
                continue;
            }

            if (depth == 0 && current is 'A' or 'a' &&
                i + 1 < definition.Length && definition[i + 1] is 'S' or 's' &&
                (i == 0 || !(char.IsLetterOrDigit(definition[i - 1]) || definition[i - 1] == '_')) &&
                (i + 2 >= definition.Length || !(char.IsLetterOrDigit(definition[i + 2]) || definition[i + 2] == '_')))
            {
                return i;
            }

            i++;
        }

        return -1;
    }

    private static string? ReadBalanced(string definition, int open)
    {
        var close = FindBalancedClose(definition, open);
        if (close < 0)
        {
            return null;
        }

        var expression = definition[(open + 1)..close].Trim();
        return expression.Length == 0 ? null : expression;
    }

    /// <summary>Finds the parenthesis that closes the one at <paramref name="open"/>, skipping string literals.</summary>
    private static int FindBalancedClose(string definition, int open)
    {
        var depth = 0;
        var i = open;
        while (i >= 0 && i < definition.Length)
        {
            switch (definition[i])
            {
                case '\'':
                    i = EndOfStringLiteral(definition, i); // -1 when the literal is not closed ends the scan
                    break;

                case '(':
                    depth++;
                    break;

                case ')':
                    depth--;
                    if (depth == 0)
                    {
                        return i;
                    }

                    break;
            }

            if (i >= 0)
            {
                i++;
            }
        }

        return -1;
    }

    /// <summary>
    /// The index of the quote that closes the string literal opened at <paramref name="start"/>, or <c>-1</c> when it is
    /// not closed. A doubled quote is one quote of data and does not close the literal (SQL/SQLite).
    /// </summary>
    private static int EndOfStringLiteral(string definition, int start)
    {
        var i = start + 1;
        while (i < definition.Length)
        {
            if (definition[i] != '\'')
            {
                i++;
            }
            else if (i + 1 < definition.Length && definition[i + 1] == '\'')
            {
                i += 2; // a doubled quote
            }
            else
            {
                return i;
            }
        }

        return -1;
    }
}
