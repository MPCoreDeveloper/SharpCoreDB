# Munarium-Datastore — Round-2 Gap Analysis (2026-11-30)

**Local state:** `master` @ `6758d4a4` (2.2.1 line)
**Upstream reference:** [`iokaio/munarium` — `server/src/munarium-datastore`](https://github.com/iokaio/munarium/tree/main/server/src/munarium-datastore/src), read on 2026-11-30 (`main`)
**Supersedes for current state:** the 2026-09-13 snapshot in [`MUNARIUM_GAP_ANALYSIS.md`](MUNARIUM_GAP_ANALYSIS.md)

> **Why this document exists.** The 2026-09-13 gap analysis compared a thin RC.3 slice against the
> upstream crate and listed ten "hidden goodies" to borrow. Most of those were then built — but the
> upstream crate also changed shape (comparable size to the ~7,000 lines at the snapshot, ~300 KB
> today, but `shard.rs` is now the seal/open pipeline and `hydrate.rs` carries residency/leases), and
> the local pieces that were built are mostly *standalone types* rather than a wired artifact tier.
> This round re-reads both sides and answers the question the first document could not: **what is
> still missing, and what would make the existing pieces into a feature?**

## 0. Headline

1. **The three round-1 correctness headlines are closed in code.** The canonical writer is RFC 8785
   JCS with floats refused (`Artifacts/CanonicalJson.cs`), `DiskAnnIndex` is a real Vamana graph with
   beam search and robust prune (`DiskAnnIndex.Graph.cs`, `.Search.cs`, `.Prune.cs`), and hybrid
   ranking is rank-based reciprocal-rank fusion wired into `HybridSearchEngine`
   (`Fusion/ReciprocalRankFusion.cs`). The old sentences claiming otherwise are stale.
2. **What separated the two projects was the artifact lifecycle, not another algorithm.**
   Upstream's `shard.rs` is no longer a shard-hash helper: it is the `ShardWriter` →
   `seal(BuildSpec, ArtifactBuildPlan, store)` → publish-manifest → `OpenShard` → verify → query
   pipeline. At analysis time SharpCoreDB's same-named module was still only `ShardLayout` (FNV
   shard hashing) and there was no `BuildSpec`, plan, or manifest with components/engines/counts/
   reader range/probes. **Round 2 has since landed the identity half** (`BuildSpec`,
   `ArtifactBuildPlan`, manifest v2, §1a) and then the **seal → open pipeline** (M2, §1b): an artifact
   can now be sealed, published, reopened, verified against its own bytes and queried with no database
   in the loop, and an artifact that fails its own probes is refused instead of served.
3. **Upstream added or reworked four surfaces the first analysis never saw:** `bytes.rs`
   (bounds-checked little-endian readers), `diagnostics.rs` (`CandidateDiagnostics`/`CandidateBatch`),
   a `metadata` map on `ChunkRecord`, and a reworked hydration cache (residency classes, leases,
   high/low watermarks, startup reconciliation).
4. **At analysis time a large part of the local "✅" was library code with tests but no product
   caller.** Round 2 wired both `UseContentVerifiedArtifacts` and `HybridFusionAlpha` (§1a).
   `HydrationCache`, `ChunkRecords`, `PoolMerge`, `RoutingSignals` and `ShardLayout` still have no
   product caller, and GraphRAG still computes pure cosine. That is acceptable for an optional
   library package, but it is **not** the same claim as "content-verified artifacts" or "hybrid
   retrieval" end to end.
5. **Three defects were found and fixed while writing this analysis**, each with a test that failed
   before and passes after: manifest serialization was not canonical (both HNSW and DiskANN), a
   manifest reloaded from storage could never verify, and the hydration cache counted the incoming
   artifact twice and could evict the artifact it had just sealed. While implementing v2 a fourth was
   found and fixed: HNSW's cached manifest never invalidated on `Add`/`Remove`, so its `Count` went
   stale. See §6 and §1a.

## 1. Method (what was actually read and run)

- Read the complete local artifact/fusion/vector/search/hydration surface under
  `src/SharpCoreDB.VectorSearch` (52 files, including `AssemblyInfo.cs`), `src/SharpCoreDB.Search`
  (6) and `src/SharpCoreDB.HybridSearch` (1).
- Read the upstream crate at `main` on 2026-11-30: `lib.rs`, `canonical.rs`, `model.rs`, `verify.rs`,
  `fusion.rs`, `vector.rs`, `vector_diskann.rs`, `lexical.rs`, `tokenizer.rs`, `stopwords.rs`,
  `records.rs`, `hydrate.rs`, `store.rs`, `routing.rs`, `shard.rs`, `bytes.rs`, `diagnostics.rs`,
  `Cargo.toml`, plus the `tests/` inventory and `round_trip.rs` / `diskann_contract.rs`.
- Built and ran the three suites that own the changed types on .NET 11 (Release, `net11.0`):
  `SharpCoreDB.VectorSearch.Tests` **281/281**, `SharpCoreDB.Search.Tests` **257/257**,
  `SharpCoreDB.HybridSearch.Tests` **11/11** after the implementation update.
- Every "fixed" claim below was proved red first: 2 manifest-hash failures + 2 hydration failures
  before the first fix, 2 verify-after-reload failures before the second, and the new v2/option/FNV
  cases were red before their implementations.

## 1a. Implementation update (2026-11-30, after this analysis)

The owner directed three changes in the same session. All landed with red→green tests:

| Change | What landed | Evidence |
|---|---|---|
| **Manifest v2** | `BuildSpec`, `ArtifactBuildPlan`, `ArtifactProbe`, `ArtifactCounts`, `ReaderRange`; `ArtifactManifest` v2 with `idx2-` logical id, plan hash, engines/components/counts/reader/probes; Flat, HNSW and DiskANN manifests v2; one shared `IndexArtifact` verifier for all three engines | `ManifestV2Tests` (9 cases): logical id shared across engines, physical knob changes only the artifact id, dimension changes both, manifest cache invalidated by `Add`, counts/features limits enforced |
| **`UseContentVerifiedArtifacts`** | `VectorIndexManager.BuildIndex` requires an `IVerifiableIndex`, computes the v2 manifest, self-verifies it before publishing, and retains it for `GetManifest` / `SerializeManifest` / `VerifyIndex`; drop/rebuild maintain the registry | `VectorIndexManagerTests` (7 new cases across Flat/HNSW/DiskANN, disabled, drop, rebuild and mutation drift) |
| **`HybridFusionAlpha`** | `HybridSearchEngine` reads `VectorSearchOptions.HybridFusionAlpha` when it is constructed with those options and no explicit `HybridSearchOptions`; `HybridSearchOptions.FusionAlpha` overrides per query; a zero-weight leg is not run at all | `HybridSearchEngineTests` (alpha 0 = vector-only, alpha 1 = lexical-only, explicit options override the ambient alpha, FusionAlpha overrides explicit weights, invalid alpha throws) |
| **`ShardLayout.Fnv1a64`** | Hashes the UTF-8 bytes as documented, not folded UTF-16 code units; `PolicyVersion` 1 → 2. ASCII ids do not move; non-ASCII ids may move once | `ShardLayoutTests` pins the FNV-1a 64 reference vectors (`""`, `a`, `abc`, `foobar`) and independently computed `é`/`café` values |
| **HNSW manifest cache** | Invalidated on `Add`, `Remove`, `Clear` and `RestoreNode`; previously the first `Manifest` access froze a stale `Count` | `ManifestV2Tests.Manifest_Cache_IsInvalidatedByAdd` (Flat/HNSW/DiskANN) |

**What this does not close.** There is still no seal → open → verify → query path over an
`IArtifactStore`, no probe execution, no `CandidateDiagnostics`, no incremental DiskANN, no serialized
lexical component, no residency/leases in hydration, no records metadata and no checked-reader layer.
Those remain §4.2, §4.4–§4.8. The v2 manifest is now the shape a future `OpenShard` verifies; it is
not yet proof that a sealer wrote one.

## 1b. Implementation update (2026-12-02): M2 landed

Milestone **M2 — seal → publish → open → verify → query** is implemented and pinned. The owner asked
for it after round 2 was read (`volg je eigen advies`); everything below landed in one session, with
the wider suites green.

| Change | What landed | Evidence |
|---|---|---|
| **Sealing** | `Artifacts/PreparedChunk.cs`, `Artifacts/ShardWriter.cs` (`Add`, `AddProbe`, `Seal(BuildSpec, ArtifactBuildPlan, IArtifactStore)`), `Artifacts/SealedArtifact.cs` (`PublishManifest` last). Fixed component paths in `ArtifactComponentPaths`, shared by writer and opener. Refusals: duplicate chunk id, a source path that is not artifact-relative, a text hash that does not describe the text, an empty/non-finite embedding, embeddings of two sizes, a vector plan with no dimensions, a plan whose records format or feature bits do not describe what the writer produces, embeddings without a vector plan | `ShardWriterTests` (11 cases) |
| **Opening** | `Artifacts/OpenShard.cs`: fetched manifest bytes → id → parsed document re-hash → limits/capabilities → every component (length + SHA-256) → sealed spec/plan identities → declared counts vs content → probes. Query surface `Records`, `Record`, `VectorCandidates` (row id mapped back to its chunk id), `RunProbes` | `ShardRoundTripTests` (14), `ShardProbeTests` (8) |
| **Fail-closed verify** | `IVerifiableIndex.Verify(byte[] manifestBytes, string expectedArtifactId)` and `Verify(IArtifactStore)` as default-implemented overloads: the fetched bytes must hash to the id **before** parsing | `ArtifactVerifyFromBytesTests` (5); the ordering defect was proved red (§6.6) |
| **Checked readers** | `SharpCoreDB.Serialization.CheckedBytes` (core: `SliceAt`, `ArrayAt`, `LeU32At`, `LeI32At`, `LeI64At`, `FloatsAt`, `CheckedSize`), used by `ChunkRecords.Read` and `FlatVectorComponent.Read`; the artifact boundary translates `InvalidBinaryRangeException` to `ArtifactException.Integrity` | `CheckedBytesTests` (10) |
| **Records metadata** | `ChunkRecord.Metadata` + formats `sharpcoredb-records@1`/`@2`; key-sorted, omitted when absent, refused in both directions across the version boundary; the plan records the format | `RecordsFormatTests` (6) |
| **Vector component** | `Artifacts/FlatVectorComponent.cs`: `[magic][version][dimensions][count][ids][float32 rows]`, declared count/dimensions bounded before allocation | `ShardRoundTripTests.Open_DeclaredRowCountNearInt64Max_IsRefusedAsLimitBeforeAllocation` |
| **Helpers** | `Artifacts/ArtifactManifestCodec.cs` (bytes ↔ document, with the re-hash proof), `Artifacts/SealingPlan.cs` (a correct spec/plan pair), `Artifacts/MetricMapping.cs` (one metric table for the in-memory and sealed paths) | used by every case above |

