# Improving SharpCoreDB vs SQLite — ARM64 research and prioritised plan

> **Historical baseline:** this research measured the pre-epic baseline (`c8b8bcf0`). The epic's T013–T035
> changes and the T025 cache-invalidation follow-up are recorded in
> [`../manual/performance.md`](../manual/performance.md) §7.1 and §7.11–§7.14; the baseline gaps below are kept
> as the research record, not the current performance status.

**Date:** 2026-12-30 · **Version under test:** SharpCoreDB 2.3.22 (`c8b8bcf0`) · **Engine:** AppendOnly
**Machine:** ASUS Zenbook A16 UX3607OA — Snapdragon X2 Elite Extreme X2E94100 (Qualcomm Oryon), 18 cores /
18 threads up to 4.8 GHz, 47.6 GB RAM, Windows 11 Home build 10.0.28000 (ARM64), .NET 11.0.1 / SDK 11.0.101,
Release / JIT.

This report answers one question: **where does SharpCoreDB still lose to SQLite on CRUD performance, why, and
which changes should be made first?** It is research plus a measured prototype; no engine code from the
prototype is committed. All raw benchmark archives are under
`tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/` (see
`docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md` for the benchmark publication).

> **Measurement protocol (T004, 2026-12-30):** the authoritative quiet-gate, paired-rep, sign-test, archive-naming
> and run-note runbook is [`MEASUREMENT_PROTOCOL.md`](MEASUREMENT_PROTOCOL.md). This report's measured numbers are
> unchanged and provisional wherever that runbook's quiet gate was NOISY.

## 1. Executive verdict

1. **The remaining real gap is READ through the SQL/Dictionary path, not the engine storage layer.** On the fair-PK
   product-default arm (`--pk-default`, 8 paired reps on ARM64) INSERT is 1.07x (range 0.96–1.19), READ 0.90x
   (0.44–1.14), UPDATE 1.35x (0.84–1.76) and DELETE 1.97x (1.36–2.77) against same-run SQLite. READ is the only
   cell consistently on the wrong side of parity across runs and arms (tuned plaintext fair-PK `--pk` measured
   0.77x; `--readtest` measured SQL 374K vs Direct 795K ops/s, a 2.12x SQL-route penalty).
2. **A deterministic, measured per-read overhead was found and prototyped:** every indexed PK point read through
   `TrySelectIndexedPointLookup` calls `RecordPrimaryKeySeek`, which rebuilds the catalogue PK index-name list
   (and `IndexCatalog.DescribeWithKey`) on **every read**. Measured cost: **504 B and ~0.60 µs per read**.
   Caching the name list on the table (invalidated with the existing index-usage map) removes it. A temporary
   prototype (reverted) cut SQL point-read allocation from **1,872 → 1,368 B/op** and the table-level lookup from
   **1,446 → 942 B/op**.
3. **The SQL wrapper adds another ~288 B and ~1 µs per cached point read over the table lookup:** cached
   `UseConnection` runs seven case-insensitive `Contains` checks per call (~0.22 µs measured), `TryExecuteSimpleSelect`
   allocates a LINQ closure (`table.Columns.Any(...)`) and a second list, and `NormalizeTemporalRows` scans every
   row via `row.Values.Any(...)`. A second prototype cut (plan-cached connection-scope flag, manual column loop,
   `foreach` temporal scan) brought SQL point-read allocation to **1,240 B/op** (Direct API: 854 B/op) — 34% below
   baseline, with timing directionally 10–27% faster in a noisy probe.
4. **INSERT is at parity** (1.07x, range straddling 1.00x) and its profile is dominated by validation (12.4%
   validate-only), encoding (20.2%), and index maintenance (15.7%, of which hash-index maintenance is 8.3% and
   16.1 MB per 100k rows). The PK test table maintains **two** hash indexes (`id` and `name`) as well as the PK
   B-tree; `id` is a redundant hash index on the PK column for the B-tree-served point path. Validation and
   per-row `byte[]` serialization account for most of the 453 B/row (plaintext) / 621 B/row (at-rest) allocation.
5. **UPDATE/DELETE are ahead on the median but bimodal on this box** (fair-PK default UPDATE range 0.84–1.76; one
   at-rest update rep ran 874K while two ran 375K/347K). That is a slot for allocation/GC and lock-tail cuts, not
   a reason to chase the no-PK ladder. The SQL literal batch pays parse/classification per statement; the
   prepared and SQL-free batch APIs are far faster (prepared vs raw 7.36x in the ARM `--pk-prepared` diagnostic;
   10–13x on the quiet Dell box) and are the fair engine/ORM comparison.
6. **No-PK ladder comparisons are not an engine-to-engine target.** SQLite uses `INTEGER PRIMARY KEY` rowid there
   while SharpCoreDB's ladder arms have no PK. The ladder remains useful for catching SQL-layer regressions
   (SQL vs Direct gap: INSERT 292K vs 481K, READ 205K vs 358K on the settled run), not for a parity claim.
