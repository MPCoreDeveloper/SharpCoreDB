// <copyright file="SimdVnniSve2Benchmark.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

#pragma warning disable SYSLIB5003 // Sve/Sve2 are experimental in .NET 11; guarded by IsSupported.

namespace SharpCoreDB.Benchmarks;

using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using BenchmarkDotNet.Attributes;
using SharpCoreDB.VectorSearch;

/// <summary>
/// Ratio benchmarks for the optional integer quantized kernels (issue #1255 / #1259).
/// Scalar is the baseline (1.00×); every documented result is a ratio against it, never an absolute
/// time without the paired baseline on the same run.
/// </summary>
[MemoryDiagnoser]
public class SimdVnniSve2Benchmark
{

    private sbyte[] _int8Left = [];
    private sbyte[] _int8Right = [];
    private byte[] _uint8Left = [];
    private byte[] _uint8Right = [];
    private byte[] _binaryA = [];
    private byte[] _binaryB = [];

    [Params(384, 1536)]
    public int Dimension { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        (_int8Left, _int8Right) = CreateInt8(Dimension);
        (_uint8Left, _uint8Right) = CreateUInt8(Dimension);
        (_binaryA, _binaryB) = CreateBinary((Dimension + 7) / 8);
    }

    [Benchmark(Baseline = true)]
    public long Int8_Scalar() => QuantizedDotProduct.Int8DotProductScalar(_int8Left, _int8Right);

    [Benchmark]
    public long Int8_Default() => QuantizedDotProduct.Int8DotProduct(_int8Left, _int8Right);

    [Benchmark]
    public long UInt8_Scalar() => QuantizedDotProduct.UInt8DotProductScalar(_uint8Left, _uint8Right);

    [Benchmark]
    public long UInt8_Default() => QuantizedDotProduct.UInt8DotProduct(_uint8Left, _uint8Right);

    [Benchmark]
    public long Hamming_ScalarWide() => BinaryHammingKernel.HammingDistanceScalarWide(_binaryA, _binaryB);

    [Benchmark]
    public long Hamming_Default() => BinaryHammingKernel.HammingDistance(_binaryA, _binaryB);


    private static (sbyte[] Left, sbyte[] Right) CreateInt8(int length)
    {
        var rng = new DeterministicRandom(42UL + (ulong)length);
        var left = new sbyte[length];
        var right = new sbyte[length];
        for (int i = 0; i < length; i++)
        {
            left[i] = (sbyte)(rng.NextByte() - 128);
            right[i] = (sbyte)(rng.NextByte() - 128);
        }

        return (left, right);
    }

    private static (byte[] Left, byte[] Right) CreateUInt8(int length)
    {
        var rng = new DeterministicRandom(43UL + (ulong)length);
        var left = new byte[length];
        var right = new byte[length];
        for (int i = 0; i < length; i++)
        {
            left[i] = rng.NextByte();
            right[i] = rng.NextByte();
        }

        return (left, right);
    }

    private static (byte[] A, byte[] B) CreateBinary(int length)
    {
        var rng = new DeterministicRandom(44UL + (ulong)length);
        var a = new byte[length];
        var b = new byte[length];
        rng.NextBytes(a);
        rng.NextBytes(b);
        return (a, b);
    }

    /// <summary>Deterministic xorshift generator for reproducible benchmark inputs (not cryptographic).</summary>
    private struct DeterministicRandom(ulong state)
    {
        private ulong _state = state == 0 ? 0x9E3779B97F4A7C15UL : state;

        public byte NextByte()
        {
            _state ^= _state << 13;
            _state ^= _state >> 7;
            _state ^= _state << 17;
            return (byte)(_state >> 32);
        }

        public void NextBytes(Span<byte> destination)
        {
            for (int i = 0; i < destination.Length; i++)
            {
                destination[i] = NextByte();
            }
        }
    }
}