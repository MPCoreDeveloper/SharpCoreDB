# Spec 019 T025 — RecordReadCache range invalidation and per-file LRU

Issue: #1138 (epic #1116, User Story 5, audit item 6). Date: 2026-12-30.
Status: **implemented and verified (R13 tests + mixed benchmark evidence); provisional on NOISY box**.

## 1. What changed

- `src/SharpCoreDB/Services/Storage.RecordReadCache.cs`
  - `CachedRecordPage` now carries a last-access timestamp (touched on every hit and load); capacity overflow evicts
    the **single least-recently-used page of that file** (`EvictLeastRecentlyUsed`) instead of clearing the whole
    file's cache. Generations are unchanged, so an in-flight reader still validates what it holds; evicted buffers are
    left to the GC (a concurrent reader may hold the page).
  - Added cache hit/miss/eviction event-counter increments (see T026).
- `src/SharpCoreDB/Services/Storage.Append.cs` — batch mutations that already know their byte ranges now invalidate
  only those ranges instead of the whole file: `TryBufferInPlaceOverwrites`, `BufferTombstonesForCommit`,
  `TombstoneRecords`, `TombstoneRecordsWithSlotSize`, `WriteTombstoneMarkersBatched`, `FlushTombstonedPages`,
  `FlushBufferedOverwrites`, `FlushOverwritePages`. Whole-file replacement writes (`Storage.ReadWrite.Write/WriteBytes`)
  keep the whole-file invalidation, which is correct for them.
- Tests: `tests/SharpCoreDB.Tests/RecordReadCacheRangeInvalidationTests.cs` (R13, 3 tests) plus the existing 11
  `RecordReadCacheTests`.

## 2. Verification

- R13 `MixedWorkload_70Read20Update10Delete_IsCorrectAtEveryStepAndAfterReopen`: 25 cycles × (7 deterministic point
  reads, 2 same-length updates, 1 delete + re-insert) over 200 rows, tracking every expected name, then update and
  reopen the database and verify all 199/200 surviving values.
- R13 `MixedWorkload_UnderTightPerFileCacheCapacity_NeverServesStaleRows`: page-cache capacity 8 against a 400-row
  table (more pages than capacity) with reads, updates, delete/re-insert and compaction; no stale page ever served.
- R13 `AppendAndOverwrite_AfterWarmRead_KeepDistantPagesCorrect`: warm the table, overwrite a row, append at the
  tail, verify the overwritten row, the new row and every earlier row.
- Existing `RecordReadCacheTests` 11/11 green (in-place update, delete/reinsert, transaction commit/rollback,
  compaction, bounded capacity, disabled cache, read-only beside writer, append/overwrite warm-page correctness).

## 3. Mixed-workload evidence (T026 mode `--mixed`)

`tests/benchmarks/SharpCoreDB.Benchmarks.Comparative --mixed`: 70% read / 20% update / 10% delete, 500 rows,
2,000 ops/rep, 3 reps, one transaction per rep, encrypted product-default SharpCoreDB vs plaintext SQLite
(same-run measurement-only). Archive `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/mixed_workload_t026.json`.

- SharpCoreDB median **1,307 ops/s** (1,224–3,029), SQLite median **335,531 ops/s** (106,577–437,388), paired median
  ratio **0.0039x** (provisional, NOISY box; SQLite variance is large).
- EventCounters observed in the SharpCoreDB arm: `record-cache-hits` 1,842, `record-cache-misses` 1,120,
  `record-cache-evictions` 0 (500-row working set fits the default page-cache capacity); `plan-cache-hits` 3,357 /
  `plan-cache-misses` 3; `index-usage-cache-hits` 3,959 / misses 3; `statement-lock-waits` 0.
- Honest reading: the mixed workload is dominated by per-statement SQL/parameter execution on the product-default
  single-writer Directory path, not by cache misses (the record cache is hitting at 62% under 70% reads with
  write-invalidations). The large gap to SQLite's prepared plaintext commands is a real finding for T029's docs sync
  and future work; T025's scope (cache correctness/eviction) is green and did not regress pure read/write paths
  (`RecordReadCacheTests` + reopen/format canaries).

## 4. Rails

No on-disk format change, no encryption/durability change, no global cache clear on capacity pressure, no public API
change.

## 5. Follow-up (2026-12-30): per-record invalidation regression fixed

The first T025 implementation called `InvalidateRecordReadCacheRange` inside a loop over every record in the batch
writers. On the product-default encrypted fair-PK workload the READ phase warms the record cache, so UPDATE/DELETE
batches then paid 10,000 path lookups and range-invalidation stamps per batch instead of the pre-T025 single
whole-file invalidation. Bisection pinned `f451f5d6` (T025) as the cause: pre-T025 `e1cb839d` and morning `4f0925bb`
matched each other, while the T025 tree dropped SharpCoreDB UPDATE/DELETE absolute throughput and paired ratios.

The batch writers now compute their enclosing touched byte span once and call range invalidation once per batch
(`Storage.RecordReadCache.cs` helpers; `Storage.Append.cs` call sites). A wide span exceeds the range-tracking bound
and falls back to the pre-T025 O(1) whole-file invalidation; a single record or sparse batch keeps bounded range
invalidation. `RecordReadCacheRangeInvalidationTests.BatchOverwriteAndTombstone_InvalidateWarmReadCacheOncePerBatch`
is the regression test: before the fix it failed with `Expected: 1, Actual: 200` generation bumps for a 200-record
batch; after it passes with 1.

NOISY-box warm-up + three 16-rep `--pk-default` runs, median of per-run paired ratios:

| Cell | Before fix (T025 loop) | After fix | Pre-T025 control (`e1cb839d`) |
|---|---|---|---|
| INSERT | 1.254x | 1.139x | 1.150x |
| READ | 1.050x | 1.035x | 1.071x |
| UPDATE | **0.720x** | **1.085x** | **1.098x** |
| DELETE | **1.095x** | **1.790x** | **1.769x** |

After-fix median run-medians: UPDATE 1,548,946 vs SQLite 1,487,895 ops/s; DELETE 3,295,544 vs 1,881,467 ops/s.
Archives: `pk_default_20261230_165542.json`, `..._165552.json`, `..._165603.json` (after fix, warm-up
`..._165530.json`); `..._165634.json`, `..._165648.json`, `..._165702.json` (pre-T025 control). Provisional on the
NOISY ARM64 box; same-run paired ratios only, no QUIET baseline claimed. Final verification after the follow-up:
full core **10,966 / 0 failed / 1 documented skip**, coverage **PASS 65.21%** at the T025-fix run (97,407 / 63,516
lines; core 72.02%; EF Core 337/337; linq2db 99/99) and **PASS 65.48%** over five suites after the Functional
test/docs round (97,416 / 63,785 lines; Functional 67.53%; Functional 99/99, Dapper 3/3, EFCore 3/3), CI filter
build 0 errors, SonarCloud PR #1158 gate OK at `650a5621` (A/A/A, 0 vulnerabilities, 0.0% new duplication, 100%
hotspots reviewed). See
[`docs/manual/performance.md`](../manual/performance.md) §7.14 and
[`DOCUMENTATION_AUDIT_2026-12-30.md`](DOCUMENTATION_AUDIT_2026-12-30.md).
