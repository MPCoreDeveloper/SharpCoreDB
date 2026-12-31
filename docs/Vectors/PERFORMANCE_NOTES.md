# Vector Search — Performance Notes (historical 2.1.0 record)

> **Historical measurement record from SharpCoreDB 2.1.0 (2026-09-13).** It is not a current v2.3.23
> benchmark; for current fair-PK CRUD status see [`docs/manual/performance.md`](../manual/performance.md)
> §7.1/§7.14. The measurements below remain as the dated vector-search record.

**Branch:** `release/v2.1.0.0-RC.3` · **Measured:** 2026-09-13, single dev machine, Release build
**Method:** one process, warm-up query excluded, `Stopwatch` around the query loop, recall via
`MeasureRecallAgainstExact` against the exact `FlatIndex` oracle.

## 1. Measured results

### 1.1 Headline operating points

| Corpus | FlatIndex (exact, SoA) | DiskANN (Vamana) | Speedup | Recall@10 | DiskANN build |
|---|---|---|---|---|---|
| n=5,000 · dims=64 · R=32 L_build=64 | 10,353 qps | 7,867 qps | **0.76×** | 99.9% | 3.7 s |
| n=10,000 · dims=256 · R=32 L_build=48 L_search=128 | 1,613 qps | 2,223 qps | **1.38×** | **91.9%** | **6.7 s** |
| n=100,000 · dims=128 · R=32 L_build=64 L_search=128 · 3 passes | 248 qps | 1,746 qps | **7.0×** | 80.6% | 129.3 s |
| n=100,000 · dims=128 · R=32 L_build=64 L_search=512 · 3 passes | 248 qps | 459 qps | **1.85×** | **94.9%** | 129.3 s |

- **FlatIndex allocates ~400 B/query** (the result arrays + the sort only). The scan itself is
  allocation-free over one contiguous buffer.
- **DiskANN allocates 184 B/query** — the returned `VectorSearchResult[]` and nothing else. The
  traversal (`HashSet` + two `PriorityQueue`s + the hit list) now reuses per-thread scratch and is
  allocation-free. It was **2,376 B/query before: a 12.9× reduction**.
- **The graph's advantage is marginal below ~20K vectors** (0.76×–1.4×) and decisive at 100K
  (**7×–23×**). The vectors here are uniform random, which is close to the worst case for *any*
  graph index (no cluster structure to navigate on), so real embeddings should sit above these
  curves.
- These build figures were taken **before** the §5 search-phase work, which made the build ~6–8%
  faster at dims=64 — so the build column is now slightly conservative.

### 1.2 The recall/latency curve at n=100,000 (dims=128, R=32, L_build=64)

Built once, then only the query beam varies — so this isolates the graph from the build. Recall is
measured over 100 vectors against the exact `FlatIndex`, `k=10`.

| L_search | DiskANN qps | Speedup vs exact | Recall@10 · 2 passes | Recall@10 · 3 passes |
|---|---|---|---|---|
| 32 | 5,579 | **22.5×** | 59.3% | **73.0%** |
| 64 | 3,389 | 13.7× | 64.8% | 76.3% |
| 128 | 1,746 | 7.1× | 71.5% | 80.6% |
| 256 | 906 | 3.7× | 80.3% | 87.2% |
| 512 | 459 | 1.9× | 90.1% | **94.9%** |

Two conclusions:

1. **Recall is graph-quality-bound, not beam-bound.** Widening the beam 32 → 512 costs **12× the
   latency** to gain ~17 points. Adding one build pass costs +50% build time and gains **+13.7
   points at the fastest beam** (59.3% → 73.0%) while *keeping* the 22.5× speedup. `BuildPasses` is
   the cheap lever; `L_search` is the per-query knob.
2. **90%+ recall is reachable at 100K** — it just costs the speedup (1.9× at 94.9%), and even that
   point still beats the exact scan.

## 2. What was optimized

