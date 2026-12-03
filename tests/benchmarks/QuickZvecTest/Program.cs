// <copyright file="Program.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Diagnostics;
using System.Text.Json;
using SharpCoreDB.VectorSearch;

namespace SharpCoreDB.Benchmarks.QuickZvecTest;


/// <summary>
/// SharpCoreDB HNSW Vector Benchmark Suite.
/// Measures index build, search latency, throughput, and recall.
/// Output: JSON results file for comparison with Zvec published data.
/// </summary>
class Program
{
    private Program() { } // Static utility class - prevent instantiation.
    static void Main(string[] args)
    {
        Console.WriteLine("╔══════════════════════════════════════════════════╗");
        Console.WriteLine("║  SharpCoreDB HNSW Vector Benchmark Suite        ║");
        Console.WriteLine("║  Compare with: Zvec (Alibaba) published data    ║");
        Console.WriteLine("╚══════════════════════════════════════════════════╝");
        Console.WriteLine();

        var env = new
        {
            Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            OS = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            Cores = Environment.ProcessorCount
        };
        Console.WriteLine($"Runtime: {env.Runtime}");
        Console.WriteLine($"OS: {env.OS}");
        Console.WriteLine($"Cores: {env.Cores}");
        Console.WriteLine();

        var allResults = new Dictionary<string, object>();

        // Switches for the scale point the method document asks for and the default run cannot pay for:
        // Z4 at 1M vectors costs a full index rebuild per ef point (~55 min at the measured rate), so it is
        // opt-in; --recall-only skips Z1-Z3 when only that point is wanted.
        bool recallOnly = args.Any(a => a.Equals("--recall-only", StringComparison.OrdinalIgnoreCase));
        int recallScale = ParseRecallScale(args);
        int[] recallEfPoints = ParseRecallEfPoints(args, recallScale > 100_000);

        // M and efConstruction are the build-side knobs; recall at a fixed M is expected to fall as N grows,
        // so a scale question is only answered by holding one of them and moving the other.
        int recallM = ParseRecallInt(args, "--recall-m=", 16);
        int recallEfConstruction = ParseRecallInt(args, "--recall-efc=", 200);

        if (!recallOnly)
        {

        // ── Z1: Index Build ──
        Console.WriteLine("━━━ Z1: Index Build ━━━");
        allResults["Z1_IndexBuild"] = RunIndexBuild();
        Console.WriteLine();

        // ── Z2: Search Latency (Top-K) ──
        Console.WriteLine("━━━ Z2: Search Latency (Top-K) ━━━");
        allResults["Z2_SearchLatency"] = RunSearchLatency();
        Console.WriteLine();

        // ── Z3: Search Throughput (QPS) ──
        Console.WriteLine("━━━ Z3: Search Throughput (QPS) ━━━");
        allResults["Z3_Throughput"] = RunThroughput();
        Console.WriteLine();

        }

        // ── Z4: Recall@K ──
        Console.WriteLine("━━━ Z4: Recall@K ━━━");
        allResults["Z4_Recall"] = RunRecall(recallScale, recallEfPoints, recallM, recallEfConstruction);
        Console.WriteLine();

        // Save JSON results
        var resultsDir = Path.Combine("results");
        Directory.CreateDirectory(resultsDir);
        var jsonPath = Path.Combine(resultsDir, $"sharpcoredb_hnsw_{DateTime.UtcNow:yyyyMMdd_HHmmss}.json");
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(allResults, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Results saved to: {jsonPath}");

        // ── Summary comparison table ──
        PrintComparisonTable(allResults);
    }

    // ══════════════════════════════════════════════════
    // Z1: Index Build — measure vectors/sec for build
    // ══════════════════════════════════════════════════
    static object RunIndexBuild()
    {
        int[] sizes = [1_000, 10_000, 100_000];
        const int Dimensions = 128;
        var results = new List<object>();

        foreach (var count in sizes)
        {
            Console.Write($"  {count:N0} vectors, {Dimensions}D ... ");
            var vectors = GenerateVectors(count, Dimensions, seed: 42);

            var config = new HnswConfig
            {
                Dimensions = Dimensions,
                DistanceFunction = DistanceFunction.Cosine,
                M = 16,
                EfConstruction = 200
            };
            var index = new HnswIndex(config);

            var memBefore = GC.GetTotalMemory(true);
            var sw = Stopwatch.StartNew();

            for (int i = 0; i < vectors.Length; i++)
                index.Add(i, vectors[i].AsSpan());

            sw.Stop();
            var memAfter = GC.GetTotalMemory(true);
            var throughput = count / sw.Elapsed.TotalSeconds;
            var memMB = (memAfter - memBefore) / (1024.0 * 1024.0);

            Console.WriteLine($"{throughput:N0} vec/sec, {sw.Elapsed.TotalSeconds:F2}s, {Math.Max(0, memMB):F1}MB");

            results.Add(new
            {
                Vectors = count,
                Dimensions,
                BuildTimeSec = Math.Round(sw.Elapsed.TotalSeconds, 3),
                ThroughputVecPerSec = (int)throughput,
                MemoryMB = Math.Round(Math.Max(0, memMB), 1)
            });
        }
        return results;
    }

    // ══════════════════════════════════════════════════
    // Z2: Search Latency — p50/p95/p99 per query
    // ══════════════════════════════════════════════════
    static object RunSearchLatency()
    {
        const int IndexSize = 100_000;
        const int Dimensions = 128;
        const int NumQueries = 1_000;
        int[] kValues = [10, 100];
        var results = new List<object>();

        Console.Write($"  Building index ({IndexSize:N0} vectors) ... ");
        var vectors = GenerateVectors(IndexSize, Dimensions, seed: 42);
        var index = BuildIndex(vectors, Dimensions);
        Console.WriteLine("done");

        var queryVectors = GenerateVectors(NumQueries, Dimensions, seed: 99);

        foreach (var k in kValues)
        {
            // Warmup
            for (int i = 0; i < 50; i++)
                index.Search(queryVectors[i % NumQueries].AsSpan(), k);

            var latencies = new double[NumQueries];
            for (int i = 0; i < NumQueries; i++)
            {
                var sw = Stopwatch.StartNew();
                index.Search(queryVectors[i].AsSpan(), k);
                sw.Stop();
                latencies[i] = sw.Elapsed.TotalMilliseconds;
            }

            Array.Sort(latencies);
            var p50 = latencies[(int)(NumQueries * 0.50)];
            var p95 = latencies[(int)(NumQueries * 0.95)];
            var p99 = latencies[(int)(NumQueries * 0.99)];
            var avg = latencies.Average();

            Console.WriteLine($"  K={k,-4} p50={p50:F3}ms  p95={p95:F3}ms  p99={p99:F3}ms  avg={avg:F3}ms");

            results.Add(new
            {
                K = k,
                IndexSize,
                Queries = NumQueries,
                P50ms = Math.Round(p50, 3),
                P95ms = Math.Round(p95, 3),
                P99ms = Math.Round(p99, 3),
                AvgMs = Math.Round(avg, 3)
            });
        }
        return results;
    }

    // ══════════════════════════════════════════════════
    // Z3: Throughput — queries per second (QPS)
    // ══════════════════════════════════════════════════
    static object RunThroughput()
    {
        const int IndexSize = 100_000;
        const int Dimensions = 128;
        const int K = 10;
        const int DurationSec = 10;
        int[] threadCounts = [1, 4, 8];
        var results = new List<object>();

        Console.Write($"  Building index ({IndexSize:N0} vectors) ... ");
        var vectors = GenerateVectors(IndexSize, Dimensions, seed: 42);
        var index = BuildIndex(vectors, Dimensions);
        Console.WriteLine("done");

        var queryVectors = GenerateVectors(1_000, Dimensions, seed: 99);

        foreach (var threads in threadCounts)
        {
            long totalQueries = 0;
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(DurationSec));

            var tasks = new Task[threads];
            for (int t = 0; t < threads; t++)
            {
                var tid = t;
                tasks[t] = Task.Run(() =>
                {
                    int local = 0;
                    var rng = new Random(tid);
                    // NOSONAR:S2245 - fixed-seed Random for reproducible benchmark data (non-security).
                    while (!cts.Token.IsCancellationRequested)
                    {
                        var q = queryVectors[rng.Next(queryVectors.Length)];
                        index.Search(q.AsSpan(), K);
                        local++;
                    }
                    Interlocked.Add(ref totalQueries, local);
                });
            }

            Task.WaitAll(tasks);
            cts.Dispose();
            var qps = totalQueries / (double)DurationSec;
            Console.WriteLine($"  {threads} threads: {qps:N0} QPS ({totalQueries:N0} queries in {DurationSec}s)");

            results.Add(new
            {
                Threads = threads,
                DurationSec,
                TotalQueries = totalQueries,
                QPS = (int)qps
            });
        }
        return results;
    }

