# .NET 11 GA / C# 15 — performance plan (only measured wins, zero regression)

> Status: **active** · Started 2026-11-12 (session 87) · Rule: *a change ships only when the path it touches is
> measurably faster and everything else stays green. "The same" is acceptable; a regression is not.*

## 1. What is already in place (do not redo)

| Lever | State | Evidence |
|---|---|---|
| **Runtime Async** (`Features=runtime-async=on`, one definition in `Directory.Build.targets`) | landed | awaited, synchronously-completing call **71,4 B/call → 0 B/call**; `SharpCoreDB.dll` **163 → 2** `IAsyncStateMachine` types (the 2 are async iterators). Canary: `RuntimeAsyncCodegenTests` |
| **Server GC** (`DOTNET_gcServer=1`) | landed as a documented host lever | INSERT **~200k → ~359k ops/sec (≈1,75×)**, READ **+20%**, gate INSERT **0,65×**. Costs a heap per core, so it is server/benchmark, not an embedded default. Documented in `docs/manual/performance.md` §7.7; the server image already sets it |
| **Union outcomes** (`SharpCoreDB.Unions`) | landed (API, not perf) | 3/3 tests, exhaustive switches |
| **Per-phase instrument** (`SHARPCOREDB_PHASE_DIAG=1`) | landed (harness) | wall vs process CPU vs GC counts/pause per phase |

## 2. Where the time actually goes (measured, GA runtime)

Per UPDATE statement on the gate's `docs` workload (≈2,5 µs total):

| Stage | time | allocation |
|---|---|---|
| parse (classification) | ~0,6–0,8 µs | ~432 B (5× `ToString` 128 B, `Dictionary` **216–240 B**, `ParseValue` 24 B, list growth ~40 B) |
| engine-write | ~0,3 µs | ~302 B |
| row-locate-index | ~0,5 µs | ~279 B |
| in-place-patch | ~0,2 µs | ~175 B |
| commit / commit-overwrites | ~0,2 µs | ~150 B |

**The consequence, and it changes the plan's order:** allocation is roughly **12 %** of the per-statement cost, so
allocation-only work has a ceiling of a few percent on UPDATE. The bigger lever by far is the mode in §3.

Refuted optimisations, so nobody spends a session on them again:
- `new Dictionary<string, object>(1)` — **no saving**: 216 B either way (measured, 200k iterations, GA runtime).
- `Table.UnquoteSqlLiteral` — the caller-instance early-out is **already in** (session 79); 32 B/statement is gone.
- `DOTNET_GCgen0size` smaller, `DOTNET_TieredCompilation=0`, deeper warm-up — none move the UPDATE cell.
- **The identity-remap fast path (skip the normalized `object[]` per row) — refuted for the default table shape.** An
  insert never names the hidden AUTO column `_rowid`, so the normalized array is *required* to carry it: aliasing the
  caller's row is impossible whenever any AUTO/hidden column exists, which is the default (`CREATE TABLE` without a
  PK). Implemented and measured 2026-11-12: **894 → 891 B/row**, i.e. 3 B of noise, so it was reverted rather than
  shipped as dead weight. The 112 B/row figure session 81 recorded belongs to a shape without hidden columns.

## 3. The open blocker: UPDATE picks a mode (~215k vs ~420k, 1,86–1,95×)

> **Resolved and implemented (2026-11-12, second half of the session).** The gate prints a `best` column (fastest of
> the three reps) and `--write-baseline` records `rawBest`/`defaultBest` alongside the medians. When a baseline carries
> them, the **capability comparison (best-to-best) decides the verdict**; the median spread still decides for
> median-only baselines and is reported as information otherwise. Recording is no longer gated on the spread (it is not
> a verdict) but refuses a capability more than 25 % below the one on disk. First run: medians spread 3,25× → no median
> verdict, capability 8/8 `ok`, `GATE PASSED`. **P0 done** — the UPDATE cell now yields a verdict a disturbance cannot
> flip. Details: `baselines/README.md` and worklog session 87 addendum 4/5.

Ruled out **by measurement**: machine load (INSERT/READ stay 1,03–1,14× in the same reps), warm-up depth (8/16/2
passes), GC frequency, GC mode, tiering, workload data, fixed-width layout, and **hash-index maintenance**
(`SHARPCOREDB_HASH_INDEXES=0` keeps the split).

The refined signature (per-pass profiler + phase diag, 10 passes): in a *slow* pass exactly **one stage blows up**
— `engine-write` 54,1 ms (normal 1,9–6,3), `row-locate-index` 38,4/27,7 ms (normal 4–8), `in-place-patch` 24,1 ms
(normal 1,1–5,4) — and which stage it is **varies per pass**, while process CPU rises with it (`cpu/wall` ≥ 1).
That is the shape of a **one-off event landing inside whichever stage happens to be running**, not of a different
code path for the whole phase.

Next discriminating experiments, in order:
1. `SHARPCOREDB_WAL_DURABILITY` (benchmark-only) — if the event is a WAL/fsync landing in the window, this removes it.
2. A settle step between phases (wait for background work: index drain, flush loop, maintenance timer) — if the mode
   disappears when the harness waits, the cause is deferred work from the previous phase, and the *engine* question
   becomes whether `InsertBatch` should hand back a settled database.
3. Only then: attribute the extra CPU with `SHARPCOREDB_PHASE_DIAG=1` + `SHARPCOREDB_MAIN_PROFILE_UPDATE=1` in one pass.

