# SharpCoreDB.Projections

Projection primitives for `SharpCoreDB.EventSourcing`.

**Version:** `v2.3.22`
**Package:** `SharpCoreDB.Projections`

## Patch updates in v2.3.22

-  **Aligned package metadata and version references to the synchronized 2.3.22 release line.**
-  Inherits the core 2.3.22 changes: PostgreSQL-wire TLS/password authentication, SCRAM-SHA-256, RBAC and database grants, RLS-safe catalog routing, SQL/JSON functions and indexes, EF Core 11 provider parity, DiskANN and vector-index improvements, covering and filtered indexes, broader T-SQL parity and the single-file rollback/registry-race fixes (#970).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Inline and background projection runners
- Durable checkpointing (in-memory and SharpCoreDB-backed stores)
- Hosted background worker support
- OpenTelemetry-ready projection metrics

## Changes in v2.3.22

- Package/docs synchronized to `v2.3.22`
- Durable checkpoint and worker guidance clarified
- Projection metrics guidance aligned with current implementation

## Installation

```bash
dotnet add package SharpCoreDB.Projections --version 2.3.22
```

## Related packages

- `SharpCoreDB.EventSourcing`
- `SharpCoreDB.CQRS`

## Documentation

- [`docs/INDEX.md`](../../docs/INDEX.md)
- [Event sourcing and CQRS worked examples](../../docs/cqrs/EVENT_SOURCING_CQRS_GUIDE.md) — projection runner, checkpoints, hosted worker and idempotent replay
- [CQRS guide](../../docs/cqrs/README.md)
- `src/SharpCoreDB.Projections/NuGet.README.md`

