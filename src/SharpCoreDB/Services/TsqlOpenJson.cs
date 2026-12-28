// <copyright file="TsqlOpenJson.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

/// <summary>
/// SQL Server's <c>OPENJSON</c> row source under the T-SQL profile (issue #1029): the rows a JSON document answers as
/// a <c>FROM</c> source, in the default <c>key</c>, <c>value</c>, <c>type</c> schema or in the typed columns of a
/// <c>WITH ( … )</c> clause.
/// </summary>
/// <remarks>
/// <para>
/// The rows are those SQL Server answers (verified against a live SQL Server 2025 LocalDB run): the document's root —
/// or the value its optional path selects — must be an object or an array, one row per member or element, in document
/// order. The <c>type</c> column is SQL Server's code (0 null, 1 string, 2 number, 3 boolean, 4 array, 5 object), and
/// the <c>value</c> column is the value as text: a string's own text, a number's own lexeme (<c>1.50</c> stays
/// <c>1.50</c>), <c>true</c>/<c>false</c>, <c>NULL</c> for a JSON null, and the fragment as written for an array or an
/// object.
/// </para>
/// <para>
/// A <c>WITH</c> column reads its path (relative to the row's own value) in lax mode — an absent path is
/// <c>NULL</c> — and converts what it finds to the declared type. <c>AS JSON</c> answers an array or an object as its
/// JSON text and anything else as <c>NULL</c>, as SQL Server does.
/// </para>
/// </remarks>
internal static class TsqlOpenJson
{
    /// <summary>SQL Server's name of the row-producing JSON function.</summary>
    internal const string FunctionName = "OPENJSON";

    /// <summary>The three columns the default schema answers, in SQL Server's order.</summary>
    internal static readonly string[] DefaultColumns = ["key", "value", "type"];

    /// <summary>Whether <paramref name="name"/> is SQL Server's <c>OPENJSON</c>.</summary>
    /// <param name="name">The name a FROM source is called with.</param>
    /// <returns><see langword="true"/> for <c>OPENJSON</c> in any case.</returns>
    internal static bool IsTableFunction(string? name) =>
        name is not null && name.Equals(FunctionName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The rows of <c>OPENJSON(document[, path]) [WITH ( … )]</c> as SQL Server answers them: none for a NULL
    /// document or a path that selects nothing, SQL Server's malformed-JSON message for input that is not JSON, and
    /// only object and array targets (a scalar root document is that same error, while a path that selects a scalar
    /// answers no rows).
    /// </summary>
    /// <param name="document">The document argument: its text is the JSON.</param>
    /// <param name="path">The optional path argument, or <see langword="null"/> when the call has one argument.</param>
    /// <param name="columns">The <c>WITH</c> columns, or an empty list for the default schema.</param>
    /// <returns>The rows, each keyed by the source's column names in declaration order.</returns>
    internal static List<Dictionary<string, object>> Rows(
        object? document, object? path, IReadOnlyList<OpenJsonColumnNode> columns)
    {
        if (document is null or DBNull)
        {
            return [];
        }

        using var parsed = Parse(document);
        bool hasPath = path is not null and not DBNull;
        JsonElement? target = hasPath
            ? TsqlJsonFunctions.SelectLax(parsed.RootElement, JsonSqlFunctions.Text(path))
            : parsed.RootElement;
        if (target is not { } element)
        {
            return [];
        }

        if (element.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
        {
            // A path that selects a scalar answers no rows; a document that is a scalar is not JSON text SQL Server's
            // OPENJSON accepts at all.
            if (!hasPath)
            {
                throw new InvalidOperationException(TsqlJsonFunctions.MalformedJsonText);
            }

            return [];
        }

        var rows = new List<Dictionary<string, object>>();
        if (columns.Count > 0)
        {
            // With a WITH clause an object answers one row — its own members are what the columns' paths read —
            // while an array answers one row per element, as SQL Server does.
            if (element.ValueKind == JsonValueKind.Object)
            {
                rows.Add(WithRow(element, columns));
                return rows;
            }

            foreach (var item in element.EnumerateArray())
            {
                rows.Add(WithRow(item, columns));
            }

            return rows;
        }

        foreach (var (key, value) in Entries(element))
        {
            rows.Add(DefaultRow(key, value));
        }

        return rows;
    }

    /// <summary>
    /// The values a container answers rows for, in SQL Server's order: an array's elements with their indices as keys,
    /// or an object's members with their names.
    /// </summary>
    /// <param name="container">The array or object the rows are read from.</param>
    /// <returns>The <c>key</c> and value of every row.</returns>
    private static IEnumerable<(string Key, JsonElement Value)> Entries(JsonElement container)
    {
        if (container.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (var item in container.EnumerateArray())
            {
                yield return (index.ToString(CultureInfo.InvariantCulture), item);
                index++;
            }

            yield break;
        }

        foreach (var member in container.EnumerateObject())
        {
            yield return (member.Name, member.Value);
        }
    }

    /// <summary>One row of the default <c>key</c>, <c>value</c>, <c>type</c> schema.</summary>
    /// <param name="key">The member's name or the element's index.</param>
    /// <param name="value">The member's or element's value.</param>
    /// <returns>The row.</returns>
    private static Dictionary<string, object> DefaultRow(string key, JsonElement value) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["key"] = key,
            ["value"] = DefaultValue(value),
            ["type"] = DefaultType(value),
        };

    /// <summary>The <c>value</c> column of the default schema: the value as text, as SQL Server answers it.</summary>
    /// <param name="element">The value.</param>
    /// <returns>The text, or <see cref="DBNull.Value"/> for a JSON null.</returns>
    private static object DefaultValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null => DBNull.Value,
        JsonValueKind.String => element.GetString() ?? string.Empty,
        JsonValueKind.Number => element.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => element.GetRawText(),
    };

