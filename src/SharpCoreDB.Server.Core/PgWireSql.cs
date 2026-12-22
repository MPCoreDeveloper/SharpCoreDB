// <copyright file="PgWireSql.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core;

using System.Text;

/// <summary>A token of a statement as <see cref="PgWireSql"/> reads it.</summary>
internal enum PgTokenKind
{
    /// <summary>An unquoted word: a keyword or a name.</summary>
    Word,

    /// <summary>A double-quoted name.</summary>
    QuotedName,

    /// <summary>A string literal, single- or dollar-quoted.</summary>
    Text,

    /// <summary>A number.</summary>
    Number,

    /// <summary>One character of punctuation or an operator.</summary>
    Symbol,

    /// <summary>Whitespace or a comment.</summary>
    Blank,
}

/// <summary>A token: its kind and where it lies in the statement.</summary>
/// <param name="Kind">The token's kind.</param>
/// <param name="Start">Its first character.</param>
/// <param name="Length">Its length.</param>
internal readonly record struct PgToken(PgTokenKind Kind, int Start, int Length)
{
    /// <summary>The token's text in <paramref name="sql"/>.</summary>
    public string Text(string sql) => sql.Substring(Start, Length);

    /// <summary>Whether the token is the unquoted word <paramref name="word"/>, case ignored.</summary>
    public bool Is(string sql, string word) =>
        Kind == PgTokenKind.Word && Length == word.Length && string.Compare(sql, Start, word, 0, Length, StringComparison.OrdinalIgnoreCase) == 0;
}

/// <summary>
/// What the PostgreSQL wire endpoint reads in a statement before the engine runs it, as PostgreSQL's own lexer would
/// split it: string literals (<c>'…'</c>, <c>E'…'</c>, <c>$tag$…$tag$</c>), quoted names and comments are kept whole,
/// so a keyword inside one is never taken for SQL.
/// <para>
/// It rewrites the two forms a PostgreSQL client writes that name nothing the engine has: the <c>public</c> schema
/// qualifier (<c>"public"."orders"</c>, which DB Deck, pgAdmin and DBeaver write for every table they browse or edit;
/// the engine's tables all live in <c>public</c>, which the catalog reports), and the row-locking clauses
/// (<c>FOR UPDATE</c>, <c>FOR SHARE</c> …), which the engine read as part of the WHERE clause and so returned no
/// rows. A statement that locks rows is run as a write instead, which takes the database's single transaction gate:
/// a stronger lock than PostgreSQL's row lock, never a weaker one.
/// </para>
/// </summary>
internal static class PgWireSql
{
    /// <summary>The statement's tokens, blanks and comments included.</summary>
    /// <param name="sql">The statement.</param>
    /// <returns>Its tokens in order.</returns>
    public static List<PgToken> Tokenize(string sql)
    {
        var tokens = new List<PgToken>();
        var i = 0;
        while (i < sql.Length)
        {
            var start = i;
            var c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                while (i < sql.Length && char.IsWhiteSpace(sql[i]))
                {
                    i++;
                }

                tokens.Add(new PgToken(PgTokenKind.Blank, start, i - start));
                continue;
            }

            if (c == '-' && Next(sql, i) == '-')
            {
                i = sql.IndexOf('\n', i) is var end and >= 0 ? end : sql.Length;
                tokens.Add(new PgToken(PgTokenKind.Blank, start, i - start));
                continue;
            }

            if (c == '/' && Next(sql, i) == '*')
            {
                i = SkipBlockComment(sql, i);
                tokens.Add(new PgToken(PgTokenKind.Blank, start, i - start));
                continue;
            }

            if (c == '\'' || ((c is 'E' or 'e') && Next(sql, i) == '\'' && !EndsName(tokens)))
            {
                var escapes = c != '\'';
                i = SkipText(sql, escapes ? i + 1 : i, escapes);
                tokens.Add(new PgToken(PgTokenKind.Text, start, i - start));
                continue;
            }

            if (c == '"')
            {
                i = SkipQuotedName(sql, i);
                tokens.Add(new PgToken(PgTokenKind.QuotedName, start, i - start));
                continue;
            }

            if (c == '$' && DollarTag(sql, i) is { } tag)
            {
                var close = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                i = close < 0 ? sql.Length : close + tag.Length;
                tokens.Add(new PgToken(PgTokenKind.Text, start, i - start));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$'))
                {
                    i++;
                }

                tokens.Add(new PgToken(PgTokenKind.Word, start, i - start));
                continue;
            }

            if (char.IsAsciiDigit(c))
            {
                while (i < sql.Length && (char.IsAsciiDigit(sql[i]) || sql[i] == '.'))
                {
                    i++;
                }

                tokens.Add(new PgToken(PgTokenKind.Number, start, i - start));
                continue;
            }

            tokens.Add(new PgToken(PgTokenKind.Symbol, start, 1));
            i++;
        }

