// <copyright file="SharpCoreDBJsonColumns.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Infrastructure;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Update;
using System.Text;
using System.Text.Json;

/// <summary>
/// Issue #1082: the write half of a structural type mapped to JSON (<c>ToJson()</c>). The provider's own save path
/// builds its INSERT/UPDATE statements straight from the entity's properties, which is where a JSON-mapped complex
/// type has to be written as the one document its column holds — EF Core's update pipeline does the same for the
/// providers that use it.
/// </summary>
internal static class SharpCoreDBJsonColumns
{
    /// <summary>
    /// The JSON document of one JSON-mapped complex property as the engine stores it, or <see langword="null"/> when
    /// the complex property itself is null (the column is then SQL NULL, which EF reads back as a null complex
    /// property).
    /// </summary>
    /// <param name="entry">The entry being saved.</param>
    /// <param name="complexProperty">The complex property mapped to the JSON column.</param>
    /// <returns>The document's text.</returns>
    internal static string? Serialize(IUpdateEntry entry, IReadOnlyComplexProperty complexProperty, bool original = false)
    {
        if (Value(entry, complexProperty, original) is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteObject(writer, entry, complexProperty.ComplexType, original);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>The entry's current or original value of a mapped property or complex property.</summary>
    /// <param name="entry">The entry being saved.</param>
    /// <param name="propertyBase">The property or complex property.</param>
    /// <param name="original">Whether the original (stored) value is wanted.</param>
    /// <returns>The value.</returns>
    private static object? Value(IUpdateEntry entry, IReadOnlyPropertyBase propertyBase, bool original) =>
        original
            ? entry.GetOriginalValue((IPropertyBase)propertyBase)
            : entry.GetCurrentValue((IPropertyBase)propertyBase);

    /// <summary>
    /// Writes one JSON object: every mapped property of the complex type under the JSON property name EF reads it
    /// back by (<c>GetJsonPropertyName()</c>), with the value's own <see cref="Microsoft.EntityFrameworkCore.Storage.Json.JsonValueReaderWriter"/>.
    /// Using EF's reader/writer keeps the document the materializer reads the row back with in the same format.
    /// </summary>
    /// <param name="writer">The writer of the document.</param>
    /// <param name="entry">The entry being saved.</param>
    /// <param name="jsonType">The complex type mapped to (part of) the document.</param>
    /// <param name="original">Whether the entry's original (stored) values are written.</param>
    private static void WriteObject(Utf8JsonWriter writer, IUpdateEntry entry, IReadOnlyTypeBase jsonType, bool original)
    {
        writer.WriteStartObject();

        foreach (var property in jsonType.GetProperties())
        {
            writer.WritePropertyName(property.GetJsonPropertyName() ?? property.Name);
            var value = Value(entry, property, original);
            if (property.GetJsonValueReaderWriter() is { } readerWriter)
            {
                readerWriter.ToJson(writer, value);
                continue;
            }

            // No reader/writer is attached to the property (the provider's own type mappings carry none), so the
            // value is written the way the default reader/writer of its type reads it.
            JsonSerializer.Serialize(writer, value, property.ClrType);
        }

        foreach (var complexProperty in jsonType.GetComplexProperties())
        {
            writer.WritePropertyName(complexProperty.ComplexType.GetJsonPropertyName() ?? complexProperty.Name);
            if (Value(entry, complexProperty, original) is null)
            {
                writer.WriteNullValue();
                continue;
            }

            WriteObject(writer, entry, complexProperty.ComplexType, original);
        }

        writer.WriteEndObject();
    }
}
