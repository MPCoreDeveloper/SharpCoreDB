// <copyright file="SqlParser.WhereAliasSources.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;

/// <summary>
/// SqlParser partial: the column names a SELECT's sources expose, which a select-list alias must not shadow before WHERE
/// may read it (SqlParser.WhereAliases). A source is a table of the engine, a CTE of the statement (its column list, or
/// its query's output names) or a derived table (its query's output names), and the select items read in either form,
/// <c>expression AS alias</c> or <c>expression alias</c>.
/// </summary>
public partial class SqlParser
{
    /// <summary>
    /// The CTEs a statement's WITH clause defines, by name, each with its column names (<see langword="null"/> when they
    /// cannot be known). Empty when the statement has no WITH; <see langword="null"/> when its WITH cannot be read.
    /// </summary>
    private static Dictionary<string, List<string>?>? CommonTableExpressions(string sql, Dictionary<string, ITable> tables)
    {
        var ctes = new Dictionary<string, List<string>?>(StringComparer.OrdinalIgnoreCase);
        int i = NextSignificant(sql, 0);
        if (!StartsWithWord(sql, i, "WITH"))
        {
            return ctes;
        }

        i = NextSignificant(sql, i + 4);
        if (StartsWithWord(sql, i, "RECURSIVE"))
        {
            i = NextSignificant(sql, i + 9);
        }

        while (i < sql.Length)
        {
            if (ReadCte(sql, i, tables, ctes) is not { } next)
            {
                return null;
            }

            i = NextSignificant(sql, next);
            if (i >= sql.Length || sql[i] != ',')
            {
                return ctes;
            }

            i = NextSignificant(sql, i + 1);
        }

        return null;
    }

    /// <summary>
    /// Reads one CTE definition at <paramref name="i"/> (<c>name [(columns)] AS [NOT] [MATERIALIZED] (query)</c>) into
    /// <paramref name="ctes"/>, and answers the index after it; <see langword="null"/> when it is not one.
    /// </summary>
    private static int? ReadCte(string sql, int i, Dictionary<string, ITable> tables, Dictionary<string, List<string>?> ctes)
    {
        var (nameEnd, quote, isName) = ReadName(sql, i);
        if (!isName)
        {
            return null;
        }

        var name = quote == '\0' ? sql[i..nameEnd] : Unquote(sql, new IdentifierToken(i, nameEnd, quote, 0));
        i = NextSignificant(sql, nameEnd);
        List<string>? declared = null;
        if (i < sql.Length && sql[i] == '(')
        {
            int close = MatchingParenthesis(sql, i);
            declared = [.. TopLevelItems(sql, i + 1, close - 1).Select(item => NameText(sql[item.Start..item.End].Trim()))];
            i = NextSignificant(sql, close);
        }

        foreach (var word in (ReadOnlySpan<string>)["AS", "NOT", "MATERIALIZED"])
        {
            if (StartsWithWord(sql, i, word))
            {
                i = NextSignificant(sql, i + word.Length);
            }
        }

        if (i >= sql.Length || sql[i] != '(')
        {
            return null;
        }

        int end = MatchingParenthesis(sql, i);
        ctes[name] = declared ?? OutputNames(sql[(i + 1)..(end - 1)], tables, ctes);
        return end;
    }

    /// <summary>
    /// The column names every FROM and JOIN source of <paramref name="sql"/> exposes, its subqueries' included;
    /// <see langword="null"/> when a source's columns cannot be known (a view, a table function, an unknown name).
    /// </summary>
    private static List<string>? SourceColumns(string sql, Dictionary<string, ITable> tables, Dictionary<string, List<string>?> ctes)
    {
        var columns = new List<string>();
        foreach (var source in FromSources(sql))
        {
            bool known = source.Name is { } name
                ? AddSourceColumns(TokenName(sql, name), tables, ctes, columns)
                : AddDerivedColumns(sql, source.Open, tables, ctes, columns);
            if (!known)
            {
                return null;
            }
        }

        return columns;
    }

    /// <summary>Adds the columns of the named source (a table or a CTE); <see langword="false"/> when they cannot be known.</summary>
    private static bool AddSourceColumns(
        string name, Dictionary<string, ITable> tables, Dictionary<string, List<string>?> ctes, List<string> columns)
    {
        if (ctes.TryGetValue(name, out var cteColumns))
        {
            if (cteColumns is null)
            {
                return false;
            }

            columns.AddRange(cteColumns);
            return true;
        }

        if (tables.TryGetValue(name, out var table) && table is DataStructures.Table or SingleFileTable)
        {
            columns.AddRange(table.Columns);
            return true;
        }

        return false;
    }

    /// <summary>Adds the output names of the derived table that opens at <paramref name="open"/>.</summary>
    private static bool AddDerivedColumns(
        string sql, int open, Dictionary<string, ITable> tables, Dictionary<string, List<string>?> ctes, List<string> columns)
    {
        int close = MatchingParenthesis(sql, open);
        if (OutputNames(sql[(open + 1)..(close - 1)], tables, ctes) is not { } names)
        {
            return false;
        }

        columns.AddRange(names);
        return true;
    }

