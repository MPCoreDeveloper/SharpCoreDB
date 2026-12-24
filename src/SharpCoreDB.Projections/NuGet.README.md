# SharpCoreDB.Projections 2.3.17

> Current package version **2.3.17**; the release notes below describe the version they name.
Projection primitives for `SharpCoreDB.EventSourcing`.

## Patch updates in v2.3.17

-  **Aligned package metadata and version references to the synchronized 2.3.17 release line.**
-  Inherits the core 2.3.17 engine changes: schema-qualified names, sequences and identity/computed-column metadata, the PostgreSQL-wire catalog parity fixes, and the single-file storage durability fixes (#899, #903-#906).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Projection registration and execution scaffolding
- Inline and background projection runners
- In-memory and persistent checkpoint stores
- Hosted worker orchestration
- OpenTelemetry-ready projection metrics

## Changes in v2.3.17

- Package/docs synchronized to `v2.3.17`
- Durable checkpointing and worker guidance clarified

## Installation

```bash
dotnet add package SharpCoreDB.Projections --version 2.3.17
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Projections/README.md`

