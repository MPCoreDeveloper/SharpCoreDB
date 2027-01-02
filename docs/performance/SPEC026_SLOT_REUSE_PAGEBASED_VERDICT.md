# Feature 026 — DELETE slot reuse and PageBased UPDATE verdict

> **Issues:** #1260 (epic), #1261 (owner decision), #1262 (slot reuse), #1263 (PageBased UPDATE evaluation),
> #1264 (benchmark verdict and docs).
> **Date:** 2027-01-02. **Host:** Windows 11 ARM64 (Qualcomm Oryon), .NET 11.0.1, Release.
> **Engine state:** fixed-width AppendOnly remains the product default; PageBased remains explicit opt-in.

## Owner decision (#1261)

The owner authorized work that improves the engine's own measured performance, comparing the new behavior
against the current behavior and SQLite side by side rather than stopping because SharpCoreDB is already ahead.
The conservative first scope from the T028 design note was implemented: opt-in exact stored-payload-length slot
reuse for regular append-only table data files, no on-disk format change, and a paired PageBased evaluation
before any default change.

## Slot reuse (#1262)

`DatabaseConfig.EnableSlotReuse` (default `false`) lets an INSERT reuse a deleted record slot when the stored
payload length matches exactly — including the AES-256-GCM ciphertext length on encrypted files. The slot free
list is in memory, keyed by stored payload length, rebuilt lazily from negative-prefix tombstone markers on first
use after open, and cleared whenever a data file is replaced (`InvalidateFileHandles`). Overflow arenas and
single-file storage are excluded. Reuse engages only outside transactions and outside buffered-append mode;
transactional and buffered inserts keep appending, so rollback and existing durability semantics are unchanged.
Payload bytes are written before the positive prefix, so a crash before the prefix leaves the tombstone marker
intact. With slot reuse enabled, DELETE index maintenance runs eagerly (no deferred stale PK/hash entries), so a
recycled offset can never answer for a deleted key.

## Paired benchmark (#1264)

Command:

```powershell
dotnet run -c Release --project tests/benchmarks/SharpCoreDB.Benchmarks.Comparative -- --slot-reuse
```

The benchmark seeds 2,000 fixed-width rows, runs 2,000 delete+equal-size-insert cycles (4,000 statements, one
auto-commit per statement) for 3 reps per arm and reports the median. Archive:
`tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/slot_reuse_20270102_061337.json`.

| Arm | Median ops/s | Data bytes before → after | Growth |
|---|---:|---:|---:|
| AppendOnly, slot reuse off, encrypted/default | 5,866 | 136,833 → 272,833 | +136,000 B |
| **AppendOnly, slot reuse on, encrypted/default** | **65,848** | 136,833 → 136,833 | **0 B** |
| AppendOnly, slot reuse off, `NoEncryptMode=true` | 6,150 | 80,797 → 160,797 | +80,000 B |
| **AppendOnly, slot reuse on, `NoEncryptMode=true`** | **71,162** | 80,797 → 80,797 | **0 B** |
| PageBased, encrypted/default | 3,146 | 57,344 → 114,688 | +57,344 B |
| PageBased, `NoEncryptMode=true` | 3,552 | 57,344 → 114,688 | +57,344 B |
| SQLite plaintext reference | 56,022 | 98,696 → 90,112 | -8,584 B (WAL checkpointed) |

Ratios from the same run:

- **Slot reuse on/off, encrypted:** **11.23x** (65,848 / 5,866 ops/s), file growth eliminated.
- **Slot reuse on/off, `NoEncryptMode=true`:** **11.57x** (71,162 / 6,150 ops/s), file growth eliminated.
- **AppendOnly with slot reuse vs SQLite:** **1.18x encrypted**, **1.27x plain**.
- **PageBased vs current AppendOnly:** **0.54x encrypted**, **0.58x plain** — PageBased is slower on this churn
  workload and has positive data growth. Existing `--pk` evidence likewise keeps PageBased opt-in and the
  fixed-width AppendOnly default unchanged.

The machine was not quiet-check cleared for a baseline recording; these are same-run paired comparisons and
median-of-3 results, not a QUIET-box absolute claim. The slot-reuse self-ratio is the decision metric requested
by the owner; SQLite is reported beside it for the external reference. The plain SQLite database shrinks after
the final WAL checkpoint because it reuses its own pages; the comparison that matters for SharpCoreDB is the
before/after growth and the self ratio.

## PageBased UPDATE evaluation (#1263)

`PageManager` now records in-place updates, same-page relocations, cross-page relocations, deletes and cache
evictions; `PageBasedEngine.GetMetrics()` exposes them as `CustomMetrics` (`UpdatesInPlace`,
`UpdatesRelocatedSamePage`, `UpdatesRelocatedCrossPage`, `RecordsDeleted`, `CacheHits`, `CacheMisses`,
`CacheHitRate`, `CacheEvictions`, `CachedPages`, `CacheCapacity`). Existing in-place UPDATE behavior is
preserved; the paired job above shows PageBased is slower than the current AppendOnly engine on the churn
workload, so no PageBased default/flip or storage-layout change is made. PageBased remains available through
explicit `StorageEngineType.PageBased`.

## Verification

- `SlotReuseTests` (16 cases) — off/on, encrypted and plaintext, reopen tombstone rebuild, different payload
  length, transaction rollback/commit, buffered appends, indexed lookups, repeated churn and overflow exclusion.
- `PageBasedInstrumentationTests` (2 cases) — PageManager counters and engine `GetMetrics()` keys.
- Full core suite: **11,231 passed / 0 failed / 1 skipped** (includes the new tests).
- Durability and delete canaries: `ReopenRoundTripMatrixTests`, `SingleFileDirectoryParityTests`,
  `FixedWidthBulkDeleteTests`, `FixedWidthBulkDeleteEncryptedProofTests`, `FixedWidthBulkUpdateTests`,
  `FixedWidthPatchTests`, `DeferredDeleteIndexTests`, `DeleteInsertSameKeyTests`,
  `RecordReadCacheRangeInvalidationTests` — all green.
