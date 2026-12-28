# Feature Specification: DiskANN in the engine — where it belongs, what is still missing, and what is rejected

**Feature Branch**: `[016-diskann-in-the-engine]`

**Created**: 2026-12-26

**Status**: **Plan and issues only — no product code in this delivery** (owner instruction, 2026-12-26)

**Input**: Owner question: "we hebben eerder in dit project DISKANN gebruikt `D:\repos\MPCoreDeveloper\Munarium.NET` … wil
dat je goed onderzoekt of dat ook gebruikt kan worden om sharpcoredb te verbeteren … of een van de graph libraries …
houdt er rekening mee dat munarium.net ook sharpcoredb gebruikt dus misschien hoort diskann wel in sharpcoredb en niet
in munarium??? onderzoek dit zorgvuldig maak een plan volgens spec-kit of wijs het af"

**Related**: [`docs/Vectors/MUNARIUM_GAP_ANALYSIS_ROUND2.md`](../../docs/Vectors/MUNARIUM_GAP_ANALYSIS_ROUND2.md) (M1–M4
that already landed), [`docs/Vectors/PERFORMANCE_NOTES.md`](../../docs/Vectors/PERFORMANCE_NOTES.md) (the measured
recall/latency curve), Munarium.NET `docs/sources-and-retrieval.md` §"The persisted index, and what the engine already
does".

**Issues**: epic **#968**; children **#960** (E1 config), **#961** (E2 persistence), **#962** (E3 row fetch),
**#963** (E4 writes), **#965** (E5 filtered search), **#964** (E6 graph libraries), **#967** (E7 contract + docs),
**#966** (E8 quantization, gated).

## 1. The answer (decision)

