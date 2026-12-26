// <copyright file="SqlParser.SchemaTables.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Text;
using System.Text.RegularExpressions;
using SharpCoreDB.Interfaces;

/// <summary>
/// SqlParser partial: SQLite's schema tables as SQLite answers them, on both storages.
/// <list type="bullet">
/// <item><c>sqlite_master</c> / <c>sqlite_schema</c> is a table of <c>type, name, tbl_name, rootpage, sql</c> rows (each
/// table with its CREATE TABLE text, its automatic and declared indexes, each view and trigger), read by the ordinary
/// SELECT path: any projection, WHERE, ORDER BY, aggregate or join over it. It was answered by a handler that read only
/// <c>type = '…'</c> and <c>name = '…'</c> filters and returned every column whatever the select list named.</item>
/// <item><c>PRAGMA table_info</c>, <c>index_list</c>, <c>index_info</c> and <c>foreign_key_list</c>, and their table-valued
/// forms (<c>pragma_table_info('t')</c>, …), a table-valued form whose argument is a column of another source included:
/// <c>FROM sqlite_master m JOIN pragma_table_info(m.name) p</c> reads every table's columns. <c>table_info</c> answers
/// for a view too.</item>
/// </list>
/// </summary>
public partial class SqlParser
{
    private static readonly string[] SchemaColumns = ["type", "name", "tbl_name", "rootpage", "sql"];

    private const string TableInfoKeyword = "table_info";

