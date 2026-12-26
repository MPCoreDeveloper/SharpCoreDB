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
    private static readonly Regex TsqlTopPattern = new(
        @"\bSELECT\s+(?<distinct>DISTINCT\s+)?TOP\s*(?:\(\s*(?<n1>\d+)\s*\)|(?<n2>\d+))\s*(?<percent>PERCENT\s+)?(?<ties>WITH\s+TIES\s+)?(?<rest>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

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
        sql = RewriteTsqlTop(sql);
        sql = TsqlQuerySyntax.RewriteUnicodeLiterals(sql);
        sql = TsqlQuerySyntax.RewriteSelectInto(sql);
        sql = TsqlQuerySyntax.RewriteApply(sql);
        sql = TsqlQuerySyntax.RewriteTopOnDml(sql);
        sql = RewriteTsqlUpdateDeleteFrom(sql);
        sql = RewriteTsqlOutput(sql);
        sql = RewriteTsqlDatePartArguments(sql);
        sql = RewriteTsqlConvert(sql);
        sql = RewriteTsqlSystemVariables(sql);
        return RewriteTsqlSystemCatalogs(sql);
    }

    private static string RewriteTsqlTop(string sql)
    {
        if (!sql.Contains("TOP", StringComparison.OrdinalIgnoreCase))
        {
            return sql;
        }

        return TsqlTopPattern.Replace(sql, static match =>
        {
            string count = match.Groups["n1"].Success ? match.Groups["n1"].Value : match.Groups["n2"].Value;
            string distinct = match.Groups["distinct"].Success ? "DISTINCT " : string.Empty;
            string rest = match.Groups["rest"].Value.TrimEnd();
            bool semicolon = rest.EndsWith(';');
            if (semicolon)
            {
                rest = rest[..^1].TrimEnd();
            }

            bool percent = match.Groups["percent"].Success;
            bool ties = match.Groups["ties"].Success;
            if (ties && !TsqlQuerySyntax.HasTopLevelOrderBy(rest))
            {
                // SQL Server's own refusal: WITH TIES needs the ordering that defines the tie.
                throw new InvalidOperationException(
                    "A TOP N WITH TIES clause is not allowed without a corresponding ORDER BY clause.");
            }

            // TOP n            -> LIMIT n
            // TOP n PERCENT    -> FETCH FIRST n PERCENT ROWS ONLY   (count = ceiling(n × rows / 100))
            // TOP n WITH TIES  -> FETCH FIRST n ROWS WITH TIES      (the ORDER BY ties are kept)
            string paging = percent
                ? $"FETCH FIRST {count} PERCENT ROWS " + (ties ? "WITH TIES" : "ONLY")
                : ties ? $"FETCH FIRST {count} ROWS WITH TIES" : $"LIMIT {count}";
            return $"SELECT {distinct}{rest} {paging}" + (semicolon ? ";" : string.Empty);
        });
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
