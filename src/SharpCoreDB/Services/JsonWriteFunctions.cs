// <copyright file="JsonWriteFunctions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

/// <summary>
/// The SQL/JSON tier-1 writers (issue #952): <c>json_object</c>, <c>json_array</c>, <c>json_set</c>,
/// <c>json_insert</c>, <c>json_replace</c>, <c>json_remove</c>, <c>json_patch</c> and SQLite's <c>json()</c> wrapper,
/// over the value model and path parser tier 0 (<see cref="JsonSqlFunctions"/>) established.
/// </summary>
/// <remarks>
/// SQLite marks the result of <c>json()</c> and of the writers as JSON text (its subtype 74), so a nested writer emits
/// it verbatim instead of quoting it. The engine's values are plain objects, so that mark travels as
/// <see cref="JsonText"/>: it survives the argument evaluation of the enclosing expression and is unwrapped to its text
/// at the statement's edge (<see cref="Unwrap"/>).
/// </remarks>
internal static partial class JsonSqlFunctions
{
    /// <summary>A JSON text a writer must emit verbatim, not quote — SQLite's JSON subtype.</summary>
    /// <param name="text">The JSON text.</param>
    internal sealed class JsonText(string text)
    {
        /// <summary>The JSON text.</summary>
        internal string Text { get; } = text;

        /// <inheritdoc />
        public override string ToString() => Text;
    }

    /// <summary>Unwraps a <see cref="JsonText"/> at the statement's edge; anything else is returned as it is.</summary>
    /// <param name="value">The evaluated value.</param>
    /// <returns>The value the engine and its callers see.</returns>
    internal static object? Unwrap(object? value) => value is JsonText json ? json.Text : value;

    /// <summary>
    /// <c>json_group_array</c>'s element form of one row value: SQLite's <c>json_quote</c> rules (a NULL becomes JSON
    /// <c>null</c>), with a <c>json()</c>-wrapped value emitted verbatim because its text is already JSON.
    /// </summary>
    /// <param name="value">The row's value.</param>
    /// <returns>The JSON element text.</returns>
    internal static string JsonAggregateElement(object? value) => value switch
    {
        JsonText json => json.Text,
        null or DBNull => "null",
        _ => JsonQuote([value]) as string ?? "null",
    };

    /// <summary>
    /// <c>json_group_array(X)</c>: the group's values as a JSON array in row order; an empty group answers <c>[]</c>
    /// (SQLite's semantics: a NULL row is JSON <c>null</c> inside the array).
    /// </summary>
    /// <param name="values">The group's values, NULLs included.</param>
    /// <returns>The JSON array text.</returns>
    internal static string JsonGroupArray(IEnumerable<object?> values) =>
        "[" + string.Join(",", values.Select(JsonAggregateElement)) + "]";

    /// <summary>
    /// <c>json_group_object(K, V)</c>: the group's key/value pairs as a JSON object in row order; a row whose key is
    /// NULL is skipped and a NULL value is JSON <c>null</c> (SQLite's semantics).
    /// </summary>
    /// <param name="pairs">The group's key/value pairs.</param>
    /// <returns>The JSON object text.</returns>
    internal static string JsonGroupObject(IEnumerable<(object? Key, object? Value)> pairs)
    {
        var parts = new List<string>();
        foreach (var (key, value) in pairs)
        {
            if (key is null or DBNull)
            {
                continue;
            }

            string name = key is JsonText keyJson ? keyJson.Text : Text(key);
            parts.Add(Quote(name) + ":" + JsonAggregateElement(value));
        }

        return "{" + string.Join(",", parts) + "}";
    }

    /// <summary>The mutable node a writer edits: an object with ordered members, an array, or a leaf kept as its JSON text.</summary>
    private abstract class JsonNode
    {
        /// <summary>Appends the node's compact JSON text.</summary>
        /// <param name="builder">The builder to append to.</param>
        internal abstract void Write(StringBuilder builder);
    }

