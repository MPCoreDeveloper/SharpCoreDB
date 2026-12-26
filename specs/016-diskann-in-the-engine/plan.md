# Implementation Plan: DiskANN in the engine

**Feature**: `specs/016-diskann-in-the-engine/spec.md` | **Created**: 2026-12-26

**Delivery rule**: executed **epic by epic** in the order below (E1 → E2 → E3 → E4 → E5 → E6 → E7 → E8-gated); each epic
has its own red proof, its tests, its CHANGELOG entry and its own documentation fix. No product code was written with
this plan.

## Technical context

- **Stack**: C# 15 / `net11.0`; xunit.v3 through the Microsoft.Testing.Platform executable
  (`tests/SharpCoreDB.VectorSearch.Tests/bin/Release/net11.0/SharpCoreDB.VectorSearch.Tests.exe -filterVSTest
  'FullyQualifiedName~<class>'`).
- **Area**: `src/SharpCoreDB` (`Services/SqlParser.DDL.cs`, `Services/SqlParser.DML.cs`,
  `Database/Core/Database.VectorArtifacts.cs`, `DatabaseExtensions.cs`, `Storage/VectorIndexArtifact.cs`),
  `src/SharpCoreDB.VectorSearch` (`VectorIndexManager.cs`, `VectorQueryOptimizer.cs`, `VectorSearchOptions.cs`,
  `Index/IVectorIndex.cs`, `Index/DiskAnnIndex*.cs`, `Index/VectorIndexType.cs`, `Storage/VectorStorageFormat.cs`),
  `src/SharpCoreDB.Graph` (`HybridGraphVectorOptimizer.cs`),
  `src/SharpCoreDB.Graph.Advanced` (`GraphRAG/VectorSearchIntegration.cs`, `SqlIntegration/GraphRagSqlOptions.cs`),
  `docs/Vectors/*`, `docs/CHANGELOG.md`.
- **Constraints**: both storage layouts; no breaking change to a public API (new members are default interface members or
  additive overloads); no new NuGet package; no protocol change beyond additive; `SharpCoreDB.CI.slnf` stays the build
  contract; the durability canaries stay green.

## Constitution check

| Principle | How this plan satisfies it |
|---|---|
| **I. Security and durability** | No change to encryption, WAL or the commit path. E4's index update is **post-commit and best-effort**; a failure drops the live index instead of failing the write. No artifact is written to a read-only handle (the existing rule in `RestoreVectorArtifacts`). |
| **II. SQLite compatibility is a floor** | The DDL gains an optional parameter list; `USING DISKANN` and `USING DISKANN(...)` both parse, and the existing DDL tests stay green. A statement with an unknown parameter **fails** rather than silently ignoring it — the same stance the engine takes elsewhere. |
| **III. Measured performance, honestly** | E3 and E5 each carry a measurement: encrypted and `NoEncryptMode=true` arms side by side, run through this repository's harness, cited to the file the number comes from, written into `docs/Vectors/PERFORMANCE_NOTES.md`. E8 is **gated on a measurement** — nothing on-disk is built before the 1M-vector memory number exists. |
| **IV. Verified quality, red-to-green** | Every epic starts with a test that fails on today's code. The eight existing regression canaries are re-run after E3/E4 (they touch the read and write paths). Test names follow `MethodName_StateUnderTest_ExpectedBehavior`. |
| **V. Optional, modular capability** | DISKANN stays inside the optional `SharpCoreDB.VectorSearch` package; `SharpCoreDB.Graph*` only gains an opt-in consumer. No version, `global.json` or release metadata change. |
| **Workflow** | This plan is the `/speckit-plan` artefact; `tasks.md` is `/speckit-tasks`. No GitHub issue is opened yet — that is the first action of the implementation session. |

**Verdict**: no violations; nothing to justify in Complexity Tracking beyond the additive API members listed there.

## Design per epic

### E1 — A declared DISKANN index is configured by the statement that declared it (G1, G2, G7)

- **Parse** (`Services/SqlParser.DDL.cs:1915-1928`): after `USING DISKANN`, an optional `( key = value, … )` list. Keys
  are case-insensitive and mapped onto `DiskAnnConfig`; unknown keys, non-numeric values and out-of-range values throw an
  `InvalidOperationException` naming the key (the same shape the other DDL refusals use). Range table:
  `max_neighbors ∈ [4, 256]`, `construction_list_size ∈ [10, 10_000]`, `query_list_size ∈ [10, 10_000]`,
  `alpha ≥ 1.0` and finite, `build_passes ≥ 1`, `target_recall ∈ (0, 1]` — the same bounds `DiskAnnConfig.Validate`
  already enforces, surfaced as one shared validator so the two cannot drift.
