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

    private string BuildTsqlIndexRows()
    {
        var rows = new List<string>();
        int objectId = 1;
        foreach (var pair in tables)
        {
            int indexId = 1;
            foreach (var index in pair.Value.RegisteredIndexDefinitions)
            {
                rows.Add(
                    $"SELECT {ParameterBinder.FormatParameter(index.Name)} AS name, {objectId} AS object_id, " +
                    $"{indexId} AS index_id, {ParameterBinder.FormatParameter(index.Kind ?? "HASH")} AS type_desc, " +
                    $"{(index.IsUnique ? 1 : 0)} AS is_unique, {ParameterBinder.FormatParameter(pair.Key)} AS table_name");
                indexId++;
            }

            objectId++;
        }

        return rows.Count == 0 ? TsqlEmptyCatalog : string.Join(TsqlUnionAll, rows);
    }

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
