# SharpCoreDB.VectorSearch 2.3.20

> Current package version **2.3.20**; the release notes below describe the version they name.
**SIMD-Accelerated Vector Similarity Search**

Semantic search and similarity matching **50-100x faster than SQLite** using HNSW indexing and SIMD acceleration.

## Patch updates in v2.3.20

-  **Aligned package metadata and version references to the synchronized 2.3.20 release line.**
-  Inherits the core 2.3.20 engine changes: `ConcurrencyMode` as an ADO.NET connection-string option (a single-writer and a multi-writer handle of one path never share a pool instance), a multi-writer database's layout marker (a single-writer open of one is refused with the mode named), and the single-file flush race fix (#921).
-  No public API removed and no breaking change from 2.3.16.

## Features

-  Inherits the engine changes of SharpCoreDB v2.3.20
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
dotnet add package SharpCoreDB.VectorSearch --version 2.3.20
```

**Requires:** SharpCoreDB v2.3.20+

---

**Version:** 2.3.20 | **Status:**  Production Ready | **Phase:** 8 Complete