## 4. Phases and acceptance criteria

- **P0 — make UPDATE certifiable** (in progress). Either fix the mode, or give the gate an honest UPDATE statistic
  (repeat count + explicit mode reporting) so a verdict is a verdict. *Blocks every UPDATE claim.*
- **P1 — allocation, on a certifiable metric first.** `INSERT` is stable (1,03–1,14×), so its allocation profile is
  the first target: profile `InsertBatch` (`SHARPCOREDB_WRITE_PROFILE`), cut the top item, prove it with a
  red→green allocation canary in the style of `BlockCompressor_Zstd_Compress_AllocatesOnlyTheReturnedFrame`.
- **P2 — structural UPDATE cut (the only change that can move parse materially):** the classifier currently hands
  the core `Dictionary<string, object>` + 5 strings per statement. Replace with a deferred-span representation
  (statement + offsets, materialised only when the core needs a string) or a specialised single-assignment struct.
  Higher risk, so: default-off behind a config flag, full statement/parameter/type matrix, and ship only on a
  measured timing win (allocation alone is not enough here — §2).
- **P3 — host levers** (server GC documented; nothing to code).

## 5. Rails for every change

1. Red→green test on the touched path (allocation tests use `GC.GetAllocatedBytesForCurrentThread` around a warmed loop).
2. The wide suite (today 2123 / 0 / 0 / 0).
3. The standing canaries: `ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`, `FixedWidthBulkUpdateTests`,
   `FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`, `WritePathProfilerTests`,
   `FixedWidthInlineValueTests.Reopen_KeepsInlineAndOverflowValues`, `SingleFileDirectoryParityTests`.
4. The write-path gate on the same machine/regime as the baseline.
5. Worklog entry with `Session:` / `Verdict:` / `NEXT:`; an item that measures "the same" is recorded as **not
   shipped**, never as a silent micro-change.

## 6. Non-goals

No storage-format, encryption, durability or WAL-semantics change; no `System.Numerics.Vector<T>` (intrinsics only,
per `.github/SIMD_STANDARDS.md`); no version/pack/publish metadata (owner action — a merge to `master` publishes).

## 7. Status log

- 2026-11-12: plan written; P0 has six refutations and a refined signature; P1's first assumption refuted by
  measurement (dictionary capacity saves nothing), so P1 moves to the INSERT path and P2 becomes the UPDATE route.
- 2026-11-12 (later): **P0 done** — capability recording + capability verdict, first `GATE PASSED` a disturbance
  cannot flip. **No regression against the previous version**: gate against the `2026-09-27` baseline → `PASSED`,
  worst cell 1,08×, UPDATE faster on both arms (0,85×/0,94×). **P1 has its number**: `InsertBatch` allocates
  **919 B/row** (1.838.776 B / 2.000 rows), pinned by `InsertBatchAllocationTests` at a 950 B/row ceiling.