**DiskANN already lives in SharpCoreDB, and it stays there.** It was ported as a pure C# **Vamana** graph into
`SharpCoreDB.VectorSearch` in 2.1.0 and has since reached parity with the Rust reference adapter
(`munarium/server/src/munarium-datastore/src/vector_diskann.rs`, Microsoft's `diskann` crate pinned at `=0.56.0`):
engine identity (`diskann` + `vector.diskann.v1`), v2 artifact manifest, a sealed graph component, incremental insert
with tombstones + compaction, diagnosed search, and a recall crossover measured against the exact oracle.

**Munarium.NET has zero DISKANN source.** Its vector leg *is* SharpCoreDB's: `SharpCoreDbRetriever.cs:54-55` constructs
`FlatIndex` or `DiskAnnIndex`, and `VectorIndexKind.cs:35-36` builds its index-version fingerprint from
`DiskAnnIndex.EngineId` + `DiskAnnIndex.EngineRevision`. A second DiskANN in Munarium.NET would be a second engine
identity over the same corpus — exactly what "two engines over one corpus return different answers, so the engine
belongs in the version's identity" was written to prevent.

**So this is not accepted as "move DiskANN into SharpCoreDB" (it is there) and not rejected either.** What the
investigation did find is that **the graph is done and the engine around it is not**: a declared DISKANN index cannot
be configured, does not survive a restart, answers a query by materialising the whole table first, goes stale after a
write, cannot be filtered, and neither graph library uses it. That is the plan below (E1–E8), scoped to **SharpCoreDB**.
Munarium.NET needs no code for it; it gains the persisted-index route its own documentation names as the next step.

**Rejected outright** (see §8): a DiskANN implementation in Munarium.NET; the Rust `diskann` crate or any FFI; an
SSD-resident mmap/PQ engine before a memory ceiling is measured; moving the engine into `SharpCoreDB.Graph`.

## 2. What exists today (verified 2026-12-26)

| Claim | Evidence |
|---|---|
| Real Vamana graph, not a linear scan | `src/SharpCoreDB.VectorSearch/Index/DiskAnnIndex*.cs` (9 partials) + `DiskAnnConfig.cs`: seeded parallel init, robust prune with alpha, entry slot, beam search; `MeasureRecallAgainstExact` |
| Engine identity is already the artefact contract | `DiskAnnIndex.cs:32-38` (`EngineId = "diskann"`, `EngineRevision = "1.0.0-csharp-vamana"`, `FeatureBit = ArtifactFeatures.DiskAnn`); Munarium.NET consumes both strings (`VectorIndexKind.cs:35-36`) |
| Configurable in C# | `DiskAnnConfig.cs`: `MaxNeighbors`, `ConstructionSearchListSize`, `QuerySearchListSize`, `TargetRecall`, `Alpha`, `BuildPasses`, `HighRecall()` |
| Incremental insert, tombstones, compaction | `DiskAnnIndex.Store.cs:49-129`; `DiskAnnIndex.Incremental.cs`; `DiskAnnIndex.Compact.cs`; `GraphBuildCount` is the observable contract (`DiskAnnIndex.cs:61`) |
| Per-query beam | `DiskAnnIndex.Search.cs:41` `Search(query, k, searchListSize)`; `SearchDiagnosed` (`:65`) |
| A sealed graph codec already exists | `DiskAnnIndex.GraphBytes.cs:49` `ToGraphBytes()` / `:129` `FromGraphBytes()` (magic `SCDNDG01`, version, bounds-checked, compacts first) |
| Measured performance | `docs/Vectors/PERFORMANCE_NOTES.md`: 100K vectors, 7.0× at 80.6% recall@10 and 22.5× at 73.0%; 184 B/query |
| The persisted-index path exists for HNSW only | `docs/CHANGELOG.md:2841-2856`; `VectorIndexManager.cs:317-323` (`TrySerialize` → `HnswIndex` only) and `:338-346` (`LoadSerialized` → `"HNSW"` only) |
| The reference adapter's contract | `munarium/.../vector_diskann.rs:65-72` (identity), `:81-158` (`GraphParams` ↔ plan map: "a diskann plan that omits a knob is refused rather than defaulted"), `:579-668` (build + validation before allocation), `:676-825` (`to_bytes`/`from_bytes`); `tests/diskann_contract.rs` |

## 3. What is missing (the nine gaps this plan closes)

Each gap is a claim a user can observe today, with the line that makes it true.

| # | Gap | Evidence |
|---|---|---|
| G1 | **`USING DISKANN(...)` parameters are parsed and thrown away.** The parser only does `StartsWith("DISKANN")`, the optimizer's `BuildIndex` has no parameter channel, and the manager hardcodes the defaults — while the documentation prints a `WITH (...)` dial. A user asking for `max_neighbors = 64` silently gets 32. | `Services/SqlParser.DDL.cs:1915-1928`; `VectorQueryOptimizer.cs:103-117`; `VectorIndexManager.cs:261-268` (hardcoded `MaxNeighbors = 32, ConstructionSearchListSize = 200, QuerySearchListSize = 100, TargetRecall = 0.95`); `docs/Vectors/DISKANN_SQL_DDL.md:10-26` |
| G2 | **No C# route to a configured DiskANN through the engine.** `BuildIndex` accepts `HnswConfig? config` only; `VectorSearchOptions` carries HNSW defaults (`DefaultM`, `DefaultEf*`) and no DiskANN defaults. | `VectorIndexManager.cs:132-137`; `VectorSearchOptions.cs:19-38` |
| G3 | **A DISKANN index does not survive a restart.** `TrySerialize` serializes `HnswIndex` only and `LoadSerialized` refuses any type that is not `"HNSW"` — although `ToGraphBytes`/`FromGraphBytes` exist. The persistence pass therefore skips the index (`TrySerializeIndex` → null → `continue`) and the restore returns `false`; after a reopen there is no index, `CanOptimize` is false, and the query **silently falls back to a full scan**. | `VectorIndexManager.cs:317-323`, `:338-346`; `Database/Core/Database.VectorArtifacts.cs:114`, `:191`; `VectorQueryOptimizer.cs:30-39` |
| G4 | **A vector query materialises the table.** `ExecuteOptimized` calls `table.Select(null, null, true, noEncrypt)` — every row — and then picks the k rows by index id. At 100K rows the ANN search is dwarfed by building 100K dictionaries. The index ids are `Select()` ordinals (`id++` per row), so they also shift after a delete. | `VectorQueryOptimizer.cs:71`, `:76`; `VectorIndexManager.cs:162-175` |
| G5 | **Writes do not touch the live index.** `index.Add` is called from `VectorIndexManager.BuildIndex` and nowhere else; `src/SharpCoreDB` has no reference to `IVectorIndex`/`VectorIndexManager` at all (one comment). The live graph therefore answers a stale question until reopen. The incremental insert the engine already supports is unused. | grep of `src/SharpCoreDB`: only `SqlParser.DDL.cs:1943` (comment); `DiskAnnIndex.Store.cs:87-94` |
| G6 | **No filtered search.** `TryExecuteVectorOptimized` refuses *any* `WHERE` (correctly: post-filtering a limited set drops rows), so a filtered vector query always scans. Nothing in `IVectorIndex` can express a predicate. | `SqlParser.DML.cs:2664`; `Index/IVectorIndex.cs:45` |
| G7 | **The recall dial is unreachable and one knob is dead.** `TargetRecall` is written into the manifest and read nowhere else; the optimizer cannot ask for a wider beam; `BuildPasses`/`Alpha` cannot be set from SQL or from the manager. | `DiskAnnConfig.cs:50`; `DiskAnnIndex.Store.cs:27`; `VectorQueryOptimizer.cs:68` |
| G8 | **The graph library never uses the vector index.** GraphRAG's semantic leg is an O(N) cosine scan over a process cache or the whole table, and `CreateEmbeddingTableAsync` declares a **plain** `CREATE INDEX … ON t(embedding)` on a `VECTOR` column — an index that cannot answer a similarity query. `HybridGraphVectorOptimizer` takes `TableStatistics.HasVectorIndex` and ignores it (its own comment: "All rows must be scanned"). | `Graph.Advanced/GraphRAG/VectorSearchIntegration.cs:42`, `:79-80`, `:143-160`; `Graph/HybridGraphVectorOptimizer.cs:143-157`, `:240` |
| G9 | **The docs claim what the code does not do.** `VectorIndexType.DiskAnn` advertises "on-disk hierarchical graph … memory-mapped layers with selective disk reads … Excellent for >10M vectors"; `VectorStorageFormat.IndexTypeSuffix` says "(FLAT or HNSW)"; `DISKANN_SQL_DDL.md` documents `WITH (…)`. The engine is a RAM-resident Vamana graph, and quantization exists unused (`ScalarQuantizer`, `BinaryQuantizer` — their only callers are their own tests). | `Index/VectorIndexType.cs:26-32`; `Storage/VectorStorageFormat.cs:52`; `docs/Vectors/DISKANN_SQL_DDL.md:14`; `Quantization/*` |

## 4. Ownership: where DiskANN belongs (the owner's question, answered)

| Candidate home | Verdict | Why |
|---|---|---|
| `SharpCoreDB.VectorSearch` (today) | **Keep it here** | It is the optional package that owns `IVectorIndex`, `VectorIndexManager`, the DDL type strings, the artifact manifest and the persisted index. `SharpCoreDB.Graph` and `Graph.Advanced` depend on this package, not the other way round. |
| `Munarium.NET` (a second implementation) | **Reject** | Zero DISKANN source lives there; it consumes `DiskAnnIndex` and folds `EngineId@EngineRevision` into its index-version identity. A second engine would fork that identity and the recall guarantees with it. |
| `SharpCoreDB.Graph` / `Graph.Advanced` | **Reject moving the engine; accept consuming it** | The graph packages should *call* the index (E6) — their job is graph traversal, hybrid planning and GraphRAG ranking, not vector indexing. |
| The Rust `diskann` crate via FFI | **Reject** | Round 2 already decided this (`MUNARIUM_GAP_ANALYSIS_ROUND2.md` §11): keep the *contract* (engine identity, recall/latency vs the oracle, incremental insert/prune), not the dependency. A native library would break the any-CPU / NativeAOT promise the product is sold on. |
| An on-disk (mmap + PQ) engine | **Reject for now — gate it (E8)** | The name promises SSD residency; the measured numbers do not yet show a memory wall (100K vectors is measured, 1M is not). Constitution III: no architecture change without a measurement that demands it. |

## 5. User scenarios & testing

### User Story 1 — A DISKANN index is configured by the statement that declares it (Priority: P1)

A developer writes `CREATE VECTOR INDEX vx ON docs(embedding) USING DISKANN(max_neighbors = 64, query_list_size = 200)`
and gets a graph with `R = 64` and a beam of 200 — after a restart too. A typo (`max_neighbours`) fails the statement
instead of being ignored, because a silently dropped dial is a lie about the index.

**Why this priority**: a parameter that is accepted and ignored is worse than one that does not exist (G1, G2, G7).

**Independent Test**: build the index, close, reopen, read the parameters back through `GetExplainPlan` /
`GetManifest`; assert the engine's `DiskAnnConfig` carries them. A second test asserts the engine refuses an unknown
key and an out-of-range value.

**Acceptance Scenarios**:

1. **Given** a table `docs(id INTEGER PRIMARY KEY, embedding VECTOR)`, **When** `CREATE VECTOR INDEX … USING
   DISKANN(max_neighbors = 64)`, **Then** the built index reports `MaxNeighbors = 64` and its manifest records it.
2. **Given** the same database closed and reopened, **When** the definition is read, **Then** the parameters are still
   the declared ones and the index built by the restore uses them.
3. **Given** `USING DISKANN(max_neighbours = 64)`, **When** the statement runs, **Then** it throws naming the unknown
   parameter, and no index is registered.
4. **Given** `USING DISKANN` with no parentheses, **When** the statement runs, **Then** the documented defaults apply
   (`MaxNeighbors = 32`, `ConstructionSearchListSize = 200`, `QuerySearchListSize = 100`, `Alpha = 1.2`,
   `BuildPasses = 2`).

### User Story 2 — A DISKANN index survives a restart (Priority: P1)

A `USING DISKANN` index is stored as the same kind of artifact an HNSW index already is, so the first query after a
reopen answers from the stored graph instead of rebuilding it — and a graph whose vectors have since changed is
refused rather than trusted.

**Why this priority**: this is the route Munarium.NET's own `docs/sources-and-retrieval.md` names
("`VectorStorageFormat.VectorIndexPrefix`, a persisted vector index … can be adopted"); today it returns false for
DISKANN and the query silently scans (G3).

**Independent Test**: the shipped-package test that pins HNSW persistence (`VectorIndexPersistenceTests`) re-run with
`USING DISKANN`, on directory and single-file layouts.

**Acceptance Scenarios**:

1. **Given** a built DISKANN index and a query answered from it, **When** the database is closed and reopened,
   **Then** the same ids and distances are returned and the graph was restored rather than rebuilt.
2. **Given** a built DISKANN index, **When** a row's embedding is inserted/changed/deleted before close, **Then** the
   artifact is not left behind for the next open to trust, and the next query scans instead.
3. **Given** an artifact whose declared parameters or engine revision differ from the definition, **When** the database
   opens, **Then** it is discarded and nothing is restored.
4. **Given** an artifact with a foreign magic or a truncated body, **When** the database opens, **Then** no index is
   live (the query scans) and no exception escapes the open.

### User Story 3 — A vector query reads k rows, not the table (Priority: P1)

`SELECT id FROM docs ORDER BY vec_distance_l2(embedding, '[...]') LIMIT 10` on a 100,000-row table reads the 10 matched
rows instead of materialising 100,000 dictionaries. The answer is identical to what the scan would return for the same
index.

**Why this priority**: it is the largest single cost on the optimized path and it applies to all three engines; it is
also what makes the measured 7×–22× of the graph reachable from SQL (G4).

**Independent Test**: a counting `ITable` decorator asserts how many rows the optimizer read; a parity test asserts the
optimized answer equals the scan answer for the same corpus.

**Acceptance Scenarios**:

1. **Given** a 100,000-row table with a vector index, **When** the top-10 query runs, **Then** at most 10 rows (plus
   any misses) are materialised, and the ids/distances equal the unoptimized scan's answer for the exact engine.
2. **Given** a table whose rows have a primary key and an index id that is no longer the `Select()` ordinal (a row was
   deleted), **When** the query runs, **Then** the returned rows are the right rows.
3. **Given** an index with no resolvable row key mapping, **When** the query runs, **Then** the optimizer declines and
   the query scans (never a guess).
4. **Given** the projection (`SELECT id, vec_distance_l2(...) AS d`), **When** the optimized path answers, **Then** the
   columns and the `distance` value keep the shape the current DML tests pin.

### User Story 4 — Writes keep the index in step (Priority: P2)

After an `INSERT`, `UPDATE` or `DELETE` that changes an embedding, the optimized answer equals the scan answer without a
reopen — and a DiskANN insert links into the published graph instead of rebuilding it.

**Why this priority**: today the live graph answers a stale question (G5), and the engine already has the incremental
insert that makes the fix cheap (`GraphBuildCount` proves no rebuild).

**Independent Test**: for Flat, HNSW and DiskANN: mutate the vector column, then assert optimized == scan and (for
DiskANN) `GraphBuildCount` unchanged.

**Acceptance Scenarios**:

1. **Given** a built index, **When** a row is inserted, **Then** it is returned by the optimized query without a reopen.
2. **Given** a built index, **When** a row's embedding is updated, **Then** the old vector no longer wins its own query.
3. **Given** a built index, **When** a row is deleted, **Then** it is not returned and the remaining graph stays
   navigable (recall gate).
4. **Given** an engine or a column that cannot be maintained incrementally, **When** a write occurs, **Then** the live
   index is dropped (the query scans) instead of answering from a stale graph.

### User Story 5 — A filtered vector query uses the index when the filter is a key set (Priority: P2)

`SELECT … WHERE collection_id = ? ORDER BY vec_distance_l2(embedding, …) LIMIT 10` uses the index when `collection_id`
is indexed: the beam traverses the graph and accepts only ids that match, widening until k are found or the frontier
drains. Diagnostics say how many candidates the filter rejected. Anything that is not a key set keeps scanning.

**Why this priority**: it is what makes a per-collection / per-version / per-tenant vector query possible at all
(G6); Munarium.NET's retrieval is per index version, which is exactly such a predicate.

**Independent Test**: a corpus with a 10% selective predicate: filtered recall@10 against the filtered exact scan, plus
the diagnostics counters.

**Acceptance Scenarios**:

1. **Given** `docs(collection_id, embedding)` with an index on `collection_id`, **When** the filtered top-10 query runs,
   **Then** every returned row matches the predicate and filtered recall@10 meets the gate.
2. **Given** a predicate that matches fewer than k rows, **When** the query runs, **Then** exactly those rows are
   returned and the diagnostics report the rejections and the drained frontier.
3. **Given** a predicate that cannot be reduced to an id set, **When** the query runs, **Then** it scans (today's
   behaviour stays the default).
4. **Given** no `WHERE`, **When** the query runs, **Then** the answer is byte-for-byte what it is today.

### User Story 6 — The graph libraries stop scanning (Priority: P2)

GraphRAG's semantic leg uses the vector index that the embedding table declares, and the hybrid graph/vector optimizer
accounts for an index instead of assuming a full scan.

**Why this priority**: it is the only part of the answer that touches "one of the graph libraries" directly (G8);
both changes are small and opt-in.

**Independent Test**: `SemanticSimilaritySearchAsync` over a table with a DISKANN index returns the same top-k as the
scan on a small corpus; `OptimizeHybridQuery` picks vector-first when an index exists.

**Acceptance Scenarios**:

1. **Given** an embedding table with `CREATE VECTOR INDEX … USING DISKANN`, **When** the opt-in is set, **Then**
   `SemanticSimilaritySearchAsync` answers from the index and not from the process cache.
2. **Given** no declared index, **When** the semantic search runs, **Then** today's cosine scan is used and today's
   answers do not move.
3. **Given** `TableStatistics.HasVectorIndex = true`, **When** the hybrid query is optimised, **Then** the vector leg's
   estimated cost reflects an index scan (log-shaped), not `rows × 0.01 ms`.

### User Story 7 — The engine identity is a contract, not an implementation detail (Priority: P3)

`DiskAnnIndex.EngineId`, `EngineRevision` and `FeatureBit` are consumed outside this repository: Munarium.NET builds an
index version's identity out of `EngineId@EngineRevision`, and the artifact verifier gates on the feature bit. A change
to either must fail a test here rather than silently invalidate someone else's index versions.

**Why this priority**: it is cheap, it is a public contract, and the upstream crate pins exactly this
(`tests/diskann_contract.rs`). It also pins the distance sign convention ("lower is better, `1 - cosine`") that the
whole optimizer path assumes.

**Independent Test**: a `DiskAnnContractTests` class that fails if any of the pinned values or semantics moves.

**Acceptance Scenarios**:

1. **Given** the pinned contract, **When** `EngineId`/`EngineRevision`/`FeatureBit` change, **Then**
   `DiskAnnContractTests` fails and names Munarium.NET's fingerprint.
2. **Given** a query vector of the wrong length, **When** it is searched, **Then** the error is raised before any
   allocation sized by that length.
3. **Given** a non-finite component in a vector, **When** it is added, **Then** the add is refused.
4. **Given** `k` larger than the configured `L_search`, **When** the search runs, **Then** the effective beam is
   `max(k, L_search)`.
5. **Given** an empty index, **When** it is searched, **Then** the result is empty and the diagnostics say *exhausted*,
   not *cut*.

### Edge Cases

- Empty index, single vector, and `k` greater than the live count.
- A vector of the wrong dimension; a non-finite component; a zero-length vector.
- Tombstoned neighbours during an incremental insert; compaction triggered mid-session.
- An artifact with a foreign magic, a truncated body, a version the reader does not know, a count near `long.MaxValue`.
- An artifact whose parameters disagree with the current definition (R=32 stored, R=64 declared).
- A read-only open that finds a stale artifact: it must not load it and must not write.
- A table with no primary key (`_rowid` locator) — the id → row mapping must still resolve.
- `DELETE` that shifts the `Select()` order — the index ids must not be ordinals.
- A filtered query whose predicate matches fewer than `k` rows, and one that matches none.
- A filtered query on each engine — **decided in issue #965**: `DiskAnnIndex` widens the beam (`max(k, L_search)`, ×2
  per refill, ceiling `64 * k` or the live count, stopping at `k` accepted or a drained frontier) and
  `FlatIndex` applies the filter during its exact scan; `HnswIndex` **refuses** a filter with
  `NotSupportedException` rather than post-filtering its top-k (one greedy list per layer has no refill loop), so the
  SQL route scans — a shorter answer is never silent. `IVectorIndex`'s filtered `Search` is a default interface member
  that throws, so an index written before #965 keeps compiling and the caller scans.
