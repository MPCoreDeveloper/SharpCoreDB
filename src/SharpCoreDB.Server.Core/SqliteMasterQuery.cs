// <copyright file="SqliteMasterQuery.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core;

using System.Text.RegularExpressions;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Server.Core.Catalog;

/// <summary>
/// Answers <c>sqlite_master</c> / <c>sqlite_schema</c> queries over gRPC from the engine's own metadata, honouring
/// the SELECT projection, a literal WHERE filter and a single-column ORDER BY, and emitting index rows
/// (issue #558). The engine's parser returned five fixed columns for tables and triggers only, ignored the
/// projection and <c>ORDER BY</c>, synthesized <c>CREATE TABLE x (...)</c>, and never returned indexes.
/// <para>
/// This mirrors what the local ADO.NET provider does (it redirects <c>sqlite_master</c> to the metadata provider),
/// so the remote and local paths answer the same shape instead of drifting.
/// </para>
/// </summary>
public static class SqliteMasterQuery
{
    private static readonly string[] AllColumns = ["type", "name", "tbl_name", "rootpage", "sql"];

    /// <summary>Gets whether a statement targets <c>sqlite_master</c> or <c>sqlite_schema</c>.</summary>
    /// <param name="sql">The SQL text.</param>
    /// <returns>True when the statement is a catalog query.</returns>
    public static bool IsSqliteMaster(string sql) =>
        !string.IsNullOrEmpty(sql) &&
        (sql.Contains("sqlite_master", StringComparison.OrdinalIgnoreCase) ||
         sql.Contains("sqlite_schema", StringComparison.OrdinalIgnoreCase));

    /// <summary>The projected catalog rows and the output column names, in ordinal order.</summary>
    /// <param name="Columns">Output column names.</param>
    /// <param name="Rows">Projected rows.</param>
    public sealed record Result(IReadOnlyList<string> Columns, List<Dictionary<string, object>> Rows);

    /// <summary>Executes a <c>sqlite_master</c> query against the live schema.</summary>
    /// <param name="database">The live database.</param>
    /// <param name="sql">The SQL statement.</param>
    /// <returns>The projected rows and columns.</returns>
    public static Result Execute(IDatabase database, string sql)
    {
        ArgumentNullException.ThrowIfNull(database);

        var rows = BuildCatalogRows(database);
        rows = ApplyWhere(rows, sql);
        ApplyOrderBy(rows, sql);

        var columns = ResolveColumns(sql);
        var projected = new List<Dictionary<string, object>>(rows.Count);
        foreach (var row in rows)
        {
            var item = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var column in columns)
            {
                item[column] = row.TryGetValue(column, out var value) ? value : string.Empty;
            }

            projected.Add(item);
        }