- **Persist** the parameter map on the definition. `PersistedIndexDto` already carries `Algorithm` + `Sql`; the
  canonical parameter map (sorted keys, `Key=Value`, invariant culture) joins it as an additive field, and the SQL text
  stays the record of the statement. A reopened database rebuilds the index with the same parameters because the map is
  read, not re-parsed from SQL.
- **Thread** (`VectorQueryOptimizer.BuildIndex`, `VectorIndexManager.BuildIndex`): a new default interface member on
  `IVectorQueryOptimizer` —
  `void BuildIndex(ITable table, string tableName, string columnName, string indexType, IReadOnlyDictionary<string, string>? parameters)`
  with the default implementation delegating to the four-argument overload (so a custom optimizer still compiles and
  simply ignores the parameters). `VectorIndexManager.BuildIndex` gains a `DiskAnnConfig? diskAnn = null` overload
  beside the existing `HnswConfig? config`.
- **Defaults** (`VectorSearchOptions`): `DefaultDiskAnnMaxNeighbors = 32`,
  `DefaultDiskAnnConstructionListSize = 200`, `DefaultDiskAnnQueryListSize = 100`, `DefaultDiskAnnAlpha = 1.2`,
  `DefaultDiskAnnBuildPasses = 2`; `CreateIndex` reads them instead of literals.
- **Explain** (`VectorQueryOptimizer.GetExplainPlan`): a DiskANN arm that names the count, `R`, `L_build`, `L_search`
  and the engine revision, e.g. `Vector Index Scan (DiskAnn, count=10000, R=64, L_build=200, L_search=100,
  diskann@1.0.0-csharp-vamana)`. The existing `VectorQueryOptimizerTests` assertion (`Assert.Contains("DiskAnn", plan)`)
  keeps passing.
- **Docs**: `docs/Vectors/DISKANN_SQL_DDL.md` is rewritten to the syntax that now exists (no invented `WITH (…)`).
- **Tests**: `DiskAnnDdlParameterTests` (parse, refuse unknown key, refuse out-of-range, defaults when bare, parameter map
  survives close/reopen, `information_schema`/`GetExplainPlan` reports the parameters).

### E2 — A DISKANN index survives a restart (G3)

- **Serialize** (`VectorIndexManager.TrySerialize`): add a `DiskAnnIndex` arm returning `ToGraphBytes()`; keep the HNSW
  arm as the first match. Nothing else changes in the engine's pass (`Database.VectorArtifacts.cs:114` already calls
  through `IVectorQueryOptimizer.TrySerializeIndex`).
- **Restore** (`VectorIndexManager.LoadSerialized`): accept `indexType == "DISKANN"` → `DiskAnnIndex.FromGraphBytes`,
  with the same catch-and-`false` contract as HNSW (`InvalidOperationException`, `IOException`, `ArgumentException`,
  plus `ArtifactException` for the checked reader). A refusal leaves no index behind.