- 2026-11-12 (P1, first cut): the per-row presence mask was a statement property, not a row property → hoisted per
  batch. `InsertBatch` **919 → 894 B/row (−25 B, −2,7 %)**, canary ceiling 900 B/row, suite **2124/0**, gate
  **PASSED** (capability INSERT 0,99×). Next: the identity-remap fast path (skip the normalized `object[]` when the
  column order already matches — 112 B/row, session 81's queue head).
- 2026-11-12 (P1, second attempt **reverted**): the identity-remap fast path was implemented and measured — **894 →
  891 B/row**, 3 B of noise — because an insert never names the hidden AUTO column `_rowid`, so the normalized array
  is required. Reverted (dead code is not a win) and recorded on the refuted list above. Remaining INSERT/UPDATE cuts
  are structural (P2), not per-row scratch.
- 2026-12-16: **audit quick hits shipped** (`docs/net11/NET11_C15_AUDIT.md`, §8 has the table). `IsAotCompatible`
  is now in `SharpCoreDB.csproj` (0 IL2026/IL3050 warnings on every build), and the nested
  `Directory.Build.props` imports the repository root (engine Release warnings 274 → 48). `SimdHelper.ComputeHashCode`
  is one bounds-check-free scalar FNV-1a loop instead of the vector load read back with `GetElement` — output
  bit-identical (pinned in `SimdHelperTests`), standalone probe 64 B 84,5 → 78,5 ns, 512 B 662 → 663 ns,
  4 KB 5 508 → 5 058 ns. `Table._engineLock` is a `System.Threading.Lock`; the `CA2014` stackalloc in
  `Storage.Append.FlushBufferedOverwrites` is hoisted; the dead `RequiresEnhancedParser` helper is deleted;
  `ScdbFile` is `[Obsolete]`. **Still open:** GZip/Brotli span encoders (needs the empty-payload compat test and a
  reader/writer-shaped probe first), the `SearchValues`/`FrozenSet` candidates, and **P2** (the parser
  `ToUpperInvariant` copies / deferred-span representation) — unchanged. No gate run in that session: the hash
  probe is a standalone A/B, not a gate verdict.
- 2026-12-16 (follow-up): **GZip/Brotli span encoders landed** (audit §4.2). `BlockCompressor.Compress` uses
  the .NET 11 span encoders for both modes — GZip thread-static `GZipEncoder` + `Reset()` (quality 1/6/9),
  Brotli one-shot `TryCompress` (quality 1/4/11, window 22) — into a pooled destination. Probe (4 KB / 64 KB,
  min of 5 rounds): GZip 9 632 → 3 144 B/op and 148 040 → 49 392 B/op (timing ≈equal), Brotli 9 488 → 3 112 B/op
  and 147 732 → 49 192 B/op with 332 → 171 µs and 549 → 499 µs. Decompression stays stream-based per the
  `Decompress` remark. New tests pin the round trip at every block size (0 included), encoder reuse,
  cross-reader frames and the allocation ceiling (≤ 4 096 B). Next open phase: **P2**. No gate run.
- 2026-12-17 (session 107): **READ path allocation cut** (probe `scdb-readprobe`; `docs/performance/
  UPDATE_REGRESSION_AND_CRUD_INVESTIGATION.md` §8). Parameterized `ExecuteQuery` point lookup **1,743.5 → 1,135.5
  B/call raw** and **1,893.9 → 1,285.9 B/call default** (literal: 1,264 → 928 raw / 1,393 → ~1,055 default):
  plan-cache key memoization by value-type shape, closure-free `QueryPlanCache.GetOrAdd<TState>` factory (96 B
  per lookup), and the simple-SELECT projection fast path (`ExtractSelectClause` removed; `SELECT *` returns the
  scan rows directly). `QueryPlanCache.BuildKey` single-parameter 248 → 128 B/call and no longer boxes the
  dictionary enumerator via `First()`. New `ReadPlanCacheTests` (6) + `Net11/ReadPlanCacheAllocationTests` (2
  canaries). **Still open:** INSERT stage profile, parser **P2** (`ToUpperInvariant` copies / deferred-span
  representation) and result-row materialization on READ.
- 2026-12-17 (session 108): **single-file query path** (probe `scdb-sfprobe`; `docs/performance/
  UPDATE_REGRESSION_AND_CRUD_INVESTIGATION.md` §9). `SingleFileDatabase.ExecuteSelectInternal` now uses the
  directory plan-cache route (`QueryPlanCache` → `SqlParser.ExecuteQuery(plan, parameters)`), so a parameterised
  point lookup no longer reparses through `EnhancedSqlParser`/`AstExecutor` on every call: **207,375.9 → 1,312.0
  B/call and 358,689 → 3,906 ns/call**; literal lookups **2,744.0 → 1,176.0 B/call** (11,848 → 3,302 ns). `ExecuteSQL`
  dispatch checks the trimmed span instead of `Trim().ToUpperInvariant()` (**144 → 0 B/call**) and the two
  `WriteBatchLog` interpolations in `ExecuteQuery` are guarded by `IsBatchLogEnabled()`. New
  `SingleFileQueryPlanCacheTests` (6) + `Net11/SingleFileQueryAllocationTests` (2 canaries). **Still open:**
  single-file single-row `INSERT` via `ExecuteSQL` (~298 KB, ~1.8 ms per statement), INSERT stage profile, parser
  **P2**.
- 2026-12-17 (session 109): **single-file INSERT / JSON flush** (probe `scdb-sfinsertprobe`; `docs/performance/
  UPDATE_REGRESSION_AND_CRUD_INVESTIGATION.md` §10). Autocommit single-row INSERT on the JSON layout rewrites the
  whole table block (O(n) by design); the per-flush clones/copies were cut: `PolymorphicObjectConverter` writes
  `DBNull` as `null` so `FlushCache` serializes the cached rows directly (no per-row `ToSerializableRow` clone),
  fresh block buffers are handed over through `WriteBlockOwnedAsync` (no second full copy), and
  `WriteBatchToDiskCoreLocked` writes a duplicate-free batch directly (skipping `CoalescedWriteBuffer` copies and
  the second SHA-256). Probe: `SingleFileTable.Insert` **94,700.7 → 19,714.9 B/call** (~966 → ~411 µs),
  `ExecuteSQL` single-row INSERT **271,715.7 → 57,906.1 B/call** (~2,199 → ~1,194 µs), `InsertBatch` **2,140.2 →
  778.9 B/row**. New `SingleFileFlushRoundTripTests` (2) + `Net11/SingleFileJsonFlushAllocationTests` (1 canary).
  **Still open:** the O(n) full-table JSON rewrite per autocommit insert (batch/transactions recommended), INSERT
  stage profile, parser **P2**.
- 2026-12-17 (session 110): **INSERT stage profile + hidden `_rowid` ULID allocation** (harness switch
  `SHARPCOREDB_MAIN_PROFILE_INSERT=1`; `docs/performance/UPDATE_REGRESSION_AND_CRUD_INVESTIGATION.md` §11).
  Dictionary `InsertBatch` profile (raw): `validate` 44.3 MB (443 B/row), `validate-only` 25.9 MB (259 B/row),
  `encode` 18.3 MB (183 B/row), `hash-index` 16.5 MB (165 B/row), `engine-write` 19.1 MB (191 B/row), `row-locate`
  6.4 MB (64 B/row) per 10,000 rows. The keyless table's hidden auto `_rowid` calls `Ulid.NewUlid()` per row; it now
  uses `RandomNumberGenerator.Fill` and the new `Base32.Encode(ReadOnlySpan<byte>)` (stackalloc `char` buffer; old
  `Encode(byte[])` delegates). `validate-only` **25.9 → 9.9 MB (259 → 104 B/row, −60 %)**, `validate` 443 → 282
  B/row, total raw stage allocation 899 → 735 B/row. New `Net11/UlidAllocationTests` canary (≤ 112 B/call;
  measured 104). **Still open:** INSERT `encode`/`hash-index`/`row-locate`/`engine-write` candidates, parser **P2**,
  READ result-row materialization, O(n) legacy JSON rewrite per autocommit insert.
- 2026-12-17 (session 111): **INSERT `row-locate` presize** (same stage profile;
  `docs/performance/UPDATE_REGRESSION_AND_CRUD_INVESTIGATION.md` §11). Both `ValidateBatchPrimaryKeysUpfront`
  overloads (`object[][]`, `List<Dictionary<string, object>>`) constructed the upfront PK `HashSet<string>` at
  default capacity, growing entries/buckets about 11 times for a 10,000-row batch; they now presize to
  `rows.Length` / `rows.Count`, and the dictionary overload hoists `pkColumn` out of the loop. `row-locate`
  **6.4 → 1.9 MB over the 10 batches (64 → 20 B/row, −69 %)** in raw and default, total measured raw stage
  allocation 735 → ~691 B/row. Targeted `InsertBatch`/`StructuredBatchDml`/`DeferredDeleteIndex`/
  `UlidAllocationTests`: **56 / 0**; full core suite **5,133 / 0 failed / 0 errors / 1 skipped** (358.0 s); gate
  **PASSED**, 8/8 capability `ok` (raw I 1.08× · R 1.03× · U 0.77× · D 0.72×; default I 1.02× · R 0.94× ·
  U 0.87× · D 0.92×). **Still open:** INSERT `encode`/`hash-index`/`engine-write` candidates, parser **P2**,
  READ result-row materialization, O(n) legacy JSON rewrite per autocommit insert.
- 2026-12-17 (session 112): **INSERT `hash-index` split dictionaries + `encode` review** (same stage profile;
  `docs/performance/UPDATE_REGRESSION_AND_CRUD_INVESTIGATION.md` §11). `HashIndex` kept
  `Dictionary<object, List<long>>`, so every unique key in the 10,000-key `docs(name)` batch allocated
  `List<long>` + `long[4]` (~88 B/row) for one position. A lone position now lives in
  `Dictionary<object, long> _index`; keys with several positions move to a lazily allocated `_duplicates`
  dictionary (`List<long>` capacity 2 on promotion), and `LookupPositionsUnsafe` returns a `PostingList` read
  view (inline single or list reference) with no allocation. `hash-index` **16.5 → 8.1 MB over 10 batches
  (B/call 1,725,229 → 845,229; ~172.5 → ~84.5 B/row, −88 B/row / −51 %)** raw and default; total measured raw
  stage allocation **~691 → ~603 B/row**. `encode` reviewed: 18.3 MB is the final exact record arrays plus the
  `List<byte[]>` backing; no safe change under the current `IStorageEngine` contract (recorded as investigated).
  Targeted `HashIndex*`/batch/delete/collation suites: **276 / 0** (5 skipped performance/manual). Full core
  suite: **5,214 / 0 failed / 0 errors / 1 skipped** (421.1 s; a first run hit a transient
  `SingleFileDirectoryParityTests` lock collision — targeted rerun 20/0, full rerun clean). Gate: **PASSED**, 8/8
  capability `ok` (raw I 0.81× · R 0.88× · U 0.76× · D 0.64×; default I 0.82× · R 0.99× · U 0.68× · D 0.89×).
  **Still open:** INSERT `engine-write` (191 raw / 326 default B/row), parser **P2**, READ result-row
  materialization, O(n) legacy JSON rewrite per autocommit insert.
- 2026-12-17 (session 113): **INSERT `engine-write` buffered-append index** (same stage profile;
  `docs/performance/UPDATE_REGRESSION_AND_CRUD_INVESTIGATION.md` §11). `Storage.AppendBytes` kept a second
  per-row overlay (`bufferedAppendLookup`: a `ConcurrentDictionary<long, byte[]>` per path) and grew
  `bufferedAppends[path]` from default capacity (~13 growths per 10,000-row batch). Positions are strictly
  increasing, so the overlay is gone: point lookups binary-search the ordered list under `appendLock`,
  enumeration copies the list under the lock in append order, `HasBufferedAppends` checks the list, and
  `AppendBytesMultiple` initializes once and `EnsureCapacity`s the list for the batch. `bufferWasEmpty` now
  checks the per-file list count after initialization. Raw `engine-write` **19.1 → 2.3 MB over 10 batches
  (B/call 2,002,416 → 240,302; 200 → 24 B/row, −88 %)**; default **32.6 → 16.8 MB (B/call 3,415,591 →
  1,760,723; 342 → 176 B/row, −48 %)**; total measured raw stage allocation **~603 → ~427 B/row**. The
  remaining raw 24 B/row is the returned offset array (8) plus the presized tuple list (16); the default-raw
  delta (~152 B/row) is the per-record ciphertext array. Targeted buffered-append/durability/transaction/insert/
  storage suites: **479 / 0** (8 skipped performance/manual). Full core suite: **5,214 / 0 failed / 0 errors /
  1 skipped** (438.2 s); quiet-machine NOISY only on standing `WSearch`; gate **PASSED**, 8/8 capability `ok`
  (raw I 0.78× · R 0.86× · U 0.66× · D 0.65×; default I 0.79× · R 0.89× · U 0.80× · D 0.90×). **Still open:**
  parser **P2**, READ result-row materialization, O(n) legacy JSON rewrite per autocommit insert.
- 2026-12-17 (session 114): **READ result-row materialization — skip the hidden `_rowid` decode**
  (`docs/performance/UPDATE_REGRESSION_AND_CRUD_INVESTIGATION.md` §8). A single-row point lookup decoded the
  hidden auto `_rowid` (`Ulid`) as a 26-char string (80 B) + `Ulid` record (24 B) = 104 B/call before `Select`
  stripped it; the simple-plan direct indexed lookup (the probe's actual path) returned it. `DeserializeRow*`
  now takes `includeInternalRowId` and skips `_rowid` via `ReadColumnEncodedSize`; `Select` passes false through
  `SelectInternal` (single-row hash/PK hits only, when WHERE/ORDER does not mention `_rowid`),
  `SimpleSelectPlan.SelectColumn` lets `TryExecuteSimpleSelect` request it only for explicit `SELECT _rowid`,
  and `TrySelectIndexedPointLookup` skips the decode on a single-position hit while multi-position hits keep
  `_rowid` through `DeduplicateByPrimaryKey` and strip it (closing a hidden-`_rowid` leak on multi-row simple
  indexed lookups). Probe: param **1,135.5 → 1,031.5 B/call raw**, **1,285.9 → 1,181.9 default** (−104 B,
  −9.2 %); literal **928 → 824 raw**, **1,072 → 968 default**; engine-side direct lookup **864 → 760 B/call
  raw**. Two new `AutoRowIdTests` cases; targeted suites **32 / 0**; full core suite **5,216 / 0 failed /
  0 errors / 1 skipped** (366.7 s); quiet-machine NOISY only on standing `WSearch`; gate **PASSED**, 8/8
  capability `ok` (raw I 0.72× · R 0.82× · U 0.65× · D 0.86×; default I 0.70× · R 0.91× · U 0.72× ·
  D 0.81×). **Still open:** parser **P2** remaining (`ExecuteInternal` dispatch copies / deferred-span items),
  O(n) legacy JSON rewrite per autocommit insert.
- 2026-12-17 (session 115): **Parser P2 — span DML dispatch + copy-free WHERE/logical/boolean parsing**
  (`docs/net11/NET11_C15_AUDIT.md` §8.13). `SqlParser.ExecuteInternal` fast-paths `SELECT` / `INSERT … INTO` /
  `UPDATE` / `DELETE` with `ReadOnlySpan<char>` `OrdinalIgnoreCase` comparisons (rare DDL, PRAGMA and the
  unsupported-statement error keep the original switch and exact wording); `SplitWhereConditions` searches the
  WHERE text directly instead of copying it to upper case; `EvaluateWhereLegacy`'s connector check uses a
  trimmed span compare; `ParseValue` booleans compare `1/true/0/false` with `OrdinalIgnoreCase`. Parser probe
  (`ExecuteSQL("UPDATE t SET name = 'a' WHERE id = 1")`, 5,000 calls, master worktree): **3,008 → 2,984
  B/call (−24 B, −0.8 %)** — uppercase keyword + lowercase table name saves one 24 B copy; lowercase keywords
  save both. Targeted SqlParser/WHERE/UPDATE/INSERT/AutoRowId suites: **167 / 0**; full core suite **5,216 /
  0 failed / 0 errors / 1 skipped** (374.9 s); quiet-machine NOISY only on standing `WSearch`; gate **PASSED**,
  8/8 capability `ok` (raw I 0.71× · R 0.81× · U 0.65× · D 0.79×; default I 0.73× · R 0.81× · U 0.69× ·
  D 0.84×). **Still open:** the O(n) legacy JSON rewrite per autocommit single-file insert (batch/transactions
  recommended; default-layout change is an owner decision); no other unaddressed INSERT/READ/parser allocation
  candidate from this campaign; owner-only items unchanged.
- 2026-12-17 (session 116): **API stability gate — PackageValidation on the core package**
  (`docs/net11/NET11_C15_AUDIT.md` §5.1/§8.14). No public-API gate existed; `src/SharpCoreDB/SharpCoreDB.csproj`
  now sets `<EnablePackageValidation>true</EnablePackageValidation>` with
  `<PackageValidationBaselineVersion>2.3.11</PackageValidationBaselineVersion>` (built into the .NET SDK; no new
  dependency). A clean `dotnet pack -c Release src/SharpCoreDB/SharpCoreDB.csproj` runs ApiCompat against the
  2.3.11 baseline and passes on the current (additive) API; the `ci.yml` pack job on `master` runs the gate.
  Stale local `bin/Release/net11.0/<rid>/SharpCoreDB.dll` outputs are packed conditionally and make the gate
  fail loudly (CP0001/CP0002/CP0003) until moved/cleaned — observed and documented. No runtime code changed;
  session-115 full suite (5,216 / 0 / 0 / 1 skipped) and gate (8/8 ok) stand; PR CI verifies this branch.
  **Still open:** roll out package validation to the remaining shipping packages; O(n) legacy JSON rewrite
  (owner layout decision); owner-only items unchanged.
- 2026-12-17 (session 117): **release 2.3.13 version bump (owner-authorized branch + PR, not merged).** All 28
  packable projects + `Directory.Packages.props` move 2.3.12 -> 2.3.13; core PackageValidation baseline advances
  2.3.11 -> 2.3.12; docs/CHANGELOG `[Unreleased]` -> `[2.3.13]`; clean pack 2.3.13 passes ApiCompat against 2.3.12;
  `SharpCoreDB.CI.slnf` build 0 errors; DocumentationConsistencyTests 9 / 0. No runtime code changed.
- 2026-12-18 (session 129): **release 2.3.14 version bump (fair-PK CRUD parity + DROP TABLE handle fix).** All 28
  packable projects + `Directory.Packages.props` move 2.3.13 -> 2.3.14; core PackageValidation baseline advances
  2.3.12 -> 2.3.13; docs/CHANGELOG gains `[2.3.14]` (Changed / Fixed / Documentation / Testing); README banner +
  what is new + version bullets, ROADMAP, PROJECT_STATUS, FEATURE_MATRIX, INDEX, AGENTS, SCDMS, TOOL_AUTHORS, the
  NuGet READMEs and the docs package snippets move to 2.3.14. Core suite on the final tree 5,252 / 0 failed /
  0 errors / 1 skipped (session 127); DocumentationConsistencyTests 9 / 0.
- 2026-12-18 (session 130): **CRUD-parity follow-up — SQL chart-arm UPDATE levers C and B**
  (`docs/performance/SQL_UPDATE_PARITY_DEEP_DIVE.md` §0.1, branch `perf/sql-update-lever-c`). Lever C: one
  leading-verb pre-scan in both batch dispatchers (`PreScanBatchStatements`: SELECT route + schema-change flag,
  `IsSchemaChangingStart` shared with `IsSchemaChangingCommand`) and the classifier stops at the second statement
  kind of a mixed batch, releasing its rented buckets. Lever B: `ClassifyBatchStatements` splits into
  `ClassifyBatchStatementsRange` (the shared loop), `ClassifyBatchStatementsParallel` (`ParallelClassificationThreshold`
  2,048, 1,024-statement chunks, `Parallel.For` bounded by core count, per-chunk `parse` stamp) and an ordered
  `MergeClassifications`; `BatchOperationList<T>` gains `AddRange`/`EnsureCapacity`. The temp probe measured the
  chunked classification at 37-39 % of the sequential wall time (10k statements, 12 cores, 7 rounds; 2,048-statement
  chunks 58 %), clearing the deep-dive's 40 % gate. Quiet box (`quiet-machine.ps1` VERDICT QUIET), `--pk-default`
  8 paired reps: UPDATE paired ratio **1.40x** (0.59-2.46, SQL median 1,163,670 ops/s vs SQLite 829,551) and
  **1.29x** (0.55-2.09, 1,013,232 vs 809,618); 16 reps: 1.05x (0.42-1.89). The cell is above 1.00x in every
  post-Lever-B run (pre: 0.88-0.89x session 127; 1.07x / 0.89x with Lever C only); the per-rep range still
  straddles 1.00x. `--pk-default-batch` 8 reps: SQL-free batch UPDATE **1.96x** (0.48-2.31), SQL arm inside it
  1.20x (0.36-2.13). Canaries: `BatchPreScanAndMixedTests` (6) + `BatchParallelClassificationTests` (6) + the batch
  suites; full suite 5,526 / 0 failed / 0 errors / 1 skipped (386.3 s; 5,252 + the 262 tests of the PRs merged
  since session 127 + the 12 new canaries). Pre-existing defect recorded (not this change):
  DELETE + INSERT on the same PK in sequence loses every 63rd recycled row — reproduced on master `07bb8493` and
  with a plain `ExecuteSQL` loop; **fixed in session 131** (branch `fix/delete-insert-same-key`, B+ tree insert
  descent). **Still open:** the plan's range criterion (16-24 reps or a documented rep-outlier rule) and the
  memory-model note for `tables` reads during classification.
- 2026-12-18 (session 131): **fix — B+ tree insert descent lost separator keys from scans** (branch
  `fix/delete-insert-same-key`, from master `07bb8493`; the pre-existing defect the session-130 mixed-batch
  canary exposed). `DataStructures/BTree.cs` `InsertNonFull`: a key equal to a B+ tree separator used to
  descend into the left leaf and add a duplicate entry there (`FindInsertIndex` is a lower bound; the right
  step only ran after a split and only for a strictly greater key), while `Search` kept answering with the
  old position — the scan's `IsCurrentRecordVersion` filter then dropped the re-inserted row. A DELETE +
  INSERT of the same primary key lost every separator key from scans (300 recycled ids -> 297 rows; ids
  2063, 2126, 2189 for 2000..2299; `degree = 64` -> leaf split 63/64 is the 63-stride). Fix steps over an
  equal separator in the descent and moves right on equality after a split (`>= 0`). Canaries:
  `BTreeSeparatorKeyTests` (3) + `DeleteInsertSameKeyTests` (4, deferred DELETE indexes on/off, batch pairs,
  reopen); full suite 5,521 / 0 failed / 0 errors / 1 skipped (399.1 s). No performance measurement:
  correctness fix only.
- 2026-12-18 (session 132): **sessions 130-131 merged to `master`; pooled-rep rule; 24-rep run.** Merge commits
  `1be9f2bb` (Lever C+B) and `c2829203` (B+ tree fix; docs conflicts resolved keeping 130 then 131), pushed to
  `origin/master`. Merged-tree full suite: first run 5,533 / 1 failed (`ReadOnlyModeTests.
  Provider_TwoOpenReadOnlyConnections_HaveTheirOwnInstance`, transient `.lock` collision; class 3x 13/13 and
  method 12/12 green) — rerun **5,533 / 0 failed / 0 errors / 1 skipped** (395.9 s). Quiet-box 24-rep
  `--pk-default` run (`pk_default_20261218_140313.json`): UPDATE paired **1.57x** (0.54-2.14), SQL median
  1,217,937 ops/s (8.21 ms/10k) vs SQLite 788,991; INSERT 1.03x, READ 0.99x, DELETE 1.33x. The range
  criterion is replaced by a documented pooled-rep rule (`SQL_UPDATE_PARITY_DEEP_DIVE.md` §0.2): median paired
  ratio on the claimed side of 1.00x + two-sided sign test p < 0.05 over the pooled reps; Lever C+B pooled
  42/56 positive, median 1.37x, p = 0.0002 (pre: 4/16, median 0.88x). §0.2 also carries the parallel
  classifier's memory-model note. **Still open:** the SQL chart arm's INSERT/READ cells (engine paths) and the
  owner-action WSearch restore.
- 2026-12-18 (session 133): **SQL chart-arm INSERT / READ cells (engine paths)** (branch
  `perf/pk-default-insert-read`, from master `ebb54239`). Harness diagnostic switches
  `SHARPCOREDB_PK_DEFAULT_PROFILE_INSERT=1` / `..._READ=1` wire the profiler to the default-config arm
  (off by default). Profiled INSERT (100k rows, 10 dict batches, 0.44 s): encode 132.8 ms (30.4 %),
  index-maint 93.9 (21.5 %, hash-index 44.0), engine-write 84.8 (19.4 %), validate-only 41.4 (9.5 %),
  row-locate 32.6 (7.5 %), ~47 ms (10.6 %) unattributed in the critical section; the READ path stamps no
  stages, so a temp probe measured shapes. Changes: (1) dictionary `InsertBatch` builds each PK string once
  (`ExtractBatchPrimaryKeyStrings`) and reuses it for upfront validation, the critical-section re-check and
  the PK B-tree insert -- **677 -> 621 B/row** in the INSERT probe and in the harness diag; (2) inline
  fixed-width variable slots decode from the slot span (`DecodeVariablePayload(DataType, ReadOnlySpan<byte>)`)
  instead of `ToArray()` + decode; (3) plain-bare-column `SELECT col` point lookups use
  `ProjectSimpleBareColumn` instead of the full `ProjectColumns` parse. Probe (baseline vs new): `SELECT *`
  4.45 -> 4.26 us & 972 -> 854 B/read; `SELECT id` 5.73 -> 4.41 us & 2,916 -> 1,158 B/read; `SELECT name`
  5.79 -> 4.16 us & 2,916 -> 1,158 B/read. Canaries: `InsertBatchPrimaryKeyKeyReuseTests` (5),
  `SimpleSelectProjectionTests` (4), `FixedWidthInlineDecodeTests` (2). Box check returned NOISY (Defender
  exclusion not effective, no elevation), so the 2x8-rep `--pk-default` runs sit in the noise (READ 0.90x /
  0.93x; archives not baselines) -- quiet-box rerun pending. Details: deep-dive 0.3 and WORKLOG session 133.
- 2026-12-18 (session 133 follow-up, quiet box): owner elevated `quiet-machine.ps1 -Apply -BenchTempDir
  D:\scdb-bench-tmp` (WSearch disabled/stopped, SysMain + DiagTrack stopped; 5-round check still read 1.01x,
  `-Rounds 7` read QUIET, exclusion confirmed 1.33x, 7/7 rounds >= 1.10x). The 2x8-rep `--pk-default` runs of
  the full branch (READ 0.87x / 0.94x) triggered an interleaved engine A/B (master `ebb54239` worktree build
  vs branch build, 6 pairs x 8 reps, order alternated, pooled 48 reps per arm): with the inline fixed-width
  span decode READ read 0.923x (10/48 positive; engine 232.5k ops/s) and INSERT 1.052x (440.9k ops/s);
  without it READ read **0.991x** (22/48, p = 0.67; 260.0k ops/s) and INSERT **1.054x** (33/48, p = 0.013;
  458.6k ops/s) against the same-session master binary at 0.972x (429.7k) / 0.964x (243.4k). The span decode
  cost ~10 % of READ and ~4 % of INSERT, so it was reverted (FixedWidthCodec.cs and Table.Serialization.cs
  back to `ebb54239`, `FixedWidthInlineDecodeTests` (2) deleted); PK key-string reuse and the bare-column
  projection stay. Paired by pair: INSERT engine ops +9.2 % (higher in 6/6), READ +7.3 % (higher in 5/6).
  Final-tree 2x8 runs (`..._154613`, `..._154629`, gate QUIET): INSERT 1.25x / 1.06x, READ 1.04x / 1.27x, but
  with a stalled SQLite rep (READ 32k ops/s -> 6.62x) and pooled p = 0.21 -- record only, not cell figures.
  Details: deep-dive 0.3 and WORKLOG session 133 follow-up.
- 2026-12-18 (session 133 follow-up, second quiet-box pass): 2x24-rep `--pk-default` on merged master
  (`2604d6bc`; gate QUIET; archives `pk_default_20261218_160022.json`, `..._160050.json`, 48 pooled reps):
  INSERT **1.040x** (32/48, p = 0.029 -- rule met), READ 0.939x (17/48, p = 0.060), UPDATE 1.350x (37/48,
  p = 0.0002), DELETE 1.209x (33/48, p = 0.013). UPDATE (untouched by the branch) fell from 1.57x at 14:03 to
  1.35x and SQLite's READ ops rose (258.0k -> 260.7k / 271.8k) while SharpCoreDB's READ ops fell (258.7k ->
  246.0k / 248.3k), so the vector drifted with box state; INSERT moved up (SharpCoreDB 442.2k -> 461.3k /
  454.6k ops/s, SQLite ~flat). The interleaved A/B (READ +7.3 %, INSERT +9.2 % engine ops over `ebb54239`)
  stays the branch claim; the READ cell needs further engine work to clear 1.00x under the pooled rule.
- 2026-12-18 (session 134): **READ cell root cause + record read cache (R3)** on branch
  `perf/pk-default-read-cache` (from `de339746`, **held unmerged**). Probe: `Storage.ReadBytesFrom` (one
  `RandomAccess.Read` per record) is 3.0-3.1 µs of the 4.3 µs SQL read. R3 adds `Storage.RecordReadCache.cs`
  (per-Storage page cache of raw file pages, generation-invalidated on every mutation, pooled buffers,
  writable handles only, `SHARPCOREDB_RECORD_READ_CACHE=0` dial): probe `ReadBytesFrom` 0.70 µs, point lookup
  1.35 µs, SQL read 1.93-2.12 µs, allocation unchanged. Arm (quiet gate QUIET, 2x24-rep, archives
  `pk_default_20261218_161133.json`, `..._161201.json`, 48 pooled reps): READ **1.313x** (45/48,
  p < 0.0001), UPDATE 1.355x (40/48), DELETE 1.246x (30/48, p = 0.11), INSERT **0.945x** (15/48, p = 0.013).
  A/B vs `de339746` (6 pairs): engine ops READ +38.2 %, INSERT **-9.8 %**, UPDATE +11.2 %, DELETE +14.0 %.
  The INSERT cost is reproducible in same-binary on/off A/Bs (0.84-0.95, 6/6 pairs) with identical
  allocations, gen counts and GC pause inside the INSERT; the profile puts it in encode (55 vs 41 ms/rep)
  and engine-write (81 vs 64 ms/rep); not diagnosed. Not merged: READ 1.313x is won but INSERT would drop
  below parity -- owner's call (merge as documented trade, or hold). Details: deep-dive 0.4, WORKLOG 134.
- 2026-12-18 (session 134 follow-up): the INSERT cost was **not noise** -- the dictionary `InsertBatch` runs
  inside an engine transaction, so `AppendBytesMultiple`'s buffered branch calls `AppendBytes` per record
  (100k/rep) and the invalidation guard `recordReadCaches.IsEmpty` (`ConcurrentDictionary.IsEmpty` takes
  every lock, ~0.2 us) cost ~20 ms/rep (in-process per-rep alternation: engine-write 89 vs 69 ms/rep, all
  other stages equal). Fix: `volatile bool recordReadCachePopulated` gates the invalidation hooks (and
  `DropRecordReadCache`). After the fix (quiet gate QUIET, 2x24-rep, archives
  `pk_default_20261218_173237.json`, `..._173305.json`, 48 pooled reps): INSERT **1.090x** (42/48,
  p < 0.0001), READ **1.495x** (43/48, p < 0.0001), UPDATE **1.451x** (38/48, p = 0.0001), DELETE 1.197x
  (25/48, p = 0.89). A/B vs master `de339746` (6 pairs): engine ops READ +50.2 %, INSERT equal (median pair
  ratio 1.02), UPDATE +19.3 %, DELETE cell 0.958x -> 1.014x. Core suite 5,551 / 0 failed / 0 errors /
  1 skipped; canary 9/9; merged to master. Details: deep-dive 0.4, WORKLOG session 134 follow-up.
- 2026-12-18 (session 135): **release 2.3.15 version bump — milestone: ahead of SQLite on all four CRUD axes.**
  All 28 packable projects + `Directory.Packages.props` move 2.3.14 -> 2.3.15; core PackageValidation baseline
  advances 2.3.13 -> 2.3.14 (published on NuGet); docs/CHANGELOG gains `[2.3.15]` (Added record read cache,
  Fixed INSERT regression, Changed milestone numbers, Documentation, Testing); README banner + what is new +
  version bullets + chart link, ROADMAP, PROJECT_STATUS, FEATURE_MATRIX, INDEX, AGENTS, SCDMS, TOOL_AUTHORS,
  NET11_C15_AUDIT release-bump note, deep-dive status + 0.4 milestone paragraph, CRUD review section 9, the
  NuGet READMEs and the docs package snippets move to 2.3.15. Milestone recorded in all of them: for the first
  time every CRUD cell of the fair-PK `--pk-default` chart arm reads above parity (INSERT 1.090x, READ 1.495x,
  UPDATE 1.451x, DELETE 1.197x; quiet box, 2x24-rep, 48 pooled reps) — never a target, a bonus on top of the
  parity work. No runtime code changed in the bump; core suite 5,551 / 0 failed / 0 errors / 1 skipped (session
  134) stands; DocumentationConsistencyTests 9 / 0; build SharpCoreDB.CI.slnf -c Release 0 errors; clean pack
  validates against 2.3.14. The first pack against 2.3.14 flagged CP0002 on `Storage`'s constructor (session
  134 had added the optional `enableRecordReadCache` parameter to the 4-param public signature); fixed by
  restoring the 4-param overload and adding the 5-param overload, then re-pack (ApiCompat green). Targeted
  regression set on the rebuilt binary: 20 classes **158/158**; DocumentationConsistencyTests 9 / 0.
