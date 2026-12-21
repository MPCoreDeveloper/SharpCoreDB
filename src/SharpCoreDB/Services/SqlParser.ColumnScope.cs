// <copyright file="SqlParser.ColumnScope.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// SqlParser partial: SQLite's "no such column". A name that is not a column of the statement's table was read as
/// NULL, or as its own text: <c>WHERE xs = 1</c> matched no row, <c>WHERE xs IS NULL</c> matched every row,
/// <c>DELETE FROM t WHERE xs = 1</c> deleted nothing and <c>UPDATE t SET s = xs</c> stored the text "xs". Each
/// single-table statement is now checked against its table before it runs, as SQLite checks it before reading a row.
/// </summary>
public partial class SqlParser
{
    private static readonly Regex AggregateItemPattern = new(
        @"^(?:COUNT|SUM|AVG|MIN|MAX|TOTAL|GROUP_CONCAT|STRING_AGG)\s*\(\s*(?:DISTINCT\s+)?(?<arg>.*)\)$",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex AsAliasPattern = new(
        @"^(?<expr>.+?)\s+AS\s+(?<alias>[A-Za-z_]\w*|\[[^\]]+\]|""[^""]+""|`[^`]+`)$",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex OrderTermSuffixPattern = new(
        @"(?:\s+COLLATE\s+\w+)?(?:\s+(?:ASC|DESC))?(?:\s+NULLS\s+(?:FIRST|LAST))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Raises SQLite's "no such column" for the first name in a single-table SELECT — its select list, WHERE, GROUP
    /// BY, HAVING or ORDER BY — that is not a column of <paramref name="table"/>, its rowid or an alias of the select
    /// list. A clause this check cannot read in full (a subquery, a parameter) is left to the executor.
    /// </summary>
    /// <param name="parts">The statement's tokens.</param>
    /// <param name="fromIdx">The index of FROM in <paramref name="parts"/>.</param>
    /// <param name="selectClause">The select list.</param>
    /// <param name="tableName">The table's name.</param>
    /// <param name="table">The table.</param>
    private static void ThrowIfSelectNamesUnknownColumn(
        string[] parts, int fromIdx, string selectClause, string tableName, ITable table)
    {
        var tableAlias = ReadTableAlias(parts, fromIdx);
        var (items, selectAliases) = ReadSelectItems(selectClause);

        // The select list cannot name its own aliases; the other clauses can.
        var isKnown = ColumnScope(table, tableName, tableAlias, selectAliases: null);
        foreach (var item in items.Where(static item => item.Trim() != "*"))
        {
            ThrowIfUnknown(SqlScalarExpression.FindUnknownColumn(item, asCondition: false, isKnown));
        }

        ThrowIfClauseNamesUnknownColumn(parts, fromIdx, ColumnScope(table, tableName, tableAlias, selectAliases));
    }

    private static (List<string> Items, HashSet<string> Aliases) ReadSelectItems(string selectClause)
    {
        var items = new List<string>();
        var selectAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = selectClause.Trim();
        if (list.StartsWith("DISTINCT ", StringComparison.OrdinalIgnoreCase))
        {
            list = list["DISTINCT ".Length..];
        }
        else if (list.StartsWith("ALL ", StringComparison.OrdinalIgnoreCase))
        {
            list = list["ALL ".Length..];
        }

        foreach (var raw in SqlInPredicate.SplitTopLevelComma(list))
        {
            var item = raw.Trim();
            if (item == "*" || item.EndsWith(".*", StringComparison.Ordinal))
            {
                continue;
            }

            var (expression, alias) = SplitSelectItemAlias(item);
            if (alias is null && AsAliasPattern.Match(item) is { Success: true } asAlias)
            {
                expression = asAlias.Groups["expr"].Value.Trim();
                alias = SqlIdentifierScanner.IdentifierText(asAlias.Groups["alias"].Value);
            }

            if (alias is not null)
            {
                selectAliases.Add(alias);
            }

            items.Add(AggregateItemPattern.Match(expression.Trim()) is { Success: true } aggregate
                ? aggregate.Groups["arg"].Value
                : expression);
        }

        return (items, selectAliases);
    }

    private static void ThrowIfClauseNamesUnknownColumn(
        string[] parts, int fromIdx, Func<string?, string, bool> isKnown)
    {
        int whereIdx = IndexOfKeyword(parts, SqlConstants.WHERE, fromIdx);
        int groupIdx = IndexOfKeyword(parts, "GROUP", fromIdx);
        int havingIdx = IndexOfKeyword(parts, "HAVING", fromIdx);
        int orderIdx = IndexOfKeyword(parts, SqlConstants.ORDER, fromIdx);
        int limitIdx = IndexOfKeyword(parts, SqlConstants.LIMIT, fromIdx);
        int[] ends = [whereIdx, groupIdx, havingIdx, orderIdx, limitIdx, parts.Length];

        ThrowIfUnknown(SqlScalarExpression.FindUnknownColumn(
            ExtractWhereClause(parts, whereIdx) ?? string.Empty, asCondition: true, isKnown));

        foreach (var term in ClauseTerms(parts, groupIdx, ends))
        {
            ThrowIfUnknown(SqlScalarExpression.FindUnknownColumn(term, asCondition: false, isKnown));
        }

        if (havingIdx > 0)
        {
            var having = string.Join(' ', parts[(havingIdx + 1)..NextClause(havingIdx, ends)]);
            ThrowIfUnknown(SqlScalarExpression.FindUnknownColumn(having, asCondition: true, isKnown));
        }

        foreach (var term in ClauseTerms(parts, orderIdx, ends))
        {
            var key = OrderTermSuffixPattern.Replace(term, string.Empty);
            ThrowIfUnknown(SqlScalarExpression.FindUnknownColumn(key, asCondition: false, isKnown));
        }
    }

    /// <summary>
    /// Raises SQLite's "no such column" for the first name in an UPDATE's SET values or WHERE, or a DELETE's WHERE,
    /// that is not a column of <paramref name="table"/> or its rowid.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="tableName">The table's name.</param>
    /// <param name="setValues">The SET values, or none for a DELETE.</param>
    /// <param name="where">The WHERE text, or <see langword="null"/>.</param>
    private static void ThrowIfDmlNamesUnknownColumn(ITable table, string tableName, IEnumerable<string> setValues, string? where)
    {
        var isKnown = ColumnScope(table, tableName, tableAlias: null, selectAliases: null);
        foreach (var value in setValues)
        {
            ThrowIfUnknown(SqlScalarExpression.FindUnknownColumn(value, asCondition: false, isKnown));
        }

        ThrowIfUnknown(SqlScalarExpression.FindUnknownColumn(where ?? string.Empty, asCondition: true, isKnown));
    }

    private static void ThrowIfUnknown(string? unknown)
    {
        if (unknown is not null)
        {
            throw new InvalidOperationException(SqlErrors.NoSuchColumn(unknown));
        }
    }

    /// <summary>
    /// The names a single-table statement may read: the table's columns (in any case, as SQLite matches them), its
    /// rowid under SQLite's three names, and, unqualified, the select list's aliases. A qualifier must name the table
    /// or its alias. A bracketed vector literal (<c>[0.5, 0.25]</c>) reads as a column to the evaluator and is
    /// SharpCoreDB's own syntax, so a name that is not a bare identifier is never reported, and only the engine's own
    /// tables are checked (a virtual table or a test double may not list its columns).
    /// </summary>
    private static Func<string?, string, bool> ColumnScope(
        ITable table, string tableName, string? tableAlias, IReadOnlySet<string>? selectAliases)
    {
        return (qualifier, name) => IsKnownColumn(table, tableName, tableAlias, selectAliases, qualifier, name);
    }

    private static bool IsKnownColumn(
        ITable table,
        string tableName,
        string? tableAlias,
        IReadOnlySet<string>? selectAliases,
        string? qualifier,
        string name)
    {
        if (!AstExecutor.IsPlainName(name) || table is not (DataStructures.Table or SingleFileTable))
        {
            return true;
        }

        if (qualifier is not null && !MatchesQualifier(qualifier, tableName, tableAlias))
        {
            return false;
        }

        if (IsRowIdName(name) || table.Columns.Any(column => column.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return qualifier is null && selectAliases is not null && selectAliases.Contains(name);
    }

    private static bool MatchesQualifier(string qualifier, string tableName, string? tableAlias) =>
        qualifier.Equals(tableName, StringComparison.OrdinalIgnoreCase) ||
        (tableAlias?.Equals(qualifier, StringComparison.OrdinalIgnoreCase) ?? false);

    private static bool IsRowIdName(string name) =>
        name.Equals("rowid", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("oid", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("_rowid_", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(Constants.PersistenceConstants.InternalRowIdColumnName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The alias after <c>FROM table</c> (<c>FROM t x</c>, <c>FROM t AS x</c>), or <see langword="null"/>.</summary>
    private static string? ReadTableAlias(string[] parts, int fromIdx)
    {
        int at = fromIdx + 2;
        if (at < parts.Length && parts[at].Equals("AS", StringComparison.OrdinalIgnoreCase))
        {
            at++;
        }

        if (at >= parts.Length)
        {
            return null;
        }

        var word = parts[at];
        return word.Length > 0 && (char.IsLetter(word[0]) || word[0] is '_' or '[' or '"' or '`') &&
               !word.Equals(SqlConstants.WHERE, StringComparison.OrdinalIgnoreCase) &&
               !word.Equals("GROUP", StringComparison.OrdinalIgnoreCase) &&
               !word.Equals("HAVING", StringComparison.OrdinalIgnoreCase) &&
               !word.Equals(SqlConstants.ORDER, StringComparison.OrdinalIgnoreCase) &&
               !word.Equals(SqlConstants.LIMIT, StringComparison.OrdinalIgnoreCase) &&
               !word.Equals("WINDOW", StringComparison.OrdinalIgnoreCase)
            ? SqlIdentifierScanner.IdentifierText(word.AsSpan())
            : null;
    }

    /// <summary>The comma-separated terms of a <c>GROUP BY</c> or <c>ORDER BY</c> clause that starts at <paramref name="keywordIdx"/>.</summary>
    private static List<string> ClauseTerms(string[] parts, int keywordIdx, int[] ends)
    {
        if (keywordIdx <= 0 || keywordIdx + 1 >= parts.Length ||
            !parts[keywordIdx + 1].Equals(SqlConstants.BY, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var clause = string.Join(' ', parts[(keywordIdx + 2)..NextClause(keywordIdx, ends)]);
        return SqlInPredicate.SplitTopLevelComma(clause);
    }

    private static int NextClause(int keywordIdx, int[] ends) =>
        ends.Where(end => end > keywordIdx).DefaultIfEmpty(int.MaxValue).Min();
}