- **Artifact metadata** (`Storage/VectorIndexArtifact.cs` + the new map from E1): the artifact records the engine id and
  revision and the parameter map; `RestoreVectorArtifacts` compares them with the declared definition and discards on a
  mismatch. `VectorStorageFormat` gains the missing `DiskAnnMagic` constant (the graph codec's `SCDNDG01`) so the magic
  is declared in one place like `HnswMagic`.
- **No duplicate seam**: the single-file layout still goes through `DatabaseExtensions.RestoreVectorArtifacts`; the
  change is inside the manager, so both layouts get it.
- **Tests**: `DiskAnnIndexPersistenceTests` — a DISKANN twin of `VectorIndexPersistenceTests` (`Index_SurvivesRestart_
  WithoutARebuild`, `VectorInsert_DiscardsTheArtifact`, `DropIndex_LeavesNothingToRestore`, both layouts) plus
  `Restore_ParametersDifferFromTheDefinition_IsDiscarded` and `Restore_ForeignMagic_RestoresNothing`.

### E3 — A vector query reads k rows, not the table (G4)

This is the largest single cost on the optimized path and it is engine-independent, so it lands before the write path.

- **The id contract first** (FR-008): an index id must name a row, not a position. `VectorIndexManager.BuildIndex`
  records `id → row key` while it walks the rows — the primary key value when the table has one, otherwise the internal
  `_rowid` — into a map kept beside the index and covered by the same vector fingerprint.
- **Resolve k rows** (`VectorQueryOptimizer.ExecuteOptimized`): replace `table.Select(null, null, true, noEncrypt)` +
  `allRows[(int)sr.Id]` with a per-id lookup through `ITable.FindByPrimaryKey` (or the `_rowid` locator), and return the
  rows in index order with the `distance` column injected exactly as today. When the map is missing, or an id does not
  resolve, the optimizer **declines** (returns null so `TryExecuteVectorOptimized` scans) — never a guess, never a
  shorter answer.
- **Projection unchanged**: `ProjectVectorRows` (`SqlParser.DML.cs:2715`) and the existing DML tests pin the shape; the
  `distance` value is still the index's distance for the engine that answered.
- **Measured** (constitution III): the 100K-row harness reports materialised rows and qps with the encrypted and
  `NoEncryptMode=true` arms side by side, into `docs/Vectors/PERFORMANCE_NOTES.md` §1 with the harness cited.
- **Tests**: `VectorQueryRowFetchTests` (a counting `ITable` decorator: k rows read, not N; the answer equals the scan
  for Flat; a table without a key resolves through `_rowid`; a delete that shifts `Select()` order still returns the
  right rows; an index with no map declines and the query scans).

### E4 — Writes keep the index in step (G5)

- **The hook**: the core table write paths (`Insert`, `Update`, `Delete` and their batch forms) notify the vector
  optimizer **after** the row is durable, through one narrow default-member hook on `IVectorQueryOptimizer`
  (`OnRowChanged(table, tableName, rowKey, vectorOrNull)` / `OnRowRemoved(table, tableName, rowKey)`), so the core
  assembly still never references `SharpCoreDB.VectorSearch` types.
- **The effect**: `VectorIndexManager` translates the row key into the index id (E3's map) and calls `Add`/`Remove`.
  `DiskAnnIndex.Add` against a built graph links the new node in without a rebuild (already implemented;
  `GraphBuildCount` unchanged is the assertion), `Remove` tombstones and compacts past the threshold (already
  implemented), `FlatIndex`/`HnswIndex` take the same calls.
- **Safety net**: anything the implementation cannot apply (no map, unknown id space, engine throws) **drops the live
  index** so the next query scans. A stale graph is never allowed to answer.
- **Persistence interaction**: the artifact is still keyed by the fingerprint of the vector column (E2 keeps the discard
  rule); a close after incremental writes re-serializes the *current* graph rather than discarding a graph that is up to
  date — one rule, and the existing stale-vector test stays the guard for the other side.
- **Tests**: `VectorIndexConsistencyTests` — insert/update/delete of an embedding, optimized answer == scan answer in
  the same session, for Flat/HNSW/DiskANN, both layouts; `GraphBuildCount` unchanged over 50 inserts (reuses
  `DiskAnnIncrementalTests`); canary re-run of `ReopenRoundTripMatrixTests`, `SingleFileDirectoryParityTests`,
  `FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`.

### E5 — Filtered vector search (G6)

- **The seam** (`Index/IVectorIndex.cs`):
  `IReadOnlyList<VectorSearchResult> Search(ReadOnlySpan<float> query, int k, IVectorCandidateFilter? filter)` as a
  **default interface member** that throws `NotSupportedException`. `IVectorCandidateFilter` is `bool Accept(long id)`
  plus an optional `int? MaxCandidates`. Flat may post-filter (it scans everything); HNSW/DiskANN must not.
- **DiskANN** (`DiskAnnIndex.Search.cs`): the beam traverses as today but only *emits* accepted candidates; the frontier
  still expands through rejected nodes (that is the point of a predicated search). Policy: widen the effective beam
  (`max(k, L_search)`, then ×2 per refill up to a documented ceiling, e.g. `64 * k` or the live count), stop when k are
  accepted or the frontier drains. `CandidateDiagnostics` reports `Rejected`, `RejectionReason = "filter"`,
  `SearchList`, `Exhausted` — an answer shorter than k is explained, never silent.
- **SQL** (`SqlParser.DML.cs`): keep the `DESC` refusal; replace the blanket `WHERE` refusal with a *narrow* admission:
  the predicate must reduce to an id set the engine can be given — `col IN (…)` or `col = ?` where `col` has a hash
  index (`ITable.FindByIndex`) and the vector index can map ids to that column's values (E3's map extended with the
  filter column on demand). Everything else returns null and scans, exactly as today.
- **Tests**: `DiskAnnFilteredSearchTests` (a 10% predicate: only matching ids returned, filtered recall@10 ≥ the gate,
  diagnostics name the rejections; a predicate matching fewer than k returns exactly those; an empty predicate result
  returns 0 rows; an unfiltered query is byte-identical to today) and `VectorOptimizerFilterTests` (the SQL admission and
  the refusals).

### E6 — The graph libraries stop scanning (G8)

- **`GraphRagSqlOptions`**: `UseVectorIndex` (default **false**), so today's answers do not move.
- **`VectorSearchIntegration`**: `CreateEmbeddingTableAsync` declares `CREATE VECTOR INDEX … USING HNSW` (or DISKANN
  when asked) instead of the plain `CREATE INDEX … ON t(embedding)`; `SemanticSimilaritySearchAsync` answers from a live
  `IVectorIndex` when the opt-in is set and the table declares one, and keeps the existing cache/scan path otherwise.
  The result shape (`List<(ulong nodeId, double similarityScore)>`) is unchanged.
- **`HybridGraphVectorOptimizer.EstimateVectorSearchCost`**: read `TableStatistics.HasVectorIndex`; with an index the
  cost is `log2(rows) × L_search`-shaped plus the row fetch, without one it stays `rows × 0.01 ms`. The recommendation
  then genuinely flips to vector-first when the index exists.
- **Tests**: `GraphRagVectorIndexTests` (same top-k with and without the opt-in on a small corpus; the default path
  unchanged) and `HybridGraphVectorOptimizerTests` (index present → vector cost below the graph cost at the same
  selectivity).

### E7 — Honest identity and honest documentation (G9)

- `DiskAnnContractTests`: pins `EngineId == "diskann"` (`"diskann@" + EngineRevision` is Munarium.NET's index-version
  fingerprint), `EngineRevision`, `FeatureBit == "vector.diskann.v1"`, `1 - cosine` (parallel 0, orthogonal 1,
  antiparallel 2), dimension mismatch refused before allocation, non-finite refused, effective beam `max(k, L_search)`,
  empty index = exhausted.
- Docs corrected in the same change: `Index/VectorIndexType.cs` (the on-disk/mmap/10M claim),
  `Storage/VectorStorageFormat.cs` (`(FLAT or HNSW)` → the three engines), `docs/Vectors/DISKANN_SQL_DDL.md`,
  `docs/Vectors/README.md`, `docs/Vectors/GRAPHRAG_WITH_DISKANN_EXAMPLE.md`, and a `docs/CHANGELOG.md` entry per epic.

### E8 — Memory at scale: quantization, and only then on-disk (decision-gated)

- **Step 1 (buildable now)**: wire the existing `ScalarQuantizer` into the graph as an optional traversal index with a
  full-precision rescore depth (`quantization = none|sq8`, `rescore_depth`), recorded in the manifest so two quantized
  builds are two artifacts. Measure recall against the unquantized graph at the same `L_search` and the memory saved.
- **Step 2 (decision, not code)**: an SSD-resident engine (mmap adjacency, PQ codes, selective disk reads) is only
  justified by a measured ceiling: 1M vectors × 1536 dims is ~6 GB of raw floats plus `R × 4` bytes per node, so the
  measurement is the gate. Until it exists, the documentation says "in-memory Vamana graph" and nothing else.

## Project structure (files this plan touches)

```text
specs/016-diskann-in-the-engine/
├── spec.md                          # this feature (decision + gaps + requirements)
├── plan.md                          # this file
├── tasks.md                         # epics → issues → tasks
├── data-model.md                    # definition, parameters, artifact, id map, filter
├── quickstart.md                    # how to reproduce the three headline scenarios
├── contracts/diskann-surface.md     # the SQL and C# surface this plan creates
└── checklists/requirements.md       # spec quality gate

src/SharpCoreDB/                     # E1-E5: DDL, DML, artifact seam, write hooks
src/SharpCoreDB.VectorSearch/        # E1-E5, E7, E8: engine, manager, optimizer, contract
src/SharpCoreDB.Graph/               # E6: hybrid cost model
src/SharpCoreDB.Graph.Advanced/      # E6: GraphRAG semantic leg
tests/SharpCoreDB.VectorSearch.Tests/# E1, E2, E4, E5, E7, E8
tests/SharpCoreDB.Tests/Vector/      # E2, E3, E4: engine seam, both layouts
tests/SharpCoreDB.Graph.Tests/, tests/SharpCoreDB.Graph.Advanced.Tests/  # E6
docs/Vectors/*, docs/CHANGELOG.md    # every epic
```

## Complexity Tracking

| Addition | Why needed | Simpler alternative rejected because |
|---|---|---|
| Default interface members on `IVectorQueryOptimizer` (parameters + row-changed hooks) | The core assembly must stay free of `SharpCoreDB.VectorSearch` types while still telling the optimizer what changed; default members keep existing custom optimizers compiling | Referencing `VectorIndexManager` from the core assembly would couple the engine to an optional package; a new interface would break implementers |
| An id → row-key map beside the index | Without it the optimizer cannot resolve k rows without scanning the table, and index ids (today `Select()` ordinals) shift after a delete | Re-deriving the id from `Select()` order is exactly the O(N) cost being removed, and is wrong after a delete |
| A filtered-search member on `IVectorIndex` | A predicate the graph evaluates during traversal is the only way a filtered vector query can use an index without dropping rows | Post-filtering a limited set is the rule the engine already refuses (`SqlParser.DML.cs:2664`) |



