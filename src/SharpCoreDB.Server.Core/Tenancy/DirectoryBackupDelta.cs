// <copyright file="DirectoryBackupDelta.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace SharpCoreDB.Server.Core.Tenancy;

/// <summary>One per-file entry of a directory differential (issue #612).</summary>
/// <param name="RelativePath">The file path relative to the database directory.</param>
/// <param name="Deleted"><c>true</c> when the file existed in the base but not in the current directory.</param>
/// <param name="TargetLength">The reconstructed file length (0 when deleted).</param>
public sealed record DirectoryDeltaEntry(string RelativePath, bool Deleted, long TargetLength);

/// <summary>
/// Directory differential for a directory-mode database (issue #612): a per-file fixed-block delta over every file in
/// the database directory, reusing <see cref="BinaryDelta"/>. This is the mode-aware counterpart to a single-file delta
/// and lets the same backup feature cover both storage modes.
/// </summary>
public static class DirectoryBackupDelta
{
    private static readonly JsonSerializerOptions ManifestOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>
    /// Computes the delta from <paramref name="baseDirectory"/> to <paramref name="currentDirectory"/> into
    /// <paramref name="deltaDirectory"/> (writes <c>files.json</c> + a <c>delta/</c> tree).
    /// </summary>
    /// <param name="baseDirectory">The base full backup directory (may be missing).</param>
    /// <param name="currentDirectory">The live database directory.</param>
    /// <param name="deltaDirectory">Where to write the delta.</param>
    /// <returns>The number of entries (changed + deleted).</returns>
    public static int Compute(string baseDirectory, string currentDirectory, string deltaDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(deltaDirectory);

        // Canonicalize before any I/O (see BinaryDelta.Compute). The base may be absent — a full, all-changed delta —
        // but the current and delta directories never are.
        currentDirectory = Path.GetFullPath(currentDirectory);
        deltaDirectory = Path.GetFullPath(deltaDirectory);
        if (!string.IsNullOrWhiteSpace(baseDirectory))
        {
            baseDirectory = Path.GetFullPath(baseDirectory);
        }

        Directory.CreateDirectory(deltaDirectory);

        List<DirectoryDeltaEntry> entries = [];
        HashSet<string> currentFiles = new(StringComparer.OrdinalIgnoreCase);

        foreach (var file in Directory.EnumerateFiles(currentDirectory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(currentDirectory, file);
            currentFiles.Add(relative);

            var baseFile = Path.Combine(baseDirectory ?? string.Empty, relative);
            var deltaFile = DeltaPath(deltaDirectory, relative);
            var info = BinaryDelta.Compute(baseFile, file, deltaFile);
            entries.Add(new DirectoryDeltaEntry(relative, false, info.TargetLength));
        }

        if (!string.IsNullOrWhiteSpace(baseDirectory) && Directory.Exists(baseDirectory))
        {
            foreach (var baseFile in Directory.EnumerateFiles(baseDirectory, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(baseDirectory, baseFile);
                if (!currentFiles.Contains(relative))
                {
                    entries.Add(new DirectoryDeltaEntry(relative, true, 0));
                }
            }
        }

        File.WriteAllText(Path.Combine(deltaDirectory, "files.json"), JsonSerializer.Serialize(entries, ManifestOptions));
        return entries.Count;
    }

    /// <summary>
    /// Reconstructs the current directory from <paramref name="baseDirectory"/> + <paramref name="deltaDirectory"/> into
    /// <paramref name="outputDirectory"/>.
    /// </summary>
    /// <param name="baseDirectory">The base full backup directory.</param>
    /// <param name="deltaDirectory">The delta produced by <see cref="Compute"/>.</param>
    /// <param name="outputDirectory">Where to write the reconstructed directory.</param>
    public static void Apply(string baseDirectory, string deltaDirectory, string outputDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deltaDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        deltaDirectory = Path.GetFullPath(deltaDirectory);
        outputDirectory = Path.GetFullPath(outputDirectory);
        if (!string.IsNullOrWhiteSpace(baseDirectory))
        {
            baseDirectory = Path.GetFullPath(baseDirectory);
        }

        var json = File.ReadAllText(Path.Combine(deltaDirectory, "files.json"));
        var entries = JsonSerializer.Deserialize<List<DirectoryDeltaEntry>>(json, ManifestOptions) ?? [];

        Directory.CreateDirectory(outputDirectory);

        foreach (var entry in entries)
        {
            if (entry.Deleted)
            {
                continue;
            }

            var baseFile = Path.Combine(baseDirectory ?? string.Empty, entry.RelativePath);
            var deltaFile = DeltaPath(deltaDirectory, entry.RelativePath);
            var outputFile = Path.Combine(outputDirectory, entry.RelativePath);
            BinaryDelta.Apply(baseFile, deltaFile, outputFile);
        }
    }

    private static string DeltaPath(string deltaDirectory, string relativePath)
    {
        deltaDirectory = Path.GetFullPath(deltaDirectory);
        var path = Path.Combine(deltaDirectory, "delta", relativePath + ".bin");
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        return path;
    }
}
