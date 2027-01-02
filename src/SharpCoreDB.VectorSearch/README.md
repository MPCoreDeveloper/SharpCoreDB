# SharpCoreDB.VectorSearch

SIMD-accelerated vector similarity search for `SharpCoreDB`.

**Version:** `v2.3.24`
**Package:** `SharpCoreDB.VectorSearch`

## Patch updates in v2.3.24

-  **Aligned package metadata and version references to the synchronized 2.3.24 release line.**
-  Inherits the core 2.3.24 changes: the single-file FullSync and directory meta.dat durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity and faster catalog reads, plus the optional new capabilities - automatic maintenance (#1272), secure change notifications (#1230), cross-node fan-out (#1244), the EventSourcing/Projections change-feed bridge (#1250), DELETE slot reuse (#1260) and SIMD VNNI/SVE2 kernels (#1255).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Distance metrics and vector query optimization
- Quantization support (scalar and binary)
- Vector serialization/storage support
- Designed for semantic search and RAG pipelines on .NET 11

## Changes in v2.3.24

- Quantized SIMD kernels (#1255): `QuantizedDotProduct` int8/uint8 dot products with AVX-VNNI/AVX-512 VNNI/SVE2 tiers and `BinaryQuantizer` SVE2/NEON popcount kernels ([docs/performance/SIMD_VNNI_SVE2.md](../../docs/performance/SIMD_VNNI_SVE2.md))
- Package/docs aligned to `v2.3.24`
- Documentation refreshed for production vector-search workflows
- Inherits core parser/metadata durability improvements
- No intended breaking changes from v1.5.0

## Installation

```bash
dotnet add package SharpCoreDB.VectorSearch --version 2.3.24
```

## Documentation

- `docs/INDEX.md`
- `docs/vectors/README.md`

