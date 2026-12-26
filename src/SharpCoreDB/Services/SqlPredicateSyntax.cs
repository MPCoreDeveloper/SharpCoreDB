// <copyright file="SqlPredicateSyntax.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

/// <summary>
/// Syntax checks for a WHERE predicate, shared by every statement kind and both storage layouts (issue #977, outside
/// review E.4): a predicate that stops in the middle — <c>n &gt; 15 AND</c>, <c>(n &gt; 15</c>, <c>n &gt;</c> — is
/// SQLite's <c>incomplete input</c> error. The engine accepted it and ran the part of the condition it could read: the
/// directory layout deleted the rows, a single file deleted nothing.
/// </summary>
internal static class SqlPredicateSyntax
{
    /// <summary>Keywords that need an operand after them, so a predicate ending in one is cut off.</summary>
    private static readonly string[] DanglingKeywords =
    [
        "AND", "OR", "NOT", "LIKE", "GLOB", "REGEXP", "MATCH", "IN", "IS", "BETWEEN",
        "COLLATE", "ESCAPE", "WHEN", "THEN", "ELSE", "CASE",
    ];

    /// <summary>
    /// Refuses a predicate that ends in the middle: unbalanced parentheses or a dangling operator/keyword.
    /// </summary>
    /// <param name="where">The WHERE predicate text (without the WHERE keyword), or null/empty.</param>
    /// <exception cref="InvalidOperationException">The predicate is incomplete; the message names the token and position.</exception>
    public static void ThrowIfIncomplete(string? where)
    {
        if (string.IsNullOrWhiteSpace(where))
        {
            return;
        }

        var text = where.Trim().TrimEnd(';').TrimEnd();
        if (text.Length == 0)
        {
            return;
        }

        int depth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            char close = c switch { '\'' => '\'', '"' => '"', '`' => '`', '[' => ']', _ => '\0' };
            if (close != '\0')
            {
                int end = FindQuoteEnd(text, i, close);
                if (end < 0)
                {
                    throw Incomplete(text, text.Length - 1, "a quote is not closed");
                }

                i = end;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth < 0)
                {
                    throw new InvalidOperationException(
                        $"near \")\": syntax error (the WHERE clause closes a parenthesis it never opened, position {i})");
                }
            }
        }

        if (depth > 0)
        {
            throw Incomplete(text, text.Length - 1, "a parenthesis is not closed");
        }

        var tokens = SqlLiteralScanner.SplitTopLevelWhitespace(text);
        if (tokens.Count == 0)
        {
            return;
        }

        var last = tokens[^1].TrimEnd(';');
        if (last.Length == 0)
        {
            return;
        }

        if (DanglingKeywords.Contains(last, StringComparer.OrdinalIgnoreCase) ||
            EndsWithOperatorSymbol(last))
        {
            int at = text.LastIndexOf(last, StringComparison.Ordinal);
            throw Incomplete(text, at < 0 ? text.Length - 1 : at, $"the WHERE clause ends with \"{last}\"");
        }
    }

    private static bool EndsWithOperatorSymbol(string token)
    {
        var trimmed = token.TrimEnd();
        if (trimmed.Length == 0)
        {
            return false;
        }

        char c = trimmed[^1];
        // A "." alone is a cut-off qualifier (t.); a trailing dot on a number is SQLite's own float literal
        // (`WHERE a > 1.` is valid SQLite), so it does not count as an operator.
        return c is '=' or '<' or '>' or '!' or '+' or '-' or '*' or '/' or '%' or '&' or '|' or '~' or ',' ||
            trimmed == ".";
    }

    private static int FindQuoteEnd(string text, int openIndex, char close)
    {
        char open = text[openIndex];
        int j = openIndex + 1;
        while (j < text.Length)
        {
            if (text[j] == close)
            {
                if (open == '\'' && j + 1 < text.Length && text[j + 1] == '\'')
                {
                    j += 2;   // '' inside a string literal
                    continue;
                }

                return j;
            }

            j++;
        }

        return -1;
    }

    private static InvalidOperationException Incomplete(string text, int position, string detail) =>
        new($"incomplete input: {detail} (position {position}) in \"{text}\"");
}
