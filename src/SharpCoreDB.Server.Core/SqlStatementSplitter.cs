// <copyright file="SqlStatementSplitter.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>
/// Splits the text of a PostgreSQL simple query into its statements, at the semicolons PostgreSQL itself splits at:
/// none inside a string (<c>'…'</c>, with <c>''</c>, or <c>E'…'</c> with backslash escapes), a quoted identifier
/// (<c>"…"</c>), a dollar-quoted body (<c>$tag$…$tag$</c>), a line comment or a nested block comment.
/// </summary>
/// <remarks>
/// Each statement starts at its first word, after any whitespace and comments before it, so a statement written
/// behind a comment is still recognised by its keyword; what follows the first word is kept as written. Empty
/// statements are dropped: a text of none at all is an empty query.
/// </remarks>
internal static class SqlStatementSplitter
{
    /// <summary>Returns the statements of a simple query's text, in order.</summary>
    public static List<string> Split(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);

        List<string> statements = [];
        var start = 0;
        var i = 0;
        while (i < sql.Length)
        {
            if (sql[i] == ';')
            {
                Add(sql, start, i, statements);
                start = ++i;
                continue;
            }

            i = SkipToken(sql, i);
        }

        Add(sql, start, sql.Length, statements);
        return statements;
    }

    private static void Add(string sql, int start, int end, List<string> statements)
    {
        var first = SkipTrivia(sql, start, end);
        if (first < end)
        {
            statements.Add(sql[first..end].TrimEnd());
        }
    }

    /// <summary>The index of the first character at or after <paramref name="start"/> that is neither whitespace nor
    /// inside a comment, or <paramref name="end"/>.</summary>
    private static int SkipTrivia(string sql, int start, int end)
    {
        var i = start;
        while (i < end)
        {
            if (char.IsWhiteSpace(sql[i]))
            {
                i++;
            }
            else if (IsAt(sql, i, "--") || IsAt(sql, i, "/*"))
            {
                i = SkipToken(sql, i);
            }
            else
            {
                return i;
            }
        }

        return end;
    }

    /// <summary>Returns the index just after the token that starts at <paramref name="i"/>: a whole string, quoted
    /// identifier, dollar-quoted body or comment, or else one character.</summary>
    private static int SkipToken(string sql, int i)
    {
        var c = sql[i];
        if (c == '\'')
        {
            return SkipString(sql, i, backslashEscapes: IsEscapeStringPrefix(sql, i));
        }

        if (c == '"')
        {
            return SkipQuoted(sql, i, '"');
        }

        if (IsAt(sql, i, "--"))
        {
            var newline = sql.IndexOf('\n', i + 2);
            return newline < 0 ? sql.Length : newline + 1;
        }

        if (IsAt(sql, i, "/*"))
        {
            return SkipBlockComment(sql, i);
        }

        if (c == '$' && TryReadDollarTag(sql, i, out var tag))
        {
            var close = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
            return close < 0 ? sql.Length : close + tag.Length;
        }

        return i + 1;
    }

    private static int SkipString(string sql, int i, bool backslashEscapes)
    {
        var j = i + 1;
        while (j < sql.Length)
        {
            if (backslashEscapes && sql[j] == '\\')
            {
                j += 2;
                continue;
            }

            if (sql[j] == '\'')
            {
                if (j + 1 < sql.Length && sql[j + 1] == '\'')
                {
                    j += 2;
                    continue;
                }

                return j + 1;
            }

            j++;
        }

        return sql.Length;
    }

    private static int SkipQuoted(string sql, int i, char quote)
    {
        var j = i + 1;
        while (j < sql.Length)
        {
            if (sql[j] == quote)
            {
                if (j + 1 < sql.Length && sql[j + 1] == quote)
                {
                    j += 2;
                    continue;
                }

                return j + 1;
            }

            j++;
        }

        return sql.Length;
    }

    /// <summary>Block comments nest in PostgreSQL: <c>/* a /* b */ c */</c> is one comment.</summary>
    private static int SkipBlockComment(string sql, int i)
    {
        var depth = 0;
        var j = i;
        while (j < sql.Length)
        {
            if (IsAt(sql, j, "/*"))
            {
                depth++;
                j += 2;
            }
            else if (IsAt(sql, j, "*/"))
            {
                depth--;
                j += 2;
                if (depth == 0)
                {
                    return j;
                }
            }
            else
            {
                j++;
            }
        }

        return sql.Length;
    }

    /// <summary>An <c>E</c> or <c>e</c> standing alone before the quote makes it an escape string.</summary>
    private static bool IsEscapeStringPrefix(string sql, int quote)
        => quote > 0
           && sql[quote - 1] is 'E' or 'e'
           && (quote == 1 || !IsIdentifierChar(sql[quote - 2]));

    /// <summary>
    /// Reads a dollar-quote tag (<c>$$</c> or <c>$name$</c>) at <paramref name="i"/>. A <c>$</c> inside an
    /// identifier, or followed by a digit (a positional parameter such as <c>$1</c>), starts none.
    /// </summary>
    private static bool TryReadDollarTag(string sql, int i, out string tag)
    {
        tag = string.Empty;
        if (i > 0 && IsIdentifierChar(sql[i - 1]))
        {
            return false;
        }

        var j = i + 1;
        if (j < sql.Length && (char.IsLetter(sql[j]) || sql[j] == '_'))
        {
            while (j < sql.Length && (char.IsLetterOrDigit(sql[j]) || sql[j] == '_'))
            {
                j++;
            }
        }

        if (j >= sql.Length || sql[j] != '$')
        {
            return false;
        }

        tag = sql[i..(j + 1)];
        return true;
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';

    private static bool IsAt(string sql, int i, string token)
        => string.CompareOrdinal(sql, i, token, 0, token.Length) == 0;
}
