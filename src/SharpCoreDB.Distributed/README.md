# SharpCoreDB.Distributed

Distributed capabilities extension for `SharpCoreDB`.

**Version:** `v2.3.18`
**Package:** `SharpCoreDB.Distributed`

## Patch updates in v2.3.18

-  **Aligned package metadata and version references to the synchronized 2.3.18 release line.**
-  Inherits the core 2.3.18 engine changes: multi-writer databases (requirement R-CW: MVCC with commit-LSN snapshots, ConcurrencyMode.MultiWriter, row locks FOR UPDATE / SKIP LOCKED), the PostgreSQL-wire feature set (advisory locks including the shared forms and pg_advisory_unlock_all(), LISTEN/NOTIFY, CREATE POLICY row-level security) and the temporal, queue and EF Core fixes.
-  No public API removed and no breaking change from 2.3.16.

## Features

- Distributed transaction components (2PC-oriented)
- Sharding and shard-routing abstractions
- Replication streaming coordination and monitoring primitives

## Changes in v2.3.18

- Package/docs synchronized to `v2.3.18`
- Distributed feature set aligned with current replication/transaction modules
- Documentation updated for enterprise distributed scenarios

## Installation

```bash
dotnet add package SharpCoreDB.Distributed --version 2.3.18
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Distributed/NuGet.README.md`

