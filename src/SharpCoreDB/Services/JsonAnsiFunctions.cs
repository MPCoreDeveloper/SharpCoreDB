// <copyright file="JsonAnsiFunctions.cs" company="MPCoreDeveloper">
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
/// The ANSI SQL:2023 SQL/JSON spellings (issue #958, tier 3b of the SQL/JSON epic): <c>JSON_VALUE</c>,
/// <c>JSON_QUERY</c> and <c>JSON_EXISTS</c> with the standard's <c>RETURNING</c>, <c>WITH|WITHOUT [ARRAY] WRAPPER</c>,
/// <c>ON EMPTY</c> and <c>ON ERROR</c> clauses, and the two aggregate value functions <c>JSON_ARRAYAGG</c> and
/// <c>JSON_OBJECTAGG</c>.
/// </summary>
/// <remarks>
/// <para>
/// The clauses are read by the expression parsers (<see cref="EnhancedSqlParser"/> and
/// <see cref="SqlScalarExpression"/>), which hand them to this class as extra arguments after the document and the
/// path — see <see cref="ValueLayout"/>, <see cref="QueryLayout"/> and <see cref="ExistsLayout"/>. A call written
/// without any clause keeps the plain two-argument shape, so the T-SQL profile still answers its own
/// <c>JSON_VALUE</c>/<c>JSON_QUERY</c> (issues #1029 and #955).
/// </para>
/// <para>
/// The standard's defaults are the ones implemented here, not SQLite's lax behaviour: <c>NULL ON EMPTY</c> and
/// <c>NULL ON ERROR</c> for <c>JSON_VALUE</c> and <c>JSON_QUERY</c>, <c>FALSE ON ERROR</c> for <c>JSON_EXISTS</c> and
/// <c>EMPTY ON ERROR</c> for <c>JSON_TABLE</c> (<see cref="JsonAnsiTableFunctions"/>). Text that is not a JSON document
/// at all — the empty string, for one — is an <c>ON ERROR</c> case rather than SQLite's <c>malformed JSON</c>
/// exception.
/// </para>
/// </remarks>
internal static class JsonAnsiFunctions
{
    /// <summary>The ANSI value query function.</summary>
    internal const string ValueFunction = "JSON_VALUE";

    /// <summary>The ANSI structure query function.</summary>
    internal const string QueryFunction = "JSON_QUERY";

    /// <summary>The ANSI existence predicate function.</summary>
    internal const string ExistsFunction = "JSON_EXISTS";

    /// <summary>The ANSI array aggregate.</summary>
    internal const string ArrayAggregateFunction = "JSON_ARRAYAGG";

    /// <summary>The ANSI object aggregate.</summary>
    internal const string ObjectAggregateFunction = "JSON_OBJECTAGG";

    /// <summary>Document, path, <c>RETURNING</c>, <c>ON EMPTY</c> and its default, <c>ON ERROR</c> and its default.</summary>
    internal const int ValueLayout = 7;

    /// <summary>Document, path, <c>RETURNING</c>, wrapper, <c>ON EMPTY</c> and its default, <c>ON ERROR</c> and its default.</summary>
    internal const int QueryLayout = 8;

    /// <summary>Document, path and the <c>ON ERROR</c> word.</summary>
    internal const int ExistsLayout = 3;

    /// <summary>The <c>NULL</c> of an <c>ON EMPTY</c>/<c>ON ERROR</c> clause.</summary>
    internal const string ClauseNull = "NULL";

    /// <summary>The <c>ERROR</c> of an <c>ON EMPTY</c>/<c>ON ERROR</c> clause.</summary>
    internal const string ClauseError = "ERROR";

    /// <summary>The <c>DEFAULT &lt;expr&gt;</c> of an <c>ON EMPTY</c>/<c>ON ERROR</c> clause.</summary>
    internal const string ClauseDefault = "DEFAULT";

    /// <summary>The <c>EMPTY</c> of a <c>JSON_TABLE</c> <c>ON ERROR</c> clause.</summary>
    internal const string ClauseEmpty = "EMPTY";

    /// <summary>The <c>WITHOUT [ARRAY] WRAPPER</c> wrapper (the standard's default).</summary>
    internal const string WithoutWrapper = "WITHOUT";

