# OrderManagement.ChangeFeedDemo (persistent storage)

Demonstrates the optional Event Sourcing / CQRS bridge consuming server change notifications and persisting the
result in SharpCoreDB tables:

1. `ChangeFeedSubscriberAdapter` appends `ChangeRecord`s to `SharpCoreDbEventStore` and stores its resume token in
   `SharpCoreDbChangeFeedCheckpointStore` (both persist in the same SharpCoreDB database).
2. `ChangeFeedProjectionBridge` catches an `OrderActivityProjection` up from the event store and shows a full
   rebuild from commit sequence 2 with a persistent `SharpCoreDbProjectionCheckpointStore`.

```powershell
dotnet run --project Examples/EventSourcing/OrderManagement.ChangeFeedDemo
```

In a production deployment replace `SampleOrderChangeSource` with a connected `SharpCoreDBConnection`:

```csharp
var connection = new SharpCoreDBConnection(connectionString);
await connection.OpenAsync(ct);
var adapter = new ChangeFeedSubscriberAdapter(
    connection,
    new SharpCoreDbEventStore(database),
    new ChangeFeedSubscriberOptions { Scope = "orders-demo", TableName = "orders" },
    new SharpCoreDbChangeFeedCheckpointStore(database));
await adapter.RunAsync(ct);
```

See `docs/cqrs/CHANGE_FEED_BRIDGE.md` for mapping, idempotency, ordering, `ResyncRequired` and rebuild semantics.
