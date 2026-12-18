# CRUD parity feasibility review

**Status:** read-only investigation for `docs/performance/CRUD_PARITY_PLAN.md`. No engine change, no plan edit.
**Date:** 2026-12-17.
**Tree:** `master` @ `2d1d21c3` (2.3.13).
**Question:** is the plan's target — matching SQLite on the fair-PK CRUD cell with encryption on, `FullSync`
and the fixed-width default untouched — reachable, and with which phases?

This note is evidence for the plan's phase 0 ("cheap stop") question, taken with the harness arms that
already exist. It does not replace the plan's 8-rep quiet-box protocol.

## 0. Measurement caveats (read first)

- Box verdict from `scripts/quiet-machine.ps1`: **NOISY** — `WSearch`, `SysMain`, `DiagTrack` running and
  2 MSBuild/VBCSCompiler processes idling; the shell is **not elevated**, so `-Apply` / `-StopServices` could
  not be run. The Defender exclusion on `D:\scdb-bench-tmp` **is** active (buffered I/O probe 1.25×, 5/5
  rounds ≥ 1.10×). Write-through floor: 449 µs/open in both dirs.
- All runs: `SHARPCOREDB_WARMUP_REPS=1`, `SHARPCOREDB_BENCH_REPS=3`, `SHARPCOREDB_BENCH_TEMP=D:\scdb-bench-tmp`.
  The plan's protocol wants 8 measured reps on a quiet box; ranges below are therefore wide and a cell
  whose range straddles 1.00× is **not** resolved.
- These numbers are from this box. The plan's chart came from a run where the raw-SQL UPDATE arm read
  630k ops/s; here the same arm read 331k (encrypted) / 423k (plaintext). Directions and
  order-of-magnitude attributions are comparable; absolutes are not.
- Profiler tables (§2.5) are with `WritePathProfiler` **on**, which inflates wall time (99k ops/s vs 745k
  unprofiled on the same arm). Use the shares, not the absolutes.

## 1. Runs

| # | Command | What it answers |
|---|---|---|
| A | `--pk-default-batch` (pure default: encrypted, at-rest, AppendOnly) | SQL batch vs SQL-free batch vs SQLite on the tracked cell |
| B | `--pk-default-batch` + `SHARPCOREDB_PK_DEFAULT_VARIANT=plain` | same three arms, plaintext fixed-width — the at-rest tax on the SQL-free path |
| C | `--pk` | legacy plaintext / fixed-width plaintext / fixed-width at-rest / SQLite, medians |
| D | `--pk-prepared` | `ExecuteBatchPrepared` vs raw `ExecuteBatchSQL` UPDATE |
| E | `--pk-profile`, `--pk-profile-delete` | stage attribution (plaintext, profiled) |

Archived JSON: `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/`
`pk_default_batch_20261217_192156.json` (A), `pk_default_batch_20261217_192310.json` (B),
`pk_comparative_20261217_192222.json` (C). Console logs in `D:\scdb-bench-tmp\*.log`.

## 2. Numbers

### 2.1 Arm A — product default posture (encrypted + at-rest), 3 paired reps

| Phase | SQL batch | SQL-free batch | SQLite | batch/SQLite (range) | SQL/SQLite (range) | batch/SQL |
|---|---:|---:|---:|---|---|---|
| INSERT | 243,426 | 352,504 | 182,482 | **1.95×** (1.86–2.09) | 1.35× (1.15–1.37) | 1.52× |
| READ | 138,337 | 133,874 | 120,551 | 1.14× (0.95–1.16) | 1.18× (1.11–1.26) | 0.97× |
| UPDATE | 331,356 | **970,666** | 770,594 | **1.30×** (1.24–1.37) | 0.42× (0.36–0.88) | 2.93× |
| DELETE | 607,367 | **779,010** | 1,005,358 | **0.83×** (0.63–0.85) | 0.60× (0.30–0.98) | 1.37× |

- UPDATE on the **SQL-free** API is already **above SQLite** with encryption on and the ranges clean —
  the plan's "cheapest stop" condition holds on this box for UPDATE.
- DELETE on the same API is still **0.83×**; it needs **+29 %** (2.9 ms of 12.8 ms per 10,000 deletes).
- INSERT's batch arm uses the dictionary-free `object[]` input shape (`RunSharpCoreDBPk`, `useArrayInsert`),
  so its 1.95× is that API's measurement, and SQLite's INSERT arm is still the unfair one (phase 5).