**What M2 still does not close.** The lexical leg (`lexical/index.bin`, `LexicalPlan`) is M3, so a
lexical probe is refused as `Unsupported` rather than executed; `CandidateDiagnostics` (§4.4),
incremental DiskANN (§4.5) and the hydration policy layer (§4.7) are untouched. The vector leg a sealed
artifact carries is the exact flat oracle — an HNSW/DiskANN *sealed* component is still open.

**Suite results.** VectorSearch **334 / 0 / 0** (281 before + 53 new), Search **257 / 0 / 0**,
HybridSearch **11 / 0 / 0**, `SharpCoreDB.CI.slnf` build **0 errors**.

## 1c. Implementation update (2026-12-02, later session): M3 diagnostics + lexical plan

Milestone **M3** is landed for its diagnostic and plan halves; the serialized lexical component and
the incremental DiskANN work stay open.

| Change | What landed | Evidence |
|---|---|---|
| **Shared diagnostics** | `SharpCoreDB.Diagnostics.CandidateDiagnostics` (every counter nullable) + `CandidateBatch<T>` in the core assembly, so the lexical and vector legs report one type | used by all three packages |
| **Diagnosed vector search** | `IVectorDiagnosable`; `FlatIndex.SearchDiagnosed` (full scan: fetched = live rows, rejected = rank cutoff, exhausted); `DiskAnnIndex.SearchDiagnosed(query, k, searchListSize)` (beam width, visited nodes, distance computations, drained-vs-cut). The plain `Search` path passes `null` counters and allocates nothing for them | `CandidateDiagnosticsTests` (6) |
| **Diagnosed lexical search** | `FullTextIndex.SearchDiagnosed` with `rank_cutoff` / `below_minimum_should_match` and the analyzed-term count | `LexicalPlanTests` (9) |
| **Hybrid per-leg diagnostics** | `HybridSearchResult.LexicalDiagnostics` / `VectorDiagnostics` (init properties, so the positional record is unchanged); null when a leg did not run, and null for an engine that cannot explain itself | `HybridDiagnosticsTests` (3) |
| **`LexicalPlan`** | `PlanTerm` (informational `Expanded`), `PlanDemotion`, phrase groups, `MinimumShouldMatch`, the analyzer contract; `FullTextIndex.Search(LexicalPlan, k)`; `LexicalPlan.FromQuery` reproduces the string API, which now routes through the plan (one scoring implementation) | `LexicalPlanTests` (9); the 257 pre-existing Search tests stay green |

**What M3 still does not close.** There is no serialized lexical component (`lexical/index.bin`) and no
`LexicalPlan` inside a sealed artifact, so a lexical probe is still refused as `Unsupported`; HNSW does
not implement `IVectorDiagnosable` yet. Those, incremental DiskANN (§4.5) and the hydration policy layer
(§4.7) are M4.

**Suite results.** VectorSearch **341 / 0 / 0**, Search **266 / 0 / 0**, HybridSearch **14 / 0 / 0**,
`SharpCoreDB.CI.slnf` build **0 errors**.

## 1d. Implementation update (2026-12-02, third session): M4

Milestone **M4** is implemented: the lexical leg is sealed and probeable, every vector engine explains
itself, DiskANN accepts an insert without a rebuild, the cache has a policy layer, and the merge and
routing modules finally have a production caller.

| Change | What landed | Evidence |
|---|---|---|
| **Sealed lexical leg** | `LexicalIndexBlob` (deterministic serialize/read of a `FullTextIndex`; refuses truncation, foreign magic, trailing bytes and a newer version), `lexical.fulltext.v1`, `ShardWriter.AddLexical`, `ILexicalComponentReader`, `OpenShard.LexicalCandidates`, lexical probes executed instead of refused, `LexicalIndexReader` adapter in the hybrid package | `LexicalIndexBlobTests` (6), `ShardLexicalTests` (8), `LexicalArtifactTests` (1, end to end) |
| **HNSW diagnostics** | `HnswIndex : IVectorDiagnosable` with ef, examined nodes, computed distances and drained-vs-cut | three `CandidateDiagnosticsTests` cases |
| **Incremental DiskANN** | Insert links into the published graph and republishes a snapshot (`GraphBuildCount` proves no rebuild); `Remove` tombstones and rebuilds only past `max(64, live/10)`; capacity-sized neighbour array | `DiskAnnIncrementalTests` (5), including a 50-insert recall gate ≥ 0.85 |
| **Hydration policy** | `ResidencyClass`, `Lease`, low watermark, weakest-class-then-recency eviction that skips pinned keys, manifest-aware `Hydrate(IArtifactStore, …)`, `ClearQuarantine` | `HydrationPolicyTests` (7) |
| **Wiring** | `MultiPoolSearch` (the caller for `PoolMerge` + `RoutingSignals`/`RoutingEvidenceBuilder`), `HybridHit.ChunkId` + non-numeric-key tolerance | `MultiPoolSearchTests` (4) |
| **DiskANN compaction** (follow-up in the same session) | `DiskAnnIndex.Compact()` rewrites the SoA with only the live rows and `Remove` triggers it past twice the rebuild threshold; `TombstoneCount` exposes the state | three `DiskAnnIncrementalTests` cases |
| **GraphRAG hybrid retrieval** (follow-up in the same session) | `HybridSemanticSimilaritySearchAsync` + `GraphRagHybridOptions` fuse the semantic leg with a term-overlap leg over node `content`, by rank, opt-in and opt-in only | `GraphRagHybridTests` (4); it also exposed and fixed a `FormatException` in the pre-existing vector-only path |

**What remains open** (each needs a separate decision, not a patch):
- **No sealed HNSW/DiskANN vector component.** A sealed artifact's vector leg is still the exact flat
  oracle; serializing a graph needs its own format and tamper matrix. `HnswPersistence` already writes
  a snapshot, so this is the natural next step: a `vector/graph.bin` component plus an
  `OpenShard` vector-reader factory, mirroring the lexical leg.
- **`ShardLayout` still has no server caller.** Its consumer is the server's fan-out, which lives
  outside this package work.

**Suite results.** VectorSearch **367 / 0 / 0**, Search **272 / 0 / 0**, HybridSearch **20 / 0 / 0**,
Graph.Advanced **69 / 0 / 0**, `SharpCoreDB.CI.slnf` build **0 errors**.

## 1e. Implementation update (2026-12-02, fourth session): a sealed graph component

The last artifact gap: an artifact can carry a **prebuilt graph** instead of the exact flat oracle.

| Change | What landed | Evidence |
|---|---|---|
| **DiskANN graph codec** | `DiskAnnIndex.ToGraphBytes()` / `FromGraphBytes`: header (dims, distance, graph parameters, alpha, entry slot, rows), per row `[id][float32 × dims]`, then adjacency as row indices. The writer compacts first so row order equals slot order, and every declared count is bounded before an allocation | `ShardGraphTests` (5), `DiskAnnIncrementalTests` |
| **Sealed graph component** | `ShardWriter.AddVectorGraph(SealedVectorGraph)` seals `vector/graph.bin` under the engine's feature bit (`vector.hnsw.v1` / `vector.diskann.v1`); the plan's engine must match the graph's, chunk embeddings in a graph shard are refused rather than silently ignored, and `SealingPlan.CreateBuildPlan(..., vectorEngineId: …)` produces the matching plan | `ShardGraphTests` |
| **Open path** | `OpenShard` loads the graph through `SealedVectorIndex.FromBytes` (HNSW via `HnswPersistence`, DiskANN via the new codec), checks its counts against the manifest and the records, and answers `VectorCandidates` from it; a tampered graph is `Integrity` naming the component | `ShardGraphTests` |

**What remains open** (one item): `ShardLayout`'s server fan-out, whose consumer lives in the server
rather than in these packages.

**Suite results.** VectorSearch **372 / 0 / 0**, Search **272 / 0 / 0**, HybridSearch **20 / 0 / 0**,
Graph.Advanced **69 / 0 / 0**, `SharpCoreDB.CI.slnf` build **0 errors**.

## 2. Round-1 status, re-verified against the current code

Legend: ✅ present and tested · ⚠️ present but narrower than upstream · ❌ absent.

