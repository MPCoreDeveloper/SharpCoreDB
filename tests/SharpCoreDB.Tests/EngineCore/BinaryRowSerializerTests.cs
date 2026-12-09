// <copyright file="BinaryRowSerializerTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.EngineCore;

using System;
using System.Collections.Generic;
using SharpCoreDB.Core.Serialization;
using Xunit;

/// <summary>
/// Pins the row wire format (issue #630, the <c>Core/Serialization/**</c> part of the <c>engine-core</c> mutation
/// slice): every supported type has to survive a serialize/deserialize round-trip, because a mutant in the type markers
/// or the length prefixes would silently mis-read a row instead of failing.
/// </summary>
public sealed class BinaryRowSerializerTests
{
    [Fact]
    public void SerializeThenDeserialize_RoundTripsEverySupportedType()
    {
        var source = new Dictionary<string, object>
        {
            ["i"] = 42,
            ["l"] = 9_000_000_000L,
            ["d"] = 3.5,
            ["b"] = true,
            ["when"] = new DateTime(2026, 12, 9, 10, 30, 0, DateTimeKind.Utc),
            ["s"] = "héllo ✓",
            ["bytes"] = new byte[] { 1, 2, 3 },
        };

        var bytes = BinaryRowSerializer.Serialize(source);
        Assert.True(bytes.Length > 4, $"the serialized row is only {bytes.Length} bytes");

        var result = BinaryRowSerializer.Deserialize(bytes);

        Assert.Equal(source.Count, result.Count);
        Assert.Equal(42, result["i"]);
        Assert.Equal(9_000_000_000L, result["l"]);
        Assert.Equal(3.5, result["d"]);
        Assert.Equal(true, result["b"]);
        Assert.Equal(((DateTime)source["when"]).Ticks, ((DateTime)result["when"]).Ticks);
        Assert.Equal("héllo ✓", result["s"]);
        Assert.Equal(new byte[] { 1, 2, 3 }, (byte[])result["bytes"]);
    }

    [Fact]
    public void Serialize_ColumnNamesWithDotsAndSpaces_Survive()
    {
        var source = new Dictionary<string, object> { ["a.b c"] = "x" };

        var result = BinaryRowSerializer.Deserialize(BinaryRowSerializer.Serialize(source));

        Assert.Equal("x", result["a.b c"]);
    }

    [Fact]
    public void Serialize_AnEmptyRow_ProducesAnEmptyRoundTrip()
    {
        var bytes = BinaryRowSerializer.Serialize([]);

        Assert.Empty(BinaryRowSerializer.Deserialize(bytes));
    }

    [Fact]
    public void Deserialize_EmptyInput_ReturnsAnEmptyRow()
    {
        Assert.Empty(BinaryRowSerializer.Deserialize(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void Serialize_NullRow_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => BinaryRowSerializer.Serialize(null!));
    }
}
