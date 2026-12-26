# SharpCoreDB.Projections

Projection primitives for `SharpCoreDB.EventSourcing`.

**Version:** `v2.3.21`
**Package:** `SharpCoreDB.Projections`

## Patch updates in v2.3.21

-  **Aligned package metadata and version references to the synchronized 2.3.21 release line.**
-  Inherits the core 2.3.21 engine changes: crash-atomic transactions on both layouts (#930), SQL Server's covering-index DDL (`CREATE [UNIQUE] [NON]CLUSTERED INDEX ... INCLUDE (...)`, #931) and `NULLS FIRST|LAST` / `COLLATE` in a grouped `ORDER BY`.
-  No public API removed and no breaking change from 2.3.16.

## Features

- Inline and background projection runners
- Durable checkpointing (in-memory and SharpCoreDB-backed stores)
- Hosted background worker support
- OpenTelemetry-ready projection metrics

## Changes in v2.3.21

- Package/docs synchronized to `v2.3.21`
- Durable checkpoint and worker guidance clarified
- Projection metrics guidance aligned with current implementation

## Installation

```bash
dotnet add package SharpCoreDB.Projections --version 2.3.21
```

## Related packages

- `SharpCoreDB.EventSourcing`
- `SharpCoreDB.CQRS`

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Projections/NuGet.README.md`

