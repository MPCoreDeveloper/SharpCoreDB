// <copyright file="AutoMaintenancePolicy.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.Storage;

/// <summary>
/// The outcome of evaluating whether automatic maintenance should run.
/// </summary>
public sealed record AutoVacuumDecision
{
    /// <summary>Gets whether maintenance should run.</summary>
    public required bool ShouldRun { get; init; }

    /// <summary>Gets the effective mode after large-file and guard adjustments.</summary>
    public required VacuumMode Mode { get; init; }

    /// <summary>Gets a stable diagnostic reason code.</summary>
    public required string Reason { get; init; }

    /// <summary>Gets the free disk bytes required before a Full VACUUM may start.</summary>
    public long RequiredHeadroomBytes { get; init; }

    /// <summary>Gets the free disk bytes observed for the database volume, when known.</summary>
    public long? FreeDiskBytes { get; init; }
}

/// <summary>
/// Shared safety policy for automatic VACUUM used by the single-file engine and <see cref="AutoMaintenanceService"/>.
/// </summary>
public static class AutoMaintenancePolicy
{
    /// <summary>Automatic maintenance ignores files below 16 MiB.</summary>
    public const long MinimumFileSizeBytes = 16L * 1024 * 1024;

    /// <summary>Automatic maintenance ignores runs with fewer than 1 MiB of free space.</summary>
    public const long MinimumWastedBytes = 1024L * 1024;

    /// <summary>Full VACUUM requires free disk space of at least twice the file size.</summary>
    public const int FullVacuumHeadroomMultiplier = 2;

    /// <summary>Files at or above 16 GiB use bounded Incremental mode instead of Full.</summary>
    public const long LargeFileThresholdBytes = 16L * 1024 * 1024 * 1024;

    /// <summary>Default time budget for automatic incremental work.</summary>
    public static readonly TimeSpan DefaultTimeBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Evaluates the guards for automatic maintenance.
    /// </summary>
    /// <param name="statistics">Current storage statistics.</param>
    /// <param name="options">Database options.</param>
    /// <param name="freeDiskBytes">Free bytes on the volume holding the database, or null when unknown.</param>
    /// <returns>The decision, including the effective mode and diagnostic reason.</returns>
    public static AutoVacuumDecision Evaluate(
        StorageStatistics statistics,
        DatabaseOptions options,
        long? freeDiskBytes)
    {
        ArgumentNullException.ThrowIfNull(statistics);
        ArgumentNullException.ThrowIfNull(options);

        if (statistics.TotalSize < MinimumFileSizeBytes)
        {
            return Skipped(options.AutoVacuumMode, "FileTooSmall", freeDiskBytes: freeDiskBytes);
        }

        if (statistics.FreeSpace < MinimumWastedBytes)
        {
            return Skipped(options.AutoVacuumMode, "WastedBytesTooLow", freeDiskBytes: freeDiskBytes);
        }

        if (statistics.FragmentationPercent < options.FragmentationThreshold)
        {
            return Skipped(options.AutoVacuumMode, "BelowFragmentationThreshold", freeDiskBytes: freeDiskBytes);
        }

        var mode = options.AutoVacuumMode;
        var reason = "FragmentationThresholdReached";
        if (mode == VacuumMode.Full && statistics.TotalSize >= LargeFileThresholdBytes)
        {
            mode = VacuumMode.Incremental;
            reason = "LargeFileDowngradedToIncremental";
        }

        long requiredHeadroom = 0;
        if (mode == VacuumMode.Full)
        {
            requiredHeadroom = checked(statistics.TotalSize * FullVacuumHeadroomMultiplier);
            if (freeDiskBytes is not { } available)
            {
                return new AutoVacuumDecision
                {
                    ShouldRun = false,
                    Mode = mode,
                    Reason = "DiskSpaceUnknown",
                    RequiredHeadroomBytes = requiredHeadroom,
                    FreeDiskBytes = null,
                };
            }

            if (available < requiredHeadroom)
            {
                return new AutoVacuumDecision
                {
                    ShouldRun = false,
                    Mode = mode,
                    Reason = "InsufficientDiskHeadroom",
                    RequiredHeadroomBytes = requiredHeadroom,
                    FreeDiskBytes = available,
                };
            }
        }

        return new AutoVacuumDecision
        {
            ShouldRun = true,
            Mode = mode,
            Reason = reason,
            RequiredHeadroomBytes = requiredHeadroom,
            FreeDiskBytes = freeDiskBytes,
        };
    }

    /// <summary>Gets the free disk bytes for the volume holding <paramref name="filePath"/>, or null when unknown.</summary>
    /// <param name="filePath">The database file path.</param>
    /// <returns>Free bytes, or null.</returns>
    public static long? GetFreeDiskBytes(string filePath)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(filePath));
            if (string.IsNullOrEmpty(root))
            {
                return null;
            }

            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static AutoVacuumDecision Skipped(VacuumMode mode, string reason, long? freeDiskBytes) => new()
    {
        ShouldRun = false,
        Mode = mode,
        Reason = reason,
        FreeDiskBytes = freeDiskBytes,
    };
}
