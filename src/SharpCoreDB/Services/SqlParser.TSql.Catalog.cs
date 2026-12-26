// <copyright file="SqlParser.TSql.Catalog.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Text.RegularExpressions;

/// <summary>SqlParser partial: T-SQL UPDATE ... FROM helpers and sys.* catalog rewrites.</summary>
public partial class SqlParser
{
    private const string TsqlEmptyCatalog = "SELECT NULL AS name WHERE 1 = 0";
    private const string TsqlUnionAll = " UNION ALL ";

    private static readonly Regex TsqlSysCatalogPattern = new(
        @"\bFROM\s+(?:\[sys\]|sys)\s*\.\s*(?<view>\[tables\]|tables|\[columns\]|columns|\[objects\]|objects|\[views\]|views|\[indexes\]|indexes|\[procedures\]|procedures|\[schemas\]|schemas|\[databases\]|databases|\[types\]|types)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static string BuildTsqlUpdateFrom(Match match, TsqlJoinInfo join)
    {
        string targetAlias = NullIfEmpty(match.Groups["talias"].Value) ?? join.TargetAlias ?? join.Target;
        string where = match.Groups["where"].Success ? match.Groups["where"].Value.Trim() : string.Empty;
        string condition = ReplaceTsqlAlias(join.Condition, targetAlias, join.Target, join.TargetAlias);
        if (where.Length > 0 && !string.Equals(where, join.Condition, StringComparison.OrdinalIgnoreCase))
        {
            condition += " AND (" + ReplaceTsqlAlias(where, targetAlias, join.Target, join.TargetAlias) + ")";
        }

        var assignments = new List<string>();
        foreach (string assignment in SqlInPredicate.SplitTopLevelComma(match.Groups["set"].Value))
        {
            int equals = FindTopLevelEquals(assignment);
            if (equals < 0)
            {
                return match.Value;
            }

            string column = assignment[..equals].Trim();
            int dot = column.LastIndexOf('.');
            if (dot >= 0)
            {
                column = column[(dot + 1)..];
            }

            column = UnquoteTsqlIdentifier(column);
            string rhs = ReplaceTsqlAlias(assignment[(equals + 1)..].Trim(), targetAlias, join.Target, join.TargetAlias);
            string sourceAlias = join.SourceAlias is null ? string.Empty : " " + join.SourceAlias;
            assignments.Add($"{column} = (SELECT {rhs} FROM {join.Source}{sourceAlias} WHERE {condition})");
        }

        string existsAlias = join.SourceAlias is null ? string.Empty : " " + join.SourceAlias;
        return $"UPDATE {join.Target} SET {string.Join(", ", assignments)} WHERE EXISTS (SELECT 1 FROM {join.Source}{existsAlias} WHERE {condition})";
    }

    private static int FindTopLevelEquals(string text)
    {
        int depth = 0;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '"')
            {
                i = SkipTsqlQuoted(text, i, c);
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
            }
            else if (c == '=' && depth == 0)
            {
                return i;
            }

            i++;
        }