    /// <summary>The <c>WITH [ARRAY] WRAPPER</c> wrapper.</summary>
    internal const string WithWrapper = "WITH";

    /// <summary>The <c>WITH CONDITIONAL [ARRAY] WRAPPER</c> wrapper.</summary>
    internal const string ConditionalWrapper = "WITH CONDITIONAL";

    /// <summary>The <c>TRUE</c> of a <c>JSON_EXISTS</c> <c>ON ERROR</c> clause.</summary>
    internal const string ClauseTrue = "TRUE";

    /// <summary>The <c>FALSE</c> of a <c>JSON_EXISTS</c> <c>ON ERROR</c> clause.</summary>
    internal const string ClauseFalse = "FALSE";

    /// <summary>The <c>UNKNOWN</c> of a <c>JSON_EXISTS</c> <c>ON ERROR</c> clause.</summary>
    internal const string ClauseUnknown = "UNKNOWN";

    /// <summary>
    /// The marker the parsers append as a call's last argument for an <c>ABSENT ON NULL</c> clause of
    /// <c>JSON_OBJECT</c>, <c>JSON_ARRAY</c>, <c>JSON_ARRAYAGG</c> or <c>JSON_OBJECTAGG</c>: no value a statement can
    /// spell is an instance of this type, so the writers tell the clause from a value the caller passed.
    /// </summary>
    internal sealed class AbsentOnNullClause
    {
        /// <summary>Keeps the marker a singleton — only <see cref="Marker"/> exists.</summary>
        private AbsentOnNullClause()
        {
        }

        /// <summary>Gets the one marker instance.</summary>
        internal static AbsentOnNullClause Marker { get; } = new();
    }

    /// <summary>Whether an evaluated argument is the <c>ABSENT ON NULL</c> clause marker rather than a value.</summary>
    /// <param name="value">The evaluated argument.</param>
    /// <returns><see langword="true"/> for the marker.</returns>
    internal static bool IsAbsentOnNullMarker(object? value) => value is AbsentOnNullClause;

    /// <summary>Whether <paramref name="upperName"/> is one of the three ANSI query spellings this class answers.</summary>
    /// <param name="upperName">The upper-case function name.</param>
    /// <returns><see langword="true"/> for <c>JSON_VALUE</c>, <c>JSON_QUERY</c> and <c>JSON_EXISTS</c>.</returns>
    internal static bool IsAnsiFunction(string upperName) =>
        upperName is ValueFunction or QueryFunction or ExistsFunction;

    /// <summary>Evaluates one of the three ANSI query functions.</summary>
    /// <param name="upperName">The upper-case function name.</param>
    /// <param name="arguments">The evaluated arguments, in the layout documented on this class.</param>
    /// <returns>The function result (<see langword="null"/> is SQL NULL).</returns>
    internal static object? Evaluate(string upperName, IReadOnlyList<object?> arguments) => upperName switch
    {
        ValueFunction => EvaluateValue(arguments),
        QueryFunction => EvaluateQuery(arguments),
        ExistsFunction => EvaluateExists(arguments),
        _ => throw new ArgumentOutOfRangeException(nameof(upperName), upperName, "not an ANSI SQL/JSON function"),
    };

    /// <summary>How an <c>ON EMPTY</c> or <c>ON ERROR</c> clause answers.</summary>
    private enum OnClause
    {
        /// <summary>The SQL null value.</summary>
        Null,

        /// <summary>An error, raised as the statement's failure.</summary>
        Error,

        /// <summary>The value of the clause's <c>DEFAULT &lt;expr&gt;</c>.</summary>
        Default,
    }

    /// <summary>The <c>RETURNING</c> data type an ANSI JSON query converts its item to.</summary>
    private enum ReturningKind
    {
        /// <summary>No <c>RETURNING</c> clause: the item's natural SQL value.</summary>
        Natural,

        /// <summary>A character type: the item's text.</summary>
        Text,

        /// <summary>An integer type.</summary>
        Integer,

        /// <summary>A numeric type with a fraction.</summary>
        Real,

        /// <summary>A boolean type.</summary>
        Boolean,

