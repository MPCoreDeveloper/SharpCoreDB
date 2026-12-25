# SharpCoreDB.Client

.NET client library for `SharpCoreDB.Server`.

**Version:** `v2.3.18`
**Package:** `SharpCoreDB.Client`

## Patch updates in v2.3.18

-  **Aligned package metadata and version references to the synchronized 2.3.18 release line.**
-  Inherits the core 2.3.18 engine changes: multi-writer databases (requirement R-CW: MVCC with commit-LSN snapshots, ConcurrencyMode.MultiWriter, row locks FOR UPDATE / SKIP LOCKED), the PostgreSQL-wire feature set (advisory locks including the shared forms and pg_advisory_unlock_all(), LISTEN/NOTIFY, CREATE POLICY row-level security) and the temporal, queue and EF Core fixes.
-  No public API removed and no breaking change from 2.3.16.

## Features

- Async connection, command, and data-reader workflows
- Parameterized command execution
- gRPC-first client model for SharpCoreDB server deployments

## Changes in v2.3.18

- Package/docs synchronized to `v2.3.18`
- Documentation aligned to current client API surface
- Works with server-side v2.3.18 security and protocol stack

## Installation

```bash
dotnet add package SharpCoreDB.Client --version 2.3.18
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Client/NuGet.README.md`

