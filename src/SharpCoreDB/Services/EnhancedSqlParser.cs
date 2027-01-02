// <copyright file="EnhancedSqlParser.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// Enhanced SQL parser with support for complex queries, multiple dialects, and error recovery.
/// SPLIT INTO PARTIAL CLASSES FOR MAINTAINABILITY:
/// - EnhancedSqlParser.cs: Core class definition, fields, and main Parse method
/// - EnhancedSqlParser.Select.cs: SELECT statement parsing and related helpers
/// - EnhancedSqlParser.DML.cs: INSERT, UPDATE, DELETE statement parsing
/// - EnhancedSqlParser.DDL.cs: CREATE TABLE and DDL statement parsing
/// - EnhancedSqlParser.Expressions.cs: Expression, literal, and operator parsing
/// </summary>
public partial class EnhancedSqlParser(ISqlDialect? dialect = null)
{
    private readonly ISqlDialect? _dialect = dialect;
    private readonly List<string> _errors = [];
    private string _sql = string.Empty;
    private int _position;

    /// <summary>
    /// Gets the list of parsing errors.
    /// </summary>
    public IReadOnlyList<string> Errors => _errors;

    /// <summary>
    /// Gets whether any errors were encountered during parsing.
    /// </summary>
    public bool HasErrors => _errors.Count > 0;

    /// <summary>
    /// Parses a SQL statement into an AST.
    /// </summary>
    /// <param name="sql">The SQL statement to parse.</param>
    /// <returns>The root AST node, or null if parsing failed critically.</returns>
    public SqlNode? Parse(string sql)
    {
        _errors.Clear();
        _sql = sql;
        _position = 0;

        try
        {
            var keyword = PeekKeyword();

            var result = sql.TrimStart().StartsWith('(')
                ? ParseSelectOrSetOperation()
                : keyword?.ToUpperInvariant() switch
            {
                "SELECT" => ParseSelectOrSetOperation(),
                "VALUES" => ParseValuesNode(),
                "WITH" => ParseWithCte(),
                "INSERT" => ParseInsert(),
                "UPDATE" => ParseUpdate(),
                "DELETE" => ParseDelete(),
                "CREATE" => ParseCreate(),
                "ALTER" => ParseAlter(),
                "EXPLAIN" => ParseExplainQueryPlan(),
                "BEGIN" => ParseBeginTransaction(),
                "SAVEPOINT" => ParseSavepointStatement(),
                "RELEASE" => ParseReleaseStatement(),
                "ROLLBACK" => ParseRollbackStatement(),
                _ => throw new InvalidOperationException($"Unsupported statement type: {keyword}")
            };

            // Validate no unparsed trailing tokens remain
            var remaining = _sql.Substring(_position).Trim();
            if (remaining.Length > 0)
            {
                RecordError($"Unexpected trailing content: '{remaining}'");
            }

            return result;
        }
        catch (Exception ex)
        {
            RecordError($"Critical parsing error: {ex.Message}");
            return null;
        }
    }

    // Common helper methods used across all partial classes
    
    private void RecordError(string message)
    {
        _errors.Add($"[Position {_position}] {message}");
    }

    /// <summary>The parser's patterns, each built once: a statement tries many at every position.</summary>
    private static readonly ConcurrentDictionary<(string Pattern, RegexOptions Options), Regex> AheadPatterns = new();

    /// <summary>
    /// Matches <paramref name="pattern"/> against the rest of the statement, where <c>^</c> is the current position. It
    /// reads the statement in place: a copy of the rest for every token made parsing quadratic in the statement's length.
    /// The patterns are the parser's own constants, so the cache stays small. <see cref="Capture.Index"/> counts from the
    /// statement's start.
    /// </summary>
    private Match MatchAhead(string pattern, RegexOptions options) =>
        AheadPatterns.GetOrAdd((pattern, options), static key => new Regex(key.Pattern, key.Options, TimeSpan.FromSeconds(1)))
            .Match(_sql, _position, _sql.Length - _position);

