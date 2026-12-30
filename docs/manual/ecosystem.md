# 11. Architecture Packages

> Optional NuGet packages that build production patterns on top of SharpCoreDB.
> Deep dives: [`docs/cqrs/README.md`](../cqrs/README.md),
> [`docs/cqrs/EVENT_SOURCING_CQRS_GUIDE.md`](../cqrs/EVENT_SOURCING_CQRS_GUIDE.md),
> [`docs/cqrs/EXTERNAL_API_TRANSACTIONS.md`](../cqrs/EXTERNAL_API_TRANSACTIONS.md) and
> [`docs/distributed/README.md`](../distributed/README.md)

---

## 11.1 EventSourcing (`SharpCoreDB.EventSourcing`)

- Append-only per-stream storage, global ordered feed
- In-memory + persistent stores (`SharpCoreDbEventStore`), snapshots (`SharpCoreDbSnapshotStore`)
- Conditional appends with `expectedVersion` for optimistic concurrency
- Stream replay, snapshot-aware loading and read-side event upcasting
- Worked examples: [`docs/cqrs/EVENT_SOURCING_CQRS_GUIDE.md`](../cqrs/EVENT_SOURCING_CQRS_GUIDE.md)

## 11.2 Projections (`SharpCoreDB.Projections`)

- Inline and background projection runners, durable checkpoints
- OpenTelemetry-ready projection metrics and hosted worker
- Projections are at-least-once per batch; make writes idempotent
- Worked examples: [`docs/cqrs/EVENT_SOURCING_CQRS_GUIDE.md`](../cqrs/EVENT_SOURCING_CQRS_GUIDE.md) §4
- See [`docs/internals/PROJECTIONS_OPEN_TELEMETRY_METRICS.md`](../internals/PROJECTIONS_OPEN_TELEMETRY_METRICS.md)

## 11.3 CQRS (`SharpCoreDB.CQRS`)

- Command/handler abstractions (`SharpDispatch` contracts), `AggregateRoot`, aggregate-to-outbox bridge
- Persistent outbox with retry, dead-letter and hosted worker for reliable side effects
- Quick start: [`docs/cqrs/QUICKSTART.md`](../cqrs/QUICKSTART.md)
- Worked examples: [`docs/cqrs/EVENT_SOURCING_CQRS_GUIDE.md`](../cqrs/EVENT_SOURCING_CQRS_GUIDE.md)
- External APIs without holding a transaction: [`docs/cqrs/EXTERNAL_API_TRANSACTIONS.md`](../cqrs/EXTERNAL_API_TRANSACTIONS.md)

```csharp
using SharpDispatch;

public readonly record struct PlaceOrderCommand(string OrderId, decimal Amount) : ICommand;

public sealed class PlaceOrderCommandHandler : ICommandHandler<PlaceOrderCommand>
{
    public Task<CommandDispatchResult> HandleAsync(
        PlaceOrderCommand command,
        CancellationToken cancellationToken = default)
    {
        if (command.Amount <= 0)
        {
            return Task.FromResult(CommandDispatchResult.Fail("Amount must be > 0."));
        }

        return Task.FromResult(CommandDispatchResult.Ok());
    }
}
```

## 11.4 Distributed (`SharpCoreDB.Distributed`)

- Multi-master replication with vector clocks
- Distributed transactions (2PC)
- See [`docs/distributed/README.md`](../distributed/README.md) and
  [`docs/SHARPCOREDB_EMBEDDED_DISTRIBUTED_GUIDE.md`](../SHARPCOREDB_EMBEDDED_DISTRIBUTED_GUIDE.md)

## 11.5 Functional (`SharpCoreDB.Functional`)

`Option<T>`/`Fin<T>`/`Seq<T>` functional wrappers across adapters (see
[Providers](providers.md#103-functional-adapters)). Practical guide and worked examples:
[`docs/functional/FUNCTIONAL_GUIDE.md`](../functional/FUNCTIONAL_GUIDE.md). Design rationale:
[`docs/NULLABLE_VS_OPTIONAL_REBUTTAL.md`](../NULLABLE_VS_OPTIONAL_REBUTTAL.md)
