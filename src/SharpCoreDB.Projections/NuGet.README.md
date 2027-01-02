# SharpCoreDB.Projections 2.3.24

> Current package version **2.3.24**; the release notes below describe the version they name.
Projection primitives for `SharpCoreDB.EventSourcing`.

## Patch updates in v2.3.24

-  **Aligned package metadata and version references to the synchronized 2.3.24 release line.**
-  Inherits the core 2.3.24 changes: the single-file FullSync and directory meta.dat durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity and faster catalog reads, plus the optional new capabilities - automatic maintenance (#1272), secure change notifications (#1230), cross-node fan-out (#1244), the EventSourcing/Projections change-feed bridge (#1250), DELETE slot reuse (#1260) and SIMD VNNI/SVE2 kernels (#1255).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Projection registration and execution scaffolding
- Inline and background projection runners
- In-memory and persistent checkpoint stores
- Hosted worker orchestration
- OpenTelemetry-ready projection metrics

## Changes in v2.3.24

- `ChangeFeedProjectionBridge`: catch-up and rebuild from a commit sequence with projection checkpoints ([docs/cqrs/CHANGE_FEED_BRIDGE.md](../../docs/cqrs/CHANGE_FEED_BRIDGE.md))
- Package/docs synchronized to `v2.3.24`
- Durable checkpointing and worker guidance clarified

## Installation

```bash
dotnet add package SharpCoreDB.Projections --version 2.3.24
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Projections/README.md`

