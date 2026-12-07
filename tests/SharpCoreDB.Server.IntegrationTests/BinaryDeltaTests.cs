// <copyright file="BinaryDeltaTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Server.Core.Tenancy;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>Issue #612: the fixed-block binary diff/apply used for differential/incremental backups.</summary>
public sealed class BinaryDeltaTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "scdb-delta-" + Guid.NewGuid().ToString("N"));

    public BinaryDeltaTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Apply_ReconstructsTheCurrentFile()
    {
        var baseBytes = new byte[200_000];
        new Random(1).NextBytes(baseBytes);
        var currentBytes = (byte[])baseBytes.Clone();
        // Change two blocks and append a new one beyond the base length.
        currentBytes[10] ^= 0xFF;
        currentBytes[130_000] ^= 0xFF;

        var basePath = Write("base.bin", baseBytes);
        var currentPath = Write("current.bin", currentBytes);
        var deltaPath = Path.Combine(_root, "delta.bin");
        var outputPath = Path.Combine(_root, "out.bin");

        var info = BinaryDelta.Compute(basePath, currentPath, deltaPath, blockSize: 64 * 1024);
        BinaryDelta.Apply(basePath, deltaPath, outputPath);

        Assert.Equal(currentBytes.Length, info.TargetLength);
        Assert.True(info.ChangedBlockCount >= 2);
        Assert.Equal(currentBytes, File.ReadAllBytes(outputPath));
    }

    [Fact]
    public void Compute_WithNoChanges_ProducesAnEmptyDelta()
    {
        var bytes = new byte[100_000];
        new Random(2).NextBytes(bytes);

        var basePath = Write("base.bin", bytes);
        var currentPath = Write("current.bin", bytes);

        var info = BinaryDelta.Compute(basePath, currentPath, Path.Combine(_root, "d.bin"), blockSize: 32 * 1024);
        Assert.Equal(0, info.ChangedBlockCount);
        Assert.Equal(0, info.DeltaBytes);
    }

    [Fact]
    public void Apply_WithAGrownFile_CapturesTheNewBlocks()
    {
        var baseBytes = new byte[50_000];
        new Random(3).NextBytes(baseBytes);
        var currentBytes = new byte[150_000];
        new Random(4).NextBytes(currentBytes);
        Array.Copy(baseBytes, currentBytes, baseBytes.Length);

        var basePath = Write("base.bin", baseBytes);
        var currentPath = Write("current.bin", currentBytes);
        var deltaPath = Path.Combine(_root, "d.bin");
        var outputPath = Path.Combine(_root, "o.bin");

        BinaryDelta.Compute(basePath, currentPath, deltaPath, blockSize: 16 * 1024);
        BinaryDelta.Apply(basePath, deltaPath, outputPath);

        Assert.Equal(currentBytes, File.ReadAllBytes(outputPath));
    }

    [Fact]
    public void Compute_WithNullOrEmptyArguments_Throws()
    {
        var p = Write("a.bin", [1, 2, 3]);
        Assert.ThrowsAny<ArgumentException>(() => BinaryDelta.Compute(null!, p, Path.Combine(_root, "d.bin")));
        Assert.ThrowsAny<ArgumentException>(() => BinaryDelta.Compute(p, "", Path.Combine(_root, "d.bin")));
        Assert.ThrowsAny<ArgumentException>(() => BinaryDelta.Compute(p, p, "  "));
        Assert.ThrowsAny<ArgumentException>(() => BinaryDelta.Compute(p, p, Path.Combine(_root, "d.bin"), 0));
    }

    [Fact]
    public void Apply_WithNullOrEmptyArguments_Throws()
    {
        var p = Write("a.bin", [1]);
        var d = Path.Combine(_root, "d.bin");
        BinaryDelta.Compute(p, p, d);

        Assert.ThrowsAny<ArgumentException>(() => BinaryDelta.Apply(null!, d, Path.Combine(_root, "o.bin")));
        Assert.ThrowsAny<ArgumentException>(() => BinaryDelta.Apply(p, "", Path.Combine(_root, "o.bin")));
        Assert.ThrowsAny<ArgumentException>(() => BinaryDelta.Apply(p, d, ""));
    }

    [Fact]
    public void Compute_WithMissingBase_CapturesEveryBlockAndReconstructs()
    {
        var current = new byte[70_000];
        new Random(5).NextBytes(current);
        var missingBase = Path.Combine(_root, "no-such-base.bin");
        var currentPath = Write("current.bin", current);
        var deltaPath = Path.Combine(_root, "missing-base.delta");
        var outputPath = Path.Combine(_root, "missing-base.out");

        var info = BinaryDelta.Compute(missingBase, currentPath, deltaPath, blockSize: 16 * 1024);
        Assert.True(info.ChangedBlockCount > 0);

        BinaryDelta.Apply(missingBase, deltaPath, outputPath);

        Assert.Equal(current, File.ReadAllBytes(outputPath));
    }

    [Fact]
    public void Compute_ReportsExactDeltaBytes()
    {
        var bytes = new byte[100_000];
        new Random(6).NextBytes(bytes);
        var current = (byte[])bytes.Clone();
        current[0] ^= 0xFF;

        var basePath = Write("base.bin", bytes);
        var currentPath = Write("cur.bin", current);
        var info = BinaryDelta.Compute(basePath, currentPath, Path.Combine(_root, "d.bin"), blockSize: 16 * 1024);

        Assert.Equal(1, info.ChangedBlockCount);
        Assert.Equal(16 * 1024, info.DeltaBytes);
    }

    [Fact]
    public void Apply_WhenBaseIsLongerThanTarget_Truncates()
    {
        var baseBytes = new byte[80_000];
        new Random(7).NextBytes(baseBytes);
        var current = new byte[40_000];
        new Random(8).NextBytes(current);

        var basePath = Write("base.bin", baseBytes);
        var currentPath = Write("cur.bin", current);
        var deltaPath = Path.Combine(_root, "d.bin");
        var outputPath = Path.Combine(_root, "o.bin");

        BinaryDelta.Compute(basePath, currentPath, deltaPath, blockSize: 16 * 1024);
        BinaryDelta.Apply(basePath, deltaPath, outputPath);

        var outBytes = File.ReadAllBytes(outputPath);
        Assert.Equal(current.Length, outBytes.Length);
        Assert.Equal(current, outBytes);
    }

    [Fact]
    public void Apply_WithTruncatedDelta_Throws()
    {
        var bytes = new byte[40_000];
        new Random(9).NextBytes(bytes);
        var current = (byte[])bytes.Clone();
        current[0] ^= 0xFF;

        var basePath = Write("base.bin", bytes);
        var currentPath = Write("cur.bin", current);
        var deltaPath = Path.Combine(_root, "d.bin");
        BinaryDelta.Compute(basePath, currentPath, deltaPath, blockSize: 16 * 1024);

        var deltaBytes = File.ReadAllBytes(deltaPath);
        File.WriteAllBytes(deltaPath, deltaBytes[..^10]);

        Assert.ThrowsAny<Exception>(() => BinaryDelta.Apply(basePath, deltaPath, Path.Combine(_root, "o.bin")));
    }

    [Fact]
    public void Compute_CreatesMissingOutputDirectories()
    {
        var bytes = new byte[1000];
        new Random(10).NextBytes(bytes);
        var basePath = Write("base.bin", bytes);
        var currentPath = Write("cur.bin", bytes);
        var deltaPath = Path.Combine(_root, "nested", "sub", "d.bin");
        var outputPath = Path.Combine(_root, "nested2", "sub2", "o.bin");

        BinaryDelta.Compute(basePath, currentPath, deltaPath, blockSize: 512);
        Assert.True(File.Exists(deltaPath));

        BinaryDelta.Apply(basePath, deltaPath, outputPath);
        Assert.True(File.Exists(outputPath));
    }

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }
}
