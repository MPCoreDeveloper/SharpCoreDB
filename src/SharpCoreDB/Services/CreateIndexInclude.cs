// <copyright file="CreateIndexInclude.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;

/// <summary>
/// The <c>INCLUDE (…)</c> clause and the SQL Server index-kind keyword of <c>CREATE INDEX</c> (issue #931). Both storage
/// layouts read them through here, so the parser path (directory and page-based) and the single-file DDL path accept and
/// refuse the same spellings — the same reason <see cref="CreateIndexMethod"/> exists for <c>USING</c>.
/// </summary>
internal static class CreateIndexInclude
{
    /// <summary>The refusal of <c>CREATE CLUSTERED INDEX</c>, worded the same on both layouts.</summary>
    internal const string ClusteredNotSupported =
        "CREATE CLUSTERED INDEX is not supported: the declared primary key is the table's one ordered index; create the index as NONCLUSTERED.";

    /// <summary>
    /// The refusal of a filtered index — <c>CREATE [UNIQUE] INDEX … WHERE &lt;pred&gt;</c> (issue #936). The engine's
    /// indexes store every row, so a <c>WHERE</c> clause used to be dropped silently: a filtered <c>UNIQUE</c> index
    /// enforced uniqueness on rows SQLite and SQL Server exclude, and <c>PRAGMA index_list</c> reported
    /// <c>partial = 1</c> for an index that was not partial. Wording is shared by both layouts.
    /// </summary>
    /// <param name="indexName">The index the statement named.</param>
    /// <returns>The exception the statement fails with.</returns>
    internal static InvalidOperationException FilteredIndexNotSupported(string indexName) => new(
        $"Filtered indexes are not supported: index '{indexName}' was declared with WHERE; " +
        "drop the WHERE clause or create the index over all rows.");

