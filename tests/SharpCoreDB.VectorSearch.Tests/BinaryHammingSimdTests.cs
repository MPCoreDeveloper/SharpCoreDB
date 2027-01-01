// <copyright file="BinaryHammingSimdTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

#pragma warning disable SYSLIB5003 // Sve/Sve2 are experimental in .NET 11; the tier tests skip when unsupported.

namespace SharpCoreDB.VectorSearch.Tests;

using System.Numerics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

public class BinaryHammingSimdTests
{
    private static readonly int[] Lengths =
    [
        0, 1, 7, 8, 15, 16, 17, 31, 32, 33, 47, 63, 64, 65, 127, 128, 129, 255, 384, 1536,
    ];

    private static (byte[] A, byte[] B) RandomPair(int length, int seed = 42)
    {
        var rng = new Random(seed + length);
        var a = new byte[length];
        var b = new byte[length];
        rng.NextBytes(a);
        rng.NextBytes(b);
        return (a, b);
    }

    private static long ScalarReference(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        long total = 0;
        for (int i = 0; i < a.Length; i++)
            total += BitOperations.PopCount((uint)(a[i] ^ b[i]));
        return total;
    }

    [Fact]
    public void BinaryHamming_PublicApi_RandomInputs_MatchesScalar()
    {
        foreach (int length in Lengths)
        {
            var (a, b) = RandomPair(length);
            Assert.Equal((float)ScalarReference(a, b), BinaryQuantizer.HammingDistance(a, b));
        }
    }

    [Fact]
    public void BinaryHamming_EdgePatterns_MatchesScalar()
    {
        foreach (int length in new[] { 0, 1, 15, 16, 17, 31, 32, 33, 64, 129 })
        {
            byte[] zeros = new byte[length];
            byte[] ones = new byte[length];
            Array.Fill(ones, (byte)0xFF);
            byte[] alternating = new byte[length];
            for (int i = 0; i < length; i++)
                alternating[i] = (i & 1) == 0 ? (byte)0xAA : (byte)0x55;

            byte[][] patterns = [zeros, ones, alternating];
            foreach (var a in patterns)
            {
                foreach (var b in patterns)
                {
                    Assert.Equal((float)ScalarReference(a, b), BinaryQuantizer.HammingDistance(a, b));
                }
            }
        }
    }

    [Fact]
    public void BinaryHamming_LengthMismatch_Throws()
    {
        Assert.Throws<ArgumentException>(() => BinaryQuantizer.HammingDistance(new byte[4], new byte[5]));
    }

    [Fact]
    public void BinaryHamming_Avx2Tier_MatchesScalar()
    {
        if (!Avx2.IsSupported)
            Assert.Skip("AVX2 is not supported on this CPU.");

        foreach (int length in Lengths)
        {
            var (a, b) = RandomPair(length);
            Assert.Equal(ScalarReference(a, b), BinaryHammingKernel.HammingDistanceAvx2(a, b));
        }
    }

    [Fact]
    public void BinaryHamming_AdvSimdTier_MatchesScalar()
    {
        if (!AdvSimd.IsSupported)
            Assert.Skip("ARM64 AdvSimd (NEON) is not supported on this CPU.");

        foreach (int length in Lengths)
        {
            var (a, b) = RandomPair(length);
            Assert.Equal(ScalarReference(a, b), BinaryHammingKernel.HammingDistanceAdvSimd(a, b));
        }
    }

    [Fact]
    public void BinaryHamming_Sve2Tier_MatchesScalar()
    {
        if (!Sve2.IsSupported)
            Assert.Skip("ARM64 SVE2 is not supported on this CPU.");

        foreach (int length in Lengths)
        {
            var (a, b) = RandomPair(length);
            Assert.Equal(ScalarReference(a, b), BinaryHammingKernel.HammingDistanceSve2(a, b));
        }
    }

    [Fact]
    public void BinaryHamming_TierMethods_ShortInputs_FallBackToScalar()
    {
        foreach (int length in new[] { 0, 1, 7, 15 })
        {
            var (a, b) = RandomPair(length, seed: 99);
            long expected = ScalarReference(a, b);
            Assert.Equal(expected, BinaryHammingKernel.HammingDistanceAvx2(a, b));
            Assert.Equal(expected, BinaryHammingKernel.HammingDistanceAdvSimd(a, b));
            Assert.Equal(expected, BinaryHammingKernel.HammingDistanceSve2(a, b));
            Assert.Equal(expected, BinaryHammingKernel.HammingDistanceScalarWide(a, b));
        }
    }

    [Fact]
    public void BinaryHamming_ScalarWideTier_MatchesScalar()
    {
        foreach (int length in Lengths)
        {
            var (a, b) = RandomPair(length);
            Assert.Equal(ScalarReference(a, b), BinaryHammingKernel.HammingDistanceScalarWide(a, b));
        }
    }
}
