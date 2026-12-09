// <copyright file="TempDatabaseFiles.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// Deletes the temporary database files a test created, including every sidecar the engine writes next to them
/// (<c>.wal</c>, <c>.vacuum.tmp</c>, <c>.backup</c>, …).
/// <para>
/// Why this exists: two storage classes collected their paths in a list but never implemented
/// <see cref="IDisposable"/>, so every run of the test suite left <b>37 <c>.scdb</c> files / ~120 MB</b> in
/// <c>%TEMP%</c> — measured by counting the files before and after three runs. A mutation-testing slice runs the suite
/// once per mutant, which is what filled the nightly runner's disk (the slices scored, then the runner could not write
/// its own log). One implementation, used by every class that creates a database in the temp directory, so a new test
/// cannot forget the sidecars or the delete itself.
/// </para>
/// <para>
/// A plain <c>File.Delete</c> is not enough here: a single-file database that a test already disposed can still hold a
/// memory-mapped handle until the finalizer runs, so the delete throws <see cref="IOException"/> and a best-effort
/// <c>catch</c> turns the leak into a silent one (that is exactly what the encryption and page-adapter classes did).
/// </para>
/// </summary>
/// creates a database in the temp directory, so a new test cannot forget the sidecars or the delete itself.
/// </para>
/// </summary>
internal static class TempDatabaseFiles
{
    /// <summary>
    /// Deletes each entry of <paramref name="paths"/> — the file or directory itself and every file whose name starts
    /// with it (the engine's sidecars, which are always <c>&lt;database path&gt; + suffix</c>). The names carry a GUID,
    /// so the prefix cannot match a neighbour's files.
    /// </summary>
    /// <param name="paths">The database paths the test registered for cleanup.</param>
    public static void DeleteAll(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            try
            {
                var full = Path.GetFullPath(path);
                var directory = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                {
                    continue;
                }

                foreach (var candidate in Directory.GetFiles(directory, Path.GetFileName(full) + "*"))
                {
                    TryDeleteFile(candidate);
                }

                if (Directory.Exists(full))
                {
                    Directory.Delete(full, recursive: true);
                }
            }
            catch (IOException)
            {
                // A leftover temp file must never fail a test.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        if (TryDeleteOnce(path))
        {
            return;
        }

        // A single-file database that was disposed in the test can still hold a memory-mapped handle until the
        // finalizer runs, which makes the delete fail with IOException on Windows. Collect once and retry: this is
        // test-only cleanup, and without it a run leaves a handful of locked files behind for every mutant.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        TryDeleteOnce(path);
    }

    private static bool TryDeleteOnce(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return true;
            }

            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
