// <copyright file="TsqlJsonFunctions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

/// <summary>
/// The T-SQL profile's JSON spellings (issue #955, spec 015 FR-5): SQL Server's <c>JSON_VALUE</c>, <c>JSON_QUERY</c>,
/// <c>ISJSON</c> and <c>JSON_PATH_EXISTS</c> over the JSON value model and path evaluator of the SQL/JSON epic
/// (<see cref="JsonSqlFunctions"/>), in SQL Server's lax mode: a path that selects nothing answers NULL, and a selected
/// value of the wrong shape answers NULL rather than an error. <c>JSON_CONTAINS</c> (issue #1051) is SQL Server 2025's
/// search predicate over the same model.
/// </summary>
internal static class TsqlJsonFunctions
{
    /// <summary>SQL Server's message for input that is not well-formed JSON.</summary>
    internal const string MalformedJsonText = "JSON text is not properly formatted.";

    /// <summary>The T-SQL JSON functions this class answers (upper-case names).</summary>
    /// <param name="upperName">The upper-case function name.</param>
    /// <returns><see langword="true"/> for the T-SQL JSON spellings.</returns>
    internal static bool IsTsqlJsonFunction(string upperName) => upperName is
        "ISJSON" or "JSON_VALUE" or "JSON_QUERY" or "JSON_PATH_EXISTS" or "JSON_MODIFY" or "JSON_CONTAINS";

    /// <summary>Evaluates one of the T-SQL JSON functions.</summary>
    /// <param name="upperName">The upper-case function name.</param>
    /// <param name="arguments">The evaluated arguments.</param>
    /// <returns>The function result, NULL for a NULL argument.</returns>
    internal static object? Evaluate(string upperName, IReadOnlyList<object?> arguments) => upperName switch
    {
        "ISJSON" => IsJson(arguments),
        "JSON_VALUE" => JsonValue(arguments),
        "JSON_QUERY" => JsonQuery(arguments),
        "JSON_PATH_EXISTS" => JsonPathExists(arguments),
        "JSON_MODIFY" => JsonModify(arguments),
        "JSON_CONTAINS" => JsonContains(arguments),
        _ => throw new ArgumentOutOfRangeException(nameof(upperName), upperName, "not a T-SQL JSON function"),
    };

    /// <summary><c>ISJSON(expr[, VALUE|SCALAR|ARRAY|OBJECT])</c>: 1 when the text is valid JSON of that shape, 0 when not, NULL for NULL.</summary>
    /// <param name="arguments">The text and an optional shape word.</param>
    /// <returns>1, 0 or NULL.</returns>
    private static object? IsJson(IReadOnlyList<object?> arguments)
    {
        if (arguments.Count is < 1 or > 2)
        {
            throw new InvalidOperationException("ISJSON takes one or two arguments.");
        }

        if (arguments[0] is null)
        {
            return null;
        }

        string shape = arguments.Count == 2 ? JsonSqlFunctions.Text(arguments[1]).Trim().ToUpperInvariant() : "VALUE";
        try
        {
            using var document = JsonDocument.Parse(JsonSqlFunctions.Text(arguments[0]));
            var kind = document.RootElement.ValueKind;
            bool matches = shape switch
            {
                "VALUE" => true,
                "SCALAR" => kind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True
                    or JsonValueKind.False or JsonValueKind.Null,
                "ARRAY" => kind == JsonValueKind.Array,
                "OBJECT" => kind == JsonValueKind.Object,
                _ => throw new InvalidOperationException($"The type argument of ISJSON is not valid: {shape}."),
            };
            return matches ? 1 : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    /// <summary><c>JSON_VALUE(expr, path)</c>: the scalar at the path in lax mode — NULL when the path is missing or selects a non-scalar.</summary>
    /// <param name="arguments">The JSON text and the path.</param>
    /// <returns>The scalar's SQL value, or NULL.</returns>
    private static object? JsonValue(IReadOnlyList<object?> arguments)
    {
        RequireCount("JSON_VALUE", arguments, 2);
        if (arguments[0] is null || arguments[1] is null)
        {
            return null;
        }

        using var document = Parse(arguments[0]);
        JsonElement? found = SelectLax(document.RootElement, JsonSqlFunctions.Text(arguments[1]));
        if (found is not { } element)
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => JsonSqlFunctions.IsIntegerLexeme(element.GetRawText())
                ? long.Parse(element.GetRawText(), System.Globalization.CultureInfo.InvariantCulture)
                : double.Parse(element.GetRawText(), System.Globalization.CultureInfo.InvariantCulture),
            JsonValueKind.True => 1L,
            JsonValueKind.False => 0L,
            _ => null,
        };
    }

