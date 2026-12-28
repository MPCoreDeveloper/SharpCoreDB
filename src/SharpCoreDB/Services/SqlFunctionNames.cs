// <copyright file="SqlFunctionNames.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;

/// <summary>
/// Tells a call to a function the engine has nowhere from one it answers on some path, so the first can be refused
/// with SQLite's <c>no such function: name</c>.
/// <para>
/// Each evaluator answers the functions it knows and hands the rest back to its caller, which then answered without
/// the function: <c>SELECT format_type(23, -1)</c> returned its own text, a select list holding such a call returned
/// every column of the table, a WHERE testing one matched no row, and the AST evaluator gave NULL. A name listed here
/// keeps that hand-back, because another path answers it (an aggregate, a window function, the vector index); only a
/// name no path knows is refused.
/// </para>
/// </summary>
internal static class SqlFunctionNames
{
    private const int CacheCapacity = 1024;

    /// <summary>
    /// The functions answered outside <see cref="SqlScalarExpression"/>'s own set, by where they are answered.
    /// </summary>
    private static readonly FrozenSet<string> AnsweredElsewhere = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // SqlParser.EvaluateFunctionCallInRow (the AST evaluator) and SqlFunctions
        "CEIL", "CEILING", "FLOOR", "MOD", "POW", "POWER", "SQRT", "RANDOM", "CHAR", "CHAR_LENGTH", "LEN", "UNICODE",
        "UNHEX", "DATEADD", "NOW", "GETDATE", "GETUTCDATE", "SYNC_TIMESTAMP", "CURRENT_TIMESTAMP", "CURRENT_DATE",
        "CURRENT_TIME",

        // aggregates, grouping sets and window functions
        "COUNT", "SUM", "AVG", "TOTAL", "GROUP_CONCAT", "STRING_AGG", "LISTAGG", "GROUPING", "MEDIAN", "MODE", "STDDEV", "STDDEV_POP",
        "JSON_GROUP_ARRAY", "JSON_GROUP_OBJECT",
        "STDDEV_SAMP", "VARIANCE", "VAR_POP", "VAR_SAMP", "ROW_NUMBER", "RANK", "DENSE_RANK", "NTILE", "LAG", "LEAD",
        "FIRST_VALUE", "LAST_VALUE", "NTH_VALUE", "PERCENT_RANK", "CUME_DIST",

        // generated keys and ULID timestamp helpers
        "ULID", "ULID_NEW", "NEWULID", "ULID_EPOCH", "ULID_TIMESTAMP", "UUID", "NEWID", "NEWSEQUENTIALID",

        // full-text and graph search
        "MATCH", "GRAPH_RAG", "GRAPH_TRAVERSE",

        // SQL/JSON tier 0 (issue #953)
        "JSON_VALID", "JSON_TYPE", "JSON_EXTRACT", "JSON_ARRAY_LENGTH", "JSON_QUOTE", "JSON_ERROR_POSITION",
        "JSON", "JSON_OBJECT", "JSON_ARRAY", "JSON_SET", "JSON_INSERT", "JSON_REPLACE", "JSON_REMOVE", "JSON_PATCH",

        // SQL/JSON tier 3b (issue #958): the ANSI SQL:2023 aggregates and the JSON_TABLE row source.
        "JSON_ARRAYAGG", "JSON_OBJECTAGG", "JSON_TABLE",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Words that come before a parenthesis without calling a function: <c>NOT (…)</c>, <c>EXISTS (SELECT …)</c>,
    /// <c>IN (1, 2)</c>, <c>OVER (…)</c>.
    /// </summary>
    private static readonly FrozenSet<string> Keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "NOT", "EXISTS", "IN", "AND", "OR", "IS", "LIKE", "GLOB", "REGEXP", "AGAINST", "BETWEEN", "CASE", "WHEN",
        "THEN", "ELSE", "END", "SELECT", "VALUES", "ANY", "ALL", "SOME", "ON", "USING", "AS", "OVER", "FILTER",
        "WITHIN", "FROM", "JOIN", "WHERE", "HAVING", "BY", "DISTINCT", "ESCAPE", "WITH", "RECURSIVE", "UNION",
        "EXCEPT", "INTERSECT", "LIMIT", "OFFSET", "INTO", "SET", "RETURNING", "CAST", "ARRAY", "ROW", "INTERVAL",
        "COLLATE",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, string?> UnknownCallCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Approximate entry count of <see cref="UnknownCallCache"/> for the O(1) capacity gate in
    /// <see cref="ConcurrentCacheGate"/> (the old gate read <c>UnknownCallCache.Count</c>, which takes every
    /// bucket lock and counts the entries — measured 28–30 µs per unique expression).
    /// </summary>
    private static int UnknownCallCacheCount;

