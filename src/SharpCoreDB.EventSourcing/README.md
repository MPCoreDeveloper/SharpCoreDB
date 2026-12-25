# SharpCoreDB.EventSourcing

Event store primitives for `SharpCoreDB`.

**Version:** `v2.3.19`
**Package:** `SharpCoreDB.EventSourcing`

## Patch updates in v2.3.19

-  **Aligned package metadata and version references to the synchronized 2.3.19 release line.**
-  Inherits the core 2.3.19 engine changes: `ConcurrencyMode` as an ADO.NET connection-string option (a single-writer and a multi-writer handle of one path never share a pool instance), a multi-writer database's layout marker (a single-writer open of one is refused with the mode named), and the single-file flush race fix (#921).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Append-only event streams with per-stream ordering
- Global ordered event feed for replay/catch-up
- In-memory and persistent (`SharpCoreDbEventStore`) implementations
- Snapshot persistence and snapshot-aware aggregate loading
- Optional upcasting pipeline support

## Changes in v2.3.19

- Package/docs synchronized to `v2.3.19`
- Snapshot and replay guidance clarified for production workflows
- Persistent and in-memory parity documented as first-class support

## Installation

```bash
dotnet add package SharpCoreDB.EventSourcing --version 2.3.19
```

## Related packages

- `SharpCoreDB.Projections`
- `SharpCoreDB.CQRS`

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.EventSourcing/NuGet.README.md`

