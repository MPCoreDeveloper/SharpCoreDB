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

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }
}