| Round-1 item | Current status | Evidence and what is still narrower |
|---|---|---|
| `canonical.rs` — RFC 8785 JCS, floats refused, explicit nulls, UTF-16 sort | ✅ | `Artifacts/CanonicalJson.cs` + `CanonicalParam`; pinned by `CanonicalJsonTests` (UTF-16 key order, minimal escaping, float refusal, ratio-as-string). |
| `model.rs` — `BuildSpec` + sealed manifest (`build_spec_sha256`, `artifact_plan_sha256`, `engines[]`, `components[]`, `range_map`, `counts`, `reader`, `probes[]`) | ✅ (v2 model) | `Artifacts/BuildSpec.cs`, `ArtifactBuildPlan.cs`, `ArtifactProbe.cs`, `ArtifactCounts.cs` and the v2 `ArtifactManifest` implement the shape, and Flat/HNSW/DiskANN manifests are v2 (§1a). A manifest with real `components[]` is now written by `ShardWriter.Seal` (M2, §1b). |
| `verify.rs` — limits before allocation, path normalization, fetched-bytes hash, per-component hash, reader capabilities | ✅ / ⚠️ | `ArtifactVerifier` implements path normalization, component/bytes hashing, component-count/byte limits, and a v2 `ValidateManifest(manifest, …)` overload that enforces `MaxChunks`/`MaxDimensions`, vectors/dimensions consistency and required feature bits. `OpenShard` calls it on the fetched manifest before it fetches a component, and `IVerifiableIndex.Verify(bytes, id)` refuses a re-serialization (M2, §1b). |
| `fusion.rs` — rank RRF, domain-aware pool merge, versioned policy, NaN-safe order | ✅ | `ReciprocalRankFusion` (RRF, NaN-last total order, weight validation, zero-weight legs skipped) and `PoolMerge` (mixed-domain fallback) both have production callers now: RRF is wired into `HybridSearchEngine`, and `PoolMerge` into `MultiPoolSearch` (M4, §1d). `GraphRAG/VectorSearchIntegration` still computes pure cosine. |
| `vector.rs` — exact cosine oracle, `VectorIndex`, `Candidate` | ✅ | `Index/FlatIndex.cs` (SoA, lock-free reads, deterministic tie-break, non-finite rejection) + `Fusion/Candidate.cs`. |
| `vector_diskann.rs` — real ANN engine, engine id/revision/feature bit | ✅ / ⚠️ | `DiskAnnIndex` is a real Vamana graph (seeded parallel init, robust prune with alpha, medoid entry, beam search, `MeasureRecallAgainstExact`) — **the old "linear scan" claim is false**. It is still a *batch* build: every `Add`/`Remove` calls `Invalidate()` and the next search rebuilds the whole graph; there is no incremental insert or compaction. |
| `lexical.rs` + `tokenizer.rs` + `stopwords.rs` | ✅ / ⚠️ | `MunariumTokenizer` (classifying, analyzer contract `munarium-en@2`), `EnglishWordStemmer` (word-only), `EnglishStopWords` (PG-16) and `FullTextIndex` (BM25 + positions + phrase boost) exist and are tested (257 Search tests). **No serialized lexical component** (the index is in-memory only). `LexicalPlan` landed in M3 (§1c) — terms with an informational `expanded` flag, phrase groups, demotions, `MinimumShouldMatch` and the analyzer contract — and the string API now routes through it. |
| `records.rs` — chunk/record component engine | ✅ / ⚠️ | `Records/ChunkRecords.cs` writes JSON-Lines + fixed-width offsets and validates both against each other. The optional metadata map landed in M2 as `ChunkRecord.Metadata` under records format `sharpcoredb-records@2` — key-sorted, omitted when absent, with `@1` still readable and a `@1` body refusing metadata in both directions; the sealed plan records the format id (§1b). |
| `hydrate.rs` — single-flight, residency, leases, quarantine, atomic sealed leaf, `COMPLETE` last | ✅ | `Storage/HydrationCache*.cs` has single-flight, `.partial` → sealed rename, per-component verification, fsync, `COMPLETE` last, quarantine and startup partial reconciliation, and now (M4, §1d) `ResidencyClass`, `Lease` pins, a low watermark with weakest-class-then-recency eviction, manifest-aware `Hydrate(IArtifactStore, …)` and `ClearQuarantine`. Not adopted yet: re-adopting a sealed leaf after a restart instead of re-fetching. |
| `store.rs` — range-capable `ArtifactStore` + local file store | ✅ | `Store/IArtifactStore.cs` (range-capable from day one) + `LocalFileStore` (re-normalizes every path). |
| `routing.rs` — bounded, scale-free routing evidence | ✅ | `Routing/RoutingEvidence.cs` + `RoutingEvidenceBuilder.cs` implement coverage/multi-term/phrase/top-margin ranking, and `MultiPoolSearch` (M4, §1d) is now a production caller. `RoutingScore` does not clamp a non-finite/negative `phraseBoost` the way upstream does. |
| `shard.rs` | ⚠️ / name collision | Local `Shard/ShardLayout.cs` is deterministic FNV-1a **UTF-8** shard assignment (policy v2). Upstream `shard.rs` is the artifact seal/open pipeline, and `Artifacts/ShardWriter.cs`, `SealedArtifact.cs` and `OpenShard.cs` now implement that pipeline for records + a vector leg (exact flat **or** a sealed HNSW/DiskANN graph, §1e) + probes (M2, §1b), with the lexical leg added in M4 (§1d) and searched through `ILexicalComponentReader`. Still open: `hybrid_search` over an open shard. |
| `lib.rs` — 6-class error taxonomy + tenant-isolated cache key | ✅ | `Artifacts/ArtifactError.cs` (7 kinds incl. `Io`) and `ArtifactCacheKey` (full key path + log-safe prefix printing). |
| `bytes.rs` (new upstream) | ✅ | `Artifacts/Bytes.cs` — `SliceAt`, `ArrayAt`, `LeU32At`, `LeI32At`, `LeI64At`, `FloatsAt` and `CheckedBytes`, all on `checked` arithmetic; `ChunkRecords.Read` and `FlatVectorComponent.Read` route every declared length and offset through it (M2, §1b). |
| `diagnostics.rs` (new upstream) | ✅ / ⚠️ | `SharpCoreDB.Diagnostics.CandidateDiagnostics` + `CandidateBatch<T>` implement the field set (nullable counters), and `FlatIndex`/`DiskAnnIndex`/`FullTextIndex` expose `SearchDiagnosed`; `HybridSearchResult` carries per-leg diagnostics (M3, §1c). HNSW does not implement `IVectorDiagnosable` yet, so its leg reports none. |
| `tests/` — contract, diskann, lexical parity, round-trip, crossover | ⚠️ | Strong unit coverage (372 VectorSearch, 272 Search, 20 HybridSearch, 69 Graph.Advanced), including canonical vectors, v2 identity, option wiring, UTF-8 FNV vectors, path/limit verification, hydration, routing, sharding and a DiskANN recall gate. **Seal → publish → open → verify → query is pinned** (M2: `ShardRoundTripTests` 14, `ShardProbeTests` 8, `ShardWriterTests` 11, `RecordsFormatTests` 6, `CheckedBytesTests` 10, `ArtifactVerifyFromBytesTests` 5); **diagnostics + the lexical plan are pinned** (M3: `CandidateDiagnosticsTests` 6, `LexicalPlanTests` 9, `HybridDiagnosticsTests` 4); **M4 adds the sealed lexical leg** (`LexicalIndexBlobTests` 6, `ShardLexicalTests` 8, `LexicalArtifactTests` 1), **incremental DiskANN + compaction** (`DiskAnnIncrementalTests` 8), **hydration policy** (`HydrationPolicyTests` 7), **multi-pool merging** (`MultiPoolSearchTests` 4), **GraphRAG hybrid retrieval** (`GraphRagHybridTests` 4) and **a sealed graph component** (`ShardGraphTests` 5). Still missing: a golden `BuildSpec`/id pair shared with another implementation, and a retrieval-characterization corpus. |

## 3. What upstream `main` contains today

The crate is ~300 KB of Rust across 17 modules — the same order of size as the ~7,000 lines in the
round-1 snapshot, but substantially reshaped. The modules that matter to SharpCoreDB, and what each
one actually provides:

| Upstream module (size) | What it provides | Local counterpart |
|---|---|---|
| `lib.rs` (10 KB) | Public surface, 6-class `Error`, `ArtifactCacheKey` with tenant isolation and log-safe printing | `ArtifactError.cs`, `ArtifactCacheKey.cs` ✅ |
| `canonical.rs` (7 KB) | RFC 8785 JCS; floats refused; explicit nulls; UTF-16 key sort; minimal escaping | `CanonicalJson.cs`, `CanonicalParam.cs` ✅ |
| `model.rs` (13 KB) | `BuildSpec` (scope, ordered sources, snapshot, shape, chunker, extractor, embedder, lexical analysis, `reconstructed`), `ArtifactBuildPlan` (engine revisions, per-engine params, thresholds/observed), `ArtifactManifest` (format version, both hashes, `engines[]`, `components[]`, `range_map`, `counts`, `reader`, `probes[]`), `Probe`/`ProbeKind`/`ProbeExpectation` | Flat `ArtifactManifest` only; `BuildSpec`/plan/probes absent ⚠️/❌ |
| `verify.rs` (13 KB) | `Limits`, `ReaderCapabilities::v1`, path normalization (reject `..`, absolute, drive, UNC, backslash, control, ADS), `validate_manifest` (counts/dimensions consistency, required component checks), `verify_manifest_bytes` (fetched bytes), `verify_component` | `ArtifactVerifier.cs` — path/bytes/component checks plus a v2 manifest overload that enforces counts/dimensions/features; no open path calls it yet ⚠️ |
| `fusion.rs` (32 KB) | `fuse` (rank RRF, NaN-last total order), `fuse_pools` (domain-aware merge, `mixed_domain` diagnostics, policy version), per-leg ranks/scores carried in `FusedHit` | `ReciprocalRankFusion.cs`, `PoolMerge.cs` ✅/⚠️ |
| `vector.rs` (12 KB) | `VectorIndex` trait, `FlatVectorIndex` (exact cosine oracle, `to_bytes`/`from_bytes`, non-finite rejection, stored-as-given vectors), `Candidate`, diagnosed candidate batches | `FlatIndex.cs`, `Candidate.cs` ✅ (no byte serialization of the oracle, no diagnosed batch) |
| `vector_diskann.rs` (46 KB) | Adapter over Microsoft's pure-Rust `diskann` 0.56: `ENGINE_ID`, `ENGINE_REVISION`, `FEATURE_BIT`, `GraphParams`, provider ensemble, `ProviderError`, incremental insert/prune through the crate | `DiskAnnIndex*.cs` real Vamana ✅, engine id/revision/feature bit ✅; **batch rebuild, no incremental insert** ⚠️ |
| `lexical.rs` (36 KB) | Tantivy adapter: `TOKENIZER_ID`, analyzer contract version, `LexicalPlan` (terms with an `expanded` flag, phrase groups, demotions, minimum-should-match), positions from day one, BM25, phrase/boolean queries, single archived `lexical/index.bin` with path-safe entries and bounds-checked lengths | `FullTextIndex`/`LexicalAnalyzer` in-memory BM25 ✅; no plan, no archive, no serialization ❌ |
| `tokenizer.rs` (18 KB) | Classifying tokenizer: numbers, signed numbers, decimals, dotted chains, scientific notation, digit/slash serials, hyphenated compounds + parts, exact offsets, PostgreSQL parity fixtures | `MunariumTokenizer.cs` — this exact class set is ported ✅ |
| `stopwords.rs` (2 KB) | PostgreSQL 16 English stop list, embedded, used by analyzer **and** routing | `EnglishStopWords` ✅ |
| `records.rs` (6 KB) | `ChunkRecord` with optional `metadata` map; JSON-Lines body + fixed-width offset index; validates index against body | `ChunkRecords.cs` ✅; no `metadata` ⚠️ |
| `hydrate.rs` (47 KB) | L1 cache: full-key single-flight, residency classes, leases/pins, high+low watermarks, quarantine (+clear), atomic sealed leaf, `COMPLETE` last, startup reconciliation, manifest-aware fetch/verify | `HydrationCache*.cs` single-flight/seal/quarantine/reconcile ✅; no residency/leases/low watermark/manifest awareness ⚠️ |
| `store.rs` (6 KB) | Range-capable `ArtifactStore` + `LocalFileStore` re-normalizing every path | `IArtifactStore.cs`, `LocalFileStore.cs` ✅ |
| `routing.rs` (16 KB) | Bounded, scale-free `RoutingEvidence`; phrase boost clamped; deterministic tie-break | `RoutingEvidence*.cs` ✅; no caller ⚠️ |
| `shard.rs` (31 KB) | **Now the artifact pipeline**: fixed component paths (`records/chunks.bin`, `records/chunks.idx`, `vector/flat.bin`, `vector/diskann.bin`, `lexical/index.bin`, `build-spec.canonical.json`, `artifact-plan.canonical.json`, `manifest.json`), `ShardWriter::add/seal`, `SealedArtifact::publish_manifest`, `OpenShard::open` (manifest bytes → validate → verify components → load readers → run probes), `record()`, `records()`, `lexical_candidates*`, `vector_candidates_diagnosed`, `hybrid_search` | `ShardLayout.cs` only (hash assignment) ❌ |
| `bytes.rs` (2 KB) | `slice_at`/`array_at`/`le_u32_at`/`le_u64_at` with `checked_add`, so a declared length near `u64::MAX` is an integrity error, never an overflow/panic | Absent ❌ |
| `diagnostics.rs` (2 KB) | `CandidateDiagnostics` (requested, candidate limit, fetched, accepted, rejected, reason, distance computations, visited, refill count, work limit, search list, exhausted) + `CandidateBatch` | Absent; only two aggregate counts ❌ |

**The architectural point.** Upstream is not a bag of algorithms; it is a *contract*: a logical
`BuildSpec` identity, a physical `ArtifactBuildPlan`, a manifest that is a pure function of sealed
content, and an open path that refuses an artifact rather than serving a plausible-looking wrong
one. SharpCoreDB has most of the algorithms; it does not yet have the contract.

## 4. What to add, ranked by value

Each item states *why it matters*, *what upstream does*, *how it lands locally*, *what pins it*, and
a rough size. Sizes assume one focused session per item unless stated.

### 4.1 Artifact identity v2: `BuildSpec` + `ArtifactBuildPlan` + manifest v2 + probes — **L**

**Status (2026-11-30):** the model half landed — `BuildSpec`, `ArtifactBuildPlan`, `ArtifactProbe`,
`ArtifactCounts`, `ReaderRange`, the v2 `ArtifactManifest`, and v2 manifests for Flat/HNSW/DiskANN.
`IndexVersionId` is now `idx2-` + the canonical `BuildSpec` hash and is shared across engines;
physical knobs change only `ArtifactId`. The probe **types** exist and validate; execution at open is
still §4.2. See §1a and `ManifestV2Tests`.

**Why.** The current `IndexVersionId` is a hand-built string that includes physical knobs
(`idx-hnsw-{dims}-{M}-{efConstruction}`, `idx-diskann-{dims}-{R}-{L_build}`). Upstream's
`index_version_id` is `idx2-` + sha256(canonical `BuildSpec`) and deliberately **excludes** the
engine, its revision, the envelope format and every physical knob — so an engine upgrade does not
invalidate a session's pin. SharpCoreDB has the opposite property today: changing `Alpha` or
`BuildPasses` changes `BuildParams` and therefore `ArtifactId`, while changing things that *are*
logical (tokenizer contract, embedder, chunker) has nowhere to be recorded at all.

**Upstream.** `BuildSpec` = `{spec_version, scope{kind,id}, sources[] (ordered; order is identity),
snapshot{watermark_seq}, shape{ref,version}, chunker{name,version,params}, extractor{name,version,
config,per_source}, embedder: Option<..>, lexical_analysis, reconstructed}`.
`ArtifactBuildPlan` = physical engines/revisions/params plus `threshold|observed` evidence.
`ArtifactManifest` = `{manifest_version, format_version, build_spec_sha256,
artifact_plan_sha256, engines[], components[], range_map?, counts{chunks,documents,terms,vectors?,
dimensions?}, reader{min_version,max_version,required_features[]}, probes[]}`.
`Probe` = `{id, kind: lexical|vector|record, query?, expect{chunk_ids[], result_sha256?}}`.

**Local design.**
- `Artifacts/BuildSpec.cs`: records for the logical corpus. Keep it embeddable: `Scope`,
  `SourceRef`, `Snapshot`, `ShapeRef`, `Chunker`, `Extractor`, `Embedder`, `LexicalAnalysis`.
  Reuse `CanonicalParam` (no floats).
- `Artifacts/ArtifactBuildPlan.cs`: `EngineRef { Role, EngineId, EngineRevision }` for
  lexical/vector/records, plus physical params and the chosen/observed values that justified them.
- Extend `ArtifactManifest` (or add `ArtifactManifestV2`) with `FormatVersion`,
  `BuildSpecSha256`, `ArtifactPlanSha256`, `Engines`, `Components`, `RangeMap`, `Counts`,
  `Reader`, `Probes`. Keep `IndexVersionId` as the logical id and **derive** it from `BuildSpec`.
- Compute `IndexVersionId = "idx2-" + sha256(canonical BuildSpec)`; compute `ArtifactId =
  sha256(canonical manifest)`. Pin both in `WithComputedId()`/`WithComputedIds()`.
- Drop `HybridFusionAlpha` from the manifest: a lexical/vector weight is not a property of an index
  artifact, and hashing it makes two otherwise identical artifacts differ for no content reason.
- Version the format (`ManifestVersion = 2`) and keep a v1 reader for the old shape; do not silently
  change the id algorithm under format 1.

**Tests.**
- Identity vectors: a golden `BuildSpec` → a golden `idx2-…`; a golden manifest → a golden
  `ArtifactId` (cross-implementation fixture).
- Purity: no timestamp/tenant/builder/hostname in the manifest; two rebuilds converge.
- Split: changing `EngineRevision` or `Alpha` changes `artifact_id` but **not** `index_version_id`;
  changing the analyzer contract or embedder changes **both**.
- Probes: a record probe that expects a chunk the artifact does not hold is `Integrity`; an unknown
  probe kind is `Unsupported`, never a silent skip; `result_sha256` mismatch is `Integrity`.

**Risk.** This changes artifact ids and the manifest shape. It must be a new manifest version with a
documented migration, not a mutation of v1. Because the v2 field set is part of the canonical
document even for a v1-shaped manifest, old v1 ids do not round-trip; there is no sealed-artifact
store in this repository, so no on-disk migration is required here. It is also the gate for 4.2.

### 4.2 Seal → open → verify → query pipeline — **L**

**Status (2026-12-02): ✅ landed for records + the exact flat vector leg + probes (M2, §1b).**
`ShardWriter.Seal` → `SealedArtifact.PublishManifest` → `OpenShard.Open` implement the ordered path
described below, and the round-trip matrix is pinned by `ShardRoundTripTests` / `ShardProbeTests`. The
lexical component and `hybrid_search` over an open shard moved to §4.6 / M3.

**Why.** This is the missing product. Today the pieces exist in isolation: `ChunkRecords` can write
bytes, `FlatIndex`/`DiskAnnIndex` can answer, `FullTextIndex` can score, `ArtifactVerifier` can
check components, `HydrationCache` can seal a directory — but nothing composes them, and no code
path ever verifies a component before an engine reads it. A *content-verified artifact* that no
open path verifies is a claim, not a property. The v2 manifest (§1a) now exists; it is the document
an `OpenShard` would verify, but nothing seals or opens one yet.

**Upstream.** `ShardWriter` accumulates `PreparedChunk`s (refusing duplicate chunk ids, a vector
shard with a chunk missing its embedding, and a zero-dimension vector index), writes the records
body/index, the vector component, the lexical component, `build-spec.canonical.json` and
`artifact-plan.canonical.json`, hashes every component, computes the manifest from those hashes
**last**, then publishes `manifest.json` **last of all**. `OpenShard::open` fetches the manifest
bytes, verifies they hash to the expected id, validates limits/capabilities, verifies every
component against the manifest, loads the readers, then runs the probes.

**Local design.**
- `Artifacts/Sealing/PreparedChunk.cs` (chunk id, source id/path, node id, ordinal, text, text hash,
  embedding?, metadata).
- `Artifacts/Sealing/ShardWriter.cs`: `Add(PreparedChunk)`, `Seal(BuildSpec, ArtifactBuildPlan,
  IArtifactStore) → SealedArtifact`; fixed component path constants as upstream.
- `Artifacts/Sealing/SealedArtifact.cs`: `ArtifactId`, `IndexVersionId`, `Manifest`,
  `PublishManifest(IArtifactStore)` (last).
