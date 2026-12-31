// <copyright file="SqlScalarExpression.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SharpCoreDB.DataStructures;

/// <summary>
/// Parses and evaluates a scalar SQL expression against a row: literals, column references, SQLite's scalar
/// functions (string, numeric and date/time), <c>CAST</c>, <c>||</c> and arithmetic ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â and the WHERE conditions
/// built from them. It is the one evaluator every row path shares: the SELECT list of the single-table path, the
/// directory-mode and single-file WHERE evaluators, the UPDATE/DELETE scan evaluator, the AST executor's function
/// fallback, and a SELECT without FROM.
/// <para>
/// Up to 2.1.4 a function applied to a column was not evaluated on any of those paths: the SELECT list returned the
/// row unchanged, and every WHERE evaluator read the left operand as a column name, so
/// <c>strftime('%Y', at) = '2026'</c> matched no row ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â the shape linq2db's SQLite dialect emits for every
/// <see cref="DateTime"/> comparison. A condition is only taken here when one of its operands is a computed
/// expression; plain <c>column op literal</c> conditions keep their existing evaluators, collations and fast paths.
/// </para>
/// </summary>
internal static class SqlScalarExpression
{
    private const int CacheCapacity = 4096;

    private const string SubstringFunction = "SUBSTRING";
    private const string LtrimFunction = "LTRIM";
    private const string RtrimFunction = "RTRIM";
    private const string ExtractFunction = "EXTRACT";
    private const string FalseKeyword = "FALSE";
    private const string BetweenKeyword = "BETWEEN";

    private static readonly ConcurrentDictionary<string, Node?> ExpressionCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Condition?> ConditionCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Condition?> CheckCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Approximate entry counts of the three caches above for the O(1) capacity gate in
    /// <see cref="ConcurrentCacheGate"/> (audit #9 follow-up, 2026-12-16). The old gate read
    /// <c>cache.Count</c> on every miss ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â <see cref="ConcurrentDictionary{TKey, TValue}.Count"/> takes every
    /// bucket lock and counts the entries ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â and the probe measured <c>TryParse</c> at 24ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Å“38 Ãƒâ€šÃ‚Âµs per unique
    /// expression once the expression cache was warm.
    /// </summary>
    private static int ExpressionCacheCount;
    private static int ConditionCacheCount;
    private static int CheckCacheCount;
    private static readonly Dictionary<string, object> EmptyRow = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Buffers.SearchValues<char> HexDigits =
        System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");

