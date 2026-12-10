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

        for (var index = definition.IndexOf(Keyword, StringComparison.OrdinalIgnoreCase);
             index >= 0;
             index = definition.IndexOf(Keyword, index + Keyword.Length, StringComparison.OrdinalIgnoreCase))
        {
            // A column *named* `check_date` is not a CHECK clause: the keyword must stand on its own.
            if (index > 0 && (char.IsLetterOrDigit(definition[index - 1]) || definition[index - 1] == '_'))
            {
                continue;
            }

            var open = definition.IndexOf('(', index + Keyword.Length);
            if (open < 0)
            {
                return null;
            }

            var expression = ReadBalanced(definition, open);
            if (expression is not null)
            {
                return expression;
            }

            return null;
        }

        return null;
    }

    private static string? ReadBalanced(string definition, int open)
    {
        var depth = 0;
        var inString = false;

        for (var i = open; i < definition.Length; i++)
        {
            var current = definition[i];

            if (inString)
            {
                if (current == '\'')
                {
                    // A doubled quote is one quote of data and does not close the literal (SQL/SQLite).
                    if (i + 1 < definition.Length && definition[i + 1] == '\'')
                    {
                        i++;
                        continue;
                    }

                    inString = false;
                }

                continue;
            }

            switch (current)
            {
                case '\'':
                    inString = true;
                    break;

                case '(':
                    depth++;
                    break;

                case ')':
                    depth--;
                    if (depth == 0)
                    {
                        var expression = definition[(open + 1)..i].Trim();
                        return expression.Length == 0 ? null : expression;
                    }

                    break;
            }
        }

        return null;
    }
}