- `Artifacts/Opening/OpenShard.cs`: `Open(IArtifactStore, expectedArtifactId, ReaderCapabilities,
  ArtifactLimits)`; `Record(chunkId)`, `Records`, `LexicalCandidates`, `VectorCandidates`,
  `VectorCandidatesDiagnosed`, `HybridSearch`; `RunProbes`.
- Reuse `ChunkRecords` for records, `FlatIndex` for the exact oracle, `DiskAnnIndex` for the vector
  component, and a new serialized lexical component (4.6). For the first milestone, records + flat
  vector + probes is enough; the lexical component can follow.
- Do **not** couple the writer to `HydrationCache`: seal writes to any `IArtifactStore`; hydration
  is the local-directory adapter.

**Tests (the upstream `round_trip.rs` matrix).**
- build → close → reopen → verify → query, with no database/server in the loop.
- byte-identical rebuild → the same `artifact_id`; changed content → a different one.
- tamper each component → `Integrity` naming that component; a missing required component →
  `Integrity`/`Unsupported`; an oversized declared length → `Limit` **before** allocation.
- a probe that expects a missing chunk → `Integrity`; a probe kind the reader cannot run →
  `Unsupported`.
- concurrent generation build does not change an open pin: an old `OpenShard` keeps returning its
  own records after a new artifact is published.
- `ShardWriter` refusals: duplicate chunk id, missing embedding in a vector shard, zero dimensions.

**Risk.** Medium-high: new public surface, but additive and opt-in.

### 4.3 Fail-closed verification wiring — **M**

**Status (2026-12-02): ✅ landed (M2, §1b).** `OpenShard.Open` is the fail-closed path (manifest bytes →
id → parse → limits/caps → components → counts → probes), `IVerifiableIndex.Verify(byte[] bytes, string
expectedId)` and `Verify(IArtifactStore)` refuse a re-serialization and a missing manifest, and probe
execution is in place. The only part still open is a *lexical* probe, which the M3 lexical component
will enable — until then it is `Unsupported`, never a silent pass.

**Why.** `ArtifactVerifier.ValidateManifest` exists but has no production caller; `IVerifiableIndex.
Verify(ArtifactManifest)` compares ids and two numbers, not components. The library's own
`VerifyManifestBytes` is documented as "call this on the bytes that were FETCHED", yet until this
session the index's `SerializeManifest` could not produce bytes that passed it. Verification must be
the thing that happens *before an engine sees a byte*, not a helper a caller may remember to use.

**Local design.**
- `OpenShard.Open` is the fail-closed path (4.2): manifest bytes → id → parse → limits/caps →
  components → probes, in that order.
- `IVerifiableIndex` gains an overload `Verify(IArtifactStore store, ArtifactLimits limits,
  ReaderCapabilities capabilities)` (or `Verify(ReadOnlySpan<byte> manifestBytes, string expectedId)`),
  implemented by delegating to the same verifier. Keep the existing manifest-object overload for
  in-memory checks.
- Enforce `ArtifactLimits.MaxChunks` and `MaxDimensions`; check `Counts` consistency (vectors
  declared with no dimensions and dimensions with no vectors are both invalid); check
  `ReaderCapabilities.Features` against `Reader.RequiredFeatures`.
- Expand `BuildResult` (or return the `ArtifactErrorKind` alongside it): a count/dimension mismatch
  is not a "limit exceeded"; upstream distinguishes `Integrity`, `Unsupported`, `Limit`, `Path`,
  `Invalid`, `Canonical`.

**Tests.** A `ReaderCapabilities` without `vector.diskann.v1` refuses a DiskANN artifact before any
component is fetched; a declared chunk count over `MaxChunks` is `Limit`; a vectors/dimensions
mismatch is `Invalid`; a tampered manifest byte is `Integrity`; a re-serialized manifest is not
accepted in place of the fetched bytes.

### 4.4 `CandidateDiagnostics` and diagnosed search — **M**

**Status (2026-12-02): ✅ landed (M3, §1c).** `CandidateDiagnostics`/`CandidateBatch<T>` in the core
assembly, `SearchDiagnosed` on Flat, DiskANN and the lexical index, per-leg diagnostics on the hybrid
result, and `IVectorDiagnosable` for engines that explain themselves. HNSW is the remaining engine.

**Why.** "Why did this query return these 10?" is currently unanswerable. Upstream separates
*requested*, *candidate limit* (overfetch), *fetched*, *accepted*, *rejected* + reason, *distance
computations*, *visited*, *refill count*, *work limit*, *search list* and *exhausted*. That is what
lets a caller distinguish "the engine cut the list" from "the adapter truncated it" from "the beam
was too narrow" — and it is the raw material for a recall/latency tuning loop.

**Local design.**
- `Diagnostics/CandidateDiagnostics.cs` + `CandidateBatch.cs` (same fields; `Nullable<int>` for
  unknown counters, `Nullable<bool>` for exhausted).
- `DiskAnnIndex.SearchDiagnosed(query, k, searchListSize)` reports `visited`,
  `distanceComputations`, `searchList`, `exhausted` (the graph scan knows whether the frontier
  emptied).
- `FullTextIndex.SearchDiagnosed(query, k)` reports `fetched`, `accepted`, `rejected`,
  `rejectionReason` (e.g. `rank_cutoff`), and the analyzed term count.
- `HybridSearchEngine` returns per-leg diagnostics plus the fused result; `LegLimit` vs actual
  fetched is visible.
- Keep the existing `Search` overloads delegating to the diagnosed ones (no breaking change).

**Tests.** A `k` larger than the index reports `exhausted = true` and no refill; a `k` cut by an
adapter reports `rejected > 0` with a reason; `searchList` is not reported as a work limit; a
degenerate (empty/degenerate-norm) query is refused or reported, never silently ranked.

### 4.5 Incremental DiskANN insert/delete — **M**

**Status (2026-12-02): ✅ landed (M4, §1d).** `Add` links the new vector into the published graph
(neighbourhood search → robust prune → reverse edge with one prune per neighbour) and republishes the
snapshot; `GraphBuildCount` is the observable contract. `Remove` tombstones and rebuilds only past
`max(64, live/10)`. Still open: physical compaction of the arrays.

**Why.** `DiskAnnIndex.Add`/`Remove` call `Invalidate()`, so the next query rebuilds the entire
Vamana graph. At 10K vectors this is a test-time cost; at the >10M target it is unusable as an
online index. Upstream's adapter drives the `diskann` crate's insert/prune strategies; the local
engine can implement the same steps directly.

**Local design.** During `Add` against a built graph: greedy search from the medoid with
`ConstructionSearchListSize`, robust-prune the result plus the new node's current edges, add
back-edges (batched per target, pruned once), publish a new immutable `Graph` snapshot. `Remove`
marks a tombstone and lets traversal skip it; compact when tombstones exceed a threshold (rebuild
into a fresh SoA, preserving ids). Guard with the existing write lock; keep deterministic ordering.
`Clear`/bulk load keep the current batch build.

**Tests.** Insert after build → the new id is findable and recall on the old set does not regress;
delete → the id is never returned but the graph stays navigable; tombstone compaction preserves
results; concurrent readers see a consistent snapshot (old graph until the swap).

**Risk.** The graph-construction cost centre is already documented in `PERFORMANCE_NOTES.md`;
measure build/insert/query separately and keep the batch path as the bulk-load fast path.

### 4.6 Lexical artifact + `LexicalPlan` — **L**

**Status (2026-12-02): ✅ landed (M4, §1d).** `LexicalPlan` (terms, phrase groups, demotions,
`MinimumShouldMatch`, analyzer contract) and `FullTextIndex.Search(LexicalPlan, k)` landed in M3; the
deterministic `lexical/index.bin` component (`LexicalIndexBlob`) landed in M4, is sealed by
`ShardWriter.AddLexical`, verified by `OpenShard`, and a lexical probe is executed through an
`ILexicalComponentReader` instead of being refused.

**Why.** `FullTextIndex` is an in-memory `Dictionary` index with no serialization, no removal and a
string-only query. That is enough to demonstrate BM25, not enough to seal a lexical component or to
answer the same question a PostgreSQL/Tantivy adapter would. Upstream's key insight is that the
query is a **plan** (terms, weights, demotions), not a string: no backend re-derives semantics, so a
difference between engines is attributable to the engine.

**Local design.**
- `Search/Lexical/LexicalPlan.cs`: `PlanTerm { Text, Expanded }` (the flag says an expansion
  rule/model added the term, so diagnostics can say why a hit matched), phrase groups
  (`Vec<Vec<PlanTerm>>`), `Demotion { Contains, Multiplier }`, `MinimumShouldMatch`, and the
  analyzer contract version; `FullTextIndex.Search(LexicalPlan, int)`.
- `Search/Lexical/LexicalIndexBlob.cs`: deterministic serialization of postings, positions,
  document lengths and the term dictionary, with a format id, a bounds-checked reader (4.8) and a
  path-free layout (no archive entries, so no path-shaped keys at all).
- `LexicalComponent.Build(records)` → bytes; `Open(bytes)` → `FullTextIndex`; both feed 4.2.
- Keep `Search(string, int)` as the convenience path that analyzes into a plan.

**Tests.** Two builds of the same corpus answer identically; a truncated/lying length is an
`Integrity` error, not a panic; phrase and boolean plans are honored; a plan with a stop word only
returns nothing; the analyzer contract version is recorded and changing it changes the logical id.

### 4.7 Hydration: residency classes, leases, low watermark, manifest awareness — **M**

**Status (2026-12-02): ✅ landed (M4, §1d).** `ResidencyClass` (opportunistic / staged prewarm /
serving required / pinned) as policy, distinct from the on-disk `Residency` state; `Lease` pins a key so
eviction skips it; eviction orders weakest class first and least-recently-used second and stops at the
low watermark; manifest-aware `Hydrate(IArtifactStore, …)` verifies the manifest before a component is
read, and `ClearQuarantine` re-admits a repaired artifact.

