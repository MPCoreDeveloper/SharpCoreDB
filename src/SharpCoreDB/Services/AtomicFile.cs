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
    private const int MoveAttempts = 60;
    private const int ReplaceFallbackAttempt = 20;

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

    /// <summary>
    /// Removes stale sibling temporary files left behind by a writer that was killed before its rename.
    /// Only names matching the <c>&lt;target&gt;.&lt;32 hex digits&gt;.tmp</c> shape this class creates are
    /// removed; other temporary files in the directory are left alone.
    /// </summary>
    /// <param name="directory">The database directory to clean.</param>
    internal static void CleanupStaleTemporaryFiles(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            foreach (var path in Directory.EnumerateFiles(directory, "*.tmp", SearchOption.TopDirectoryOnly))
            {
                if (IsAtomicTemporaryName(Path.GetFileName(path)))
                {
                    TryDelete(path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temporary file is harmless; opening the database must not fail because cleanup did.
        }
    }

    private static bool IsAtomicTemporaryName(string fileName)
    {
        const string Suffix = ".tmp";
        const int GuidLength = 32;
        if (!fileName.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int suffixStart = fileName.Length - Suffix.Length;
        int guidStart = suffixStart - GuidLength;
        if (guidStart <= 0 || fileName[guidStart - 1] != '.')
        {
            return false;
        }

        for (int i = guidStart; i < suffixStart; i++)
        {
            if (!char.IsAsciiHexDigit(fileName[i]))
            {
                return false;
            }
        }

        return true;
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
                // On Windows MoveFileEx refuses to replace a destination that another handle has open, even
                // when that handle allows delete sharing; ReplaceFile can swap it and leaves the open reader
                // on the old bytes (issue #1289 follow-up). Short-lived readers (a probe, an indexer) usually
                // release the file within the first few retries, so ReplaceFile is only tried after a short
                // grace period. A reader that never allows delete sharing still blocks both paths, so the
                // loop retries before surfacing the failure. On Unix rename(2) does not need this path.
                if (OperatingSystem.IsWindows() && attempt % ReplaceFallbackAttempt == 0 &&
                    TryReplaceOpenDestination(temporaryPath, destination))
                {
                    return;
                }

                Thread.Sleep(5);
            }
        }
    }

    private static bool TryReplaceOpenDestination(string temporaryPath, string destination)
    {
        try
        {
            File.Replace(temporaryPath, destination, destinationBackupFileName: null, ignoreMetadataErrors: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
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
