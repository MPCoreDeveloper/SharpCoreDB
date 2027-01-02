# Event sourcing and CQRS with SharpCoreDB: worked examples

**Scope:** SharpCoreDB 2.3.24, embedded (in-process) plus server-mode integration notes.

This is the companion to [Calling external APIs without holding a transaction](EXTERNAL_API_TRANSACTIONS.md).
The outbox guide owns the external side effect. This guide owns the write history: append-only event
streams, optimistic concurrency, snapshots, read-model projections and the event-to-outbox bridge.

## 1. What each package owns

| Package | Responsibility | Does **not** do |
|---|---|---|
| `SharpCoreDB.EventSourcing` | Append-only per-stream events, a global ordered feed, persistent `SharpCoreDbEventStore`, snapshots, expected-version conditional appends, read-side upcasting | Dispatch commands, build read models, deliver messages |
| `SharpCoreDB.Projections` | Consume the global event feed into read models, inline or background workers, durable checkpoints, OpenTelemetry metrics | Store event streams |
| `SharpCoreDB.CQRS` | Command contracts/handlers, `AggregateRoot` pending domain events, in-memory/persistent outbox, retry/dead-letter, hosted worker, event-to-outbox bridge | Persist event streams, execute projections |
| `SharpCoreDB.Server` | Hosts databases and sessions over gRPC, PostgreSQL wire and HTTPS | References the three packages above; the application owns event/outbox transactions over a client session or a dedicated embedded store |

A plain table is still the right choice for current-state CRUD. Event sourcing pays for itself when you need a
complete audit trail, point-in-time reconstruction, multiple read models, or replayable side effects. CQRS
(command/query split) and the outbox can be adopted independently of event sourcing; the four combinations are
summarised in §2.

## 2. Decision guide

| Option | When it fits | What it costs |
|---|---|---|
| Current-state table (`INSERT`/`UPDATE`/`DELETE`) | CRUD, simple reporting, no audit/replay requirement | No history; overwritten state is unrecoverable |
| Event-sourced aggregate | Auditable lifecycle, reconstruction, temporal queries, multiple projections | Append-only growth; snapshots and versioning become your responsibility |
| CQRS read model with projections | Read shapes differ from write invariants; independent scaling/rebuild | Projection lag; **at-least-once** processing, so projections must be idempotent |
| CQRS + event sourcing + outbox | Commands append domain events and must also trigger external side effects | A dispatcher must run; outbox delivery is at-least-once and needs an idempotency key at the vendor |
| Event sourcing without outbox | Events are consumed only inside the same process | No external delivery guarantee once the process dies |

## 3. Case 1: persistent event-sourced order aggregate (embedded)

### 3.1 Install and open the stores

```bash
dotnet add package SharpCoreDB --version 2.3.24
dotnet add package SharpCoreDB.EventSourcing --version 2.3.24
dotnet add package SharpCoreDB.CQRS --version 2.3.24
dotnet add package SharpCoreDB.Projections --version 2.3.24
```

```csharp
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.EventSourcing;
using SharpCoreDB.Interfaces;

var services = new ServiceCollection();
services.AddSharpCoreDB();
var provider = services.BuildServiceProvider();
var factory = provider.GetRequiredService<DatabaseFactory>();

var db = factory.Create("orders.scdb", "change-me");
var eventStore = new SharpCoreDbEventStore(db);              // creates event + snapshot tables on first use
```

`SharpCoreDbEventStore` creates `scdb_event_store_events` (or the table name you pass) and its own snapshot
table `scdb_event_store_events_snapshots` (or `<tableName>_snapshots`) on first use. Its
`SaveSnapshotAsync`/`LoadSnapshotAsync` methods — and therefore `LoadWithSnapshotAsync`,
`ApplySnapshotPolicyAsync` and the examples below — read and write that event-store snapshot table, so no
separate snapshot-store instance is needed for this flow. `SharpCoreDbSnapshotStore` is the standalone
`ISnapshotStore` implementation backed by the separate `scdb_snapshots` table for applications that inject an
`ISnapshotStore` into their own snapshot pipeline. The persistent event store calls `Flush()`/`ForceSave()` per
append, so an acknowledged event survives a restart. `InMemoryEventStore` and `InMemorySnapshotStore` implement
the same contracts for tests and lightweight scenarios.

