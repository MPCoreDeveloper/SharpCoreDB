// <copyright file="SqlForeignKeyClause.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;

/// <summary>
/// Reads the column lists of a foreign key, for both storage layouts: <c>FOREIGN KEY (x, y) REFERENCES p (a, b)</c> at
/// table level and <c>REFERENCES p (a)</c> after a column. The lists are read token by token, so a composite key, a
/// quoted name with a space and a space before the parenthesis are all read; the readers this replaces split the
/// definition on spaces (directory storage) or matched one bare name per list (single-file storage), and refused or
/// dropped every composite key.
/// </summary>
internal static class SqlForeignKeyClause
{
    /// <summary>SQLite's message for a key whose two column lists differ in length.</summary>
    internal const string ColumnCountMismatch =
        "number of columns in foreign key does not match the number of columns in the referenced table";

    /// <summary>Reads a table-level <c>FOREIGN KEY (cols) REFERENCES table [(cols)]</c>.</summary>
    /// <param name="definition">The constraint definition, its <c>CONSTRAINT name</c> already removed.</param>
    /// <param name="columns">The key's columns in the declaring table.</param>
    /// <param name="referencedTable">The referenced table.</param>
    /// <param name="referencedColumns">The referenced columns; empty when the clause names none.</param>
    /// <param name="end">The index just past the referenced column list (or the table name when there is none).</param>
    /// <returns><c>true</c> when the definition is a foreign key with a column list and a referenced table.</returns>
    /// <exception cref="InvalidOperationException">Both lists are given and differ in length.</exception>
    internal static bool TryReadTableConstraint(
        string definition,
        out List<string> columns,
        out string referencedTable,
        out List<string> referencedColumns,
        out int end)
    {
        referencedTable = string.Empty;
        referencedColumns = [];
        end = 0;
        columns = [];

        var text = definition.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(text, 0, "FOREIGN", out int afterForeign) ||
            !TrySkipWord(text, afterForeign, "KEY", out int afterKey) ||
            !TryReadColumnList(text, afterKey, out columns, out int afterColumns) ||
            !TryReadReferences(definition, afterColumns, out referencedTable, out referencedColumns, out end))
        {
            return false;
        }

        if (referencedColumns.Count > 0 && referencedColumns.Count != columns.Count)
        {
            throw new InvalidOperationException(ColumnCountMismatch);
        }

        return true;
    }

    /// <summary>Reads <c>REFERENCES table [(cols)]</c> starting at <paramref name="index"/>.</summary>
    /// <param name="text">The definition text.</param>
    /// <param name="index">Where the REFERENCES keyword is expected (whitespace is skipped).</param>
    /// <param name="referencedTable">The referenced table.</param>
    /// <param name="referencedColumns">The referenced columns; empty when the clause names none.</param>
    /// <param name="end">The index just past the clause.</param>
    /// <returns><c>true</c> when a REFERENCES clause with a table name was read.</returns>
    internal static bool TryReadReferences(
        string text,
        int index,
        out string referencedTable,
        out List<string> referencedColumns,
        out int end)
    {
        referencedTable = string.Empty;
        referencedColumns = [];
        end = 0;

        var span = text.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(span, index, "REFERENCES", out int afterReferences) ||
            !SqlIdentifierScanner.TryReadIdentifier(span, afterReferences, out int tableStart, out int tableEnd))
        {
            return false;
        }

        referencedTable = SqlIdentifierScanner.IdentifierText(span[tableStart..tableEnd]);
        end = tableEnd;
        if (TryReadColumnList(span, tableEnd, out var columns, out int afterColumns))
        {
            referencedColumns = columns;
            end = afterColumns;
        }

        return referencedTable.Length > 0;
    }

    /// <summary>Reads a parenthesised, comma-separated list of column names.</summary>
    /// <param name="text">The definition text.</param>
    /// <param name="index">Where the opening parenthesis is expected (whitespace is skipped).</param>
    /// <param name="columns">The column names, unquoted.</param>
    /// <param name="end">The index just past the closing parenthesis.</param>
    /// <returns><c>true</c> when a column list was read.</returns>
    internal static bool TryReadColumnList(ReadOnlySpan<char> text, int index, out List<string> columns, out int end)
    {
        columns = [];
        end = 0;

        int cursor = SqlIdentifierScanner.SkipWhitespace(text, index);
        if (cursor >= text.Length || text[cursor] != '(')
        {
            return false;
        }

        cursor++;
        while (true)
        {
            if (!SqlIdentifierScanner.TryReadIdentifier(text, cursor, out int start, out int nameEnd))
            {
                return false;
            }

            columns.Add(SqlIdentifierScanner.IdentifierText(text[start..nameEnd]));
            cursor = SkipCollateAndOrder(text, nameEnd);
            if (cursor >= text.Length)
            {
                return false;
            }

            if (text[cursor] == ')')
            {
                end = cursor + 1;
                return true;
            }

            if (text[cursor] != ',')
            {
                return false;
            }

            cursor++;
        }
    }

    /// <summary>Skips whitespace, and a <c>COLLATE name</c> or <c>ASC</c>/<c>DESC</c> after a key column.</summary>
    private static int SkipCollateAndOrder(ReadOnlySpan<char> text, int index)
    {
        int cursor = SqlIdentifierScanner.SkipWhitespace(text, index);
        if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "COLLATE", out int afterCollate) &&
            SqlIdentifierScanner.TryReadIdentifier(text, afterCollate, out _, out int collationEnd))
        {
            cursor = SqlIdentifierScanner.SkipWhitespace(text, collationEnd);
        }

        if (TrySkipWord(text, cursor, "ASC", out int afterOrder) || TrySkipWord(text, cursor, "DESC", out afterOrder))
        {
            cursor = SqlIdentifierScanner.SkipWhitespace(text, afterOrder);
        }

        return cursor;
    }

    /// <summary>Skips <paramref name="word"/> when it is the next token, whatever follows it (a parenthesis included).</summary>
    private static bool TrySkipWord(ReadOnlySpan<char> text, int index, string word, out int next)
    {
        next = 0;
        if (!SqlIdentifierScanner.TryReadIdentifier(text, index, out int start, out int end) ||
            !text[start..end].Equals(word, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        next = end;
        return true;
    }
}