7. **Measurement hygiene is itself a required work item.** This box is not quiet (Balanced power plan, WSearch /
   SysMain / DiagTrack, no effective Defender exclusion, non-elevated shell). Identical binaries moved by 1.6–1.8x
   between runs (e.g. SQLite INSERT 517K → 820K with the same benchmark binary; ladder SQL INSERT 166,693 →
   291,586 across two runs of the same v2.3.22 build). Do not claim any cell from a single 3-rep run; use the
   quiet-box gate, interleaved paired A/B, 16–24 pooled reps and the sign test already defined in
   `docs/performance/CRUD_PARITY_PLAN.md` / `SQL_UPDATE_PARITY_DEEP_DIVE.md` §0.2.

## 2. Current measurements (for context)

### 2.1 Fair-PK product default posture (`--pk-default`, 8 paired reps, ARM64)

`pk_default_20261230_051910.json`:

| Operation | SharpCoreDB 2.3.22 ops/s | SQLite same run | Paired ratio (range) | Verdict |
|---|---:|---:|---:|---|
| INSERT | 536,825 | 516,815 | 1.07x (0.96–1.19) | parity / slight lead, range straddles |
| READ | 378,389 | 419,180 | 0.90x (0.44–1.14) | weakest cell, straddles; one 207K slow rep |
| UPDATE | 1,277,857 | 975,847 | 1.35x (0.84–1.76) | lead on median, slow-mode reps |
| DELETE | 2,396,989 | 1,221,045 | 1.97x (1.36–2.77) | clean lead |

Companion SQL-free batch arm (`pk_default_batch_20261230_052715.json`): batch/SQLite 0.98x / 0.99x / 1.45x / 1.66x;
SQL arm 1.01x / 1.02x / 1.52x / 1.98x. Same-machine v2.1.0 tag (`comparative_v210_arm64_20261230_053316.json`,
`pk_default_v210_arm64_20261230_053408.json`) measured fair-PK default **1.01x / 0.73x / 0.46x / 0.52x** — the v2.3
line clearly improved UPDATE/DELETE on identical hardware.

### 2.2 Fair-PK tuned layout A/B (`--pk`, median of 3, ARM64)

`pk_comparative_20261230_051821.json`:

| Arm | INSERT | READ | UPDATE | DELETE |
|---|---:|---:|---:|---:|
| Legacy variable-length plaintext | 617,066 | 290,512 | 893,271 | 663,420 |
| Fixed-width plaintext | 639,119 | 309,422 | 1,749,291 | 4,561,211 |
| Fixed-width at-rest default | 518,438 | 327,329 | 374,750 | 2,501,313 |
| SQLite same run | 496,905 | 404,157 | 1,008,898 | 1,231,254 |

The at-rest UPDATE medians are not trustworthy as a tax: per-rep values are **873,911 / 374,750 / 346,572** —
fast/slow modes, not a uniform 4.67x encryption tax. READ is the consistent loser (0.72–0.81x).

### 2.3 Machine-noise evidence (why every claim needs paired reps)

- Identical v2.3.22 ladder binary: run 1 SQL INSERT 166,693 → run 2 291,586; Direct 292,921 → 481,425;
  StructRow 304,748 → 510,933.
- A `--pk-default` run with `SHARPCOREDB_PK_DEFAULT_VARIANT=tuned` (3 reps) saw **SQLite itself** jump to
  820K / 659K / 1.6M / 2.08M from 517K / 419K / 976K / 1.22M in the earlier run of the same binary — a 1.6x
  machine-state swing across all engines.
- `scripts/quiet-machine.ps1 -BenchTempDir D:\scdb-bench-tmp` verdict: **NOISY** — power plan `Gebalanceerd`,
  WSearch/SysMain/DiagTrack running, Defender exclusion ineffective (1.03x probe), build servers alive; shell not
  elevated.
- `--pk-profile` diagnostics inflate per-statement stages: `--update-parse-cost` measures the profiler stamp at
  **73.7 ns/statement enabled** vs 5.3 ns disabled, and `GC.GetAllocatedBytesForCurrentThread()` per stage adds
  more; stage shares are useful for attribution, not for absolute speed. Parsing stamps also sum across parallel
  classifier chunks.

## 3. Gap analysis by path

### 3.1 READ (SQL point lookup) — the biggest deterministic gap

The benchmark's READ cell is `SELECT * FROM docs WHERE id = @id`, one reused parameter dictionary, 10,000 ids,
against SQLite's one prepared `SELECT * FROM docs WHERE id = @id` reading all six columns. The same shape through
`db.FindByPrimaryKey("docs", i)` is the Direct API. A temporary console probe (AssemblyName `SharpCoreDB.Tests` to
access internals; built from 2.3.22, later reverted prototype) decomposed one read on ARM64:

