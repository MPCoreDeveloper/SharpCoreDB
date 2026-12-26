// <copyright file="TableConstraintClause.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;

/// <summary>
/// The T-SQL spelling of a <c>PRIMARY KEY</c> or <c>UNIQUE</c> table constraint — issue #939. SQL Server Management
/// Studio and the SQL Server EF Core provider write
/// <c>CONSTRAINT [PK_Users] PRIMARY KEY CLUSTERED ([Id] ASC) WITH (PAD_INDEX = OFF, …) ON [PRIMARY]</c>: the constraint
/// kind, the index layout keyword, a column list whose items each carry <c>ASC</c> / <c>DESC</c>, and storage clauses
/// after the list.
/// <para>
/// The key and its columns are all the engine models, so <see cref="Normalize"/> reduces such a definition to the
/// canonical <c>PRIMARY KEY (Id)</c> / <c>UNIQUE (Email)</c> every reader already understands, and leaves a definition
/// it does not recognise — a column, a <c>CHECK</c>, a <c>FOREIGN KEY</c> — exactly as it was. Both storage layouts
/// call it after the leading <c>CONSTRAINT name</c> is stripped, so one <c>CREATE TABLE</c> describes one table.
/// </para>
/// </summary>
internal static class TableConstraintClause
{
    private const string PrimaryKey = "PRIMARY KEY";

    /// <summary>
    /// Rewrites a T-SQL <c>PRIMARY KEY [CLUSTERED|NONCLUSTERED] (cols…) [WITH (…)] [ON [filegroup]]</c> or
    /// <c>UNIQUE [CLUSTERED|NONCLUSTERED] (cols…) [WITH (…)] [ON [filegroup]]</c> definition as <c>PRIMARY KEY
    /// (cols…)</c> / <c>UNIQUE (cols…)</c>, dropping the layout keyword, the per-column <c>ASC</c> / <c>DESC</c> and
    /// the storage clauses. Any other definition is returned unchanged.
    /// </summary>
    /// <param name="definition">A table-constraint definition without its leading <c>CONSTRAINT name</c>.</param>
    /// <returns>The canonical definition, or <paramref name="definition"/> when it is not a key constraint.</returns>
    internal static string Normalize(string definition)
    {
        var text = definition.Trim();
        string keyword;
        int after;
        if (StartsWithWord(text, 0, "PRIMARY", out after))
        {
            if (!StartsWithWord(text, after, "KEY", out after))
            {
                return definition;
            }

            keyword = PrimaryKey;
        }
        else if (StartsWithWord(text, 0, "UNIQUE", out after))
        {
            keyword = "UNIQUE";
        }
        else
        {
            return definition;
        }

        // The index layout keyword SQL Server writes between the constraint kind and its column list.
        if (StartsWithWord(text, after, "CLUSTERED", out int layoutEnd)
            || StartsWithWord(text, after, "NONCLUSTERED", out layoutEnd))
        {
            after = layoutEnd;
        }

        // The key list must come directly after the kind: `UNIQUE VARCHAR(10)` is a column named UNIQUE, not a
        // constraint over the column `10`.
        int open = SkipWhitespace(text, after);
        if (open >= text.Length || text[open] != '(')
        {
            return definition;
        }

        int close = MatchingParen(text, open);
        if (close < 0)
        {
            return definition;
        }

        List<string> columns = [];
        foreach (var item in SplitTopLevel(text, open + 1, close))
        {
            var column = StripOrder(item);
            if (column.Length > 0)
            {
                columns.Add(column);
            }
        }

        return columns.Count == 0 ? definition : $"{keyword} ({string.Join(", ", columns)})";
    }

    private static bool StartsWithWord(string text, int at, string word, out int next)
    {
        int start = SkipWhitespace(text, at);
        next = at;
        if (start + word.Length > text.Length
            || string.Compare(text, start, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) != 0)
        {
            return false;
        }

        int end = start + word.Length;
        if (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_'))
        {
            return false;
        }

        next = end;
        return true;
    }

    private static int SkipWhitespace(string text, int at)
    {
        while (at < text.Length && char.IsWhiteSpace(text[at]))
        {
            at++;
        }

        return at;
    }

    /// <summary>The index of the <c>)</c> matching the <c>(</c> at <paramref name="open"/>, quote-aware, or -1.</summary>
    private static int MatchingParen(string text, int open)
    {
        int depth = 0;
        int i = open;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                i = SkipQuoted(text, i, c == '[' ? ']' : c) + 1;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && --depth == 0)
            {
                return i;
            }

            i++;
        }

        return -1;
    }

    /// <summary>The index of the closing delimiter of the quoted run that starts at <paramref name="start"/>.</summary>
    private static int SkipQuoted(string text, int start, char close)
    {
        int i = start + 1;
        while (i < text.Length)
        {
            if (text[i] != close)
            {
                i++;
                continue;
            }

            if (i + 1 < text.Length && text[i + 1] == close)
            {
                i += 2; // a doubled delimiter is an escaped one
                continue;
            }

            return i;
        }

        return text.Length - 1;
    }

    /// <summary>The comma-separated items between <paramref name="start"/> and <paramref name="end"/> at depth 0.</summary>
    private static List<string> SplitTopLevel(string text, int start, int end)
    {
        List<string> items = [];
        int depth = 0;
        int itemStart = start;
        int i = start;
        while (i < end)
        {
            char c = text[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                i = SkipQuoted(text, i, c == '[' ? ']' : c) + 1;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                items.Add(text[itemStart..i].Trim());
                itemStart = i + 1;
            }

            i++;
        }

        items.Add(text[itemStart..end].Trim());
        return items;
    }

    /// <summary>Drops a trailing <c>ASC</c> / <c>DESC</c> sort direction from a key column.</summary>
    private static string StripOrder(string item)
    {
        var text = item.Trim();
        foreach (var order in new[] { "ASC", "DESC" })
        {
            int cut = text.Length - order.Length;
            if (cut > 0
                && text.EndsWith(order, StringComparison.OrdinalIgnoreCase)
                && char.IsWhiteSpace(text[cut - 1]))
            {
                return text[..cut].TrimEnd();
            }
        }

        return text;
    }
}