    /// <summary><c>JSON_QUERY(expr[, path])</c>: the JSON fragment (object or array) at the path in lax mode — NULL when it is not a fragment.</summary>
    /// <param name="arguments">The JSON text and an optional path.</param>
    /// <returns>The fragment's JSON text, or NULL.</returns>
    private static object? JsonQuery(IReadOnlyList<object?> arguments)
    {
        RequireCount("JSON_QUERY", arguments, 1, 2);
        if (arguments[0] is null || (arguments.Count == 2 && arguments[1] is null))
        {
            return null;
        }

        using var document = Parse(arguments[0]);
        JsonElement? found = arguments.Count == 2
            ? SelectLax(document.RootElement, JsonSqlFunctions.Text(arguments[1]))
            : document.RootElement;
        if (found is not { } element ||
            element.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
        {
            return null;
        }

        return JsonSqlFunctions.SerializeElement(element);
    }

    /// <summary><c>JSON_PATH_EXISTS(expr, path)</c>: 1 when the path selects something, 0 when not, NULL for a NULL argument.</summary>
    /// <param name="arguments">The JSON text and the path.</param>
    /// <returns>1, 0 or NULL.</returns>
    private static object? JsonPathExists(IReadOnlyList<object?> arguments)
    {
        RequireCount("JSON_PATH_EXISTS", arguments, 2);
        if (arguments[0] is null || arguments[1] is null)
        {
            return null;
        }

        using var document = Parse(arguments[0]);
        return SelectLax(document.RootElement, JsonSqlFunctions.Text(arguments[1])) is null ? 0 : 1;
    }

    /// <summary>
    /// <c>JSON_MODIFY(expr, path, value)</c>: sets or replaces what the path names, deletes it when the value is NULL, and
    /// appends to an array with the <c>append $.a</c> form — SQL Server's lax rules, on the tier-1 writers.
    /// </summary>
    /// <param name="arguments">The document, the path and the new value.</param>
    /// <returns>The modified document's JSON text, or NULL for a NULL document.</returns>
    private static object? JsonModify(IReadOnlyList<object?> arguments)
    {
        RequireCount("JSON_MODIFY", arguments, 3);
        if (arguments[0] is null)
        {
            return null;
        }

        // The document is checked here so a malformed one raises SQL Server's message, not the SQLite wording the
        // tier-1 writers carry.
        using (Parse(arguments[0]))
        {
        }

        var path = JsonSqlFunctions.Text(arguments[1]).Trim();
        bool append = path.StartsWith("append ", StringComparison.OrdinalIgnoreCase);
        if (append)
        {
            path = path[7..].Trim();
        }

        if (arguments[2] is null)
        {
            // SQL Server deletes the member at the path when the new value is NULL; deleting through `append` is not an
            // operation, the document stays as it is.
            return append
                ? JsonSqlFunctions.Unwrap(JsonSqlFunctions.EvaluateWriter("JSON", [arguments[0]]))
                : JsonSqlFunctions.Unwrap(JsonSqlFunctions.EvaluateWriter("JSON_REMOVE", [arguments[0], path]));
        }

        string writePath = append ? path + "[#]" : path;
        return JsonSqlFunctions.Unwrap(JsonSqlFunctions.EvaluateWriter("JSON_SET", [arguments[0], writePath, arguments[2]]));
    }