    /// <summary>
    /// The output column names of a query: each item's alias, the column name of a plain column, the source columns for
    /// <c>*</c>, and the text of any other expression. A compound query is named by its first arm.
    /// <see langword="null"/> when they cannot be known.
    /// </summary>
    private static List<string>? OutputNames(string query, Dictionary<string, ITable> tables, Dictionary<string, List<string>?> ctes)
    {
        if (SelectArms(query) is not [var (armStart, armEnd), ..])
        {
            return null;
        }

        var arm = query[armStart..armEnd];
        var (listStart, listEnd) = SelectListRange(arm);
        var names = new List<string>();
        foreach (var (itemStart, itemEnd) in TopLevelItems(arm, listStart, listEnd))
        {
            var item = SplitSelectItem(arm, itemStart, itemEnd);
            var text = arm[item.ExpressionStart..item.ExpressionEnd].Trim();
            if (item.Alias is { } alias)
            {
                names.Add(alias);
            }
            else if (text == "*" || text.EndsWith(".*", StringComparison.Ordinal))
            {
                if (SourceColumns(arm, tables, ctes) is not { } all)
                {
                    return null;
                }

                names.AddRange(all);
            }
            else
            {
                names.Add(NameText(text));
            }
        }

        return names;
    }

    /// <summary>The select list of a SELECT: from after SELECT (and DISTINCT or ALL) to FROM, or to the end.</summary>
    private static (int Start, int End) SelectListRange(string select)
    {
        int start = -1;
        foreach (var token in IdentifierTokens(select))
        {
            if (token.Quote != '\0' || token.Depth != 0)
            {
                continue;
            }

            var word = select.AsSpan(token.Start, token.End - token.Start);

            // The list starts after SELECT, and after a DISTINCT or ALL that follows it directly.
            if (start < 0 ||
                (token.Start == NextSignificant(select, start) &&
                 (word.Equals("DISTINCT", StringComparison.OrdinalIgnoreCase) || word.Equals("ALL", StringComparison.OrdinalIgnoreCase))))
            {
                start = token.End;
            }
            else if (word.Equals(SqlConstants.FROM, StringComparison.OrdinalIgnoreCase) || EndsSelectList(select, token))
            {
                return (start, token.Start);
            }
        }

        return (Math.Max(start, 0), select.Length);
    }

    /// <summary>
    /// Whether a top-level word ends a select list that has no FROM: WHERE, HAVING, LIMIT, WINDOW and the like, and GROUP
    /// or ORDER only as GROUP BY or ORDER BY (<c>LISTAGG(x) WITHIN GROUP (ORDER BY x)</c> stays in the list).
    /// </summary>
    private static bool EndsSelectList(string select, IdentifierToken token)
    {
        var word = select.AsSpan(token.Start, token.End - token.Start);
        if (word.Equals("GROUP", StringComparison.OrdinalIgnoreCase) || word.Equals("ORDER", StringComparison.OrdinalIgnoreCase))
        {
            return StartsWithWord(select, NextSignificant(select, token.End), SqlConstants.BY);
        }

        return word.Equals(SqlConstants.WHERE, StringComparison.OrdinalIgnoreCase) ||
               WhereClauseEnds.GetAlternateLookup<ReadOnlySpan<char>>().Contains(word);
    }

    /// <summary>A select item: where its expression is, and its alias when it has one.</summary>
    private readonly record struct SelectItem(int ExpressionStart, int ExpressionEnd, string? Alias);

    /// <summary>
    /// Splits a select item into its expression and its alias: <c>expression AS alias</c>, or <c>expression alias</c>
    /// when the alias follows a complete expression (a name, a literal, a closing parenthesis or END).
    /// </summary>
    private static SelectItem SplitSelectItem(string sql, int start, int end)
    {
        // The item starts after a comma or the select list's opening keyword, outside every quote and parenthesis, so
        // it is read on its own.
        IdentifierToken? last = null;
        IdentifierToken? beforeLast = null;
        foreach (var token in IdentifierTokens(sql[start..end]))
        {
            beforeLast = last;
            last = token with { Start = token.Start + start, End = token.End + start };
        }

        if (last is not { } alias || alias.Depth != 0 || sql.AsSpan(alias.End, end - alias.End).Trim().Length != 0 ||
            (alias.Quote == '\0' && IsOperatorWord(sql.AsSpan(alias.Start, alias.End - alias.Start))))
        {
            return new SelectItem(start, end, null);
        }

        var name = alias.Quote == '\0' ? sql[alias.Start..alias.End] : Unquote(sql, alias);
        if (beforeLast is { Quote: '\0' } asWord &&
            sql.AsSpan(asWord.Start, asWord.End - asWord.Start).Equals("AS", StringComparison.OrdinalIgnoreCase) &&
            PreviousSignificant(sql, alias.Start) == asWord.End - 1)
        {
            return new SelectItem(start, asWord.Start, name);
        }

        return EndsExpression(sql, start, alias.Start)
            ? new SelectItem(start, alias.Start, name)
            : new SelectItem(start, end, null);
    }

