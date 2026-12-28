# Tasks: DiskANN in the engine — epics, issues, tasks

**Feature**: `specs/016-diskann-in-the-engine` | **Created**: 2026-12-26

**Status**: planning only. Phase 1 (research + plan + issue filing) is done; the epics below are the implementation work
and **none of them is started** by this delivery.

**Issues**: epic **#968** — children **#960** (E1), **#961** (E2), **#962** (E3), **#963** (E4), **#965** (E5),
**#964** (E6), **#967** (E7), **#966** (E8, gated).

Sizes: **S** = one focused session, **M** = one long session or two, **L** = needs its own design pass.

## Phase 1 — Research, decision and plan (done, no product code)

- [x] T001 Inventory both sides: `SharpCoreDB.VectorSearch` (`DiskAnnIndex*.cs`, 9 partials + `DiskAnnConfig.cs`), the Rust reference
  (`munarium/server/src/munarium-datastore/src/vector_diskann.rs`, `tests/diskann_contract.rs`) and the consumer
  (`Munarium.NET` → `SharpCoreDbRetriever.cs`, `VectorIndexKind.cs`, `docs/sources-and-retrieval.md`). Result:
  DISKANN is in SharpCoreDB, Munarium.NET has zero DISKANN source and already folds `EngineId@EngineRevision` into its
  index-version identity.
- [x] T002 Trace every path a declared index takes: DDL (`SqlParser.DDL.cs:1876-1948`), optimizer
  (`VectorQueryOptimizer.cs:30-117`), manager (`VectorIndexManager.cs:132-368`), artifact seam
  (`Database.VectorArtifacts.cs:74-197`, `DatabaseExtensions.cs:413-520`), query refusal rules
  (`SqlParser.DML.cs:2644-2716`). Result: gaps G1–G9, each with a file:line.
- [x] T003 Record the decision and the rejected scope: `spec.md` §1, §4, §8.
- [x] T004 Write `spec.md`, `plan.md`, `tasks.md`, `data-model.md`, `contracts/diskann-surface.md`, `quickstart.md`,
  `checklists/requirements.md`.
- [x] T005 Filed the epic and the eight child issues: epic **#968**, children **#960** (E1), **#961** (E2), **#962**
  (E3), **#963** (E4), **#965** (E5), **#964** (E6), **#967** (E7), **#966** (E8). Each carries its evidence lines from
  `spec.md` §3, its tasks and its success criteria; labels `priority:p1`–`p3` (+ `performance` on #962/#966, `type:epic`
  + `type:roadmap` on the epic).

## Phase 2 — E1 (#960): the declared index is configured by the statement that declared it — S/M (done in #960)

- [x] T006 `Services/SqlParser.DDL.cs:1915-1928`: parse the optional `( key = value, … )` list after `USING DISKANN`;
  map `max_neighbors`, `construction_list_size`, `query_list_size`, `alpha`, `build_passes`, `target_recall`; throw on
  an unknown key, a non-numeric value and an out-of-range value (one shared validator with `DiskAnnConfig.Validate`).
- [x] T007 Persist the canonical parameter map on `PersistedIndexDto` (additive field, sorted keys, invariant culture)
  and read it back on reopen instead of re-parsing SQL; keep the SQL text as the record of the statement.
- [x] T008 `Interfaces/IVectorQueryOptimizer.cs`: add the parameter-carrying `BuildIndex` overload as a **default
  interface member** delegating to today's four-argument one; `VectorQueryOptimizer` and `VectorIndexManager` implement
  it; `VectorIndexManager.BuildIndex` gains a `DiskAnnConfig? diskAnn` overload beside `HnswConfig? config`.
- [x] T009 `VectorSearchOptions`: `DefaultDiskAnnMaxNeighbors` / `ConstructionListSize` / `QueryListSize` / `Alpha` /
  `BuildPasses`; `CreateIndex` reads them instead of literals; `GetExplainPlan` gains a DiskANN arm naming count, R,
  L_build, L_search and the engine revision.
- [x] T010 `DiskAnnDdlParameterTests` (red first): bare `USING DISKANN` keeps the defaults; `max_neighbors = 64` reaches
  `DiskAnnConfig`; unknown key throws and registers nothing; out-of-range throws; parameters survive close/reopen on both
  layouts; explain reports them. Plus `docs/Vectors/DISKANN_SQL_DDL.md` rewritten to the syntax that exists and a
  `docs/CHANGELOG.md` entry.

## Phase 3 — E2 (#961): a DISKANN index survives a restart — S/M (done in #961)