### 3.2 Define events and an aggregate

```csharp
using System.Text.Json;
using SharpCoreDB.CQRS;
using SharpCoreDB.EventSourcing;

public sealed record OrderCreated(string OrderId, string CustomerId, decimal Total);
public sealed record OrderConfirmed(string OrderId);
public sealed record OrderShipped(string OrderId, string TrackingNumber);

public sealed class OrderAggregate : AggregateRoot
{
    public string OrderId { get; private set; } = string.Empty;
    public string CustomerId { get; private set; } = string.Empty;
    public decimal Total { get; private set; }
    public bool Confirmed { get; private set; }
    public bool Shipped { get; private set; }

    private OrderAggregate() { }

    public static OrderAggregate Create(string orderId, string customerId, decimal total)
    {
        var order = new OrderAggregate();
        order.Apply(new OrderCreated(orderId, customerId, total));
        order.RaiseEventPersisted(new OrderCreated(orderId, customerId, total));
        return order;
    }

    public void Confirm()
    {
        if (Confirmed) throw new InvalidOperationException("Order is already confirmed.");
        if (Total <= 0) throw new InvalidOperationException("Cannot confirm an empty order.");
        var evt = new OrderConfirmed(OrderId);
        Apply(evt);
        RaiseEventPersisted(evt);
    }

    public void Ship(string trackingNumber)
    {
        if (!Confirmed) throw new InvalidOperationException("Confirm the order before shipping.");
        var evt = new OrderShipped(OrderId, trackingNumber);
        Apply(evt);
        RaiseEventPersisted(evt);
    }

    public static OrderAggregate FromEvents(IReadOnlyList<EventEnvelope> events)
    {
        var order = new OrderAggregate();
        order.Rehydrate(events);
        return order;
    }

    public static OrderAggregate FromSnapshot(ReadOnlyMemory<byte> data)
    {
        var order = new OrderAggregate();
        order.RestoreFromSnapshot(data, version: 0);
        return order;
    }

    public override bool SupportsSnapshots => true;

    public override ReadOnlyMemory<byte>? CreateSnapshot() =>
        JsonSerializer.SerializeToUtf8Bytes(new OrderSnapshot(
            OrderId, CustomerId, Total, Confirmed, Shipped, Version));

    public override void RestoreFromSnapshot(ReadOnlyMemory<byte> snapshotData, long version)
    {
        var snapshot = JsonSerializer.Deserialize<OrderSnapshot>(snapshotData.Span)
            ?? throw new InvalidOperationException("Invalid order snapshot.");
        OrderId = snapshot.OrderId;
        CustomerId = snapshot.CustomerId;
        Total = snapshot.Total;
        Confirmed = snapshot.Confirmed;
        Shipped = snapshot.Shipped;
        Version = snapshot.Version > 0 ? snapshot.Version : version;
    }

    protected override void ApplyEnvelope(EventEnvelope envelope)
    {
        switch (envelope.EventType)
        {
            case nameof(OrderCreated):
                Apply(JsonSerializer.Deserialize<OrderCreated>(envelope.Payload.Span)!);
                break;
            case nameof(OrderConfirmed):
                Apply(JsonSerializer.Deserialize<OrderConfirmed>(envelope.Payload.Span)!);
                break;
            case nameof(OrderShipped):
                Apply(JsonSerializer.Deserialize<OrderShipped>(envelope.Payload.Span)!);
                break;
            default:
                throw new InvalidOperationException($"Unknown event type '{envelope.EventType}'.");
        }
    }

    private void Apply(OrderCreated evt)
    {
        OrderId = evt.OrderId;
        CustomerId = evt.CustomerId;
        Total = evt.Total;
    }

    private void Apply(OrderConfirmed _) => Confirmed = true;

    private void Apply(OrderShipped evt) => Shipped = true;

    private void RaiseEventPersisted<T>(T evt) where T : notnull
    {
        RaiseEvent(
            typeof(T).Name,
            JsonSerializer.SerializeToUtf8Bytes(evt),
            ReadOnlyMemory<byte>.Empty);
    }

    private sealed record OrderSnapshot(
        string OrderId,
        string CustomerId,
        decimal Total,
        bool Confirmed,
        bool Shipped,
        long Version);
}
```

