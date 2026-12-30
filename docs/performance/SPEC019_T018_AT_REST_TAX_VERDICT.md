# Spec 019 — T018 interleaved at-rest tax and flush attribution

**Task:** T018 (#1131), epic #1116, spec `019-sqlite-performance-parity`.
**Date:** 2026-12-30. **Commit measured:** `6b10589a` (T013–T015 + T017 verdict).
**Quiet gate:** **NOISY (exit 1)** — balanced power plan, Defender probe ineffective, WSearch, idle build
servers; non-elevated shell. All numbers provisional under [`MEASUREMENT_PROTOCOL.md`](MEASUREMENT_PROTOCOL.md).
No engine change in this task; no durability/encryption flag changed; no old archives deleted.

## 1. Commands and archives

```powershell
$env:SHARPCOREDB_BENCH_TEMP = 'D:\scdb-bench-tmp'
$env:SHARPCOREDB_PK_AB_ARM_A = 'plain'   # fixed-width plaintext (NoEncryptMode=true)
$env:SHARPCOREDB_PK_AB_ARM_B = 'tuned'   # fixed-width product at-rest (NoEncryptMode=false, at-rest=true)
$env:SHARPCOREDB_BENCH_REPS = '16'
& $exe --pk-ab                           # 16 interleaved A/B reps, A then B per rep
$env:SHARPCOREDB_BENCH_REPS = '1'
& $exe --pk-profile-enc; & $exe --pk-profile-delete-enc
& $exe --pk-profile;     & $exe --pk-profile-delete
```

Archives / raw logs (append-only):

- `results/pk_ab_plain_tuned_20261230_113401.json` — harness summary (median B/A only):
  UPDATE **0.80x**, DELETE **0.51x**, INSERT **0.86x**, READ **1.33x**.
- Per-rep raw log `D:\scdb-bench-tmp\t018-pk-ab-16.log` (ranks below; not a repo archive because it is the
  console log, values transcribed in this note for the per-rep sign test and slow/fast mode shape).
- Profile logs `D:\scdb-bench-tmp\t018-profile-{enc,delete-enc,plain,delete-plain}.log`.

## 2. Interleaved plain (A) vs at-rest encrypted (B), 16 paired reps

Per-rep paired B/A computed from the raw log (median, min–max, two-sided sign test, positives/negatives):

| Phase | A (plain) median ops/s | B (at-rest) median ops/s | B/A median (range) | Sign test | Reading |
|---|---:|---:|---:|---:|---|
| INSERT | 639,502 | 518,304 | **0.86x (0.73–1.10)** | 2 pos / 14 neg, p = 0.0042 | at-rest tax ≈ **1.16x** (median) |
| READ | 261,172 | 363,318 | 1.26x (0.65–2.04) | 14 pos / 2 neg, p = 0.0042 | reverse/noisy; no at-rest tax observed |
| UPDATE | 1,249,592 | 742,578 | **0.76x (0.21–2.71)** | 2 pos / 14 neg, p = 0.0042 | at-rest tax ≈ **1.32x** median, bimodal |
| DELETE | 4,816,878 | 1,681,321 | **0.51x (0.11–3.47)** | 3 pos / 13 neg, p = 0.0213 | at-rest tax ≈ **1.95x** median, wide tails |

Per-rep UPDATE values (A plain → B at-rest, ops/s):
125,439→340,191; 552,034→514,189; 482,041→404,100; 797,651→483,397; 691,735→1,454,608; 1,645,386→1,005,742;
1,295,336→1,287,133; 1,295,890→928,539; 910,945→732,530; 1,800,536→1,491,468; 1,484,758→316,022;
1,788,716→1,471,258; 1,520,195→527,941; 1,050,850→752,626; 1,737,166→1,019,025; 1,203,847→351,271.
The bimodality is real in both arms: A has slow reps at 125k–910k and fast reps up to 1.8M; B has slow reps
at 316k–528k and fast reps 1.0M–1.49M. A single "4.67x tax" is not supported — the median paired tax is
~1.32x for UPDATE and ~1.95x for DELETE, with a wide range (some reps invert: 2.71x, 2.10x).

Per-rep DELETE values (A → B):
212,196→737,370; 972,034→750,170; 1,155,014→757,954; 451,769→753,852; 1,161,426→2,274,381;
5,049,994→2,335,902; 4,830,684→2,465,604; 4,989,024→1,390,279; 1,669,114→1,321,475; 5,171,433→1,779,011;
8,278,145→2,283,574; 5,050,505→2,593,293; 2,458,633→1,583,631; 5,795,757→2,093,407; 5,993,048→2,721,754;
4,803,073→525,842.

The READ direction (at-rest faster) is counter-intuitive and is reported honestly without a claim; it is
provisional and likely reflects path/cache differences under noise (the earlier 3-rep `--pk` table had the
same direction, at-rest 0.89x vs plaintext 0.72x READ arm/SQLite).

## 3. Stage profiles — what the second `db.Flush()` actually costs

`Table.CRUD.cs` harness `RunSharpCoreDBPk` wraps `db.Flush()` inside the timed UPDATE/DELETE window after
`ExecuteBatchSQL`. `ExecuteBatchSQL` already calls `storage.CommitSync()` + `storage.FlushTransactionBuffer()`
under one transaction (`Database.Batch.cs`), and `Database.Flush()` then calls `FlushBatchWalBuffer`, every
`table.Flush()` (which calls the engine's `Flush()` = `FlushTransactionBuffer`), storage provider flush, and
engine `Flush()`. The profile stage `db-flush` measures the whole `Database.Flush()` (plus `wal-flush` inside
it); the harness's own stamp around that call is labelled `WalFlush` in the UPDATE arm.

| Stage (profiled run, 1 rep, 10k UPDATE/DELETE, wall) | UPDATE plain | UPDATE at-rest | DELETE plain | DELETE at-rest |
|---|---:|---:|---:|---:|
| `parse` | 149.5 ms (75.3%) | 144.9 ms (71.8%) | 44.4 ms (71.7%) | 33.7 ms (52.8%) |
| `row-locate` | 25.4 ms (12.8%) | 28.0 ms (13.9%) | 0.6 ms (0.9%) | 7.4 ms (11.6%) |
| `commit` / `commit-overwrites` | 9.3 ms (4.7%) | 11.9 ms (5.9%) | 12.9 ms (20.9%) | 16.7 ms (26.2%) |
| `engine-write` | — | — | 3.8 ms (6.2%) | 5.8 ms (9.0%) |
| **`db-flush`** | **0.0 ms** | **0.0 ms** | **0.0 ms** | **0.0 ms** |
| **`wal-flush`** (incl. harness stamp) | **0.0 ms** | **0.0 ms** | **0.0 ms** | **0.0 ms** |
| `commit-buffer` | 0.0 ms | 0.0 ms | 0.0 ms | 0.0 ms |

Wall clock in those single profile reps: UPDATE 125,467 (plain) / 128,417 (at-rest) ops/s; DELETE 200,669 /
172,923 ops/s. The profiler's stage times are nested/instrumented and exceed the wall time, so the shares
are used for attribution, not as absolute wall times. **Conclusion:** the second `db.Flush()` is *not* a
second real fsync/barrier cost on these measured paths — it measures 0.0 ms (db-flush and wal-flush) because
the transaction was already committed and the transaction buffer already flushed by `ExecuteBatchSQL`; the
durable cost sits in `commit` (storage `CommitSync`) and the at-rest encryption work shows up in
`row-locate`/`engine-write` and `commit` (encrypted overwrite prep/write). No durability flag changed.

## 4. Recommendation for T019 / T020

- **T019 (encrypted contiguous UPDATE per-row buffer allocation): GO.** The at-rest UPDATE tax is real but
  moderate and bimodal (median ~1.32x), and the encrypted profile shows extra time/allocation in
  `row-locate`/`commit` versus plaintext while `db-flush` is zero. Attacking the per-row buffer allocation
  in the encrypted contiguous UPDATE path is justified by the profile; keep exact encrypt/decrypt semantics
  and fallback.
- **T020 (DELETE without payload decrypt with PK-slot proof and fallback): GO for the gated evaluation/design,
  strict correctness first.** At-rest DELETE has a larger median tax (~1.95x) and the encrypted profile shows
  `row-locate` 7.4 ms (vs 0.6 ms plaintext) plus higher `engine-write`/`commit`; avoiding payload decrypt
  when the row can be proven dead from the PK/slot metadata could cut that share. Because it is critical
  correctness, implement only with a proof that the slot/PK identity is authoritative and a safe fallback to
  decrypt-on-any-doubt; if the proof cannot be made airtight, close as not-worth-the-risk with this evidence.
- Do not spend work on the second flush: it is already 0.0 ms in the profile; the remaining costs are parse
  (dominant in this SQL-statement shape), commit, and encryption work. T018 is a measurement task: no engine
  change, no flush changed.
