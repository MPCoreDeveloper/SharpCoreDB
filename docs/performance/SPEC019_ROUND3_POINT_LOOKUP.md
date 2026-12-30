# Spec 019 Round 3 — authoritative primary-key miss fast path (T034–T035)

> **Later verification note:** the full-core/coverage figures below are the round-3 snapshot (10,965 /
> 65.20%). After the `#1155` row-aliasing tests and the T025 cache-invalidation follow-up, the current record is
> **10,966 / 0 failed / 1 documented skip**, coverage **PASS 65.48%** over five suites (`97,416` / `63,785` lines;
> T025-fix snapshot 65.21%), SonarCloud PR #1158 gate OK at `650a5621`; see
> [`docs/manual/performance.md`](../manual/performance.md) §7.14 and
> [`SPEC019_T025_RECORD_READ_CACHE.md`](SPEC019_T025_RECORD_READ_CACHE.md) §5.

**Issues:** #1152 (T034), #1153 (T035); epic #1116 round 3. **Date:** 2026-12-30.
**Status:** implemented, verified and documented; benchmark numbers are **provisional on the NOISY ARM64 box**.

## 1. Problem found

A simple primary-key equality `SELECT` on a **missing or deleted** key was doing a full table scan.
The round-3 probe used the same shape as round 2 (`items(id INTEGER PRIMARY KEY, name TEXT NOT NULL,
score REAL NOT NULL, grp INTEGER NOT NULL)`, 500 rows, directory layout, `NoEncryptMode=true`, one
storage transaction, 1,000 point reads while 100 rows were deleted in the transaction):

| Operation (500 rows, 100 pending deletes) | Before | After |
|---|---:|---:|
| `SELECT * FROM items WHERE id = @id` on live keys | ~3.9–4.6 ms / ~866–903 B/op | ~3.9–4.6 ms / ~866–903 B/op |
| `SELECT * FROM items WHERE id = @id` on deleted keys | **386.7 ms / 242,644.3 B/op** | **2.4–2.6 ms / 216.0 B/op** |
| Deleted-key allocation canary (`PrimaryKeyMissingLookupTests`) | **242,644 B/op (red)** | **< 25,000 B/op (green; measured 216 B/op parameterized)** |

Timings are provisional on the NOISY box; the deterministic allocation figure is the primary evidence
(1000 reads, `GC.GetAllocatedBytesForCurrentThread`, red before / green after).

Root cause:

- `Table.TrySelectIndexedPointLookup` (the simple-SELECT fast path) returned `false` when the PK B-tree
  did not find the key, and also when the B-tree hit a slot whose record read returned `null`.
- `Table.SelectInternal`'s PK lookup did the same: after a missing search or a `null` read it fell through
  to step 3, the full table scan (`EvaluateWhere` over every row), just to confirm the result was empty.
- Under default deferred delete maintenance (`EnableDeferredDeleteIndexes=true`) a deleted row keeps a
  stale PK B-tree entry pointing at its tombstoned slot, so every deleted-key point read hit the
  `engine.Read == null` branch and paid a full scan. Missing keys hit `!searchResult.Found` and also
  scanned. In the mixed 70R/20U/10D workload, selects that landed on deleted keys grew linearly with the
  number of pending deletes.

## 2. What changed

`src/SharpCoreDB/DataStructures/Table.CRUD.cs` only:

- Added `TryResolvePrimaryKeyLookupKey(value, out indexKey, out authoritativeMiss)`, shared by
  `TrySelectIndexedPointLookup` and `SelectInternal`:
  - String PK with binary collation: the key is the string form; a miss is authoritative.
  - Integer/Long/Real/Boolean PK: a parameter already carrying a numeric/boolean value (`int`, `long`,
    `double`, `bool`) prints exactly like the row value that populated the B-tree, so no re-parse and no
    second key string are allocated (this keeps the existing `ReadPathAllocationTests` 1,000 B/op point-read
    ceiling green). String/affinity literals go through the existing `TryConvertSimpleWhereKey` conversion.
  - Affinity-sensitive literals (`id = '1.0'`, `id = '1.5'`, `id = 'abc'` on INTEGER) return `false` and
    keep the legacy predicate/full-scan path, so SQLite affinity parity is unchanged (`id = '1'`,
    `id = '1.0'`, `id = ' 1 '`, `id = '01'`, `id = ' 42 '`, `id = '2.0'` tests).
  - Non-binary string collations keep the legacy collation-aware path.
  - PageBased tables keep the legacy full-scan fallback (`authoritativeMiss = false`) because its
    historical relocation paths are allowed to leave an index entry stale; Columnar gets the fast
    authoritative empty result.
- Both `TrySelectIndexedPointLookup` and `SelectInternal` now return an empty result directly on an
  authoritative PK miss or tombstoned/superseded slot instead of running the full scan. Live-row lookup,
  reinsert, reopen and ordering behaviour are unchanged.