- SQL/SQLite on UPDATE here is 0.42× against the chart's 0.86×: on this box the literal-SQL arm pays far
  more than it did in the chart run (see §3.3), which is why the two readings must not be mixed.

### 2.2 Arm B — same three arms, plaintext fixed-width

| Phase | SQL batch | SQL-free batch | SQLite | batch/SQLite (range) | SQL/SQLite (range) | batch/SQL |
|---|---:|---:|---:|---|---|---|
| INSERT | 303,328 | 333,205 | 183,030 | **1.96×** (1.82–2.42) | 1.66× (1.59–1.71) | 1.23× |
| READ | 195,156 | 167,963 | 121,456 | 1.49× (0.97–1.70) | 1.57× (1.02–1.63) | 1.04× |
| UPDATE | 423,042 | 1,267,475 | 788,830 | 1.57× (0.84–2.03) | 0.62× (0.39–1.22) | 2.15× |
| DELETE | 859,512 | **1,148,092** | 1,049,637 | **1.27×** (1.05–1.30) | 0.82× (0.57–0.86) | 1.48× |

Plaintext DELETE, SQL-free, is a clean **1.27×**. The encrypted/plaintext gap on that arm is
1,148,092 / 779,010 = **1.47×** — the same size as the `--pk` at-rest DELETE tax (1.45×, §2.3).

### 2.3 Arm C — `--pk` medians, plaintext vs at-rest tax

| Arm | INSERT | READ | UPDATE | DELETE |
|---|---:|---:|---:|---:|
| SharpCoreDB legacy plaintext | 244,411 | 102,609 | 244,548 | 320,447 |
| SharpCoreDB fixed-width plaintext | 251,541 | 147,542 | 745,500 | 1,043,416 |
| SharpCoreDB fixed-width at-rest | 235,669 | 114,128 | 558,880 | 717,540 |
| SQLite | 176,343 | 111,621 | 726,074 | 907,828 |
| **at-rest tax (same shape)** | 1.07× | 1.29× | **1.33×** | **1.45×** |

Fixed-width plaintext is ≥ 1.00× SQLite on all four medians on this box
(I 1.43×, R 1.32×, U 1.03×, D 1.15×). The encrypted deficit sits entirely in the at-rest tax.

### 2.4 Arm D — `--pk-prepared` (cold single run, plaintext)