`RaiseEvent` increments `AggregateRoot.Version` and adds an `EventAppendEntry` to `PendingEvents`; it does not
write to the database and does not apply state for you. `Rehydrate` applies envelopes and sets `Version` to the
last persisted sequence. Keeping `Apply` idempotent/order-dependent only on events is the event-sourcing rule.

### 3.3 Load, execute a command, append with optimistic concurrency

```csharp
public static async Task<ConditionalAppendResult> ExecuteAsync(
    IEventStore eventStore,
    OrderAggregate order,
    EventStreamId streamId,
    long expectedVersion,
    CancellationToken ct = default)
{
    // expectedVersion is the stream length the aggregate was loaded at (0 for a new stream).
    var result = await eventStore.TryAppendEventsAsync(
        streamId,
        expectedVersion,
        order.PendingEvents,
        ct);

    if (result.Success)
    {
        order.ClearPendingEvents();          // persisted: pending list can be dropped
    }
    return result;
}
```

Load the aggregate before the command:

```csharp
var streamId = new EventStreamId("ORDER-001");
var loaded = await eventStore.LoadWithSnapshotAsync(
    streamId,
    OrderAggregate.FromEvents,
    OrderAggregate.FromSnapshot,
    replayFromSnapshot: (aggregate, events) => { aggregate.Rehydrate(events); return aggregate; },
    cancellationToken: ct);

var order = loaded.Aggregate;                 // empty aggregate when the stream is new
var expectedVersion = loaded.Version;         // 0 for a new stream
order.Confirm();                              // may throw on a business-rule violation

var appended = await ExecuteAsync(eventStore, order, streamId, expectedVersion, ct);
if (!appended.Success)
{
    // Another writer appended first. appended.ActualVersion is the length now stored.
    // Reload or retry the command; nothing from this attempt was written.
    Console.WriteLine($"Conflict: expected {appended.ExpectedVersion}, actual {appended.ActualVersion}");
}
```

`ExpectedVersion.NoStream` (0) enforces creation of a new stream; `ExpectedVersion.Any` (-1) skips the check for
legacy unconditional appends. The persistent store serialises appends under its own write lock, and the
version check is atomic with the batch insert — a stale writer receives `Success = false` and an empty
`Results` list, with no partial stream. Conflict handling is application-defined: reload and re-run the
command, or return a concurrency error to the caller.

### 3.4 Snapshots

Snapshots are derived state: events remain the source of truth. `SnapshotPolicy(EveryNEvents: 50)` is a
convenience hook; save a snapshot after a conditional append using the stream length as its version:

```csharp
var policy = new SnapshotPolicy(EveryNEvents: 50);
var snapshotCreated = await eventStore.ApplySnapshotPolicyAsync(
    streamId,
    policy,
    streamLength => new EventSnapshot(
        streamId,
        streamLength,
        order.CreateSnapshot()!.Value,
        DateTimeOffset.UtcNow),
    ct);
```

On the next load, `LoadWithSnapshotAsync` reads the latest snapshot at or below the requested `version`, calls
`FromSnapshot`, then reads only events after the snapshot sequence and replays them with `Rehydrate`. Pass an
upper bound (`version: 10`) for a point-in-time query. Snapshot writes are not part of the event append
transaction; a crash between the two simply leaves a slightly older snapshot, and the next load replays the
missing events — never a correctness loss.

### 3.5 Reopen and replay

```csharp
await db.DisposeAsync();
var reopenedDb = factory.Create("orders.scdb", "change-me");
var reopenedStore = new SharpCoreDbEventStore(reopenedDb);
var stream = await reopenedStore.ReadStreamAsync(streamId, new EventReadRange(1, long.MaxValue));
var rebuilt = OrderAggregate.FromEvents(stream.Events);
Console.WriteLine($"{rebuilt.OrderId}: {rebuilt.Confirmed} / {rebuilt.Shipped} at version {rebuilt.Version}");
```

`ReadAllAsync(fromGlobalSequence, limit)` returns events across all streams in global order for projections and
catch-up. `ReadStreamAsync` is per-stream and ordered by `stream_sequence`.

