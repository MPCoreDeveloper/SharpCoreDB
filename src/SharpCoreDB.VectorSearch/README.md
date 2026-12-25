# SharpCoreDB.VectorSearch

SIMD-accelerated vector similarity search for `SharpCoreDB`.

**Version:** `v2.3.18`
**Package:** `SharpCoreDB.VectorSearch`

## Patch updates in v2.3.18

-  **Aligned package metadata and version references to the synchronized 2.3.18 release line.**
-  Inherits the core 2.3.18 engine changes: multi-writer databases (requirement R-CW: MVCC with commit-LSN snapshots, ConcurrencyMode.MultiWriter, row locks FOR UPDATE / SKIP LOCKED), the PostgreSQL-wire feature set (advisory locks including the shared forms and pg_advisory_unlock_all(), LISTEN/NOTIFY, CREATE POLICY row-level security) and the temporal, queue and EF Core fixes.
-  No public API removed and no breaking change from 2.3.16.

## Features

- Distance metrics and vector query optimization
- Quantization support (scalar and binary)
- Vector serialization/storage support
- Designed for semantic search and RAG pipelines on .NET 11

## Changes in v2.3.18

- Package/docs aligned to `v2.3.18`
- Documentation refreshed for production vector-search workflows
- Inherits core parser/metadata durability improvements
- No intended breaking changes from v1.5.0

## Installation

```bash
dotnet add package SharpCoreDB.VectorSearch --version 2.3.18
```

## Documentation

- `docs/INDEX.md`
- `docs/vectors/README.md`