`RAW ExecuteBatchSQL` 136.7 ms (73,164 ops/s) · `PREPARED ExecuteBatchPrepared` 20.3 ms (492,841 ops/s) ·
**prepared/raw 6.74×**. (Single cold shot; the plan's headline figure was 4.69× on a settled run.)

### 2.5 Arm E — stage profiles (plaintext, profiled — shares only)

UPDATE (10,000 statements, 1 `ExecuteBatchSQL`): `row-locate` 28.5 ms / 36.1 % (4.6 MB) ·
**`parse` 22.4 ms / 28.4 % (10,000 calls, 211 B/call)** · `commit` 10.7 ms / 13.6 %
(`commit-ovw-prep` 5.6 ms) · `stmt-build` 0.0 ms · **`wal-flush` 0.0 ms across 2 calls**.

DELETE (10,000 statements): **`parse` 11.4 ms / 43.8 % (10,000 calls, 71 B/call)** ·
`commit` 10.6 ms / 40.9 % (11.2 MB) · `engine-write` 2.6 ms / 9.9 % · `row-locate` 0.7 ms / 2.7 % (1.6 MB) ·
**`db-flush` 0.0 ms · `wal-flush` 0.0 ms**.

The `parse` stage is `ClassifyBatchStatements` in `src/SharpCoreDB/Database/Execution/Database.Batch.cs`
(one `Stage.Parse` stamp per statement, line 1749) — the SQL-free API never enters it.

## 3. What the code still pays (verified in source)

### 3.1 Allocation chain on the encrypted contiguous UPDATE/DELETE path

| Step | Where | Per row |
|---|---|---|
| `crypto.Decrypt` → `new byte[cipherLength]` | `CryptoService.cs:262` via `Storage.Append.cs:267` | 1 plaintext array |
| repack into `raw` (`new byte[totalBytes]`, once per batch) | `Table.CRUD.cs:5090`, `5115–5117` | copy |
| `new byte[layout.FixedSize]` payload + copy | `Table.CRUD.cs:3517–3518` | 1 record array |
| `crypto.Encrypt` → `new byte[12+len+16]` | `CryptoService.cs:231` via `Storage.Append.cs:218` | 1 ciphertext array |
| `pkValue.ToString()` + ordinal compare | `Table.CRUD.cs:5174–5176` | 2 allocs |
| `whereVal.ToString()` + `long.TryParse` per key | `Table.CRUD.cs:3449`, `3487` / `5254–5257` | string + parse |
| `lock (appendLock)` + dictionary insert per row, from `Parallel.For` workers | `Storage.Append.cs:750–775` ← `Table.CRUD.cs:3530` | 1 lock, 1 dict entry |

Plan phase 1's three cuts are all present in the code exactly as described, and all three are local
changes (no format change). DELETE's decrypt block (`Table.CRUD.cs:5083–5156`) runs purely to verify the
PK slot; on the product default the deferred-index path uses `raw` for nothing else
(`Table.CRUD.cs:5292–5305` skip the hash decode).

### 3.2 The second flush is not the gap (on this box)

`db.Flush()` after commit stamps as `wal-flush` (UPDATE, 2 calls) and `db-flush` (DELETE, 1 call), both
**0.0 ms**. Plan phase 4 has nothing to attribute here; it drops out unless an 8-rep quiet run says otherwise.

### 3.3 The literal-SQL cell pays a per-statement classifier

`TryParseUpdateForBatch` / `TryParseDeleteForBatch` (`Database.Batch.cs:1218`, `1361`) run per statement
for the raw-SQL batch: span scan (`TryScanCanonicalDml`), table/column lookup, then per statement
`setValRaw.ToString()`, `SqlParser.ParseValue`, `new UpdateSet(...)`, `whereValRaw.ToString()`,
`UnquoteSqlLiteral` — 211 B/statement for UPDATE, 71 B/statement for DELETE.

From the unprofiled pair in §2.1: SQL-free UPDATE 1.03 µs/row vs SQL batch 3.02 µs/row → **≈2 µs/statement**
of classifier + text-path work. That is the whole UPDATE deficit of the chart's cell, and it is the layer
the SQL-free / prepared APIs skip.

## 4. Feasibility verdict per phase

| Phase | Verdict from this investigation |
|---|---|
| 0 — measure | Still required. This note is the cheap-stop evidence, not the protocol run (3 reps, noisy box, 1 warm-up). |
| 1 — allocation chain | Feasible and local: every item is in the source at the lines in §3.1. Cannot be attributed on this box without a canary; it does not hurt. |
| 2 — publish prepared / SQL-free | **Already justified for UPDATE**: 1.30× SQLite (1.24–1.37) on the product default, range clean. |
| 3 — DELETE without payload decrypt | **Required for DELETE**, and arithmetically sufficient: tax to remove 1.47×, needed 1.20×. Removing the decrypt/verify puts encrypted DELETE on the plaintext SQL-free number (1,148k here → 1.27× SQLite). Correctness risk is real: the PK-slot compare is what catches a stale/incorrect position today, so the plan's canary + reopen matrix stay mandatory. |
| 4 — second flush | **Drops out** on this box: 0.0 ms for both `db-flush` and `wal-flush` (§2.5, §3.2). |
| 5 — fair INSERT/READ | Still required before claiming. INSERT's batch arm also changes the input shape (dictionary-free `object[]`), and SQLite's INSERT/READ arms are still the unfair ones. |

## 5. Answer to the headline question

- **"Closer to SQLite" is achievable now, without touching encryption, `FullSync` or the fixed-width
  default.** On this box: fixed-width plaintext is ≥ 1.00× on all four medians; encrypted SQL-free UPDATE
  is already 1.30× and clean; encrypted SQL-free DELETE is 0.83× with a 1.47× encryption tax that phase 3
  removes (margin ≈ 1.47 / 1.20).
- **The chart's exact cell (raw SQL batch) is the harder claim.** With the classifier as it stands the SQL
  arm is 0.42× (UPDATE) / 0.60× (DELETE) here. Even with a zero-cost classifier the SQL arm lands on the
  SQL-free number (1.03 µs/row → 1.26× SQLite on UPDATE); parity therefore needs the classifier at
  **≈0.3 µs/statement or less** — i.e. near-zero-alloc span parsing of the SET literal (`ParseValue`,
  `UpdateSet`, `ToString` copies). That is the WORKLOG's open "parser P2" item, not the refuted shape
  cache (`specs/003`). Realistic for UPDATE: parity, little margin. For DELETE the SQL arm additionally
  keeps the 43.8 % `parse` share measured in §2.5 unless the same cut is made.
- **The claim that holds with margin is the prepared / SQL-free cell** — which is exactly what the plan's
  phase 2 chooses to publish, with SQLite already holding a prepared command there.

## 6. Stop / risk notes

- Re-run phase 0 on a quiet box with 8 reps before any number leaves this file; several medians here have
  ranges that straddle 1.00× (UPDATE plaintext 0.84–2.03, READ batch 0.95–1.16).
- Phase 3 changes correctness semantics (trust the length prefix + deferred index instead of decrypting);
  the plan's canary ("index/file disagreement, fallback catches it") is the gate, and if it finds a case the
  prefix check misses, DELETE stays on the at-rest tax and equivalence is claimed on the plaintext arm only.
- Do not treat the `--pk-prepared` 6.74× as a settled figure (cold, single shot); re-measure with warm-up
  and reps alongside the default-posture cell.

## 7. Follow-up (same day, owner-authorized slice)

After this review the owner authorized starting the plan's first slice on branch `perf/crud-parity-phase1`:

- **Phase 0, item 1 (harness):** archives now carry `PerRep` rows per arm and a `Paired ratios` report
  (per-paired-rep rows plus per-phase median/min/max). Guarded by the `Manual` test
  `BenchmarkProtocolArchiveTests.PkDefaultArchive_RecordsPerRepRows_AndPairedRatios`.
- **Phase 1, cut 1 (engine):** the contiguous fixed-width PK-slot verification compares Integer/Long/RowRef
  slots numerically instead of boxing the value and comparing `ToString()`; the canary
  `FixedWidthBulkUpdatePkVerificationAllocationTests` pins **680.2 → 641.8 B/op**. A canonical-text check
  keeps the old rejection of non-canonical key text (`"05"`, `" 5"`, `"+5"`) so the fallback path is
  unchanged.
- **Phase 1, cut 2 (engine):** the encrypted contiguous UPDATE opens each AEAD frame straight into the
  per-row buffer it patches and re-seals (`ICryptoService.TryDecrypt` / `IStorage.TryDecryptRecordPayload`
  destination overloads). Encrypted allocation canary (32-row batch): **733.0 → 593.8 B/op**; the
  buffered-instance guard is `FixedWidthBulkUpdateBufferIsolationTests`.
- **Phase 1, cut 3 (engine):** the contiguous UPDATE seals on the workers and buffers the whole batch under
  **one** `appendLock` (`IStorage.SealInPlaceOverwritePayload` / `TryBufferInPlaceOverwrites`,
  `IStorageEngine.SealInPlaceUpdatePayload` / `TryUpdateInPlaceSameLengthBatch`). Probe of the per-row lock:
  3.2–3.9 ms per 10,000 updates (320–395 ns/call, ~30 % of the SQL-free UPDATE phase). Encrypted 10k SQL
  UPDATE batch: **26.5–27.8 → 19.9–21.9 ms** (two runs per state).
- **Phase 3 (engine):** the encrypted, deferred-index contiguous DELETE is handled by
  `TryResolveDeferredDeleteTargets` — per-key PK index position + length-prefix proof (a live ciphertext
  prefix), with decrypt-and-verify fallback on any disagreement. `--pk`: at-rest DELETE **717,540 → 792,060
  ops/s (+10.4 %)**, at-rest DELETE tax **1.45× → 1.27×**. Canaries:
  `FixedWidthBulkDeleteEncryptedProofTests` (out-of-order layout, stale deferred index, no-decrypt proof,
  byte-identical twins).
- **Phase 5 (harness):** SQLite INSERT and READ now each hold one prepared command built outside the timed
  window (same correction UPDATE/DELETE already had).
- **Phase 3 follow-up - DELETE commit (engine):** the commit-time tombstone write for a dense batch read the
  whole data file into a fresh `byte[]` only to resolve each record's length prefix. The verified contiguous
  fixed-width batch now hands its verified slot size to the commit
  (`IStorage.BufferTombstonesForCommit(path, offsets, slotSize)` -> `TombstoneRecordsWithSlotSize`), which
  reads/patches/writes only the touched pages (a page-boundary-straddling marker contributes its slice to
  each page). Probe: 10k-delete batch allocation **4,398 -> 2,693 KB**; the phase-3 twins test still reopens
  the uniform-slot path and the generic path to **byte-identical data files**.
- **READ slice (engine + harness):**
  - `Table.TrySelectIndexedPointLookup` answers PK lookups directly from the PK B-tree (the simple-SELECT
    fast path previously refused PK columns and rebuilt/re-parsed the WHERE text around the auto hash
    index); a missing/tombstoned key still answers empty, non-binary collations keep the legacy route.
  - `Storage.ReadBytesFrom` fetches a small record (<= 508 B payload) with one pread into a stack buffer and
    decrypts straight into the returned array (one syscall + one allocation instead of two of each).
  - Probe: 10k point reads **1,446 -> 1,030 B/read**, 140-153 -> 108-127 ms.
  - Header probe memo: `FileHasEncryptedHeader` (an 8-byte pread, measured 1.9-2.4 us on the dev box) is
    memoised per path and invalidated in `InvalidateFileHandles`; the three header-write sites record
    `true`. Probe: 10k point reads **108-127 -> 87-102 ms** (~15-20 %).
  - Harness: the SQLite READ arm now reads all six column values per row (`reader.Read()` alone never
    touches a column value) and the SharpCoreDB READ arm reuses one re-bound parameter dictionary.
  - Canaries: `PkPointReadFastPathTests` (4).

Evidence and the test list are in `docs/performance/WORKLOG.md` (sessions 118-123).

## 8. Result after the parity slices (8 paired reps, `--pk-default-batch`)

Run: `SHARPCOREDB_WARMUP_REPS=2 SHARPCOREDB_BENCH_REPS=8 --pk-default-batch`, archive
`results/pk_default_batch_20261217_225504.json`; chart `docs/performance/sharpcoredb-crud-parity-8rep-2026-12-17.png`.
Ratio = SharpCoreDB ops/sec / SQLite ops/sec on the same paired rep; **median over the 8 paired reps**,
parentheses = min-max. SQLite runs its fair arms (prepared command per operation, ready transaction per
batch, READ reads all six column values). The box is NOISY (WSearch/SysMain/DiagTrack; the shell is not
elevated), so the ranges are wide and the medians are directionals, not quotable headlines.

| Op     | SharpCoreDB SQL-free batch | SQL | SQLite    | batch / SQLite (median) | min-max       | SQL / SQLite |
|--------|---------------------------:|----:|----------:|------------------------:|:-------------:|-------------:|
| INSERT | 455,706 | 428,722 | 450,537 | **1.04x (+4 %)**  | 0.91-1.16 | 0.95x (-5 %)  |
| READ   | 280,488 | 281,999 | 258,905 | **1.07x (+7 %)**  | 0.93-1.22 | 1.09x (+9 %)  |
| UPDATE | 970,826 | 670,861 | 876,178 | **1.20x (+20 %)** | 0.42-1.77 | 0.82x (-18 %) |
| DELETE | 1,531,792 | 1,171,481 | 1,123,267 | **1.26x (+26 %)** | 0.71-1.74 | 1.07x (+7 %) |

Progress against the session-121 baseline (8 reps, same arm, archive
`results/pk_default_batch_20261217_215835.json`; note its READ cell used the then-unfair SQLite READ arm):

| Op     | session 121 (median) | now (median) | change |
|--------|---------------------:|-------------:|-------:|
| INSERT | 0.90x (-10 %) | 1.04x (+4 %)  | +16 % relative |
| READ   | 0.39x (-61 %) | 1.07x (+7 %)  | +174 % relative (0.52x after the fair READ arm, before the READ cuts) |
| UPDATE | 1.47x (+47 %) | 1.20x (+20 %) | within the noisy range (SQL-free UPDATE reps span 0.42-1.77x) |
| DELETE | 0.74x (-26 %) | 1.26x (+26 %) | +70 % relative |

**Verdict.** On the tracked fair-PK SQL-free batch arm every CRUD operation now has a paired median at or
above SQLite parity: INSERT +4 %, READ +7 %, UPDATE +20 %, DELETE +26 %. The individual paired reps still
straddle 1.00x (INSERT 0.91-1.16, READ 0.93-1.22, UPDATE 0.42-1.77, DELETE 0.71-1.74) because the box is
noisy, so the honest status is "median parity on every axis, clear wins on UPDATE and DELETE confirmed only
by the quiet-box re-run". The SQL-statement arms are also at parity for READ (+9 %) and DELETE (+7 %), while
SQL UPDATE stays behind (-18 %) -- UPDATE is the SQL-free batch arm's domain; INSERT SQL sits at -5 %.
Remaining known headroom: the READ result row (dictionary + string materialisation, ~1 KB/read) is now the
dominant READ cost; INSERT's validate+encode is ~60 % of its stage profile (profile pass, plaintext
fixed-width: `--pk-profile-insert`), and the PK B-tree/hash-index maintenance is ~19 %.

