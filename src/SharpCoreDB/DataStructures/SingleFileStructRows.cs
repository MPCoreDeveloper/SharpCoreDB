// <copyright file="SingleFileStructRows.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using SharpCoreDB.Constants;

/// <summary>
/// The single-file layout's source for <c>ExecuteQueryStruct</c> (issue #1061).
/// <para>
/// <c>StructRowQueryEnumerable</c> drives <see cref="Table.StructRowWhereEnumerator"/> over directory storage's raw
/// record pages, which single-file storage does not have: its rows live in a decoded cache that
/// <c>SingleFileTable.Select</c> already filters through the same WHERE evaluator every other single-file read
/// uses. The rows are therefore materialised into the same <see cref="StructRow"/> shape the directory path yields, so
/// a caller that reads one layout reads the other identically â€” same column names, same ordinal access, same
/// LIMIT/OFFSET handling. The enumeration allocates one <see cref="StructRow"/> per row; the zero-allocation promise of
/// the API belongs to the directory layout.
/// </para>
/// </summary>
internal static class SingleFileStructRows
{
    /// <summary>
    /// Reads the rows a simple <c>SELECT [*|col] FROM t [WHERE col = value]</c> matches as <see cref="StructRow"/>
    /// values over the table's visible columns.
    /// </summary>
    /// <param name="table">The single-file table to read.</param>
    /// <param name="where">The simple <c>column = value</c> condition, or <see langword="null"/> for every row.</param>
    /// <returns>One <see cref="StructRow"/> per matching row, with no LIMIT/OFFSET applied.</returns>
    internal static List<StructRow> Materialize(SingleFileTable table, string? where)
    {
        ArgumentNullException.ThrowIfNull(table);

        var (columns, types) = VisibleSchema(table);
        var rows = table.Select(where);
        var result = new List<StructRow>(rows.Count);
        foreach (var row in rows)
        {
            result.Add(StructRow.FromDictionary(row, columns, types));
        }

        return result;
    }

    /// <summary>
    /// The table's schema as a row reader sees it: the hidden storage columns (<c>_rowid</c>, <c>__scdb_vrowid</c>) are
    /// not part of <c>SELECT *</c> and are stripped from the rows <c>SingleFileTable.Select</c> returns, so the
    /// struct row carries the visible columns only.
    /// </summary>
    /// <param name="table">The table whose schema is read.</param>
    /// <returns>The visible column names and their types, in storage order.</returns>
    private static (string[] Columns, DataType[] Types) VisibleSchema(SingleFileTable table)
    {
        var source = table.Columns;
        var sourceTypes = table.ColumnTypes;
        var columns = new List<string>(source.Count);
        var types = new List<DataType>(source.Count);
        for (int i = 0; i < source.Count; i++)
        {
            if (PersistenceConstants.IsHiddenInternalColumnName(source[i]))
            {
                continue;
            }

            columns.Add(source[i]);
            types.Add(i < sourceTypes.Count ? sourceTypes[i] : DataType.String);
        }

        return ([.. columns], [.. types]);
    }
}
