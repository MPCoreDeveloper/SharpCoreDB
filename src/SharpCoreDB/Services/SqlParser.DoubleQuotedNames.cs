// <copyright file="SqlParser.DoubleQuotedNames.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System.Text;

/// <summary>
/// SqlParser partial: SQLite's double-quoted string literal. SQLite reads <c>"xs"</c> as a column when the statement
/// has one by that name, and otherwise as the string literal <c>'xs'</c>. The single-table evaluators read every
/// double-quoted word as a column, so <c>WHERE "xs" = 'xs'</c> matched no row, <c>DELETE FROM t WHERE "xs" = 'xs'</c>
/// deleted nothing and <c>SELECT "xs" FROM t</c> answered NULL. The name is resolved once, before the statement runs,
/// as SQLite resolves it when it prepares the statement.
/// </summary>
public partial class SqlParser
{
    /// <summary>
    /// Rewrites each unqualified double-quoted name in a single-table SELECT that the statement cannot read as a name
    /// (a column of the table, its rowid, the table, its alias or an alias of the select list) to a string literal.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="parts">The statement's tokens.</param>
    /// <param name="fromIdx">The index of FROM in <paramref name="parts"/>.</param>
    /// <param name="selectClause">The select list.</param>
    /// <param name="tableName">The table's name.</param>
    /// <param name="table">The table.</param>
    /// <returns>The statement, rewritten, or <paramref name="sql"/> itself when nothing changed.</returns>
    private static string QuoteSelectStringLiterals(
        string sql, string[] parts, int fromIdx, string selectClause, string tableName, ITable table)
    {
        if (!sql.Contains('"'))
        {
            return sql;
        }

        var tableAlias = ReadTableAlias(parts, fromIdx);
        var (_, selectAliases) = ReadSelectItems(selectClause);
        Func<string, bool> isName = name =>
            IsStatementName(table, tableName, tableAlias, name) || selectAliases.Contains(name);

        // A select item that is only such a name keeps it as its column name, as SQLite names it: `SELECT "xs"`
        // answers 'xs' in a column called xs, where the literal on its own would be called 'xs'.
        var items = SqlInPredicate.SplitTopLevelComma(selectClause);
        bool renamed = false;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i].Trim();
            var lead = i == 0 ? LeadingSelectQuantifier(item) : string.Empty;
            var name = item[lead.Length..].TrimStart();
            // A name holding a quote ("x""y") is left to the rewrite below: the select list reads no such alias.
            if (IsDoubleQuotedWord(name) && !name[1..^1].Contains('"') &&
                SqlIdentifierScanner.IdentifierText(name.AsSpan()) is var text && !isName(text))
            {
                items[i] = $"{lead}'{text.Replace("'", "''", StringComparison.Ordinal)}' AS {name}";
                renamed = true;
            }
        }

        if (renamed)
        {
            sql = $"{parts[0]} {string.Join(", ", items)} {string.Join(' ', parts[fromIdx..])}";
        }

        return QuoteStringLiterals(sql, isName);
    }

    private static readonly string[] SelectQuantifiers = ["DISTINCT ", "ALL "];

    private static string LeadingSelectQuantifier(string item) =>
        SelectQuantifiers.FirstOrDefault(quantifier => item.StartsWith(quantifier, StringComparison.OrdinalIgnoreCase))
            is { } quantifier
            ? item[..quantifier.Length]
            : string.Empty;

    private static bool IsDoubleQuotedWord(string text) =>
        text.Length >= 2 && text[0] == '"' && SkipQuoted(text, 0, '"') == text.Length;

    /// <summary>
    /// Rewrites each unqualified double-quoted name in an UPDATE's or DELETE's WHERE that is not a column of
    /// <paramref name="table"/> or its rowid to a string literal.
    /// </summary>
    /// <param name="where">The WHERE text.</param>
    /// <param name="tableName">The table's name.</param>
    /// <param name="table">The table.</param>
    /// <returns>The WHERE, rewritten, or <paramref name="where"/> itself when nothing changed.</returns>
    private static string QuoteWhereStringLiterals(string where, string tableName, ITable table) =>
        string.IsNullOrEmpty(where) || !where.Contains('"')
            ? where
            : QuoteStringLiterals(where, name => IsStatementName(table, tableName, tableAlias: null, name));

    private static bool IsStatementName(ITable table, string tableName, string? tableAlias, string name) =>
        table is not (DataStructures.Table or SingleFileTable) ||
        IsRowIdName(name) ||
        MatchesQualifier(name, tableName, tableAlias) ||
        table.Columns.Any(column => column.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Replaces every unqualified double-quoted word that <paramref name="isName"/> rejects with the string literal of
    /// the same text. A word next to a dot (<c>"t"."a"</c>, <c>t."a"</c>) is a qualified name and a word after AS is an
    /// alias, so both are kept, and quoted strings, bracketed and backticked identifiers are copied unread.
    /// </summary>
    /// <param name="text">The SQL text.</param>
    /// <param name="isName">Whether a word names something in the statement's scope.</param>
    /// <returns>The text, rewritten, or <paramref name="text"/> itself when nothing changed.</returns>
    internal static string QuoteStringLiterals(string text, Func<string, bool> isName)
    {
        StringBuilder? rewritten = null;
        int copied = 0;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '`' or '[')
            {
                i = SkipQuoted(text, i, c == '[' ? ']' : c);
                continue;
            }

            if (c != '"')
            {
                i++;
                continue;
            }

            int end = SkipQuoted(text, i, '"');
            var name = text[(i + 1)..Math.Max(i + 1, end - 1)].Replace("\"\"", "\"", StringComparison.Ordinal);
            if (!IsBesideDot(text, i, end) && !FollowsAs(text, i) && !isName(name))
            {
                rewritten ??= new StringBuilder(text.Length + 8);
                rewritten.Append(text, copied, i - copied)
                    .Append('\'')
                    .Append(name.Replace("'", "''", StringComparison.Ordinal))
                    .Append('\'');
                copied = end;
            }

            i = end;
        }

        return rewritten is null ? text : rewritten.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>The index just past the quoted run that opens at <paramref name="start"/>; a doubled closer is part of it.</summary>
    private static int SkipQuoted(string text, int start, char closer)
    {
        int i = start + 1;
        while (i < text.Length)
        {
            if (text[i] == closer)
            {
                if (closer != ']' && i + 1 < text.Length && text[i + 1] == closer)
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return text.Length;
    }

    private static bool FollowsAs(string text, int start)
    {
        int end = start;
        while (end > 0 && char.IsWhiteSpace(text[end - 1]))
        {
            end--;
        }

        return end >= 2 && end < start &&
               text.AsSpan(end - 2, 2).Equals("AS", StringComparison.OrdinalIgnoreCase) &&
               (end == 2 || !(char.IsLetterOrDigit(text[end - 3]) || text[end - 3] == '_'));
    }

    private static bool IsBesideDot(string text, int start, int end)
    {
        int before = start - 1;
        while (before >= 0 && char.IsWhiteSpace(text[before]))
        {
            before--;
        }

        int after = end;
        while (after < text.Length && char.IsWhiteSpace(text[after]))
        {
            after++;
        }

        return (before >= 0 && text[before] == '.') || (after < text.Length && text[after] == '.');
    }
}