        return new Result(columns, projected);
    }

    private static List<Dictionary<string, object>> BuildCatalogRows(IDatabase database)
    {
        var rows = new List<Dictionary<string, object>>();
        foreach (var table in SchemaCatalog.ReadTables(database, tableName: null, includeIndexes: true, includeConstraints: false))
        {
            rows.Add(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["type"] = "table",
                ["name"] = table.Name,
                ["tbl_name"] = table.Name,
                ["rootpage"] = 0,
                ["sql"] = BuildCreateTable(table),
            });

            foreach (var index in table.Indexes)
            {
                rows.Add(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                {
                    ["type"] = "index",
                    ["name"] = index.Name,
                    ["tbl_name"] = index.TableName,
                    ["rootpage"] = 0,
                    ["sql"] = BuildCreateIndex(index),
                });
            }
        }

        return rows;
    }

    private static string BuildCreateTable(SchemaCatalog.TableDescriptor table)
    {
        var primaryKey = table.Columns.Where(column => column.IsPrimaryKey).ToList();
        var definitions = new List<string>(table.Columns.Count + 1);

        foreach (var column in table.Columns)
        {
            var parts = new List<string> { Quote(column.Name), column.TypeName };
            if (primaryKey.Count == 1 && column.IsPrimaryKey)
            {
                parts.Add("PRIMARY KEY");
            }

            if (!column.IsNullable)
            {
                parts.Add("NOT NULL");
            }

            if (column.IsUnique)
            {
                parts.Add("UNIQUE");
            }

            if (column.IsAutoIncrement)
            {
                parts.Add("AUTOINCREMENT");
            }

            definitions.Add(string.Join(' ', parts));
        }

        if (primaryKey.Count > 1)
        {
            definitions.Add($"PRIMARY KEY ({string.Join(", ", primaryKey.Select(column => Quote(column.Name)))})");
        }

        return $"CREATE TABLE {Quote(table.Name)} ({string.Join(", ", definitions)})";
    }

    private static string BuildCreateIndex(SchemaCatalog.IndexDescriptor index) =>
        $"CREATE {(index.IsUnique ? "UNIQUE " : string.Empty)}INDEX {Quote(index.Name)} ON {Quote(index.TableName)} ({Quote(index.ColumnName)})";

    private static string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"")}\"";

    private static List<Dictionary<string, object>> ApplyWhere(List<Dictionary<string, object>> rows, string sql)
    {
        var whereIndex = SqlProjection.FindTopLevelKeyword(sql, "WHERE");
        if (whereIndex < 0)
        {
            return rows;
        }

        var clause = sql[(whereIndex + 5)..];
        var end = MinPositive(
            SqlProjection.FindTopLevelKeyword(clause, "ORDER"),
            SqlProjection.FindTopLevelKeyword(clause, "LIMIT"),
            SqlProjection.FindTopLevelKeyword(clause, "GROUP"));
        if (end >= 0)
        {
            clause = clause[..end];
        }

        var conditions = new List<(string Column, string? Equal, string? Like)>();
        foreach (var part in SplitByAnd(clause))
        {
            var text = part.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            var likeIndex = SqlProjection.FindTopLevelKeyword(text, "LIKE");
            if (likeIndex >= 0)
            {
                conditions.Add((NormalizeColumn(text[..likeIndex]), null, text[(likeIndex + 4)..].Trim().Trim('\'', '"')));
                continue;
            }

            var equals = text.IndexOf('=');
            if (equals > 0)
            {
                conditions.Add((NormalizeColumn(text[..equals]), text[(equals + 1)..].Trim().Trim('\'', '"'), null));
            }
        }

        if (conditions.Count == 0)
        {
            return rows;
        }

        return rows.Where(row => conditions.All(condition =>
        {
            if (!row.TryGetValue(condition.Column, out var raw))
            {
                return true;
            }

            var value = raw?.ToString() ?? string.Empty;
            if (condition.Equal is not null)
            {
                return value.Equals(condition.Equal, StringComparison.OrdinalIgnoreCase);
            }

            return condition.Like is null || LikeMatch(value, condition.Like);
        })).ToList();
    }

    private static IEnumerable<string> SplitByAnd(string clause)
    {
        var remaining = clause;
        while (true)
        {
            var index = SqlProjection.FindTopLevelKeyword(remaining, "AND");
            if (index < 0)
            {
                yield return remaining;
                yield break;
            }

            yield return remaining[..index];
            remaining = remaining[(index + 3)..];
        }
    }

    private static string NormalizeColumn(string column) =>
        column.Trim().Trim('"', '`', '[', ']').ToLowerInvariant();

    private static bool LikeMatch(string value, string pattern)
    {
        var regex = "^" + Regex.Escape(pattern).Replace("%", ".*").Replace("_", ".") + "$";
        return Regex.IsMatch(value, regex, RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    }

    private static void ApplyOrderBy(List<Dictionary<string, object>> rows, string sql)
    {
        var orderIndex = SqlProjection.FindTopLevelKeyword(sql, "ORDER");
        if (orderIndex < 0)
        {
            return;
        }

        var afterOrder = sql[(orderIndex + 5)..].TrimStart();
        if (!afterOrder.StartsWith("BY", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var spec = afterOrder[2..].Trim();
        var limitIndex = SqlProjection.FindTopLevelKeyword(spec, "LIMIT");
        if (limitIndex >= 0)
        {
            spec = spec[..limitIndex];
        }

        var first = spec.Split(',')[0].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (first.Length == 0)
        {
            return;
        }

        var column = NormalizeColumn(first[0]);
        var descending = first.Length > 1 && first[1].Equals("DESC", StringComparison.OrdinalIgnoreCase);
        string Key(Dictionary<string, object> row) =>
            row.TryGetValue(column, out var value) ? value?.ToString() ?? string.Empty : string.Empty;

        var sorted = descending
            ? rows.OrderByDescending(Key, StringComparer.OrdinalIgnoreCase)
            : rows.OrderBy(Key, StringComparer.OrdinalIgnoreCase);

        rows.Clear();
        rows.AddRange(sorted);
    }

    private static IReadOnlyList<string> ResolveColumns(string sql)
    {
        if (!SqlProjection.TryGetSelectList(sql, out var selectList, out _))
        {
            return AllColumns;
        }

        var columns = new List<string>();
        foreach (var item in SqlProjection.SplitTopLevel(selectList, ','))
        {
            var text = item.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (text == "*")
            {
                return AllColumns;
            }

            columns.Add(SqlProjection.ParseOutputName(text));
        }

        return columns.Count > 0 ? columns : AllColumns;
    }

    private static int MinPositive(params int[] values)
    {
        var result = -1;
        foreach (var value in values)
        {
            if (value >= 0 && (result < 0 || value < result))
            {
                result = value;
            }
        }

        return result;
    }

}


