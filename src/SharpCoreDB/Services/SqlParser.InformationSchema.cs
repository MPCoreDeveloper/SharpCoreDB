// <copyright file="SqlParser.InformationSchema.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// SqlParser partial class implementing the SQL-standard <c>information_schema</c> metadata views
/// from the live schema: <c>tables</c>, <c>views</c>, <c>columns</c>, <c>schemata</c>,
/// <c>triggers</c> and the SharpCoreDB-specific <c>indexes</c>.
/// <para>
/// This lives in the <b>engine</b>, not in a protocol handler, so every caller sees the same rows:
/// embedded <c>Database.ExecuteQuery</c>, the REST endpoint, the WebSocket endpoint and the
/// PostgreSQL binary protocol. The server layer (<c>PgCatalogService</c>) still intercepts first on
/// the PostgreSQL protocol; this implementation is the answer for every other entry point.
/// </para>
/// <para>
/// SQLite has no <c>information_schema</c>, so this is additive capability: <c>sqlite_master</c>,
/// <c>PRAGMA</c> and every existing path keep working unchanged. Behaviour notes:
/// <list type="bullet">
/// <item>supported shapes — explicit column lists with <c>AS</c> aliases, <c>*</c>,
/// <c>WHERE</c> (<c>=</c>, <c>&lt;&gt;</c>, <c>!=</c>, <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>,
/// <c>LIKE</c>, <c>NOT LIKE</c>, <c>IN</c>, <c>NOT IN</c>, <c>IS [NOT] NULL</c>, <c>AND</c>/<c>OR</c>,
/// parentheses), <c>ORDER BY</c> (multi-column, <c>ASC</c>/<c>DESC</c>), <c>LIMIT</c>/<c>OFFSET</c>,
/// and <c>COUNT(*)</c> — which returns the engine's usual <c>cnt</c> column, matching the generic
/// aggregate path. A predicate on a column the view does not expose, or any other expression,
/// throws instead of silently answering the wrong question.</item>
/// <item><c>information_schema.tables</c> lists base tables <b>and</b> views (as PostgreSQL does),
/// views with <c>table_type = 'VIEW'</c>.</item>
/// <item><c>information_schema.columns</c> covers base tables only: a view's columns are the columns
/// of an arbitrary SELECT, so they cannot be reported without executing the definition.</item>
/// <item>the constraint views (<c>table_constraints</c>, <c>key_column_usage</c>,
/// <c>referential_constraints</c>, <c>constraint_column_usage</c>, <c>check_constraints</c>) and the routine views
/// (<c>routines</c>, <c>parameters</c>) are populated from the engine's own model; before issue #658 the routine
/// views were recognised but answered an empty result set. <c>sequences</c> (issue #874) lists every
/// <c>CREATE SEQUENCE</c> with the SharpCoreDB extension column <c>current_value</c>. Any other
/// <c>information_schema.&lt;name&gt;</c> fails with <c>information_schema.&lt;name&gt; does not exist</c>.</item>
/// </list>
/// </para>
/// </summary>
public partial class SqlParser
{
    /// <summary>Schema name that selects this metadata layer.</summary>
    internal const string InformationSchemaSchemaName = "information_schema";

    /// <summary>Catalog name used when the database path carries no usable name.</summary>
    internal const string InformationSchemaFallbackCatalog = "main";

    /// <summary>Schema reported for engine tables — kept identical to the server catalog layer.</summary>
    internal const string InformationSchemaDefaultSchema = "public";

    /// <summary>The schema PostgreSQL's built-in types and collations live in.</summary>
    private const string PgCatalogSchemaName = "pg_catalog";
    private const string CollationCatalogColumn = "collation_catalog";
    private const string CollationSchemaColumn = "collation_schema";
    private const string CollationNameColumn = "collation_name";

    private const string TableCatalogColumn = "table_catalog";
    private const string TableSchemaColumn = "table_schema";
    private const string TableNameColumn = "table_name";
    private const string IsInsertableIntoColumn = "is_insertable_into";
    private const string IsUpdatableColumn = "is_updatable";
    private const string ColumnNameColumn = "column_name";
    private const string OrdinalPositionColumn = "ordinal_position";
    private const string DataTypeColumn = "data_type";
    private const string UdtCatalogColumn = "udt_catalog";
    private const string UdtSchemaColumn = "udt_schema";
    private const string UdtNameColumn = "udt_name";
    private const string DtdIdentifierColumn = "dtd_identifier";
    private const string ConstraintCatalogColumn = "constraint_catalog";
    private const string ConstraintSchemaColumn = "constraint_schema";
    private const string ConstraintNameColumn = "constraint_name";
    private const string SpecificCatalogColumn = "specific_catalog";
    private const string SpecificSchemaColumn = "specific_schema";
    private const string SpecificNameColumn = "specific_name";
    private const string LimitKeyword = "LIMIT";
    private const string OffsetKeyword = "OFFSET";

