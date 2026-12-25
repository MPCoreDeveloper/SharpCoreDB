# SharpCoreDB.Projections 2.3.20

> Current package version **2.3.20**; the release notes below describe the version they name.
Projection primitives for `SharpCoreDB.EventSourcing`.

## Patch updates in v2.3.20

-  **Aligned package metadata and version references to the synchronized 2.3.20 release line.**
-  Inherits the core 2.3.20 engine changes: `ConcurrencyMode` as an ADO.NET connection-string option (a single-writer and a multi-writer handle of one path never share a pool instance), a multi-writer database's layout marker (a single-writer open of one is refused with the mode named), and the single-file flush race fix (#921).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Projection registration and execution scaffolding
- Inline and background projection runners
- In-memory and persistent checkpoint stores
- Hosted worker orchestration
- OpenTelemetry-ready projection metrics

## Changes in v2.3.20

- Package/docs synchronized to `v2.3.20`
- Durable checkpointing and worker guidance clarified

## Installation

```bash
dotnet add package SharpCoreDB.Projections --version 2.3.20
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Projections/README.md`

