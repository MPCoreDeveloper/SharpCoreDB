// <copyright file="QuantizedDotProductTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

#pragma warning disable SYSLIB5003 // Sve/Sve2 are experimental in .NET 11; the tier tests skip when unsupported.

namespace SharpCoreDB.VectorSearch.Tests;

using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

public class QuantizedDotProductTests
{
    private static readonly int[] RandomLengths =
    [
        0, 1, 7, 8, 9, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 128, 129, 255, 256, 257, 384, 768, 1536, 4096,
    ];

    private static (sbyte[] Left, sbyte[] Right) RandomInt8(int length, int seed = 42)
    {
        var rng = new Random(seed + length);
        var left = new sbyte[length];
        var right = new sbyte[length];
        for (int i = 0; i < length; i++)
        {
            left[i] = (sbyte)rng.Next(-128, 128);
            right[i] = (sbyte)rng.Next(-128, 128);
        }

        return (left, right);
    }

    private static (byte[] Left, byte[] Right) RandomUInt8(int length, int seed = 42)
    {
        var rng = new Random(seed + length);
        var left = new byte[length];
        var right = new byte[length];
        for (int i = 0; i < length; i++)
        {
            left[i] = (byte)rng.Next(0, 256);
            right[i] = (byte)rng.Next(0, 256);
        }

        return (left, right);
    }