**Why.** The current cache is a good single-flight sealer but a weak *cache*: it evicts oldest-first
with no notion of "this artifact is serving", has no low watermark (so it evicts exactly enough to
fit the next arrival and thrashes at the boundary), cannot adopt a sealed leaf after a restart, and
cannot verify a manifest because it never sees one. This session fixed the two budget bugs; the
policy layer is still upstream-only.

**Local design.**
- `Residency { Opportunistic, StagedPrewarm, ServingRequired, Pinned }` on `ResidentArtifact`;
  `Hydrate(key, fetch, residency)`; eviction picks weakest residency first, then oldest access.
- `Lease` (`IDisposable`) that marks a key pinned for the duration of a read; eviction skips pinned
  keys and stops rather than deleting them.
- `CacheBudget { HighWatermarkBytes, LowWatermarkBytes }` with `low < high` validation; evict down
  to low, sparing the just-hydrated key (the fixed behavior).
- Manifest-aware `Hydrate(IArtifactStore store, ArtifactCacheKey key, expectedArtifactId,
  ReaderCapabilities, ArtifactLimits)`: fetch `manifest.json`, verify bytes → parse → validate →
  fetch/verify components → seal. Absence of a component is **not** corruption (no byte was
  checked), so it fails without quarantining; a hash/length mismatch quarantines.
- `ClearQuarantine(key)` and a startup reconciliation policy (remove `.partial`; sealed leaves are
  re-verified or not adopted — choose explicitly and document it).

**Tests (port the upstream cases).** Eviction respects residency before recency; a cache of only
pins stops evicting rather than deleting them; inverted watermarks are refused; absent component ≠
quarantine; manifest tamper quarantines before download; two domains with identical content do not
block each other; 8 concurrent hydrations do one download's worth of GETs.

### 4.8 Records metadata + bounds-checked binary readers — **S/M**

**Status (2026-12-02): ✅ landed (M2, §1b).** `ChunkRecord.Metadata` + format `sharpcoredb-records@2`
(key-sorted, omitted when absent, `@1` refused in both directions) and `Artifacts/Bytes.cs` with
`checked` arithmetic, used by `ChunkRecords.Read` and `FlatVectorComponent.Read`.

**Why.** `ChunkRecord` has no metadata map, so a hit cannot carry source revision, page number,
language or ACL tags without a mutable catalog lookup — exactly what an artifact is supposed to make
unnecessary. And every binary parser that reads an untrusted length should use one checked helper:
`pos + len` must never wrap into a plausible range or a panic.

**Local design.**
- Add `Metadata: IReadOnlyDictionary<string,string>` (or `SortedDictionary`) to `ChunkRecord`,
  optional and omitted when empty; bump the records format id to `sharpcoredb-records@2` and keep a
  v1 reader.
- `Artifacts/Bytes.cs`: `SliceAt`, `ArrayAt<T>`, `LeU32At`, `LeU64At` with `checked` arithmetic;
  use it in `ChunkRecords.Read`, `VectorSerializer`, `HnswPersistence` and any future lexical blob.
- Tests: `u64::MAX`/`int.MaxValue` lengths return "past the end" (`ArtifactException.Integrity`), not
  an overflow/panic; exact-length body accepted, one byte short refused; Unicode text survives the
  record round trip byte-for-byte; corrupt body/index/offset refused.

### 4.9 Wire the standalone modules into product paths — **M**

**Status (2026-12-02): partially landed (M3/M4, §1c/§1d).** ✅ `UseContentVerifiedArtifacts` (§1a),
`HybridFusionAlpha` (§1a), `PoolMerge` + `RoutingSignals` (`MultiPoolSearch`), the lexical leg in a
sealed artifact (`LexicalIndexReader`), `HybridHit.ChunkId` for non-numeric fused keys, and GraphRAG's
ranking (`HybridSemanticSimilaritySearchAsync`, opt-in). Still open: `ShardLayout`'s server fan-out
(outside these packages).

**Why.** A user cannot benefit from a tested type that no product path calls. The highest-value
wiring, in order:

1. **`UseContentVerifiedArtifacts`** — **✅ wired (§1a):** `BuildIndex` requires an
   `IVerifiableIndex`, computes and self-verifies the v2 manifest, and retains it. The remaining work
   is persisting/opening it (4.2), not honoring the flag.
2. **`HybridFusionAlpha`** — **✅ wired (§1a):** `HybridSearchEngine` reads it from the supplied
   `VectorSearchOptions` when no explicit `HybridSearchOptions` is given; `FusionAlpha` overrides per
   query and a zero-weight leg is not run. The scalar is mapped to `(alpha, 1 - alpha)`.
3. **`HybridSearchEngine` string ids** — it parses `ChunkId` as `long`, so it cannot fuse
   artifact/records candidates (`s1#0`). Change the fused result to `string ChunkId` (or add a
   string-keyed overload) before the seal/open path exists, or the two layers will not compose.
4. **`PoolMerge`** — use it when a query spans multiple pools/engines; otherwise it remains a
   library API with no caller.
5. **`RoutingSignals`** — feed GraphRAG/server multi-collection routing, not only tests.
6. **`ShardLayout`** — feed the distributed package / server fan-out; fix the FNV contract (below).
7. **`ChunkRecords` / `IArtifactStore` / `HydrationCache`** — consumed by 4.2.

The plan/decision for (1) and (2) is resolved by §1a; the others are integration work.

## 5. Dead configuration and standalone modules (evidence)

`Get-ChildItem src,tests -Recurse -Include *.cs | Select-String` was used on every public name below.
"Tests only" means the only references outside the declaring file are in `tests/`.

| Symbol | Where it is referenced | Status / consequence |
|---|---|---|
| `VectorSearchOptions.UseContentVerifiedArtifacts` | `VectorSearchOptions.cs`, `VectorIndexManager` | **✅ wired (§1a):** builds must produce a verified v2 manifest, which the manager retains for `GetManifest`/`SerializeManifest`/`VerifyIndex`. |
| `VectorSearchOptions.HybridFusionAlpha` | `VectorSearchOptions.cs`, `HybridSearchEngine` | **✅ wired (§1a):** the default balance when the engine is given these options and no explicit `HybridSearchOptions`. |
| `BuildSpec` / `ArtifactBuildPlan` / `ArtifactProbe` / `ArtifactCounts` / `ReaderRange` | `Artifacts/*`, `IndexArtifact`, `ArtifactManifest`, `ManifestV2Tests` | **✅ present and used by every index manifest.** Not yet consumed by a sealer/opener (§4.2). |
| `ArtifactVerifier.ValidateManifest` | `ArtifactVerifier.cs`, `ArtifactVerifyTests`, `ManifestV2Tests` | The v2 overload enforces counts/dimensions/features; **no open path calls it yet**, because there is no open path. |
| `ArtifactVerifier.VerifyManifestBytes` | `ArtifactVerifier.cs`, tests | No production caller fetches manifest bytes and checks them; the manager's retained manifest is in memory. |
| `HydrationCache`, `IArtifactStore`, `LocalFileStore`, `ChunkRecords`, `PoolMerge`, `RoutingSignals`, `RoutingEvidenceBuilder`, `ShardLayout` | Tests only | Library APIs, no product consumer. This is the "built but not wired" theme still. |
| `IVerifiableIndex` | `FlatIndex`, `HnswIndex`, `DiskAnnIndex`, `VectorIndexManager` | All three engines implement it and the manager uses it under `UseContentVerifiedArtifacts`; `GetIndex` still returns `IVectorIndex`, so a caller who wants verification uses the manager's manifest API. |
| `HybridSearchEngine` | `HybridSearchEngine.cs`, tests | Takes `long` ids from both legs and parses the fused `ChunkId` back to `long`. It cannot fuse the string chunk ids that `ChunkRecord`/`Candidate`/`ShardLayout` are built around. |
| `ArtifactLimits.MaxChunks`, `MaxDimensions` | `ArtifactVerifier.ValidateManifest(manifest, …)` | **✅ enforced by the v2 overload** (and covered by `ManifestV2Tests`); the next step is an open path that calls it. |
| `ReaderCapabilities.Features` | `ArtifactVerifier.ValidateManifest(manifest, …)` | **✅ checked against `Reader.RequiredFeatures`** by the v2 overload. |
| `ShardLayout.Fnv1a64` | `ShardLayout.cs`, `ShardLayoutTests` | **✅ fixed (§1a):** hashes UTF-8, `PolicyVersion` 2, known vectors pinned. |
| `BuildResult.LimitExceeded` for a count/dimension mismatch | `IndexArtifact.Verify` | **✅ fixed:** the shared verifier reports `VerificationFailed` for a content/count mismatch; `LimitExceeded` is left to actual limit checks. |

Smaller observations still open:

- `RoutingSignals.RoutingScore` accepts any `phraseBoost` (including negative/NaN); upstream clamps
  it to **finite and non-negative**. A NaN multiplier would make every routing score NaN.
- `PoolMerge.FuseByRawValue` sorts raw `double` values without the explicit NaN-last rule that
  `ReciprocalRankFusion` uses; `double.CompareTo` is a total order but puts NaN first, so a NaN
  measurement would silently lead the ranking.
- `ArtifactManifest.Verify(byte[])` uses a fixed-time comparison, which is right for an id check;
  `SerializeManifest` now produces bytes it accepts.

## 6. Defects found and fixed in this session

All three were reproduced before the fix and pass after; the wider suites were re-run.

### 6.1 The manifest an index wrote could not pass the library's own verification

**Symptom.** `HnswIndex.SerializeManifest()` and `DiskAnnIndex.SerializeManifest()` returned
`JsonSerializer.Serialize(Manifest)` bytes. `ArtifactVerifier.VerifyManifestBytes(bytes,
manifest.ArtifactId)` hashes the **fetched** bytes, and the id is the SHA-256 of the **canonical**
document (sorted members, pinned audit fields, no indentation). The two are different documents, so
the verification the package documents always failed.

**Proof (red).** `ManifestSerializationTests.SerializeManifest_DiskAnnIndex_HashesToArtifactId`
reported `manifest bytes hash to eedb6e96…, not the expected artifact id b1f8f809…`; the HNSW twin
reported its own pair (`a6abd79b…` vs `acdaab98…`). Both indexes failed.