        return tokens;
    }

    /// <summary>The statement's tokens without blanks and comments.</summary>
    /// <param name="sql">The statement.</param>
    /// <returns>The tokens that carry meaning.</returns>
    public static List<PgToken> Significant(string sql) => [.. Tokenize(sql).Where(static t => t.Kind != PgTokenKind.Blank)];

    /// <summary>
    /// Rewrites a statement for the engine: the <c>public</c> qualifier dropped from the names it qualifies, and the
    /// row-locking clauses removed.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="locksRows">Whether the statement had a locking clause, so it must run as a write.</param>
    /// <returns>The statement as the engine reads it; the same instance when nothing changed.</returns>
    public static string Rewrite(string sql, out bool locksRows)
    {
        locksRows = false;
        if (!sql.Contains("public", StringComparison.OrdinalIgnoreCase) && !sql.Contains("FOR", StringComparison.OrdinalIgnoreCase))
        {
            return sql;
        }

        var tokens = Tokenize(sql);
        var drop = new List<(int Start, int End)>();
        var meaning = tokens.Select((t, i) => (Token: t, Index: i)).Where(static t => t.Token.Kind != PgTokenKind.Blank).ToList();
        for (var m = 0; m < meaning.Count; m++)
        {
            var token = meaning[m].Token;

            // public.<name>: not when a name comes before it (db.public.t names a database the server does not have).
            if (IsPublic(sql, token) && m + 2 < meaning.Count && IsDot(sql, meaning[m + 1].Token) && IsName(meaning[m + 2].Token)
                && Adjacent(token, meaning[m + 1].Token) && Adjacent(meaning[m + 1].Token, meaning[m + 2].Token)
                && (m == 0 || !IsDot(sql, meaning[m - 1].Token)))
            {
                drop.Add((token.Start, meaning[m + 1].Token.Start + 1));
                m++;
                continue;
            }

            if (token.Is(sql, "FOR") && LockingClauseEnd(sql, meaning, m) is { } end)
            {
                // The clause and the blank before it.
                var from = meaning[m].Index > 0 && tokens[meaning[m].Index - 1].Kind == PgTokenKind.Blank
                    ? tokens[meaning[m].Index - 1].Start
                    : token.Start;
                var last = meaning[end].Token;
                drop.Add((from, last.Start + last.Length));
                locksRows = true;
                m = end;
            }
        }

        if (drop.Count == 0)
        {
            return sql;
        }

        var result = new StringBuilder(sql.Length);
        var copied = 0;
        foreach (var (start, end) in drop)
        {
            result.Append(sql, copied, start - copied);
            copied = end;
        }

        return result.Append(sql, copied, sql.Length - copied).ToString();
    }

    /// <summary>
    /// The command a read-only transaction refuses, as PostgreSQL names it in its error (<c>INSERT</c>,
    /// <c>CREATE TABLE</c>, <c>SELECT FOR UPDATE</c> …), or <see langword="null"/> for a statement that only reads.
    /// </summary>
    /// <param name="sql">One statement, as the client sent it.</param>
    /// <returns>The refused command, or <see langword="null"/>.</returns>
    public static string? WriteCommand(string sql)
    {
        var tokens = Significant(sql);
        if (tokens.Count == 0)
        {
            return null;
        }

        var first = tokens[0].Kind == PgTokenKind.Word ? tokens[0].Text(sql).ToUpperInvariant() : string.Empty;
        switch (first)
        {
            case "SELECT":
            case "WITH":
            case "VALUES":
            case "TABLE":
                if (first == "WITH" && TopLevelWord(sql, tokens, "INSERT", "UPDATE", "DELETE", "MERGE") is { } modifying)
                {
                    return modifying;
                }

                if (first == "SELECT" && TopLevelWord(sql, tokens, "INTO") is not null)
                {
                    return "SELECT INTO";
                }

                _ = Rewrite(sql, out var locks);
                return locks ? $"{first} FOR UPDATE" : null;

            case "EXPLAIN":
                // EXPLAIN ANALYZE runs its statement; plain EXPLAIN reads nothing.
                return tokens.Skip(1).Take(2).Any(t => t.Is(sql, "ANALYZE") || t.Is(sql, "ANALYSE"))
                    ? WriteCommand(sql[ExplainedStart(sql, tokens)..])
                    : null;

            case "SHOW":
            case "SET":
            case "RESET":
            case "DISCARD":
            case "BEGIN":
            case "START":
            case "COMMIT":
            case "END":
            case "ROLLBACK":
            case "ABORT":
            case "SAVEPOINT":
            case "RELEASE":
            case "FETCH":
            case "MOVE":
            case "CLOSE":
            case "DECLARE":
            case "LISTEN":
            case "UNLISTEN":
                return null;

            case "PRAGMA":
                // A pragma that sets something (`PRAGMA foreign_keys = OFF`) changes the database; one that reads does not.
                return tokens.Any(t => t.Kind == PgTokenKind.Symbol && sql[t.Start] == '=') ? "PRAGMA" : null;

            default:
                return first.Length == 0
                    ? "statement"
                    : tokens.Count > 1 && tokens[1].Kind == PgTokenKind.Word && first is "CREATE" or "DROP" or "ALTER" or "TRUNCATE"
                        ? $"{first} {tokens[1].Text(sql).ToUpperInvariant()}"
                        : first;
        }
    }

    /// <summary>Whether an INSERT, UPDATE or DELETE returns rows (<c>RETURNING</c>).</summary>
    /// <param name="sql">One statement.</param>
    /// <returns><c>true</c> for a write with a top-level RETURNING clause.</returns>
    public static bool ReturnsRows(string sql)
    {
        if (!sql.Contains("RETURNING", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var tokens = Significant(sql);
        return tokens.Count > 0
            && (tokens[0].Is(sql, "INSERT") || tokens[0].Is(sql, "UPDATE") || tokens[0].Is(sql, "DELETE"))
            && TopLevelWord(sql, tokens, "RETURNING") is not null;
    }

    /// <summary>Where the statement an EXPLAIN explains starts, after <c>EXPLAIN</c> and its options.</summary>
    /// <param name="sql">The EXPLAIN statement.</param>
    /// <param name="tokens">Its significant tokens.</param>
    /// <returns>The index of the explained statement's first character.</returns>
    public static int ExplainedStart(string sql, List<PgToken> tokens)
    {
        var i = 1;
        if (i < tokens.Count && tokens[i].Kind == PgTokenKind.Symbol && sql[tokens[i].Start] == '(')
        {
            var depth = 0;
            for (; i < tokens.Count; i++)
            {
                if (tokens[i].Kind != PgTokenKind.Symbol)
                {
                    continue;
                }

                depth += sql[tokens[i].Start] switch { '(' => 1, ')' => -1, _ => 0 };
                if (depth == 0)
                {
                    i++;
                    break;
                }
            }
        }
        else
        {
            while (i < tokens.Count && (tokens[i].Is(sql, "ANALYZE") || tokens[i].Is(sql, "ANALYSE") || tokens[i].Is(sql, "VERBOSE")))
            {
                i++;
            }
        }

        return i < tokens.Count ? tokens[i].Start : sql.Length;
    }

    /// <summary>The first of <paramref name="words"/> found outside parentheses, upper-cased; <see langword="null"/> when none is.</summary>
    private static string? TopLevelWord(string sql, List<PgToken> tokens, params string[] words)
    {
        var depth = 0;
        foreach (var token in tokens)
        {
            if (token.Kind == PgTokenKind.Symbol)
            {
                depth += sql[token.Start] switch { '(' => 1, ')' => -1, _ => 0 };
                continue;
            }

            // WITH's data-modifying statements sit inside the CTE's parentheses, one level down.
            if (depth <= 1 && words.FirstOrDefault(w => token.Is(sql, w)) is { } word && (depth == 0 || word is "INSERT" or "UPDATE" or "DELETE" or "MERGE"))
            {
                return word;
            }
        }

        return null;
    }

    /// <summary>
    /// The last token of the locking clause starting at <paramref name="m"/>, or <see langword="null"/> when FOR starts
    /// none: <c>FOR {UPDATE | NO KEY UPDATE | SHARE | KEY SHARE} [OF name [, …]] [NOWAIT | SKIP LOCKED]</c>, repeated.
    /// </summary>
    private static int? LockingClauseEnd(string sql, List<(PgToken Token, int Index)> meaning, int m)
    {
        int? end = null;
        var i = m;
        while (i < meaning.Count && meaning[i].Token.Is(sql, "FOR"))
        {
            var j = i + 1;
            if (Word(j, "UPDATE") || Word(j, "SHARE"))
            {
                j += 1;
            }
            else if (Word(j, "NO") && Word(j + 1, "KEY") && Word(j + 2, "UPDATE"))
            {
                j += 3;
            }
            else if (Word(j, "KEY") && Word(j + 1, "SHARE"))
            {
                j += 2;
            }
            else
            {
                break;
            }

            if (Word(j, "OF"))
            {
                j++;
                while (j < meaning.Count && IsName(meaning[j].Token))
                {
                    j++;
                    if (j < meaning.Count && IsDot(sql, meaning[j].Token) && j + 1 < meaning.Count && IsName(meaning[j + 1].Token))
                    {
                        j += 2;
                    }

                    if (j < meaning.Count && meaning[j].Token.Kind == PgTokenKind.Symbol && sql[meaning[j].Token.Start] == ',')
                    {
                        j++;
                        continue;
                    }

                    break;
                }
            }

            if (Word(j, "NOWAIT"))
            {
                j++;
            }
            else if (Word(j, "SKIP") && Word(j + 1, "LOCKED"))
            {
                j += 2;
            }

            end = j - 1;
            i = j;
        }

        // Only at the statement's end, a semicolon aside, or before a closing parenthesis (a subquery's).
        if (end is { } last && last + 1 < meaning.Count)
        {
            var after = meaning[last + 1].Token;
            if (!(after.Kind == PgTokenKind.Symbol && sql[after.Start] is ';' or ')'))
            {
                return null;
            }
        }

        return end;

        bool Word(int at, string word) => at < meaning.Count && meaning[at].Token.Is(sql, word);
    }

    private static bool IsPublic(string sql, PgToken token) =>
        token.Is(sql, "public") || (token.Kind == PgTokenKind.QuotedName && token.Text(sql) == "\"public\"");

    private static bool IsDot(string sql, PgToken token) => token.Kind == PgTokenKind.Symbol && sql[token.Start] == '.';

    private static bool IsName(PgToken token) => token.Kind is PgTokenKind.Word or PgTokenKind.QuotedName;

    private static bool Adjacent(PgToken first, PgToken second) => first.Start + first.Length == second.Start;

    private static bool EndsName(List<PgToken> tokens) =>
        tokens.Count > 0 && tokens[^1].Kind is PgTokenKind.Word or PgTokenKind.QuotedName or PgTokenKind.Number;

    private static char Next(string sql, int i) => i + 1 < sql.Length ? sql[i + 1] : '\0';

    private static int SkipBlockComment(string sql, int i)
    {
        // PostgreSQL's block comments nest.
        var depth = 0;
        while (i < sql.Length)
        {
            if (sql[i] == '/' && Next(sql, i) == '*')
            {
                depth++;
                i += 2;
            }
            else if (sql[i] == '*' && Next(sql, i) == '/')
            {
                depth--;
                i += 2;
                if (depth == 0)
                {
                    return i;
                }
            }
            else
            {
                i++;
            }
        }

        return sql.Length;
    }

    private static int SkipText(string sql, int quote, bool escapes)
    {
        var i = quote + 1;
        while (i < sql.Length)
        {
            if (escapes && sql[i] == '\\')
            {
                i += 2;
                continue;
            }

            if (sql[i] == '\'')
            {
                if (Next(sql, i) == '\'')
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return sql.Length;
    }

    private static int SkipQuotedName(string sql, int quote)
    {
        var i = quote + 1;
        while (i < sql.Length)
        {
            if (sql[i] == '"')
            {
                if (Next(sql, i) == '"')
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return sql.Length;
    }

    /// <summary>The dollar-quote tag starting at <paramref name="i"/> (<c>$$</c> or <c>$name$</c>); <see langword="null"/> for a parameter (<c>$1</c>).</summary>
    private static string? DollarTag(string sql, int i)
    {
        var j = i + 1;
        while (j < sql.Length && (char.IsLetterOrDigit(sql[j]) || sql[j] == '_'))
        {
            j++;
        }

        if (j >= sql.Length || sql[j] != '$' || (j > i + 1 && char.IsAsciiDigit(sql[i + 1])))
        {
            return null;
        }

        return sql[i..(j + 1)];
    }
}
