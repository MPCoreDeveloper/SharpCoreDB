// <copyright file="SessionReaperService.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server;

/// <summary>
/// Periodically reaps expired sessions so the storage transaction an abandoned session opened is released
/// (issue #563).
/// <para>
/// <see cref="SessionManager.CleanupExpiredSessionsAsync"/> already existed but nothing scheduled it, so a
/// client that vanished without a <c>Disconnect</c> (crash, killed process, dropped network) was never reaped
/// and its transaction stayed open on the shared engine for the life of the process. This service gives the
/// sweep a caller. The rollback itself lives in <see cref="SessionManager.RemoveSessionAsync"/>, so every
/// removal path (this sweep, quota cleanup, REST, <c>Disconnect</c>) behaves identically.
/// </para>
/// </summary>
public sealed class SessionReaperService(
    SessionManager sessionManager,
    ILogger<SessionReaperService> logger) : BackgroundService
{
    /// <summary>How often the sweep runs.</summary>
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a session may be idle before it is reaped. Matches the 30-minute session timeout enforced
    /// by <see cref="SessionManager.ValidateSessionAsync"/>, so an abandoned client is reclaimed within the
    /// documented session lifetime instead of never.
    /// </summary>
    private static readonly TimeSpan SessionMaxAge = TimeSpan.FromMinutes(30);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepInterval);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await sessionManager
                        .CleanupExpiredSessionsAsync(SessionMaxAge, stoppingToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // A transient sweep failure must not stop the reaper; the next tick retries.
                    logger.LogError(ex, "Session reaper sweep failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Host shutdown requested.
        }
    }
}
