# SharpCoreDB measurement protocol and archive runbook

**Status:** authoritative runbook for spec 019 (`specs/019-sqlite-performance-parity/`) and every child issue of
epic #1116. It consolidates (does not replace) the protocol text in `CRUD_PARITY_PLAN.md`,
`SQL_UPDATE_PARITY_DEEP_DIVE.md` §0.2, `specs/019-sqlite-performance-parity/quickstart.md` and
`specs/019-sqlite-performance-parity/contracts/performance-acceptance.md`. Where wording differs, this runbook and
the acceptance contract are the reference; measured numbers in older reports are never rewritten.

**Goal:** every performance claim in this repository is reproducible by a new contributor without asking the
original author questions, and is quoted honestly (same-run ratios, both encryption postures, NOISY caveats).

## 1. Environment identity (record with every run)

Write these into the run note (and the issue) before starting the measurements:

- **Machine**: model, CPU (Snapdragon X2 Elite Extreme X2E94100 / Qualcomm Oryon, 18 cores / 18 threads up to
  4.8 GHz on the reference box), RAM, OS build and architecture (`Windows 11 Home 10.0.28000 ARM64`).
- **Runtime**: `dotnet --version` (reference `.NET 11.0.1` / SDK `11.0.101`), Release/JIT (not AOT unless stated),
  `AppendOnly` engine unless `--engine=pagebased` is explicitly named.
- **Repository**: `git rev-parse HEAD` (full SHA), branch, worktree path, dirty/clean state.
- **Regime**: the harness prints its own regime banner at startup —
  `REGIME: no SHARPCOREDB_* switches set` or every `SHARPCOREDB_*` override, the SQLite pragma set
  (`journal_mode=WAL, synchronous=NORMAL` unless `SHARPCOREDB_SQLITE_PRAGMAS` changes it) and the data directory.
  Copy the banner verbatim into the archive note.
- **Data directory**: `SHARPCOREDB_BENCH_TEMP` (reference `D:\scdb-bench-tmp`), not the OS temp default, so a
  Defender exclusion (when working) covers the same path the harness measures.

