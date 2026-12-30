# SharpCoreDB.EventSourcing

Event store primitives for `SharpCoreDB`.

**Version:** `v2.3.22`
**Package:** `SharpCoreDB.EventSourcing`

## Patch updates in v2.3.22

-  **Aligned package metadata and version references to the synchronized 2.3.22 release line.**
-  Inherits the core 2.3.22 changes: PostgreSQL-wire TLS/password authentication, SCRAM-SHA-256, RBAC and database grants, RLS-safe catalog routing, SQL/JSON functions and indexes, EF Core 11 provider parity, DiskANN and vector-index improvements, covering and filtered indexes, broader T-SQL parity and the single-file rollback/registry-race fixes (#970).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Append-only event streams with per-stream ordering
- Global ordered event feed for replay/catch-up
- In-memory and persistent (`SharpCoreDbEventStore`) implementations
- Snapshot persistence and snapshot-aware aggregate loading
- Optional upcasting pipeline support

## Changes in v2.3.22

- Package/docs synchronized to `v2.3.22`
- Snapshot and replay guidance clarified for production workflows
- Persistent and in-memory parity documented as first-class support

## Installation

```bash
dotnet add package SharpCoreDB.EventSourcing --version 2.3.22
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