- Two databases with the same table/column names (the existing `CreateScoped` mechanism must keep them apart).

## 6. Requirements

### Functional Requirements

- **FR-001**: `CREATE VECTOR INDEX … USING DISKANN(params)` MUST parse a parenthesised parameter list
  (`max_neighbors`, `construction_list_size`, `query_list_size`, `alpha`, `build_passes`, `target_recall`), persist it
  with the index definition, and apply it to the engine. An unknown key or an out-of-range value MUST fail the statement.
- **FR-002**: `USING DISKANN` without a parameter list MUST keep working with the documented defaults.
- **FR-003**: `IVectorQueryOptimizer.BuildIndex` MUST gain a parameter channel for the engine's configuration as a
  **default interface member**, so an existing custom optimizer keeps compiling; `VectorIndexManager.BuildIndex` MUST
  accept a `DiskAnnConfig` (or the same options record) as well as the existing `HnswConfig`.
- **FR-004**: `VectorSearchOptions` MUST carry the DiskANN defaults (`DefaultDiskAnnMaxNeighbors`,
  `DefaultDiskAnnConstructionListSize`, `DefaultDiskAnnQueryListSize`, `DefaultDiskAnnBuildPasses`,
  `DefaultDiskAnnAlpha`).
- **FR-005**: `VectorIndexManager.TrySerialize` MUST serialize a `DiskAnnIndex` through `ToGraphBytes`, and
  `LoadSerialized` MUST restore `"DISKANN"` through `FromGraphBytes`. A corrupt or incompatible payload MUST restore
  nothing (no index, no exception) so the caller scans.
