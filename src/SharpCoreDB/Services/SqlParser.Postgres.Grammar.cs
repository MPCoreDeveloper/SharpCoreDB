// <copyright file="SqlParser.Postgres.Grammar.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// PostgreSQL profile grammar rewrites (Phase 3): dollar-quoted strings, default NULL ordering, <c>DELETE â€¦ USING</c>
/// and positional <c>$1</c> parameters. Each rewrite only runs when the PostgreSQL profile is active.
/// </summary>
public partial class SqlParser
{
    private static readonly Regex DeleteUsingPattern = new(
        @"^\s*DELETE\s+FROM\s+(?<target>(?:""[^""]+""|[A-Za-z_][A-Za-z0-9_$.]*))\s+USING\s+(?<using>.+?)(?:\s+WHERE\s+(?<where>.+?))?\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex ILikePattern = new(
        @"(?<left>(?:""[^""]+""|[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)?))\s*(?<not>NOT\s+)?\bILIKE\b\s*(?<right>'(?:[^']|'')*'|""[^""]+""|[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>Rewrites <c>a [NOT] ILIKE pattern</c> into <c>LOWER(a) [NOT] LIKE LOWER(pattern)</c>.</summary>
    private static string RewritePostgresILike(string sql)
    {
        if (!sql.Contains("ILIKE", StringComparison.OrdinalIgnoreCase))
        {
            return sql;
        }

        return ILikePattern.Replace(sql, match =>
        {
            if (IsInsideSingleQuotedText(sql, match.Index))
            {
                return match.Value;
            }

            string not = match.Groups["not"].Success ? "NOT " : string.Empty;
            return $"LOWER({match.Groups["left"].Value}) {not}LIKE LOWER({match.Groups["right"].Value})";
        });
    }

    private static bool IsInsideSingleQuotedText(string sql, int position)
    {
        bool inside = false;
        int i = 0;
        while (i < position && i < sql.Length)
        {
            if (sql[i] != '\'')
            {
                i++;
                continue;
            }

            if (inside && i + 1 < sql.Length && sql[i + 1] == '\'')
            {
                i += 2;
                continue;
            }

            inside = !inside;
            i++;
        }

        return inside;
    }

    /// <summary>
    /// Converts PostgreSQL dollar-quoted strings (<c>$$â€¦$$</c> and <c>$tag$â€¦$tag$</c>) into ordinary SQL string
    /// literals, skipping content already inside regular quoted literals/identifiers.
    /// </summary>
    private static string RewriteDollarQuotedStrings(string sql)
    {
        if (!sql.Contains('$', StringComparison.Ordinal))
        {
            return sql;
        }

        var output = new StringBuilder(sql.Length);
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                int end = SkipPgQuoted(sql, i, c);
                output.Append(sql, i, end - i);
                i = end;
                continue;
            }

            if (c == '[')
            {
                int end = SkipPgQuoted(sql, i, ']');
                output.Append(sql, i, end - i);
                i = end;
                continue;
            }

            if (c == '$' && FindDollarTagEnd(sql, i, out string tag))
            {
                int bodyStart = i + tag.Length;
                int close = sql.IndexOf(tag, bodyStart, StringComparison.Ordinal);
                if (close >= 0)
                {
                    string body = sql[bodyStart..close];
                    output.Append('\'').Append(body.Replace("'", "''", StringComparison.Ordinal)).Append('\'');
                    i = close + tag.Length;
                    continue;
                }
            }

            output.Append(c);
            i++;
        }

