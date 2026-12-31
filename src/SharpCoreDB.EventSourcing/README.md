# SharpCoreDB.EventSourcing

Event store primitives for `SharpCoreDB`.

**Version:** `v2.3.23`
**Package:** `SharpCoreDB.EventSourcing`

## Patch updates in v2.3.23

-  **Aligned package metadata and version references to the synchronized 2.3.23 release line.**
-  Inherits the core 2.3.23 changes: the #1181?#1222 issue sweep (Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC and shard validation, backup snapshot re-keying/atomic copies, Serilog ownership, Functional SQL predicates, analytics overflow, tokenizer fixes, Error equality, password-hasher empty hash, file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator) and the documentation audit.
-  No public API removed and no breaking change from 2.3.16.

## Features

- Append-only event streams with per-stream ordering
- Global ordered event feed for replay/catch-up
- In-memory and persistent (`SharpCoreDbEventStore`) implementations
- Snapshot persistence and snapshot-aware aggregate loading
- Optional upcasting pipeline support

## Changes in v2.3.23

- Package/docs synchronized to `v2.3.23`
- Snapshot and replay guidance clarified for production workflows
- Persistent and in-memory parity documented as first-class support

## Installation

```bash
dotnet add package SharpCoreDB.EventSourcing --version 2.3.23
```

## Related packages

- `SharpCoreDB.Projections`
- `SharpCoreDB.CQRS`

## Documentation

- [`docs/INDEX.md`](../../docs/INDEX.md)
- [Event sourcing and CQRS worked examples](../../docs/cqrs/EVENT_SOURCING_CQRS_GUIDE.md) — persistent store, snapshots, optimistic concurrency, projections, upcasting and outbox bridge
- [CQRS guide](../../docs/cqrs/README.md)
- [Persistent order example](../../Examples/EventSourcing/OrderManagement.PersistentDemo/README.md)
- `src/SharpCoreDB.EventSourcing/NuGet.README.md`

