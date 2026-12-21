// <copyright file="SqlPragma.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using SharpCoreDB.Interfaces;

/// <summary>
/// SQLite's <c>PRAGMA table_info(name)</c> — the schema-discovery route a client reaches for before it knows
/// about <see cref="IMetadataProvider"/>, and the one FluentMigrator's <c>ColumnExists</c> / <c>DefaultValueExists</c>
/// use. Issue #546: directory storage answered it with
/// <c>Unsupported SQL statement: PRAGMA TABLE_INFO('PEOPLE')</c> while single-file storage already answered it,
/// so the same query worked or failed depending on the storage layout.
/// <para>
/// The row shape is SQLite's: <c>cid, name, type, notnull, dflt_value, pk</c>, in that order, with
/// <c>dflt_value</c> = <see cref="DBNull.Value"/> when the column has no default and <c>pk</c> = the 1-based
/// position in the primary key (0 for a column that is not part of it). Hidden internal columns
/// (<c>_rowid</c>) are not listed, exactly as SQLite omits <c>rowid</c>.
/// </para>
/// </summary>
internal static class SqlPragma
{
    /// <summary>
    /// Matches <c>PRAGMA table_info(name)</c>, <c>PRAGMA table_info = name</c> and the schema-qualified forms,
    /// with or without quotes around the name.
    /// </summary>
    private static readonly Regex TableInfoRegex = new(
        @"^PRAGMA\s+table_info\s*(?:\(\s*(?<paren>[^)]*)\s*\)|=\s*(?<equals>[^\s;]+))\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>Whether the statement is a PRAGMA at all, so a caller can name an unsupported one.</summary>
    /// <param name="sql">The statement text.</param>
    /// <returns><c>true</c> for a PRAGMA statement.</returns>
    internal static bool IsPragma(string sql) =>
        sql.AsSpan().TrimStart().StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Answers <c>PRAGMA table_info(name)</c>. A statement that is not that pragma returns <c>false</c>; a
    /// pragma naming a table that does not exist returns <c>true</c> with no rows, which is what SQLite does.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <param name="tables">The engine's tables.</param>
    /// <param name="rows">The rows, when this is a <c>table_info</c> pragma.</param>
    /// <returns><c>true</c> when the statement was answered here.</returns>
    internal static bool TryExecuteTableInfo(
        string sql,
        IReadOnlyDictionary<string, ITable> tables,
        out List<Dictionary<string, object>> rows)
    {
        rows = [];
        var match = TableInfoRegex.Match(sql.Trim());
        if (!match.Success)
        {
            return false;
        }

        var nameGroup = match.Groups["paren"].Success ? match.Groups["paren"] : match.Groups["equals"];
        var tableName = ReadName(nameGroup.Value);
        if (tableName.Length > 0 && TryResolveTable(tables, tableName, out var table))
        {
            rows = BuildTableInfo(table, tableName);
        }

        return true;
    }

    /// <summary>
    /// Builds SQLite's <c>table_info</c> rows for one table. Used by both storage layouts, so the two modes
    /// cannot report a different schema for the same DDL.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="tableName">The name to report (the resolved name, not the caller's text).</param>
    /// <returns>One row per visible column, in cid order.</returns>
    internal static List<Dictionary<string, object>> BuildTableInfo(ITable table, string tableName)
    {
        ArgumentNullException.ThrowIfNull(table);

        var columns = table.Columns;
        var primaryKeyOrdinals = table.PrimaryKeyOrdinals;
        var rows = new List<Dictionary<string, object>>(columns.Count);

        for (int i = 0; i < columns.Count; i++)
        {
            // The injected ULID key is a storage detail (SQLite does not list rowid either).
            if ((table.HasInternalRowId &&
                    string.Equals(columns[i], SharpCoreDB.Constants.PersistenceConstants.InternalRowIdColumnName, StringComparison.Ordinal)) ||
                SharpCoreDB.Constants.PersistenceConstants.IsVirtualRowIdColumnName(columns[i]))
            {
                continue;
            }

            int pkPosition = 0;
            for (int k = 0; k < primaryKeyOrdinals.Count; k++)
            {
                if (primaryKeyOrdinals[k] == i)
                {
                    pkPosition = k + 1;
                    break;
                }
            }

            var type = i < table.ColumnTypes.Count ? table.ColumnTypes[i] : DataType.String;
            bool notNull = i < table.IsNotNull.Count && table.IsNotNull[i];
            object? defaultValue = i < table.DefaultValues.Count ? table.DefaultValues[i] : null;

            rows.Add(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["cid"] = i,
                ["name"] = columns[i],
                ["type"] = SqlTypeName(type),
                ["notnull"] = notNull ? 1 : 0,
                ["dflt_value"] = defaultValue ?? DBNull.Value,
                ["pk"] = pkPosition,
            });
        }

        return rows;
    }

    /// <summary>The SQLite type name reported for a column type, as <c>table_info</c> spells it.</summary>
    /// <param name="type">The column type.</param>
    /// <returns>The type name.</returns>
    internal static string SqlTypeName(DataType type) => type switch
    {
        DataType.Integer => "INTEGER",
        DataType.Long => "BIGINT",
        DataType.Real => "REAL",
        DataType.Decimal => "DECIMAL",
        DataType.DateTime => "DATETIME",
        DataType.Blob => "BLOB",
        DataType.Boolean => "BOOLEAN",
        DataType.Guid => "TEXT",
        _ => "TEXT",
    };

    /// <summary>
    /// Reads the table name out of a pragma argument: strips one layer of SQLite quoting and an optional
    /// <c>main.</c>/<c>temp.</c> schema prefix.
    /// </summary>
    private static string ReadName(string text)
    {
        var value = text.Trim();
        int dot = value.LastIndexOf('.');
        if (dot >= 0 && dot < value.Length - 1)
        {
            value = value[(dot + 1)..].Trim();
        }

        if (value.Length >= 2)
        {
            char first = value[0];
            char last = value[^1];
            if ((first == '\'' && last == '\'') || (first == '"' && last == '"') ||
                (first == '`' && last == '`') || (first == '[' && last == ']'))
            {
                value = value[1..^1];
            }
        }

        return value.Trim();
    }

    private static bool TryResolveTable(IReadOnlyDictionary<string, ITable> tables, string name, out ITable table)
    {
        if (tables.TryGetValue(name, out table!))
        {
            return true;
        }

        foreach (var pair in tables)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                table = pair.Value;
                return true;
            }
        }

        table = null!;
        return false;
    }
}
