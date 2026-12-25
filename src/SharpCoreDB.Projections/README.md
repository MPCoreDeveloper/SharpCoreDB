# SharpCoreDB.Projections

Projection primitives for `SharpCoreDB.EventSourcing`.

**Version:** `v2.3.19`
**Package:** `SharpCoreDB.Projections`

## Patch updates in v2.3.19

-  **Aligned package metadata and version references to the synchronized 2.3.19 release line.**
-  Inherits the core 2.3.19 engine changes: `ConcurrencyMode` as an ADO.NET connection-string option (a single-writer and a multi-writer handle of one path never share a pool instance), a multi-writer database's layout marker (a single-writer open of one is refused with the mode named), and the single-file flush race fix (#921).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Inline and background projection runners
- Durable checkpointing (in-memory and SharpCoreDB-backed stores)
- Hosted background worker support
- OpenTelemetry-ready projection metrics

## Changes in v2.3.19

- Package/docs synchronized to `v2.3.19`
- Durable checkpoint and worker guidance clarified
- Projection metrics guidance aligned with current implementation

## Installation

```bash
dotnet add package SharpCoreDB.Projections --version 2.3.19
```

## Related packages

- `SharpCoreDB.EventSourcing`
- `SharpCoreDB.CQRS`

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Projections/NuGet.README.md`

