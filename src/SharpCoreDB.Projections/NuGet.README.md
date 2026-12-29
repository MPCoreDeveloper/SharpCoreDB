# SharpCoreDB.Projections 2.3.22

> Current package version **2.3.22**; the release notes below describe the version they name.
Projection primitives for `SharpCoreDB.EventSourcing`.

## Patch updates in v2.3.22

-  **Aligned package metadata and version references to the synchronized 2.3.22 release line.**
-  Inherits the core 2.3.22 changes: PostgreSQL-wire TLS/password authentication, SCRAM-SHA-256, RBAC and database grants, RLS-safe catalog routing, SQL/JSON functions and indexes, EF Core 11 provider parity, DiskANN and vector-index improvements, covering and filtered indexes, broader T-SQL parity and the single-file rollback/registry-race fixes (#970).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Projection registration and execution scaffolding
- Inline and background projection runners
- In-memory and persistent checkpoint stores
- Hosted worker orchestration
- OpenTelemetry-ready projection metrics

## Changes in v2.3.22

- Package/docs synchronized to `v2.3.22`
- Durable checkpointing and worker guidance clarified

## Installation

```bash
dotnet add package SharpCoreDB.Projections --version 2.3.22
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Projections/README.md`

