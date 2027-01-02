# SharpCoreDB.EventSourcing

Event store primitives for `SharpCoreDB`.

**Version:** `v2.3.24`
**Package:** `SharpCoreDB.EventSourcing`

## Patch updates in v2.3.24

-  **Aligned package metadata and version references to the synchronized 2.3.24 release line.**
-  Inherits the core 2.3.24 changes: the single-file FullSync and directory meta.dat durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity and faster catalog reads, plus the optional new capabilities - automatic maintenance (#1272), secure change notifications (#1230), cross-node fan-out (#1244), the EventSourcing/Projections change-feed bridge (#1250), DELETE slot reuse (#1260) and SIMD VNNI/SVE2 kernels (#1255).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Append-only event streams with per-stream ordering
- Global ordered event feed for replay/catch-up
- In-memory and persistent (`SharpCoreDbEventStore`) implementations
- Snapshot persistence and snapshot-aware aggregate loading
- Optional upcasting pipeline support

## Changes in v2.3.24

- Change-feed bridge: `ChangeFeedEventMapper`, in-memory and SharpCoreDB checkpoint stores, and `ChangeFeedSubscriberAdapter` consuming the client SDK change feed ([docs/cqrs/CHANGE_FEED_BRIDGE.md](../../docs/cqrs/CHANGE_FEED_BRIDGE.md))
- Package/docs synchronized to `v2.3.24`
- Snapshot and replay guidance clarified for production workflows
- Persistent and in-memory parity documented as first-class support

## Installation

```bash
dotnet add package SharpCoreDB.EventSourcing --version 2.3.24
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

