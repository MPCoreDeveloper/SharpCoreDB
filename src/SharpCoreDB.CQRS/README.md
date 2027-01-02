# SharpCoreDB.CQRS

CQRS and outbox primitives for `SharpCoreDB`.

**Version:** `v2.3.24`
**Package:** `SharpCoreDB.CQRS`

## Patch updates in v2.3.24

-  **Aligned package metadata and version references to the synchronized 2.3.24 release line.**
-  Inherits the core 2.3.24 changes: the single-file FullSync and directory meta.dat durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity and faster catalog reads, plus the optional new capabilities - automatic maintenance (#1272), secure change notifications (#1230), cross-node fan-out (#1244), the EventSourcing/Projections change-feed bridge (#1250), DELETE slot reuse (#1260) and SIMD VNNI/SVE2 kernels (#1255).
-  No public API removed and no breaking change from 2.3.16.

## Features

- In-memory and DI-backed command dispatchers
- Aggregate root base with pending domain events
- In-memory and persistent SharpCoreDB-backed outbox stores
- Retry/dead-letter-capable outbox dispatch services and hosted workers

## Changes in v2.3.24

- Change-feed bridge: EventSourcing/Projections adapters consume server change notifications with persistent checkpoints ([docs/cqrs/CHANGE_FEED_BRIDGE.md](../../docs/cqrs/CHANGE_FEED_BRIDGE.md))
- Package/docs synchronized to `v2.3.24`
- Outbox persistence + retry/dead-letter guidance improved
- Integration alignment with EventSourcing/Projections companion packages

## Installation

```bash
dotnet add package SharpCoreDB.CQRS --version 2.3.24
```

## Related packages

- `SharpCoreDB.EventSourcing`
- `SharpCoreDB.Projections`

## Documentation

- [`docs/INDEX.md`](../../docs/INDEX.md)
- [CQRS guide](../../docs/cqrs/README.md)
- [Event sourcing + CQRS worked examples](../../docs/cqrs/EVENT_SOURCING_CQRS_GUIDE.md)
- [External APIs without holding a transaction](../../docs/cqrs/EXTERNAL_API_TRANSACTIONS.md)
- `src/SharpCoreDB.CQRS/NuGet.README.md`