| Change | Effect |
|---|---|
| Contiguous struct-of-arrays vector storage (was `ConcurrentDictionary<long, float[]>` + `query.ToArray()` per query) | Cache-friendly, allocation-free scan; deterministic (distance, id) order; NaN/Inf rejected at `Add` |
| Vamana graph replaces the previous "DiskANN" (a linear scan behind a DiskANN-shaped API) | Real ANN: recall is now measurable and tunable |
| Adjacency stores **slots, not ids** | Removed the id→slot dictionary lookup from the traversal inner loop: **1.12× → 1.42×** at the balanced configuration (+25% query throughput, recall unchanged) |
| **Batched back-edges, one prune per target** (see §3) | **Build 13.8 s → 6.7 s (2.06×)** and recall 90.7% → 91.9% |
| Parallel, per-node-seeded random initialization | Deterministic and parallel-safe |
| **Per-thread scratch traversal state** (see §1.1) | Query allocation **2,376 B → 184 B (12.9×)**, and no GC pressure in the query loop |
| **Per-query search-list override**: `Search(query, k, searchListSize)` | The beam becomes a runtime knob instead of a build-time constant, so recall/latency trades can be measured and tuned per query without rebuilding the graph |
| **`BuildPasses` config** (was hardcoded to 2) | The build-time/recall lever: +1 pass bought **+13.7 points of recall at the fastest beam** (see §1.2) |
| **Candidate dedup in graph construction** (see §4) | Prune runtime **−14.4%**, whole build **−2.7%**, recall unchanged |
| **Stamped `int[]` visited marking** (see §5) | Beam-search visited set: build **−6 to −8%** at n=10K/40K, recall unchanged |
| **Hoisted query norm for cosine** (see §5) | **−17%** per cosine call in isolation and bit-identical results, but neutral end-to-end: the search phase is memory-bound |
| **Phase instrumentation** (see §4) | Located the build's bottleneck after the restructuring: the sequential greedy search at 61–65%, not the prune |

## 3. The build's cost centre — found, restructured, and resolved

The per-node Vamana searches were first parallelized over a frozen per-pass snapshot (the standard
parallel-graph-construction structure). Measured, that was a dead end:

| Build variant | Build time | Recall@10 |
|---|---|---|
| Sequential, evolving graph, prune-after-every-insert | 13.8 s | 90.7% |
| Parallel searches over a frozen graph | 12.8 s | 86.4% |
| Parallel searches, frozen graph, 3 passes | 17.6 s | 88.9% |

**~8% build-time gain for ~4 points of recall loss.** The searches were never the bottleneck: the
build was dominated by the **back-edge pruning**. `AddEdgeWithPrune` ran a full `RobustPrune` after
*every* overflowing insertion, which makes one target's list cost **O(R³)** in distance
computations across a pass.

**The fix (implemented):** batch the back-edges per target and prune **once** per target, then apply
the batches in parallel — each target's list is touched by exactly one task, and the source order was
fixed by the sequential search phase, so the build stays deterministic:

| Build variant | Build time | Recall@10 |
|---|---|---|
| Prune-after-every-insert (before) | 13.8 s | 90.7% |
| **Batched back-edges, one prune per target (now)** | **6.7 s** | **91.9%** |

**2.06× faster build AND +1.2 points of recall** — the recall improves because batching lets more
back-edges survive, which is exactly the connectivity the earlier fix showed matters. The search
phase deliberately stays sequential over the evolving graph.

## 4. Pairwise-distance caching inside a prune: measured, then rejected

The open item was "cache pairwise distances inside a prune, because the O(R²) dominance loop
recomputes candidate-to-candidate distances". The premise turned out to be wrong in the interesting
way, so this was measured before being built:

| Experiment | Result |
|---|---|
| A memo scoped to **one prune** (`HashSet`/dictionary per call) | **9.9%–11.4%** of the distance calls are repeat *requests* — but see below |
| A memo scoped to the **whole build** | **83.8% reuse** (n=2,000) … and **54× SLOWER**: 44.8 s vs 0.825 s, plus 195 MB of memo at n=2,000 (GBs at n=100k) |

**Why the global cache loses so badly:** the reuse is real but has no *temporal* locality — each pair
is touched twice, far apart in the build — so the memo has to grow to nearly every pair the build
ever computes. And the thing it replaces is cheap: a 64-dim SIMD distance takes ~15–30 ns, while a
concurrent-dictionary lookup+insert takes ~30–80 ns. **Caching is slower than recomputing.** At
n=100k the memo would also need hundreds of millions of entries.

**Why there are intra-prune hits at all:** the candidate list is the greedy search's hits *plus* the
node's current edges, and those two sets overlap. Re-adding an edge the search already returned puts
a **duplicate slot** into `ordered` (measured: ~13 duplicate entries per prune, ~13% of the working
set), and the dominance loop then requests the same pair twice.

