# SharpCoreDB.CQRS

CQRS and outbox primitives for `SharpCoreDB`.

**Version:** `v2.3.18`
**Package:** `SharpCoreDB.CQRS`

## Patch updates in v2.3.18

-  **Aligned package metadata and version references to the synchronized 2.3.18 release line.**
-  Inherits the core 2.3.18 engine changes: multi-writer databases (requirement R-CW: MVCC with commit-LSN snapshots, ConcurrencyMode.MultiWriter, row locks FOR UPDATE / SKIP LOCKED), the PostgreSQL-wire feature set (advisory locks including the shared forms and pg_advisory_unlock_all(), LISTEN/NOTIFY, CREATE POLICY row-level security) and the temporal, queue and EF Core fixes.
-  No public API removed and no breaking change from 2.3.16.

## Features

- In-memory and DI-backed command dispatchers
- Aggregate root base with pending domain events
- In-memory and persistent SharpCoreDB-backed outbox stores
- Retry/dead-letter-capable outbox dispatch services and hosted workers

## Changes in v2.3.18

- Package/docs synchronized to `v2.3.18`
- Outbox persistence + retry/dead-letter guidance improved
- Integration alignment with EventSourcing/Projections companion packages

## Installation

```bash
dotnet add package SharpCoreDB.CQRS --version 2.3.18
```

## Related packages

- `SharpCoreDB.EventSourcing`
- `SharpCoreDB.Projections`

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.CQRS/NuGet.README.md`

