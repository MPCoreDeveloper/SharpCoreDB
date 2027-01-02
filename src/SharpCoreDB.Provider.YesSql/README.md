# SharpCoreDB.Provider.YesSql

YesSql provider integration for `SharpCoreDB`.

**Version:** `v2.3.24`
**Package:** `SharpCoreDB.Provider.YesSql`

## Patch updates in v2.3.24

-  **Aligned package metadata and version references to the synchronized 2.3.24 release line.**
-  Inherits the core 2.3.24 changes: the single-file FullSync and directory meta.dat durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity and faster catalog reads, plus the optional new capabilities - automatic maintenance (#1272), secure change notifications (#1230), cross-node fan-out (#1244), the EventSourcing/Projections change-feed bridge (#1250), DELETE slot reuse (#1260) and SIMD VNNI/SVE2 kernels (#1255).
-  No public API removed and no breaking change from 2.3.16.

## Features

- SharpCoreDB-backed storage for document-oriented patterns
- Works with OrchardCore/YesSql style usage
- Uses SharpCoreDB encryption and performance characteristics
- .NET 11 compatible provider components

## Changes in v2.3.24

- Package/docs standardized to `v2.3.24`
- Documentation refreshed around provider role and usage
- Inherits SharpCoreDB core reliability/parser improvements
- No intended breaking changes from v1.5.0

## Installation

```bash
dotnet add package SharpCoreDB.Provider.YesSql --version 2.3.24
```

## Documentation

- `docs/INDEX.md`
- Root README: `README.md`