**The fix that the data did support** — skip candidates the search already returned, using the hit
set the search now publishes (O(1) membership):

| n=10,000 · dims=64 · R=32 · L_build=64 · 2 passes | prune | build | recall@10 |
|---|---|---|---|
| before | 0.865 s | 2,975 ms | 98.8% |
| **after** | **0.740 s** (−14.4%) | **2,894 ms** (−2.7%) | **98.8%** |

(median of repeated runs; the build's first run in a process is ~18% slower from cold-start JIT and
was excluded.)

**The build's bottleneck has moved.** Phase instrumentation after the §3 restructuring:

| Phase | n=2,000 | n=10,000 |
|---|---|---|
| Greedy search (sequential) | **61%** | **65%** |
| Robust prune (phase A) | 33% | 29% |
| Back-edge apply (parallel) | 2% | 3% |
| Carrying current edges into the candidate set | 1% | ≤1% |

So the prune is no longer where the build's time goes — the *searches* are, and they must stay
sequential to see an evolving graph (§3). That reorders the remaining work:

## 5. The search phase: two changes, and what they revealed

The search phase (61–65% of build time, §4) does ~2,000–3,000 distance computations per node per
pass. Two changes were made and measured at n=10,000 / n=40,000, dims=64, R=32, L_build=64, 2 passes:

**1. Visited marking: `HashSet<int>` → stamped `int[]`.** A beam search touches its visited set once
per neighbour examined, and an array read is several times cheaper than hashing plus a bucket probe.
The stamp is what makes a reused array safe: a slot counts as visited only if it carries *this*
search's id, so stale marks can never match. Semantics are identical by construction, and recall
confirms it.

| | n=10,000 | n=40,000 | recall@10 |
|---|---|---|---|
| before | 2,976 ms | 17,727 ms | 98.8% / 94.5% |
| **after** | **2,720–2,751 ms** | **16,412–17,035 ms** | **98.8% / 94.5%** |

**~6–8% off the build, zero recall cost.** (Spread is ±5–8% run to run on this machine, so these are
ranges over repeated probe runs, cold first run excluded.)

**2. Cosine: hoist the query's squared norm out of the traversal.** Cosine computes `dot`, `‖a‖²`
and `‖b‖²`, but a search evaluates thousands of candidates against ONE query, so `‖a‖²` is constant
across the loop — a third of the reduction work, recomputed per candidate. Its own microbenchmark:

| dims | `CosineDistance` (before) | with hoisted query norm | dot only (floor) |
|---|---|---|---|
| 64 | 20.4 ns | **17.0 ns** | 11.6 ns |
| 128 | 22.1 ns | 17.4 ns | 15.0 ns |
| 256 | 37.6 ns | 30.7 ns | 30.3 ns |

`DistanceMetrics.CosineDistanceWithQuerySquaredNorm` + `SquaredNorm` implement this. The accumulation
order is unchanged, so the distance is **bit-identical** — guarded by
`tests/SharpCoreDB.VectorSearch.Tests/CosineNormHoistingTests.cs` across every SIMD tier and the
scalar tail (21 cases).

**In the build it is neutral (within noise), and that is the finding:** at n=40,000 the vector buffer
is ~10 MB and every distance call streams from outside L2, so a 17% arithmetic saving buys nothing.
**The search phase is memory-bound, not compute-bound.**

### What that leaves

1. **`L_build`** — the distance count is linear in it, so this is the direct dial. It is a recall
   trade, already quantified in §1.2.
2. **Block-parallel search phase** — the only lever that scales with cores for memory-bound work.
   The searches must see an evolving graph for recall (§3 measured −4 points for a fully frozen
   pass), but a *block-sequential, in-block-parallel* phase keeps the graph within a block and
   updates it between blocks, so the recall cost should be a fraction of that. It needs a
   deterministic read snapshot per block (double-buffered adjacency) and a recall measurement — a
   deliberate trade, not a free speedup.
3. **Push to 1M vectors** and find where the graph's memory (~`R` ints/vector) and the 184 B/query
   result array stop being comfortable.
4. Only then consider blocked/on-disk adjacency (the munarium datastore's "selective disk access"
   positioning) for corpora that do not fit in memory.

