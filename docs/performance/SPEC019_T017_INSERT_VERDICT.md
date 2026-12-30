# Spec 019 — T017 INSERT paired A/B verdict

**Task:** T017 (#1130), epic #1116, spec `019-sqlite-performance-parity`.
**Date:** 2026-12-30.
**Commit measured:** `cb43cc98` (T013 PK hash-index removal, T014 batch key-slice/capacity, T015 validation
plan; T016 design note only, no code).
**Quiet gate:** **NOISY (exit 1)** — balanced power plan, Defender exclusion probe inconclusive/ineffective,
`WSearch` running (elevation needed), idle build servers shut down via `-Apply` before the run. All numbers
below are **provisional** under [`MEASUREMENT_PROTOCOL.md`](MEASUREMENT_PROTOCOL.md); same-run SQLite ratios
only, 24 pooled interleaved paired reps, no slow reps dropped.

## 1. Commands and archives

```powershell
$env:SHARPCOREDB_BENCH_TEMP = 'D:\scdb-bench-tmp'
$env:SHARPCOREDB_BENCH_REPS = '24'
$exe = 'tests\benchmarks\SharpCoreDB.Benchmarks.Comparative\bin\Release\net11.0\SharpCoreDB.Benchmarks.Comparative.exe'
& $exe --pk-default                 # 24 interleaved paired reps
$env:SHARPCOREDB_BENCH_REPS = '8'
& $exe --pk-default-batch           # SQL-free batch arm, 8 reps
& $exe --pk-profile-insert          # stage profile (T013/T015 evidence)
```

New append-only archives:

- `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/pk_default_20261230_112437.json` — **24 paired
  reps**, `--pk-default`.
- `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/pk_default_batch_20261230_113248.json` — 8 reps,
  `--pk-default-batch`.

## 2. Fair-PK product default — `--pk-default`, 24 paired reps

| Operation | SharpCoreDB median ops/s | SQLite same-run median ops/s | Paired median ratio (min–max) | Two-sided sign test | Verdict |
|---|---:|---:|---:|---:|---|
| **INSERT** | **753,440** | **583,548** | **1.31x (1.02–1.49)** | **p = 1.19e-7 (24/24)** | **≥1.15x target achieved provisionally** |
| READ | 570,929 | 509,271 | 1.18x (0.47–2.31) | p = 0.064 (17/24) | undecided |
| UPDATE | 1,071,248 | 1,407,083 | 0.97x (0.20–1.90) | p = 0.307 (9/24) | undecided |
| DELETE | 2,639,636 | 1,751,773 | 1.55x (0.31–4.30) | p = 0.0066 (19/24) | provisional lead, wide/noisy range |

Baseline of record (8 paired reps): INSERT **1.07x (0.96–1.19)**, READ 0.90x (0.44–1.14), UPDATE 1.35x
(0.84–1.76), DELETE 1.97x (1.36–2.77). The INSERT paired median moved from 1.07x to **1.31x**, every one of
the 24 reps was >1.00x (range 1.02–1.49), and the two-sided sign test is significant (p ≈ 1.2e-7). The
acceptance target **≥1.15x with p<0.05** is met on this NOISY box **provisionally**; a QUIET 24-rep confirmation
is still required before calling it a final claim. UPDATE/DELETE ranges still straddle 1.00x / are noisy, so
no side-effect claim is made for those cells (T018/T021 will measure them).

## 3. Engine allocation, B/row and stage profile

- `--pk-profile-insert` (plaintext fixed-width, 100k rows, 10 batches):
  - hash-index **45.8 → 26.5 ms**, **16.1 → 8.1 MB**; index-maint 87.6 → 58.2 → 70.1 ms (noisy single rep);
  - `validate` 214.6 → 152.3 ms, **`validate-only` 93.3 → 36.3 ms** (14.8% → 8.2%),
    `encode` ~103–117 ms (not yet touched by T016, design only);
  - engine allocation **453 → 368 B/row** (plaintext fixed-width; gen0 4; overflow arena 0).
- `--pk-default` at-rest diagnostic: engine allocation **621 → 536 B/row**, gen0 5, data file 14.4 MB,
  overflow arena 0 B. The remaining at-rest per-row allocation is dominated by per-record ciphertext and row
  encoding; T016 (owner-gated, not implemented) proposes the span/packed-buffer path for the encode arrays.

## 4. Companion SQL-free batch arm — `--pk-default-batch`, 8 reps

| Metric | Batch/SQLite median (range) | SQL/SQLite median (range) |
|---|---:|---:|
| INSERT | 1.07x (1.00–1.93) | 1.21x (1.02–1.79) |
| READ | 0.94x (0.39–1.75) | 1.13x (0.52–1.67) |
| UPDATE | 2.06x (1.31–2.50) | 1.08x (0.31–2.02) |
| DELETE | 1.73x (0.98–3.19) | 1.96x (0.53–3.37) |

Baseline companion batch arm was 0.98 / 0.99 / 1.45 / 1.66 (batch/SQLite). The INSERT SQL arm improved to
1.21x (provisional); READ remains undecided; slow reps kept in the archive. The batch mode's SQL vs batch
difference is the input-shape/API effect (array vs dictionary), not a separate code path for READ.

## 5. R7/R8 state checklist and rails

- PK uniqueness/lookup/update/delete/reopen, DROP INDEX, explicit-index and composite-PK canaries: green
  (`PkAutoHashIndexRemovalTests`, `HashIndexAutoCreationGateTests`, `HashIndexBatchTests`,
  `InsertBatchValidationParityTests`, `HashIndex*`, `IndexUsageAndRedundancyTests`, constraint/generated tests —
  see commit messages and WORKLOG).
- No on-disk format change; no encryption/WAL/durability/default weakening; no public API change; no
  `priority:p1`/`bug` label; old archives untouched (only new files added).
- Still to run before epic closure (T030): full core suite, coverage floor, ApiCompat, QUIET confirmation and
  SonarCloud branch/PR gate (branch not yet pushed/analyzed).

## 6. Verdict

**INSERT target ≥1.15x p<0.05: achieved provisionally** (1.31x median, 24/24 positive, p=1.19e-7, NOISY box —
same-run SQLite only, no single-rep claim). B/row dropped on both plaintext and at-rest sides. T016 remains
design-only / owner-gated. UPDATE/DELETE remain undecided in this paired run; the next phase is US4
(T018 at-rest tax and second-flush attribution → T019/T020 → T021 verification).
