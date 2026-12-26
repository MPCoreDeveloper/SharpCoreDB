// <copyright file="SqlDmlTarget.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Frozen;
using System.Text;

/// <summary>
/// Reads the target of a <c>DELETE</c> or an <c>UPDATE</c> — the table, an optional row alias and the rest of the
/// statement — and returns the statement with the alias normalised away (issue #908).
/// <para>
/// The two regexes this replaces (<c>DeleteRegex</c> and <c>UpdateRegex</c> in <c>SqlParser.DML.cs</c>) read the table
/// name and then an optional clause, with no end anchor and no check on what was left over. A statement that did not
/// fit — <c>DELETE FROM t AS a WHERE a.id = 1</c>, which is what EF Core's <c>ExecuteDelete</c> writes — matched the
/// table name, did not match the optional <c>WHERE</c>, and was executed as "delete every row" (the table layer reads a
/// null predicate as every row). <c>UPDATE t AS a SET …</c> (EF Core's <c>ExecuteUpdate</c>) was refused.
/// </para>
/// <para>
/// A row alias is now read and rewritten to the bare column name — <c>a.id</c> becomes <c>id</c> — so the statement
/// runs through the column-name evaluator that already reads <c>id</c> and <c>t.id</c>, on both storage layouts. The
/// invariant the old readers were missing is enforced while reading: after the target only <c>WHERE</c> (or, for
/// <c>UPDATE</c>, <c>SET</c>) may follow, and after the statement only whitespace and <c>;</c> — anything else is
/// <c>Invalid DELETE syntax</c> / <c>Invalid UPDATE syntax</c> instead of a statement that runs as something else.
/// </para>
/// </summary>
internal static class SqlDmlTarget
{
    /// <summary>
    /// The words that end the target of a <c>DELETE</c> or an <c>UPDATE</c>. A bare word after the table that is one of
    /// them is a clause, not an alias — an alias never swallows the clause that opens the rest of the statement.
    /// </summary>
    private static readonly FrozenSet<string> ClauseKeywords = new[]
    {
        "WHERE", "SET", "RETURNING", "ORDER", "LIMIT", "GROUP", "HAVING", "USING", "ON", "AS", "VALUES", "FROM",
        "SELECT", "UNION", "INTERSECT", "EXCEPT",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the target of a <c>DELETE</c>: <c>DELETE FROM &lt;table&gt; [[AS] &lt;alias&gt;] [WHERE &lt;predicate&gt;]</c>.
    /// </summary>
    /// <param name="sql">The statement, without its <c>RETURNING</c> clause.</param>
    /// <returns>The table token, the alias-normalised predicate and the statement to hand to the AST route.</returns>
    /// <exception cref="InvalidOperationException">The statement is not a DELETE this engine can read whole.</exception>
    internal static Parsed ParseDelete(string sql, bool allowRowLimit = false)
    {
        (sql, int? rowLimit) = allowRowLimit ? CutTrailingLimit(sql) : (sql, null);
        var text = sql.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(text, 0, "DELETE", out int cursor) ||
            !SqlIdentifierScanner.TrySkipKeyword(text, cursor, "FROM", out cursor) ||
            !TryReadNameToken(text, cursor, out int tableStart, out int tableEnd))
        {
            throw Invalid(sql, "DELETE");
        }

        var tableToken = sql[tableStart..tableEnd];
        cursor = tableEnd;
        var alias = ReadOptionalAlias(sql, ref cursor);

        int rest = SqlIdentifierScanner.SkipWhitespace(text, cursor);
        string predicate;
        if (SqlIdentifierScanner.TrySkipKeyword(text, rest, "WHERE", out int afterWhere))
        {
            var written = sql[afterWhere..].Trim().TrimEnd(';').TrimEnd();
            if (written.Length == 0)
            {
                // `DELETE FROM t WHERE` with no predicate is a syntax error in SQLite. It used to fall into the
                // "no WHERE" branch of the old reader and delete every row.
                throw Invalid(sql, "DELETE");
            }

            predicate = RewriteQualifier(written, alias);
        }
        else if (IsTerminator(text, rest))
        {
            predicate = string.Empty;
        }
        else
        {
            throw Invalid(sql, "DELETE");
        }

        var normalized = predicate.Length == 0
            ? "DELETE FROM " + tableToken
            : "DELETE FROM " + tableToken + " WHERE " + predicate;
        return new Parsed(tableToken, predicate, normalized, alias, rowLimit);
    }

