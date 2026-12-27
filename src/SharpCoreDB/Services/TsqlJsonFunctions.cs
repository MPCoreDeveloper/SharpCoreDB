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
        "ISJSON" or "JSON_VALUE" or "JSON_QUERY" or "JSON_PATH_EXISTS";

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

    /// <summary>The one element a path selects in lax mode: the first match, or null when it selects nothing.</summary>
    /// <param name="root">The document root.</param>
    /// <param name="path">The path text (a leading <c>lax</c> word is accepted and ignored).</param>
    /// <returns>The element, or null.</returns>
    private static JsonElement? SelectLax(JsonElement root, string path)
    {
        var trimmed = path.Trim();
        if (trimmed.StartsWith("lax", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[3..].Trim();
        }

        var matches = JsonSqlFunctions.Select(root, trimmed);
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
