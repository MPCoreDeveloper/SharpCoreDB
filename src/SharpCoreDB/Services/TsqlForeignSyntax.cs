// <copyright file="TsqlForeignSyntax.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

/// <summary>
/// The T-SQL conflict matrix (spec 010 §4.2, issue #935 FR-2): a construct SQL Server has no syntax for is refused
/// <b>by name</b> under the T-SQL profile instead of running as the shared superset. The scan is quote-aware — a string
/// literal, a quoted or bracketed identifier and a <c>@variable</c> that happen to spell a refused word are data, not
/// syntax.
/// </summary>
internal static class TsqlForeignSyntax
{
    /// <summary>The refusal of SQLite/PostgreSQL's <c>LIMIT</c>.</summary>
    internal const string LimitRefused =
        "LIMIT is a SQLite/PostgreSQL spelling and is not accepted in the T-SQL profile; " +
        "use TOP n or ORDER BY ... OFFSET n ROWS FETCH NEXT m ROWS ONLY.";

    /// <summary>The refusal of <c>RETURNING</c> (T-SQL spells it <c>OUTPUT</c>).</summary>
    internal const string ReturningRefused =
        "RETURNING is a PostgreSQL/SQLite spelling and is not accepted in the T-SQL profile; " +
        "use OUTPUT INSERTED.* / OUTPUT DELETED.*.";

    /// <summary>The refusal of <c>ON CONFLICT</c> (T-SQL has no upsert clause).</summary>
    internal const string OnConflictRefused =
        "ON CONFLICT is a SQLite/PostgreSQL spelling and is not accepted in the T-SQL profile; " +
        "T-SQL has no upsert clause - use MERGE.";

    /// <summary>The refusal of PostgreSQL's <c>ILIKE</c>.</summary>
    internal const string IlikeRefused =
        "ILIKE is a PostgreSQL spelling and is not accepted in the T-SQL profile; " +
        "LIKE is already case-insensitive here.";

    /// <summary>The refusal of PostgreSQL's <c>::</c> cast operator.</summary>
    internal const string CastOperatorRefused =
        "The PostgreSQL cast operator '::' is not accepted in the T-SQL profile; " +
        "use CAST(x AS type) or CONVERT(type, x).";

    /// <summary>The refusal of SQLite's <c>AUTOINCREMENT</c>.</summary>
    internal const string AutoincrementRefused =
        "AUTOINCREMENT is a SQLite spelling and is not accepted in the T-SQL profile; use IDENTITY(seed, step).";

    /// <summary>The refusal of SQLite's <c>PRAGMA</c>.</summary>
    internal const string PragmaRefused =
        "PRAGMA is a SQLite spelling and is not accepted in the T-SQL profile; " +
        "use the sys.* views or INFORMATION_SCHEMA.";

    /// <summary>Refuses the foreign encodings in <paramref name="sql"/> when the T-SQL profile is active.</summary>
    /// <param name="sql">The statement text (comments already stripped by the caller).</param>
    internal static void Refuse(string sql)
    {
        if (sql.Length == 0)
        {
            return;
        }

        string? previousWord = null;
        bool firstToken = true;
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                i = c == '[' ? SkipBracketed(sql, i) : SkipQuoted(sql, i, c);
                previousWord = null;
                firstToken = false;
                continue;
            }

            if (c == ':' && i + 1 < sql.Length && sql[i + 1] == ':')
            {
                throw new InvalidOperationException(CastOperatorRefused);
            }

            if (!IsWordStart(c))
            {
                // Whitespace keeps the previous word (so `ON   CONFLICT` still reads as one phrase); any other
                // punctuation ends the phrase.
                if (!char.IsWhiteSpace(c))
                {
                    previousWord = null;
                    firstToken = false;
                }

                i++;
                continue;
            }

            int start = i;
            string word = ReadWord(sql, ref i);
            if (start == 0 || sql[start - 1] != '@')
            {
                // A `@variable` that spells a refused word is data, not syntax.
                RefuseWord(word, previousWord, firstToken);
                previousWord = word;
            }

            firstToken = false;
        }
    }

    private static bool IsWordStart(char c) => char.IsLetter(c) || c is '_' or '#';

    /// <summary>Reads the word (identifier run) that starts at <paramref name="i"/> and advances past it.</summary>
    private static string ReadWord(string sql, ref int i)
    {
        int start = i;
        while (i < sql.Length && IsWordPart(sql[i]))
        {
            i++;
        }

        return sql[start..i];
    }

    private static bool IsWordPart(char c) => char.IsLetterOrDigit(c) || c is '_' or '#' or '$';

    private static void RefuseWord(string word, string? previousWord, bool firstToken)
    {
        if (word.Equals("LIMIT", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(LimitRefused);
        }

        if (word.Equals("RETURNING", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(ReturningRefused);
        }

        if (word.Equals("ILIKE", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(IlikeRefused);
        }

        if (word.Equals("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(AutoincrementRefused);
        }

        if (word.Equals("CONFLICT", StringComparison.OrdinalIgnoreCase)
            && previousWord is not null
            && previousWord.Equals("ON", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(OnConflictRefused);
        }

        if (firstToken && word.Equals("PRAGMA", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(PragmaRefused);
        }
    }

    private static int SkipQuoted(string sql, int start, char quote)
    {
        int i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] != quote)
            {
                i++;
                continue;
            }

            // A doubled quote is one character of data and does not close the literal.
            if (i + 1 < sql.Length && sql[i + 1] == quote)
            {
                i += 2;
                continue;
            }

            return i + 1;
        }

        return sql.Length;
    }

    private static int SkipBracketed(string sql, int start)
    {
        int i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] != ']')
            {
                i++;
                continue;
            }

            if (i + 1 < sql.Length && sql[i + 1] == ']')
            {
                i += 2;
                continue;
            }

            return i + 1;
        }

        return sql.Length;
    }
}
