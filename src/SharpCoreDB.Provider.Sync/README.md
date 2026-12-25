# SharpCoreDB.Provider.Sync

Dotmim.Sync provider package for `SharpCoreDB`.

**Version:** `v2.3.19`
**Package:** `SharpCoreDB.Provider.Sync`

## Patch updates in v2.3.19

-  **No Dotmim.Sync provider change in 2.3.19** - the provider fixes that shipped in 2.3.18 (change tracking records changes again; a Sync database name given as a Windows path is read on Linux and macOS) stand.
-  Inherits the core 2.3.19 engine changes: `ConcurrencyMode` as an ADO.NET connection-string option (a single-writer and a multi-writer handle of one path never share a pool instance), a multi-writer database's layout marker (a single-writer open of one is refused with the mode named), and the single-file flush race fix (#921).
-  Aligned package metadata and version references to the synchronized 2.3.19 release line.

## Features

- Change tracking and tombstone management components
- Sync metadata/schema support for SharpCoreDB
- Builder/adaptor abstractions for sync pipelines

## Changes in v2.3.19

- Package/docs synchronized to `v2.3.19`
- Documentation aligned with current provider components
- Guidance updated for modern sync and local-first scenarios

## Installation

```bash
dotnet add package SharpCoreDB.Provider.Sync --version 2.3.19
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Provider.Sync/NuGet.README.md`

