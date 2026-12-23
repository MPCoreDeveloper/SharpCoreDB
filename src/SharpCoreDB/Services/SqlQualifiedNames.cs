// <copyright file="SqlQualifiedNames.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using System.Collections.Frozen;

/// <summary>
/// Reads a schema-qualified name whose parts are quoted apart (issue #874). A schema is the prefix of the flat name a
/// table is registered under, so <c>CREATE TABLE sales.orders</c> registers <c>sales.orders</c>. The statement readers
/// understood <c>sales.orders</c> and <c>"sales.orders"</c>, but read the SQL-standard <c>"sales"."orders"</c> (and
/// <c>[sales].[orders]</c>, <c>`sales`.`orders`</c>, <c>sales."orders"</c>) as the table <c>sales</c>, which schema
/// tools for PostgreSQL, SQL Server and MySQL emit. Each part may be bare or quoted on its own; the statement is
/// rewritten once, before any reader sees it, to the spelling every reader already understands.
/// </summary>
/// <remarks>
/// <para>
/// A dotted name whose parts are all simple words is written bare: <c>"sales"."orders"</c> becomes
/// <c>sales.orders</c> and <c>"o"."id"</c> becomes <c>o.id</c>, which every reader takes exactly as it took the bare
/// spelling (a table where a table goes, a qualified column elsewhere). A part that needs its quotes (a space, a
/// keyword) is kept quoted: where a table name goes the schema and the table become one quoted flat name
/// (<c>"my schema"."my table"</c> becomes <c>"my schema.my table"</c>); in an expression a three-part column
/// reference gets its table that way (<c>"my schema"."t".c</c> becomes <c>"my schema.t".c</c>) and a two-part one
/// is left as written, because it is a table or alias and a column.
/// </para>
/// <para>
/// String literals and dollar-quoted bodies are copied unchanged. One quoted part holding a dot
/// (<c>"sales.orders"</c>) is not split: it names the same flat key, as before.
/// </para>
/// </remarks>
internal static class SqlQualifiedNames
{
    private const string From = "FROM";
    private const string TableComma = ",:TABLE";
    private const string TableParen = "(:TABLE";
    private const string TableOn = "ON:TABLE";
    private const string NameToken = "\0name";