    /// <summary>
    /// Reads the parenthesized identifier list that starts at <paramref name="openParen"/> — the key columns after the
    /// table name or the <c>INCLUDE</c> columns — as unquoted names. A quoted identifier (<c>"…"</c>, <c>[…]</c> or
    /// <c>`…`</c>) is skipped as one token, so a name that itself holds a <c>)</c> or a comma cannot end the list or split
    /// an item.
    /// </summary>
    /// <param name="text">The statement text.</param>
    /// <param name="openParen">The position of the opening parenthesis.</param>
    /// <param name="names">The identifier of every top-level item, unquoted.</param>
    /// <param name="closeParen">The position of the matching closing parenthesis.</param>
    /// <returns><see langword="true"/> when the parenthesis closed; <paramref name="names"/> is complete then.</returns>
    internal static bool TryReadIdentifierList(ReadOnlySpan<char> text, int openParen, out List<string> names, out int closeParen)
    {
        names = [];
        closeParen = -1;
        if (openParen < 0 || openParen >= text.Length || text[openParen] != '(')
        {
            return false;
        }

        for (int scan = openParen + 1; scan < text.Length;)
        {
            if (text[scan] == ')')
            {
                closeParen = scan;
                break;
            }

            if (text[scan] is '"' or '[' or '`'
                && SqlIdentifierScanner.TryReadIdentifier(text, scan, out _, out int quotedEnd))
            {
                scan = quotedEnd;
                continue;
            }

            scan++;
        }

        if (closeParen < 0)
        {
            return false;
        }

        foreach (var item in SqlInPredicate.SplitTopLevelComma(text[(openParen + 1)..closeParen].ToString()))
        {
            if (SqlIdentifierScanner.TryReadIdentifier(item.AsSpan(), 0, out int start, out int end))
            {
                var name = SqlIdentifierScanner.IdentifierText(item.AsSpan()[start..end]);
                if (name.Length > 0)
                {
                    names.Add(name);
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Reads the trailing clauses of a <c>CREATE INDEX</c> after the key column list: <c>USING method</c> and
    /// <c>INCLUDE (…)</c>, each at most once, in either order. A method written after <c>INCLUDE</c> used to be skipped,
    /// so the index silently became a hash index instead of the one declared. A <c>WHERE</c> clause is refused with a
    /// named message instead of being dropped (issue #936).
    /// </summary>
    /// <param name="text">The statement text.</param>
    /// <param name="afterColumns">The position just past the closing parenthesis of the key column list.</param>
    /// <param name="methodAlreadyRead">Whether a <c>USING</c> clause before the column list already named the method.</param>
    /// <param name="indexName">The index the statement named, for the <c>WHERE</c> refusal.</param>
    /// <param name="method">The method named after the column list, or <see langword="null"/> when there is none.</param>
    /// <param name="includedColumns">The <c>INCLUDE</c> columns in declaration order; empty when the clause is absent.</param>
    internal static void ReadTrailingClauses(
        ReadOnlySpan<char> text,
        int afterColumns,
        bool methodAlreadyRead,
        string indexName,
        out string? method,
        out List<string> includedColumns)
    {
        method = null;
        includedColumns = [];
        var seenInclude = false;
        for (int cursor = afterColumns; cursor < text.Length;)
        {
            if (!methodAlreadyRead && method is null
                && CreateIndexMethod.TryRead(text, cursor, out var readMethod, out int afterUsing))
            {
                method = readMethod;
                cursor = afterUsing;
                continue;
            }

            if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "INCLUDE", out int afterInclude))
            {
                if (seenInclude)
                {
                    throw new InvalidOperationException("CREATE INDEX has more than one INCLUDE clause");
                }

                seenInclude = true;
                var openParen = SqlIdentifierScanner.SkipWhitespace(text, afterInclude);
                if (!TryReadIdentifierList(text, openParen, out includedColumns, out int closeParen) || includedColumns.Count == 0)
                {
                    throw new InvalidOperationException("CREATE INDEX INCLUDE requires a column list in parentheses");
                }

                cursor = closeParen + 1;
                continue;
            }

            // Issue #936: the engine's indexes hold every row, so a filter cannot be honoured. It used to be dropped in
            // silence - the index was created unfiltered and a filtered UNIQUE index then rejected rows the predicate
            // excludes. Refuse the statement instead, naming the index.
            if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "WHERE", out _))
            {
                throw FilteredIndexNotSupported(indexName);
            }

            break;
        }
    }

    /// <summary>
    /// Checks the <c>INCLUDE</c> columns of a <c>CREATE INDEX</c> (issue #931): every one is a visible column of the
    /// table, none is already a key column and none is repeated. Each accepted name is rewritten to the column's declared
    /// spelling, because key and include names are compared case-insensitively everywhere else.
    /// </summary>
    /// <param name="table">The table the index is declared on.</param>
    /// <param name="tableName">The table's name, as the statement wrote it.</param>
    /// <param name="indexName">The index name, as the statement wrote it.</param>
    /// <param name="keyColumns">The index's key columns.</param>
    /// <param name="includedColumns">The parsed <c>INCLUDE</c> columns, rewritten in place to their declared spelling.</param>
    internal static void Validate(
        ITable table, string tableName, string indexName, List<string> keyColumns, List<string> includedColumns)
    {
        if (includedColumns.Count == 0)
        {
            return;
        }

        var visible = SqlPragma.VisibleColumns(table);
        for (int i = 0; i < includedColumns.Count; i++)
        {
            var declared = visible.Find(column => column.Equals(includedColumns[i], StringComparison.OrdinalIgnoreCase));
            if (declared is null)
            {
                throw new InvalidOperationException($"INCLUDE column {includedColumns[i]} does not exist in table {tableName}");
            }

            if (keyColumns.Exists(column => column.Equals(declared, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Column {declared} is already a key column of index {indexName} and cannot be included");
            }

            if (includedColumns.FindIndex(0, i, column => column.Equals(declared, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                throw new InvalidOperationException(
                    $"Column {declared} is listed more than once in the INCLUDE clause of index {indexName}");
            }

            includedColumns[i] = declared;
        }
    }
}
