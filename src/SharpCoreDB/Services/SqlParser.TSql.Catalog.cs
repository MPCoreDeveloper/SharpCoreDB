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
        @"\b(?<prefix>FROM|JOIN)\s+(?:\[sys\]|sys)\s*\.\s*(?<view>\[tables\]|tables|\[columns\]|columns|\[objects\]|objects|\[views\]|views|\[indexes\]|indexes|\[index_columns\]|index_columns|\[key_constraints\]|key_constraints|\[procedures\]|procedures|\[schemas\]|schemas|\[databases\]|databases|\[types\]|types)",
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

            // A catalogue view is answered as a derived table wherever it appears — after FROM or after JOIN, so
            // `sys.index_columns ic JOIN sys.columns c ON …` (issue #937) reads like it does on SQL Server.
            return match.Groups["prefix"].Value + " (" + BuildTsqlCatalogQuery(view) + ")";
        });
    }

    private string BuildTsqlCatalogQuery(string view) => view switch
    {
        "tables" => BuildTsqlObjectRows(includeColumns: false, includeViews: false),
        "objects" => BuildTsqlObjectRows(includeColumns: false, includeViews: true),
        "columns" => BuildTsqlObjectRows(includeColumns: true, includeViews: false),
        "views" => BuildTsqlViewRows(),
        "indexes" => BuildTsqlIndexRows(),
        "index_columns" => BuildTsqlIndexColumnRows(),
        "key_constraints" => BuildTsqlKeyConstraintRows(),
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

            foreach (var procedure in GetRegisteredProcedures())
            {
                rows.Add(
                    $"SELECT {ParameterBinder.FormatParameter(procedure.Name)} AS name, {objectId} AS object_id, " +
                    "1 AS schema_id, 'dbo' AS schema_name, 'P' AS type, 'SQL_STORED_PROCEDURE' AS type_desc, 0 AS is_ms_shipped");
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
            foreach (var entry in ReadTsqlIndexEntries(pair.Value))
            {
                rows.Add(BuildTsqlIndexRow(pair.Key, objectId, entry));
            }

            objectId++;
        }

        return rows.Count == 0 ? TsqlEmptyCatalog : string.Join(TsqlUnionAll, rows);
    }

    /// <summary>
    /// One <c>sys.indexes</c> row of a table — the id and name the T-SQL catalogue assigns an index, which
    /// <c>sys.indexes</c>, <c>sys.index_columns</c> and <c>sys.key_constraints</c> all read so they number an index
    /// the same way (<c>index_id</c> 0 heap, 1 the key's index, 2.. the declared indexes).
    /// </summary>
    /// <param name="Name">The index name, or <see langword="null"/> for the heap row.</param>
    /// <param name="IndexId">The <c>index_id</c>.</param>
    /// <param name="IsPrimaryKey">Whether this is the primary key's index.</param>
    /// <param name="IsUnique">Whether the index is unique.</param>
    /// <param name="IsHeap">Whether this is the heap row of a table without a primary key.</param>
    /// <param name="IsUniqueConstraint">Whether the index is the one a declared UNIQUE constraint names.</param>
    /// <param name="Filter">The predicate of a filtered index (issue #936), or <see langword="null"/> for every row.</param>
    private readonly record struct TsqlIndexEntry(
        string? Name, int IndexId, bool IsPrimaryKey, bool IsUnique, bool IsHeap, bool IsUniqueConstraint,
        string? Filter = null);

    /// <summary>
    /// Reads a table's <c>sys.indexes</c> rows: the primary key's index as <c>index_id</c> 1, every declared index
    /// from <c>index_id</c> 2, and the heap row of a table without a primary key. A keyless table's hidden
    /// <c>_rowid</c> is the engine's storage key, not a key the user declared, so it is not an index row — such a
    /// table is a heap, as it is on SQL Server.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <returns>The index entries in <c>index_id</c> order.</returns>
    private static List<TsqlIndexEntry> ReadTsqlIndexEntries(Interfaces.ITable table)
    {
        List<TsqlIndexEntry> entries = [];
        bool hasPrimaryKey = false;
        int nextIndexId = 2; // 0 is the heap, 1 the clustered index: SQL Server numbers nonclustered indexes from 2

        // Issue #936: the filter of a filtered index, so sys.indexes reports has_filter/filter_definition truthfully.
        Dictionary<string, string>? filters = null;
        foreach (var definition in table.RegisteredIndexDefinitions)
        {
            if (definition.Name is not null && !string.IsNullOrWhiteSpace(definition.Filter))
            {
                (filters ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))[definition.Name] = definition.Filter;
            }
        }

        foreach (var (indexName, _, _, isUnique, isPrimaryKey) in IndexCatalog.DistinctDefinitions(table))
        {
            if (isPrimaryKey)
            {
                if (Constants.PersistenceConstants.IsHiddenInternalColumnName(indexName))
                {
                    continue;
                }

                hasPrimaryKey = true;
                entries.Add(new TsqlIndexEntry(indexName, 1, true, isUnique, false, false));
                continue;
            }

            entries.Add(new TsqlIndexEntry(
                indexName, nextIndexId++, false, isUnique, false,
                IsTsqlUniqueConstraint(table, indexName),
                filters is not null && filters.TryGetValue(indexName, out var filter) ? filter : null));
        }

        if (!hasPrimaryKey)
        {
            entries.Insert(0, new TsqlIndexEntry(null, 0, false, false, true, false));
        }

        return entries;
    }

    /// <summary>
    /// <c>sys.index_columns</c> (issue #937): one row per key column of an index (<c>key_ordinal</c> 1..) and per
    /// <c>INCLUDE</c> column (<c>key_ordinal</c> 0, <c>is_included_column</c> 1), with the <c>column_id</c>
    /// <c>sys.columns</c> numbers the same column by, so a T-SQL client can join the two views.
    /// </summary>
    private string BuildTsqlIndexColumnRows()
    {
        var rows = new List<string>();
        int objectId = 1;
        foreach (var pair in tables)
        {
            foreach (var entry in ReadTsqlIndexEntries(pair.Value))
            {
                if (entry.IsHeap)
                {
                    continue;
                }

                int indexColumnId = 0;
                int keyOrdinal = 0;
                foreach (var column in TsqlIndexKeyColumns(pair.Value, entry))
                {
                    rows.Add(BuildTsqlIndexColumnRow(
                        objectId, entry.IndexId, ++indexColumnId, TsqlColumnId(pair.Value, column), ++keyOrdinal, isIncluded: 0));
                }

                foreach (var column in TsqlIndexIncludedColumns(pair.Value, entry))
                {
                    rows.Add(BuildTsqlIndexColumnRow(
                        objectId, entry.IndexId, ++indexColumnId, TsqlColumnId(pair.Value, column), 0, isIncluded: 1));
                }
            }

            objectId++;
        }

        return rows.Count == 0 ? TsqlEmptyCatalog : string.Join(TsqlUnionAll, rows);
    }

    private static string BuildTsqlIndexColumnRow(
        int objectId, int indexId, int indexColumnId, int columnId, int keyOrdinal, int isIncluded) =>
        $"SELECT {objectId} AS object_id, {indexId} AS index_id, {indexColumnId} AS index_column_id, " +
        $"{columnId} AS column_id, {keyOrdinal} AS key_ordinal, 0 AS partition_ordinal, " +
        $"0 AS is_descending_key, {isIncluded} AS is_included_column";

    /// <summary>The key columns of an index, in key order: the table's key ordinals for the key's index.</summary>
    private static List<string> TsqlIndexKeyColumns(Interfaces.ITable table, TsqlIndexEntry entry)
    {
        if (entry.IsPrimaryKey)
        {
            List<string> keyColumns = [];
            var columns = table.Columns;
            foreach (var ordinal in DataStructures.MetadataProjection.KeyOrdinals(table, out _))
            {
                if (ordinal >= 0 && ordinal < columns.Count
                    && !Constants.PersistenceConstants.IsHiddenInternalColumnName(columns[ordinal]))
                {
                    keyColumns.Add(columns[ordinal]);
                }
            }

            return keyColumns;
        }

        return TsqlRegisteredDefinition(table, entry.Name) is { Columns: { Count: > 0 } declared }
            ? [.. declared]
            : [];
    }

    /// <summary>The <c>INCLUDE</c> columns of a declared index (issue #931), in declaration order; none for the key.</summary>
    private static List<string> TsqlIndexIncludedColumns(Interfaces.ITable table, TsqlIndexEntry entry) =>
        !entry.IsPrimaryKey && TsqlRegisteredDefinition(table, entry.Name) is { IncludedColumns: { Count: > 0 } included }
            ? [.. included]
            : [];

    private static PersistedIndexDto? TsqlRegisteredDefinition(Interfaces.ITable table, string? name) =>
        name is null
            ? null
            : table.RegisteredIndexDefinitions.FirstOrDefault(
                definition => string.Equals(definition.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The 1-based <c>column_id</c> a column has in <c>sys.columns</c> — the hidden internal columns are skipped, as
    /// <c>AddTsqlColumnRows</c> numbers them. 0 when the table has no such column.
    /// </summary>
    private static int TsqlColumnId(Interfaces.ITable table, string columnName)
    {
        int columnId = 0;
        foreach (var column in table.Columns)
        {
            if (Constants.PersistenceConstants.IsHiddenInternalColumnName(column))
            {
                continue;
            }

            columnId++;
            if (column.Equals(columnName, StringComparison.OrdinalIgnoreCase))
            {
                return columnId;
            }
        }

        return 0;
    }

    /// <summary>
    /// <c>sys.key_constraints</c> (issue #937): the primary key and every UNIQUE constraint of a table, under the name
    /// the engine reports them by — the declared <c>CONSTRAINT name</c>, or the deterministic name an unnamed one is
    /// reported under (<c>&lt;table&gt;_pkey</c> for the key under this profile) — with SQL Server's <c>PK</c> /
    /// <c>UQ</c> type codes. <c>unique_index_id</c> is the <c>sys.indexes.index_id</c> of the index that backs the
    /// constraint: 1 for the primary key, the id of a declared index of the same name when there is one, and
    /// <see langword="null"/> for a UNIQUE constraint the catalogue models as a constraint only.
    /// </summary>
    private string BuildTsqlKeyConstraintRows()
    {
        var rows = new List<string>();
        int objectId = 1;
        int constraintObjectId = 1000; // constraint object ids sit apart from the table/view/procedure ids
        foreach (var pair in tables)
        {
            foreach (var (name, type, typeDesc, uniqueIndexId, isSystemNamed) in ReadTsqlKeyConstraints(pair.Key, pair.Value))
            {
                string indexId = uniqueIndexId is null
                    ? "NULL"
                    : uniqueIndexId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                rows.Add(
                    $"SELECT {ParameterBinder.FormatParameter(name)} AS name, {constraintObjectId++} AS object_id, " +
                    $"{objectId} AS parent_object_id, {ParameterBinder.FormatParameter(type)} AS type, " +
                    $"{ParameterBinder.FormatParameter(typeDesc)} AS type_desc, {indexId} AS unique_index_id, " +
                    $"{(isSystemNamed ? 1 : 0)} AS is_system_named");
            }

            objectId++;
        }

        return rows.Count == 0 ? TsqlEmptyCatalog : string.Join(TsqlUnionAll, rows);
    }

    /// <summary>The key constraints of one table, read by <see cref="BuildTsqlKeyConstraintRows"/>.</summary>
    private static List<(string Name, string Type, string TypeDesc, int? UniqueIndexId, bool IsSystemNamed)> ReadTsqlKeyConstraints(
        string tableName, Interfaces.ITable table)
    {
        List<(string Name, string Type, string TypeDesc, int? UniqueIndexId, bool IsSystemNamed)> constraints = [];
        var entries = ReadTsqlIndexEntries(table);

        // The primary key, when one was declared: the hidden `_rowid` storage key of a keyless table is not a constraint.
        if (entries.Any(static entry => entry.IsPrimaryKey))
        {
            string? declared = DeclaredConstraintNames.Find(table, DeclaredConstraintNames.PrimaryKeyKey);
            constraints.Add((
                declared ?? DeclaredConstraintNames.DefaultPrimaryKeyName(tableName, SqlDialectKind.TSql),
                "PK",
                "PRIMARY_KEY_CONSTRAINT",
                1,
                declared is null));
        }

        int compositeKey = TableKeyAlterations.CompositeKeyUniqueIndex(table);
        for (int i = 0; i < table.UniqueConstraints.Count; i++)
        {
            if (i == compositeKey)
            {
                continue; // a directory table's composite key is the key, not a constraint of its own
            }

            var columns = table.UniqueConstraints[i];
            string? declared = DeclaredConstraintNames.Find(table, DeclaredConstraintNames.UniqueKey(columns));
            string name = declared ?? $"UNIQUE:{tableName}:{string.Join(",", columns)}";
            int? backingIndexId = entries.FirstOrDefault(entry => entry.Name is not null
                && entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { IndexId: > 0 } backing
                ? backing.IndexId
                : null;
            constraints.Add((name, "UQ", "UNIQUE_CONSTRAINT", backingIndexId, declared is null));
        }

        return constraints;
    }

    /// <summary>One <c>sys.indexes</c> row: SQL Server's vocabulary and numbering for one index entry.</summary>
    /// <param name="tableName">The table the index belongs to (<c>table_name</c>, an engine extra column).</param>
    /// <param name="objectId">The <c>object_id</c> of that table.</param>
    /// <param name="entry">The index the row describes.</param>
    /// <summary>
    /// Answers SQL Server's built-in <c>EXEC sp_helpindex 'table'</c> under the T-SQL profile (issue #937): SQL
    /// Server's three columns <c>index_name</c>, <c>index_description</c> and <c>index_keys</c>, read from the same
    /// index entries <c>sys.indexes</c> reports. <see langword="null"/> when the statement is not that call, so every
    /// other <c>EXEC</c> keeps its own path.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns>The rows, or <see langword="null"/> when the statement is not <c>sp_helpindex</c>.</returns>
    internal List<Dictionary<string, object>>? TryExecuteTsqlHelpIndex(string sql)
    {
        if (DialectContext.Effective(config?.SqlDialect ?? SqlDialectKind.Native) != SqlDialectKind.TSql)
        {
            return null;
        }

        var text = sql.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(text, 0, "EXEC", out int cursor)
            && !SqlIdentifierScanner.TrySkipKeyword(text, 0, "EXECUTE", out cursor))
        {
            return null;
        }

        if (!TryReadDdlIdentifier(text, cursor, out string procedure, out int afterName))
        {
            return null;
        }

        // `dbo.sp_helpindex` and `sp_helpindex` name the same procedure.
        int dot = procedure.LastIndexOf('.');
        if (dot >= 0)
        {
            procedure = procedure[(dot + 1)..];
        }

        if (!procedure.Equals("sp_helpindex", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string tableName = ReadTsqlHelpIndexTableName(text, afterName);
        var table = SqlForeignKeyEnforcement.FindTable(tables, tableName)
            ?? throw new InvalidOperationException(
                $"The object '{tableName}' does not exist in database '{GetTsqlDatabaseName()}' or is invalid for this operation.");

        List<Dictionary<string, object>> rows = [];
        foreach (var entry in ReadTsqlIndexEntries(table))
        {
            if (entry.IsHeap || entry.Name is null)
            {
                continue; // a heap has no index to describe
            }

            rows.Add(new Dictionary<string, object>
            {
                ["index_name"] = entry.Name,
                ["index_description"] = TsqlIndexDescription(entry),
                ["index_keys"] = string.Join(", ", TsqlIndexKeyColumns(table, entry)),
            });
        }

        return rows;
    }

    /// <summary>The <c>index_description</c> <c>sp_helpindex</c> reports for an index, in SQL Server's vocabulary.</summary>
    private static string TsqlIndexDescription(TsqlIndexEntry entry)
    {
        List<string> parts = [entry.IsPrimaryKey ? "clustered" : "nonclustered"];
        if (entry.IsUnique)
        {
            parts.Add("unique");
        }

        if (entry.IsPrimaryKey)
        {
            parts.Add("primary key");
        }
        else if (entry.IsUniqueConstraint)
        {
            parts.Add("unique constraint");
        }

        // SQL Server joins the kind words with commas and appends the filegroup without one.
        return string.Join(", ", parts) + " located on PRIMARY";
    }

    /// <summary>Reads the table argument of <c>sp_helpindex</c>: a string literal (<c>'t'</c>, <c>N't'</c>) or an identifier.</summary>
    private static string ReadTsqlHelpIndexTableName(ReadOnlySpan<char> text, int cursor)
    {
        cursor = SqlIdentifierScanner.SkipWhitespace(text, cursor);
        if (cursor + 1 < text.Length && text[cursor] is 'N' or 'n' && text[cursor + 1] == '\'')
        {
            cursor++;
        }

        if (cursor < text.Length && text[cursor] == '\'')
        {
            return ReadTsqlStringLiteral(text, cursor);
        }

        return TryReadDdlIdentifier(text, cursor, out string name, out _)
            ? name
            : throw new InvalidOperationException("sp_helpindex requires a table name");
    }

    /// <summary>The text of the <c>'…'</c> literal that starts at <paramref name="start"/>; a doubled quote is one character.</summary>
    private static string ReadTsqlStringLiteral(ReadOnlySpan<char> text, int start)
    {
        var value = new System.Text.StringBuilder();
        int i = start + 1;
        while (i < text.Length)
        {
            if (text[i] != '\'')
            {
                value.Append(text[i]);
                i++;
                continue;
            }

            if (i + 1 < text.Length && text[i + 1] == '\'')
            {
                value.Append('\'');
                i += 2;
                continue;
            }

            return value.ToString();
        }

        throw new InvalidOperationException("sp_helpindex requires a table name");
    }

    private static string BuildTsqlIndexRow(string tableName, int objectId, TsqlIndexEntry entry)
    {
        (string typeDesc, int type) = entry switch
        {
            { IsHeap: true } => ("HEAP", 0),
            { IsPrimaryKey: true } => ("CLUSTERED", 1),
            _ => ("NONCLUSTERED", 2),
        };

        // The heap row has no name: NULL, as SQL Server reports it.
        string name = entry.Name is null ? "NULL" : ParameterBinder.FormatParameter(entry.Name);

        // Issue #936: a filtered index reports the predicate it was declared with, the way SQL Server's sys.indexes does.
        string hasFilter = entry.Filter is null ? "0" : "1";
        string filterDefinition = entry.Filter is null ? "NULL" : ParameterBinder.FormatParameter(entry.Filter);
        return $"SELECT {name} AS name, {objectId} AS object_id, {entry.IndexId} AS index_id, {type} AS type, " +
               $"{ParameterBinder.FormatParameter(typeDesc)} AS type_desc, {(entry.IsUnique ? 1 : 0)} AS is_unique, " +
               $"{(entry.IsPrimaryKey ? 1 : 0)} AS is_primary_key, {(entry.IsUniqueConstraint ? 1 : 0)} AS is_unique_constraint, " +
               $"{hasFilter} AS has_filter, {filterDefinition} AS filter_definition, 0 AS is_disabled, 0 AS fill_factor, " +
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
