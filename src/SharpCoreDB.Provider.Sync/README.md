# SharpCoreDB.Provider.Sync

Dotmim.Sync provider package for `SharpCoreDB`.

**Version:** `v2.3.21`
**Package:** `SharpCoreDB.Provider.Sync`

## Patch updates in v2.3.21

-  **No Dotmim.Sync provider change in 2.3.21** - the provider fixes that shipped in 2.3.18 (change tracking records changes again; a Sync database name given as a Windows path is read on Linux and macOS) stand.
-  Inherits the core 2.3.21 engine changes: crash-atomic transactions on both layouts (#930), SQL Server's covering-index DDL (`CREATE [UNIQUE] [NON]CLUSTERED INDEX ... INCLUDE (...)`, #931) and `NULLS FIRST|LAST` / `COLLATE` in a grouped `ORDER BY`.
-  Aligned package metadata and version references to the synchronized 2.3.21 release line.

## Features

- Change tracking and tombstone management components
- Sync metadata/schema support for SharpCoreDB
- Builder/adaptor abstractions for sync pipelines

## Changes in v2.3.21

- Package/docs synchronized to `v2.3.21`
- Documentation aligned with current provider components
- Guidance updated for modern sync and local-first scenarios

## Installation

```bash
dotnet add package SharpCoreDB.Provider.Sync --version 2.3.21
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Provider.Sync/NuGet.README.md`

