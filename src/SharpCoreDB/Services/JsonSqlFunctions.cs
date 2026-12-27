// <copyright file="JsonSqlFunctions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;

/// <summary>
/// The SQL/JSON scalar surface of tier 0 (issue #953): <c>json_valid</c>, <c>json_type</c>, <c>json_extract</c>,
/// <c>json_array_length</c>, <c>json_quote</c> and <c>json_error_position</c>, with SQLite's semantics under the
/// <c>Native</c>/<c>Sqlite</c> profiles.
/// <para>
/// One JSON value model (the parsed document) and one JSONPath evaluator back every function, so
/// <c>json_extract(x, p)</c>, <c>json_type(x, p)</c> and <c>json_array_length(x, p)</c> cannot disagree about what a
/// path selects. The text a function returns is the compact JSON SQLite prints: no whitespace, the source's number
/// lexemes kept, and the escapes SQLite emits.
/// </para>
/// </summary>
internal static partial class JsonSqlFunctions
{
    /// <summary>SQLite's message for input that is not well-formed JSON (pinned by the oracle corpus).</summary>
    internal const string MalformedJson = "malformed JSON";

    /// <summary>The scalar functions this class answers (upper-case names).</summary>
    /// <param name="upperName">The upper-case function name.</param>
    /// <returns><see langword="true"/> for the six tier-0 JSON functions.</returns>
    internal static bool IsJsonFunction(string upperName) => upperName is
        "JSON_VALID" or "JSON_TYPE" or "JSON_EXTRACT" or "JSON_ARRAY_LENGTH" or "JSON_QUOTE" or "JSON_ERROR_POSITION" || IsJsonWriterFunction(upperName);

    /// <summary>Evaluates one of the tier-0 JSON SQL functions.</summary>
    /// <param name="upperName">The upper-case function name.</param>
    /// <param name="arguments">The evaluated arguments.</param>
    /// <returns>The function result.</returns>
    internal static object? Evaluate(string upperName, IReadOnlyList<object?> arguments) => upperName switch
    {
        "JSON_VALID" => JsonValid(arguments),
        "JSON_TYPE" => JsonType(arguments),
        "JSON_EXTRACT" => JsonExtract(arguments),
        "JSON_ARRAY_LENGTH" => JsonArrayLength(arguments),
        "JSON_QUOTE" => JsonQuote(arguments),
        "JSON_ERROR_POSITION" => JsonErrorPosition(arguments),
        _ when IsJsonWriterFunction(upperName) => EvaluateWriter(upperName, arguments),
        _ => throw new ArgumentOutOfRangeException(nameof(upperName), upperName, "not a JSON SQL function"),
    };

    /// <summary><c>json_valid(X)</c> / <c>json_valid(X, P)</c>: 1 when X is well-formed JSON, 0 when not, NULL for a NULL.</summary>
    /// <param name="arguments">The arguments.</param>
    /// <returns>1, 0 or NULL.</returns>
    private static object? JsonValid(IReadOnlyList<object?> arguments)
    {
        RequireCount("json_valid", arguments, 1, 2);

        if (arguments[0] is null)
        {
            return null;
        }

        int flags = 1;
        if (arguments.Count == 2)
        {
            if (arguments[1] is null)
            {
                return null;
            }

            flags = ToInt(arguments[1]);
        }

        // SQLite's flags are a bitmask: 1 JSON, 2 JSON5, 4 JSONB. A set that names JSON text (1 or 2) is checked here;
        // JSONB (4) is never text, and a set naming none of them — an unknown bit such as 8, or 4 alone — answers 0.
        // JSON5's own relaxations (unquoted labels) are outside tier 0, so a JSON5-only document is not recognised.
        if ((flags & (1 | 2)) == 0)
        {
            return 0;
        }

        return TryParse(Text(arguments[0])) ? 1 : 0;
    }

    /// <summary><c>json_type(X)</c> / <c>json_type(X, P)</c>: the type name of the document or of the element a path selects.</summary>
    /// <param name="arguments">The arguments.</param>
    /// <returns>null/true/false/integer/real/text/array/object, or NULL when the path selects nothing.</returns>
    private static object? JsonType(IReadOnlyList<object?> arguments)
    {
        RequireCount("json_type", arguments, 1, 2);

        if (arguments[0] is null)
        {
            return null;
        }

        using var document = ParseDocument(arguments[0]);
        if (arguments.Count == 2)
        {
            if (arguments[1] is null)
            {
                return null;
            }

            return SelectFirst(document.RootElement, Text(arguments[1])) is { } selected
                ? TypeName(selected)
                : null;
        }

