// <copyright file="JsonColumnGuard.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SharpCoreDB.Interfaces;

/// <summary>
/// The declared <c>json</c> column type of SQL/JSON tier 4 (issue #957): <c>CREATE TABLE t(doc json)</c> is a TEXT
/// column (the engine affinity of <c>json</c> is <see cref="DataType.String"/>, as SQLite's JSON1 works on text) whose
/// values are validated on write with the tier-0 model's own test.
/// <para>
/// The declaration is the table's stored <c>CREATE TABLE</c> text — which every catalogue surface already reads for the
/// declared type — so both storage layouts answer the same thing, and a reopened database keeps the type. A value that
/// is not well-formed JSON is refused with SQLite's message (<see cref="JsonSqlFunctions.MalformedJson"/>); the
/// column's TEXT values are never rewritten.
/// </para>
/// </summary>
internal static class JsonColumnGuard
{
    /// <summary>The declared type name of a JSON column.</summary>
    private const string JsonTypeName = "JSON";

    /// <summary>
    /// The JSON columns of a table per table handle, keyed to the declaration they were read from so a schema change
    /// (ALTER TABLE … ADD COLUMN) re-reads it.
    /// </summary>
    private static readonly ConditionalWeakTable<ITable, CachedJsonColumns> Cache = new();

    /// <summary>The names of the table's declared <c>json</c> columns, in declaration order.</summary>
    /// <param name="table">The table.</param>
    /// <returns>The JSON column names; empty when the table declares none.</returns>
    internal static IReadOnlyList<string> JsonColumns(ITable table)
    {
        string? createSql = table.CreateSql;
        if (Cache.TryGetValue(table, out var cached) &&
            string.Equals(cached.CreateSql, createSql, StringComparison.Ordinal))
        {
            return cached.Columns;
        }

        var columns = new List<string>();
        if (SqliteSchemaText.ParseTable(createSql) is { } declared)
        {
            foreach (var column in declared.Columns)
            {
                if (IsJsonType(column.Type) &&
                    table.Columns.Exists(c => c.Equals(column.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    columns.Add(column.Name);
                }
            }
        }

        Cache.AddOrUpdate(table, new CachedJsonColumns(createSql, columns));
        return columns;
    }

    /// <summary>
    /// Refuses a row whose declared <c>json</c> column holds a value that is not well-formed JSON (issue #957): the
    /// write is refused before anything reaches storage, with the tier-0 message.
    /// </summary>
    /// <param name="table">The table the row is written to.</param>
    /// <param name="row">The row as it would be written.</param>
    /// <exception cref="InvalidOperationException">A JSON column's value is not well-formed JSON.</exception>
    internal static void ValidateRow(ITable table, IReadOnlyDictionary<string, object> row)
    {
        foreach (var column in JsonColumns(table))
        {
            if (!row.TryGetValue(column, out var value) || value is null or DBNull)
            {
                continue;
            }

            var text = value as string ?? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
            if (text is null || !JsonSqlFunctions.IsWellFormedJson(text))
            {
                throw new InvalidOperationException(
                    $"Column '{column}' is a json column and the value is not well-formed JSON: {JsonSqlFunctions.MalformedJson}");
            }
        }
    }

    /// <summary>Whether a declared type text names the <c>json</c> type (a size argument is ignored).</summary>
    /// <param name="declaredType">The declared type text.</param>
    /// <returns><see langword="true"/> for <c>json</c> / <c>JSON</c>.</returns>
    internal static bool IsJsonType(string? declaredType)
    {
        if (string.IsNullOrWhiteSpace(declaredType))
        {
            return false;
        }

        var text = declaredType.Trim();
        int sizeStart = text.IndexOf('(');
        if (sizeStart >= 0)
        {
            text = text[..sizeStart];
        }

        return text.Trim().Equals(JsonTypeName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The JSON columns read from one declaration text.</summary>
    /// <param name="CreateSql">The declaration the columns were read from.</param>
    /// <param name="Columns">The JSON column names.</param>
    private sealed record CachedJsonColumns(string? CreateSql, List<string> Columns);
}
