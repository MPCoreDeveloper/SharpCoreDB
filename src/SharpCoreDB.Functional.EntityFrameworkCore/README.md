# SharpCoreDB.Functional.EntityFrameworkCore

Entity Framework Core adapter for `SharpCoreDB.Functional`.

**Version:** `v2.3.22`
**Package:** `SharpCoreDB.Functional.EntityFrameworkCore`

## Patch updates in v2.3.22

-  **Aligned package metadata and version references to the synchronized 2.3.22 release line.**
-  Inherits the core 2.3.22 changes: PostgreSQL-wire TLS/password authentication, SCRAM-SHA-256, RBAC and database grants, RLS-safe catalog routing, SQL/JSON functions and indexes, EF Core 11 provider parity, DiskANN and vector-index improvements, covering and filtered indexes, broader T-SQL parity and the single-file rollback/registry-race fixes (#970).
-  No public API removed and no breaking change from 2.3.16.

## Features

- `Task<Option<T>>` for optional reads
- `Task<Fin<Unit>>` for write operations
- `Task<Seq<T>>` for sequence-based query results
- Complements `SharpCoreDB.EntityFrameworkCore` provider usage

## Changes in v2.3.22

- Functional EF Core adapter introduced in `v2.3.17`
- Documentation aligned with modular functional package family
- Keeps dependencies optional and transitive through package references

## Installation

```bash
dotnet add package SharpCoreDB.Functional.EntityFrameworkCore --version 2.3.22
```

## Documentation

- [`docs/INDEX.md`](../../docs/INDEX.md)
- [Functional guide](../../docs/functional/FUNCTIONAL_GUIDE.md)
- [`src/SharpCoreDB.Functional/README.md`](../SharpCoreDB.Functional/README.md)