        return TypeName(JsonSelection.Of(document.RootElement));
    }

    /// <summary><c>json_quote(X)</c>: X as a JSON value — a string becomes a JSON string, a number its text, NULL <c>null</c>.</summary>
    /// <param name="arguments">The argument.</param>
    /// <returns>The JSON text of the value.</returns>
    private static object? JsonQuote(IReadOnlyList<object?> arguments)
    {
        RequireCount("json_quote", arguments, 1);

        object? value = arguments[0];
        return value switch
        {
            null => "null",
            string text => Quote(text),
            bool flag => flag ? "1" : "0",
            byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal =>
                Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null",
            _ => Quote(Text(value)),
        };
    }

    /// <summary><c>json_error_position(X)</c>: 0 for well-formed JSON, else the 1-based position of the first error.</summary>
    /// <param name="arguments">The argument.</param>
    /// <returns>0, or the character position of the first syntax error.</returns>
    private static object? JsonErrorPosition(IReadOnlyList<object?> arguments)
    {
        RequireCount("json_error_position", arguments, 1);

        if (arguments[0] is null)
        {
            return null;
        }

        var text = Text(arguments[0]);
        try
        {
            using var document = JsonDocument.Parse(text);
            return 0;
        }
        catch (JsonException exception)
        {
            // SQLite reports a 1-based character position; JsonException reports a 0-based byte line and column.
            long line = exception.LineNumber ?? 0;
            long column = exception.BytePositionInLine ?? 0;
            int position = 1;
            for (long l = 0; l < line; l++)
            {
                int newline = text.IndexOf('\n', Math.Min(position - 1, Math.Max(text.Length - 1, 0)));
                position = newline >= 0 ? newline + 2 : position;
            }

            return Math.Min(text.Length + 1, position + (int)column);
        }
    }

    /// <summary><c>json_array_length(X)</c> / <c>json_array_length(X, P)</c>: the element count of an array.</summary>
    /// <param name="arguments">The arguments.</param>
    /// <returns>The length, 0 for a non-array document, NULL when the path selects nothing.</returns>
    private static object? JsonArrayLength(IReadOnlyList<object?> arguments)
    {
        RequireCount("json_array_length", arguments, 1, 2);

        if (arguments[0] is null)
        {
            return null;
        }

        using var document = ParseDocument(arguments[0]);
        if (arguments.Count == 2)
        {
            if (arguments[1] is null)
            {
                return null;
            }

            if (SelectFirst(document.RootElement, Text(arguments[1])) is not { } selected)
            {
                return null;
            }

            return selected.Element.ValueKind == JsonValueKind.Array ? selected.Element.GetArrayLength() : 0;
        }

        return document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement.GetArrayLength()
            : 0;
    }

    /// <summary>
    /// <c>json_extract(X)</c> / <c>json_extract(X, P, …)</c>: the SQL value of the element a path selects — one path
    /// gives that value (objects and arrays as JSON text), several paths give a JSON array of them.
    /// </summary>
    /// <param name="arguments">The arguments.</param>
    /// <returns>The extracted value(s), or NULL when a path selects nothing.</returns>
    private static object? JsonExtract(IReadOnlyList<object?> arguments)
    {
        if (arguments.Count < 2)
        {
            throw new InvalidOperationException("wrong number of arguments to function json_extract()");
        }

        if (arguments[0] is null)
        {
            return null;
        }

        using var document = ParseDocument(arguments[0]);
        JsonElement root = document.RootElement;

        if (arguments.Count == 2)
        {
            if (arguments[1] is null)
            {
                return null;
            }

            var matches = Select(root, Text(arguments[1]));

            // SQLite answers NULL unless the path selects exactly one element: a wildcard that matches several and a
            // `[#]` count select nothing here (the oracle pins both).
            return matches.Count == 1 ? ToSqlValue(matches[0]) : null;
        }

        // Several paths: a JSON array of the values, NULL when any path selects anything other than one element.
        var builder = new StringBuilder("[");
        for (int i = 1; i < arguments.Count; i++)
        {
            if (arguments[i] is null)
            {
                return null;
            }

            var matches = Select(root, Text(arguments[i]));
            if (matches.Count != 1)
            {
                return null;
            }

            if (i > 1)
            {
                builder.Append(',');
            }

            builder.Append(SerializeSelector(matches[0]));
        }

        builder.Append(']');
        return builder.ToString();
    }