        /// <summary>JSON: the item's JSON text.</summary>
        Json,
    }

    /// <summary>
    /// <c>JSON_VALUE(doc, path [RETURNING type] [{ERROR|NULL|DEFAULT e} ON EMPTY] [{ERROR|NULL|DEFAULT e} ON ERROR])</c>:
    /// the single JSON scalar the path selects, converted to the <c>RETURNING</c> data type.
    /// </summary>
    /// <param name="arguments">The arguments in the <see cref="ValueLayout"/>, or the plain document and path.</param>
    /// <returns>The scalar value, or what the <c>ON EMPTY</c>/<c>ON ERROR</c> clause answers.</returns>
    private static object? EvaluateValue(IReadOnlyList<object?> arguments)
    {
        bool slotted = arguments.Count == ValueLayout;
        if (!slotted && arguments.Count != 2)
        {
            throw new InvalidOperationException("wrong number of arguments to function json_value()");
        }

        string returning = slotted ? JsonSqlFunctions.Text(arguments[2]) : string.Empty;
        OnClause onEmpty = slotted ? ParseOnClause(arguments[3]) : OnClause.Null;
        object? onEmptyDefault = slotted ? arguments[4] : null;
        OnClause onError = slotted ? ParseOnClause(arguments[5]) : OnClause.Null;
        object? onErrorDefault = slotted ? arguments[6] : null;
        string path = NormalizePath(JsonSqlFunctions.Text(arguments[1]));

        if (arguments[0] is null or DBNull || arguments[1] is null or DBNull)
        {
            // A NULL document or path selects nothing: the ON EMPTY clause answers, whose default is NULL.
            return ResolveEmpty("json_value", onEmpty, onEmptyDefault, path);
        }

        try
        {
            using var document = ParseDocument(arguments[0]);
            var matches = Select(document.RootElement, path);
            if (matches.Count == 0)
            {
                return ResolveEmpty("json_value", onEmpty, onEmptyDefault, path);
            }

            if (matches.Count > 1)
            {
                throw new JsonAnsiError($"more than one item is selected at '{path}'");
            }

            return ConvertScalar(matches[0].Element, returning, "json_value", path);
        }
        catch (JsonAnsiError error)
        {
            return ResolveError("json_value", onError, onErrorDefault, path, error.Message);
        }
    }

    /// <summary>
    /// <c>JSON_QUERY(doc, path [RETURNING type] [WITH|WITHOUT [ARRAY] WRAPPER] [ON EMPTY] [ON ERROR])</c>: the JSON
    /// object or array the path selects, as JSON text.
    /// </summary>
    /// <param name="arguments">The arguments in the <see cref="QueryLayout"/>, or the plain document and path.</param>
    /// <returns>The item's JSON text, or what the <c>ON EMPTY</c>/<c>ON ERROR</c> clause answers.</returns>
    private static object? EvaluateQuery(IReadOnlyList<object?> arguments)
    {
        bool slotted = arguments.Count == QueryLayout;
        if (!slotted && arguments.Count != 2)
        {
            throw new InvalidOperationException("wrong number of arguments to function json_query()");
        }

        string returning = slotted ? JsonSqlFunctions.Text(arguments[2]) : string.Empty;
        string wrapper = slotted ? JsonSqlFunctions.Text(arguments[3]).Trim().ToUpperInvariant() : WithoutWrapper;
        OnClause onEmpty = slotted ? ParseOnClause(arguments[4]) : OnClause.Null;
        object? onEmptyDefault = slotted ? arguments[5] : null;
        OnClause onError = slotted ? ParseOnClause(arguments[6]) : OnClause.Null;
        object? onErrorDefault = slotted ? arguments[7] : null;
        string path = NormalizePath(JsonSqlFunctions.Text(arguments[1]));

        if (arguments[0] is null or DBNull || arguments[1] is null or DBNull)
        {
            return ResolveEmpty("json_query", onEmpty, onEmptyDefault, path);
        }

