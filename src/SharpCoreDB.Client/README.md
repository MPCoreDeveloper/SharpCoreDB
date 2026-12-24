# SharpCoreDB.Client

.NET client library for `SharpCoreDB.Server`.

**Version:** `v2.3.17`
**Package:** `SharpCoreDB.Client`

## Patch updates in v2.3.17

-  **Aligned package metadata and version references to the synchronized 2.3.17 release line.**
-  Inherits the core 2.3.17 engine changes: schema-qualified names, sequences and identity/computed-column metadata, the PostgreSQL-wire catalog parity fixes, and the single-file storage durability fixes (#899, #903-#906).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Async connection, command, and data-reader workflows
- Parameterized command execution
- gRPC-first client model for SharpCoreDB server deployments

## Changes in v2.3.17

- Package/docs synchronized to `v2.3.17`
- Documentation aligned to current client API surface
- Works with server-side v2.3.17 security and protocol stack

## Installation

```bash
dotnet add package SharpCoreDB.Client --version 2.3.17
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Client/NuGet.README.md`