**Done:** per-query traversal allocations (§1.1), the 100K re-measurement (§1.2), the build
restructuring (§3), candidate dedup (§4) and the two search-phase changes above.

## 6. Reproducing

The numbers came from a temporary probe test that built a `FlatIndex` and a `DiskAnnIndex` over the
same vectors, then timed the query loops with `Stopwatch` and read
`GC.GetAllocatedBytesForCurrentThread()` around the loop for the allocation figures. The probe has
been removed; recreate it the same way if you need to re-measure. Recall may be taken either from
`DiskAnnIndex.MeasureRecallAgainstExact(flat, k, queries)` or, when varying the beam, by comparing
`Search(query, k, searchListSize)` against `FlatIndex.Search` directly — that is what
`tests/SharpCoreDB.VectorSearch.Tests/DiskAnnTuningTests.cs` does for the regression guards.

The SQL-level measurement of §7 does have a permanent entry point and does not need recreating:
`tests/SharpCoreDB.VectorSearch.Tests/VectorQueryRowFetchMeasurement.cs` (runs only with
`SCDB_VECTOR_ROW_FETCH_MEASURE=1`).

## 7. A top-10 vector query reads ten rows, not the table (issue #962, spec 016 E3, SC-003)

**Measured:** 2026-12-28, one dev machine (12 logical cores, .NET 11.0.1, Release build), three consecutive runs.

The optimizer answered `ORDER BY vec_distance_*(col, q) LIMIT k` by materialising the whole table
(`table.Select(...)`, one dictionary per row) and picking the k hits out of that list, so a top-10 query over
100 000 rows copied 100 000 rows. Since #962 the build records each index id's **row key** and the query resolves the
k hits with k `FindByPrimaryKey` point lookups — and declines (the caller scans) rather than answering with fewer or
position-guessed rows when an id does not resolve.

**Harness (cited):** `tests/SharpCoreDB.VectorSearch.Tests/VectorQueryRowFetchMeasurement.cs`, the repository's own
measurement entry point for this acceptance:

```powershell
$env:SCDB_VECTOR_ROW_FETCH_MEASURE = '1'          # optional: _ROWS=<n> for a smoke run, _OUT=<file> for the report
tests\SharpCoreDB.VectorSearch.Tests\bin\Release\net11.0\SharpCoreDB.VectorSearch.Tests.exe `
  -filterVSTest 'FullyQualifiedName~VectorQueryRowFetchMeasurement'