        return output.ToString();
    }

    private static int SkipPgQuoted(string sql, int start, char closeChar)
    {
        int i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] != closeChar)
            {
                i++;
                continue;
            }

            if (i + 1 < sql.Length && sql[i + 1] == closeChar)
            {
                i += 2;
                continue;
            }

            return i + 1;
        }

        return sql.Length;
    }

    private static bool FindDollarTagEnd(string sql, int start, out string tag)
    {
        tag = string.Empty;
        int i = start + 1;
        if (i < sql.Length && sql[i] == '$')
        {
            tag = "$$";
            return true;
        }

        if (i >= sql.Length || !(char.IsLetter(sql[i]) || sql[i] == '_'))
        {
            return false;
        }

        i++;
        while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
        {
            i++;
        }

        if (i >= sql.Length || sql[i] != '$')
        {
            return false;
        }

        tag = sql[start..(i + 1)];
        return true;
    }

    /// <summary>
    /// Applies PostgreSQL's default NULL ordering (ASC -> NULLS LAST, DESC -> NULLS FIRST) to every ORDER BY
    /// term that does not spell out NULLS FIRST/LAST explicitly.
    /// </summary>
    private static string RewritePostgresOrderNulls(string sql)
    {
        if (!sql.Contains("ORDER", StringComparison.OrdinalIgnoreCase))
        {
            return sql;
        }

        var positions = FindOrderByPositions(sql);
        if (positions.Count == 0)
        {
            return sql;
        }

        var output = new StringBuilder(sql.Length + 16 * positions.Count);
        int copied = 0;
        foreach (int clauseStartRaw in positions)
        {
            int clauseStart = SkipOrderByWhitespace(sql, clauseStartRaw);
            int clauseEnd = FindOrderClauseEnd(sql, clauseStart);
            if (clauseEnd <= clauseStart)
            {
                continue;
            }

            output.Append(sql, copied, clauseStart - copied);
            output.Append(AddDefaultNullOrdering(sql[clauseStart..clauseEnd]));
            copied = clauseEnd;
        }

        output.Append(sql, copied, sql.Length - copied);
        return output.ToString();
    }

    private static List<int> FindOrderByPositions(string sql)
    {
        var positions = new List<int>();
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                i = SkipPgQuoted(sql, i, c);
                continue;
            }

            if (c == '[')
            {
                i = SkipPgQuoted(sql, i, ']');
                continue;
            }

            if (IsWordAt(sql, i, "ORDER") && TryMatchOrderBy(sql, i, out int afterBy))
            {
                positions.Add(afterBy);
                i = afterBy;
                continue;
            }

            i++;
        }

        return positions;
    }

    private static bool TryMatchOrderBy(string sql, int start, out int afterBy)
    {
        afterBy = start;
        int i = start + 5;
        while (i < sql.Length && char.IsWhiteSpace(sql[i]))
        {
            i++;
        }

        if (i + 2 > sql.Length || !sql.AsSpan(i, 2).Equals("BY", StringComparison.OrdinalIgnoreCase) ||
            (i + 2 < sql.Length && (char.IsLetterOrDigit(sql[i + 2]) || sql[i + 2] == '_')))
        {
            return false;
        }

        afterBy = i + 2;
        return true;
    }

    private static int SkipOrderByWhitespace(string sql, int index)
    {
        int i = index;
        while (i < sql.Length && char.IsWhiteSpace(sql[i]))
        {
            i++;
        }

        return i;
    }

    private static bool IsWordAt(string sql, int index, string word) =>
        index + word.Length <= sql.Length &&
        sql.AsSpan(index, word.Length).Equals(word, StringComparison.OrdinalIgnoreCase) &&
        (index == 0 || !(char.IsLetterOrDigit(sql[index - 1]) || sql[index - 1] == '_')) &&
        (index + word.Length == sql.Length ||
         !(char.IsLetterOrDigit(sql[index + word.Length]) || sql[index + word.Length] == '_'));

    private static int FindOrderClauseEnd(string sql, int start)
    {
        int depth = 0;
        int i = start;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                i = SkipPgQuoted(sql, i, c);
                continue;
            }

            if (c == '[')
            {
                i = SkipPgQuoted(sql, i, ']');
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
                if (depth == 0)
                {
                    return i;
                }

                depth--;
                i++;
                continue;
            }

            if (depth == 0 && (c == ';' || IsClauseBoundaryWord(sql, i)))
            {
                return i;
            }

            i++;
        }

        return sql.Length;
    }

    private static bool IsClauseBoundaryWord(string sql, int index) =>
        IsWordAt(sql, index, "LIMIT") || IsWordAt(sql, index, "OFFSET") || IsWordAt(sql, index, "FETCH") ||
        IsWordAt(sql, index, "FOR") || IsWordAt(sql, index, "UNION") || IsWordAt(sql, index, "EXCEPT") ||
        IsWordAt(sql, index, "INTERSECT") || IsWordAt(sql, index, "RETURNING") || IsWordAt(sql, index, "WINDOW");

    private static string AddDefaultNullOrdering(string clause)
    {
        var items = SqlInPredicate.SplitTopLevelComma(clause);
        for (int i = 0; i < items.Count; i++)
        {
            string item = items[i].Trim();
            if (item.Length == 0 ||
                Regex.IsMatch(item, @"\bNULLS\s+(?:FIRST|LAST)\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            {
                continue;
            }

            bool descending = Regex.IsMatch(item, @"\bDESC\s*$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            items[i] = item + (descending ? " NULLS FIRST" : " NULLS LAST");
        }

        return string.Join(", ", items);
    }

    /// <summary>
    /// Rewrites <c>DELETE FROM target USING source [, â€¦] [WHERE condition]</c> into the equivalent
    /// <c>DELETE FROM target WHERE EXISTS (SELECT 1 FROM source WHERE condition)</c>.
    /// </summary>
    private static string RewritePostgresDeleteUsing(string sql)
    {
        if (!sql.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase))
        {
            return sql;
        }

        var match = DeleteUsingPattern.Match(sql);
        if (!match.Success)
        {
            return sql;
        }

        string target = match.Groups["target"].Value.Trim();
        string usingClause = match.Groups["using"].Value.Trim();
        string where = match.Groups["where"].Success ? match.Groups["where"].Value.Trim() : "1 = 1";
        return $"DELETE FROM {target} WHERE EXISTS (SELECT 1 FROM {usingClause} WHERE {where})";
    }

    /// <summary>
    /// Maps PostgreSQL positional <c>$1</c>, <c>$2</c> placeholders to named <c>@__pgN</c> placeholders and
    /// resolves their values from the caller's dictionary (keys <c>$N</c>, <c>N</c>, <c>pN</c>, or dictionary order).
    /// </summary>
    private bool TryNormalizePostgresParameters(
        ref string sql,
        ref Dictionary<string, object?>? parameters)
    {
        if (!IsPostgresProfile || parameters is null || parameters.Count == 0 ||
            !sql.Contains('$', StringComparison.Ordinal))
        {
            return false;
        }

        var rewritten = new StringBuilder(sql.Length + 16);
        var normalized = new Dictionary<string, object?>(parameters, StringComparer.OrdinalIgnoreCase);
        int copied = 0;
        int i = 0;
        bool changed = false;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                i = SkipPgQuoted(sql, i, c);
                continue;
            }

            if (c == '[')
            {
                i = SkipPgQuoted(sql, i, ']');
                continue;
            }

            if (c == '$' && i + 1 < sql.Length && char.IsDigit(sql[i + 1]))
            {
                int end = i + 1;
                while (end < sql.Length && char.IsDigit(sql[end]))
                {
                    end++;
                }

                string indexText = sql[(i + 1)..end];
                if (int.TryParse(indexText, out int position) && position > 0)
                {
                    string name = "__pg" + position.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (!normalized.ContainsKey(name))
                    {
                        normalized[name] = ResolvePostgresPositionalValue(parameters, position);
                    }

                    rewritten.Append(sql, copied, i - copied).Append('@').Append(name);
                    copied = end;
                    changed = true;
                    i = end;
                    continue;
                }
            }

            i++;
        }

        if (!changed)
        {
            return false;
        }

        rewritten.Append(sql, copied, sql.Length - copied);
        sql = rewritten.ToString();
        parameters = normalized;
        return true;
    }

    private static object? ResolvePostgresPositionalValue(Dictionary<string, object?> parameters, int position)
    {
        string number = position.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string[] candidates = ["$" + number, number, "p" + number, "__pg" + number];
        foreach (var candidate in candidates)
        {
            var match = parameters.FirstOrDefault(pair =>
                pair.Key.TrimStart('@', ':').Equals(candidate, StringComparison.OrdinalIgnoreCase));
            if (match.Key is not null)
            {
                return match.Value;
            }
        }

        return parameters.Values.Skip(position - 1).FirstOrDefault();
    }
}