    /// <summary>The words after which a table name is written.</summary>
    private static readonly FrozenSet<string> TableKeywords = new[]
    {
        From, "JOIN", "INTO", "UPDATE", "DELETE", "TABLE", "EXISTS", "REFERENCES", "TRUNCATE", "VIEW", "TO", "USING",
        TableComma, TableParen, TableOn,
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The PRAGMA functions whose argument is a table name.</summary>
    private static readonly FrozenSet<string> TablePragmas = new[]
    {
        "TABLE_INFO", "TABLE_XINFO", "INDEX_LIST", "FOREIGN_KEY_LIST",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The words that end a FROM list at their level.</summary>
    private static readonly FrozenSet<string> ClauseWords = new[]
    {
        "SELECT", "WHERE", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "ON", "SET", "VALUES", "RETURNING",
        "UNION", "INTERSECT", "EXCEPT", "WINDOW", "USING",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The words that open a query inside parentheses.</summary>
    private static readonly FrozenSet<string> QueryWords = new[]
    {
        "SELECT", "WITH", "VALUES",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Keywords a part keeps its quotes for: written bare, a reader would take them as syntax. The words above are
    /// all among them.
    /// </summary>
    private static readonly FrozenSet<string> Keywords = TableKeywords
        .Concat(ClauseWords)
        .Concat(QueryWords)
        .Concat(
        [
            "ALL", "ALTER", "AND", "AS", "ASC", "BETWEEN", "BY", "CASE", "CHECK", "COLUMN", "CONSTRAINT", "CREATE",
            "CROSS", "DEFAULT", "DESC", "DISTINCT", "DROP", "ELSE", "END", "FULL", "IN", "INDEX", "INNER", "INSERT",
            "IS", "KEY", "LEFT", "LIKE", "NOT", "NULL", "OR", "OUTER", "PRIMARY", "RIGHT", "THEN", "TRIGGER",
            "UNIQUE", "WHEN",
        ])
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Rewrites every dotted name in <paramref name="sql"/> whose parts are quoted apart to the spelling the readers
    /// understand. Returns the same instance when the statement has no such name.
    /// </summary>
    /// <param name="sql">The statement text (comments already removed).</param>
    /// <returns>The statement, rewritten, or <paramref name="sql"/> itself.</returns>
    internal static string Normalize(string sql) =>
        string.IsNullOrEmpty(sql) || !HasQuotedDottedPart(sql) ? sql : new Rewriter(sql).Run();

    /// <summary>Applies <see cref="Normalize(string)"/> to each statement of a batch.</summary>
    /// <param name="statements">The statements.</param>
    /// <returns>The statements, or <paramref name="statements"/> itself when none changed.</returns>
    internal static string[] Normalize(string[] statements)
    {
        string[]? copy = null;
        for (int i = 0; i < statements.Length; i++)
        {
            var normalized = Normalize(statements[i]);
            if (!ReferenceEquals(normalized, statements[i]))
            {
                copy ??= (string[])statements.Clone();
                copy[i] = normalized;
            }
        }

        return copy ?? statements;
    }

    /// <summary>A cheap test: a dot right after a closing quote or right before an opening one.</summary>
    private static bool HasQuotedDottedPart(string sql)
    {
        int dot = sql.IndexOf('.');
        while (dot >= 0)
        {
            if ((dot > 0 && sql[dot - 1] is '"' or ']' or '`')
                || (dot + 1 < sql.Length && sql[dot + 1] is '"' or '[' or '`'))
            {
                return true;
            }

            dot = sql.IndexOf('.', dot + 1);
        }

        return false;
    }

    /// <summary>One parenthesis level: whether it holds a query and which clause it is in.</summary>
    private sealed class Level(bool query)
    {
        public bool Query { get; set; } = query;

        public bool Started { get; set; }

        public bool InFromList { get; set; }
    }

    /// <summary>One pass over one statement text.</summary>
    private sealed class Rewriter(string sql)
    {
        private readonly List<Level> _levels = [new Level(query: true)];
        private readonly List<string> _head = new(3);
        private readonly List<QualifiedName.NamePart> _parts = new(3);
        private StringBuilder? _output;
        private int _copied;
        private string _previous = string.Empty;
        private bool _onSeen;

        private Level Current => _levels[^1];

        public string Run()
        {
            int i = 0;
            while (i < sql.Length)
            {
                i = Step(i);
            }

            if (_output is null)
            {
                return sql;
            }

            _output.Append(sql, _copied, sql.Length - _copied);
            return _output.ToString();
        }

        private int Step(int i)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                return i + 1;
            }

            if (c == '\'')
            {
                int closing = SqlLiteralScanner.FindClosingQuote(sql, i, out _);
                Note(NameToken);
                return closing < 0 ? sql.Length : closing + 1;
            }

            if (c == '$' && SkipDollarQuote(i) is var after && after > i)
            {
                Note(NameToken);
                return after;
            }

            if (char.IsDigit(c))
            {
                return SkipNumber(i);
            }

            return c is '"' or '[' or '`' || QualifiedName.IsBareStart(c) ? ReadName(i) : Punctuation(i, c);
        }

        private int SkipDollarQuote(int i)
        {
            int tagEnd = i + 1;
            while (tagEnd < sql.Length && (char.IsLetterOrDigit(sql[tagEnd]) || sql[tagEnd] == '_'))
            {
                tagEnd++;
            }

            if (tagEnd >= sql.Length || sql[tagEnd] != '$' || (tagEnd > i + 1 && char.IsDigit(sql[i + 1])))
            {
                return i;
            }

            var tag = sql.AsSpan(i, tagEnd - i + 1);
            int closing = sql.AsSpan(tagEnd + 1).IndexOf(tag, StringComparison.Ordinal);
            return closing < 0 ? sql.Length : tagEnd + 1 + closing + tag.Length;
        }

        private int SkipNumber(int i)
        {
            int end = i + 1;
            while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] is '.' or '_'))
            {
                end++;
            }

            Note(NameToken);
            return end;
        }