**Fix.** Both `SerializeManifest` methods now return `Manifest.CanonicalBytes()`. One behavior, two
copies, fixed in both (the same bug in two index types). The XML doc now states that the returned
document is the identity document, not an arbitrary JSON rendering.

### 6.2 A manifest loaded from storage could never verify

**Symptom.** `ArtifactId` is `[JsonIgnore]` + `private init`: it names the bytes and is not a field of
them. A caller that stored `SerializeManifest()` and reloaded it with `JsonSerializer.Deserialize`
got a manifest with an empty id, and `Verify(manifest)` compared `current.ArtifactId !=
expectedManifest.ArtifactId` — always true — so a byte-perfect artifact was reported as tampered.

**Proof (red).** `Verify_DiskAnnManifestLoadedFromStoredBytes_Succeeds` and its HNSW twin:
`BuildResult.VerificationFailed` instead of `Success`.

**Fix.** Both `Verify` implementations compare against the **recomputed** content id and only check
the claimed id when the manifest actually carries one (not empty). A stale claimed id still fails; a
tampered field still fails (`Verify_DiskAnnTamperedStoredManifest_Fails`). Fixed in both copies.

### 6.3 Hydration counted the incoming artifact twice and could evict the artifact it just sealed

**Symptom.** `EvictIfNeeded(total)` ran after the sealed leaf was moved into place, enumerated that
leaf among the residents, and then added `incoming` again. Two artifacts that fit together were
over-evicted, and an artifact larger than the whole budget was deleted by its own hydration, so
`Hydrate` returned a `ResidentArtifact` whose path no longer existed. A failed `Directory.Delete`
also subtracted bytes that were never freed.

**Proof (red).** `Hydrate_TwoArtifactsWithinBudget_KeepsBoth` (`Expected: Resident, Actual: Absent`)
and `Hydrate_ArtifactLargerThanBudget_IsNotEvictedByItsOwnHydration` (the `COMPLETE` marker was
gone).

**Fix.** `EvictIfNeeded(incoming, keepLeaf)` excludes the just-sealed leaf from the victim list,
counts `incoming` exactly once, evicts oldest-first only until the high watermark is met, and
subtracts bytes only on a successful delete. An artifact larger than the budget is admitted (the
caller asked for it and it verified); everything else makes room. Pinned by the two tests above.

### 6.4 Suite results

| Suite | Red proof | After the implementation update |
|---|---|---|
| `SharpCoreDB.VectorSearch.Tests` | Round 1: 4 of 6 focused tests failed (2 manifest hashes + 2 hydration). Round 2: 2 verify-after-reload tests. Round 3: the v2 identity/options/FNV cases were written before their implementations | **281 / 281 passed** |
| `SharpCoreDB.Search.Tests` | — | **257 / 257 passed** |
| `SharpCoreDB.HybridSearch.Tests` | The explicit-weights/ambient-alpha case failed on the first resolution rule | **11 / 11 passed** |

The changed code is in the optional `SharpCoreDB.VectorSearch` and `SharpCoreDB.HybridSearch`
assemblies; the core engine was not touched. Build:
`dotnet build tests/SharpCoreDB.VectorSearch.Tests/… -c Release -f net11.0` (0 errors).
The consumer check `SharpCoreDB.Graph.Advanced.Tests` is **50/50** with the CI filter
`Category!=Performance`; its unfiltered run hits the already-tagged 5-second Louvain wall-clock
benchmark (5.08 s), which is unrelated to these changes and is excluded by CI for that reason.

**One consequence to be explicit about.** `SerializeManifest` now returns the *identity document*,
which pins the audit timestamp out (that is what `ArtifactId` hashes). A caller that needs the audit
timestamp persisted separately should store `Manifest` with its own serializer or add an explicit
audit sidecar; the identity bytes are not an audit record.

### 6.5 Additional defects fixed with the v2/option/FNV update

- **HNSW's cached manifest never invalidated.** `HnswIndex.Manifest` computed once and was never
  reset by `Add`/`Remove`/`Clear`/`RestoreNode`, so after the first access `Count` (and the artifact
  id) described an older index. It is now nulled on every mutation; `ManifestV2Tests` covers all three
  engines.
- **A count/dimension mismatch was reported as `LimitExceeded`.** `HnswIndex.Verify` and
  `DiskAnnIndex.Verify` duplicated the classification; the shared `IndexArtifact.Verify` now reports
  `VerificationFailed`, leaving `LimitExceeded` to actual limit checks.
- **The v2 manifest's limits were dead fields.** `MaxChunks`, `MaxDimensions` and
  `ReaderCapabilities.Features` are now enforced by
  `ArtifactVerifier.ValidateManifest(manifest, limits, capabilities)`, including the
  vectors-without-dimensions contradiction.

### 6.6 The verify-from-bytes overload checked the hash after parsing (found while writing its test)

The new `IVerifiableIndex.Verify(byte[] manifestBytes, string expectedArtifactId)` parsed the bytes and
only then compared identities, so a document that parses back to the same manifest — a pretty-printed
or re-ordered copy produced by any encoder — verified successfully, which makes "the bytes that were
fetched" a claim rather than a check. The fetched-bytes comparison now runs first and the parse is a
second, independent proof. `ArtifactVerifyFromBytesTests.Verify_AReSerializedManifest_IsRefused`
returned `Success` with the check removed and `VerificationFailed` with it in place; the red state was
produced in this session before the fix was restored.

## 7. Defects and decisions still open

These are not fixed in this session because each needs a format or API decision, not a local patch.

| Item | Why it is not a drive-by fix | Suggested resolution |
|---|---|---|
| ~~The v2 manifest is described but nothing seals or opens it~~ — **resolved in M2 (§1b)** | — | `ShardWriter.Seal` + `SealedArtifact.PublishManifest` + `OpenShard.Open`, with the round-trip/tamper/limit matrix. |
| ~~Probes are modelled and validated but never executed~~ — **resolved in M2 (§1b)** for record/vector probes; a lexical probe stays `Unsupported` | A lexical probe needs the M3 lexical component, and a passing stub would be worse than a refusal. | Keep `Unsupported` until §4.6 lands; `OpenShard.RunProbes` refuses rather than reports a pass. |
| `HybridSearchEngine` parses chunk ids as `long` | It is correct for the current SQL row-id callers; changing the public result type affects them. | Add a string-keyed `HybridSearchResult` overload (or generic key) before/with 4.2. |
| `RoutingScore`/`PoolMerge` do not clamp/NaN-order like upstream | Current tests never feed NaN or a negative boost, so the behavior is latent rather than observed. | Clamp `phraseBoost` to finite/non-negative and use the explicit NaN-last comparator; add the two tests. |
| Hydration eviction is best-effort on locked files | A reader holding a file can make `Directory.Delete` fail; the cache then stays over budget. | Add leases/pins (4.7) so eviction never targets a file in use; keep the accounting fix. |
| ~~GraphRAG integration is still pure cosine~~ — **resolved, opt-in (§1d)** | The vector-only path stays the default so no existing ranking moves. | `HybridSemanticSimilaritySearchAsync` + `GraphRagHybridOptions` fuse a term-overlap leg over node `content` with the semantic leg by rank. |

## 8. Test suites worth porting

The local suite is broad but mostly unit-level. Upstream's value is in the *contract* tests, which
fail when a property (not a code path) changes. The ones to add, in order:

| Upstream test | What it pins | Local status |
|---|---|---|
| `contract_vectors.rs` | Golden canonical documents → golden `index_version_id`/`artifact_id`; member order/array order/null behavior; cross-implementation agreement | Partial: `CanonicalJsonTests` pins JCS behavior and manifest determinism; `ManifestV2Tests` pins the logical/physical split. There is still no golden `BuildSpec`/id pair shared with another implementation |
| `round_trip.rs` | build → close → reopen → verify → query without a database/server; byte-identical rebuild converges; tamper matrix; limits before allocation; probe failure; concurrent generation vs an open pin | **Absent** — the single highest-value suite to add (4.2) |
| `diskann_contract.rs` | Engine identity/revision/feature bit, graph params, distance sign convention (1 − cosine), dimension mismatch before allocation, recall smoke | ✅ since #967: `DiskAnnContractTests` pins `diskann` / `1.0.0-csharp-vamana` / `vector.diskann.v1` by value, the `1 - cos` values (parallel 0, orthogonal 1, antiparallel 2), the dimension check and the non-finite refusal before allocation, the `max(k, L_search)` beam floor and "empty index = exhausted"; `DiskAnnDdlParameterTests` pins the graph params; `DiskAnnIndexTests` keeps the recall-vs-exact smoke |
| `vector_crossover.rs` | Recall@K and latency across operating points vs the exact oracle, so a tuning change has a number | Partial: `DiskAnnIndexTests` has one recall gate and `DiskAnnTuningTests` compares narrow/wide beams and pass counts, but there is no latency/recall curve at scale (the curve work belongs in a `[Trait("Category","Performance")]` benchmark) |
| `lexical_parity.rs` | Classifying-tokenizer fixtures, analyzer contract version, stop list fixture hash, BM25 determinism | Partial: `MunariumTokenizerTests` ports the vectors; no stop-list fixture hash, no "two builds answer identically" |
| `retrieval_characterization.rs` | A fixed corpus with golden ranked ids per query, so ordering drift is caught even when recall stays high | **Absent** |
| `hydrate.rs` tests | Single-flight, domain isolation, residency-before-recency, pins stop eviction, inverted watermarks, absent ≠ quarantine | Partial: `HydrationCacheTests` has single-flight/quarantine/reconcile; the policy cases are 4.7 |
| `routing.rs` tests | Bounded/scale-free evidence, phrase-vs-density cases, deterministic ties, empty pools excluded | ✅ `RoutingTests` ports the shape |
| `fusion.rs` tests | Rank-only fusion, mixed-domain detection, NaN ordering, policy version | ✅ `FusionTests` + `PoolMerge` tests |

## 9. Suggested sequence

