// <copyright file="SimdKernelRatioBenchmarkTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

#pragma warning disable SYSLIB5003 // Sve/Sve2 are experimental in .NET 11; guarded by IsSupported.

namespace SharpCoreDB.VectorSearch.Tests;

using System.Diagnostics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

/// <summary>
/// Manual ratio benchmark for the VNNI / SVE2 quantized kernels (issue #1255 / #1259).
/// Excluded from the default CI filter by the Performance trait; run it directly with the MTP host:
/// <c>SharpCoreDB.VectorSearch.Tests.exe -filterVSTest "FullyQualifiedName~SimdKernelRatioBenchmarkTests"</c>.
/// Every ratio is against the scalar baseline measured in the same run on the same host.
/// </summary>
[Trait("Category", "Performance")]
public class SimdKernelRatioBenchmarkTests
{
    private static readonly int[] Dimensions = [128, 384, 768, 1536, 4096];
    private static readonly int[] BinaryBytes = [32, 64, 128, 384, 1536];

    [Fact]
    public void SimdKernelRatioSuite_ReportsRatiosAndParity()
    {
        Console.WriteLine("SIMD quantized kernel ratio benchmark (Release; scalar = 1.00x)");
        Console.WriteLine($"OS={System.Runtime.InteropServices.RuntimeInformation.OSArchitecture} " +
            $"Process={System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture} " +
            $"AdvSimd={AdvSimd.IsSupported} Sve2={Sve2.IsSupported} Avx2={Avx2.IsSupported} " +
            $"AvxVnni={AvxVnni.IsSupported} Avx512Vnni={AvxVnni.V512.IsSupported}");
        Console.WriteLine();

        Console.WriteLine("## Int8 dot product");
        Console.WriteLine("| Dimensions | Scalar ns/op | Default ns/op | Default ratio | NEON ns/op | NEON ratio | SVE2 ns/op | SVE2 ratio |");
        Console.WriteLine("|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (int dims in Dimensions)
        {
            var (left, right) = CreateInt8(dims);
            double scalar = Measure(() => QuantizedDotProduct.Int8DotProductScalar(left, right));
            double defaultTier = MeasureChecked(() => QuantizedDotProduct.Int8DotProduct(left, right),
                QuantizedDotProduct.Int8DotProductScalar(left, right));
            double neon = AdvSimd.IsSupported
                ? MeasureChecked(() => QuantizedDotProduct.Int8DotProductAdvSimd(left, right),
                    QuantizedDotProduct.Int8DotProductScalar(left, right))
                : double.NaN;
            double sve2 = Sve2.IsSupported
                ? MeasureChecked(() => QuantizedDotProduct.Int8DotProductSve2(left, right),
                    QuantizedDotProduct.Int8DotProductScalar(left, right))
                : double.NaN;
            Console.WriteLine($"| {dims} | {scalar:F2} | {defaultTier:F2} | {Ratio(scalar, defaultTier):F2}x | " +
                $"{Format(neon)} | {FormatRatio(scalar, neon)} | {Format(sve2)} | {FormatRatio(scalar, sve2)} |");
        }

        Console.WriteLine();
        Console.WriteLine("## UInt8 dot product");
        Console.WriteLine("| Dimensions | Scalar ns/op | Default ns/op | Default ratio | NEON ns/op | NEON ratio | SVE2 ns/op | SVE2 ratio |");
        Console.WriteLine("|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (int dims in Dimensions)
        {
            var (left, right) = CreateUInt8(dims);
            double scalar = Measure(() => QuantizedDotProduct.UInt8DotProductScalar(left, right));
            double defaultTier = MeasureChecked(() => QuantizedDotProduct.UInt8DotProduct(left, right),
                QuantizedDotProduct.UInt8DotProductScalar(left, right));
            double neon = AdvSimd.IsSupported
                ? MeasureChecked(() => QuantizedDotProduct.UInt8DotProductAdvSimd(left, right),
                    QuantizedDotProduct.UInt8DotProductScalar(left, right))
                : double.NaN;
            double sve2 = Sve2.IsSupported
                ? MeasureChecked(() => QuantizedDotProduct.UInt8DotProductSve2(left, right),
                    QuantizedDotProduct.UInt8DotProductScalar(left, right))
                : double.NaN;
            Console.WriteLine($"| {dims} | {scalar:F2} | {defaultTier:F2} | {Ratio(scalar, defaultTier):F2}x | " +
                $"{Format(neon)} | {FormatRatio(scalar, neon)} | {Format(sve2)} | {FormatRatio(scalar, sve2)} |");
        }

        Console.WriteLine();
        Console.WriteLine("## Binary Hamming distance");
        Console.WriteLine("| Bytes | Byte scalar ns/op | Ulong scalar ns/op | Default ns/op | Default ratio vs ulong | NEON ns/op | NEON ratio vs ulong | SVE2 ns/op | SVE2 ratio vs ulong |");
        Console.WriteLine("|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (int bytes in BinaryBytes)
        {
            var (a, b) = CreateBinary(bytes);
            double byteScalar = Measure(() => BinaryHammingKernel.HammingDistanceScalarBytes(a, b));
            double ulongScalar = Measure(() => BinaryHammingKernel.HammingDistanceScalarWide(a, b));
            double defaultTier = MeasureChecked(() => BinaryHammingKernel.HammingDistance(a, b),
                BinaryHammingKernel.HammingDistanceScalarWide(a, b));
            double neon = AdvSimd.IsSupported
                ? MeasureChecked(() => BinaryHammingKernel.HammingDistanceAdvSimd(a, b),
                    BinaryHammingKernel.HammingDistanceScalarWide(a, b))
                : double.NaN;
            double sve2 = Sve2.IsSupported
                ? MeasureChecked(() => BinaryHammingKernel.HammingDistanceSve2(a, b),
                    BinaryHammingKernel.HammingDistanceScalarWide(a, b))
                : double.NaN;
            Console.WriteLine($"| {bytes} | {byteScalar:F2} | {ulongScalar:F2} | {defaultTier:F2} | " +
                $"{Ratio(ulongScalar, defaultTier):F2}x | {Format(neon)} | {FormatRatio(ulongScalar, neon)} | " +
                $"{Format(sve2)} | {FormatRatio(ulongScalar, sve2)} |");
        }

        Console.WriteLine();
        Console.WriteLine("Parity: every measured tier result was compared with its scalar reference before timing.");
        Assert.True(_parityChecks > 0, "The ratio suite must verify at least one kernel tier against its scalar reference.");
    }

    private static double Measure(Func<long> action)
    {
        for (int i = 0; i < 1000; i++)
            _ = action();

        long pilotStart = Stopwatch.GetTimestamp();
        for (int i = 0; i < 1000; i++)
            _ = action();
        long pilotEnd = Stopwatch.GetTimestamp();
        double pilotNs = (pilotEnd - pilotStart) * 1_000_000_000.0 / Stopwatch.Frequency / 1000.0;
        int iterations = (int)Math.Clamp(25_000_000.0 / Math.Max(pilotNs, 0.1), 1000, 2_000_000);

        double best = double.MaxValue;
        for (int sample = 0; sample < 5; sample++)
        {
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < iterations; i++)
                _ = action();
            long end = Stopwatch.GetTimestamp();
            double nsPerOp = (end - start) * 1_000_000_000.0 / Stopwatch.Frequency / iterations;
            if (nsPerOp < best)
                best = nsPerOp;
        }

        return best;
    }

    private int _parityChecks;

    private double MeasureChecked(Func<long> action, long expected)
    {
        if (action() != expected)
            throw new InvalidOperationException("Kernel result differs from the scalar reference; refusing to benchmark a mismatch.");
        _parityChecks++;
        return Measure(action);
    }

    private static double Ratio(double baseline, double value) => value > 0 ? baseline / value : double.NaN;

    private static string Format(double value) => double.IsNaN(value) ? "n/a" : value.ToString("F2");

    private static string FormatRatio(double baseline, double value) =>
        double.IsNaN(value) ? "n/a" : $"{Ratio(baseline, value):F2}x";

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