        return -1;
    }

    private static string ReplaceTsqlAlias(string condition, string alias, string target, string? targetAlias)
    {
        string result = Regex.Replace(
            condition,
            @"(?<![\w])" + Regex.Escape(alias) + @"\s*\.",
            target + ".",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
        if (targetAlias is not null && !string.Equals(alias, targetAlias, StringComparison.OrdinalIgnoreCase))
        {
            result = Regex.Replace(
                result,
                @"(?<![\w])" + Regex.Escape(targetAlias) + @"\s*\.",
                target + ".",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(1));
        }

        return result;
    }

    private static string UnquoteTsqlIdentifier(string value)
    {
        string text = value.Trim();
        if (text.Length >= 2 && ((text[0] == '[' && text[^1] == ']') || (text[0] == '"' && text[^1] == '"')))
        {
            return text[1..^1];
        }

        return text;
    }

    private string RewriteTsqlSystemCatalogs(string sql)
    {
        if (!sql.Contains("sys.", StringComparison.OrdinalIgnoreCase) &&
            !sql.Contains("[sys]", StringComparison.OrdinalIgnoreCase))
        {
            return sql;
        }

        return TsqlSysCatalogPattern.Replace(sql, match =>
        {
            string view = UnquoteTsqlIdentifier(match.Groups["view"].Value).ToLowerInvariant();
            return "FROM (" + BuildTsqlCatalogQuery(view) + ")";
        });
    }

    private string BuildTsqlCatalogQuery(string view) => view switch
    {
        "tables" => BuildTsqlObjectRows(includeColumns: false, includeViews: false),
        "objects" => BuildTsqlObjectRows(includeColumns: false, includeViews: true),
        "columns" => BuildTsqlObjectRows(includeColumns: true, includeViews: false),
        "views" => BuildTsqlViewRows(),
        "indexes" => BuildTsqlIndexRows(),
        "procedures" => BuildTsqlProcedureRows(),
        "schemas" => "SELECT 1 AS schema_id, 'dbo' AS name UNION ALL SELECT 4 AS schema_id, 'sys' AS name UNION ALL SELECT 3 AS schema_id, 'INFORMATION_SCHEMA' AS name",
        "databases" => "SELECT 1 AS database_id, 'master' AS name UNION ALL SELECT 2 AS database_id, 'SharpCoreDB' AS name",
        "types" => "SELECT 'int' AS name, 56 AS system_type_id UNION ALL SELECT 'bigint' AS name, 127 AS system_type_id UNION ALL SELECT 'nvarchar' AS name, 231 AS system_type_id UNION ALL SELECT 'datetime' AS name, 61 AS system_type_id UNION ALL SELECT 'bit' AS name, 104 AS system_type_id UNION ALL SELECT 'float' AS name, 62 AS system_type_id UNION ALL SELECT 'decimal' AS name, 106 AS system_type_id UNION ALL SELECT 'uniqueidentifier' AS name, 36 AS system_type_id UNION ALL SELECT 'varbinary' AS name, 165 AS system_type_id",
        _ => TsqlEmptyCatalog,
    };

    private string BuildTsqlObjectRows(bool includeColumns, bool includeViews)
    {
        var rows = new List<string>();
        int objectId = 1;
        foreach (var pair in tables)
        {
            if (includeColumns)
            {
                AddTsqlColumnRows(rows, pair.Key, pair.Value, objectId);
            }
            else
            {
                rows.Add(
                    $"SELECT {ParameterBinder.FormatParameter(pair.Key)} AS name, {objectId} AS object_id, " +
                    "1 AS schema_id, 'dbo' AS schema_name, 'U' AS type, 'USER_TABLE' AS type_desc, 0 AS is_ms_shipped");
            }

            objectId++;
        }

        if (includeViews)
        {
            foreach (var view in GetRegisteredViews())
            {
                rows.Add(
                    $"SELECT {ParameterBinder.FormatParameter(view.Name)} AS name, {objectId} AS object_id, " +
                    "1 AS schema_id, 'dbo' AS schema_name, 'V' AS type, 'VIEW' AS type_desc, 0 AS is_ms_shipped");
                objectId++;
            }
        }

        return rows.Count == 0
            ? TsqlEmptyCatalog
            : string.Join(TsqlUnionAll, rows);
    }

    private string BuildTsqlViewRows()
    {
        var rows = new List<string>();
        int objectId = tables.Count + 1;
        foreach (var view in GetRegisteredViews())
        {
            rows.Add(
                $"SELECT {ParameterBinder.FormatParameter(view.Name)} AS name, {objectId} AS object_id, " +
                "1 AS schema_id, 'dbo' AS schema_name, 'V' AS type, 'VIEW' AS type_desc, 0 AS is_ms_shipped");
            objectId++;
        }

        return rows.Count == 0 ? TsqlEmptyCatalog : string.Join(TsqlUnionAll, rows);
    }

    /// <summary>
    /// <c>sys.indexes</c> in SQL Server's shape (issue #937): the primary key's index as <c>index_id</c> 1 with
    /// <c>type_desc</c> <c>CLUSTERED</c> and <c>is_primary_key</c> 1, every declared index from <c>index_id</c> 2 with
    /// <c>NONCLUSTERED</c>, and the <c>index_id</c> 0 <c>HEAP</c> row SQL Server reports for a table that has no
    /// primary key. The rows come from <see cref="IndexCatalog.DistinctDefinitions"/> — the same source
    /// <c>information_schema.indexes</c> reads — so the two views agree on which indexes exist, over which columns and
    /// whether they are unique; the engine kind (HASH, BTREE, a vector algorithm) stays on
    /// <c>information_schema.indexes.index_type</c> and in <c>sqlite_master.sql</c>.
    /// </summary>
    private string BuildTsqlIndexRows()
    {
        var rows = new List<string>();
        int objectId = 1;
        foreach (var pair in tables)
        {
            bool hasPrimaryKey = false;
            int nextIndexId = 2; // 0 is the heap, 1 the clustered index: SQL Server numbers nonclustered indexes from 2
            foreach (var (indexName, _, _, isUnique, isPrimaryKey) in IndexCatalog.DistinctDefinitions(pair.Value))
            {
                if (isPrimaryKey)
                {
                    // A keyless table's hidden `_rowid` is the engine's storage key, not a key the user declared:
                    // SQL Server reports such a table as a heap (index_id 0), so the internal row is not an index row.
                    if (Constants.PersistenceConstants.IsHiddenInternalColumnName(indexName))
                    {
                        continue;
                    }

                    hasPrimaryKey = true;
                    rows.Add(BuildTsqlIndexRow(pair.Key, objectId, 1, indexName, 1, "CLUSTERED", isUnique, 1, 0));
                    continue;
                }

                int uniqueConstraint = IsTsqlUniqueConstraint(pair.Value, indexName) ? 1 : 0;
                rows.Add(BuildTsqlIndexRow(
                    pair.Key, objectId, nextIndexId++, indexName, 2, "NONCLUSTERED", isUnique, 0, uniqueConstraint));
            }

            if (!hasPrimaryKey)
            {
                // SQL Server reports a table without a clustered index as a heap: one row, index_id 0, no name.
                rows.Add(BuildTsqlIndexRow(pair.Key, objectId, 0, null, 0, "HEAP", isUnique: false, 0, 0));
            }

            objectId++;
        }

        return rows.Count == 0 ? TsqlEmptyCatalog : string.Join(TsqlUnionAll, rows);
    }

    private static string BuildTsqlIndexRow(
        string tableName,
        int objectId,
        int indexId,
        string? indexName,
        int type,
        string typeDesc,
        bool isUnique,
        int isPrimaryKey,
        int isUniqueConstraint)
    {
        // The heap row has no name: NULL, as SQL Server reports it.
        string name = indexName is null ? "NULL" : ParameterBinder.FormatParameter(indexName);
        return $"SELECT {name} AS name, {objectId} AS object_id, {indexId} AS index_id, {type} AS type, " +
               $"{ParameterBinder.FormatParameter(typeDesc)} AS type_desc, {(isUnique ? 1 : 0)} AS is_unique, " +
               $"{isPrimaryKey} AS is_primary_key, {isUniqueConstraint} AS is_unique_constraint, 0 AS has_filter, " +
               "NULL AS filter_definition, 0 AS is_disabled, 0 AS fill_factor, " +
               $"{ParameterBinder.FormatParameter(tableName)} AS table_name";
    }

    /// <summary>Whether <paramref name="indexName"/> is the name a <c>CREATE TABLE</c> declared for a UNIQUE constraint.</summary>
    private static bool IsTsqlUniqueConstraint(Interfaces.ITable table, string indexName) =>
        DeclaredConstraintNames.TryGet(table) is { Count: > 0 } names
        && names.Any(pair => pair.Key.StartsWith("UNIQUE:", StringComparison.OrdinalIgnoreCase)
            && pair.Value.Equals(indexName, StringComparison.OrdinalIgnoreCase));

    private string BuildTsqlProcedureRows()
    {
        var rows = new List<string>();
        int objectId = tables.Count + GetRegisteredViews().Count + 1;
        foreach (var procedure in GetRegisteredProcedures())
        {
            rows.Add(
                $"SELECT {ParameterBinder.FormatParameter(procedure.Name)} AS name, {objectId} AS object_id, " +
                "1 AS schema_id, 'dbo' AS schema_name, 'P' AS type, 'SQL_STORED_PROCEDURE' AS type_desc, 0 AS is_ms_shipped");
            objectId++;
        }

        return rows.Count == 0 ? TsqlEmptyCatalog : string.Join(TsqlUnionAll, rows);
    }

    /// <summary>Resolves a table/view/procedure name to the deterministic T-SQL object id used by sys.*.</summary>
    internal int? GetTsqlObjectId(string name)
    {
        string normalized = UnquoteTsqlIdentifier(name);
        int dot = normalized.LastIndexOf('.');
        if (dot >= 0)
        {
            normalized = UnquoteTsqlIdentifier(normalized[(dot + 1)..]);
        }

        int id = 1;
        foreach (var pair in tables)
        {
            if (pair.Key.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                return id;
            }

            id++;
        }

        foreach (var view in GetRegisteredViews())
        {
            if (view.Name.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                return id;
            }

            id++;
        }

        foreach (var procedure in GetRegisteredProcedures())
        {
            if (procedure.Name.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                return id;
            }

            id++;
        }

        return null;
    }

    /// <summary>
    /// The name of the object a <c>sys.*</c> row was assigned — the inverse of <see cref="GetTsqlObjectId"/>, for
    /// T-SQL <c>OBJECT_NAME(object_id)</c> (issue #937): the join that turns <c>sys.index_columns</c> rows back into
    /// names. <see langword="null"/> for an id no object carries.
    /// </summary>
    internal string? GetTsqlObjectName(long objectId)
    {
        long id = 1;
        foreach (var pair in tables)
        {
            if (id == objectId)
            {
                return pair.Key;
            }

            id++;
        }

        foreach (var view in GetRegisteredViews())
        {
            if (id == objectId)
            {
                return view.Name;
            }

            id++;
        }

        foreach (var procedure in GetRegisteredProcedures())
        {
            if (id == objectId)
            {
                return procedure.Name;
            }

            id++;
        }

        return null;
    }

    /// <summary>
    /// The name of the column at a 1-based <paramref name="columnId"/> of the table an object id names — T-SQL
    /// <c>COL_NAME(object_id, column_id)</c> (issue #937). The numbering skips the hidden internal columns, as
    /// <c>sys.columns.column_id</c> does; <see langword="null"/> when the table or the column does not exist.
    /// </summary>
    internal string? GetTsqlColumnName(long objectId, long columnId)
    {
        long id = 1;
        foreach (var pair in tables)
        {
            if (id == objectId)
            {
                long columnNumber = 0;
                foreach (var column in pair.Value.Columns)
                {
                    if (Constants.PersistenceConstants.IsHiddenInternalColumnName(column))
                    {
                        continue;
                    }

                    if (++columnNumber == columnId)
                    {
                        return column;
                    }
                }

                return null;
            }

            id++;
        }

        return null;
    }

    /// <summary>The current database name exposed to T-SQL <c>DB_NAME()</c>.</summary>
    internal string GetTsqlDatabaseName() =>
        string.IsNullOrWhiteSpace(dbPath)
            ? "SharpCoreDB"
            : Path.GetFileNameWithoutExtension(dbPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    private static void AddTsqlColumnRows(List<string> rows, string tableName, Interfaces.ITable table, int objectId)
    {
        int columnId = 0;
        for (int i = 0; i < table.Columns.Count; i++)
        {
            string columnName = table.Columns[i];
            if (Constants.PersistenceConstants.IsHiddenInternalColumnName(columnName))
            {
                continue;
            }

            columnId++;
            string typeName = TsqlTypeName(i < table.ColumnTypes.Count ? table.ColumnTypes[i] : DataType.String);
            bool isIdentity = i < table.IsAuto.Count && table.IsAuto[i];
            rows.Add(
                $"SELECT {ParameterBinder.FormatParameter(columnName)} AS name, {objectId} AS object_id, " +
                $"{columnId} AS column_id, {ParameterBinder.FormatParameter(typeName)} AS data_type, " +
                $"1 AS is_nullable, {(isIdentity ? 1 : 0)} AS is_identity, " +
                $"{ParameterBinder.FormatParameter(tableName)} AS table_name");
        }
    }

    private static string TsqlTypeName(DataType type) => type switch
    {
        DataType.Integer => "int",
        DataType.Long => "bigint",
        DataType.Real => "float",
        DataType.Decimal => "decimal",
        DataType.Boolean => "bit",
        DataType.DateTime => "datetime",
        DataType.Blob => "varbinary",
        DataType.Guid => "uniqueidentifier",
        _ => "nvarchar",
    };
}
