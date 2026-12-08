// <copyright file="DirectoryBackupDeltaTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Server.Core.Tenancy;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>Issue #612: the per-file directory differential (mode-aware backup).</summary>
public sealed class DirectoryBackupDeltaTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "scdb-dirdelta-" + Guid.NewGuid().ToString("N"));

    public DirectoryBackupDeltaTests() => Directory.CreateDirectory(_root);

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
    public void Compute_ThenApply_ReconstructsTheDirectoryWithAddsChangesAndDeletes()
    {
        var baseDir = Directory.CreateDirectory(Path.Combine(_root, "base")).FullName;
        var curDir = Directory.CreateDirectory(Path.Combine(_root, "cur")).FullName;
        var deltaDir = Path.Combine(_root, "delta");
        var outDir = Path.Combine(_root, "out");

        File.WriteAllBytes(Path.Combine(baseDir, "a.bin"), Bytes(1, 5000));
        File.WriteAllBytes(Path.Combine(baseDir, "b.bin"), Bytes(2, 5000)); // deleted in current
        File.WriteAllBytes(Path.Combine(curDir, "a.bin"), Bytes(3, 5000));  // changed
        File.WriteAllBytes(Path.Combine(curDir, "c.bin"), Bytes(4, 5000));  // added

        var entries = DirectoryBackupDelta.Compute(baseDir, curDir, deltaDir);
        Assert.True(entries >= 2);

        DirectoryBackupDelta.Apply(baseDir, deltaDir, outDir);

        Assert.True(File.Exists(Path.Combine(outDir, "a.bin")));
        Assert.True(File.Exists(Path.Combine(outDir, "c.bin")));
        Assert.False(File.Exists(Path.Combine(outDir, "b.bin")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(curDir, "a.bin")), File.ReadAllBytes(Path.Combine(outDir, "a.bin")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(curDir, "c.bin")), File.ReadAllBytes(Path.Combine(outDir, "c.bin")));
    }

    [Fact]
    public void Compute_WithMissingBase_CapturesEveryFile()
    {
        var curDir = Directory.CreateDirectory(Path.Combine(_root, "cur2")).FullName;
        var deltaDir = Path.Combine(_root, "delta2");
        var outDir = Path.Combine(_root, "out2");
        var missingBase = Path.Combine(_root, "no-base");

        File.WriteAllBytes(Path.Combine(curDir, "x.bin"), Bytes(5, 100));

        DirectoryBackupDelta.Compute(missingBase, curDir, deltaDir);
        DirectoryBackupDelta.Apply(missingBase, deltaDir, outDir);

        Assert.Equal(File.ReadAllBytes(Path.Combine(curDir, "x.bin")), File.ReadAllBytes(Path.Combine(outDir, "x.bin")));
    }

    [Fact]
    public void Compute_WithNullOrEmptyArguments_Throws()
    {
        var cur = Directory.CreateDirectory(Path.Combine(_root, "cg")).FullName;
        var delta = Path.Combine(_root, "cgdelta");

        Assert.ThrowsAny<ArgumentException>(() => DirectoryBackupDelta.Compute(cur, string.Empty, delta));
        Assert.ThrowsAny<ArgumentException>(() => DirectoryBackupDelta.Compute(cur, cur, "  "));
    }

    [Fact]
    public void Apply_WithNullOrEmptyArguments_Throws()
    {
        var cur = Directory.CreateDirectory(Path.Combine(_root, "ag")).FullName;
        var delta = Path.Combine(_root, "agdelta");
        DirectoryBackupDelta.Compute(cur, cur, delta);

        Assert.ThrowsAny<ArgumentException>(() => DirectoryBackupDelta.Apply(cur, string.Empty, Path.Combine(_root, "ago")));
        Assert.ThrowsAny<ArgumentException>(() => DirectoryBackupDelta.Apply(cur, delta, string.Empty));
    }

    [Fact]
    public void Compute_RecordsDeletions_AndApplySkipsThem()
    {
        var baseDir = Directory.CreateDirectory(Path.Combine(_root, "dbase")).FullName;
        var curDir = Directory.CreateDirectory(Path.Combine(_root, "dcur")).FullName;
        var deltaDir = Path.Combine(_root, "ddelta");
        var outDir = Path.Combine(_root, "dout");
        File.WriteAllBytes(Path.Combine(baseDir, "gone.bin"), Bytes(7, 200));

        var entries = DirectoryBackupDelta.Compute(baseDir, curDir, deltaDir);
        Assert.Equal(1, entries);

        DirectoryBackupDelta.Apply(baseDir, deltaDir, outDir);
        Assert.False(File.Exists(Path.Combine(outDir, "gone.bin")));
    }

    [Fact]
    public void Compute_Subdirectories_AreReconstructed()
    {
        var baseDir = Directory.CreateDirectory(Path.Combine(_root, "sbase")).FullName;
        var curDir = Directory.CreateDirectory(Path.Combine(_root, "scur")).FullName;
        var deltaDir = Path.Combine(_root, "sdelta");
        var outDir = Path.Combine(_root, "sout");
        Directory.CreateDirectory(Path.Combine(curDir, "a"));
        Directory.CreateDirectory(Path.Combine(curDir, "b"));
        File.WriteAllBytes(Path.Combine(curDir, "a", "x.bin"), Bytes(8, 3000));
        File.WriteAllBytes(Path.Combine(curDir, "b", "y.bin"), Bytes(9, 3000));

        DirectoryBackupDelta.Compute(baseDir, curDir, deltaDir);
        DirectoryBackupDelta.Apply(baseDir, deltaDir, outDir);

        Assert.Equal(File.ReadAllBytes(Path.Combine(curDir, "a", "x.bin")), File.ReadAllBytes(Path.Combine(outDir, "a", "x.bin")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(curDir, "b", "y.bin")), File.ReadAllBytes(Path.Combine(outDir, "b", "y.bin")));
    }

    private static byte[] Bytes(int seed, int length)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
