# SharpCoreDB.Provider.YesSql

YesSql provider integration for `SharpCoreDB`.

**Version:** `v2.3.23`
**Package:** `SharpCoreDB.Provider.YesSql`

## Patch updates in v2.3.23

-  **Aligned package metadata and version references to the synchronized 2.3.23 release line.**
-  Inherits the core 2.3.23 changes: the #1181?#1222 issue sweep (Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC and shard validation, backup snapshot re-keying/atomic copies, Serilog ownership, Functional SQL predicates, analytics overflow, tokenizer fixes, Error equality, password-hasher empty hash, file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator) and the documentation audit.
-  No public API removed and no breaking change from 2.3.16.

## Features

- SharpCoreDB-backed storage for document-oriented patterns
- Works with OrchardCore/YesSql style usage
- Uses SharpCoreDB encryption and performance characteristics
- .NET 11 compatible provider components

## Changes in v2.3.23

- Package/docs standardized to `v2.3.23`
- Documentation refreshed around provider role and usage
- Inherits SharpCoreDB core reliability/parser improvements
- No intended breaking changes from v1.5.0

## Installation

```bash
dotnet add package SharpCoreDB.Provider.YesSql --version 2.3.23
```

## Documentation

- `docs/INDEX.md`
- Root README: `README.md`