- [x] T011 `VectorIndexManager.TrySerialize`: a `DiskAnnIndex` arm → `ToGraphBytes()`; `LoadSerialized` accepts
  `"DISKANN"` → `FromGraphBytes`, with the same catch-and-`false` contract as HNSW (add `ArtifactException`).
- [x] T012 `Storage/VectorIndexArtifact.cs`: carry the engine id/revision and the parameter map; `RestoreVectorArtifacts`
  discards on a mismatch with the declared definition. Add `VectorStorageFormat.DiskAnnMagic` (the codec's `SCDNDG01`).
- [x] T013 `tests/SharpCoreDB.Tests/Vector/DiskAnnIndexPersistenceTests.cs`: a DISKANN twin of
  `VectorIndexPersistenceTests` (survives without a rebuild; discarded after a vector insert; nothing after `DROP
  INDEX`), both layouts, with the same counting-optimizer decorator.
- [x] T014 Refusals pinned: parameters differ from the definition → discarded; foreign magic → nothing restored;
  truncated body → nothing restored; a read-only open neither loads nor writes the stale artifact.
- [x] T015 `docs/CHANGELOG.md`: the persistence promise now covers DiskANN (the 2841 entry says HNSW only today).
- [x] T016 Verify the restore does not double-count the engine's build (build counter / `GraphBuildCount`), and that the
  restored graph returns the same ids and distances as the built one.

## Phase 4 — E3 (#962): a vector query reads k rows, not the table — M (done; T021 measured 2026-12-28)

- [x] T017 An id → row-key map built in `VectorIndexManager.BuildIndex` (primary key value, else the internal `_rowid`),
  kept beside the index, covered by the vector fingerprint, and invalidated with it.
- [x] T018 `VectorQueryOptimizer.ExecuteOptimized`: resolve each hit through the map (`FindByPrimaryKey` / the `_rowid`
  locator) instead of `table.Select(null, null, true, noEncrypt)`; keep the `distance` column and the row order; decline
  (return null) when the map is missing or an id does not resolve.
- [x] T019 `VectorQueryRowFetchTests` (red first, with a counting `ITable` decorator): k rows read, not N; the Flat answer
  equals the scan; a keyless table resolves through `_rowid`; a delete that shifts `Select()` order still returns the
  right rows; no map → the query scans.
- [x] T020 Parity: the existing `VectorQueryOptimizerTests` and the DML projection tests stay green; an optimized answer
  equals the scan answer for the same corpus and engine.
- [x] T021 Measure (constitution III): 100,000 rows, encrypted and `NoEncryptMode=true` side by side, through this
  repository's harness (`tests/SharpCoreDB.VectorSearch.Tests/VectorQueryRowFetchMeasurement.cs`, `SCDB_VECTOR_ROW_FETCH_MEASURE=1`);
  materialised rows and qps recorded in `docs/Vectors/PERFORMANCE_NOTES.md` §7 with the harness cited — 10 rows per
  query in both arms (10 point lookups, 0 whole-table reads); optimizer 4.95 ms / 196 qps encrypted vs 4.58 ms / 215 qps
  `NoEncryptMode=true`; SQL 6.37 ms / 156 qps vs 5.77 ms / 169 qps (median of 3 runs).
- [x] T022 `docs/CHANGELOG.md` entry.

## Phase 5 — E4 (#963): writes keep the index in step (or drop it) — M

- [x] T023 `Interfaces/IVectorQueryOptimizer.cs`: two default-member hooks (`OnRowChanged`, `OnRowRemoved`) called
  **after** the row is durable from `Table.Insert`/`Update`/`Delete` and their batch forms; the core assembly gains no
  reference to `SharpCoreDB.VectorSearch`.
- [x] T024 `VectorIndexManager`: translate the row key to the index id (T017's map) and call `Add`/`Remove`; on anything
  it cannot apply, drop the live index (the query scans) — never answer from a stale graph.
- [x] T025 `VectorIndexConsistencyTests` (red first): insert, update, delete of an embedding → optimized answer equals
  the scan answer in the same session, for Flat/HNSW/DiskANN, both layouts.
- [x] T026 DiskANN incremental path: `GraphBuildCount` unchanged over 50 inserts (reuse `DiskAnnIncrementalTests`), recall
  gate after deletes, compaction past the threshold.
- [x] T027 Persistence rule: a close after incremental writes re-serializes the current graph (E2's artifact) and the
  stale-vector discard test still guards the other side.
- [x] T028 Canaries green after the write-path change: `ReopenRoundTripMatrixTests`, `SingleFileDirectoryParityTests`,
  `FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`; `docs/CHANGELOG.md` entry.

## Phase 6 — E5 (#965): filtered vector search — M/L

- [ ] T029 `Index/IVectorIndex.cs`: `IVectorCandidateFilter` (`Accept(id)`, optional `MaxCandidates`) and a filtered
  `Search` overload as a **default interface member** that throws `NotSupportedException`.
- [ ] T030 `DiskAnnIndex.Search.cs`: predicated beam (expand through rejected nodes, emit only accepted ones), beam
  widening `max(k, L_search)` → ×2 per refill up to a documented ceiling, stop at k accepted or a drained frontier;
  `SearchDiagnosed` reports `Rejected`, `RejectionReason = "filter"`, `SearchList`, `Exhausted`.
- [ ] T031 `HnswIndex`: same contract (or an explicit `NotSupportedException` — decided in the issue, recorded in the
  spec's edge cases); `FlatIndex` post-filters legitimately because it scans everything.
- [ ] T032 `SqlParser.DML.cs`: the `WHERE` refusal becomes a narrow admission — `col IN (…)` or `col = ?` on a
  hash-indexed column that the index can map to ids; `DESC` and every other predicate still scan; `GetExplainPlan` names
  the filter and the beam.
- [ ] T033 `DiskAnnFilteredSearchTests` + `VectorOptimizerFilterTests` (red first): a 10% predicate returns only matching
  ids and holds the recall gate; fewer than k matches returns exactly those and says why; zero matches returns 0 rows;
  an unfiltered query is byte-identical to today.
- [ ] T034 `docs/CHANGELOG.md` entry.

## Phase 7 — E6 (#964): the graph libraries use the vector index — S/M

- [x] T035 `SqlIntegration/GraphRagSqlOptions.cs`: `UseVectorIndex` (default `false`).
- [x] T036 `GraphRAG/VectorSearchIntegration.cs`: `CreateEmbeddingTableAsync` declares a vector index instead of a plain
  index on the `VECTOR` column; `SemanticSimilaritySearchAsync` answers from a live `IVectorIndex` when the opt-in is
  set, and keeps today's cache/scan otherwise (same result shape).
- [x] T037 `Graph/HybridGraphVectorOptimizer.cs:143-157`: use `TableStatistics.HasVectorIndex` in the vector cost
  estimate (index-shaped vs `rows × 0.01 ms`); keep the no-index behaviour byte-identical.
- [x] T038 `GraphRagVectorIndexTests` + `HybridGraphVectorOptimizerTests` (red first).
- [x] T039 `docs/CHANGELOG.md` entry; `docs/Vectors/GRAPHRAG_WITH_DISKANN_EXAMPLE.md` corrected to what now exists.

> **E6 implementation notes (issue #964).** T036's index route goes through the planner
> (`ORDER BY vec_distance_cosine(embedding, @q) LIMIT k`), gated on `information_schema.indexes` declaring a vector
> index on the embedding column: the live graph lives in the database's own scoped `VectorIndexManager` and its
> id → row-key map is internal to `SharpCoreDB.VectorSearch`, so the planner is the one supported way to ask the index
> for a top-k. When the engine declines the index (`#1056` finding 2, `#962`) the same statement scans and the answer
> stays correct. T037 leaves the selectivity rule untouched for `HasVectorIndex == false` and decides the order from the
> two cost estimates when it is `true`. The index reports a hit's distance as a `float`, so the index leg and the cache
> leg agree to ~1e-7, not byte for byte — the ranking is equal, the last bit is not.

## Phase 8 — E7 (#967): identity and documentation are a contract — S

- [x] T040 `tests/SharpCoreDB.VectorSearch.Tests/DiskAnnContractTests.cs`: `EngineId`, `EngineRevision`, `FeatureBit`,
  `1 - cosine` values, dimension check before allocation, non-finite refusal, `max(k, L_search)`, empty = exhausted; the
  class comment names Munarium.NET's `EngineId@EngineRevision` fingerprint as the reason the strings are pinned.
- [x] T041 Correct `Index/VectorIndexType.cs:26-32` (the on-disk/mmap/>10M claim), `Storage/VectorStorageFormat.cs:52`
  (`(FLAT or HNSW)`), `docs/Vectors/README.md`, `docs/Vectors/DISKANN_SQL_DDL.md` §"Integration Notes".
- [x] T042 `docs/CHANGELOG.md` entry naming the corrected claims (the constitution keeps unflattering corrections in the
  record).
- [x] T043 Re-read every "DiskANN" claim in `docs/Vectors/*` and `README.md` against the code; anything that cannot be
  shown is rewritten or gated by E8.

> **E7 implementation notes (issue #967).** `DiskAnnContractTests` (14 cases, all green) pins the identity by value —
> `diskann`, `1.0.0-csharp-vamana`, `vector.diskann.v1` — plus the manifest that carries it, the `1 - cos` sign
> convention (parallel 0 / orthogonal 1 / antiparallel 2, through `DistanceMetrics`, through the norm-hoisted traversal
> form and through what `Search` reports), the dimension check and the non-finite refusal *before* the store touches its
> buffer (`EstimatedMemoryBytes` is unchanged, which is how "before allocation" is observable), the effective beam
> `max(k, L_search)` as `SearchDiagnosed` reports it, "empty index = exhausted" and a narrow beam over 400 vectors as
> the cut-not-exhausted counterpart. The wording pass found more than the three sites T041 named: `DiskAnnConfig`'s
> summary claimed "selective disk access", `docs/Vectors/TECHNICAL_SPEC.md`'s scaling table still listed
> `DiskANN (future Phase 5) … Disk-based`, `docs/Vectors/README.md` said the knobs were only settable from C#,
> `docs/Vectors/DISKANN.md` claimed filtered queries scan and listed #960/#961/#965/#967 as open, and so did the root
> `README.md` and `docs/promo/linkedin/POST.md`'s "Do not say" list. `DISKANN_SQL_DDL.md` has no "Integration Notes"
> section any more (it was rewritten by #960/#961) — its open-work paragraph was the equivalent claim and was corrected
> instead. No behaviour changed; the on-disk/quantization decision stays gated on E8's 1M-vector measurement (#966).

## Phase 9 — E8 (#966): quantization, then the on-disk decision (spike + decision, gated) — L, decision-gated

- [x] T044 Spike (time-boxed): wire `ScalarQuantizer` into the graph as an optional traversal index with a full-precision
  rescore depth; record `quantization`/`rescore_depth` in the manifest; measure recall at the same `L_search` and the
  memory saved.
- [x] T045 Measure 1M vectors (memory, build time, qps) with the encrypted and `NoEncryptMode=true` arms side by side —
  the number that decides whether an SSD-resident engine is justified at all.
  Done (#1080): `tests/SharpCoreDB.VectorSearch.Tests/DiskAnnScaleMeasurement.cs` (env-gated, `SCDB_DISKANN_MEASURE=1`),
  full run 2026-12-28, 1 000 000 rows × 128 dims, k = 10, cosine, R = 32 / L_build = 64 / L_search = 128, 2 passes;
  4 723 s for the four arms. Memory: 646 B/vector (EstimatedMemoryBytes 645,935,700) unquantized, 774 B/vector with
  sq8; working set 3.07–3.70 GB, peak 3.91 GB. Build: graph 727–768 s (none) and 1 519–1 663 s (sq8); seeding 8.9 s
  plaintext / 14.2 s encrypted. Queries: 0.59–1.49 ms index-only (665–1 652 qps), 0.69–1.56 ms through the optimizer
  (635–1 450 qps); the `NoEncryptMode=true` arm only wins at the row layer. Numbers, both arms and both traversals, in
  `docs/Vectors/PERFORMANCE_NOTES.md` §8; the T046 decision stands (no memory wall at 1M × 128 dims, the on-disk engine
  stays unbuilt).
- [x] T046 Decision note in `docs/Vectors/PERFORMANCE_NOTES.md` + an owner decision: build the on-disk engine (its own
  spec) or keep the docs saying "in-memory Vamana graph".

## Dependencies and order

- **E1 → E2**: the parameter map E1 persists is what E2's restore compares against. Land E1 first.
- **E3 before E4/E5**: the id → row-key map is the prerequisite for both write maintenance and filtering.
- **E2 independent of E3**: persistence can land in parallel with the row-fetch work (different parts of the manager).
- **E5 needs E3's map** (the filter column mapping reuses it).
- **E6 independent**: touches only the two graph packages; can land at any point after E1 (it may declare a diskann index).
- **E7 independent**: cheap, and its doc fixes should ride along with whichever epic touches the file.
- **E8 last, and only with a measurement**. Nothing in E8 blocks E1–E7.

## Notes

- Every epic carries a red test, a CHANGELOG entry and the documentation fix in the same change (constitution IV).
- No epic changes package versions, `global.json`, release metadata or the protocol (constitution V).
- Both storage layouts (`directory`, `single-file`) must be covered by the engine seam tests.
- Filed on GitHub (T005): epic **#968** with children **#960**, **#961**, **#962**, **#963**, **#964**, **#965**,
  **#966**, **#967**.
- Announcement material lives in `docs/promo/linkedin/` (`POST.md` + two rendered 1200×1200 images). Its **Do not say**
  section lists the claims that would be wrong today — keep it in step with E7/T041 and E8/T046 when those land.