    private string? PeekKeyword()
    {
        var match = MatchAhead(@"^\s*(\w+)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    private void ConsumeKeyword()
    {
        var match = MatchAhead(@"^\s*(\w+)", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            _position += match.Length;
        }
    }

    private bool MatchKeyword(string keyword)
    {
        var match = MatchAhead(@"^\s*(" + keyword + @")\b", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            _position += match.Length;
            return true;
        }
        return false;
    }

    private string? ConsumeIdentifier()
    {
        var match = MatchAhead(@"^\s*([\w]+|""(?:[^""]|"""")+""|\[[^\]]+\]|`[^`]+`)", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            _position += match.Length;
            var identifier = match.Groups[1].Value;
            // A doubled quote inside a double-quoted name is one quote ("x""y" is x"y).
            if (identifier.StartsWith('"') && identifier.EndsWith('"'))
            {
                return identifier[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal);
            }

            // Remove quotes - S6610 fix: use char overload
            if ((identifier.StartsWith('[') && identifier.EndsWith(']')) ||
                (identifier.StartsWith('`') && identifier.EndsWith('`')))
            {
                identifier = identifier.Substring(1, identifier.Length - 2);
            }
            return identifier;
        }
        return null;
    }

    /// <summary>
    /// Consumes a table name: one identifier, or a schema-qualified name whose parts are each bare or quoted
    /// (<c>sales.orders</c>, <c>"sales"."orders"</c>), returned as the flat name the table is registered under
    /// (issue #874).
    /// </summary>
    /// <returns>The table name, or <c>null</c> when no identifier follows.</returns>
    private string? ConsumeTableName()
    {
        int start = _position;
        while (start < _sql.Length && char.IsWhiteSpace(_sql[start]))
        {
            start++;
        }

        var parts = new List<QualifiedName.NamePart>(2);
        int end = start < _sql.Length ? QualifiedName.ReadParts(_sql, start, parts) : start;
        if (parts.Count < 2)
        {
            return ConsumeIdentifier();
        }

        _position = end;
        return QualifiedName.Join(parts, parts.Count);
    }

    private bool MatchToken(string token)
    {
        var match = MatchAhead(@"^\s*(" + Regex.Escape(token) + @")", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            _position += match.Length;
            return true;
        }
        return false;
    }

    private int? ParseInteger()
    {
        var match = MatchAhead(@"^\s*(\d+)", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            _position += match.Length;
            return int.Parse(match.Groups[1].Value);
        }
        return null;
    }

    /// <summary>
    /// Parses a SQLite LIMIT/OFFSET integer expression (<c>LIMIT 1 + 1</c>, <c>LIMIT -1 OFFSET 2</c>) and leaves
    /// the position on the next delimiter (comma, OFFSET keyword, closing parenthesis, semicolon or end).
    /// </summary>
    private bool TryParsePagingExpression(out long value)
    {
        value = 0;
        int start = _position;
        int depth = 0;
        char quote = '\0';
        int i = start;
        while (i < _sql.Length)
        {
            char c = _sql[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    if (quote is '\'' or '"' && i + 1 < _sql.Length && _sql[i + 1] == quote)
                    {
                        i += 2;
                        continue;
                    }

                    quote = '\0';
                }

                i++;
                continue;
            }

            if (c is '\'' or '"' or '`')
            {
                quote = c;
                i++;
                continue;
            }

            if (c == '[')
            {
                quote = ']';
                i++;
                continue;
            }

            if (c == '(')
            {
                depth++;
                i++;
                continue;
            }

            if (c == ')')
            {
                if (depth == 0)
                {
                    break;
                }

                depth--;
                i++;
                continue;
            }

            if (depth == 0 && c is ',' or ';')
            {
                break;
            }

            if (depth == 0 && c is 'O' or 'o' &&
                string.Compare(_sql, i, "OFFSET", 0, 6, StringComparison.OrdinalIgnoreCase) == 0 &&
                (i == 0 || !(char.IsLetterOrDigit(_sql[i - 1]) || _sql[i - 1] == '_')) &&
                (i + 6 >= _sql.Length || !(char.IsLetterOrDigit(_sql[i + 6]) || _sql[i + 6] == '_')))
            {
                break;
            }

            i++;
        }

        string text = _sql[start..i].Trim();
        if (text.Length > 0 && SqlParser.TryEvaluatePagingExpression(text, out value))
        {
            _position = i;
            return true;
        }

        // A parameterised LIMIT (@p) is not a constant here: leave the position untouched so the strict parse
        // fails and the typed-parameter path binds the value before the legacy pager reads it.
        return false;
    }

    private static bool IsReservedKeyword(string keyword)
    {
        string[] reserved =
        [
            "SELECT", "FROM", "WHERE", "JOIN", "LEFT", "RIGHT", "FULL", "INNER", "OUTER", "CROSS",
            "ON", "NATURAL", "USING", "GROUP", "BY", "HAVING", "ORDER", "LIMIT", "OFFSET",
            "GRAPH_RAG", "WITH", "SCORE", "CONTEXT", "TOP_K",
            "OPTIONALLY", "SOME", "NONE",
            "UNION", "INTERSECT", "EXCEPT", "FETCH", "FIRST", "NEXT", "ROW", "ROWS", "ONLY", "TIES", "PERCENT", "LATERAL",
            "RETURNING", "RECURSIVE", "SAVEPOINT", "RELEASE", "ROLLBACK",
            "BEGIN", "IMMEDIATE", "EXCLUSIVE", "EXPLAIN",
            // FROM a WINDOW w AS (…): read as the table's alias, the WINDOW clause was refused.
            "WINDOW"
        ];
        return reserved.Contains(keyword.ToUpperInvariant());
    }

}
