// <copyright file="SqlParser.WhereAliases.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System.Collections.Frozen;
using System.Text;

/// <summary>
/// SqlParser partial: SQLite lets WHERE read a select-list alias. A name in WHERE that is no column of the tables in
/// scope but is the alias of a select item reads that item's expression: <c>SELECT a * 2 AS d FROM t WHERE d &gt; 4</c>
/// filters on <c>a * 2</c>. The statement readers looked such a name up as a column, so the query was refused with
/// "no such column: d" (and, before that check existed, matched no row). Each such name is replaced by its
/// expression, in parentheses, before the statement runs.
/// </summary>
public partial class SqlParser
{
    /// <summary>
    /// Aggregate functions. WHERE cannot read the alias of an aggregate: SQLite refuses it as "misuse of aggregate".
    /// </summary>
    private static readonly FrozenSet<string> AggregateFunctionNames = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "COUNT", "SUM", "AVG", "MIN", "MAX", "TOTAL", "GROUP_CONCAT", "STRING_AGG");

    /// <summary>Words that end a WHERE clause at the top level of a SELECT.</summary>
    private static readonly FrozenSet<string> WhereClauseEnds = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase, "GROUP", "HAVING", "ORDER", "LIMIT", "WINDOW", "ON", "RETURNING");

    /// <summary>Words that make a SELECT compound; such a statement is left as written.</summary>
    private static readonly FrozenSet<string> CompoundOperators = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase, "UNION", "INTERSECT", "EXCEPT");

    /// <summary>Replaces each select-list alias that WHERE reads with its expression, and splits the statement again.</summary>
    private void ResolveWhereAliases(ref string sql, ref string[] parts)
    {
        if (parts.Length == 0 ||
            !(parts[0].Equals(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("INSERT", StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("REPLACE", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var rewritten = ResolveWhereAliases(sql, this.tables);
        if (!ReferenceEquals(rewritten, sql))
        {
            sql = rewritten;
            parts = SqlLiteralScanner.SplitStatement(sql);
        }
    }

    /// <summary>
    /// Replaces each name in a WHERE clause that is a select-list alias of its SELECT and no column of its tables with
    /// the aliased expression in parentheses. Each arm of a compound SELECT reads its own aliases, and the SELECT of an
    /// <c>INSERT … SELECT</c> is read as a SELECT.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="tables">The database's tables.</param>
    /// <returns>The statement, rewritten, or <paramref name="sql"/> itself when no WHERE reads an alias.</returns>
    internal static string ResolveWhereAliases(string sql, Dictionary<string, ITable> tables)
    {
        if (SelectArms(sql) is not { } arms)
        {
            return sql;
        }

        StringBuilder? rewritten = null;
        int copied = 0;
        foreach (var (start, end) in arms)
        {
            var arm = sql[start..end];
            var resolved = ResolveArm(arm, tables);
            if (!ReferenceEquals(resolved, arm))
            {
                rewritten ??= new StringBuilder(sql.Length + 32);
                rewritten.Append(sql, copied, start - copied).Append(resolved);
                copied = end;
            }
        }

        return rewritten is null ? sql : rewritten.Append(sql, copied, sql.Length - copied).ToString();
    }

    /// <summary>
    /// The SELECT arms of a statement, from each arm's SELECT to the compound operator after it (or the end): the
    /// statement itself for a single SELECT, the SELECT part of <c>INSERT … SELECT</c>. <see langword="null"/> for any
    /// other statement, a WITH among them.
    /// </summary>
    private static List<(int Start, int End)>? SelectArms(string sql)
    {
        List<(int Start, int End)>? arms = null;
        int armStart = -1;
        bool first = true;
        foreach (var token in IdentifierTokens(sql))
        {
            if (token.Quote != '\0' || token.Depth != 0)
            {
                continue;
            }

            var word = sql.AsSpan(token.Start, token.End - token.Start);
            if (first)
            {
                first = false;
                if (word.Equals(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase))
                {
                    armStart = token.Start;
                    continue;
                }

                if (!word.Equals("INSERT", StringComparison.OrdinalIgnoreCase) && !word.Equals("REPLACE", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }
            else if (armStart < 0 && word.Equals(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase))
            {
                armStart = token.Start;
            }
            else if (armStart >= 0 && CompoundOperators.GetAlternateLookup<ReadOnlySpan<char>>().Contains(word))
            {
                (arms ??= []).Add((armStart, token.Start));
                armStart = -1;
            }
        }

        if (armStart >= 0)
        {
            (arms ??= []).Add((armStart, sql.Length));
        }

        return arms;
    }

    /// <summary>Resolves the WHERE aliases of one SELECT (no compound operator at its top level).</summary>
    private static string ResolveArm(string sql, Dictionary<string, ITable> tables)
    {
        if (TopLevelClauses(sql) is not { } clauses)
        {
            return sql;
        }

        var aliases = ReadableAliases(sql, clauses.SelectListStart, clauses.From);
        if (aliases.Count == 0 || !SourcesAreTables(sql, tables))
        {
            return sql;
        }

        var columns = ScopeColumns(sql, tables) ?? [];
        StringBuilder? rewritten = null;
        int copied = 0;
        foreach (var token in IdentifierTokens(sql))
        {
            if (token.Start < clauses.Where || token.End > clauses.WhereEnd ||
                AliasExpression(sql, token, aliases, columns) is not { } expression)
            {
                continue;
            }

            rewritten ??= new StringBuilder(sql.Length + 32);
            rewritten.Append(sql, copied, token.Start - copied).Append('(').Append(expression).Append(')');
            copied = token.End;
        }

        return rewritten is null ? sql : rewritten.Append(sql, copied, sql.Length - copied).ToString();
    }

    /// <summary>The top-level clause positions of a single SELECT with a WHERE clause.</summary>
    private readonly record struct SelectClauses(int SelectListStart, int From, int Where, int WhereEnd);

    /// <summary>
    /// Where the select list starts, FROM begins, WHERE's condition starts and ends; <see langword="null"/> when the
    /// statement is not a single SELECT with FROM and WHERE.
    /// </summary>
    private static SelectClauses? TopLevelClauses(string sql)
    {
        int selectListStart = -1;
        int from = -1;
        int where = -1;
        int whereEnd = sql.Length;
        foreach (var token in IdentifierTokens(sql))
        {
            if (token.Quote != '\0' || token.Depth != 0)
            {
                continue;
            }

            var word = sql.AsSpan(token.Start, token.End - token.Start);
            if (selectListStart < 0)
            {
                if (!word.Equals(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                selectListStart = token.End;
            }
            else if (from < 0 && token.Start == NextSignificant(sql, selectListStart) &&
                     (word.Equals("DISTINCT", StringComparison.OrdinalIgnoreCase) || word.Equals("ALL", StringComparison.OrdinalIgnoreCase)))
            {
                selectListStart = token.End;
            }
            else if (from < 0 && word.Equals(SqlConstants.FROM, StringComparison.OrdinalIgnoreCase))
            {
                from = token.Start;
            }
            else if (from >= 0 && where < 0 && word.Equals(SqlConstants.WHERE, StringComparison.OrdinalIgnoreCase))
            {
                where = token.End;
            }
            else if (where >= 0 && whereEnd == sql.Length && WhereClauseEnds.GetAlternateLookup<ReadOnlySpan<char>>().Contains(word))
            {
                whereEnd = token.Start;
            }
        }

        return where < 0 ? null : new SelectClauses(selectListStart, from, where, whereEnd);
    }

    /// <summary>
    /// The aliases of the select list (<c>expression AS alias</c>), by name, each with its expression and kind; an
    /// aggregate's alias carries the aggregate's name. The first item wins when two share an alias.
    /// </summary>
    private static Dictionary<string, SelectAlias> ReadableAliases(string sql, int start, int end)
    {
        var aliases = new Dictionary<string, SelectAlias>(StringComparer.OrdinalIgnoreCase);
        foreach (var (itemStart, itemEnd) in TopLevelItems(sql, start, end))
        {
            IdentifierToken? last = null;
            IdentifierToken? beforeLast = null;
            foreach (var token in IdentifierTokens(sql[..itemEnd]))
            {
                if (token.Start < itemStart)
                {
                    continue;
                }

                beforeLast = last;
                last = token;
            }

            if (last is not { } alias || beforeLast is not { } asWord || alias.Depth != 0 ||
                sql.AsSpan(alias.End, itemEnd - alias.End).Trim().Length != 0 ||
                asWord.Quote != '\0' || !sql.AsSpan(asWord.Start, asWord.End - asWord.Start).Equals("AS", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var expression = sql[itemStart..asWord.Start].Trim();
            if (expression.Length == 0)
            {
                continue;
            }

            var (aggregate, window) = AggregateOrWindow(expression);
            var kind = window ? AliasKind.Window : aggregate is null ? AliasKind.Expression : AliasKind.Aggregate;
            aliases.TryAdd(
                alias.Quote == '\0' ? sql[alias.Start..alias.End] : Unquote(sql, alias),
                new SelectAlias(kind == AliasKind.Aggregate ? aggregate! : expression, kind));
        }

        return aliases;
    }

    /// <summary>The comma-separated items between <paramref name="start"/> and <paramref name="end"/>, at the top level.</summary>
    private static List<(int Start, int End)> TopLevelItems(string sql, int start, int end)
    {
        var items = new List<(int Start, int End)>();
        int depth = 0;
        int itemStart = start;
        int i = start;
        while (i < end)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                i = SkipQuotedRun(sql, i, c == '[' ? ']' : c);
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
            else if (c == ',' && depth == 0)
            {
                items.Add((itemStart, i));
                itemStart = i + 1;
            }

            i++;
        }

        items.Add((itemStart, end));
        return items;
    }

    /// <summary>What a select-list alias stands for.</summary>
    private enum AliasKind
    {
        /// <summary>A scalar expression, which WHERE reads.</summary>
        Expression,

        /// <summary>An aggregate call, which WHERE cannot read.</summary>
        Aggregate,

        /// <summary>A window expression, which WHERE cannot read.</summary>
        Window,
    }

    /// <summary>A select-list alias: its expression, or for an aggregate the function's name.</summary>
    private readonly record struct SelectAlias(string Text, AliasKind Kind);

    /// <summary>The aggregate function an expression calls, if any, and whether it is a window expression.</summary>
    private static (string? Aggregate, bool Window) AggregateOrWindow(string expression)
    {
        string? aggregate = null;
        var aggregates = AggregateFunctionNames.GetAlternateLookup<ReadOnlySpan<char>>();
        var subqueries = SubqueryRanges(expression, 0, expression.Length);
        foreach (var token in IdentifierTokens(expression))
        {
            if (token.Quote != '\0' || subqueries.Exists(r => token.Start >= r.Start && token.End <= r.End))
            {
                continue;
            }

            var word = expression.AsSpan(token.Start, token.End - token.Start);
            int after = NextSignificant(expression, token.End);
            if (word.Equals("OVER", StringComparison.OrdinalIgnoreCase))
            {
                return (aggregate, true);
            }

            if (aggregate is null && after < expression.Length && expression[after] == '(' && aggregates.Contains(word) &&
                !IsScalarMinMax(expression, word, after))
            {
                aggregate = word.ToString().ToUpperInvariant();
            }
        }

        return (aggregate, false);
    }

    /// <summary>MIN and MAX with two or more arguments are scalar functions, not aggregates.</summary>
    private static bool IsScalarMinMax(string expression, ReadOnlySpan<char> name, int open) =>
        (name.Equals("MIN", StringComparison.OrdinalIgnoreCase) || name.Equals("MAX", StringComparison.OrdinalIgnoreCase)) &&
        TopLevelItems(expression, open + 1, MatchingParenthesis(expression, open) - 1).Count > 1;

    /// <summary>Words that end the source list of a FROM clause.</summary>
    private static readonly FrozenSet<string> FromListEnds = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "WHERE", "GROUP", "HAVING", "ORDER", "LIMIT", "WINDOW", "ON", "USING", "UNION", "INTERSECT", "EXCEPT", "RETURNING");

    /// <summary>
    /// Whether every source a FROM or JOIN of the statement names, its subqueries' included, is a table of the engine,
    /// so the columns in scope are known. A derived table, a view or a CTE could have a column of an alias's name, which
    /// WHERE would then read instead.
    /// </summary>
    private static bool SourcesAreTables(string sql, Dictionary<string, ITable> tables)
    {
        var listEnds = FromListEnds.GetAlternateLookup<ReadOnlySpan<char>>();
        int listDepth = -1;
        bool expectSource = false;
        foreach (var token in IdentifierTokens(sql))
        {
            var word = token.Quote == '\0' ? sql.AsSpan(token.Start, token.End - token.Start) : [];
            if (word.Equals(SqlConstants.FROM, StringComparison.OrdinalIgnoreCase) || word.Equals("JOIN", StringComparison.OrdinalIgnoreCase))
            {
                int next = NextSignificant(sql, token.End);
                if (next < sql.Length && sql[next] == '(')
                {
                    return false;
                }

                expectSource = true;
                listDepth = token.Depth;
                continue;
            }

            if (token.Depth < listDepth || (token.Depth == listDepth && listEnds.Contains(word)))
            {
                listDepth = -1;
            }

            int before = PreviousSignificant(sql, token.Start);
            bool afterComma = token.Depth == listDepth && before >= 0 && sql[before] == ',';
            if ((expectSource || afterComma) &&
                !(tables.TryGetValue(token.Quote == '\0' ? word.ToString() : Unquote(sql, token), out var table) &&
                  table is DataStructures.Table or SingleFileTable))
            {
                return false;
            }

            expectSource = false;
        }

        return true;
    }

    /// <summary>The ranges of the subqueries between <paramref name="start"/> and <paramref name="end"/>: a subquery has its own scope.</summary>
    private static List<(int Start, int End)> SubqueryRanges(string sql, int start, int end)
    {
        var ranges = new List<(int Start, int End)>();
        int i = start;
        while (i < end)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                i = SkipQuotedRun(sql, i, c);
                continue;
            }

            if (c == '(' && (StartsWithWord(sql, NextSignificant(sql, i + 1), SqlConstants.SELECT) ||
                             StartsWithWord(sql, NextSignificant(sql, i + 1), "WITH")))
            {
                int close = MatchingParenthesis(sql, i);
                ranges.Add((i, close));
                i = close;
                continue;
            }

            i++;
        }

        return ranges;
    }

    /// <summary>The index just past the parenthesis that closes the one at <paramref name="open"/>, or the length.</summary>
    private static int MatchingParenthesis(string sql, int open)
    {
        int depth = 0;
        int i = open;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                i = SkipQuotedRun(sql, i, c);
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && --depth == 0)
            {
                return i + 1;
            }

            i++;
        }

        return sql.Length;
    }

    /// <summary>
    /// The aliased expression a WHERE name reads, or <see langword="null"/> when the token is not a bare name, is a
    /// column of the tables in scope, or names no alias.
    /// </summary>
    /// <exception cref="InvalidOperationException">The name is the alias of an aggregate or a window expression, which WHERE cannot read.</exception>
    private static string? AliasExpression(string sql, IdentifierToken token, Dictionary<string, SelectAlias> aliases, List<string> columns)
    {
        var name = token.Quote == '\0' ? sql[token.Start..token.End] : Unquote(sql, token);
        if ((token.Quote == '\0' && StructuralKeywords.Contains(name)) || !aliases.TryGetValue(name, out var alias) ||
            columns.Exists(c => c.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        int before = PreviousSignificant(sql, token.Start);
        int after = NextSignificant(sql, token.End);
        bool qualifiedOrCall = (before >= 0 && sql[before] == '.') ||
                               (after < sql.Length && sql[after] is '.' or '(');
        if (qualifiedOrCall)
        {
            return null;
        }

        return alias.Kind switch
        {
            AliasKind.Aggregate => throw new InvalidOperationException($"misuse of aggregate: {alias.Text}()"),
            AliasKind.Window => throw new InvalidOperationException($"misuse of aliased window function {name}"),
            _ => alias.Text,
        };
    }
}