    /// <summary>
    /// Locates an <c>information_schema.&lt;view&gt;</c> source in the FROM clause. Matching the FROM
    /// clause (rather than the mere presence of the text) keeps a real table that is filtered on the
    /// literal <c>'information_schema'</c> on the normal path.
    /// </summary>
    private static readonly Regex InformationSchemaSourceRegex = new(
        @"\bFROM\s+[""`\[]?information_schema[""`\]]?\s*\.\s*[""`\[]?(?<view>[A-Za-z_][A-Za-z0-9_]*)[""`\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>Columns of <c>information_schema.tables</c> (PostgreSQL-compatible).</summary>
    private static readonly string[] InformationSchemaTablesColumns =
    [
        TableCatalogColumn, TableSchemaColumn, TableNameColumn, "table_type",
        "self_referencing_column_name", "reference_generation",
        "user_defined_type_catalog", "user_defined_type_schema", "user_defined_type_name",
        IsInsertableIntoColumn, "is_typed", "commit_action"
    ];

    /// <summary>Columns of <c>information_schema.schemata</c> (PostgreSQL-compatible).</summary>
    private static readonly string[] InformationSchemaSchemataColumns =
    [
        "catalog_name", "schema_name", "schema_owner",
        "default_character_set_catalog", "default_character_set_schema",
        "default_character_set_name", "sql_path"
    ];

    /// <summary>Columns of <c>information_schema.views</c> (PostgreSQL-compatible).</summary>
    private static readonly string[] InformationSchemaViewsColumns =
    [
        TableCatalogColumn, TableSchemaColumn, TableNameColumn, "view_definition", "check_option",
        IsUpdatableColumn, IsInsertableIntoColumn, "is_trigger_updatable",
        "is_trigger_deletable", "is_trigger_insertable_into"
    ];

    /// <summary>Columns of <c>information_schema.columns</c> (PostgreSQL-compatible).</summary>
    private const string NumericPrecisionColumn = "numeric_precision";
    private const string NumericPrecisionRadixColumn = "numeric_precision_radix";
    private const string NumericScaleColumn = "numeric_scale";

    private static readonly string[] InformationSchemaColumnsColumns =
    [
        TableCatalogColumn, TableSchemaColumn, TableNameColumn, ColumnNameColumn,
        OrdinalPositionColumn, "column_default", "is_nullable", DataTypeColumn,
        "character_maximum_length", "character_octet_length",
        NumericPrecisionColumn, NumericPrecisionRadixColumn, NumericScaleColumn,
        "datetime_precision", "interval_type", "interval_precision",
        "character_set_catalog", "character_set_schema", "character_set_name",
        CollationCatalogColumn, CollationSchemaColumn, CollationNameColumn,
        "domain_catalog", "domain_schema", "domain_name",
        UdtCatalogColumn, UdtSchemaColumn, UdtNameColumn,
        "scope_catalog", "scope_schema", "scope_name",
        "maximum_cardinality", DtdIdentifierColumn, "is_self_referencing",
        "is_identity", "identity_generation", "identity_start", "identity_increment",
        "identity_maximum", "identity_minimum", "identity_cycle",
        "is_generated", "generation_expression", IsUpdatableColumn,
        // SharpCoreDB extension (issue #874): a computed column's declared STORED/VIRTUAL keyword.
        "generation_storage"
    ];

    /// <summary>Columns of <c>information_schema.triggers</c> (PostgreSQL-compatible).</summary>
    private static readonly string[] InformationSchemaTriggersColumns =
    [
        "trigger_catalog", "trigger_schema", "trigger_name", "event_manipulation",
        "event_object_catalog", "event_object_schema", "event_object_table",
        "action_order", "action_condition", "action_statement", "action_orientation",
        "action_timing", "action_reference_old_table", "action_reference_new_table",
        "action_reference_old_row", "action_reference_new_row", "created"
    ];

    /// <summary>
    /// Columns of <c>information_schema.indexes</c>. This view is SharpCoreDB-specific — PostgreSQL
    /// exposes indexes through <c>pg_indexes</c> instead — and is the one the vector documentation
    /// points at for index discovery (<c>docs/Vectors/VECTOR_MIGRATION_GUIDE.md</c>). <c>included_columns</c> is the
    /// comma-joined <c>INCLUDE (...)</c> list a covering index was declared with (issue #931), <c>NULL</c> when the
    /// index has none. <c>index_path</c> is the path of a <c>JSON</c> path index (issue #957) as its statement wrote
    /// it, <c>NULL</c> for every other kind.
    /// </summary>
    private static readonly string[] InformationSchemaIndexesColumns =
    [
        TableCatalogColumn, TableSchemaColumn, TableNameColumn, "index_name",
        ColumnNameColumn, "index_type", "is_unique", "is_primary", "included_columns", "index_path"
    ];

    /// <summary>
    /// Columns of <c>information_schema.index_usage</c> (issue #933): one row per catalogue index with its in-memory
    /// usage since the database was opened. The counters are per handle and never persisted, so they reset on open;
    /// <c>last_used</c> is the UTC timestamp of the last recorded use and <c>NULL</c> when the index was never used.
    /// </summary>
    private static readonly string[] InformationSchemaIndexUsageColumns =
    [
        TableCatalogColumn, TableSchemaColumn, TableNameColumn, "index_name", "index_type", "is_primary",
        "seeks", "scans", "rows_returned", "last_used"
    ];

    /// <summary>
    /// Columns of <c>information_schema.index_redundancy</c> (issue #933): one advice row per redundant index. The
    /// advice never drops an index — it names the catalogue index (<c>redundant_with</c>) that already serves the same
    /// access path and the rule that matched (<c>reason</c>).
    /// </summary>
    private static readonly string[] InformationSchemaIndexRedundancyColumns =
    [
        TableCatalogColumn, TableSchemaColumn, TableNameColumn, "index_name", "index_columns",
        "redundant_with", "reason"
    ];



    /// <summary>Columns of <c>information_schema.table_constraints</c> (PostgreSQL-compatible).</summary>
    private static readonly string[] InformationSchemaTableConstraintsColumns =
    [
        ConstraintCatalogColumn, ConstraintSchemaColumn, ConstraintNameColumn,
        TableCatalogColumn, TableSchemaColumn, TableNameColumn, "constraint_type",
        "is_deferrable", "initially_deferred", "enforced"
    ];

    /// <summary>Columns of <c>information_schema.key_column_usage</c>.</summary>
    private static readonly string[] InformationSchemaKeyColumnUsageColumns =
    [
        ConstraintCatalogColumn, ConstraintSchemaColumn, ConstraintNameColumn,
        TableCatalogColumn, TableSchemaColumn, TableNameColumn, ColumnNameColumn,
        OrdinalPositionColumn, "position_in_unique_constraint"
    ];

    /// <summary>Columns of <c>information_schema.referential_constraints</c>.</summary>
    private static readonly string[] InformationSchemaReferentialConstraintsColumns =
    [
        ConstraintCatalogColumn, ConstraintSchemaColumn, ConstraintNameColumn,
        "unique_constraint_catalog", "unique_constraint_schema", "unique_constraint_name",
        "match_option", "update_rule", "delete_rule"
    ];

    /// <summary>Columns of <c>information_schema.constraint_column_usage</c>.</summary>
    private static readonly string[] InformationSchemaConstraintColumnUsageColumns =
    [
        TableCatalogColumn, TableSchemaColumn, TableNameColumn, ColumnNameColumn,
        ConstraintCatalogColumn, ConstraintSchemaColumn, ConstraintNameColumn
    ];

    /// <summary>Columns of <c>information_schema.check_constraints</c>.</summary>
    private static readonly string[] InformationSchemaCheckConstraintsColumns =
    [
        ConstraintCatalogColumn, ConstraintSchemaColumn, ConstraintNameColumn, "check_clause"
    ];

    /// <summary>Columns of <c>information_schema.routines</c> (PostgreSQL-compatible).</summary>
    private static readonly string[] InformationSchemaRoutinesColumns =
    [
        SpecificCatalogColumn, SpecificSchemaColumn, SpecificNameColumn,
        "routine_catalog", "routine_schema", "routine_name", "routine_type",
        "module_catalog", "module_schema", "module_name",
        UdtCatalogColumn, UdtSchemaColumn, UdtNameColumn, DataTypeColumn,
        "character_maximum_length", "character_octet_length",
        "character_set_catalog", "character_set_schema", "character_set_name",
        CollationCatalogColumn, CollationSchemaColumn, CollationNameColumn,
        NumericPrecisionColumn, NumericPrecisionRadixColumn, NumericScaleColumn,
        "datetime_precision", "interval_type", "interval_precision",
        "type_udt_catalog", "type_udt_schema", "type_udt_name",
        "scope_catalog", "scope_schema", "scope_name", "maximum_cardinality",
        DtdIdentifierColumn, "routine_body", "routine_definition",
        "external_name", "external_language", "parameter_style",
        "is_deterministic", "sql_data_access", "is_null_call", "sql_path",
        "schema_level_routine", "max_dynamic_result_sets",
        "is_user_defined_cast", "is_implicitly_invocable", "security_type",
        "to_sql_specific_catalog", "to_sql_specific_schema", "to_sql_specific_name",
        "as_locator", "created", "last_altered", "new", "defined",
        "security_definer", "is_udt_dependent"
    ];

    /// <summary>Columns of <c>information_schema.parameters</c> (PostgreSQL-compatible).</summary>
    private static readonly string[] InformationSchemaParametersColumns =
    [
        SpecificCatalogColumn, SpecificSchemaColumn, SpecificNameColumn,
        OrdinalPositionColumn, "parameter_mode", "is_result", "as_locator",
        "parameter_name", DataTypeColumn,
        "character_maximum_length", "character_octet_length",
        "character_set_catalog", "character_set_schema", "character_set_name",
        CollationCatalogColumn, CollationSchemaColumn, CollationNameColumn,
        NumericPrecisionColumn, NumericPrecisionRadixColumn, NumericScaleColumn,
        "datetime_precision", "interval_type", "interval_precision",
        UdtCatalogColumn, UdtSchemaColumn, UdtNameColumn,
        "scope_catalog", "scope_schema", "scope_name", "maximum_cardinality",
        DtdIdentifierColumn, "parameter_default"
    ];

    /// <summary>
    /// Columns of <c>information_schema.sequences</c> (PostgreSQL-compatible) plus the SharpCoreDB extension
    /// <c>current_value</c> (issue #874).
    /// </summary>
    private static readonly string[] InformationSchemaSequencesColumns =
    [
        "sequence_catalog", "sequence_schema", "sequence_name", DataTypeColumn,
        NumericPrecisionColumn, NumericPrecisionRadixColumn, NumericScaleColumn,
        "start_value", "minimum_value", "maximum_value", "increment", "cycle_option",
        "current_value"
    ];

    /// <summary>
    /// Executes a SELECT against one of the <c>information_schema</c> metadata views.
    /// </summary>
    /// <param name="sql">The complete SELECT statement.</param>
    /// <param name="viewName">The view name taken from the FROM clause.</param>
    /// <returns>The projected, filtered and ordered rows.</returns>
    /// <exception cref="InvalidOperationException">Thrown for an unknown metadata view.</exception>
    /// <exception cref="NotSupportedException">Thrown for a predicate or projection shape this layer does not implement.</exception>
    private List<Dictionary<string, object>> ExecuteInformationSchemaQuery(string sql, string viewName)
    {
        var catalog = ResolveInformationSchemaCatalogName();
        var (rows, declaredColumns) = BuildInformationSchemaRows(viewName, catalog);

        var groupPosition = IndexOfTopLevelKeyword(sql, "GROUP", 0);
        var orderPosition = IndexOfTopLevelKeyword(sql, "ORDER", 0);
        var limitPosition = IndexOfTopLevelKeyword(sql, LimitKeyword, 0);
        var offsetPosition = IndexOfTopLevelKeyword(sql, OffsetKeyword, 0);

        // WHERE — evaluated against the source columns, before projection (SQL evaluation order).
        var wherePosition = IndexOfTopLevelKeyword(sql, "WHERE", 0);
        if (wherePosition >= 0)
        {
            var whereStart = wherePosition + "WHERE".Length;
            var whereEnd = FirstClauseStart(whereStart, sql.Length, [groupPosition, orderPosition, limitPosition, offsetPosition]);
            var predicate = sql[whereStart..whereEnd].Trim();
            if (predicate.Length > 0)
            {
                rows = [.. rows.Where(row => EvaluateInformationSchemaPredicate(predicate, row))];
            }
        }

        var selectClause = ExtractInformationSchemaSelectClause(sql);

        // COUNT(*) is answered here because the generic aggregate path would look for a real table.
        if (selectClause.Contains("COUNT(*)", StringComparison.OrdinalIgnoreCase))
        {
            if (groupPosition >= 0)
                throw new NotSupportedException("information_schema: GROUP BY is not supported");

            return [new Dictionary<string, object> { [ExtractCountAlias(selectClause) ?? selectClause.Trim()] = (long)rows.Count }];
        }

        var projection = ParseInformationSchemaProjection(selectClause, declaredColumns);

        // ORDER BY — resolved against the source columns first, then against the projected aliases.
        rows = ApplyInformationSchemaOrdering(sql, rows, projection, declaredColumns);

        // LIMIT / OFFSET
        rows = ApplyInformationSchemaLimitOffset(sql, rows);

        return ProjectInformationSchemaRows(rows, projection, declaredColumns);
    }

    /// <summary>
    /// The declared columns of the <c>information_schema</c> view <paramref name="viewName"/>, or
    /// <see langword="null"/> for a view the engine does not have. The PostgreSQL endpoint reads them to keep a view's
    /// shape when it has no rows.
    /// </summary>
    public static IReadOnlyList<string>? InformationSchemaViewColumns(string viewName) =>
        viewName.ToLowerInvariant() switch
        {
            "tables" => InformationSchemaTablesColumns,
            "views" => InformationSchemaViewsColumns,
            "columns" => InformationSchemaColumnsColumns,
            "schemata" => InformationSchemaSchemataColumns,
            "indexes" => InformationSchemaIndexesColumns,
            "index_usage" => InformationSchemaIndexUsageColumns,
            "index_redundancy" => InformationSchemaIndexRedundancyColumns,
            "triggers" => InformationSchemaTriggersColumns,
            "table_constraints" => InformationSchemaTableConstraintsColumns,
            "key_column_usage" => InformationSchemaKeyColumnUsageColumns,
            "referential_constraints" => InformationSchemaReferentialConstraintsColumns,
            "constraint_column_usage" => InformationSchemaConstraintColumnUsageColumns,
            "check_constraints" => InformationSchemaCheckConstraintsColumns,
            "routines" => InformationSchemaRoutinesColumns,
            "parameters" => InformationSchemaParametersColumns,
            _ => null,
        };

    /// <summary>Builds the unfiltered rows of a metadata view plus its declared column list.</summary>
    private (List<Dictionary<string, object>> Rows, string[] Columns) BuildInformationSchemaRows(string viewName, string catalog) =>
        viewName.ToLowerInvariant() switch
        {
            "tables" => (BuildInformationSchemaTablesRows(catalog), InformationSchemaTablesColumns),
            "views" => (BuildInformationSchemaViewsRows(catalog), InformationSchemaViewsColumns),
            "columns" => (BuildInformationSchemaColumnsRows(catalog), InformationSchemaColumnsColumns),
            "schemata" => (BuildInformationSchemaSchemataRows(catalog), InformationSchemaSchemataColumns),
            "indexes" => (BuildInformationSchemaIndexesRows(catalog), InformationSchemaIndexesColumns),
            "index_usage" => (BuildInformationSchemaIndexUsageRows(catalog), InformationSchemaIndexUsageColumns),
            "index_redundancy" => (BuildInformationSchemaIndexRedundancyRows(catalog), InformationSchemaIndexRedundancyColumns),
            "triggers" => (BuildInformationSchemaTriggersRows(catalog), InformationSchemaTriggersColumns),
            "table_constraints" => (BuildInformationSchemaTableConstraintsRows(catalog), InformationSchemaTableConstraintsColumns),
            "key_column_usage" => (BuildInformationSchemaKeyColumnUsageRows(catalog), InformationSchemaKeyColumnUsageColumns),
            "referential_constraints" => (BuildInformationSchemaReferentialConstraintsRows(catalog), InformationSchemaReferentialConstraintsColumns),
            "constraint_column_usage" => (BuildInformationSchemaConstraintColumnUsageRows(catalog), InformationSchemaConstraintColumnUsageColumns),
            "check_constraints" => (BuildInformationSchemaCheckConstraintsRows(catalog), InformationSchemaCheckConstraintsColumns),
            "routines" => (BuildInformationSchemaRoutinesRows(catalog), InformationSchemaRoutinesColumns),
            "parameters" => (BuildInformationSchemaParametersRows(catalog), InformationSchemaParametersColumns),
            "sequences" => (BuildInformationSchemaSequencesRows(catalog), InformationSchemaSequencesColumns),
            _ => throw new InvalidOperationException($"{InformationSchemaSchemaName}.{viewName} does not exist"),
        };

    /// <summary>Creates a row carrying every declared column, so result shapes stay stable.</summary>
    private static Dictionary<string, object> NewInformationSchemaRow(string[] columns)
    {
        var row = new Dictionary<string, object>(columns.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
            row[column] = null!;

        return row;
    }

    /// <summary>Resolves the catalog name reported in metadata rows from the database path.</summary>
    private string ResolveInformationSchemaCatalogName()
    {
        if (string.IsNullOrWhiteSpace(this.dbPath))
            return InformationSchemaFallbackCatalog;

        var trimmed = this.dbPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileNameWithoutExtension(trimmed);
        return string.IsNullOrWhiteSpace(name) ? InformationSchemaFallbackCatalog : name;
    }

    /// <summary>The first clause keyword position at or after <paramref name="startIndex"/>, or the end of the SQL.</summary>
    private static int FirstClauseStart(int startIndex, int sqlLength, int[] candidates) =>
        candidates.Where(candidate => candidate > startIndex).DefaultIfEmpty(sqlLength).Min();

    /// <summary>The SELECT list text — everything between SELECT and the FROM clause.</summary>
    private static string ExtractInformationSchemaSelectClause(string sql)
    {
        var selectPosition = IndexOfTopLevelKeyword(sql, "SELECT", 0);
        var fromPosition = IndexOfTopLevelKeyword(sql, "FROM", selectPosition < 0 ? 0 : selectPosition + "SELECT".Length);
        if (selectPosition < 0 || fromPosition < 0)
            throw new NotSupportedException("information_schema requires a SELECT ... FROM statement");

        return sql[(selectPosition + "SELECT".Length)..fromPosition].Trim();
    }

    /// <summary>
    /// Finds the position of a top-level keyword: outside string literals and at parenthesis depth 0,
    /// with identifier boundaries on both sides. Returns -1 when the keyword is absent.
    /// </summary>
    private static int IndexOfTopLevelKeyword(string sql, string keyword, int startIndex)
    {
        if (startIndex < 0)
            startIndex = 0;

        var depth = 0;
        var inLiteral = false;
        var i = startIndex;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (inLiteral)
            {
                if (c == '\'')
                {
                    // '' is an escaped quote inside a literal
                    if (i + 1 < sql.Length && sql[i + 1] == '\'')
                    {
                        i += 2;
                        continue;
                    }

                    inLiteral = false;
                }

                i++;
                continue;
            }

            if (c == '\'')
            {
                inLiteral = true;
                i++;
                continue;
            }

            if (c == '(')
            {
                depth++;
                i++;
                continue;
            }

            if (c == ')')
            {
                depth--;
                i++;
                continue;
            }

            if (depth == 0 && IsKeywordAt(sql, keyword, i))
                return i;

            i++;
        }

        return -1;
    }

    /// <summary>True when <paramref name="keyword"/> sits at <paramref name="position"/> with identifier boundaries.</summary>
    private static bool IsKeywordAt(string sql, string keyword, int position)
    {
        if (position + keyword.Length > sql.Length)
            return false;

        if (string.Compare(sql, position, keyword, 0, keyword.Length, StringComparison.OrdinalIgnoreCase) != 0)
            return false;

        // Boundaries only matter for word-like keywords; a separator such as ',' may touch identifier
        // characters on both sides (`table_name, table_type`).
        if (IsIdentifierCharacter(keyword[0]) && position > 0 && IsIdentifierCharacter(sql[position - 1]))
            return false;

        var after = position + keyword.Length;
        return !IsIdentifierCharacter(keyword[^1]) || after >= sql.Length || !IsIdentifierCharacter(sql[after]);
    }

    /// <summary>Characters that may appear inside an identifier (used for keyword boundaries).</summary>
    private static bool IsIdentifierCharacter(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' or '@';

    /// <summary>Splits on a top-level keyword (used for <c>AND</c>/<c>OR</c>/<c>,</c>).</summary>
    private static List<string> SplitTopLevel(string text, string keyword)
    {
        var parts = new List<string>();
        var start = 0;
        while (true)
        {
            var position = IndexOfTopLevelKeyword(text, keyword, start);
            if (position < 0)
                break;

            parts.Add(text[start..position]);
            start = position + keyword.Length;
        }

        parts.Add(text[start..]);
        return parts;
    }

    /// <summary>True when the whole atom is wrapped in one pair of parentheses.</summary>
    private static bool IsFullyParenthesised(string atom)
    {
        if (atom.Length < 2 || atom[0] != '(' || atom[^1] != ')')
            return false;

        var depth = 0;
        var inLiteral = false;
        var i = 0;
        while (i < atom.Length)
        {
            var c = atom[i];
            if (inLiteral)
            {
                if (c == '\'')
                {
                    if (i + 1 < atom.Length && atom[i + 1] == '\'')
                    {
                        i += 2;
                        continue;
                    }

                    inLiteral = false;
                }

                i++;
                continue;
            }

            if (c == '\'')
            {
                inLiteral = true;
                i++;
                continue;
            }

            if (c == '(')
            {
                depth++;
                i++;
                continue;
            }

            if (c == ')')
            {
                depth--;
                if (depth == 0 && i != atom.Length - 1)
                    return false;
            }

            i++;
        }

        return depth == 0;
    }

    /// <summary>Drops a table/view qualifier and quoting from an identifier.</summary>
    private static string StripIdentifierQualifier(string identifier)
    {
        var trimmed = identifier.Trim();
        var lastDot = trimmed.LastIndexOf('.');
        if (lastDot >= 0)
            trimmed = trimmed[(lastDot + 1)..];

        return trimmed.Trim().Trim('"', '`', '[', ']');
    }

    /// <summary>Base tables (<c>table_type = 'BASE TABLE'</c>) followed by views (<c>'VIEW'</c>).</summary>
    private List<Dictionary<string, object>> BuildInformationSchemaTablesRows(string catalog)
    {
        var rows = new List<Dictionary<string, object>>(this.tables.Count);

        foreach (var tableName in this.tables.Keys.OrderBy(static name => name, StringComparer.OrdinalIgnoreCase))
            rows.Add(NewInformationSchemaTableRow(InformationSchemaTablesColumns, catalog, tableName, "BASE TABLE"));

        foreach (var viewName in GetViewNames().OrderBy(static name => name, StringComparer.OrdinalIgnoreCase))
            rows.Add(NewInformationSchemaTableRow(InformationSchemaTablesColumns, catalog, viewName, "VIEW"));

        return rows;
    }

    /// <summary>One <c>information_schema.tables</c> row.</summary>
    private static Dictionary<string, object> NewInformationSchemaTableRow(
        string[] columns, string catalog, string objectName, string objectType)
    {
        var row = NewInformationSchemaRow(columns);
        row[TableCatalogColumn] = catalog;
        SetInformationSchemaObjectName(row, objectName);
        row["table_type"] = objectType;

        // Base tables are writable through the normal write path; a view is read-only.
        var isBaseTable = objectType.Equals("BASE TABLE", StringComparison.Ordinal);
        row[IsInsertableIntoColumn] = isBaseTable ? "YES" : "NO";
        row["is_typed"] = "NO";
        return row;
    }

    /// <summary>
    /// Writes an object's schema and bare name into a row. A schema-qualified catalog name (<c>sales.orders</c>)
    /// reports its schema part and bare name, as SQL splits them; an unqualified one reports <c>public</c>. Every view
    /// that names a table uses this, so <c>WHERE table_schema = 'sales' AND table_name = 'orders'</c> finds the same
    /// object in each of them (issue #874: only <c>tables</c> split the name).
    /// </summary>
    /// <param name="row">The row.</param>
    /// <param name="objectName">The name the object is registered under.</param>
    /// <param name="schemaColumn">The schema column.</param>
    /// <param name="nameColumn">The name column.</param>
    private static void SetInformationSchemaObjectName(
        Dictionary<string, object> row, string objectName, string schemaColumn = TableSchemaColumn, string nameColumn = TableNameColumn)
    {
        var (schema, localName) = QualifiedName.Split(objectName);
        row[schemaColumn] = schema;
        row[nameColumn] = localName;
    }

    /// <summary>The schema part of a registered name, <c>public</c> when it is unqualified.</summary>
    /// <param name="objectName">The name the object is registered under.</param>
    /// <returns>The schema.</returns>
    private static string InformationSchemaSchemaOf(string objectName) => QualifiedName.Split(objectName).Schema;

    /// <summary>Registered views with their SELECT definition.</summary>
    private List<Dictionary<string, object>> BuildInformationSchemaViewsRows(string catalog)
    {
        var rows = new List<Dictionary<string, object>>();
        foreach (var viewName in GetViewNames().OrderBy(static name => name, StringComparer.OrdinalIgnoreCase))
        {
            var definition = TryGetView(viewName);
            var row = NewInformationSchemaRow(InformationSchemaViewsColumns);
            row[TableCatalogColumn] = catalog;
            SetInformationSchemaObjectName(row, viewName);
            row["view_definition"] = definition?.SelectQuery ?? null!;
            row["check_option"] = "NONE";
            row[IsUpdatableColumn] = "NO";
            row[IsInsertableIntoColumn] = "NO";
            row["is_trigger_updatable"] = "NO";
            row["is_trigger_deletable"] = "NO";
            row["is_trigger_insertable_into"] = "NO";
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>
    /// Registered stored procedures (issue #658), one row per procedure. Before this the view answered empty by
    /// design, so a database that carries procedures reported a catalogue that was complete for tables, views and
    /// indexes and silently incomplete for procedures.
    /// </summary>
    /// <remarks>
    /// A SharpCoreDB procedure returns no value, so the return-type columns of the SQL standard stay null; the
    /// identity, the body and the definition come from the registry the catalogue persists.
    /// </remarks>
    private List<Dictionary<string, object>> BuildInformationSchemaRoutinesRows(string catalog)
    {
        var rows = new List<Dictionary<string, object>>();
        foreach (var procedure in GetRegisteredProcedures())
        {
            var row = NewInformationSchemaRow(InformationSchemaRoutinesColumns);
            row[SpecificCatalogColumn] = catalog;
            row["routine_catalog"] = catalog;
            // A procedure created in a schema (CREATE PROCEDURE sales.p) is in that schema under its bare name; it used
            // to be listed in public as "sales.p".
            SetInformationSchemaObjectName(row, procedure.Name, SpecificSchemaColumn, SpecificNameColumn);
            SetInformationSchemaObjectName(row, procedure.Name, "routine_schema", "routine_name");
            row["routine_type"] = "PROCEDURE";
            row["routine_body"] = "SQL";
            row["routine_definition"] = procedure.Body;
            row["external_language"] = "SQL";
            row["parameter_style"] = "GENERAL";
            row["is_deterministic"] = "NO";
            row["sql_data_access"] = "MODIFIES";
            row["is_null_call"] = "NO";
            row["schema_level_routine"] = "YES";
            row["security_type"] = "DEFINER";
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>
    /// One row per declared procedure parameter (issue #658), the shape the SQL standard puts in
    /// <c>information_schema.parameters</c>.
    /// </summary>
    private List<Dictionary<string, object>> BuildInformationSchemaParametersRows(string catalog)
    {
        var rows = new List<Dictionary<string, object>>();
        foreach (var procedure in GetRegisteredProcedures())
        {
            for (var index = 0; index < procedure.Parameters.Count; index++)
            {
                var parameter = procedure.Parameters[index];
                var row = NewInformationSchemaRow(InformationSchemaParametersColumns);
                row[SpecificCatalogColumn] = catalog;
                SetInformationSchemaObjectName(row, procedure.Name, SpecificSchemaColumn, SpecificNameColumn);
                row[OrdinalPositionColumn] = index + 1;
                row["parameter_mode"] = parameter.Mode switch
                {
                    ParameterMode.Out => "OUT",
                    ParameterMode.InOut => "INOUT",
                    _ => "IN",
                };
                row["is_result"] = "NO";
                row["parameter_name"] = parameter.Name;
                row[DataTypeColumn] = MapInformationSchemaProcedureDataType(parameter.TypeName);
                row[UdtCatalogColumn] = catalog;
                row[UdtSchemaColumn] = PgCatalogSchemaName;
                row[UdtNameColumn] = parameter.TypeName.ToLowerInvariant();
                row[DtdIdentifierColumn] = (index + 1).ToString();
                rows.Add(row);
            }
        }

        return rows;
    }

    /// <summary>
    /// Maps a procedure parameter's declared SQL type to the <c>data_type</c> spelling the other metadata views use,
    /// falling back to the declared name (lower-cased) for a type the engine's enum does not carry.
    /// </summary>
    private static string MapInformationSchemaProcedureDataType(string typeName) =>
        Enum.TryParse<DataType>(typeName, ignoreCase: true, out var dataType)
            ? MapInformationSchemaDataType(dataType)
            : typeName.ToLowerInvariant();

    /// <summary>
    /// One row per sequence (issue #874), from the projection <see cref="IMetadataProvider.GetSequences"/> uses, so the
    /// view and the metadata contract cannot disagree. A qualified name (<c>sales.seq</c>) reports its schema part and
    /// bare name; every value is a 64-bit integer, so <c>data_type</c> is <c>bigint</c> and the bounds are the
    /// <c>bigint</c> range (the engine has no <c>MINVALUE</c>/<c>MAXVALUE</c>/<c>CYCLE</c> options). The values are
    /// reported as integers, not as PostgreSQL's text, and <c>current_value</c> (a SharpCoreDB extension) is the value
    /// last handed out, or NULL before the first <c>NEXT VALUE FOR</c>.
    /// </summary>
    private List<Dictionary<string, object>> BuildInformationSchemaSequencesRows(string catalog)
    {
        var sequences = MetadataProjection.DescribeSequences(GetRegisteredSequences());
        var rows = new List<Dictionary<string, object>>(sequences.Count);
        foreach (var sequence in sequences)
        {
            var row = NewInformationSchemaRow(InformationSchemaSequencesColumns);
            row["sequence_catalog"] = catalog;
            row["sequence_schema"] = sequence.Schema;
            row["sequence_name"] = sequence.LocalName;
            row[DataTypeColumn] = "bigint";
            row[NumericPrecisionColumn] = 64;
            row[NumericPrecisionRadixColumn] = 2;
            row[NumericScaleColumn] = 0;
            row["start_value"] = sequence.StartWith;
            row["minimum_value"] = long.MinValue;
            row["maximum_value"] = long.MaxValue;
            row["increment"] = sequence.IncrementBy;
            row["cycle_option"] = "NO";
            row["current_value"] = sequence.CurrentValue!;
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>
    /// The schemas this engine exposes: <c>public</c>, <c>information_schema</c> and <c>pg_catalog</c>, followed by
    /// the schemas registered with <c>CREATE SCHEMA</c>.
    /// </summary>
    private List<Dictionary<string, object>> BuildInformationSchemaSchemataRows(string catalog)
    {
        var schemaNames = GetSchemaNames();
        var rows = new List<Dictionary<string, object>>(schemaNames.Count);
        foreach (var schemaName in schemaNames)
        {
            var row = NewInformationSchemaRow(InformationSchemaSchemataColumns);
            row["catalog_name"] = catalog;
            row["schema_name"] = schemaName;
            row["schema_owner"] = "admin";
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>One row per column of every base table (views carry no static column list).</summary>
    private List<Dictionary<string, object>> BuildInformationSchemaColumnsRows(string catalog)
    {
        var rows = new List<Dictionary<string, object>>();
        foreach (var tableName in this.tables.Keys.OrderBy(static name => name, StringComparer.OrdinalIgnoreCase))
        {
            var table = this.tables[tableName];
            var described = MetadataProjection.DescribeColumns(tableName, table, includeHidden: true);

            for (var index = 0; index < table.Columns.Count; index++)
            {
                var column = index < described.Count ? described[index] : null;

                // The internal _rowid key is invisible in schema discovery, as GetColumns and PRAGMA table_info keep
                // it; the ordinal positions stay storage positions, so they match pg_attribute.attnum.
                if (column is not { IsHidden: true })
                {
                    rows.Add(NewInformationSchemaBaseColumnRow(catalog, tableName, table, index, column));
                }
            }
        }

        // Issue #570: information_schema.tables already lists a view, and a metadata consumer expects the same
        // answer from information_schema.columns — the columns are derived from the view's projection, statically.
        foreach (var viewName in GetViewNames().OrderBy(static name => name, StringComparer.OrdinalIgnoreCase))
        {
            var definition = TryGetView(viewName);
            var viewColumns = Services.SqlViewColumns.Describe(
                viewName,
                definition?.SelectQuery,
                tableName => this.tables.TryGetValue(tableName, out var source)
                    ? MetadataProjection.DescribeColumns(tableName, source, includeHidden: false)
                    : [],
                definition?.Columns);

            for (var index = 0; index < viewColumns.Count; index++)
            {
                var column = viewColumns[index];
                var dataType = Enum.TryParse<DataType>(column.DataType, ignoreCase: true, out var parsed) ? parsed : DataType.String;
                var row = NewInformationSchemaRow(InformationSchemaColumnsColumns);
                row[TableCatalogColumn] = catalog;
                SetInformationSchemaObjectName(row, viewName);
                row[ColumnNameColumn] = column.Name;
                row[OrdinalPositionColumn] = index + 1;
                row["column_default"] = null!;
                row["is_nullable"] = "YES";
                row[DataTypeColumn] = MapInformationSchemaDataType(dataType);
                row[UdtCatalogColumn] = catalog;
                row[UdtSchemaColumn] = PgCatalogSchemaName;
                row[UdtNameColumn] = MapInformationSchemaUdtName(dataType);
                row[DtdIdentifierColumn] = (index + 1).ToString();
                row["is_self_referencing"] = "NO";
                row["is_identity"] = "NO";
                row["identity_cycle"] = "NO";
                row["is_generated"] = "NEVER";
                row[IsUpdatableColumn] = "NO";
                rows.Add(row);
            }
        }

        return rows;
    }

    /// <summary>One <c>information_schema.columns</c> row for the base-table column at <paramref name="index"/>.</summary>
    private static Dictionary<string, object> NewInformationSchemaBaseColumnRow(
        string catalog, string tableName, ITable table, int index, ColumnInfo? column)
    {
        var dataType = index < table.ColumnTypes.Count ? table.ColumnTypes[index] : DataType.String;
        var row = NewInformationSchemaRow(InformationSchemaColumnsColumns);
        row[TableCatalogColumn] = catalog;
        SetInformationSchemaObjectName(row, tableName);
        row[ColumnNameColumn] = table.Columns[index];
        row[OrdinalPositionColumn] = index + 1;
        // Read through ITable, so single-file tables report their NOT NULL and DEFAULT too (they are not Table).
        row["column_default"] = index < table.DefaultValues.Count
            ? table.DefaultValues[index]?.ToString() ?? null!
            : null!;
        // The described column decides, as for GetColumns: a composite key's columns are NOT NULL even where the stored
        // flag is not set (a table-level PRIMARY KEY (a, b)).
        bool notNull = column is not null ? !column.IsNullable : index < table.IsNotNull.Count && table.IsNotNull[index];
        row["is_nullable"] = notNull ? "NO" : "YES";

        // Issue #957: a column declared `json` reports its declared type as `json` — its engine type is TEXT, so the
        // engine mapping would otherwise report `text` and hide the declaration.
        var columnName = table.Columns[index];
        bool declaredJson = JsonColumnGuard.JsonColumns(table)
            .Any(json => json.Equals(columnName, StringComparison.OrdinalIgnoreCase));
        row[DataTypeColumn] = declaredJson ? "json" : MapInformationSchemaDataType(dataType);
        row[UdtCatalogColumn] = catalog;
        row[UdtSchemaColumn] = PgCatalogSchemaName;
        row[UdtNameColumn] = declaredJson ? "json" : MapInformationSchemaUdtName(dataType);
        row[DtdIdentifierColumn] = (index + 1).ToString();
        row["is_self_referencing"] = "NO";
        row["identity_cycle"] = "NO";
        row[IsUpdatableColumn] = "YES";
        if (column?.Collation is { } collation)
        {
            row[CollationCatalogColumn] = catalog;
            row[CollationSchemaColumn] = PgCatalogSchemaName;
            row[CollationNameColumn] = collation;
        }

        ApplyInformationSchemaGeneration(row, column);
        return row;
    }

    /// <summary>
    /// Fills a base-table column's computed-column and identity fields from the metadata contract (issue #874), so
    /// <c>information_schema.columns</c> agrees with <c>GetColumns</c>: <c>is_generated</c> / <c>generation_expression</c>
    /// / <c>generation_storage</c> for a computed column, <c>is_identity</c> / <c>identity_generation</c> /
    /// <c>identity_start</c> / <c>identity_increment</c> for an identity column. A plain <c>AUTOINCREMENT</c> key is not
    /// an identity column and reports <c>is_identity = 'NO'</c>.
    /// </summary>
    private static void ApplyInformationSchemaGeneration(Dictionary<string, object> row, ColumnInfo? column)
    {
        row["is_identity"] = column is { IsIdentity: true } ? "YES" : "NO";
        row["is_generated"] = column is { IsGenerated: true } ? "ALWAYS" : "NEVER";
        if (column is null)
        {
            return;
        }

        if (column.IsGenerated)
        {
            row["generation_expression"] = column.GenerationExpression!;
            row["generation_storage"] = column.GeneratedStorage!;
        }

        if (column.IsIdentity)
        {
            row["identity_generation"] = column.IdentityGeneration!;
            row["identity_start"] = column.IdentityStart?.ToString(CultureInfo.InvariantCulture)!;
            row["identity_increment"] = column.IdentityIncrement?.ToString(CultureInfo.InvariantCulture)!;
        }
    }

    /// <summary>Registered hash/B-tree indexes plus the vector indexes stored in table metadata.</summary>
    private List<Dictionary<string, object>> BuildInformationSchemaIndexesRows(string catalog)
    {
        var rows = new List<Dictionary<string, object>>();
        foreach (var tableName in this.tables.Keys.OrderBy(static name => name, StringComparer.OrdinalIgnoreCase))
        {
            var table = this.tables[tableName];

            // Issue #931: the columns a covering index was declared with INCLUDE (...) are part of the definition; the
            // catalogue reports them joined in declaration order on every row of the index.
            var includedByName = IncludedColumnsByName(table);

            // Issue #957: a JSON path index is reported with its path (index_path); it is NULL for every other kind.
            var pathByName = JsonIndexPathsByName(table);

            // One reader for every layout (IndexCatalog): it reads the declared definitions, so a reopened handle
            // reports the indexes the declaring session did. The engine's live registry used to drive this view, which
            // listed the automatic per-column indexes and then lost every row on the next open.
            foreach (var (indexName, columnName, indexType, isUnique, isPrimaryKey) in IndexCatalog.DescribeWithKey(table))
            {
                // Issue #933: is_primary marks the key's own index rows. The view used to compare the reported column
                // with the key column, so a user index declared on the key column was reported exactly like the key.
                rows.Add(NewInformationSchemaIndexRow(
                    catalog, tableName, indexName, columnName, indexType, isUnique,
                    isPrimaryKey,
                    includedByName.GetValueOrDefault(indexName),
                    pathByName.GetValueOrDefault(indexName)));
            }
        }

        return rows;
    }

    /// <summary>The declared JSON path per index name (issue #957), the <c>index_path</c> column of the view.</summary>
    /// <param name="table">The table whose definitions are read.</param>
    /// <returns>Index name → the declared path; a definition without one is absent.</returns>
    private static Dictionary<string, string?> JsonIndexPathsByName(ITable table)
    {
        var byName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in table.RegisteredIndexDefinitions)
        {
            if (definition is { Name: { Length: > 0 } name, Kind: PersistedIndexDto.JsonKind, Path: { Length: > 0 } path })
            {
                byName[name] = path;
            }
        }

        return byName;
    }

    /// <summary>The declared <c>INCLUDE</c> columns per index name, joined for the catalogue (issue #931).</summary>
    /// <param name="table">The table whose definitions are read.</param>
    /// <returns>Index name → comma-joined included columns; an index without any is absent.</returns>
    private static Dictionary<string, string?> IncludedColumnsByName(ITable table)
    {
        var byName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in table.RegisteredIndexDefinitions)
        {
            if (definition is { Name: { Length: > 0 } name, IncludedColumns: { Count: > 0 } included })
            {
                byName[name] = string.Join(",", included);
            }
        }

        return byName;
    }

    /// <summary>One <c>information_schema.indexes</c> row.</summary>
    private static Dictionary<string, object> NewInformationSchemaIndexRow(
        string catalog, string tableName, string indexName, string columnName,
        string indexType, bool isUnique, bool isPrimary, string? includedColumns, string? indexPath)
    {
        var row = NewInformationSchemaRow(InformationSchemaIndexesColumns);
        row[TableCatalogColumn] = catalog;
        SetInformationSchemaObjectName(row, tableName);
        row["index_name"] = indexName;
        row[ColumnNameColumn] = columnName;
        row["index_type"] = indexType;
        row["is_unique"] = isUnique ? "YES" : "NO";
        row["is_primary"] = isPrimary ? "YES" : "NO";
        row["included_columns"] = includedColumns!;
        row["index_path"] = indexPath!;
        return row;
    }

    /// <summary>
    /// <c>information_schema.index_usage</c> (issue #933): one row per catalogue index with its in-memory counters.
    /// The rows come from the catalogue (<see cref="IndexCatalog.DescribeWithKey"/>), so an index that was never used
    /// still has a row (zeros and a <c>NULL</c> <c>last_used</c>) and a reopened handle answers the same catalogue.
    /// </summary>
    private List<Dictionary<string, object>> BuildInformationSchemaIndexUsageRows(string catalog)
    {
        var rows = new List<Dictionary<string, object>>();
        foreach (var tableName in this.tables.Keys.OrderBy(static name => name, StringComparer.OrdinalIgnoreCase))
        {
            var table = this.tables[tableName];
            foreach (var (indexName, indexType, isPrimaryKey) in CatalogueIndexes(table))
            {
                var row = NewInformationSchemaRow(InformationSchemaIndexUsageColumns);
                row[TableCatalogColumn] = catalog;
                SetInformationSchemaObjectName(row, tableName);
                FillIndexUsageRow(row, table, indexName, indexType, isPrimaryKey);
                rows.Add(row);
            }
        }

        return rows;
    }

    /// <summary>
    /// <c>information_schema.index_redundancy</c> (issue #933): one advice row per redundant index, from
    /// <see cref="IndexRedundancy.Analyze"/>. Advice only — nothing is dropped.
    /// </summary>
    private List<Dictionary<string, object>> BuildInformationSchemaIndexRedundancyRows(string catalog)
    {
        var rows = new List<Dictionary<string, object>>();
        foreach (var tableName in this.tables.Keys.OrderBy(static name => name, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var advice in IndexRedundancy.Analyze(this.tables[tableName]))
            {
                var row = NewInformationSchemaRow(InformationSchemaIndexRedundancyColumns);
                row[TableCatalogColumn] = catalog;
                SetInformationSchemaObjectName(row, tableName);
                row["index_name"] = advice.IndexName;
                row["index_columns"] = advice.IndexColumns;
                row["redundant_with"] = advice.RedundantWith;
                row["reason"] = advice.Reason;
                rows.Add(row);
            }
        }

        return rows;
    }

    /// <summary>
    /// The catalogue indexes of one table, one entry per index name in catalogue order (the key's rows first, then the
    /// declared definitions). The usage view reads the one catalogue helper, so it names and types an index exactly as
    /// <c>information_schema.indexes</c> and <c>PRAGMA index_usage</c> do.
    /// </summary>
    /// <param name="table">The table whose catalogue is read.</param>
    /// <returns>Index name, index type and whether the row belongs to the key's own index.</returns>
    private static IEnumerable<(string IndexName, string IndexType, bool IsPrimaryKey)> CatalogueIndexes(ITable table) =>
        IndexCatalog.DistinctIndexes(table).Select(static index => (index.IndexName, index.IndexType, index.IsPrimaryKey));

    /// <summary>
    /// Fills the usage columns of one row from the table's in-memory counters: <c>seeks</c>, <c>scans</c>,
    /// <c>rows_returned</c> and <c>last_used</c> (UTC ISO-8601, or <c>NULL</c> when never used).
    /// </summary>
    private static void FillIndexUsageRow(
        Dictionary<string, object> row, ITable table, string indexName, string indexType, bool isPrimaryKey)
    {
        var usage = table.GetIndexUsage(indexName);
        row["index_name"] = indexName;
        row["index_type"] = indexType;
        row["is_primary"] = isPrimaryKey ? "YES" : "NO";
        row["seeks"] = usage.Seeks;
        row["scans"] = usage.Scans;
        row["rows_returned"] = usage.RowsReturned;
        row["last_used"] = usage.LastUsedUtc?.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)!;
    }

    /// <summary>Registered triggers with their timing, event and body.</summary>
    private List<Dictionary<string, object>> BuildInformationSchemaTriggersRows(string catalog)
    {
        var rows = new List<Dictionary<string, object>>();
        lock (_triggerLock)
        {
            foreach (var trigger in _triggers.Values.OrderBy(static definition => definition.Name, StringComparer.OrdinalIgnoreCase))
            {
                var row = NewInformationSchemaRow(InformationSchemaTriggersColumns);
                row["trigger_catalog"] = catalog;
                row["trigger_schema"] = InformationSchemaSchemaOf(trigger.TableName);
                row["trigger_name"] = trigger.Name;
                row["event_manipulation"] = trigger.Event.ToString().ToUpperInvariant();
                row["event_object_catalog"] = catalog;
                SetInformationSchemaObjectName(row, trigger.TableName, "event_object_schema", "event_object_table");
                row["action_order"] = 1;
                row["action_statement"] = trigger.Body;
                row["action_orientation"] = "ROW";
                row["action_timing"] = trigger.Timing.ToString().ToUpperInvariant();
                rows.Add(row);
            }
        }

        return rows;
    }

    /// <summary>Engine <see cref="DataType"/> → SQL-standard <c>data_type</c> name (server-catalog compatible).</summary>
    private static string MapInformationSchemaDataType(DataType dataType) => dataType switch
    {
        DataType.Integer => "integer",
        DataType.Long => "bigint",
        DataType.Real => "double precision",
        DataType.Decimal => "numeric",
        DataType.Boolean => "boolean",
        DataType.String => "text",
        DataType.Blob => "bytea",
        DataType.DateTime => "timestamp without time zone",
        DataType.Guid => "uuid",
        DataType.Ulid => "text",
        DataType.RowRef => "text",
        DataType.Vector => "vector",
        _ => "text",
    };

    /// <summary>Engine <see cref="DataType"/> → PostgreSQL <c>udt_name</c>.</summary>
    private static string MapInformationSchemaUdtName(DataType dataType) => dataType switch
    {
        DataType.Integer => "int4",
        DataType.Long => "int8",
        DataType.Real => "float8",
        DataType.Decimal => "numeric",
        DataType.Boolean => "bool",
        DataType.Blob => "bytea",
        DataType.DateTime => "timestamp",
        DataType.Guid => "uuid",
        _ => "text",
    };

    /// <summary>Maps each SELECT-list item to a (source column, output name) pair.</summary>
    private static List<(string Source, string Output)> ParseInformationSchemaProjection(
        string selectClause, string[] declaredColumns)
    {
        var projection = new List<(string Source, string Output)>();
        foreach (var item in SplitTopLevel(selectClause, ","))
        {
            var text = item.Trim();
            if (text.Length == 0)
                continue;

            if (text == "*")
            {
                foreach (var declared in declaredColumns)
                    projection.Add((declared, declared));

                continue;
            }

            var aliasPosition = IndexOfTopLevelKeyword(text, "AS", 0);
            string source;
            string output;
            if (aliasPosition > 0)
            {
                source = text[..aliasPosition].Trim();
                output = StripIdentifierQualifier(text[(aliasPosition + "AS".Length)..]);
            }
            else
            {
                var spacePosition = text.IndexOf(' ');
                if (spacePosition > 0)
                {
                    source = text[..spacePosition].Trim();
                    output = StripIdentifierQualifier(text[(spacePosition + 1)..]);
                }
                else
                {
                    source = text;
                    output = text;
                }
            }

            source = StripIdentifierQualifier(source);
            if (!declaredColumns.Contains(source, StringComparer.OrdinalIgnoreCase))
                throw new NotSupportedException($"information_schema: column '{source}' is not part of this view");

            projection.Add((source, output));
        }

        if (projection.Count == 0)
        {
            foreach (var declared in declaredColumns)
                projection.Add((declared, declared));
        }

        return projection;
    }

    /// <summary>Applies <c>ORDER BY</c> against the source columns, the projected aliases or an ordinal.</summary>
    private static List<Dictionary<string, object>> ApplyInformationSchemaOrdering(
        string sql,
        List<Dictionary<string, object>> rows,
        List<(string Source, string Output)> projection,
        string[] declaredColumns)
    {
        var orderPosition = IndexOfTopLevelKeyword(sql, "ORDER", 0);
        if (orderPosition < 0)
            return rows;

        var byPosition = IndexOfTopLevelKeyword(sql, "BY", orderPosition + "ORDER".Length);
        if (byPosition < 0)
            return rows;

        var start = byPosition + "BY".Length;
        var end = FirstClauseStart(start, sql.Length,
            [IndexOfTopLevelKeyword(sql, LimitKeyword, start), IndexOfTopLevelKeyword(sql, OffsetKeyword, start)]);
        var orderText = sql[start..end].Trim();
        if (orderText.Length == 0)
            return rows;

        IOrderedEnumerable<Dictionary<string, object>>? ordered = null;
        foreach (var item in SplitTopLevel(orderText, ","))
        {
            var spec = item.Trim();
            if (spec.Length == 0)
                continue;

            var descending = spec.EndsWith(" DESC", StringComparison.OrdinalIgnoreCase);
            if (descending || spec.EndsWith(" ASC", StringComparison.OrdinalIgnoreCase))
                spec = spec[..spec.LastIndexOf(' ')].Trim();

            var column = ResolveInformationSchemaOrderColumn(spec, projection, declaredColumns);
            object? KeySelector(Dictionary<string, object> row) => row.TryGetValue(column, out var value) ? value : null;

            if (ordered is null)
            {
                ordered = descending
                    ? rows.OrderByDescending(KeySelector, InformationSchemaValueComparer.Instance)
                    : rows.OrderBy(KeySelector, InformationSchemaValueComparer.Instance);
            }
            else
            {
                ordered = descending
                    ? ordered.ThenByDescending(KeySelector, InformationSchemaValueComparer.Instance)
                    : ordered.ThenBy(KeySelector, InformationSchemaValueComparer.Instance);
            }
        }

        return ordered?.ToList() ?? rows;
    }

    /// <summary>Resolves an ORDER BY term: ordinal, projected column/alias, or any declared column.</summary>
    private static string ResolveInformationSchemaOrderColumn(
        string spec, List<(string Source, string Output)> projection, string[] declaredColumns)
    {
        if (int.TryParse(spec, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ordinal)
            && ordinal >= 1 && ordinal <= projection.Count)
        {
            return projection[ordinal - 1].Source;
        }

        var name = StripIdentifierQualifier(spec);
        foreach (var (source, _) in projection)
        {
            if (source.Equals(name, StringComparison.OrdinalIgnoreCase))
                return source;
        }

        foreach (var (source, output) in projection)
        {
            if (output.Equals(name, StringComparison.OrdinalIgnoreCase))
                return source;
        }

        // Ordering happens before projection, so a declared column that the SELECT list omits is
        // still a valid sort key.
        var declaredMatch = declaredColumns.FirstOrDefault(declared =>
            declared.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (declaredMatch is not null)
        {
            return declaredMatch;
        }

        throw new NotSupportedException($"information_schema: ORDER BY '{name}' is not part of this view");
    }

    /// <summary>Applies <c>LIMIT</c> (also the SQLite <c>LIMIT offset, count</c> form) and <c>OFFSET</c>.</summary>
    private static List<Dictionary<string, object>> ApplyInformationSchemaLimitOffset(
        string sql, List<Dictionary<string, object>> rows)
    {
        var limitPosition = IndexOfTopLevelKeyword(sql, LimitKeyword, 0);
        var offsetPosition = IndexOfTopLevelKeyword(sql, OffsetKeyword, 0);
        if (limitPosition < 0 && offsetPosition < 0)
            return rows;

        int? limit = null;
        int? offset = null;

        if (limitPosition >= 0)
        {
            var start = limitPosition + LimitKeyword.Length;
            var end = FirstClauseStart(start, sql.Length, [offsetPosition]);
            var text = sql[start..end].Trim().TrimEnd(';');
            var comma = text.IndexOf(',');
            if (comma >= 0)
            {
                offset = ParseInformationSchemaInteger(text[..comma].Trim(), LimitKeyword);
                limit = ParseInformationSchemaInteger(text[(comma + 1)..].Trim(), LimitKeyword);
            }
            else
            {
                limit = ParseInformationSchemaInteger(text, LimitKeyword);
            }
        }

        if (offsetPosition >= 0)
        {
            var text = sql[(offsetPosition + OffsetKeyword.Length)..].Trim().TrimEnd(';');
            var space = text.IndexOf(' ');
            if (space > 0)
                text = text[..space];

            offset = ParseInformationSchemaInteger(text, OffsetKeyword);
        }

        if (offset is > 0)
            rows = [.. rows.Skip(offset.Value)];

        if (limit is >= 0)
            rows = [.. rows.Take(limit.Value)];

        return rows;
    }

    /// <summary>Parses a LIMIT/OFFSET operand, failing loudly instead of guessing.</summary>
    private static int ParseInformationSchemaInteger(string text, string clause) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new NotSupportedException($"information_schema: {clause} expects an integer (got '{text}')");

    /// <summary>Reduces every row to the requested columns, in the requested order.</summary>
    private static List<Dictionary<string, object>> ProjectInformationSchemaRows(
        List<Dictionary<string, object>> rows,
        List<(string Source, string Output)> projection,
        string[] declaredColumns)
    {
        var isDeclaredOrder = projection.Count == declaredColumns.Length;
        if (isDeclaredOrder)
        {
            for (var index = 0; index < declaredColumns.Length; index++)
            {
                if (!projection[index].Source.Equals(declaredColumns[index], StringComparison.OrdinalIgnoreCase)
                    || !projection[index].Output.Equals(declaredColumns[index], StringComparison.OrdinalIgnoreCase))
                {
                    isDeclaredOrder = false;
                    break;
                }
            }
        }

        var result = new List<Dictionary<string, object>>(rows.Count);
        foreach (var row in rows)
        {
            // `SELECT *` keeps the declared column instances untouched (no per-row copy needed).
            if (isDeclaredOrder && projection.Count == row.Count)
            {
                result.Add(row);
                continue;
            }

            var projected = new Dictionary<string, object>(projection.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (source, output) in projection)
                projected[output] = row.TryGetValue(source, out var value) ? value : null!;

            result.Add(projected);
        }

        return result;
    }

    /// <summary>Orders metadata values: strings case-insensitively, numbers numerically, nulls first.</summary>
    private sealed class InformationSchemaValueComparer : IComparer<object?>
    {
        /// <summary>Shared instance — the comparer is stateless.</summary>
        internal static readonly InformationSchemaValueComparer Instance = new();

        /// <inheritdoc />
        public int Compare(object? x, object? y)
        {
            if (ReferenceEquals(x, y))
                return 0;

            if (x is null or DBNull)
                return -1;

            if (y is null or DBNull)
                return 1;

            if (x is string leftText && y is string rightText)
                return string.Compare(leftText, rightText, StringComparison.OrdinalIgnoreCase);

            if (x is IComparable comparable && x.GetType() == y.GetType())
                return comparable.CompareTo(y);

            return string.Compare(x.ToString(), y.ToString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>The alias of a <c>COUNT(*)</c> item, when the statement names one.</summary>
    private static string? ExtractCountAlias(string selectClause)
    {
        var position = selectClause.IndexOf("COUNT(*)", StringComparison.OrdinalIgnoreCase);
        if (position < 0)
            return null;

        var tail = selectClause[(position + "COUNT(*)".Length)..].Trim();
        if (tail.Length == 0)
            return null;

        var asPosition = IndexOfTopLevelKeyword(tail, "AS", 0);
        var candidate = (asPosition >= 0 ? tail[(asPosition + "AS".Length)..] : tail).Trim().Trim('"', '`', '[', ']');
        var space = candidate.IndexOf(' ');
        if (space > 0)
            candidate = candidate[..space];

        return candidate.Length == 0 ? null : candidate;
    }

    /// <summary>Evaluates a WHERE predicate over a metadata row (OR of AND-groups, parens allowed).</summary>
    private static bool EvaluateInformationSchemaPredicate(string predicate, Dictionary<string, object> row)
    {
        foreach (var orPart in SplitTopLevel(predicate, "OR"))
        {
            var isMatch = true;
            foreach (var andPart in SplitTopLevel(orPart, "AND"))
            {
                var atom = andPart.Trim();
                if (atom.Length == 0)
                    continue;

                var matches = IsFullyParenthesised(atom)
                    ? EvaluateInformationSchemaPredicate(atom[1..^1], row)
                    : EvaluateInformationSchemaAtom(atom, row);

                if (matches)
                    continue;

                isMatch = false;
                break;
            }

            if (isMatch)
                return true;
        }

        return false;
    }

    /// <summary>Evaluates a single comparison atom such as <c>table_name LIKE 'a%'</c>.</summary>
    private static bool EvaluateInformationSchemaAtom(string atom, Dictionary<string, object> row)
    {
        if (atom.StartsWith("NOT ", StringComparison.OrdinalIgnoreCase))
            return !EvaluateInformationSchemaPredicate(atom["NOT ".Length..], row);

        var isNotNullPosition = IndexOfTopLevelKeyword(atom, "IS NOT NULL", 0);
        if (isNotNullPosition >= 0)
            return ResolveInformationSchemaColumn(atom[..isNotNullPosition], row) is not null;

        var isNullPosition = IndexOfTopLevelKeyword(atom, "IS NULL", 0);
        if (isNullPosition >= 0)
            return ResolveInformationSchemaColumn(atom[..isNullPosition], row) is null;

        var notLikePosition = IndexOfTopLevelKeyword(atom, "NOT LIKE", 0);
        if (notLikePosition >= 0)
        {
            var value = ResolveInformationSchemaColumn(atom[..notLikePosition], row);
            return !MatchInformationSchemaLike(value, ParseInformationSchemaLiteral(atom[(notLikePosition + "NOT LIKE".Length)..]));
        }

        var likePosition = IndexOfTopLevelKeyword(atom, "LIKE", 0);
        if (likePosition >= 0)
        {
            var value = ResolveInformationSchemaColumn(atom[..likePosition], row);
            return MatchInformationSchemaLike(value, ParseInformationSchemaLiteral(atom[(likePosition + "LIKE".Length)..]));
        }

        var notInPosition = IndexOfTopLevelKeyword(atom, "NOT IN", 0);
        if (notInPosition >= 0)
        {
            var value = ResolveInformationSchemaColumn(atom[..notInPosition], row);
            return !EvaluateInformationSchemaInList(value, atom[(notInPosition + "NOT IN".Length)..]);
        }

        var inPosition = IndexOfTopLevelKeyword(atom, "IN", 0);
        if (inPosition >= 0)
        {
            var value = ResolveInformationSchemaColumn(atom[..inPosition], row);
            return EvaluateInformationSchemaInList(value, atom[(inPosition + "IN".Length)..]);
        }

        // Two-character operators are probed before their prefixes so `>=` never reads as `>`.
        foreach (var comparisonOperator in (string[])["<>", "!=", "<=", ">=", "=", "<", ">"])
        {
            var operatorPosition = FindTopLevelOperator(atom, comparisonOperator);
            if (operatorPosition < 0)
                continue;

            var left = ResolveInformationSchemaColumn(atom[..operatorPosition], row);
            var right = ParseInformationSchemaLiteral(atom[(operatorPosition + comparisonOperator.Length)..]);
            return CompareInformationSchemaValues(left, right, comparisonOperator);
        }

        throw new NotSupportedException($"information_schema: unsupported predicate '{atom}'");
    }

    /// <summary>Reads a column value from a metadata row, rejecting columns the view does not expose.</summary>
    private static object? ResolveInformationSchemaColumn(string text, Dictionary<string, object> row)
    {
        var column = StripIdentifierQualifier(text);
        if (column.Length == 0 || !row.TryGetValue(column, out var value))
            throw new NotSupportedException($"information_schema: column '{text.Trim()}' is not part of this view");

        return value is null or DBNull ? null : value;
    }

    /// <summary>Parses a string, numeric, boolean or NULL literal.</summary>
    private static object? ParseInformationSchemaLiteral(string text)
    {
        var literal = text.Trim().TrimEnd(';');
        if (literal.Length == 0)
            throw new NotSupportedException("information_schema: missing value in predicate");

        if (literal.Length >= 2 && literal[0] == '\'' && literal[^1] == '\'')
            return literal[1..^1].Replace("''", "'", StringComparison.Ordinal);

        if (literal.Equals("NULL", StringComparison.OrdinalIgnoreCase))
            return null;

        if (literal.Equals("TRUE", StringComparison.OrdinalIgnoreCase))
            return true;

        if (literal.Equals("FALSE", StringComparison.OrdinalIgnoreCase))
            return false;

        if (double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return number;

        throw new NotSupportedException($"information_schema: unsupported literal '{literal}'");
    }

    /// <summary>Matches a metadata value against a SQL <c>LIKE</c> pattern (<c>%</c> and <c>_</c>).</summary>
    private static bool MatchInformationSchemaLike(object? value, object? pattern)
    {
        if (value is null || pattern is not string patternText)
            return false;

        var regex = new StringBuilder("^");
        foreach (var c in patternText)
        {
            switch (c)
            {
                case '%':
                    regex.Append(".*");
                    break;
                case '_':
                    regex.Append('.');
                    break;
                default:
                    regex.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }

        regex.Append('$');
        return Regex.IsMatch(
            value.ToString() ?? string.Empty,
            regex.ToString(),
            RegexOptions.IgnoreCase | RegexOptions.Singleline,
            TimeSpan.FromSeconds(1));
    }

    /// <summary>Evaluates <c>col IN (a, b, …)</c> for literal lists.</summary>
    private static bool EvaluateInformationSchemaInList(object? value, string listText)
    {
        var inner = listText.Trim();
        if (inner.StartsWith('(') && inner.EndsWith(')'))
            inner = inner[1..^1];

        foreach (var item in SplitTopLevel(inner, ","))
        {
            var literal = ParseInformationSchemaLiteral(item);
            if (CompareInformationSchemaValues(value, literal, "="))
                return true;
        }

        return false;
    }

    /// <summary>SQL comparison semantics: a NULL operand never satisfies <c>=</c>/<c>&lt;</c>/…</summary>
    private static bool CompareInformationSchemaValues(object? left, object? right, string comparisonOperator)
    {
        // Three-valued logic: UNKNOWN is not TRUE, so a NULL comparison filters the row out.
        if (left is null || right is null)
            return false;

        var comparison = CompareInformationSchemaRawValues(left, right);
        return comparisonOperator switch
        {
            "=" => comparison == 0,
            "<>" or "!=" => comparison != 0,
            "<" => comparison < 0,
            "<=" => comparison <= 0,
            ">" => comparison > 0,
            ">=" => comparison >= 0,
            _ => throw new NotSupportedException($"information_schema: unsupported operator '{comparisonOperator}'"),
        };
    }

    /// <summary>Compares two non-null metadata values: numeric when both are numbers, else text.</summary>
    private static int CompareInformationSchemaRawValues(object left, object right)
    {
        if (left is string leftText && right is string rightText)
            return string.Compare(leftText, rightText, StringComparison.OrdinalIgnoreCase);

        if (IsInformationSchemaNumber(left, out var leftNumber) && IsInformationSchemaNumber(right, out var rightNumber))
            return leftNumber.CompareTo(rightNumber);

        return string.Compare(left.ToString(), right.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True for the numeric value kinds this layer uses (ordinals, LIMIT operands).</summary>
    private static bool IsInformationSchemaNumber(object value, out double number)
    {
        switch (value)
        {
            case int intValue:
                number = intValue;
                return true;
            case long longValue:
                number = longValue;
                return true;
            case double doubleValue:
                number = doubleValue;
                return true;
            case decimal decimalValue:
                number = (double)decimalValue;
                return true;
            default:
                number = 0;
                return false;
        }
    }

    /// <summary>Finds a comparison operator outside literals and parentheses.</summary>
    private static int FindTopLevelOperator(string text, string comparisonOperator)
    {
        var depth = 0;
        var inLiteral = false;
        var i = 0;
        while (i + comparisonOperator.Length <= text.Length)
        {
            var c = text[i];
            if (inLiteral)
            {
                if (c == '\'')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\'')
                    {
                        i += 2;
                        continue;
                    }

                    inLiteral = false;
                }

                i++;
                continue;
            }

            if (c == '\'')
            {
                inLiteral = true;
                i++;
                continue;
            }

            if (c == '(')
            {
                depth++;
                i++;
                continue;
            }

            if (c == ')')
            {
                depth--;
                i++;
                continue;
            }

            if (depth != 0 || c != comparisonOperator[0])
            {
                i++;
                continue;
            }

            if (string.CompareOrdinal(text, i, comparisonOperator, 0, comparisonOperator.Length) == 0)
                return i;

            i++;
        }

        return -1;
    }
}