    /// <summary>The SQL value of a selection: JSON null → NULL, booleans → 1/0, numbers their value, objects and arrays JSON text.</summary>
    /// <param name="selection">The selection.</param>
    /// <returns>The SQL value.</returns>
    private static object? ToSqlValue(JsonSelection selection)
    {
        JsonElement element = selection.Element;
        return element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.True => 1L,
            JsonValueKind.False => 0L,
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => IsIntegerLexeme(element.GetRawText())
                ? (object)long.Parse(element.GetRawText(), CultureInfo.InvariantCulture)
                : double.Parse(element.GetRawText(), CultureInfo.InvariantCulture),
            _ => SerializeElement(element),
        };
    }

    /// <summary>The JSON text of a selection.</summary>
    /// <param name="selection">The selection.</param>
    /// <returns>The JSON text.</returns>
    private static string SerializeSelector(JsonSelection selection) => SerializeElement(selection.Element);

    /// <summary>
    /// The <c>-></c> and <c>->&gt;</c> operators: <c>-></c> answers the selected element as JSON text, <c>->&gt;</c> as its
    /// SQL value. The right operand is a JSON path, an integer array index, or a bare field name (SQLite's rule).
    /// </summary>
    /// <param name="op">The operator, <c>-&gt;</c> or <c>-&gt;&gt;</c>.</param>
    /// <param name="left">The JSON document.</param>
    /// <param name="right">The path, index or field name.</param>
    /// <returns>The selected value, or NULL when the path selects nothing.</returns>
    internal static object? EvaluateOperator(string op, object? left, object? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        using var document = ParseDocument(left);
        var matches = Select(document.RootElement, RightOperandAsPath(right));
        if (matches.Count == 0)
        {
            return null;
        }

        return op == "->>" ? ToSqlValue(matches[0]) : SerializeSelector(matches[0]);
    }

    /// <summary>Turns an operator's right operand into the JSON path SQLite reads: <c>$…</c> as it is, an integer as an index, other text as a field name.</summary>
    /// <param name="right">The right operand.</param>
    /// <returns>The JSON path.</returns>
    private static string RightOperandAsPath(object right)
    {
        if (right is sbyte or byte or short or ushort or int or uint or long or ulong)
        {
            return $"$[{Convert.ToInt64(right, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)}]";
        }

        var text = Text(right);
        if (text.Length > 0 && text[0] == '$')
        {
            return text;
        }

        bool bare = text.Length > 0 && text.All(static c => char.IsLetterOrDigit(c) || c == '_');
        return bare
            ? $"$.{text}"
            : "$.\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>One selected element of a parsed document.</summary>
    /// <param name="Element">The element.</param>
    internal readonly record struct JsonSelection(JsonElement Element)
    {
        /// <summary>Wraps an element.</summary>
        /// <param name="element">The element.</param>
        /// <returns>The selection.</returns>
        internal static JsonSelection Of(JsonElement element) => new(element);
    }

    internal enum PathStepKind
    {
        Member,
        Index,
        FromEnd,
        Count,
        Wildcard,
    }

    internal readonly record struct PathStep(PathStepKind Kind, string Name, long Index);

    /// <summary>The first element a path selects, or <see langword="null"/> when it selects nothing.</summary>
    /// <param name="root">The document root.</param>
    /// <param name="path">The JSON path.</param>
    /// <returns>The first match.</returns>
    private static JsonSelection? SelectFirst(JsonElement root, string path)
    {
        var matches = Select(root, path);
        return matches.Count == 0 ? null : matches[0];
    }

    /// <summary>Every element a path selects, in document order.</summary>
    /// <param name="root">The document root.</param>
    /// <param name="path">The JSON path.</param>
    /// <returns>The selected elements.</returns>
    internal static List<JsonSelection> Select(JsonElement root, string path)
    {
        var steps = ParsePath(path);
        var current = new List<JsonSelection> { JsonSelection.Of(root) };

        foreach (var step in steps)
        {
            var next = new List<JsonSelection>();
            foreach (var selection in current)
            {
                Advance(selection, step, next);
            }

            current = next;
            if (current.Count == 0)
            {
                break;
            }
        }

        return current;
    }

    /// <summary>Applies one path step to one selection.</summary>
    /// <param name="selection">The selection.</param>
    /// <param name="step">The step.</param>
    /// <param name="next">The list to add matches to.</param>
    private static void Advance(JsonSelection selection, PathStep step, List<JsonSelection> next)
    {
        JsonElement element = selection.Element;
        switch (step.Kind)
        {
            case PathStepKind.Member when element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(step.Name, out var property):
                next.Add(JsonSelection.Of(property));
                break;

            case PathStepKind.Index when element.ValueKind == JsonValueKind.Array &&
                step.Index >= 0 && step.Index < element.GetArrayLength():
                next.Add(JsonSelection.Of(element[(int)step.Index]));
                break;

            case PathStepKind.FromEnd when element.ValueKind == JsonValueKind.Array:
                // `[#-n]` is the element at index (length - n) — `[#-1]` is the last one.
                long fromEnd = element.GetArrayLength() - step.Index;
                if (fromEnd >= 0 && fromEnd < element.GetArrayLength())
                {
                    next.Add(JsonSelection.Of(element[(int)fromEnd]));
                }

                break;

            case PathStepKind.Wildcard when element.ValueKind == JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    next.Add(JsonSelection.Of(item));
                }

                break;

            case PathStepKind.Wildcard when element.ValueKind == JsonValueKind.Object:
                foreach (var member in element.EnumerateObject())
                {
                    next.Add(JsonSelection.Of(member.Value));
                }

                break;
        }
    }

    /// <summary>
    /// Parses a JSON path: <c>$</c>, <c>.name</c> / <c>."name"</c>, <c>[n]</c>, <c>[#-n]</c>, <c>[#]</c>, <c>.*</c> and
    /// <c>[*]</c> — the subset SQLite's json1 accepts for the tier-0 functions.
    /// </summary>
    /// <param name="path">The path text.</param>
    /// <returns>The steps.</returns>
    /// <exception cref="InvalidOperationException">The path is not a JSON path (SQLite's <c>JSON path error near …</c>).</exception>
    internal static List<PathStep> ParsePath(string path)
    {
        var steps = new List<PathStep>();
        if (path.Length == 0 || path[0] != '$')
        {
            throw PathError(path);
        }

        int i = 1;
        while (i < path.Length)
        {
            char c = path[i];
            if (c == '.')
            {
                i++;
                if (i < path.Length && path[i] == '*')
                {
                    steps.Add(new PathStep(PathStepKind.Wildcard, string.Empty, 0));
                    i++;
                    continue;
                }

                var name = ReadLabel(path, ref i);
                if (name.Length == 0)
                {
                    throw PathError(path[i..]);
                }

                steps.Add(new PathStep(PathStepKind.Member, name, 0));
                continue;
            }

            if (c != '[')
            {
                throw PathError(path[i..]);
            }

            i++;
            if (i < path.Length && path[i] == '*')
            {
                i++;
                if (i >= path.Length || path[i] != ']')
                {
                    throw PathError(path[i..]);
                }

                i++;
                steps.Add(new PathStep(PathStepKind.Wildcard, string.Empty, 0));
                continue;
            }

            bool fromEnd = false;
            if (i < path.Length && path[i] == '#')
            {
                i++;
                if (i < path.Length && path[i] == ']')
                {
                    i++;
                    steps.Add(new PathStep(PathStepKind.Count, string.Empty, 0));
                    continue;
                }

                if (i >= path.Length || path[i] != '-')
                {
                    throw PathError(path[i..]);
                }

                fromEnd = true;
                i++;
            }

            int start = i;
            while (i < path.Length && char.IsAsciiDigit(path[i]))
            {
                i++;
            }

            if (i == start || i >= path.Length || path[i] != ']')
            {
                throw PathError(path[start..]);
            }

            long index = long.Parse(path[start..i], CultureInfo.InvariantCulture);
            i++;
            steps.Add(new PathStep(fromEnd ? PathStepKind.FromEnd : PathStepKind.Index, string.Empty, index));
        }

        return steps;
    }

    /// <summary>Reads an object label: a bare name (letters, digits, underscore) or a double-quoted one.</summary>
    /// <param name="path">The path text.</param>
    /// <param name="i">The read position; advanced past the label.</param>
    /// <returns>The label, or the empty string when there is none.</returns>
    private static string ReadLabel(string path, ref int i)
    {
        if (i < path.Length && path[i] == '"')
        {
            i++;
            var builder = new StringBuilder();
            while (i < path.Length && path[i] != '"')
            {
                if (path[i] == '\\' && i + 1 < path.Length)
                {
                    i++;
                }

                builder.Append(path[i]);
                i++;
            }

            if (i >= path.Length)
            {
                throw PathError(string.Empty);
            }

            i++;
            return builder.ToString();
        }

        int start = i;
        while (i < path.Length && (char.IsLetterOrDigit(path[i]) || path[i] == '_'))
        {
            i++;
        }

        return path[start..i];
    }

    /// <summary>SQLite's refusal for a path it cannot read.</summary>
    /// <param name="near">The text at which the parse stopped.</param>
    /// <returns>The exception.</returns>
    internal static InvalidOperationException PathError(string near) => new($"JSON path error near '{near}'");

    /// <summary>The compact JSON text of an element, the way SQLite prints it: no whitespace, source number lexemes kept.</summary>
    /// <param name="element">The element.</param>
    /// <returns>The JSON text.</returns>
    internal static string SerializeElement(JsonElement element)
    {
        var builder = new StringBuilder();
        WriteElement(builder, element);
        return builder.ToString();
    }

    /// <summary>Appends one element's compact JSON text.</summary>
    /// <param name="builder">The builder to append to.</param>
    /// <param name="element">The element.</param>
    private static void WriteElement(StringBuilder builder, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                builder.Append('{');
                bool firstMember = true;
                foreach (var member in element.EnumerateObject())
                {
                    if (!firstMember)
                    {
                        builder.Append(',');
                    }

                    firstMember = false;
                    builder.Append(Quote(member.Name)).Append(':');
                    WriteElement(builder, member.Value);
                }

                builder.Append('}');
                break;

            case JsonValueKind.Array:
                builder.Append('[');
                bool firstItem = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!firstItem)
                    {
                        builder.Append(',');
                    }

                    firstItem = false;
                    WriteElement(builder, item);
                }

                builder.Append(']');
                break;

            case JsonValueKind.String:
                builder.Append(Quote(element.GetString() ?? string.Empty));
                break;
            case JsonValueKind.Number:
                builder.Append(element.GetRawText());
                break;
            case JsonValueKind.True:
                builder.Append("true");
                break;
            case JsonValueKind.False:
                builder.Append("false");
                break;
            default:
                builder.Append("null");
                break;
        }
    }

    /// <summary>A JSON string literal with SQLite's escapes: <c>"</c>, <c>\</c> and the short control escapes; other controls as <c>\u00XX</c>.</summary>
    /// <param name="text">The text to quote.</param>
    /// <returns>The quoted JSON string.</returns>
    internal static string Quote(string text)
    {
        var builder = new StringBuilder(text.Length + 2);
        builder.Append('"');
        foreach (char c in text)
        {
            switch (c)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (c < 0x20)
                    {
                        builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(c);
                    }

                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>SQLite's type name of a selection.</summary>
    /// <param name="selection">The selection.</param>
    /// <returns>null/true/false/integer/real/text/array/object.</returns>
    private static string TypeName(JsonSelection selection)
    {
        return selection.Element.ValueKind switch
        {
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => IsIntegerLexeme(selection.Element.GetRawText()) ? "integer" : "real",
            JsonValueKind.String => "text",
            JsonValueKind.Array => "array",
            JsonValueKind.Object => "object",
            _ => "null",
        };
    }

    /// <summary>Whether a JSON number literal has no fraction and no exponent — SQLite calls that an integer.</summary>
    /// <param name="raw">The literal as written.</param>
    /// <returns><see langword="true"/> for an integer literal.</returns>
    internal static bool IsIntegerLexeme(string raw) => raw.IndexOfAny(['.', 'e', 'E']) < 0;

    /// <summary>Parses a JSON argument, or throws SQLite's <c>malformed JSON</c>.</summary>
    /// <param name="value">The argument.</param>
    /// <returns>The parsed document.</returns>
    /// <exception cref="InvalidOperationException">The text is not well-formed JSON.</exception>
    internal static JsonDocument ParseDocument(object? value)
    {
        try
        {
            return JsonDocument.Parse(Text(value));
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(MalformedJson);
        }
    }

    /// <summary>Whether a text is well-formed JSON.</summary>
    /// <param name="text">The text.</param>
    /// <returns><see langword="true"/> when it parses.</returns>
    private static bool TryParse(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>One argument as text, the way SQLite reads it.</summary>
    /// <param name="value">The argument.</param>
    /// <returns>The text.</returns>
    internal static string Text(object? value) =>
        value is null ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>One argument as an integer (the json_valid flags).</summary>
    /// <param name="value">The argument.</param>
    /// <returns>The integer.</returns>
    private static int ToInt(object? value) =>
        value is null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);

    /// <summary>Refuses a call with the wrong number of arguments, as SQLite does.</summary>
    /// <param name="function">The function name, for the message.</param>
    /// <param name="arguments">The arguments.</param>
    /// <param name="minimum">The smallest accepted count.</param>
    /// <param name="maximum">The largest accepted count, or -1 for no upper bound.</param>
    /// <exception cref="InvalidOperationException">The count is outside the range.</exception>
    internal static void RequireCount(string function, IReadOnlyList<object?> arguments, int minimum, int maximum = -1)
    {
        if (arguments.Count < minimum || (maximum >= 0 && arguments.Count > maximum))
        {
            throw new InvalidOperationException($"wrong number of arguments to function {function}()");
        }
    }
}