| Probe measurement (10k iterations) | Baseline ops/s | Baseline alloc |
|---|---:|---:|
| 1. `db.ExecuteQuery(Sql, reusedDict)` full SQL | ~190–210K | **1,872 B/op** |
| 2a. `db.GetOrAddPlan` (plan cache lookup, direct call) | ~4.3M | 24 B/op (boxing only) |
| 2b. `SqlStatementText.Normalize` | ~17M | 0 B/op |
| 2c. `SqlScalarExpression.UseConnection` scope | ~4.5M | 0 B/op (~0.22 µs/call) |
| 2d. `ParameterBinder.ThrowIfPositionalUnbound` | ~78M | 0 B/op |
| 3. `parser.ExecuteQuery(cachedPlan, dict)` | ~250–297K | **1,734 B/op** |
| 4. `db.FindByPrimaryKey("docs", i)` Direct PK | ~590K | **854 B/op** |
| 5. `Table.TrySelectIndexedPointLookup("id", i)` (SQL path table lookup) | ~426K | **1,446 B/op** |
| 6. `Table.FindByPrimaryKey(i)` Direct table lookup | ~643K | 854 B/op |
| 7. `Table.RecordPrimaryKeySeek(1)` alone | ~1.68M | **504 B/op (~0.60 µs)** |

Plan cache hits were verified: `hits=31000 misses=1 count=1`; `SimpleSelectPlan` was created (`docs where=id
param=@id selectAll=True`). So the 1 KB/query SQL overhead is not plan-cache misses or tokenization; it is
per-call bookkeeping inside the SQL path.

**Cause 1 — `RecordPrimaryKeySeek` rebuilds the PK index-name list on every read.**
`src/SharpCoreDB/DataStructures/Table.IndexUsage.cs:68-85` calls `ResolveCatalogueIndexNames(includePrimaryKey:
true)`; for the PK branch, that ignores the cached `catalogueIndexNamesByLeadingColumn` map and calls
`PrimaryKeyIndexNames(this)` (line 192), which allocates `new List<string>(1)`, calls
`IndexCatalog.DescribeWithKey(table)` (enumerating/creating catalogue rows), and returns a new array. This is
charged on every point read that goes through `TrySelectIndexedPointLookup` (`Table.CRUD.cs:6475`) — i.e. every
`SELECT … WHERE pk = @p` fast path. The existing `catalogueIndexNamesByLeadingColumn` cache already shows the
intended design; the PK names simply were never cached. Invalidation belongs in `InvalidateIndexUsageMap()`
(line 95), which is already what index-definition changes call.

**Cause 2 — SQL wrapper checks and allocations.** Inside `ExecuteQueryPlan` (`SqlParser.Core.cs:496`),
`SqlScalarExpression.UseConnection(this, plan.Sql)` (`SqlScalarExpression.cs:109`) runs seven case-insensitive
`Contains` scans for `CHANGES`, `LAST_INSERT_ROWID`, `LASTVAL`, `VALUE FOR`, `NEXTVAL`, `CURRVAL`, `SETVAL` on
every call. `TryExecuteSimpleSelect` (`SqlParser.Core.cs:555`) validates the plan by scanning `table.Columns` with
LINQ closures (lines 587 and 618 — a capturing lambda/delegate allocation per call), allocates `results = []`,
and then `NormalizeTemporalRows` (line 456) tests every returned row with `row.Values.Any(value => value is
DateTime or DateTimeOffset)` — a `ValueCollection` object and interface enumerator per row. `Database.ExecuteQuery`
itself is already a single dictionary plan-cache hit plus a few checks (measured ~0.2 µs).

**Measured prototype (temporary edits, reverted; not committed):**

1. Cache `primaryKeyIndexNames` on the table, cleared in `InvalidateIndexUsageMap`.
2. Cache `RequiresConnectionScope` on `CachedQueryPlan`; manual `ColumnExists` loop instead of LINQ closure;
   `foreach` over the row dictionary in `HasTemporalValue` instead of `Values.Any`.

| Probe | Baseline | +PK-name cache | +SQL wrapper cuts |
|---|---:|---:|---:|
| `db.ExecuteQuery` alloc | 1,872 B/op | **1,368 B/op** | **1,240 B/op** |
| `parser.ExecuteQuery(plan)` alloc | 1,734 B/op | 1,230 B/op | **1,102 B/op** |
| `TrySelectIndexedPointLookup` alloc | 1,446 B/op | **942 B/op** | 942 B/op |
| `RecordPrimaryKeySeek` alloc | 504 B/op | **0 B/op** | 0 B/op |
| `TrySelect` time (noisy) | 23.5 ms | 17.3 ms | 17.3–18.9 ms |
| `parser.ExecuteQuery` time (noisy) | 33–40 ms | 29.2 ms | **26.5 ms** |
| `db.ExecuteQuery` time (noisy) | 50–52 ms | 46.6 ms | **45.0 ms** |

