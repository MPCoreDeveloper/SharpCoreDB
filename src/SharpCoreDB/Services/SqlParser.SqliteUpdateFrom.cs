// <copyright file="SqlParser.SqliteUpdateFrom.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Text.RegularExpressions;

/// <summary>
/// SqlParser partial: SQLite <c>UPDATE target SET ... FROM source [alias] [WHERE ...] [RETURNING ...]</c>.
/// Rewrites the single-source form into a correlated UPDATE with EXISTS, which the existing update path executes
/// identically on both storage layouts. The T-SQL profile already has its own rewrite; this one covers Native/Sqlite.
/// </summary>
public partial class SqlParser
{
    private static readonly Regex SqliteUpdateFromPattern = new(
        @"^\s*UPDATE\s+(?<target>""[^""]*(?:""""[^""]*)*""|\[[^\]]+\]|`[^`]+`|[A-Za-z_][A-Za-z0-9_]*)" +
        @"(?:\s+(?:AS\s+)?(?<talias>(?!(?:SET|FROM|WHERE)\b)[A-Za-z_][A-Za-z0-9_]*))?" +
        @"\s+SET\s+(?<set>.+?)\s+FROM\s+" +
        @"(?<source>""[^""]*(?:""""[^""]*)*""|\[[^\]]+\]|`[^`]+`|[A-Za-z_][A-Za-z0-9_]*)" +
        @"(?:\s+(?:AS\s+)?(?<salias>(?!(?:WHERE|JOIN|INNER|LEFT|RIGHT|FULL|CROSS|ON)\b)[A-Za-z_][A-Za-z0-9_]*))?" +
        @"\s*(?:WHERE\s+(?<where>.+?))?\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Rewrites SQLite's UPDATE ... FROM form when it has one table source. A source with JOIN/comma is left
    /// untouched (it is outside this rewrite's single-source shape).
    /// </summary>
    private void RewriteSqliteUpdateFrom(ref string sql, ref string[] parts)
    {
        if (IsTSqlProfile || !sql.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) ||
            !sql.Contains("FROM", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        int returningIndex = FirstTopLevelKeyword(sql, 0, "RETURNING");
        string returning = returningIndex >= 0 ? sql[returningIndex..] : string.Empty;
        string body = returningIndex >= 0 ? sql[..returningIndex].TrimEnd() : sql;

        // Only a top-level UPDATE ... SET ... FROM ... is SQLite's UPDATE FROM. A FROM inside a SET subquery
        // (UPDATE a SET name = (SELECT ... FROM b) WHERE ...) must stay on the normal update path; matching its
        // inner FROM rewrote valid SQL into a syntax error.
        int setIndex = FirstTopLevelKeyword(body, 0, "SET");
        int fromIndex = setIndex >= 0 ? FirstTopLevelKeyword(body, setIndex + 3, "FROM") : -1;
        if (setIndex < 0 || fromIndex < 0)
        {
            return;
        }

        Match match = SqliteUpdateFromPattern.Match(body);
        if (!match.Success)
        {
            return;
        }

        string target = SqlIdentifierScanner.IdentifierText(match.Groups["target"].Value.AsSpan());
        string source = SqlIdentifierScanner.IdentifierText(match.Groups["source"].Value.AsSpan());
        string? targetAlias = match.Groups["talias"].Success ? match.Groups["talias"].Value : null;
        string? sourceAlias = match.Groups["salias"].Success ? match.Groups["salias"].Value : null;

        // A FROM that introduces a JOIN or comma source is not this simple shape.
        string fromProbe = match.Groups["source"].Value + (sourceAlias is null ? string.Empty : " " + sourceAlias);
        if (fromProbe.Contains(" JOIN ", StringComparison.OrdinalIgnoreCase) || fromProbe.Contains(','))
        {
            return;
        }

        string originalCondition = match.Groups["where"].Success ? match.Groups["where"].Value.Trim() : string.Empty;
        string condition = originalCondition.Length == 0
            ? "1 = 1"
            : ReplaceSqliteUpdateAlias(originalCondition, targetAlias, target);
        string sourceClause = source + (sourceAlias is null ? string.Empty : " " + sourceAlias);

        var assignments = new List<string>();
        foreach (string assignment in SqlInPredicate.SplitTopLevelComma(match.Groups["set"].Value))
        {
            int equals = FindTopLevelEquals(assignment);
            if (equals < 0)
            {
                return;
            }

            string column = assignment[..equals].Trim();
            int dot = column.LastIndexOf('.');
            if (dot >= 0)
            {
                column = column[(dot + 1)..];
            }

            column = UnquoteTsqlIdentifier(column);
            string rhs = ReplaceSqliteUpdateAlias(assignment[(equals + 1)..].Trim(), targetAlias, target);
            assignments.Add($"{column} = (SELECT {rhs} FROM {sourceClause} WHERE {condition})");
        }

        string rewritten = $"UPDATE {target} SET {string.Join(", ", assignments)} " +
                           $"WHERE EXISTS (SELECT 1 FROM {sourceClause} WHERE {condition})" +
                           (returning.Length == 0 ? string.Empty : " " + returning.Trim());
        sql = rewritten;
        parts = SqlLiteralScanner.SplitStatement(sql);
    }

    private static string ReplaceSqliteUpdateAlias(string text, string? alias, string target)
    {
        if (string.IsNullOrEmpty(alias))
        {
            return text;
        }

        return Regex.Replace(
            text,
            @"(?<![\w])" + Regex.Escape(alias!) + @"\s*\.",
            target + ".",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
    }
}
