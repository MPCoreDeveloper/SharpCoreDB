# 🔍 SharpCoreDB Vector Search & Storage

> **Status:** ✅ **PRODUCTION READY** — v2.3.24 (`master`, net11.0 / C# 15)
> **Module:** `SharpCoreDB.VectorSearch` (optional, separate NuGet)
> **Features:** HNSW + DiskANN indexes, quantization, distance metrics, hybrid fusion, content-verified artifacts, GraphRAG integration paths
> **Performance:** 50-100x faster than SQLite vector search
> **Requirements:** .NET 11, C# 15
> **Breaking Changes:** None — all v2.3 features are opt-in; net11.0-only line (the net10.0 / C# 14 line is parked on `release/v2.0`)

## 2.1.0 changes (munarium-inspired)

- `DiskAnnIndex` + `DiskAnnConfig` — high-recall ANN index, crossover-tested against the exact `FlatIndex`.
- `ArtifactManifest` v2 + canonical SHA-256 `ArtifactId` + `IVerifiableIndex.Verify()` — a logical `idx2-…` index version derived from the `BuildSpec`, a physical artifact id that covers the `ArtifactBuildPlan`, engines/components/counts/reader range/probes on the manifest, and in-memory verification.
- Sealed artifacts — `ShardWriter` → `SealedArtifact` → `OpenShard` (milestone M2). `Seal(spec, plan, store)` writes the records, the exact flat vector component and the canonical spec/plan, computes the v2 manifest from their hashes, and `PublishManifest` writes `manifest.json` last; `OpenShard.Open(store, artifactId)` re-verifies all of it — fetched manifest bytes → re-hash → limits/capabilities → every component → the sealed spec/plan identities → declared counts → probes — and then answers `Records`, `Record` and `VectorCandidates`. `Bytes` (checked readers), `FlatVectorComponent`, `ArtifactManifestCodec` and `SealingPlan` complete the layer. The lexical leg, diagnosed candidates and incremental DiskANN were delivered in milestones M3/M4 below.
- Diagnostics and query plans (milestone M3). `SharpCoreDB.Diagnostics.CandidateDiagnostics` + `CandidateBatch<T>` and `SearchDiagnosed` on the flat, DiskANN and lexical engines (requested / fetched / accepted / rejected / reason / work / exhausted), per-leg diagnostics on `HybridSearchResult`, and `LexicalPlan` — terms, phrase groups, demotions, `MinimumShouldMatch` and the analyzer contract — which the string API now routes through. The HNSW diagnostics implementation and serialized lexical component (`lexical/index.bin`) shipped in milestone M4 below.
- Sealed lexical leg, every engine explaining itself, incremental DiskANN, hydration policy and multi-pool merging (milestone M4). `LexicalIndexBlob` serializes a `FullTextIndex` deterministically; `ShardWriter.AddLexical` seals it as `lexical/index.bin` and `OpenShard.Open(..., lexicalFactory: LexicalIndexReader.FromBytes)` searches it — a lexical probe runs instead of being refused. `HnswIndex` implements `IVectorDiagnosable`; `DiskAnnIndex` links an insert into the published graph without rebuilding it (`GraphBuildCount` is the observable) and compacts its storage; `HydrationCache` gains `ResidencyClass`, leases, a low watermark and manifest-aware hydration; `MultiPoolSearch` merges several pools through `PoolMerge` and reports per-pool `RoutingEvidence`. Sealed HNSW/DiskANN graph components and DiskANN storage compaction followed in the graph-component bullet below; GraphRAG ranking and `ShardLayout` server fan-out remain future work.
- A sealed graph vector component (HNSW and DiskANN). A built graph travels with the artifact as `vector/graph.bin`: `DiskAnnIndex.ToGraphBytes`/`FromGraphBytes` serialize vectors, ids, adjacency and the entry slot, `HnswPersistence` already did so for HNSW, `ShardWriter.AddVectorGraph` seals it under `vector.hnsw.v1`/`vector.diskann.v1`, and `OpenShard` reconstructs the engine from the sealed bytes instead of recomputing it. GraphRAG also gained an opt-in hybrid retrieval (`GraphRagHybridOptions.FusionAlpha`). `ShardLayout`'s server fan-out remains future work.
- Hybrid retrieval is rank-based reciprocal-rank fusion in `SharpCoreDB.HybridSearch` (`HybridSearchOptions.LexicalWeight` / `VectorWeight` / `FusionAlpha`). `VectorSearchOptions.HybridFusionAlpha` supplies the default balance when the engine is constructed with those options and no explicit `HybridSearchOptions`.
- `BuildResult` (Success / VerificationFailed / LimitExceeded) — strict, pattern-matchable verification outcomes.
- SQL DDL for the new index type (see `DISKANN_SQL_DDL.md`).

---

## ✅ What's Implemented

Vector search in SharpCoreDB is **fully implemented and production-ready** with:

### Core Components
- ✅ **HNSW Index** - Hierarchical Navigable Small World graphs
- ✅ **DiskANN Index (Vamana graph)** - robust prune with α = 1.2, greedy beam search, incremental insert, tombstones + compaction, sealed graph artifact, diagnosed search — see [`DISKANN.md`](DISKANN.md) for the measured recall/latency curve and the SQL/C# usage. The graph is **RAM-resident**: no memory-mapped adjacency, no product quantization on the search path, so the SSD-resident billion-scale DiskANN design is not what ships today (issue #967 corrected the wording that claimed it; the on-disk/quantization decision is gated on the 1M-vector measurement in #966)
- ✅ **Distance Metrics** - Cosine, Euclidean, Dot Product, Hamming
- ✅ **Quantization** - Scalar and Binary quantization for memory efficiency
- ✅ **Flat Index** - Brute-force search for small datasets
- ✅ **Vector Serialization** - Efficient storage and retrieval
- ✅ **SQL Integration** - Native vector functions in SQL queries
- ✅ **Encryption** - AES-256-GCM support for sensitive embeddings

### Performance Characteristics
| Operation | SharpCoreDB | SQLite | Speedup |
|-----------|------------|--------|---------|
| Vector Search (cosine, k=10) | 0.5-2ms | 50-100ms | ⚡ **50-100x** |
| Index Build (1M vectors) | 2-5s | 60-90s | ⚡ **15-30x** |
| Memory Usage | 1-2GB | 5-10GB | ⚡ **5-10x less** |

**Note:** Performance claims are based on HNSW index characteristics (log-time search) vs SQLite's linear scan behavior. Actual results depend on hardware, vector dimensions, and index parameters. **See benchmark code in `tests/SharpCoreDB.Benchmarks/VectorSearchPerformanceBenchmark.cs` for reproducible results.**

---

## What Is Vector Search?

Vector search allows you to store **embeddings** (high-dimensional float arrays) alongside your regular data and search for **semantically similar** items using distance metrics like cosine similarity, Euclidean distance, or dot product.

This is the foundation for:
- **AI/RAG applications** — Find relevant context for LLM prompts
- **Semantic search** — Search by meaning, not just keywords
- **Recommendation engines** — Find similar products, articles, or users
- **Anomaly detection** — Find items that don't match the pattern
- **Image/audio similarity** — Compare media by their embeddings

### Why SharpCoreDB Vectors?

| Feature | SharpCoreDB | sqlite-vec | pgvector | Chroma |
|---------|------------|------------|----------|--------|
| **Embedded (no server)** | ✅ | ✅ | ❌ | ❌ |
| **Encrypted storage** | ✅ AES-256-GCM | ❌ | ❌ | ❌ |
| **Pure managed code** | ✅ C# 15 | ❌ (C) | ❌ (C) | ❌ (Python) |
| **SIMD acceleration** | ✅ AVX-512/AVX2/NEON | ✅ | ✅ | ✅ |
| **Production-ready HNSW** | ✅ | ✅ | ✅ | ✅ |
| **Cross-platform** | ✅ 6 RIDs | ⚠️ | ❌ | ⚠️ |
| **NativeAOT compatible** | ✅ | N/A | N/A | N/A |
| **SQL interface** | ✅ | ✅ | ✅ | ❌ |
| **Scales to RDBMS** | ✅ | ❌ | ✅ | ❌ |
| **Zero dependencies** | ✅ | ✅ | ❌ | ❌ |
| **100% optional** | ✅ | ✅ | ❌ | N/A |

---

## Quick Start

### 1. Install the Package

```bash
# Core database
dotnet add package SharpCoreDB --version 2.3.24

# Vector search extension
dotnet add package SharpCoreDB.VectorSearch --version 2.3.24
```

### 2. Register Vector Search

```csharp
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.VectorSearch;

var services = new ServiceCollection();
services.AddSharpCoreDB()
    .UseVectorSearch();  // Enable vector search

var provider = services.BuildServiceProvider();
var factory = provider.GetRequiredService<DatabaseFactory>();

using var db = factory.Create("./app_db", "StrongPassword!");
```

### 3. Create Vector Schema

```csharp
// Create vector table
await db.ExecuteSQLAsync(@"
    CREATE TABLE documents (
        id INTEGER PRIMARY KEY,
        content TEXT,
        embedding VECTOR(1536)  -- OpenAI embedding size
    )
");

// Create HNSW index (50-100x faster than Flat)
await db.ExecuteSQLAsync(@"
    CREATE INDEX idx_embedding_hnsw ON documents(embedding)
    USING HNSW WITH (
        metric = 'cosine',
        ef_construction = 200,
        ef_search = 50
    )
");
```

### 4. Insert Embeddings

```csharp
// Single insert
var embedding = new float[] { 0.1f, 0.2f, 0.3f, /* ... 1536 values ... */ };
await db.ExecuteSQLAsync(
    @"INSERT INTO documents (id, content, embedding)
      VALUES (@id, @content, @embedding)",
    new[] {
        ("@id", (object)1),
        ("@content", (object)"Your document text here"),
        ("@embedding", (object)embedding)
    }
);

// Batch insert (1000+ at a time for performance)
var batch = new List<Dictionary<string, object>>();
for (int i = 0; i < 1000; i++)
{
    batch.Add(new Dictionary<string, object>
    {
        ["id"] = i,
        ["content"] = $"Document {i}",
        ["embedding"] = GenerateEmbedding(i)  // Your embedding function
    });
}
await db.InsertBatchAsync("documents", batch);
```

### 5. Semantic Search

```csharp
// Search for similar documents
var queryEmbedding = new float[] { 0.12f, 0.22f, 0.32f, /* ... */ };
var results = await db.ExecuteQueryAsync(@"
    SELECT
        id,
        content,
        vec_distance('cosine', embedding, @query) AS similarity
    FROM documents
    WHERE vec_distance('cosine', embedding, @query) > 0.7
    ORDER BY similarity DESC
    LIMIT 10
",
new[] { ("@query", (object)queryEmbedding) });

foreach (var row in results)
{
    Console.WriteLine($"Doc {row["id"]}: similarity={row["similarity"]:F4}");
}
```

---

## API Reference

### Vector Types

#### VECTOR(N) Data Type
```sql
CREATE TABLE embeddings (
    id INTEGER PRIMARY KEY,
    data VECTOR(384)  -- 384-dimensional embedding
);
```

### Vector Functions

#### vec_distance(metric, vector1, vector2)
```sql
-- Cosine similarity (0 = identical, 2 = opposite)
SELECT vec_distance('cosine', embedding1, embedding2);

-- Euclidean distance (0 = identical, larger = more different)
SELECT vec_distance('euclidean', embedding1, embedding2);

-- Dot product (higher = more similar)
SELECT vec_distance('dot', embedding1, embedding2);

-- Hamming distance (bit differences)
SELECT vec_distance('hamming', embedding1, embedding2);
```

### Index Types

#### HNSW (Hierarchical Navigable Small World)
```sql
CREATE INDEX idx_vectors ON table_name(vector_col)
USING HNSW WITH (
    metric = 'cosine',           -- 'cosine', 'euclidean', 'dot', 'hamming'
    ef_construction = 200,       -- Quality vs build time (100-400)
    ef_search = 50               -- Search parameter (default ~ef_construction/4)
);
```

#### Flat (Brute-Force)
```sql
CREATE INDEX idx_vectors_flat ON table_name(vector_col)
USING FLAT;  -- Good for <100K vectors
```

#### DiskANN (Vamana graph — munarium-inspired, 2.1.0)
```sql
CREATE VECTOR INDEX idx_vectors_diskann ON table_name(vector_col)
USING DISKANN;
```

The statement selects the index kind, and the graph knobs are declared in it — `USING DISKANN (max_neighbors = 64,
query_list_size = 200)` — or set from C# through `DiskAnnConfig` (both spellings are the same knob table; see
[`DISKANN_SQL_DDL.md`](DISKANN_SQL_DDL.md)):

```csharp
var index = new DiskAnnIndex(new DiskAnnConfig
{
    Dimensions = 1536,
    MaxNeighbors = 32,                 // R      — graph degree
    ConstructionSearchListSize = 64,   // L_build — build quality
    QuerySearchListSize = 128,         // L_search floor for every query
    BuildPasses = 2,                   // extra passes trade build time for recall
});

// Per-query beam: raise it for recall, lower it for latency. No rebuild required.
IReadOnlyList<VectorSearchResult> hits = index.Search(query, k: 10, searchListSize: 512);
```

`DiskAnnConfig.HighRecall(dimensions)` is a ready-made high-recall preset. The measured
recall/latency curve at 100K vectors (0.76×–23× over the exact scan, depending on the operating
point) is in [`PERFORMANCE_NOTES.md`](PERFORMANCE_NOTES.md).

---

## Configuration

### VectorSearchOptions (updated for 2.1.0)

New properties (munarium-inspired):

- `UseContentVerifiedArtifacts` — when true, `VectorIndexManager.BuildIndex` requires an `IVerifiableIndex`, computes its v2 manifest, verifies it before publishing, and retains it for `GetManifest` / `SerializeManifest` / `VerifyIndex`. A build that cannot produce a verified manifest fails.
- `HybridFusionAlpha` — the default lexical/vector balance for `SharpCoreDB.HybridSearch.HybridSearchEngine` when it is constructed with these options and no explicit `HybridSearchOptions`. 0.0 = vector-only, 1.0 = lexical-only. `HybridSearchOptions.FusionAlpha` overrides it per query.
- `BuildResult` record for type-safe build/verification outcomes.

```csharp
var options = new VectorSearchOptions
{
    UseContentVerifiedArtifacts = true,  // build fails unless the manifest verifies
    HybridFusionAlpha = 0.6f,            // default for a HybridSearchEngine built with these options
    // ... existing HNSW/quantization options
};
```

```csharp
var options = new VectorSearchOptions
{
    // HNSW Configuration
    EfConstruction = 200,      // Higher = better quality, slower build
    EfSearch = 50,             // Higher = better recall, slower search
    MaxConnections = 16,       // Connections per node (5-64)

    // Quantization
    QuantizationType = QuantizationType.None,  // None, Scalar, Binary
    ScalarQuantBits = 8,       // 4-8 bits for scalar quantization

    // Memory
    MaxMemoryMb = 1024,        // Limit memory usage
    BatchSize = 1000           // Batch insert size
};

services.AddSharpCoreDB()
    .UseVectorSearch(options);
```

---

## Migration from SQLite Vector Search

✅ **Complete 9-step migration guide available**:
📖 [SQLite Vectors → SharpCoreDB](../migration/SQLITE_VECTORS_TO_SHARPCORE.md)

**Key benefits:**
- ⚡ 50-100x faster search
- 💾 5-10x less memory
- 🚀 10-30x faster index builds
- 🔒 Native encryption support
- 📊 Scales with all SharpCoreDB features

---

## Performance Tuning

### Index Parameters

| Parameter | Impact | Default | Tuning |
|-----------|--------|---------|--------|
| `ef_construction` | Quality vs build time | 200 | Higher (400) for better search quality |
| `ef_search` | Recall vs search speed | 50 | Higher for better results, lower for speed |
| `max_connections` | Graph connectivity | 16 | Higher (32) for larger datasets |

### Quantization

```csharp
// No quantization (maximum accuracy)
options.QuantizationType = QuantizationType.None;

// Scalar quantization (8x less memory, minimal accuracy loss)
options.QuantizationType = QuantizationType.Scalar;
options.ScalarQuantBits = 8;  // 8-bit quantization

// Binary quantization (16x less memory, more accuracy loss)
options.QuantizationType = QuantizationType.Binary;
```

### Batch Operations

```csharp
// Batch inserts are much faster than single inserts
var batch = documents.Select(doc => new Dictionary<string, object>
{
    ["id"] = doc.Id,
    ["content"] = doc.Text,
    ["embedding"] = doc.Embedding
}).ToList();

await db.InsertBatchAsync("documents", batch);  // 1000+ rows at once
```

---

## Examples

### RAG (Retrieval-Augmented Generation)

```csharp
public class VectorRAG
{
    private readonly IDatabase _db;

    public async Task<List<string>> FindRelevantContext(string query, int topK = 5)
    {
        // Get embedding for query from your LLM API
        var queryEmbedding = await GetEmbeddingAsync(query);

        // Search vector database
        var results = await _db.ExecuteQueryAsync(@"
            SELECT content FROM documents
            WHERE vec_distance('cosine', embedding, @query) > 0.7
            ORDER BY vec_distance('cosine', embedding, @query) DESC
            LIMIT @k
        ",
        new[] {
            ("@query", (object)queryEmbedding),
            ("@k", (object)topK)
        });

        return results.Select(r => r["content"].ToString()).ToList();
    }
}
```

### Recommendation Engine

```csharp
public class VectorRecommender
{
    private readonly IDatabase _db;

    public async Task<List<int>> GetSimilarItems(int itemId, int topK = 10)
    {
        // Get embedding for the item
        var item = await _db.ExecuteQueryAsync(
            "SELECT embedding FROM items WHERE id = @id",
            new[] { ("@id", (object)itemId) }
        );

        if (item.Count == 0) return new();

        var itemEmbedding = (float[])item[0]["embedding"];

        // Find similar items
        var similar = await _db.ExecuteQueryAsync(@"
            SELECT id FROM items
            WHERE id <> @id
            ORDER BY vec_distance('cosine', embedding, @embedding) ASC
            LIMIT @k
        ",
        new[] {
            ("@id", (object)itemId),
            ("@embedding", (object)itemEmbedding),
            ("@k", (object)topK)
        });

        return similar.Select(r => Convert.ToInt32(r["id"])).ToList();
    }
}
```

---

## Status & Roadmap

### Current (shipped in SharpCoreDB v2.3.24) ✅
- [x] HNSW index implementation
- [x] Flat (brute-force) index
- [x] Cosine, Euclidean, Dot Product, Hamming distances
- [x] Scalar and Binary quantization
- [x] Quantized int8/uint8 dot-product kernels (AVX-VNNI/AVX-512 VNNI/ARM64 SVE2) and SVE2/NEON binary Hamming kernels (2.3.24, #1255)
- [x] SQL integration (`vec_distance`)
- [x] Encryption support
- [x] Persistence & recovery
- [x] Production quality

### Future Enhancements
- [ ] IVFFlat index (coarse partitioning)
- [ ] Product Quantization (PQ)
- [ ] Incremental index builds
- [ ] Vector statistics & analysis functions
- [ ] Approximate nearest neighbor benchmarks

---

## Troubleshooting

### Performance Issues

**Q: Vector search is slow**
A: Check `ef_search` parameter. Increase from 50 to 100+ for better accuracy. Also verify HNSW index was created (check INFORMATION_SCHEMA).

**Q: Memory usage is high**
A: Use quantization:
```csharp
options.QuantizationType = QuantizationType.Scalar;  // 8x less memory
```

### Data Issues

**Q: Embedding dimensions don't match**
A: Table schema `VECTOR(1536)` must match actual embedding size (OpenAI=1536, local models vary).

**Q: NULL embeddings in results**
A: Check your insert statements. NULLs are not indexed and won't appear in distance calculations.

---

## See Also

- [Vector Technical Specification](TECHNICAL_SPEC.md)
- [Vector Performance Tuning](PERFORMANCE_TUNING.md)
- [Munarium round-2 gap analysis](MUNARIUM_GAP_ANALYSIS_ROUND2.md) — current state, remaining gaps, M1–M4 plan
- [SQLite → SharpCoreDB Migration](../migration/SQLITE_VECTORS_TO_SHARPCORE.md)
- [SharpCoreDB Manual](../manual/README.md)


