// <copyright file="SqlParser.Helpers.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.DataStructures;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// SqlParser partial class containing helper methods:
/// Parameter binding, value parsing, SQL sanitization, WHERE clause parsing, etc.
/// OPTIMIZED: Uses StringBuilder for O(n) parameter binding, HashSet for deduplication.
/// </summary>
public partial class SqlParser
{
    /// <summary>
    /// True when the statement uses SQLite's <c>IN (VALUES (â€¦))</c> list form. The AST evaluator does not read that form
    /// yet, so such a statement keeps the binder â€” the documented fallback of issue #674 step 1 â€” instead of being
    /// parsed into an empty list, which is how <c>WHERE node_type IN (VALUES (@p0))</c> returned no rows.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns><c>true</c> when the form is present.</returns>
    private static bool HasValuesInList(string sql) =>
        Regex.IsMatch(sql, @"\bIN\s*\(\s*VALUES\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Finds PostgreSQL's cast operator (<c>::</c>) outside string literals and quoted identifiers, so a statement that
    /// uses it is refused instead of having the rest of itself silently dropped (issue #685 row 7).
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns>The index of the operator, or <see langword="null"/> when the statement does not use it.</returns>
    private static int? FindPostgresCastOperator(string sql)
    {
        char quote = '\0';
        int i = 0;
        while (i < sql.Length - 1)
        {
            char c = sql[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    // A doubled quote is an escaped quote, not the end of the literal.
                    if (i + 1 < sql.Length && sql[i + 1] == quote)
                    {
                        i += 2;
                        continue;
                    }

                    quote = '\0';
                }

                i++;
                continue;
            }

            if (c is '\'' or '"' or '`' or '[')
            {
                quote = c == '[' ? ']' : c;
                i++;
                continue;
            }

            if (c == ':' && sql[i + 1] == ':' && (i == 0 || sql[i - 1] != ':') && i + 2 < sql.Length && char.IsLetter(sql[i + 2]))
            {
                return i;
            }

            i++;
        }

        return null;
    }