    // ══════════════════════════════════════════════════
    // Z4: Recall@K — accuracy vs brute-force
    // ══════════════════════════════════════════════════
    static object RunRecall(int indexSize, int[] efSearchPoints, int m, int efConstruction)
    {
        const int Dimensions = 128;
        const int NumQueries = 100;
        const int K = 10;
        const int DefaultEfSearch = 50;

        // BENCHMARK_METHOD.md §Z4 specifies a recall/latency CURVE over ef_search, not one number at the
        // default. Measured 2026-12-03 with the single default point: 65.6 %, a figure that says more about
        // ef=50 than about the engine — nothing showed where the curve lands at a working ef, so the point
        // read as the engine's ceiling. The curve, and the scale, are now callers' arguments.


        Console.Write($"  Generating {indexSize:N0} vectors ... ");
        var vectors = GenerateVectors(indexSize, Dimensions, seed: 42);
        Console.WriteLine("done");

        var queryVectors = GenerateVectors(NumQueries, Dimensions, seed: 99);

        Console.Write("  Computing brute-force ground truth ... ");
        var groundTruth = new HashSet<long>[NumQueries];
        for (int q = 0; q < NumQueries; q++)
        {
            var distances = new (long Id, float Dist)[indexSize];
            for (int i = 0; i < indexSize; i++)
            {
                distances[i] = (i, CosineDistance(queryVectors[q], vectors[i]));
            }

            Array.Sort(distances, (a, b) => a.Dist.CompareTo(b.Dist));
            groundTruth[q] = new HashSet<long>(distances.Take(K).Select(d => d.Id));
        }

