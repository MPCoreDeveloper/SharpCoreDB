// <copyright file="BackupConfiguration.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>
/// Scheduled-backup and retention configuration (issue #612), bound from <c>Server:Backups</c>.
/// <para>
/// Disabled by default: a server that has not opted in never writes a backup. When enabled, the background scheduler
/// takes a full backup of each selected database every <see cref="IntervalMinutes"/> and then keeps only the newest
/// <see cref="RetentionCount"/> per database.
/// </para>
/// </summary>
public sealed class BackupConfiguration
{
    /// <summary>Gets whether scheduled backups are enabled. Default: <c>false</c>.</summary>
    public bool Enabled { get; init; }

    /// <summary>Gets how often a scheduled backup runs, in minutes. Default: 60.</summary>
    public int IntervalMinutes { get; init; } = 60;

    /// <summary>
    /// Gets how many backups to keep per database, newest first. <c>0</c> keeps every backup. Default: 7.
    /// </summary>
    public int RetentionCount { get; init; } = 7;

    /// <summary>Gets the databases to back up. Empty backs up every hosted database.</summary>
    public List<string> Databases { get; init; } = [];
}