    /// <summary>An ordered JSON object; duplicate keys keep their first position and take the last value, as SQLite does.</summary>
    private sealed class JsonObjectNode : JsonNode
    {
        /// <summary>The members, in document order.</summary>
        internal List<KeyValuePair<string, JsonNode>> Members { get; } = [];

        /// <inheritdoc />
        internal override void Write(StringBuilder builder)
        {
            builder.Append('{');
            for (int i = 0; i < Members.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append(',');
                }

                builder.Append(Quote(Members[i].Key)).Append(':');
                Members[i].Value.Write(builder);
            }

            builder.Append('}');
        }

        /// <summary>The index of a member by name, or -1.</summary>
        /// <param name="name">The member name.</param>
        /// <returns>The index, or -1.</returns>
        internal int IndexOf(string name)
        {
            for (int i = 0; i < Members.Count; i++)
            {
                if (string.Equals(Members[i].Key, name, StringComparison.Ordinal))
                {
                    return i;
                }
            }

            return -1;
        }
    }

    /// <summary>An ordered JSON array.</summary>
    private sealed class JsonArrayNode : JsonNode
    {
        /// <summary>The items, in document order.</summary>
        internal List<JsonNode> Items { get; } = [];

        /// <inheritdoc />
        internal override void Write(StringBuilder builder)
        {
            builder.Append('[');
            for (int i = 0; i < Items.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append(',');
                }

                Items[i].Write(builder);
            }

            builder.Append(']');
        }
    }

    /// <summary>A JSON scalar kept as the text SQLite prints — a number literal as written, a quoted string, true/false/null.</summary>
    /// <param name="raw">The JSON text of the scalar.</param>
    private sealed class JsonLeafNode(string raw) : JsonNode
    {
        /// <summary>The scalar's JSON text.</summary>
        internal string Raw { get; } = raw;

        /// <inheritdoc />
        internal override void Write(StringBuilder builder) => builder.Append(Raw);
    }

    /// <summary>The node of a parsed element, keeping the source's number lexemes.</summary>
    /// <param name="element">The element.</param>
    /// <returns>The node.</returns>
    private static JsonNode NodeFromElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var obj = new JsonObjectNode();
                foreach (var member in element.EnumerateObject())
                {
                    obj.Members.Add(new KeyValuePair<string, JsonNode>(member.Name, NodeFromElement(member.Value)));
                }

                return obj;

            case JsonValueKind.Array:
                var array = new JsonArrayNode();
                foreach (var item in element.EnumerateArray())
                {
                    array.Items.Add(NodeFromElement(item));
                }

                return array;

            case JsonValueKind.String:
                return new JsonLeafNode(Quote(element.GetString() ?? string.Empty));
            case JsonValueKind.Number:
                return new JsonLeafNode(element.GetRawText());
            case JsonValueKind.True:
                return new JsonLeafNode("true");
            case JsonValueKind.False:
                return new JsonLeafNode("false");
            default:
                return new JsonLeafNode("null");
        }
    }

    /// <summary>The compact JSON text of a node.</summary>
    /// <param name="node">The node.</param>
    /// <returns>The JSON text.</returns>
    private static string NodeText(JsonNode node)
    {
        var builder = new StringBuilder();
        node.Write(builder);
        return builder.ToString();
    }

    /// <summary>The JSON text of one SQL argument in a writer: a <see cref="JsonText"/> verbatim, SQL NULL as JSON null.</summary>
    /// <param name="value">The argument.</param>
    /// <returns>The JSON text.</returns>
    private static string ArgumentJson(object? value)
    {
        if (value is JsonText json)
        {
            return json.Text;
        }

        return value switch
        {
            null => "null",
            bool flag => flag ? "1" : "0",
            string text => Quote(text),
            byte[] blob => Quote(Convert.ToBase64String(blob)),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => Quote(value.ToString() ?? string.Empty),
        };
    }

    /// <summary>Whether a name is one of the tier-1 writers (upper-case).</summary>
    /// <param name="upperName">The upper-case function name.</param>
    /// <returns><see langword="true"/> for the eight writer functions.</returns>
    internal static bool IsJsonWriterFunction(string upperName) => upperName is
        "JSON" or "JSON_OBJECT" or "JSON_ARRAY" or "JSON_SET" or "JSON_INSERT" or "JSON_REPLACE" or "JSON_REMOVE" or "JSON_PATCH";

    /// <summary>Evaluates one of the tier-1 writers.</summary>
    /// <param name="upperName">The upper-case function name.</param>
    /// <param name="arguments">The evaluated arguments.</param>
    /// <returns>The JSON text, wrapped as <see cref="JsonText"/>.</returns>
    internal static object? EvaluateWriter(string upperName, IReadOnlyList<object?> arguments) => upperName switch
    {
        "JSON" => JsonWrapper(arguments),
        "JSON_OBJECT" => JsonObjectFunction(arguments),
        "JSON_ARRAY" => JsonArrayFunction(arguments),
        "JSON_SET" => JsonMutator(arguments, JsonMutation.Set, "json_set"),
        "JSON_INSERT" => JsonMutator(arguments, JsonMutation.Insert, "json_insert"),
        "JSON_REPLACE" => JsonMutator(arguments, JsonMutation.Replace, "json_replace"),
        "JSON_REMOVE" => JsonRemove(arguments),
        "JSON_PATCH" => JsonPatchFunction(arguments),
        _ => throw new ArgumentOutOfRangeException(nameof(upperName), upperName, "not a JSON writer function"),
    };

    /// <summary>How a mutator treats an element at the path: create-or-replace, create-only, replace-only.</summary>
    private enum JsonMutation
    {
        Set,
        Insert,
        Replace,
    }

    /// <summary><c>json(X)</c>: SQLite's validation wrapper — the compact JSON of X, marked as JSON text.</summary>
    /// <param name="arguments">The argument.</param>
    /// <returns>The minified JSON, or NULL for a NULL argument.</returns>
    private static object? JsonWrapper(IReadOnlyList<object?> arguments)
    {
        RequireCount("json", arguments, 1);
        if (arguments[0] is null)
        {
            return null;
        }

        using var document = ParseDocument(arguments[0]);
        return new JsonText(SerializeElement(document.RootElement));
    }

    /// <summary><c>json_object(k, v, …)</c>: an object in pair order; values keep SQL types, JSON wrappers stay verbatim.</summary>
    /// <param name="arguments">The label/value pairs.</param>
    /// <returns>The object's JSON text.</returns>
    private static object? JsonObjectFunction(IReadOnlyList<object?> arguments)
    {
        // Issue #958: an ANSI `JSON_OBJECT(k VALUE v … ABSENT ON NULL)` appends the clause marker as its last
        // argument, and the pairs whose value is NULL are then omitted instead of emitted as JSON null.
        bool absentOnNull = arguments.Count > 0 && JsonAnsiFunctions.IsAbsentOnNullMarker(arguments[^1]);
        int count = absentOnNull ? arguments.Count - 1 : arguments.Count;
        if (count % 2 != 0)
        {
            throw new InvalidOperationException("json_object() requires an even number of arguments");
        }

        var builder = new StringBuilder("{");
        bool first = true;
        for (int i = 0; i < count; i += 2)
        {
            if (absentOnNull && arguments[i + 1] is null or DBNull)
            {
                continue;
            }

            if (!first)
            {
                builder.Append(',');
            }

            first = false;
            if (arguments[i] is null)
            {
                throw new InvalidOperationException("json_object() labels must be TEXT");
            }

            builder.Append(Quote(Text(arguments[i]))).Append(':').Append(ArgumentJson(arguments[i + 1]));
        }

        builder.Append('}');
        return new JsonText(builder.ToString());
    }

    /// <summary><c>json_array(v, …)</c>: an array of the SQL values; JSON wrappers stay verbatim, SQL NULL is JSON null.</summary>
    /// <param name="arguments">The elements.</param>
    /// <returns>The array's JSON text.</returns>
    private static object? JsonArrayFunction(IReadOnlyList<object?> arguments)
    {
        // Issue #958: an ANSI `JSON_ARRAY(v … ABSENT ON NULL)` appends the clause marker as its last argument, and the
        // NULL values are then dropped from the array instead of emitted as JSON null.
        bool absentOnNull = arguments.Count > 0 && JsonAnsiFunctions.IsAbsentOnNullMarker(arguments[^1]);
        int count = absentOnNull ? arguments.Count - 1 : arguments.Count;
        var builder = new StringBuilder("[");
        bool first = true;
        for (int i = 0; i < count; i++)
        {
            if (absentOnNull && arguments[i] is null or DBNull)
            {
                continue;
            }

            if (!first)
            {
                builder.Append(',');
            }

            first = false;
            builder.Append(ArgumentJson(arguments[i]));
        }

        builder.Append(']');
        return new JsonText(builder.ToString());
    }

    /// <summary>
    /// <c>json_set</c> / <c>json_insert</c> / <c>json_replace</c>: (doc, path, value, …) in pairs; the three differ only in
    /// whether a missing element is created and whether an existing one is replaced.
    /// </summary>
    /// <param name="arguments">The document, then the path/value pairs.</param>
    /// <param name="mutation">The flavour of write.</param>
    /// <param name="functionName">The function name, for the argument-count message.</param>
    /// <returns>The modified document as JSON text, or NULL for a NULL document.</returns>
    private static object? JsonMutator(IReadOnlyList<object?> arguments, JsonMutation mutation, string functionName)
    {
        if (arguments.Count < 3 || (arguments.Count - 1) % 2 != 0)
        {
            throw new InvalidOperationException($"wrong number of arguments to function {functionName}()");
        }

        if (arguments[0] is null)
        {
            return null;
        }

        using var document = ParseDocument(arguments[0]);
        JsonNode root = NodeFromElement(document.RootElement);
        for (int i = 1; i < arguments.Count; i += 2)
        {
            if (arguments[i] is null)
            {
                return null;
            }

            root = ApplyMutation(root, ParseWritePath(Text(arguments[i])), NodeFromJson(ArgumentJson(arguments[i + 1])), mutation);
        }

        return new JsonText(NodeText(root));
    }

    /// <summary>The path of a writer call; SQLite reports a path it cannot read as `bad JSON path: '<path>'`.</summary>
    /// <param name="path">The path text.</param>
    /// <returns>The parsed steps.</returns>
    /// <exception cref="InvalidOperationException">The text is not a JSON path.</exception>
    private static List<PathStep> ParseWritePath(string path)
    {
        try
        {
            return ParsePath(path);
        }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException($"bad JSON path: '{path}'");
        }
    }
    /// <summary>A node parsed from the JSON text of a value argument (numbers keep their literal).</summary>
    /// <param name="json">The JSON text.</param>
    /// <returns>The node.</returns>
    private static JsonNode NodeFromJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return NodeFromElement(document.RootElement);
    }

    /// <summary>Applies one path write to the document, returning the (possibly replaced) root.</summary>
    /// <param name="root">The document root.</param>
    /// <param name="steps">The parsed path.</param>
    /// <param name="value">The node to write.</param>
    /// <param name="mutation">The flavour of write.</param>
    /// <returns>The root after the write.</returns>
    private static JsonNode ApplyMutation(JsonNode root, List<PathStep> steps, JsonNode value, JsonMutation mutation)
    {
        if (steps.Count == 0)
        {
            return mutation == JsonMutation.Insert ? root : value;
        }

        JsonNode current = root;
        for (int s = 0; s < steps.Count; s++)
        {
            PathStep step = steps[s];
            bool last = s == steps.Count - 1;
            if (step.Kind == PathStepKind.Member)
            {
                if (current is not JsonObjectNode obj)
                {
                    return root;
                }

                int index = obj.IndexOf(step.Name);
                if (last)
                {
                    if (index >= 0 ? mutation != JsonMutation.Insert : mutation != JsonMutation.Replace)
                    {
                        ReplaceOrAdd(obj, index, step.Name, value);
                    }

                    return root;
                }

                if (index < 0)
                {
                    if (mutation == JsonMutation.Replace)
                    {
                        return root;
                    }

                    obj.Members.Add(new KeyValuePair<string, JsonNode>(step.Name, ContainerFor(steps[s + 1])));
                    index = obj.Members.Count - 1;
                }

                current = obj.Members[index].Value;
                continue;
            }

            if (current is not JsonArrayNode array || step.Kind == PathStepKind.Wildcard)
            {
                return root;
            }

            long at = ArrayIndex(step, array, out bool append);
            if (at < 0)
            {
                return root;
            }

            if (last)
            {
                if (append || at >= array.Items.Count)
                {
                    if (mutation == JsonMutation.Replace)
                    {
                        return root;
                    }

                    if (!append)
                    {
                        while (array.Items.Count < at)
                        {
                            array.Items.Add(new JsonLeafNode("null"));
                        }
                    }

                    array.Items.Add(value);
                    return root;
                }

                if (mutation != JsonMutation.Insert)
                {
                    array.Items[(int)at] = value;
                }

                return root;
            }

            if (at >= array.Items.Count)
            {
                if (mutation == JsonMutation.Replace)
                {
                    return root;
                }

                while (array.Items.Count <= at)
                {
                    array.Items.Add(new JsonLeafNode("null"));
                }

                array.Items[(int)at] = ContainerFor(steps[s + 1]);
            }

            current = array.Items[(int)at];
        }

        return root;
    }

    /// <summary>The array index a step names; <paramref name="append"/> marks `[#]`.</summary>
    /// <param name="step">The step.</param>
    /// <param name="array">The array.</param>
    /// <param name="append">Whether the write appends at the end.</param>
    /// <returns>The index, or -1 for a path that does not address the array.</returns>
    private static long ArrayIndex(PathStep step, JsonArrayNode array, out bool append)
    {
        append = false;
        switch (step.Kind)
        {
            case PathStepKind.Index:
                return step.Index;
            case PathStepKind.FromEnd:
                long fromEnd = array.Items.Count - step.Index;
                return fromEnd >= 0 ? fromEnd : -1;
            case PathStepKind.Count:
                append = true;
                return array.Items.Count;
            default:
                return -1;
        }
    }

    /// <summary>Sets a member on an object, replacing it in place or appending it.</summary>
    /// <param name="obj">The object.</param>
    /// <param name="index">The member index, or -1 to append.</param>
    /// <param name="name">The member name.</param>
    /// <param name="value">The value.</param>
    private static void ReplaceOrAdd(JsonObjectNode obj, int index, string name, JsonNode value)
    {
        if (index >= 0)
        {
            obj.Members[index] = new KeyValuePair<string, JsonNode>(name, value);
        }
        else
        {
            obj.Members.Add(new KeyValuePair<string, JsonNode>(name, value));
        }
    }

    /// <summary>The empty container a created intermediate position holds: an array before an index step, an object otherwise.</summary>
    /// <param name="next">The step that will address the container.</param>
    /// <returns>The new container.</returns>
    private static JsonNode ContainerFor(PathStep next) =>
        next.Kind == PathStepKind.Member ? new JsonObjectNode() : new JsonArrayNode();

    /// <summary><c>json_remove(doc, path, …)</c>: removes each path's element; a path that selects nothing leaves the document as it is.</summary>
    /// <param name="arguments">The document and the paths.</param>
    /// <returns>The document without those elements, or NULL for a NULL document.</returns>
    private static object? JsonRemove(IReadOnlyList<object?> arguments)
    {
        if (arguments.Count < 2)
        {
            throw new InvalidOperationException("wrong number of arguments to function json_remove()");
        }

        if (arguments[0] is null)
        {
            return null;
        }

        using var document = ParseDocument(arguments[0]);
        JsonNode root = NodeFromElement(document.RootElement);
        for (int i = 1; i < arguments.Count; i++)
        {
            if (arguments[i] is null)
            {
                return null;
            }

            RemoveAt(root, ParseWritePath(Text(arguments[i])));
        }

        return new JsonText(NodeText(root));
    }

    /// <summary>Removes the element a path selects, when its parent exists.</summary>
    /// <param name="root">The document root.</param>
    /// <param name="steps">The parsed path.</param>
    private static void RemoveAt(JsonNode root, List<PathStep> steps)
    {
        if (steps.Count == 0)
        {
            return;
        }

        JsonNode current = root;
        for (int s = 0; s < steps.Count; s++)
        {
            PathStep step = steps[s];
            bool last = s == steps.Count - 1;
            if (step.Kind == PathStepKind.Member)
            {
                if (current is not JsonObjectNode obj)
                {
                    return;
                }

                int index = obj.IndexOf(step.Name);
                if (index < 0)
                {
                    return;
                }

                if (last)
                {
                    obj.Members.RemoveAt(index);
                    return;
                }

                current = obj.Members[index].Value;
                continue;
            }

            if (current is not JsonArrayNode array)
            {
                return;
            }

            long at = ArrayIndex(step, array, out bool append);
            if (at < 0 || append || at >= array.Items.Count)
            {
                return;
            }

            if (last)
            {
                array.Items.RemoveAt((int)at);
                return;
            }

            current = array.Items[(int)at];
        }
    }

    /// <summary><c>json_patch(target, patch)</c>: RFC 7396 merge patch — objects merge, null removes, anything else replaces.</summary>
    /// <param name="arguments">The target and the patch.</param>
    /// <returns>The patched document as JSON text, or NULL for a NULL argument.</returns>
    private static object? JsonPatchFunction(IReadOnlyList<object?> arguments)
    {
        RequireCount("json_patch", arguments, 2);
        if (arguments[0] is null || arguments[1] is null)
        {
            return null;
        }

        using var targetDocument = ParseDocument(arguments[0]);
        using var patchDocument = ParseDocument(arguments[1]);
        JsonNode? merged = MergePatch(NodeFromElement(targetDocument.RootElement), NodeFromElement(patchDocument.RootElement));
        return new JsonText(merged is null ? "null" : NodeText(merged));
    }

    /// <summary>The RFC 7396 merge of a patch into a target; null means the member is removed (the patch was JSON null).</summary>
    /// <param name="target">The target node, or null when the target has no member there.</param>
    /// <param name="patch">The patch node.</param>
    /// <returns>The merged node, or null when the member is removed.</returns>
    private static JsonNode? MergePatch(JsonNode? target, JsonNode patch)
    {
        if (patch is not JsonObjectNode patchObject)
        {
            return patch is JsonLeafNode { Raw: "null" } ? null : patch;
        }

        var result = target as JsonObjectNode ?? new JsonObjectNode();
        foreach (var (key, value) in patchObject.Members)
        {
            int index = result.IndexOf(key);
            if (value is JsonLeafNode { Raw: "null" })
            {
                if (index >= 0)
                {
                    result.Members.RemoveAt(index);
                }

                continue;
            }

            JsonNode merged = MergePatch(index >= 0 ? result.Members[index].Value : null, value) ?? new JsonLeafNode("null");
            if (index >= 0)
            {
                result.Members[index] = new KeyValuePair<string, JsonNode>(key, merged);
            }
            else
            {
                result.Members.Add(new KeyValuePair<string, JsonNode>(key, merged));
            }
        }

        return result;
    }
}