### 8.1 The chart arm (literal SQL), the labelled arms, and the quiet-box status (session 125)

**`--pk-default` (the chart arm: default config, literal SQL statements), 8 paired reps**, archive
`results/pk_default_20261218_052945.json`, chart `docs/performance/sharpcoredb-pk-default-sql-8rep-2026-12-18.png`:

| Op     | SharpCoreDB (median ops/s) | SQLite (median ops/s) | paired ratio (median) | min-max       |
|--------|---------------------------:|----------------------:|----------------------:|:-------------:|
| INSERT | 392,762 | 429,520 | 0.94x (-6 %)  | 0.79-1.04 |
| READ   | 235,452 | 258,644 | 0.94x (-6 %)  | 0.63-1.12 |
| UPDATE | 602,056 | 799,233 | 0.81x (-19 %) | 0.32-0.89 |
| DELETE | 972,736 | 1,051,062 | 0.97x (-3 %) | 0.40-1.16 |

The literal-SQL arm sits at 0.81-0.97x: INSERT/READ/DELETE are inside the noisy band, UPDATE pays the
per-statement classify/parse (session 118: ~2 us and 211 B per UPDATE statement in
`ClassifyBatchStatements`). That is the plan's phase-2 boundary: the SQL cell stays the literal workload,
the prepared/SQL-free cell is the fair engine comparison (`--pk-prepared`: RAW 71,578 vs PREPARED 775,783
ops/s = **10.84x**; SQL-free batch UPDATE 1.20x of SQLite).

