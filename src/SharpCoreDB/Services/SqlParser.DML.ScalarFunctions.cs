// <copyright file="SqlParser.DML.ScalarFunctions.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using System.Buffers;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// SqlParser partial — scalar SELECT support: literal expressions and aliases. Scalar, date/time and change-counter
/// functions (CHANGES, TOTAL_CHANGES, LAST_INSERT_ROWID) are evaluated by <see cref="SqlScalarExpression"/>, the
/// evaluator rows use too.
/// </summary>
public partial class SqlParser
{
    /// <summary>
    /// Characters that mark a round-trip double string as already a real literal (a decimal point or an exponent
    /// marker), as a static <see cref="SearchValues{T}"/> (audit #9, 2026-12-16): the collection expression it
    /// replaces allocated a fresh <c>char[3]</c> per formatted double in a scalar SELECT list.
    /// </summary>
    private static readonly SearchValues<char> RealLiteralMarkerChars = SearchValues.Create(".Ee".AsSpan());

    /// <summary>
    /// Executes a SELECT with no FROM clause, evaluating each expression as a literal
    /// or scalar function call. Supports AS aliases.
    /// </summary>
    private List<Dictionary<string, object>> ExecuteSelectLiteralQuery(string selectClause)
    {
        var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var expression in SplitTopLevelComma(selectClause))
        {
            var trimmed = expression.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var alias = ExtractAlias(trimmed, out var exprText);
            var outputKey = alias ?? trimmed;
            ProjectionKeyNameNormalizer.AddColumn(row, outputKey, EvaluateLiteralSelectExpression(exprText) ?? DBNull.Value);
        }

