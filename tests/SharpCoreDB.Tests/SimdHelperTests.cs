// <copyright file="SimdHelperTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Linq;
using System.Text;
using SharpCoreDB.Services;
using Xunit;

/// <summary>
/// Pins the public <see cref="SimdHelper"/> surface: every operation is asserted on a small span (the scalar
/// path) and on a span longer than a 512-bit vector (the vectorised path plus its scalar tail), because the
/// hardware-dependent branch must give the same answer as the fallback. The deserializers are fed the exact
/// wire layout the storage layer writes: a 1-byte null/present flag followed by the value.
/// </summary>
public sealed class SimdHelperTests
{
    [Fact]
    public void AddInt32_ScalarAndVectorPaths_AddElementwise()
    {
        int[] left = [1, 2, 3];
        int[] right = [10, 20, 30];
        int[] small = new int[3];
        SimdHelper.AddInt32(left, right, small);
        Assert.Equal([11, 22, 33], small);

        int[] bigLeft = [.. Enumerable.Range(0, 100)];
        int[] bigRight = [.. Enumerable.Repeat(2, 100)];
        int[] big = new int[100];
        SimdHelper.AddInt32(bigLeft, bigRight, big);
        Assert.Equal(bigLeft.Zip(bigRight, (a, b) => a + b), big);
    }

    [Fact]
    public void AddInt32_LengthMismatch_Throws()
    {
        Assert.Throws<ArgumentException>(() => SimdHelper.AddInt32(new int[2], new int[3], new int[2]));
        Assert.Throws<ArgumentException>(() => SimdHelper.AddInt32(new int[2], new int[2], new int[3]));
        SimdHelper.AddInt32([], [], []);
    }

    [Fact]
    public void MultiplyDouble_ScalarAndVectorPaths_MultiplyElementwise()
    {
        double[] left = [1.5, 2.0];
        double[] right = [2.0, 3.0];
        double[] small = new double[2];
        SimdHelper.MultiplyDouble(left, right, small);
        Assert.Equal([3.0, 6.0], small);

        double[] bigLeft = [.. Enumerable.Range(1, 40).Select(i => (double)i)];
        double[] bigRight = [.. Enumerable.Repeat(0.5, 40)];
        double[] big = new double[40];
        SimdHelper.MultiplyDouble(bigLeft, bigRight, big);
        Assert.Equal(bigLeft.Select(v => v * 0.5), big);
        Assert.Throws<ArgumentException>(() => SimdHelper.MultiplyDouble(new double[2], new double[3], new double[2]));
    }

    [Theory]
    [InlineData(new[] { 5 }, 5)]
    [InlineData(new[] { 3, -7, 9 }, -7)]
    [InlineData(new[] { -1, -2, -3, -4, -5, -6, -7, -8, -9, -10, -11, -12, -13 }, -13)]
    public void MinInt32_ReturnsTheSmallestValue(int[] values, int expected) =>
        Assert.Equal(expected, SimdHelper.MinInt32(values));

    [Fact]
    public void MinInt32_Empty_Throws() =>
        Assert.Throws<ArgumentException>(() => SimdHelper.MinInt32([]));

    [Fact]
    public void CountNonZero_CountsAcrossTheVectorBoundary()
    {
        Assert.Equal(0, SimdHelper.CountNonZero([]));
        Assert.Equal(2, SimdHelper.CountNonZero([0, 1, 0, 2, 0]));
        byte[] longSpan = [.. Enumerable.Range(0, 300).Select(i => (byte)(i % 3))];
        Assert.Equal(longSpan.Count(b => b != 0), SimdHelper.CountNonZero(longSpan));
    }

    [Fact]
    public void HorizontalSum_ScalarAndVectorPaths_SumTheSpan()
    {
        Assert.Equal(0, SimdHelper.HorizontalSum([]));
        Assert.Equal(15, SimdHelper.HorizontalSum([1, 2, 3, 4, 5]));
        int[] big = [.. Enumerable.Range(-50, 100)];
        Assert.Equal(big.Sum(v => (long)v), SimdHelper.HorizontalSum(big));
    }

    [Fact]
    public void CompareGreaterThan_WritesFlagsAndReturnsTheCount()
    {
        int[] values = [1, 5, 3, 8];
        byte[] results = new byte[4];
        Assert.Equal(2, SimdHelper.CompareGreaterThan(values, 3, results));
        Assert.Equal(new byte[] { 0, 1, 0, 1 }, results);

        Assert.Equal(0, SimdHelper.CompareGreaterThan([], 0, new byte[1]));

        int[] big = [.. Enumerable.Range(0, 20)];
        byte[] bigResults = new byte[20];
        Assert.Equal(big.Count(v => v > 9), SimdHelper.CompareGreaterThan(big, 9, bigResults));
        Assert.Equal(big.Select(v => v > 9 ? (byte)1 : (byte)0), bigResults);
    }

    [Fact]
    public void CompareGreaterThan_BufferTooSmall_Throws() =>
        Assert.Throws<ArgumentException>(() => SimdHelper.CompareGreaterThan(new int[3], 1, new byte[2]));

