# SharpCoreDB.EventSourcing 2.3.24

> Current package version **2.3.24**; the release notes below describe the version they name.
Event store primitives for `SharpCoreDB`.

## Patch updates in v2.3.24

-  **Aligned package metadata and version references to the synchronized 2.3.24 release line.**
-  Inherits the core 2.3.24 changes: the single-file FullSync and directory meta.dat durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity and faster catalog reads, plus the optional new capabilities - automatic maintenance (#1272), secure change notifications (#1230), cross-node fan-out (#1244), the EventSourcing/Projections change-feed bridge (#1250), DELETE slot reuse (#1260) and SIMD VNNI/SVE2 kernels (#1255).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Append-only per-stream events with ordered sequences
- Global ordered event feed
- In-memory and persistent event store implementations
- Snapshot persistence and snapshot-aware loading
- Optional upcasting pipeline for schema evolution

## Changes in v2.3.24

- Change-feed bridge: `ChangeFeedEventMapper`, in-memory and SharpCoreDB checkpoint stores, and `ChangeFeedSubscriberAdapter` consuming the client SDK change feed ([docs/cqrs/CHANGE_FEED_BRIDGE.md](../../docs/cqrs/CHANGE_FEED_BRIDGE.md))
- Package/docs synchronized to `v2.3.24`
- Production guidance clarified for snapshots and replay workflows

## Installation

```bash
dotnet add package SharpCoreDB.EventSourcing --version 2.3.24
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.EventSourcing/README.md`

