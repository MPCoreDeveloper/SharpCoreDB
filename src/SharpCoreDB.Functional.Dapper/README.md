# SharpCoreDB.Functional.Dapper

Dapper adapter for `SharpCoreDB.Functional`.

**Version:** `v2.3.20`
**Package:** `SharpCoreDB.Functional.Dapper`

## Patch updates in v2.3.20

-  **Aligned package metadata and version references to the synchronized 2.3.20 release line.**
-  Inherits the core 2.3.20 engine changes: `ConcurrencyMode` as an ADO.NET connection-string option (a single-writer and a multi-writer handle of one path never share a pool instance), a multi-writer database's layout marker (a single-writer open of one is refused with the mode named), and the single-file flush race fix (#921).
-  No public API removed and no breaking change from 2.3.16.

## Features

- `Task<Option<T>>` for optional reads
- `Task<Fin<Unit>>` for write operations
- `Task<Seq<T>>` for sequence-based query results
- Entry points for `IDbConnection` and `IDatabase` integration

## Changes in v2.3.20

- Functional Dapper adapter introduced in `v2.3.17`
- Documentation aligned to optional modular architecture
- Keeps production dependencies flowing through transitive package references

## Installation

```bash
dotnet add package SharpCoreDB.Functional.Dapper --version 2.3.20
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Functional/README.md`