Allocation numbers are deterministic per call; times drifted with machine state (the same probe's Direct
`FindByPrimaryKey` moved 15.5–25.5 ms). **The hard result is that 632 B/op (34%) of a cached SQL point read is
pure avoidable overhead**; the remaining SQL vs Direct gap (~386 B/op after prototype) is the remaining
`TryExecuteSimpleSelect` validation/result-list overhead and can be cut by caching a validated simple-plan state
per table schema.

Further READ levers, in order:

- **Cache simple-plan validation** on `CachedQueryPlan`/table schema (skip `Columns.Contains`, `ColumnExists`,
  doubled-quote/hidden-column checks once the plan is validated; invalidate on schema change). Expected to remove
  most of the remaining ~0.5–0.8 µs per call.
- **Avoid the duplicate `results = []`** in `TryExecuteSimpleSelect` when `TrySelectIndexedPointLookup` returns
  the list; one list allocation per read (plus its empty array) is wasted.
- **Numeric PK key conversion:** `TrySelectIndexedPointLookup` and `FindByPrimaryKey` both call
  `value.ToString()` per read (B-tree keys are strings). A span/numeric B-tree search for `int/long` PKs would
  remove a string allocation and formatting per read; medium effort, measure with `--pk-default` and random-key
  probe.
- **Row materialization floor:** `ExecuteQuery` returns a fresh `Dictionary<string,object>` per row plus decoded
  strings/boxes (~854 B/op, unavoidable for this API). `ExecuteQueryStruct` is the zero-allocation tier for
  consumers; the READ benchmark stays on `ExecuteQuery` for SQLite parity. Advertising/using `StructRow` in hot
  application paths is a product-level lever, not a benchmark change.

### 3.2 INSERT — parity, with allocation headroom

The ARM `--pk-profile-insert` run (fixed-width plaintext, 100k rows, 10 batches, profiled pass 529K ops/s)
reported the following stage shares (note nested stages: `validate` contains `validate-only` and `encode`):

| Stage | Total ms (calls) | Share | Alloc MB | B/call |
|---|---:|---:|---:|---:|
| validate (outer) | 95.2 (10) | 33.6% | 13.7 | 1,440,409 |
| — validate-only | 35.0 (10) | 12.4% | 0.0 | 48 |
| — encode | 57.3 (10) | 20.2% | 13.7 | 1,440,329 |
| index-maint (outer) | 44.4 (10) | 15.7% | 20.8 | 2,185,066 |
| — hash-index | 23.6 (10) | 8.3% | 16.1 | 1,690,456 |
| engine-write | 16.9 (10) | 6.0% | 2.3 | 240,255 |
| row-locate | 8.5 (10) | 3.0% | 1.9 | 202,272 |

Harness `[diag]` on the same shape reported **453 B/row** engine allocation (plaintext) and **621 B/row** for the
at-rest default. Findings and candidate cuts:

1. **Redundant PK hash index.** On the benchmark PK table the `hashIndexes` dictionary contains `id` and `name`
   (verified via probe); the PK is also maintained in the B-tree `Index`. `UpdateHashIndexes`
   (`Table.CRUD.cs:1189`) iterates both hash indexes and `UpdatePrimaryKeyIndex` maintains the B-tree. For a
   fixed-width PK table the B-tree is the authoritative lookup; maintaining a hash index on the PK column adds
   maintenance and dictionary-growth allocations without serving `TrySelectIndexedPointLookup` (which uses the
   B-tree first). Either skip the auto-hash-index registration for PK columns, or make the hash index the primary
   point-read structure and stop maintaining the B-tree on hot paths — measure both on the quiet box. Candidate
   win: most of the hash-index 8.3% stage and its 16.1 MB/100k allocation.
2. **Hash-index dictionary growth.** `HashIndex._index` is a plain `Dictionary<object,long>` created without
   capacity (`HashIndex.cs:25`). `AddBatchKeys` added 10k new keys per batch and resizes repeatedly; the session-80
   comment explains why a per-call capacity hint was quadratic. A safe policy is to grow once from a measured
   estimate or use the existing unsafe equality index path (opt-in today) after an A/B. `UpdateHashIndexes` also
   allocates one `object?[rows.Length]` key slice per index per batch (80 KB × indexes) — pool or fill a single
   reusable array across indexes (reuse is safe within the loop).
3. **Validation (12.4% + part of outer validate).** `ValidateAndSerializeBatchOutsideLock`
   (`Table.CRUD.cs` around 585) loops every column per row with `TryGetValue`, `IsValidType`, `ApplyGeneratedColumns`,
   `ObserveExplicitGeneratedValues`, and a second NOT NULL loop. On a schema with no generated columns and known
   types, a precomputed validation/column plan per batch shape (ordinal list, not-null mask, coercion-free fast
   path) removes repeated dictionary lookups and method calls. `ExtractBatchPrimaryKeyStrings` already avoids
   repeated PK `ToString` (session 133); the direct `UpdatePrimaryKeyIndex(object[][] ...)` path still calls
   `rows[i][PrimaryKeyIndex]?.ToString()` per row — reuse the extracted strings there too if that path is used.
