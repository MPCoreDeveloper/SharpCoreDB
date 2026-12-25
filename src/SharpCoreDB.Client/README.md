# SharpCoreDB.Client

.NET client library for `SharpCoreDB.Server`.

**Version:** `v2.3.20`
**Package:** `SharpCoreDB.Client`

## Patch updates in v2.3.20

-  **Aligned package metadata and version references to the synchronized 2.3.20 release line.**
-  Inherits the core 2.3.20 engine changes: `ConcurrencyMode` as an ADO.NET connection-string option (a single-writer and a multi-writer handle of one path never share a pool instance), a multi-writer database's layout marker (a single-writer open of one is refused with the mode named), and the single-file flush race fix (#921).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Async connection, command, and data-reader workflows
- Parameterized command execution
- gRPC-first client model for SharpCoreDB server deployments

## Changes in v2.3.20

- Package/docs synchronized to `v2.3.20`
- Documentation aligned to current client API surface
- Works with server-side v2.3.20 security and protocol stack

## Installation

```bash
dotnet add package SharpCoreDB.Client --version 2.3.20
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Client/NuGet.README.md`