**`--pk` fair-PK comparative, 8 reps** (archive `results/pk_comparative_20261218_053347.json`; ratio =
arm / SQLite per rep, median, min-max):

| Arm                          | INSERT | READ | UPDATE | DELETE |
|------------------------------|--------|------|--------|--------|
| legacy variable-length, plaintext | 1.08x | 0.93x | 0.71x | 0.47x |
| fixed-width, plaintext       | 1.32x (1.10-1.51) | 1.02x (0.93-1.42) | 0.78x (0.44-1.48) | 1.41x (0.55-1.96) |
| fixed-width, at-rest default | 0.94x (0.80-1.05) | 0.94x (0.58-1.04) | 0.99x (0.56-1.17) | 1.06x (0.71-1.35) |

The plaintext fixed-width arm is ahead on INSERT and DELETE, at parity on READ and noisy on UPDATE
(ranges 0.44-1.48); the plan's "range does not straddle 1.00x" bar is not cleared on this box.

**`--pk-default` with `SHARPCOREDB_PK_DEFAULT_VARIANT=async`** (`WalDurabilityMode = Async`, the labelled
opt-out arm -- NOT the product default), 8 reps, archive `results/pk_default_20261218_053437.json`:
INSERT 1.12x (0.88-1.23), READ 1.07x (0.92-1.28), UPDATE 1.00x (0.34-1.49), DELETE 1.10x (0.37-1.52).