**M1 — Identity v2 (4.1). — ✅ landed (§1a).** `BuildSpec`, `ArtifactBuildPlan`, manifest v2, probe
types, counts/reader range, `idx2-` logical ids and v2 manifests for every engine. *Still open in M1:*
probe execution (belongs to M2) and a real sealed `components[]`.

**M2 — Seal/open (4.2 + 4.3). — ✅ landed (2026-12-02, §1b).**
`ShardWriter`/`SealedArtifact`/`OpenShard` over `IArtifactStore`, records + flat vector + probes,
fail-closed verification, tamper/limit/probe matrix, round-trip tests. *Acceptance: met* — the
round-trip claims hold locally (`ShardRoundTripTests` 14), an open shard survives a new generation
being published (`Open_AnEarlierGeneration_KeepsAnsweringAfterANewOneIsPublished`), a hostile
`long.MaxValue` row count is a `Limit` refusal, and a manifest that disagrees with its own content is
refused. Still open inside M2's scope: the lexical component (M3) and a sealed HNSW/DiskANN component.

**M3 — Diagnostics + lexical artifact (4.4 + 4.6). — partial (2026-12-02, §1c).**
✅ `CandidateDiagnostics`/`CandidateBatch<T>`, diagnosed search on Flat/DiskANN/lexical, per-leg hybrid
diagnostics, and `LexicalPlan` with the string API routed through it. *Acceptance, met part:* a caller
can explain a result list (`CandidateDiagnosticsTests`, `HybridDiagnosticsTests`); the plan reproduces
the old string semantics exactly (257 pre-existing Search tests green). *Still open:* the serialized
lexical component, so two builds cannot yet be shown to answer identically from sealed bytes, and an
artifact cannot carry or verify a lexical leg.

**M4 — Operations + wiring (4.5 + 4.7 + 4.9). — ✅ landed (2026-12-02, §1d).**
✅ `UseContentVerifiedArtifacts` and `HybridFusionAlpha` (§1a); ✅ incremental DiskANN insert/delete;
✅ residency/leases/low watermark/manifest-aware hydration; ✅ `PoolMerge` + `RoutingSignals` consumers
(`MultiPoolSearch`); ✅ the sealed lexical leg and `HybridHit.ChunkId`. *Acceptance, met:* an online
insert does not rebuild the graph (`GraphBuildCount` unchanged over 50 inserts, recall ≥ 0.85), a pinned
artifact cannot be evicted, and the README's options do what they say. *Follow-ups landed in the same
session:* ✅ GraphRAG hybrid retrieval (opt-in) and ✅ DiskANN storage compaction; ✅ a sealed HNSW/DiskANN
graph component (§1e). *Still open:* `ShardLayout`'s server fan-out.

Sizes: M1 ~L, M2 ~L, M3 ~L, M4 ~M/L. Items 4.8 (metadata + checked readers) can land with M2 because
the seal/open path needs the readers.

## 10. Documentation corrections

The plainly false sentences were corrected in this session; the remaining accuracy work is listed
with an explicit status.

| Document / line | Claim before | Reality / action | Status |
|---|---|---|---|
| `docs/Vectors/MUNARIUM_INSPIRATION_PLAN.md` §3 | "`DiskAnnIndex.Search` currently performs an exact (linear) scan" | False since the Vamana implementation; it is a greedy beam search over a built graph. §7's "headline gaps" repeated it. | **Corrected**; §7 now links to this document |
| `docs/Vectors/MUNARIUM_INSPIRATION_PLAN.md` §2 | `hydrate.rs`, `store.rs`, `records.rs`, `routing.rs`, `shard.rs` marked ✅ | They are *library types* with tests; `HydrationCache`, `ChunkRecords`, `RoutingSignals` and `ShardLayout` have no product caller, and upstream `shard.rs` is now the seal/open pipeline. | **Note added** under the table ("✅ = library type; no product caller") |
| `docs/Vectors/README.md` lines 14 / 260 | `HybridFusionAlpha` controls lexical/vector weight; `UseContentVerifiedArtifacts` enables manifests + verification | Both options were unwired at analysis time; §1a wired them (`HybridSearchEngine` / `VectorIndexManager`). | **Corrected** to describe the wired behavior |
| `docs/Vectors/README.md` line 13 | "immutable, content-verified index artifacts" via `IVerifiableIndex.Verify()` | The manifest is now v2 with counts/reader range/engines, and `UseContentVerifiedArtifacts` self-verifies a build; component-level verification still needs the seal/open path. | **Corrected** to "manifest identity and in-memory verification"; components remain 4.2/4.3 |
| `docs/Vectors/GRAPHRAG_WITH_DISKANN_EXAMPLE.md` | "Hybrid fusion (`HybridFusionAlpha`)", "DISKANN under the hood + hybrid fusion", `result.Manifest` | The options are wired, but GraphRAG's `VectorSearchIntegration` itself still computes pure cosine over an embedding cache/table; its result type has no `Manifest`. | **Note updated**: the options are wired, this integration is not |
| `docs/Vectors/DISKANN_SQL_DDL.md` line 91 | "This completes the munarium-inspired vector pipeline: immutable verified artifacts, hybrid fusion, …" | The DDL selects the index kind and graph parameters; it does not seal an artifact or create a fusion path. | **Corrected** |
| `docs/Vectors/MUNARIUM_GAP_ANALYSIS.md` (round 1) | Headline still says the canonical hash is not spec, DiskANN is a linear scan, fusion is not wired | Those three are closed (canonical JCS, Vamana, RRF in `HybridSearchEngine`). | **Pointer added**; file kept as the 2026-09-13 snapshot |

## 11. What not to port

- **Tantivy, `rust-stemmers`, and the archive layout.** The *contract* is worth keeping (analyzer
  contract version, positions, BM25, phrase/boolean plans, path-safe bounded components); the crate
  and its many-file archive are not. `MunariumTokenizer` already reproduces the classifying tokenizer
  one-for-one, and `EnglishWordStemmer` is the word-only Porter behavior the oracle needs.
- **Microsoft's `diskann` crate / Rust FFI.** The local engine is a pure C# Vamana graph; the parts
  worth mirroring are the *identity* (engine id/revision/feature bit), the workload contract
  (recall/latency vs the exact oracle) and incremental insert/prune — not the dependency.
- **PostgreSQL / SQLx / Axum / server configuration / authentication / runbooks.** The upstream crate
  deliberately excludes them; SharpCoreDB has its own server, and none of that belongs in the vector
  package.
- **`serde`'s `skip_serializing_if`.** The opposite is required: every member serializes explicitly,
  because an omitted field and a null field are different documents with different ids.
- **A second artifact identity.** `artifact_id` is the content id and `index_version_id` is the
  logical id; a third "cache id" or a hash-based authority is exactly what `ArtifactCacheKey` exists
  to prevent.
- **Tenant or timestamp fields in a manifest.** Upstream makes the manifest a pure function of
  sealed content; the local `CreatedAtUtc` is audit-only and is pinned out of the hash. Keep it that
  way (or move it to a sidecar in v2).

## 12. Licensing

Upstream `munarium-datastore` is **Apache-2.0**; SharpCoreDB is **MIT**. Concept-level inspiration is
fine, and every local file already carries a "Inspired by munarium-datastore …" header. A literal
code port would require keeping the Apache-2.0 attribution/NOTICE and a compatible distribution
story; this analysis is a design and test-contract comparison, not a port. If a future change copies
code rather than behavior, record the provenance in the file header and `CONTRIBUTORS.md`/`NOTICE`
before merging.

## 13. Sources

Upstream (read 2026-11-30, `main`):

- <https://github.com/iokaio/munarium/tree/main/server/src/munarium-datastore/src>
- `model.rs`, `verify.rs`, `fusion.rs`, `hydrate.rs`, `records.rs`, `store.rs`, `routing.rs`,
  `shard.rs`, `bytes.rs`, `diagnostics.rs`, `lexical.rs`, `tokenizer.rs`, `stopwords.rs`,
  `vector.rs`, `vector_diskann.rs`, `canonical.rs`, `lib.rs`, `Cargo.toml`
- `tests/contract_vectors.rs`, `tests/round_trip.rs`, `tests/diskann_contract.rs`,
  `tests/vector_crossover.rs`, `tests/lexical_parity.rs`, `tests/retrieval_characterization.rs`

Local (read and executed in this session):

- `src/SharpCoreDB.VectorSearch/**` (Artifacts, Fusion, Index, Records, Routing, Shard, Storage, Store)
- `src/SharpCoreDB.Search/Lexical/**`, `src/SharpCoreDB.HybridSearch/HybridSearchEngine.cs`
- `src/SharpCoreDB.Graph.Advanced/GraphRAG/VectorSearchIntegration.cs`
- `tests/SharpCoreDB.VectorSearch.Tests/**`, `tests/SharpCoreDB.Search.Tests/**`,
  `tests/SharpCoreDB.HybridSearch.Tests/**`
- `docs/Vectors/MUNARIUM_GAP_ANALYSIS.md`, `MUNARIUM_INSPIRATION_PLAN.md`, `README.md`,
  `DISKANN_SQL_DDL.md`, `GRAPHRAG_WITH_DISKANN_EXAMPLE.md`

## 14. Bottom line

The round-1 answer to "what can we add?" was a list of algorithms. The round-2 answer is a list of
**contracts**: one logical identity (`BuildSpec`), one physical identity (plan), one sealed manifest
that names and hashes its components and proves the index answers (probes), and one open path that
refuses rather than serves. **The identity half landed in §1a** — `BuildSpec`, `ArtifactBuildPlan`,
manifest v2, `idx2-` logical ids, counts/reader range, and a self-verified build under
`UseContentVerifiedArtifacts`; `HybridFusionAlpha` is now read by `HybridSearchEngine`. The
**seal/open half is still the milestone**: components, probes, and an `OpenShard` that verifies before
an engine sees a byte. Until M2 lands, "content-verified artifacts" describes a verified *manifest*,
not a verified *sealed artifact* — and the defects fixed here show why that distinction matters: the
verification path was never exercised end to end.