- **FR-006**: The persisted artifact MUST record the engine id/revision and the graph parameters, and a restore MUST
  refuse when they disagree with the declared definition.
- **FR-007**: `ExecuteOptimized` MUST read only the k matched rows (through a stable id → row-key mapping), not the
  table; when no mapping exists it MUST decline (return null) and let the query scan.
- **FR-008**: The index id MUST be the row's identity (primary key value or internal `_rowid`), not the `Select()`
  ordinal, so a delete cannot shift it.
- **FR-009**: Write paths MUST apply `Add`/`Remove` to a live index when the vector column changes, and MUST drop the
  live index when it cannot (never answer from a stale graph).
- **FR-010**: `IVectorIndex` MUST gain an optional filtered search (default member = not supported). `DiskAnnIndex` MUST
  implement a predicated beam search that widens `L_search`, and MUST report `CandidateDiagnostics` with the filter
  rejections and their reason.
- **FR-011**: SQL MUST keep refusing `WHERE` and `DESC` unless the predicate reduces to an id set the index can be given
  (`IN (…)`, equality on an indexed column); everything else scans, exactly as today.
- **FR-012**: `SharpCoreDB.Graph.Advanced` `VectorSearchIntegration.SemanticSimilaritySearchAsync` MUST use a declared
  vector index behind an explicit opt-in, MUST keep today's scan as the default, and `CreateEmbeddingTableAsync` MUST
  declare a vector index rather than a plain index on a `VECTOR` column.