## 2. Quiet gate (required for any quotable claim)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\quiet-machine.ps1 -BenchTempDir D:\scdb-bench-tmp
# exit 0 = QUIET, exit 1 = NOISY, exit 2 = error
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\quiet-machine.ps1 -Apply -StopServices -BenchTempDir D:\scdb-bench-tmp
```

The gate checks the power plan, Defender path exclusion via an interleaved buffered/open probe, Windows Search
(`WSearch`), `SysMain`, `DiagTrack`, the disk queue and free space. Do not weaken the script or its gate.

- `QUIET` (exit 0): the run may be quoted as a confirmed measurement.
- `NOISY` (exit 1): record the findings verbatim and label every affected number **provisional**. A NOISY run may
  still be archived and compared as same-run ratios, but cannot be called a win or a loss; re-run after fixing what
  can be fixed. `WSearch` needs an elevated shell — record that as a privilege limitation, never as a reason to
  skip measurement. The 2026-12-30 ARM64 reference box was NOISY (Balanced power plan, WSearch/SysMain/DiagTrack,
  Defender exclusion ineffective, non-elevated shell); identical binaries moved 1.6–1.8x between runs.

## 3. Measurement design

### 3.1 Like-for-like arms

- Only the `--pk*` arms are like-for-like engine comparisons: `--pk-default` (fair-PK product default),
  `--pk-default-enc` (SQLite arm encrypted through sqlite3mc), `--pk-default-batch` (SQL-free batch),
  `--pk` (fixed-width plaintext / at-rest / legacy layouts), `--pk-prepared`, `--pk-ab`.
- The PK-less ladder (`comparative_*.json`, no `--pk*` flag) is **not** a parity claim: SQLite uses
  `INTEGER PRIMARY KEY` rowid while the ladder arms have no PK. Use it only as a SQL-layer regression check.
- `--readtest` (SQL vs Direct point read), `--pk-prepared` and `--pk-profile*` are diagnostics: they attribute
  overhead or shape cost and are not SQLite parity ratios.

### 3.2 Interleaving, warm-up and pooled reps

- Arms are interleaved inside the same process and alternated every rep (`A1,B1,A2,B2,...`), so machine drift hits
  both arms of each pair equally. The harness does this for `--pk-default`, `--pk-default-batch`, `--pk-ab`,
  `--fair-ni`, `--fair-ni-batch` and `--docs-batch`.
- Discarded warm-up reps run before measured reps (`SHARPCOREDB_WARMUP_REPS`, default 8, `0` disables). JIT tiering
  is real on this path; do not reduce the warm-up without recording why.
- Final claims pool **≥16 paired reps, target 24** (`SHARPCOREDB_BENCH_REPS=16` or `24` for the `--pk-default` family
  and `--pk-ab`; `SHARPCOREDB_LADDER_REPS=3` for the ladder context only). A single 3-rep run is never a claim.
- **Never drop slow reps** or delete an archive because it looks bad. Slow modes are part of the distribution
  callers see; report them.

### 3.3 What to report

For each metric (INSERT / READ / UPDATE / DELETE) report:

1. **Paired per-rep ratio** = SharpCoreDB ops/s ÷ same-run SQLite ops/s for the same rep.
2. **Median of paired ratios**, with **min–max range** and **rep count**.
3. **Two-sided sign test p-value** over the pooled paired reps against the 1.00x null: count `k` reps with
   ratio > 1.00x out of `n` non-tied reps; `p = 2 * sum_{i=0..min(k,n-k)} C(n,i) * 0.5^n` (exact binomial,
   two-sided; ties are excluded from `n`). Each rep is one independent pair because arm order alternates.
4. **Quiet verdict** (`QUIET` or `NOISY` + findings).
5. **Both encryption postures side by side** wherever relevant (`--pk` plaintext vs at-rest default; default
   product arm vs `SHARPCOREDB_PK_DEFAULT_VARIANT=plain` / tuned variants). Never quote one side alone.
6. **Same-run ratios only** — never divide an absolute ops/s from one run by an absolute from another run.
7. **Verdict rule**: a direction is supported when the median paired ratio is on the claimed side of 1.00x and the
   two-sided sign test has p < 0.05. A **range that spans 1.00x is undecided** (report it as such, never round it
   to a win). Under the pooled-rep rule of `SQL_UPDATE_PARITY_DEEP_DIVE.md` §0.2 a bimodal cell can still be
   quoted as a direction with its range published beside it, but the undecided label and the slow mode stay
   visible. Unflattering or withdrawn results are recorded, not hidden.
8. **SQLite provider identity**: v2.1.0 used `e_sqlite3`; v2.3.22 uses `SQLite3MC.PCLRaw.bundle` (`sqlite3mc`,
   which also opens plaintext). Never compare ops/s across provider versions or across runs; only same-run pairs
   count. Record the harness banner's SQLite reference line.

## 4. Harness modes and environment knobs (verified against `Program.cs`)

Build Release net11.0 as shown in `quickstart.md` §3, then run the comparative executable from the repo root.

| Mode | Purpose | Archive prefix (in `results/`) |
|---|---|---|
| `--pk-default` | fair-PK product default vs SQLite (the tracked cell) | `pk_default_<UTC yyyyMMdd_HHmmss>.json` |
| `--pk-default-enc` | fair-PK default, SQLite arm encrypted (sqlite3mc) | `pk_default_enc_<UTC>.json` |
| `--pk-default-batch` | three arms: SQL batch, SQL-free batch, SQLite | `pk_default_batch_<UTC>.json` |
| `--pk` | fixed-width plaintext / at-rest / legacy variable-length A/B | `pk_comparative_<UTC>.json` |
| `--pk-prepared` | raw `ExecuteBatchSQL` vs `ExecuteBatchPrepared` | JSON in the working dir/results per harness |
| `--pk-ab` | interleaved arm A vs arm B (at-rest tax / variant A/B) | archive written by the mode |
| `--pk-profile`, `--pk-profile-insert`, `--pk-profile-delete`, `--pk-profile-enc`, `--pk-profile-delete-enc` | stage profiling (profiler overhead makes timings directional only) | `scdb_*` / profile archives |
| `--readtest` | SQL vs Direct point-read overhead (100k rows, 10k queries, median of 7) | none (console only) |
| `--read-alloc` | opt-in READ allocation diagnostic (B/op + ops/s per probe; T005) | none (console only) |
| default / ladder | regression ladder only (not like-for-like) | `comparative_<UTC>.json` |

| Env variable | Meaning / default |
|---|---|
| `SHARPCOREDB_BENCH_TEMP` | Data directory for benchmark databases. Default: private dir under OS temp. |
| `SHARPCOREDB_BENCH_REPS` | Measured paired reps per arm; default 3, min 1. Final claims: 16–24. |
| `SHARPCOREDB_WARMUP_REPS` | Discarded warm-up reps; default 8, `0` disables. |
| `SHARPCOREDB_LADDER_REPS` | Ladder median-of-N; default 1, clamped 1–9 (use 3 for context). |
| `SHARPCOREDB_PK_DEFAULT_VARIANT` | Variant for `--pk-default` (`""` pure default, `tuned`, `plain`, … — see `BuildPkDefaultVariantConfig`). |
| `SHARPCOREDB_PK_AB_ARM_A` / `_ARM_B` | `--pk-ab` arm variants; defaults: A = pure default (`""`), B = `plain`. |
| `SHARPCOREDB_SQLITE_PRAGMAS` | Override SQLite pragma set; default `journal_mode=WAL;synchronous=NORMAL`. Printed in the banner. |
| `SHARPCOREDB_QUERY_CACHE` | `off` disables query cache for the arm (diagnostic). |
| `SHARPCOREDB_HASH_INDEXES` | `0` disables auto hash indexes (diagnostic). |
| `SHARPCOREDB_PK_DEFAULT_PROFILE_INSERT/READ` | `1` enables the profiler for that phase of the default arm. |

All `SHARPCOREDB_*` switches are printed at the top of every run; a leaked switch is how a "default" measurement
turns out not to be one — check the banner before quoting.

## 5. Archive naming, immutability and run notes

- **Naming**: `<mode>_<UTC yyyyMMdd_HHmmss>.json` under
  `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/` (e.g. `pk_default_20261230_051910.json`). The
  timestamp is UTC; never overwrite an existing file — if the name exists, wait/rerun rather than clobbering.
- **Immutability**: the `results/` directory is append-only. Never overwrite, edit, truncate or delete an old
  archive or a slow rep. Corrections are new dated archives + a note in `WORKLOG.md`.
- **Archive contents**: modes that save JSON include the per-rep rows and paired ratios; keep the archive file
  untouched after the run. Check that the JSON carries `Reps`, per-rep values and `Paired ratios` before quoting.
- **Run note** (issue comment and/or `docs/performance/WORKLOG.md` entry) must state at minimum: mode and command,
  env/config regime (copy the banner), quiet verdict (or NOISY findings), commit SHA, machine/OS/.NET/engine
  identity, rep count + warm-ups, paired median/range/sign-test p-value per metric, both encryption postures where
  applicable, archive filename(s), and allocation B/op if the task has an allocation canary.

## 6. READ allocation diagnostic (`--read-alloc`, T005)

```powershell
$exe --read-alloc
```

Opt-in diagnostic only; default runs are unchanged. It warms JIT and prints B/op (from
`GC.GetAllocatedBytesForCurrentThread`) and ops/s for the READ probes:
`db.ExecuteQuery(Sql, reusedDict)`, `parser.ExecuteQuery(plan, dict)`,
`Table.TrySelectIndexedPointLookup`, `db.FindByPrimaryKey`, `Table.FindByPrimaryKey`,
`Table.RecordPrimaryKeySeek`, `GetOrAddPlan`, `SqlStatementText.Normalize`, `UseConnection`,
`ThrowIfPositionalUnbound`. Baseline expected on the noisy ARM box (10k iterations): 1,872 / 1,734 / 1,446 / 854 /
854 / 504 / 24–96 / 0 / 0 / 0 B/op. The matching red/green canary lives in
`tests/SharpCoreDB.Tests/Net11/ReadPathAllocationTests.cs` (`[Trait("Category","Allocation")]`; excluded from the
coverage job via `Category!=Allocation`, included in the default Build and Test filter).

## 7. Task checklist (copy into each child issue)

- [ ] Read the guide, `contracts/performance-acceptance.md` and this runbook; confirm dependencies and that no
      `priority:p1` bug is waiting.
- [ ] Record environment identity + quiet gate verdict (NOISY → provisional, findings listed).
- [ ] Red-before canary / baseline allocation recorded; implement the smallest cut.
- [ ] Targeted tests + regression canaries (`ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`,
      `FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`, `WritePathProfilerTests`,
      `FixedWidthInlineValueTests.Reopen_KeepsInlineAndOverflowValues`, `SingleFileDirectoryParityTests`).
- [ ] Paired A/B archive (≥16 pooled reps, interleaved, both encryption sides, median/range/sign test, quiet
      verdict) saved as new file(s) under `results/`.
- [ ] Full core suite + coverage floor (18% project, 50% new lines) + build clean/ApiCompat + Sonar gate OK.
- [ ] `docs/performance/WORKLOG.md` appended (with `NEXT:` line) and `docs/CHANGELOG.md` only if user-visible.
- [ ] Issue updated with commit, test names, archive path(s), before/after ratios/allocations, state-checklist
      answers; epic checklist ticked. Design-only tasks stop at the design note + owner decision.
