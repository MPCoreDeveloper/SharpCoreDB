# Feature Specification: Commit flush — full-page write without a read (REJECTED)

**Feature Branch**: `[005-commit-full-page-write]`

**Created**: 2026-11-29

**Status**: **REJECTED — implemented, measured, reverted in the same session. Not shipped.**

**Input**: The investigation in `specs/004-read-insert-delete-parity` (US4) named the buffered-overwrite
flush's page READ as the largest remaining safe lever on the UPDATE commit. `Storage.Append.cs`'s own
2026-09-21 note measures **~17.5 ms of page READS** in a 29.8 ms flush (~55 µs per 4 KB page, "the shape of
real disk reads, not of the page cache"), and the read is avoidable for a page whose complete new content is
its own overwritten records — the interior pages of a contiguous fixed-width batch.

## What was built (and then reverted)

1. `FlushOverwritePages` classifies each patched page once: a page is **assembled from the buffered payloads
   without reading the file** when the page-local patches plus the overlapping portions of cross-page records
   cover every byte of it (`CanAssemblePage`, coverage-checked so a gap or an overlap falls back to the read).
   Length prefixes are written from the payload lengths (the same-length overwrite invariant makes them
   derivable), so an assembled page is byte-identical to a read-modify-write.
2. `IndexCrossPageRecords` indexes a record that spans a page boundary by both pages it touches, so its bytes
   are available to the assembly.
3. `WritePathProfiler` gained `commit-ovw-read` (the read half's timing) plus the deterministic counters
   `CommitOverwritePagesRead` / `CommitOverwritePagesAssembled`, printed in the stage report.
4. `CommitOverwritePageAssemblyTests` pinned the lever (red→green by disabling the assembly branch) and a
   full-scan-after-reopen integrity check over every row.

**Correctness**: the wider suite caught a real defect in the first cut — a length prefix that straddles a
page END (not just a page start) threw `ArgumentOutOfRangeException` from a 2-byte `WriteInt32LittleEndian`.
Fixed by disqualifying pages whose prefix straddles either boundary; the catcher
(`FixedWidthBulkDeleteTests.AscendingUpdateBatch_BatchedPageFlush_AppliesEveryRow_AcrossReopen`) and the new
test then passed, and the wider suite went **2986 / 0 failed / 6 skipped**.

## Why it was rejected — the measurement

`--pk-profile` (AppendOnly, fixed-width plaintext, 10.000 UPDATE … WHERE id = ? in one transaction over
100.000 rows), pre-change vs post-change binary on the same box:

| stage | PRE (ms) | POST (ms) |
|---|---:|---:|
| `commit` | **10,6** | **32,0** |
| `commit-ovw-prep` | 5,1 | 5,1 |
| `commit-ovw-write` | 0,1 (2 calls) | 0,6 (284 calls) |
| `commit-ovw-read` | — | 0 (absent: every page assembled) |
| pages | 2 coalesced runs read | **1 read · 283 assembled** |
| UPDATE ops/s | 105.652 | 85.538 |

Instrumented split of the post-change flush: `sort 1,28 ms · index 0,60 ms · precheck 5,20 ms · loop 16,04 ms`.

**The premise was wrong for this workload.** The pre-change flush coalesces consecutive pages into ONE read
+ ONE write (up to 1 MB per range) — 2 reads and 2 writes for the whole batch. Those reads are **page-cache
hits**, because the row-locate phase has just read the same span (`raw` in
`TryBulkUpdateContiguousFixedWidth`). The ~17.5 ms figure came from a **cold page set**; the benchmark's data
file is 11,6 MB, so after the insert phase it is resident. Eliminating cache-hit reads saves almost nothing,
while the replacement costs:
- 284 `CanAssemblePage` coverage passes (~5,2 ms), and
- 284 per-page writes instead of 2 coalesced 1 MB writes (`loop` 16,0 ms).

## Conclusion and what stays

- **REJECTED:** the full-page assembly is byte-correct but a **3× regression in `commit`** on the measured
  arm. Reverted with the instrumentation, the profiler stage/counters and the test.
- The deterministic idea is right for a **cold, larger-than-cache** data set; it is not this benchmark's
  shape, and the repo's rail is to ship only on a measured win.
- **Field-level write** and **WAL-fsync policy** from US4 are likewise settled by evidence, not left open:
  the flush is page-granular (smaller patches do not change page count/reads/writes), and the comparator's
  SharpCoreDB arm already runs `WalDurabilityMode = Async` (`Program.cs`), so the measured `commit` contains
  **no fsync** — SQLite's `synchronous=NORMAL` posture is already matched.
- Remaining honest levers on the raw UPDATE arm: the **`parse` stage (20-34 %)** — solved for prepared callers
  by `ExecuteBatchPrepared` (4,69× raw), with the internal shape cache refuted in `specs/003` — and the
  **row-locate span read**, which is the data movement the patch needs.

## Success criteria that applied

- **SC-001**: The change MUST be byte-correct on every documented shape. **Met** (wider suite 2986/0/6; the
  straddling-prefix defect was found by the suite and fixed before the perf verdict).
- **SC-002**: Ship only on a measured timing win; "the same" is recorded as not shipped, never as a silent
  micro-change. **Met by rejecting**: the measured direction was negative (10,6 → 32,0 ms `commit`).
- **SC-003**: No storage format, encryption or durability change. **Met** (the flush's write set is identical;
  only the read is skipped).