    /// <summary>
    /// <c>JSON_CONTAINS(target, search [, path] [, mode])</c> (issue #1051, SQL Server 2025): 1 when the search value is
    /// one of the nodes the path selects, 0 when it is not, NULL when the target is NULL or the path selects nothing.
    /// <para>
    /// Verified against a live SQL Server 2025 (RTM-CU3, 17.0.4025.3): the path is required in practice (the
    /// two-argument form answers NULL), a path that selects nothing answers NULL, and the comparison uses the search
    /// value's SQL type — a character value matches JSON strings only (equality, or LIKE with <c>mode</c> 1), a
    /// numeric value matches JSON numbers by value, and a bit matches JSON true/false; anything else (a string against a
    /// number, a number against true) answers 0. A selected array or object is not searched: a wildcard has to name the
    /// elements (<c>$.arr[*]</c>), because SQL Server 2025 does not unwrap a selected array.
    /// </para>
    /// <para>
    /// Two differences follow from this engine having no json data type: the document may be given as text instead of
    /// <c>CAST(… AS json)</c> (which SQL Server 2025 requires, and which the corpus writes), and strings are compared
    /// ordinally, as the engine compares them everywhere, rather than under SQL Server's default case-insensitive
    /// collation.
    /// </para>
    /// </summary>
    /// <param name="arguments">The document, the search value, and optionally the path and the search mode.</param>
    /// <returns>1, 0 or NULL.</returns>
    private static object? JsonContains(IReadOnlyList<object?> arguments)
    {
        RequireCount("JSON_CONTAINS", arguments, 2, 4);
        if (arguments[0] is null)
        {
            return null;
        }

        // SQL Server 2025 answers NULL for the two-argument form, for a NULL path and for a path that selects nothing
        // (the path is listed as currently required; a NULL path kills the session in RTM-CU3 — the documented answer
        // is NULL).
        if (arguments.Count < 3 || arguments[2] is null)
        {
            return null;
        }

        using var document = Parse(arguments[0]);
        var matches = SelectLaxAll(document.RootElement, StripStrictPrefix(JsonSqlFunctions.Text(arguments[2])));
        if (matches.Count == 0)
        {
            return null;
        }

        // A typed NULL search value answers 0 on SQL Server 2025 — never NULL, never found.
        if (arguments[1] is null)
        {
            return 0;
        }

        bool likeMode = arguments.Count == 4 && IsLikeMode(arguments[3]);
        foreach (var match in matches)
        {
            if (ContainsValue(match.Element, arguments[1]!, likeMode))
            {
                return 1;
            }
        }

        return 0;
    }

    /// <summary>
    /// Drops a <c>strict</c> path prefix: SQL Server 2025 answers NULL for a strict path that selects nothing in
    /// <c>JSON_CONTAINS</c> (verified live), which is the lax answer this engine gives.
    /// </summary>
    /// <param name="path">The path text.</param>
    /// <returns>The path without its mode word.</returns>
    private static string StripStrictPrefix(string path)
    {
        var trimmed = path.Trim();
        return trimmed.StartsWith("strict", StringComparison.OrdinalIgnoreCase) ? trimmed[6..].Trim() : trimmed;
    }

    /// <summary>
    /// Whether the fourth argument of <c>JSON_CONTAINS</c> asks for LIKE semantics: SQL Server 2025 uses LIKE for 1 and
    /// equality for 0, for 2, for a negative value and for NULL (all verified live).
    /// </summary>
    /// <param name="mode">The mode argument.</param>
    /// <returns><see langword="true"/> for LIKE semantics.</returns>
    private static bool IsLikeMode(object? mode) => mode is not null && JsonSqlFunctions.Text(mode).Trim() == "1";

    /// <summary>
    /// Whether one selected JSON node contains the search value: the search value's SQL type decides which JSON nodes
    /// it can match (SQL Server 2025's rule — a string never matches a number, a number never matches true).
    /// </summary>
    /// <param name="element">The node the path selected.</param>
    /// <param name="search">The search value.</param>
    /// <param name="likeMode">Whether a character search value is a LIKE pattern.</param>
    /// <returns><see langword="true"/> when the node matches.</returns>
    private static bool ContainsValue(JsonElement element, object search, bool likeMode) => search switch
    {
        string text => element.ValueKind == JsonValueKind.String &&
            (likeMode
                ? LikeMatch(element.GetString() ?? string.Empty, text)
                : string.Equals(element.GetString(), text, StringComparison.Ordinal)),
        bool flag => element.ValueKind is JsonValueKind.True or JsonValueKind.False &&
            (element.ValueKind == JsonValueKind.True) == flag,
        byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal =>
            element.ValueKind == JsonValueKind.Number && NumbersEqual(element.GetRawText(), search),
        _ => false,
    };