        try
        {
            // JSON_QUERY's result is JSON text, so a RETURNING type must be a character type or JSON itself.
            ValidateQueryReturning(returning);
            using var document = ParseDocument(arguments[0]);
            var matches = Select(document.RootElement, path);
            if (matches.Count == 0)
            {
                return ResolveEmpty("json_query", onEmpty, onEmptyDefault, path);
            }

            switch (wrapper)
            {
                case WithWrapper:
                    return Wrap(matches);
                case ConditionalWrapper:
                    return matches.Count == 1 && IsContainer(matches[0].Element)
                        ? JsonSqlFunctions.SerializeElement(matches[0].Element)
                        : Wrap(matches);
                default:
                    if (matches.Count == 1 && IsContainer(matches[0].Element))
                    {
                        return JsonSqlFunctions.SerializeElement(matches[0].Element);
                    }

                    throw new JsonAnsiError(matches.Count == 1
                        ? $"the item at '{path}' is not a JSON object or array"
                        : $"more than one item is selected at '{path}'");
            }
        }
        catch (JsonAnsiError error)
        {
            return ResolveError("json_query", onError, onErrorDefault, path, error.Message);
        }
    }

    /// <summary>
    /// <c>JSON_EXISTS(doc, path [{TRUE|FALSE|UNKNOWN|ERROR} ON ERROR])</c>: whether the path selects an item.
    /// </summary>
    /// <param name="arguments">The arguments in the <see cref="ExistsLayout"/>, or the plain document and path.</param>
    /// <returns>1 when the path selects an item, 0 when not, or what the <c>ON ERROR</c> clause answers.</returns>
    private static object? EvaluateExists(IReadOnlyList<object?> arguments)
    {
        bool slotted = arguments.Count == ExistsLayout;
        if (!slotted && arguments.Count != 2)
        {
            throw new InvalidOperationException("wrong number of arguments to function json_exists()");
        }

        string onError = slotted ? JsonSqlFunctions.Text(arguments[2]).Trim().ToUpperInvariant() : ClauseFalse;
        string path = NormalizePath(JsonSqlFunctions.Text(arguments[1]));
        if (arguments[0] is null or DBNull || arguments[1] is null or DBNull)
        {
            return 0L;
        }

        try
        {
            using var document = ParseDocument(arguments[0]);
            return Select(document.RootElement, path).Count > 0 ? 1L : 0L;
        }
        catch (JsonAnsiError error)
        {
            return onError switch
            {
                ClauseTrue => 1L,
                ClauseUnknown => null,
                ClauseError => throw new InvalidOperationException($"json_exists(): {error.Message} (ON ERROR ERROR)"),
                _ => 0L,
            };
        }
    }

    /// <summary>
    /// <c>JSON_ARRAYAGG(v [ORDER BY ...] [NULL|ABSENT ON NULL])</c>: the group's values as a JSON array in row order.
    /// <c>NULL ON NULL</c> (the standard's default) emits JSON <c>null</c> for a NULL value; <c>ABSENT ON NULL</c>
    /// drops it. An empty group, and a group whose values are all NULL under <c>ABSENT ON NULL</c>, is <c>[]</c>.
    /// </summary>
    /// <param name="values">The group's values, already ordered.</param>
    /// <param name="absentOnNull">Whether the call carried <c>ABSENT ON NULL</c>.</param>
    /// <returns>The JSON array text.</returns>
    internal static string ArrayAggregate(IEnumerable<object?> values, bool absentOnNull)
    {
        var builder = new StringBuilder("[");
        bool first = true;
        foreach (object? value in values)
        {
            if (absentOnNull && value is null or DBNull)
            {
                continue;
            }

            if (!first)
            {
                builder.Append(',');
            }

            first = false;
            builder.Append(JsonSqlFunctions.JsonAggregateElement(value));
        }

        return builder.Append(']').ToString();
    }