    private static long ScalarInt8(ReadOnlySpan<sbyte> left, ReadOnlySpan<sbyte> right)
    {
        long total = 0;
        for (int i = 0; i < left.Length; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    private static long ScalarUInt8(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        long total = 0;
        for (int i = 0; i < left.Length; i++)
            total += (long)left[i] * right[i];
        return total;
    }

    [Fact]
    public void Int8DotProduct_RandomInputs_MatchesScalar()
    {
        foreach (int length in RandomLengths)
        {
            var (left, right) = RandomInt8(length);
            Assert.Equal(ScalarInt8(left, right), QuantizedDotProduct.Int8DotProduct(left, right));
        }
    }

    [Fact]
    public void UInt8DotProduct_RandomInputs_MatchesScalar()
    {
        foreach (int length in RandomLengths)
        {
            var (left, right) = RandomUInt8(length);
            Assert.Equal(ScalarUInt8(left, right), QuantizedDotProduct.UInt8DotProduct(left, right));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(129)]
    public void Int8DotProduct_EdgeValuePatterns_MatchesScalar(int length)
    {
        sbyte[][] patterns =
        [
            FillInt8(length, 0),
            FillInt8(length, 127),
            FillInt8(length, -128),
            AlternatingInt8(length, 127, -128),
            FillInt8(length, 1),
        ];

        foreach (var left in patterns)
        {
            foreach (var right in patterns)
            {
                Assert.Equal(ScalarInt8(left, right), QuantizedDotProduct.Int8DotProduct(left, right));
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(129)]
    public void UInt8DotProduct_EdgeValuePatterns_MatchesScalar(int length)
    {
        byte[][] patterns =
        [
            FillUInt8(length, 0),
            FillUInt8(length, 255),
            AlternatingUInt8(length, 0, 255),
            FillUInt8(length, 1),
        ];

        foreach (var left in patterns)
        {
            foreach (var right in patterns)
            {
                Assert.Equal(ScalarUInt8(left, right), QuantizedDotProduct.UInt8DotProduct(left, right));
            }
        }
    }

    [Fact]
    public void Int8DotProduct_LongSpanCrossesBlockBoundary_MatchesScalar()
    {
        const int length = 300_001;
        var (left, right) = RandomInt8(length, seed: 7);
        Assert.Equal(ScalarInt8(left, right), QuantizedDotProduct.Int8DotProduct(left, right));
    }

    [Fact]
    public void UInt8DotProduct_LongSpanCrossesBlockBoundary_MatchesScalar()
    {
        const int length = 300_001;
        var (left, right) = RandomUInt8(length, seed: 7);
        Assert.Equal(ScalarUInt8(left, right), QuantizedDotProduct.UInt8DotProduct(left, right));
    }

    [Fact]
    public void Int8DotProduct_LengthMismatch_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            QuantizedDotProduct.Int8DotProduct(new sbyte[4], new sbyte[5]));
    }

    [Fact]
    public void UInt8DotProduct_LengthMismatch_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            QuantizedDotProduct.UInt8DotProduct(new byte[4], new byte[5]));
    }

    [Fact]
    public void SelectInt8Tier_ShortInput_UsesScalar()
    {
        Assert.Equal(QuantizedDotProductTier.Scalar, QuantizedDotProduct.SelectInt8Tier(3));
        Assert.Equal(QuantizedDotProductTier.Scalar, QuantizedDotProduct.SelectUInt8Tier(3));
    }

    [Fact]
    public void SelectInt8Tier_Sve2Hardware_SelectsSve2()
    {
        if (!Sve2.IsSupported)
            Assert.Skip("SVE2 is not supported on this CPU.");

        Assert.Equal(QuantizedDotProductTier.Sve2, QuantizedDotProduct.SelectInt8Tier(384));
        Assert.Equal(QuantizedDotProductTier.Sve2, QuantizedDotProduct.SelectUInt8Tier(384));
    }

    [Fact]
    public void SelectInt8Tier_Avx2Hardware_SelectsAvx2_WhenVnniAbsent()
    {
        if (!Avx2.IsSupported)
            Assert.Skip("AVX2 is not supported on this CPU.");
        if (AvxVnni.IsSupported)
            Assert.Skip("AVX-VNNI is also supported on this CPU, so it outranks AVX2.");

        Assert.Equal(QuantizedDotProductTier.Avx2, QuantizedDotProduct.SelectInt8Tier(384));
        Assert.Equal(QuantizedDotProductTier.Avx2, QuantizedDotProduct.SelectUInt8Tier(384));
    }

    [Fact]
    public void Int8DotProduct_Sse2Tier_MatchesScalar()
    {
        if (!Sse2.IsSupported)
            Assert.Skip("SSE2 is not supported on this CPU.");

        foreach (int length in RandomLengths)
        {
            var (left, right) = RandomInt8(length);
            Assert.Equal(ScalarInt8(left, right), QuantizedDotProduct.Int8DotProductSse2(left, right));
        }
    }

    [Fact]
    public void UInt8DotProduct_Sse2Tier_MatchesScalar()
    {
        if (!Sse2.IsSupported)
            Assert.Skip("SSE2 is not supported on this CPU.");

        foreach (int length in RandomLengths)
        {
            var (left, right) = RandomUInt8(length);
            Assert.Equal(ScalarUInt8(left, right), QuantizedDotProduct.UInt8DotProductSse2(left, right));
        }
    }

    [Fact]
    public void Int8DotProduct_Avx2Tier_MatchesScalar()
    {
        if (!Avx2.IsSupported)
            Assert.Skip("AVX2 is not supported on this CPU.");

        foreach (int length in RandomLengths)
        {
            var (left, right) = RandomInt8(length);
            Assert.Equal(ScalarInt8(left, right), QuantizedDotProduct.Int8DotProductAvx2(left, right));
        }
    }

    [Fact]
    public void UInt8DotProduct_Avx2Tier_MatchesScalar()
    {
        if (!Avx2.IsSupported)
            Assert.Skip("AVX2 is not supported on this CPU.");

        foreach (int length in RandomLengths)
        {
            var (left, right) = RandomUInt8(length);
            Assert.Equal(ScalarUInt8(left, right), QuantizedDotProduct.UInt8DotProductAvx2(left, right));
        }
    }

    [Fact]
    public void Int8DotProduct_AvxVnni256Tier_MatchesScalar()
    {
        if (!AvxVnni.IsSupported)
            Assert.Skip("AVX-VNNI (256-bit) is not supported on this CPU.");

        foreach (int length in RandomLengths)
        {
            var (left, right) = RandomInt8(length);
            Assert.Equal(ScalarInt8(left, right), QuantizedDotProduct.Int8DotProductAvxVnni256(left, right));
        }
    }

    [Fact]
    public void UInt8DotProduct_AvxVnni256Tier_MatchesScalar()
    {
        if (!AvxVnni.IsSupported)
            Assert.Skip("AVX-VNNI (256-bit) is not supported on this CPU.");

        foreach (int length in RandomLengths)
        {
            var (left, right) = RandomUInt8(length);
            Assert.Equal(ScalarUInt8(left, right), QuantizedDotProduct.UInt8DotProductAvxVnni256(left, right));
        }
    }

    [Fact]
    public void Int8DotProduct_AvxVnni512Tier_MatchesScalar()
    {
        if (!AvxVnni.V512.IsSupported)
            Assert.Skip("AVX-512 VNNI (512-bit) is not supported on this CPU.");

        foreach (int length in RandomLengths)
        {
            var (left, right) = RandomInt8(length);
            Assert.Equal(ScalarInt8(left, right), QuantizedDotProduct.Int8DotProductAvxVnni512(left, right));
        }
    }

    [Fact]
    public void UInt8DotProduct_AvxVnni512Tier_MatchesScalar()
    {
        if (!AvxVnni.V512.IsSupported)
            Assert.Skip("AVX-512 VNNI (512-bit) is not supported on this CPU.");

        foreach (int length in RandomLengths)
        {
            var (left, right) = RandomUInt8(length);
            Assert.Equal(ScalarUInt8(left, right), QuantizedDotProduct.UInt8DotProductAvxVnni512(left, right));
        }
    }

    [Fact]
    public void Int8DotProduct_AdvSimdTier_MatchesScalar()
    {
        if (!AdvSimd.IsSupported)
            Assert.Skip("ARM64 AdvSimd (NEON) is not supported on this CPU.");

        foreach (int length in RandomLengths)
        {
            var (left, right) = RandomInt8(length);
            Assert.Equal(ScalarInt8(left, right), QuantizedDotProduct.Int8DotProductAdvSimd(left, right));
        }
    }

    [Fact]
    public void UInt8DotProduct_AdvSimdTier_MatchesScalar()
    {
        if (!AdvSimd.IsSupported)
            Assert.Skip("ARM64 AdvSimd (NEON) is not supported on this CPU.");

        foreach (int length in RandomLengths)
        {
            var (left, right) = RandomUInt8(length);
            Assert.Equal(ScalarUInt8(left, right), QuantizedDotProduct.UInt8DotProductAdvSimd(left, right));
        }
    }

    [Fact]
    public void Int8DotProduct_Sve2Tier_MatchesScalar()
    {
        if (!Sve2.IsSupported)
            Assert.Skip("ARM64 SVE2 is not supported on this CPU.");

        foreach (int length in RandomLengths)
        {
            var (left, right) = RandomInt8(length);
            Assert.Equal(ScalarInt8(left, right), QuantizedDotProduct.Int8DotProductSve2(left, right));
        }
    }

    [Fact]
    public void UInt8DotProduct_Sve2Tier_MatchesScalar()
    {
        if (!Sve2.IsSupported)
            Assert.Skip("ARM64 SVE2 is not supported on this CPU.");

        foreach (int length in RandomLengths)
        {
            var (left, right) = RandomUInt8(length);
            Assert.Equal(ScalarUInt8(left, right), QuantizedDotProduct.UInt8DotProductSve2(left, right));
        }
    }

    [Fact]
    public void Int8DotProduct_Sve2Tier_EdgeValuePatterns_MatchesScalar()
    {
        if (!Sve2.IsSupported)
            Assert.Skip("ARM64 SVE2 is not supported on this CPU.");

        foreach (int length in new[] { 1, 15, 16, 17, 33, 65, 129 })
        {
            sbyte[][] patterns =
            [
                FillInt8(length, 0),
                FillInt8(length, 127),
                FillInt8(length, -128),
                AlternatingInt8(length, 127, -128),
            ];

            foreach (var left in patterns)
            {
                foreach (var right in patterns)
                {
                    Assert.Equal(ScalarInt8(left, right), QuantizedDotProduct.Int8DotProductSve2(left, right));
                }
            }
        }
    }

    [Fact]
    public void UInt8DotProduct_Sve2Tier_EdgeValuePatterns_MatchesScalar()
    {
        if (!Sve2.IsSupported)
            Assert.Skip("ARM64 SVE2 is not supported on this CPU.");

        foreach (int length in new[] { 1, 15, 16, 17, 33, 65, 129 })
        {
            byte[][] patterns =
            [
                FillUInt8(length, 0),
                FillUInt8(length, 255),
                AlternatingUInt8(length, 0, 255),
            ];

            foreach (var left in patterns)
            {
                foreach (var right in patterns)
                {
                    Assert.Equal(ScalarUInt8(left, right), QuantizedDotProduct.UInt8DotProductSve2(left, right));
                }
            }
        }
    }

    [Fact]
    public void Int8DotProduct_TierMethods_ShortAndEmptyInputs_FallBackToScalar()
    {
        foreach (int length in new[] { 0, 1, 3, 7 })
        {
            var (left, right) = RandomInt8(length, seed: 99);
            long expected = ScalarInt8(left, right);
            Assert.Equal(expected, QuantizedDotProduct.Int8DotProductScalar(left, right));
            Assert.Equal(expected, QuantizedDotProduct.Int8DotProductSse2(left, right));
            Assert.Equal(expected, QuantizedDotProduct.Int8DotProductAvx2(left, right));
            Assert.Equal(expected, QuantizedDotProduct.Int8DotProductAvxVnni256(left, right));
            Assert.Equal(expected, QuantizedDotProduct.Int8DotProductAvxVnni512(left, right));
            Assert.Equal(expected, QuantizedDotProduct.Int8DotProductAdvSimd(left, right));
            Assert.Equal(expected, QuantizedDotProduct.Int8DotProductSve2(left, right));
        }
    }

    [Fact]
    public void UInt8DotProduct_TierMethods_ShortAndEmptyInputs_FallBackToScalar()
    {
        foreach (int length in new[] { 0, 1, 3, 7 })
        {
            var (left, right) = RandomUInt8(length, seed: 99);
            long expected = ScalarUInt8(left, right);
            Assert.Equal(expected, QuantizedDotProduct.UInt8DotProductScalar(left, right));
            Assert.Equal(expected, QuantizedDotProduct.UInt8DotProductSse2(left, right));
            Assert.Equal(expected, QuantizedDotProduct.UInt8DotProductAvx2(left, right));
            Assert.Equal(expected, QuantizedDotProduct.UInt8DotProductAvxVnni256(left, right));
            Assert.Equal(expected, QuantizedDotProduct.UInt8DotProductAvxVnni512(left, right));
            Assert.Equal(expected, QuantizedDotProduct.UInt8DotProductAdvSimd(left, right));
            Assert.Equal(expected, QuantizedDotProduct.UInt8DotProductSve2(left, right));
        }
    }

    private static sbyte[] FillInt8(int length, sbyte value)
    {
        var data = new sbyte[length];
        Array.Fill(data, value);
        return data;
    }

    private static sbyte[] AlternatingInt8(int length, sbyte even, sbyte odd)
    {
        var data = new sbyte[length];
        for (int i = 0; i < length; i++)
            data[i] = (i & 1) == 0 ? even : odd;
        return data;
    }

    private static byte[] FillUInt8(int length, byte value)
    {
        var data = new byte[length];
        Array.Fill(data, value);
        return data;
    }

    private static byte[] AlternatingUInt8(int length, byte even, byte odd)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++)
            data[i] = (i & 1) == 0 ? even : odd;
        return data;
    }
}