- **FR-013**: `HybridGraphVectorOptimizer` MUST use `TableStatistics.HasVectorIndex` in its vector cost estimate.
- **FR-014**: Contract tests MUST pin: `EngineId`, `EngineRevision`, `FeatureBit`, the `1 - cosine` sign convention, the
  dimension check before allocation, the non-finite refusal, `max(k, L_search)`, and empty-index = exhausted.
- **FR-015**: Documentation MUST match the code in the same change: `docs/Vectors/DISKANN_SQL_DDL.md`,
  `Index/VectorIndexType.cs`, `Storage/VectorStorageFormat.cs`, `docs/Vectors/README.md`, `docs/CHANGELOG.md`.
- **FR-016** *(gated by E8)*: the graph engine MUST accept an optional quantizer with a full-precision rescore depth,
  and the manifest MUST record the quantization parameters, so two builds with different quantization are two artifacts.

### Key Entities

- **Index definition** — what the DDL declared: index name, table, column, algorithm (`FLAT`/`HNSW`/`DISKANN`), the
  parameter map, the SQL text. Persisted with the table; survives a reopen.
- **Graph parameters** — the physical knobs of a Vamana graph (`max_neighbors`, `construction_list_size`,
  `query_list_size`, `alpha`, `build_passes`, `target_recall`), recorded in the artifact manifest.
