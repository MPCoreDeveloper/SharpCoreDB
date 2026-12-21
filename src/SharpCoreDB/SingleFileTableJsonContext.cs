// <copyright file="SingleFileTableJsonContext.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// AOT-safe, source-generated JSON context for the single-file table row cache, which is a
/// polymorphic <c>List&lt;Dictionary&lt;string, object?&gt;&gt;</c>. Reflection-based
/// System.Text.Json serialization is disabled under Native AOT / trimming, so every runtime
/// value type that can appear in a row is declared here. The generated resolver is combined
/// with <see cref="PolymorphicObjectConverter"/> on the options used by SingleFileTable.
/// </summary>
[JsonSerializable(typeof(List<Dictionary<string, object?>>))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(char))]
[JsonSerializable(typeof(byte))]
[JsonSerializable(typeof(sbyte))]
[JsonSerializable(typeof(short))]
[JsonSerializable(typeof(ushort))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(TimeSpan))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(byte[]))]
[JsonSerializable(typeof(float[]))]
internal sealed partial class SingleFileTableJsonContext : JsonSerializerContext
{
}

/// <summary>
/// AOT-safe converter for polymorphic <c>object</c> values in the single-file row cache.
/// Serializes values through their runtime type via the source-generated context (the exact
/// same JSON output as the previous reflection serializer); deserializes to
/// <see cref="JsonElement"/>, which <c>SingleFileTable.FromSerializableRow</c> converts to
/// CLR types exactly as before.
/// </summary>
internal sealed class PolymorphicObjectConverter : JsonConverter<object?>
{
    public static readonly PolymorphicObjectConverter Instance = new();

    private PolymorphicObjectConverter()
    {
    }

    public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => JsonSerializer.Deserialize(ref reader, options.GetTypeInfo<JsonElement>());

    public override void Write(Utf8JsonWriter writer, object? value, JsonSerializerOptions options)
    {
        // FromSerializableRow maps JSON null to DBNull.Value, so rows loaded from disk hold DBNull; the old
        // ToSerializableRow cloned every cached row just to map DBNull back to null. Write it as null here
        // instead, so the cached rows serialize as-is (same JSON as before).
        if (value is null or DBNull)
        {
            writer.WriteNullValue();
            return;
        }

        // ULID is written as its canonical 26-character string; FromSerializableRow restores the Ulid type from
        // the column's declared DataType. This keeps the JSON row format readable and AOT-safe without adding
        // Ulid metadata to the source-generated context.
        if (value is Ulid ulid)
        {
            writer.WriteStringValue(ulid.Value);
            return;
        }

        // Resolve the runtime type's metadata from the caller's resolver rather than handing System.Text.Json a
        // Type, which is the reflection-only overload the AOT/trim analyzer flags (IL2026 / IL3050).
        JsonSerializer.Serialize(writer, value, options.GetTypeInfo(value.GetType()));
    }
}