## 4. Case 2: CQRS read model with Projections

### 4.1 Implement a projection

```csharp
using System.Globalization;
using SharpCoreDB.Projections;

public sealed class OrderSummaryProjection(IDatabase db) : IProjection
{
    public string Name => nameof(OrderSummaryProjection);

    public Task ProjectAsync(
        EventEnvelope envelope,
        ProjectionExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stream = envelope.StreamId.Value;

        switch (envelope.EventType)
        {
            case nameof(OrderCreated):
                var created = JsonSerializer.Deserialize<OrderCreated>(envelope.Payload.Span)!;
                // Delete + insert makes replay of this batch idempotent.
                db.ExecuteBatchSQL([
                    $"DELETE FROM order_summaries WHERE order_id = '{Escape(stream)}'",
                    $"INSERT INTO order_summaries VALUES ('{Escape(stream)}', '{Escape(created.CustomerId)}', " +
                    $"{created.Total.ToString(CultureInfo.InvariantCulture)}, 'Created', {envelope.GlobalSequence})"
                ]);
                break;
            case nameof(OrderConfirmed):
                db.ExecuteSQL(
                    $"UPDATE order_summaries SET status = 'Confirmed', last_global_sequence = {envelope.GlobalSequence} " +
                    $"WHERE order_id = '{Escape(stream)}'");
                break;
            case nameof(OrderShipped):
                var shipped = JsonSerializer.Deserialize<OrderShipped>(envelope.Payload.Span)!;
                db.ExecuteSQL(
                    $"UPDATE order_summaries SET status = 'Shipped', tracking = '{Escape(shipped.TrackingNumber)}', " +
                    $"last_global_sequence = {envelope.GlobalSequence} WHERE order_id = '{Escape(stream)}'");
                break;
        }
        return Task.CompletedTask;
    }

    private static string Escape(string value) => value.Replace("'", "''", StringComparison.Ordinal);
}
```

Create the read table before the first run, for example
`CREATE TABLE order_summaries (order_id TEXT PRIMARY KEY, customer_id TEXT, total REAL, status TEXT, tracking TEXT, last_global_sequence LONG)`.
A projection should make each `ProjectAsync` idempotent: the runner checkpoints after it has applied a batch,
so a crash between the projection write and the checkpoint save replays that batch at least once. In this
shape replay re-runs `OrderCreated`'s delete + insert and then re-applies each later event in order; keying
every read row by stream/aggregate (or by global sequence) makes replay safe. In production, parameterise the
values or use the `Database`/`Table` API rather than string literals for arbitrary user input.

### 4.2 Run inline or in the background

```csharp
using SharpCoreDB.Projections;

var checkpointStore = new SharpCoreDbProjectionCheckpointStore(db);
var runner = new InlineProjectionRunner(checkpointStore);
var result = await runner.RunAsync(
    eventStore,
    new OrderSummaryProjection(db),
    new ProjectionRunRequest(DatabaseId: "orders", TenantId: "tenant-a", FromGlobalSequence: 1, BatchSize: 100),
    ct);
Console.WriteLine($"Projected {result.ProcessedEvents} events, checkpoint {result.LastGlobalSequence}");
```

`InlineProjectionRunner` reads the checkpoint for `(projection.Name, DatabaseId, TenantId)`, asks the event
store for the next global batch, calls `ProjectAsync` for each envelope, then saves the last global sequence.
For a continuous worker use `BackgroundProjectionWorker.RunAsync(eventStore, projections, databaseId,
tenantId)`, or register the hosted service:

```csharp
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.EventSourcing;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Projections;

services.AddSharpCoreDB();
services.AddSingleton<IDatabase>(sp =>
{
    var factory = sp.GetRequiredService<DatabaseFactory>();
    return factory.Create("orders.scdb", "change-me");
});
services.AddSingleton<IEventStore>(sp => new SharpCoreDbEventStore(sp.GetRequiredService<IDatabase>()));
services.AddSharpCoreDBProjections(options =>
{
    options.BatchSize = 100;
    options.PollInterval = TimeSpan.FromSeconds(5);
    options.RunOnStart = true;
});
services.AddProjection<OrderSummaryProjection>();
services.UseSharpCoreDBProjectionCheckpoints("scdb_projection_checkpoints");
services.AddSharpCoreDBProjectionHostedWorker(options =>
{
    options.DatabaseId = "orders";
    options.TenantId = "tenant-a";
    options.FromGlobalSequence = 1;
});
```

