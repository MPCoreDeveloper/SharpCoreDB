# SharpCoreDB.VectorSearch 2.3.21

> Current package version **2.3.21**; the release notes below describe the version they name.
**SIMD-Accelerated Vector Similarity Search**

Semantic search and similarity matching **50-100x faster than SQLite** using HNSW indexing and SIMD acceleration.

## Patch updates in v2.3.21

-  **Aligned package metadata and version references to the synchronized 2.3.21 release line.**
-  Inherits the core 2.3.21 engine changes: crash-atomic transactions on both layouts (#930), SQL Server's covering-index DDL (`CREATE [UNIQUE] [NON]CLUSTERED INDEX ... INCLUDE (...)`, #931) and `NULLS FIRST|LAST` / `COLLATE` in a grouped `ORDER BY`.
-  No public API removed and no breaking change from 2.3.16.

## Features

-  Inherits the engine changes of SharpCoreDB v2.3.21
-  Phase 8 complete: HNSW-accelerated semantic search
-  50-100x faster than SQLite
-  NativeAOT compatible
-  Zero breaking changes

##  Key Features

- **HNSW Indexing**: Hierarchical Navigable Small World graphs
- **SIMD Acceleration**: Vectorized distance calculations
- **Semantic Search**: Find similar embeddings efficiently
- **Scalability**: Millions of vectors, sub-millisecond queries
- **Production Ready**: 1,468+ tests, enterprise reliability

##  Use Cases

- **RAG Systems**: Knowledge base semantic search
- **Recommendation Engines**: Find similar products/content
- **Duplicate Detection**: Identify similar records
- **Clustering**: Group similar embeddings
- **AI Applications**: LLM-powered semantic search

##  Performance

- **Search Latency**: Sub-millisecond for millions of vectors
- **Index Size**: 10-20% of raw vector data
- **Build Time**: Efficient incremental indexing
- **Memory**: Low-memory HNSW implementation

##  Documentation

- [Vector Search Overview](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/vectors/README.md)
- [Implementation Guide](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/Vectors/README.md)
- [Full Documentation](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md)

##  Installation

```bash
dotnet add package SharpCoreDB.VectorSearch --version 2.3.21
```

**Requires:** SharpCoreDB v2.3.21+

---

**Version:** 2.3.21 | **Status:**  Production Ready | **Phase:** 8 Complete

