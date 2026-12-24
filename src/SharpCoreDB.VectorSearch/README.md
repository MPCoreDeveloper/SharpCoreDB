# SharpCoreDB.VectorSearch

SIMD-accelerated vector similarity search for `SharpCoreDB`.

**Version:** `v2.3.17`
**Package:** `SharpCoreDB.VectorSearch`

## Patch updates in v2.3.17

-  **Aligned package metadata and version references to the synchronized 2.3.17 release line.**
-  Inherits the core 2.3.17 engine changes: schema-qualified names, sequences and identity/computed-column metadata, the PostgreSQL-wire catalog parity fixes, and the single-file storage durability fixes (#899, #903-#906).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Distance metrics and vector query optimization
- Quantization support (scalar and binary)
- Vector serialization/storage support
- Designed for semantic search and RAG pipelines on .NET 11

## Changes in v2.3.17

- Package/docs aligned to `v2.3.17`
- Documentation refreshed for production vector-search workflows
- Inherits core parser/metadata durability improvements
- No intended breaking changes from v1.5.0

## Installation

```bash
dotnet add package SharpCoreDB.VectorSearch --version 2.3.17
```

## Documentation

- `docs/INDEX.md`
- `docs/vectors/README.md`