    /// <summary>
    /// Reads the target of an <c>UPDATE</c>: <c>UPDATE &lt;table&gt; [[AS] &lt;alias&gt;] SET &lt;SET list&gt; [WHERE …]</c>.
    /// </summary>
    /// <param name="sql">The statement, without its <c>RETURNING</c> clause.</param>
    /// <returns>The table token, the alias-normalised text after <c>SET</c> and the statement to hand to the AST route.</returns>
    /// <exception cref="InvalidOperationException">The statement is not an UPDATE this engine can read whole.</exception>
    internal static Parsed ParseUpdate(string sql, bool allowRowLimit = false)
    {
        (sql, int? rowLimit) = allowRowLimit ? CutTrailingLimit(sql) : (sql, null);
        var text = sql.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(text, 0, "UPDATE", out int cursor) ||
            !TryReadNameToken(text, cursor, out int tableStart, out int tableEnd))
        {
            throw Invalid(sql, "UPDATE");
        }

        var tableToken = sql[tableStart..tableEnd];
        cursor = tableEnd;
        var alias = ReadOptionalAlias(sql, ref cursor);

        if (!SqlIdentifierScanner.TrySkipKeyword(text, cursor, "SET", out int afterSet))
        {
            throw Invalid(sql, "UPDATE");
        }

        var setAndWhere = RewriteQualifier(sql[afterSet..].Trim(), alias);
        if (setAndWhere.Trim(';').Trim().Length == 0)
        {
            // `UPDATE t SET` with no assignment is a syntax error in SQLite and used to be refused as an invalid
            // UPDATE; it must not become a statement that silently changes nothing.
            throw Invalid(sql, "UPDATE");
        }