4. **Encoding (`13.7 MB`, ~137 B/row).** The fixed-width batch path allocates one exact-size `byte[]` per row
   (`SerializeRowFixedWidthHoisted` / `SerializeRowExact`). The engine then consumes the list. Encoding into one
   pooled batch buffer with offsets would remove ~116 B/row of final-array allocation and a copy, but needs an
   engine API accepting slices; treat as a medium-term structural item after the low-risk cuts. In the same
   batch, `rows.Count > 10000` is false for the benchmark's 10k batches, so serialization is sequential while the
   engine has a parallel encrypt path; do not parallelize small 10k batches blindly (session-130 measurements show
   parallel overhead can outweigh the win).
5. **Default at-rest INSERT (621 B/row)** vs plaintext 453 B/row: the extra ~168 B/row is the per-row ciphertext
   path (153 B `byte[]` / array copies). That is the price of the product default; do not disable it. Look for
   pooled/multi-row encryption framing only after PROTOTYPE A/B.

### 3.3 UPDATE / DELETE — ahead on the median, bimodal in the tail

- Fair-PK default UPDATE/DELETE ratios are ahead (1.35x / 1.97x) but UPDATE has a slow mode (range 0.84–1.76,
  one at-rest arm per-rep 874K vs 375K/347K). The per-rep collapse is the thing to fix: fewer allocations/fewer
  GC pauses/fewer lock tails lift the worst rep and shrink the range, which is the campaign's own criterion.
- The profiler (`--pk-profile`, `--pk-profile-enc`) attributes most instrumented time to `parse` on the literal
  SQL batch, but the profiler's own `Stamp`+`Add` costs 73.7 ns/statement when enabled (vs 5.3 ns disabled) and
  `GC.GetAllocatedBytesForCurrentThread()` per stage adds more; treat percentages as directional. Stage totals
  sum across the parallel classifier chunks and are not wall time. The useful signal is that the SQL literal path
  still pays per-statement scanning/classification while the prepared API (`--pk-prepared`, 3-column shape) ran
  **7.36x faster** cold (1,628,479 vs 221,310 ops/s) and `--update-parse-cost` names a 240 B dictionary per
  `updates` argument as a component.
- The contiguous fixed-width paths already do real work: `TryReadContiguousFixedWidthRecords` decrypts encrypted
  records straight into per-row buffers (`rowBuffers = new byte[count][]` plus one `new byte[layout.FixedSize]`
  per row, `Table.CRUD.cs:5625-5640`) because `BufferOrWriteOverwriteInPlace` stores the array reference; the
  plaintext/encrypted path uses a batch-wide `raw` buffer for the non-buffer-into-row path. To remove the
  per-row `byte[]` for encrypted UPDATE, change the storage buffered-overwrite contract to copy the payload into
  its own buffer (or flush eagerly), then decrypt/patch/seal one batch scratch; this is a durability-neutral but
  storage-API change — measure and canary (`FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`,
  `FixedWidthPatchTests`, `ReopenRoundTripMatrixTests`).
- DELETE still decrypts and verifies the PK slot for each record. The CRUD plan phase 3 ("tombstone from index
  position + length prefix, fall back on prefix mismatch") is the only structural way to remove that decrypt on
  encrypted DELETE; it needs a disagreement canary and reopen byte-identity test before shipping.
- The `db.Flush()` inside the timed UPDATE/DELETE window after `ExecuteBatchSQL` should be attributed on a quiet
  box (second flush after `CommitSync`/`FlushTransactionBuffer`). If redundant, remove it in the harness; if it is
  the real FullSync fsync, keep the default and publish a labelled arm — never trade `FullSync` for `Async`.
- `UpdateByPrimaryKey` (direct API) now uses `TryPatchOrSerializeRow` + `engine.TryUpdateInPlace` (the audit
  2026-12-23 item 2.1 is no longer open); `UpdateMultipleCore` and the contiguous fast paths are the places to
  look for same-size batch patches.

### 3.4 SQL layer and API shapes

- `--readtest` on ARM64: SQL point read via name hash index **374,263 ops/s** vs Direct `FindByIndex` **794,963
  ops/s** — **2.12x SQL-route overhead**. (The probe above separates this into plan-cache overhead, table lookup
  and SQL wrapper.)
- Prepared vs raw SQL: `--pk-prepared` (3-column shape, cold single pass) raw 45.2 ms / 221K ops/s vs
  `ExecuteBatchPrepared` 6.1 ms / 1.63M ops/s — **7.36x**; Dell quiet box measured 10.84x–13.19x. Direction is
  clear even if the cold raw pass overstates the absolute gap. `ExecuteBatchPrepared` still takes a
  `Dictionary<string,object?>` per row; a span/parallel-sequence overload is the natural follow-up only if
  profiling shows dictionary cost.
- No-PK ladder (run 2, ARM64): SQL vs Direct = INSERT 291,586 vs 481,425, READ 205,461 vs 358,324, UPDATE
  383,815 vs 416,701, DELETE 659,069 vs 651,813. The SQL INSERT/READ route is ~1.65–1.75x slower than the
  Direct batch path; closing that is a general application win (most users call SQL).
- ORM consumers (ADO.NET, EF Core, linq2db): prepared statement caching and the SQL-free batch APIs
  (`UpdateBatch`/`DeleteBatch`, `ExecuteBatchPrepared`, `InsertBatch(object[][], columns)`) should be profiled
  in the provider paths; the benchmark's fair comparison says the engine layer is competitive, so the wrapper
  layers are where the next real-world win lies.

### 3.5 Mixed workloads, read cache, locks

- `RecordReadCache` invalidates all cached pages of a file on every mutation (generation bump) and does a
  global `Clear()` on capacity overflow (`Services/Storage.RecordReadCache.cs:97,195,291,367`). Pure read-after-
  insert benchmarks hide this; mixed 70R/20U/10D workloads will hit it. Range-based invalidation (invalidating
  only touched pages for append/in-place writes) and per-file LRU eviction are the items from the 2026-12-23
  audit, still open.
- No EventCounters/EventSource telemetry for lock wait, cache hit/evict, plan-cache hit rate; add opt-in
  counters before tuning locks.
- For non-point queries, the audit's remaining items (per-row WHERE re-parsing in `Table.Scanning.cs`,
  `StructRow` filter materialization to dictionaries in `QueryExecutor`, per-row `NormalizeTemporalRows` key
  list, projection after decoding) are general-purpose wins and help the no-PK ladder as a side effect; they
  are lower priority than the point-read path because the benchmark's tracked shape is point lookups.

