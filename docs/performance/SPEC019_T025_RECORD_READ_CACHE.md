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