    [Fact]
    public void IndexOf_FindsTheFirstMatchAcrossTheVectorBoundary()
    {
        Assert.Equal(-1, SimdHelper.IndexOf([], 7));
        Assert.Equal(-1, SimdHelper.IndexOf(new byte[10], 7));
        Assert.Equal(3, SimdHelper.IndexOf([0, 1, 2, 7, 7], 7));

        byte[] big = new byte[80];
        big[70] = 0x42;
        Assert.Equal(70, SimdHelper.IndexOf(big, 0x42));
    }

    [Fact]
    public void EncodeUtf8Fast_MatchesTheFrameworkEncoder()
    {
        Assert.Equal(0, SimdHelper.EncodeUtf8Fast([], new byte[4]));

        const string ascii = "select * from t";
        byte[] buffer = new byte[64];
        int written = SimdHelper.EncodeUtf8Fast(ascii, buffer);
        Assert.Equal(Encoding.UTF8.GetBytes(ascii), buffer[..written]);

        const string nonAscii = "café ☕ 漢字";
        byte[] bigBuffer = new byte[128];
        int bigWritten = SimdHelper.EncodeUtf8Fast(nonAscii, bigBuffer);
        Assert.Equal(Encoding.UTF8.GetBytes(nonAscii), bigBuffer[..bigWritten]);
        Assert.Equal(Encoding.UTF8.GetByteCount(nonAscii), SimdHelper.GetUtf8ByteCountFast(nonAscii));
    }

    [Fact]
    public void IsAscii_DetectsNonAsciiInShortAndLongSpans()
    {
        Assert.True(SimdHelper.IsAscii([]));
        Assert.True(SimdHelper.IsAscii("plain text"));
        Assert.True(SimdHelper.IsAscii(new string('a', 100)));
        Assert.False(SimdHelper.IsAscii("café"));
        Assert.False(SimdHelper.IsAscii(new string('a', 40) + "é" + new string('b', 40)));
    }

    [Fact]
    public void GetUtf8ByteCountFast_CountsAsciiOneToOne()
    {
        Assert.Equal(0, SimdHelper.GetUtf8ByteCountFast([]));
        Assert.Equal(11, SimdHelper.GetUtf8ByteCountFast("hello world"));
        // 漢字 is two BMP characters outside ASCII → 3 bytes each in UTF-8.
        Assert.Equal(6, SimdHelper.GetUtf8ByteCountFast("漢字"));
    }

    [Fact]
    public void ComputeHashCode_IsStableForEqualDataAndDiffersForDifferentData()
    {
        Assert.Equal(0, SimdHelper.ComputeHashCode([]));
        byte[] small = [1, 2, 3];
        Assert.Equal(SimdHelper.ComputeHashCode(small), SimdHelper.ComputeHashCode([1, 2, 3]));

        byte[] first = [.. Enumerable.Range(0, 64).Select(i => (byte)i)];
        byte[] second = [.. first];
        second[63] = 0xFF;
        Assert.Equal(SimdHelper.ComputeHashCode(first), SimdHelper.ComputeHashCode([.. first]));
        Assert.NotEqual(SimdHelper.ComputeHashCode(first), SimdHelper.ComputeHashCode(second));
    }

    [Fact]
    public void ComputeHashCode_MatchesThePinnedFnv1aReferenceValues()
    {
        // The persisted page checksum (PageSerializer, Storage.Advanced) and the byte-key hash
        // (HashIndex) both use this value, so it must not move. The three lengths cross the former
        // "SIMD" boundaries (16 / 32 bytes) on purpose: [1,2,3] is scalar, 0..31 ended in the
        // AVX2 block, 0..63 in the AVX2 block plus its scalar tail.
        byte[] small = [1, 2, 3];
        byte[] exactly32 = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];
        byte[] sixtyFour = [.. Enumerable.Range(0, 64).Select(i => (byte)i)];

