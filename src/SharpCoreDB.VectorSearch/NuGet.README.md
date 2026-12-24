# SharpCoreDB.VectorSearch 2.3.17

> Current package version **2.3.17**; the release notes below describe the version they name.
**SIMD-Accelerated Vector Similarity Search**

Semantic search and similarity matching **50-100x faster than SQLite** using HNSW indexing and SIMD acceleration.

## Patch updates in v2.3.17

-  **Aligned package metadata and version references to the synchronized 2.3.17 release line.**
-  Inherits the core 2.3.17 engine changes: schema-qualified names, sequences and identity/computed-column metadata, the PostgreSQL-wire catalog parity fixes, and the single-file storage durability fixes (#899, #903-#906).
-  No public API removed and no breaking change from 2.3.16.

## Features

-  Inherits metadata improvements from SharpCoreDB v2.3.17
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
dotnet add package SharpCoreDB.VectorSearch --version 2.3.17
```

**Requires:** SharpCoreDB v2.3.17+

---

**Version:** 2.3.17 | **Status:**  Production Ready | **Phase:** 8 Complete

