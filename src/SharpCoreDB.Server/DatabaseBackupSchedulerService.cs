// <copyright file="DatabaseBackupSchedulerService.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Tenancy;

namespace SharpCoreDB.Server;

/// <summary>
/// Takes scheduled full backups and applies retention (issue #612). A no-op unless <c>Server:Backups:Enabled</c> is
/// true, so a server that has not opted in never writes a backup. Each tick backs up every selected database (all
/// hosted databases when none are named) and then keeps only the newest <c>RetentionCount</c> per database.
/// </summary>
public sealed class DatabaseBackupSchedulerService(
    IOptions<ServerConfiguration> configuration,
    DatabaseBackupService backupService,
    DatabaseRegistry registry,
    ILogger<DatabaseBackupSchedulerService> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var backups = configuration.Value.Backups;
        if (!backups.Enabled)
        {
            logger.LogInformation("Scheduled backups are disabled (Server:Backups:Enabled = false).");
            return;
        }

        if (backups.IntervalMinutes <= 0)
        {
            logger.LogWarning("Scheduled backups are enabled but IntervalMinutes is {Minutes}; the scheduler is idle.", backups.IntervalMinutes);
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(backups.IntervalMinutes));
        logger.LogInformation(
            "Scheduled backups enabled: every {Minutes} min, retention keep={Keep} per database.",
            backups.IntervalMinutes,
            backups.RetentionCount);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                IEnumerable<string> names = backups.Databases.Count > 0
                    ? backups.Databases
                    : registry.DatabaseNames;

                foreach (var name in names)
                {
                    try
                    {
                        var info = await backupService.CreateAsync(name, stoppingToken).ConfigureAwait(false);
                        var pruned = backupService.Prune(name, backups.RetentionCount);
                        logger.LogInformation(
                            "Scheduled backup {Id} for '{Database}' ({Bytes} bytes); pruned {Pruned} older backup(s).",
                            info.Id,
                            name,
                            info.SizeBytes,
                            pruned.Count);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        // A failure for one database must not stop the scheduler; the next tick retries.
                        logger.LogError(ex, "Scheduled backup failed for '{Database}'.", name);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Host shutdown requested.
        }
    }
}
