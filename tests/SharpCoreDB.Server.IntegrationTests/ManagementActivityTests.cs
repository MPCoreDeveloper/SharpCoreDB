// <copyright file="ManagementActivityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Server.Core.Observability;
using Xunit;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #573: the server exposed health and Prometheus counters only, so Operate could not show what is executing,
/// which session is blocked, or what holds the transaction. <see cref="ManagementActivityRegistry"/> is the record the
/// REST endpoint <c>GET /api/v1/management/activity</c> renders; these cases pin what it may and may not say.
/// <para>
/// The registry is static and every gRPC and REST query records itself in it, so these cases run alone: run beside
/// the other classes, a query of theirs appeared in a snapshot asserted to hold one query, or none.
/// </para>
/// </summary>
[Collection(nameof(ManagementActivityTests))]
public sealed class ManagementActivityTests
{
    public ManagementActivityTests() => ManagementActivityRegistry.Reset();

    [Fact]
    public void Snapshot_WhileAQueryRuns_ListsItForTheWholeScope()
    {
        using (ManagementActivityRegistry.Begin("session-1", "testdb", "admin", "SELECT * FROM users"))
        {
            var activity = ManagementActivityRegistry.Snapshot(activeSessionCount: 3);

            var entry = Assert.Single(activity.ActiveQueries);
            Assert.Equal("session-1", entry.SessionId);
            Assert.Equal("testdb", entry.Database);
            Assert.Equal("admin", entry.User);
            Assert.Equal("SELECT * FROM users", entry.SqlPreview);
            Assert.Equal(3, activity.ActiveSessionCount);
            Assert.True(entry.ElapsedMs >= 0);
        }

        // The scope is what removes the entry: an idle server reports nothing.
        Assert.Empty(ManagementActivityRegistry.Snapshot(0).ActiveQueries);
    }

    [Fact]
    public void Snapshot_TruncatesALongStatement()
    {
        var sql = "SELECT " + new string('x', 500) + " FROM users";

        using (ManagementActivityRegistry.Begin("session-1", "testdb", "admin", sql))
        {
            var preview = Assert.Single(ManagementActivityRegistry.Snapshot(0).ActiveQueries).SqlPreview;

            Assert.Equal(ManagementActivityRegistry.PreviewLength + 1, preview.Length); // + the ellipsis
            Assert.EndsWith("…", preview, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Snapshot_FlattensAStatementToASingleLine()
    {
        using (ManagementActivityRegistry.Begin("session-1", "testdb", "admin", "SELECT *\r\nFROM users"))
        {
            Assert.Equal("SELECT * FROM users", Assert.Single(ManagementActivityRegistry.Snapshot(0).ActiveQueries).SqlPreview);
        }
    }

    [Fact]
    public void Snapshot_ReportsATransactionConflictWithItsHolder()
    {
        ManagementActivityRegistry.RecordTransactionConflict("blocked-session", "testdb", "writer", "holder-session");

        var conflict = Assert.Single(ManagementActivityRegistry.Snapshot(0).TransactionConflicts);

        Assert.Equal("blocked-session", conflict.SessionId);
        Assert.Equal("holder-session", conflict.BlockedBySession);
        Assert.Equal("testdb", conflict.Database);
    }

    [Fact]
    public void Snapshot_KeepsTheConflictQueueBounded()
    {
        for (int i = 0; i < ManagementActivityRegistry.MaxConflicts + 10; i++)
        {
            ManagementActivityRegistry.RecordTransactionConflict($"session-{i}", "testdb", "writer", "holder");
        }

        var conflicts = ManagementActivityRegistry.Snapshot(0).TransactionConflicts;

        Assert.Equal(ManagementActivityRegistry.MaxConflicts, conflicts.Count);
        // The newest are kept, the oldest are dropped.
        Assert.Equal($"session-{ManagementActivityRegistry.MaxConflicts + 9}", conflicts[^1].SessionId);
        Assert.DoesNotContain(conflicts, conflict => conflict.SessionId == "session-0");
    }

    [Fact]
    public void Snapshot_WithNoActivity_IsEmptyButWellFormed()
    {
        var activity = ManagementActivityRegistry.Snapshot(activeSessionCount: 2);

        Assert.Equal(2, activity.ActiveSessionCount);
        Assert.Empty(activity.ActiveQueries);
        Assert.Empty(activity.TransactionConflicts);
        Assert.NotEqual(default, activity.Timestamp);
    }
}

/// <summary>Runs <see cref="ManagementActivityTests"/> alone, after the tests that run in parallel.</summary>
[CollectionDefinition(nameof(ManagementActivityTests), DisableParallelization = true)]
public sealed class ManagementActivityCollection;
