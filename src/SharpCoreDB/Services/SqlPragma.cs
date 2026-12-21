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

    /// <summary>
    /// SQLite's table-valued <c>pragma_table_info(name)</c> form. The argument is a quoted name, a bare name or a
    /// parameter; an optional alias is captured only when the next word is not a clause keyword.
    /// </summary>
    private static readonly Regex TableValuedInfoRegex = new(
        @"\bFROM\s+(?:(?:main|temp)\.)?pragma_table_info\s*\(\s*(?<arg>[^)]*)\s*\)" +
        @"(?:\s+(?:AS\s+)?(?<alias>(?!(?:WHERE|ORDER|GROUP|HAVING|LIMIT|OFFSET|JOIN|LEFT|RIGHT|INNER|CROSS|NATURAL|UNION|ON)\b)[A-Za-z_][A-Za-z0-9_]*))?",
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
    /// Rewrites <c>SELECT ... FROM pragma_table_info(name)</c> into a derived <c>VALUES</c> table carrying the same
    /// columns as <c>PRAGMA table_info</c>, so the normal SELECT/WHERE/ORDER/GROUP paths answer the table-valued form
    /// SQLite clients use.
    /// </summary>
    /// <param name="sql">The query text.</param>
    /// <param name="tables">The engine's tables.</param>
    /// <param name="parameters">The query parameters, when the argument is a placeholder.</param>
    /// <param name="rewritten">The rewritten query, when the table-valued function was found.</param>
    /// <returns><see langword="true"/> when the statement was rewritten.</returns>
    internal static bool TryRewriteTableValued(
        string sql,
        IReadOnlyDictionary<string, ITable> tables,
        IReadOnlyDictionary<string, object?>? parameters,
        out string rewritten)
    {
        rewritten = sql;
        var match = TableValuedInfoRegex.Match(sql);
        if (!match.Success)
        {
            return false;
        }

        var tableName = ResolveArgument(match.Groups["arg"].Value, parameters);
        List<Dictionary<string, object>> rows = [];
        if (tableName.Length > 0 && TryResolveTable(tables, tableName, out var table))
        {
            rows = BuildTableInfo(table, tableName);
        }

        var alias = match.Groups["alias"].Success ? match.Groups["alias"].Value : "pragma_table_info";
        var replacement = BuildTableValuedReplacement(rows, alias);
        rewritten = sql[..match.Index] + replacement + sql[(match.Index + match.Length)..];
        return true;
    }

    private static string BuildTableValuedReplacement(List<Dictionary<string, object>> rows, string alias)
    {
        if (rows.Count == 0)
        {
            return $"FROM (SELECT * FROM (VALUES (NULL, NULL, NULL, NULL, NULL, NULL)) AS _empty" +
                $"(cid, name, type, notnull, dflt_value, pk) WHERE 1 = 0) AS {alias}";
        }

        var values = new System.Text.StringBuilder();
        foreach (var row in rows)
        {
            if (values.Length > 0)
            {
                values.Append(", ");
            }

            values.Append('(');
            string[] columns = ["cid", "name", "type", "notnull", "dflt_value", "pk"];
            for (int i = 0; i < columns.Length; i++)
            {
                if (i > 0)
                {
                    values.Append(", ");
                }

                row.TryGetValue(columns[i], out var value);
                values.Append(ToSqlLiteral(value));
            }

            values.Append(')');
        }

        return $"FROM (VALUES {values}) AS {alias}(cid, name, type, notnull, dflt_value, pk)";
    }

    private static string ResolveArgument(string argument, IReadOnlyDictionary<string, object?>? parameters)
    {
        var value = argument.Trim();
        if (value.Length == 0)
        {
            return string.Empty;
        }

        if (value is "?" or "$1" && parameters is not null)
        {
            if (parameters.Count == 1)
            {
                return parameters.Values.FirstOrDefault()?.ToString() ?? string.Empty;
            }
        }

        if (value.StartsWith('$') && int.TryParse(value[1..], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int index) && parameters is not null)
        {
            return parameters.Values.Skip(Math.Max(0, index - 1)).FirstOrDefault()?.ToString() ?? string.Empty;
        }

        if ((value.StartsWith('@') || value.StartsWith(':')) && parameters is not null)
        {
            var key = value[1..];
            foreach (var (name, parameterValue) in parameters)
            {
                if (name.TrimStart('@', ':').Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    return parameterValue?.ToString() ?? string.Empty;
                }
            }
        }

        return ReadName(value);
    }

    private static string ToSqlLiteral(object? value) => value switch
    {
        null or DBNull => "NULL",
        bool b => b ? "1" : "0",
        byte[] => "NULL",
        string s => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'",
        IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => "'" + value.ToString()!.Replace("'", "''", StringComparison.Ordinal) + "'",
    };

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