### 3.6 What is not a lever

- **No-PK ladder UPDATE/DELETE parity**: SQLite rowid vs secondary index; not like-for-like (repo doc
  `SQLITE_LITEDB_COMPARISON_2026-09-16.md`). Do not flip the fixed-width default (measured −24% on the PK-less
  shape) or remove durability/encryption to chase it.
- **LiteDB**: already 1.7–26x slower than SharpCoreDB on every ARM cell; no work needed.
- **NativeAOT**: measured 0.85–0.88x of JIT on the UPDATE cell (session 78); not a speed lever.
- **Internal shape cache**: `specs/003` refuted; do not reopen.
- **`System.Numerics.Vector<T>`**: policy forbids; use `System.Runtime.Intrinsics` only.

## 4. Prioritised improvement plan

Each phase is one or two focused sessions. Protocol for every phase: **quiet gate → baseline → one cut →
canary tests → interleaved paired A/B vs SQLite (16–24 pooled reps) → sign test</test> → full core suite +
regression canaries** (`ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`, `FixedWidthBulkUpdateTests`,
`FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`, `WritePathProfilerTests`,
`FixedWidthInlineValueTests.Reopen_KeepsInlineAndOverflowValues`, `SingleFileDirectoryParityTests`). Quote ratios
and paired ranges, never lone absolute ops/s; a range straddling 1.00x is "re-run/undecided", not a win.

