# Spec 019 — T021 UPDATE/DELETE paired A/B verdict

> **Later-session follow-up:** an afternoon rerun exposed a T025 per-record cache-invalidation regression that
> made UPDATE/DELETE slower than this morning verdict; it was fixed in `469ee272` and restored to the pre-T025
> control (UPDATE 1.085x, DELETE 1.790x paired medians). This file remains the dated T021 verdict record; see
> [`SPEC019_T025_RECORD_READ_CACHE.md`](SPEC019_T025_RECORD_READ_CACHE.md) §5 and
> [`docs/manual/performance.md`](../manual/performance.md) §7.14 for the final status.

**Task:** T021 (#1134), epic #1116, spec `019-sqlite-performance-parity`.
**Date:** 2026-12-30. **Commit measured:** `4f0925bb` (T019 encrypted UPDATE scratch/span sealing; T020
audit only, existing phase-3 delete proof retained). **Quiet gate:** **NOISY (exit 1)** — balanced power
plan, `WSearch`/`SysMain`/`DiagTrack`, idle build servers, non-elevated shell. All numbers **provisional**;
same-run SQLite ratios only, no slow reps dropped, old archives untouched.

## 1. Archives and commands

```powershell
$env:SHARPCOREDB_BENCH_TEMP = 'D:\scdb-bench-tmp'
$env:SHARPCOREDB_BENCH_REPS = '24'; & $exe --pk-default    # 24 interleaved paired reps
$env:SHARPCOREDB_BENCH_REPS = '16'
$env:SHARPCOREDB_PK_AB_ARM_A = 'plain'; $env:SHARPCOREDB_PK_AB_ARM_B = 'tuned'; & $exe --pk-ab
$env:SHARPCOREDB_BENCH_REPS = '3'; & $exe --pk
```

Append-only archives:

- `results/pk_default_20261230_114138.json` — 24 paired reps (`--pk-default`).
- `results/pk_ab_plain_tuned_20261230_114010.json` — 16 paired reps (plain vs at-rest, T019 code).
- `results/pk_comparative_20261230_114203.json` — 3-rep tuned layout context.
- T018 flush-attribution profiles (`SPEC019_T018_AT_REST_TAX_VERDICT.md`).

## 2. Fair-PK product default — `--pk-default`, 24 paired reps

| Operation | SharpCoreDB median | SQLite same-run median | Paired median (min–max) | Sign test | Verdict |
|---|---:|---:|---:|---:|---|
| INSERT | 532,015 | 464,627 | 1.17x (1.02–1.42) | 24/24, p≈0 | provisional regression check OK |
| READ | 418,175 | 383,936 | 1.08x (0.60–1.94) | 14/10, p 0.54 | undecided |
| **UPDATE** | **1,284,290** | **908,760** | **1.44x (0.46–2.45)** | **18/6, p 0.0227** | **median ≥1.00x provisionally** |
| **DELETE** | **2,269,168** | **1,180,289** | **1.95x (0.32–3.37)** | **23/1, p≈0** | **median ≥1.00x provisionally** |

Baseline of record (8 reps): UPDATE 1.35x (0.84–1.76), DELETE 1.97x (1.36–2.77). Both UPDATE and DELETE paired
medians are **≥1.00x** in this 24-rep pool (UPDATE 1.44x, sign p=0.023; DELETE 1.95x, 23/24 positive), but the
min–max ranges still include slow-tail reps, so the claim is **provisional on the NOISY box**, not a final
QUIET-confirmed win.

**Slow-tail shape (UPDATE):** 5 of 24 SharpCoreDB reps below 700k ops/s (412k–572k) vs 3 of 24 SQLite reps
below 700k; the sorted paired ratios include 0.46, 0.61, 0.61, 0.92–0.98 on the slow side and 1.11–2.45 on
the fast side. **DELETE:** 1 of 24 SharpCoreDB reps below 700k (389k) vs 0 SQLite; paired ratios 0.32 then
1.05–3.37. Slow reps are kept; the tails are real and not dropped.

## 3. At-rest vs plaintext — `--pk-ab`, 16 paired reps (A=plain fixed-width, B=at-rest fixed-width)

| Phase | A median | B median | B/A median (range) | Sign test |
|---|---:|---:|---:|---:|
| INSERT | 643,592 | 530,256 | 0.83x (0.63–1.20) | 1/15, p 0.0005 |
| READ | 277,816 | 371,254 | 1.30x (0.58–1.98) | 14/2, p 0.0042 |
| UPDATE | 1,087,728 | 956,520 | 1.11x (0.38–2.48) | 9/7, p 0.80 |
| DELETE | 3,685,132 | 2,423,396 | 0.58x (0.11–4.26) | 5/11, p 0.21 |

T018's adjacent 16-rep run had UPDATE B/A 0.76x (0.21–2.71) and DELETE 0.51x (0.11–3.47) — the drift between
two 16-rep pools on this NOISY box (UPDATE 0.76x → 1.11x) is itself the clearest evidence that the paired
at-rest tax is noisy/bimodal and must be confirmed QUIET. Both encrypted and plaintext sides are reported
side by side; no single-run at-rest claim is made.

## 4. Tuned layout context — `--pk`, 3 reps (arm/SQLite from the harness gaps)

| Arm | INSERT | READ | UPDATE | DELETE |
|---|---:|---:|---:|---:|
| legacy plaintext | 0.68x | 0.85x | 0.61x | 0.72x |
| fixed-width plaintext | 0.68x | 0.84x | **1.16x** | **4.09x** |
| fixed-width at-rest | 0.88x | 1.13x | 0.82x | 1.24x |
| At-rest tax (FW plain → at-rest) | 1.30x | 0.75x | 1.42x | 3.31x |

At-rest UPDATE (0.82x) is the remaining lagging cell on the 3-rep context; DELETE is ahead on both sides.

## 5. Flush attribution and T019/T020 outcome

- T018 profiles: second `db.Flush()` is **0.0 ms** (`db-flush` 0.0, `wal-flush` 0.0); `commit` carries the
  durable cost (UPDATE 9.3→11.9 ms plain→at-rest; DELETE 12.9→16.7 ms), `row-locate` 25.4→28.0 ms UPDATE /
  0.6→7.4 ms DELETE, `engine-write` 3.8→5.8 ms DELETE; `parse` dominates the SQL-statement shape.
- **T019 implemented**: encrypted contiguous UPDATE batch-wide plaintext scratch + span sealing; deterministic
  allocation canary **593.8 → 425.2 B/op** (ceiling 610→440), parallel reopen canary; fixed-width/reopen/format
  /single-file canaries 59/59 green. The paired UPDATE result above is consistent with no regression; the
  deterministic allocation evidence (not the noisy ratio) is the T019 claim.
- **T020 no new code**: existing phase-3 non-decrypt deferred-delete proof (`TryResolveDeferredDeleteTargets`)
  audited; `FixedWidthBulkDeleteEncryptedProofTests` R10 canaries green (35/35 combined proof/delete run);
  mandatory decrypt-and-verify fallback retained.
- Rails: no format/cipher/durability/encryption change; no public API break; no `priority:p1`/`bug` label.
- Remaining before epic closure (T030): full core suite, coverage floor, ApiCompat, QUIET confirmation, Sonar
  gate for the branch/PR. Fixed-width/reopen/format/patch/profiler canaries verified green in this session.
