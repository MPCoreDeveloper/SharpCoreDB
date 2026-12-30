# Research: SQLite performance parity on ARM64 (spec 019)

**Date**: 2026-12-30
**Full evidence**: `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`,
`docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`, raw JSON in
`tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/`.
**Rule**: implementation is out of scope for this delivery; this file is the consolidated decision record for the
plan and tasks.

## Baseline facts (ARM64 Snapdragon X2 Elite Extreme, 18 cores up to 4.8 GHz, 47.6 GB, Windows 11 build 28000)

- Fair-PK product default, 8 paired reps (noisy box): SharpCoreDB 536,825 INSERT / 378,389 READ / 1,277,857 UPDATE
  / 2,396,989 DELETE ops/s; SQLite 516,815 / 419,180 / 975,847 / 1,221,045; paired ratios **1.07x (0.96–1.19) /
  0.90x (0.44–1.14) / 1.35x (0.84–1.76) / 1.97x (1.36–2.77)**.
- Tuned plaintext (`--pk` medians): Sharp 639,119 / 309,422 / 1,749,291 / 4,561,211 vs SQLite 496,905 / 404,157 /
  1,008,898 / 1,231,254. READ 0.77x; at-rest tuned READ 0.81x; legacy variable plaintext READ 0.72x.
- `--readtest`: SQL 374,263 vs Direct 794,963 ops/s (SQL/Direct 2.12x).
- `--pk-default-batch` (SQL-free): SQL 512,613 / 412,230 / 1,478,899 / 2,384,699; batch 529,157 / 399,897 /
  1,409,840 / 1,978,826; SQLite 541,225 / 403,779 / 969,781 / 1,228,018. Batch/SQLite 0.98 / 0.99 / 1.45 / 1.66.
- `--pk-prepared`: RAW `ExecuteBatchSQL` 45.2 ms / 221,310 ops/s vs PREPARED `ExecuteBatchPrepared` 6.1 ms /
  1,628,479 ops/s = 7.36x (10–13x on quiet Dell reference).
- Same-machine v2.1.0 vs v2.3.22: v2.3.22 clearly improved UPDATE/DELETE on identical hardware (v2.1.0 default
  paired ratios 1.01 / 0.73 / 0.46 / 0.52 vs v2.3.22 1.07 / 0.90 / 1.35 / 1.97). SQLite v2.1.0 used `e_sqlite3`
  vs v2.3.22 `sqlite3mc`; within-run ratios are the only comparable metric.
- Measurement validity: `scripts/quiet-machine.ps1` returns **NOISY** on the ARM box (Balanced plan,
  WSearch/SysMain/DiagTrack, Defender exclusion ineffective, non-elevated shell). Same binary moved 1.6–1.8x
  between runs. The benchmark protocol in `CRUD_PARITY_PLAN.md` / `SQL_UPDATE_PARITY_DEEP_DIVE.md` §0.2 requires
  quiet box + interleaved paired reps + 16–24 pooled reps + sign test.

## Findings and decisions

### F1 — READ: deterministic per-read waste in the SQL wrapper (drives US2)

Decision: **pursue immediately after measurement baseline**; highest value, lowest risk.

Evidence:
- `Table.IndexUsage.cs:68-85` `RecordPrimaryKeySeek` calls `ResolveCatalogueIndexNames(includePrimaryKey: true)`;
  for the PK branch this ignores the cached map and calls `PrimaryKeyIndexNames` (`:192`), rebuilding catalogue
  names via `IndexCatalog.DescribeWithKey` on every indexed PK point read. Measured **504 B/op, ~0.60 µs/read**
  (1.68M ops/s). `InvalidateIndexUsageMap()` at `:95` is the natural invalidation point.
- `SqlParser.Core.cs:496` `ExecuteQueryPlan` calls `SqlScalarExpression.UseConnection(this, plan.Sql)`
  (`SqlScalarExpression.cs:109`) which runs seven case-insensitive `Contains` checks per execution; zero
  allocation, ~0.22 µs.
- `TryExecuteSimpleSelect` (`SqlParser.Core.cs:555`) has `table.Columns.Any(col => ...)` LINQ closures at `:587`
  and `:618`, allocates a spare `results = []`; `NormalizeTemporalRows` at `:456` uses
  `row.Values.Any(value => value is DateTime or DateTimeOffset)` per row.
- Probe baseline (10k iterations, cached plan): `db.ExecuteQuery(Sql, reusedDict)` 1,872 B/op (~190–210K ops/s);
  `parser.ExecuteQuery(plan, dict)` 1,734 B/op (~250–297K); `Table.TrySelectIndexedPointLookup` 1,446 B/op
  (~426K); `db.FindByPrimaryKey`/`Table.FindByPrimaryKey` 854 B/op (~590K/643K);
  `Table.RecordPrimaryKeySeek(1)` 504 B/op (~1.68M); `GetOrAddPlan` 24–96 B/op; `SqlStatementText.Normalize` 0 B;
  `UseConnection` 0 B (~0.22 µs); `ThrowIfPositionalUnbound` 0 B.
- Reverted prototype: caching PK names → `RecordPrimaryKeySeek` 0 B/op; `TrySelect…` 942 B/op; parser 1,230 B/op;
  full SQL query 1,368 B/op. Plus plan-cached `RequiresConnectionScope`, manual `ColumnExists` loop instead of LINQ
  closures, removal of spare `results`, and `foreach` temporal scan instead of `row.Values.Any` → full SQL query
  **1,240 B/op (−34%)**; parser 1,102 B/op. Remaining SQL vs Direct gap is simple-select validation/spare wrapper
  allocation.