The hosted service resolves `IEventStore` and every registered `IProjection`; it calls the same runner and
checkpoint store and stops cleanly on host cancellation. Use one `(DatabaseId, TenantId)` scope per logical
tenant so checkpoints do not leak between tenants. `ProjectionEngineOptions.MaxIterations` bounds a worker for
deterministic tests; `UseOpenTelemetryProjectionMetrics` swaps the default in-memory metrics for
OpenTelemetry instruments.

## 5. Case 3: events plus an outbox (reliable external side effects)

`AggregateRoot.PublishPendingEventsToOutboxAsync` converts pending `EventAppendEntry` items into outbox
messages through an `IOutboxEventPublisher` (`OutboxEventPublisher` by default). The message id is
`{aggregateId}-{eventType}-{timestampTicks}-{sha256(payload) hex}` (issue #1200), so distinct events raised in
the same clock tick do not collide while a duplicate publish of the same message content is still rejected by
the outbox store; the aggregate's pending list is cleared after the call. The helper does **not** append the
events or open a transaction — do both explicitly:

```csharp
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.CQRS;
using SharpCoreDB.Interfaces;

services.AddSharpCoreDB();
services.AddSingleton<IDatabase>(sp =>
{
    var factory = sp.GetRequiredService<DatabaseFactory>();
    return factory.Create("orders.scdb", "change-me");
});
services.AddSharpCoreDBCqrs();
services.AddOutboxRetryPolicy(options =>
{
    options.BaseDelay = TimeSpan.FromSeconds(2);
    options.MaxDelay = TimeSpan.FromMinutes(5);
    options.MaxAttempts = 8;
    options.DeadLetterTableName = "scdb_outbox_deadletter";
});
services.AddPersistentOutbox("scdb_outbox");
services.AddOutboxEventPublisher();
// IOutboxPublisher is your vendor adapter; see EXTERNAL_API_TRANSACTIONS.md §3.2 for an HTTP implementation.
services.AddSingleton<IOutboxPublisher, PaymentOutboxPublisher>();
services.AddOutboxWorker(options =>
{
    options.BatchSize = 50;
    options.PollInterval = TimeSpan.FromSeconds(5);
});
```

```csharp
// Command handler: append domain events and queue integration messages in one local batch transaction.
db.BeginBatchUpdate();
try
{
    var append = await eventStore.TryAppendEventsAsync(streamId, expectedVersion, order.PendingEvents, ct);
    if (!append.Success)
    {
        db.CancelBatchUpdate();               // nothing from this attempt is committed
        return;                              // reload or report the concurrency conflict
    }

    await order.PublishPendingEventsToOutboxAsync(orderId, outboxPublisher, ct);
    db.EndBatchUpdate();                     // commits event rows + outbox rows together
}
catch
{
    db.CancelBatchUpdate();
    throw;
}
```

Both `SharpCoreDbEventStore` and `SharpCoreDbOutboxStore` issue SQL through `ExecuteBatchSQL`, which joins an
already-open batch transaction instead of committing early — the same rule as the external-API outbox guide.
The outbox dispatcher runs after commit, calls `IOutboxPublisher.PublishAsync` outside any transaction,
records failures with exponential backoff, and moves exhausted messages to the dead-letter table. Use the
message id as the vendor idempotency key; delivery is at-least-once. Because `PublishPendingEventsToOutboxAsync`
clears pending events after writing them, a rollback in the catch path means the caller must reload the
aggregate (and must not retry with an empty pending list). See
[Calling external APIs without holding a transaction](EXTERNAL_API_TRANSACTIONS.md) §3–§5 for the outbox
lifecycle, dead-letter queries and requeueing.

## 6. Case 4: upcasting old events on read

Event payloads are immutable; when a schema changes, add an `IEventUpcaster` and apply it on read instead of
rewriting stored rows:

```csharp
// The old persisted payload shape, kept as a record for deserialisation.
public sealed record OrderCreatedV1(string OrderId, string CustomerId, decimal Total);

public sealed class LegacyOrderCreatedUpcaster : IEventUpcaster
{
    public bool CanUpcast(EventEnvelope envelope) => envelope.EventType == "OrderCreatedV1";

    public ValueTask<EventEnvelope> UpcastAsync(
        EventEnvelope envelope,
        EventUpcastContext context,
        CancellationToken cancellationToken = default)
    {
        var old = JsonSerializer.Deserialize<OrderCreatedV1>(envelope.Payload.Span)!;
        var payload = JsonSerializer.SerializeToUtf8Bytes(new OrderCreated(old.OrderId, old.CustomerId, old.Total));
        return ValueTask.FromResult(envelope with
        {
            EventType = nameof(OrderCreated),
            Payload = payload,
        });
    }
}

var read = await eventStore.ReadStreamUpcastedAsync(
    streamId,
    new EventReadRange(1, long.MaxValue),
    [new LegacyOrderCreatedUpcaster()],
    ct);
var order = OrderAggregate.FromEvents(read.Events);
```

`ReadAllUpcastedAsync(fromGlobalSequence, limit, upcasters)` does the same for projections and catch-up. The
pipeline preserves `StreamId`, `Sequence`, `GlobalSequence` and `Metadata`, and updates only what the
upcaster changes.

## 7. Case 5: server mode

`SharpCoreDB.Server` does not statically reference `SharpCoreDB.EventSourcing`, `SharpCoreDB.CQRS` or
`SharpCoreDB.Projections`. The event store and outbox stores take an `IDatabase`, and the server hosts
sessions over its own database instances. When the optional `SharpCoreDB.Projections` and
`SharpCoreDB.EventSourcing` assemblies are deployed beside the server and `ServerConfiguration.Projections.Enabled`
is true, `Program.TryConfigureProjectionRuntime` loads them by reflection and can wire the event store,
projection checkpoints and hosted projection worker (database name, batch size, polling, tenant, start
sequence and checkpoint table come from the `Projections` configuration section). The command side and the outbox
are still application-owned. Choose one of these placements:

- **Dedicated embedded command service (recommended for most 2.3.24 deployments).** The command service owns
  an embedded SharpCoreDB database (directory or `.scdb`) and runs `SharpCoreDbEventStore`,
  `SharpCoreDbProjectionCheckpointStore` and the outbox in-process; read APIs can be exposed over the server
  or served from projections written into a hosted database. The command handler keeps its transaction short:
  append events + enqueue outbox messages, commit, then let the worker call the external API.
- **Server-side tables through a client session.** Create event/outbox tables on a hosted database and use
  plain SQL over `SharpCoreDB.Client` (gRPC) or Npgsql (PostgreSQL wire). Keep all statements of one command in
  the same session transaction; `SingleWriter` holds the per-database gate while a transaction is open, and
  `MultiWriter` uses MVCC with first-committer-wins conflicts (`40001`). Do not hold a session transaction
  across an external API call — see [Calling external APIs without holding a transaction](EXTERNAL_API_TRANSACTIONS.md)
  §4 for the session transaction API, gate behaviour, reaper and dispatcher placement.

The embedded versus server trade-offs are the same as for the outbox alone; the extra rule for event sourcing
is that the stream's `expectedVersion` check and the event append must share one transaction/session.

## 8. Guarantees and limits

| Guarantee / limit | Detail |
|---|---|
| Per-stream order | `AppendEventsAsync` assigns `stream_sequence` 1..N under the store lock; `ReadStreamAsync` returns ascending sequence |
| Global order | `global_sequence` is assigned across streams; `ReadAllAsync` is the projection feed |
| Optimistic concurrency | `TryAppendEvent(s)Async` compares `expectedVersion` with stream length under the write lock and writes atomically or not at all |
| Persistence | `SharpCoreDbEventStore` writes events to `scdb_event_store_events` and its snapshots to `scdb_event_store_events_snapshots` (the standalone `SharpCoreDbSnapshotStore` uses `scdb_snapshots`); events survive reopen and store recreation |
| Snapshots | Optional, derived and non-transactional with the append; a stale/missing snapshot is corrected by replaying later events |
| Projection delivery | At-least-once per batch; projections must be idempotent because a crash after projection write but before checkpoint save replays the batch |
| Outbox delivery | At-least-once with exponential backoff and a dead-letter table; the publisher must be idempotent on `MessageId` |
| No external call inside a transaction | In embedded `SingleWriter` it blocks all writers; in server `SingleWriter` the database gate blocks other sessions (10 s wait then `TransactionBusy`/SQLSTATE `55P03`) |
| Server projection runtime | Optional and reflection-loaded only when the companion assemblies are deployed and `Projections.Enabled` is set; the server host still has no compile-time reference to the companion packages, and the command/outbox path remains application-owned as described in §7 |
| Append-only retention | The public contracts expose append/read/snapshot/conditional append; log compaction, archival and tenant purge are application-level (or a separate design) |

## 9. Testing guidance

- Unit-test aggregate invariants with `RaiseEvent`/`Rehydrate` and a fake or `InMemoryEventStore`.
- Test persistence with a temporary database path, reopen the database/store, and assert the stream and snapshot survive.
- Test `TryAppendEventsAsync` conflicts with two writers using the same `expectedVersion`; assert exactly one succeeds and the stream has no partial append.
- Test projection replay: apply an event twice and assert the read model is unchanged (idempotent upsert), then assert the checkpoint advances to the last global sequence.
- Test outbox retry/dead-letter with `OutboxRetryPolicyOptions` (bounded `BaseDelay`/`MaxDelay`/`MaxAttempts`) and assert `GetDeadLettersAsync`/`RequeueDeadLetterAsync`.
- Existing repository coverage: `tests/SharpCoreDB.EventSourcing.Tests`, `tests/SharpCoreDB.Projections.Tests`, `tests/SharpCoreDB.CQRS.Tests`, and `Examples/EventSourcing/OrderManagement.PersistentDemo`.

Run a test class with the Microsoft.Testing.Platform executable (never `dotnet test`):

```powershell
dotnet build tests/SharpCoreDB.EventSourcing.Tests/SharpCoreDB.EventSourcing.Tests.csproj -c Release -f net11.0
tests/SharpCoreDB.EventSourcing.Tests/bin/Release/net11.0/SharpCoreDB.EventSourcing.Tests.exe -filterVSTest "FullyQualifiedName~ConditionalAppendTests"
```

## 10. References

- [CQRS package guide](README.md)
- [CQRS quickstart](QUICKSTART.md)
- [Calling external APIs without holding a transaction](EXTERNAL_API_TRANSACTIONS.md)
- [EventSourcing package README](../../src/SharpCoreDB.EventSourcing/README.md)
- [CQRS package README](../../src/SharpCoreDB.CQRS/README.md)
- [Projections package README](../../src/SharpCoreDB.Projections/README.md)
- [Persistent order example](../../Examples/EventSourcing/OrderManagement.PersistentDemo/README.md)
- [Per-session transaction isolation](../server/PER_SESSION_TRANSACTION_ISOLATION.md)

Source files:

- `src/SharpCoreDB.EventSourcing/IEventStore.cs`
- `src/SharpCoreDB.EventSourcing/SharpCoreDbEventStore.cs`
- `src/SharpCoreDB.EventSourcing/SharpCoreDbSnapshotStore.cs`
- `src/SharpCoreDB.EventSourcing/EventStoreSnapshotLoadExtensions.cs`
- `src/SharpCoreDB.EventSourcing/EventStoreSnapshotPolicyExtensions.cs`
- `src/SharpCoreDB.EventSourcing/EventStoreUpcastingExtensions.cs`
- `src/SharpCoreDB.Projections/IProjection.cs`
- `src/SharpCoreDB.Projections/InlineProjectionRunner.cs`
- `src/SharpCoreDB.Projections/BackgroundProjectionWorker.cs`
- `src/SharpCoreDB.Projections/SharpCoreDbProjectionCheckpointStore.cs`
- `src/SharpCoreDB.CQRS/AggregateRoot.cs`
- `src/SharpCoreDB.CQRS/OutboxEventPublisher.cs`
- `src/SharpCoreDB.CQRS/SharpCoreDbOutboxStore.cs`
- `src/SharpCoreDB.CQRS/CqrsServiceCollectionExtensions.cs`