        return [row];
    }

    /// <summary>
    /// Evaluates a single literal SELECT expression: scalar functions, strings, numbers, booleans.
    /// </summary>
    private object? EvaluateLiteralSelectExpression(string expression)
    {
        // Redundant nested parentheses around the whole expression do not change its value: SELECT (((((1)))))
        // is 1, as SQLite answers (#1176).
        expression = StripOuterParentheses(expression);
        if (expression.Length == 0)
        {
            throw new SqlSyntaxException($"Cannot parse SQL statement: unsupported expression: {expression}", expression);
        }

        // An aggregate here runs over the one row a SELECT without FROM has: a call that is the whole expression is
        // its value, and one inside an expression (count(*) + 1) is replaced by its value written as a literal.
        if (FoldSingleRowAggregates(expression, out var whole) is { } folded)
        {
            return ReferenceEquals(folded, expression) ? whole : EvaluateLiteralSelectExpression(folded);
        }

        // Scalar functions, CAST and operators go through the shared evaluator, the same one a row uses, so
        // date('…'), time('…'), datetime('…') and upper('abc') answer as SQLite does. Plain literals keep the typed
        // parse below.
        if (SqlScalarExpression.TryParse(expression, out var computed) &&
            (SqlScalarExpression.IsComputed(computed) || SqlScalarExpression.IsBlobLiteral(computed)))
        {
            return SqlScalarExpression.Evaluate(computed, row: null);
        }

        // Read as a literal below, a call to a function the engine has nowhere answered with its own text.
        if (SqlFunctionNames.FindUnknownCall(expression) is { } unknown)
        {
            throw SqlFunctionNames.NoSuchFunction(unknown);
        }

        // ANSI SQL typed literals: DATE '…', TIME '…', TIMESTAMP '…', N'…' (national character string) and X'…'
        // (binary string).
        if (SqlScalarExpression.TryParseTypedLiteral(expression, out var typed))
        {
            return typed;
        }

        // A select-list expression the engine cannot evaluate is refused, as the parser refuses SQL it cannot read.
        // It used to be answered as its own text — SELECT LEN('abc') returned "LEN('abc')" and ('a' = 'A' COLLATE
        // NOCASE) returned its source — a wrong value that looked like a real one.
        if (!SqlScalarExpression.IsPlainLiteralText(expression))
        {
            throw new SqlSyntaxException($"Cannot parse SQL statement: unsupported expression: {expression}", expression);
        }

        return ParseLiteralScalarValue(expression);
    }

    /// <summary>
    /// Removes parentheses that wrap the whole expression, repeatedly: <c>((1))</c> becomes <c>1</c>. A parenthesis
    /// that closes before the end (as in <c>(1) + (2)</c>) is left in place.
    /// </summary>
    /// <param name="expression">The expression text.</param>
    /// <returns>The expression without redundant outer parentheses.</returns>
    private static string StripOuterParentheses(string expression)
    {
        var text = expression.Trim();
        while (text.Length >= 2 && text[0] == '(' && text[^1] == ')')
        {
            int depth = 0;
            int closeOfFirst = -1;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c is '\'' or '"' or '`' or '[')
                {
                    i = SkipQuoted(text, i) - 1;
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
                        closeOfFirst = i;
                        break;
                    }
                }
            }

            if (closeOfFirst != text.Length - 1)
            {
                break;
            }

            text = text[1..^1].Trim();
        }

        return text;
    }

    /// <summary>
    /// Replaces each aggregate call in <paramref name="expression"/>, outside its quoted text, with its value over a
    /// single row (<see cref="SqlScalarExpression.EvaluateSingleRowAggregate"/>). Returns <see langword="null"/> when
    /// the expression holds no aggregate, and <paramref name="expression"/> itself, with the value in
    /// <paramref name="whole"/>, when one call is all of it.
    /// </summary>
    private string? FoldSingleRowAggregates(string expression, out object? whole)
    {
        whole = null;
        StringBuilder? folded = null;
        int copied = 0;
        int i = 0;
        while (i < expression.Length)
        {
            var c = expression[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                i = SkipQuoted(expression, i);
                continue;
            }

            if (!(char.IsLetter(c) || c == '_') || (i > 0 && (char.IsLetterOrDigit(expression[i - 1]) || expression[i - 1] is '_' or '.')))
            {
                i++;
                continue;
            }

            int nameEnd = i;
            while (nameEnd < expression.Length && (char.IsLetterOrDigit(expression[nameEnd]) || expression[nameEnd] == '_'))
            {
                nameEnd++;
            }

            int open = nameEnd;
            while (open < expression.Length && char.IsWhiteSpace(expression[open]))
            {
                open++;
            }

            int close = open < expression.Length && expression[open] == '(' ? FindClosingParenthesis(expression, open) : -1;
            var name = expression[i..nameEnd].ToUpperInvariant();
            if (close < 0)
            {
                i = nameEnd;
                continue;
            }

            var argumentText = expression[(open + 1)..close].Trim();
            if (argumentText.StartsWith("DISTINCT ", StringComparison.OrdinalIgnoreCase))
            {
                argumentText = argumentText["DISTINCT ".Length..].Trim();
            }

            var argumentTexts = argumentText is "*" or "" ? [] : SplitTopLevelComma(argumentText);
            if (!SqlScalarExpression.IsSingleRowAggregate(name, argumentTexts.Count))
            {
                i = nameEnd;
                continue;
            }

            var args = new object?[argumentTexts.Count];
            for (int a = 0; a < args.Length; a++)
            {
                var text = argumentTexts[a].Trim();
                if (SqlScalarExpression.TryParse(text, out var node) && SqlScalarExpression.IsColumn(node))
                {
                    throw new InvalidOperationException($"no such column: {SqlScalarExpression.ColumnName(node)}");
                }

                args[a] = EvaluateLiteralSelectExpression(text);
            }

            var value = SqlScalarExpression.EvaluateSingleRowAggregate(name, args);
            if (i == 0 && close == expression.Length - 1)
            {
                whole = value;
                return expression;
            }

            folded ??= new StringBuilder(expression.Length);
            folded.Append(expression, copied, i - copied).Append(ToSqlLiteral(value));
            copied = close + 1;
            i = close + 1;
        }

        return folded?.Append(expression, copied, expression.Length - copied).ToString();
    }

    /// <summary>The index just past the quoted text or bracketed name that starts at <paramref name="start"/>.</summary>
    private static int SkipQuoted(string text, int start)
    {
        var closing = text[start] == '[' ? ']' : text[start];
        int i = start + 1;
        while (i < text.Length)
        {
            if (text[i] == closing)
            {
                if (closing != ']' && i + 1 < text.Length && text[i + 1] == closing)
                {
                    i += 2;     // a doubled quote is one quote character
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return text.Length;
    }

    /// <summary>A value written as the SQL literal that reads back as the same value and storage class.</summary>
    private static string ToSqlLiteral(object? value) => value switch
    {
        null => "NULL",
        long l => l.ToString(CultureInfo.InvariantCulture),
        double d when double.IsFinite(d) => d.ToString("R", CultureInfo.InvariantCulture) is var r &&
            r.AsSpan().IndexOfAny(RealLiteralMarkerChars) < 0 ? r + ".0" : d.ToString("R", CultureInfo.InvariantCulture),
        byte[] bytes => "X'" + Convert.ToHexString(bytes) + "'",
        _ => "'" + SqlScalarExpression.ToText(value).Replace("'", "''", StringComparison.Ordinal) + "'",
    };

    /// <summary>
    /// Parses an AS alias from a SELECT expression.
    /// Returns the alias name, or <c>null</c> if absent.
    /// </summary>
    private static string? ExtractAlias(string expression, out string expressionWithoutAlias)
    {
        var aliasMatch = Regex.Match(
            expression,
            @"^(?<expr>.+?)\s+AS\s+(?<alias>[A-Za-z_][A-Za-z0-9_]*)$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

        if (aliasMatch.Success)
        {
            expressionWithoutAlias = aliasMatch.Groups["expr"].Value.Trim();
            return aliasMatch.Groups["alias"].Value.Trim();
        }

        expressionWithoutAlias = expression;
        return null;
    }

    /// <summary>
    /// Splits a comma-separated expression list, respecting quoted strings and parentheses.
    /// </summary>
    private static List<string> SplitTopLevelComma(string text)
    {
        var parts = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return parts;
        }

        var sb = new StringBuilder();
        int depth = 0;
        bool inSingleQuote = false;
        bool inDoubleQuote = false;

        foreach (var ch in text)
        {
            if (ch == '\'' && !inDoubleQuote)
            {
                inSingleQuote = !inSingleQuote;
                sb.Append(ch);
                continue;
            }

            if (ch == '"' && !inSingleQuote)
            {
                inDoubleQuote = !inDoubleQuote;
                sb.Append(ch);
                continue;
            }

            if (!inSingleQuote && !inDoubleQuote)
            {
                if (ch == '(')
                {
                    depth++;
                }
                else if (ch == ')' && depth > 0)
                {
                    depth--;
                }
                else if (ch == ',' && depth == 0)
                {
                    parts.Add(sb.ToString());
                    sb.Clear();
                    continue;
                }
            }

            sb.Append(ch);
        }

        if (sb.Length > 0)
        {
            parts.Add(sb.ToString());
        }

        return parts;
    }

    /// <summary>
    /// Reads <c>[+|-]0x…</c> as SQLite does: up to 16 hexadecimal digits as a 64-bit two's-complement integer, then the
    /// sign (so <c>-0xFFFFFFFFFFFFFFFF</c> is 1).
    /// </summary>
    private static bool TryParseHexLiteral(string literal, out long value)
    {
        value = 0;
        var span = literal.AsSpan().Trim();
        bool negative = span.Length > 0 && span[0] == '-';
        if (span.Length > 0 && span[0] is '-' or '+')
        {
            span = span[1..].TrimStart();
        }

        if (span.Length < 3 || span.Length > 18 || span[0] != '0' || span[1] is not ('x' or 'X') ||
            !ulong.TryParse(span[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var bits))
        {
            return false;
        }

        value = unchecked((long)bits);
        value = negative ? unchecked(-value) : value;
        return true;
    }

    /// <summary>
    /// Parses a raw literal token into its native CLR type.
    /// </summary>
    private static object? ParseLiteralScalarValue(string literal)
    {
        if (literal.Equals("NULL", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (literal.Length >= 2 &&
            ((literal[0] == '\'' && literal[^1] == '\'') ||
             (literal[0] == '"' && literal[^1] == '"')))
        {
            return SqlLiteralScanner.Unquote(literal);
        }

        if (int.TryParse(literal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue))
        {
            return intValue;
        }

        // A hexadecimal integer (0x10, -0xFF) is a 64-bit integer, as in SQLite; it was answered as its own text.
        if (TryParseHexLiteral(literal, out var hexValue))
        {
            return hexValue;
        }

        if (long.TryParse(literal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue))
        {
            return longValue;
        }

        if (decimal.TryParse(literal, NumberStyles.Number, CultureInfo.InvariantCulture, out var decimalValue))
        {
            return decimalValue;
        }

        if (double.TryParse(literal, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var doubleValue))
        {
            return doubleValue;
        }

        if (bool.TryParse(literal, out var boolValue))
        {
            return boolValue;
        }

        return literal;
    }
}