    /// <summary>The <c>type</c> column of the default schema: SQL Server's JSON type code.</summary>
    /// <param name="element">The value.</param>
    /// <returns>0 null, 1 string, 2 number, 3 boolean, 4 array, 5 object.</returns>
    private static int DefaultType(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null => 0,
        JsonValueKind.String => 1,
        JsonValueKind.Number => 2,
        JsonValueKind.True or JsonValueKind.False => 3,
        JsonValueKind.Array => 4,
        _ => 5,
    };

    /// <summary>One row of a <c>WITH</c> schema: every declared column read from this row's own value.</summary>
    /// <param name="row">The row's value (an object member's value or an array element).</param>
    /// <param name="columns">The declared columns.</param>
    /// <returns>The row, its columns in declaration order.</returns>
    private static Dictionary<string, object> WithRow(JsonElement row, IReadOnlyList<OpenJsonColumnNode> columns)
    {
        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            result[column.Name] = ColumnValue(row, column);
        }

        return result;
    }

    /// <summary>One declared column's value for one row.</summary>
    /// <param name="row">The row's value.</param>
    /// <param name="column">The column: its path, type and <c>AS JSON</c> flag.</param>
    /// <returns>The converted value, or <see cref="DBNull.Value"/> when the path selects nothing.</returns>
    private static object ColumnValue(JsonElement row, OpenJsonColumnNode column)
    {
        string path = column.Path ?? DefaultPath(column.Name);
        if (TsqlJsonFunctions.SelectLax(row, path) is not { } element)
        {
            return DBNull.Value;
        }

        if (column.AsJson)
        {
            // AS JSON answers the fragment as it was written; a scalar under AS JSON is NULL, as SQL Server answers it.
            return element.ValueKind is JsonValueKind.Array or JsonValueKind.Object
                ? element.GetRawText()
                : DBNull.Value;
        }

        return ConvertTo(element, column.TypeName);
    }

    /// <summary>The path a column without a path clause reads: its own name below the row's value.</summary>
    /// <param name="name">The column name.</param>
    /// <returns>The path text.</returns>
    private static string DefaultPath(string name)
    {
        bool plain = name.Length > 0 && !char.IsAsciiDigit(name[0]);
        foreach (char c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
            {
                plain = false;
                break;
            }
        }

        return plain
            ? "$." + name
            : "$.\"" + name.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>Converts a JSON value to a declared SQL Server type, as SQL Server converts it.</summary>
    /// <param name="element">The value the column's path selected.</param>
    /// <param name="typeName">The declared type, as written.</param>
    /// <returns>The converted value, or <see cref="DBNull.Value"/> when the value is not one of that type.</returns>
    /// <exception cref="InvalidOperationException">
    /// SQL Server's conversion failure, or a type OPENJSON cannot declare.
    /// </exception>
    private static object ConvertTo(JsonElement element, string typeName)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return DBNull.Value;
        }

        var (type, length, scale) = ReadType(typeName);
        switch (type)
        {
            case "int" or "integer" or "smallint" or "tinyint":
                return Integer(element, type, int.MinValue, int.MaxValue);
            case "bigint":
                return Integer(element, type, long.MinValue, long.MaxValue);
            case "bit":
                return Bit(element);
            case "float" or "real":
                return Real(element, type);
            case "decimal" or "numeric" or "money" or "smallmoney":
                return DecimalValue(element, type, scale);
            case "datetime2" or "datetime" or "smalldatetime" or "date" or "datetimeoffset" or "time":
                return element.ValueKind == JsonValueKind.String &&
                    DateTime.TryParse(
                        element.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? date
                    : DBNull.Value;
            case "uniqueidentifier":
                // The T-SQL profile keeps a uniqueidentifier as text, and SQL Server prints it upper case.
                return element.ValueKind == JsonValueKind.String && Guid.TryParse(element.GetString(), out var guid)
                    ? guid.ToString().ToUpperInvariant()
                    : throw ConversionFailed(element, type);
            case "nvarchar" or "varchar" or "nchar" or "char" or "text" or "ntext" or "sysname"
                or "binary" or "varbinary":
                return Text(element, length);
            default:
                throw new InvalidOperationException(
                    $"Type '{typeName}' is not a type OPENJSON can declare under the T-SQL profile.");
        }
    }

    /// <summary>
    /// The base name, length and scale of a declared type: <c>nvarchar(50)</c> is (nvarchar, 50, 0),
    /// <c>nvarchar(max)</c> is (nvarchar, -1, 0) and <c>decimal(10, 2)</c> is (decimal, 10, 2).
    /// </summary>
    /// <param name="typeName">The type as written.</param>
    /// <returns>Its parts.</returns>
    private static (string Type, int Length, int Scale) ReadType(string typeName)
    {
        var text = typeName.Trim();
        int open = text.IndexOf('(', StringComparison.Ordinal);
        if (open < 0)
        {
            return (text.ToLowerInvariant(), 0, 0);
        }

        string type = text[..open].Trim().ToLowerInvariant();
        string[] parts = text[(open + 1)..].TrimEnd(')', ' ').Split(',');
        int length = 0;
        int scale = 0;
        if (parts[0].Trim().Equals("max", StringComparison.OrdinalIgnoreCase))
        {
            length = -1;
        }
        else if (int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            length = parsed;
        }

        if (parts.Length > 1)
        {
            int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out scale);
        }

        return (type, length, scale);
    }

    /// <summary>A declared integer column's value: a JSON number, a numeric string or a boolean.</summary>
    /// <param name="element">The value.</param>
    /// <param name="type">The declared type's base name, for the error message.</param>
    /// <param name="minimum">The type's smallest value.</param>
    /// <param name="maximum">The type's largest value.</param>
    /// <returns>The integer, or <see cref="DBNull.Value"/> for a value of another shape.</returns>
    private static object Integer(JsonElement element, string type, long minimum, long maximum)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
            {
                string raw = element.GetRawText();
                long whole = long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed)
                    ? parsed
                    : (long)Math.Truncate(double.Parse(raw, CultureInfo.InvariantCulture));
                return Narrow(whole, minimum, maximum);
            }

            case JsonValueKind.String:
                return long.TryParse(
                    (element.GetString() ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out long text)
                    ? Narrow(text, minimum, maximum)
                    : throw ConversionFailed(element, type);
            case JsonValueKind.True:
                return 1;
            case JsonValueKind.False:
                return 0;
            default:
                return DBNull.Value;
        }
    }

    /// <summary>An integer narrowed to a declared integer type's range, or the overflow SQL Server reports.</summary>
    /// <param name="value">The value as parsed.</param>
    /// <param name="minimum">The type's smallest value.</param>
    /// <param name="maximum">The type's largest value.</param>
    /// <returns>
    /// The value as an <see cref="int"/> when the declared type's range fits one, otherwise a <see cref="long"/>.
    /// </returns>
    private static object Narrow(long value, long minimum, long maximum)
    {
        if (value < minimum || value > maximum)
        {
            throw new InvalidOperationException(
                $"The conversion of the value '{value.ToString(CultureInfo.InvariantCulture)}' overflowed a " +
                $"{(maximum <= int.MaxValue ? "int" : "bigint")} column.");
        }

        return maximum <= int.MaxValue ? (int)value : value;
    }

    /// <summary>
    /// A declared <c>bit</c> column's value: a boolean, a nonzero number, or a text SQL Server reads as one.
    /// </summary>
    /// <param name="element">The value.</param>
    /// <returns>1 or 0, or <see cref="DBNull.Value"/> for a value of another shape.</returns>
    private static object Bit(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                return 1;
            case JsonValueKind.False:
                return 0;
            case JsonValueKind.Number:
                return double.Parse(element.GetRawText(), CultureInfo.InvariantCulture) != 0 ? 1 : 0;
            case JsonValueKind.String:
            {
                string text = (element.GetString() ?? string.Empty).Trim();
                if (text.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    return 1;
                }

                if (text.Equals("false", StringComparison.OrdinalIgnoreCase))
                {
                    return 0;
                }

                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
                    ? (number != 0 ? 1 : 0)
                    : throw ConversionFailed(element, "bit");
            }

            default:
                return DBNull.Value;
        }
    }

    /// <summary>A declared <c>float</c> or <c>real</c> column's value.</summary>
    /// <param name="element">The value.</param>
    /// <param name="type">The declared type's base name, for the error message.</param>
    /// <returns>The double, or <see cref="DBNull.Value"/> for a value of another shape.</returns>
    private static object Real(JsonElement element, string type)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return double.Parse(element.GetRawText(), CultureInfo.InvariantCulture);
            case JsonValueKind.String:
                return double.TryParse(
                    (element.GetString() ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture,
                    out double parsed)
                    ? parsed
                    : throw ConversionFailed(element, type);
            case JsonValueKind.True:
                return 1d;
            case JsonValueKind.False:
                return 0d;
            default:
                return DBNull.Value;
        }
    }

    /// <summary>A declared <c>decimal(p, s)</c> column's value, at the declared scale.</summary>
    /// <param name="element">The value.</param>
    /// <param name="type">The declared type's base name, for the error message.</param>
    /// <param name="scale">The declared scale (<c>decimal(10, 2)</c> is 2).</param>
    /// <returns>The decimal, or <see cref="DBNull.Value"/> for a value of another shape.</returns>
    private static object DecimalValue(JsonElement element, string type, int scale)
    {
        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return (element.ValueKind == JsonValueKind.True ? 1m : 0m) + ZeroScale(scale);
        }

        if (element.ValueKind is not (JsonValueKind.Number or JsonValueKind.String))
        {
            return DBNull.Value;
        }

        string text = element.ValueKind == JsonValueKind.Number
            ? element.GetRawText()
            : (element.GetString() ?? string.Empty).Trim();
        if (!decimal.TryParse(
                text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture,
                out decimal parsed))
        {
            throw ConversionFailed(element, type);
        }

        // Adding a zero of the declared scale keeps the value and gives it that scale, so decimal(10, 2) answers
        // 12.50 for the document's 12.5, as SQL Server prints it.
        return Math.Round(parsed, scale) + ZeroScale(scale);
    }

    /// <summary>The zero a decimal of <paramref name="scale"/> fractional digits carries.</summary>
    /// <param name="scale">The fractional digits.</param>
    /// <returns>The zero, at that scale.</returns>
    private static decimal ZeroScale(int scale) =>
        scale <= 0 ? 0m : new decimal(0, 0, 0, false, (byte)Math.Min(scale, 28));

    /// <summary>
    /// A declared text column's value: the scalar as text, cut to the declared length as SQL Server cuts it (a
    /// longer string is truncated, not refused).
    /// </summary>
    /// <param name="element">The value.</param>
    /// <param name="length">The declared length, -1 for <c>(max)</c>, 0 when the clause gave none.</param>
    /// <returns>The text, or <see cref="DBNull.Value"/> for an array or an object.</returns>
    private static object Text(JsonElement element, int length)
    {
        string? text = element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };

        if (text is null)
        {
            return DBNull.Value;
        }

        return length > 0 && text.Length > length ? text[..length] : text;
    }

    /// <summary>SQL Server's message for a value it cannot convert to the declared type.</summary>
    /// <param name="element">The value.</param>
    /// <param name="type">The declared type.</param>
    /// <returns>The exception SQL Server raises for it.</returns>
    private static InvalidOperationException ConversionFailed(JsonElement element, string type)
    {
        string text = element.ValueKind == JsonValueKind.String
            ? element.GetString() ?? string.Empty
            : element.GetRawText();
        return new InvalidOperationException(
            $"Conversion failed when converting the nvarchar value '{text}' to data type {type}.");
    }

    /// <summary>Parses the document argument, raising SQL Server's malformed-JSON message.</summary>
    /// <param name="document">The argument.</param>
    /// <returns>The parsed document.</returns>
    /// <exception cref="InvalidOperationException">The text is not well-formed JSON.</exception>
    private static JsonDocument Parse(object document)
    {
        try
        {
            return JsonDocument.Parse(JsonSqlFunctions.Text(document));
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(TsqlJsonFunctions.MalformedJsonText);
        }
    }
}
