# SharpCoreDB.VectorSearch

SIMD-accelerated vector similarity search for `SharpCoreDB`.

**Version:** `v2.3.23`
**Package:** `SharpCoreDB.VectorSearch`

## Patch updates in v2.3.23

-  **Aligned package metadata and version references to the synchronized 2.3.23 release line.**
-  Inherits the core 2.3.23 changes: the #1181?#1222 issue sweep (Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC and shard validation, backup snapshot re-keying/atomic copies, Serilog ownership, Functional SQL predicates, analytics overflow, tokenizer fixes, Error equality, password-hasher empty hash, file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator) and the documentation audit.
-  No public API removed and no breaking change from 2.3.16.

## Features

- Distance metrics and vector query optimization
- Quantization support (scalar and binary)
- Vector serialization/storage support
- Designed for semantic search and RAG pipelines on .NET 11

## Changes in v2.3.23

- Package/docs aligned to `v2.3.23`
- Documentation refreshed for production vector-search workflows
- Inherits core parser/metadata durability improvements
- No intended breaking changes from v1.5.0

## Installation

```bash
dotnet add package SharpCoreDB.VectorSearch --version 2.3.23
```

## Documentation

- `docs/INDEX.md`
- `docs/vectors/README.md`

