# SharpCoreDB.Distributed

Distributed capabilities extension for `SharpCoreDB`.

**Version:** `v2.3.21`
**Package:** `SharpCoreDB.Distributed`

## Patch updates in v2.3.21

-  **Aligned package metadata and version references to the synchronized 2.3.21 release line.**
-  Inherits the core 2.3.21 engine changes: crash-atomic transactions on both layouts (#930), SQL Server's covering-index DDL (`CREATE [UNIQUE] [NON]CLUSTERED INDEX ... INCLUDE (...)`, #931) and `NULLS FIRST|LAST` / `COLLATE` in a grouped `ORDER BY`.
-  No public API removed and no breaking change from 2.3.16.

## Features

- Distributed transaction components (2PC-oriented)
- Sharding and shard-routing abstractions
- Replication streaming coordination and monitoring primitives

## Changes in v2.3.21

- Package/docs synchronized to `v2.3.21`
- Distributed feature set aligned with current replication/transaction modules
- Documentation updated for enterprise distributed scenarios

## Installation

```bash
dotnet add package SharpCoreDB.Distributed --version 2.3.21
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Distributed/NuGet.README.md`