No on-disk format, encryption, durability, fixed-width default, SQL surface or public API change.

## 3. Tests

`tests/SharpCoreDB.Tests/PrimaryKeyMissingLookupTests.cs` (6 tests):

- `PointLookup_DeletedAndMissingPrimaryKeys_ReturnEmptyOnEveryPath` (noEncrypt both ways) — pending
  transaction delete, committed delete, missing key, live row, direct `Table.Select`, parameterized and
  literal SQL paths, reinsert and reopen.
- `PointLookup_AffinitySensitiveLiterals_KeepSqliteAnswers` (both storage encryptions) — `id = '1'`,
  `'1.0'`, `' 1 '`, `'01'`, `' 42 '`, `'2.0'`, `'abc'`, missing `999` on both `ExecuteQuery` and direct
  `Table.Select`.
- `PointLookup_NoCasePrimaryKey_KeepsCollationLookup` — NOCASE PK parameterized/literal live and missing.
- `PointLookup_MissingAndDeletedPrimaryKeys_StayBelowFullScanAllocationCeiling` (`Category=Allocation`) —
  ≤25,000 B/op across parameterized, literal and direct `SelectInternal` deleted-key lookups; **red before
  (242,644 B/op) / green after (216 B/op parameterized)**.

Verification on the final code:

- Full core suite (`Category!=Debug&Category!=Manual&Category!=Performance`): **10,965 total / 0 failed /
  1 documented skip** (the extra 2 tests are `SingleFileRowAliasingTests` for issue #1155, see WORKLOG);
  allocation category sequential (`-parallelMode none`): **25/25**.
- EF Core **337/337**; linq2db **99/99**; coverage
  `tools/measure-coverage.ps1 -Floor 0.18 -Filter "Category!=Debug&Category!=Manual&Category!=Performance&Category!=Allocation"`
  **PASS 65.20% merged** (97,384 lines / 63,490 covered; core `SharpCoreDB` assembly 72.01%; four suites
  green under instrumentation: 10,940 + 518 + 337 + 99). `SharpCoreDB.CI.slnf -c Release` build 0 errors.
- Round 1-2 were merged to `master` in PR #1148; round 3 is opened as PR #1154 against `master`. SonarCloud
  PR #1154 quality gate result is recorded on the issue/PR after the final push (no merge/pack/publish was
  performed).

## 4. Mixed-workload archives

Same `--mixed` 70R/20U/10D harness (500 rows, 2,000 ops/rep, one storage transaction per rep, 16 paired
reps, encrypted product-default SharpCoreDB vs plaintext SQLite reference; provisional NOISY box):

- Final archive `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/mixed_workload_20261230_164606.json`:
  SharpCoreDB median **52,630 ops/s** (32,539–62,379), same-run SQLite median **311,969 ops/s**
  (99,229–329,728), paired median ratio **0.1687x**.
- Same-session check archive `mixed_workload_20261230_163318.json` (collected before the final
  numeric-parameter allocation fast path, same semantics): SharpCoreDB median **51,868 ops/s**
  (28,393–64,984), SQLite same-run median **243,959 ops/s** (99,909–331,746), paired ratio **0.2126x**.
  The two runs show the SQLite reference jitter on this NOISY box while the SharpCoreDB median stayed
  ~52k; the quotable figure is the same-run ratio, and the cross-run move is provisional.
- Prior round-2 archive `mixed_workload_20261230_160224.json`: SharpCoreDB median 12,805 ops/s vs
  same-run SQLite 393,988, paired ratio 0.0325x. The absolute median move (~4.1x) and paired ratio move
  (~5.2–6.5x) are cross-run provisional comparisons, not a controlled A/B; both archives remain in the
  results folder as history.
- Observed EventCounters in the final archive: record-cache hits 9,909 / misses 6,354 / evictions 0;
  plan-cache hits 19,613 / misses 15; index-usage-cache hits 20,733 / misses 15; statement-lock-waits 0.

## 5. State checklist / rails

- The new helper is stateless; it caches nothing and adds no index or per-file state. PK B-tree ownership,
  deferred tombstone visibility, reinsert and reopen are pinned by the new tests and existing
  `PkPointReadFastPathTests` / `DeferredDeleteIndexTests`.
- The authoritative empty answer is limited to direct type-convertible PK equality on non-PageBased
  storage; affinity-sensitive literals and non-binary collations keep the full predicate path; PageBased
  keeps its legacy scan fallback.
- Rails: no format/default/encryption/durability/API change; no `System.Numerics.Vector<T>`; no
  pack/publish; PR #1154 remains open for owner review/merge (rounds 1-2 merged in PR #1148).
- Remaining honest gap: mixed workload is still ~0.17–0.21x of same-run prepared plaintext SQLite; next
  levers are literal DML plan reuse, broader provider prepared-statement promotion, and the remaining
  per-statement UPDATE/DELETE overhead.
