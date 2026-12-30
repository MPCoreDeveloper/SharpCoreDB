# SharpCoreDB.CQRS

CQRS and outbox primitives for `SharpCoreDB`.

**Version:** `v2.3.22`
**Package:** `SharpCoreDB.CQRS`

## Patch updates in v2.3.22

-  **Aligned package metadata and version references to the synchronized 2.3.22 release line.**
-  Inherits the core 2.3.22 changes: PostgreSQL-wire TLS/password authentication, SCRAM-SHA-256, RBAC and database grants, RLS-safe catalog routing, SQL/JSON functions and indexes, EF Core 11 provider parity, DiskANN and vector-index improvements, covering and filtered indexes, broader T-SQL parity and the single-file rollback/registry-race fixes (#970).
-  No public API removed and no breaking change from 2.3.16.

## Features

- In-memory and DI-backed command dispatchers
- Aggregate root base with pending domain events
- In-memory and persistent SharpCoreDB-backed outbox stores
- Retry/dead-letter-capable outbox dispatch services and hosted workers

## Changes in v2.3.22

- Package/docs synchronized to `v2.3.22`
- Outbox persistence + retry/dead-letter guidance improved
- Integration alignment with EventSourcing/Projections companion packages

## Installation

```bash
dotnet add package SharpCoreDB.CQRS --version 2.3.22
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

