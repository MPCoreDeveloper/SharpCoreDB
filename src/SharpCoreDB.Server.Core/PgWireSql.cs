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
    private const string UpdateWord = "UPDATE";

    /// <summary>The statements a WITH can carry that write.</summary>
    private static readonly string[] DataModifyingWords = ["INSERT", UpdateWord, "DELETE", "MERGE"];

    /// <summary>The writes that can return rows.</summary>
    private static readonly string[] RowWriteWords = ["INSERT", UpdateWord, "DELETE"];

    /// <summary>The words a row-locking clause is spelled with — the ones a notice quotes upper-cased.</summary>
    private static readonly HashSet<string> LockingWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "FOR", "UPDATE", "NO", "KEY", "SHARE", "OF", "NOWAIT", "SKIP", "LOCKED",
    };

    /// <summary>The outcome of a statement the rewrite changed nothing in.</summary>
    private static readonly PgRewriteOutcome EmptyOutcome = new(false, []);

    /// <summary>
    /// What <see cref="RewriteWithOutcome(string, out PgRewriteOutcome)"/> dropped from a statement: whether it locks rows (it then
    /// runs as a write, on the database's single transaction gate) and the row-locking clauses it carried, one entry
    /// per clause (issue #912).
    /// </summary>
    /// <param name="LocksRows">Whether a locking clause was dropped, so the statement must run as a write.</param>
    /// <param name="LockingClauses">The dropped clauses as a notice quotes them, keywords upper-cased (<c>FOR UPDATE SKIP LOCKED</c>).</param>
    public readonly record struct PgRewriteOutcome(bool LocksRows, IReadOnlyList<string> LockingClauses)
    {
        /// <summary>Gets a value indicating whether at least one row-locking clause was dropped.</summary>
        public bool DroppedLockingClause => LockingClauses.Count > 0;
    }

    /// <summary>Commands a read-only transaction allows: settings, transaction control and cursors.</summary>
    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.Ordinal)
    {
        "SHOW", "SET", "RESET", "DISCARD", "BEGIN", "START", "COMMIT", "END", "ROLLBACK", "ABORT", "SAVEPOINT", "RELEASE",
        "FETCH", "MOVE", "CLOSE", "DECLARE", "LISTEN", "UNLISTEN",
    };

    /// <summary>The statement's tokens, blanks and comments included.</summary>
    /// <param name="sql">The statement.</param>
    /// <returns>Its tokens in order.</returns>
    public static List<PgToken> Tokenize(string sql)
    {
        var tokens = new List<PgToken>();
        var i = 0;
        while (i < sql.Length)
        {
            var (kind, end) = ScanBlank(sql, i) ?? ScanQuoted(sql, i, tokens) ?? ScanPlain(sql, i);
            tokens.Add(new PgToken(kind, i, end - i));
            i = end;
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
        var rewritten = RewriteWithOutcome(sql, out PgRewriteOutcome outcome);
        locksRows = outcome.LocksRows;
        return rewritten;
    }

    /// <summary>
    /// Rewrites a statement for the engine and reports what it dropped: whether a row-locking clause was removed, and
    /// which ones — the material the notice of issue #912 is written from. Named apart from
    /// <see cref="Rewrite(string, out bool)"/> so a caller reading <c>out var</c> says which report it wants.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="outcome">What the rewrite dropped.</param>
    /// <returns>The statement as the engine reads it; the same instance when nothing changed.</returns>
    public static string RewriteWithOutcome(string sql, out PgRewriteOutcome outcome)
    {
        outcome = EmptyOutcome;
        if (!sql.Contains("public", StringComparison.OrdinalIgnoreCase) && !sql.Contains("FOR", StringComparison.OrdinalIgnoreCase))
        {
            return sql;
        }

        var clauses = new List<string>();
        var tokens = Tokenize(sql);
        var drop = new List<(int Start, int End)>();
        var meaning = tokens.Select((t, i) => (Token: t, Index: i)).Where(static t => t.Token.Kind != PgTokenKind.Blank).ToList();
        var m = 0;
        while (m < meaning.Count)
        {
            var token = meaning[m].Token;
            if (IsPublicQualifier(sql, meaning, m))
            {
                drop.Add((token.Start, meaning[m + 1].Token.Start + 1));
                m += 2;
            }
            else if (token.Is(sql, "FOR") && LockingClauseEnd(sql, meaning, m) is { } end)
            {
                // The clause and the blank before it.
                var from = meaning[m].Index > 0 && tokens[meaning[m].Index - 1].Kind == PgTokenKind.Blank
                    ? tokens[meaning[m].Index - 1].Start
                    : token.Start;
                var last = meaning[end].Token;
                drop.Add((from, last.Start + last.Length));
                clauses.Add(LockingClauseText(sql, meaning, m, end));
                m = end + 1;
            }
            else
            {
                m++;
            }
        }

        outcome = new PgRewriteOutcome(clauses.Count > 0, clauses);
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

    /// <summary>Whether a dropped locking clause asked to skip rows another session holds (<c>SKIP LOCKED</c>).</summary>
    /// <param name="outcome">What the rewrite dropped.</param>
    /// <returns><see langword="true"/> when one of the clauses is the <c>SKIP LOCKED</c> form.</returns>
    public static bool IsSkipLocked(PgRewriteOutcome outcome) =>
        outcome.LockingClauses.Any(static clause => clause.Contains("SKIP LOCKED", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The <c>LIMIT</c>/<c>OFFSET</c> a statement carried once it has been taken off its text (issue #917): a literal
    /// count, or the 1-based <c>?</c> placeholder that names it — batch sizes are usually parameters, and a bound
    /// <c>LIMIT $1</c> used to slip past the detach and cut the result before the row locks (the reporter's follow-up).
    /// </summary>
    /// <param name="Limit">The literal row limit, or -1 when there is none or it is a placeholder.</param>
    /// <param name="LimitPlaceholder">The 1-based placeholder number of a bound limit, or 0.</param>
    /// <param name="Offset">The literal offset.</param>
    /// <param name="OffsetPlaceholder">The 1-based placeholder number of a bound offset, or 0.</param>
    internal readonly record struct PgLimitOffset(int Limit, int LimitPlaceholder, int Offset, int OffsetPlaceholder)
    {
        /// <summary>Neither a limit nor an offset.</summary>
        public static PgLimitOffset None => new(-1, 0, 0, 0);

        /// <summary>
        /// Reads the limit and offset with the portal's bound parameters: a placeholder takes the number it was bound
        /// to. Answers <see langword="false"/> when a placeholder has no integer bound to it.
        /// </summary>
        /// <param name="parameters">The portal's bound parameters, keyed by the placeholder's number less one.</param>
        /// <param name="limit">The row limit, or -1.</param>
        /// <param name="offset">The offset.</param>
        /// <returns><see langword="true"/> when both numbers are known.</returns>
        public bool TryResolve(IReadOnlyDictionary<string, object?>? parameters, out int limit, out int offset)
        {
            limit = Limit;
            offset = Offset;
            return (LimitPlaceholder == 0 || TryBound(parameters, LimitPlaceholder, out limit)) &&
                   (OffsetPlaceholder == 0 || TryBound(parameters, OffsetPlaceholder, out offset));
        }

        private static bool TryBound(IReadOnlyDictionary<string, object?>? parameters, int placeholder, out int value)
        {
            value = 0;
            if (parameters is null ||
                !parameters.TryGetValue((placeholder - 1).ToString(System.Globalization.CultureInfo.InvariantCulture), out var bound) ||
                bound is null)
            {
                return false;
            }

            switch (bound)
            {
                case int i:
                    value = i;
                    return true;
                case long l when l is >= int.MinValue and <= int.MaxValue:
                    value = (int)l;
                    return true;
                case short s:
                    value = s;
                    return true;
                case byte b:
                    value = b;
                    return true;
                case string text:
                    return int.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out value);
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// Takes a statement's top-level <c>LIMIT</c> / <c>OFFSET</c> off it (issue #917, the reporter's finding 2): a
    /// locking clause with <c>SKIP LOCKED</c> has to be applied while the rows are scanned, before the LIMIT cuts the
    /// result — applying it afterwards answered no row where PostgreSQL answers the next unlocked ones. Only the plain
    /// <c>LIMIT count|ALL|?</c> and <c>OFFSET count|?</c> tails are taken off; anything else in the tail leaves the
    /// statement as it is.
    /// </summary>
    /// <param name="sql">The statement (the rewritten one, without its locking clause).</param>
    /// <param name="withoutLimit">The statement without the LIMIT/OFFSET clause.</param>
    /// <param name="limitOffset">The numbers that were taken off: literals or placeholder numbers.</param>
    /// <returns><see langword="true"/> when a LIMIT/OFFSET tail was taken off.</returns>
    public static bool TryDetachLimitOffset(string sql, out string withoutLimit, out PgLimitOffset limitOffset)
    {
        withoutLimit = sql;
        limitOffset = PgLimitOffset.None;
        if (!sql.Contains("LIMIT", StringComparison.OrdinalIgnoreCase) && !sql.Contains("OFFSET", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var tokens = Tokenize(sql);
        var meaning = tokens.Where(static t => t.Kind != PgTokenKind.Blank).ToList();
        var placeholders = PlaceholderNumbers(sql, meaning);
        var depth = 0;
        var clauseStart = -1;
        for (var m = 0; m < meaning.Count; m++)
        {
            var token = meaning[m];
            if (token.Kind == PgTokenKind.Symbol)
            {
                depth += Depth(sql, token);
                continue;
            }

            if (depth != 0 || clauseStart >= 0)
            {
                continue;
            }

            if (token.Is(sql, "LIMIT") || token.Is(sql, "OFFSET"))
            {
                clauseStart = m;
            }
        }

        if (clauseStart < 0)
        {
            return false;
        }

        // Read the tail: LIMIT {count | ALL | ?} and OFFSET {count | ?}, in either order, nothing else.
        var limit = -1;
        var limitPlaceholder = 0;
        var offset = 0;
        var offsetPlaceholder = 0;
        var sawLimit = false;
        var sawOffset = false;
        for (var m = clauseStart; m < meaning.Count; m++)
        {
            var token = meaning[m];
            if (token.Is(sql, "LIMIT") && !sawLimit)
            {
                sawLimit = true;
                if (!TryReadLimitTail(sql, meaning, placeholders, ref m, allowAll: true, out var count, out var countPlaceholder))
                {
                    return false;
                }

                limit = count;
                limitPlaceholder = countPlaceholder;
            }
            else if (token.Is(sql, "OFFSET") && !sawOffset)
            {
                sawOffset = true;
                if (!TryReadLimitTail(sql, meaning, placeholders, ref m, allowAll: false, out var start, out var startPlaceholder))
                {
                    return false;
                }

                offset = start;
                offsetPlaceholder = startPlaceholder;
            }
            else if (token.Kind == PgTokenKind.Symbol && sql[token.Start] == ';' && m == meaning.Count - 1)
            {
                break;
            }
            else
            {
                return false;   // something else in the tail: leave the statement alone
            }
        }

        var first = meaning[clauseStart];
        var cut = first.Start;
        while (cut > 0 && char.IsWhiteSpace(sql[cut - 1]))
        {
            cut--;
        }

        var terminated = sql.TrimEnd().EndsWith(';');
        withoutLimit = sql[..cut].TrimEnd() + (terminated ? ";" : string.Empty);
        limitOffset = new PgLimitOffset(limit, limitPlaceholder, offset, offsetPlaceholder);
        return true;
    }

    /// <summary>
    /// The 1-based number of the <c>?</c> placeholder each token is, or 0 for a token that is not one (issue #917: a
    /// bound <c>LIMIT $1</c> reaches the endpoint as <c>LIMIT ?</c>, and its value is the portal's parameter of that
    /// number).
    /// </summary>
    private static int[] PlaceholderNumbers(string sql, List<PgToken> meaning)
    {
        var numbers = new int[meaning.Count];
        var next = 1;
        for (var m = 0; m < meaning.Count; m++)
        {
            var token = meaning[m];
            if (token.Kind == PgTokenKind.Symbol && sql[token.Start] == '?')
            {
                numbers[m] = next++;
            }
        }

        return numbers;
    }

    /// <summary>
    /// The character offsets of a statement's <c>?</c> placeholders, in the order the engine binds them — each one's key
    /// in the portal's parameter dictionary is its index here, as text ('0', '1' …) (issue #917): the endpoint hands a
    /// statement to the engine with its <c>$n</c> markers translated to <c>?</c>, so a subquery it runs on its own
    /// takes the parameters of just its own placeholders.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <returns>The offsets of the placeholders, in text order.</returns>
    public static List<int> PlaceholderOffsets(string sql)
        => [.. Significant(sql).Where(t => t.Kind == PgTokenKind.Symbol && sql[t.Start] == '?').Select(t => t.Start)];

    /// <summary>
    /// Reads the count after <c>LIMIT</c> / <c>OFFSET</c>: a number, <c>ALL</c> for a limit, a <c>?</c> placeholder, or
    /// a <c>CAST(? AS bigint)</c> around one.
    /// </summary>
    private static bool TryReadLimitTail(
        string sql,
        List<PgToken> meaning,
        int[] placeholders,
        ref int m,
        bool allowAll,
        out int value,
        out int placeholder)
    {
        value = -1;
        placeholder = 0;
        if (m + 1 >= meaning.Count)
        {
            return false;
        }

        var next = meaning[m + 1];
        if (allowAll && next.Is(sql, "ALL"))
        {
            m++;
            return true;
        }

        if (next.Kind == PgTokenKind.Number &&
            int.TryParse(next.Text(sql), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            m++;
            value = number;
            return true;
        }

        if (placeholders[m + 1] > 0)
        {
            placeholder = placeholders[m + 1];
            m++;
            return true;
        }

        // CAST(? AS bigint): the cast rewrite around a bound limit.
        if (next.Is(sql, "CAST") && m + 3 < meaning.Count &&
            IsSymbol(sql, meaning[m + 2], '(') && placeholders[m + 3] > 0)
        {
            for (var close = m + 4; close < meaning.Count; close++)
            {
                if (IsSymbol(sql, meaning[close], ')'))
                {
                    placeholder = placeholders[m + 3];
                    m = close;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Applies the <paramref name="limit"/> / <paramref name="offset"/> a statement carried to the rows, after the row
    /// locks decided which rows the statement returns (issue #917).
    /// </summary>
    /// <param name="rows">The rows the statement produced, lock-filtered.</param>
    /// <param name="limit">The row limit, or -1 for no limit.</param>
    /// <param name="offset">The offset.</param>
    /// <returns>The rows the LIMIT/OFFSET selects.</returns>
    public static List<Dictionary<string, object>> Slice(
        List<Dictionary<string, object>> rows, int limit, int offset)
    {
        if (offset <= 0 && (limit < 0 || limit >= rows.Count))
        {
            return rows;
        }

        var start = Math.Min(Math.Max(offset, 0), rows.Count);
        var count = limit < 0 ? rows.Count - start : Math.Min(limit, rows.Count - start);
        return rows.GetRange(start, count);
    }

    /// <summary>
    /// The notice a client gets when a row-locking clause was dropped (issue #912): what happened, not what was asked
    /// for. It names the clauses the statement carried — upper-cased keywords, the table of an <c>OF</c> list as the
    /// client wrote it — and never says that rows were skipped, because none were.
    /// </summary>
    /// <param name="outcome">What the rewrite dropped.</param>
    /// <returns>The notice text, or <see langword="null"/> when no locking clause was dropped.</returns>
    public static string? LockingNoticeText(PgRewriteOutcome outcome)
    {
        if (!outcome.DroppedLockingClause)
        {
            return null;
        }

        // One message for the statement: a clause that appears twice (`FOR UPDATE` in a subquery and at the end) is
        // named once.
        var clauses = string.Join(", ", outcome.LockingClauses.Distinct(StringComparer.OrdinalIgnoreCase));
        var text = $"{clauses} is not supported; the statement runs as a write and takes the database write lock, so statements serialize.";
        if (outcome.LockingClauses.Any(static clause => clause.Contains("NOWAIT", StringComparison.OrdinalIgnoreCase)))
        {
            // A client that wrote NOWAIT asked for an error instead of a wait; the statement can wait on the gate.
            text += " NOWAIT is dropped with it: the statement may wait for the lock instead of failing with SQLSTATE 55P03.";
        }

        return text;
    }

    /// <summary>
    /// One row-locking clause as a notice quotes it: from its <c>FOR</c> to its last token, single-spaced, keywords
    /// upper-cased and names left as written.
    /// </summary>
    private static string LockingClauseText(string sql, List<(PgToken Token, int Index)> meaning, int from, int to)
    {
        var text = new StringBuilder();
        for (int i = from; i <= to; i++)
        {
            var token = meaning[i].Token;
            if (text.Length > 0)
            {
                text.Append(' ');
            }

            var word = token.Text(sql);
            text.Append(token.Kind == PgTokenKind.Word && LockingWords.Contains(word) ? word.ToUpperInvariant() : word);
        }

        return text.ToString();
    }

    /// <summary>
    /// Whether <paramref name="sql"/> is a schema-definition statement. On the multi-writer (MVCC) store these run
    /// exclusively with no open transaction or snapshot (DDL is exclusive), so a single extended-protocol statement
    /// outside an explicit transaction must not open an implicit MVCC transaction before it runs.
    /// </summary>
    /// <param name="sql">One statement, as the client sent it.</param>
    /// <returns><see langword="true"/> for a top-level CREATE, DROP, ALTER or TRUNCATE statement.</returns>
    public static bool IsExclusiveSchemaStatement(string sql)
    {
        var tokens = Significant(sql);
        return tokens.Count > 0 && tokens[0].Kind == PgTokenKind.Word &&
               (tokens[0].Is(sql, "CREATE") || tokens[0].Is(sql, "DROP") ||
                tokens[0].Is(sql, "ALTER") || tokens[0].Is(sql, "TRUNCATE"));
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
        if (first is "SELECT" or "WITH" or "VALUES" or "TABLE")
        {
            return QueryWriteCommand(sql, tokens, first);
        }

        if (first == "EXPLAIN")
        {
            // EXPLAIN ANALYZE runs its statement; plain EXPLAIN reads nothing.
            return tokens.Skip(1).Take(2).Any(t => t.Is(sql, "ANALYZE") || t.Is(sql, "ANALYSE"))
                ? WriteCommand(sql[ExplainedStart(sql, tokens)..])
                : null;
        }

        if (first == "PRAGMA")
        {
            // A pragma that sets something (`PRAGMA foreign_keys = OFF`) changes the database; one that reads does not.
            return tokens.Exists(t => IsSymbol(sql, t, '=')) ? "PRAGMA" : null;
        }

        return ReadOnlyCommands.Contains(first) ? null : NamedCommand(sql, tokens, first);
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
        if (tokens.Count == 0 || TopLevelWord(sql, tokens, "RETURNING") is null)
        {
            return false;
        }

        // Issue #917: a WITH that writes returns its rows like any other write —
        // `WITH due AS (…) UPDATE jobs … RETURNING jobs.id`. Only a statement *starting* with INSERT/UPDATE/DELETE
        // counted, so Describe answered NoData for the CTE form and Execute then sent DataRows: Npgsql aborted the
        // connection ("Received unexpected backend message DataRow") after the write had already committed.
        return Array.Exists(RowWriteWords, word => tokens[0].Is(sql, word)) || MainWriteWordIndex(sql, tokens) > 0;
    }

    /// <summary>
    /// The index of the INSERT, UPDATE, DELETE or MERGE a <c>WITH</c> clause introduces — the statement's own command,
    /// at the top level, not a CTE body one parentheses deeper (issue #917). A <c>WITH … UPDATE … RETURNING</c> is
    /// described from the columns after its own keyword, which is where this points.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="tokens">Its significant tokens.</param>
    /// <returns>The token index of that keyword, or -1 when the statement is not a <c>WITH</c> that writes.</returns>
    public static int MainWriteWordIndex(string sql, List<PgToken> tokens)
    {
        if (tokens.Count == 0 || !tokens[0].Is(sql, "WITH"))
        {
            return -1;
        }

        var depth = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind == PgTokenKind.Symbol)
            {
                depth += Depth(sql, token);
                continue;
            }

            if (depth == 0 && Array.Exists(DataModifyingWords, word => token.Is(sql, word)))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Where the statement an EXPLAIN explains starts, after <c>EXPLAIN</c> and its options.</summary>
    /// <param name="sql">The EXPLAIN statement.</param>
    /// <param name="tokens">Its significant tokens.</param>
    /// <returns>The index of the explained statement's first character.</returns>
    public static int ExplainedStart(string sql, List<PgToken> tokens)
    {
        var i = tokens.Count > 1 && IsSymbol(sql, tokens[1], '(') ? AfterParentheses(sql, tokens, 1) : AfterExplainWords(sql, tokens, 1);
        return i < tokens.Count ? tokens[i].Start : sql.Length;
    }

    private static string? QueryWriteCommand(string sql, List<PgToken> tokens, string first)
    {
        if (first == "WITH" && TopLevelWord(sql, tokens, DataModifyingWords) is { } modifying)
        {
            return modifying;
        }

        if (first == "SELECT" && TopLevelWord(sql, tokens, "INTO") is not null)
        {
            return "SELECT INTO";
        }

        _ = Rewrite(sql, out var locks);
        return locks ? $"{first} FOR UPDATE" : null;
    }

    /// <summary>A write command as PostgreSQL names it: <c>CREATE TABLE</c>, <c>DROP INDEX</c>, <c>INSERT</c> ….</summary>
    private static string NamedCommand(string sql, List<PgToken> tokens, string first)
    {
        if (first.Length == 0)
        {
            return "statement";
        }

        var namesItsObject = first is "CREATE" or "DROP" or "ALTER" or "TRUNCATE" && tokens.Count > 1 && tokens[1].Kind == PgTokenKind.Word;
        return namesItsObject ? $"{first} {tokens[1].Text(sql).ToUpperInvariant()}" : first;
    }

    /// <summary>The token after the parenthesis opened at <paramref name="open"/> closes.</summary>
    private static int AfterParentheses(string sql, List<PgToken> tokens, int open)
    {
        var depth = 0;
        for (var i = open; i < tokens.Count; i++)
        {
            depth += Depth(sql, tokens[i]);
            if (depth == 0)
            {
                return i + 1;
            }
        }

        return tokens.Count;
    }

    private static int AfterExplainWords(string sql, List<PgToken> tokens, int i)
    {
        while (i < tokens.Count && (tokens[i].Is(sql, "ANALYZE") || tokens[i].Is(sql, "ANALYSE") || tokens[i].Is(sql, "VERBOSE")))
        {
            i++;
        }

        return i;
    }

    /// <summary>The first of <paramref name="words"/> found outside parentheses, upper-cased; <see langword="null"/> when none is.</summary>
    private static string? TopLevelWord(string sql, List<PgToken> tokens, params string[] words)
    {
        var depth = 0;
        foreach (var token in tokens)
        {
            if (token.Kind == PgTokenKind.Symbol)
            {
                depth += Depth(sql, token);
                continue;
            }

            // WITH's data-modifying statements sit inside the CTE's parentheses, one level down.
            if (depth <= 1 && Array.Find(words, w => token.Is(sql, w)) is { } word && (depth == 0 || DataModifyingWords.Contains(word)))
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
        while (i < meaning.Count && meaning[i].Token.Is(sql, "FOR") && LockStrengthEnd(sql, meaning, i + 1) is { } strengthEnd)
        {
            var clauseEnd = WaitPolicyEnd(sql, meaning, OfListEnd(sql, meaning, strengthEnd));
            end = clauseEnd - 1;
            i = clauseEnd;
        }

        // Only at the statement's end, a semicolon aside, or before a closing parenthesis (a subquery's).
        return end is { } last && !EndsStatementAt(sql, meaning, last + 1) ? null : end;
    }

    /// <summary>After <c>UPDATE</c>, <c>NO KEY UPDATE</c>, <c>SHARE</c> or <c>KEY SHARE</c>; <see langword="null"/> when none starts at <paramref name="j"/>.</summary>
    private static int? LockStrengthEnd(string sql, List<(PgToken Token, int Index)> meaning, int j)
    {
        if (WordAt(sql, meaning, j, UpdateWord) || WordAt(sql, meaning, j, "SHARE"))
        {
            return j + 1;
        }

        if (WordAt(sql, meaning, j, "NO") && WordAt(sql, meaning, j + 1, "KEY") && WordAt(sql, meaning, j + 2, UpdateWord))
        {
            return j + 3;
        }

        return WordAt(sql, meaning, j, "KEY") && WordAt(sql, meaning, j + 1, "SHARE") ? j + 2 : null;
    }

    /// <summary>After <c>OF name [, …]</c>, or <paramref name="j"/> itself when there is none.</summary>
    private static int OfListEnd(string sql, List<(PgToken Token, int Index)> meaning, int j)
    {
        if (!WordAt(sql, meaning, j, "OF"))
        {
            return j;
        }

        j++;
        while (j < meaning.Count && IsName(meaning[j].Token))
        {
            j++;
            if (j + 1 < meaning.Count && IsDot(sql, meaning[j].Token) && IsName(meaning[j + 1].Token))
            {
                j += 2;
            }

            if (j >= meaning.Count || !IsSymbol(sql, meaning[j].Token, ','))
            {
                break;
            }

            j++;
        }

        return j;
    }

    /// <summary>After <c>NOWAIT</c> or <c>SKIP LOCKED</c>, or <paramref name="j"/> itself when there is neither.</summary>
    private static int WaitPolicyEnd(string sql, List<(PgToken Token, int Index)> meaning, int j)
    {
        if (WordAt(sql, meaning, j, "NOWAIT"))
        {
            return j + 1;
        }

        return WordAt(sql, meaning, j, "SKIP") && WordAt(sql, meaning, j + 1, "LOCKED") ? j + 2 : j;
    }

    private static bool EndsStatementAt(string sql, List<(PgToken Token, int Index)> meaning, int at) =>
        at >= meaning.Count || (meaning[at].Token.Kind == PgTokenKind.Symbol && sql[meaning[at].Token.Start] is ';' or ')');

    private static bool WordAt(string sql, List<(PgToken Token, int Index)> meaning, int at, string word) =>
        at < meaning.Count && meaning[at].Token.Is(sql, word);

    /// <summary>
    /// Whether <c>public.</c> qualifies the name after it at <paramref name="m"/>: not when a name comes before it
    /// (<c>db.public.t</c> names a database the server does not have).
    /// </summary>
    private static bool IsPublicQualifier(string sql, List<(PgToken Token, int Index)> meaning, int m) =>
        IsPublic(sql, meaning[m].Token)
        && m + 2 < meaning.Count
        && IsDot(sql, meaning[m + 1].Token)
        && IsName(meaning[m + 2].Token)
        && Adjacent(meaning[m].Token, meaning[m + 1].Token)
        && Adjacent(meaning[m + 1].Token, meaning[m + 2].Token)
        && (m == 0 || !IsDot(sql, meaning[m - 1].Token));

    private static bool IsSymbol(string sql, PgToken token, char symbol) => token.Kind == PgTokenKind.Symbol && sql[token.Start] == symbol;

    private static int Depth(string sql, PgToken token) => token.Kind != PgTokenKind.Symbol
        ? 0
        : sql[token.Start] switch { '(' => 1, ')' => -1, _ => 0 };

    /// <summary>Whitespace or a comment starting at <paramref name="i"/>, and where it ends.</summary>
    private static (PgTokenKind Kind, int End)? ScanBlank(string sql, int i)
    {
        var c = sql[i];
        if (char.IsWhiteSpace(c))
        {
            return (PgTokenKind.Blank, SkipWhile(sql, i, char.IsWhiteSpace));
        }

        if (c == '-' && Next(sql, i) == '-')
        {
            return (PgTokenKind.Blank, sql.IndexOf('\n', i) is var end and >= 0 ? end : sql.Length);
        }

        return c == '/' && Next(sql, i) == '*' ? (PgTokenKind.Blank, SkipBlockComment(sql, i)) : null;
    }

    /// <summary>A string literal or quoted name starting at <paramref name="i"/>, and where it ends.</summary>
    private static (PgTokenKind Kind, int End)? ScanQuoted(string sql, int i, List<PgToken> tokens)
    {
        var c = sql[i];
        if (c == '\'')
        {
            return (PgTokenKind.Text, SkipText(sql, i, escapes: false));
        }

        if (c is 'E' or 'e' && Next(sql, i) == '\'' && !EndsName(tokens))
        {
            return (PgTokenKind.Text, SkipText(sql, i + 1, escapes: true));
        }

        if (c == '"')
        {
            return (PgTokenKind.QuotedName, SkipQuotedName(sql, i));
        }

        if (c != '$' || DollarTag(sql, i) is not { } tag)
        {
            return null;
        }

        var close = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
        return (PgTokenKind.Text, close < 0 ? sql.Length : close + tag.Length);
    }

    /// <summary>A word, number or symbol starting at <paramref name="i"/>, and where it ends.</summary>
    private static (PgTokenKind Kind, int End) ScanPlain(string sql, int i)
    {
        var c = sql[i];
        if (char.IsLetter(c) || c == '_')
        {
            return (PgTokenKind.Word, SkipWhile(sql, i, static ch => char.IsLetterOrDigit(ch) || ch is '_' or '$'));
        }

        return char.IsAsciiDigit(c)
            ? (PgTokenKind.Number, SkipWhile(sql, i, static ch => char.IsAsciiDigit(ch) || ch == '.'))
            : (PgTokenKind.Symbol, i + 1);
    }

    private static int SkipWhile(string sql, int i, Func<char, bool> keep)
    {
        while (i < sql.Length && keep(sql[i]))
        {
            i++;
        }

        return i;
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