    // Issue #958: JSON_ARRAYAGG and JSON_OBJECTAGG are aggregates of the ANSI SQL/JSON surface, so a SELECT that
    // calls them is an aggregating SELECT.
    private static readonly System.Text.RegularExpressions.Regex AggregateCallPattern = new(
        @"(?<![\w.$@])(?<name>COUNT|SUM|AVG|MIN|MAX|TOTAL|GROUP_CONCAT|STRING_AGG|JSON_ARRAYAGG|JSON_OBJECTAGG)\s*\(",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly System.Text.RegularExpressions.Regex StringLiteralPattern = new(
        @"'(?:[^']|'')*'",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// True when the select list of <paramref name="sql"/> (the text before its top-level FROM) calls an aggregate
    /// function. A name inside a string literal does not count, and neither does a column such as <c>t.count</c>, nor
    /// <c>min(a, b)</c> or <c>max(a, b)</c>, which with two or more arguments are SQLite's scalar functions.
    /// </summary>
    /// <param name="sql">The SELECT statement.</param>
    private static bool HasAggregateCall(string sql)
    {
        var fromAt = IndexOfTopLevelKeyword(sql, SqlConstants.FROM, 0);
        var selectList = StringLiteralPattern.Replace(fromAt >= 0 ? sql[..fromAt] : sql, "''");
        foreach (System.Text.RegularExpressions.Match call in AggregateCallPattern.Matches(selectList))
        {
            var name = call.Groups["name"].Value;
            if (!(name.Equals("MIN", StringComparison.OrdinalIgnoreCase) || name.Equals("MAX", StringComparison.OrdinalIgnoreCase)) ||
                !HasTopLevelComma(selectList, call.Index + call.Length))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when the argument list that starts at <paramref name="start"/> holds a comma of its own.</summary>
    private static bool HasTopLevelComma(string text, int start)
    {
        int depth = 0;
        for (int i = start; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '(':
                    depth++;
                    break;
                case ')' when depth == 0:
                    return false;
                case ')':
                    depth--;
                    break;
                case ',' when depth == 0:
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Detects the "( SELECT" subquery-start pattern without allocating a Regex Match.
    /// Span scan replicating SubqueryStartRegex: "\(\s*SELECT\b" (IgnoreCase, CultureInvariant).
    /// </summary>
    private static bool HasSubqueryStart(ReadOnlySpan<char> sql)
    {
        for (int i = 0; i < sql.Length; i++)
        {
            if (sql[i] != '(')
                continue;

            int j = i + 1;
            while (j < sql.Length && char.IsWhiteSpace(sql[j]))
            {
                j++;
            }

            if (j + 6 > sql.Length || !sql.Slice(j, 6).Equals("SELECT", StringComparison.OrdinalIgnoreCase))
                continue;

            // Word boundary after "SELECT": next char is absent or not a word char.
            int k = j + 6;
            if (k >= sql.Length || (!char.IsLetterOrDigit(sql[k]) && sql[k] != '_'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when the statement carries a top-level set operation (<c>UNION</c> / <c>UNION ALL</c> / <c>INTERSECT</c> /
    /// <c>EXCEPT</c>) â€” the keyword outside string literals, quoted identifiers and parentheses. The routing in
    /// <c>ExecuteSelectQuery</c> uses it to send the statement to <c>AstExecutor.ExecuteSetOperation</c> instead of letting
    /// the legacy single-table path treat the second arm as part of the first arm's WHERE clause (measured 2026-12-15:
    /// <c>SELECT id FROM t WHERE id = 1 UNION SELECT id FROM t WHERE id = 2</c> answered one row in directory mode and
    /// none in single-file mode).
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns><c>true</c> when a set-operation keyword appears at the top level.</returns>
    private static bool HasTopLevelSetOperation(ReadOnlySpan<char> sql)
    {
        int depth = 0;
        char quote = '\0';

        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];

            if (quote != '\0')
            {
                if (c == quote)
                {
                    // A doubled quote inside a literal/identifier is an escaped quote, not its end.
                    if (i + 1 < sql.Length && sql[i + 1] == quote)
                    {
                        i += 2;
                        continue;
                    }

                    quote = '\0';
                }

                i++;
                continue;
            }

            if (c == '\'' || c == '"' || c == '`' || c == '[')
            {
                quote = c == '[' ? ']' : c;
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
                depth = Math.Max(0, depth - 1);
                i++;
                continue;
            }

            if (depth != 0 || !char.IsLetter(c))
            {
                i++;
                continue;
            }

            // Keyword start: the previous character must not be part of an identifier.
            if (i > 0 && (char.IsLetterOrDigit(sql[i - 1]) || sql[i - 1] == '_'))
            {
                i++;
                continue;
            }

            if (KeywordAt(sql, i, "UNION") || KeywordAt(sql, i, "INTERSECT") || KeywordAt(sql, i, "EXCEPT"))
            {
                return true;
            }

            i++;
        }

        return false;

        static bool KeywordAt(ReadOnlySpan<char> text, int start, string keyword) =>
            start + keyword.Length <= text.Length
            && text.Slice(start, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase)
            && (start + keyword.Length == text.Length
                || (!char.IsLetterOrDigit(text[start + keyword.Length]) && text[start + keyword.Length] != '_'));
    }

    /// <summary>
    /// Extracts the main query's table name from the FROM clause, ignoring subqueries.
    /// Handles cases like: SELECT c.name, (SELECT MAX(amount) FROM orders) FROM customers
    /// Returns: "customers" (not "orders" which is inside a subquery).
    /// </summary>
    private static string? ExtractMainTableNameFromSql(string sql, int fromKeywordIndex)
    {
        int parenthesisDepth = 0;
        int fromPosition = -1;
        
        // Find the FROM keyword at parenthesis depth 0 (main query level). A string literal is skipped, so a parenthesis
        // inside one (`SELECT 'sum(' || name FROM t`) does not hide the FROM after it.
        int i = fromKeywordIndex;
        while (i < sql.Length - 4)
        {
            char c = sql[i];

            if (c == '\'')
            {
                int literalEnd = SqlLiteralScanner.SkipLiteral(sql, i);
                if (literalEnd < 0)
                {
                    return null;
                }

                i = literalEnd;
                continue;
            }

            if (c == '(')
            {
                parenthesisDepth++;
                i++;
                continue;
            }

            if (c == ')')
            {
                parenthesisDepth--;
                i++;
                continue;
            }

            if (parenthesisDepth == 0 && i + 4 <= sql.Length &&
                sql.AsSpan(i, 4).Equals(SqlConstants.FROM, StringComparison.OrdinalIgnoreCase) &&
                (i == 0 || char.IsWhiteSpace(sql[i - 1])) &&
                (i + 4 >= sql.Length || char.IsWhiteSpace(sql[i + 4])))
            {
                fromPosition = i + 4;
                break;
            }

            i++;
        }
        
        if (fromPosition < 0)
        {
            return null;
        }
        
        // Extract table name after FROM keyword
        // Skip whitespace
        while (fromPosition < sql.Length && char.IsWhiteSpace(sql[fromPosition]))
        {
            fromPosition++;
        }
        
        if (fromPosition >= sql.Length)
        {
            return null;
        }
        
        // The table name is one identifier token: a quoted name ("my table", [t], `t`) is read to its closing quote and
        // unquoted, so the scan does not stop at a space inside it (issue #778). A derived table ("(") reads no
        // identifier and returns null, as before.
        if (!SqlIdentifierScanner.TryReadIdentifier(sql.AsSpan(), fromPosition, out int start, out int end))
        {
            return null;
        }

        var name = SqlIdentifierScanner.IdentifierText(sql.AsSpan(start, end - start));
        return name.Length == 0 ? null : name;
    }

    /// <summary>
    /// The WHERE clause of a tokenised statement: the tokens after WHERE up to the first GROUP, HAVING, ORDER or LIMIT
    /// outside parentheses; <see langword="null"/> without a WHERE.
    /// </summary>
    /// <remarks>
    /// The clause used to run to ORDER or LIMIT only (and to the end for COUNT(*)), so <c>WHERE id * 2 &gt; 5 GROUP BY
    /// name</c> reached the evaluators with its GROUP BY attached. The expression evaluator could not read that, and the
    /// column-name readers took <c>id</c> as the column and <c>*</c> as the operator: every row matched.
    /// </remarks>
    private static string? ExtractWhereClause(string[] parts, int whereIdx)
    {
        if (whereIdx <= 0)
        {
            return null;
        }

        int end = parts.Length;
        int depth = 0;
        for (int i = whereIdx + 1; i < parts.Length && end == parts.Length; i++)
        {
            var part = parts[i];
            if (depth == 0 &&
                (part.Equals("GROUP", StringComparison.OrdinalIgnoreCase) ||
                 part.Equals("HAVING", StringComparison.OrdinalIgnoreCase) ||
                 part.Equals(SqlConstants.ORDER, StringComparison.OrdinalIgnoreCase) ||
                 part.Equals(SqlConstants.LIMIT, StringComparison.OrdinalIgnoreCase)))
            {
                end = i;
            }

            bool quoted = false;
            foreach (char c in part)
            {
                if (c == '\'')
                {
                    quoted = !quoted;
                }
                else if (!quoted)
                {
                    depth += c switch { '(' => 1, ')' => -1, _ => 0 };
                }
            }
        }

        // A hexadecimal literal (WHERE id = 0x2) is read in decimal: the table evaluators take a value as text.
        return SqlScalarExpression.ReplaceHexIntegerLiterals(string.Join(" ", parts, whereIdx + 1, end - whereIdx - 1));
    }

    /// <summary>
    /// Parses a WHERE clause to extract the column names being used.
    /// OPTIMIZED: Uses HashSet for automatic deduplication (25-35% faster).
    /// </summary>
    private static List<string> ParseWhereColumns(string where)
    {
        var columns = new HashSet<string>(); // âœ… Auto-dedup, no Distinct() needed
        var tokens = where.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if ((i % 4 == 0 || (i > 0 && (tokens[i-1] == "AND" || tokens[i-1] == "OR"))) 
                && !string.IsNullOrEmpty(token) && char.IsLetter(token[0]))
            {
                columns.Add(token);
            }
        }
        return [.. columns]; // C# 12 collection expression
    }

    /// <summary>
    /// Span fast path for a plain numeric literal of <paramref name="type"/>: no string materialisation, no
    /// NULL/hex/unquote pass, and one parse instead of two (the text route ran <see cref="IsPlainSetLiteral(ReadOnlySpan{char})"/>'s
    /// double.TryParse for the computed-value gate and then <see cref="ParseValue"/>'s own parse). The number
    /// styles are ParseValue's own (InvariantCulture), so the value is identical. Returns false for anything
    /// that is not a bare numeric body â€” quoted text, NULL, a hex literal (0x.., which ParseValue rewrites to
    /// decimal), an expression, or any other column type â€” and the caller keeps the text route and its exact
    /// semantics.
    /// </summary>
    /// <param name="raw">The literal text as scanned (may carry surrounding whitespace).</param>
    /// <param name="type">The target column's data type.</param>
    /// <param name="value">The parsed value when the span was a plain numeric literal.</param>
    /// <returns>True when the literal was parsed here; false means "use ParseValue".</returns>
    internal static bool TryParsePlainNumericLiteral(ReadOnlySpan<char> raw, DataType type, out object? value)
    {
        value = null;
        var span = raw.Trim();
        if (span.IsEmpty)
        {
            return false;
        }

        char first = span[0];
        if (!(char.IsAsciiDigit(first) || first is '-' or '+' or '.'))
        {
            return false;
        }

        var magnitude = first is '-' or '+' ? span[1..].TrimStart() : span;
        if (magnitude.Length >= 2 && magnitude[0] == '0' && magnitude[1] is 'x' or 'X')
        {
            return false; // a hex literal: ParseValue rewrites it to decimal, keep that route
        }

        switch (type)
        {
            case DataType.Real:
                if (double.TryParse(span, System.Globalization.NumberStyles.Float | System.Globalization.NumberStyles.AllowThousands, System.Globalization.CultureInfo.InvariantCulture, out var real))
                {
                    value = real;
                    return true;
                }

                return false;

            case DataType.Long:
            case DataType.RowRef:
                if (long.TryParse(span, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var longValue))
                {
                    value = longValue;
                    return true;
                }

                return false;

            case DataType.Integer:
                if (int.TryParse(span, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var intValue))
                {
                    value = intValue;
                    return true;
                }

                return false;

            case DataType.Decimal:
                if (decimal.TryParse(span, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var decimalValue))
                {
                    value = decimalValue;
                    return true;
                }

                return false;

            default:
                return false;
        }
    }

    /// <summary>
    /// Parses a string value to the specified data type.
    /// Made public for use in batch INSERT optimization.
    /// </summary>
    public static object? ParseValue(string val, DataType type)
    {
        // A bare NULL keyword is the null value; a quoted 'NULL' is the four-character string. The order matters,
        // so the literal is unquoted only after this check.
        if (val.Equals("NULL", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Exactly one pair of quotes is removed and SQL quote doubling is collapsed ('it''s' â†’ it's), through
        // SqlLiteralScanner â€” the same definition every statement scanner uses. The previous form stripped
        // repeatedly, so a value that ended in a quote lost it (a parameter holding `'` stored an empty string),
        // and it never collapsed doubling, so 'it''s' reached storage as it''s. Both are known issue 7.
        // An unquoted hexadecimal literal (0x10, -0x2) is the integer SQLite reads, so it is written in decimal for
        // every type but a blob, which keeps reading 0x0102 as bytes (the form SQL generators write a byte[] in).
        // Quoted, '0x10' stays text.
        if (type != DataType.Blob && TryParseHexLiteral(val, out var hexValue))
        {
            val = hexValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        val = SqlLiteralScanner.Unquote(val);

        try
        {
            if (type == DataType.Boolean)
            {
                if (val.Equals("1", StringComparison.OrdinalIgnoreCase) ||
                    val.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
                if (val.Equals("0", StringComparison.OrdinalIgnoreCase) ||
                    val.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
                if (int.TryParse(val, out var intBool))
                {
                    return intBool != 0;
                }
                return bool.Parse(val);
            }

            return type switch
            {
                // âœ… FIX (Known Issue 6): Actionable overflow message instead of the generic
                // "Value was either too large or too small for an Int32". Values like
                // DateTime.UtcNow.Ticks (~6.4e17) exceed Int32; point the user to BIGINT/LONG
                // or the opt-in DatabaseConfig.UseSqliteIntegerAffinity (SQLite INTEGER â†’ Int64).
                DataType.Integer => ParseInt32Checked(val),
                DataType.String => val,
                DataType.Real => double.Parse(val, System.Globalization.CultureInfo.InvariantCulture),
                DataType.Blob => ParseBlobValue(val),
                DataType.DateTime => ParseDateTime(val),
                DataType.Long => long.Parse(val, System.Globalization.CultureInfo.InvariantCulture),
                DataType.Decimal => TypeConverter.NormalizeDecimal(decimal.Parse(val, System.Globalization.CultureInfo.InvariantCulture)),
                DataType.Ulid => Ulid.Parse(val),
                DataType.Guid => ParseGuidValue(val),
                DataType.RowRef => long.Parse(val, System.Globalization.CultureInfo.InvariantCulture),
                DataType.Vector => ParseVectorValue(val),
                _ => val,
            };
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Invalid value '{val}' for data type {type}: {ex.Message}");
        }
    }

    /// <summary>
    /// Parses a blob literal. Three forms reach this method and all three are accepted: SharpCoreDB's own
    /// parameter renderer writes base64, SQLite's hex blob literal is <c>X'0102'</c>, and SQL generators that
    /// render binary as SQL â€” linq2db's SQLite dialect among them â€” write <c>0x0102</c>. Accepting only base64
    /// made a bound <c>byte[]</c> impossible to express through generated SQL.
    /// </summary>
    /// <param name="val">The literal text (one pair of surrounding quotes already removed).</param>
    /// <returns>The bytes.</returns>
    private static byte[] ParseBlobValue(string val)
    {
        if (val.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return Convert.FromHexString(val[2..]);
        }

        if (val.Length >= 3 && (val[0] == 'X' || val[0] == 'x') && val[1] == '\'')
        {
            return Convert.FromHexString(val[2..].TrimEnd('\''));
        }

        return Convert.FromBase64String(val);
    }

    /// <summary>
    /// Parses a Guid literal. SQLite has no Guid type: providers store it as text or as a 16-byte blob, and
    /// linq2db's SQLite dialect renders it as a hex blob literal (<c>0xâ€¦</c>), exactly like <c>byte[]</c>. The
    /// blob form is read back with .NET's byte order, which is the order the provider wrote it in.
    /// </summary>
    /// <param name="val">The literal text.</param>
    /// <returns>The Guid.</returns>
    private static Guid ParseGuidValue(string val)
    {
        if (val.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return new Guid(Convert.FromHexString(val[2..]));
        }

        if (val.Length >= 3 && (val[0] == 'X' || val[0] == 'x') && val[1] == '\'')
        {
            return new Guid(Convert.FromHexString(val[2..].TrimEnd('\'')));
        }

        return Guid.Parse(val);
    }

    /// <summary>
    /// Parses an Int32 from string with an actionable overflow message.
    /// âœ… FIX (Known Issue 6): When the value exceeds Int32, tell the user how to resolve it
    /// (use BIGINT/LONG or enable DatabaseConfig.UseSqliteIntegerAffinity for SQLite semantics).
    /// </summary>
    private static int ParseInt32Checked(string val)
    {
        try
        {
            return int.Parse(val, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (OverflowException)
        {
            throw new InvalidOperationException(
                $"Value '{val}' exceeds the Int32 range for an INTEGER column. " +
                $"Declare the column as BIGINT or LONG, or set " +
                $"DatabaseConfig.UseSqliteIntegerAffinity = true to map INTEGER to Int64 (SQLite behavior).");
        }
    }

    /// <summary>
    /// Parses DateTime from string with support for multiple formats.
    /// Handles: 'yyyy-MM-dd HH:mm:ss', 'yyyy-MM-dd', ISO8601, etc.
    /// <para>
    /// A <c>DATETIME</c> column stores the UTC instant, so the text is read as UTC: <c>'…Z'</c> and <c>'…+02:00'</c>
    /// denote the instant they name and text without an offset is UTC. Reading with
    /// <see cref="System.Globalization.DateTimeStyles.None"/> and then relabelling the result UTC — what this method did
    /// — turned <c>'2026-06-01T12:00:00.25Z'</c> into 14:00 on a UTC+2 machine (issue #922).
    /// </para>
    /// </summary>
    private static DateTime ParseDateTime(string val)
    {
        // Try common formats first for performance
        string[] formats = [
            "yyyy-MM-dd HH:mm:ss",     // SharpCoreDB default
            "yyyy-MM-dd'T'HH:mm:ss",   // ISO 8601
            "yyyy-MM-dd",               // Date only
            "yyyy-MM-ddTHH:mm:ssZ",    // ISO 8601 with Z
            "yyyy-MM-dd HH:mm:ss.fff"  // With milliseconds
        ];

        if (DateTime.TryParseExact(val, formats,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var result))
        {
            // ✅ FIX: Always specify UTC kind for consistent storage
            return DateTime.SpecifyKind(result, DateTimeKind.Utc);
        }

        // Fallback to general parse (the same UTC reading: '…Z', fractional seconds, offsets)
        return Services.SqlLiteralFormatter.ParseUtc(val);
    }

    /// <summary>
    /// Parses a vector value. Delegates to <see cref="DataStructures.VectorBinaryCodec.TryParse"/> â€” the single
    /// definition of the accepted textual forms (JSON float array, base64 blob, 0x hex blob) â€” so the SQL path
    /// and the parameter binder cannot disagree about what a vector literal is.
    /// </summary>
    /// <param name="val">The literal text.</param>
    /// <returns>The parsed float array.</returns>
    private static object ParseVectorValue(string val)
    {
        if (DataStructures.VectorBinaryCodec.TryParse(val, out var vector))
        {
            return vector;
        }

        throw new InvalidOperationException(
            $"Invalid VECTOR literal '{val}'. Expected a JSON float array like [0.5, 0.25], a base64 blob or a 0x hex blob.");
    }

    /// <summary>
    /// Evaluates a WHERE clause condition for JOIN operations.
    /// </summary>
    public static bool EvaluateJoinWhere(Dictionary<string, object> row, string where)
    {
        if (string.IsNullOrEmpty(where))
        {
            return true;
        }

        // âœ… Issue #348: strip redundant outer parentheses so "(a = 1 OR b = 2)" evaluates
        // like "a = 1 OR b = 2" (a leading "(" would otherwise stick to the column name).
        where = SqlInPredicate.StripOuterParentheses(where);

        // A computed operand (strftime('%Y', at) = '2025', length(name) = 4) is evaluated by the shared scalar
        // evaluator. The whitespace split below cut a function call apart, so UPDATE and DELETE with such a WHERE
        // changed no row.
        if (SqlScalarExpression.TryEvaluateCondition(row, where, out var computedMatch))
        {
            return computedMatch;
        }

        // SQL whitespace may be any kind: splitting on the space character alone left a tab- or
        // newline-separated condition as a single unusable token.
        var parts = where.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 3)
        {
            return EvaluateSimpleCondition(row, parts);
        }
        else
        {
            return EvaluateComplexCondition(row, parts);
        }
    }

    /// <summary>
    /// Evaluates a simple condition (single comparison).
    /// </summary>
    private static bool EvaluateSimpleCondition(Dictionary<string, object> row, string[] parts)
    {
        var key = parts[0].Trim();
        var op = parts[1].Trim();

        // âœ… Parity (BETWEEN): "price BETWEEN 10 AND 16" -> parts = [price, BETWEEN, 10, AND, 16]
        if (op.Equals("BETWEEN", StringComparison.OrdinalIgnoreCase) && parts.Length >= 5)
        {
            var low = parts[2].Trim().Trim('\'', '"');
            var high = parts[4].Trim().Trim('\'', '"');
            return EvaluateBetween(row, key, low, high);
        }

        // Handle IS NOT NULL (parts: key, IS, NOT, NULL)
        if (op.Equals("IS", StringComparison.OrdinalIgnoreCase)
            && parts.Length >= 4
            && parts[2].Trim().Equals("NOT", StringComparison.OrdinalIgnoreCase)
            && parts[3].Trim().Equals("NULL", StringComparison.OrdinalIgnoreCase))
        {
            return row.TryGetValue(key, out var v) && v is not null && v is not DBNull;
        }

        // Handle IS NULL (parts: key, IS, NULL)
        if (op.Equals("IS", StringComparison.OrdinalIgnoreCase)
            && parts.Length >= 3
            && parts[2].Trim().Equals("NULL", StringComparison.OrdinalIgnoreCase))
        {
            return !row.TryGetValue(key, out var v) || v is null || v is DBNull;
        }

        // Handle IS SOME (parts: key, IS, SOME)
        if (op.Equals("IS", StringComparison.OrdinalIgnoreCase)
            && parts.Length >= 3
            && parts[2].Trim().Equals("SOME", StringComparison.OrdinalIgnoreCase))
        {
            return row.TryGetValue(key, out var v) && v is not null and not DBNull;
        }

        // Handle IS NONE (parts: key, IS, NONE)
        if (op.Equals("IS", StringComparison.OrdinalIgnoreCase)
            && parts.Length >= 3
            && parts[2].Trim().Equals("NONE", StringComparison.OrdinalIgnoreCase))
        {
            return !row.TryGetValue(key, out var v) || v is null or DBNull;
        }

        var value = parts[2].Trim().Trim('\'');

        if (value.Equals("NULL", StringComparison.OrdinalIgnoreCase))
        {
            value = null;
        }

        if (!row.ContainsKey(key))
        {
            return false;
        }

        var rowValue = row[key];
        return EvaluateOperator(rowValue, op, value);
    }

    /// <summary>
    /// Evaluates a complex condition (multiple comparisons).
    /// </summary>
    private static bool EvaluateComplexCondition(Dictionary<string, object> row, string[] parts)
    {
        // Parse sequence: expr (AND|OR expr)*
        bool? current = null;
        string? pendingLogic = null; // AND or OR
        int i = 0;
        while (i + 2 < parts.Length)
        {
            var key = parts[i].Trim();
            var op = parts[i + 1].Trim();

            bool expr;
            int consumed;

            // Handle IS NOT NULL (4 tokens: key IS NOT NULL)
            if (op.Equals("IS", StringComparison.OrdinalIgnoreCase)
                && i + 3 < parts.Length
                && parts[i + 2].Trim().Equals("NOT", StringComparison.OrdinalIgnoreCase)
                && parts[i + 3].Trim().Equals("NULL", StringComparison.OrdinalIgnoreCase))
            {
                expr = row.TryGetValue(key, out var v) && v is not null && v is not DBNull;
                consumed = 4;
            }
            // Handle IS NULL (3 tokens: key IS NULL)
            else if (op.Equals("IS", StringComparison.OrdinalIgnoreCase)
                     && parts[i + 2].Trim().Equals("NULL", StringComparison.OrdinalIgnoreCase))
            {
                expr = !row.TryGetValue(key, out var v) || v is null || v is DBNull;
                consumed = 3;
            }
            // Handle IS SOME (3 tokens: key IS SOME)
            else if (op.Equals("IS", StringComparison.OrdinalIgnoreCase)
                     && parts[i + 2].Trim().Equals("SOME", StringComparison.OrdinalIgnoreCase))
            {
                expr = row.TryGetValue(key, out var v) && v is not null and not DBNull;
                consumed = 3;
            }
            // Handle IS NONE (3 tokens: key IS NONE)
            else if (op.Equals("IS", StringComparison.OrdinalIgnoreCase)
                     && parts[i + 2].Trim().Equals("NONE", StringComparison.OrdinalIgnoreCase))
            {
                expr = !row.TryGetValue(key, out var v) || v is null or DBNull;
                consumed = 3;
            }
            else
            {
                // âœ… Parity (BETWEEN): "price BETWEEN 10 AND 16" -> 5 tokens: key BETWEEN low AND high
                if (op.Equals("BETWEEN", StringComparison.OrdinalIgnoreCase) && i + 4 < parts.Length)
                {
                    var low = parts[i + 2].Trim().Trim('\'');
                    var high = parts[i + 4].Trim().Trim('\'');
                    expr = row.ContainsKey(key) && EvaluateBetween(row, key, low, high);
                    consumed = 5;
                }
                else
                {
                    var value = parts[i + 2].Trim().Trim('\'');

                    if (value.Equals("NULL", StringComparison.OrdinalIgnoreCase))
                    {
                        value = null;
                    }

                    // SQLite's ESCAPE clause â€” `col LIKE 'p~_%' ESCAPE '~'`, which is what linq2db's SQLite
                    // dialect emits for string.StartsWith â€” makes the next character literal.
                    char? likeEscape = null;
                    if ((op.Equals("LIKE", StringComparison.OrdinalIgnoreCase) || op.Equals("NOT LIKE", StringComparison.OrdinalIgnoreCase))
                        && i + 4 < parts.Length
                        && parts[i + 3].Trim().Equals("ESCAPE", StringComparison.OrdinalIgnoreCase))
                    {
                        var escapeToken = parts[i + 4].Trim().Trim('\'');
                        if (escapeToken.Length > 0)
                        {
                            likeEscape = escapeToken[0];
                        }

                        consumed = 5;
                    }
                    else
                    {
                        consumed = 3;
                    }

                    expr = false;
                    if (row.ContainsKey(key))
                    {
                        var rowValue = row[key];
                        expr = EvaluateOperator(rowValue, op, value, likeEscape: likeEscape);
                    }
                }
            }

            if (current is null)
            {
                current = expr;
            }
            else if (pendingLogic == "AND")
            {
                current = current.Value && expr;
            }
            else if (pendingLogic == "OR")
            {
                current = current.Value || expr;
            }

            // Move index to next token after this expression
            i += consumed;
            // Read logical connector if present
            if (i < parts.Length)
            {
                var logic = parts[i].AsSpan().Trim();
                if (logic.Equals("AND", StringComparison.OrdinalIgnoreCase))
                {
                    pendingLogic = "AND";
                    i += 1;
                }
                else if (logic.Equals("OR", StringComparison.OrdinalIgnoreCase))
                {
                    pendingLogic = "OR";
                    i += 1;
                }
                else
                {
                    pendingLogic = null;
                }
            }
        }

        return current ?? false;
    }

    /// <summary>
    /// Compares two string values using the specified collation.
    /// âœ… COLLATE Phase 3: Hot path â€” uses Span-based comparison for NOCASE to avoid allocations.
    /// </summary>
    /// <param name="left">Left string to compare.</param>
    /// <param name="right">Right string to compare.</param>
    /// <param name="collation">Collation type to use.</param>
    /// <returns>
    /// &lt; 0 if left is less than right,
    /// 0 if equal,
    /// &gt; 0 if left is greater than right.
    /// </returns>
    private static int CompareWithCollation(ReadOnlySpan<char> left, ReadOnlySpan<char> right, CollationType collation)
    {
        return collation switch
        {
            CollationType.Binary => left.SequenceCompareTo(right),
            CollationType.NoCase => left.CompareTo(right, StringComparison.OrdinalIgnoreCase),
            CollationType.RTrim => left.TrimEnd().SequenceCompareTo(right.TrimEnd()),
            CollationType.UnicodeCaseInsensitive 
                => left.CompareTo(right, StringComparison.CurrentCultureIgnoreCase),
            _ => left.SequenceCompareTo(right),
        };
    }

    /// <summary>
    /// Equality comparison using collation rules.
    /// âœ… COLLATE Phase 3: Used by WHERE clause evaluation.
    /// </summary>
    /// <param name="left">Left string.</param>
    /// <param name="right">Right string.</param>
    /// <param name="collation">Collation type.</param>
    /// <returns>True if equal according to collation rules.</returns>
    private static bool EqualsWithCollation(string? left, string? right, CollationType collation)
    {
        if (left is null || right is null)
            return left == right;

        return collation switch
        {
            CollationType.Binary => left.Equals(right, StringComparison.Ordinal),
            CollationType.NoCase => left.Equals(right, StringComparison.OrdinalIgnoreCase),
            CollationType.RTrim => left.TrimEnd().Equals(right.TrimEnd(), StringComparison.Ordinal),
            CollationType.UnicodeCaseInsensitive 
                => left.Equals(right, StringComparison.CurrentCultureIgnoreCase),
            _ => left.Equals(right, StringComparison.Ordinal),
        };
    }

    /// <summary>
    /// Evaluates an operator comparison.
    /// âœ… COLLATE Phase 3: Now supports collation-aware string comparisons.
    /// OPTIMIZED: Cache ToString() result to avoid repeated conversions.
    /// </summary>
    /// <param name="rowValue">The row value to compare.</param>
    /// <param name="op">The comparison operator (=, !=, &lt;, &lt;=, &gt;, &gt;=, LIKE, IN, etc.).</param>
    /// <param name="value">The value to compare against.</param>
    /// <param name="collation">Optional collation type for string comparisons. Defaults to Binary (case-sensitive).</param>
    /// <returns>True if the comparison evaluates to true, false otherwise.</returns>
    private static bool EvaluateOperator(object? rowValue, string op, string? value, CollationType collation = CollationType.Binary, char? likeEscape = null)
    {
        // Convert types for accurate numeric/date comparisons
        object? rhs = value;
        if (rowValue is not null && value is not null)
        {
            try
            {
                var targetType = rowValue.GetType();
                if (targetType == typeof(int)) rhs = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                else if (targetType == typeof(long)) rhs = long.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                else if (targetType == typeof(double)) rhs = double.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                else if (targetType == typeof(decimal)) rhs = decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                else if (targetType == typeof(bool)) rhs = (value.Equals("1") || value.Equals("true", StringComparison.OrdinalIgnoreCase));
                // issue #922: the text is the UTC instant it denotes ('…Z' and offsets included), not local time
                else if (targetType == typeof(DateTime)) rhs = Services.SqlLiteralFormatter.ParseUtc(value);
            }
            catch
            {
                // Fallback to string compare
                rhs = value;
            }
        }
        
        // âœ… COLLATE Phase 3: Collation-aware comparison function
        int Compare(object? a, object? b)
        {
            if (a is IComparable ca && b is not null && a.GetType() == b.GetType())
                return ca.CompareTo(b);
            
            // Fallback to string comparison with collation
            var sa = a?.ToString();
            var sb = b?.ToString();
            
            if (sa is null || sb is null)
                return string.Compare(sa, sb, StringComparison.Ordinal);
            
            return CompareWithCollation(sa.AsSpan(), sb.AsSpan(), collation);
        }
        
        string? rowValueStr = rowValue?.ToString();
        
        return op switch
        {
            // âœ… COLLATE Phase 3: Use collation-aware equality
            "=" => EqualsWithCollation(rowValueStr, value, collation),
            "!=" => !EqualsWithCollation(rowValueStr, value, collation),
            "<" => Compare(rowValue, rhs) < 0,
            "<=" => Compare(rowValue, rhs) <= 0,
            ">" => Compare(rowValue, rhs) > 0,
            ">=" => Compare(rowValue, rhs) >= 0,
            // âœ… Parity: NULL matches nothing (SQL) and %/_ patterns are honored, with an optional ESCAPE char
            "LIKE" => rowValueStr is not null && value is not null && LikeMatch(rowValueStr, value, likeEscape),
            "NOT LIKE" => rowValueStr is not null && value is not null && !LikeMatch(rowValueStr, value, likeEscape),
            "REGEXP" => rowValueStr is not null && value is not null && Regex.IsMatch(rowValueStr, value, RegexOptions.None, TimeSpan.FromSeconds(1)),
            "NOT REGEXP" => rowValueStr is null || value is null || !Regex.IsMatch(rowValueStr, value, RegexOptions.None, TimeSpan.FromSeconds(1)),
            "IN" => SqlInPredicate.ValueInList(rowValueStr, value),
            "NOT IN" => !SqlInPredicate.ValueInList(rowValueStr, value),
            _ => throw new InvalidOperationException($"Unsupported operator {op}"),
        };
    }

    /// <summary>
    /// Evaluates a BETWEEN condition: key >= low AND key <= high (numeric or string).
    /// âœ… Parity with single-file mode.
    /// </summary>
    private static bool EvaluateBetween(Dictionary<string, object> row, string key, string low, string high)
    {
        if (!row.TryGetValue(key, out var rowVal) || rowVal is null or DBNull)
        {
            return false;
        }

        // âœ… Parity (culture-neutral): numeric comparison. Do NOT round-trip through
        // ToString() + InvariantCulture parse â€” on e.g. nl-NL, 10.5.ToString() yields
        // "10,5" which fails InvariantCulture parsing and breaks BETWEEN. Converting the
        // boxed numeric value directly is culture-independent and matches SQL semantics.
        if (rowVal is not string)
        {
            double valD = 0;
            double lowD = 0;
            double highD = 0;
            bool numeric = false;
            try
            {
                valD = Convert.ToDouble(rowVal, System.Globalization.CultureInfo.InvariantCulture);
                lowD = Convert.ToDouble(low, System.Globalization.CultureInfo.InvariantCulture);
                highD = Convert.ToDouble(high, System.Globalization.CultureInfo.InvariantCulture);
                numeric = true;
            }
            catch
            {
                numeric = false;
            }

            if (numeric)
            {
                return valD >= lowD && valD <= highD;
            }
        }

        // Fallback: string comparison
        return string.CompareOrdinal(rowVal.ToString(), low) >= 0 &&
               string.CompareOrdinal(rowVal.ToString(), high) <= 0;
    }

    /// <summary>
    /// Matches a SQL LIKE pattern (% = any sequence, _ = single char), case-insensitive, with SQLite's optional
    /// <c>ESCAPE</c> character.
    /// </summary>
    private static bool LikeMatch(string input, string pattern, char? escape = null)
        => SqlLikePattern.IsMatch(input, pattern, escape);

    /// <summary>
    /// Binds parameters to a SQL query string, replacing placeholders with actual values.
    /// Supports both named parameters (@paramName) and positional parameters (?).
    /// Delegates to <see cref="ParameterBinder.Bind"/> (position-aware, token-based), the
    /// single source of truth for parameter binding.
    /// </summary>
    private static string BindParameters(string sql, Dictionary<string, object?> parameters)
    {
        return ParameterBinder.Bind(sql, parameters);
    }

    /// <summary>
    /// Parses a COLLATE clause and returns (CollationType, localeName) tuple.
    /// âœ… Phase 9: Supports LOCALE("xx_XX") syntax for culture-specific collations.
    /// Examples:
    /// - "BINARY" â†’ (Binary, null)
    /// - "NOCASE" â†’ (NoCase, null)
    /// - "LOCALE(\"tr_TR\")" â†’ (Locale, "tr_TR")
    /// </summary>
    /// <param name="collateSpec">The remainder after COLLATE keyword.</param>
    /// <returns>Tuple of (CollationType, localeName). localeName is non-null only for Locale type.</returns>
    /// <exception cref="InvalidOperationException">If collation syntax is invalid.</exception>
    private static (CollationType, string?) ParseCollationSpec(string collateSpec)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collateSpec);

        var spec = collateSpec.Trim();

        // Check for LOCALE("xx_XX") syntax
        if (spec.StartsWith("LOCALE", StringComparison.OrdinalIgnoreCase))
        {
            // Extract locale name from LOCALE("xx_XX")
            var localeStart = spec.IndexOf('(');
            var localeEnd = spec.IndexOf(')');

            if (localeStart < 0 || localeEnd < 0 || localeEnd <= localeStart)
            {
                throw new InvalidOperationException(
                    $"Invalid LOCALE syntax. Expected: LOCALE(\"locale_name\"), got: {spec}");
            }

            var localeContent = spec.Substring(localeStart + 1, localeEnd - localeStart - 1).Trim();
            var isQuoted = localeContent.Length >= 2 &&
                ((localeContent[0] == '"' && localeContent[^1] == '"') ||
                 (localeContent[0] == '\'' && localeContent[^1] == '\''));

            if (!isQuoted)
            {
                throw new InvalidOperationException(
                    $"LOCALE collation requires a quoted locale name. Expected: LOCALE(\"locale_name\"), got: {spec}");
            }

            // Remove quotes around locale name
            var localeName = localeContent[1..^1].Trim();

            if (string.IsNullOrWhiteSpace(localeName))
            {
                throw new InvalidOperationException(
                    $"LOCALE collation requires a non-empty locale name. Got: {spec}");
            }

            // Validate locale name by attempting to create a CultureInfo
            try
            {
                _ = CultureInfoCollation.Instance.GetCulture(localeName);
                return (CollationType.Locale, localeName);
            }
            catch (Exception ex) when (ex is ArgumentException or System.Globalization.CultureNotFoundException)
            {
                throw new InvalidOperationException(
                    $"Invalid locale name '{localeName}' in COLLATE clause. Ensure it's a valid culture identifier (e.g., 'en_US', 'de_DE', 'tr_TR'). " +
                    $"Error: {ex.Message}", ex);
            }
        }

        // Built-in collations (no locale name)
        return spec.ToUpperInvariant() switch
        {
            "BINARY" => (CollationType.Binary, null),
            "NOCASE" => (CollationType.NoCase, null),
            "RTRIM" => (CollationType.RTrim, null),
            "UNICODE_CI" => (CollationType.UnicodeCaseInsensitive, null),
            _ => throw new InvalidOperationException(
                $"Unknown collation type: {spec}. Supported: BINARY, NOCASE, RTRIM, UNICODE_CI, LOCALE(\"locale_name\")")
        };
    }
}