    /// <summary>
    /// <c>JSON_OBJECTAGG(k VALUE v [NULL|ABSENT ON NULL])</c>: the group's key/value pairs as a JSON object in row
    /// order.
    /// </summary>
    /// <param name="pairs">The group's pairs, already ordered.</param>
    /// <param name="absentOnNull">Whether the call carried <c>ABSENT ON NULL</c>.</param>
    /// <returns>The JSON object text.</returns>
    /// <exception cref="InvalidOperationException">A key is NULL — SQL:2023 raises an exception for it.</exception>
    /// <remarks>
    /// A NULL key is an exception whatever the null clause says, as SQL:2023 requires; <c>ABSENT ON NULL</c> drops a
    /// pair whose value is NULL before the key is checked. A duplicated key keeps the last value at the position of
    /// the first appearance — the engine's ordered-object policy, pinned by <c>SqlJsonAnsiTests</c>.
    /// </remarks>
    internal static string ObjectAggregate(IEnumerable<(object? Key, object? Value)> pairs, bool absentOnNull)
    {
        var members = new List<(string Key, string Json)>();
        foreach (var (key, value) in pairs)
        {
            if (absentOnNull && value is null or DBNull)
            {
                continue;
            }

            if (key is null or DBNull)
            {
                throw new InvalidOperationException("json_objectagg(): the JSON object key must not be NULL");
            }

            string name = key is JsonSqlFunctions.JsonText keyJson ? keyJson.Text : JsonSqlFunctions.Text(key);
            string element = JsonSqlFunctions.JsonAggregateElement(value);
            int existing = members.FindIndex(member => string.Equals(member.Key, name, StringComparison.Ordinal));
            if (existing >= 0)
            {
                members[existing] = (name, element);
            }
            else
            {
                members.Add((name, element));
            }
        }

        return "{" + string.Join(",", members.Select(static member => JsonSqlFunctions.Quote(member.Key) + ":" + member.Json)) + "}";
    }

    /// <summary>
    /// Converts one selected JSON item the way <c>JSON_VALUE</c> does: a JSON scalar only, converted to the
    /// <c>RETURNING</c> data type (a JSON null is the SQL null value).
    /// </summary>
    /// <param name="element">The selected item.</param>
    /// <param name="returning">The <c>RETURNING</c> type as written, or the empty string for none.</param>
    /// <param name="function">The function name, for the message.</param>
    /// <param name="path">The path, for the message.</param>
    /// <returns>The value, or <see langword="null"/> for a JSON null.</returns>
    /// <exception cref="JsonAnsiError">The item is not a scalar, or cannot be converted to the data type.</exception>
    internal static object? ConvertScalar(JsonElement element, string returning, string function, string path)
    {
        if (IsContainer(element))
        {
            throw new JsonAnsiError($"the item at '{path}' is not a JSON scalar value");
        }

        return CastScalar(element, ReturningOf(returning, function), function, path);
    }

    /// <summary>Whether a JSON item is a JSON object or array (a non-scalar).</summary>
    /// <param name="element">The item.</param>
    /// <returns><see langword="true"/> for an array or an object.</returns>
    internal static bool IsContainer(JsonElement element) =>
        element.ValueKind is JsonValueKind.Array or JsonValueKind.Object;

    /// <summary>
    /// Reads a JSON document for an ANSI query: text that is not JSON is a <see cref="JsonAnsiError"/>, so the
    /// statement's <c>ON ERROR</c> clause answers instead of SQLite's <c>malformed JSON</c> exception.
    /// </summary>
    /// <param name="value">The document argument.</param>
    /// <returns>The parsed document.</returns>
    /// <exception cref="JsonAnsiError">The text is not well-formed JSON.</exception>
    internal static JsonDocument ParseDocument(object? value)
    {
        try
        {
            return JsonDocument.Parse(JsonSqlFunctions.Text(value));
        }
        catch (JsonException)
        {
            throw new JsonAnsiError(JsonSqlFunctions.MalformedJson);
        }
    }

    /// <summary>
    /// Selects the items a SQL/JSON path names, with the standard's leading path mode (<c>lax</c>/<c>strict</c>)
    /// accepted by <see cref="NormalizePath"/>: the evaluator is lax, and a path it cannot read is a
    /// <see cref="JsonAnsiError"/>.
    /// </summary>
    /// <param name="root">The document root.</param>
    /// <param name="path">The normalized path.</param>
    /// <returns>The selected items, in document order.</returns>
    /// <exception cref="JsonAnsiError">The path is not a JSON path.</exception>
    internal static List<JsonSqlFunctions.JsonSelection> Select(JsonElement root, string path)
    {
        try
        {
            return JsonSqlFunctions.Select(root, path);
        }
        catch (InvalidOperationException error)
        {
            throw new JsonAnsiError(error.Message);
        }
    }

