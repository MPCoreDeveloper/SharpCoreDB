# SharpCoreDB.Functional.Dapper

Dapper adapter for `SharpCoreDB.Functional`.

**Version:** `v2.3.21`
**Package:** `SharpCoreDB.Functional.Dapper`

## Patch updates in v2.3.21

-  **Aligned package metadata and version references to the synchronized 2.3.21 release line.**
-  Inherits the core 2.3.21 engine changes: crash-atomic transactions on both layouts (#930), SQL Server's covering-index DDL (`CREATE [UNIQUE] [NON]CLUSTERED INDEX ... INCLUDE (...)`, #931) and `NULLS FIRST|LAST` / `COLLATE` in a grouped `ORDER BY`.
-  No public API removed and no breaking change from 2.3.16.

## Features

- `Task<Option<T>>` for optional reads
- `Task<Fin<Unit>>` for write operations
- `Task<Seq<T>>` for sequence-based query results
- Entry points for `IDbConnection` and `IDatabase` integration

## Changes in v2.3.21

- Functional Dapper adapter introduced in `v2.3.17`
- Documentation aligned to optional modular architecture
- Keeps production dependencies flowing through transitive package references

## Installation

```bash
dotnet add package SharpCoreDB.Functional.Dapper --version 2.3.21
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Functional/README.md`

