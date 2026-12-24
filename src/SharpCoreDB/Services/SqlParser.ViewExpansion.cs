// <copyright file="SqlParser.ViewExpansion.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// SqlParser partial: a view read anywhere in a statement. SQLite reads <c>v</c> in <c>FROM v</c>, <c>JOIN v</c> and a
/// FROM list as the view's SELECT, so each such reference is written as the derived table
/// <c>(&lt;view select&gt;) AS v</c> before the statement runs, in a subquery, a CTE body, a UNION arm or another view's
/// body as well. Only the first <c>FROM &lt;view&gt;</c> of a plain SELECT used to be expanded: an aggregate over a view
/// answered no row, and a view in a join, a subquery, a CTE, a UNION or another view was "no such table".
/// </summary>
public partial class SqlParser
{
    /// <summary>How deep views may read views: a view that reads itself, directly or not, is refused past it.</summary>
    private const int MaxViewDepth = 32;

    /// <summary>Words that end a FROM item, so the word after a view is its alias only when it is none of them.</summary>
    private static readonly FrozenSet<string> FromItemEndWords = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "WHERE", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "NATURAL", "OUTER", "ON", "USING", "GROUP", "ORDER",
        "LIMIT", "OFFSET", "UNION", "INTERSECT", "EXCEPT", "HAVING", "WINDOW", "RETURNING", "SET", "VALUES", "FETCH",
        "INDEXED", "NOT");

    /// <summary>Words that start a clause, so a comma after one of them is no FROM-list comma.</summary>
    private static readonly FrozenSet<string> ViewClauseWords = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "SELECT", "FROM", "WHERE", "GROUP", "HAVING", "ORDER", "LIMIT", "SET", "VALUES", "ON", "USING", "RETURNING", "WINDOW");

    /// <summary>The names a WITH clause defines (<c>WITH [RECURSIVE] c [(…)] AS (</c>, <c>, d AS (</c>).</summary>
    private static readonly Regex CommonTableName = new(
        @"(?:\bWITH(?:\s+RECURSIVE)?|,)\s*(?:""(?<name>[^""]+)""|\[(?<name>[^\]]+)\]|`(?<name>[^`]+)`|(?<name>[A-Za-z_]\w*))\s*(?:\([^()]*\))?\s*AS\s*(?:NOT\s+)?(?:MATERIALIZED\s*)?\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>Writes each view the statement reads as its derived table, and splits the statement again.</summary>
    private void ExpandViewReferences(ref string sql, ref string[] parts)
    {
        // CREATE VIEW and CREATE TRIGGER keep the text they were given: a view is read when it runs, not when it is named.
        if (parts.Length == 0 ||
            !(parts[0].Equals(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("WITH", StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("INSERT", StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("REPLACE", StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("UPDATE", StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("DELETE", StringComparison.OrdinalIgnoreCase) ||
              parts[0].StartsWith('(')) ||
            !HasViews())
        {
            return;
        }

        var expanded = ExpandViews(sql, depth: 0);
        if (!ReferenceEquals(expanded, sql))
        {
            sql = expanded;
            parts = SqlLiteralScanner.SplitStatement(sql);
        }
    }

    private bool HasViews()
    {
        lock (_viewLock)
        {
            return _views.Count > 0;
        }
    }

    /// <summary>
    /// <paramref name="sql"/> with each view in a FROM clause written as <c>(&lt;select&gt;) AS name</c>, or as
    /// <c>(&lt;select&gt;)</c> when the statement gives it an alias of its own. A table or a CTE of the same name wins,
    /// as it does in SQLite, and a view a DELETE names is left for the statement to refuse.
    /// </summary>
    /// <exception cref="InvalidOperationException">Views read each other past <see cref="MaxViewDepth"/>.</exception>
    private string ExpandViews(string sql, int depth)
    {
        HashSet<string>? commonTables = null;
        var clauseByDepth = new Dictionary<int, string>();
        StringBuilder? rewritten = null;
        int copied = 0;
        IdentifierToken? previous = null;
        var tokens = IdentifierTokens(sql).ToList();
        int k = 0;
        while (k < tokens.Count)
        {
            var token = tokens[k];
            var name = NameOf(sql, token);
            var reference = ViewReferenceAt(sql, tokens, k, previous, clauseByDepth, ref commonTables);

            if (token.Quote == '\0' && ViewClauseWords.Contains(name))
            {
                clauseByDepth[token.Depth] = name;
            }

            previous = token;
            k++;
            if (reference is not { } found)
            {
                continue;
            }

            if (depth >= MaxViewDepth)
            {
                throw new InvalidOperationException($"view {found.Alias} is circularly defined");
            }

            rewritten ??= new StringBuilder(sql.Length + 64);
            rewritten.Append(sql, copied, token.Start - copied).Append('(').Append(ViewSelect(found.View, depth)).Append(')');
            if (!HasFromItemAlias(sql, found.End))
            {
                rewritten.Append(" AS ").Append(Spell(found.Alias, found.AliasQuote));
            }

            copied = found.End;
            if (found.Qualified)
            {
                // The view's own name, after the schema and the dot, is part of the reference just written.
                previous = tokens[k];
                k++;
            }
        }

        return rewritten is null ? sql : rewritten.Append(sql, copied, sql.Length - copied).ToString();
    }

    /// <summary>A view a FROM item names: the view, where the name ends, the alias it reads as, and whether it was
    /// written with its schema (<c>sales.v</c>, <c>"sales"."v"</c>).</summary>
    private readonly record struct ViewReference(ViewDefinition View, int End, string Alias, char AliasQuote, bool Qualified);

    private static string NameOf(string sql, IdentifierToken token) =>
        token.Quote == '\0' ? sql[token.Start..token.End] : Unquote(sql, token);

    /// <summary>
    /// The view the FROM item at token <paramref name="k"/> names, or <see langword="null"/>. A schema-qualified name
    /// (<c>sales.big_orders</c>, <c>"sales"."big_orders"</c>) is the view registered under the whole name and reads as
    /// its own name, as PostgreSQL names a qualified FROM item by its last part; before this the two parts were never
    /// matched, so a view in a schema could be created but not read.
    /// </summary>
    private ViewReference? ViewReferenceAt(
        string sql,
        List<IdentifierToken> tokens,
        int k,
        IdentifierToken? previous,
        Dictionary<int, string> clauseByDepth,
        ref HashSet<string>? commonTables)
    {
        var token = tokens[k];
        var name = NameOf(sql, token);
        if (QualifiedPartAfter(sql, tokens, k) is { } local)
        {
            var localName = NameOf(sql, local);
            if (!IsViewReference(sql, token with { End = local.End }, previous, clauseByDepth) ||
                ReadableView(name + "." + localName, ref commonTables, sql) is not { } qualifiedView)
            {
                return null;
            }

            return new ViewReference(qualifiedView, local.End, localName, ReferenceQuote(local), Qualified: true);
        }

        if (!IsViewReference(sql, token, previous, clauseByDepth) || ReadableView(name, ref commonTables, sql) is not { } view)
        {
            return null;
        }

        return new ViewReference(view, token.End, name, ReferenceQuote(token), Qualified: false);
    }

    /// <summary>The quote a rewritten reference keeps: none for a bare name, a double quote for any quoted one.</summary>
    private static char ReferenceQuote(IdentifierToken token) => token.Quote == '\0' ? '\0' : '"';

    /// <summary>The name after <c>.</c> when token <paramref name="k"/> is followed by a dot and another name.</summary>
    private static IdentifierToken? QualifiedPartAfter(string sql, List<IdentifierToken> tokens, int k)
    {
        if (k + 1 >= tokens.Count)
        {
            return null;
        }

        int dot = NextSignificant(sql, tokens[k].End);
        return dot < sql.Length && sql[dot] == '.' && NextSignificant(sql, dot + 1) == tokens[k + 1].Start
            ? tokens[k + 1]
            : null;
    }

    /// <summary>
    /// The view a FROM item names, unless a table or a CTE of the statement has that name (either wins, as in SQLite).
    /// The CTE names are read once per statement, on the first FROM item that names a view.
    /// </summary>
    private ViewDefinition? ReadableView(string name, ref HashSet<string>? commonTables, string sql)
    {
        if (this.tables.ContainsKey(name) || TryGetView(name) is not { } view)
        {
            return null;
        }

        return (commonTables ??= CommonTableNames(sql)).Contains(name) ? null : view;
    }

    /// <summary>
    /// A view's SELECT as a derived table reads it: its rowid names resolved against its own tables, the views it reads
    /// expanded in turn, and a declared column list (<c>CREATE VIEW v(p, q)</c>) applied to its result.
    /// </summary>
    private string ViewSelect(ViewDefinition view, int depth)
    {
        var select = ExpandViews(ResolveRowIdNames(view.SelectQuery, this.tables), depth + 1);
        return view.Columns is { Count: > 0 } columns
            ? $"SELECT * FROM ({select}) AS {Spell(view.Name, '\0')}({string.Join(", ", columns.Select(static c => Spell(c, '\0')))})"
            : select;
    }

    /// <summary>
    /// Whether the name at <paramref name="token"/> is a FROM item: right after FROM or JOIN, or after a comma of a FROM
    /// list, and neither qualified (<c>main.v</c>, <c>v.a</c>) nor called (<c>v(…)</c>).
    /// </summary>
    private static bool IsViewReference(
        string sql, IdentifierToken token, IdentifierToken? previous, Dictionary<int, string> clauseByDepth)
    {
        int before = PreviousSignificant(sql, token.Start);
        int after = NextSignificant(sql, token.End);
        if (before < 0 || sql[before] == '.' || (after < sql.Length && sql[after] is '.' or '('))
        {
            return false;
        }

        if (sql[before] == ',')
        {
            return clauseByDepth.TryGetValue(token.Depth, out var clause) &&
                clause.Equals("FROM", StringComparison.OrdinalIgnoreCase);
        }

        if (previous is not { Quote: '\0' } word || word.End != before + 1)
        {
            return false;
        }

        var keyword = sql.AsSpan(word.Start, word.End - word.Start);
        if (keyword.Equals("JOIN", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // DELETE FROM v is a write to the view, not a read of it.
        return keyword.Equals("FROM", StringComparison.OrdinalIgnoreCase) &&
            !EndsWithWord(sql, PreviousSignificant(sql, word.Start) + 1, "DELETE");
    }

    /// <summary>Whether the FROM item that ends at <paramref name="end"/> is followed by an alias (<c>v AS w</c>, <c>v w</c>).</summary>
    private static bool HasFromItemAlias(string sql, int end)
    {
        int at = NextSignificant(sql, end);
        if (at >= sql.Length)
        {
            return false;
        }

        if (sql[at] is '"' or '[' or '`')
        {
            return true;
        }

        if (!char.IsLetter(sql[at]) && sql[at] != '_')
        {
            return false;
        }

        int wordEnd = at;
        while (wordEnd < sql.Length && IsWordChar(sql[wordEnd]))
        {
            wordEnd++;
        }

        var word = sql[at..wordEnd];
        return word.Equals("AS", StringComparison.OrdinalIgnoreCase) || !FromItemEndWords.Contains(word);
    }

    /// <summary>
    /// The error for an INSERT, UPDATE or DELETE whose table does not exist: SQLite's <c>cannot modify v because it is a
    /// view</c> when the name is a view, else <c>no such table</c>.
    /// </summary>
    private string NoSuchWritableTable(string name) =>
        TryGetView(name) is not null ? $"cannot modify {name} because it is a view" : SqlErrors.NoSuchTable(name);

    /// <summary>The names the statement's WITH clauses define, which a view of the same name does not shadow.</summary>
    private static HashSet<string> CommonTableNames(string sql)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (sql.Contains("WITH", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match match in CommonTableName.Matches(sql))
            {
                names.Add(match.Groups["name"].Value);
            }
        }

        return names;
    }
}