        return new Parsed(tableToken, setAndWhere, "UPDATE " + tableToken + " SET " + setAndWhere, alias, rowLimit);
    }

    /// <summary>
    /// Splits a trailing <c>LIMIT &lt;n&gt;</c> off the statement — the row-limited DML spelling a T-SQL
    /// <c>UPDATE TOP (n)</c> / <c>DELETE TOP (n)</c> is rewritten to. The keyword is looked for at the statement's own
    /// level only: the <c>LIMIT</c> of a subquery (inside parentheses), a word inside a string literal and a quoted
    /// name stay where they are, and only a <c>LIMIT &lt;integer&gt;</c> that ends the statement counts.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns>The statement without its row limit, and the limit (<see langword="null"/> when there is none).</returns>
    private static (string Sql, int? RowLimit) CutTrailingLimit(string sql)
    {
        int depth = 0;
        int limitAt = -1;
        int limitCountAt = -1;
        for (int i = 0; i < sql.Length;)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                int close = SqlLiteralScanner.FindClosingQuote(sql.AsSpan(), i, out _);
                if (close < 0)
                {
                    return (sql, null);
                }

                i = close + 1;
                continue;
            }

            if (c == '[')
            {
                int close = sql.IndexOf(']', i + 1);
                if (close < 0)
                {
                    return (sql, null);
                }

                i = close + 1;
                continue;
            }

            if (c is '(' or ')')
            {
                depth += c == '(' ? 1 : -1;
                i++;
                continue;
            }

            if (depth == 0
                && (i == 0 || !IsWordChar(sql[i - 1]))
                && SqlIdentifierScanner.TrySkipKeyword(sql.AsSpan(), i, "LIMIT", out int afterLimit))
            {
                limitAt = i;
                limitCountAt = afterLimit;
                i = afterLimit;
                continue;
            }

            i++;
        }

        if (limitAt < 0)
        {
            return (sql, null);
        }

        string count = sql[limitCountAt..].Trim().TrimEnd(';').Trim();
        return int.TryParse(count, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int rowLimit)
            ? (sql[..limitAt].TrimEnd(), rowLimit)
            : (sql, null);
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static InvalidOperationException Invalid(string sql, string verb) =>
        new($"Invalid {verb} syntax: {sql}");

    /// <summary>
    /// Reads the optional row alias that follows the table name: <c>AS a</c>, or a bare or quoted word that is not a
    /// clause keyword. Leaves <paramref name="cursor"/> where it was when there is none.
    /// </summary>
    private static string? ReadOptionalAlias(string sql, ref int cursor)
    {
        var text = sql.AsSpan();
        int p = SqlIdentifierScanner.SkipWhitespace(text, cursor);
        if (p >= text.Length)
        {
            return null;
        }

        if (SqlIdentifierScanner.TrySkipKeyword(text, p, "AS", out int afterAs))
        {
            if (!TryReadNameToken(text, afterAs, out int aliasStart, out int aliasEnd))
            {
                return null; // `… AS` with nothing after it: the caller's leftover check refuses the statement
            }

            cursor = aliasEnd;
            return SqlIdentifierScanner.IdentifierText(text[aliasStart..aliasEnd]).Trim('\'');
        }

        if (!TryReadNameToken(text, p, out int start, out int end))
        {
            return null;
        }

        // A quoted word is an alias whatever it spells; a bare word that is a clause keyword opens the rest instead.
        if (text[start] is not ('"' or '[' or '`' or '\'') && ClauseKeywords.Contains(sql[start..end]))
        {
            return null;
        }

        cursor = end;
        return SqlIdentifierScanner.IdentifierText(text[start..end]).Trim('\'');
    }

    /// <summary>Whether only whitespace and statement terminators are left from <paramref name="index"/>.</summary>
    private static bool IsTerminator(ReadOnlySpan<char> text, int index)
    {
        for (int i = index; i < text.Length; i++)
        {
            if (!char.IsWhiteSpace(text[i]) && text[i] != ';')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Reads a name token — a quoted identifier (<c>"…"</c>, <c>[…]</c>, <c>`…`</c>), the single-quoted spelling the
    /// statement readers have always accepted for a table name, or a bare word.
    /// </summary>
    private static bool TryReadNameToken(ReadOnlySpan<char> text, int index, out int start, out int end)
    {
        start = SqlIdentifierScanner.SkipWhitespace(text, index);
        end = 0;
        if (start >= text.Length)
        {
            start = 0;
            return false;
        }

        if (text[start] == '\'')
        {
            int i = start + 1;
            while (i < text.Length)
            {
                if (text[i] != '\'')
                {
                    i++;
                    continue;
                }

                if (i + 1 < text.Length && text[i + 1] == '\'')
                {
                    i += 2;
                    continue;
                }

                end = i + 1;
                return true;
            }

            start = 0;
            return false;
        }

        return SqlIdentifierScanner.TryReadIdentifier(text, start, out start, out end);
    }

    /// <summary>
    /// Replaces every <c>&lt;alias&gt;.</c> qualifier in <paramref name="expression"/> with nothing, so the column it
    /// qualifies is read by the bare name the evaluator resolves (<c>a.id</c> → <c>id</c>). String literals and quoted
    /// identifiers are copied unchanged; a part that follows a dot is never read as the qualifier.
    /// </summary>
    private static string RewriteQualifier(string expression, string? alias)
    {
        if (string.IsNullOrEmpty(alias) || expression.Length == 0)
        {
            return expression;
        }

        var builder = new StringBuilder(expression.Length);
        int i = 0;
        while (i < expression.Length)
        {
            char c = expression[i];
            if (c == '\'')
            {
                int end = SkipQuoted(expression, i, '\'');
                builder.Append(expression, i, end - i);
                i = end;
                continue;
            }

            if (char.IsLetter(c) || c == '_' || c is '"' or '[' or '`')
            {
                bool quoted = c is '"' or '[' or '`';
                int end = quoted ? SkipQuoted(expression, i, c == '[' ? ']' : c) : SkipBareWord(expression, i);
                var token = expression[i..end];

                int after = end;
                while (after < expression.Length && char.IsWhiteSpace(expression[after]))
                {
                    after++;
                }

                bool isQualifier = after < expression.Length && expression[after] == '.' && !EndsWithDot(builder) &&
                    SqlIdentifierScanner.IdentifierText(token.AsSpan()).Trim('\'')
                        .Equals(alias, StringComparison.OrdinalIgnoreCase);
                if (isQualifier)
                {
                    i = after + 1; // drop `<alias>.`; the column it named is read by its bare name
                    continue;
                }

                builder.Append(token);
                i = end;
                continue;
            }

            builder.Append(c);
            i++;
        }

        return builder.ToString();
    }

    /// <summary>The index just past the quoted run that starts at <paramref name="index"/> (the opening quote).</summary>
    private static int SkipQuoted(string text, int index, char close)
    {
        int i = index + 1;
        while (i < text.Length)
        {
            if (text[i] != close)
            {
                i++;
                continue;
            }

            // A doubled closing quote is one character of data; `[…]` has no doubling.
            if (close != ']' && i + 1 < text.Length && text[i + 1] == close)
            {
                i += 2;
                continue;
            }

            return i + 1;
        }

        return text.Length;
    }

    private static int SkipBareWord(string text, int index)
    {
        int i = index;
        while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '$'))
        {
            i++;
        }

        return i == index ? index + 1 : i;
    }

    private static bool EndsWithDot(StringBuilder builder)
    {
        for (int i = builder.Length - 1; i >= 0; i--)
        {
            if (!char.IsWhiteSpace(builder[i]))
            {
                return builder[i] == '.';
            }
        }

        return false;
    }

    /// <summary>A parsed DML target: the table, the clause the statement carries and its alias-normalised text.</summary>
    /// <param name="TableToken">The table name as written, quotes included.</param>
    /// <param name="Tail">The predicate (DELETE) or the text after SET (UPDATE), with the row alias removed.</param>
    /// <param name="NormalizedSql">The statement with the alias normalised away, for the AST route and the WAL.</param>
    /// <param name="Alias">The row alias the statement declared, or <see langword="null"/>.</param>
    /// <param name="RowLimit">The trailing <c>LIMIT n</c> the statement carried (T-SQL's <c>UPDATE/DELETE TOP (n)</c> is rewritten to it), or <see langword="null"/>.</param>
    internal readonly record struct Parsed(string TableToken, string Tail, string NormalizedSql, string? Alias, int? RowLimit = null);
}
