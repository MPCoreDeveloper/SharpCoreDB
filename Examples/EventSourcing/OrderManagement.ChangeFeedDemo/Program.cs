// Persistent change-feed → event-store → projection demo for feature 025 (#1254).
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.Client;
using SharpCoreDB.EventSourcing;
using SharpCoreDB.Projections;

namespace OrderManagement.ChangeFeedDemo;

internal static class Program
{
    public static async Task Main()
    {
        var databasePath = Path.Combine(
    Path.GetTempPath(),
    "SharpCoreDB_ChangeFeedDemo",
    Guid.NewGuid().ToString("N"),
    "orders.db");
Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);

var services = new ServiceCollection();
services.AddSharpCoreDB();
await using var provider = services.BuildServiceProvider();
var database = provider.GetRequiredService<DatabaseFactory>().Create(databasePath, "demo-password");

try
{
    var eventStore = new SharpCoreDbEventStore(database);
    var feedCheckpoints = new SharpCoreDbChangeFeedCheckpointStore(database);
    var projectionCheckpoints = new SharpCoreDbProjectionCheckpointStore(database);
    var adapter = new ChangeFeedSubscriberAdapter(
        new SampleOrderChangeSource(),
        eventStore,
        new ChangeFeedSubscriberOptions
        {
            Scope = "orders-demo",
            TableName = "orders",
        },
        feedCheckpoints);

    await adapter.RunAsync();
    Console.WriteLine($"Appended {adapter.GetMetrics().EventsAppended} table-change events; checkpoint commit seq = {adapter.LastCommitSeq}.");

    var projection = new OrderActivityProjection();
    var bridge = new ChangeFeedProjectionBridge(eventStore, projectionCheckpoints);
    var result = await bridge.CatchUpAsync(
        projection,
        new ProjectionRunRequest("demo", "default", 1, 100));
    Console.WriteLine($"Projection caught up {result.ProcessedEvents} events (last global seq {result.LastGlobalSequence}).");

    // A full rebuild from commit sequence 2 resets the projection checkpoint and replays only newer changes.
    var rebuilt = new OrderActivityProjection();
    var rebuildResult = await bridge.RebuildAsync(rebuilt, "demo", "default", 100, fromCommitSequence: 2);
    Console.WriteLine($"Rebuild from commit seq 2 projected {rebuildResult.ProcessedEvents} events.");
    Console.WriteLine($"Persistent event store path: {databasePath}");
}
finally
{
    await database.DisposeAsync();
}
    }
}

sealed class SampleOrderChangeSource : ISharpCoreDbChangeFeedSource
{
    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

    public async IAsyncEnumerable<ChangeRecord> SubscribeAsync(
        string tableName,
        ChangeKinds kinds = ChangeKinds.All,
        string? predicate = null,
        IReadOnlyList<string>? columns = null,
        long resumeCommitSeq = 0,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ChangeRecord[] changes =
        [
            new(1, "demo", "orders", "Insert", "100", Empty, new Dictionary<string, string> { ["id"] = "100", ["status"] = "open" }, "demo-sub", false),
            new(2, "demo", "orders", "Update", "100", new Dictionary<string, string> { ["status"] = "open" }, new Dictionary<string, string> { ["status"] = "shipped" }, "demo-sub", false),
            new(2, "demo", "orders", "Insert", "101", Empty, new Dictionary<string, string> { ["id"] = "101", ["status"] = "open" }, "demo-sub", false),
        ];

        foreach (var change in changes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return change;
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

sealed class OrderActivityProjection : IProjection
{
    public string Name => "orders-activity";
    public int Processed { get; private set; }

    public Task ProjectAsync(
        EventEnvelope envelope,
        ProjectionExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Processed++;
        Console.WriteLine(
            $"  projected {context.DatabaseId}/{context.TenantId}: {envelope.EventType} " +
            $"stream={envelope.StreamId.Value} seq={envelope.Sequence} commit={ChangeFeedEventMapper.ReadCommitSequence(envelope)}");
        return Task.CompletedTask;
    }
}
