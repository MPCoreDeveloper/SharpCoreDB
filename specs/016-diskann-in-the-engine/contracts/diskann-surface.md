# Contract: the DiskANN surface this plan creates

**Feature**: `specs/016-diskann-in-the-engine` | **Created**: 2026-12-26

Everything below is **additive**: no existing SQL statement, public signature, enum value or wire field changes shape.

## 1. SQL surface

### 1.1 Declaring an index with parameters (E1)

```sql
-- bare form keeps working, with the documented defaults
CREATE VECTOR INDEX vx_docs_embedding ON docs(embedding) USING DISKANN;

-- parameterised form (new): parenthesised, comma-separated, key = value
CREATE VECTOR INDEX vx_docs_embedding ON docs(embedding)
    USING DISKANN(max_neighbors = 64, construction_list_size = 200,
                  query_list_size = 100, alpha = 1.2,
                  build_passes = 2, target_recall = 0.95);
```

Refusals (each names the offending key or value and registers nothing):

| Statement | Answer |
|---|---|
| `USING DISKANN(max_neighbours = 64)` | error naming `max_neighbours` (unknown parameter) |
| `USING DISKANN(max_neighbors = 2)` | error naming the bound (`4..256`) |
| `USING DISKANN(max_neighbors = abc)` | error: not an integer |
| `USING DISKANN(alpha = 0.5)` | error: `alpha` must be ≥ 1.0 |
| `USING DISKANN(max_neighbors = 32` | error: unterminated parameter list |

`USING HNSW(...)`/`USING FLAT(...)` are **not** part of this change; an HNSW parameter list keeps its current
behaviour (today: ignored) and is filed as its own follow-up rather than fixed here.

### 1.2 Querying with the index

Unchanged:

```sql
SELECT id FROM docs ORDER BY vec_distance_l2(embedding, '[1,0,0]') LIMIT 10;
```

New admission (E5) — a `WHERE` that reduces to an id set:

```sql
SELECT id FROM docs
WHERE collection_id = 7                       -- column must have a hash index
ORDER BY vec_distance_l2(embedding, '[1,0,0]') LIMIT 10;

SELECT id FROM docs
WHERE id IN (1, 2, 3, 7)                      -- an explicit id set
ORDER BY vec_distance_l2(embedding, '[1,0,0]') LIMIT 10;
```

Still refused (scan, exactly as today): `ORDER BY … DESC`, and any `WHERE` that is not a key set.

### 1.3 Explain

```text
Vector Index Scan (DiskAnn, count=10000, R=64, L_build=200, L_search=100, diskann@1.0.0-csharp-vamana)
Vector Index Scan (DiskAnn, filter=collection_id, beam=100..800, count=10000, ...)
```

The existing assertion `Assert.Contains("DiskAnn", plan)` (in `VectorQueryOptimizerTests`) stays true.

## 2. C# surface

### 2.1 Building a configured index (E1)

```csharp
// existing, unchanged
IVectorIndex BuildIndex(ITable table, string tableName, string columnName,
                        VectorIndexType indexType, HnswConfig? config = null);

// new overload: the DiskANN knobs reach the engine
IVectorIndex BuildIndex(ITable table, string tableName, string columnName,
                        VectorIndexType indexType, DiskAnnConfig diskAnn);

// new default interface member on IVectorQueryOptimizer (custom optimizers keep compiling)
void BuildIndex(ITable table, string tableName, string columnName,
                string indexType, IReadOnlyDictionary<string, string>? parameters)
    => BuildIndex(table, tableName, columnName, indexType);
```

### 2.2 Persistence (E2)

```csharp
byte[]? TrySerialize(string tableName, string columnName);          // now also HNSW *and* DISKANN
bool LoadSerialized(ITable table, string tableName, string columnName,
                    string indexType, byte[] artifact);            // now accepts "DISKANN"
```

Contract: a corrupt, truncated or foreign payload restores **nothing** and returns `false`; no exception escapes the
open. A payload whose engine revision or parameters disagree with the declared definition is discarded.

### 2.3 Write maintenance (E4)

```csharp
// default interface members on IVectorQueryOptimizer, called after the row is durable
void OnRowChanged(ITable table, string tableName, object rowKey, float[]? vector) { }
void OnRowRemoved(ITable table, string tableName, object rowKey) { }
```

Contract: if the optimizer cannot apply the change it drops the live index; the query then scans. It never fails the
write and never leaves a stale graph answering.

### 2.4 Filtered search (E5)

```csharp
public interface IVectorCandidateFilter
{
    bool Accept(long id);
    int? MaxCandidates { get; }
}

// default interface member on IVectorIndex: not supported by default
IReadOnlyList<VectorSearchResult> Search(ReadOnlySpan<float> query, int k, IVectorCandidateFilter? filter)
    => throw new NotSupportedException();
```

`DiskAnnIndex` implements it as a predicated beam; `SearchDiagnosed` reports the filter rejections.

### 2.5 Engine contract (E7, pinned by tests)

```csharp
DiskAnnIndex.EngineId       == "diskann"
DiskAnnIndex.EngineRevision == "1.0.0-csharp-vamana"   // Munarium.NET: "diskann@1.0.0-csharp-vamana"
DiskAnnIndex.FeatureBit     == "vector.diskann.v1"
// distance sign: lower is better; cosine → 1 - cos (parallel 0, orthogonal 1, antiparallel 2)
// beam: effective L = max(k, configured L_search)
// an empty index answers with zero results and diagnostics.Exhausted == true
```

## 3. Wire/protocol contract

Nothing changes: `IndexType.DISKANN = 5` keeps its value and its `OriginalName("DISKANN")` (additive protocol fields
only, as in issue #546). `information_schema` reporting gains the parameters only if the protocol already has a place
for them; otherwise it stays out of the wire and is reported through `GetExplainPlan`/the manifest.
