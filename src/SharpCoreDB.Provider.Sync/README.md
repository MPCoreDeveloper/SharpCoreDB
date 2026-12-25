# SharpCoreDB.Provider.Sync

Dotmim.Sync provider package for `SharpCoreDB`.

**Version:** `v2.3.18`
**Package:** `SharpCoreDB.Provider.Sync`

## Patch updates in v2.3.18

-  **Dotmim.Sync change tracking records changes again** - every insert, update or delete on a tracked table failed.
-  **A Sync database name given as a Windows path is read on Linux and macOS.**
-  Inherits the core 2.3.18 engine changes: multi-writer databases, the PostgreSQL-wire feature set and the temporal, queue and EF Core fixes.
-  Aligned package metadata and version references to the synchronized 2.3.18 release line.

## Features

- Change tracking and tombstone management components
- Sync metadata/schema support for SharpCoreDB
- Builder/adaptor abstractions for sync pipelines

## Changes in v2.3.18

- Package/docs synchronized to `v2.3.18`
- Documentation aligned with current provider components
- Guidance updated for modern sync and local-first scenarios

## Installation

```bash
dotnet add package SharpCoreDB.Provider.Sync --version 2.3.18
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Provider.Sync/NuGet.README.md`

