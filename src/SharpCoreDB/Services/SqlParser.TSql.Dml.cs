// <copyright file="SqlParser.TSql.Dml.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Text.RegularExpressions;

/// <summary>SqlParser partial: T-SQL UPDATE/DELETE ... FROM rewrites.</summary>
public partial class SqlParser
{
    private const string WhereGroup = "where";

    private static readonly Regex TsqlUpdateFromPattern = new(
        @"^\s*UPDATE\s+(?<target>\[[^\]]+\]|[A-Za-z_][A-Za-z0-9_]*)(?:\s+(?:AS\s+)?(?<talias>(?!SET\b)[A-Za-z_][A-Za-z0-9_]*))?\s+SET\s+(?<set>.+?)\s+FROM\s+(?<from>.+?)(?:\s+WHERE\s+(?<where>.+?))?\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TsqlDeleteFromPattern = new(
        @"^\s*DELETE\s+(?<alias>\[[^\]]+\]|[A-Za-z_][A-Za-z0-9_]*)\s+FROM\s+(?<from>.+?)(?:\s+WHERE\s+(?<where>.+?))?\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TsqlJoinPattern = new(
        @"^\s*(?<tname>\[[^\]]+\]|[A-Za-z_][A-Za-z0-9_]*)(?:\s+(?:AS\s+)?(?<talias>(?!(?:JOIN|INNER|LEFT|RIGHT|FULL|CROSS|ON|WHERE)\b)[A-Za-z_][A-Za-z0-9_]*))?\s+(?:(?:INNER|LEFT(?:\s+OUTER)?|RIGHT(?:\s+OUTER)?|FULL(?:\s+OUTER)?)\s+)?JOIN\s+(?<sname>\[[^\]]+\]|[A-Za-z_][A-Za-z0-9_]*)(?:\s+(?:AS\s+)?(?<salias>(?!(?:ON|WHERE)\b)[A-Za-z_][A-Za-z0-9_]*))?\s+ON\s+(?<on>.+?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TsqlCommaFromPattern = new(
        @"^\s*(?<tname>\[[^\]]+\]|[A-Za-z_][A-Za-z0-9_]*)(?:\s+(?:AS\s+)?(?<talias>[A-Za-z_][A-Za-z0-9_]*))?\s*,\s*(?<sname>\[[^\]]+\]|[A-Za-z_][A-Za-z0-9_]*)(?:\s+(?:AS\s+)?(?<salias>[A-Za-z_][A-Za-z0-9_]*))?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private sealed record TsqlJoinInfo(string Target, string? TargetAlias, string Source, string? SourceAlias, string Condition);

    private static string RewriteTsqlUpdateDeleteFrom(string sql)
    {
        if (sql.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase))
        {
            var match = TsqlUpdateFromPattern.Match(sql);
            if (match.Success && TryParseTsqlFrom(match.Groups["from"].Value, match.Groups[WhereGroup], out var join))
            {
                return BuildTsqlUpdateFrom(match, join);
            }
        }
        else if (sql.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase))
        {
            var match = TsqlDeleteFromPattern.Match(sql);
            if (match.Success && TryParseTsqlFrom(match.Groups["from"].Value, match.Groups[WhereGroup], out var join))
            {
                string alias = UnquoteTsqlIdentifier(match.Groups["alias"].Value);
                string condition = ReplaceTsqlAlias(join.Condition, alias, join.Target, join.TargetAlias);
                if (match.Groups[WhereGroup].Success)
                {
                    condition += " AND (" + ReplaceTsqlAlias(match.Groups[WhereGroup].Value.Trim(), alias, join.Target, join.TargetAlias) + ")";
                }

                string sourceAlias = join.SourceAlias is null ? string.Empty : " " + join.SourceAlias;
                return $"DELETE FROM {join.Target} WHERE EXISTS (SELECT 1 FROM {join.Source}{sourceAlias} WHERE {condition})";
            }
        }

        return sql;
    }

    private static bool TryParseTsqlFrom(string from, Group whereGroup, out TsqlJoinInfo join)
    {
        join = default!;
        var match = TsqlJoinPattern.Match(from);
        if (match.Success)
        {
            join = new TsqlJoinInfo(
                UnquoteTsqlIdentifier(match.Groups["tname"].Value),
                NullIfEmpty(match.Groups["talias"].Value),
                UnquoteTsqlIdentifier(match.Groups["sname"].Value),
                NullIfEmpty(match.Groups["salias"].Value),
                match.Groups["on"].Value.Trim());
            return true;
        }

        var comma = TsqlCommaFromPattern.Match(from);
        if (comma.Success && whereGroup.Success)
        {
            join = new TsqlJoinInfo(
                UnquoteTsqlIdentifier(comma.Groups["tname"].Value),
                NullIfEmpty(comma.Groups["talias"].Value),
                UnquoteTsqlIdentifier(comma.Groups["sname"].Value),
                NullIfEmpty(comma.Groups["salias"].Value),
                whereGroup.Value.Trim());
            return true;
        }

        return false;
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
