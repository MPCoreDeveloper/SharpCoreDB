# SharpCoreDB.Provider.Sync

Dotmim.Sync provider package for `SharpCoreDB`.

**Version:** `v2.3.22`
**Package:** `SharpCoreDB.Provider.Sync`

## Patch updates in v2.3.22

-  **No Dotmim.Sync provider change in 2.3.22** - the provider fixes that shipped in 2.3.18 (change tracking records changes again; a Sync database name given as a Windows path is read on Linux and macOS) stand.
-  Inherits the core 2.3.22 changes: PostgreSQL-wire TLS/password authentication, SCRAM-SHA-256, RBAC and database grants, RLS-safe catalog routing, SQL/JSON functions and indexes, EF Core 11 provider parity, DiskANN and vector-index improvements, covering and filtered indexes, broader T-SQL parity and the single-file rollback/registry-race fixes (#970).
-  Aligned package metadata and version references to the synchronized 2.3.22 release line.

## Features

- Change tracking and tombstone management components
- Sync metadata/schema support for SharpCoreDB
- Builder/adaptor abstractions for sync pipelines

## Changes in v2.3.22

- Package/docs synchronized to `v2.3.22`
- Documentation aligned with current provider components
- Guidance updated for modern sync and local-first scenarios

## Installation

```bash
dotnet add package SharpCoreDB.Provider.Sync --version 2.3.22
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Provider.Sync/NuGet.README.md`