    /// <summary>
    /// Returns <see langword="true"/> when some path of the engine answers a function of this name (or the word is a
    /// keyword that may come before a parenthesis). The vector (<c>VEC_</c>) and analytics (<c>PERCENTILE_</c>)
    /// families are recognised by prefix, as their extensions name them.
    /// </summary>
    /// <param name="name">The function name, in any case.</param>
    internal static bool IsKnown(string name) => IsKnown(name.AsSpan());

    /// <summary>
    /// The span form of <see cref="IsKnown(string)"/> (audit #9, 2026-12-16): the sets are frozen with the
    /// <see cref="StringComparer.OrdinalIgnoreCase"/> comparer and read through
    /// <c>FrozenSet&lt;string&gt;.GetAlternateLookup&lt;ReadOnlySpan&lt;char&gt;&gt;()</c>, so the per-name
    /// <c>ToUpperInvariant</c> copy is gone and a scanned word needs no string allocation at all.
    /// </summary>
    /// <param name="name">The function name, in any case.</param>
    internal static bool IsKnown(ReadOnlySpan<char> name)
    {
        return SqlScalarExpression.IsScalarFunction(name)
            || AnsweredElsewhere.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name)
            || Keywords.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name)
            || name.StartsWith("VEC_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("PERCENTILE_", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <see langword="true"/> when some path of the engine answers a function of this name: <see cref="IsKnown(ReadOnlySpan{char})"/>
    /// without the keywords that may come before a parenthesis.
    /// </summary>
    /// <param name="name">The function name, in any case.</param>
    internal static bool IsFunction(ReadOnlySpan<char> name) =>
        IsKnown(name) && !Keywords.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name);

    /// <summary>
    /// Writes a quoted function name bare: <c>"COUNT"(*)</c>, <c>[SUM](x)</c> and <c>`upper`(name)</c> are calls in SQLite
    /// (a quoted name before a parenthesis is the function of that name), but every reader here took the quoted word for
    /// a column, so an aggregate was never computed and a call was refused as trailing content. Only a name the engine
    /// answers is unquoted, so a quoted CTE name with its column list (<c>WITH "c"("x")</c>) is left as written; a
    /// qualified name (<c>t."count"(</c>) and anything inside a string literal are skipped.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <returns>The statement with its quoted function names bare, or <paramref name="sql"/> itself when it has none.</returns>
    internal static string UnquoteFunctionNames(string sql)
    {
        if (sql.IndexOf('(') < 0 || sql.AsSpan().IndexOfAny("\"`[") < 0)
        {
            return sql;
        }

        System.Text.StringBuilder? builder = null;
        int copied = 0;
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is not ('\'' or '"' or '`' or '['))
            {
                i++;
                continue;
            }

            int end = SqlParser.QuotedEnd(sql, i);
            if (end < 0)
            {
                break;
            }

            if (c != '\'' && IsQuotedFunctionCall(sql, i, end))
            {
                builder ??= new System.Text.StringBuilder(sql.Length);
                builder.Append(sql, copied, i - copied).Append(sql, i + 1, end - i - 2);
                copied = end;
            }

            i = end;
        }

        return builder is null ? sql : builder.Append(sql, copied, sql.Length - copied).ToString();
    }

    /// <summary>
    /// Whether the quoted identifier at <paramref name="start"/> (ending before <paramref name="end"/>) names a function
    /// the engine answers and is called: a parenthesis follows, and no dot comes before it.
    /// </summary>
    private static bool IsQuotedFunctionCall(string sql, int start, int end)
    {
        int next = end;
        while (next < sql.Length && char.IsWhiteSpace(sql[next]))
        {
            next++;
        }

        var name = sql.AsSpan(start + 1, end - start - 2);
        return next < sql.Length && sql[next] == '(' && (start == 0 || sql[start - 1] != '.') &&
               name.Length > 0 && IsFunction(name);
    }

    /// <summary>
    /// Returns the name of the first function called in <paramref name="text"/> that the engine has nowhere, or
    /// <see langword="null"/>. String literals and quoted identifiers are skipped, as are a word after a dot (a
    /// qualified name) and a word after <c>AS</c> (a type in <c>CAST(x AS DECIMAL(10, 2))</c>). Cached per text, as a
    /// WHERE condition is tested once per row.
    /// </summary>
    /// <param name="text">A select-list item, a condition or an expression.</param>
    internal static string? FindUnknownCall(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('(') < 0)
        {
            return null;
        }

        return ConcurrentCacheGate.GetOrAdd(
            UnknownCallCache,
            ref UnknownCallCacheCount,
            CacheCapacity,
            text,
            static t => Scan(t));
    }

    /// <summary>The error SQLite gives for a call to a function it does not have.</summary>
    /// <param name="name">The function name as written.</param>
    internal static InvalidOperationException NoSuchFunction(string name) => new($"no such function: {name}");

    private static string? Scan(string text)
    {
        // Audit #9 (2026-12-16): the scan reads the statement as a span — a word is never materialised
        // unless it is the unknown call being reported, the previous word is tracked by its offsets (the
        // `AS` test compares a span) and the ASCII identifier/whitespace checks take the intrinsic fast
        // path while non-ASCII characters keep the Unicode `char.Is*` classification.
        var span = text.AsSpan();
        var previousWordStart = 0;
        var previousWordLength = 0;
        var previous = '\0';
        var i = 0;
        while (i < span.Length)
        {
            var c = span[i];
            var close = c switch
            {
                '\'' => '\'',
                '"' => '"',
                '`' => '`',
                '[' => ']',
                _ => '\0',
            };

            if (close != '\0')
            {
                i = text.IndexOf(close, i + 1);
                if (i < 0)
                {
                    return null;
                }

                i++;
                previousWordLength = 0;
                previous = close;
                continue;
            }

            if (IsIdentifierStart(c))
            {
                var start = i;
                i++;
                while (i < span.Length && IsIdentifierPart(span[i]))
                {
                    i++;
                }

                var word = span[start..i];
                var next = i;
                while (next < span.Length && IsSpace(span[next]))
                {
                    next++;
                }

                var isCall = next < span.Length && span[next] == '(';
                var isQualified = previous == '.';
                var isTypeName = previousWordLength == 2 &&
                    span.Slice(previousWordStart, 2).Equals("AS", StringComparison.OrdinalIgnoreCase);
                if (isCall && !isQualified && !isTypeName && !IsKnown(word))
                {
                    return word.ToString();
                }

                previousWordStart = start;
                previousWordLength = i - start;
                previous = 'a';
                continue;
            }

            if (!IsSpace(c))
            {
                previousWordLength = 0;
                previous = c;
            }

            i++;
        }

        return null;

        static bool IsIdentifierStart(char ch) =>
            char.IsAsciiLetter(ch) || ch == '_' || (ch > 0x7F && char.IsLetter(ch));

        static bool IsIdentifierPart(char ch) =>
            char.IsAsciiLetterOrDigit(ch) || ch == '_' || (ch > 0x7F && char.IsLetterOrDigit(ch));

        static bool IsSpace(char ch) =>
            ch is ' ' or '\t' or '\n' or '\r' or '\v' or '\f' || (ch > 0x7F && char.IsWhiteSpace(ch));
    }
}