- **Vector index artifact** — engine id/revision, index type, parameters, the vector-column fingerprint, and the opaque
  payload (a Vamana graph's bytes for DISKANN, the HNSW snapshot for HNSW).
- **Id → row-key map** — the bridge between an index id and the row that id names; the thing that makes an index answer
  resolvable without scanning the table.
- **Filtered search request** — a predicate the index can evaluate per candidate id, plus the beam policy (when to widen,
  when to stop) and the diagnostics that say what the filter rejected.

## 7. Success Criteria

- **SC-001**: `USING DISKANN(max_neighbors = 64, query_list_size = 200)` builds a graph that reports those values, and
  they are still reported after a close/reopen, on both storage layouts.
- **SC-002**: an unchanged DISKANN index is restored on open without a rebuild (a build counter / `GraphBuildCount`
  unchanged), and returns the same ids and distances as before the restart.
- **SC-003**: at 100,000 rows a top-10 vector query materialises 10 rows instead of 100,000 (counted), and the measured
  throughput is recorded in `docs/Vectors/PERFORMANCE_NOTES.md` with the encrypted and `NoEncryptMode=true` arms side by
  side and the harness cited.
- **SC-004**: after an insert, an update and a delete of an embedding, the optimized answer equals the scan answer in the
  same session for Flat, HNSW and DiskANN.
- **SC-005**: with a 10% selective indexed predicate, the filtered query returns only matching rows and its measured
  filtered recall@10 stays inside the gate the unfiltered graph meets; the diagnostics name the filter rejections.
- **SC-006**: `DiskAnnContractTests` is green and fails when `EngineRevision` (or the sign convention) is changed.
- **SC-007**: `HybridGraphVectorOptimizer` reports an index-shaped vector cost when `HasVectorIndex` is true, and
  GraphRAG's semantic leg answers from a declared index when the opt-in is set.

## 8. Rejected scope (explicitly out of scope)

1. **A DiskANN implementation inside Munarium.NET** — nothing to port (there is no DISKANN source there) and a second
   engine identity over one corpus is a defect by that project's own rule.
2. **The Microsoft `diskann` crate, or any Rust/native dependency** — the contract is worth keeping, the dependency is
   not (round 2 §11); it would break the any-CPU / NativeAOT promise.
3. **An SSD-resident engine (mmap adjacency + PQ codes + selective disk reads)** — gated: no measurement yet shows a
   memory wall; E8 starts with quantization and a 1M-vector measurement, and only then decides.
4. **New graph algorithms in `SharpCoreDB.Graph`** — the graph packages consume the index (E6); they do not own it.
5. **Changing `VectorIndexType.DiskAnn`, its name or the protocol enum value (`DISKANN = 5`)** — additive only.
6. **Filtered search by an arbitrary predicate** — only an id-set (key-set) filter; everything else keeps scanning,
   because post-filtering a limited set returns fewer rows than asked (the rule `SqlParser.DML.cs:2664` already states).
7. **A persisted full-text/lexical index** — Munarium.NET's `FullTextIndex` gap is its own thread, not this one.

## 9. Assumptions and risks

- **Assumption**: `xunit.v3` through the Microsoft.Testing.Platform executable; `SharpCoreDB.CI.slnf` is the build
  contract; no new NuGet package is needed by any of the epics.
- **Assumption**: both storage layouts (`directory`, single-file) must pass; the artifact mechanism
  (`Database.VectorArtifacts.cs`, `DatabaseExtensions.cs`) is the one seam to extend, not duplicate.
- **Risk (E3)**: an id → row-key map adds memory and a second thing to keep in step with the graph. Mitigation: it is
  built in the same pass as the graph, covered by the same fingerprint, and an absent map makes the optimizer decline
  rather than guess.
- **Risk (E4)**: touching the write path risks the durability canaries (`ReopenRoundTripMatrixTests`,
  `SingleFileDirectoryParityTests`, `FixedWidth*`). Mitigation: the index update is post-commit and best-effort; a
  failure drops the live index rather than failing the write.
- **Risk (E5)**: filtered search can return fewer than k rows. Mitigation: the diagnostics say so, and the SQL surface
  only uses the filter where the scan would return the same rows.
- **Risk (E6)**: GraphRAG answers could move. Mitigation: opt-in only; the default path stays byte-identical.
- **Risk (scope)**: E1–E4 all touch the vector query path. Mitigation: land them in the order of `tasks.md` and keep each
  one behind its own red test.

## 10. References

- `docs/Vectors/MUNARIUM_GAP_ANALYSIS_ROUND2.md` (§1a–1e landed milestones, §4.5 incremental DiskANN, §4.9 wiring, §11
  what not to port)
- `docs/Vectors/PERFORMANCE_NOTES.md` (recall/latency curve, 184 B/query, build cost centre)
- `docs/Vectors/DISKANN_SQL_DDL.md`, `docs/Vectors/GRAPHRAG_WITH_DISKANN_EXAMPLE.md`, `docs/Vectors/README.md`
- Upstream: `iokaio/munarium` → `server/src/munarium-datastore/src/vector_diskann.rs`, `tests/diskann_contract.rs`
- Consumer: `Munarium.NET` → `src/Munarium.Store.SharpCoreDb/SharpCoreDbRetriever.cs`, `VectorIndexKind.cs`,
  `docs/sources-and-retrieval.md`
- Local engine: `src/SharpCoreDB.VectorSearch/Index/DiskAnnIndex*.cs`, `VectorIndexManager.cs`,
  `VectorQueryOptimizer.cs`, `src/SharpCoreDB/Database/Core/Database.VectorArtifacts.cs`,
  `src/SharpCoreDB/Services/SqlParser.DDL.cs`, `src/SharpCoreDB/Services/SqlParser.DML.cs`,
  `src/SharpCoreDB.Graph/HybridGraphVectorOptimizer.cs`,
  `src/SharpCoreDB.Graph.Advanced/GraphRAG/VectorSearchIntegration.cs`




