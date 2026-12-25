// <copyright file="PgNotifySqlTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #915, the SQL surface: which statements are LISTEN/UNLISTEN/NOTIFY (and the pg_notify function form), how a
/// channel is normalised (unquoted folds to lower case, quoted keeps its case, as PostgreSQL folds it) and how a
/// payload is unquoted, and what is left to the engine.
/// </summary>
public sealed class PgNotifySqlTests
{
    [Theory]
    [InlineData("LISTEN jobs", nameof(PgNotifyCommand.Listen), "jobs", "")]
    [InlineData("listen JOBS", nameof(PgNotifyCommand.Listen), "jobs", "")]
    [InlineData("  LISTEN jobs ; ", nameof(PgNotifyCommand.Listen), "jobs", "")]
    [InlineData("LISTEN \"Jobs\"", nameof(PgNotifyCommand.Listen), "Jobs", "")]
    [InlineData("LISTEN \"my channel\"", nameof(PgNotifyCommand.Listen), "my channel", "")]
    [InlineData("UNLISTEN jobs", nameof(PgNotifyCommand.Unlisten), "jobs", "")]
    [InlineData("UNLISTEN *", nameof(PgNotifyCommand.UnlistenAll), "*", "")]
    [InlineData("NOTIFY jobs", nameof(PgNotifyCommand.Notify), "jobs", "")]
    [InlineData("NOTIFY Jobs", nameof(PgNotifyCommand.Notify), "jobs", "")]
    [InlineData("NOTIFY jobs, 'hello world'", nameof(PgNotifyCommand.Notify), "jobs", "hello world")]
    [InlineData("NOTIFY jobs, 'it''s here'", nameof(PgNotifyCommand.Notify), "jobs", "it's here")]
    [InlineData("NOTIFY \"Jobs\", 'x'", nameof(PgNotifyCommand.Notify), "Jobs", "x")]
    [InlineData("SELECT pg_notify('jobs', 'payload')", nameof(PgNotifyCommand.NotifyFunction), "jobs", "payload")]
    [InlineData("SELECT pg_notify('jobs')", nameof(PgNotifyCommand.NotifyFunction), "jobs", "")]
    [InlineData("select PG_NOTIFY ( 'jobs' , 'p' )", nameof(PgNotifyCommand.NotifyFunction), "jobs", "p")]
    [InlineData("SELECT pg_notify('jobs', '')", nameof(PgNotifyCommand.NotifyFunction), "jobs", "")]
    public void TryParse_RecognisesTheStatements(string sql, string command, string channel, string payload)
    {
        Assert.True(PgNotifySql.TryParse(sql, out var call));

        Assert.Equal(Enum.Parse<PgNotifyCommand>(command), call.Command);
        Assert.Equal(channel, call.Channel);
        Assert.Equal(payload, call.Payload);
        Assert.Equal(command == nameof(PgNotifyCommand.NotifyFunction), call.ReturnsRows);
    }

    [Theory]
    [InlineData("LISTEN")]
    [InlineData("LISTEN 123")]
    [InlineData("LISTEN jobs extra")]
    [InlineData("UNLISTEN")]
    [InlineData("UNLISTEN * extra")]
    [InlineData("NOTIFY")]
    [InlineData("NOTIFY jobs 'payload'")]
    [InlineData("NOTIFY jobs, 42")]
    [InlineData("NOTIFY jobs, 'unterminated")]
    [InlineData("SELECT pg_notify(42)")]
    [InlineData("SELECT pg_notify($1)")]
    [InlineData("SELECT pg_notify()")]
    [InlineData("SELECT pg_notify('jobs') + 1")]
    [InlineData("SELECT pg_notify('jobs'), 1")]
    [InlineData("SELECT pg_notifyx('jobs')")]
    [InlineData("SELECT 1")]
    [InlineData("NOTIFYx jobs")]
    [InlineData("")]
    public void TryParse_LeavesEverythingElseToTheEngine(string sql)
    {
        Assert.False(PgNotifySql.TryParse(sql, out _));
    }
}
