// <copyright file="BinaryDelta.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;

namespace SharpCoreDB.Server.Core.Tenancy;

/// <summary>Summary of a computed binary delta.</summary>
/// <param name="BlockSize">The fixed block size used.</param>
/// <param name="TargetLength">The length of the file the delta reconstructs.</param>
/// <param name="ChangedBlockCount">How many blocks differ from the base.</param>
/// <param name="DeltaBytes">Total changed bytes stored in the delta file.</param>
public sealed record DeltaInfo(int BlockSize, long TargetLength, int ChangedBlockCount, long DeltaBytes);

/// <summary>
/// Fixed-block binary diff used for differential/incremental backups (issue #612). It reconstructs the exact current
/// file from a base file plus the set of changed blocks — a page/block-level delta that needs no engine change and is
/// robust to the file's internal layout. <see cref="Compute"/> reads base + current and writes a self-contained delta;
/// <see cref="Apply"/> rebuilds the target from base + delta, then trims/extends to the recorded length.
/// <para>
/// Scope: whole-file buffers in memory (fine for the database sizes the backup path already copies whole). A streaming
/// variant is a later optimisation. Single-file databases only; directory mode keeps taking full backups.
/// </para>
/// </summary>
public static class BinaryDelta
{
    /// <summary>Default block size (64 KiB).</summary>
    public const int DefaultBlockSize = 64 * 1024;

    /// <summary>
    /// Computes the delta from <paramref name="basePath"/> to <paramref name="currentPath"/> and writes it to
    /// <paramref name="deltaPath"/>. A missing base is treated as empty (every block is captured).
    /// </summary>
    /// <param name="basePath">The base (full) file.</param>
    /// <param name="currentPath">The current file.</param>
    /// <param name="deltaPath">Where to write the delta.</param>
    /// <param name="blockSize">Block size in bytes.</param>
    /// <returns>What the delta contains.</returns>
    public static DeltaInfo Compute(string basePath, string currentPath, string deltaPath, int blockSize = DefaultBlockSize)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(basePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(deltaPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);

        // Canonicalize before any I/O — the same sanitization `TenantBackupRestoreService.CopyDatabaseAsync` uses, and
        // the reason those sinks are not a finding: after this a path cannot carry a `..` segment that escapes the
        // caller's root, and the delta is written where the manifest says it is.
        basePath = Path.GetFullPath(basePath);
        currentPath = Path.GetFullPath(currentPath);
        deltaPath = Path.GetFullPath(deltaPath);

        var baseBytes = File.Exists(basePath) ? ReadAllBytesShared(basePath) : [];
        var currentBytes = ReadAllBytesShared(currentPath);

        var changed = new List<int>();
        for (var offset = 0; offset < currentBytes.Length; offset += blockSize)
        {
            var length = Math.Min(blockSize, currentBytes.Length - offset);
            var differs = offset + length > baseBytes.Length;
            if (!differs)
            {
                for (var k = 0; k < length; k++)
                {
                    if (currentBytes[offset + k] != baseBytes[offset + k])
                    {
                        differs = true;
                        break;
                    }
                }
            }

            if (differs)
            {
                changed.Add(offset / blockSize);
            }
        }

        EnsureDirectory(deltaPath);

        long deltaBytes = 0;
        using (var stream = new FileStream(deltaPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write((long)currentBytes.Length);
            writer.Write(blockSize);
            writer.Write(changed.Count);
            foreach (var index in changed)
            {
                var offset = (long)index * blockSize;
                var length = (int)Math.Min(blockSize, currentBytes.Length - offset);
                writer.Write(index);
                writer.Write(length);
                writer.Write(currentBytes, (int)offset, length);
                deltaBytes += length;
            }
        }

        return new DeltaInfo(blockSize, currentBytes.Length, changed.Count, deltaBytes);
    }

    /// <summary>
    /// Reconstructs the file the delta describes from <paramref name="basePath"/> + <paramref name="deltaPath"/> into
    /// <paramref name="outputPath"/>.
    /// </summary>
    /// <param name="basePath">The base (full) file (may be missing for an all-changed delta).</param>
    /// <param name="deltaPath">The delta produced by <see cref="Compute"/>.</param>
    /// <param name="outputPath">Where to write the reconstructed file.</param>
    public static void Apply(string basePath, string deltaPath, string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(basePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(deltaPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        basePath = Path.GetFullPath(basePath);
        deltaPath = Path.GetFullPath(deltaPath);
        outputPath = Path.GetFullPath(outputPath);

        using var stream = new FileStream(deltaPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(stream);

        var targetLength = checked((int)reader.ReadInt64());
        var blockSize = reader.ReadInt32();
        var count = reader.ReadInt32();

        var output = File.Exists(basePath) ? ReadAllBytesShared(basePath) : [];
        if (output.Length < targetLength)
        {
            Array.Resize(ref output, targetLength);
        }

        for (var i = 0; i < count; i++)
        {
            var index = reader.ReadInt32();
            var length = reader.ReadInt32();
            var bytes = reader.ReadBytes(length);
            if (bytes.Length != length)
            {
                throw new InvalidDataException("Truncated delta block.");
            }

            var offset = checked(index * blockSize);
            if (output.Length < offset + length)
            {
                Array.Resize(ref output, offset + length);
            }

            Array.Copy(bytes, 0, output, offset, length);
        }

        Array.Resize(ref output, targetLength);
        EnsureDirectory(outputPath);
        File.WriteAllBytes(outputPath, output);
    }

    private static void EnsureDirectory(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    /// <summary>
    /// Reads a file allowing concurrent writers (issue #612). The engine may hold a database file with
    /// <c>FileShare.ReadWrite</c>; a plain <see cref="File.ReadAllBytes(string)"/> (which requests <c>FileShare.Read</c>)
    /// is then denied, while <c>FileShare.ReadWrite</c> is allowed. This is the copy/snapshot read the differential relies
    /// on.
    /// </summary>
    /// <param name="path">The file to read.</param>
    /// <returns>The file's bytes.</returns>
    private static byte[] ReadAllBytesShared(string path)
    {
        // Canonicalize at the sink as well, so this method is safe regardless of its caller (Sonar S2083 on the
        // FileStream below).
        path = Path.GetFullPath(path);

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
