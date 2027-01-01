// <copyright file="ChangeFeedProjectionBridgeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Projections.Tests;

using SharpCoreDB.Client;
using SharpCoreDB.EventSourcing;

/// <summary>Tests for projection catch-up and rebuild from change-feed commit sequences (issue #1253).</summary>
public sealed class ChangeFeedProjectionBridgeTests
{
    [Fact]
    public async Task CatchUpFromCommitSequence_ProcessesOnlyMatchingEventsInOrder()
    {
        var eventStore = new InMemoryEventStore();
        await AppendChangeAsync(eventStore, 1, "orders", "Insert", "1");
        await AppendChangeAsync(eventStore, 2, "orders", "Update", "1");
        await AppendChangeAsync(eventStore, 3, "orders", "Delete", "1");
        var projection = new RecordingProjection();

        var bridge = new ChangeFeedProjectionBridge(eventStore, new InMemoryProjectionCheckpointStore());
        var result = await bridge.CatchUpAsync(
            projection,
            new ProjectionRunRequest("testdb", "default", 1, 100),
            fromCommitSequence: 2,
            TestContext.Current.CancellationToken);

        Assert.Equal(2, result.ProcessedEvents);
        Assert.Equal(["TableRowUpdated", "TableRowDeleted"], projection.EventTypes);
        Assert.Equal([2L, 3L], projection.CommitSequences);
    }

    [Fact]
    public async Task RebuildFromCommitSequence_ResetsCheckpointAndReplaysFromRequestedSequence()
    {
        var eventStore = new InMemoryEventStore();
        await AppendChangeAsync(eventStore, 1, "orders", "Insert", "1");
        await AppendChangeAsync(eventStore, 2, "orders", "Update", "1");
        var checkpointStore = new InMemoryProjectionCheckpointStore();
        await checkpointStore.SaveCheckpointAsync(
            new ProjectionCheckpoint("recording", "testdb", "default", 1, DateTimeOffset.UtcNow));
        var projection = new RecordingProjection();
        var bridge = new ChangeFeedProjectionBridge(eventStore, checkpointStore);

        var result = await bridge.RebuildAsync(
            projection,
            "testdb",
            "default",
            batchSize: 100,
            fromCommitSequence: 2,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, result.ProcessedEvents);
        Assert.Equal(["TableRowUpdated"], projection.EventTypes);
        var checkpoint = await checkpointStore.GetCheckpointAsync("recording", "testdb", "default");
        Assert.Equal(2, checkpoint?.GlobalSequence);
    }

    private static async Task AppendChangeAsync(
        IEventStore eventStore,
        long commitSeq,
        string table,
        string operation,
        string primaryKey)
    {
        var record = new ChangeRecord(
            commitSeq,
            "testdb",
            table,
            operation,
            primaryKey,
            new Dictionary<string, string>(),
            new Dictionary<string, string> { ["id"] = primaryKey },
            "sub",
            false);
        await eventStore.AppendEventAsync(
            ChangeFeedEventMapper.GetStreamId("testdb", table),
            ChangeFeedEventMapper.Map(record));
    }

    private sealed class RecordingProjection : IProjection
    {
        public string Name => "recording";
        public List<string> EventTypes { get; } = [];
        public List<long> CommitSequences { get; } = [];

        public Task ProjectAsync(
            EventEnvelope envelope,
            ProjectionExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EventTypes.Add(envelope.EventType);
            CommitSequences.Add(ChangeFeedEventMapper.ReadCommitSequence(envelope) ?? 0);
            return Task.CompletedTask;
        }
    }
}
