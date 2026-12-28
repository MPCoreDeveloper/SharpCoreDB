// <copyright file="JsonAnsiTableFunctions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

/// <summary>
/// The ANSI SQL:2023 <c>JSON_TABLE( doc, path COLUMNS ( … ) [EMPTY|ERROR ON ERROR] )</c> row source (issue #958), over
/// the table-valued FROM machinery <see cref="JsonTableFunctions"/> (<c>json_each</c>/<c>json_tree</c>, issue #956) and
/// <see cref="TsqlOpenJson"/> (<c>OPENJSON</c>, issue #1029) established.
/// </summary>
/// <remarks>
/// <para>
/// A <c>JSON_TABLE</c> source declares its own columns inside the call: <c>name type PATH '…'</c> reads a value with
/// <c>JSON_VALUE</c>'s conversion, <c>FOR ORDINALITY</c> numbers the rows, <c>EXISTS PATH '…'</c> answers 1 or 0, and a
/// <c>NESTED PATH '…' COLUMNS ( … )</c> clause adds one row per item it selects — with the parent's columns repeated,
/// the other nested clauses' columns NULL, and one NULL-padded row when the nested path selects nothing, as SQL:2023
/// specifies. Only one level of nesting is evaluated: a nested clause inside a nested clause is refused by name.
/// </para>
/// <para>
/// A malformed document, and a table path that is not a JSON path, answer the <c>ON ERROR</c> clause, which the
/// standard defaults to <c>EMPTY ON ERROR</c>: no rows.
/// </para>
/// </remarks>
internal static class JsonAnsiTableFunctions
{
    /// <summary>The name the ANSI row source is called with.</summary>
    internal const string TableFunction = "JSON_TABLE";

    /// <summary>Whether <paramref name="name"/> is the ANSI <c>JSON_TABLE</c> row source.</summary>
    /// <param name="name">The name a FROM source is called with.</param>
    /// <returns><see langword="true"/> for <c>JSON_TABLE</c>.</returns>
    internal static bool IsTableFunction(string? name) =>
        name is not null && name.Equals(TableFunction, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The rows of <c>JSON_TABLE(doc, path COLUMNS ( … ) [EMPTY|ERROR ON ERROR])</c>.
    /// </summary>
    /// <param name="document">The document argument.</param>
    /// <param name="path">The table path, relative to the document root.</param>
    /// <param name="columns">The declared columns.</param>
    /// <param name="onError">The <c>ON ERROR</c> word, <c>EMPTY</c> when absent (the standard's default).</param>
    /// <returns>The rows, each with the declared columns.</returns>
    /// <exception cref="InvalidOperationException">
    /// The document is malformed under <c>ERROR ON ERROR</c>, or a column declares a nested nested path.
    /// </exception>
    internal static List<Dictionary<string, object>> Rows(
        object? document,
        object? path,
        IReadOnlyList<JsonTableColumnNode> columns,
        string? onError)
    {
        var rows = new List<Dictionary<string, object>>();
        if (document is null or DBNull)
        {
            return rows;
        }

        bool errorOnError = string.Equals(onError, JsonAnsiFunctions.ClauseError, StringComparison.OrdinalIgnoreCase);
        try
        {
            using var parsed = JsonAnsiFunctions.ParseDocument(document);
            var items = JsonAnsiFunctions.Select(
                parsed.RootElement, JsonAnsiFunctions.NormalizePath(JsonSqlFunctions.Text(path)));
            long ordinal = 0;
            foreach (var item in items)
            {
                ordinal++;
                AddRows(rows, item.Element, ordinal, columns);
            }
        }
        catch (JsonAnsiFunctions.JsonAnsiError error)
        {
            // The standard's default is EMPTY ON ERROR: a document that is not JSON, or a bad table path, is no rows.
            if (errorOnError)
            {
                throw new InvalidOperationException($"json_table(): {error.Message}");
            }

            return [];
        }

        return rows;
    }

    /// <summary>
    /// Adds the rows one item of the table path answers: one row of the parent columns when the clause declares no
    /// nested path, else one row per item of each <c>NESTED PATH</c> clause, with the other nested clauses' columns
    /// NULL and a single NULL-padded row for a nested path that selects nothing (SQL:2023's outer-join rule).
    /// </summary>
    /// <param name="rows">The rows collected so far.</param>
    /// <param name="item">The item of the table path this row group reads.</param>
    /// <param name="ordinal">Its 1-based position, the <c>FOR ORDINALITY</c> value.</param>
    /// <param name="columns">The declared columns.</param>
    /// <exception cref="InvalidOperationException">A nested clause declares a nested clause of its own.</exception>
    private static void AddRows(
        List<Dictionary<string, object>> rows, JsonElement item, long ordinal, IReadOnlyList<JsonTableColumnNode> columns)
    {
        var parent = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            if (column.Kind != JsonTableColumnNode.JsonTableColumnKind.Nested)
            {
                parent[column.Name] = ColumnValue(item, column, ordinal);
            }
        }

        var nested = columns.Where(static column => column.Kind == JsonTableColumnNode.JsonTableColumnKind.Nested).ToList();
        if (nested.Count == 0)
        {
            rows.Add(parent);
            return;
        }

        foreach (var group in nested)
        {
            int nestedOrdinal = 0;
            foreach (var nestedItem in SelectItems(item, group.Path, int.MaxValue))
            {
                nestedOrdinal++;
                var row = Pad(columns, parent);
                foreach (var column in group.Columns)
                {
                    if (column.Kind == JsonTableColumnNode.JsonTableColumnKind.Nested)
                    {
                        throw new InvalidOperationException(
                            "json_table(): a NESTED PATH inside a NESTED PATH is not supported (issue #958).");
                    }

                    row[column.Name] = ColumnValue(nestedItem, column, nestedOrdinal);
                }

                rows.Add(row);
            }

            if (nestedOrdinal == 0)
            {
                // The nested path selected nothing: the parent row is returned once, its nested columns NULL.
                rows.Add(Pad(columns, parent));
            }
        }
    }