        Console.WriteLine("done");

        var curve = new List<object>(efSearchPoints.Length);

        // The headline cell is the default ef when the caller measured it, otherwise the first point that
        // was asked for — a run that does not include ef=50 must not print a 0,0 % "at ef=50" line.
        var headlineEf = efSearchPoints.Contains(DefaultEfSearch) ? DefaultEfSearch : efSearchPoints[0];
        var headlineRecall = 0.0;
        foreach (int efSearch in efSearchPoints)
        {
            Console.Write($"  Building index ({indexSize:N0} vectors, M={m}, efc={efConstruction}, ef={efSearch}) ... ");
            var index = BuildIndex(vectors, Dimensions, efSearch, m, efConstruction);
            Console.WriteLine("done");

            // Warm-up, so the first query of a point does not carry the JIT and tier ramp: each point's
            // p50 has to be comparable with the next point's (plan §5.3 — discard, then publish).
            for (int i = 0; i < 20; i++)
            {
                index.Search(queryVectors[i % NumQueries].AsSpan(), K);
            }

            var latencies = new double[NumQueries];
            var totalRecall = 0.0;
            for (int q = 0; q < NumQueries; q++)
            {
                var sw = Stopwatch.StartNew();
                var hnswResults = index.Search(queryVectors[q].AsSpan(), K);
                sw.Stop();
                latencies[q] = sw.Elapsed.TotalMilliseconds;

                var hnswIds = new HashSet<long>(hnswResults.Select(r => r.Id));
                totalRecall += (double)hnswIds.Intersect(groundTruth[q]).Count() / K;
            }

            var recall = totalRecall / NumQueries;
            Array.Sort(latencies);
            var p50 = latencies[(int)(NumQueries * 0.50)];
            var p99 = latencies[(int)((NumQueries - 1) * 0.99)];

            if (efSearch == headlineEf)
            {
                headlineRecall = recall;
            }

            Console.WriteLine($"  ef={efSearch,3}: Recall@{K} = {recall:P1}   p50={p50:F3}ms  p99={p99:F3}ms");
            curve.Add(new
            {
                EfSearch = efSearch,
                K,
                RecallPercent = Math.Round(recall * 100, 1),
                P50ms = Math.Round(p50, 3),
                P99ms = Math.Round(p99, 3)
            });
        }

