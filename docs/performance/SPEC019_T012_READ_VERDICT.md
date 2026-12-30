# Spec 019 — T012 READ paired A/B verdict

**Task:** T012 (#1125), epic #1116, spec `019-sqlite-performance-parity`.
**Date:** 2026-12-30.
**Commit measured:** `66fc671b` (T005–T009 on the epic branch, based on `0b4c6a7a`).
**Quiet gate:** **NOISY (exit 1)** — balanced power plan (`Gebalanceerd`) and `WSearch` still running (stopping
`WSearch` needs an elevated shell; `-Apply` shut down the idle build servers and the Defender probe was
inconclusive inside its noise band). All numbers below are **provisional** under
[`MEASUREMENT_PROTOCOL.md`](MEASUREMENT_PROTOCOL.md): same-run ratios only, no slow reps dropped, 16 pooled
interleaved paired reps for the fair-PK claim.

## 1. Commands and archives

```powershell
$env:SHARPCOREDB_BENCH_TEMP = 'D:\scdb-bench-tmp'
$env:SHARPCOREDB_BENCH_REPS = '16'
$exe = 'tests\benchmarks\SharpCoreDB.Benchmarks.Comparative\bin\Release\net11.0\SharpCoreDB.Benchmarks.Comparative.exe'
& $exe --pk-default      # 16 interleaved paired reps, arm order alternated
$env:SHARPCOREDB_BENCH_REPS = '3'
& $exe --pk              # tuned layout plaintext / fixed-width plaintext / fixed-width at-rest / SQLite
& $exe --readtest        # SQL vs Direct point reads via the name hash index, median of 7
& $exe --read-alloc      # allocation probe on the PK point-read chain
```

New append-only archives (old archives untouched):

- `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/pk_default_20261230_111349.json` — 16 paired reps,
  `--pk-default`.
- `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/pk_comparative_20261230_111421.json` — 3-rep tuned
  layout medians, `--pk`.

## 2. Fair-PK product default — `--pk-default`, 16 paired reps

| Operation | SharpCoreDB median ops/s | SQLite same-run median ops/s | Paired median ratio (min–max) | Two-sided sign test | Verdict |
|---|---:|---:|---:|---:|---|
| INSERT | 505,770 | 465,206 | 1.09x (0.78–1.30) | p = 0.0213 (13/16) | provisional lead (range straddles) |
| **READ** | **379,284** | **395,732** | **1.04x (0.75–1.31)** | **p = 0.4545 (10/16)** | **undecided** |
| UPDATE | 1,070,537 | 954,198 | 1.20x (0.78–1.63) | p = 0.2101 (11/16) | undecided |
| DELETE | 1,873,360 | 1,233,212 | 1.64x (0.65–3.41) | p = 0.0042 (14/16) | provisional lead (wide range) |

Baseline of record (8 paired reps, same noisy box): INSERT 1.07x (0.96–1.19), READ **0.90x (0.44–1.14)**,
UPDATE 1.35x (0.84–1.76), DELETE 1.97x (1.36–2.77).

**READ verdict:** the paired median moved from 0.90x to **1.04x**, but the range (0.75–1.31) still straddles
1.00x and the two-sided sign test is not significant (p = 0.45). Per the acceptance contract this is
**undecided/noise**, not a claimable win; it must be re-run on a QUIET box with 16–24 pooled reps. The
slow-mode READ reps are kept in the archive (no rep dropped).

## 3. Tuned layout — `--pk`, median of 3 reps (context, provisional)

| Arm | READ ops/s | READ arm / same-run SQLite |
|---|---:|---:|
| SharpCoreDB legacy plaintext | 225,271 | 0.59x |
| SharpCoreDB fixed-width plaintext | 272,747 | 0.72x |
| SharpCoreDB fixed-width at-rest (default) | 337,658 | **0.89x** |
| SQLite same run (WAL, synchronous=NORMAL) | 379,413 | 1.00x |

Both plaintext and at-rest sides are reported side by side; at-rest READ tax on the same arm shape is 0.81x.
Baseline tuned medians were plaintext 0.77x / at-rest 0.81x; this 3-rep run is noisy (legacy drifted to 0.59x)
and remains provisional.

## 4. Allocation and `--readtest`

`--read-alloc` (100k PK rows, 10k iterations, `db.ExecuteQuery("SELECT * FROM docs WHERE id = @id")`):

| Probe | Baseline B/op | After T007–T009 B/op | Change |
|---|---:|---:|---:|
| `db.ExecuteQuery(sql, reusedDict)` | 1,872.6 | 1,208.6 | −35.5% |
| `parser.ExecuteQuery(plan, dict)` | 1,734.2 | 1,070.2 | −38.3% |
| `Table.TrySelectIndexedPointLookup` | 1,446.2 | 942.2 | −34.8% |
| `db.FindByPrimaryKey(docs, id)` | 854.2 | 854.2 | unchanged |
| `Table.FindByPrimaryKey(id)` | 854.2 | 854.2 | unchanged |
| `Table.RecordPrimaryKeySeek(1)` | 504.0 | **0.0** | fully removed |
| `db.GetOrAddPlan` | 24.0 | 24.0 | unchanged |
| `SqlStatementText.Normalize` / `UseConnection` / `ParameterBinder.ThrowIfPositionalUnbound` | 0.0 | 0.0 | unchanged |

`ReadPathAllocationTests.ExecuteQuery_CachedPrimaryKeySelection_MatchesGeneralParserAndAllocationCeiling` passes
under its tightened ≤1,000 B/op ceiling (documented 992.0 B/op in the test comment). The raw first-touch 100k-row
probe reports 1,208.6 B/op and its steady-state repeat is ~138 B/op lower (~1,070 B/op, per the probe's note),
which is within the ≤1,100 B/op acceptance window; both numbers are recorded here rather than picking the
flattering one.

`--readtest` (10k point reads through the `name` hash index, median of 7): SQL 186,430 ops/s vs Direct 400,856
ops/s → **SQL/Direct overhead 2.15x**, against the 2.12x baseline. The material reduction required by T012 was
**not achieved**; the remaining gap is counted honestly as missed. The readtest loop allocates a fresh parameter
dictionary per call and goes through the non-PK index path, which T007–T009 did not change.

## 5. Conditional tasks T010 / T011

- **T010 (#1123) — closed measured-not-needed.** The primary paired READ median is not below 1.00x (1.04x) and
  the allocation canary is within the ≤1,100 B/op target (992 B/op; steady-state probe ~1,070 B/op). The
  remaining validation guards in `TryExecuteSimpleSelect` are manual loops after T009 and allocate nothing, so
  caching validated simple-plan state per table schema would not remove the remaining ~216 B/op between parser
  and `FindByPrimaryKey`; adding schema-version invalidation risk for no measured allocation gain would violate
  the task's abandon-with-evidence rule. Re-open if a QUIET 24-rep run shows READ below 1.00x.
- **T011 (#1124) — closed as design-only / measured-not-needed (no code).** T012 did not demonstrate a miss of
  the READ target that would justify an on-disk-key-compatible span lookup; the design note is recorded in the
  same docs folder (see §6). Re-open if a QUIET run misses the target.

## 6. State checklist / could-not-perform

- Plan cache / schema caches: no new cache was added by T012; the T007 PK-name cache invalidation is covered by
  `TableIndexUsageCacheTests` (CREATE/DROP INDEX, ALTER RENAME TO, reopen cold-vs-warm).
- Correctness: R1 parity and R5/R14 edge table in `ReadPathAllocationTests` / `SimpleSelectFastPathTests` green;
  `SqlParserConnectionScopeTests` and `TableIndexUsageCacheTests` green (13/13 targeted tests).
- Not performed on this NOISY box: a QUIET 24-rep confirmation, coverage instrumentation run, ApiCompat and
  SonarCloud PR analysis for the epic branch. These remain gating evidence before closing epic #1116.

## 7. Next lever

The US2 READ target is **not proven** (allocation target met in the canary; paired ratio undecided; `--readtest`
gap unchanged). Next in the epic sequence is US3 (T013–T017): audit/remove the redundant auto hash index on PK
columns, optimize hash-index batch growth and batch-insert validation, measure the INSERT paired A/B
(`--pk-default`, noisy-box provisional), and keep the rails unchanged.
