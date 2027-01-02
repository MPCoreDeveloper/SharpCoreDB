// <copyright file="AtomicFile.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.IO;
using System.Threading;

/// <summary>
/// Crash-safe whole-file replacement for the directory layout (issue #1289).
/// <para>
/// The new bytes are written to a temporary file in the same folder, flushed to disk, and the temporary file is
/// moved over the destination in one rename. A process killed at any point therefore leaves either the old file
/// or the new one — never an empty or half-written destination. <see cref="File.WriteAllBytes(string, byte[])"/>
/// truncates the destination first, which is how a kill during <c>meta.dat</c> serialization used to leave it at
/// 0 bytes and make the database refuse to open.
/// </para>
/// </summary>
internal static class AtomicFile
{
    private const int MoveAttempts = 20;

    /// <summary>
    /// Replaces <paramref name="path"/> with <paramref name="content"/> atomically: write + flush a sibling
    /// temporary file, then rename it over the destination.
    /// </summary>
    /// <param name="path">The destination file.</param>
    /// <param name="content">The complete new contents.</param>
    internal static void WriteAllBytes(string path, ReadOnlySpan<byte> content)
    {
        var fullPath = Path.GetFullPath(path);
        var temporaryPath = BuildTemporaryPath(fullPath);
        try
        {
            WriteAndFlush(temporaryPath, content);
            MoveOverwriting(temporaryPath, fullPath);
        }
        catch
        {
            TryDelete(temporaryPath);
            throw;
        }
    }

    /// <summary>
    /// Creates <paramref name="path"/> with <paramref name="content"/> only when it does not exist yet. The file
    /// either does not exist or holds the complete content; an existing file is kept.
    /// </summary>
    /// <param name="path">The destination file.</param>
    /// <param name="content">The complete new contents.</param>
    /// <returns><see langword="true"/> when the file was created; <see langword="false"/> when it already existed.</returns>
    internal static bool TryCreate(string path, ReadOnlySpan<byte> content)
    {
        var fullPath = Path.GetFullPath(path);
        var temporaryPath = BuildTemporaryPath(fullPath);
        try
        {
            WriteAndFlush(temporaryPath, content);
            try
            {
                File.Move(temporaryPath, fullPath);   // no overwrite: create-if-absent is one rename
                return true;
            }
            catch (IOException)
            {
                // The destination already exists (or could not be created): keep it and drop the temporary file.
                TryDelete(temporaryPath);
                return false;
            }
        }
        catch
        {
            TryDelete(temporaryPath);
            throw;
        }
    }

    private static void WriteAndFlush(string path, ReadOnlySpan<byte> content)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096);
        stream.Write(content);
        stream.Flush(flushToDisk: true);
    }

    private static void MoveOverwriting(string temporaryPath, string destination)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temporaryPath, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < MoveAttempts)
            {
                // A concurrent reader of the destination (a probe, an indexer) can hold it for a moment on
                // Windows, where MoveFileEx refuses to replace a file that is still open; retry briefly before
                // surfacing the failure. On Unix rename(2) does not need this path.
                Thread.Sleep(5);
            }
        }
    }

    private static string BuildTemporaryPath(string fullPath) =>
        fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Best effort: a leftover temporary file is never read as a database file.
        }
    }
}
