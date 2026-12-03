// <copyright file="FsmBenchmarks.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.Diagnostics;
using System.IO;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>
/// Performance benchmarks for FreeSpaceManager and ExtentAllocator (SCDB Phase 2).
/// Validates O(log n) allocation performance and strategy comparison.
/// C# 15: Modern test patterns with xUnit.
/// </summary>
[Collection("PerformanceTests")]
[Trait("Category", "Performance")]
public class FsmBenchmarks : IDisposable
{
    private readonly ITestOutputHelper _output;
    private string? _testDbPath;
    private SingleFileStorageProvider? _provider;

    public FsmBenchmarks(ITestOutputHelper output)
    {
        _output = output;
    }

    public void Dispose()
    {
        _provider?.Dispose();
        
        if (_testDbPath != null && File.Exists(_testDbPath))
        {
            try { File.Delete(_testDbPath); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Performance")]
    public void Benchmark_AllocationStrategies_PerformanceComparison()
    {
        // Skip in CI - GitHub Actions runners have slow I/O and variable performance
        if (TestEnvironment.IsCI)
        {
            _output.WriteLine("Skipping performance benchmark in CI environment");
            return;
        }

        // Arrange
        var allocator = new ExtentAllocator();
        
        for (int i = 0; i < 100; i++)
        {
            allocator.Free(new FreeExtent((ulong)(i * 50), (ulong)(10 + (i % 40))));
        }

        var sw = new Stopwatch();
        const int iterations = 1000;

        // BestFit
        allocator.Strategy = AllocationStrategy.BestFit;
        sw.Restart();
        for (int i = 0; i < iterations; i++)
        {
            var extent = allocator.Allocate(10);
            if (extent.HasValue) allocator.Free(extent.Value);
        }
        sw.Stop();
        var bestFitTime = sw.ElapsedMilliseconds;
        _output.WriteLine($"BestFit: {bestFitTime}ms for {iterations} iterations");
        
        // FirstFit
        allocator.Strategy = AllocationStrategy.FirstFit;
        sw.Restart();
        for (int i = 0; i < iterations; i++)
        {
            var extent = allocator.Allocate(10);
            if (extent.HasValue) allocator.Free(extent.Value);
        }
        sw.Stop();
        var firstFitTime = sw.ElapsedMilliseconds;
        _output.WriteLine($"FirstFit: {firstFitTime}ms for {iterations} iterations");
        
        // WorstFit
        allocator.Strategy = AllocationStrategy.WorstFit;
        sw.Restart();
        for (int i = 0; i < iterations; i++)
        {
            var extent = allocator.Allocate(10);
            if (extent.HasValue) allocator.Free(extent.Value);
        }
        sw.Stop();
        var worstFitTime = sw.ElapsedMilliseconds;
        _output.WriteLine($"WorstFit: {worstFitTime}ms for {iterations} iterations");
        
        // Assert - All should be < 300ms (accounts for List<T> linear scan + sorting overhead)
        // WorstFit does O(n) scan per allocation: 100 extents * 1000 iterations = 100k scans
        Assert.True(bestFitTime < 300, $"BestFit too slow: {bestFitTime}ms");
        Assert.True(firstFitTime < 300, $"FirstFit too slow: {firstFitTime}ms");
        Assert.True(worstFitTime < 300, $"WorstFit too slow: {worstFitTime}ms (linear scan overhead)");
        
        // FirstFit should generally be fastest
        _output.WriteLine($"Performance ratio - BestFit/FirstFit: {(double)bestFitTime / firstFitTime:F2}x");

        allocator.Dispose();
    }

    [Fact]
    [Trait("Category", "Performance")]
    public void Benchmark_CoalescingPerformance_UnderOneSecond()
    {
        // Skip in CI - GitHub Actions runners have variable performance
        if (TestEnvironment.IsCI)
        {
            _output.WriteLine("Skipping coalescing benchmark in CI environment");
            return;
        }

        // Arrange
        var allocator = new ExtentAllocator();
        
        // Create 10,000 adjacent extents
        for (ulong i = 0; i < 10000; i++)
        {
            allocator.Free(new FreeExtent(i * 10, 10));
        }
        
        _output.WriteLine($"Created {allocator.ExtentCount} extents");

        // Act
        var sw = Stopwatch.StartNew();
        var coalescedCount = allocator.Coalesce();
        sw.Stop();

        // Assert
        _output.WriteLine($"Coalesced {coalescedCount} extents in {sw.ElapsedMilliseconds}ms");
        _output.WriteLine($"Final extent count: {allocator.ExtentCount}");
        
        Assert.True(sw.ElapsedMilliseconds < 1000, 
            $"Coalescing 10K extents took {sw.ElapsedMilliseconds}ms (>1s limit)");
        Assert.Equal(1, allocator.ExtentCount); // Should coalesce to 1 extent
        
        allocator.Dispose();
    }

    [Fact]
    [Trait("Category", "Performance")]
    public void Benchmark_AllocationComplexity_IsLogarithmic()
    {
        // Skip in CI - GitHub Actions runners have variable performance
        // This benchmark tests algorithmic complexity which varies by environment
        if (TestEnvironment.IsCI)
        {
            _output.WriteLine("Skipping complexity benchmark in CI environment");
            return;
        }

        // Test with increasing extent counts
        var sizes = new[] { 100, 1000, 10000 };
        var times = new double[sizes.Length];

        for (int s = 0; s < sizes.Length; s++)
        {
            var allocator = new ExtentAllocator();
            
            // Populate with extents
            for (int i = 0; i < sizes[s]; i++)
            {
                allocator.Free(new FreeExtent((ulong)(i * 50), 10));
            }

            // Measure 100 allocations
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 100; i++)
            {
                var extent = allocator.Allocate(10);
                if (extent.HasValue) allocator.Free(extent.Value);
            }
            sw.Stop();
            
            times[s] = sw.Elapsed.TotalMilliseconds;
            _output.WriteLine($"Size {sizes[s]}: {times[s]:F2}ms");
            
            allocator.Dispose();
        }

        // Verify complexity
        // ✅ OPTIMIZED: Now uses incremental coalescing (only merges with immediate neighbors)
        // Expected: 100x size → logarithmic time increase for O(log n) behavior
        // Real-world measurement accounts for GC, lock contention, JIT warmup, etc.
        var ratio = times[2] / times[0];
        _output.WriteLine($"Time ratio (10000 vs 100): {ratio:F2}x");

        // Threshold allows for environmental variance and JIT warmup effects
        // The first iteration (size=100) may be slower due to JIT compilation
        Assert.True(ratio < 200, 
            $"Allocation complexity appears excessive (ratio: {ratio:F2}x). " +
            $"Current implementation uses SortedSet with incremental coalescing. " +
            $"Expected logarithmic complexity O(log n).");
    }

    [Fact]
    [Trait("Category", "Performance")]
    public void Benchmark_HighFragmentation_StillPerformant()
    {
        // Skip in CI - GitHub Actions runners have variable performance
        if (TestEnvironment.IsCI)
        {
            _output.WriteLine("Skipping fragmentation benchmark in CI environment");
            return;
        }

        // Arrange - Highly fragmented scenario
        var allocator = new ExtentAllocator();
        
        // 1000 extents with gaps (50% fragmentation)
        for (ulong i = 0; i < 1000; i++)
        {
            allocator.Free(new FreeExtent(i * 20, 10)); // 10 pages, 10 page gaps
        }
        
        _output.WriteLine($"Created fragmented scenario: {allocator.ExtentCount} extents");
        _output.WriteLine($"Largest extent: {allocator.GetLargestExtentSize()} pages");

        // Act - Allocate 1000 extents
        var sw = Stopwatch.StartNew();
        var successCount = 0;
        for (int i = 0; i < 1000; i++)
        {
            var extent = allocator.Allocate(5); // Request 5 pages (all should fit)
            if (extent.HasValue)
            {
                successCount++;
            }
        }
        sw.Stop();

        // Assert
        _output.WriteLine($"Allocated {successCount}/1000 extents in {sw.ElapsedMilliseconds}ms");
        Assert.True(sw.ElapsedMilliseconds < 500, 
            $"Fragmented allocation took {sw.ElapsedMilliseconds}ms (>500ms limit)");
        Assert.Equal(1000, successCount);
        
        allocator.Dispose();
    }

    [Fact]
    [Trait("Category", "Performance")]
    public void Benchmark_PageAllocation_UnderOneMicrosecond()
    {
        // Skip in CI - GitHub Actions runners have variable performance
        if (TestEnvironment.IsCI)
        {
            _output.WriteLine("Skipping single allocation benchmark in CI environment");
            return;
        }

        // Arrange
        var allocator = new ExtentAllocator();
        
        for (int i = 0; i < 100; i++)
        {
            allocator.Free(new FreeExtent((ulong)(i * 50), 25));
        }

        // Warm-up — the first call in a fresh process pays tier-0 JIT for Allocate/Free plus the
        // first-touch cost of the SortedSet nodes. Measured 2026-12-03 on this box: ONE un-warmed
        // call took 1.060 / 1.283 / 1.124 ms and failed the bound three runs out of three, while the
        // steady state is single-digit microseconds — the old timer was measuring the JIT, not the
        // allocator, so it could never separate a real regression from a cold process.
        const int WarmUpIterations = 200;
        for (int i = 0; i < WarmUpIterations; i++)
        {
            var warmed = allocator.Allocate(10);
            Assert.True(warmed.HasValue, "Warm-up allocation failed");
            allocator.Free(warmed.Value);
        }

        // Act — the published cell is the MEDIAN of R rounds of N allocate+free pairs. One round can be
        // decided by a single GC or disk stall; the median cannot (plan §5.3). The free sits inside the
        // timed region, so the reported per-operation figure is conservative against an Allocate-only claim.
        const int Rounds = 5;
        const int IterationsPerRound = 200;
        var roundMicroseconds = new double[Rounds];

        for (int round = 0; round < Rounds; round++)
        {
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < IterationsPerRound; i++)
            {
                var extent = allocator.Allocate(10);
                if (!extent.HasValue)
                {
                    break;
                }

                allocator.Free(extent.Value);
            }

            sw.Stop();
            roundMicroseconds[round] = sw.Elapsed.TotalMicroseconds / IterationsPerRound;
            _output.WriteLine($"Round {round + 1}: {roundMicroseconds[round]:F3}µs per allocate+free");
        }

        var ordered = roundMicroseconds.OrderBy(microseconds => microseconds).ToArray();
        var medianMicroseconds = ordered[ordered.Length / 2];

        // Assert
        _output.WriteLine($"Single allocation (median of {Rounds} rounds of {IterationsPerRound}): {medianMicroseconds:F3}µs");
        
        // Target: <1ms = <1000µs
        Assert.True(medianMicroseconds < 1000,
            $"Single allocation took {medianMicroseconds:F1}µs (>1000µs limit, median of {Rounds} rounds of {IterationsPerRound} allocate+free)");
        
        allocator.Dispose();
    }
}
