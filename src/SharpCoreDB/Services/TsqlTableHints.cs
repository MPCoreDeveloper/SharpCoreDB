// <copyright file="TsqlTableHints.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text;

/// <summary>
/// Issue #938 (spec 013 FR-7): the T-SQL table and query hints — <c>WITH (NOLOCK)</c>, the legacy
/// <c>FROM t (NOLOCK)</c>, <c>WITH (INDEX(ix))</c> and <c>OPTION (RECOMPILE)</c>. SharpCoreDB reads take no row locks
/// (one writer gate, WAL snapshots), so a hint that only asks for a weaker guarantee is an honest no-op and is
/// stripped before the statement reaches the evaluator; a hint that promises a lock or an access path the engine
/// cannot give is refused by name instead of being accepted as a lie. <c>INDEX(ix)</c> is validated against the
/// table's declared indexes and then treated as advisory, as SQL Server's optimizer is free to ignore it too.
/// </summary>
internal static class TsqlTableHints
{
    /// <summary>
    /// The table hints that are honest no-ops: each one asks for a weaker isolation guarantee than the engine already
    /// gives (no dirty reads are possible here), or states a locking granularity the engine has no say in.
    /// </summary>
    internal static readonly FrozenSet<string> NoOpTableHints = new[]
    {
        "NOLOCK", "READUNCOMMITTED", "READCOMMITTED", "ROWLOCK", "NOWAIT",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The table hints refused by name: each one promises a lock, a lock duration or an access path the engine cannot
    /// give, so accepting it would change what a reader believes about the statement.
    /// </summary>
    internal static readonly FrozenSet<string> RefusedTableHints = new[]
    {
        "UPDLOCK", "XLOCK", "HOLDLOCK", "TABLOCK", "TABLOCKX", "PAGLOCK", "SERIALIZABLE", "READPAST",
        "FORCESEEK", "FORCESCAN", "NOEXPAND",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The <c>OPTION ( … )</c> query hints accepted as no-ops, as whole clauses.</summary>
    internal static readonly FrozenSet<string> NoOpQueryHints = new[]
    {
        "RECOMPILE", "FORCE ORDER", "KEEP PLAN", "HASH JOIN", "LOOP JOIN", "MERGE JOIN", "OPTIMIZE FOR UNKNOWN",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Refuses a table hint by name.</summary>
    /// <param name="hint">The hint as written.</param>
    /// <returns>The refusal message.</returns>
    internal static string TableHintRefusal(string hint) =>
        $"Table hint '{hint}' is not supported under the T-SQL profile: the engine takes no row, page or table locks.";

    /// <summary>Refuses a query hint by name.</summary>
    /// <param name="hint">The option as written.</param>
    /// <returns>The refusal message.</returns>
    internal static string QueryHintRefusal(string hint) =>
        $"Query hint '{hint}' is not supported under the T-SQL profile.";

    /// <summary>SQL Server's refusal for an <c>INDEX( … )</c> hint that names an index the table does not have.</summary>
    /// <param name="index">The index name as written.</param>
    /// <param name="table">The table as written.</param>
    /// <returns>The refusal message.</returns>
    internal static string IndexHintRefusal(string index, string table) =>
        $"Index '{index}' on table '{table}' (specified in the FROM clause) does not exist.";

    /// <summary>
    /// Strips every table hint and every <c>OPTION ( … )</c> query hint from a statement, refusing what the engine
    /// cannot honour. Quoted text, bracketed names and nested parentheses are never touched, so a string that spells
    /// <c>NOLOCK</c> and a subquery's own clauses survive.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <param name="tableIndexes">
    /// The declared index names of the table a hint names, or <see langword="null"/> when the table is unknown (then
    /// the <c>INDEX</c> hint is left for the statement itself to resolve).
    /// </param>
    /// <returns>The statement without its hints.</returns>
    internal static string Rewrite(string sql, Func<string, IReadOnlyList<string>?> tableIndexes)
    {
        if (!StatementMayCarryHints(sql))
        {
            return sql;
        }

        sql = StripQueryHints(sql);
        return StripTableHints(sql, tableIndexes);
    }

    /// <summary>Whether the statement is one SQL Server allows hints on (a data statement, not DDL).</summary>
    private static bool StatementMayCarryHints(string sql)
    {
        int at = SkipWhitespace(sql, 0);
        foreach (string verb in new[] { "SELECT", "UPDATE", "DELETE", "INSERT", "MERGE", "WITH" })
        {
            if (IsKeywordAt(sql, at, verb))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Validates and removes a trailing <c>OPTION ( … )</c> query-hint clause.</summary>
    private static string StripQueryHints(string sql)
    {
        if (sql.IndexOf("OPTION", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return sql;
        }

        var builder = new StringBuilder(sql.Length);
        for (int i = 0; i < sql.Length;)
        {
            if (TrySkipQuoted(sql, i, out int next))
            {
                builder.Append(sql, i, next - i);
                i = next;
                continue;
            }

            if (IsKeywordAt(sql, i, "OPTION"))
            {
                int open = SkipWhitespace(sql, i + "OPTION".Length);
                if (open < sql.Length && sql[open] == '(' && FindMatchingParen(sql, open) is int close and > 0)
                {
                    ValidateQueryHints(sql[(open + 1)..close]);

                    // The clause and the whitespace before it are dropped: a hint never changes a result row.
                    TrimTrailingWhitespace(builder);
                    i = SkipWhitespace(sql, close + 1);
                    continue;
                }
            }

            builder.Append(sql[i]);
            i++;
        }

        return builder.ToString();
    }

    /// <summary>Validates the comma-separated options inside <c>OPTION ( … )</c>.</summary>
    /// <param name="options">The text between the parentheses.</param>
    private static void ValidateQueryHints(string options)
    {
        foreach (string item in SqlInPredicate.SplitTopLevelComma(options))
        {
            string option = CollapseWhitespace(item).ToUpperInvariant();
            if (option.Length == 0 || NoOpQueryHints.Contains(option))
            {
                continue;
            }

            if (option.StartsWith("MAXDOP ", StringComparison.Ordinal) && int.TryParse(option["MAXDOP ".Length..], out _))
            {
                continue;
            }

            if (option.StartsWith("OPTIMIZE FOR (", StringComparison.Ordinal) && option.EndsWith(')'))
            {
                continue;
            }

            throw new InvalidOperationException(QueryHintRefusal(FirstWord(option)));
        }
    }

    /// <summary>Validates and removes <c>WITH ( … )</c> and the legacy <c>FROM t (NOLOCK)</c> table hints.</summary>
    private static string StripTableHints(string sql, Func<string, IReadOnlyList<string>?> tableIndexes)
    {
        var builder = new StringBuilder(sql.Length);
        for (int i = 0; i < sql.Length;)
        {
            if (TrySkipQuoted(sql, i, out int next))
            {
                builder.Append(sql, i, next - i);
                i = next;
                continue;
            }

            if (IsKeywordAt(sql, i, "WITH"))
            {
                int open = SkipWhitespace(sql, i + "WITH".Length);
                if (open < sql.Length && sql[open] == '(' && FindMatchingParen(sql, open) is int close and > 0)
                {
                    ValidateTableHints(PrecedingToken(builder), sql[(open + 1)..close], tableIndexes);
                    TrimTrailingWhitespace(builder);
                    i = SkipWhitespace(sql, close + 1);
                    if (i < sql.Length)
                    {
                        builder.Append(' ');
                    }

                    continue;
                }
            }

            if (sql[i] == '(' && FindMatchingParen(sql, i) is int legacyClose and > 0
                && PrecedesLegacyHint(builder)
                && IsHintWordList(sql[(i + 1)..legacyClose]))
            {
                // The legacy form: `FROM t (NOLOCK)` — a hint list right after a table reference.
                ValidateTableHints(PrecedingToken(builder), sql[(i + 1)..legacyClose], tableIndexes);
                TrimTrailingWhitespace(builder);
                i = SkipWhitespace(sql, legacyClose + 1);
                if (i < sql.Length)
                {
                    builder.Append(' ');
                }

                continue;
            }

            builder.Append(sql[i]);
            i++;
        }

        return builder.ToString();
    }

    /// <summary>Validates one hint list against the allow-list, the refusal list and the table's indexes.</summary>
    private static void ValidateTableHints(string table, string list, Func<string, IReadOnlyList<string>?> tableIndexes)
    {
        foreach (string item in SqlInPredicate.SplitTopLevelComma(list))
        {
            string hint = FirstWord(item);
            if (hint.Length == 0)
            {
                continue;
            }

            if (RefusedTableHints.Contains(hint))
            {
                throw new InvalidOperationException(TableHintRefusal(hint));
            }

            if (NoOpTableHints.Contains(hint))
            {
                continue;
            }

            if (hint.Equals("INDEX", StringComparison.OrdinalIgnoreCase))
            {
                ValidateIndexHint(table, item, tableIndexes);
                continue;
            }

            throw new InvalidOperationException(TableHintRefusal(hint));
        }
    }

    /// <summary>
    /// Checks every index a <c>WITH (INDEX( … ))</c> hint names against the table's declared indexes; the hint is
    /// advisory once it is known to name real indexes.
    /// </summary>
    private static void ValidateIndexHint(string table, string item, Func<string, IReadOnlyList<string>?> tableIndexes)
    {
        var declared = tableIndexes(table);
        if (declared is null)
        {
            return; // unknown table (or a column alias): the statement itself reports the missing object
        }

        string names = item["INDEX".Length..].Trim().TrimStart('=').Trim();
        if (names.StartsWith('(') && names.EndsWith(')'))
        {
            names = names[1..^1];
        }

        foreach (string name in names.Split(','))
        {
            string index = SqlIdentifierScanner.IdentifierText(name.Trim()).Trim('\'');
            if (index.Length == 0 || int.TryParse(index, out _))
            {
                continue; // INDEX(0) is the heap
            }

            if (!declared.Any(known => known.Equals(index, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(IndexHintRefusal(index, table));
            }
        }
    }

    /// <summary>Skips a quoted literal or a quoted/bracketed name at <paramref name="index"/>; false when none starts there.</summary>
    private static bool TrySkipQuoted(string sql, int index, out int next)
    {
        next = index;
        char c = sql[index];
        if (c is '\'' or '"' or '`')
        {
            int close = SqlLiteralScanner.FindClosingQuote(sql.AsSpan(), index, out _);
            if (close < 0)
            {
                next = sql.Length;
                return true;
            }

            next = close + 1;
            return true;
        }

        if (c == '[')
        {
            int close = sql.IndexOf(']', index + 1);
            next = close < 0 ? sql.Length : close + 1;
            return true;
        }

        return false;
    }

    /// <summary>The closing parenthesis that matches <paramref name="open"/>, honouring literals and nesting.</summary>
    private static int FindMatchingParen(string sql, int open)
    {
        int depth = 0;
        for (int i = open; i < sql.Length;)
        {
            if (TrySkipQuoted(sql, i, out int next))
            {
                if (next <= i)
                {
                    return -1;
                }

                i = next;
                continue;
            }

            if (sql[i] == '(')
            {
                depth++;
            }
            else if (sql[i] == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }

            i++;
        }

        return -1;
    }

    /// <summary>The identifier token that ends the built output — the table a hint is attached to.</summary>
    private static string PrecedingToken(StringBuilder builder)
    {
        int end = builder.Length;
        while (end > 0 && char.IsWhiteSpace(builder[end - 1]))
        {
            end--;
        }

        int start = end;
        while (start > 0 && IsNameChar(builder[start - 1]))
        {
            start--;
        }

        return builder.ToString(start, end - start);
    }

    private static bool EndsWithIdentifier(StringBuilder builder)
    {
        int end = builder.Length;
        while (end > 0 && char.IsWhiteSpace(builder[end - 1]))
        {
            end--;
        }

        return end > 0 && IsNameChar(builder[end - 1]);
    }

    /// <summary>
    /// Whether the built output ends in a table reference, so a parenthesised hint-word list is the legacy hint form:
    /// an identifier that is not an operator word (<c>IN</c>, <c>EXISTS</c>, <c>VALUES</c> …), so a column that happens
    /// to be called <c>NOLOCK</c> in an <c>IN ( … )</c> list is never mistaken for a hint.
    /// </summary>
    private static bool PrecedesLegacyHint(StringBuilder builder)
    {
        if (!EndsWithIdentifier(builder))
        {
            return false;
        }

        string token = PrecedingToken(builder);
        return token.Length == 0 || !OperatorWords.Contains(token);
    }

    private static readonly FrozenSet<string> OperatorWords = new[]
    {
        "IN", "EXISTS", "VALUES", "AND", "OR", "NOT", "ON", "USING", "BETWEEN", "LIKE", "SELECT", "WHEN", "THEN",
        "ELSE", "CASE", "FROM", "JOIN", "WHERE", "SET", "AS", "INTO", "RETURNING",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static bool IsNameChar(char c) =>
        char.IsLetterOrDigit(c) || c is '_' or '$' or ']' or '[' or '"' or '`' or '.';

    /// <summary>
    /// Whether a parenthesis holds nothing but table-hint words — the legacy <c>t (NOLOCK)</c> form. A subquery, a
    /// value list or a function call never passes, so nothing else is stripped.
    /// </summary>
    private static bool IsHintWordList(string content)
    {
        bool any = false;
        foreach (string item in SqlInPredicate.SplitTopLevelComma(content))
        {
            string word = FirstWord(item);
            if (word.Length == 0)
            {
                return false;
            }

            if (!NoOpTableHints.Contains(word) && !RefusedTableHints.Contains(word))
            {
                return false;
            }

            any = true;
        }

        return any;
    }

    /// <summary>The first word of a hint item (up to whitespace, <c>(</c> or <c>=</c>).</summary>
    private static string FirstWord(string text)
    {
        string trimmed = text.TrimStart();
        int end = 0;
        while (end < trimmed.Length && !char.IsWhiteSpace(trimmed[end]) && trimmed[end] is not ('(' or '='))
        {
            end++;
        }

        return trimmed[..end];
    }

    private static string CollapseWhitespace(string text)
    {
        var builder = new StringBuilder(text.Length);
        bool space = false;
        foreach (char c in text.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                space = true;
                continue;
            }

            if (space && builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(c);
            space = false;
        }

        return builder.ToString();
    }

    private static void TrimTrailingWhitespace(StringBuilder builder)
    {
        while (builder.Length > 0 && char.IsWhiteSpace(builder[^1]))
        {
            builder.Length--;
        }
    }

    private static int SkipWhitespace(string sql, int index)
    {
        while (index < sql.Length && char.IsWhiteSpace(sql[index]))
        {
            index++;
        }

        return index;
    }

    /// <summary>Whether <paramref name="keyword"/> stands at <paramref name="index"/> as a whole word.</summary>
    private static bool IsKeywordAt(string sql, int index, string keyword) =>
        index + keyword.Length <= sql.Length
        && sql.AsSpan(index, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase)
        && (index == 0 || !IsWordChar(sql[index - 1]))
        && (index + keyword.Length == sql.Length || !IsWordChar(sql[index + keyword.Length]));

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';
}