    /// <summary>
    /// Normalizes a SQL/JSON path: trimmed, with the standard's leading <c>lax</c>/<c>strict</c> mode word removed —
    /// this evaluator is lax throughout.
    /// </summary>
    /// <param name="path">The path as written.</param>
    /// <returns>The path the evaluator reads.</returns>
    internal static string NormalizePath(string path)
    {
        string trimmed = path.Trim();
        foreach (string mode in LaxStrictModes)
        {
            if (trimmed.Length > mode.Length && trimmed.StartsWith(mode, StringComparison.OrdinalIgnoreCase) &&
                char.IsWhiteSpace(trimmed[mode.Length]))
            {
                return trimmed[(mode.Length + 1)..].Trim();
            }
        }

        return trimmed;
    }

    /// <summary>The two SQL/JSON path mode words a path may start with.</summary>
    private static readonly string[] LaxStrictModes = ["strict", "lax"];

    /// <summary>The <c>ON EMPTY</c> answer for a query that selected nothing.</summary>
    /// <param name="function">The function name, for the message.</param>
    /// <param name="clause">The clause.</param>
    /// <param name="defaultValue">The evaluated <c>DEFAULT</c> expression.</param>
    /// <param name="path">The path, for the message.</param>
    /// <returns>The value to answer.</returns>
    private static object? ResolveEmpty(string function, OnClause clause, object? defaultValue, string path) => clause switch
    {
        OnClause.Error => throw new InvalidOperationException($"{function}(): no item is selected at '{path}' (ON EMPTY ERROR)"),
        OnClause.Default => Normalize(defaultValue),
        _ => null,
    };

    /// <summary>The <c>ON ERROR</c> answer for a query that could not produce a value.</summary>
    /// <param name="function">The function name, for the message.</param>
    /// <param name="clause">The clause.</param>
    /// <param name="defaultValue">The evaluated <c>DEFAULT</c> expression.</param>
    /// <param name="path">The path, for the message.</param>
    /// <param name="reason">What went wrong.</param>
    /// <returns>The value to answer.</returns>
    private static object? ResolveError(
        string function, OnClause clause, object? defaultValue, string path, string reason) => clause switch
    {
        OnClause.Error => throw new InvalidOperationException($"{function}(): {reason} (ON ERROR ERROR)"),
        OnClause.Default => Normalize(defaultValue),
        _ => null,
    };

    /// <summary>A stored NULL is <see cref="DBNull"/>: the clause's default answers SQL NULL either way.</summary>
    /// <param name="value">The evaluated default.</param>
    /// <returns>The value, or <see langword="null"/>.</returns>
    private static object? Normalize(object? value) => value is DBNull ? null : value;

    /// <summary>Reads an <c>ON EMPTY</c>/<c>ON ERROR</c> clause word the parsers passed as a literal.</summary>
    /// <param name="value">The argument.</param>
    /// <returns>The clause.</returns>
    private static OnClause ParseOnClause(object? value) =>
        JsonSqlFunctions.Text(value).Trim().ToUpperInvariant() switch
        {
            ClauseError => OnClause.Error,
            ClauseDefault => OnClause.Default,
            _ => OnClause.Null,
        };

    /// <summary>Wraps the selected items in a JSON array, one item per element.</summary>
    /// <param name="matches">The selected items.</param>
    /// <returns>The array's JSON text.</returns>
    private static string Wrap(List<JsonSqlFunctions.JsonSelection> matches) =>
        "[" + string.Join(",", matches.Select(static match => JsonSqlFunctions.SerializeElement(match.Element))) + "]";