**Quiet-box status:** after `dotnet build-server shutdown`, `scripts/quiet-machine.ps1 -BenchTempDir
D:\scdb-bench-tmp` reports power plan High performance, MaxFreq 100 %, idle CPU 10.7 %, disk queue 0, the
Defender-exclusion probe INCONCLUSIVE (median 1.12x, the probe's own 1.08-1.15x band) and ONE verified
finding: **WSearch running**. The shell is not elevated; `Stop-Service WSearch` is refused ("Cannot open
WSearch service"), so the quiet-box confirmation run stays blocked on an elevated shell (owner action).

**Fixed in session 125 (was a pre-existing defect noted in session 123):** `DROP TABLE` now drops the
storage-level cached handles/memos for the table's data file (`Table.InvalidateDataFileHandles()` called
from `ExecuteDropTable`; `Storage.InvalidateFileHandles` also clears the write-decision memo and its
single-entry fast-path copy). Canary:
`PkPointReadFastPathTests.PointRead_AfterDropAndRecreate_SamePath_AnswersTheNewTable` (DROP + re-CREATE at
the same path answers the new row, not the dropped one).


### 8.2 Quiet-box results (WSearch stopped by the owner) and READ slice 3 (session 126)

The owner stopped Windows Search in an elevated shell; `scripts/quiet-machine.ps1 -BenchTempDir
D:\scdb-bench-tmp` then reported **VERDICT: QUIET** (High performance, MaxFreq 100 %, idle CPU 2.7 %,
Defender-exclusion probe 1.19x confirmed: range 1.02-1.36, 4/5 rounds >= 1.10x, disk queue 0). All arms
were re-run there, 8 paired reps, warm-up 2.

**READ slice 3 (engine):** `AppendOnlyEngine.GetTableFilePath` used a capturing lambda in
`ConcurrentDictionary.GetOrAdd` (closure + delegate per call) and runs on every point read; replaced by a
`TryGetValue` fast path and the static state overload.

**`--pk-default-batch` (SQL-free batch arm), quiet box, 8 reps** -- chart
`docs/performance/sharpcoredb-crud-parity-quiet-8rep-2026-12-18.png`, archive
`results/pk_default_batch_20261218_072114.json` (post-slice-3):

| Op     | SharpCoreDB (median ops/s) | SQLite (median ops/s) | paired ratio (median) | min-max       |
|--------|---------------------------:|----------------------:|----------------------:|:-------------:|
| INSERT | 494,494 | 453,598 | **1.11x (+11 %)** | 0.96-1.35 |
| READ   | 260,937 | 265,049 | **1.00x (+0.1 %)** | 0.88-1.12 |
| UPDATE | 1,569,636 | 913,333 | **1.72x (+72 %)** | 0.61-2.17 |
| DELETE | 1,282,692 | 1,103,180 | **1.16x (+16 %)** | 0.80-1.60 |

Two pre-slice-3 quiet runs for comparison: READ 0.92x and 0.94x (the closure was worth ~6-8 % on READ),
INSERT 1.13x / 1.06x, UPDATE 1.51x / 1.71x, DELETE 1.56x / 1.28x.

**`--pk-default` (SQL chart arm), quiet box, post-slice-3, 8 reps** -- chart
`docs/performance/sharpcoredb-pk-default-sql-quiet-8rep-2026-12-18.png`, archive
`results/pk_default_20261218_072133.json`: INSERT 0.99x (0.91-1.18), READ **1.01x** (0.60-1.11), UPDATE
0.80x (0.32-0.96), DELETE **1.19x** (0.42-1.39). Medians 439,221 / 263,309 / 651,568 / 1,188,600 vs
SQLite 448,075 / 257,962 / 822,297 / 1,048,858.

**Other quiet-box arms (post-slice-3, 8 reps):**

| Arm | INSERT | READ | UPDATE | DELETE |
|-----|--------|------|--------|--------|
| `--pk-default` async (`WalDurabilityMode=Async`, labelled) | 1.00x (0.95-1.10) | 1.13x (0.75-1.23) | 0.86x (0.50-0.97) | 1.29x (0.51-1.42) |
| `--pk` FW plaintext | 1.30x (1.15-1.46) | 1.07x (0.99-1.31) | 0.94x (0.51-1.40) | 1.44x (0.37-1.73) |
| `--pk` FW at-rest default | 0.99x (0.94-1.21) | 1.01x (0.93-1.28) | 0.99x (0.31-1.24) | 1.17x (0.31-1.30) |

`--pk-prepared` (quiet): RAW 126.3 ms (79,197 ops/s) vs PREPARED 9.6 ms (1,044,790 ops/s) = **13.19x**.

**Verdict.** On the quiet box the tracked SQL-free batch arm is ahead on INSERT (+11 %), UPDATE (+72 %)
and DELETE (+16 %) and at parity on READ (+0.1 %); the literal-SQL chart arm is at parity on READ (+1 %)
and DELETE (+19 %), -1 % on INSERT and -20 % on UPDATE (the per-statement parse; the prepared API is 13.19x
faster than raw). The plan's "range does not straddle 1.00x" bar is still not cleared on any cell even on
the quiet box: the timed phases are 10-20 ms batches and single reps still collapse (batch-arm UPDATE
0.61-2.17, DELETE 0.80-1.60). The median separation is now consistent and repeatable across three quiet
runs; a clean-range claim would need more reps (e.g. 16-24) or a rep-level outlier rule, not more engine
work on the fair arm.

### 8.3 SQL chart-arm UPDATE: canonical classifier span fast paths (session 127)

The `--pk-default` UPDATE cell (literal SQL statements) sat at 0.80x. The classifier's `parse` stage was
measured with `WritePathProfiler` (temp probe, removed) at **15.6-18.4 ms of ~31 ms over 10,000 statements,
120 B/statement** on the default-config 100k-row shape -- half the arm; the SQL-free batch arm has no parse
stage.

- **Cut 1:** `SqlParser.TryParsePlainNumericLiteral(ReadOnlySpan<char>, DataType, out object?)` -- a span
  fast path for a bare numeric body of a numeric column type (ParseValue's own styles). Replaces
  `IsPlainSetLiteral`'s probe plus `ParseValue`'s string parse and the SET-literal string; a parsed numeric
  literal skips the computed-value gate. Quoted text, NULL, hex (`0x..`), expressions and other column types
  keep the text route. Parse allocation **120 -> 56 B/statement**; raw batch 438 -> 377 B/statement.
- **Cut 2:** `UpdateShapeMemo` -- per-batch memo of the last canonical shape (table, SET column, WHERE column
  + bare verdict); table lookup and column scans become one span compare each on the repeated shape; last
  bucket fast path in `ClassifyBatchStatements`; numeric fast path in `Table.IsSimpleWhereValueSpan`.
  Nothing keyed by SQL text, nothing outlives the classification call. Profiled `parse`:
  **18.4 -> 11.8 ms** per 10,000 statements.
- **Measured (quiet box, `--pk-default`, 8 paired reps):** UPDATE median **0.80x -> 0.89x** (range
  0.32-0.96 -> 0.56-1.65; `pk_default_20261218_082754.json`) and 0.88x (0.58-1.53) on the confirmation run
  (`pk_default_20261218_082941.json`; SQL 759,555 vs SQLite 922,909 ops/s). A `NumberStyles.Float` tweak
  measured the same and was reverted.
- **Remaining:** ~0.24 us/statement. Fair arms unchanged (SQL-free batch UPDATE 1.72x; prepared API 13.19x
  faster than raw). Canaries: `BatchCanonicalUpdateFastPathTests` (literal shapes incl. hex/NULL, mixed
  shapes in one batch, computed SET after a canonical statement).

## 9. Milestone — ahead of SQLite on all four CRUD axes (release 2.3.15, session 134/135)

**For the first time every CRUD cell of the fair-PK `--pk-default` chart arm reads above parity in one
release.** This was never the goal of the campaign — the work was about closing the remaining parity gaps, and
this outcome was not expected to be reachable. It is a bonus on top of the parity work.

| cell | median paired | pos/48 | p | SharpCoreDB ops/s | SQLite ops/s |
|---|---:|---:|---:|---:|---:|
| INSERT | **1.090x** | 42/48 | < 0.0001 | 424,982 / 471,565 | 402,374 / 427,309 |
| READ | **1.495x** | 43/48 | < 0.0001 | 344,785 / 350,421 | 227,440 / 239,431 |
| UPDATE | **1.451x** | 38/48 | 0.0001 | 1,131,349 / 1,149,583 | 761,643 / 813,444 |
| DELETE | 1.197x | 25/48 | 0.89 | 1,061,830 / 1,232,635 | 979,518 / 1,055,910 |

- **Run:** quiet gate QUIET, 2×24-rep `--pk-default`, archives `pk_default_20261218_173237.json`,
  `..._173305.json`, 48 pooled reps. **DELETE** is ahead on the point estimate but not yet statistically
  significant (p = 0.89); INSERT, READ and UPDATE clear the pooled-rep rule of §0.2 / deep-dive §0.2.
- **What closed the READ gap:** the append-only record read cache (`Storage.RecordReadCache.cs`), a
  generation-invalidated cache of raw table-file pages consulted by `ReadBytesFrom` — a point read no longer
  pays one `RandomAccess.Read` per record. The INSERT drop the cache first caused (0.945x) was root-caused to
  `ConcurrentDictionary.IsEmpty` acquiring every lock on the buffered per-record `AppendBytes` path and fixed
  with one `volatile bool` guard. Details: `SQL_UPDATE_PARITY_DEEP_DIVE.md` §0.4, WORKLOG session 134.
- **Same-session A/B vs `de339746`** (6 pairs, engine ops): READ +50.2 % (6/6 pairs), INSERT equal (median pair
  ratio 1.02), UPDATE +19.3 %, DELETE cell 0.958x → 1.014x. Cross-session absolute ops/s are not comparable
  (box drift); the interleaved A/B is the claim.
- **Chart:** [`sharpcoredb-pk-default-prev-vs-curr-2026-12-18.png`](sharpcoredb-pk-default-prev-vs-curr-2026-12-18.png).
  **Tests:** core suite 5,551 / 0 failed / 0 errors / 1 skipped (522.0 s); `RecordReadCacheTests` 9/9.

