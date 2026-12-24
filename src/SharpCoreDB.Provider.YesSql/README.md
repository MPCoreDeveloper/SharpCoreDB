# SharpCoreDB.Provider.YesSql

YesSql provider integration for `SharpCoreDB`.

**Version:** `v2.3.17`
**Package:** `SharpCoreDB.Provider.YesSql`

## Patch updates in v2.3.17

-  **Aligned package metadata and version references to the synchronized 2.3.17 release line.**
-  Inherits the core 2.3.17 engine changes: schema-qualified names, sequences and identity/computed-column metadata, the PostgreSQL-wire catalog parity fixes, and the single-file storage durability fixes (#899, #903-#906).
-  No public API removed and no breaking change from 2.3.16.

## Features

- SharpCoreDB-backed storage for document-oriented patterns
- Works with OrchardCore/YesSql style usage
- Uses SharpCoreDB encryption and performance characteristics
- .NET 11 compatible provider components

## Changes in v2.3.17

- Package/docs standardized to `v2.3.17`
- Documentation refreshed around provider role and usage
- Inherits SharpCoreDB core reliability/parser improvements
- No intended breaking changes from v1.5.0

## Installation

```bash
dotnet add package SharpCoreDB.Provider.YesSql --version 2.3.17
```

## Documentation

- `docs/INDEX.md`
- Root README: `README.md`

