// <copyright file="SqlParser.TSql.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Text.RegularExpressions;

/// <summary>
/// SqlParser partial: T-SQL profile syntax (spec 010 Phase 4). Rewrites T-SQL-only forms into the engine's native
/// SQL surface while the <see cref="SqlDialectKind.TSql"/> profile is active.
/// </summary>
public partial class SqlParser
{
    private static readonly Regex TsqlInsertOutputPattern = new(
        @"^(?<head>\s*INSERT\s+INTO\s+(?:""[^""]+""|\[[^\]]+\]|[^\s(]+)\s*(?:\([^)]*\))?\s+)OUTPUT\s+(?<output>.+?)\s+(?<tail>(?:VALUES|SELECT|WITH)\b.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TsqlUpdateOutputPattern = new(
        @"^(?<head>\s*UPDATE\s+\S+\s+SET\s+.+?)\s+OUTPUT\s+(?<output>.+?)(?<tail>\s+WHERE\b.+|\s*;?\s*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TsqlDeleteOutputPattern = new(
        @"^(?<head>\s*DELETE\s+(?:FROM\s+)?\S+\s+)OUTPUT\s+(?<output>.+?)(?<tail>\s+WHERE\b.+|\s*;?\s*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>Whether this parser runs the T-SQL dialect profile.</summary>
    internal bool IsTSqlProfile =>
        DialectContext.Effective(config?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.TSql;

    /// <summary>Applies T-SQL statement rewrites when the T-SQL profile is active.</summary>
    private string PreprocessTSqlSql(string sql)
    {
        if (!IsTSqlProfile)
        {
            return sql;
        }

        // Issue #935 (FR-2): foreign encodings are refused by name before any rewrite runs — the OUTPUT rewrite below
        // emits RETURNING internally, so the check reads the statement SQL Server would have been sent.
        TsqlForeignSyntax.Refuse(sql);

        sql = RewriteTsqlVariables(sql);
        sql = TsqlQuerySyntax.RewriteTop(sql);
        sql = TsqlQuerySyntax.RewriteUnicodeLiterals(sql);

        // Issue #955: ISJSON(expr, ARRAY|SCALAR|OBJECT|VALUE) — the bare shape word is a keyword to SQL Server; quote it so
        // the expression parser does not read it as a column name.
        sql = TsqlJsonFunctions.RewriteIsJsonShapes(sql);
        sql = TsqlQuerySyntax.RewriteSelectInto(sql);
        sql = TsqlQuerySyntax.RewriteApply(sql);
        sql = TsqlQuerySyntax.RewriteTopOnDml(sql);

        // Issue #938 (FR-7): table hints (`WITH (NOLOCK)`, the legacy `FROM t (NOLOCK)`, `WITH (INDEX(ix))`) and
        // `OPTION ( … )` query hints are validated and stripped before the statement reaches the evaluator.
        sql = TsqlTableHints.Rewrite(sql, TsqlHintTableIndexes);
        sql = RewriteTsqlUpdateDeleteFrom(sql);
        sql = RewriteTsqlOutput(sql);
        sql = RewriteTsqlDatePartArguments(sql);
        sql = RewriteTsqlTryCast(sql);
        sql = RewriteTsqlConvert(sql);
        sql = RewriteTsqlSystemVariables(sql);
        return RewriteTsqlSystemCatalogs(sql);
    }

    /// <summary>
    /// The index names declared on the table a hint names, for the <c>INDEX( … )</c> hint validation (issue #938), or
    /// <see langword="null"/> when the token is not a table of this database (an alias, or a table the statement itself
    /// reports).
    /// </summary>
    /// <param name="tableName">The table token before the hint, as written.</param>
    /// <returns>The declared index names, or <see langword="null"/>.</returns>
    private List<string>? TsqlHintTableIndexes(string tableName)
    {
        string local = tableName.Trim();
        int dot = local.LastIndexOf('.');
        if (dot >= 0)
        {
            local = local[(dot + 1)..];
        }

        local = local.Trim('[', ']', '"', '`', '\'');
        if (local.Length == 0)
        {
            return null;
        }

        var table = SqlForeignKeyEnforcement.FindTable(tables, local);
        if (table is null)
        {
            return null;
        }

        var names = new List<string>();
        foreach (var definition in IndexCatalog.DistinctDefinitions(table))
        {
            if (!string.IsNullOrEmpty(definition.IndexName))
            {
                names.Add(definition.IndexName);
            }
        }

        return names;
    }

    private static string RewriteTsqlOutput(string sql)
    {
        if (!sql.Contains("OUTPUT", StringComparison.OrdinalIgnoreCase))
        {
            return sql;
        }

        var insert = TsqlInsertOutputPattern.Match(sql);
        if (insert.Success)
        {
            return AppendTsqlReturning(
                insert.Groups["head"].Value + insert.Groups["tail"].Value,
                CleanTsqlOutput(insert.Groups["output"].Value));
        }

        var update = TsqlUpdateOutputPattern.Match(sql);
        if (update.Success)
        {
            return AppendTsqlReturning(
                update.Groups["head"].Value + update.Groups["tail"].Value,
                CleanTsqlOutput(update.Groups["output"].Value));
        }

        var delete = TsqlDeleteOutputPattern.Match(sql);
        if (delete.Success)
        {
            return AppendTsqlReturning(
                delete.Groups["head"].Value + delete.Groups["tail"].Value,
                CleanTsqlOutput(delete.Groups["output"].Value));
        }

        return sql;
    }

    private static string AppendTsqlReturning(string statement, string output)
    {
        string trimmed = statement.TrimEnd();
        bool semicolon = trimmed.EndsWith(';');
        if (semicolon)
        {
            trimmed = trimmed[..^1].TrimEnd();
        }

        return trimmed + " RETURNING " + output + (semicolon ? ";" : string.Empty);
    }

    private static string CleanTsqlOutput(string output)
    {
        var items = SqlInPredicate.SplitTopLevelComma(output);
        for (int i = 0; i < items.Count; i++)
        {
            string item = items[i].Trim();
            if (item.StartsWith("INSERTED.", StringComparison.OrdinalIgnoreCase))
            {
                item = item["INSERTED.".Length..];
            }
            else if (item.StartsWith("DELETED.", StringComparison.OrdinalIgnoreCase))
            {
                item = item["DELETED.".Length..];
            }

            if (item.Length >= 2 && ((item[0] == '[' && item[^1] == ']') ||
                (item[0] == '"' && item[^1] == '"')))
            {
                item = item[1..^1];
            }

            items[i] = item;
        }

        return string.Join(", ", items);
    }
}
