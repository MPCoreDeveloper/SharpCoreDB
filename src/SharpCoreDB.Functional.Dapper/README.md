# SharpCoreDB.Functional.Dapper

Dapper adapter for `SharpCoreDB.Functional`.

**Version:** `v2.3.18`
**Package:** `SharpCoreDB.Functional.Dapper`

## Patch updates in v2.3.18

-  **Aligned package metadata and version references to the synchronized 2.3.18 release line.**
-  Inherits the core 2.3.18 engine changes: multi-writer databases (requirement R-CW: MVCC with commit-LSN snapshots, ConcurrencyMode.MultiWriter, row locks FOR UPDATE / SKIP LOCKED), the PostgreSQL-wire feature set (advisory locks including the shared forms and pg_advisory_unlock_all(), LISTEN/NOTIFY, CREATE POLICY row-level security) and the temporal, queue and EF Core fixes.
-  No public API removed and no breaking change from 2.3.16.

## Features

- `Task<Option<T>>` for optional reads
- `Task<Fin<Unit>>` for write operations
- `Task<Seq<T>>` for sequence-based query results
- Entry points for `IDbConnection` and `IDatabase` integration

## Changes in v2.3.18

- Functional Dapper adapter introduced in `v2.3.17`
- Documentation aligned to optional modular architecture
- Keeps production dependencies flowing through transitive package references

## Installation

```bash
dotnet add package SharpCoreDB.Functional.Dapper --version 2.3.18
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Functional/README.md`

