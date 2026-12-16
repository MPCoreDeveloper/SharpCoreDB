// <copyright file="SqlFunctionNames.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Concurrent;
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
    private static readonly HashSet<string> AnsweredElsewhere = new(StringComparer.Ordinal)
    {
        // SqlParser.EvaluateFunctionCallInRow (the AST evaluator) and SqlFunctions
        "CEIL", "CEILING", "FLOOR", "MOD", "POW", "POWER", "SQRT", "RANDOM", "CHAR", "CHAR_LENGTH", "LEN", "UNICODE",
        "UNHEX", "DATEADD", "NOW", "GETDATE", "GETUTCDATE", "SYNC_TIMESTAMP", "CURRENT_TIMESTAMP", "CURRENT_DATE",
        "CURRENT_TIME",

        // aggregates and window functions
        "COUNT", "SUM", "AVG", "TOTAL", "GROUP_CONCAT", "STRING_AGG", "MEDIAN", "MODE", "STDDEV", "STDDEV_POP",
        "STDDEV_SAMP", "VARIANCE", "VAR_POP", "VAR_SAMP", "ROW_NUMBER", "RANK", "DENSE_RANK", "NTILE", "LAG", "LEAD",
        "FIRST_VALUE", "LAST_VALUE", "NTH_VALUE", "PERCENT_RANK", "CUME_DIST",

        // engine state, answered by a SELECT without FROM
        "CHANGES", "TOTAL_CHANGES", "LAST_INSERT_ROWID",

        // generated keys
        "ULID", "ULID_NEW", "NEWULID", "UUID", "NEWID", "NEWSEQUENTIALID",

        // full-text and graph search
        "MATCH", "GRAPH_RAG", "GRAPH_TRAVERSE",
    };

    /// <summary>
    /// Words that come before a parenthesis without calling a function: <c>NOT (…)</c>, <c>EXISTS (SELECT …)</c>,
    /// <c>IN (1, 2)</c>, <c>OVER (…)</c>.
    /// </summary>
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "NOT", "EXISTS", "IN", "AND", "OR", "IS", "LIKE", "GLOB", "REGEXP", "AGAINST", "BETWEEN", "CASE", "WHEN",
        "THEN", "ELSE", "END", "SELECT", "VALUES", "ANY", "ALL", "SOME", "ON", "USING", "AS", "OVER", "FILTER",
        "WITHIN", "FROM", "JOIN", "WHERE", "HAVING", "BY", "DISTINCT", "ESCAPE", "WITH", "RECURSIVE", "UNION",
        "EXCEPT", "INTERSECT", "LIMIT", "OFFSET", "INTO", "SET", "RETURNING", "CAST", "ARRAY", "ROW", "INTERVAL",
        "COLLATE",
    };

    private static readonly ConcurrentDictionary<string, string?> UnknownCallCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Returns <see langword="true"/> when some path of the engine answers a function of this name (or the word is a
    /// keyword that may come before a parenthesis). The vector (<c>VEC_</c>) and analytics (<c>PERCENTILE_</c>)
    /// families are recognised by prefix, as their extensions name them.
    /// </summary>
    /// <param name="name">The function name, in any case.</param>
    internal static bool IsKnown(string name)
    {
        var upper = name.ToUpperInvariant();
        return SqlScalarExpression.IsScalarFunction(upper)
            || AnsweredElsewhere.Contains(upper)
            || Keywords.Contains(upper)
            || upper.StartsWith("VEC_", StringComparison.Ordinal)
            || upper.StartsWith("PERCENTILE_", StringComparison.Ordinal);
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

        if (UnknownCallCache.TryGetValue(text, out var cached))
        {
            return cached;
        }

        if (UnknownCallCache.Count >= CacheCapacity)
        {
            UnknownCallCache.Clear();
        }

        var found = Scan(text);
        UnknownCallCache[text] = found;
        return found;
    }

    /// <summary>The error SQLite gives for a call to a function it does not have.</summary>
    /// <param name="name">The function name as written.</param>
    internal static InvalidOperationException NoSuchFunction(string name) => new($"no such function: {name}");

    private static string? Scan(string text)
    {
        string? previousWord = null;
        var previous = '\0';
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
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
                previousWord = null;
                previous = close;
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                {
                    i++;
                }

                var word = text[start..i];
                var next = i;
                while (next < text.Length && char.IsWhiteSpace(text[next]))
                {
                    next++;
                }

                var isCall = next < text.Length && text[next] == '(';
                var isQualified = previous == '.';
                var isTypeName = string.Equals(previousWord, "AS", StringComparison.OrdinalIgnoreCase);
                if (isCall && !isQualified && !isTypeName && !IsKnown(word))
                {
                    return word;
                }

                previousWord = word;
                previous = 'a';
                continue;
            }

            if (!char.IsWhiteSpace(c))
            {
                previousWord = null;
                previous = c;
            }

            i++;
        }

        return null;
    }
}
