// <copyright file="SqlPragma.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Linq;
using SharpCoreDB.DataStructures;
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
    internal static string ResolveArgument(string argument, IReadOnlyDictionary<string, object?>? parameters)
    {
        var value = argument.Trim();
        if (value.Length == 0)
        {
            return string.Empty;
        }

        if ((value is "?" or "$1") && parameters is not null && parameters.Count == 1)
        {
            return parameters.Values.FirstOrDefault()?.ToString() ?? string.Empty;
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

    internal static string ToSqlLiteral(object? value) => value switch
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
    /// <para>
    /// A table that keeps its CREATE TABLE text (<see cref="ITable.CreateSql"/>) reports what that text declares, as
    /// SQLite does: the declared type as written (<c>INT</c>, <c>VARCHAR(20)</c>, empty when none), <c>notnull</c> only
    /// for a declared NOT NULL (a primary key is not NOT NULL unless it says so), the DEFAULT as written
    /// (<c>'x'</c>, <c>1 + 2</c>, <c>CURRENT_TIMESTAMP</c>) and each column's position in the primary key, a composite
    /// key's included. A table without the text reports what its columns describe. <c>cid</c> counts the visible
    /// columns from 0.
    /// </para>
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="tableName">The name to report (the resolved name, not the caller's text).</param>
    /// <returns>One row per visible column, in cid order.</returns>
    internal static List<Dictionary<string, object>> BuildTableInfo(ITable table, string tableName)
    {
        ArgumentNullException.ThrowIfNull(table);

        var declared = SqliteSchemaText.ParseTable(table.CreateSql);
        var columns = table.Columns;
        var primaryKeyOrdinals = table.PrimaryKeyOrdinals;
        var rows = new List<Dictionary<string, object>>(columns.Count);
        int cid = 0;
        for (int i = 0; i < columns.Count; i++)
        {
            // The injected ULID key is a storage detail (SQLite does not list rowid either).
            if (IsHiddenColumn(table, columns[i]))
            {
                continue;
            }

            var column = declared?.Columns.Find(c => c.Name.Equals(columns[i], StringComparison.OrdinalIgnoreCase));
            object type;
            object notNull;
            object defaultValue;
            object pk;
            if (column is not null)
            {
                type = column.Type;
                notNull = column.NotNull ? 1 : 0;
                defaultValue = (object?)column.DefaultText ?? DBNull.Value;
                pk = declared!.PrimaryKey.FindIndex(k => k.Equals(column.Name, StringComparison.OrdinalIgnoreCase)) + 1;
            }
            else
            {
                type = SqlTypeName(i < table.ColumnTypes.Count ? table.ColumnTypes[i] : DataType.String);
                notNull = i < table.IsNotNull.Count && table.IsNotNull[i] ? 1 : 0;
                defaultValue = DefaultText(table, i) ?? (object)DBNull.Value;
                pk = primaryKeyOrdinals.ToList().IndexOf(i) + 1;
            }

            rows.Add(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["cid"] = cid++,
                ["name"] = columns[i],
                ["type"] = type,
                ["notnull"] = notNull,
                ["dflt_value"] = defaultValue,
                ["pk"] = pk,
            });
        }

        return rows;
    }

    /// <summary>
    /// SQLite's <c>index_list</c> rows for a table: <c>seq, name, unique, origin, partial</c>, newest index first. The
    /// automatic indexes of its PRIMARY KEY (<c>origin = 'pk'</c>, not for an INTEGER PRIMARY KEY, which is the rowid)
    /// and UNIQUE constraints (<c>'u'</c>) are named <c>sqlite_autoindex_&lt;table&gt;_&lt;n&gt;</c> as SQLite names them;
    /// a CREATE INDEX is <c>'c'</c>. No index is partial: a <c>CREATE INDEX … WHERE</c> is refused (issue #936), so
    /// <c>partial</c> is always 0.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="tableName">The table's name.</param>
    /// <returns>The rows.</returns>
    internal static List<Dictionary<string, object>> BuildIndexList(ITable table, string tableName)
    {
        var indexes = Indexes(table, tableName);
        var rows = new List<Dictionary<string, object>>(indexes.Count);
        for (int i = indexes.Count - 1; i >= 0; i--)
        {
            var index = indexes[i];
            rows.Add(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["seq"] = rows.Count,
                ["name"] = index.Name,
                ["unique"] = index.Unique ? 1 : 0,
                ["origin"] = index.Origin,
                ["partial"] = index.Partial ? 1 : 0,
            });
        }

        return rows;
    }

    /// <summary>
    /// <c>PRAGMA index_usage('table')</c> / <c>pragma_index_usage('table')</c> rows for one table (issue #933):
    /// <c>index_name, index_type, is_primary, seeks, scans, rows_returned, last_used</c> — one row per catalogue index,
    /// including the never-used ones (zeros and a <c>NULL</c> <c>last_used</c>). The counters are in-memory per handle
    /// and reset when the database is opened; this pragma is SharpCoreDB's, not SQLite's.
    /// </summary>
    /// <param name="table">The table whose catalogue indexes are reported.</param>
    /// <returns>The rows, in catalogue order.</returns>
    internal static List<Dictionary<string, object>> BuildIndexUsage(ITable table)
    {
        var rows = new List<Dictionary<string, object>>();
        foreach (var (indexName, _, indexType, isPrimaryKey) in IndexCatalog.DistinctIndexes(table))
        {
            var usage = table.GetIndexUsage(indexName);
            rows.Add(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["index_name"] = indexName,
                ["index_type"] = indexType,
                ["is_primary"] = isPrimaryKey ? "YES" : "NO",
                ["seeks"] = usage.Seeks,
                ["scans"] = usage.Scans,
                ["rows_returned"] = usage.RowsReturned,
                ["last_used"] = usage.LastUsedUtc?.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture)!,
            });
        }

        return rows;
    }

    /// <summary>
    /// SQLite's <c>index_info</c> rows for an index: <c>seqno, cid, name</c>, one per indexed column in index order.
    /// Empty when no table has an index of that name.
    /// </summary>
    /// <param name="tables">The engine's tables.</param>
    /// <param name="indexName">The index name.</param>
    /// <returns>The rows.</returns>
    internal static List<Dictionary<string, object>> BuildIndexInfo(IReadOnlyDictionary<string, ITable> tables, string indexName)
    {
        foreach (var (tableName, table) in tables)
        {
            var index = Indexes(table, tableName).Find(i => i.Name.Equals(indexName, StringComparison.OrdinalIgnoreCase));
            if (index is null)
            {
                continue;
            }

            var visible = VisibleColumns(table);
            var rows = new List<Dictionary<string, object>>(index.Columns.Count);
            foreach (var column in index.Columns)
            {
                rows.Add(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                {
                    ["seqno"] = rows.Count,
                    ["cid"] = visible.FindIndex(c => c.Equals(column, StringComparison.OrdinalIgnoreCase)),
                    ["name"] = column,
                });
            }

            return rows;
        }

        return [];
    }

    /// <summary>
    /// SQLite's <c>foreign_key_list</c> rows for a table: <c>id, seq, table, from, to, on_update, on_delete, match</c>, the
    /// last declared key first (id 0), one row per column of a composite key. <c>to</c> is NULL when the reference names
    /// no column (it is the parent's primary key).
    /// </summary>
    /// <param name="table">The table.</param>
    /// <returns>The rows.</returns>
    internal static List<Dictionary<string, object>> BuildForeignKeyList(ITable table)
    {
        var keys = SqliteSchemaText.ParseTable(table.CreateSql)?.ForeignKeys
            ?? [.. table.ForeignKeys.Select(static k => new DeclaredForeignKey(
                k.ReferencedTable,
                [k.ColumnName],
                string.IsNullOrEmpty(k.ReferencedColumn) ? [] : [k.ReferencedColumn],
                ActionText(k.OnUpdate),
                ActionText(k.OnDelete)))];
        var rows = new List<Dictionary<string, object>>();
        for (int id = 0; id < keys.Count; id++)
        {
            var key = keys[keys.Count - 1 - id];
            for (int seq = 0; seq < key.From.Count; seq++)
            {
                rows.Add(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                {
                    ["id"] = id,
                    ["seq"] = seq,
                    ["table"] = key.Parent,
                    ["from"] = key.From[seq],
                    ["to"] = seq < key.To.Count ? key.To[seq] : DBNull.Value,
                    ["on_update"] = key.OnUpdate,
                    ["on_delete"] = key.OnDelete,
                    ["match"] = "NONE",
                });
            }
        }

        return rows;
    }

    /// <summary>
    /// A table's indexes in creation order, as SQLite numbers and lists them: the automatic indexes of its PRIMARY KEY
    /// and UNIQUE constraints first, then each CREATE INDEX.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="tableName">The table's name, which the automatic index names carry.</param>
    /// <returns>The indexes.</returns>
    internal static List<SchemaIndex> Indexes(ITable table, string tableName)
    {
        var indexes = new List<SchemaIndex>();
        foreach (var (origin, columns) in AutoIndexKeys(table))
        {
            indexes.Add(new SchemaIndex(
                $"sqlite_autoindex_{tableName}_{indexes.Count + 1}", columns, true,
                origin == AutoIndexOrigin.PrimaryKey ? "pk" : "u", false, null));
        }

        foreach (var definition in table.RegisteredIndexDefinitions)
        {
            if (definition is not { Name: { Length: > 0 } name, Columns.Count: > 0 } ||
                string.Equals(definition.Kind, PersistedIndexDto.VectorKind, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var sql = SqliteSchemaText.Normalize(definition.Sql) ?? definition.Sql;
            // Issue #936: a CREATE INDEX … WHERE is refused, so no index this engine declares is partial. A definition
            // that still carries a WHERE clause was registered before the refusal and its filter is not honoured —
            // reporting partial = 1 for it described an index that does not exist.
            indexes.Add(new SchemaIndex(name, definition.Columns, definition.IsUnique, "c", false, sql));
        }

        return indexes;
    }

    /// <summary>The visible columns of a table, in order: the hidden storage columns left out.</summary>
    /// <param name="table">The table.</param>
    /// <returns>The column names.</returns>
    internal static List<string> VisibleColumns(ITable table) =>
        [.. table.Columns.Where(c => !IsHiddenColumn(table, c))];

    /// <summary>The column's declared type as table_info reports it.</summary>
    /// <param name="table">The table.</param>
    /// <param name="columnName">The column name.</param>
    /// <returns>The declared type, or the engine's type name when the table keeps no CREATE text.</returns>
    internal static string DeclaredType(ITable table, string columnName)
    {
        if (DeclaredTypeOrNull(table, columnName) is { } declared)
        {
            return declared;
        }

        int ordinal = table.Columns.FindIndex(c => c.Equals(columnName, StringComparison.OrdinalIgnoreCase));
        return ordinal >= 0 && ordinal < table.ColumnTypes.Count ? SqlTypeName(table.ColumnTypes[ordinal]) : string.Empty;
    }

    /// <summary>
    /// The column's declared type text exactly as the table's stored <c>CREATE TABLE</c> wrote it — its size argument
    /// included (<c>VECTOR(3)</c>, <c>VARCHAR(20)</c>) — or <see langword="null"/> when the table keeps no declaration
    /// for that column.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="columnName">The column name.</param>
    /// <returns>The declared type text, or <see langword="null"/>.</returns>
    /// <remarks>
    /// One reader for both storage layouts and for <see cref="ITable.GetDeclaredColumnType"/> (issue #1056): the
    /// declaration is the only place a <c>VECTOR(n)</c> column's dimension survives while the column is still empty.
    /// </remarks>
    internal static string? DeclaredTypeOrNull(ITable table, string columnName) =>
        SqliteSchemaText.ParseTable(table.CreateSql)?.Columns
            .Find(c => c.Name.Equals(columnName, StringComparison.OrdinalIgnoreCase))?.Type;

    private static IEnumerable<(AutoIndexOrigin Origin, List<string> Columns)> AutoIndexKeys(ITable table)
    {
        if (SqliteSchemaText.ParseTable(table.CreateSql) is { } declared)
        {
            foreach (var (origin, columns) in declared.AutoIndexes)
            {
                // An INTEGER PRIMARY KEY is the rowid: SQLite gives it no index.
                bool rowIdKey = origin == AutoIndexOrigin.PrimaryKey && columns.Count == 1 &&
                    SqliteSchemaText.IsRowIdType(declared.Columns.Find(
                        c => c.Name.Equals(columns[0], StringComparison.OrdinalIgnoreCase))?.Type);
                if (!rowIdKey)
                {
                    yield return (origin, columns);
                }
            }

            yield break;
        }

        foreach (var unique in table.UniqueConstraints)
        {
            yield return (AutoIndexOrigin.Unique, unique);
        }
    }

    private static string ActionText(FkAction action) => action switch
    {
        FkAction.Cascade => "CASCADE",
        FkAction.SetNull => "SET NULL",
        FkAction.Restrict => "RESTRICT",
        _ => "NO ACTION",
    };

    /// <summary>A column's default as SQL text, for a table without CREATE text: its expression, or its value as a literal.</summary>
    private static string? DefaultText(ITable table, int ordinal)
    {
        if (ordinal < table.DefaultExpressions.Count && table.DefaultExpressions[ordinal] is { } expression)
        {
            return expression;
        }

        return ordinal < table.DefaultValues.Count && table.DefaultValues[ordinal] is { } value and not DBNull
            ? ToSqlLiteral(value)
            : null;
    }

    private static bool IsHiddenColumn(ITable table, string column) =>
        (table.HasInternalRowId &&
            string.Equals(column, SharpCoreDB.Constants.PersistenceConstants.InternalRowIdColumnName, StringComparison.Ordinal)) ||
        SharpCoreDB.Constants.PersistenceConstants.IsVirtualRowIdColumnName(column);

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
    /// Reads the table name out of a pragma argument: a string literal holds the name as text; otherwise each part of a
    /// dotted name is unquoted on its own, so <c>sales.orders</c>, <c>"sales"."orders"</c> and <c>'sales.orders'</c>
    /// all name the table registered as <c>sales.orders</c> (issue #874). SQLite's database prefix (<c>main.</c>,
    /// <c>temp.</c>) and the default schema (<c>public.</c>) are dropped, as an unqualified table lives there.
    /// </summary>
    private static string ReadName(string text)
    {
        var value = text.Trim();
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
        {
            value = value[1..^1].Replace("''", "'", StringComparison.Ordinal).Trim();
        }

        var name = QualifiedName.Normalize(value);
        return QualifiedName.ExplicitSchema(name) is { } schema && UnqualifyingPrefixes.Contains(schema)
            ? name[(schema.Length + 1)..]
            : name;
    }

    private static readonly FrozenSet<string> UnqualifyingPrefixes =
        new[] { "main", "temp", QualifiedName.DefaultSchema }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static bool TryResolveTable(IReadOnlyDictionary<string, ITable> tables, string name, out ITable table)
    {
        if (tables.TryGetValue(name, out table!))
        {
            return true;
        }

        var match = tables.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase));
        if (match.Key is not null)
        {
            table = match.Value;
            return true;
        }

        table = null!;
        return false;
    }
}

/// <summary>An index as SQLite's schema reports it.</summary>
/// <param name="Name">The index name.</param>
/// <param name="Columns">The indexed columns, in index order.</param>
/// <param name="Unique">Whether the index is unique.</param>
/// <param name="Origin"><c>pk</c>, <c>u</c> or <c>c</c>: a PRIMARY KEY, a UNIQUE constraint or a CREATE INDEX.</param>
/// <param name="Partial">Whether the index has a WHERE clause.</param>
/// <param name="Sql">The stored CREATE INDEX text; null for an automatic index.</param>
internal sealed record SchemaIndex(string Name, List<string> Columns, bool Unique, string Origin, bool Partial, string? Sql);
