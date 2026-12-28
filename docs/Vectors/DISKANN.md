# DiskANN in SharpCoreDB — a Vamana graph index, in pure C#

**Status**: ✅ shipped since 2.1.0 (`SharpCoreDB.VectorSearch`, optional NuGet package) · **Engine**: pure C# Vamana graph (in-memory) · **Roadmap**: epic #968

SharpCoreDB ships **three** vector indexes — `FLAT` (exact), `HNSW`, and **`DISKANN`** — inside one encrypted database
file, with no native dependency and no second datastore to operate. `DISKANN` is the DiskANN-style graph (the Vamana
algorithm from *"DiskANN: Fast Accurate Billion-point Nearest Neighbor Search on a Single Node"*) written in C# for
.NET 11.

> Inspired by the `vector_diskann.rs` adapter in
> [munarium-datastore](https://github.com/iokaio/munarium) (which uses Microsoft's Rust `diskann` crate). SharpCoreDB
> keeps the *contract* — engine identity, recall measured against the exact oracle, incremental insert/prune — and not
> the dependency.

## What you get

| Capability | Detail |
|---|---|
| **Real Vamana graph** | Seeded parallel initialisation, greedy beam search, robust prune with α = 1.2, entry point from the medoid. Not a linear scan behind a fancy name. |
| **Recall you can measure** | `MeasureRecallAgainstExact(FlatIndex, k, queries)` compares every answer against the exact oracle; `Search(query, k, searchListSize)` widens the beam per query. |
| **Tunable build** | `MaxNeighbors` (R), `ConstructionSearchListSize` (L_build), `QuerySearchListSize` (L_search), `Alpha`, `BuildPasses`, `TargetRecall`. |
| **Incremental** | `Add` links a new vector into the published graph without rebuilding it (`GraphBuildCount` is the observable contract); `Remove` tombstones, and storage compacts past a threshold. |
| **Explains itself** | `SearchDiagnosed` returns distance computations, visited nodes, beam width, drained-vs-cut, and the tombstone rejections. |
| **Sealed graph artifact** | `ToGraphBytes()` / `FromGraphBytes()` — magic `SCDNDG01`, bounded counts, vectors + ids + adjacency + entry slot in one deterministic component that travels inside an artifact. |
| **Content-verified identity** | Engine id `diskann`, revision `1.0.0-csharp-vamana`, feature bit `vector.diskann.v1`, a v2 `ArtifactManifest` with `idx2-…` logical id and a canonical `artifact_id`. |
| **In SQL** | `CREATE VECTOR INDEX vx ON docs(embedding) USING DISKANN;` then `ORDER BY vec_distance_*(embedding, …) LIMIT k`. |

## Measured, not claimed

From [`PERFORMANCE_NOTES.md`](PERFORMANCE_NOTES.md) (one dev machine, Release build, single process, recall against the
exact `FlatIndex` — re-run it on your hardware before deciding):

| Corpus | Exact scan | DiskANN | Speedup | Recall@10 | Build |
|---|---|---|---|---|---|
| 10,000 × 256 dims, R=32, L_build=48, L_search=128 | 1,613 qps | 2,223 qps | 1.38× | 91.9% | 6.7 s |
| 100,000 × 128 dims, 3 build passes | 248 qps | 1,746 qps | **7.0×** | 80.6% | 129.3 s |
| 100,000 × 128 dims, L_search=512 | 248 qps | 459 qps | 1.85× | **94.9%** | 129.3 s |
| 100,000 × 128 dims, L_search=32, 3 passes | 248 qps | 5,579 qps | **22.5×** | 73.0% | — |

- Queries are effectively **allocation-free**: 184 B/query (the returned result array and nothing else).
- The graph's advantage is marginal below ~20K vectors and decisive at 100K. Those vectors are uniform random — close to
  the worst case for any graph index — so real embeddings should sit above the curve.
- Recall is graph-quality-bound, not beam-bound: `BuildPasses` is the cheap lever, `L_search` is the per-query knob.

## Use it

### SQL

```sql
CREATE TABLE docs (id INTEGER PRIMARY KEY, embedding VECTOR(1536));

CREATE VECTOR INDEX vx_docs_embedding ON docs(embedding) USING DISKANN;

SELECT id FROM docs
ORDER BY vec_distance_l2(embedding, '[...]')
LIMIT 10;
```

### C#

```csharp
using SharpCoreDB.VectorSearch.Index;

var config = DiskAnnConfig.HighRecall(dimensions: 1536);   // or DiskAnnConfig.Default(dimensions)
using var index = new DiskAnnIndex(config);

index.Add(rowId, embedding);
var hits = index.Search(queryEmbedding, k: 10);
var recall = index.MeasureRecallAgainstExact(flatIndex, k: 10, queries);
```

### With GraphRAG / hybrid search

`SharpCoreDB.HybridSearch` fuses the vector leg (any of the three engines) with the BM25 lexical leg **by rank**
(reciprocal-rank fusion, because a BM25 score and a cosine distance share no scale). See
[`GRAPHRAG_WITH_DISKANN_EXAMPLE.md`](GRAPHRAG_WITH_DISKANN_EXAMPLE.md) and
[`../graphrag/README.md`](../graphrag/README.md).

## What it is *not* (yet)

Honesty matters more than a headline:

- It is an **in-memory** Vamana graph. There is no memory-mapped adjacency and no product quantization on the search
  path yet — so the SSD-resident, billion-scale DiskANN positioning is **not** what ships today. The wording that
  overstated this (the "on-disk hierarchical graph … excellent for > 10M vectors" claim and its repeats) was corrected
  in issue #967; the quantization/on-disk decision itself is gated on a 1M-vector measurement in issue #966.
- SQL index parameters (`USING DISKANN(max_neighbors = 64, query_list_size = 200)`) are read, validated and persisted
  with the definition since #960, and since #961 a built graph survives a restart (the artifact carries the engine
  identity and the parameter map, and is discarded when either disagrees with the definition) — see
  [`DISKANN_SQL_DDL.md`](DISKANN_SQL_DDL.md).
- A filtered vector query uses the graph when its predicate is a key set (`Search(query, k, IVectorCandidateFilter)`,
  since #965): the traversal is the unfiltered one, the beam widens until `k` accepted results or a drained frontier,
  and `SearchDiagnosed` says which. Any other `WHERE` still scans.

## Roadmap

Epic **#968 — DiskANN as a first-class engine**:
#960 config · #961 persistence · #962 row resolution (k rows, not the table) · #963 write maintenance · #965 filtered
search · #964 GraphRAG/hybrid use of the index · #967 contract pins + doc corrections (`DiskAnnContractTests` pins the
engine identity, the `1 - cos` sign convention, the `max(k, L_search)` beam floor and "empty = exhausted") · #966
quantization, gated.

Every one of those came from reading this checkout; the evidence per gap (file:line) lives in
[`../../specs/016-diskann-in-the-engine/spec.md`](../../specs/016-diskann-in-the-engine/spec.md).

## Read more

- [`README.md`](README.md) — the vector-search package overview
- [`DISKANN_SQL_DDL.md`](DISKANN_SQL_DDL.md) — the DDL reference
- [`PERFORMANCE_NOTES.md`](PERFORMANCE_NOTES.md) — the measured curve, what was optimised and what was rejected
- [`MUNARIUM_GAP_ANALYSIS_ROUND2.md`](MUNARIUM_GAP_ANALYSIS_ROUND2.md) — the module-by-module comparison this engine came from
- [`../graphrag/README.md`](../graphrag/README.md) — GraphRAG over the same vectors

