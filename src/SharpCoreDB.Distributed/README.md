# SharpCoreDB.Distributed

Distributed capabilities extension for `SharpCoreDB`.

**Version:** `v2.3.20`
**Package:** `SharpCoreDB.Distributed`

## Patch updates in v2.3.20

-  **Aligned package metadata and version references to the synchronized 2.3.20 release line.**
-  Inherits the core 2.3.20 engine changes: `ConcurrencyMode` as an ADO.NET connection-string option (a single-writer and a multi-writer handle of one path never share a pool instance), a multi-writer database's layout marker (a single-writer open of one is refused with the mode named), and the single-file flush race fix (#921).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Distributed transaction components (2PC-oriented)
- Sharding and shard-routing abstractions
- Replication streaming coordination and monitoring primitives

## Changes in v2.3.20

- Package/docs synchronized to `v2.3.20`
- Distributed feature set aligned with current replication/transaction modules
- Documentation updated for enterprise distributed scenarios

## Installation

```bash
dotnet add package SharpCoreDB.Distributed --version 2.3.20
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Distributed/NuGet.README.md`