    /// <summary>
    /// The row of a nested clause: the parent's columns as they are and every nested clause's column NULL until it is
    /// read, so a query always finds all the declared columns.
    /// </summary>
    /// <param name="columns">The declared columns.</param>
    /// <param name="parent">The parent's column values.</param>
    /// <returns>The row.</returns>
    private static Dictionary<string, object> Pad(
        IReadOnlyList<JsonTableColumnNode> columns, Dictionary<string, object> parent)
    {
        var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            if (column.Kind != JsonTableColumnNode.JsonTableColumnKind.Nested)
            {
                row[column.Name] = parent[column.Name];
                continue;
            }

            foreach (string name in column.AllNames())
            {
                row[name] = DBNull.Value;
            }
        }

        return row;
    }

    /// <summary>
    /// The items a column path selects from one row item, or none when the path selects nothing or cannot be read
    /// (a column's own <c>ON ERROR</c> default is NULL, not the statement's failure).
    /// </summary>
    /// <param name="item">The row item.</param>
    /// <param name="path">The column path.</param>
    /// <param name="maximum">The most items the column reads: one for a value, an ordinality or an existence column.</param>
    /// <returns>The selected items.</returns>
    private static List<JsonElement> SelectItems(JsonElement item, string path, int maximum)
    {
        var items = new List<JsonElement>();
        if (path.Trim().Length == 0)
        {
            return items;
        }

        try
        {
            foreach (var match in JsonAnsiFunctions.Select(item, JsonAnsiFunctions.NormalizePath(path)))
            {
                items.Add(match.Element);
                if (items.Count >= maximum)
                {
                    break;
                }
            }
        }
        catch (JsonAnsiFunctions.JsonAnsiError)
        {
            // A path the evaluator cannot read answers NULL for this column rather than failing the statement.
            items.Clear();
        }

        return items;
    }

    /// <summary>
    /// One declared column's value for one row item: the <c>FOR ORDINALITY</c> position, 1 or 0 for an <c>EXISTS</c>
    /// column, and a value column's item converted to its declared data type.
    /// </summary>
    /// <param name="item">The row item.</param>
    /// <param name="column">The declared column.</param>
    /// <param name="ordinal">The row's 1-based position.</param>
    /// <returns>The value, or <see cref="DBNull.Value"/> for SQL NULL.</returns>
    private static object ColumnValue(JsonElement item, JsonTableColumnNode column, long ordinal)
    {
        switch (column.Kind)
        {
            case JsonTableColumnNode.JsonTableColumnKind.Ordinality:
                return ordinal;
            case JsonTableColumnNode.JsonTableColumnKind.Exists:
                return SelectItems(item, column.Path, 1).Count > 0 ? 1L : 0L;
            default:
                var items = SelectItems(item, column.Path, 1);
                if (items.Count == 0)
                {
                    return DBNull.Value;
                }

                try
                {
                    return JsonAnsiFunctions.ConvertScalar(items[0], column.TypeName, "json_table", column.Path) ??
                        DBNull.Value;
                }
                catch (JsonAnsiFunctions.JsonAnsiError)
                {
                    // A column's own ON ERROR default is NULL, as SQL:2023 specifies for a JSON_TABLE column.
                    return DBNull.Value;
                }
        }
    }
}