| # | Phase | Lever | Expected effect | Risk / effort | Files / tests |
|---|---|---|---|---|---|
| P0 | Measurement hygiene | Quiet-box gate (power mode / WSearch / SysMain / DiagTrack / Defender exclusion / build-server shutdown, elevated shell), 16–24 pooled interleaved reps, archive per-rep, add READ allocation/diagnostic counter; record baseline | Makes every later verdict quotable; removes 1.6–1.8x run drift | 0.5–1 day; no engine change | `scripts/quiet-machine.ps1`, benchmark `Program.cs`, baselines README |
| **P1** | **READ SQL path** | 1. Cache `primaryKeyIndexNames` per table (invalidate in `InvalidateIndexUsageMap`); 2. cache `RequiresConnectionScope` on `CachedQueryPlan`; 3. replace LINQ closures/`Values.Any` in `TryExecuteSimpleSelect` / `NormalizeTemporalRows`; 4. drop duplicate `results=[]`; 5. cache validated simple-plan state per schema; 6. optional numeric PK span search | **Measured prototype: −632 B/op (−34%) on cached SQL point read (1,872→1,240 B/op); SQL table lookup alloc 1,446→942 B/op; READ ratio should move from ~0.90x to ≥1.0–1.15x on a clean box** | Low–medium; 1–2 days. Existing parity is subtle (quoted names, rowid, hidden columns, collations); keep every guard test green | `DataStructures/Table.IndexUsage.cs`, `CachedQueryPlan.cs`, `Services/SqlScalarExpression.cs`, `Services/SqlParser.Core.cs`; tests: `SimpleSelectProjectionTests`, `PkPointReadFastPathTests`, new allocation canary, `RecordReadCacheTests` |
| **P2** | **INSERT path** | 1. Stop maintaining the redundant auto hash index on the PK column (or switch PK point path to hash and justify per format); 2. pre-size/optimize hash-index growth and reuse the key slice array; 3. precomputed batch validation plan (ordinal/not-null/coercion-free); 4. evaluate pooled batch serialization slices (medium term) | Target INSERT ≥1.15x cleanly; remove up to ~8% stage + ~16 MB/100k hash-index allocation | Medium; 2–3 days; measure with `--pk-default` INSERT ratio + engine B/row; preserve unique/PK constraint semantics | `Table.CRUD.cs`, `HashIndex.cs`, `Table.Serialization.cs`; tests: `HashIndexAutoCreationGateTests`, `InsertBatchPrimaryKeyKeyReuseTests`, constraint/unique suites, allocation canary |
| **P3** | **UPDATE / DELETE tail + encryption** | 1. Storage buffered-overwrite copy policy so encrypted contiguous UPDATE can use one batch scratch (no per-row `new byte[FixedSize]`); 2. DELETE without payload decrypt (PK-slot verify fallback) with disagreement canary; 3. attribute/remove duplicate `db.Flush()` if redundant; 4. confirm at-rest tax with `SHARPCOREDB_PK_AB_ARM_A=plain` / `B=tuned` interleaved on quiet box | Shrink UPDATE worst-rep range toward ≥1.0x; lower at-rest DELETE cost; keep DELETE ≥1.5x | Medium–high (correctness); 2–4 days | `DataStructures/Table.CRUD.cs`, `Services/Storage.Append.cs`, `Services/CryptoService.cs`, `Storage/Engines/*`; tests: `FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`, `ReopenRoundTripMatrixTests`, new disagreement canary |
| **P4** | **SQL layer / ORM / mixed** | 1. Promote/profiling `ExecuteBatchPrepared`, `UpdateBatch`/`DeleteBatch`, `InsertBatch(object[][], columns)` in ADO.NET/EF/linq2db paths; 2. extend `SimpleSelectPlan` / compiled WHERE predicates on `StructRow` (audit items 1–2); 3. projection before decode; 4. `RecordReadCache` range invalidation + per-file LRU; 5. EventCounters + mixed 70R/20U/10D benchmark | Shrinks SQL-vs-Direct 1.65–2.1x gap; protects mixed-workload throughput; exposes lock/cache tails | 3–5 days; medium | `Database.Batch.cs`, `Services/SqlParser.Core.cs`, `QueryExecutor.cs`, `Table.Scanning.cs`, `RecordReadCache.cs`, `Database.Statistics.cs`; benchmark + tests |
| **P5** | **Structural (later)** | Integer PK B-tree / rowid-like key representation; batch engine insert API with spans/slices; storage-level DELETE slot reuse (roadmap v2.5); PageBased evaluation | Long-term floor: removes per-read `pk.ToString()` and batch encode copies; slot reuse helps reinsert | High; weeks; only after P1–P4 | Separate specs; full benchmark + durability matrix |

### Suggested acceptance criteria for P1 (first implementation)

1. Allocation canary asserts SQL point-read allocation ≤ ~1,100 B/op (from 1,872) and `TrySelectIndexedPointLookup`
   allocation ≤ ~1,000 B/op (from 1,446) in the same test process; `RecordPrimaryKeySeek` allocation = 0 on the
   cached path.
2. `SimpleSelectProjectionTests`, `PkPointReadFastPathTests`, `RecordReadCacheTests`, `QueryPlanCache`/plan tests,
   parity tests for quoted/doubled-quote/rowid/hidden/temporal cases, and the core suite stay green; no public
   API or on-disk format change.
3. Quiet-box `--pk-default` 16–24 pooled paired reps: READ median ≥ 0.98–1.00x and sign test on the right side;
   no regression on INSERT/UPDATE/DELETE; archive per-rep JSON.
4. Same-machine `--readtest` SQL/Direct ratio improves; report both absolute and ratio, plus the
   `GetPlanCacheStats` hit count.

## 5. Prototype evidence and what remains

**Prototype 1 (PK-index-name cache only)** — one field on `Table`, one invalidation line:
- `RecordPrimaryKeySeek(1)`: 504 B/op → **0 B/op** (0.60 µs → ~0.07 µs in the same probe).
- `TrySelectIndexedPointLookup`: 1,446 → **942 B/op**; ~426K → ~577K ops/s in that probe run.
- `parser.ExecuteQuery(plan)`: 1,734 → 1,230 B/op; `db.ExecuteQuery`: 1,872 → **1,368 B/op**.

**Prototype 2 (adds plan-cached connection-scope flag, manual column loop, `foreach` temporal scan):**
- `db.ExecuteQuery`: **1,240 B/op** (−34% vs baseline), ~200K → ~222K ops/s in the same probe (±20% noise).
- `parser.ExecuteQuery(plan)`: **1,102 B/op**; remaining ~248 B over Direct's 854 B/op is mostly
  `TryExecuteSimpleSelect` validation, the spare results list, and the `TrySelect...` wrapper list.