Rejected/alternative: rewriting the SQL parser or changing public API; changing PK B-tree key encoding/on-disk
format (moved to design-only T011/T027); accepting a single-run 0.90x as definitive (noise).

### F2 — INSERT: redundant index maintenance, validation/encode allocations (drives US3)

Decision: **pursue after READ cuts**, targeted at measured stage costs; keep span batch API design-only until owner
approval.

Evidence (plaintext fixed-width ARM, 100k rows, 10 batches, profiled pass 529K ops/s):
- `validate` outer 95.2 ms (33.6%, 13.7 MB): `validate-only` 35.0 ms (12.4%, 0 MB) + `encode` 57.3 ms (20.2%,
  13.7 MB).
- `index-maint` 44.4 ms (15.7%, 20.8 MB); inside it `hash-index` 23.6 ms (8.3%, 16.1 MB).
- `engine-write` 16.9 ms (6.0%, 2.3 MB); `row-locate` 8.5 ms (3.0%).
- Harness diagnostics: 453 B/row plaintext, 621 B/row at-rest; data file 11.6 MB plaintext / 14.4 MB at-rest;
  overflow arena 0.
- PK table maintains two hash indexes (`id`, `name`) plus a PK B-tree; the PK hash index may be redundant.
  `HashIndex._index` is an unbounded plain `Dictionary<object,long>` (`HashIndex.cs:25`); `UpdateHashIndexes`
  (`Table.CRUD.cs:1189`) allocates one key slice array per index per batch.

Alternatives: rewriting storage format (out of scope); SIMD only via `System.Runtime.Intrinsics` (no
`System.Numerics.Vector<T>`); batch span API deferred to T016 design.

### F3 — UPDATE/DELETE: already ahead; tail and encrypted update allocation (drives US4)

Decision: **measure at-rest tax + second flush first; then low-risk encrypted update reduction; DELETE-no-decrypt
only with a proof and canary**.

Evidence:
- Default arm UPDATE 1.35x (range 0.84–1.76), DELETE 1.97x (range 1.36–2.77). At-rest `--pk` UPDATE per-rep shape
  873,911 / 374,750 / 346,572; DELETE 2,537,427 / 926,311 / 2,501,313 — a fast/slow mode, not a uniform "4.67x
  tax".
- Contiguous encrypted path `TryReadContiguousFixedWidthRecords` (`Table.CRUD.cs:5565`, buffers around `:5625`)
  allocates one `new byte[layout.FixedSize]` per record because storage buffered-overwrite stores the array
  reference; batch scratch requires a storage copy-policy change.
- DELETE decrypts and verifies the PK slot; CRUD parity plan phase 3 "tombstone from index position + length prefix,
  fallback on mismatch" is a structural option requiring a disagreement canary and reopen byte-identity test.

Rails: never disable encryption; never trade `FullSync` for `Async`; attribute the second `db.Flush()` explicitly.

### F4 — SQL/ORM and mixed workloads (drives US5)

Decision: **P3, evidence-first, one cut per issue**.

Evidence:
- `docs/performance/PERFORMANCE_AUDIT_2026-12-23.md`: filtered scans re-parse/re-materialise WHERE per row;
  `SELECT a,b` decodes all columns (projection after decode); ADO.NET/EF/linq2db paths still carry raw literal SQL
  rather than prepared/batch APIs; `--pk-prepared` shows 7.36x (ARM) / 10–13x (Dell) raw-vs-prepared.
- `Storage.RecordReadCache.cs:97,195,291,367`: invalidates all pages of a file on every mutation and `Clear()`
  globally on capacity overflow; mixed read/write workloads lose cache warmth and have no range invalidation.
- No EventCounters/lock/cache tail visibility today.

### F5 — Structural options (drives US6, design only)

Decision: **write design notes, owner go/no-go, no implementation from this epic before P1/P2 results**.

- Integer PK B-tree / rowid-like key: better UPDATE/DELETE/point read like SQLite's `INTEGER PRIMARY KEY`; needs
  typed keys, format/migration plan, fixed-width compatibility decision.
- Batch engine insert API with `ReadOnlySpan<byte>`/slices to remove per-row `byte[]` (~137 B/row); needs storage
  copy policy + public API design.
- DELETE slot reuse (roadmap v2.5) and PageBased evaluation: high blast radius; separately designed.

## Measurement protocol decision

- Quote **ratios, never absolutes**, vs the same-run SQLite arm; report encrypted/at-rest and `NoEncryptMode=true`
  sides separately; only `--pk*` arms are like-for-like (ladder UPDATE/DELETE compare SQLite `INTEGER PRIMARY KEY`
  rowid against PK-less SharpCoreDB arms).
- Quiet gate (`scripts/quiet-machine.ps1`) must return QUIET for a quotable verdict; noisy runs are provisional.
- Interleave arm A/B and pool ≥ 16 paired reps (target 24 for final); report median, min–max range and two-sided
  sign test p-value; a range spanning 1.00x is undecided.
- Keep raw JSON archives; never delete old runs; update WORKLOG with findings including lost claims.

## Open questions for implementers (to answer with measurements, not assumed)

- After T007–T009, does READ reliably cross 1.00x on a quiet box, or is T010/T011 required?
- Does removing the PK hash index preserve every lookup/constraint path and yield a measurable INSERT gain?
- Is the at-rest UPDATE bimodality mostly noise/write-amplification/flush, and what is the real paired tax?
- Which SQL/ORM route moves the needle for consumers: prepared/batch promotion, WHERE compilation, or projection?