    /// <summary>Converts a JSON scalar to the SQL value of a <c>RETURNING</c> data type.</summary>
    /// <param name="element">The JSON scalar.</param>
    /// <param name="kind">The conversion.</param>
    /// <param name="function">The function name, for the message.</param>
    /// <param name="path">The path, for the message.</param>
    /// <returns>The converted value, or <see langword="null"/> for a JSON null.</returns>
    /// <exception cref="JsonAnsiError">The scalar cannot be converted to the data type.</exception>
    private static object? CastScalar(JsonElement element, ReturningKind kind, string function, string path)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            // A JSON null is the SQL null value, whatever the RETURNING data type is.
            return null;
        }

        switch (kind)
        {
            case ReturningKind.Json:
                return JsonSqlFunctions.SerializeElement(element);
            case ReturningKind.Text:
                // A string keeps its text; a number keeps the lexeme it was written with.
                return element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText();
            case ReturningKind.Integer:
                return ToInteger(element, function, path);
            case ReturningKind.Real:
                return ToReal(element, function, path);
            case ReturningKind.Boolean:
                return ToBoolean(element, function, path);
            default:
                return element.ValueKind switch
                {
                    JsonValueKind.String => element.GetString(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Number => JsonSqlFunctions.IsIntegerLexeme(element.GetRawText())
                        ? long.Parse(element.GetRawText(), CultureInfo.InvariantCulture)
                        : double.Parse(element.GetRawText(), CultureInfo.InvariantCulture),
                    _ => throw new JsonAnsiError($"the item at '{path}' is not a JSON scalar value"),
                };
        }
    }

    /// <summary>Converts a scalar to an integer: a fraction is truncated toward zero, a numeric text is parsed.</summary>
    /// <param name="element">The scalar.</param>
    /// <param name="function">The function name, for the message.</param>
    /// <param name="path">The path, for the message.</param>
    /// <returns>The integer as a <see cref="long"/>.</returns>
    /// <exception cref="JsonAnsiError">The scalar is not a number, a boolean or a numeric text.</exception>
    private static object ToInteger(JsonElement element, string function, string path) => element.ValueKind switch
    {
        JsonValueKind.Number when JsonSqlFunctions.IsIntegerLexeme(element.GetRawText()) =>
            long.Parse(element.GetRawText(), CultureInfo.InvariantCulture),
        JsonValueKind.Number => (long)Math.Truncate(element.GetDouble()),
        JsonValueKind.True => 1L,
        JsonValueKind.False => 0L,
        JsonValueKind.String when long.TryParse(
            element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) => parsed,
        JsonValueKind.String when double.TryParse(
            element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) =>
            (long)Math.Truncate(number),
        _ => throw new JsonAnsiError($"the item at '{path}' cannot be converted to an integer by {function}()"),
    };

    /// <summary>Converts a scalar to a real: a number its value, a numeric text parsed, a boolean 1 or 0.</summary>
    /// <param name="element">The scalar.</param>
    /// <param name="function">The function name, for the message.</param>
    /// <param name="path">The path, for the message.</param>
    /// <returns>The value as a <see cref="double"/>.</returns>
    /// <exception cref="JsonAnsiError">The scalar is not a number, a boolean or a numeric text.</exception>
    private static object ToReal(JsonElement element, string function, string path) => element.ValueKind switch
    {
        JsonValueKind.Number => element.GetDouble(),
        JsonValueKind.True => 1.0,
        JsonValueKind.False => 0.0,
        JsonValueKind.String when double.TryParse(
            element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
        _ => throw new JsonAnsiError($"the item at '{path}' cannot be converted to a number by {function}()"),
    };

    /// <summary>Converts a scalar to a boolean: JSON true/false, a number (0 is false) or a boolean text.</summary>
    /// <param name="element">The scalar.</param>
    /// <param name="function">The function name, for the message.</param>
    /// <param name="path">The path, for the message.</param>
    /// <returns>The value as a <see cref="bool"/>.</returns>
    /// <exception cref="JsonAnsiError">The scalar is not a boolean, a number or a boolean text.</exception>
    private static object ToBoolean(JsonElement element, string function, string path)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Number:
                return element.GetDouble() != 0;
            case JsonValueKind.String:
                string text = (element.GetString() ?? string.Empty).Trim();
                if (text.Equals("true", StringComparison.OrdinalIgnoreCase) || text == "1")
                {
                    return true;
                }

                if (text.Equals("false", StringComparison.OrdinalIgnoreCase) || text == "0")
                {
                    return false;
                }

                break;
        }

        throw new JsonAnsiError($"the item at '{path}' cannot be converted to a boolean by {function}()");
    }

    /// <summary>Reads a <c>RETURNING</c> data type into the conversion it asks for.</summary>
    /// <param name="returning">The type as written, or the empty string for none.</param>
    /// <param name="function">The function name, for the message.</param>
    /// <returns>The conversion.</returns>
    /// <exception cref="JsonAnsiError">The data type is not one this evaluator converts to.</exception>
    private static ReturningKind ReturningOf(string returning, string function)
    {
        string type = returning.Trim();
        if (type.Length == 0)
        {
            return ReturningKind.Natural;
        }

        // A type may carry a length or a precision (`VARCHAR(20)`, `DECIMAL(10, 2)`): its first word names the type.
        string head = type.Split(['(', ' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries)[0].ToUpperInvariant();
        return head switch
        {
            "CHAR" or "CHARACTER" or "VARCHAR" or "VARCHAR2" or "NVARCHAR" or "NCHAR" or "TEXT" or "CLOB" or "STRING" =>
                ReturningKind.Text,
            "INT" or "INTEGER" or "SMALLINT" or "BIGINT" or "TINYINT" or "INT2" or "INT4" or "INT8" or "LONG" =>
                ReturningKind.Integer,
            "DECIMAL" or "DEC" or "NUMERIC" or "NUMBER" or "REAL" or "DOUBLE" or "FLOAT" or "FLOAT4" or "FLOAT8" =>
                ReturningKind.Real,
            "BOOL" or "BOOLEAN" => ReturningKind.Boolean,
            "JSON" or "JSONB" => ReturningKind.Json,
            _ => throw new JsonAnsiError($"the RETURNING data type '{type}' is not one {function}() converts to"),
        };
    }

    /// <summary>Refuses a <c>JSON_QUERY</c> <c>RETURNING</c> data type that cannot hold JSON text.</summary>
    /// <param name="returning">The type as written, or the empty string for none.</param>
    /// <exception cref="JsonAnsiError">The data type cannot hold JSON text.</exception>
    private static void ValidateQueryReturning(string returning)
    {
        if (returning.Trim().Length == 0)
        {
            return;
        }

        if (ReturningOf(returning, "json_query") is not (ReturningKind.Text or ReturningKind.Json))
        {
            throw new JsonAnsiError($"json_query() answers JSON text, which the RETURNING data type '{returning}' cannot hold");
        }
    }

    /// <summary>
    /// The words that end a <c>RETURNING</c> data type and open a SQL/JSON clause (issue #958): the keywords the
    /// clause readers of both expression parsers stop at.
    /// </summary>
    private static readonly string[] ClauseKeywords =
        ["ON", "NULL", "ERROR", "DEFAULT", "WITH", "WITHOUT", "EMPTY", "ABSENT", "RETURNING"];

    /// <summary>
    /// Whether one of the SQL/JSON clause keywords starts at <paramref name="at"/> in <paramref name="text"/>: the end
    /// of a <c>RETURNING</c> data type (<c>INT</c>, <c>DOUBLE PRECISION</c>, <c>VARCHAR(20)</c>) and of the clauses the
    /// parsers read.
    /// </summary>
    /// <param name="text">The statement.</param>
    /// <param name="at">The position to test.</param>
    /// <returns><see langword="true"/> when a clause keyword starts there.</returns>
    internal static bool StartsClauseKeyword(string text, int at)
    {
        if (at < 0 || at >= text.Length || !char.IsLetter(text[at]) ||
            (at > 0 && (char.IsLetterOrDigit(text[at - 1]) || text[at - 1] == '_')))
        {
            return false;
        }

        foreach (string keyword in ClauseKeywords)
        {
            if (at + keyword.Length <= text.Length &&
                text.AsSpan(at, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase) &&
                (at + keyword.Length == text.Length || !char.IsLetterOrDigit(text[at + keyword.Length])))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A JSON value the function could not produce: the statement's <c>ON ERROR</c> clause answers it.</summary>
    /// <param name="message">What went wrong.</param>
    internal sealed class JsonAnsiError(string message) : Exception(message)
    {
    }
}