        Console.WriteLine($"  Recall@{K} = {headlineRecall:P1} at ef={headlineEf} ({indexSize:N0} vectors, {NumQueries} queries)");

        var results = new List<object>
        {
            new
            {
                K,
                IndexSize = indexSize,
                Queries = NumQueries,
                EfSearch = headlineEf,
                RecallPercent = Math.Round(headlineRecall * 100, 1),
                RecallVsLatency = curve
            }
        };
        return results;
    }

    // ══════════════════════════════════════════════════
    // Comparison Table
    // ══════════════════════════════════════════════════
    static void PrintComparisonTable(Dictionary<string, object> results)
    {
        Console.WriteLine();
        Console.WriteLine("╔══════════════════════════════════════════════════════════════════════════╗");
        Console.WriteLine("║           SharpCoreDB HNSW vs Zvec (Alibaba) Comparison                ║");
        Console.WriteLine("╠══════════════════════════════════════════════════════════════════════════╣");
        Console.WriteLine("║                                                                        ║");
        Console.WriteLine("║  Zvec reference: alibaba/zvec (8.7K★), Proxima engine, C++/SIMD        ║");
        Console.WriteLine("║  Zvec claims: 'searches billions of vectors in milliseconds'           ║");
        Console.WriteLine("║  Zvec hardware: typically high-end server with AVX-512                  ║");
        Console.WriteLine("║                                                                        ║");
        Console.WriteLine("║  SharpCoreDB: pure C#/.NET 11, HNSW, tested on i7-10850H (AVX2)       ║");
        Console.WriteLine("║                                                                        ║");
        Console.WriteLine("║  NOTE: Zvec binary requires AVX-512 (not available on this CPU).       ║");
        Console.WriteLine("║  Zvec numbers below are from their published benchmarks on optimal HW. ║");
        Console.WriteLine("║  A direct same-hardware comparison was not possible.                   ║");
        Console.WriteLine("║                                                                        ║");
        Console.WriteLine("╠══════════════════════════════════════════════════════════════════════════╣");
        Console.WriteLine("║  Metric              │ SharpCoreDB (measured) │ Zvec (published)       ║");
        Console.WriteLine("╠═══════════════════════╪════════════════════════╪════════════════════════╣");
        Console.WriteLine("║  Language             │ C# / .NET 11 (AVX2+FMA)│ C++ / SIMD (AVX-512)   ║");
        Console.WriteLine("║  SIMD Distance Calc   │ ✅ System.Intrinsics   │ ✅ Native intrinsics   ║");
        Console.WriteLine("║  Index Algorithm      │ HNSW (M=16,ef=200)    │ Proxima (HNSW-based)   ║");
        Console.WriteLine("║  Platforms            │ Windows/Linux/macOS    │ Linux/macOS only       ║");
        Console.WriteLine("║  In-Process           │ ✅ Yes                │ ✅ Yes                 ║");
        Console.WriteLine("║  .NET Integration     │ ✅ Native             │ ❌ Python/C++ only     ║");
        Console.WriteLine("║  10M vec search (QPS) │ (see results above)   │ ~15,000+ QPS           ║");
        Console.WriteLine("║  Recall@10            │ (see results above)   │ 95%+ (typical HNSW)    ║");
        Console.WriteLine("╠══════════════════════════════════════════════════════════════════════════╣");
        Console.WriteLine("║  Key Differentiator: SharpCoreDB is a FULL DATABASE with SQL,          ║");
        Console.WriteLine("║  CRUD, transactions, AND vector search built-in. Zvec is a             ║");
        Console.WriteLine("║  dedicated vector-only engine optimized purely for similarity search.   ║");
        Console.WriteLine("╚══════════════════════════════════════════════════════════════════════════╝");
    }

