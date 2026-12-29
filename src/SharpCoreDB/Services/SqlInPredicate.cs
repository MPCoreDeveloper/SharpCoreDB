// <copyright file="SqlInPredicate.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// Shared IN / NOT IN predicate parsing and evaluation, used by every WHERE evaluation path
/// (single-file <see cref="SingleFileTable"/>, directory-mode <see cref="DataStructures.Table"/>
/// and the enhanced AST evaluator). Centralizing the logic here prevents the value-list
/// parsing from drifting between paths (GitHub issues #339 and #340).
/// </summary>
internal static class SqlInPredicate
{
    private static readonly Regex InConditionPattern = new(
        @"^(.+?)\s+(NOT\s+)?IN\s*\((.*)\)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Singleline,
        TimeSpan.FromSeconds(1));

    private static readonly string[] ComparisonOperators = [">=", "<=", "!=", "<>", "=", ">", "<"];

    private static readonly Regex SimpleColumnPattern = new(
        @"^(?:[A-Za-z_]\w*|\[[^\]]+\]|""[^""]+""|`[^`]+`)(?:\.(?:[A-Za-z_]\w*|\[[^\]]+\]|""[^""]+""|`[^`]+`))?$",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>SQLite <c>IN (VALUES (...))</c> keyword stripped before list parsing.</summary>
    private const string ValuesKeyword = "VALUES";

    /// <summary>
    /// A parsed IN / NOT IN predicate. Supports a scalar column
    /// (<c>node_type IN ('a', 'b')</c>) and a tuple column
    /// (<c>(node_type, external_id) IN (VALUES ('a','x'), ('b','y'))</c>).
    /// </summary>
    /// <param name="Columns">The normalized column names (1 for scalar, N for a tuple).</param>
    /// <param name="Rows">The candidate value rows; each row has exactly <see cref="Columns"/> entries.</param>
    /// <param name="Negated">True when the clause is <c>NOT IN</c>.</param>
    /// <param name="HasNull">
    /// True when the list holds a NULL item (<c>id IN (1, NULL)</c>). The item is not in <see cref="Rows"/>: it matches
    /// no value, and it makes a row with no match UNKNOWN instead of false.
    /// </param>
    public readonly record struct ParsedInPredicate(string[] Columns, List<string[]> Rows, bool Negated, bool HasNull = false)
    {
        public bool IsScalar => Columns.Length == 1;
    }

    /// <summary>
    /// Parses a single-condition IN / NOT IN clause, including SQLite-style <c>IN (VALUES (...))</c>
    /// and tuple forms. Returns the normalized column names (alias-qualified and quoted references
    /// are stripped), whether the clause is negated, and the trimmed value rows.
    /// </summary>
    /// <param name="condition">The condition text, e.g. <c>node_type IN ('WorkItem', 'Person')</c>.</param>
    /// <param name="parsed">The parsed predicate when the condition is a well-formed IN/NOT IN clause.</param>
    /// <returns>True when the condition is a well-formed IN/NOT IN clause.</returns>
    public static bool TryParsePredicate(string condition, out ParsedInPredicate parsed)
    {
        parsed = default;

        var match = InConditionPattern.Match(condition);
        if (!match.Success)
        {
            return false;
        }

        var columnPart = match.Groups[1].Value.Trim();
        var listPart = match.Groups[3].Value;
        bool negated = match.Groups[2].Success;

        var columns = ParseColumns(columnPart);
        if (columns.Length == 0)
        {
            return false;
        }

        var rows = ParseValueRows(listPart, columns.Length == 1, out bool hasNull);
        if (rows.Count == 0 && !hasNull)
        {
            return false;
        }

        parsed = new ParsedInPredicate(columns, rows, negated, hasNull);
        return true;
    }

    /// <summary>
    /// Legacy scalar-only wrapper kept for callers that only need a single-column IN list.
    /// </summary>
    public static bool TryParseCondition(string condition, out string column, out bool negated, out List<string> items)
    {
        column = string.Empty;
        negated = false;
        items = [];

        if (!TryParsePredicate(condition, out var parsed) || parsed.Columns.Length != 1)
        {
            return false;
        }

        column = parsed.Columns[0];
        negated = parsed.Negated;
        items = parsed.Rows.Select(r => r[0]).ToList();
        return true;
    }

    /// <summary>
    /// Evaluates a row against a parsed IN/NOT IN predicate. For a scalar predicate every column
    /// value must equal the single list item; for a tuple predicate every column value must equal
    /// the corresponding tuple slot. A row matches when any candidate row matches.
    /// </summary>
    /// <param name="row">The row to test.</param>
    /// <param name="parsed">The parsed predicate.</param>
    /// <returns>True when the row matches the predicate (before negation is applied).</returns>
    public static bool IsMatch(Dictionary<string, object> row, ParsedInPredicate parsed)
    {
        foreach (var values in parsed.Rows)
        {
            if (values.Length != parsed.Columns.Length)
            {
                continue;
            }

            bool allMatch = true;
            for (int i = 0; i < parsed.Columns.Length; i++)
            {
                if (!row.TryGetValue(parsed.Columns[i], out var v) || v is null or DBNull)
                {
                    allMatch = false;
                    break;
                }

                if (!string.Equals(v.ToString(), values[i], StringComparison.Ordinal))
                {
                    allMatch = false;
                    break;
                }
            }

            if (allMatch)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Legacy scalar matcher: compares a single row value against an already-parsed list.
    /// </summary>
    public static bool IsMatch(object? rowValue, IEnumerable<string> items)
        => items.Contains(rowValue?.ToString() ?? string.Empty);

    /// <summary>
    /// Evaluates IN / NOT IN for a WHERE clause with SQL's three-valued logic, keeping the row only when the
    /// predicate is true. See <see cref="Evaluate"/>.
    /// </summary>
    /// <param name="row">The row to test.</param>
    /// <param name="parsed">The parsed predicate.</param>
    /// <returns>True when the WHERE clause keeps the row.</returns>
    public static bool MatchesWhere(Dictionary<string, object> row, ParsedInPredicate parsed) =>
        Evaluate(row, parsed) == true;

    /// <summary>
    /// Evaluates IN / NOT IN with SQL's three-valued logic, as SQLite does: <c>x IN (…)</c> is true on a match,
    /// otherwise UNKNOWN when <c>x</c> or a list item is NULL, otherwise false; <c>NOT IN</c> negates that, and UNKNOWN
    /// stays UNKNOWN. <see cref="IsMatch(Dictionary{string, object}, ParsedInPredicate)"/> reports "no match" for a
    /// NULL, and the negation turned that into a match: <c>age NOT IN (30)</c> kept the NULL row, and
    /// <c>id NOT IN (1, NULL)</c> kept every row but 1. Only the scalar case is three-valued; a tuple predicate keeps
    /// the previous behaviour so a NULL slot there cannot change a result.
    /// </summary>
    /// <param name="row">The row to test.</param>
    /// <param name="parsed">The parsed predicate.</param>
    /// <returns><c>true</c> or <c>false</c>, or <c>null</c> when the predicate is UNKNOWN for the row.</returns>
    public static bool? Evaluate(Dictionary<string, object> row, ParsedInPredicate parsed)
    {
        if (parsed.IsScalar &&
            (!row.TryGetValue(parsed.Columns[0], out var value) || value is null or DBNull))
        {
            return null;
        }

        if (IsMatch(row, parsed))
        {
            return !parsed.Negated;
        }

        return parsed.HasNull ? null : parsed.Negated;
    }

    /// <summary>
    /// Reads the left-hand column of a simple <c>col op literal</c> comparison, so a caller can tell whether the
    /// comparison meets a NULL (UNKNOWN under SQL's three-valued logic). Returns <c>false</c> for anything that is
    /// not a single bare/quoted column compared with one of <c>= != &lt;&gt; &lt; &gt; &lt;= &gt;=</c>.
    /// </summary>
    /// <param name="condition">The condition text.</param>
    /// <param name="column">The normalized column name when the condition is a simple comparison.</param>
    /// <returns>True when the condition is a simple column comparison.</returns>
    public static bool TryGetComparisonColumn(string condition, out string column)
    {
        column = string.Empty;
        var text = StripOuterParentheses(condition.Trim());

        foreach (var op in ComparisonOperators)
        {
            var index = text.IndexOf(op, StringComparison.Ordinal);
            if (index < 0)
            {
                continue;
            }

            var left = text[..index].Trim();
            if (!SimpleColumnPattern.IsMatch(left))
            {
                return false;
            }

            column = NormalizeColumn(left);
            return column.Length > 0;
        }

        return false;
    }

    /// <summary>
    /// Recognises a whole condition of the form <c>NOT ( &lt;inner&gt; )</c> or <c>NOT &lt;comparison&gt;</c> and returns
    /// the inner condition, so an evaluator can apply SQL's three-valued <c>NOT</c> (UNKNOWN stays UNKNOWN) instead of a
    /// plain boolean complement. A bare <c>NOT col</c> truth test and the <c>NOT LIKE</c> / <c>NOT IN</c> operators are
    /// left to their own paths.
    /// <para>
    /// Issue #685: the unparenthesised form of a single comparison — <c>WHERE NOT kind = 'r'</c>, which SQLite answers —
    /// was not recognised, and the statement returned no rows with no error. It is recognised here only when the
    /// remainder holds no top-level <c>AND</c>/<c>OR</c>, because <c>NOT</c> binds tighter than both: in
    /// <c>NOT a = 1 AND b = 2</c> the caller's top-level split must happen first, and this method must not swallow it.
    /// </para>
    /// </summary>
    /// <param name="condition">The whole condition.</param>
    /// <param name="inner">The inner condition when the form matches.</param>
    /// <returns>True when the condition is <c>NOT ( inner )</c> or <c>NOT comparison</c>.</returns>
    public static bool TryParseNot(string condition, out string inner)
    {
        inner = string.Empty;
        var text = condition.Trim();
        if (!text.StartsWith("NOT", StringComparison.OrdinalIgnoreCase) ||
            text.Length <= 3 || !char.IsWhiteSpace(text[3]))
        {
            return false;
        }

        var rest = text[3..].Trim();
        if (rest.Length == 0)
        {
            return false;
        }

        if (rest[0] == '(' && rest[^1] == ')')
        {
            var stripped = StripOuterParentheses(rest);
            if (string.Equals(stripped, rest, StringComparison.Ordinal) || stripped.Length == 0)
            {
                // The parentheses do not wrap the whole remainder ((a) OR (b), a function call, …).
                return false;
            }

            inner = stripped;
            return true;
        }

        // Bare `NOT <comparison>`: only when the remainder is one predicate, so the caller's top-level AND/OR split —
        // which must run first, since NOT binds tighter — is never pre-empted here.
        if (SplitTopLevelLogical(rest, "OR").Count > 1 ||
            SplitTopLevelLogical(rest, "AND").Count > 1 ||
            rest.Contains("BETWEEN", StringComparison.OrdinalIgnoreCase) ||
            rest.StartsWith("EXISTS", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        inner = rest;
        return true;
    }

    /// <summary>
    /// True when <paramref name="condition"/> is UNKNOWN for the row under SQL's three-valued logic: a simple
    /// comparison whose column is NULL, or a negation of one, however deeply nested (<c>NOT NOT a = 1</c>,
    /// <c>NOT (NOT a = 1)</c>). A NOT over it stays UNKNOWN, so the row is not returned; checking only the outermost
    /// comparison returned the row for a nested negation.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <param name="condition">The condition text.</param>
    /// <returns><c>true</c> when the condition is UNKNOWN for the row.</returns>
    public static bool IsUnknown(Dictionary<string, object> row, string condition)
    {
        var text = StripOuterParentheses(condition.Trim());

        // An IN predicate meets a NULL in its subject or its list: NOT name IN ('ab') kept the row whose name is NULL.
        // Only a whole single predicate over a column: in a = 1 OR b IN (2) the pattern would read "a = 1 OR b" as the
        // column, and upper(name) IN ('AB') is no column lookup, so its row would read as NULL.
        if (IsSinglePredicate(text) && !TryParseNot(text, out _) && IsColumnInPredicate(text) &&
            TryParsePredicate(text, out var inPredicate) && inPredicate.IsScalar)
        {
            return Evaluate(row, inPredicate) is null;
        }

        if (TryParseNot(text, out var negated))
        {
            return IsUnknown(row, negated);
        }

        // A condition the expression evaluator answers is unknown when it evaluates to NULL: a NULL literal
        // (`id = NULL`), a NULL bound, or a computed operand over a NULL column. The column test below sees none of them.
        if (SqlScalarExpression.TryIsUnknown(row, text, out var unknown))
        {
            return unknown;
        }

        return TryGetComparisonColumn(text, out var column)
            && row.TryGetValue(column, out var value)
            && value is null or DBNull;
    }

    /// <summary>
    /// True when <paramref name="text"/> has whitespace outside double quotes, brackets and backticks: more than one
    /// token, so not a column reference. A simple-condition fast path refuses such a "column": <c>NOT kind = 'r'</c>
    /// (issue #685) was read as a column named <c>NOT kind</c> and matched no row.
    /// </summary>
    /// <param name="text">The text before a comparison operator.</param>
    /// <returns><c>true</c> when the text is more than one token.</returns>
    public static bool HasUnquotedWhitespace(ReadOnlySpan<char> text)
    {
        char closing = '\0';
        foreach (var c in text)
        {
            if (closing != '\0')
            {
                if (c == closing)
                {
                    closing = '\0';
                }
            }
            else if (c is '"' or '`')
            {
                closing = c;
            }
            else if (c == '[')
            {
                closing = ']';
            }
            else if (char.IsWhiteSpace(c))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Removes redundant outer parentheses from a logical condition so that
    /// <c>"(a = 1 OR b = 2)"</c> evaluates exactly like <c>"a = 1 OR b = 2"</c>.
    /// Only parentheses that enclose the WHOLE expression are stripped (e.g.
    /// <c>"(a = 1) OR (b = 2)"</c> is left intact), and parentheses inside string
    /// literals are ignored. Used by every WHERE evaluation path so parenthesized
    /// OR/AND predicates filter correctly (GitHub issue #348).
    /// </summary>
    public static string StripOuterParentheses(string condition)
    {
        var trimmed = condition.Trim();

        while (trimmed.Length >= 2 && trimmed[0] == '(' && trimmed[^1] == ')')
        {
            // The scan excludes the final ')' (which balances the outer '('), so a fully
            // wrapped expression leaves exactly ONE unmatched '(' (depth == 1). If the depth
            // returns to 0 before the end, the outer parens do not wrap the whole expression
            // and must be kept.
            if (!TryGetOuterWrapDepth(trimmed, out int depth) || depth != 1)
            {
                break;
            }

            trimmed = trimmed[1..^1].Trim();
        }

        return trimmed;
    }

    private static bool TryGetOuterWrapDepth(string trimmed, out int depth)
    {
        depth = 0;
        bool inString = false;
        char quote = '\0';

        // Scan up to (but excluding) the final ')' — if the depth returns to 0 before
        // the end, the outer parens do not wrap the whole expression and must be kept.
        for (int i = 0; i < trimmed.Length - 1; i++)
        {
            char c = trimmed[i];

            if (inString)
            {
                inString = c != quote; // closing quote exits the string literal
                continue;
            }

            if (c is '\'' or '"')
            {
                inString = true;
                quote = c;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Splits a condition on a logical keyword (AND / OR) that appears at the top level only —
    /// i.e. not inside parentheses or string literals. This keeps <c>IN ('a', 'b')</c> and
    /// <c>(a = 1 OR b = 2)</c> intact while still splitting <c>col = 1 OR col = 2</c>.
    /// </summary>
    public static List<string> SplitTopLevelLogical(string text, string keyword)
    {
        var parts = new List<string>();
        int depth = 0;
        bool inString = false;
        char quote = '\0';
        int start = 0;
        int i = 0;

        while (i < text.Length)
        {
            char c = text[i];
            if (inString)
            {
                inString = c != quote; // closing quote exits the string literal
                i++;
                continue;
            }

            if (c is '\'' or '"')
            {
                inString = true;
                quote = c;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0 && SqlScalarExpression.TrySkipCaseExpression(text, ref i))
            {
                // A CASE expression is one operand: an AND/OR inside its WHEN/THEN belongs to the CASE, not to the
                // condition around it (issue #973, outside review E.2).
            }
            else if (IsLogicalKeywordAt(text, i, keyword, depth))
            {
                parts.Add(text[start..i].Trim());
                i += keyword.Length;
                while (i < text.Length && char.IsWhiteSpace(text[i]))
                {
                    i++;
                }

                start = i;
                continue;
            }

            i++;
        }

        parts.Add(text[start..].Trim());
        return parts;
    }

    /// <summary>
    /// True when <paramref name="keyword"/> (OR / AND) is a whole word at the top level starting at
    /// <paramref name="index"/>: <c>"col = 1 OR col = 2"</c>, and also the spellings without spaces around the
    /// keyword that SQLite's lexer reads as the operator — <c>a='x'OR a='y'</c>, <c>(n&lt;20)OR(n&gt;25)</c>
    /// (issue #1098). The keyword must end the previous token and start the next one (no identifier character on
    /// either side) and must not be the last word of the text, so an incomplete <c>a = 1 OR</c> is not split into
    /// a clause with an empty operand.
    /// </summary>
    private static bool IsLogicalKeywordAt(string text, int index, string keyword, int depth)
    {
        if (depth != 0)
        {
            return false;
        }

        if (index > 0 && IsWordChar(text[index - 1]))
        {
            return false;
        }

        int after = index + keyword.Length;
        return after < text.Length
            && text.AsSpan(index, keyword.Length).Equals(keyword.AsSpan(), StringComparison.OrdinalIgnoreCase)
            && !IsWordChar(text[after]);
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';

    /// <summary>
    /// Evaluates a raw IN value list (e.g. <c>('a', 'b')</c>, <c>(1,2,3)</c> or
    /// <c>(VALUES ('a'), ('b'))</c>) against a single row value. Commas inside parentheses
    /// (tuple rows) do not split the list, and a leading <c>VALUES</c> keyword is ignored.
    /// </summary>
    /// <param name="rowValue">The row value to test.</param>
    /// <param name="listValue">The raw value list text.</param>
    /// <returns>True when the row value is contained in the list.</returns>
    public static bool ValueInList(string? rowValue, string? listValue)
    {
        if (listValue is null)
        {
            return false;
        }

        var list = listValue.Trim();
        if (list.StartsWith('(') && list.EndsWith(')'))
        {
            list = list[1..^1];
        }

        if (list.StartsWith(ValuesKeyword, StringComparison.OrdinalIgnoreCase))
        {
            list = list[ValuesKeyword.Length..].Trim();
        }

        return SplitTopLevel(list)
            .Select(item => item.Trim())
            .Where(item => item.Length > 0)
            .Select(StripSingleValue)
            .Any(item => string.Equals(item, rowValue, StringComparison.Ordinal));
    }

    /// <summary>
    /// Strips the wrapping parentheses (for single-value items such as <c>('a')</c>) and the
    /// surrounding quotes from one list item. Tuple items (<c>('a','b')</c>) are left as-is so
    /// they can never accidentally match a scalar column value.
    /// </summary>
    private static string StripSingleValue(string item)
    {
        if (item.StartsWith('(') && item.EndsWith(')') && !item[1..^1].Contains(','))
        {
            item = item[1..^1];
        }

        return SqlLiteralScanner.Unquote(item.Trim());
    }

    /// <summary>
    /// Parses the column part of an IN predicate: a bare column or a parenthesized tuple.
    /// </summary>
    private static string[] ParseColumns(string columnPart)
    {
        if (columnPart.StartsWith('(') && columnPart.EndsWith(')'))
        {
            return SplitTopLevel(columnPart[1..^1])
                .Select(NormalizeColumn)
                .Where(c => c.Length > 0)
                .ToArray();
        }

        var col = NormalizeColumn(columnPart);
        return col.Length > 0 ? [col] : [];
    }

    /// <summary>
    /// Parses the value-list part of an IN predicate (the content between the outer parentheses)
    /// into rows of values. Handles bare lists, SQLite <c>VALUES</c> rows and tuple rows.
    /// </summary>
    private static List<string[]> ParseValueRows(string listPart, bool scalar, out bool hasNull)
    {
        hasNull = false;
        var list = listPart.Trim();

        // SQLite-style: IN (VALUES (v1), (v2)) — drop the keyword, keep the rows.
        if (list.StartsWith(ValuesKeyword, StringComparison.OrdinalIgnoreCase))
        {
            list = list[ValuesKeyword.Length..].Trim();
        }

        var rows = new List<string[]>();
        foreach (var item in SplitTopLevel(list))
        {
            var t = item.Trim();
            if (t.Length == 0)
            {
                continue;
            }

            // A bare NULL item, or a one-value row (NULL) from VALUES, is SQL NULL: it equals nothing, not the text 'NULL'.
            if (scalar && (IsNullLiteral(t) || (t.StartsWith('(') && t.EndsWith(')') && IsNullLiteral(t[1..^1]))))
            {
                hasNull = true;
                continue;
            }

            if (t.StartsWith('(') && t.EndsWith(')'))
            {
                // Tuple row: (v1, v2) — split the inner list on top-level commas.
                rows.Add(SplitTopLevel(t[1..^1])
                    .Select(v => SqlLiteralScanner.Unquote(v.Trim()))
                    .Where(v => v.Length > 0)
                    .ToArray());
            }
            else
            {
                rows.Add([SqlLiteralScanner.Unquote(t)]);
            }
        }

        return rows;
    }

    private static bool IsNullLiteral(string item) =>
        item.Trim().Equals("NULL", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="text"/> is <c>column [NOT] IN (…)</c> with a bare or quoted column on the left.</summary>
    private static bool IsColumnInPredicate(string text)
    {
        var match = InConditionPattern.Match(text);
        return match.Success && SimpleColumnPattern.IsMatch(match.Groups[1].Value.Trim());
    }

    /// <summary>True when <paramref name="text"/> holds no top-level <c>AND</c> or <c>OR</c>.</summary>
    private static bool IsSinglePredicate(string text) =>
        SplitTopLevelLogical(text, "OR").Count == 1 && SplitTopLevelLogical(text, "AND").Count == 1;

    /// <summary>
    /// Splits <paramref name="text"/> on commas that are at the top level: a comma inside a string literal,
    /// inside parentheses, or inside a bracketed literal does not split. The bracketed-literal rule is what
    /// keeps a <c>VECTOR</c> value (<c>[0.5, 0.25, 0.125]</c>, see <c>docs/Vectors/TECHNICAL_SPEC.md</c>) in
    /// one piece, so the INSERT and UPDATE value splitters of every statement path agree about where a vector
    /// literal ends. This is the single definition — the private <see cref="SplitTopLevel(string)"/> the
    /// IN-list parser uses delegates here.
    /// </summary>
    /// <param name="text">The text to split.</param>
    /// <returns>The top-level comma-separated parts, untrimmed and in order.</returns>
    public static List<string> SplitTopLevelComma(string text)
    {
        var parts = new List<string>();
        int depth = 0;
        int bracketDepth = 0;
        int start = 0;

        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];

            // A quoted literal is skipped as a whole. SqlLiteralScanner is the single quote definition: a
            // doubled quote is one quote and does not end the literal, and a backslash is data. The previous
            // form exited at the first quote it met (`inString = c != quote`), so 'it''s, ok' split mid-value
            // — the SET-list half of known issue 7. Inside brackets a quote is a character of the bracketed name
            // ([a"b] is the column a"b), not the start of a literal.
            if (c is '\'' or '"' && bracketDepth == 0)
            {
                int closing = SqlLiteralScanner.FindClosingQuote(text, i, out _);
                if (closing < 0)
                {
                    break;  // unterminated literal: the rest is one part, exactly as before
                }

                i = closing + 1;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (c == '[')
            {
                bracketDepth++;
            }
            else if (c == ']')
            {
                bracketDepth = Math.Max(0, bracketDepth - 1);
            }
            else if (c == ',' && depth == 0 && bracketDepth == 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }

            i++;
        }

        parts.Add(text[start..]);
        return parts;
    }

    /// <summary>
    /// Splits a string on commas that are not inside parentheses or string literals. This is what
    /// lets <c>IN (VALUES ('a', 'x'), ('b', 'y'))</c> be split into two tuple rows instead of four
    /// scalar values.
    /// </summary>
    private static List<string> SplitTopLevel(string text) => SplitTopLevelComma(text);

    /// <summary>
    /// Normalizes a column reference to the bare row-key form: strips alias qualifiers
    /// (e.g. <c>b.Url</c> to <c>Url</c>) and identifier quotes (<c>"</c>, <c>[</c>, <c>]</c>, <c>`</c>).
    /// </summary>
    private static string NormalizeColumn(string columnName)
    {
        var trimmed = columnName.Trim();
        var dotIndex = trimmed.LastIndexOf('.');
        if (dotIndex >= 0 && dotIndex < trimmed.Length - 1)
        {
            trimmed = trimmed[(dotIndex + 1)..];
        }

        return trimmed.Trim('"', '[', ']', '`');
    }
}