    private static readonly Regex NumericPrefix = new(
        @"^\s*[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly FrozenSet<string> ScalarFunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "UPPER", "LOWER", "LENGTH", "SUBSTR", SubstringFunction, "TRIM", LtrimFunction, RtrimFunction, "REPLACE", "INSTR",
        "COALESCE", "IFNULL", "NULLIF", "IIF", "IF", "TYPEOF", "ABS", "ROUND", "SIGN", "MIN", "MAX", "QUOTE", "CONCAT",
        "DATE", "TIME", "DATETIME", "JULIANDAY", "UNIXEPOCH", "STRFTIME", "TIMEDIFF",
        "CEIL", "CEILING", "FLOOR", "MOD", "POW", "POWER", "SQRT", "CHAR", "UNICODE", "UNHEX", "GLOB", "LIKE",
        "CHANGES", "TOTAL_CHANGES", "LAST_INSERT_ROWID", "HEX", "ZEROBLOB", "PRINTF", "FORMAT",
        "CHARACTER_LENGTH", "CHAR_LENGTH", "LEN", "OCTET_LENGTH", "BIT_LENGTH", ExtractFunction, "CONCAT_WS", "BITNOT",
        "ULID", "ULID_NEW", "NEWULID", "ULID_EPOCH", "ULID_TIMESTAMP",
        "NOW", "GEN_RANDOM_UUID", "LASTVAL", "TO_CHAR", "NEXTVAL", "CURRVAL", "SETVAL",
        "SYNC_TIMESTAMP",
        // SQL/JSON tier 0 (issue #953): the json1 scalar functions the expression parser may call.
        "JSON_VALID", "JSON_TYPE", "JSON_EXTRACT", "JSON_ARRAY_LENGTH", "JSON_QUOTE", "JSON_ERROR_POSITION",
        "JSON", "JSON_OBJECT", "JSON_ARRAY", "JSON_SET", "JSON_INSERT", "JSON_REPLACE", "JSON_REMOVE", "JSON_PATCH",
        // SQL/JSON tier 3b (issue #958): the ANSI SQL:2023 query spellings, with their RETURNING/WRAPPER/ON EMPTY/
        // ON ERROR clauses. JSON_ARRAYAGG and JSON_OBJECTAGG are aggregates, answered by the AST executor, so they are
        // deliberately not scalar functions here.
        "JSON_VALUE", "JSON_QUERY", "JSON_EXISTS",
        // Vector distance (issue #1034): the scalar form of the three functions the vector index orders by, so a
        // SELECT list, a WHERE or an ORDER BY may compute one over a VECTOR column and a bracketed vector literal.
        // Without them the SELECT item `VEC_DISTANCE_COSINE(Embedding, [1, 0, 0]) AS d` did not parse as an
        // expression, the projection fell back to the whole scanned row (no `d` column at all) and ORDER BY the
        // distance sorted nothing.
        "VEC_DISTANCE_COSINE", "VEC_DISTANCE_L2", "VEC_DISTANCE_DOT",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The parser a statement runs on, for <c>changes()</c>, <c>total_changes()</c> and <c>last_insert_rowid()</c>.
    /// Those answer from the connection, not from the row, and the evaluators that meet them (a select list, a WHERE
    /// scanned in the table, the AST executor) reach no parser otherwise. Set by <see cref="UseConnection"/> only
    /// around a statement that names one of them; outside one they answer NULL.
    /// </summary>
    private static readonly AsyncLocal<SqlParser?> Connection = new();

    // ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ Public surface ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬

    /// <summary>
    /// The text half of the connection-scope decision: the seven case-insensitive substring checks
    /// (<c>CHANGES</c>, <c>LAST_INSERT_ROWID</c>, <c>LASTVAL</c>, <c>VALUE FOR</c>, <c>NEXTVAL</c>, <c>CURRVAL</c>,
    /// <c>SETVAL</c>) that <c>UseConnection</c> used to run per execution. Single source of truth, computed once
    /// per <see cref="CachedQueryPlan"/> (spec 019 T008); the conservative substring semantics (a literal or comment
    /// containing the token still counts) are preserved exactly.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns><see langword="true"/> when the text names any connection-scoped function or token.</returns>
    internal static bool TextUsesConnectionScopedFunctions(string sql) =>
        sql.Contains("CHANGES", StringComparison.OrdinalIgnoreCase) ||
        sql.Contains("LAST_INSERT_ROWID", StringComparison.OrdinalIgnoreCase) ||
        sql.Contains("LASTVAL", StringComparison.OrdinalIgnoreCase) ||
        sql.Contains("VALUE FOR", StringComparison.OrdinalIgnoreCase) ||
        sql.Contains("NEXTVAL", StringComparison.OrdinalIgnoreCase) ||
        sql.Contains("CURRVAL", StringComparison.OrdinalIgnoreCase) ||
        sql.Contains("SETVAL", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Lets <c>changes()</c>, <c>total_changes()</c> and <c>last_insert_rowid()</c> in <paramref name="sql"/> answer
    /// from <paramref name="parser"/> until the returned scope is disposed. A statement that names none of them is
    /// left alone, so the common statement pays only the text check.
    /// </summary>
    /// <param name="parser">The parser running the statement.</param>
    /// <param name="sql">The statement text.</param>
    /// <returns>The scope, which restores the enclosing statement's parser when disposed.</returns>
    internal static ConnectionScope UseConnection(SqlParser parser, string sql) =>
        UseConnection(parser, TextUsesConnectionScopedFunctions(sql));

    /// <summary>
    /// The cached-plan overload: uses the precomputed text flag on <paramref name="plan"/> instead of scanning the
    /// statement text on every execution (spec 019 T008). The profile check still runs per execution because the
    /// PostgreSQL/T-SQL profile belongs to the parser handle, not to the shared plan.
    /// </summary>
    /// <param name="parser">The parser running the statement.</param>
    /// <param name="plan">The cached query plan.</param>
    /// <returns>The scope, which restores the enclosing statement's parser when disposed.</returns>
    internal static ConnectionScope UseConnection(SqlParser parser, CachedQueryPlan plan) =>
        UseConnection(parser, plan.UsesConnectionScopedFunctions);

    private static ConnectionScope UseConnection(SqlParser parser, bool requiresConnectionScope)
    {
        if (!parser.IsPostgresProfile && !parser.IsTSqlProfile && !requiresConnectionScope)
        {
            return default;
        }

        var scope = new ConnectionScope(Connection.Value);
        Connection.Value = parser;
        return scope;
    }

    /// <summary>Whether the statement currently running uses the PostgreSQL dialect profile.</summary>
    internal static bool IsPostgresProfileActive => Connection.Value?.IsPostgresProfile == true;

    /// <summary>Whether the statement currently running uses the T-SQL dialect profile.</summary>
    internal static bool IsTSqlProfileActive => Connection.Value?.IsTSqlProfile == true;

    /// <summary>The parser of the statement currently running, when a connection scope is active.</summary>
    internal static SqlParser? CurrentConnection => Connection.Value;

    /// <summary>Restores the parser of the enclosing statement, if <see cref="UseConnection"/> replaced it.</summary>
    internal readonly struct ConnectionScope : IDisposable
    {
        private readonly SqlParser? previous;
        private readonly bool active;

        internal ConnectionScope(SqlParser? previous)
        {
            this.previous = previous;
            this.active = true;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (this.active)
            {
                Connection.Value = this.previous;
            }
        }
    }

    /// <summary>Parses <paramref name="text"/> as one complete scalar expression (cached).</summary>
    internal static bool TryParse(string text, out Node node)
    {
        string cacheKey = CacheKeyForProfile(text);
        node = ConcurrentCacheGate.GetOrAdd(
            ExpressionCache,
            ref ExpressionCacheCount,
            CacheCapacity,
            cacheKey,
            _ => new Parser(text).ParseWhole())!;
        return node is not null;
    }

    /// <summary>
    /// Profile-qualifies a parse-cache key: T-SQL-only functions (GETDATE, ISNULL, DATEADD, ...) parse only when
    /// the T-SQL profile is active, so the same expression must not share a cached parse across profiles.
    /// </summary>
    private static string CacheKeyForProfile(string text) =>
        IsTSqlProfileActive ? text + "\0tsql" : text;

    /// <summary>
    /// Rewrites each hexadecimal integer literal outside quotes (<c>0x10</c>, <c>0XFF</c>) as its decimal value, as SQLite
    /// reads it: a 64-bit two's-complement integer, so <c>0xFFFFFFFFFFFFFFFF</c> is <c>-1</c> (in parentheses after a
    /// sign, so <c>5 - 0xFFFFFFFFFFFFFFFF</c> does not become a <c>--</c> comment). For the readers that take a value as
    /// text: a WHERE's point lookups and table scans, and the INSERT, UPDATE and DELETE parsers. A literal of more than
    /// 16 digits, which SQLite refuses, is left as written.
    /// </summary>
    /// <param name="text">A SQL fragment.</param>
    /// <returns>The fragment with its hexadecimal literals in decimal, or <paramref name="text"/> when it holds none.</returns>
    internal static string ReplaceHexIntegerLiterals(string text)
    {
        if (text.IndexOf("0x", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return text;
        }

        var builder = new System.Text.StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                int from = i;
                ConditionCompiler.SkipQuoted(text, ref i);
                builder.Append(text, from, i - from + 1);
                i++;
                continue;
            }

            bool startsWord = i == 0 || !(char.IsLetterOrDigit(text[i - 1]) || text[i - 1] is '_' or '.' or '$' or '@' or ':');
            if (startsWord && c == '0' && i + 2 < text.Length && text[i + 1] is 'x' or 'X' && char.IsAsciiHexDigit(text[i + 2]))
            {
                int end = i + 2;
                while (end < text.Length && char.IsAsciiHexDigit(text[end]))
                {
                    end++;
                }

                bool endsWord = end == text.Length || !(char.IsLetterOrDigit(text[end]) || text[end] is '_' or '.');
                if (endsWord && end - i - 2 <= 16)
                {
                    long value = unchecked((long)ulong.Parse(text.AsSpan(i + 2, end - i - 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                    int before = builder.Length - 1;
                    while (before >= 0 && char.IsWhiteSpace(builder[before]))
                    {
                        before--;
                    }

                    bool afterSign = before >= 0 && builder[before] is '-' or '+';
                    var digits = value.ToString(CultureInfo.InvariantCulture);
                    builder.Append(value < 0 && afterSign ? $"({digits})" : digits);
                    i = end;
                    continue;
                }
            }

            builder.Append(c);
            i++;
        }

        return builder.ToString();
    }

    /// <summary>Returns <c>true</c> when this evaluator answers a function of the name (in any case).</summary>
    internal static bool IsScalarFunction(string name) => IsScalarFunction(name.AsSpan());

    /// <summary>
    /// The span form of <see cref="IsScalarFunction(string)"/> (audit #9, 2026-12-16): the frozen set is read
    /// through its span alternate lookup, so the batch classifier's scanned identifier needs no string copy.
    /// </summary>
    internal static bool IsScalarFunction(ReadOnlySpan<char> name) =>
        ScalarFunctions.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name);

    /// <summary>Returns <c>true</c> when the node is computed ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â a function, CAST, operator ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â not a literal or column.</summary>
    internal static bool IsComputed(Node node) => node is not (Literal or Column);

    /// <summary>
    /// Advances <paramref name="index"/> past a whole <c>CASE Ã¢â‚¬Â¦ END</c> expression that starts there, so a scanner
    /// looking for a condition's operator or a top-level AND/OR does not read what is inside the CASE (issue #973,
    /// outside review E.2). See <c>ConditionCompiler.SkipCaseExpression</c>.
    /// </summary>
    /// <param name="text">The condition text.</param>
    /// <param name="index">The position to inspect; on success the position of the matching <c>END</c>'s last character.</param>
    /// <returns><see langword="true"/> when a whole CASE expression was skipped.</returns>
    internal static bool TrySkipCaseExpression(string text, ref int index) =>
        ConditionCompiler.SkipCaseExpression(text, ref index);

    /// <summary>Returns <c>true</c> when the node is a blob literal, <c>X'0A0B'</c>.</summary>
    internal static bool IsBlobLiteral(Node node) => node is Literal { Value: byte[] };

    /// <summary>Returns <c>true</c> when the node is a plain column reference.</summary>
    internal static bool IsColumn(Node node) => node is Column;

    /// <summary>The column name of a plain column reference; <c>null</c> for anything else.</summary>
    internal static string? ColumnName(Node node) => node is Column column ? column.Name : null;

    /// <summary>Returns <c>true</c> for a column reference written with a table qualifier (<c>x.name</c>).</summary>
    internal static bool IsQualified(Node node) => node is Column { Qualifier: not null };

    /// <summary>
    /// Reads an ANSI SQL typed literal that is the whole of <paramref name="text"/>: <c>DATE 'ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦'</c>, <c>TIME 'ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦'</c>,
    /// <c>TIMESTAMP 'ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦'</c>, <c>N'ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦'</c> (national character string) or <c>X'ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦'</c> (binary string). The temporal
    /// kinds answer the canonical ISO-8601 text the engine's <c>date()</c>/<c>time()</c>/<c>datetime()</c> functions
    /// return, and <c>X'ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦'</c> answers the decoded bytes.
    /// </summary>
    /// <param name="text">The expression text.</param>
    /// <param name="value">The literal's value when it matched.</param>
    /// <returns><see langword="true"/> when <paramref name="text"/> is a well-formed typed literal.</returns>
    internal static bool TryParseTypedLiteral(string text, out object? value)
    {
        value = null;
        var s = text.Trim();
        if (SqlTemporalArithmetic.TryParseIntervalLiteral(s, out value))
        {
            return true;
        }

        if (s.Length < 3)
        {
            return false;
        }

        int quote = s.IndexOf('\'');
        if (quote <= 0 || s[^1] != '\'')
        {
            return false;
        }

        var kind = s[..quote].Trim().ToUpperInvariant();
        // Everything between the first and the last quote must be a well-formed SQL string literal.
        var raw = s[(quote + 1)..^1];
        int i = 0;
        while (i < raw.Length)
        {
            if (raw[i] == '\'')
            {
                if (i + 1 < raw.Length && raw[i + 1] == '\'')
                {
                    i += 2;
                    continue;
                }

                return false;
            }

            i++;
        }

        raw = raw.Replace("''", "'", StringComparison.Ordinal);
        return TryConvertTypedLiteral(kind, raw, out value);
    }

    /// <summary>
    /// Converts one typed literal (<c>N</c>, <c>X</c>, <c>DATE</c>, <c>TIME</c>, <c>TIMESTAMP</c>) to its value.
    /// </summary>
    /// <param name="kind">The upper-case literal keyword.</param>
    /// <param name="raw">The unquoted literal text (doubled quotes already folded).</param>
    /// <param name="value">The value, when the literal is well-formed.</param>
    /// <returns><see langword="true"/> when the literal is valid.</returns>
    internal static bool TryConvertTypedLiteral(string kind, string raw, out object? value)
    {
        value = null;
        switch (kind)
        {
            case "N":
                value = raw;
                return true;
            case "X":
                return TryDecodeHexBlob(raw, out value);
            case "DATE":
            case "TIME":
            case TimestampKind:
                return TryNormalizeDateTimeLiteral(kind, raw, out value);
            default:
                return false;
        }
    }

    /// <summary>Decodes the payload of an <c>X'ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦'</c> binary string literal into a <see cref="byte"/> array.</summary>
    /// <param name="hex">The hex digits (whitespace allowed, as the standard permits between pairs).</param>
    /// <param name="value">The decoded bytes.</param>
    /// <returns><see langword="true"/> when the payload holds only hex digit pairs.</returns>
    internal static bool TryDecodeHexBlob(string hex, out object? value)
    {
        value = null;
        var sb = new StringBuilder(hex.Length);
        foreach (char c in hex)
        {
            if (char.IsWhiteSpace(c))
            {
                continue;
            }

            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }

            sb.Append(c);
        }

        if (sb.Length % 2 != 0)
        {
            return false;
        }

        var digits = sb.ToString();
        var bytes = new byte[digits.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = byte.Parse(digits.AsSpan(i * 2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        }

        value = bytes;
        return true;
    }

    /// <summary>
    /// Validates a <c>DATE 'ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦'</c>, <c>TIME 'ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦'</c> or <c>TIMESTAMP 'ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦'</c> payload and answers its ISO-8601 text:
    /// <c>yyyy-MM-dd</c>, <c>HH:mm:ss</c> and <c>yyyy-MM-dd HH:mm:ss</c>.
    /// </summary>
    /// <param name="kind">DATE, TIME or TIMESTAMP.</param>
    /// <param name="raw">The literal text.</param>
    /// <param name="value">The normalized ISO text.</param>
    /// <returns><see langword="true"/> when the text is a valid value of that kind.</returns>
    internal static bool TryNormalizeDateTimeLiteral(string kind, string raw, out object? value)
    {
        value = null;
        var text = raw.Trim();
        switch (kind)
        {
            case "DATE":
                if (!DateTime.TryParseExact(text, IsoDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    return false;
                }

                value = date.ToString(IsoDateFormat, CultureInfo.InvariantCulture);
                return true;
            case "TIME":
                if (!TimeOnly.TryParseExact(text, [IsoTimeFormat, "HH:mm:ss.FFFFFFF"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                {
                    return false;
                }

                value = time.ToString(IsoTimeFormat, CultureInfo.InvariantCulture);
                return true;
            case TimestampKind:
                if (!DateTime.TryParseExact(
                        text,
                        ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"],
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var stamp))
                {
                    return false;
                }

                value = stamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Whether <paramref name="literal"/> is a plain SQL literal token: <c>NULL</c>, <c>TRUE</c>/<c>FALSE</c>, a single-
    /// or double-quoted string, or a number (including <c>0xÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦</c>). The literal SELECT path uses this so an
    /// expression the parser does not understand is refused instead of being answered as its own text.
    /// </summary>
    /// <param name="literal">The trimmed select-list expression text.</param>
    /// <returns><see langword="true"/> when the literal is safe to read as a plain literal.</returns>
    internal static bool IsPlainLiteralText(string literal)
    {
        var s = literal.Trim();
        if (s.Length == 0)
        {
            return false;
        }

        if (s.Equals("NULL", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("TRUE", StringComparison.OrdinalIgnoreCase) ||
            s.Equals(FalseKeyword, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        char first = s[0];
        if (first is '\'' or '"')
        {
            if (s.Length < 2 || s[^1] != first)
            {
                return false;
            }

            int i = 1;
            while (i < s.Length - 1)
            {
                if (s[i] == first)
                {
                    if (i + 1 < s.Length - 1 && s[i + 1] == first)
                    {
                        i += 2;
                        continue;
                    }

                    return false;
                }

                i++;
            }

            return true;
        }

        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out _) ||
            long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return true;
        }

        // A hexadecimal integer, with an optional sign (SQLite reads -0x10 as -16 and 0xFFFFFFFFFFFFFFFF as -1).
        var unsigned = s.Length > 0 && s[0] is '+' or '-' ? s[1..] : s;
        if (unsigned.Length > 2 && unsigned[0] == '0' && (unsigned[1] is 'x' or 'X'))
        {
            for (int i = 2; i < unsigned.Length; i++)
            {
                if (!char.IsAsciiHexDigit(unsigned[i]))
                {
                    return false;
                }
            }

            return unsigned.Length <= 18;
        }

        return decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out _) ||
               double.TryParse(s, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out _);
    }

    /// <summary>Evaluates a parsed expression against a row (<c>null</c> is SQL NULL).</summary>
    internal static object? Evaluate(Node node, Dictionary<string, object>? row) => JsonSqlFunctions.Unwrap(Eval(node, RowView.FromDictionary(row ?? EmptyRow)));

    /// <summary>
    /// Evaluates a WHERE condition against a row when it involves a computed expression. Returns <c>false</c> ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â
    /// "not mine" ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â when the condition has no computed operand or uses syntax this evaluator does not cover, so the
    /// caller's own evaluator stays in charge of it.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <param name="condition">The condition text.</param>
    /// <param name="result">Whether the row matches (SQL NULL counts as no match).</param>
    internal static bool TryEvaluateCondition(Dictionary<string, object> row, string condition, out bool result)
    {
        result = false;
        if (!MayBeComputedCondition(condition))
        {
            return false;
        }

        var compiled = CompiledCondition(condition);
        if (compiled is null)
        {
            // The caller reads what it cannot compute as a column, so a call to a function the engine has nowhere
            // matched no row; it is refused instead, as SQLite does.
            return SqlFunctionNames.FindUnknownCall(condition) is { } unknown
                ? throw SqlFunctionNames.NoSuchFunction(unknown)
                : false;
        }

        result = compiled.EvaluateRow(row) == true;
        return true;
    }

    /// <summary>
    /// Whether a condition <see cref="TryEvaluateCondition"/> answers is UNKNOWN (SQL NULL) for the row, so a caller's
    /// <c>NOT</c> keeps the row out: <c>NOT id = NULL</c> negated a plain "no match" and kept every row. Returns
    /// <c>false</c> ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â "not mine" ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â for a condition left to the caller.
    /// </summary>
    internal static bool TryIsUnknown(Dictionary<string, object> row, string condition, out bool unknown)
    {
        unknown = false;
        if (!MayBeComputedCondition(condition) ||
            CompiledCondition(condition) is not { } compiled)
        {
            return false;
        }

        unknown = compiled.EvaluateRow(row) is null;
        return true;
    }

    /// <summary>
    /// Returns <c>true</c> when <see cref="TryEvaluateCondition"/> answers the condition, so a caller's column-name
    /// fast path must leave it alone: <c>id + 1 = 2</c> read there looked up a column named "id + 1".
    /// </summary>
    internal static bool IsComputedCondition(string condition) =>
        MayBeComputedCondition(condition) && CompiledCondition(condition) is not null;

    /// <summary>The condition compiled by <see cref="ConditionCompiler.Compile"/>, through the gated cache.</summary>
    private static Condition? CompiledCondition(string condition) => ConcurrentCacheGate.GetOrAdd(
        ConditionCache,
        ref ConditionCacheCount,
        CacheCapacity,
        CacheKeyForProfile(condition),
        _ => ConditionCompiler.Compile(condition));

    /// <summary>
    /// A cheap test, outside quotes, for what a computed condition needs: a parenthesis (a call or CAST), an arithmetic
    /// or concatenation operator, <c>==</c>, or a CURRENT_* keyword. Only a condition that passes is compiled, and the
    /// compiled form decides: <c>id = -1</c> passes here and is still left to the caller, its operands being a column
    /// and a literal. Without the operators, <c>id + 1 = 2</c> and <c>id == 1</c> went to the callers' column-name
    /// readers, which matched every row in directory storage and none in a single file. The words BETWEEN and NULL pass
    /// too: the callers' readers got <c>NOT BETWEEN</c>, a NULL bound and <c>id &lt;&gt; NULL</c> wrong.
    /// </summary>
    private static bool MayBeComputedCondition(string condition)
    {
        if (string.IsNullOrWhiteSpace(condition))
        {
            return false;
        }

        if (condition.Contains("CURRENT_", StringComparison.OrdinalIgnoreCase) ||
            condition.Contains("LOCALTIME", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        bool termStart = true;
        int i = 0;
        while (i < condition.Length)
        {
            char c = condition[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // A term that starts with a literal (2 = a, 'x' <> s, 1 = 1) or holds a blob literal (b = X'01') is the
            // compiled form's: the callers' readers take the left operand for a column and compare X'ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦' as text.
            if ((termStart && StartsWithLiteral(condition, i)) || IsBlobLiteralAt(condition, i))
            {
                return true;
            }

            termStart = c == '(' || IsWordAt(condition, i, "AND") || IsWordAt(condition, i, "OR") || IsWordAt(condition, i, "NOT");
            if (termStart && c != '(')
            {
                while (i + 1 < condition.Length && char.IsLetter(condition[i + 1]))
                {
                    i++;
                }

                i++;
                continue;
            }

            char close = c switch { '\'' => '\'', '"' => '"', '`' => '`', '[' => ']', _ => '\0' };
            if (close != '\0')
            {
                int end = condition.IndexOf(close, i + 1);
                if (end < 0)
                {
                    return false;
                }

                i = end + 1;   // a doubled '' closes and reopens: the next pass skips the second literal part
                continue;
            }

            if (c is '(' or '+' or '-' or '*' or '/' or '%' or '|' or '&' or '~' ||
                (c == '=' && i + 1 < condition.Length && condition[i + 1] == '=') ||
                ((c is '<' or '>') && i + 1 < condition.Length && condition[i + 1] == c) ||
                IsWordAt(condition, i, BetweenKeyword) || IsWordAt(condition, i, "NULL") ||
                IsWordAt(condition, i, "DISTINCT") || IsWordAt(condition, i, "SYMMETRIC") ||
                IsWordAt(condition, i, "COLLATE") || IsWordAt(condition, i, "TRUE") ||
                IsWordAt(condition, i, FalseKeyword) || IsWordAt(condition, i, "UNKNOWN") ||
                // Issue #973 (E.2): a CASE expression as the left operand Ã¢â‚¬â€ `CASE WHEN n > 15 THEN 1 ELSE 0
                // END = 1` Ã¢â‚¬â€ is a computed condition. Without this word the gate said "not mine", the callers'
                // token readers took "CASE" for a column name and the DML matched no row while SELECT answered.
                IsWordAt(condition, i, "CASE"))
            {
                return true;
            }

            i++;
        }

        return false;
    }

    private static bool StartsWithLiteral(string text, int at) =>
        text[at] == '\'' || char.IsAsciiDigit(text[at]) ||
        (text[at] == '.' && at + 1 < text.Length && char.IsAsciiDigit(text[at + 1]));

    private static bool IsBlobLiteralAt(string text, int at) =>
        text[at] is 'x' or 'X' && at + 1 < text.Length && text[at + 1] == '\'' &&
        (at == 0 || !(char.IsLetterOrDigit(text[at - 1]) || text[at - 1] is '_' or '.'));

    private static bool IsWordAt(string text, int at, string word) =>
        (at == 0 || !(char.IsLetterOrDigit(text[at - 1]) || text[at - 1] is '_' or '.')) &&
        at + word.Length <= text.Length &&
        text.AsSpan(at, word.Length).Equals(word, StringComparison.OrdinalIgnoreCase) &&
        (at + word.Length == text.Length || !(char.IsLetterOrDigit(text[at + word.Length]) || text[at + word.Length] == '_'));

    /// <summary>
    /// Evaluates a CHECK constraint as SQLite does: the row passes unless the expression is <em>false</em> ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â a NULL
    /// (unknown) result passes, so <c>CHECK (price &gt; 0)</c> accepts a row without a price. Returns <c>false</c> ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â
    /// "not mine" ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â when the expression uses syntax this evaluator does not cover (IN, BETWEEN, a subquery), so the
    /// caller's own evaluator stays in charge of it.
    /// </summary>
    internal static bool TryEvaluateCheck(string expression, Dictionary<string, object> row, out bool passes)
    {
        var compiled = ConcurrentCacheGate.GetOrAdd(
            CheckCache,
            ref CheckCacheCount,
            CacheCapacity,
            expression,
            static c => ConditionCompiler.CompileAny(c));
        passes = compiled is null || compiled.EvaluateRow(row) != false;
        return compiled is not null;
    }

    /// <summary>
    /// Evaluates any WHERE condition this evaluator covers, computed operand or not: comparisons, LIKE, IS, IN with a
    /// list, BETWEEN, AND, OR and NOT, over columns written bare or as <c>alias.column</c>. Returns <c>false</c> ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â
    /// "not mine" ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â for syntax it does not cover (a subquery, GLOB, REGEXP, MATCH, a tuple IN).
    /// </summary>
    /// <param name="row">The row.</param>
    /// <param name="condition">The condition text.</param>
    /// <param name="result">Whether the row matches (SQL NULL counts as no match).</param>
    internal static bool TryEvaluateAnyCondition(
        Dictionary<string, object> row, string condition, out bool result, Func<string, CollationType>? collationOf = null)
    {
        result = false;
        if (string.IsNullOrWhiteSpace(condition))
        {
            return false;
        }

        // The CHECK cache: both compile with CompileAny, so a condition text compiles the same for either.
        var compiled = ConcurrentCacheGate.GetOrAdd(
            CheckCache,
            ref CheckCacheCount,
            CacheCapacity,
            condition,
            static c => ConditionCompiler.CompileAny(c));
        if (compiled is null)
        {
            return SqlFunctionNames.FindUnknownCall(condition) is { } unknown
                ? throw SqlFunctionNames.NoSuchFunction(unknown)
                : false;
        }

        result = compiled.EvaluateRow(row, collationOf) == true;
        return true;
    }

    /// <summary>
    /// Compiles a WHERE condition once (through the shared gated condition cache) into a predicate over a
    /// <see cref="StructRow"/> and the table's column-name-to-ordinal map. The predicate reads columns directly from
    /// the rowÃ¢â‚¬â„¢s bytes via the compiled condition tree instead of materialising a dictionary per row.
    /// Returns <see langword="null"/> when the condition is not covered, so the caller falls back to its legacy path.
    /// </summary>
    /// <param name="condition">The WHERE condition text.</param>
    /// <returns>The compiled predicate, or <see langword="null"/> when the condition is not covered.</returns>
    internal static Func<StructRow, Dictionary<string, int>, bool>? CompileStructPredicate(
        string condition, Func<string, CollationType>? collationOf = null)
    {
        if (string.IsNullOrWhiteSpace(condition))
        {
            return null;
        }

        var compiled = ConcurrentCacheGate.GetOrAdd(
            CheckCache,
            ref CheckCacheCount,
            CacheCapacity,
            condition,
            static c => ConditionCompiler.CompileAny(c));
        return compiled is null
            ? null
            : (row, columns) => compiled.EvaluateStructRow(row, columns, collationOf) == true;
    }

    /// <summary>
    /// Compiles a WHERE condition once into a predicate over a materialised dictionary row, avoiding the per-row
    /// re-tokenisation/re-compilation the legacy evaluator performs on a full scan.
    /// </summary>
    /// <param name="condition">The WHERE condition text.</param>
    /// <returns>The compiled predicate, or <see langword="null"/> when the condition is not covered.</returns>
    internal static Func<Dictionary<string, object>, bool>? CompileDictionaryPredicate(
        string condition, Func<string, CollationType>? collationOf = null)
    {
        if (string.IsNullOrWhiteSpace(condition))
        {
            return null;
        }

        var compiled = ConcurrentCacheGate.GetOrAdd(
            CheckCache,
            ref CheckCacheCount,
            CacheCapacity,
            condition,
            static c => ConditionCompiler.CompileAny(c));
        return compiled is null ? null : row => compiled.EvaluateRow(row, collationOf) == true;
    }

    /// <summary>
    /// The first column reference in <paramref name="text"/> for which <paramref name="isKnown"/> (qualifier, name) is
    /// <see langword="false"/>, written as SQLite names it in "no such column" (<c>xs</c>, <c>t.xs</c>); <see langword="null"/>
    /// when every reference is known, or when this evaluator does not read the text in full (a subquery, a parameter, an
    /// aggregate), which stays the caller's to answer. A double-quoted name that is not a column is SQLite's string
    /// literal, so it is never reported.
    /// </summary>
    /// <param name="text">The expression or condition text.</param>
    /// <param name="asCondition">Read <paramref name="text"/> as a WHERE condition rather than a value.</param>
    /// <param name="isKnown">Whether a reference names a column in scope.</param>
    internal static string? FindUnknownColumn(string text, bool asCondition, Func<string?, string, bool> isKnown)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (!asCondition)
        {
            return TryParse(text, out var node) ? FindUnknownColumn(node, isKnown) : null;
        }

        var compiled = ConcurrentCacheGate.GetOrAdd(
            CheckCache,
            ref CheckCacheCount,
            CacheCapacity,
            text,
            static c => ConditionCompiler.CompileAny(c));
        return compiled is null ? null : FindUnknownColumn(compiled, isKnown);
    }

    private static string? FindUnknownColumn(Condition condition, Func<string?, string, bool> isKnown)
    {
        foreach (var operand in condition.Operands())
        {
            if (FindUnknownColumn(operand, isKnown) is { } unknown)
            {
                return unknown;
            }
        }

        foreach (var part in condition.Parts())
        {
            if (FindUnknownColumn(part, isKnown) is { } unknown)
            {
                return unknown;
            }
        }

        return null;
    }

    private static string? FindUnknownColumn(Node node, Func<string?, string, bool> isKnown)
    {
        IEnumerable<Node> children;
        switch (node)
        {
            case Column column:
                if ((column.DoubleQuoted && column.Qualifier is null) || isKnown(column.Qualifier, column.Name))
                {
                    return null;
                }

                return column.Qualifier is null ? column.Name : $"{column.Qualifier}.{column.Name}";
            case Predicate predicate:
                return FindUnknownColumn(predicate.Condition, isKnown);
            case Call call:
                children = call.Args;
                break;
            case Cast cast:
                children = [cast.Operand];
                break;
            case Binary binary:
                children = [binary.Left, binary.Right];
                break;
            case Negate negate:
                children = [negate.Operand];
                break;
            case Collate collate:
                children = [collate.Operand];
                break;
            case CaseExpression caseExpression:
                children = caseExpression.Parts();
                break;
            default:
                return null;
        }

        foreach (var child in children)
        {
            if (FindUnknownColumn(child, isKnown) is { } unknown)
            {
                return unknown;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns <c>true</c> when the expression reads a column for which <paramref name="isColumn"/> holds, or calls a
    /// function or CAST ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â that is, when its value can differ from row to row. Constant arithmetic such as
    /// <c>2024-01-15</c> returns <c>false</c>.
    /// </summary>
    internal static bool ReferencesColumnOrFunction(Node node, Func<string, bool> isColumn) => node switch
    {
        Column column => isColumn(column.Name),
        Call or Cast or CaseExpression => true,
        Binary binary => ReferencesColumnOrFunction(binary.Left, isColumn) || ReferencesColumnOrFunction(binary.Right, isColumn),
        Negate negate => ReferencesColumnOrFunction(negate.Operand, isColumn),
        _ => false,
    };

    /// <summary>
    /// Returns <c>true</c> when every column reference in the expression satisfies <paramref name="isColumn"/>
    /// (vacuously <c>true</c> when there are none). Used by the UPDATE SET / INSERT VALUES paths of issue #525 to
    /// decide whether an expression can be evaluated: a constant expression such as <c>2 * 3</c> has no column
    /// references and is always evaluable, an expression that reads a column is evaluable when that column is a
    /// column of the table, and an identifier the evaluator cannot resolve keeps the lenient literal reading ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â which
    /// is where SQLite itself would raise "no such column".
    /// </summary>
    /// <summary>
    /// The column references of a WHERE condition text, compiled through the condition compiler so plain comparisons
    /// (<c>xs = 1</c>, which a scalar expression parse does not accept), AND/OR chains, IN, BETWEEN and LIKE all
    /// expose their columns. Returns no references when the condition uses syntax the compiler leaves to another path.
    /// </summary>
    /// <param name="condition">The condition text.</param>
    /// <returns>The column references, in reading order.</returns>
    internal static IEnumerable<(string? Qualifier, string Name)> ConditionColumnReferences(string condition)
    {
        var compiled = ConditionCompiler.CompileAny(condition);
        return compiled is null ? [] : compiled.ReferencedColumns();
    }

    internal static bool AllColumnRefsAreKnown(Node node, Func<string, bool> isColumn) => node switch
    {
        Column column => isColumn(column.Name),
        Call call => AllArgumentsKnown(call.Args, isColumn),
        Cast cast => AllColumnRefsAreKnown(cast.Operand, isColumn),
        Binary binary => AllColumnRefsAreKnown(binary.Left, isColumn) && AllColumnRefsAreKnown(binary.Right, isColumn),
        Negate negate => AllColumnRefsAreKnown(negate.Operand, isColumn),
        CaseExpression caseExpression => caseExpression.Parts().All(part => AllColumnRefsAreKnown(part, isColumn)),
        _ => true,
    };

    private static bool AllArgumentsKnown(Node[] args, Func<string, bool> isColumn)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (!AllColumnRefsAreKnown(args[i], isColumn))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether a column node names a column: an unqualified "name" that matches no column is SQLite's string literal,
    /// never "no such column".
    /// </summary>
    private static bool IsColumnReference(Column column) => !column.DoubleQuoted || column.Qualifier is not null;

    /// <summary>
    /// Every column reference in an expression, with its qualifier when written (so a WHERE with an unknown column
    /// can be refused with SQLite's "no such column: x" before a scan silently matches no row).
    /// </summary>
    /// <param name="node">The parsed expression.</param>
    /// <returns>The column references, in reading order.</returns>
    internal static IEnumerable<(string? Qualifier, string Name)> ColumnReferences(Node node)
    {
        var pending = new Stack<Node>();
        pending.Push(node);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case Column column when IsColumnReference(column):
                    yield return (column.Qualifier, column.Name);
                    break;
                case Call call:
                    for (int i = call.Args.Length - 1; i >= 0; i--)
                    {
                        pending.Push(call.Args[i]);
                    }

                    break;
                case Cast cast:
                    pending.Push(cast.Operand);
                    break;
                case Binary binary:
                    pending.Push(binary.Right);
                    pending.Push(binary.Left);
                    break;
                case Negate negate:
                    pending.Push(negate.Operand);
                    break;
                case Collate collate:
                    pending.Push(collate.Operand);
                    break;
                case CaseExpression caseExpression:
                    foreach (var part in caseExpression.Parts().Reverse())
                    {
                        pending.Push(part);
                    }

                    break;
                case Predicate predicate:
                    foreach (var reference in predicate.Condition.ReferencedColumns())
                    {
                        yield return reference;
                    }

                    break;
            }
        }
    }

    /// <summary>SQLite's text form of a value (what <c>upper</c>, <c>length</c>, <c>||</c> and CAST AS TEXT see).</summary>
    /// <summary>SQLite's default limit on the length of a string or blob, in bytes.</summary>
    private const long MaxBlobLength = 1_000_000_000;
    private const string TimestampKind = "TIMESTAMP";
    private const string IsoDateFormat = "yyyy-MM-dd";
    private const string IsoTimeFormat = "HH:mm:ss";

    /// <summary>Refuses a call with the wrong number of arguments, with SQLite's message.</summary>
    private static void RequireArguments(string name, object?[] args, int count)
    {
        if (args.Length != count)
        {
            throw new InvalidOperationException($"wrong number of arguments to function {name}()");
        }
    }

    /// <summary>
    /// SQLite's <c>length(X)</c>: the number of Unicode code points in a TEXT value before the first NUL
    /// character, the byte count of a BLOB, and NULL for NULL (#1172). UTF-16 surrogate pairs count as one
    /// character, matching SQLite's code-point count.
    /// </summary>
    /// <param name="value">The function argument.</param>
    /// <returns>The length, or <see langword="null"/>.</returns>
    internal static object? SqliteLengthValue(object? value) => value switch
    {
        null => null,
        byte[] bytes => (long)bytes.Length,
        _ => SqliteTextLength(ToText(value)),
    };

    /// <summary>The code-point count of <paramref name="text"/> before its first NUL character.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The number of Unicode code points.</returns>
    internal static long SqliteTextLength(string text)
    {
        int length = text.IndexOf('\0');
        var span = length >= 0 ? text.AsSpan(0, length) : text.AsSpan();
        long count = 0;
        foreach (var _ in span.EnumerateRunes())
        {
            count++;
        }

        return count;
    }

    internal static string ToText(object? value) => value switch
    {
        null or DBNull => string.Empty,
        string s => s,
        bool b => b ? "1" : "0",
        double d => FormatReal(d),
        float f => FormatReal(f),
        DateTime dt => dt.ToString(SqlLiteralFormatter.DateTimeFormat, CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString(SqlLiteralFormatter.DateTimeOffsetFormat, CultureInfo.InvariantCulture),
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        Guid g => g.ToString("D"),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    // ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ Expression nodes ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬

    /// <summary>A parsed scalar expression.</summary>
    internal abstract class Node
    {
        protected Node()
        {
        }
    }

    private sealed class Literal(object? value) : Node
    {
        public object? Value { get; } = value;
    }

    private sealed class Column(string? qualifier, string name, bool doubleQuoted) : Node
    {
        public string? Qualifier { get; } = qualifier;
        public string Name { get; } = name;
        public bool DoubleQuoted { get; } = doubleQuoted;
    }

    private sealed class Call(string name, Node[] args) : Node
    {
        public string Name { get; } = name;
        public Node[] Args { get; } = args;
    }

    private sealed class Cast(Node operand, string typeName) : Node
    {
        public Node Operand { get; } = operand;
        public string TypeName { get; } = typeName;
    }

    private sealed class Binary(string op, Node left, Node right) : Node
    {
        public string Op { get; } = op;
        public Node Left { get; } = left;
        public Node Right { get; } = right;
    }

    private sealed class Negate(Node operand) : Node
    {
        public Node Operand { get; } = operand;
    }

    /// <summary>
    /// <c>operand COLLATE name</c>: carries a comparison collation. <c>NOCASE</c> makes the comparison the operand
    /// takes part in compare text case-insensitively, and <c>RTRIM</c> makes it ignore trailing spaces; the value
    /// itself is unchanged.
    /// </summary>
    private sealed class Collate(Node operand, string name) : Node
    {
        public Node Operand { get; } = operand;
        public string Name { get; } = name;
        public bool NoCase { get; } = name.Equals("NOCASE", StringComparison.OrdinalIgnoreCase);
        public bool RTrim { get; } = name.Equals(RtrimFunction, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// <c>CASE [operand] WHEN ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦ THEN ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦ [ELSE ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦] END</c>. Without an operand the first WHEN that is true is taken; with one,
    /// the first WHEN equal to it (a NULL equals nothing). No match and no ELSE is NULL.
    /// </summary>
    private sealed class CaseExpression(Node? operand, (Node When, Node Then)[] arms, Node? otherwise) : Node
    {
        public Node? Operand { get; } = operand;
        public (Node When, Node Then)[] Arms { get; } = arms;
        public Node? Otherwise { get; } = otherwise;

        public IEnumerable<Node> Parts()
        {
            if (Operand is not null)
            {
                yield return Operand;
            }

            foreach (var (when, then) in Arms)
            {
                yield return when;
                yield return then;
            }

            if (Otherwise is not null)
            {
                yield return Otherwise;
            }
        }
    }

    // ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ Parser ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬

    /// <summary>
    /// A condition used as a value (<c>SELECT name IS NULL</c>, <c>iif(v LIKE 'p%', 1, 2)</c>): 1 when it holds, 0 when it
    /// does not, NULL when it is unknown, as SQLite answers it.
    /// </summary>
    private sealed class Predicate(Condition condition) : Node
    {
        public Condition Condition { get; } = condition;
    }

    public sealed class ParseFailure : Exception;

    /// <summary>The texts being read as a condition value on this thread (see <c>Parser.ParsePredicate</c>).</summary>
    [ThreadStatic]
    private static HashSet<string>? PredicatesInProgress;

    private sealed class Parser(string text)
    {
        private static readonly (string Symbol, int Precedence)[] TwoCharacterOperators =
        [
            ("||", 7), ("<<", 4), (">>", 4), ("<=", 3), (">=", 3), ("==", 2), ("!=", 2), ("<>", 2),
        ];

        private int _pos;

        public Node? ParseWhole()
        {
            try
            {
                var node = ParseExpression(0);
                SkipWhitespace();
                if (_pos == text.Length)
                {
                    return node;
                }
            }
            catch (ParseFailure)
            {
                // Read as a condition below.
            }

            return ParsePredicate(text);
        }

        /// <summary>
        /// Reads <paramref name="condition"/> as a condition used as a value: one that holds a top-level IS, BETWEEN, IN,
        /// LIKE, AND or OR, or starts with NOT. Up to now such an item was not parsed, so <c>SELECT name IS NULL</c>,
        /// <c>SELECT id BETWEEN 1 AND 2</c> or <c>SELECT name LIKE 'x%'</c> answered NULL, the row, or an error, where
        /// SQLite answers 1, 0 or NULL.
        /// </summary>
        private static Predicate? ParsePredicate(string condition)
        {
            condition = condition.Trim();
            bool hasOperator = ConditionCompiler.StartsWithKeyword(condition, "NOT");
            foreach (var keyword in (string[])["IS", BetweenKeyword, "IN", "LIKE", "GLOB", "AND", "OR"])
            {
                hasOperator |= ConditionCompiler.FindTopLevelKeyword(condition, keyword) >= 0;
            }

            // A condition's operands are parsed through TryParse, which can come back here; a text already being read
            // as a condition on this thread is not read again.
            PredicatesInProgress ??= new HashSet<string>(StringComparer.Ordinal);
            if (!hasOperator || !PredicatesInProgress.Add(condition))
            {
                return null;
            }

            try
            {
                var compiled = ConditionCompiler.CompileAny(condition);
                return compiled is null or TruthCondition ? null : new Predicate(compiled);
            }
            finally
            {
                PredicatesInProgress.Remove(condition);
            }
        }

        /// <summary>
        /// Reads the text from the current position to the first top-level <paramref name="terminators"/> character as
        /// a condition, and moves past it. Used where an expression is expected inside parentheses or a call's argument
        /// list and the text there is a condition: <c>(v IS NULL) + 1</c>, <c>iif(id BETWEEN 1 AND 2, 'y', 'n')</c>.
        /// </summary>
        private Predicate ReadPredicateUntil(int start, params char[] terminators)
        {
            int depth = 0;
            int i = start;
            for (; i < text.Length; i++)
            {
                if (ConditionCompiler.SkipQuoted(text, ref i))
                {
                    continue;
                }

                char c = text[i];
                if (depth == 0 && Array.IndexOf(terminators, c) >= 0)
                {
                    break;
                }

                depth += c switch
                {
                    '(' => 1,
                    ')' => -1,
                    _ => 0,
                };
            }

            if (i >= text.Length || ParsePredicate(text[start..i]) is not { } predicate)
            {
                throw new ParseFailure();
            }

            _pos = i;
            return predicate;
        }

        private Node ParseExpression(int minPrecedence)
        {
            var left = ParseUnary();
            while (true)
            {
                SkipWhitespace();
                var (op, precedence) = PeekBinaryOperator();
                if (op is null || precedence < minPrecedence)
                {
                    return left;
                }

                _pos += op.Length;
                var right = ParseExpression(precedence + 1);
                left = new Binary(op, left, right);
            }
        }

        private (string? Op, int Precedence) PeekBinaryOperator()
        {
            if (_pos >= text.Length)
            {
                return (null, 0);
            }

            // SQLite precedence, tightest first: ||, then * / %, then + -, then & | << >>, then < <= > >=, then
            // = == != <>. A comparison is an expression (1, 0 or NULL), so iif(id = 1, 'y', 'n') and SELECT id = 1
            // parse; the bitwise operators bind tighter than comparisons and looser than + -.
            var rest = text.AsSpan(_pos);

            // SQLite's JSON operators sit at the precedence of || (issue #953) and are read before the single '-'.
            if (rest.StartsWith("->>", StringComparison.Ordinal))
            {
                return ("->>", 7);
            }

            if (rest.StartsWith("->", StringComparison.Ordinal))
            {
                return ("->", 7);
            }

            foreach (var (symbol, precedence) in TwoCharacterOperators)
            {
                if (rest.StartsWith(symbol, StringComparison.Ordinal))
                {
                    return (symbol, precedence);
                }
            }

            return text[_pos] switch
            {
                '*' or '/' or '%' => (text[_pos].ToString(), 6),
                '+' or '-' => (text[_pos].ToString(), 5),
                '&' or '|' => (text[_pos].ToString(), 4),
                '<' or '>' => (text[_pos].ToString(), 3),
                '=' => ("=", 2),
                _ => (null, 0),
            };
        }

        private Node ParseUnary()
        {
            SkipWhitespace();
            if (_pos < text.Length && text[_pos] == '-')
            {
                _pos++;
                var operand = ParseUnary();
                if (operand is Literal { Value: long l })
                {
                    return new Literal(-l);
                }

                return operand is Literal { Value: double d } ? new Literal(-d) : new Negate(operand);
            }

            if (_pos < text.Length && text[_pos] == '+')
            {
                _pos++;
                return ParseUnary();
            }

            if (_pos < text.Length && text[_pos] == '~')
            {
                // SQLite's unary bitwise NOT: ~5 is -6 and ~NULL is NULL.
                _pos++;
                return new Call("BITNOT", [ParseUnary()]);
            }

            var primary = ParsePrimary();
            while (true)
            {
                SkipWhitespace();
                if (!ReadKeyword("COLLATE"))
                {
                    return primary;
                }

                var (collation, _) = ReadIdentifier();
                primary = new Collate(primary, collation);
            }
        }

        private Node ParsePrimary()
        {
            SkipWhitespace();
            if (_pos >= text.Length)
            {
                throw new ParseFailure();
            }

            char c = text[_pos];
            if (c == '(')
            {
                _pos++;
                int innerStart = _pos;
                Node inner;
                try
                {
                    inner = ParseExpression(0);
                    SkipWhitespace();
                    if (_pos >= text.Length || text[_pos] != ')')
                    {
                        throw new ParseFailure();
                    }
                }
                catch (ParseFailure)
                {
                    inner = ReadPredicateUntil(innerStart, ')');
                }

                Expect(')');
                return inner;
            }

            if (c == '\'')
            {
                return new Literal(ReadStringLiteral());
            }

            if (char.IsAsciiDigit(c) || (c == '.' && _pos + 1 < text.Length && char.IsAsciiDigit(text[_pos + 1])))
            {
                return ReadNumber();
            }

            // Issue #1034: a bracketed vector literal (`[1, 0, 0]`, the form a VECTOR column is written and read in)
            // is one literal, not a bracketed identifier. Only a comma-separated list of numbers counts, so the
            // quoted-identifier reading of `[name]` is untouched.
            if (c == '[' && TryReadVectorLiteral(out var vectorLiteral))
            {
                return new Literal(vectorLiteral);
            }

            if (c is '[' or '"' or '`')
            {
                return ReadColumn();
            }

            if (c is 'x' or 'X' && _pos + 1 < text.Length && text[_pos + 1] == '\'')
            {
                _pos++;
                return new Literal(ReadBlobLiteral());
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = _pos;
                var word = ReadWord();
                SkipWhitespace();
                if (word.Equals("NEXT", StringComparison.OrdinalIgnoreCase))
                {
                    // `NEXT VALUE FOR sequence` Ã¢â‚¬â€ the standard sequence generator expression. The sequence object lives
                    // on the parser the statement runs on (the connection scope) and is read at evaluation time.
                    int keywordStart = _pos;
                    if (ReadKeyword("VALUE") && ReadKeyword("FOR"))
                    {
                        SkipWhitespace();
                        return new Call("NEXT_VALUE_FOR", [new Literal(ReadSequenceName())]);
                    }

                    _pos = keywordStart;
                }

                if (_pos < text.Length && text[_pos] == '\'' &&
                    word.ToUpperInvariant() is "N" or "X" or "DATE" or "TIME" or TimestampKind or "INTERVAL")
                {
                    var kind = word.ToUpperInvariant();
                    var raw = ReadStringLiteral();
                    if (kind == "INTERVAL")
                    {
                        SkipWhitespace();
                        var unit = ReadWord() ?? throw new ParseFailure();
                        if (!SqlInterval.TryParse(raw, unit, out var interval))
                        {
                            throw new ParseFailure();
                        }

                        return new Literal(interval);
                    }

                    if (!TryConvertTypedLiteral(kind, raw, out var typedValue))
                    {
                        throw new ParseFailure();
                    }

                    return new Literal(typedValue);
                }

                if (_pos < text.Length && text[_pos] == '(')
                {
                    return ReadCall(word);
                }

                switch (word.ToUpperInvariant())
                {
                    case "CASE":
                        return ReadCase();
                    case "NULL":
                        return new Literal(null);
                    case "TRUE":
                        return new Literal(1L);
                    case FalseKeyword:
                        return new Literal(0L);
                    case "CURRENT_TIMESTAMP":
                    case "LOCALTIMESTAMP":
                        return new Call("DATETIME", [new Literal("now")]);
                    case "CURRENT_DATE":
                        return new Call("DATE", [new Literal("now")]);
                    case "CURRENT_TIME":
                    case "LOCALTIME":
                        return new Call("TIME", [new Literal("now")]);
                }

                _pos = start;
                return ReadColumn();
            }

            throw new ParseFailure();
        }

        private Node ReadCall(string word)
        {
            var name = word.ToUpperInvariant();
            Expect('(');

            if (name == "CAST")
            {
                var operand = ParseExpression(0);
                SkipWhitespace();
                if (!ReadKeyword("AS"))
                {
                    throw new ParseFailure();
                }

                int typeStart = _pos;
                int depth = 0;
                while (_pos < text.Length && (text[_pos] != ')' || depth > 0))
                {
                    depth += text[_pos] switch
                    {
                        '(' => 1,
                        ')' => -1,
                        _ => 0,
                    };
                    _pos++;
                }

                var typeName = text[typeStart.._pos].Trim();
                Expect(')');
                return typeName.Length == 0 ? throw new ParseFailure() : new Cast(operand, typeName);
            }

            if (name is SubstringFunction or "TRIM" or "POSITION" or ExtractFunction && TryReadStandardCall(name, out var standardCall))
            {
                return standardCall;
            }

            // Issue #958: the ANSI SQL:2023 query spellings carry keyword clauses (RETURNING, WITH/WITHOUT WRAPPER,
            // ON EMPTY, ON ERROR) rather than a comma list, so they are read before the ordinary argument loop.
            if (JsonAnsiFunctions.IsAnsiFunction(name) && TryReadJsonAnsiCall(name, out var ansiCall))
            {
                return ansiCall;
            }

            // Issue #958: the ANSI JSON_OBJECT/JSON_ARRAY constructors write their pairs as `k VALUE v` (or `k: v`)
            // and may end in a `NULL|ABSENT ON NULL` clause; the comma pairs SQLite writes keep the ordinary argument
            // list below.
            if (name is "JSON_OBJECT" or "JSON_ARRAY" && TryReadJsonAnsiConstructor(name, out var constructorCall))
            {
                return constructorCall;
            }

            if (!ScalarFunctions.Contains(name) &&
                !(IsTSqlProfileActive && TsqlSqlFunctions.IsTsqlFunction(name)))
            {
                throw new ParseFailure();   // aggregates, unknown and engine-state functions stay on their own paths
            }

            var args = new List<Node>();
            SkipWhitespace();
            if (_pos < text.Length && text[_pos] == ')')
            {
                _pos++;
            }
            else
            {
                while (true)
                {
                    int argumentStart = _pos;
                    Node argument;
                    try
                    {
                        argument = ParseExpression(0);
                        SkipWhitespace();
                        if (_pos >= text.Length || text[_pos] is not (',' or ')'))
                        {
                            throw new ParseFailure();
                        }
                    }
                    catch (ParseFailure)
                    {
                        argument = ReadPredicateUntil(argumentStart, ',', ')');
                    }

                    args.Add(argument);

                    SkipWhitespace();
                    if (_pos < text.Length && text[_pos] == ',')
                    {
                        _pos++;
                        continue;
                    }

                    Expect(')');
                    break;
                }
            }

            // One-argument MIN/MAX is the aggregate, not the scalar.
            return name is "MIN" or "MAX" && args.Count < 2 ? throw new ParseFailure() : new Call(name, [.. args]);
        }

        /// <summary>
        /// Reads an ANSI SQL:2023 SQL/JSON query call (issue #958): <c>JSON_VALUE</c>, <c>JSON_QUERY</c> and
        /// <c>JSON_EXISTS</c> with their keyword clauses. The clauses travel to the evaluator as literal arguments
        /// after the document and the path, in the layout <see cref="JsonAnsiFunctions"/> documents, and a
        /// <c>DEFAULT &lt;expr&gt;</c> clause travels as the expression itself. A call with no clause keeps the plain
        /// two-argument shape the T-SQL profile answers with its own spellings.
        /// </summary>
        /// <param name="name">The upper-case function name.</param>
        /// <param name="call">The call node.</param>
        /// <returns><see langword="true"/> when the call was read; <see langword="false"/> leaves the text unread.</returns>
        private bool TryReadJsonAnsiCall(string name, out Node call)
        {
            call = null!;
            int start = _pos;
            try
            {
                var document = ParseExpression(0);
                SkipWhitespace();
                Expect(',');
                var path = ParseExpression(0);

                string returning = string.Empty;
                bool claused = false;
                if (ReadKeyword("RETURNING"))
                {
                    returning = ReadJsonReturningType();
                    claused = true;
                }

                string wrapper = JsonAnsiFunctions.WithoutWrapper;
                if (name == JsonAnsiFunctions.QueryFunction)
                {
                    claused |= ReadJsonWrapper(out wrapper);
                }

                bool exists = name == JsonAnsiFunctions.ExistsFunction;
                string onEmpty = JsonAnsiFunctions.ClauseNull;
                Node? onEmptyDefault = null;
                string onError = exists ? JsonAnsiFunctions.ClauseFalse : JsonAnsiFunctions.ClauseNull;
                Node? onErrorDefault = null;
                for (int clause = 0; clause < 2; clause++)
                {
                    int clauseStart = _pos;
                    Node? clauseDefault = null;
                    string? kind = exists ? ReadExistsClause() : ReadOnClause(out clauseDefault);
                    if (kind is null || !ReadKeyword("ON"))
                    {
                        _pos = clauseStart;
                        break;
                    }

                    bool onErrorTarget;
                    if (exists)
                    {
                        onErrorTarget = ReadKeyword("ERROR");
                    }
                    else if (ReadKeyword("EMPTY"))
                    {
                        onErrorTarget = false;
                    }
                    else
                    {
                        onErrorTarget = ReadKeyword("ERROR");
                        if (!onErrorTarget)
                        {
                            _pos = clauseStart;
                            break;
                        }
                    }

                    if (exists && !onErrorTarget)
                    {
                        _pos = clauseStart;
                        break;
                    }

                    claused = true;
                    if (onErrorTarget)
                    {
                        onError = kind;
                        onErrorDefault = clauseDefault;
                    }
                    else
                    {
                        onEmpty = kind;
                        onEmptyDefault = clauseDefault;
                    }
                }

                Expect(')');
                if (!claused)
                {
                    call = new Call(name, [document, path]);
                    return true;
                }

                var none = new Literal(null);
                call = exists
                    ? new Call(name, [document, path, new Literal(onError)])
                    : name == JsonAnsiFunctions.QueryFunction
                        ? new Call(
                            name,
                            [
                                document, path, new Literal(returning), new Literal(wrapper),
                                new Literal(onEmpty), onEmptyDefault ?? none,
                                new Literal(onError), onErrorDefault ?? none,
                            ])
                        : new Call(
                            name,
                            [
                                document, path, new Literal(returning),
                                new Literal(onEmpty), onEmptyDefault ?? none,
                                new Literal(onError), onErrorDefault ?? none,
                            ]);
                return true;
            }
            catch (ParseFailure)
            {
                _pos = start;
                call = null!;
                return false;
            }
        }

        /// <summary>
        /// Reads an ANSI <c>JSON_OBJECT([KEY] k VALUE v, â€¦ [NULL|ABSENT ON NULL])</c> or
        /// <c>JSON_ARRAY(v, â€¦ [NULL|ABSENT ON NULL])</c> constructor (issue #958). The <c>ABSENT ON NULL</c> clause
        /// travels as the marker argument <see cref="JsonAnsiFunctions.AbsentOnNullClause.Marker"/>; SQLite's comma
        /// pairs with no clause rewind so the ordinary argument list reads them.
        /// </summary>
        /// <param name="name">The upper-case function name.</param>
        /// <param name="call">The call node.</param>
        /// <returns><see langword="true"/> when the call was read here.</returns>
        private bool TryReadJsonAnsiConstructor(string name, out Node call)
        {
            call = null!;
            int start = _pos;
            try
            {
                var args = new List<Node>();
                bool ansiSyntax = false;
                SkipWhitespace();
                while (_pos < text.Length && text[_pos] != ')')
                {
                    if (name == "JSON_OBJECT")
                    {
                        ReadKeyword("KEY");
                        var key = ParseExpression(0);
                        SkipWhitespace();
                        bool value = ReadKeyword("VALUE");
                        if (!value && _pos < text.Length && text[_pos] == ':')
                        {
                            _pos++;
                            value = true;
                        }

                        if (!value)
                        {
                            _pos = start;
                            return false;
                        }

                        ansiSyntax = true;
                        args.Add(key);
                    }

                    args.Add(ParseExpression(0));
                    SkipWhitespace();
                    if (_pos < text.Length && text[_pos] == ',')
                    {
                        _pos++;
                        continue;
                    }

                    break;
                }

                bool clause = ReadJsonNullClause(out bool absent);
                Expect(')');
                if (!ansiSyntax && !clause)
                {
                    _pos = start;
                    return false;
                }

                if (absent)
                {
                    args.Add(new Literal(JsonAnsiFunctions.AbsentOnNullClause.Marker));
                }

                call = new Call(name, [.. args]);
                return true;
            }
            catch (ParseFailure)
            {
                _pos = start;
                call = null!;
                return false;
            }
        }

        /// <summary>
        /// Reads a <c>NULL ON NULL</c> or <c>ABSENT ON NULL</c> clause of a JSON constructor or aggregate (issue #958).
        /// </summary>
        /// <param name="absent">Whether the clause was <c>ABSENT ON NULL</c>.</param>
        /// <returns><see langword="true"/> when a clause was read.</returns>
        private bool ReadJsonNullClause(out bool absent)
        {
            absent = false;
            int start = _pos;
            if (ReadKeyword("NULL") && ReadKeyword("ON") && ReadKeyword("NULL"))
            {
                return true;
            }

            _pos = start;
            if (ReadKeyword("ABSENT") && ReadKeyword("ON") && ReadKeyword("NULL"))
            {
                absent = true;
                return true;
            }

            _pos = start;
            return false;
        }

        /// <summary>
        /// Reads the clause word of a <c>JSON_EXISTS</c> <c>ON ERROR</c> clause (issue #958): <c>TRUE</c>,
        /// <c>FALSE</c>, <c>UNKNOWN</c> or <c>ERROR</c>.
        /// </summary>
        /// <returns>The clause word, or <see langword="null"/> when none starts here.</returns>
        private string? ReadExistsClause()
        {
            if (ReadKeyword("TRUE"))
            {
                return JsonAnsiFunctions.ClauseTrue;
            }

            if (ReadKeyword("FALSE"))
            {
                return JsonAnsiFunctions.ClauseFalse;
            }

            if (ReadKeyword("UNKNOWN"))
            {
                return JsonAnsiFunctions.ClauseUnknown;
            }

            return ReadKeyword("ERROR") ? JsonAnsiFunctions.ClauseError : null;
        }

        /// <summary>
        /// Reads the clause word of a <c>JSON_VALUE</c>/<c>JSON_QUERY</c> <c>ON EMPTY</c> or <c>ON ERROR</c> clause
        /// (issue #958): <c>ERROR</c>, <c>NULL</c> or <c>DEFAULT &lt;expr&gt;</c>.
        /// </summary>
        /// <param name="defaultValue">The <c>DEFAULT</c> expression, or <see langword="null"/> for the other clauses.</param>
        /// <returns>The clause word, or <see langword="null"/> when none starts here.</returns>
        private string? ReadOnClause(out Node? defaultValue)
        {
            defaultValue = null;
            if (ReadKeyword("ERROR"))
            {
                return JsonAnsiFunctions.ClauseError;
            }

            if (ReadKeyword("NULL"))
            {
                return JsonAnsiFunctions.ClauseNull;
            }

            if (!ReadKeyword("DEFAULT"))
            {
                return null;
            }

            defaultValue = ParseExpression(0);
            return JsonAnsiFunctions.ClauseDefault;
        }

        /// <summary>
        /// Reads a <c>JSON_QUERY</c> wrapper clause (issue #958): <c>WITH [CONDITIONAL] [ARRAY] WRAPPER</c> or
        /// <c>WITHOUT [ARRAY] WRAPPER</c>.
        /// </summary>
        /// <param name="wrapper">The wrapper word the evaluator reads.</param>
        /// <returns><see langword="true"/> when a wrapper clause was read.</returns>
        private bool ReadJsonWrapper(out string wrapper)
        {
            wrapper = JsonAnsiFunctions.WithoutWrapper;
            if (ReadKeyword("WITHOUT"))
            {
                ReadKeyword("ARRAY");
                ReadKeyword("WRAPPER");
                return true;
            }

            if (!ReadKeyword("WITH"))
            {
                return false;
            }

            bool conditional = ReadKeyword("CONDITIONAL");
            ReadKeyword("ARRAY");
            ReadKeyword("WRAPPER");
            wrapper = conditional ? JsonAnsiFunctions.ConditionalWrapper : JsonAnsiFunctions.WithWrapper;
            return true;
        }

        /// <summary>
        /// Reads the data type of a <c>RETURNING</c> clause (issue #958): one or two words (<c>INT</c>,
        /// <c>DOUBLE PRECISION</c>, <c>CHARACTER VARYING</c>) with an optional parenthesised length or precision
        /// (<c>VARCHAR(20)</c>, <c>DECIMAL(10, 2)</c>), up to the next clause keyword or the closing parenthesis.
        /// </summary>
        /// <returns>The data type as written, trimmed.</returns>
        private string ReadJsonReturningType()
        {
            SkipWhitespace();
            int typeStart = _pos;
            int i = _pos;
            int depth = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    if (depth == 0)
                    {
                        break;
                    }

                    depth--;
                }
                else if (depth == 0 && (c == ',' || JsonAnsiFunctions.StartsClauseKeyword(text, i)))
                {
                    break;
                }

                i++;
            }

            string type = text[typeStart..i].Trim();
            _pos = i;
            SkipWhitespace();
            return type;
        }

        /// <summary>
        /// Reads the ANSI SQL function syntax whose arguments are separated by keywords rather than commas:
        /// <c>SUBSTRING(x FROM a [FOR b])</c>, <c>TRIM([BOTH|LEADING|TRAILING] [chars] FROM x)</c>,
        /// <c>POSITION(needle IN haystack)</c> and <c>EXTRACT(field FROM x)</c>. Rewritten onto the engine's own
        /// functions (<c>SUBSTR</c>, <c>TRIM</c>/<c>LTRIM</c>/<c>RTRIM</c>, <c>INSTR</c>, <c>EXTRACT</c>); a call
        /// written with commas returns <see langword="false"/> after rewinding so the comma path reads it.
        /// </summary>
        private bool TryReadStandardCall(string name, out Node call)
        {
            call = null!;
            int start = _pos;
            try
            {
                SkipWhitespace();
                switch (name)
                {
                    case SubstringFunction:
                    {
                        var value = ParseExpression(0);
                        SkipWhitespace();
                        if (!ReadKeyword("FROM"))
                        {
                            throw new ParseFailure();
                        }

                        var from = ParseExpression(0);
                        SkipWhitespace();
                        var args = new List<Node> { value, from };
                        if (ReadKeyword("FOR"))
                        {
                            args.Add(ParseExpression(0));
                        }

                        Expect(')');
                        call = new Call("SUBSTR", [.. args]);
                        return true;
                    }

                    case "TRIM":
                    {
                        string? mode = null;
                        if (ReadKeyword("LEADING"))
                        {
                            mode = LtrimFunction;
                        }
                        else if (ReadKeyword("TRAILING"))
                        {
                            mode = RtrimFunction;
                        }
                        else if (ReadKeyword("BOTH"))
                        {
                            mode = "TRIM";
                        }

                        if (mode is not null)
                        {
                            Node? chars = null;
                            if (!ReadKeyword("FROM"))
                            {
                                chars = ParseExpression(0);
                                SkipWhitespace();
                                if (!ReadKeyword("FROM"))
                                {
                                    throw new ParseFailure();
                                }
                            }

                            var target = ParseExpression(0);
                            Expect(')');
                            call = chars is null ? new Call(mode, [target]) : new Call(mode, [target, chars]);
                            return true;
                        }

                        var first = ParseExpression(0);
                        SkipWhitespace();
                        if (!ReadKeyword("FROM"))
                        {
                            throw new ParseFailure();
                        }

                        var trimmed = ParseExpression(0);
                        Expect(')');
                        call = new Call("TRIM", [trimmed, first]);
                        return true;
                    }

                    case "POSITION":
                    {
                        var needle = ParseExpression(0);
                        SkipWhitespace();
                        if (!ReadKeyword("IN"))
                        {
                            throw new ParseFailure();
                        }

                        var haystack = ParseExpression(0);
                        Expect(')');
                        call = new Call("INSTR", [haystack, needle]);
                        return true;
                    }

                    case ExtractFunction:
                    {
                        SkipWhitespace();
                        if (_pos >= text.Length || !char.IsLetter(text[_pos]))
                        {
                            throw new ParseFailure();
                        }

                        var field = ReadWord().ToUpperInvariant();
                        SkipWhitespace();
                        if (!ReadKeyword("FROM"))
                        {
                            throw new ParseFailure();
                        }

                        var source = ParseExpression(0);
                        Expect(')');
                        call = new Call(ExtractFunction, [new Literal(field), source]);
                        return true;
                    }

                    default:
                        return false;
                }
            }
            catch (ParseFailure)
            {
                _pos = start;
                return false;
            }
        }

        /// <summary>
        /// Reads the sequence name after <c>NEXT VALUE FOR</c>: <c>seq</c> or schema-qualified <c>sales.seq</c>, each part
        /// bare or quoted, joined with a dot Ã¢â‚¬â€ the flat name <c>CREATE SEQUENCE sales.seq</c> registers (issue #874).
        /// </summary>
        private string ReadSequenceName()
        {
            var (name, _) = ReadIdentifier();
            int afterName = _pos;
            SkipWhitespace();
            if (_pos < text.Length && text[_pos] == '.')
            {
                _pos++;
                SkipWhitespace();
                var (local, _) = ReadIdentifier();
                return name + "." + local;
            }

            _pos = afterName;
            return name;
        }

        /// <summary>
        /// Issue #1034: reads a bracketed vector literal Ã¢â‚¬â€ <c>[1, 0, 0]</c>, the text form of a VECTOR value Ã¢â‚¬â€ and
        /// advances past it. Returns <see langword="false"/> (position untouched) for anything else, so
        /// <c>[name]</c> is still the bracketed identifier it was: only a comma-separated list of numbers is a vector.
        /// </summary>
        /// <param name="vector">The parsed elements.</param>
        /// <returns><see langword="true"/> when a vector literal was read.</returns>
        private bool TryReadVectorLiteral(out float[]? vector)
        {
            vector = null;
            int close = text.IndexOf(']', _pos + 1);
            if (close < 0)
            {
                return false;
            }

            var content = text[(_pos + 1)..close];
            if (!content.Contains(','))
            {
                return false;
            }

            var parts = content.Split(',');
            var values = new float[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!float.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]))
                {
                    return false;
                }
            }

            _pos = close + 1;
            vector = values;
            return true;
        }

        private Column ReadColumn()
        {
            var (first, firstQuoted) = ReadIdentifier();
            SkipWhitespace();
            if (_pos < text.Length && text[_pos] == '.')
            {
                _pos++;
                SkipWhitespace();
                var (second, secondQuoted) = ReadIdentifier();
                return new Column(first, second, secondQuoted);
            }

            return new Column(null, first, firstQuoted);
        }

        private (string Name, bool DoubleQuoted) ReadIdentifier()
        {
            if (_pos >= text.Length)
            {
                throw new ParseFailure();
            }

            char open = text[_pos];
            char close = open switch { '[' => ']', '"' => '"', '`' => '`', _ => '\0' };
            if (close != '\0')
            {
                // A doubled closing quote inside a quoted name is one quote of the name ("a""b" is a"b, `a``b` is a`b);
                // brackets have no escape. Ending at the first closer read "a""b" as a and then failed on the rest.
                int end = _pos + 1;
                bool doubled = false;
                while (true)
                {
                    end = text.IndexOf(close, end);
                    if (end < 0)
                    {
                        throw new ParseFailure();
                    }

                    if (close != ']' && end + 1 < text.Length && text[end + 1] == close)
                    {
                        doubled = true;
                        end += 2;
                        continue;
                    }

                    break;
                }

                var name = text[(_pos + 1)..end];
                if (doubled)
                {
                    name = name.Replace(new string(close, 2), close.ToString(), StringComparison.Ordinal);
                }

                _pos = end + 1;
                return (name, open == '"');
            }

            if (!(char.IsLetter(open) || open == '_'))
            {
                throw new ParseFailure();
            }

            return (ReadWord(), false);
        }

        private string ReadWord()
        {
            int start = _pos;
            while (_pos < text.Length && (char.IsLetterOrDigit(text[_pos]) || text[_pos] is '_' or '$'))
            {
                _pos++;
            }

            return text[start.._pos];
        }

        /// <summary>
        /// Reads a CASE expression after its CASE keyword, to and past its END. Each part (the operand, each WHEN and
        /// THEN, the ELSE) is the text up to the next keyword of this CASE, read as an expression or a condition. CASE was
        /// not read, so an item holding one was left to callers that do not evaluate it: `CASE ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦ END AS s ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦ GROUP BY s`
        /// grouped every row together.
        /// </summary>
        private CaseExpression ReadCase()
        {
            SkipWhitespace();
            Node? operand = ReadKeyword("WHEN") ? null : ReadCasePart("WHEN", out _);
            if (operand is not null && !ReadKeyword("WHEN"))
            {
                throw new ParseFailure();
            }

            var arms = new List<(Node When, Node Then)>();
            Node? otherwise = null;
            while (true)
            {
                var when = ReadCasePart("THEN", out _);
                ReadKeyword("THEN");
                var then = ReadCasePart("WHEN|ELSE|END", out var next);
                arms.Add((when, then));
                ReadKeyword(next);
                if (next == "WHEN")
                {
                    continue;
                }

                if (next == "ELSE")
                {
                    otherwise = ReadCasePart("END", out _);
                    ReadKeyword("END");
                }

                return new CaseExpression(operand, [.. arms], otherwise);
            }
        }

        /// <summary>
        /// Reads the text from here to the first of <paramref name="stops"/> (keywords separated by <c>|</c>) that belongs
        /// to this CASE: outside quotes, parentheses and any nested CASE ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦ END. Stops there, without consuming it.
        /// </summary>
        private Node ReadCasePart(string stops, out string stop)
        {
            var keywords = stops.Split('|');
            int start = _pos;
            int nested = 0;
            int i = _pos;
            while (NextCaseWord(ref i) is { } word)
            {
                if (word == "CASE")
                {
                    nested++;
                }
                else if (nested > 0 && word == "END")
                {
                    nested--;
                }
                else if (nested == 0 && Array.IndexOf(keywords, word) >= 0)
                {
                    var part = text[start..(i - word.Length)].Trim();
                    if (part.Length == 0 || !TryParse(part, out var node))
                    {
                        throw new ParseFailure();
                    }

                    stop = word;
                    _pos = i - word.Length;
                    return node;
                }
            }

            throw new ParseFailure();
        }

        /// <summary>
        /// The next word at parenthesis depth zero from <paramref name="i"/>, in upper case, skipping quotes and what is
        /// in parentheses; <paramref name="i"/> moves past it. <see langword="null"/> at the end of the text or at a
        /// closing parenthesis that ends the enclosing expression.
        /// </summary>
        private string? NextCaseWord(ref int i)
        {
            int depth = 0;
            while (i < text.Length)
            {
                if (TrySkipNonWord(ref i, ref depth, out bool closed))
                {
                    if (closed)
                    {
                        return null;
                    }

                    continue;
                }

                int end = WordEnd(i);
                var word = text[i..end];
                i = end;
                if (depth == 0 && char.IsLetter(word[0]))
                {
                    return word.ToUpperInvariant();
                }
            }

            return null;
        }

        /// <summary>
        /// Steps <paramref name="i"/> past what does not start a word: a quoted literal or identifier, a parenthesis
        /// (counted in <paramref name="depth"/>; <paramref name="closed"/> when it closes the enclosing expression), or
        /// any other character. <see langword="false"/> at a word, which is left for the caller.
        /// </summary>
        private bool TrySkipNonWord(ref int i, ref int depth, out bool closed)
        {
            closed = false;
            int at = i;
            if (ConditionCompiler.SkipQuoted(text, ref at))
            {
                i = at + 1;
                return true;
            }

            char c = text[i];
            if (c is '(' or ')')
            {
                depth += c == '(' ? 1 : -1;
                closed = depth < 0;
                i++;
                return true;
            }

            if (WordEnd(i) == i)
            {
                i++;
                return true;
            }

            return false;
        }

        /// <summary>The end of the word (letters, digits, <c>_ . $</c>) starting at <paramref name="start"/>.</summary>
        private int WordEnd(int start)
        {
            int end = start;
            while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '.' or '$'))
            {
                end++;
            }

            return end;
        }

        private bool ReadKeyword(string keyword)
        {
            if (_pos + keyword.Length <= text.Length &&
                text.AsSpan(_pos, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase) &&
                (_pos + keyword.Length == text.Length || !char.IsLetterOrDigit(text[_pos + keyword.Length])))
            {
                _pos += keyword.Length;
                SkipWhitespace();
                return true;
            }

            return false;
        }

        /// <summary>
        /// A blob literal, <c>X'0A0B'</c>: an even number of hex digits between the quotes, as SQLite reads it. Anything
        /// else is refused with SQLite's "unrecognized token"; read as a column, it matched no row.
        /// </summary>
        private byte[] ReadBlobLiteral()
        {
            int start = _pos - 1;
            var digits = ReadStringLiteral();
            if (digits.Length % 2 != 0 || digits.AsSpan().ContainsAnyExcept(HexDigits))
            {
                throw new InvalidOperationException($"unrecognized token: \"{text[start.._pos]}\"");
            }

            return Convert.FromHexString(digits);
        }

        private string ReadStringLiteral()
        {
            var sb = new StringBuilder();
            _pos++;   // opening quote
            while (_pos < text.Length)
            {
                char c = text[_pos++];
                if (c != '\'')
                {
                    sb.Append(c);
                    continue;
                }

                if (_pos < text.Length && text[_pos] == '\'')
                {
                    sb.Append('\'');   // '' is one quote
                    _pos++;
                    continue;
                }

                return sb.ToString();
            }

            throw new ParseFailure();   // unterminated literal
        }

        private Literal ReadNumber()
        {
            // A hexadecimal integer (0x10, 0XFF): SQLite reads it as a 64-bit two's-complement integer, so
            // 0xFFFFFFFFFFFFFFFF is -1, and refuses one of more than 16 digits. It was read as 0 followed by a word.
            if (text[_pos] == '0' && _pos + 2 < text.Length && text[_pos + 1] is 'x' or 'X' && char.IsAsciiHexDigit(text[_pos + 2]))
            {
                int digits = _pos + 2;
                int end = digits;
                while (end < text.Length && char.IsAsciiHexDigit(text[end]))
                {
                    end++;
                }

                if (end - digits > 16 || (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] is '_' or '.')))
                {
                    throw new ParseFailure();
                }

                _pos = end;
                return new Literal(unchecked((long)ulong.Parse(text.AsSpan(digits, end - digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)));
            }

            int start = _pos;
            bool isReal = false;
            while (_pos < text.Length && (char.IsAsciiDigit(text[_pos]) || text[_pos] == '.'))
            {
                isReal |= text[_pos] == '.';
                _pos++;
            }

            if (_pos < text.Length && text[_pos] is 'e' or 'E')
            {
                isReal = true;
                _pos++;
                if (_pos < text.Length && text[_pos] is '+' or '-')
                {
                    _pos++;
                }

                while (_pos < text.Length && char.IsAsciiDigit(text[_pos]))
                {
                    _pos++;
                }
            }

            var span = text.AsSpan(start, _pos - start);
            if (!isReal && long.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
            {
                return new Literal(l);
            }

            return double.TryParse(span, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                ? new Literal(d)
                : throw new ParseFailure();
        }

        private void Expect(char c)
        {
            SkipWhitespace();
            if (_pos >= text.Length || text[_pos] != c)
            {
                throw new ParseFailure();
            }

            _pos++;
        }

        private void SkipWhitespace()
        {
            while (_pos < text.Length && char.IsWhiteSpace(text[_pos]))
            {
                _pos++;
            }
        }
    }

    // ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ Evaluation ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬

    private static object? Eval(Node node, RowView row) => node switch
    {
        Literal literal => literal.Value,
        Column column => ResolveColumn(row, column),
        Call call => InvokeFunction(call, row),
        Cast cast => CastValue(Eval(cast.Operand, row), cast.TypeName),
        Binary binary => EvalBinaryNode(binary, row),
        Collate collate => Eval(collate.Operand, row),
        Negate negate => EvalBinary("-", 0L, Eval(negate.Operand, row)),
        CaseExpression caseExpression => EvalCase(caseExpression, row),
        Predicate predicate => predicate.Condition.EvaluateRow(row) switch
        {
            true => 1L,
            false => 0L,
            null => null,
        },
        _ => null,
    };

    /// <summary>
    /// Evaluates a binary node, honouring a <c>COLLATE NOCASE</c> on either operand for the comparison operators
    /// (<c>'a' = 'A' COLLATE NOCASE</c> is 1; on an arithmetic operand the collation changes nothing).
    /// </summary>
    private static object? EvalBinaryNode(Binary binary, RowView row)
    {
        bool noCase = false;
        bool rTrim = false;
        var leftNode = UnwrapCollation(binary.Left, ref noCase, ref rTrim);
        var rightNode = UnwrapCollation(binary.Right, ref noCase, ref rTrim);
        var left = Eval(leftNode, row);
        var right = Eval(rightNode, row);
        if (binary.Op is "=" or "==" or "!=" or "<>" or "<" or "<=" or ">" or ">=")
        {
            var (effectiveNoCase, effectiveRTrim) = EffectiveComparisonCollation(leftNode, rightNode, row, noCase, rTrim);

            // RTRIM compares text as BINARY does once trailing whitespace is dropped: 'a ' = 'a' COLLATE RTRIM is true.
            if (effectiveRTrim && left is string leftText && right is string rightText)
            {
                left = leftText.TrimEnd();
                right = rightText.TrimEnd();
            }

            return CompareNodeValues(binary.Op, leftNode, left, rightNode, right, effectiveNoCase);
        }

        return EvalBinary(binary.Op, left, right);
    }

    /// <summary>The value of a comparison node as SQLite answers it: 1, 0, or NULL when either side is NULL.</summary>
    private static object? CompareNodeValues(
        string op, Node leftNode, object? left, Node rightNode, object? right, bool noCase)
    {
        if (!TryCompareWithAffinity(
                left, AffinityForNode(leftNode, left), right, AffinityForNode(rightNode, right), noCase, out var c))
        {
            return null;
        }

        bool holds = op switch
        {
            "=" or "==" => c == 0,
            "!=" or "<>" => c != 0,
            "<" => c < 0,
            "<=" => c <= 0,
            ">" => c > 0,
            _ => c >= 0,
        };
        return holds ? 1L : 0L;
    }

    /// <summary>
    /// The comparison affinity of an operand node: a column takes the affinity of its value, a COLLATE wrapper its
    /// operand's, and any other expression ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â a literal, a computed value, a CAST, a function call ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â none.
    /// </summary>
    private static CompareAffinity AffinityForNode(Node? node, object? value) => node switch
    {
        Collate collate => AffinityForNode(collate.Operand, value),
        Column => InferAffinityFromValue(value),
        _ => CompareAffinity.None,
    };

    private static Node UnwrapCollation(Node node, ref bool noCase, ref bool rTrim)
    {
        while (node is Collate collate)
        {
            noCase |= collate.NoCase;
            rTrim |= collate.RTrim;
            node = collate.Operand;
        }

        return node;
    }

    /// <summary>
    /// Compares two values with a comparison collation: <c>NOCASE</c> compares two text operands case-insensitively
    /// (every other pair keeps <see cref="TryCompare"/>'s numeric and class rules). Returns <c>false</c> when either
    /// side is NULL.
    /// </summary>
    internal static bool TryCompareCollated(object? left, object? right, bool noCase, out int comparison)
        => TryCompare(left, right, noCase, out comparison);

    private static object? EvalCase(CaseExpression caseExpression, RowView row)
    {
        bool hasOperand = caseExpression.Operand is not null;
        var operand = hasOperand ? Eval(caseExpression.Operand!, row) : null;
        foreach (var (when, then) in caseExpression.Arms)
        {
            var test = Eval(when, row);
            bool matched;
            if (hasOperand)
            {
                var (noCase, rTrim) = EffectiveComparisonCollation(caseExpression.Operand, when, row);
                var leftOperand = operand;
                var rightTest = test;
                if (rTrim && leftOperand is string leftText && rightTest is string rightText)
                {
                    leftOperand = leftText.TrimEnd();
                    rightTest = rightText.TrimEnd();
                }

                matched = leftOperand is not null && TryCompareWithAffinity(
                    leftOperand,
                    AffinityForNode(caseExpression.Operand, leftOperand),
                    rightTest,
                    AffinityForNode(when, rightTest),
                    noCase,
                    out var comparison) && comparison == 0;
            }
            else
            {
                matched = SqlBooleanValue.IsTrue(test);
            }
            if (matched)
            {
                return Eval(then, row);
            }
        }

        return caseExpression.Otherwise is null ? null : Eval(caseExpression.Otherwise, row);
    }

    private static object? ResolveColumn(RowView row, Column column) => row.Resolve(column);

    /// <summary>
    /// A predicate evaluation view over either a materialised dictionary row or a <see cref="StructRow"/> with the
    /// table's column-name-to-ordinal map. The compiled condition tree evaluates directly from a StructRow without
    /// allocating a dictionary per row (Spec 019 T023, #1136).
    /// </summary>
    private readonly struct RowView
    {
        private readonly Dictionary<string, object>? _dictionary;
        private readonly StructRow _structRow;
        private readonly Dictionary<string, int>? _columns;
        private readonly Func<string, CollationType>? _collationOf;

        private RowView(Dictionary<string, object> row, Func<string, CollationType>? collationOf)
        {
            _dictionary = row;
            _structRow = default;
            _columns = null;
            _collationOf = collationOf;
        }

        private RowView(StructRow row, Dictionary<string, int> columns, Func<string, CollationType>? collationOf)
        {
            _dictionary = null;
            _structRow = row;
            _columns = columns;
            _collationOf = collationOf;
        }

        public static RowView FromDictionary(Dictionary<string, object> row, Func<string, CollationType>? collationOf = null) =>
            new(row, collationOf);

        public static RowView FromStructRow(
            StructRow row, Dictionary<string, int> columns, Func<string, CollationType>? collationOf = null) =>
            new(row, columns, collationOf);

        /// <summary>The collation declared by the column this row's schema names, or BINARY when unknown.</summary>
        public CollationType CollationOf(string columnName) =>
            _collationOf?.Invoke(columnName) ?? CollationType.Binary;

        public object? Resolve(Column column)
        {
            if (_dictionary is { } row)
            {
                if (column.Qualifier is not null && row.TryGetValue($"{column.Qualifier}.{column.Name}", out var qualified))
                {
                    return Normalize(qualified);
                }

                if (row.TryGetValue(column.Name, out var exact))
                {
                    return Normalize(exact);
                }

                foreach (var (key, value) in row)
                {
                    if (key.Equals(column.Name, StringComparison.OrdinalIgnoreCase) ||
                        key.EndsWith("." + column.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        return Normalize(value);
                    }
                }

                return column.DoubleQuoted && column.Qualifier is null ? column.Name : null;
            }

            if (_columns is { } columns)
            {
                if (column.Qualifier is not null &&
                    columns.TryGetValue($"{column.Qualifier}.{column.Name}", out var qualifiedIndex))
                {
                    return Normalize(_structRow.GetValueBoxed(qualifiedIndex));
                }

                if (columns.TryGetValue(column.Name, out var index))
                {
                    return Normalize(_structRow.GetValueBoxed(index));
                }
            }

            return column.DoubleQuoted && column.Qualifier is null ? column.Name : null;
        }
    }

    private static object? Normalize(object? value) => value is DBNull ? null : value;

    private static object? InvokeFunction(Call call, RowView row)
    {
        var args = new object?[call.Args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            args[i] = Eval(call.Args[i], row);
        }

        // NULLIF and the scalar MIN/MAX compare their evaluated arguments by storage class without affinity ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â
        // NULLIF('1', 1) is the text '1', NULLIF(id, '1') on an INTEGER column is the integer 1, and max(id, '1') picks
        // the text '1' because text sorts after numbers.
        var name = call.Name.ToUpperInvariant();
        if (name == "NULLIF" && args.Length == 2)
        {
            var leftValue = Normalize(args[0]);
            var rightValue = Normalize(args[1]);
            if (leftValue is null || rightValue is null)
            {
                return leftValue;
            }

            return TryCompare(leftValue, rightValue, out var comparison) && comparison == 0
                ? null
                : leftValue;
        }

        if (name is "MIN" or "MAX" && args.Length >= 2)
        {
            return MinMaxScalar(name, args);
        }

        return InvokeScalarFunction(call.Name, args);
    }

    /// <summary>
    /// Scalar <c>min(a, b, ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦)</c> / <c>max(a, b, ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦)</c>: NULL when any argument is NULL, otherwise the smallest or
    /// largest argument by SQLite's storage-class comparison (arguments have no column affinity), returned as the
    /// value it picked ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â so <c>max('1', 1)</c> is the text '1' and <c>min('1', 1)</c> the integer 1.
    /// </summary>
    private static object? MinMaxScalar(string name, object?[] args)
    {
        if (Array.Exists(args, static value => value is null))
        {
            return null;
        }

        int bestIndex = 0;
        for (int i = 1; i < args.Length; i++)
        {
            if (TryCompare(args[i], args[bestIndex], out var comparison) &&
                ((name == "MIN" && comparison < 0) || (name == "MAX" && comparison > 0)))
            {
                bestIndex = i;
            }
        }

        return args[bestIndex];
    }

    /// <summary>
    /// Evaluates one of SQLite's scalar functions over already-evaluated arguments. Returns <c>false</c> for a name
    /// this evaluator does not implement. Shared with the AST executor so both paths agree.
    /// </summary>
    /// <param name="upperName">The upper-case function name.</param>
    /// <param name="args">The evaluated arguments.</param>
    /// <param name="result">The function result (<c>null</c> is SQL NULL).</param>
    internal static bool TryInvokeScalarFunction(string upperName, object?[] args, out object? result)
    {
        result = null;
        if (!ScalarFunctions.Contains(upperName) || (upperName is "MIN" or "MAX" && args.Length < 2))
        {
            return false;
        }

        for (int i = 0; i < args.Length; i++)
        {
            args[i] = Normalize(args[i]);
        }

        result = InvokeScalarFunction(upperName, args);
        return true;
    }

    /// <summary>
    /// The aggregates a SELECT without FROM can hold, answered over the one row such a SELECT has.
    /// </summary>
    private static readonly FrozenSet<string> SingleRowAggregates = new HashSet<string>(StringComparer.Ordinal)
    {
        "COUNT", "SUM", "AVG", "MIN", "MAX", "TOTAL", "GROUP_CONCAT", "STRING_AGG",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Whether <paramref name="upperName"/> called with <paramref name="argumentCount"/> arguments is an aggregate in
    /// a SELECT without FROM. <c>min</c> and <c>max</c> with two or more arguments are the scalar functions.
    /// </summary>
    /// <param name="upperName">The upper-case function name.</param>
    /// <param name="argumentCount">The number of arguments, <c>*</c> counting as none.</param>
    internal static bool IsSingleRowAggregate(string upperName, int argumentCount)
        => SingleRowAggregates.Contains(upperName) && !(upperName is "MIN" or "MAX" && argumentCount > 1);

    /// <summary>
    /// An aggregate over the one row a SELECT without FROM has, as SQLite answers it: <c>count(*)</c> is 1 and
    /// <c>count(x)</c> 1 or 0; <c>sum(x)</c> is x as a number, an integer staying an integer, and NULL for NULL;
    /// <c>total(x)</c> is that as a real, 0.0 for NULL; <c>avg(x)</c> is x as a real; <c>min(x)</c> and <c>max(x)</c>
    /// are x; <c>group_concat(x)</c> and <c>string_agg(x, sep)</c> are x as text.
    /// </summary>
    /// <param name="upperName">The upper-case function name, one <see cref="IsSingleRowAggregate"/> accepts.</param>
    /// <param name="args">The evaluated arguments; none for <c>count(*)</c>.</param>
    /// <returns>The aggregate's value (<c>null</c> is SQL NULL).</returns>
    internal static object? EvaluateSingleRowAggregate(string upperName, object?[] args)
    {
        var (min, max) = upperName switch
        {
            "COUNT" => (0, 1),
            "GROUP_CONCAT" => (1, 2),
            "STRING_AGG" => (2, 2),
            _ => (1, 1),
        };

        if (args.Length < min || args.Length > max)
        {
            throw new InvalidOperationException($"wrong number of arguments to function {upperName.ToLowerInvariant()}()");
        }

        var value = args.Length > 0 ? Normalize(args[0]) : null;
        return upperName switch
        {
            "COUNT" => args.Length == 0 || value is not null ? 1L : 0L,
            "SUM" => SumTerm(value),
            "TOTAL" => SumTerm(value) is { } total ? Convert.ToDouble(total, CultureInfo.InvariantCulture) : 0.0,
            "AVG" => SumTerm(value) is { } average ? Convert.ToDouble(average, CultureInfo.InvariantCulture) : null,
            "MIN" or "MAX" => value is int narrow ? (long)narrow : value,
            _ => value is null ? null : ToText(value),
        };
    }

    /// <summary>
    /// A value as SQLite's sum adds it: a number as it is, text that is all an integer as that integer, and any other
    /// text or blob as the real its numeric prefix spells (0.0 when it has none).
    /// </summary>
    private static object? SumTerm(object? value) => value switch
    {
        null => null,
        string text when IsWholeNumber(text) => ToNumber(text.Trim()),
        string or byte[] => Convert.ToDouble(ToNumber(value) ?? 0L, CultureInfo.InvariantCulture),
        _ => ToNumber(value),
    };

    /// <summary>
    /// <c>hex</c>, <c>zeroblob</c>, <c>printf</c> (with its alias <c>format</c>) and <c>sync_timestamp</c>, kept out
    /// of the main switch.
    /// </summary>
    private static bool TryInvokeBlobOrFormatFunction(string name, object?[] a, out object? result)
    {
        switch (name)
        {
            case "HEX":
                // The bytes of a blob, or of a value's text in UTF-8, as upper-case hex; NULL is ''.
                RequireArguments("hex", a, 1);
                result = a[0] switch
                {
                    null => string.Empty,
                    byte[] bytes => Convert.ToHexString(bytes),
                    var v => Convert.ToHexString(Encoding.UTF8.GetBytes(ToText(v))),
                };
                return true;
            case "ZEROBLOB":
                RequireArguments("zeroblob", a, 1);
                long size = ToInteger(a[0]);
                if (size > MaxBlobLength)
                {
                    throw new InvalidOperationException("string or blob too big");
                }

                result = new byte[Math.Max(size, 0)];
                return true;
            case "PRINTF" or "FORMAT":
                result = SqlPrintf.Format(a);
                return true;
            case "SYNC_TIMESTAMP":
                // The change-tracking clock the Sync provider's triggers write: UTC ticks as a BIGINT.
                RequireArguments("sync_timestamp", a, 0);
                result = SqlFunctions.SyncTimestamp();
                return true;
            default:
                result = null;
                return false;
        }
    }

    /// <summary>
    /// Issue #1034: whether <paramref name="name"/> is one of the three vector distance functions the vector index
    /// orders by (<c>vec_distance_cosine</c>, <c>vec_distance_l2</c>, <c>vec_distance_dot</c>).
    /// </summary>
    private static bool IsVectorDistanceFunction(string name) =>
        name.Equals("VEC_DISTANCE_COSINE", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("VEC_DISTANCE_L2", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("VEC_DISTANCE_DOT", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Issue #1034: evaluates <c>vec_distance_cosine|l2|dot(a, b)</c> with the numbers the vector index orders by
    /// (<c>SharpCoreDB.VectorSearch.DistanceMetrics</c>): cosine is <c>1 - cos</c> in [0, 2], l2 is the Euclidean
    /// distance and dot is the negated dot product, so a smaller value is always the nearer row. Either operand may be
    /// the <c>float[]</c> (or blob/text) a VECTOR column returns, or the bracketed literal of the statement.
    /// </summary>
    /// <param name="name">The function name, as written.</param>
    /// <param name="a">The evaluated arguments.</param>
    /// <returns>The distance as a real, or <c>null</c> (SQL NULL) when an operand is NULL.</returns>
    private static object? VectorDistance(string name, object?[] a)
    {
        RequireArguments(name.ToLowerInvariant(), a, 2);
        if (a[0] is null || a[1] is null)
        {
            return null;
        }

        if (!DataStructures.VectorBinaryCodec.TryToVector(a[0], out var left) ||
            !DataStructures.VectorBinaryCodec.TryToVector(a[1], out var right))
        {
            throw new InvalidOperationException(
                $"{name} requires two vectors: a VECTOR column or a bracketed vector literal like [0.5, 0.25].");
        }

        if (left.Length != right.Length)
        {
            throw new InvalidOperationException($"Vector dimensions must match: {left.Length} vs {right.Length}");
        }

        // The accumulator order matches DistanceMetrics, so the scan and the vector index report the same distance.
        double dot = 0, leftSquared = 0, rightSquared = 0, squaredDifference = 0;
        for (int i = 0; i < left.Length; i++)
        {
            dot += left[i] * right[i];
            leftSquared += left[i] * left[i];
            rightSquared += right[i] * right[i];
            double difference = left[i] - right[i];
            squaredDifference += difference * difference;
        }

        switch (name.ToUpperInvariant())
        {
            case "VEC_DISTANCE_COSINE":
                {
                    double denominator = Math.Sqrt(leftSquared) * Math.Sqrt(rightSquared);

                    // A zero vector has no direction: as in DistanceMetrics it counts as orthogonal (distance 1).
                    return denominator < double.Epsilon ? 1.0 : 1.0 - (dot / denominator);
                }

            case "VEC_DISTANCE_L2":
                return Math.Sqrt(squaredDifference);
            default:
                // VEC_DISTANCE_DOT: SQLite's distance functions are smaller-is-nearer, so the dot product is negated.
                return -dot;
        }
    }

    private static object? InvokeScalarFunction(string name, object?[] a)
    {
        // Issue #1034: the vector distance functions are scalar functions of the projection, WHERE and ORDER BY on
        // the scan and AST paths, not only of the vector-index route that recognised them by name.
        if (IsVectorDistanceFunction(name))
        {
            return VectorDistance(name, a);
        }

        if (JsonSqlFunctions.IsJsonFunction(name))
        {
            return JsonSqlFunctions.Evaluate(name, a);
        }

        // Issue #958: the ANSI SQL:2023 query spellings (JSON_VALUE, JSON_QUERY, JSON_EXISTS) belong to the shared
        // surface, the same way SQLite's json1 functions do. The T-SQL profile keeps its own JSON_VALUE/JSON_QUERY
        // (lax mode, issue #1029) for every argument shape - including the one-argument JSON_QUERY(doc) SQL Server
        // answers with the document (the probe corpus pins it); the ANSI clause syntax under T-SQL is refused by the
        // T-SQL foreign-syntax guard before this point.
        if (IsTSqlProfileActive && TsqlJsonFunctions.IsTsqlJsonFunction(name))
        {
            return TsqlJsonFunctions.Evaluate(name, a);
        }

        if (JsonAnsiFunctions.IsAnsiFunction(name))
        {
            return JsonAnsiFunctions.Evaluate(name, a);
        }

        if (UlidSqlFunctions.IsUlidFunction(name))
        {
            return UlidSqlFunctions.Evaluate(name, a);
        }

        if (PostgresSqlFunctions.IsPostgresFunction(name))
        {
            return PostgresSqlFunctions.Evaluate(name, a, Connection.Value);
        }

        if (IsTSqlProfileActive && TsqlSqlFunctions.IsTsqlFunction(name))
        {
            return TsqlSqlFunctions.Evaluate(name, a, Connection.Value);
        }

        if (SqlDateTimeFunctions.IsDateTimeFunction(name))
        {
            return SqlDateTimeFunctions.Evaluate(name, a);
        }

        if (TryInvokeBlobOrFormatFunction(name, a, out var answered))
        {
            return answered;
        }

        object? Arg(int i) => i < a.Length ? a[i] : null;

        switch (name)
        {
            case "UPPER":
                return UpperValue(Arg(0));
            case "LOWER":
                return LowerValue(Arg(0));
            case "LENGTH":
                return SqliteLengthValue(Arg(0));
            case "CHARACTER_LENGTH" or "CHAR_LENGTH" or "LEN":
                // ANSI CHARACTER_LENGTH / CHAR_LENGTH and the T-SQL LEN alias of LENGTH.
                return SqliteLengthValue(Arg(0));
            case "OCTET_LENGTH":
                return Arg(0) switch
                {
                    null => null,
                    byte[] bytes => (long)bytes.Length,
                    var v => (long)Encoding.UTF8.GetByteCount(ToText(v)),
                };
            case "BIT_LENGTH":
                return Arg(0) switch
                {
                    null => null,
                    byte[] bytes => (long)bytes.Length * 8,
                    var v => (long)Encoding.UTF8.GetByteCount(ToText(v)) * 8,
                };
            case ExtractFunction:
            {
                if (a.Length != 2 || Arg(0) is null || Arg(1) is null)
                {
                    return null;
                }

                if (!SqlDateTimeFunctions.TryParseTimeValue(Arg(1), out var moment))
                {
                    return null;
                }

                return ToText(Arg(0)).Trim().ToUpperInvariant() switch
                {
                    "YEAR" => (long)moment.Year,
                    "MONTH" => (long)moment.Month,
                    "DAY" => (long)moment.Day,
                    "HOUR" => (long)moment.Hour,
                    "MINUTE" => (long)moment.Minute,
                    "SECOND" => (long)moment.Second,
                    _ => null,
                };
            }

            case "CONCAT_WS":
            {
                // SQLite 3.44+: the first argument is the separator (NULL gives NULL); NULL and empty strings among
                // the values are skipped, so concat_ws('-', 'a', '', 'b') is 'a-b' and concat_ws('-', '', '') is ''.
                if (a.Length < 2 || Arg(0) is null)
                {
                    return null;
                }

                var separator = ToText(Arg(0));
                var builder = new StringBuilder();
                bool first = true;
                for (int i = 1; i < a.Length; i++)
                {
                    if (a[i] is null)
                    {
                        continue;
                    }

                    var text = ToText(a[i]);
                    if (text.Length == 0)
                    {
                        continue;
                    }

                    if (!first)
                    {
                        builder.Append(separator);
                    }

                    builder.Append(text);
                    first = false;
                }

                return builder.ToString();
            }
            case "BITNOT":
                return Arg(0) is null ? null : ~ToInteger(Arg(0));
            case "SUBSTR" or SubstringFunction:
                if (a.Length is < 2 or > 3 || Arg(0) is null || Arg(1) is null || (a.Length == 3 && Arg(2) is null))
                {
                    return null;
                }

                return Substr(ToText(Arg(0)), ToInteger(Arg(1)), a.Length == 3 ? ToInteger(Arg(2)) : null);
            case "TRIM" or LtrimFunction or RtrimFunction:
            {
                if (Arg(0) is null || (a.Length > 1 && Arg(1) is null))
                {
                    return null;
                }

                var chars = a.Length > 1 ? ToText(Arg(1)).ToCharArray() : [' '];
                var s = ToText(Arg(0));
                return name switch
                {
                    LtrimFunction => s.TrimStart(chars),
                    RtrimFunction => s.TrimEnd(chars),
                    _ => s.Trim(chars),
                };
            }

            case "REPLACE":
                if (a.Length != 3 || Arg(0) is null || Arg(1) is null || Arg(2) is null)
                {
                    return null;
                }

                var find = ToText(Arg(1));
                return find.Length == 0 ? ToText(Arg(0)) : ToText(Arg(0)).Replace(find, ToText(Arg(2)), StringComparison.Ordinal);
            case "INSTR":
                return Arg(0) is null || Arg(1) is null
                    ? null
                    : (long)(ToText(Arg(0)).IndexOf(ToText(Arg(1)), StringComparison.Ordinal) + 1);
            case "COALESCE":
                return a.FirstOrDefault(static v => v is not null);
            case "IFNULL":
                return a.Length == 2 ? Arg(0) ?? Arg(1) : null;
            case "NULLIF":
                return a.Length == 2 && TryCompare(Arg(0), Arg(1), out var cmp) && cmp == 0 ? null : Arg(0);
            case "IIF":
            case "IF":
                if (a.Length != 3)
                {
                    return null;
                }

                return IsTrue(Arg(0)) == true ? Arg(1) : Arg(2);
            case "TYPEOF":
                return Arg(0) switch
                {
                    null => "null",
                    sbyte or byte or short or ushort or int or uint or long or ulong or bool => "integer",
                    decimal m when IsIntegralDecimal(m, out _) => "integer",
                    float or double or decimal => "real",
                    byte[] => "blob",
                    _ => "text",
                };
            case "ABS":
                return AbsValue(Arg(0));
            case "ROUND":
            {
                if (Arg(0) is null || (a.Length > 1 && Arg(1) is null))
                {
                    return null;
                }

                int digits = a.Length > 1 ? (int)Math.Clamp(ToInteger(Arg(1)), 0, 15) : 0;
                return Math.Round(ToReal(Arg(0)), digits, MidpointRounding.AwayFromZero);
            }

            case "SIGN":
                return ToNumber(Arg(0)) switch
                {
                    long l => (long)Math.Sign(l),
                    double d => (long)Math.Sign(d),
                    _ => null,
                };
            case "MIN" or "MAX":
            {
                object? best = null;
                foreach (var v in a)
                {
                    if (v is null)
                    {
                        return null;
                    }

                    if (best is null || (TryCompare(v, best, out var c) && (name == "MIN" ? c < 0 : c > 0)))
                    {
                        best = v;
                    }
                }

                return best;
            }

            case "CEIL" or "CEILING" or "FLOOR":
                // An integer stays that integer; a real is rounded to a whole real (ceil(2) is 2, ceil(1.5) is 2.0).
                return ToMathArgument(Arg(0)) switch
                {
                    long l => l,
                    double d => name == "FLOOR" ? Math.Floor(d) : Math.Ceiling(d),
                    _ => null,
                };
            case "MOD" or "POW" or "POWER":
            {
                if (ToMathArgument(Arg(0)) is not { } x || ToMathArgument(Arg(1)) is not { } y)
                {
                    return null;
                }

                double left = Convert.ToDouble(x, CultureInfo.InvariantCulture);
                double right = Convert.ToDouble(y, CultureInfo.InvariantCulture);
                return RealOrNull(name == "MOD" ? left % right : Math.Pow(left, right));
            }

            case "SQRT":
                return ToMathArgument(Arg(0)) is { } radicand
                    ? RealOrNull(Math.Sqrt(Convert.ToDouble(radicand, CultureInfo.InvariantCulture)))
                    : null;
            case "CHAR":
            {
                // NULL is code point 0 and an argument converts as an integer ('66' is B, 'x' is 0); a value that is
                // no code point gives U+FFFD, as in SQLite.
                var sb = new StringBuilder(a.Length);
                foreach (var v in a)
                {
                    long cp = v is null ? 0 : ToInteger(v);
                    sb.Append(cp is >= 0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF)
                        ? char.ConvertFromUtf32((int)cp)
                        : "\uFFFD");
                }

                return sb.ToString();
            }

            case "UNICODE":
            {
                var text = Arg(0) is null ? string.Empty : ToText(Arg(0));
                return text.Length == 0 ? null : (long)char.ConvertToUtf32(text, 0);
            }

            case "UNHEX":
            {
                if (Arg(0) is null || (a.Length > 1 && Arg(1) is null))
                {
                    return null;
                }

                string separator = a.Length > 1 ? ToText(Arg(1)) : string.Empty;
                return Unhex(ToText(Arg(0)), separator);
            }
            case "QUOTE":
                return SqlFunctions.Quote(Arg(0));
            case "GLOB":
            {
                // glob(pattern, value) is value GLOB pattern: 1 or 0, NULL when either is NULL.
                if (a.Length != 2 || Arg(0) is null || Arg(1) is null)
                {
                    return null;
                }

                return SqlGlobPattern.IsMatch(ToText(Arg(1)), ToText(Arg(0))) ? 1L : 0L;
            }
            case "LIKE":
                return Like(a);
            case "NEXT_VALUE_FOR":
                if (a.Length != 1 || Arg(0) is null)
                {
                    return null;
                }

                if (Connection.Value is not { } sequenceOwner)
                {
                    throw new InvalidOperationException(
                        $"NEXT VALUE FOR '{ToText(Arg(0))}' is only valid inside a statement.");
                }

                return sequenceOwner.NextSequenceValue(ToText(Arg(0)));
            case "CHANGES":
                return a.Length == 0 && Connection.Value is { } changed ? (long)changed.LastChanges : null;
            case "TOTAL_CHANGES":
                return a.Length == 0 && Connection.Value is { } total ? (long)total.TotalChanges : null;
            case "LAST_INSERT_ROWID":
                return a.Length == 0 && Connection.Value is { } inserted ? inserted.LastInsertRowId : null;
            case "CONCAT":
            {
                var sb = new StringBuilder();
                foreach (var v in a)
                {
                    sb.Append(ToText(v));
                }

                return sb.ToString();
            }

            default:
                return null;
        }
    }

    /// <summary>SQLite's substr(): 1-based start, a negative start counts from the end, a negative length looks back.</summary>
    private static string Substr(string s, long start, long? length)
    {
        long len = s.Length;
        long p1 = start;
        long p2 = length ?? len;
        bool negativeLength = p2 < 0;
        if (negativeLength)
        {
            p2 = -p2;
        }

        if (p1 < 0)
        {
            p1 += len;
            if (p1 < 0)
            {
                p2 += p1;
                if (p2 < 0)
                {
                    p2 = 0;
                }

                p1 = 0;
            }
        }
        else if (p1 > 0)
        {
            p1--;
        }
        else if (p2 > 0)
        {
            p2--;
        }

        if (negativeLength)
        {
            p1 -= p2;
            if (p1 < 0)
            {
                p2 += p1;
                p1 = 0;
            }
        }

        if (p1 > len)
        {
            return string.Empty;
        }

        if (p1 + p2 > len)
        {
            p2 = len - p1;
        }

        return p2 <= 0 ? string.Empty : s.Substring((int)p1, (int)p2);
    }

    /// <summary>
    /// SQLite's CAST(value AS INTEGER): text is read by its integer prefix only (<c>'1e3'</c> is 1, <c>'12.9'</c> is
    /// 12, <c>'0x10'</c> is 0), numbers are truncated toward zero, and a value with no digits is 0.
    /// </summary>
    /// <param name="value">The non-null value to cast.</param>
    /// <returns>The integer value, a <see cref="long"/>.</returns>
    private static long CastToInteger(object value) => value switch
    {
        string text => ParseIntegerPrefix(text),
        byte[] bytes => ParseIntegerPrefix(Encoding.UTF8.GetString(bytes)),
        _ => ToInteger(value),
    };

    /// <summary>
    /// The integer at the start of <paramref name="text"/> as SQLite's CAST to INTEGER reads it: optional whitespace, a
    /// sign and digits; anything after the digits (a decimal point, an exponent, other characters) is ignored, and the
    /// value saturates at the 64-bit bounds.
    /// </summary>
    /// <param name="text">The text to parse.</param>
    /// <returns>The integer prefix, or 0 when there is none.</returns>
    private static long ParseIntegerPrefix(string text)
    {
        int i = 0;
        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        bool negative = false;
        if (i < text.Length && (text[i] == '+' || text[i] == '-'))
        {
            negative = text[i] == '-';
            i++;
        }

        int digitsStart = i;
        long value = 0;
        while (i < text.Length && char.IsAsciiDigit(text[i]))
        {
            int digit = text[i] - '0';
            if (value > (long.MaxValue - digit) / 10)
            {
                return negative ? long.MinValue : long.MaxValue;
            }

            value = (value * 10) + digit;
            i++;
        }

        if (i == digitsStart)
        {
            return 0;
        }

        return negative ? -value : value;
    }

    /// <summary>Casts <paramref name="value"/> to <paramref name="typeName"/> as <c>CAST(value AS type)</c> does.</summary>
    internal static object? CastTo(object? value, string typeName) => CastValue(value, typeName);

    private static object? CastValue(object? value, string typeName)
    {
        if (value is null)
        {
            return null;
        }

        var type = typeName.ToUpperInvariant();
        return TryCastToSqliteAffinity(value, type, out var affinityValue)
            ? affinityValue
            : CastToDeclaredType(value, type, typeName);
    }

    private static bool TryCastToSqliteAffinity(object value, string type, out object? result)
    {
        // SQLite's affinity rules, by substring of the declared type name.
        if (type.Contains("INT", StringComparison.Ordinal))
        {
            result = CastToInteger(value);
            return true;
        }

        if (type.Contains("CHAR", StringComparison.Ordinal) || type.Contains("CLOB", StringComparison.Ordinal) ||
            type.Contains("TEXT", StringComparison.Ordinal))
        {
            result = ToText(value);
            return true;
        }

        if (type.Contains("BLOB", StringComparison.Ordinal))
        {
            result = value is byte[] ? value : Encoding.UTF8.GetBytes(ToText(value));
            return true;
        }

        if (type.Contains("REAL", StringComparison.Ordinal) || type.Contains("FLOA", StringComparison.Ordinal) ||
            type.Contains("DOUB", StringComparison.Ordinal))
        {
            result = ToReal(value);
            return true;
        }

        result = null;
        return false;
    }

    private static object? CastToDeclaredType(object value, string type, string typeName)
    {
        if (type == "JSON")
        {
            // Issue #1051: SQL Server's CAST(x AS json). This engine has no json data type, so the document passes
            // through as text once it is known to be well-formed â€” the form the T-SQL JSON functions read.
            return CastToJsonDocument(value);
        }

        if (type.Contains("BOOL", StringComparison.Ordinal))
        {
            return CastToBoolean(value);
        }

        if (type.Contains(TimestampKind, StringComparison.Ordinal) || type.Contains("DATETIME", StringComparison.Ordinal))
        {
            return CastToTemporal(value, TimestampKind);
        }

        if (type.StartsWith("DATE", StringComparison.Ordinal))
        {
            return CastToTemporal(value, "DATE");
        }

        if (type.StartsWith("TIME", StringComparison.Ordinal))
        {
            return CastToTemporal(value, "TIME");
        }

        if (type.Contains("NUMERIC", StringComparison.Ordinal) || type.Contains("DECIMAL", StringComparison.Ordinal) ||
            type.Contains("NUMBER", StringComparison.Ordinal))
        {
            return CastToNumeric(value, typeName);
        }

        // NUMERIC: an integer when the value is integral, otherwise a real.
        return ToNumber(value) switch
        {
            double d when double.IsInteger(d) && Math.Abs(d) < 9.2e18 => (long)d,
            var n => n,
        };
    }

    /// <summary>
    /// <c>CAST(x AS json)</c> (issue #1051): the document's text, once it is known to be well-formed JSON. SQL Server's
    /// json type holds an object or array at the root; this engine has no such type, so the text passes through after
    /// the format check and the T-SQL JSON functions read it the way they read any other document argument.
    /// </summary>
    /// <param name="value">The value being cast.</param>
    /// <returns>The document's text.</returns>
    /// <exception cref="InvalidOperationException">The text is not well-formed JSON.</exception>
    private static string CastToJsonDocument(object value)
    {
        var text = ToText(value);
        try
        {
            using var document = JsonDocument.Parse(text);
            return text;
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(IsTSqlProfileActive
                ? TsqlJsonFunctions.MalformedJsonText
                : JsonSqlFunctions.MalformedJson);
        }
    }

    /// <summary>ANSI <c>CAST(x AS BOOLEAN)</c>: TRUE/FALSE text, numbers (nonzero is true) and booleans.</summary>
    private static object CastToBoolean(object value) => value switch
    {
        bool boolean => boolean,
        sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0,
        float or double or decimal => Convert.ToDouble(value, CultureInfo.InvariantCulture) != 0,
        string text => ParseBooleanText(text) ?? throw new InvalidOperationException($"invalid BOOLEAN value: {text}"),
        _ => Convert.ToBoolean(value, CultureInfo.InvariantCulture),
    };

    private static bool? ParseBooleanText(string text) => text.Trim().ToUpperInvariant() switch
    {
        "TRUE" or "T" or "YES" or "Y" or "1" => true,
        FalseKeyword or "F" or "NO" or "N" or "0" => false,
        _ => null,
    };

    /// <summary>
    /// ANSI <c>CAST(x AS DATE | TIME | TIMESTAMP)</c>: normalizes to the ISO form (<c>yyyy-MM-dd</c>,
    /// <c>HH:mm:ss</c>, <c>yyyy-MM-dd HH:mm:ss</c>) and refuses text that is not a valid value of that kind.
    /// </summary>
    private static object CastToTemporal(object value, string kind)
    {
        if (value is DateTime dateTime)
        {
            return FormatTemporalValue(dateTime, kind);
        }

        if (value is DateTimeOffset offset)
        {
            return FormatTemporalValue(offset.DateTime, kind);
        }

        var text = ToText(value).Trim();
        return ParseTemporalCastText(text, kind)
            ?? throw new InvalidOperationException($"invalid {kind} value: {text}");
    }

    private static string FormatTemporalValue(DateTime value, string kind)
    {
        if (kind == "DATE")
        {
            return value.ToString(IsoDateFormat, CultureInfo.InvariantCulture);
        }

        if (kind == "TIME")
        {
            return value.ToString(IsoTimeFormat, CultureInfo.InvariantCulture);
        }

        return value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    private static string? ParseTemporalCastText(string text, string kind)
    {
        if (TryNormalizeDateTimeLiteral(kind, text, out var normalized))
        {
            return (string?)normalized;
        }

        // A timestamp casts to its date or time part. issue #922: the UTC instant it denotes ('Ã¢â‚¬Â¦Z' and offsets
        // included) Ã¢â‚¬â€ DateTimeStyles.None read the text as local time and could even roll a date over.
        if (kind is "DATE" or "TIME" &&
            SqlLiteralFormatter.TryParseUtc(text, out var parsed))
        {
            return FormatTemporalValue(parsed, kind);
        }

        if (kind == TimestampKind &&
            DateTime.TryParseExact(text, IsoDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            return dateOnly.ToString("yyyy-MM-dd 00:00:00", CultureInfo.InvariantCulture);
        }

        return null;
    }

    /// <summary>
    /// ANSI <c>CAST(x AS NUMERIC(p,s) | DECIMAL(p,s))</c>: rounds to the declared scale (half away from zero) and
    /// keeps the scale's decimal; without a scale the SQLite numeric rule applies (integral values as integers).
    /// </summary>
    private static object CastToNumeric(object value, string typeName)
    {
        if (!TryReadNumericScale(typeName, out var scale))
        {
            return ToNumber(value) switch
            {
                double d when double.IsInteger(d) && Math.Abs(d) < 9.2e18 => (long)d,
                var n => n,
            };
        }

        var rounded = Math.Round(ToDecimalNumber(value), scale, MidpointRounding.AwayFromZero);
        return scale == 0 ? (long)decimal.Truncate(rounded) : rounded;
    }

    private static bool TryReadNumericScale(string typeName, out int scale)
    {
        scale = -1;
        int open = typeName.IndexOf('(', StringComparison.Ordinal);
        if (open < 0)
        {
            return false;
        }

        int close = typeName.IndexOf(')', open + 1);
        var spec = close > open ? typeName[(open + 1)..close] : string.Empty;
        int comma = spec.IndexOf(',', StringComparison.Ordinal);
        if (comma >= 0 &&
            int.TryParse(spec[(comma + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedScale) &&
            parsedScale is >= 0 and <= 28)
        {
            scale = parsedScale;
            return true;
        }

        scale = 0;
        return true;
    }

    private static decimal ToDecimalNumber(object value)
    {
        if (value is string text && decimal.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedNumber))
        {
            return parsedNumber;
        }

        return value switch
        {
            decimal decimalValue => decimalValue,
            sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
            float or double => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
            _ => Convert.ToDecimal(ToNumber(value) ?? 0L, CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// A binary operator over evaluated operands, as SQLite answers it: <c>+ - * / % ||</c> and the comparisons (1, 0
    /// or NULL). Shared with the AST executor so both paths agree.
    /// </summary>
    internal static object? EvaluateBinary(string op, object? left, object? right)
        => EvalBinary(op, Normalize(left), Normalize(right));

    private static object? EvalBinary(string op, object? left, object? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        // SQLite's JSON operators (issue #953): -> answers the JSON text of the selected element, ->> its SQL value.
        if (op is "->" or "->>")
        {
            return JsonSqlFunctions.EvaluateOperator(op, left, right);
        }

        if (op == "||")
        {
            return ToText(left) + ToText(right);
        }

        // T-SQL reuses + as string concatenation when either operand is character data.
        if (op == "+" && IsTSqlProfileActive && (left is string || right is string))
        {
            return ToText(left) + ToText(right);
        }

        // ANSI temporal arithmetic: date/timestamp Ãƒâ€šÃ‚Â± interval, date ÃƒÂ¢Ã‹â€ Ã¢â‚¬â„¢ date and timestamp ÃƒÂ¢Ã‹â€ Ã¢â‚¬â„¢ timestamp (intervals).
        if (SqlTemporalArithmetic.TryEvaluate(op, left, right, out var temporal))
        {
            return temporal;
        }

        // SQLite's bitwise operators: operands convert to integers (5.9 & 3 is 1); NULL answered above.
        if (op is "&" or "|" or "<<" or ">>")
        {
            long bitLeft = ToInteger(left);
            long bitRight = ToInteger(right);
            return op switch
            {
                "&" => bitLeft & bitRight,
                "|" => bitLeft | bitRight,
                "<<" => ShiftLeft(bitLeft, bitRight),
                _ => ShiftRight(bitLeft, bitRight),
            };
        }

        if (op is "=" or "==" or "!=" or "<>" or "<" or "<=" or ">" or ">=")
        {
            // As a WHERE compares (CompareCondition), as an integer: SQLite's 1 for true and 0 for false.
            if (!TryCompare(left, right, out var c))
            {
                return null;
            }

            bool holds = op switch
            {
                "=" or "==" => c == 0,
                "!=" or "<>" => c != 0,
                "<" => c < 0,
                "<=" => c <= 0,
                ">" => c > 0,
                _ => c >= 0,
            };
            return holds ? 1L : 0L;
        }

        var l = ToNumber(left);
        var r = ToNumber(right);
        if (l is long li && r is long ri)
        {
            return op switch
            {
                "+" => IntegerSum(li, ri),
                "-" => IntegerDifference(li, ri),
                "*" => IntegerProduct(li, ri),
                "/" => ri == 0 ? null : IntegerQuotient(li, ri),
                "%" => ri == 0 ? null : IntegerRemainder(li, ri),
                _ => null,
            };
        }

        double ld = ToReal(l);
        double rd = ToReal(r);
        return op switch
        {
            "+" => ld + rd,
            "-" => ld - rd,
            "*" => ld * rd,
            "/" => rd == 0 ? null : ld / rd,
            "%" => rd == 0 ? null : (double)((long)ld % (long)rd),
            _ => null,
        };
    }

    /// <summary>
    /// SQLite's integer <c>+</c>: a sum past the 64-bit range is a REAL, as in SQLite
    /// (<c>9223372036854775807 + 1</c> is 9.22337203685478e+18), where it used to wrap to a negative integer.
    /// </summary>
    private static object IntegerSum(long left, long right)
    {
        long sum = unchecked(left + right);
        return ((left ^ sum) & (right ^ sum)) < 0 ? (double)left + right : (object)sum;
    }

    /// <summary>SQLite's integer <c>-</c>: a difference past the 64-bit range is a REAL.</summary>
    private static object IntegerDifference(long left, long right)
    {
        long difference = unchecked(left - right);
        return ((left ^ right) & (left ^ difference)) < 0 ? (double)left - right : (object)difference;
    }

    /// <summary>SQLite's integer <c>*</c>: a product past the 64-bit range is a REAL.</summary>
    private static object IntegerProduct(long left, long right)
    {
        long high = Math.BigMul(left, right, out long low);
        return high != (low >> 63) ? (double)left * right : (object)low;
    }

    /// <summary>SQLite's integer <c>%</c>: any value modulo -1 is 0 (the smallest integer modulo -1 overflowed).</summary>
    private static long IntegerRemainder(long left, long right) => right == -1 ? 0L : left % right;

    /// <summary>SQLite's integer <c>/</c>: the one quotient past the range, the smallest integer over -1, is a REAL.</summary>
    private static object IntegerQuotient(long left, long right) =>
        left == long.MinValue && right == -1 ? -(double)long.MinValue : (object)(left / right);

    /// <summary>
    /// SQLite's <c>&lt;&lt;</c>: a shift of 64 or more is 0, and a negative count shifts right instead
    /// (<c>8 &lt;&lt; -1</c> is 4).
    /// </summary>
    private static long ShiftLeft(long value, long count)
    {
        if (count < 0)
        {
            return ShiftRight(value, count == long.MinValue ? 64 : -count);
        }

        return count >= 64 ? 0L : value << (int)count;
    }

    /// <summary>
    /// SQLite's <c>&gt;&gt;</c>: an arithmetic shift (a negative value keeps its sign, <c>-1 &gt;&gt; 64</c> is -1),
    /// a shift of 64 or more saturates, and a negative count shifts left instead (<c>8 &gt;&gt; -1</c> is 16).
    /// </summary>
    private static long ShiftRight(long value, long count)
    {
        if (count < 0)
        {
            return ShiftLeft(value, count == long.MinValue ? 64 : -count);
        }

        if (count >= 64)
        {
            return value < 0 ? -1L : 0L;
        }

        return value >> (int)count;
    }

    // ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ Values: numbers, truth, comparison ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬

    /// <summary>The numeric value SQLite gives a value: a <see cref="long"/> or a <see cref="double"/>; NULL stays null.</summary>
    private static object? ToNumber(object? value)
    {
        switch (value)
        {
            case null or DBNull:
                return null;
            case bool b:
                return b ? 1L : 0L;
            case sbyte or byte or short or ushort or int or uint or long:
                return Convert.ToInt64(value, CultureInfo.InvariantCulture);
            case ulong u:
                return u <= long.MaxValue ? (long)u : (double)u;
            case decimal decimalValue when IsIntegralDecimal(decimalValue, out var integer):
                // A NUMERIC column stores an integral value as an integer (SQLite's affinity, and what CAST AS NUMERIC
                // keeps); treating it as a real made `n + 1`, `abs(n)` and `typeof(n)` differ from SQLite.
                return integer;
            case float or double or decimal:
                return Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }

        // Text converts by its longest numeric prefix ('12abc' is 12, 'abc' is 0), as in SQLite.
        var m = NumericPrefix.Match(ToText(value));
        if (!m.Success)
        {
            return 0L;
        }

        var text = m.Value.Trim();
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
        {
            return l;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0L;
    }

    internal static long ToInteger(object? value) => ToNumber(value) switch
    {
        long l => l,
        double d when !double.IsNaN(d) => ClampToLong(d),
        _ => 0L,
    };

    /// <summary>Truncates a finite double to a long, saturating outside the representable range.</summary>
    /// <param name="value">The number to truncate.</param>
    /// <returns>The truncated value, or the saturated bound.</returns>
    private static long ClampToLong(double value)
    {
        if (value >= 9.2e18)
        {
            return long.MaxValue;
        }

        return value <= -9.2e18 ? long.MinValue : (long)Math.Truncate(value);
    }

    internal static double ToReal(object? value) => ToNumber(value) switch
    {
        long l => l,
        double d => d,
        _ => 0d,
    };

    /// <summary>
    /// Whether a decimal is an integral value inside the 64-bit integer range: SQLite's NUMERIC affinity stores such a
    /// value as an integer, so the evaluator reports and computes with it as a <see cref="long"/>.
    /// </summary>
    /// <param name="value">The decimal value.</param>
    /// <param name="integer">The value as a <see cref="long"/> when integral.</param>
    /// <returns><see langword="true"/> when the decimal is integral and fits a 64-bit integer.</returns>
    internal static bool IsIntegralDecimal(decimal value, out long integer)
    {
        integer = 0;
        if (value != decimal.Truncate(value) || value < long.MinValue || value > long.MaxValue)
        {
            return false;
        }

        integer = (long)value;
        return true;
    }

    /// <summary>
    /// SQLite's <c>abs(X)</c>: an integer stays an integer, a real stays a real, and text or a blob is read as a real
    /// (<c>abs('-5')</c> is 5.0, <c>abs('abc')</c> is 0.0).
    /// </summary>
    /// <param name="value">The argument.</param>
    /// <returns>The absolute value, or <see langword="null"/> for NULL.</returns>
    internal static object? AbsValue(object? value)
    {
        value = Normalize(value);
        if (value is null)
        {
            return null;
        }

        if (value is string or byte[] or float or double)
        {
            return Math.Abs(ToReal(value));
        }

        return ToNumber(value) switch
        {
            null => null,
            long l => l == long.MinValue ? throw new InvalidOperationException("integer overflow") : Math.Abs(l),
            double d => (object)Math.Abs(d),
            _ => null,
        };
    }

    /// <summary>
    /// SQLite's <c>upper(X)</c>: the value as text with ASCII letters aÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Å“z upper-cased; other characters are unchanged,
    /// as SQLite maps ASCII only (<c>upper('hÃƒÆ’Ã‚Â©llo')</c> is <c>HÃƒÆ’Ã‚Â©LLO</c>).
    /// </summary>
    /// <param name="value">The argument.</param>
    /// <returns>The upper-cased text, or <see langword="null"/> for NULL.</returns>
    internal static object? UpperValue(object? value) => value is null ? null : UpperAscii(ToText(value));

    /// <summary>
    /// SQLite's <c>lower(X)</c>: the value as text with ASCII letters AÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Å“Z lower-cased; other characters are unchanged
    /// (<c>lower('HÃƒÆ’Ã¢â‚¬Â°LLO')</c> is <c>hÃƒÆ’Ã¢â‚¬Â°llo</c>).
    /// </summary>
    /// <param name="value">The argument.</param>
    /// <returns>The lower-cased text, or <see langword="null"/> for NULL.</returns>
    internal static object? LowerValue(object? value) => value is null ? null : LowerAscii(ToText(value));

    private static string UpperAscii(string text) => string.Create(text.Length, text, static (span, source) =>
    {
        for (int i = 0; i < source.Length; i++)
        {
            char c = source[i];
            span[i] = c is >= 'a' and <= 'z' ? (char)(c - ('a' - 'A')) : c;
        }
    });

    private static string LowerAscii(string text) => string.Create(text.Length, text, static (span, source) =>
    {
        for (int i = 0; i < source.Length; i++)
        {
            char c = source[i];
            span[i] = c is >= 'A' and <= 'Z' ? (char)(c + ('a' - 'A')) : c;
        }
    });

    /// <summary>SQLite's truth of a value: NULL is unknown, otherwise its numeric value is non-zero.</summary>
    private static bool? IsTrue(object? value) => ToNumber(value) switch
    {
        null => null,
        long l => l != 0,
        double d => d != 0,
        _ => false,
    };

    private static bool IsNumeric(object value) =>
        value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal or bool;

    /// <summary>The affinity a comparison operand carries: a column takes the affinity of its value, an expression none.</summary>
    internal enum CompareAffinity
    {
        /// <summary>No affinity: a literal, a computed expression, a CAST or a parameter.</summary>
        None,

        /// <summary>INTEGER, REAL or NUMERIC affinity: a numeric column (SQLite applies NUMERIC affinity to the other side).</summary>
        Numeric,

        /// <summary>TEXT affinity: a text column (SQLite applies TEXT affinity to the other side).</summary>
        Text,
    }

    /// <summary>
    /// The affinity a resolved column value carries: numbers are a numeric column, text a text column, a blob none.
    /// SharpCoreDB stores each column in its declared type, so the value's storage class stands in for the declared
    /// affinity; NULL carries none, as in SQLite.
    /// </summary>
    /// <param name="value">The value the operand evaluated to.</param>
    /// <returns>The affinity for comparison.</returns>
    internal static CompareAffinity InferAffinityFromValue(object? value)
    {
        value = Normalize(value);
        return value switch
        {
            null => CompareAffinity.None,
            string or DateTime or DateTimeOffset or Guid => CompareAffinity.Text,
            byte[] => CompareAffinity.None,
            _ when IsNumeric(value) => CompareAffinity.Numeric,
            _ => CompareAffinity.Text,
        };
    }

    /// <summary>
    /// Compares two non-NULL values as SQLite compares two operands with the given affinities. SQLite applies the
    /// affinity of one operand to the other first: a numeric operand converts numeric-looking text to a number, a text
    /// operand converts a number to text, and two operands without affinity (two literals, or computed expressions)
    /// keep their storage classes ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â a number is always less than text, so <c>'1' = 1</c> is 0 and <c>10 &lt; '2'</c> is
    /// 1. Two text values compare by their bytes (BINARY collation, or case-insensitively with <paramref name="noCase"/>).
    /// Returns <c>false</c> when either side is NULL.
    /// </summary>
    /// <param name="left">The left value.</param>
    /// <param name="leftAffinity">The left operand's affinity.</param>
    /// <param name="right">The right value.</param>
    /// <param name="rightAffinity">The right operand's affinity.</param>
    /// <param name="noCase">Whether text compares case-insensitively (<c>COLLATE NOCASE</c>).</param>
    /// <param name="comparison">The comparison result when both sides are non-NULL.</param>
    /// <returns><see langword="true"/> when both sides are non-NULL.</returns>
    internal static bool TryCompareWithAffinity(
        object? left, CompareAffinity leftAffinity, object? right, CompareAffinity rightAffinity, bool noCase, out int comparison)
    {
        comparison = 0;
        left = Normalize(left);
        right = Normalize(right);
        if (left is null || right is null)
        {
            return false;
        }

        // SQLite's comparison affinity rules: numeric affinity beats text/none; text affinity applies to a side with
        // no affinity. A blob is never converted by an affinity.
        if (leftAffinity == CompareAffinity.Numeric && rightAffinity != CompareAffinity.Numeric)
        {
            right = ApplyNumericAffinity(right);
        }
        else if (rightAffinity == CompareAffinity.Numeric && leftAffinity != CompareAffinity.Numeric)
        {
            left = ApplyNumericAffinity(left);
        }
        else if (leftAffinity == CompareAffinity.Text && rightAffinity == CompareAffinity.None)
        {
            right = ApplyTextAffinity(right);
        }
        else if (rightAffinity == CompareAffinity.Text && leftAffinity == CompareAffinity.None)
        {
            left = ApplyTextAffinity(left);
        }

        return TryCompare(left, right, noCase, out comparison);
    }

    /// <summary>
    /// Compares two non-NULL values by SQLite storage class without applying any affinity: numbers numerically, two
    /// text values by their bytes (BINARY collation) ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â '01' is not '1' ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â and across classes numbers before text before
    /// blobs. Returns <c>false</c> when either side is NULL.
    /// </summary>
    /// <param name="left">The left value.</param>
    /// <param name="right">The right value.</param>
    /// <param name="comparison">The comparison result when both sides are non-NULL.</param>
    /// <returns><see langword="true"/> when both sides are non-NULL.</returns>
    internal static bool TryCompare(object? left, object? right, out int comparison)
        => TryCompare(left, right, noCase: false, out comparison);

    private static bool TryCompare(object? left, object? right, bool noCase, out int comparison)
    {
        comparison = 0;
        left = Normalize(left);
        right = Normalize(right);
        if (left is null || right is null)
        {
            return false;
        }

        // issue #922: a temporal value compared with date/time text compares the instants, not the two spellings Ã¢â‚¬â€
        // '2026-06-01 12:00:00.25', '2026-06-01T12:00:00.2500000Z' and the DateTime 12:00:00.25 UTC are one instant.
        if (TryCompareTemporal(left, right, out comparison))
        {
            return true;
        }

        if (left is DateTime or DateTimeOffset or Guid)
        {
            left = ToText(left);
        }

        if (right is DateTime or DateTimeOffset or Guid)
        {
            right = ToText(right);
        }

        bool leftNumeric = IsNumeric(left);
        bool rightNumeric = IsNumeric(right);
        if (leftNumeric && rightNumeric)
        {
            var l = ToNumber(left);
            var r = ToNumber(right);
            comparison = l is long li && r is long ri ? li.CompareTo(ri) : ToReal(l).CompareTo(ToReal(r));
            return true;
        }

        int leftClass = ClassOf(left, leftNumeric);
        int rightClass = ClassOf(right, rightNumeric);
        if (leftClass != rightClass)
        {
            comparison = leftClass.CompareTo(rightClass);
            return true;
        }

        if (left is byte[] lb && right is byte[] rb)
        {
            comparison = lb.AsSpan().SequenceCompareTo(rb);
            return true;
        }

        comparison = noCase
            ? Math.Sign(string.Compare(ToText(left), ToText(right), StringComparison.OrdinalIgnoreCase))
            : Math.Sign(string.CompareOrdinal(ToText(left), ToText(right)));
        return true;
    }

    /// <summary>
    /// Compares two operands as instants when at least one of them is a temporal value and the other is date/time text
    /// (issue #922). A <c>DATETIME</c> column holds a <see cref="DateTime"/>, while a parameter or a literal arrives as
    /// text Ã¢â‚¬â€ EF Core's value converter sends <c>'2026-06-01T12:00:00.2500000Z'</c>, the engine's own result text is
    /// <c>'2026-06-01 12:00:00.25'</c> Ã¢â‚¬â€ and comparing those two as strings said "not equal" for the same instant, so
    /// <c>WHERE At = @p</c> matched nothing. Returns <see langword="false"/> when either side is not temporal.
    /// </summary>
    /// <param name="left">The left value (normalized).</param>
    /// <param name="right">The right value (normalized).</param>
    /// <param name="comparison">The comparison result when both sides are temporal.</param>
    /// <returns><see langword="true"/> when both sides are temporal values.</returns>
    private static bool TryCompareTemporal(object left, object right, out int comparison)
    {
        comparison = 0;
        if (left is not (DateTime or DateTimeOffset) && right is not (DateTime or DateTimeOffset))
        {
            return false;
        }

        if (!TryAsUtcInstant(left, out var leftInstant) || !TryAsUtcInstant(right, out var rightInstant))
        {
            return false;
        }

        comparison = leftInstant.CompareTo(rightInstant);
        return true;
    }

    /// <summary>
    /// Reads an operand as the UTC instant it denotes: a <see cref="DateTime"/> or <see cref="DateTimeOffset"/> carries
    /// one, and date/time text (a parameter or a literal) is read through <see cref="SqlLiteralFormatter.TryParseUtc"/>
    /// Ã¢â‚¬â€ text without an offset is UTC, as a <c>DATETIME</c> column stores.
    /// </summary>
    /// <param name="value">The operand.</param>
    /// <param name="instant">The UTC instant.</param>
    /// <returns><see langword="true"/> when the operand denotes an instant.</returns>
    private static bool TryAsUtcInstant(object value, out DateTime instant)
    {
        switch (value)
        {
            case DateTime dateTime:
                instant = dateTime.Kind == DateTimeKind.Local
                    ? dateTime.ToUniversalTime()
                    : DateTime.SpecifyKind(dateTime, DateTimeKind.Utc);
                return true;
            case DateTimeOffset offset:
                instant = offset.UtcDateTime;
                return true;
            case string text:
                return SqlLiteralFormatter.TryParseUtc(text, out instant);
            default:
                instant = default;
                return false;
        }
    }

    /// <summary>
    /// SQLite's NUMERIC affinity on a comparison operand: text that is a well-formed number in full becomes that
    /// number ('1.0' ÃƒÂ¢Ã¢â‚¬Â Ã¢â‚¬â„¢ 1.0, so an INTEGER column matches it), while text with other content ('12abc', '0x10', 'abc')
    /// stays text and therefore sorts after numbers; numbers are normalized to <see cref="long"/> or
    /// <see cref="double"/>; a blob is unchanged.
    /// </summary>
    private static object ApplyNumericAffinity(object value)
    {
        if (value is string text)
        {
            return TryParseWellFormedNumber(text, out var number) ? number : value;
        }

        if (value is byte[] || !IsNumeric(value))
        {
            return value;
        }

        return NormalizeNumeric(value);
    }

    /// <summary>SQLite's TEXT affinity on a comparison operand: a number or boolean becomes its text form, a blob stays a blob.</summary>
    private static object ApplyTextAffinity(object value) =>
        value is string or byte[] ? value : ToText(value);

    private static object NormalizeNumeric(object value) => value switch
    {
        bool b => b ? 1L : 0L,
        sbyte or byte or short or ushort or int or uint or long => Convert.ToInt64(value, CultureInfo.InvariantCulture),
        ulong u => u <= long.MaxValue ? (long)u : (double)u,
        float or double => Convert.ToDouble(value, CultureInfo.InvariantCulture),
        decimal d when IsIntegralDecimal(d, out var integer) => integer,
        decimal d => (double)d,
        _ => value,
    };

    /// <summary>
    /// Parses text that is a well-formed SQLite number in full (optional whitespace, sign, digits with an optional
    /// decimal point and exponent), returning a <see cref="long"/> for integer syntax and a <see cref="double"/>
    /// otherwise. Returns <c>false</c> for text with any other content, or one that is not a number.
    /// </summary>
    private static bool TryParseWellFormedNumber(string text, out object number)
    {
        number = 0L;
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        var prefix = NumericPrefix.Match(trimmed);
        if (!prefix.Success || prefix.Length != trimmed.Length)
        {
            return false;
        }

        if (long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
        {
            number = integer;
            return true;
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real))
        {
            number = real;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Reads the literal on the right of a simple <c>column op literal</c> predicate the way SQLite sees it: a
    /// single-quoted token is always text ('5' stays the text "5"), an unquoted number is a number (5 is the integer 5,
    /// 5.0 a real), and any other unquoted token is text.
    /// </summary>
    /// <param name="rawToken">The literal as written in the SQL text.</param>
    /// <returns>The literal value: a <see cref="long"/>, <see cref="double"/> or <see cref="string"/>.</returns>
    internal static object ParseComparisonLiteral(string rawToken)
    {
        var token = rawToken.Trim();
        if (token.Length >= 2 && token[0] == '\'' && token[^1] == '\'')
        {
            return SqlLiteralScanner.Unquote(token);
        }

        var unquoted = SqlLiteralScanner.Unquote(token);
        return TryParseWellFormedNumber(unquoted, out var number) ? number : unquoted;
    }

    private static int ClassOf(object value, bool numeric)
    {
        if (numeric)
        {
            return 0;
        }

        return value is byte[] ? 2 : 1;
    }

    /// <summary>
    /// A math function's argument as SQLite reads it: a number as it is, text only when all of it is a number
    /// ('2.5' is 2.5, '12abc' and 'abc' are not numbers), and NULL for anything else, a blob included.
    /// </summary>
    private static object? ToMathArgument(object? value) => value switch
    {
        null or byte[] => null,
        string text => IsWholeNumber(text) ? ToNumber(text.Trim()) : null,
        _ => ToNumber(value),
    };

    /// <summary>
    /// <c>like(pattern, value)</c> is <c>value LIKE pattern</c>, and <c>like(pattern, value, escape)</c> adds
    /// <c>ESCAPE escape</c>: 1 or 0, NULL when an argument is NULL. An escape that is not one character is refused, as
    /// in SQLite.
    /// </summary>
    private static object? Like(object?[] a)
    {
        if (a.Length is < 2 or > 3 || a.Any(static v => v is null))
        {
            return null;
        }

        char? escape = null;
        if (a.Length == 3)
        {
            var text = ToText(a[2]);
            if (text.Length != 1)
            {
                throw new InvalidOperationException("ESCAPE expression must be a single character");
            }

            escape = text[0];
        }

        return SqlLikePattern.IsMatch(ToText(a[1]), ToText(a[0]), escape) ? 1L : 0L;
    }

    /// <summary>NaN, which has no SQL value, is NULL (sqrt(-1), mod(x, 0)); infinity stays a real, as in SQLite.</summary>
    private static object? RealOrNull(double value) => double.IsNaN(value) ? null : value;

    /// <summary>
    /// SQLite's unhex: the bytes the hexadecimal digits spell, or NULL when a digit is not hex or a pair is broken.
    /// Characters listed in <paramref name="ignore"/> may stand between pairs, not inside one.
    /// </summary>
    private static byte[]? Unhex(string text, string ignore)
    {
        var bytes = new List<byte>(text.Length / 2);
        int i = 0;
        while (i < text.Length)
        {
            if (ignore.Contains(text[i], StringComparison.Ordinal))
            {
                i++;
                continue;
            }

            if (i + 1 >= text.Length || !char.IsAsciiHexDigit(text[i]) || !char.IsAsciiHexDigit(text[i + 1]))
            {
                return null;
            }

            bytes.Add((byte)((Convert.ToInt32(text[i].ToString(), 16) << 4) | Convert.ToInt32(text[i + 1].ToString(), 16)));
            i += 2;
        }

        return [.. bytes];
    }

    private static bool IsWholeNumber(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length > 0 &&
               double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out _) &&
               NumericPrefix.Match(trimmed) is { Success: true } m && m.Length == trimmed.Length;
    }

    private static string FormatReal(double value)
    {
        // SQLite prints a real with a decimal point: 5.0, not 5.
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        return double.IsFinite(value) && !text.Contains('.') && !text.Contains('E') ? text + ".0" : text;
    }

    // ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ Conditions ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬ÃƒÂ¢Ã¢â‚¬ÂÃ¢â€šÂ¬

    /// <summary>
    /// The first explicit <c>COLLATE</c> on <paramref name="node"/> (SQLite: the textually leftmost one), or
    /// <see langword="null"/> when the operand has none.
    /// </summary>
    private static string? FirstExplicitCollation(Node? node) =>
        node is Collate collate
            ? FirstExplicitCollation(collate.Operand) ?? collate.Name
            : null;

    private static Node? SkipCollateWrapper(Node? node)
    {
        while (node is Collate collate)
        {
            node = collate.Operand;
        }

        return node;
    }

    private static (bool NoCase, bool RTrim) CollationFlags(string? name) => name?.ToUpperInvariant() switch
    {
        "NOCASE" => (true, false),
        "RTRIM" => (false, true),
        _ => (false, false),
    };

    private static (bool NoCase, bool RTrim) CollationFlags(CollationType collation) => collation switch
    {
        CollationType.NoCase => (true, false),
        CollationType.RTrim => (false, true),
        _ => (false, false),
    };

    /// <summary>
    /// The comparison collation flags for two operands with SQLite's precedence: an explicit <c>COLLATE</c> on either
    /// operand, then the declared collation of the left column, then of the right column, else BINARY (issue #1163).
    /// </summary>
    private static (bool NoCase, bool RTrim) EffectiveComparisonCollation(
        Node? left, Node? right, RowView row, bool fallbackNoCase = false, bool fallbackRTrim = false)
    {
        if (FirstExplicitCollation(left) is { } leftName)
        {
            return CollationFlags(leftName);
        }

        if (FirstExplicitCollation(right) is { } rightName)
        {
            return CollationFlags(rightName);
        }

        if (fallbackNoCase || fallbackRTrim)
        {
            return (fallbackNoCase, fallbackRTrim);
        }

        if (SkipCollateWrapper(left) is Column leftColumn)
        {
            return CollationFlags(row.CollationOf(leftColumn.Name));
        }

        if (SkipCollateWrapper(right) is Column rightColumn)
        {
            return CollationFlags(row.CollationOf(rightColumn.Name));
        }

        return (false, false);
    }

    /// <summary>The collation of a single operand for <c>IN</c>, <c>BETWEEN</c> and CASE (SQLite uses the left operand).</summary>
    private static (bool NoCase, bool RTrim) EffectiveOperandCollation(Node? operand, RowView row)
    {
        if (FirstExplicitCollation(operand) is { } name)
        {
            return CollationFlags(name);
        }

        if (SkipCollateWrapper(operand) is Column column)
        {
            return CollationFlags(row.CollationOf(column.Name));
        }

        return (false, false);
    }

    private abstract class Condition
    {
        /// <summary>SQL three-valued result: <c>null</c> is unknown.</summary>
        public bool? EvaluateRow(Dictionary<string, object> row, Func<string, CollationType>? collationOf = null) =>
            EvaluateRow(RowView.FromDictionary(row, collationOf));

        /// <summary>SQL three-valued result over a StructRow without a per-row dictionary.</summary>
        internal bool? EvaluateStructRow(StructRow row, Dictionary<string, int> columns, Func<string, CollationType>? collationOf = null) =>
            EvaluateRow(RowView.FromStructRow(row, columns, collationOf));

        /// <summary>SQL three-valued result: <c>null</c> is unknown.</summary>
        public abstract bool? EvaluateRow(RowView row);

        /// <summary>The column references this condition reads, for the unknown-column check.</summary>
        public virtual IEnumerable<(string? Qualifier, string Name)> ReferencedColumns() => [];

        /// <summary>The operands this condition reads, for <see cref="FindUnknownColumn"/>.</summary>
        public virtual IEnumerable<Node> Operands() => [];

        /// <summary>The conditions this one combines (AND, OR, NOT), for <see cref="FindUnknownColumn"/>.</summary>
        public virtual IEnumerable<Condition> Parts() => [];
    }

    private static IEnumerable<(string? Qualifier, string Name)> NodeColumns(Node? node) =>
        node is null ? [] : ColumnReferences(node);

    private sealed class AndCondition(Condition[] parts) : Condition
    {
        public override IEnumerable<(string? Qualifier, string Name)> ReferencedColumns() =>
            parts.SelectMany(static part => part.ReferencedColumns());

        public override IEnumerable<Condition> Parts() => parts;

        public override bool? EvaluateRow(RowView row)
        {
            bool unknown = false;
            foreach (var part in parts)
            {
                var value = part.EvaluateRow(row);
                if (value == false)
                {
                    return false;
                }

                unknown |= value is null;
            }

            return unknown ? null : true;
        }
    }

    private sealed class OrCondition(Condition[] parts) : Condition
    {
        public override IEnumerable<(string? Qualifier, string Name)> ReferencedColumns() =>
            parts.SelectMany(static part => part.ReferencedColumns());

        public override IEnumerable<Condition> Parts() => parts;

        public override bool? EvaluateRow(RowView row)
        {
            bool unknown = false;
            foreach (var part in parts)
            {
                var value = part.EvaluateRow(row);
                if (value == true)
                {
                    return true;
                }

                unknown |= value is null;
            }

            return unknown ? null : false;
        }
    }

    private sealed class NotCondition(Condition inner) : Condition
    {
        public override IEnumerable<(string? Qualifier, string Name)> ReferencedColumns() => inner.ReferencedColumns();

        public override IEnumerable<Condition> Parts() => [inner];

        public override bool? EvaluateRow(RowView row) => !inner.EvaluateRow(row);
    }

    /// <summary>
    /// A comparison with SQLite's affinity rules: a column applies its affinity (numeric or text) to the other operand
    /// (<c>id = '1'</c> matches the integer 1), while two expressions without affinity compare by storage class
    /// (<c>'1' = 1</c> is false; <c>10 &lt; '2'</c> is true).
    /// </summary>
    private sealed class CompareCondition(string op, Node left, Node right, bool noCase = false, bool rTrim = false) : Condition
    {
        public override IEnumerable<(string? Qualifier, string Name)> ReferencedColumns() =>
            NodeColumns(left).Concat(NodeColumns(right));

        public override IEnumerable<Node> Operands() => [left, right];

        public override bool? EvaluateRow(RowView row)
        {
            var leftValue = Eval(left, row);
            var rightValue = Eval(right, row);
            var (effectiveNoCase, effectiveRTrim) = EffectiveComparisonCollation(left, right, row, noCase, rTrim);

            // RTRIM compares text as BINARY does once trailing whitespace is dropped.
            if (effectiveRTrim && leftValue is string leftText && rightValue is string rightText)
            {
                leftValue = leftText.TrimEnd();
                rightValue = rightText.TrimEnd();
            }

            if (!TryCompareWithAffinity(
                    leftValue, AffinityForNode(left, leftValue),
                    rightValue, AffinityForNode(right, rightValue),
                    effectiveNoCase, out var c))
            {
                return null;
            }

            return op switch
            {
                "=" or "==" => c == 0,
                "!=" or "<>" => c != 0,
                "<" => c < 0,
                "<=" => c <= 0,
                ">" => c > 0,
                ">=" => c >= 0,
                _ => null,
            };
        }
    }

    private sealed class IsCondition(Node left, Node right, bool negated) : Condition
    {
        public override IEnumerable<(string? Qualifier, string Name)> ReferencedColumns() =>
            NodeColumns(left).Concat(NodeColumns(right));

        public override IEnumerable<Node> Operands() => [left, right];

        public override bool? EvaluateRow(RowView row)
        {
            // IS / IS NOT never yield NULL: NULL IS NULL is true.
            var l = Eval(left, row);
            var r = Eval(right, row);
            if (l is null || r is null)
            {
                bool bothNull = l is null && r is null;
                return negated ? !bothNull : bothNull;
            }

            var (noCase, rTrim) = EffectiveComparisonCollation(left, right, row);
            if (rTrim && l is string leftText && r is string rightText)
            {
                l = leftText.TrimEnd();
                r = rightText.TrimEnd();
            }

            bool same = TryCompareWithAffinity(l, AffinityForNode(left, l), r, AffinityForNode(right, r), noCase, out var c) && c == 0;
            return negated ? !same : same;
        }
    }

    /// <summary>
    /// <c>x IS [NOT] TRUE | FALSE | UNKNOWN</c> (SQL standard, SQLite): never UNKNOWN. <c>IS TRUE</c> holds when
    /// <paramref name="operand"/> is non-NULL and truthy, <c>IS FALSE</c> when it is non-NULL and not truthy,
    /// <c>IS UNKNOWN</c> when it is NULL. <c>negated</c> is the <c>IS NOT</c> form.
    /// </summary>
    private sealed class TruthValueCondition(Node operand, string kind, bool negated) : Condition
    {
        public override IEnumerable<(string? Qualifier, string Name)> ReferencedColumns() => NodeColumns(operand);

        public override IEnumerable<Node> Operands() => [operand];

        public override bool? EvaluateRow(RowView row)
        {
            var value = Eval(operand, row);
            bool holds = kind switch
            {
                "TRUE" => IsTrue(value) == true,
                FalseKeyword => IsTrue(value) == false,
                _ => value is null,
            };
            return negated ? !holds : holds;
        }
    }

    /// <summary>
    /// <c>x IS [NOT] DISTINCT FROM y</c> (ANSI SQL): equality that treats two NULLs as not distinct, so the result is
    /// always true or false. <c>negated</c> is <c>IS NOT DISTINCT FROM</c>.
    /// </summary>
    private sealed class DistinctCondition(Node left, Node right, bool negated) : Condition
    {
        public override IEnumerable<(string? Qualifier, string Name)> ReferencedColumns() =>
            NodeColumns(left).Concat(NodeColumns(right));

        public override IEnumerable<Node> Operands() => [left, right];

        public override bool? EvaluateRow(RowView row)
        {
            var l = Eval(left, row);
            var r = Eval(right, row);
            var (noCase, rTrim) = l is not null && r is not null
                ? EffectiveComparisonCollation(left, right, row)
                : (NoCase: false, RTrim: false);
            if (rTrim && l is string leftText && r is string rightText)
            {
                l = leftText.TrimEnd();
                r = rightText.TrimEnd();
            }

            bool equal = (l is null && r is null) ||
                (l is not null && r is not null && TryCompareWithAffinity(
                    l, AffinityForNode(left, l), r, AffinityForNode(right, r), noCase, out var c) && c == 0);
            bool distinct = !equal;
            return negated ? !distinct : distinct;
        }
    }

    /// <summary>
    /// SQL:2016 <c>x IS [NOT] JSON [VALUE|SCALAR|ARRAY|OBJECT] [WITH|WITHOUT UNIQUE KEYS]</c>: never unknown, so NULL is
    /// simply not JSON. <paramref name="predicate"/> carries the negation and the modifiers
    /// (<c>IS NOT JSON ARRAY WITH UNIQUE KEYS</c>) and <see cref="AstExecutor.EvaluateIsJsonPredicate"/> answers it.
    /// </summary>
    private sealed class JsonCondition(Node left, string predicate) : Condition
    {
        public override IEnumerable<(string? Qualifier, string Name)> ReferencedColumns() => NodeColumns(left);

        public override IEnumerable<Node> Operands() => [left];

        public override bool? EvaluateRow(RowView row) =>
            AstExecutor.EvaluateIsJsonPredicate(predicate, Eval(left, row));
    }

    private sealed class LikeCondition(Node value, Node pattern, Node? escape, bool negated, bool glob = false) : Condition
    {
        public override IEnumerable<(string? Qualifier, string Name)> ReferencedColumns() =>
            NodeColumns(value).Concat(NodeColumns(pattern)).Concat(NodeColumns(escape));

        public override IEnumerable<Node> Operands() => escape is null ? [value, pattern] : [value, pattern, escape];

        public override bool? EvaluateRow(RowView row)
        {
            var v = Eval(value, row);
            var p = Eval(pattern, row);
            if (v is null || p is null)
            {
                return null;
            }

            char? esc = null;
            if (escape is not null)
            {
                var e = ToText(Eval(escape, row));
                esc = e.Length == 1 ? e[0] : null;
            }

            // GLOB (glob: true) is case-sensitive and reads * ? and [...]; it has no ESCAPE.
            bool matched = glob
                ? SqlGlobPattern.IsMatch(ToText(v), ToText(p))
                : SqlLikePattern.IsMatch(ToText(v), ToText(p), esc);
            return negated ? !matched : matched;
        }
    }

    /// <summary><c>x [NOT] IN (a, b, ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦)</c>: true on an equal item; else NULL when x or an item is NULL; else false.</summary>
    private sealed class InCondition(Node value, Node[] items, bool negated) : Condition
    {
        public override IEnumerable<(string? Qualifier, string Name)> ReferencedColumns() =>
            NodeColumns(value).Concat(items.SelectMany(NodeColumns));

        public override IEnumerable<Node> Operands() => [value, .. items];

        public override bool? EvaluateRow(RowView row)
        {
            var v = Eval(value, row);
            if (v is null)
            {
                return null;
            }

            var (noCase, rTrim) = EffectiveOperandCollation(value, row);
            var valueAffinity = AffinityForNode(value, v);
            var comparedValue = rTrim && v is string vs ? vs.TrimEnd() : v;
            bool unknown = false;
            foreach (var item in items)
            {
                bool equal = MatchesItem(comparedValue, valueAffinity, item, row, noCase, rTrim, out bool nullItem);
                if (equal)
                {
                    return !negated;
                }

                unknown |= nullItem;
            }

            return unknown ? null : negated;
        }

        private static bool MatchesItem(
            object comparedValue,
            CompareAffinity valueAffinity,
            Node item,
            RowView row,
            bool noCase,
            bool rTrim,
            out bool nullItem)
        {
            nullItem = false;
            var itemValue = Eval(item, row);
            if (itemValue is null or DBNull)
            {
                nullItem = true;
                return false;
            }

            if (rTrim && itemValue is string itemText)
            {
                itemValue = itemText.TrimEnd();
            }

            return TryCompareWithAffinity(
                comparedValue, valueAffinity, itemValue, AffinityForNode(item, itemValue), noCase, out var c) && c == 0;
        }
    }

    /// <summary>
    /// <c>x [NOT] BETWEEN [SYMMETRIC] a AND b</c>: <c>x &gt;= a AND x &lt;= b</c>, with SQL's NULL rules. SYMMETRIC
    /// accepts the bounds in either order: <c>(x &gt;= a AND x &lt;= b) OR (x &gt;= b AND x &lt;= a)</c>.
    /// </summary>
    private sealed class BetweenCondition(Node value, Node low, Node high, bool negated, bool symmetric = false) : Condition
    {
        public override IEnumerable<(string? Qualifier, string Name)> ReferencedColumns() =>
            NodeColumns(value).Concat(NodeColumns(low)).Concat(NodeColumns(high));

        public override IEnumerable<Node> Operands() => [value, low, high];

        public override bool? EvaluateRow(RowView row)
        {
            var v = Eval(value, row);
            var a = Eval(low, row);
            var b = Eval(high, row);
            var (noCase, rTrim) = EffectiveOperandCollation(value, row);
            if (rTrim)
            {
                if (v is string vs) v = vs.TrimEnd();
                if (a is string aText) a = aText.TrimEnd();
                if (b is string bText) b = bText.TrimEnd();
            }

            var valueAffinity = AffinityForNode(value, v);
            var lowAffinity = AffinityForNode(low, a);
            var highAffinity = AffinityForNode(high, b);
            bool? within;
            if (symmetric)
            {
                var forward = And3(AtLeast(v, valueAffinity, a, lowAffinity, noCase), AtMost(v, valueAffinity, b, highAffinity, noCase));
                var reversed = And3(AtLeast(v, valueAffinity, b, highAffinity, noCase), AtMost(v, valueAffinity, a, lowAffinity, noCase));
                within = Or3(forward, reversed);
            }
            else
            {
                within = And3(AtLeast(v, valueAffinity, a, lowAffinity, noCase), AtMost(v, valueAffinity, b, highAffinity, noCase));
            }

            return negated ? !within : within;
        }

        private static bool? AtLeast(object? value, CompareAffinity valueAffinity, object? bound, CompareAffinity boundAffinity, bool noCase = false)
            => TryCompareWithAffinity(value, valueAffinity, bound, boundAffinity, noCase, out var comparison)
                ? comparison >= 0
                : null;

        private static bool? AtMost(object? value, CompareAffinity valueAffinity, object? bound, CompareAffinity boundAffinity, bool noCase = false)
            => TryCompareWithAffinity(value, valueAffinity, bound, boundAffinity, noCase, out var comparison)
                ? comparison <= 0
                : null;

        // SQL three-valued AND / OR: a definite false / true decides, otherwise UNKNOWN propagates.
        private static bool? And3(bool? left, bool? right)
        {
            if (left == false || right == false)
            {
                return false;
            }

            if (left is null || right is null)
            {
                return null;
            }

            return true;
        }

        private static bool? Or3(bool? left, bool? right)
        {
            if (left == true || right == true)
            {
                return true;
            }

            if (left is null || right is null)
            {
                return null;
            }

            return false;
        }
    }

    private sealed class TruthCondition(Node expression) : Condition
    {
        public override IEnumerable<(string? Qualifier, string Name)> ReferencedColumns() => NodeColumns(expression);

        public override IEnumerable<Node> Operands() => [expression];

        public override bool? EvaluateRow(RowView row) => IsTrue(Eval(expression, row));
    }

    private sealed class ConditionCompiler
    {
        private static readonly string[] SymbolOperators = ["<=", ">=", "<>", "!=", "==", "=", "<", ">"];

        // What the callers' own evaluators get wrong, so Compile claims the condition: a computed operand, ==, BETWEEN,
        // or a comparison or LIKE with a NULL literal. They read only "column op value" with the other operators.
        private bool _needsThisEvaluator;

        public static Condition? Compile(string condition)
        {
            var compiler = new ConditionCompiler();
            var compiled = compiler.CompileCondition(condition);
            return compiled is not null && compiler._needsThisEvaluator ? compiled : null;
        }

        /// <summary>Compiles any condition this evaluator covers, computed operand or not (CHECK constraints).</summary>
        public static Condition? CompileAny(string condition) => new ConditionCompiler().CompileCondition(condition);

        private Condition? CompileCondition(string text)
        {
            text = SqlInPredicate.StripOuterParentheses(text.Trim());
            if (text.Length == 0)
            {
                return null;
            }

            var orParts = SqlInPredicate.SplitTopLevelLogical(text, "OR");
            if (orParts.Count > 1)
            {
                return CompileAll(orParts, static p => new OrCondition(p));
            }

            var andParts = JoinBetweenBounds(SqlInPredicate.SplitTopLevelLogical(text, "AND"));
            if (andParts.Count > 1)
            {
                return CompileAll(andParts, static p => new AndCondition(p));
            }

            if (StartsWithKeyword(text, "NOT"))
            {
                var inner = CompileCondition(text[3..]);
                return inner is null ? null : new NotCondition(inner);
            }

            return CompileLeaf(text);
        }

        private Condition? CompileAll(List<string> parts, Func<Condition[], Condition> combine)
        {
            var compiled = new Condition[parts.Count];
            for (int i = 0; i < parts.Count; i++)
            {
                var part = CompileCondition(parts[i]);
                if (part is null)
                {
                    return null;
                }

                compiled[i] = part;
            }

            return combine(compiled);
        }

        /// <summary>
        /// Rejoins BETWEEN's bounds after a split on AND: <c>p BETWEEN 1 AND 5 AND q = 2</c> splits into
        /// <c>p BETWEEN 1</c>, <c>5</c> and <c>q = 2</c>, and the first two are one operand.
        /// </summary>
        private static List<string> JoinBetweenBounds(List<string> parts)
        {
            if (parts.Count < 2)
            {
                return parts;
            }

            var joined = new List<string>(parts.Count);
            int i = 0;
            while (i < parts.Count)
            {
                var part = parts[i];
                if (i + 1 < parts.Count && FindTopLevelKeyword(part, BetweenKeyword) >= 0)
                {
                    part = $"{part} AND {parts[i + 1]}";
                    i += 2;
                }
                else
                {
                    i++;
                }

                joined.Add(part);
            }

            return joined;
        }

        private Condition? CompileLeaf(string text)
        {
            // Keyword operators first: "a NOT LIKE b" also contains no symbol operator, but "x IS NOT NULL" must not
            // be read as a comparison. GLOB is read below (a LikeCondition with glob); it was declined here, and no other reader
            // answered it as a value or in a WHERE.
            if (((string[])["REGEXP", "MATCH", "EXISTS"]).Any(keyword => FindTopLevelKeyword(text, keyword) >= 0))
            {
                return null;
            }

            int betweenAt = FindTopLevelKeyword(text, BetweenKeyword);
            if (betweenAt >= 0)
            {
                return CompileBetween(text, betweenAt);
            }

            int inAt = FindTopLevelKeyword(text, "IN");
            if (inAt >= 0)
            {
                return CompileIn(text, inAt);
            }

            int likeAt = FindTopLevelKeyword(text, "LIKE");
            if (likeAt >= 0)
            {
                var left = text[..likeAt].TrimEnd();
                bool negated = EndsWithKeyword(left, "NOT");
                if (negated)
                {
                    left = left[..^3].TrimEnd();
                }

                var right = text[(likeAt + 4)..];
                string? escapeText = null;
                int escapeAt = FindTopLevelKeyword(right, "ESCAPE");
                if (escapeAt >= 0)
                {
                    escapeText = right[(escapeAt + 6)..];
                    right = right[..escapeAt];
                }

                var value = ParseSubject(left);
                var pattern = ParseOperand(right);
                var escape = escapeText is null ? null : ParseOperand(escapeText);
                _needsThisEvaluator |= IsNullLiteral(value) || IsNullLiteral(pattern);
                return value is null || pattern is null || (escapeText is not null && escape is null)
                    ? null
                    : new LikeCondition(value, pattern, escape, negated);
            }

            // x [NOT] GLOB pattern: case-sensitive, with * ? and [...]. It was not read, so `SELECT 'abc' GLOB 'ABC'`
            // answered its own text and `SELECT name GLOB 'x'` the row.
            int globAt = FindTopLevelKeyword(text, "GLOB");
            if (globAt >= 0)
            {
                var left = text[..globAt].TrimEnd();
                bool negated = EndsWithKeyword(left, "NOT");
                if (negated)
                {
                    left = left[..^3].TrimEnd();
                }

                var value = ParseSubject(left);
                var pattern = ParseOperand(text[(globAt + 4)..]);
                _needsThisEvaluator |= IsNullLiteral(value) || IsNullLiteral(pattern);
                return value is null || pattern is null ? null : new LikeCondition(value, pattern, escape: null, negated, glob: true);
            }

            int isAt = FindTopLevelKeyword(text, "IS");
            if (isAt >= 0)
            {
                var rest = text[(isAt + 2)..].TrimStart();
                bool negated = StartsWithKeyword(rest, "NOT");
                if (negated)
                {
                    rest = rest[3..].TrimStart();
                }

                // ANSI SQL: x IS [NOT] DISTINCT FROM y ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â true/false, never UNKNOWN (NULL = NULL here).
                if (StartsWithKeyword(rest, "DISTINCT"))
                {
                    rest = rest["DISTINCT".Length..].TrimStart();
                    if (!StartsWithKeyword(rest, "FROM"))
                    {
                        return null;
                    }

                    rest = rest["FROM".Length..].TrimStart();
                    var distinctLeft = ParseOperand(text[..isAt]);
                    var distinctRight = ParseOperand(rest);
                    _needsThisEvaluator = true;
                    return distinctLeft is null || distinctRight is null ? null : new DistinctCondition(distinctLeft, distinctRight, negated);
                }

                // SQL:2016: x IS [NOT] JSON [VALUE|SCALAR|ARRAY|OBJECT] [WITH|WITHOUT UNIQUE KEYS] - never unknown.
                if (rest.StartsWith("JSON", StringComparison.OrdinalIgnoreCase) &&
                    (rest.Length == 4 || !char.IsLetterOrDigit(rest[4])))
                {
                    string modifiers = rest["JSON".Length..].Trim().ToUpperInvariant();
                    string predicate = (negated ? "IS NOT JSON" : "IS JSON") +
                        (modifiers.Length == 0 ? string.Empty : " " + modifiers);
                    var jsonLeft = ParseOperand(text[..isAt]);
                    _needsThisEvaluator = true;
                    return jsonLeft is null ? null : new JsonCondition(jsonLeft, predicate);
                }

                // SQL standard / SQLite: x IS [NOT] TRUE | FALSE | UNKNOWN ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â never UNKNOWN. (StartsWithKeyword
                // requires a trailing character, so a bare keyword needs the exact-length form.)
                if (IsTruthKeyword(rest, "TRUE") || IsTruthKeyword(rest, FalseKeyword) || IsTruthKeyword(rest, "UNKNOWN"))
                {
                    string kind;
                    if (IsTruthKeyword(rest, "TRUE"))
                    {
                        kind = "TRUE";
                    }
                    else if (IsTruthKeyword(rest, FalseKeyword))
                    {
                        kind = FalseKeyword;
                    }
                    else
                    {
                        kind = "UNKNOWN";
                    }

                    var truthOperand = ParseOperand(text[..isAt]);
                    _needsThisEvaluator = true;
                    return truthOperand is null ? null : new TruthValueCondition(truthOperand, kind, negated);
                }

                var left = ParseSubject(text[..isAt]);
                var right = ParseOperand(rest);
                return left is null || right is null ? null : new IsCondition(left, right, negated);
            }

            var (op, at) = FindTopLevelSymbolOperator(text);
            if (op is null)
            {
                var expression = ParseSubject(text);
                return expression is null ? null : new TruthCondition(expression);
            }

            var lhs = ParseSubject(text[..at]);
            var rhs = ParseOperand(text[(at + op.Length)..]);
            bool noCase = lhs is Collate { NoCase: true } || rhs is Collate { NoCase: true };
            bool rTrim = lhs is Collate { RTrim: true } || rhs is Collate { RTrim: true };
            _needsThisEvaluator |= op == "==" || noCase || rTrim;
            _needsThisEvaluator |= IsNullLiteral(lhs) || IsNullLiteral(rhs);
            return lhs is null || rhs is null ? null : new CompareCondition(op, lhs, rhs, noCase, rTrim);
        }

        /// <summary><c>x [NOT] BETWEEN low AND high</c>.</summary>
        private BetweenCondition? CompileBetween(string text, int betweenAt)
        {
            var left = text[..betweenAt].TrimEnd();
            bool negated = EndsWithKeyword(left, "NOT");
            if (negated)
            {
                left = left[..^3].TrimEnd();
            }

            var bounds = text[(betweenAt + BetweenKeyword.Length)..].TrimStart();
            bool symmetric = StartsWithKeyword(bounds, "SYMMETRIC");
            if (symmetric)
            {
                bounds = bounds["SYMMETRIC".Length..];
            }

            int andAt = FindTopLevelKeyword(bounds, "AND");
            if (andAt < 0)
            {
                return null;
            }

            var value = ParseSubject(left);
            var low = ParseOperand(bounds[..andAt]);
            var high = ParseOperand(bounds[(andAt + "AND".Length)..]);
            _needsThisEvaluator = true;
            return value is null || low is null || high is null ? null : new BetweenCondition(value, low, high, negated, symmetric);
        }

        private static bool IsNullLiteral(Node? node) => node is Literal { Value: null };

        /// <summary>
        /// <c>x [NOT] IN (a, b, ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦)</c> with a list of values. A subquery, <c>VALUES</c> or a tuple on the left stays with
        /// the caller.
        /// </summary>
        private InCondition? CompileIn(string text, int inAt)
        {
            var left = text[..inAt].TrimEnd();
            bool negated = EndsWithKeyword(left, "NOT");
            if (negated)
            {
                left = left[..^3].TrimEnd();
            }

            var list = text[(inAt + "IN".Length)..].Trim();
            if (list.Length < 2 || list[0] != '(' || list[^1] != ')' || left.StartsWith('('))
            {
                return null;
            }

            list = list[1..^1].Trim();
            if (list.Length == 0 || StartsWithKeyword(list, "SELECT") || StartsWithKeyword(list, "VALUES") ||
                StartsWithKeyword(list, "WITH"))
            {
                return null;
            }

            var value = ParseSubject(left);
            var itemTexts = SqlInPredicate.SplitTopLevelComma(list);
            var items = new Node[itemTexts.Count];
            for (int i = 0; i < items.Length; i++)
            {
                if (ParseOperand(itemTexts[i]) is not { } item)
                {
                    return null;
                }

                items[i] = item;
            }

            return value is null ? null : new InCondition(value, items, negated);
        }

        private Node? ParseOperand(string text)
        {
            var trimmed = text.Trim();
            if (!TryParse(trimmed, out var node))
            {
                return null;
            }

            // A blob literal is claimed too: the callers' readers compared the column with the text X'ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦'. A parenthesized
            // operand such as `(id)` is claimed as well: its node is the bare column, but the callers' simple readers take
            // "(id)" for a column name and matched no row.
            _needsThisEvaluator |= IsComputed(node) || node is Literal { Value: byte[] } ||
                trimmed.Contains('(', StringComparison.Ordinal);
            return node;
        }

        /// <summary>
        /// The operand a condition tests, on the left of its operator. A literal there is claimed: the callers' readers
        /// take the left operand for a column name, so <c>2 = a</c>, <c>'x' &lt;&gt; s</c> and <c>1 = 1</c> matched no
        /// row.
        /// </summary>
        private Node? ParseSubject(string text)
        {
            var node = ParseOperand(text);
            _needsThisEvaluator |= node is Literal;
            return node;
        }

        private static (string? Op, int At) FindTopLevelSymbolOperator(string text)
        {
            int depth = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (TrySkipQuoted(text, ref i))
                {
                    continue;
                }

                // A CASE expression is one operand: the operators inside it are not this condition's (issue #973).
                if (depth == 0 && SkipCaseExpression(text, ref i))
                {
                    continue;
                }

                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                }
                else if (depth == 0 && c is '<' or '>' or '=' or '!')
                {
                    var matchedOperator = SymbolOperators.FirstOrDefault(
                        op => text.AsSpan(i).StartsWith(op, StringComparison.Ordinal));
                    if (matchedOperator is not null)
                    {
                        return (matchedOperator, i);
                    }
                }
            }

            return (null, -1);
        }

        /// <summary>Finds a whole-word keyword outside quotes and parentheses; -1 when absent.</summary>
        internal static int FindTopLevelKeyword(string text, string keyword)
        {
            int depth = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (TrySkipQuoted(text, ref i))
                {
                    continue;
                }

                // A keyword inside a CASE expression belongs to the CASE (find a keyword of the condition's own).
                if (depth == 0 && SkipCaseExpression(text, ref i))
                {
                    continue;
                }

                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                }
                else if (depth == 0 &&
                         (i == 0 || !IsWordChar(text[i - 1])) &&
                         i + keyword.Length <= text.Length &&
                         text.AsSpan(i, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase) &&
                         (i + keyword.Length == text.Length || !IsWordChar(text[i + keyword.Length])) &&
                         !IsFunctionCallAt(text, i, keyword))
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>Advances past a quoted literal or identifier starting at <paramref name="i"/>.</summary>
        internal static bool SkipQuoted(string text, ref int i) => TrySkipQuoted(text, ref i);

        /// <summary>
        /// Advances <paramref name="index"/> past a whole <c>CASE Ã¢â‚¬Â¦ END</c> expression that starts there. A CASE is one
        /// operand with no parentheses of its own, so a scanner looking for the condition's operator or a top-level
        /// AND/OR read what is inside it: <c>CASE WHEN n &gt; 15 THEN 1 ELSE 0 END = 1</c> was split at the <c>&gt;</c>
        /// (issue #973, outside review E.2). Quotes are skipped, nested CASEs are counted. Returns false Ã¢â‚¬â€ index
        /// untouched Ã¢â‚¬â€ when the text there is not a CASE or has no matching END.
        /// </summary>
        /// <param name="text">The condition text.</param>
        /// <param name="index">The position to inspect; on success the position of the matching <c>END</c>'s last character.</param>
        internal static bool SkipCaseExpression(string text, ref int index)
        {
            if (!IsWordAt(text, index, "CASE"))
            {
                return false;
            }

            int nesting = 0;
            int i = index;
            while (i < text.Length)
            {
                if (TrySkipQuoted(text, ref i))
                {
                    i++;
                    continue;
                }

                if (IsWordAt(text, i, "CASE"))
                {
                    nesting++;
                    i += 4;
                    continue;
                }

                if (IsWordAt(text, i, "END"))
                {
                    nesting--;
                    i += 3;
                    if (nesting == 0)
                    {
                        index = i - 1;
                        return true;
                    }

                    continue;
                }

                i++;
            }

            return false;
        }

        /// <summary>Advances past a quoted literal or identifier starting at <paramref name="i"/>.</summary>
        private static bool TrySkipQuoted(string text, ref int i)
        {
            char open = text[i];
            char close = open switch { '\'' => '\'', '"' => '"', '`' => '`', '[' => ']', _ => '\0' };
            if (close == '\0')
            {
                return false;
            }

            int j = i + 1;
            while (j < text.Length)
            {
                if (text[j] == close)
                {
                    if (open == '\'' && j + 1 < text.Length && text[j + 1] == '\'')
                    {
                        j += 2;   // '' inside a string literal
                        continue;
                    }

                    break;
                }

                j++;
            }

            i = Math.Min(j, text.Length - 1);
            return true;
        }

        internal static bool StartsWithKeyword(string text, string keyword) =>
            text.Length > keyword.Length &&
            text.StartsWith(keyword, StringComparison.OrdinalIgnoreCase) &&
            !IsWordChar(text[keyword.Length]);

        /// <summary>A keyword that starts the text and ends a word ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Â the exact-length form of StartsWithKeyword.</summary>
        private static bool IsTruthKeyword(string text, string keyword) =>
            text.StartsWith(keyword, StringComparison.OrdinalIgnoreCase) &&
            (text.Length == keyword.Length || !IsWordChar(text[keyword.Length]));

        private static bool EndsWithKeyword(string text, string keyword) =>
            text.Length > keyword.Length &&
            text.EndsWith(keyword, StringComparison.OrdinalIgnoreCase) &&
            !IsWordChar(text[^(keyword.Length + 1)]);

        private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';

        /// <summary>
        /// Whether <c>LIKE</c> or <c>GLOB</c> at <paramref name="at"/> is the function (<c>like('a%', name)</c>) rather
        /// than the operator: a parenthesis follows it and no operand precedes it. Read as the operator, the condition
        /// was declined, and <c>WHERE glob('a*', name)</c> was refused or matched no row.
        /// </summary>
        private static bool IsFunctionCallAt(string text, int at, string keyword)
        {
            if (keyword is not ("LIKE" or "GLOB"))
            {
                return false;
            }

            int next = at + keyword.Length;
            while (next < text.Length && char.IsWhiteSpace(text[next]))
            {
                next++;
            }

            int previous = at - 1;
            while (previous >= 0 && char.IsWhiteSpace(text[previous]))
            {
                previous--;
            }

            return next < text.Length && text[next] == '(' &&
                   (previous < 0 || text[previous] is '(' or ',' or '=' or '<' or '>' or '!' or '+' or '-' or '*' or '/' or '%' or '|');
        }
    }
}
