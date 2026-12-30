# Spec 019 — baseline record and acceptance thresholds

**Task:** T006 (#1119), epic #1116, spec `019-sqlite-performance-parity`.
**Date:** 2026-12-30.
**Status:** **provisional** — the ARM64 reference box is still **NOISY** (see §2), so every number below is quoted
under the NOISY rule of [`MEASUREMENT_PROTOCOL.md`](MEASUREMENT_PROTOCOL.md): same-run SQLite ratios only, paired
interleaved reps, no cross-run absolute comparisons.

## 1. Environment identity

| Item | Value |
|---|---|
| Machine | ASUS Zenbook A16 UX3607OA |
| CPU | Snapdragon X2 Elite Extreme X2E94100 (Qualcomm Oryon), 18 cores / 18 threads, up to 4.8 GHz, ARM64 |
| RAM | 47.6 GB |
| OS | Windows 11 Home, build 10.0.28000, ARM64 |
| Runtime | .NET 11.0.1 / SDK 11.0.101, Release / JIT |
| Engine | AppendOnly (product default) |
| Data dir | `D:\scdb-bench-tmp` (`SHARPCOREDB_BENCH_TEMP`) |
| Starting baseline | SharpCoreDB 2.3.22 (`c8b8bcf0`), branch commit `0b4c6a7a` (spec 019 artifacts merged) |
| Work branch | `mpcoredeveloper-epic-1116-sqlite-perf-parity` |

## 2. Quiet gate

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\quiet-machine.ps1 -BenchTempDir D:\scdb-bench-tmp
```

Verdict: **NOISY (exit 1)** — findings: power plan `Gebalanceerd` (not High performance), Defender path exclusion
ineffective (buffered control/data probe median 1.00x, 1/5 rounds >= 1.10x), `WSearch` / `SysMain` / `DiagTrack`
running, non-elevated shell. `WSearch` needs an elevated shell, so it is recorded as a privilege limitation. All
numbers from this box remain provisional; repeated runs are used to show drift rather than to claim a quiet result.

## 3. Starting baseline (published 2026-12-30 archives, 2.3.22 `c8b8bcf0`)

The 2026-12-30 starting baseline was recorded by the spec 019 research session before any US2 engine change and is
kept in the append-only archive directory `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/`:

| Mode | Archive | Notes |
|---|---|---|
| `--pk-default` (8 paired reps) | `pk_default_20261230_051910.json` | primary fair-PK product-default arm (encrypted at rest) |
| `--pk-default` (3 paired reps) | `pk_default_20261230_051836.json` | earlier 3-rep run |
| `--pk-default-batch` (8 paired reps) | `pk_default_batch_20261230_052715.json` | SQL-free batch, SQL and SQLite arms |
| `--pk` tuned layout A/B | `pk_comparative_20261230_051821.json` | median of 3: legacy / fixed-width plaintext / fixed-width at-rest / SQLite |
| default ladder (context only, not like-for-like) | `comparative_20261230_051800.json`, `comparative_20261230_053339.json` | two runs showing 1.6x machine drift |
| v2.1.0 arm (provider history only) | `comparative_v210_arm64_20261230_053316.json`, `pk_default_v210_arm64_20261230_053408.json` | `e_sqlite3` provider, not comparable to 2.3.22 `sqlite3mc` |

Console-only diagnostics from the same session (the harness writes no JSON archive for these modes):
`--readtest` (SQL 374,263 vs Direct 794,963 ops/s, 2.12x), `--pk-prepared` (raw 221,310 vs prepared 1,628,479
ops/s, 7.36x cold), `--pk-ab` (plain vs tuned interleaved), `--pk-profile*` (stage attribution), and the temporary
READ internals probe.

### 3.1 Fair-PK product default (`--pk-default`, 8 paired reps)

| Operation | SharpCoreDB ops/s | SQLite same run ops/s | Paired ratio (range) | Verdict |
|---|---:|---:|---:|---|
| INSERT | 536,825 | 516,815 | 1.07x (0.96–1.19) | parity, range straddles |
| READ | 378,389 | 419,180 | **0.90x (0.44–1.14)** | weakest cell, straddles; one 207K slow rep |
| UPDATE | 1,277,857 | 975,847 | 1.35x (0.84–1.76) | lead on median, slow-mode reps |
| DELETE | 2,396,989 | 1,221,045 | 1.97x (1.36–2.77) | clean lead |

Companion SQL-free batch arm (`pk_default_batch_20261230_052715.json`): batch/SQLite **0.98x / 0.99x / 1.45x / 1.66x**;
SQL arm 1.01x / 1.02x / 1.52x / 1.98x.

### 3.2 Tuned fixed-width layout A/B (`--pk`, median of 3)

| Arm | INSERT | READ | UPDATE | DELETE |
|---|---:|---:|---:|---:|
| Legacy variable-length plaintext | 617,066 | 290,512 | 893,271 | 663,420 |
| Fixed-width plaintext | 639,119 | 309,422 | 1,749,291 | 4,561,211 |
| Fixed-width at-rest default | 518,438 | **327,329** | 374,750 | 2,501,313 |
| SQLite same run (WAL, `synchronous=NORMAL`) | 496,905 | **404,157** | 1,008,898 | 1,231,254 |

Ratios vs same-run SQLite: plaintext READ 0.77x, at-rest READ 0.81x; at-rest UPDATE medians are bimodal
(873,911 / 374,750 / 346,572 per-rep) and are not a uniform encryption tax.

### 3.3 INSERT profile, engine B/row and READ allocation baseline

- `--pk-profile-insert` (100k rows, plaintext fixed-width): validate 33.6% (validate-only 12.4%, encode 20.2%),
  index-maint 15.7% (hash-index 8.3%), engine-write 6.0%; engine allocation **453 B/row plaintext**,
  **621 B/row at-rest**. The PK table maintains two hash indexes (`id` and `name`) plus the PK B-tree.
- T005 `--read-alloc` baseline on this ARM64 box (100k PK rows, 10k iterations; product-default config):
  `db.ExecuteQuery` **1,872.6 B/op**, `parser.ExecuteQuery(plan)` 1,734.2, `Table.TrySelectIndexedPointLookup`
  1,446.2, `db.FindByPrimaryKey` 854.2, `Table.FindByPrimaryKey` 854.2, `Table.RecordPrimaryKeySeek` **504.0**
  (red canary in `ReadPathAllocationTests` before T007), `db.GetOrAddPlan` 24.0 (harness parameter re-boxing),
  `SqlStatementText.Normalize` 0.0, `SqlScalarExpression.UseConnection` 0.0,
  `ParameterBinder.ThrowIfPositionalUnbound` 0.0.

## 4. Acceptance thresholds (authoritative for US2–US5)

These are the thresholds every later spec 019 task compares against; they mirror
`specs/019-sqlite-performance-parity/contracts/performance-acceptance.md` §4 and the research report.

| Metric | Baseline | Acceptance target | Evidence required |
|---|---:|---|---|
| Fair-PK READ paired ratio (`--pk-default`, quiet) | 0.90x (0.44–1.14) | **≥ 1.00x**, two-sided sign test p < 0.05 over ≥16 pooled interleaved reps | new archive `pk_default_<UTC>.json`, median/range/sign test, both at-rest/plaintext sides |
| Cached SQL point-read allocation (`ReadPathAllocationTests` R1) | ~1,872 B/op | **≤ 1,100 B/op** (stretch ≤ 1,000) | MTP run of `ReadPathAllocationTests` + `--read-alloc` |
| `--readtest` SQL vs Direct gap | 2.12x | material reduction (report exact new gap) | console output + archive note |
| Fair-PK INSERT paired ratio (`--pk-default`, quiet) | 1.07x (0.96–1.19) | **≥ 1.15x**, p < 0.05 | new archive `pk_default_<UTC>.json` (T017) |
| Engine INSERT allocation | 453 B/row plain / 621 B/row at-rest | lower than baseline, no overflow-arena growth; hash-index counts correct | `--pk-profile-insert` diag + `InsertAllocationCanaryTests` |
| Fair-PK UPDATE / DELETE medians | 1.35x / 1.97x (bimodal UPDATE tail) | **≥ 1.00x** medians over ≥16 reps; slow-rep distribution reported | new archive(s) `pk_default_<UTC>.json` (T021) |
| UPDATE/DELETE encrypted cost (`--pk-ab` plain vs tuned) | bimodal fast/slow; second flush in timed window | paired median/range/sign test + flush attribution documented | `--pk-ab` archive/notes (T018/T021) |
| Batch arm (`--pk-default-batch`) | 0.98 / 0.99 / 1.45 / 1.66 | no regression; report side by side | archive `pk_default_batch_<UTC>.json` |
| Correctness / durability | — | reopen round-trip matrix, format compat, fixed-width bulk update/delete/patch, inline value reopen and single-file parity all green; no encryption/WAL/format/default weakening | targeted + regression canary runs |

**Verdict rule:** median paired ratio on the claimed side of 1.00x **and** two-sided sign test p < 0.05 over the
pooled paired reps; publish min–max range; a range spanning 1.00x is reported as undecided/bimodal, never rounded;
slow reps are never dropped; encrypted and plaintext sides are reported side by side; NOISY runs are provisional.

## 5. Reproduction commands

```powershell
# Quiet gate
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\quiet-machine.ps1 -BenchTempDir D:\scdb-bench-tmp

# Build harness (Release, net11.0)
dotnet build tests\benchmarks\SharpCoreDB.Benchmarks.Comparative\SharpCoreDB.Benchmarks.Comparative.csproj -c Release -f net11.0 --configfile NuGet.Config /p:UseSharpCoreDBPackage=false

$env:SHARPCOREDB_BENCH_TEMP = 'D:\scdb-bench-tmp'
$env:SHARPCOREDB_BENCH_REPS = '16'       # final claims: 16-24 pooled paired reps
$exe = 'tests\benchmarks\SharpCoreDB.Benchmarks.Comparative\bin\Release\net11.0\SharpCoreDB.Benchmarks.Comparative.exe'
& $exe --pk-default                       # fair-PK product default (archive pk_default_<UTC>.json)
& $exe --pk-default-batch                 # SQL-free batch arm (archive pk_default_batch_<UTC>.json)
& $exe --pk                               # tuned layout plain / at-rest / legacy / SQLite (pk_comparative_<UTC>.json)
& $exe --readtest                         # SQL vs Direct read diagnostic (console only)
& $exe --pk-prepared                      # raw vs prepared batch diagnostic (console only)
& $exe --read-alloc                       # T005 READ allocation probes (console only)
```

No engine/test code changed for T006; archives are append-only under
`tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/` and were not overwritten. The 2026-12-30 starting
archives remain the baseline of record until a QUIET run is obtained; US2 mixed/after results live in the
T012 verification record and `docs/performance/WORKLOG.md`.

## 6. T012 READ verification record

The after-change 16-rep paired archive and verdict are recorded in
[`SPEC019_T012_READ_VERDICT.md`](SPEC019_T012_READ_VERDICT.md) (provisional on the NOISY box): READ paired median
1.04x (0.75–1.31, sign p 0.45, undecided), allocation canary ≤1,000 B/op, `--readtest` SQL/Direct gap 2.15x
(2.12x baseline, not reduced). T010/T011 remain closed measured-not-needed per that verdict.
