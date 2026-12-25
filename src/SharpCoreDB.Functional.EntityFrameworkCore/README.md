# SharpCoreDB.Functional.EntityFrameworkCore

Entity Framework Core adapter for `SharpCoreDB.Functional`.

**Version:** `v2.3.19`
**Package:** `SharpCoreDB.Functional.EntityFrameworkCore`

## Patch updates in v2.3.19

-  **Aligned package metadata and version references to the synchronized 2.3.19 release line.**
-  Inherits the core 2.3.19 engine changes: `ConcurrencyMode` as an ADO.NET connection-string option (a single-writer and a multi-writer handle of one path never share a pool instance), a multi-writer database's layout marker (a single-writer open of one is refused with the mode named), and the single-file flush race fix (#921).
-  No public API removed and no breaking change from 2.3.16.

## Features

- `Task<Option<T>>` for optional reads
- `Task<Fin<Unit>>` for write operations
- `Task<Seq<T>>` for sequence-based query results
- Complements `SharpCoreDB.EntityFrameworkCore` provider usage

## Changes in v2.3.19

- Functional EF Core adapter introduced in `v2.3.17`
- Documentation aligned with modular functional package family
- Keeps dependencies optional and transitive through package references

## Installation

```bash
dotnet add package SharpCoreDB.Functional.EntityFrameworkCore --version 2.3.19
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Functional/README.md`