        Assert.Equal(1456420779, SimdHelper.ComputeHashCode(small));
        Assert.Equal(152284517, SimdHelper.ComputeHashCode(exactly32));
        Assert.Equal(1832519941, SimdHelper.ComputeHashCode(sixtyFour));
    }

    [Fact]
    public void SequenceEqual_ComparesShortAndLongSpans()
    {
        Assert.False(SimdHelper.SequenceEqual([1], [1, 2]));
        Assert.True(SimdHelper.SequenceEqual([], []));
        Assert.True(SimdHelper.SequenceEqual([1, 2, 3], [1, 2, 3]));

        byte[] first = [.. Enumerable.Range(0, 64).Select(i => (byte)i)];
        byte[] second = [.. first];
        Assert.True(SimdHelper.SequenceEqual(first, second));
        second[40] = 0xFF;
        Assert.False(SimdHelper.SequenceEqual(first, second));
    }

    [Fact]
    public void BufferPrimitives_RoundTripTheirContent()
    {
        byte[] buffer = [1, 2, 3, 4, 5];
        SimdHelper.ZeroBuffer(buffer);
        Assert.All(buffer, b => Assert.Equal(0, b));

        SimdHelper.FillBuffer(buffer, 9);
        Assert.All(buffer, b => Assert.Equal(9, b));

        byte[] destination = new byte[buffer.Length];
        SimdHelper.CopyBuffer(buffer, destination);
        Assert.Equal(buffer, destination);
    }

    [Fact]
    public void RentTempBuffer_ReturnsABufferAtLeastTheRequestedSize()
    {
        byte[] rented = SimdHelper.RentTempBuffer(100);
        Assert.True(rented.Length >= 100);
        SimdHelper.ReturnTempBuffer(rented);

        byte[] again = SimdHelper.RentTempBuffer(100);
        Assert.True(again.Length >= 100);
        SimdHelper.ReturnTempBuffer(again);
    }

    [Fact]
    public void GetSimdCapabilities_ReportsAtLeastTheCommonBaseline()
    {
        string capabilities = SimdHelper.GetSimdCapabilities();
        Assert.False(string.IsNullOrWhiteSpace(capabilities));
        Assert.True(SimdHelper.GetOptimalVectorSizeBytes >= 16);
    }

    [Fact]
    public void DeserializeBatchInt32_ReadsFlagsAndValues_AtEveryLength()
    {
        // 1-byte flag + 4-byte little-endian value, per item; a NULL consumes only its flag byte.
        byte[] data =
        [
            1, .. BitConverter.GetBytes(42),
            0,
            1, .. BitConverter.GetBytes(-7),
        ];
        int[] results = new int[3];

        Assert.Equal(11, SimdHelper.DeserializeBatchInt32(data, results));
        Assert.Equal([42, 0, -7], results);
        Assert.Equal(0, SimdHelper.DeserializeBatchInt32(data, []));

        // Nine items — wider than the AVX2 block this method used to read — must parse identically.
        byte[] longData =
        [
            1, .. BitConverter.GetBytes(1),
            1, .. BitConverter.GetBytes(2),
            1, .. BitConverter.GetBytes(3),
            1, .. BitConverter.GetBytes(4),
            0,
            1, .. BitConverter.GetBytes(6),
            1, .. BitConverter.GetBytes(7),
            1, .. BitConverter.GetBytes(8),
            1, .. BitConverter.GetBytes(9),
        ];
        int[] longResults = new int[9];

        Assert.Equal(41, SimdHelper.DeserializeBatchInt32(longData, longResults));
        Assert.Equal([1, 2, 3, 4, 0, 6, 7, 8, 9], longResults);
    }

    [Fact]
    public void DeserializeBatchInt32_TruncatedData_StopsAtTheBoundary()
    {
        // A flag without room for its value must stop the read rather than throw.
        byte[] data = [1, 1, 0];
        int[] results = new int[2];
        int consumed = SimdHelper.DeserializeBatchInt32(data, results);
        Assert.Equal(1, consumed);
        Assert.Equal(0, results[1]);
    }

    [Fact]
    public void DeserializeBatchInt64_ReadsInterleavedFlagsAndValues()
    {
        // 1 flag + 8 value bytes per item; a NULL consumes only its flag byte. Five items — wider than the
        // AVX2 block this method used to read — prove the layout does not depend on the CPU.
        byte[] data =
        [
            1, .. BitConverter.GetBytes(9_000_000_000L),
            0,
            1, .. BitConverter.GetBytes(-5L),
            1, .. BitConverter.GetBytes(7L),
            1, .. BitConverter.GetBytes(long.MaxValue),
        ];
        long[] results = new long[5];

        Assert.Equal(37, SimdHelper.DeserializeBatchInt64(data, results));
        Assert.Equal([9_000_000_000L, 0, -5L, 7L, long.MaxValue], results);
    }

    [Fact]
    public void DeserializeBatchDouble_ReadsInterleavedFlagsAndValues()
    {
        // 1 flag + 8 value bytes per item; a NULL consumes only its flag byte. Five items — wider than the
        // AVX2 block this method used to read — so the same fixture runs on x64 and on the ARM macOS runner.
        byte[] data =
        [
            1, .. BitConverter.GetBytes(2.5),
            1, .. BitConverter.GetBytes(-0.25),
            0,
            1, .. BitConverter.GetBytes(1.5),
            1, .. BitConverter.GetBytes(-7.75),
        ];
        double[] results = new double[5];

        Assert.Equal(37, SimdHelper.DeserializeBatchDouble(data, results));
        Assert.Equal([2.5, -0.25, 0.0, 1.5, -7.75], results);
    }

    [Fact]
    public void DeserializeBatchDecimal_ReadsFlagsAndSixteenByteDecimals()
    {
        byte[] value = new byte[16];
        int[] bits = decimal.GetBits(12.34m);
        for (int i = 0; i < 4; i++)
        {
            BitConverter.GetBytes(bits[i]).CopyTo(value, i * 4);
        }

        byte[] data = [1, .. value, 0];
        decimal[] results = new decimal[2];

        // 1 flag + 16 bytes for the value, then a null flag byte alone.
        Assert.Equal(18, SimdHelper.DeserializeBatchDecimal(data, results));
        Assert.Equal([12.34m, 0m], results);
    }
}
