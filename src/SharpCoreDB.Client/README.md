# SharpCoreDB.Client

.NET client library for `SharpCoreDB.Server`.

**Version:** `v2.3.22`
**Package:** `SharpCoreDB.Client`

## Patch updates in v2.3.22

-  **Aligned package metadata and version references to the synchronized 2.3.22 release line.**
-  Inherits the core 2.3.22 changes: PostgreSQL-wire TLS/password authentication, SCRAM-SHA-256, RBAC and database grants, RLS-safe catalog routing, SQL/JSON functions and indexes, EF Core 11 provider parity, DiskANN and vector-index improvements, covering and filtered indexes, broader T-SQL parity and the single-file rollback/registry-race fixes (#970).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Async connection, command, and data-reader workflows
- Parameterized command execution
- gRPC-first client model for SharpCoreDB server deployments

## Changes in v2.3.22

- Package/docs synchronized to `v2.3.22`
- Documentation aligned to current client API surface
- Works with server-side v2.3.22 security and protocol stack

## Installation

```bash
dotnet add package SharpCoreDB.Client --version 2.3.22
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Client/NuGet.README.md`