    private static readonly Dictionary<string, string[]> PragmaColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        [TableInfoKeyword] = ["cid", "name", "type", "notnull", "dflt_value", "pk"],
        ["index_list"] = ["seq", "name", "unique", "origin", "partial"],
        ["index_info"] = ["seqno", "cid", "name"],
        ["index_usage"] = ["index_name", "index_type", "is_primary", "seeks", "scans", "rows_returned", "last_used"],
        ["foreign_key_list"] = ["id", "seq", "table", "from", "to", "on_update", "on_delete", "match"],
    };

    /// <summary>A schema pragma statement: <c>PRAGMA [main.]name(arg)</c> or <c>PRAGMA name = arg</c>.</summary>
    private static readonly Regex SchemaPragmaRegex = new(
        @"^\s*PRAGMA\s+(?:(?:main|temp)\.)?(?<name>table_info|index_list|index_info|index_usage|foreign_key_list)\s*" +
        @"(?:\(\s*(?<paren>[^)]*?)\s*\)|=\s*(?<equals>[^\s;]+))\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// A schema source in a FROM clause: <c>sqlite_master</c>, <c>sqlite_schema</c> or a table-valued schema pragma, after
    /// FROM, JOIN or a comma, with its argument and its alias.
    /// </summary>
    private static readonly Regex SchemaSourceRegex = new(
        @"(?<lead>\bFROM\b|\bJOIN\b|,)\s*(?:(?:main|temp)\.)?" +
        @"(?<name>sqlite_master|sqlite_schema|pragma_(?:table_info|index_list|index_info|index_usage|foreign_key_list))\b" +
        @"(?:\s*\(\s*(?<arg>[^()]*?)\s*\))?" +
        @"(?:\s+(?:AS\s+)?(?<alias>(?!(?:WHERE|ORDER|GROUP|HAVING|LIMIT|OFFSET|JOIN|LEFT|RIGHT|FULL|INNER|OUTER|CROSS|NATURAL|UNION|EXCEPT|INTERSECT|ON|USING|WINDOW)\b)[A-Za-z_][A-Za-z0-9_]*))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>A column reference used as a table-valued pragma's argument: <c>m.name</c>, <c>name</c>.</summary>
    private static readonly Regex ColumnArgumentRegex = new(
        @"^(?:[A-Za-z_][A-Za-z0-9_]*\.)?[A-Za-z_][A-Za-z0-9_]*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Answers <c>PRAGMA table_info</c>, <c>index_list</c>, <c>index_info</c> or <c>foreign_key_list</c> with SQLite's rows;
    /// an object that does not exist answers no row, as in SQLite. False for any other statement.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="rows">The rows, when the statement is one of these pragmas.</param>
    /// <returns><see langword="true"/> when the statement was answered.</returns>
    internal bool TryExecuteSchemaPragma(string sql, out List<Dictionary<string, object>> rows)
    {
        rows = [];
        var match = SchemaPragmaRegex.Match(sql);
        if (!match.Success)
        {
            return false;
        }

        var argument = match.Groups["paren"].Success ? match.Groups["paren"].Value : match.Groups["equals"].Value;
        rows = PragmaRows(match.Groups["name"].Value, SqlPragma.ResolveArgument(argument, null));
        return true;
    }

    /// <summary>
    /// Rewrites each schema source of a query into a derived table of its rows, so the ordinary SELECT path answers it.
    /// A table-valued pragma whose argument is a column of another source (<c>pragma_table_info(m.name)</c>) becomes the
    /// rows of every object with a hidden-in-SQLite <c>arg</c> column, joined on <c>arg = m.name</c>.
    /// </summary>
    private void RewriteSchemaSources(ref string sql, ref string[] parts, IReadOnlyDictionary<string, object?>? parameters)
    {
        if (!sql.Contains("sqlite_", StringComparison.OrdinalIgnoreCase) &&
            !sql.Contains("pragma_", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Only a statement that reads rows now: a view or trigger body keeps its text and reads the schema when it runs.
        if (parts.Length == 0 || !(parts[0].StartsWith('(') || parts[0].ToUpperInvariant() is
                "SELECT" or "WITH" or "INSERT" or "REPLACE" or "UPDATE" or "DELETE" or "VALUES"))
        {
            return;
        }

        var matches = SchemaSourceRegex.Matches(sql);
        if (matches.Count == 0)
        {
            return;
        }

        var rewritten = sql;
        for (int m = matches.Count - 1; m >= 0; m--)
        {
            rewritten = RewriteSchemaSource(rewritten, matches[m], parameters);
        }

        sql = rewritten;
        parts = SqlLiteralScanner.SplitStatement(sql);
    }

    private string RewriteSchemaSource(string sql, Match match, IReadOnlyDictionary<string, object?>? parameters)
    {
        var lead = match.Groups["lead"].Value;
        var name = match.Groups["name"].Value;
        var alias = match.Groups["alias"].Success ? match.Groups["alias"].Value : name;
        var before = sql[..match.Index];
        var after = sql[(match.Index + match.Length)..];
        if (!name.StartsWith("pragma_", StringComparison.OrdinalIgnoreCase))
        {
            return $"{before}{lead} {DerivedTable(SchemaRows(), SchemaColumns, alias)}{after}";
        }

        var pragma = name["pragma_".Length..];
        var columns = PragmaColumns[pragma];
        var argument = match.Groups["arg"].Value.Trim();
        bool correlated = ColumnArgumentRegex.IsMatch(argument) &&
            (argument.Contains('.') || !lead.Equals("FROM", StringComparison.OrdinalIgnoreCase));
        if (!correlated)
        {
            var rows = PragmaRows(pragma, SqlPragma.ResolveArgument(argument, parameters));
            return $"{before}{lead} {DerivedTable(ToRowValues(rows, columns), columns, alias)}{after}";
        }

        // Every object's rows, each carrying the object's name in `arg`, joined to the source the argument reads.
        var all = new List<object?[]>();
        foreach (var objectName in PragmaObjectNames(pragma))
        {
            foreach (var row in ToRowValues(PragmaRows(pragma, objectName), columns))
            {
                all.Add([.. row, objectName]);
            }
        }

        var derived = DerivedTable(all, [.. columns, "arg"], alias);
        var condition = $"{alias}.arg = {argument}";
        if (lead == ",")
        {
            return $"{before} JOIN {derived} ON {condition}{after}";
        }

        if (lead.Equals("JOIN", StringComparison.OrdinalIgnoreCase))
        {
            var on = Regex.Match(after, @"^\s*ON\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            return on.Success
                ? $"{before}{lead} {derived} ON {condition} AND{after[on.Length..]}"
                : $"{before}{lead} {derived} ON {condition}{after}";
        }

        var where = Regex.Match(after, @"^\s*WHERE\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        return where.Success
            ? $"{before}{lead} {derived} WHERE {condition} AND{after[where.Length..]}"
            : $"{before}{lead} {derived} WHERE {condition}{after}";
    }

    /// <summary>The rows of one schema pragma for one object; none when the object does not exist.</summary>
    private List<Dictionary<string, object>> PragmaRows(string pragma, string objectName)
    {
        if (objectName.Length == 0)
        {
            return [];
        }

        if (pragma.Equals("index_info", StringComparison.OrdinalIgnoreCase))
        {
            return SqlPragma.BuildIndexInfo(this.tables, objectName);
        }

        if (!SqlPragma.TryResolveTable(this.tables, objectName, out var table))
        {
            return pragma.Equals(TableInfoKeyword, StringComparison.OrdinalIgnoreCase) ? ViewTableInfo(objectName) : [];
        }

        return pragma.ToLowerInvariant() switch
        {
            TableInfoKeyword => SqlPragma.BuildTableInfo(table, objectName),
            "index_list" => SqlPragma.BuildIndexList(table, TableNameOf(table, objectName)),
            "index_usage" => SqlPragma.BuildIndexUsage(table),
            _ => SqlPragma.BuildForeignKeyList(table),
        };
    }

    /// <summary>The names a correlated table-valued pragma can be called with: the tables (and views), or the indexes.</summary>
    private IEnumerable<string> PragmaObjectNames(string pragma)
    {
        if (pragma.Equals("index_info", StringComparison.OrdinalIgnoreCase))
        {
            return this.tables.SelectMany(static t => SqlPragma.Indexes(t.Value, t.Key).Select(static i => i.Name));
        }

        var names = this.tables.Keys.ToList();
        if (pragma.Equals(TableInfoKeyword, StringComparison.OrdinalIgnoreCase))
        {
            names.AddRange(GetRegisteredViews().Select(static v => v.Name));
        }

        return names;
    }

    /// <summary>
    /// <c>table_info</c> of a view: each result column's name, and the declared type of a column it reads straight from a
    /// table (an expression has none), as SQLite reports a view. A declared column list renames them.
    /// </summary>
    private List<Dictionary<string, object>> ViewTableInfo(string name)
    {
        if (TryGetView(name) is not { } view)
        {
            return [];
        }

        SelectNode? select;
        try
        {
            select = new EnhancedSqlParser().Parse(view.SelectQuery) as SelectNode;
        }
        catch (InvalidOperationException)
        {
            select = null;
        }

        if (select is null)
        {
            return [];
        }

        var sources = new List<(string Alias, ITable Table)>();
        if (select.From is { } from)
        {
            foreach (var source in from.Joins.Select(static j => j.Table).Prepend(from))
            {
                if (this.tables.TryGetValue(source.TableName, out var sourceTable))
                {
                    sources.Add((string.IsNullOrEmpty(source.Alias) ? source.TableName : source.Alias, sourceTable));
                }
            }
        }

        var columns = new List<(string Name, string Type)>();
        foreach (var column in select.Columns)
        {
            columns.AddRange(ViewColumns(column, sources));
        }

        var rows = new List<Dictionary<string, object>>(columns.Count);
        for (int i = 0; i < columns.Count; i++)
        {
            rows.Add(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["cid"] = i,
                ["name"] = view.Columns is { Count: > 0 } declared && i < declared.Count ? declared[i] : columns[i].Name,
                ["type"] = columns[i].Type,
                ["notnull"] = 0,
                ["dflt_value"] = DBNull.Value,
                ["pk"] = 0,
            });
        }

        return rows;
    }

    private static IEnumerable<(string Name, string Type)> ViewColumns(ColumnNode column, List<(string Alias, ITable Table)> sources)
    {
        if (column.IsWildcard)
        {
            return sources
                .Where(s => string.IsNullOrEmpty(column.TableAlias) || s.Alias.Equals(column.TableAlias, StringComparison.OrdinalIgnoreCase))
                .SelectMany(static s => SqlPragma.VisibleColumns(s.Table).Select(c => (c, SqlPragma.DeclaredType(s.Table, c))));
        }

        var name = column.Alias ?? column.Name;
        if (column.Expression is not null || column.AggregateFunction is not null || column.WindowFunction is not null)
        {
            return [(name, string.Empty)];
        }

        var source = sources.Find(s =>
            (string.IsNullOrEmpty(column.TableAlias) || s.Alias.Equals(column.TableAlias, StringComparison.OrdinalIgnoreCase)) &&
            s.Table.Columns.Contains(column.Name, StringComparer.OrdinalIgnoreCase));
        return [(name, source.Table is null ? string.Empty : SqlPragma.DeclaredType(source.Table, column.Name))];
    }

    /// <summary>
    /// The <c>sqlite_master</c> rows: each table with its CREATE TABLE text, then its automatic indexes (no text) and its
    /// declared indexes, then each view and each trigger.
    /// </summary>
    private List<object?[]> SchemaRows()
    {
        var rows = new List<object?[]>();
        foreach (var (name, table) in this.tables)
        {
            rows.Add(["table", name, name, 0, table.CreateSql ?? DescribedCreateTable(name, table)]);
            foreach (var index in SqlPragma.Indexes(table, name))
            {
                rows.Add(["index", index.Name, name, 0, index.Sql]);
            }
        }

        foreach (var view in GetRegisteredViews())
        {
            var columns = view.Columns is { Count: > 0 } declared ? $"({string.Join(", ", declared)})" : string.Empty;
            rows.Add(["view", view.Name, view.Name, 0, $"CREATE VIEW {view.Name}{columns} AS {view.SelectQuery}"]);
        }

        lock (_triggerLock)
        {
            foreach (var trigger in _triggers.Values)
            {
                rows.Add(["trigger", trigger.Name, trigger.TableName, 0, TriggerText(trigger)]);
            }
        }

        return rows;
    }

    /// <summary>A CREATE TABLE text from a table's columns, for a table that keeps none (created before it was recorded).</summary>
    private static string DescribedCreateTable(string name, ITable table)
    {
        var columns = SqlPragma.VisibleColumns(table).Select(c => $"{c} {SqlPragma.DeclaredType(table, c)}".TrimEnd());
        return $"CREATE TABLE {name}({string.Join(", ", columns)})";
    }

    private static string TriggerText(TriggerDefinition trigger)
    {
        var timing = trigger.Timing switch
        {
            TriggerTiming.Before => "BEFORE",
            TriggerTiming.After => "AFTER",
            _ => "INSTEAD OF",
        };
        var body = trigger.Body.Trim();
        return $"CREATE TRIGGER {trigger.Name} {timing} {trigger.Event.ToString().ToUpperInvariant()} ON {trigger.TableName} " +
            $"BEGIN {body}{(body.EndsWith(';') ? string.Empty : ";")} END";
    }

    /// <summary>The name a table is registered under, for the automatic index names it carries.</summary>
    private string TableNameOf(ITable table, string fallback) =>
        this.tables.FirstOrDefault(t => ReferenceEquals(t.Value, table)).Key ?? fallback;

    private static List<object?[]> ToRowValues(List<Dictionary<string, object>> rows, string[] columns) =>
        rows.ConvertAll(row => columns.Select(c => row.TryGetValue(c, out var value) ? value : null).ToArray());

    /// <summary><c>(VALUES (…), …) AS alias(columns)</c>, or an empty derived table with those columns.</summary>
    private static string DerivedTable(List<object?[]> rows, string[] columns, string alias)
    {
        var columnList = string.Join(", ", columns.Select(QuoteSchemaColumn));
        if (rows.Count == 0)
        {
            var nulls = string.Join(", ", columns.Select(static _ => "NULL"));
            return $"(SELECT * FROM (VALUES ({nulls})) AS _empty({columnList}) WHERE 1 = 0) AS {alias}";
        }

        var values = new StringBuilder();
        foreach (var row in rows)
        {
            values.Append(values.Length == 0 ? "(" : ", (");
            values.AppendJoin(", ", row.Select(SqlPragma.ToSqlLiteral));
            values.Append(')');
        }

        return $"(VALUES {values}) AS {alias}({columnList})";
    }

    /// <summary>A schema column name, quoted when it is a keyword (<c>"unique"</c>, <c>"table"</c>, <c>"from"</c>, …).</summary>
    private static string QuoteSchemaColumn(string column) =>
        column is "unique" or "table" or "from" or "to" or "match" ? $"\"{column}\"" : column;
}
