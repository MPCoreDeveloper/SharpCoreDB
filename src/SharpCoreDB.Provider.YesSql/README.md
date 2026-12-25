# SharpCoreDB.Provider.YesSql

YesSql provider integration for `SharpCoreDB`.

**Version:** `v2.3.19`
**Package:** `SharpCoreDB.Provider.YesSql`

## Patch updates in v2.3.19

-  **Aligned package metadata and version references to the synchronized 2.3.19 release line.**
-  Inherits the core 2.3.19 engine changes: `ConcurrencyMode` as an ADO.NET connection-string option (a single-writer and a multi-writer handle of one path never share a pool instance), a multi-writer database's layout marker (a single-writer open of one is refused with the mode named), and the single-file flush race fix (#921).
-  No public API removed and no breaking change from 2.3.16.

## Features

- SharpCoreDB-backed storage for document-oriented patterns
- Works with OrchardCore/YesSql style usage
- Uses SharpCoreDB encryption and performance characteristics
- .NET 11 compatible provider components

## Changes in v2.3.19

- Package/docs standardized to `v2.3.19`
- Documentation refreshed around provider role and usage
- Inherits SharpCoreDB core reliability/parser improvements
- No intended breaking changes from v1.5.0

## Installation

```bash
dotnet add package SharpCoreDB.Provider.YesSql --version 2.3.19
```

## Documentation

- `docs/INDEX.md`
- Root README: `README.md`

