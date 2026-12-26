# SharpCoreDB.Functional.EntityFrameworkCore

Entity Framework Core adapter for `SharpCoreDB.Functional`.

**Version:** `v2.3.21`
**Package:** `SharpCoreDB.Functional.EntityFrameworkCore`

## Patch updates in v2.3.21

-  **Aligned package metadata and version references to the synchronized 2.3.21 release line.**
-  Inherits the core 2.3.21 engine changes: crash-atomic transactions on both layouts (#930), SQL Server's covering-index DDL (`CREATE [UNIQUE] [NON]CLUSTERED INDEX ... INCLUDE (...)`, #931) and `NULLS FIRST|LAST` / `COLLATE` in a grouped `ORDER BY`.
-  No public API removed and no breaking change from 2.3.16.

## Features

- `Task<Option<T>>` for optional reads
- `Task<Fin<Unit>>` for write operations
- `Task<Seq<T>>` for sequence-based query results
- Complements `SharpCoreDB.EntityFrameworkCore` provider usage

## Changes in v2.3.21

- Functional EF Core adapter introduced in `v2.3.17`
- Documentation aligned with modular functional package family
- Keeps dependencies optional and transitive through package references

## Installation

```bash
dotnet add package SharpCoreDB.Functional.EntityFrameworkCore --version 2.3.21
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Functional/README.md`

