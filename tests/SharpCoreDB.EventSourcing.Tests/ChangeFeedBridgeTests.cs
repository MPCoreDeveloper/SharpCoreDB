// <copyright file="ChangeFeedBridgeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EventSourcing.Tests;

using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Client;
using SharpCoreDB.Interfaces;

/// <summary>
/// Tests for the Event Sourcing change-feed bridge (feature 025, issues #1251-#1253).
/// </summary>
public sealed class ChangeFeedBridgeTests
{
    [Fact]
    public void EventMapper_MapsOperationAndMetadataAndStreamId()
    {
        var record = new ChangeRecord(
            CommitSeq: 7,
            Database: "testdb",
            Table: "orders",
            Operation: "Insert",
            PrimaryKey: "42",
            OldValues: new Dictionary<string, string>(),
            NewValues: new Dictionary<string, string> { ["id"] = "42", ["status"] = "open" },
            SubscriptionId: "sub-1",
            ResyncRequired: false);

        var entry = ChangeFeedEventMapper.Map(record);
        Assert.Equal(ChangeFeedEventTypes.RowInserted, entry.EventType);
        Assert.Equal("changes:testdb:orders", ChangeFeedEventMapper.GetStreamId("testdb", "orders").Value);

        var payload = System.Text.Json.JsonSerializer.Deserialize<ChangeFeedEventPayload>(entry.Payload.Span);
        Assert.NotNull(payload);
        Assert.Equal(1, payload!.SchemaVersion);
        Assert.Equal(7, payload.CommitSeq);
        Assert.Equal("42", payload.PrimaryKey);
        Assert.Equal("open", payload.NewValues["status"]);

        var metadata = System.Text.Json.JsonSerializer.Deserialize<ChangeFeedEventMetadata>(entry.Metadata.Span);
        Assert.NotNull(metadata);
        Assert.Equal(7, metadata!.CommitSeq);
        Assert.Equal("Insert", metadata.Operation);
    }

    [Fact]
    public async Task SubscriberAdapter_AppendsCommittedTransactionBatchAndPersistsCheckpoint()
    {
        var source = new FakeChangeFeedSource(
        [
            Record(1, "orders", "Insert", "1"),
            Record(1, "orders", "Insert", "2"),
            Record(2, "orders", "Update", "1"),
        ]);
        var eventStore = new InMemoryEventStore();
        var checkpointStore = new InMemoryChangeFeedCheckpointStore();
        var adapter = new ChangeFeedSubscriberAdapter(source, eventStore, Options("orders-checkpoint"), checkpointStore);

        await adapter.RunAsync(TestContext.Current.CancellationToken);

        var streamId = ChangeFeedEventMapper.GetStreamId("testdb", "orders");
        var read = await eventStore.ReadStreamAsync(streamId, new EventReadRange(1, 100));
        Assert.Equal(3, read.Events.Count);
        Assert.Equal("TableRowInserted", read.Events[0].EventType);
        Assert.Equal("TableRowUpdated", read.Events[2].EventType);
        Assert.Equal(1, ChangeFeedEventMapper.ReadCommitSequence(read.Events[0]));
        Assert.Equal(2, ChangeFeedEventMapper.ReadCommitSequence(read.Events[2]));

        var checkpoint = await checkpointStore.GetAsync("orders-checkpoint");
        Assert.Equal(2, checkpoint?.LastCommitSeq);
        Assert.Equal(3, adapter.GetMetrics().EventsAppended);
        Assert.Equal(0, source.LastResumeCommitSeq);
    }

    [Fact]
    public async Task SubscriberAdapter_ResumeFromCheckpointSkipsReplayedSequences()
    {
        var checkpointStore = new InMemoryChangeFeedCheckpointStore();
        await checkpointStore.SaveAsync(new ChangeFeedCheckpoint("orders-checkpoint", 5, DateTimeOffset.UtcNow));
        var source = new FakeChangeFeedSource(
        [
            Record(5, "orders", "Insert", "1"),
            Record(6, "orders", "Update", "2"),
        ]);
        var eventStore = new InMemoryEventStore();
        var adapter = new ChangeFeedSubscriberAdapter(source, eventStore, Options("orders-checkpoint"), checkpointStore);

        await adapter.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(5, source.LastResumeCommitSeq);
        var read = await eventStore.ReadStreamAsync(ChangeFeedEventMapper.GetStreamId("testdb", "orders"), new EventReadRange(1, 100));
        Assert.Single(read.Events);
        Assert.Equal(6, ChangeFeedEventMapper.ReadCommitSequence(read.Events[0]));
        Assert.Equal(1, adapter.GetMetrics().DuplicatesSkipped);
        Assert.Equal(6, (await checkpointStore.GetAsync("orders-checkpoint"))?.LastCommitSeq);
    }