        private int Punctuation(int i, char c)
        {
            switch (c)
            {
                case '(':
                    bool pragma = TablePragmas.Contains(_previous);
                    Note(pragma ? TableParen : "(");
                    _levels.Add(new Level(query: false));
                    break;
                case ')':
                    if (_levels.Count > 1)
                    {
                        _levels.RemoveAt(_levels.Count - 1);
                    }

                    Note(NameToken);
                    break;
                case ',':
                    Note(Current.Query && Current.InFromList ? TableComma : ",");
                    break;
                case ';':
                    if (_levels.Count == 1)
                    {
                        _head.Clear();
                        _onSeen = false;
                        Current.InFromList = false;
                    }

                    Note(";");
                    break;
                default:
                    Note(c.ToString());
                    break;
            }

            return i + 1;
        }

        private int ReadName(int i)
        {
            _parts.Clear();
            int end = QualifiedName.ReadParts(sql, i, _parts);
            if (end == i)
            {
                return sql.Length;   // an unterminated quoted name: nothing after it is read
            }

            if (_parts.Count == 1 && !_parts[0].Quoted)
            {
                Word(_parts[0].Text.ToUpperInvariant());
                return end;
            }

            if (_parts.Count >= 2 && _parts.Exists(static part => part.Quoted))
            {
                bool star = end + 1 < sql.Length && sql[end] == '.' && sql[end + 1] == '*';
                Replace(i, end, Replacement(star));
            }

            Started();
            Note(NameToken);
            return end;
        }

        private string? Replacement(bool star)
        {
            if (_parts.TrueForAll(IsPlain))
            {
                return QualifiedName.Join(_parts, _parts.Count);
            }

            bool tableName = TableKeywords.Contains(_previous);
            if (_parts.Count == 2 && tableName && !star)
            {
                return QuoteWhole(QualifiedName.Join(_parts, 2));
            }

            if (tableName || (_parts.Count != 3 && !(_parts.Count == 2 && star)))
            {
                return null;
            }

            var table = QuoteWhole(QualifiedName.Join(_parts, 2));
            return _parts.Count == 3
                ? table + "." + sql[_parts[2].Start.._parts[2].End]
                : table;
        }

        private void Replace(int start, int end, string? replacement)
        {
            if (replacement is null || sql.AsSpan(start, end - start).SequenceEqual(replacement))
            {
                return;
            }

            _output ??= new StringBuilder(sql.Length);
            _output.Append(sql, _copied, start - _copied).Append(replacement);
            _copied = end;
        }

        private void Word(string word)
        {
            var level = Current;
            if (!level.Started && QueryWords.Contains(word))
            {
                level.Query = true;
            }

            Started();
            if (_head.Count < 3)
            {
                _head.Add(word);
            }

            if (word is From or "JOIN")
            {
                level.InFromList = true;
            }
            else if (ClauseWords.Contains(word))
            {
                level.InFromList = false;
            }

            Note(ClassifyWord(word, level));
        }

        private string ClassifyWord(string word, Level level)
        {
            if (word == From)
            {
                // FROM inside a function call (EXTRACT(YEAR FROM x), TRIM(' ' FROM x)) or after IS DISTINCT is an
                // expression, not a table.
                return level.Query && _previous != "DISTINCT" ? From : "FROM:EXPR";
            }

            if (word == "ON" && _levels.Count == 1)
            {
                // The first ON of CREATE INDEX / CREATE TRIGGER names the table; a later one is a join condition.
                bool table = !_onSeen && _head.Count > 1 && _head[0] == "CREATE" && (_head.Contains("INDEX") || _head.Contains("TRIGGER"));
                _onSeen = true;
                return table ? TableOn : word;
            }

            return word;
        }

        private void Started() => Current.Started = true;

        private void Note(string token)
        {
            _previous = token;
        }

        private static bool IsPlain(QualifiedName.NamePart part)
        {
            var text = part.Text;
            return text.Length > 0
                && QualifiedName.IsBareStart(text[0])
                && text.All(static c => char.IsLetterOrDigit(c) || c == '_')
                && !Keywords.Contains(text);
        }

        private static string QuoteWhole(string name) => $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }
}