- All prototype source edits were reverted; repository source is unchanged. The measurements are reproducible
  with the probe method in the appendix and should be repeated on a quiet box during P1.

## 6. File references

- `src/SharpCoreDB/DataStructures/Table.IndexUsage.cs:68-85, 95, 141-192` — `RecordPrimaryKeySeek`,
  `ResolveCatalogueIndexNames`, `PrimaryKeyIndexNames`, `InvalidateIndexUsageMap`.
- `src/SharpCoreDB/DataStructures/Table.CRUD.cs:6315` (`FindByPrimaryKey`), `:6420` (`FindByIndex`), `:6475`
  (`TrySelectIndexedPointLookup`), `:1189` (`UpdateHashIndexes`), `:948`/`:1038`
  (`InsertBatchCriticalSection`), `:5565` (`TryReadContiguousFixedWidthRecords`), `:6766`
  (`UpdateByPrimaryKey`).
- `src/SharpCoreDB/DataStructures/HashIndex.cs:25, 235, 546` — `_index`, `AddLocked`, `AddBatchKeys`.
- `src/SharpCoreDB/Services/SqlParser.Core.cs:456` (`NormalizeTemporalRows`), `:496` (`ExecuteQueryPlan`),
  `:555` (`TryExecuteSimpleSelect`), `:587`, `:618` (`Columns.Any` LINQ closures), `:650`
  (`TrySelectIndexedPointLookup` call).
- `src/SharpCoreDB/Services/SqlScalarExpression.cs:109` — `UseConnection` seven `Contains` checks.
- `src/SharpCoreDB/DataStructures/CachedQueryPlan.cs` — cached plan shape; site for validated-plan/scope flags.
- `src/SharpCoreDB/Database/Caching/Database.PlanCaching.cs:143,192` — `GetCacheKey`, `GetOrAddPlan`.
- `src/SharpCoreDB/Services/Storage.RecordReadCache.cs:97,195,291,367` — generation invalidation, cache read,
  page load.
- `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/Program.cs` — `--pk-default`, `--pk`, `--pk-default-batch`,
  `--pk-prepared`, `--readtest`, `--pk-profile*`, `--update-parse-cost`; results under
  `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/`.
- `docs/performance/PERFORMANCE_AUDIT_2026-12-23.md` — remaining audit items (WHERE reparse, StructRow filter
  dictionaries, projection order, read-cache invalidation, PageEncryption allocations, EventCounters).
- `docs/performance/CRUD_PARITY_PLAN.md`, `docs/performance/SQL_UPDATE_PARITY_DEEP_DIVE.md` — protocol, rails,
  earlier levers and archives; `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md` — ARM64 publication.

## 7. Appendix — reproduction notes

Benchmark commands (Release, ARM64, data dir on D:):

```powershell
dotnet build tests\benchmarks\SharpCoreDB.Benchmarks.Comparative\SharpCoreDB.Benchmarks.Comparative.csproj -c Release -f net11.0 --configfile NuGet.Config /p:UseSharpCoreDBPackage=false
$env:SHARPCOREDB_BENCH_TEMP = 'D:\scdb-bench-tmp'
$exe = '.\tests\benchmarks\SharpCoreDB.Benchmarks.Comparative\bin\Release\net11.0\SharpCoreDB.Benchmarks.Comparative.exe'
& $exe --pk-default              # 8 paired reps with SHARPCOREDB_BENCH_REPS=8
& $exe --pk                     # median of 3 layout A/B
& $exe --pk-default-batch       # SQL-free batch arm
& $exe --readtest               # SQL vs Direct point reads
& $exe --pk-prepared            # prepared vs raw UPDATE
& $exe --pk-profile-insert      # stage profile (caveat: profiler overhead)
& $exe --pk-profile; & $exe --pk-profile-enc
& $exe --update-parse-cost
```

The read probe was a temporary console project (no repository files added) referencing
`src/SharpCoreDB/SharpCoreDB.csproj`, with `<AssemblyName>SharpCoreDB.Tests</AssemblyName>` so internal helpers
were callable. It created a default-config database (same `docs` table/index/100k rows as the harness), warmed
1,000 reads, then timed 10,000 iterations of each shape with `GC.GetTotalAllocatedBytes(precise: true)` around
the loop and `Stopwatch` inside: `ExecuteQuery` with a reused `Dictionary<string, object?>`, `GetOrAddPlan`,
`SqlStatementText.Normalize`, `UseConnection`, `ThrowIfPositionalUnbound`, `parser.ExecuteQuery(plan, dict)`,
`FindByPrimaryKey`, `Table.TrySelectIndexedPointLookup`, `Table.FindByPrimaryKey`, `RecordPrimaryKeySeek`, and
`RecordIndexRowRead`. The prototype source edits (Table.IndexUsage.cs, CachedQueryPlan.cs, SqlScalarExpression.cs,
SqlParser.Core.cs) were reverted after measurement with `git checkout`; no prototype was merged.
