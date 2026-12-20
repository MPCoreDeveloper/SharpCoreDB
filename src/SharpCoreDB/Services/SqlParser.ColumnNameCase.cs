// <copyright file="SqlParser.ColumnNameCase.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System.Collections.Frozen;
using System.Text;

/// <summary>
/// SqlParser partial: SQLite matches column names without case. The single-table paths look a column up as written,
/// so a name in another case than the table declares read as no column at all: <c>WHERE A = 1</c> on a column
/// <c>a</c> matched no row, <c>WHERE A IS NULL</c> matched every row, <c>DELETE FROM t WHERE A = 1</c> deleted
/// nothing, <c>SELECT A</c> and <c>SET S = …</c> were refused and <c>INSERT INTO t (A, S)</c> failed. Each name is
/// now resolved to the table's own spelling once, before the statement runs, as SQLite resolves it when it prepares
/// the statement.
/// </summary>
public partial class SqlParser
{
    /// <summary>
    /// Words that are SQL structure in a SELECT, INSERT, UPDATE or DELETE. One is never rewritten, even when a table
    /// has a column of that name (which SQL then has to quote).
    /// </summary>
    private static readonly FrozenSet<string> StructuralKeywords = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT", "IN", "IS", "NULL", "LIKE", "GLOB", "REGEXP", "MATCH",
        "BETWEEN", "ESCAPE", "ORDER", "BY", "GROUP", "HAVING", "LIMIT", "OFFSET", "AS", "ON", "USING", "JOIN", "LEFT",
        "RIGHT", "FULL", "INNER", "CROSS", "OUTER", "NATURAL", "UNION", "INTERSECT", "EXCEPT", "ALL", "DISTINCT",
        "INSERT", "REPLACE", "INTO", "VALUES", "DEFAULT", "UPDATE", "SET", "DELETE", "CASE", "WHEN", "THEN", "ELSE",
        "END", "ASC", "DESC", "EXISTS", "COLLATE", "CAST", "WITH", "RECURSIVE", "RETURNING", "ABORT", "FAIL", "IGNORE",
        "ROLLBACK", "CONFLICT", "DO", "NOTHING", "NULLS", "FIRST", "LAST", "OVER", "PARTITION", "WINDOW", "FILTER",
        "ROWS", "RANGE", "GROUPS", "PRECEDING", "FOLLOWING", "CURRENT", "UNBOUNDED", "ROW", "TRUE", "FALSE", "INDEXED");

    /// <summary>
    /// Writes every column name of a SELECT, INSERT, UPDATE or DELETE that matches a column of a table the statement
    /// names in another case with the table's own spelling, and splits the statement again. A bare select item keeps
    /// the name as written as its column name (<c>SELECT A</c> is <c>SELECT a AS A</c>), as SQLite names it.
    /// </summary>
    private void CanonicalizeColumnNames(ref string sql, ref string[] parts)
    {
        if (parts.Length == 0 ||
            !(parts[0].Equals(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("INSERT", StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("REPLACE", StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("UPDATE", StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("DELETE", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var rewritten = CanonicalizeColumnNames(sql, this.tables);
        if (!ReferenceEquals(rewritten, sql))
        {
            sql = rewritten;
            parts = SqlLiteralScanner.SplitStatement(sql);
        }
    }

    /// <summary>
    /// Writes every column name in <paramref name="sql"/> that matches a column of a table the statement names, in
    /// another case, with that column's own spelling.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="tables">The database's tables.</param>
    /// <returns>The statement, rewritten, or <paramref name="sql"/> itself when every name is already as declared.</returns>
    internal static string CanonicalizeColumnNames(string sql, Dictionary<string, ITable> tables)
    {
        var columns = ScopeColumns(sql, tables);
        if (columns is null)
        {
            return sql;
        }

        StringBuilder? rewritten = null;
        int copied = 0;
        int depth = 0;
        bool inSelectList = false;
        foreach (var token in IdentifierTokens(sql))
        {
            depth = token.Depth;
            if (token.Quote == '\0' && depth == 0)
            {
                var word = sql.AsSpan(token.Start, token.End - token.Start);
                if (word.Equals(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase))
                {
                    inSelectList = true;
                    continue;
                }

                if (word.Equals(SqlConstants.FROM, StringComparison.OrdinalIgnoreCase))
                {
                    inSelectList = false;
                    continue;
                }
            }

            if (DeclaredSpelling(sql, token, columns) is not { } declared)
            {
                continue;
            }

            rewritten ??= new StringBuilder(sql.Length + 16);
            rewritten.Append(sql, copied, token.Start - copied).Append(Spell(declared, token.Quote));
            if (inSelectList && depth == 0 && IsWholeSelectItem(sql, token))
            {
                rewritten.Append(" AS ").Append(sql, token.Start, token.End - token.Start);
            }

            copied = token.End;
        }

        return rewritten is null ? sql : rewritten.Append(sql, copied, sql.Length - copied).ToString();
    }

    /// <summary>
    /// The columns of the engine's own tables that <paramref name="sql"/> names, or <see langword="null"/> when it names
    /// none. A table outside the engine (a virtual table, a test double) is not read.
    /// </summary>
    private static List<string>? ScopeColumns(string sql, Dictionary<string, ITable> tables)
    {
        // A bare word is looked up without a copy: most words of a statement are not table names.
        bool spanLookup = tables.TryGetAlternateLookup<ReadOnlySpan<char>>(out var byName);
        List<string>? columns = null;
        HashSet<ITable>? seen = null;
        foreach (var token in IdentifierTokens(sql))
        {
            ITable? table;
            if (token.Quote == '\0' && spanLookup)
            {
                byName.TryGetValue(sql.AsSpan(token.Start, token.End - token.Start), out table);
            }
            else
            {
                tables.TryGetValue(
                    token.Quote == '\0' ? sql.Substring(token.Start, token.End - token.Start) : Unquote(sql, token),
                    out table);
            }

            if (table is not (DataStructures.Table or SingleFileTable))
            {
                continue;
            }

            seen ??= [];
            if (seen.Add(table))
            {
                (columns ??= []).AddRange(table.Columns);
            }
        }

        return columns;
    }

    /// <summary>
    /// The declared spelling of the column a name token reads, or <see langword="null"/> when the token is not such a
    /// name, already matches a column exactly, or matches columns of two spellings.
    /// </summary>
    private static string? DeclaredSpelling(string sql, IdentifierToken token, List<string> columns)
    {
        var name = token.Quote == '\0'
            ? sql.AsSpan(token.Start, token.End - token.Start)
            : Unquote(sql, token).AsSpan();
        if (token.Quote == '\0' && StructuralKeywords.Contains(name.ToString()))
        {
            return null;
        }

        int after = NextSignificant(sql, token.End);
        if ((after < sql.Length && sql[after] == '.') ||
            (token.Quote == '\0' && after < sql.Length && sql[after] == '(') ||
            PreviousWordIsAs(sql, token.Start))
        {
            return null;
        }

        string? declared = null;
        foreach (var column in columns)
        {
            if (name.Equals(column, StringComparison.Ordinal))
            {
                return null;
            }

            if (name.Equals(column, StringComparison.OrdinalIgnoreCase))
            {
                if (declared is not null && !declared.Equals(column, StringComparison.Ordinal))
                {
                    return null;
                }

                declared = column;
            }
        }

        return declared;
    }

    private static string Spell(string declared, char quote) => quote switch
    {
        '\0' when AstExecutor.IsPlainName(declared) => declared,
        '[' => $"[{declared}]",
        '`' => $"`{declared.Replace("`", "``", StringComparison.Ordinal)}`",
        _ => $"\"{declared.Replace("\"", "\"\"", StringComparison.Ordinal)}\"",
    };

    /// <summary>
    /// Whether the name token is a select item on its own (<c>A</c> or <c>t.A</c>, between SELECT, DISTINCT, ALL or a
    /// comma and a comma or FROM).
    /// </summary>
    private static bool IsWholeSelectItem(string sql, IdentifierToken token)
    {
        int start = token.Start;
        int before = PreviousSignificant(sql, start);
        if (before >= 0 && sql[before] == '.')
        {
            // A qualified item: step over the qualifier.
            int qualifierEnd = PreviousSignificant(sql, before) + 1;
            start = qualifierEnd;
            while (start > 0 && (char.IsLetterOrDigit(sql[start - 1]) || sql[start - 1] is '_' or '"' or '`' or '[' or ']'))
            {
                start--;
            }

            before = PreviousSignificant(sql, start);
        }

        bool opens = before >= 0 && (sql[before] == ',' ||
                                     EndsWithWord(sql, before + 1, SqlConstants.SELECT) ||
                                     EndsWithWord(sql, before + 1, "DISTINCT") ||
                                     EndsWithWord(sql, before + 1, "ALL"));
        int after = NextSignificant(sql, token.End);
        bool closes = after >= sql.Length || sql[after] == ',' ||
                      StartsWithWord(sql, after, SqlConstants.FROM);
        return opens && closes;
    }

    private static bool PreviousWordIsAs(string sql, int start)
    {
        int before = PreviousSignificant(sql, start);
        return before >= 1 && EndsWithWord(sql, before + 1, "AS");
    }

    private static bool EndsWithWord(string sql, int end, string word) =>
        end >= word.Length &&
        sql.AsSpan(end - word.Length, word.Length).Equals(word, StringComparison.OrdinalIgnoreCase) &&
        (end == word.Length || !IsWordChar(sql[end - word.Length - 1]));

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static int NextSignificant(string sql, int from)
    {
        while (from < sql.Length && char.IsWhiteSpace(sql[from]))
        {
            from++;
        }

        return from;
    }

    private static int PreviousSignificant(string sql, int before)
    {
        before--;
        while (before >= 0 && char.IsWhiteSpace(sql[before]))
        {
            before--;
        }

        return before;
    }

    private static string Unquote(string sql, IdentifierToken token)
    {
        char close = token.Quote == '[' ? ']' : token.Quote;
        var inner = sql.Substring(token.Start + 1, token.End - token.Start - 2);
        return close == ']' ? inner : inner.Replace(new string(close, 2), close.ToString(), StringComparison.Ordinal);
    }

    /// <summary>A name in the statement: a bare word or a quoted identifier, with its parenthesis depth.</summary>
    private readonly record struct IdentifierToken(int Start, int End, char Quote, int Depth);

    /// <summary>
    /// The names of a statement, in order: bare words and "…", `…` and […] identifiers. String literals, numbers,
    /// parameters (<c>@name</c>, <c>:name</c>, <c>$name</c>), comments and bracketed vector literals are stepped over.
    /// </summary>
    private static IEnumerable<IdentifierToken> IdentifierTokens(string sql)
    {
        int depth = 0;
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            switch (c)
            {
                case '\'':
                    i = SkipQuotedRun(sql, i, '\'');
                    continue;
                case '(':
                    depth++;
                    i++;
                    continue;
                case ')':
                    depth = Math.Max(0, depth - 1);
                    i++;
                    continue;
                case '-' when i + 1 < sql.Length && sql[i + 1] == '-':
                    i = sql.IndexOf('\n', i) is var newline and >= 0 ? newline + 1 : sql.Length;
                    continue;
                case '/' when i + 1 < sql.Length && sql[i + 1] == '*':
                    i = sql.IndexOf("*/", i + 2, StringComparison.Ordinal) is var close and >= 0 ? close + 2 : sql.Length;
                    continue;
                case '@' or ':' or '$' or '?':
                    i++;
                    while (i < sql.Length && IsWordChar(sql[i]))
                    {
                        i++;
                    }

                    continue;
                case '"' or '`':
                {
                    int end = SkipQuotedRun(sql, i, c);
                    yield return new IdentifierToken(i, end, c, depth);
                    i = end;
                    continue;
                }

                case '[':
                {
                    int end = SkipQuotedRun(sql, i, ']');
                    var inner = sql.AsSpan(i + 1, Math.Max(0, end - i - 2));
                    if (inner.Length > 0 && (char.IsLetter(inner[0]) || inner[0] == '_') && !inner.Contains(','))
                    {
                        yield return new IdentifierToken(i, end, '[', depth);
                    }

                    i = end;
                    continue;
                }
            }

            if (char.IsDigit(c))
            {
                while (i < sql.Length && (IsWordChar(sql[i]) || sql[i] == '.'))
                {
                    i++;
                }

                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < sql.Length && IsWordChar(sql[i]))
                {
                    i++;
                }

                // x'…' and X'…' are blob literals, not a name followed by a string.
                if (i - start == 1 && c is 'x' or 'X' && i < sql.Length && sql[i] == '\'')
                {
                    i = SkipQuotedRun(sql, i, '\'');
                    continue;
                }

                yield return new IdentifierToken(start, i, '\0', depth);
                continue;
            }

            i++;
        }
    }

    /// <summary>The index just past the quoted run that opens at <paramref name="start"/>; a doubled closer is part of it.</summary>
    private static int SkipQuotedRun(string text, int start, char closer)
    {
        int i = start + 1;
        while (i < text.Length)
        {
            if (text[i] == closer)
            {
                if (closer != ']' && i + 1 < text.Length && text[i + 1] == closer)
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return text.Length;
    }
}
