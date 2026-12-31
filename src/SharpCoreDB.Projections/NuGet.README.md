# SharpCoreDB.Projections 2.3.23

> Current package version **2.3.23**; the release notes below describe the version they name.
Projection primitives for `SharpCoreDB.EventSourcing`.

## Patch updates in v2.3.23

-  **Aligned package metadata and version references to the synchronized 2.3.23 release line.**
-  Inherits the core 2.3.23 changes: the #1181?#1222 issue sweep (Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC and shard validation, backup snapshot re-keying/atomic copies, Serilog ownership, Functional SQL predicates, analytics overflow, tokenizer fixes, Error equality, password-hasher empty hash, file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator) and the documentation audit.
-  No public API removed and no breaking change from 2.3.16.

## Features

- Projection registration and execution scaffolding
- Inline and background projection runners
- In-memory and persistent checkpoint stores
- Hosted worker orchestration
- OpenTelemetry-ready projection metrics

## Changes in v2.3.23

- Package/docs synchronized to `v2.3.23`
- Durable checkpointing and worker guidance clarified

## Installation

```bash
dotnet add package SharpCoreDB.Projections --version 2.3.23
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Projections/README.md`

