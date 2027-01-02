# SharpCoreDB.Projections

Projection primitives for `SharpCoreDB.EventSourcing`.

**Version:** `v2.3.24`
**Package:** `SharpCoreDB.Projections`

## Patch updates in v2.3.24

-  **Aligned package metadata and version references to the synchronized 2.3.24 release line.**
-  Inherits the core 2.3.24 changes: the single-file FullSync and directory meta.dat durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity and faster catalog reads, plus the optional new capabilities - automatic maintenance (#1272), secure change notifications (#1230), cross-node fan-out (#1244), the EventSourcing/Projections change-feed bridge (#1250), DELETE slot reuse (#1260) and SIMD VNNI/SVE2 kernels (#1255).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Inline and background projection runners
- Durable checkpointing (in-memory and SharpCoreDB-backed stores)
- Hosted background worker support
- OpenTelemetry-ready projection metrics

## Changes in v2.3.24

- `ChangeFeedProjectionBridge`: catch-up and rebuild from a commit sequence with projection checkpoints ([docs/cqrs/CHANGE_FEED_BRIDGE.md](../../docs/cqrs/CHANGE_FEED_BRIDGE.md))
- Package/docs synchronized to `v2.3.24`
- Durable checkpoint and worker guidance clarified
- Projection metrics guidance aligned with current implementation

## Installation

```bash
dotnet add package SharpCoreDB.Projections --version 2.3.24
```

## Related packages

- `SharpCoreDB.EventSourcing`
- `SharpCoreDB.CQRS`

## Documentation

- [`docs/INDEX.md`](../../docs/INDEX.md)
- [Event sourcing and CQRS worked examples](../../docs/cqrs/EVENT_SOURCING_CQRS_GUIDE.md) — projection runner, checkpoints, hosted worker and idempotent replay
- [CQRS guide](../../docs/cqrs/README.md)
- `src/SharpCoreDB.Projections/NuGet.README.md`