    /// <summary>Whether a word is a keyword or a postfix operator (<c>a ISNULL</c>, <c>a NOTNULL</c>), never an alias.</summary>
    private static bool IsOperatorWord(ReadOnlySpan<char> word) =>
        StructuralKeywordLookup.Contains(word) ||
        word.Equals("ISNULL", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("NOTNULL", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the text between <paramref name="start"/> and <paramref name="end"/> ends with a complete expression, so a
    /// name after it is an alias: it ends in a name that is no keyword (END, NULL, TRUE and FALSE are values), a literal or
    /// a closing parenthesis, and not in an operator, a dot or a comma.
    /// </summary>
    private static bool EndsExpression(string sql, int start, int end)
    {
        int last = PreviousSignificant(sql, end);
        if (last < start)
        {
            return false;
        }

        char c = sql[last];
        if (c is ')' or '\'' or '"' or '`' or ']' || char.IsDigit(c))
        {
            return true;
        }

        if (!IsWordChar(c))
        {
            return false;
        }

        int wordStart = last;
        while (wordStart > start && IsWordChar(sql[wordStart - 1]))
        {
            wordStart--;
        }

        var word = sql.AsSpan(wordStart, last + 1 - wordStart);
        // FOR never ends an expression: in `NEXT VALUE FOR seq` the name after it is the sequence, not an alias
        // (issue #874 — the bare `SELECT NEXT VALUE FOR seq` was rewritten to `NEXT VALUE FOR AS seq`).
        if (word.Equals("ISNULL", StringComparison.OrdinalIgnoreCase) || word.Equals("NOTNULL", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("FOR", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !StructuralKeywordLookup.Contains(word) ||
               word.Equals("END", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("NULL", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("TRUE", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("FALSE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Writes AS before every alias that is written without it (<c>SELECT a * 2 d</c> becomes <c>SELECT a * 2 AS d</c>),
    /// in every SELECT of the statement, subqueries, CTEs and derived tables included: SQLite accepts both forms, and the
    /// statement readers read only the AS form after an expression.
    /// </summary>
    /// <returns>The statement, rewritten, or <paramref name="sql"/> itself when every alias has its AS.</returns>
    private static string ExplicitAliases(string sql)
    {
        List<int>? insertAt = null;
        foreach (var token in IdentifierTokens(sql))
        {
            if (token.Quote != '\0' || !sql.AsSpan(token.Start, token.End - token.Start).Equals(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int end = EnclosingEnd(sql, token.Start);
            var select = sql[token.Start..end];
            var (listStart, listEnd) = SelectListRange(select);
            foreach (var (itemStart, itemEnd) in TopLevelItems(select, listStart, listEnd))
            {
                var item = SplitSelectItem(select, itemStart, itemEnd);
                if (item.Alias is not null && !StartsWithWord(select, NextSignificant(select, item.ExpressionEnd), "AS"))
                {
                    (insertAt ??= []).Add(token.Start + NextSignificant(select, item.ExpressionEnd));
                }
            }
        }

        if (insertAt is null)
        {
            return sql;
        }

        var rewritten = new System.Text.StringBuilder(sql.Length + (insertAt.Count * 3));
        int copied = 0;
        foreach (var at in insertAt.Order())
        {
            rewritten.Append(sql, copied, at - copied).Append("AS ");
            copied = at;
        }

        return rewritten.Append(sql, copied, sql.Length - copied).ToString();
    }

    /// <summary>The index of the parenthesis that closes the group <paramref name="position"/> is in, or the length.</summary>
    private static int EnclosingEnd(string sql, int position)
    {
        int depth = 0;
        int i = position;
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
            else if (c == ')' && --depth < 0)
            {
                return i;
            }

            i++;
        }

        return sql.Length;
    }

    /// <summary>
    /// The CTEs of the statement with the database's views added under their names (a CTE of the same name wins): a
    /// view is read like a CTE, by its declared column list or its query's output names.
    /// </summary>
    private static Dictionary<string, List<string>?> WithViews(
        Dictionary<string, List<string>?> ctes, IReadOnlyDictionary<string, ViewDefinition>? views, Dictionary<string, ITable> tables)
    {
        if (views is null || views.Count == 0)
        {
            return ctes;
        }

        var scope = new Dictionary<string, List<string>?>(ctes, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, view) in views)
        {
            if (!scope.ContainsKey(name))
            {
                scope[name] = view.Columns is { } declared ? [.. declared] : OutputNames(view.SelectQuery, tables, ctes);
            }
        }

        return scope;
    }

    /// <summary>The name a token spells: its text, or for a quoted name the name without its quotes.</summary>
    private static string TokenName(string sql, IdentifierToken token) =>
        token.Quote == '\0' ? sql[token.Start..token.End] : Unquote(sql, token);

    /// <summary>The name a plain or qualified column, or a quoted name, is known by; other text is its own name.</summary>
    private static string NameText(string text)
    {
        int dot = text.LastIndexOf('.');
        var last = dot >= 0 && !text.EndsWith(')') ? text[(dot + 1)..].Trim() : text;
        return SqlIdentifierScanner.IdentifierText(last);
    }
}