    /// <summary>
    /// Whether a JSON number and a SQL number are the same value (<c>1</c> equals <c>1.0</c>, as SQL Server compares
    /// them).
    /// </summary>
    /// <param name="jsonLexeme">The JSON number as the document writes it.</param>
    /// <param name="sqlValue">The SQL value being searched for.</param>
    /// <returns><see langword="true"/> when they are numerically equal.</returns>
    private static bool NumbersEqual(string jsonLexeme, object sqlValue)
    {
        var sqlText = JsonSqlFunctions.Text(sqlValue);
        if (decimal.TryParse(jsonLexeme, NumberStyles.Float, CultureInfo.InvariantCulture, out var jsonDecimal) &&
            decimal.TryParse(sqlText, NumberStyles.Float, CultureInfo.InvariantCulture, out var sqlDecimal))
        {
            return jsonDecimal == sqlDecimal;
        }

        // Outside decimal's range (a 30-digit integer, an exponent): fall back to a double comparison. A relative
        // tolerance rather than an exact double equality (Sonar S1244) — 1e-12 is far below the text's precision.
        return double.TryParse(jsonLexeme, NumberStyles.Float, CultureInfo.InvariantCulture, out var jsonDouble) &&
            double.TryParse(sqlText, NumberStyles.Float, CultureInfo.InvariantCulture, out var sqlDouble) &&
            Math.Abs(jsonDouble - sqlDouble) <= 1e-12 * Math.Max(1d, Math.Max(Math.Abs(jsonDouble), Math.Abs(sqlDouble)));
    }

    /// <summary>
    /// The one element a path selects in lax mode: the first match, or null when it selects nothing. Also the lookup
    /// <c>OPENJSON</c>'s <c>WITH</c> columns and path argument use (issue #1029).
    /// </summary>
    /// <param name="root">The document root.</param>
    /// <param name="path">The path text (a leading <c>lax</c> word is accepted and ignored).</param>
    /// <returns>The element, or null.</returns>
    /// <exception cref="InvalidOperationException">SQL Server's message for a path it cannot read.</exception>
    internal static JsonElement? SelectLax(JsonElement root, string path)
    {
        var matches = SelectLaxAll(root, path);
        return matches.Count == 0 ? null : matches[0].Element;
    }