```

It seeds two **100 000-row** tables — one encrypted (the default) and one `NoEncryptMode=true`, both directory
(multi-file) layout, every other setting at its product default except `EnableQueryCache=false` (a cached answer
would time a dictionary lookup, not a query) — builds a FLAT index over each and counts with a `CountingTable`
`ITable` decorator (the same two counters `FakeVectorTable` keeps in `VectorQueryRowFetchTests`, `TableReads` and
`KeyLookups`, counted in rows) and a `CountingVectorOptimizer` decorator (the one
`tests/SharpCoreDB.Tests/Vector/VectorIndexPersistenceTests.cs` uses, which proves the SQL query was answered by the
index and not by a scan). Corpus: 100 000 rows · 128 dims · uniform random · k=10 · cosine · 20 warm-up + 200
measured queries per loop, a different query vector each iteration.

### 7.1 Rows materialised per query — counted

| Arm | Rows materialised per query | Whole-table reads per query | Point lookups per query |
|---|---|---|---|
| encrypted (default) | **10** (10 from point lookups, 0 from whole-table reads) | **0** | 10 |
| `NoEncryptMode=true` | **10** (10 from point lookups, 0 from whole-table reads) | **0** | 10 |

The count holds over the timed loop as well as over a single query (200 × 10 = 2 000 rows, no whole-table read), so
the figure is the measured one and not a sample. The same query materialised 100 000 rows before #962: one
`table.Select()` of this table measures 267.7 / 195.7 ms on its own (§7.2).

### 7.2 Throughput, both encryption arms side by side

Median of 3 runs, range in brackets:

| Arm | Optimizer median ms | Optimizer qps | Index search only ms | Index search only qps | SQL median ms | SQL qps |
|---|---|---|---|---|---|---|
| encrypted (default) | 4.95 (4.60–5.05) | 196 (191–209) | 4.42 (4.32–4.72) | 224 (207–224) | 6.37 (6.31–6.45) | 156 (153–156) |
| `NoEncryptMode=true` | 4.58 (4.47–5.80) | 215 (165–218) | 4.30 (4.28–5.11) | 227 (191–228) | 5.77 (5.65–6.29) | 169 (154–174) |

- **Optimizer** is `VectorQueryOptimizer.ExecuteOptimized` (index search + the 10 point lookups + the row copies and
  the injected `distance` column), timed over the counting table so the rows of §7.1 are counted on exactly the
  queries that were timed. **SQL** is
  `SELECT id, body, vec_distance_cosine(embedding, '…') AS distance FROM docs ORDER BY distance LIMIT 10` through
  `ExecuteQuery`, which adds the parse and the projection; per arm all 200 queries were answered by the optimizer and
  **0 were declined**, so none of the timed queries fell back to the scan.
- **Index search only** is `index.Search(query, 10)` with no row fetch behind it. It is 4.42 of the 4.95 ms on the
  encrypted arm: at 128 dims the exact FLAT scan of 100 000 vectors is what dominates, and the 10-row fetch is the
  remaining ~0.5 ms (0.3 ms in `NoEncryptMode=true`).
- The arms differ by ~8% on the optimizer query, and the run-to-run spread on this machine (±10–25% of the median) is
  of the same order — so the finding is "both arms read 10 rows and both answer in ~5 ms", not a measured per-query
  encryption tax. Where encryption *does* cost is the read #962 removed: one whole-table `Select()` of the same
  100 000 rows is **267.7 ms** encrypted (247.1–272.2) against **195.7 ms** in `NoEncryptMode=true` (158.6–222.7) —
  1.37×.
- Against that read, the whole SQL query now answers in 6.37 ms encrypted (267.7 / 6.37 ≈ 42×) and 5.77 ms in
  `NoEncryptMode=true` (195.7 / 5.77 ≈ 34×). That ratio is derived from the two measured columns — the whole-table
  read alone against the whole query — not from a measured pre-#962 query.
- Seeding and the index build (informational, median of 3): insert 100 000 rows 1 730 ms encrypted / 909 ms
  `NoEncryptMode=true`; `CREATE VECTOR INDEX … USING FLAT` 658 ms / 338 ms.

### 7.3 What this measurement does and does not say

- **It is an exact-index measurement, on purpose.** FLAT is deterministic and answers what the scan answers, so the
  rows-materialised figure and the arm comparison are about the row fetch and nothing else. The k point lookups are
  index-independent (HNSW and DISKANN resolve their hits through the same row-key map), but with a graph index the
  search phase is cheaper and the row fetch is a correspondingly larger share of the query.
- One layout only: directory (multi-file). A keyless single-file table resolves through its hidden `_rowid` instead
  of a declared key — that path is pinned by `VectorQueryRowFetchTests`, not timed here.
- Not measured: recall (FLAT is exact), concurrent queries, HNSW/DISKANN at 100 000 rows through SQL, and a
  before/after of one query in one process — "before" is the measured whole-table read, not a measured query.
- The two arms run in one process, encrypted first; each loop's 20 warm-up queries absorb the JIT difference, and the
  three repeated runs above are the check on it.
- `EnableQueryCache` is off for both arms: with it on (the product default) a repeated identical query is answered
  from the cache and measures nothing.

## 8. Scalar-quantized traversal (issue #966, spec 016 §3 G9 / FR-016, plan §E8 step 1, task T044)

**Status: measured at 2 000 vectors (spike, T044) and at 1 000 000 vectors (T045, issue #1080, below); the decision
(T046) is recorded at the end of this section.** Nothing on-disk is built, and no documentation claims an SSD/mmap
engine.

**What was wired.** `DiskAnnConfig.Quantization = none|sq8` and `DiskAnnConfig.RescoreDepth`: with `sq8` the graph
calibrates the existing `ScalarQuantizer` over its vectors, keeps one byte per dimension beside the float32 store and
traverses the codes (asymmetric: exact query, quantized target), then re-measures its best `rescore_depth` candidates
against the float32 vectors before the answer is cut to k. Default is `none` and the manifest carries neither field,
so every artifact built before #966 keeps its id; `sq8` records `quantization = "sq8"` and the depth in the physical
plan, so two quantized builds are two artifacts.

**Measured (2026-12-28, one dev machine, Release build, `tests/SharpCoreDB.VectorSearch.Tests/DiskAnnQuantizationTests.cs`,
corpus `n = 2 000`, `dims = 16`, `R = 32`, `L_build = 64`, 2 passes, 40 queries, k = 10):**

| arm | recall@10 at `L_search = 64` |
|---|---|
| `quantization = none` (exact traversal) | 100.0 % |
| `sq8`, `rescore_depth = 64` | 100.0 % |
| `sq8`, `rescore_depth = 0` (no re-score) | 99.5 % |

- Worst absolute deviation of a reported distance from the exact cosine distance: **0** with a re-score depth of 10
  (the exact value), **0.0071** with none. The re-score is what makes the depth a real knob.
- Traversal footprint: the codes are **1 byte per dimension** (32 000 B for this corpus) against **4 bytes**
  (128 000 B) for the float32 vectors — 4× smaller, plus 196 B of calibration.
- **The in-memory total does not shrink.** The float32 vectors stay for the re-score, the prune and the medoid, so the
  quantized index holds both: `EstimatedMemoryBytes` 396 492 B against 365 028 B for the unquantized one. The 4×
  becomes a total saving only when the full-precision store stops living in RAM — which is exactly the step T045's
  1M-vector number decides.
- At 1 536 dimensions the same arithmetic is 1 536 B/vector of codes against 6 144 B/vector of floats: ~1.5 GB against
  ~6.1 GB for 1M vectors. **That is arithmetic, not a measurement** — T045 is what has to confirm it.

**Measured at 1 000 000 vectors (T045, issue #1080, 2026-12-28; `tests/SharpCoreDB.VectorSearch.Tests/DiskAnnScaleMeasurement.cs`,
run with `SCDB_DISKANN_MEASURE=1 SCDB_DISKANN_MEASURE_ROWS=1000000 SCDB_DISKANN_MEASURE_QUERIES=50`):**

- Machine: POSSETHSOFTWARE · 12 logical cores · .NET 11.0.1 · 32 479 MB available to the process (one dev machine,
  Release build).
- Corpus: 1 000 000 rows · 128 dims · uniform random · k = 10 · cosine · DISKANN `R = 32`, `L_build = 64`,
  `L_search = 128`, 2 passes · 20 warm-up + 50 measured queries per loop.
- Query cache off (`EnableQueryCache=false`); directory (multi-file) layout; every other setting at its product default.
- Run time: 4 723 s (78.7 min) for the four arms, ~72 min of it the four lazy graph builds.

| arm | traversal | EstimatedMemoryBytes | bytes/vector | float32 store | sq8 codes | calibration | GC heap MB | working set MB | peak WS MB | WS delta MB | insert ms | index read+publish ms | graph build ms |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| encrypted (default) | none | 645,935,700 | 646 | 512,000,000 | 0 | 0 | 1788.1 | 3071.4 | 3295.8 | 2205.8 | 14157 | 5018 | 768095 |
| encrypted (default) | sq8 (rescore 64) | 773,883,892 | 774 | 512,000,000 | 128,000,000 | 1,540 | 1918.7 | 3433.7 | 3619.9 | 2568.1 | 14157 | 2705 | 1518665 |
| NoEncryptMode=true | none | 645,935,700 | 646 | 512,000,000 | 0 | 0 | 1788.1 | 3153.6 | 3619.9 | 2137.3 | 8870 | 2352 | 727131 |
| NoEncryptMode=true | sq8 (rescore 64) | 773,883,892 | 774 | 512,000,000 | 128,000,000 | 1,540 | 1918.6 | 3702.5 | 3906.3 | 2686.3 | 8870 | 1680 | 1663199 |

| arm | traversal | index-only median ms | index-only qps | optimizer median ms | optimizer qps | unresolved answers | short answers |
|---|---|---|---|---|---|---|---|
| encrypted (default) | none | 0.685 | 1444 | 0.867 | 1135 | 0 | 0 |
| encrypted (default) | sq8 | 1.493 | 665 | 1.556 | 635 | 0 | 0 |
| NoEncryptMode=true | none | 0.594 | 1652 | 0.687 | 1450 | 0 | 0 |
| NoEncryptMode=true | sq8 | 1.188 | 830 | 1.259 | 784 | 0 | 0 |

Reading the numbers:

- **Memory scales linearly and stays in RAM.** 1M × 128 dims is **646 B/vector** unquantized (`EstimatedMemoryBytes`
  645,935,700 = the 512 MB float32 store plus ids, adjacency and the 256 B header; 3.07–3.15 GB working set) and
  **774 B/vector** with `sq8` (the same 512 MB of floats plus 128 MB of codes and 1.5 KB of calibration; 3.43–3.70 GB
  working set, peak 3.9 GB). The index's own estimate is identical in the encrypted and the plaintext arm — the
  encryption layer does not change what the graph holds.
- **Build time is the cost, not memory.** The Vamana graph is built lazily in the first `Search` and is single-threaded:
  **727–768 s (12–13 min)** for `none` and **1 519–1 663 s (25–28 min)** for `sq8` over 1M vectors. The quantized build
  roughly doubles because every insert re-measures its `rescore_depth` candidates against the float32 vectors.
  Seeding 1M rows is 8.9 s plaintext / 14.2 s encrypted; index read+publish 2.4 s vs 5.0 s (the encrypted arm decrypts
  every row).
- **Query throughput.** Single-query medians at `L_search = 128`: **0.59–0.69 ms index-only (1 444–1 652 qps)** and
  0.69–0.87 ms through the optimizer (the k row lookups included, 1 135–1 450 qps). `sq8` is slower in wall time
  (1.19–1.49 ms, 665–830 qps) because of the re-score against the float32 vectors: its win is footprint, not speed.
- **Encryption only costs at the row layer.** `NoEncryptMode=true` is faster where rows are touched (seeding,
  read+publish) and the in-memory index and the query loop are the same as the encrypted arm within noise.

**Not measured here:** a 1 536-dimension corpus at 1M rows (this run is 128 dims — at 1 536 dims the arithmetic above
is ~6.1 GB of floats / ~1.5 GB of sq8 codes, still arithmetic, not a measurement); recall@10 at 1M vectors (the scale
run measures memory, build time and qps; recall is pinned at 2 000 vectors above); SQL/DDL exposure of the two knobs (no
`USING DISKANN ( quantization = sq8 )` key yet); the v1 graph component cannot carry a quantized graph (`ToGraphBytes`
refuses it, so a quantized index is rebuilt on reopen rather than restored).

### Decision (T046, spec 016 plan §E8 step 2)

**Recorded 2026-12-28 in issue #966 on the spike's numbers; confirmed the same day on the T045 1M-vector run (issue
#1080); the owner can reverse it.**

- **The shipped engine stays the in-memory Vamana graph.** No SSD-resident (mmap + PQ) engine is built on this
  evidence: the 1M-vector measurement does **not** show the memory wall — 1M × 128 dims is 646 MB estimated (774 MB
  with `sq8`) and a 3.1–3.7 GB working set, and queries answer in 0.6–1.5 ms (665–1 652 qps index-only), so nothing
  measured so far no longer fits in RAM with `R = 32` (see §1's 100 000-vector points and the 1M table above). An
  on-disk engine is a project of its own, not a knob, and this measurement is what would have to justify it.
- **`quantization = sq8` with `rescore_depth` ships as an opt-in traversal knob, default `none`.** At 2 000 vectors it
  holds recall@10 at 100 % with `rescore_depth = k` (99.5 % with no re-score) and the traversal codes are 4× smaller
  than the float32 store, at the price of both stores being resident (see the measurement above). At 1M vectors the
  same trade shows plainly: 774 B/vector against 646 (128 MB of codes beside the 512 MB float32 store), the graph build
  doubles (25–28 min against 12–13 min) and the query loop is ~2× slower (665–830 qps against 1 444–1 652) — a
  footprint knob, not a speed knob. The manifest records the two fields, so a quantized index is its own artifact and
  every pre-#966 artifact keeps its id.
- **What would reopen the decision:** a corpus at the plan's 1 536-dimension shape (1M × 1 536 dims ≈ 6.1 GB of raw
  floats, ~1.5 GB of sq8 codes — arithmetic, not measured; the 1M run is 128 dims) or any measured working set that no
  longer fits the host. If that shows the memory wall, the on-disk engine is written up in its own spec, with the sq8
  work of this section as its starting point.<br>The docs keep saying what the engine is - "in-memory Vamana graph" -
  and they now have the 1M-vector number behind that sentence.