    [Fact]
    public async Task SubscriberAdapter_ResyncRequired_SignalsCallbackAndKeepsLiveEvents()
    {
        var source = new FakeChangeFeedSource(
        [
            new ChangeRecord(10, "testdb", "orders", "ResyncRequired", null, Empty, Empty, "sub", true),
            Record(11, "orders", "Insert", "3"),
        ]);
        var eventStore = new InMemoryEventStore();
        var adapter = new ChangeFeedSubscriberAdapter(source, eventStore, Options("orders-checkpoint"));
        long signalledSeq = 0;
        adapter.ResyncRequired += seq => signalledSeq = seq;

        await adapter.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(10, signalledSeq);
        Assert.True(adapter.GetMetrics().IsResyncRequired);
        Assert.Equal(1, adapter.GetMetrics().ResyncRequired);
        var read = await eventStore.ReadStreamAsync(ChangeFeedEventMapper.GetStreamId("testdb", "orders"), new EventReadRange(1, 100));
        Assert.Single(read.Events);
        Assert.Equal(11, ChangeFeedEventMapper.ReadCommitSequence(read.Events[0]));
    }

    [Fact]
    public async Task PersistentCheckpointStore_AfterReopen_LoadsPersistedCheckpoint()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"SharpCoreDB_ChangeFeedCheckpoint_{Guid.NewGuid():N}");
        await using (var database = OpenDatabase(databasePath))
        {
            var store = new SharpCoreDbChangeFeedCheckpointStore(database);
            await store.SaveAsync(new ChangeFeedCheckpoint("orders-checkpoint", 42, DateTimeOffset.UtcNow));
        }

        await using (var reopened = OpenDatabase(databasePath))
        {
            var store = new SharpCoreDbChangeFeedCheckpointStore(reopened);
            var checkpoint = await store.GetAsync("orders-checkpoint");
            Assert.Equal(42, checkpoint?.LastCommitSeq);
        }
    }

    private static ChangeFeedSubscriberOptions Options(string scope) => new()
    {
        Scope = scope,
        TableName = "orders",
    };

    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

    private static ChangeRecord Record(long commitSeq, string table, string operation, string primaryKey) => new(
        CommitSeq: commitSeq,
        Database: "testdb",
        Table: table,
        Operation: operation,
        PrimaryKey: primaryKey,
        OldValues: Empty,
        NewValues: new Dictionary<string, string> { ["id"] = primaryKey },
        SubscriptionId: "sub",
        ResyncRequired: false);

    private static IDatabase OpenDatabase(string path)
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<DatabaseFactory>();
        return factory.Create(path, "change-feed-checkpoint-password");
    }

    private sealed class FakeChangeFeedSource(IReadOnlyList<ChangeRecord> records) : ISharpCoreDbChangeFeedSource
    {
        public long LastResumeCommitSeq { get; private set; }

        public async IAsyncEnumerable<ChangeRecord> SubscribeAsync(
            string tableName,
            ChangeKinds kinds = ChangeKinds.All,
            string? predicate = null,
            IReadOnlyList<string>? columns = null,
            long resumeCommitSeq = 0,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastResumeCommitSeq = resumeCommitSeq;
            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return record;
            }
        }

        public IAsyncEnumerable<ChangeRecord> SubscribeQueryAsync(
            string query,
            ChangeKinds kinds = ChangeKinds.All,
            string? predicate = null,
            long resumeCommitSeq = 0,
            CancellationToken cancellationToken = default) =>
            SubscribeAsync(query, kinds, predicate, null, resumeCommitSeq, cancellationToken);
    }
}