    /// <summary>
    /// Every element a path selects in lax mode, in document order — what <c>JSON_CONTAINS</c> searches (issue
    /// #1051): a wildcard in the path selects several nodes and any of them may hold the search value.
    /// </summary>
    /// <param name="root">The document root.</param>
    /// <param name="path">The path text (a leading <c>lax</c> word is accepted and ignored).</param>
    /// <returns>The selected elements; empty when the path selects nothing.</returns>
    /// <exception cref="InvalidOperationException">SQL Server's message for a path it cannot read.</exception>
    internal static List<JsonSqlFunctions.JsonSelection> SelectLaxAll(JsonElement root, string path)
    {
        var trimmed = path.Trim();
        if (trimmed.StartsWith("lax", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[3..].Trim();
        }

        try
        {
            return JsonSqlFunctions.Select(root, trimmed);
        }
        catch (InvalidOperationException)
        {
            // The tier-1 path parser carries SQLite's wording; the T-SQL profile answers SQL Server's (issue #1029).
            throw new InvalidOperationException(
                $"JSON path is not properly formatted. Path '{path}' is not a JSON path.");
        }
    }

    /// <summary>
    /// SQL Server's LIKE pattern, used by <c>JSON_CONTAINS( … , 1)</c> (issue #1051): <c>%</c> is any sequence,
    /// <c>_</c> one character and <c>[abc]</c> / <c>[a-z]</c> / <c>[^a-z]</c> a character set, anchored at both ends —
    /// all verified live on SQL Server 2025. There is no default escape character. Characters are compared ordinally,
    /// the engine's collation.
    /// </summary>
    /// <param name="value">The JSON string to test.</param>
    /// <param name="pattern">The pattern.</param>
    /// <returns><see langword="true"/> when the value matches the pattern.</returns>
    private static bool LikeMatch(string value, string pattern) => LikeMatchFrom(value, 0, pattern, 0);

    /// <summary>Matches the rest of a LIKE pattern from a position in the value.</summary>
    /// <param name="value">The JSON string to test.</param>
    /// <param name="at">The position in the value.</param>
    /// <param name="pattern">The pattern.</param>
    /// <param name="patternAt">The position in the pattern.</param>
    /// <returns><see langword="true"/> when the rest matches.</returns>
    private static bool LikeMatchFrom(string value, int at, string pattern, int patternAt)
    {
        while (patternAt < pattern.Length)
        {
            char token = pattern[patternAt];
            if (token == '%')
            {
                // '%' either matches nothing here or swallows one more character; a tail of only '%' matches anything.
                patternAt++;
                while (patternAt < pattern.Length && pattern[patternAt] == '%')
                {
                    patternAt++;
                }

                if (patternAt == pattern.Length)
                {
                    return true;
                }

                for (int skip = at; skip <= value.Length; skip++)
                {
                    if (LikeMatchFrom(value, skip, pattern, patternAt))
                    {
                        return true;
                    }
                }

                return false;
            }

            if (at >= value.Length)
            {
                return false;
            }

            if (token == '_')
            {
                at++;
                patternAt++;
                continue;
            }

            if (token == '[' && pattern.IndexOf(']', patternAt + 1) is var close and >= 0)
            {
                if (!InCharacterSet(value[at], pattern, patternAt + 1, close))
                {
                    return false;
                }

                at++;
                patternAt = close + 1;
                continue;
            }

            // Any other character — an unterminated '[' included — is itself.
            if (value[at] != token)
            {
                return false;
            }

            at++;
            patternAt++;
        }

        return at == value.Length;
    }

    /// <summary>Whether one character is in the LIKE set <c>[start..end)</c> of a pattern.</summary>
    /// <param name="candidate">The character.</param>
    /// <param name="pattern">The pattern holding the set.</param>
    /// <param name="start">The index of the set's first character.</param>
    /// <param name="end">The index of the set's closing bracket.</param>
    /// <returns><see langword="true"/> when the set holds the character (or, negated, does not).</returns>
    private static bool InCharacterSet(char candidate, string pattern, int start, int end)
    {
        bool negated = start < end && pattern[start] == '^';
        int i = negated ? start + 1 : start;
        bool found = false;
        while (i < end)
        {
            if (i + 2 < end && pattern[i + 1] == '-')
            {
                if (candidate >= pattern[i] && candidate <= pattern[i + 2])
                {
                    found = true;
                }

                i += 3;
                continue;
            }

            if (pattern[i] == candidate)
            {
                found = true;
            }

            i++;
        }

        return negated ? !found : found;
    }

    /// <summary>Parses the JSON argument, raising the profile's malformed-JSON message.</summary>
    /// <param name="value">The argument.</param>
    /// <returns>The document.</returns>
    private static JsonDocument Parse(object? value)
    {
        try
        {
            return JsonDocument.Parse(JsonSqlFunctions.Text(value));
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(MalformedJsonText);
        }
    }

    /// <summary>
    /// Rewrites the bare shape word of <c>ISJSON(expr, VALUE|SCALAR|ARRAY|OBJECT)</c> into a string literal: SQL Server
    /// takes the word as a keyword, while the engine's expression parser would read it as a column name (issue #955).
    /// Outside string literals only, and only as the call's second argument.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns>The statement with the shape words quoted.</returns>
    internal static string RewriteIsJsonShapes(string sql)
    {
        if (sql.IndexOf("ISJSON", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return sql;
        }

        var builder = new System.Text.StringBuilder(sql.Length + 16);
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c == '\'')
            {
                builder.Append(c);
                i++;
                while (i < sql.Length)
                {
                    builder.Append(sql[i]);
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == '\'')
                        {
                            builder.Append(sql[i + 1]);
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                continue;
            }

            if (IsIsJsonCallAt(sql, i, out int open, out int close))
            {
                builder.Append(sql, i, open + 1 - i);
                builder.Append(QuoteShapeWord(sql.Substring(open + 1, close - open - 1)));
                builder.Append(')');
                i = close + 1;
                continue;
            }

            builder.Append(c);
            i++;
        }

        return builder.ToString();
    }

    /// <summary>Whether an <c>ISJSON(</c> call starts at <paramref name="index"/>, with the parentheses it spans.</summary>
    /// <param name="sql">The statement text.</param>
    /// <param name="index">The position to test.</param>
    /// <param name="open">The position of the opening parenthesis.</param>
    /// <param name="close">The position of the matching closing parenthesis.</param>
    /// <returns><see langword="true"/> for an ISJSON call.</returns>
    private static bool IsIsJsonCallAt(string sql, int index, out int open, out int close)
    {
        open = -1;
        close = -1;
        if (index + 6 > sql.Length ||
            string.Compare(sql, index, "ISJSON", 0, 6, StringComparison.OrdinalIgnoreCase) != 0 ||
            (index > 0 && (char.IsLetterOrDigit(sql[index - 1]) || sql[index - 1] == '_')))
        {
            return false;
        }

        int i = index + 6;
        while (i < sql.Length && char.IsWhiteSpace(sql[i]))
        {
            i++;
        }

        if (i >= sql.Length || sql[i] != '(')
        {
            return false;
        }

        int depth = 0;
        for (int j = i; j < sql.Length; j++)
        {
            if (sql[j] == '\'')
            {
                j++;
                while (j < sql.Length && !(sql[j] == '\'' && !(j + 1 < sql.Length && sql[j + 1] == '\'')))
                {
                    j += sql[j] == '\'' ? 2 : 1;
                }

                continue;
            }

            if (sql[j] == '(')
            {
                depth++;
            }
            else if (sql[j] == ')')
            {
                depth--;
                if (depth == 0)
                {
                    open = i;
                    close = j;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Quotes the second argument of an ISJSON call when it is a bare shape word.</summary>
    /// <param name="arguments">The text between the call's parentheses.</param>
    /// <returns>The arguments with the shape word quoted, or unchanged.</returns>
    private static string QuoteShapeWord(string arguments)
    {
        int depth = 0;
        int comma = -1;
        for (int i = 0; i < arguments.Length; i++)
        {
            char c = arguments[i];
            if (c == '\'')
            {
                i++;
                while (i < arguments.Length && arguments[i] != '\'')
                {
                    i++;
                }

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
            else if (c == ',' && depth == 0)
            {
                comma = i;
                break;
            }
        }

        if (comma < 0)
        {
            return arguments;
        }

        string first = arguments[..(comma + 1)];
        string second = arguments[(comma + 1)..];
        string trimmed = second.Trim();
        if (trimmed.Length == 0 || trimmed[0] == '\'')
        {
            return arguments;
        }

        return string.Equals(trimmed, "VALUE", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "SCALAR", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "ARRAY", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "OBJECT", StringComparison.OrdinalIgnoreCase)
            ? $"{first} '{trimmed.ToUpperInvariant()}'"
            : arguments;
    }

    /// <summary>Refuses an argument count outside the range.</summary>
    /// <param name="function">The function name, for the message.</param>
    /// <param name="arguments">The arguments.</param>
    /// <param name="minimum">The smallest accepted count.</param>
    /// <param name="maximum">The largest accepted count, or -1 for no upper bound.</param>
    private static void RequireCount(string function, IReadOnlyList<object?> arguments, int minimum, int maximum = -1)
    {
        if (arguments.Count < minimum || (maximum >= 0 && arguments.Count > maximum))
        {
            throw new InvalidOperationException($"wrong number of arguments to function {function}()");
        }
    }
}
