// <copyright file="TsqlJsonFunctions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Text.Json;

/// <summary>
/// The T-SQL profile's JSON spellings (issue #955, spec 015 FR-5): SQL Server's <c>JSON_VALUE</c>, <c>JSON_QUERY</c>,
/// <c>ISJSON</c> and <c>JSON_PATH_EXISTS</c> over the JSON value model and path evaluator of the SQL/JSON epic
/// (<see cref="JsonSqlFunctions"/>), in SQL Server's lax mode: a path that selects nothing answers NULL, and a selected
/// value of the wrong shape answers NULL rather than an error.
/// </summary>
internal static class TsqlJsonFunctions
{
    /// <summary>SQL Server's message for input that is not well-formed JSON.</summary>
    internal const string MalformedJsonText = "JSON text is not properly formatted.";

    /// <summary>The T-SQL JSON functions this class answers (upper-case names).</summary>
    /// <param name="upperName">The upper-case function name.</param>
    /// <returns><see langword="true"/> for the T-SQL JSON spellings.</returns>
    internal static bool IsTsqlJsonFunction(string upperName) => upperName is
        "ISJSON" or "JSON_VALUE" or "JSON_QUERY" or "JSON_PATH_EXISTS" or "JSON_MODIFY";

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
    /// The one element a path selects in lax mode: the first match, or null when it selects nothing. Also the lookup
    /// <c>OPENJSON</c>'s <c>WITH</c> columns and path argument use (issue #1029).
    /// </summary>
    /// <param name="root">The document root.</param>
    /// <param name="path">The path text (a leading <c>lax</c> word is accepted and ignored).</param>
    /// <returns>The element, or null.</returns>
    /// <exception cref="InvalidOperationException">SQL Server's message for a path it cannot read.</exception>
    internal static JsonElement? SelectLax(JsonElement root, string path)
    {
        var trimmed = path.Trim();
        if (trimmed.StartsWith("lax", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[3..].Trim();
        }

        List<JsonSqlFunctions.JsonSelection> matches;
        try
        {
            matches = JsonSqlFunctions.Select(root, trimmed);
        }
        catch (InvalidOperationException)
        {
            // The tier-1 path parser carries SQLite's wording; the T-SQL profile answers SQL Server's (issue #1029).
            throw new InvalidOperationException(
                $"JSON path is not properly formatted. Path '{path}' is not a JSON path.");
        }

        return matches.Count == 0 ? null : matches[0].Element;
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
