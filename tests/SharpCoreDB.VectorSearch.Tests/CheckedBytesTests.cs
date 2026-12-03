// <copyright file="CheckedBytesTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Cases ported from munarium-datastore bytes.rs.
// </copyright>

using SharpCoreDB.Serialization;
using Xunit;

namespace SharpCoreDB.VectorSearch.Tests;

/// <summary>
/// A declared length is an allocation instruction until it is bounded. These cases pin that the
/// checked readers refuse rather than wrap, which is what turns <c>u64::MAX</c> in a corrupt header
/// into an integrity error instead of a plausible small buffer holding the wrong bytes. The helper
/// lives in the core assembly so the vector and lexical packages share one implementation.
/// </summary>
public class CheckedBytesTests
{
    [Fact]
    public void SliceAt_OffsetPlusLengthOverflow_IsRefused()
    {
        var ex = Assert.Throws<InvalidBinaryRangeException>(
            () => CheckedBytes.SliceAt(new byte[4], 10, long.MaxValue, "probe"));

        Assert.Contains("overflows", ex.Message);
    }

    [Fact]
    public void SliceAt_ALengthNearInt64Max_IsRefusedRatherThanWrapping()
    {
        var ex = Assert.Throws<InvalidBinaryRangeException>(
            () => CheckedBytes.SliceAt(new byte[4], 0, long.MaxValue, "probe"));

        Assert.Contains("past the end", ex.Message);
    }

    [Fact]
    public void SliceAt_ANegativeLength_IsRefused()
    {
        var ex = Assert.Throws<InvalidBinaryRangeException>(
            () => CheckedBytes.SliceAt(new byte[4], 0, -1, "probe"));

        Assert.Contains("negative length", ex.Message);
    }

    [Fact]
    public void SliceAt_AnExactRange_IsAccepted()
    {
        byte[] data = [1, 2, 3, 4];

        Assert.Equal(2, CheckedBytes.SliceAt(data, 1, 2, "probe").Length);
    }

    [Fact]
    public void SliceAt_OneByteShort_IsRefused()
    {
        byte[] data = [1, 2, 3, 4];

        var ex = Assert.Throws<InvalidBinaryRangeException>(() => CheckedBytes.SliceAt(data, 2, 3, "probe"));

        Assert.Contains("past the end", ex.Message);
    }

    [Fact]
    public void LeI64At_ReadingPastTheEnd_IsRefused()
    {
        Assert.Throws<InvalidBinaryRangeException>(() => CheckedBytes.LeI64At(new byte[7], 0, "probe"));
    }

    [Fact]
    public void FloatsAt_ACountPastTheEnd_IsRefused()
    {
        Assert.Throws<InvalidBinaryRangeException>(() => CheckedBytes.FloatsAt(new byte[8], 0, 3, "probe"));
    }

    [Fact]
    public void CheckedSize_AMultiplicationThatOverflows_IsRefused()
    {
        var ex = Assert.Throws<InvalidBinaryRangeException>(
            () => CheckedBytes.CheckedSize(long.MaxValue, 4, "probe"));

        Assert.Contains("overflow", ex.Message);
    }

    [Fact]
    public void CheckedSize_ANegativeCount_IsRefused()
    {
        Assert.Throws<InvalidBinaryRangeException>(() => CheckedBytes.CheckedSize(-1, 4, "probe"));
    }

    [Fact]
    public void CheckedSize_APlainProduct_IsReturned()
    {
        Assert.Equal(48, CheckedBytes.CheckedSize(12, 4, "probe"));
    }
}