    // ══════════════════════════════════════════════════
    // Helpers
    // ══════════════════════════════════════════════════
    /// <summary>
    /// Z4's index size: 10 000 by default, <c>--recall-1m</c> for the method document's 1M point, and
    /// <c>--recall-scale=N</c> for anything between the two — an intermediate scale is what separates a
    /// smooth scaling curve from a defect that only appears past some size.
    /// </summary>
    static int ParseRecallScale(string[] args)
    {
        foreach (var arg in args)
        {
            if (arg.Equals("--recall-1m", StringComparison.OrdinalIgnoreCase))
            {
                return 1_000_000;
            }

            if (arg.StartsWith("--recall-scale=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(arg["--recall-scale=".Length..], out var scale)
                && scale > 0)
            {
                return scale;
            }
        }

        return 10_000;
    }

    /// <summary>
    /// Z4's ef_search points: the §Z4 set for the 10k curve, and one point at a large scale because every
    /// point rebuilds the whole index. <c>--recall-ef=200,500</c> overrides both, so a scale question can
    /// be answered with two points on one build set instead of five.
    /// </summary>
    static int[] ParseRecallEfPoints(string[] args, bool singlePointDefault)
    {
        foreach (var arg in args)
        {
            if (!arg.StartsWith("--recall-ef=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var parsed = arg["--recall-ef=".Length..]
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(text => int.TryParse(text, out var ef) && ef > 0 ? ef : 0)
                .ToArray();

            if (parsed.Length > 0 && parsed.All(ef => ef > 0))
            {
                return parsed;
            }
        }

        return singlePointDefault ? [200] : [10, 50, 100, 200, 500];
    }

    /// <summary>One positive integer switch (<c>--name=value</c>), or the given default.</summary>
    static int ParseRecallInt(string[] args, string prefix, int defaultValue)
    {
        foreach (var arg in args)
        {
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(arg[prefix.Length..], out var value)
                && value > 0)
            {
                return value;
            }
        }

        return defaultValue;
    }

    static float[][] GenerateVectors(int count, int dimensions, int seed)
    {
        var random = new Random(seed);
        // NOSONAR:S2245 - fixed-seed Random for reproducible benchmark data (non-security).
        var vectors = new float[count][];
        for (int i = 0; i < count; i++)
        {
            vectors[i] = new float[dimensions];
            for (int j = 0; j < dimensions; j++)
                vectors[i][j] = (float)(random.NextDouble() * 2 - 1);

            // Normalize
            var mag = 0f;
            for (int j = 0; j < dimensions; j++)
                mag += vectors[i][j] * vectors[i][j];
            mag = MathF.Sqrt(mag);
            if (mag > 0)
                for (int j = 0; j < dimensions; j++)
                    vectors[i][j] /= mag;
        }
        return vectors;
    }

    static HnswIndex BuildIndex(float[][] vectors, int dimensions, int efSearch = 50, int m = 16, int efConstruction = 200)
    {
        var config = new HnswConfig
        {
            Dimensions = dimensions,
            DistanceFunction = DistanceFunction.Cosine,
            M = m,
            EfConstruction = efConstruction,
            EfSearch = efSearch
        };
        var index = new HnswIndex(config);
        for (int i = 0; i < vectors.Length; i++)
            index.Add(i, vectors[i].AsSpan());
        return index;
    }

    static float CosineDistance(float[] a, float[] b)
    {
        float dot = 0, magA = 0, magB = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            magA += a[i] * a[i];
            magB += b[i] * b[i];
        }
        return 1f - dot / (MathF.Sqrt(magA) * MathF.Sqrt(magB));
    }
}
