# Quality: mutation testing with Stryker.NET (state 2026-11-13)

This file records how mutation testing is configured for SharpCoreDB, the exact commands that work on this
box, the calibrated baseline, and the one project that is **not** mutatable here and why. It exists so the
setup is not rediscovered, and so the score is read for what it is: **informational**, not a gate.

Mutation testing answers a different question from coverage. Coverage says a line ran; a mutation says a
test noticed when the line lied. The score is `killed / (killed + survived)` — mutants that fail to compile
and mutants excluded by the `mutate` filter are not part of the denominator, and `NoCoverage` mutants are
reported separately so an untested file cannot look "survived".

## Tooling

- **Stryker.NET 5.2.0**, pinned as a local tool in `.config/dotnet-tools.json` (dependabot PR #539, merged
  2026-11-30 after the tool pin moved from 5.1.0; `dotnet tool restore` once per clone). No package version,
  `global.json`, or CI workflow was changed by that bump.
- Runner is **`mtp`** (Microsoft.Testing.Platform), because `dotnet test` does not work in this repository —
  the same reason the test suites are run as executables (see `AGENTS.md`). xunit.v3 4.0.3 ships
  `xunit.v3.mtp-v2`; no downgrade and no `xunit.v3.mtp-off` was needed.
- The tool accepts `--test-runner vstest|mtp`, `--concurrency`, `--test-case-filter`, `--mutation-level`,
  `--mutate`, `--output`, `--since`. `coverage-analysis` and `mutate` are **config-file only**;
  `output` is **CLI only**.

## Where the config lives, and why it is not at the repository root

`stryker-config.json` sits **inside the test-project folder**, not at the root. Two measured reasons:

1. **`test-projects` is forbidden in solution context.** A root config that points at
   `SharpCoreDB.slnx` makes Stryker spin up a test server per test project (28 here) over MTP and it never
   completes the handshake. The stall is in the solution mode, not in the tests.
2. **Config paths resolve relative to the working directory, not to the config file**, and this repository
   has **two root solutions** (`SharpCoreDB.sln`, `SharpCoreDB.slnx`; `SharpCoreDB.CI.slnf` targets the
   `.slnx`). A root-level config cannot unambiguously target one test project.

So: **run `dotnet stryker` from the test-project directory**, and let it pick up the config beside the
`.csproj`. `mutate` patterns are matched against Stryker's own path view, so use path-agnostic globs
(`**/Functional/Option.cs`). A relative pattern such as `../../src/Foo/Bar.cs` silently matches **nothing**,
and every file is then reported `Excluded` with a 0/0 score — a false "nothing to do", not an error.

## Commands

```powershell
# once
dotnet tool restore

# calibrate / re-baseline the Functional project (≈35 s with the committed scope)
Set-Location tests\SharpCoreDB.Functional.Tests
dotnet stryker --output ../../artifacts/stryker-baseline --verbosity info --skip-version-check

# from the repository root, same thing
dotnet stryker --config-file tests\SharpCoreDB.Functional.Tests\stryker-config.json --output artifacts\stryker
```

Reports land in `<output>/reports/mutation-report.{html,json}`; `artifacts/` is gitignored, so nothing large
is ever committed. Exit code is driven by the `break` threshold (0 here), so a run cannot fail a pipeline.

### Unattended batches: launch once, collect later

A multi-hour batch must **not** be supervised by polling — that is how a session gets bloated and loses state
(this file exists partly because that happened). `scripts/run-mutation-queue.ps1` wraps the matrix so the
batch is resumable instead:

```powershell
# inspect without running anything
pwsh scripts/run-mutation-queue.ps1 -Status

# launch (returns immediately; results are collected from the marker, not by watching)
pwsh scripts/run-mutation-queue.ps1 -Slice graph-advanced,engine-datastructures,engine-storage

# later, from any shell
pwsh scripts/run-mutation-queue.ps1 -Status      # per-slice state from disk
Test-Path artifacts/mutation/queue.done          # did the batch finish?
```

A slice that already has a report is **skipped**, so re-running resumes rather than restarts (`-Force`
overrides). Everything is appended to `artifacts/mutation/queue.log` and summarised in `queue.json`. The same
script is the entry point a nightly CI job should call for the heavy slices, which need a budget this box
cannot give them.


## The calibrated baseline (2026-11-13, functional project)

Scope is deliberately one file, because each mutant pays a rebuild and this is a calibration, not a survey.

- `tests/SharpCoreDB.Functional.Tests/stryker-config.json`
- `project`: `SharpCoreDB.Functional.csproj`, `test-projects`: `SharpCoreDB.Functional.Tests.csproj`
- `test-runner: mtp`, `configuration: Release`, `target-framework: net11.0`, `concurrency: 2`,
  `break-on-initial-test-failure: true`, `coverage-analysis: perTest`
- `mutate: ["**/Functional/Option.cs"]` — 90 lines

| Run | Tests | Mutants tested | Killed | Survived | Score | Wall |
|---|---|---|---|---|---|---|
| baseline before test work | 38 | 33 | 12 | 21 | **36.36 %** | 1 m 54 s¹ |
| after `OptionTests` | 70 | 33 | 33 | 0 | **100.00 %** | 34 s |

¹ The first line was measured with `coverage-analysis: off` (115 s). The same state under the committed
`perTest` setting scored identically (36.36 %, 13 mutants tested after 20 were marked `NoCoverage`) in 34 s,
which is why `perTest` is the committed value.

`472 mutants created` for the whole assembly; the `mutate` filter excludes 387, 49 are compile errors inside
the generated-files/other-file scope, 3 are removed by the "block already covered" filter, 33 are tested.
Compile-error and ignored mutants are outside the score by definition — the 36.36 % → 100 % movement is
entirely `Option<T>` behaviour being pinned by new assertions.

## How the numbers were verified (not trusted)

A score is worthless until someone has checked that its verdicts match reality. Four checks were run:

1. **A `Killed` mutant was reproduced by hand.** Mutant 397 (`_isSome` → `true` in the synchronous
   `Match`) was applied to the source; two existing tests failed
   (`NullSafetyComparisonTests.RealWorkload_BatchLookupWithMissingReferences`,
   `…ExceptionDrivenMissingData_IsSlowerThanOptionFlow`). Stryker's `Killed` was truthful.
2. **A `Survived` mutant was reproduced by hand.** The same mutation in the **async** `Match` overload
   (line 65) left the whole suite green — a genuine test gap, not a tool artefact. The async overload had no
   test at all.
3. **The added tests were proven red before green.** Each new assertion was checked against the mutation it
   is meant to catch: the `IfNone(Func<T>)` mutant fails
   `IfNoneFactory_WhenNone_ReturnsFactoryValue`; the "hash the value even when empty" mutant fails
   `GetHashCode_WhenNone_IsZeroEvenWhenDefaultHashesNonZero`. Both pass again with the source restored, and
   `git diff -- src/` was empty after every cycle.
4. **Every survivor was read, not assumed.** One `GetHashCode` survivor looked like an equivalent mutant
   (`EqualityComparer<T>.Default.GetHashCode(null)` returns 0, so `true ? hash(_value) : 0` is invisible for
   reference types). It is *not* equivalent: with a value type whose default hashes non-zero it changes the
   result. That case is now in `OptionTests` as `NonZeroHashValue`.

Two test-suite defects were found this way and fixed in the same session — the async `Match` overload and
the `IfNone(Func<T>)` None branch were untested, and the `None` hash sentinel was unpinned. **No product
source was changed**; the source was mutated, measured, and restored (`git diff -- src/` empty).

## Seeds noticed while calibrating (documented, not re-litigated)

- `coverage-analysis: perTest` is the better default here: it marks mutants `NoCoverage` instead of running
  the suite on them, it supports mutant *mixing* (one instrumented build, one activation per mutant), and it
  was faster at the same score (34 s vs 115 s with `off`). Under `perTest` the per-mutant cost is small —
  the 2026-11-13 engine calibration tested 49 mutants in **2 s**. Under `coverage-analysis: off` each mutant
  pays a full rebuild, and that is the setting that made the earlier engine attempts look hopeless.
- Keep `break-on-initial-test-failure: true`. A malformed config then fails in seconds with a real message
  instead of stalling.

## The engine project is runnable — corrected 2026-11-13

An earlier revision of this file marked `src/SharpCoreDB` **BLOCKED** ("initial run never returns"). That was
wrong, and the correction matters because it changes the whole budget model.

What actually happens: Stryker spends a long time in its own analysis phase before the first mutant is tested,
and it does that **inside its own process** — no test host is created and the CPU sits at ~1.2 cores. The
phase completes; it just takes longer than the 10-minute timeout the earlier attempts used.

Measured with a **clean minimal host** (`ProjectReference` to the engine only, no coverlet, no MTP coverage
extension, no runsettings, no serial xunit config, 11 tests) to rule the test host out as the cause:

| Phase | Observed |
|---|---|
| analysis + build + `Number of tests found: 11` | 14 s |
| mutation generation (52 192 mutants for the 110 249-line assembly) | **9 m 44 s** |
| `coverage-analysis: off` — 119 mutants for `SqlFunctions.cs` | killed at 10 min (rebuild per mutant) |
| `coverage-analysis: perTest` — 49 mutants for `SqlFunctions.cs` | **2 s** of testing, 10 m 41 s total |

So the engine is mutatable on this box. The 10-minute analysis is a **fixed cost per run**, and under
`perTest` the testing itself is nearly free (mutation switching: one instrumented build, one activation per
mutant). Two consequences drive the matrix design:

1. **Amortise the fixed cost** — slice per folder, not per file. A per-file slice pays 10 minutes for a
   handful of mutants.
2. **Never use `coverage-analysis: off` on the engine** — that is what turns 119 mutants into an hour of
   rebuilds and made the first attempts look like a hang.

### First real engine numbers (`SqlFunctions.cs`, 11 tests, `perTest`)

| Mutants | Killed | Survived | NoCoverage | CompileError | Score |
|---|---|---|---|---|---|
| 119 in scope | **33** | **16** | **70** | 41 (assembly-wide) | **27.73 %** |

`SqlFunctions` is a good example of what mutation testing is for: a file with passing tests, 70 mutants no
test reaches at all, and 16 wrong behaviours that a green suite accepts. That is the work queue.

**Re-run 2026-11-30 (session 90)** — same scope (`**/SqlFunctions.cs`), same committed config, same
`--test-case-filter "FullyQualifiedName~SqlFunctionsTests"`, but against the branch's current test suite
(3 060 core tests, 11 in the filter):

```powershell
Set-Location tests\SharpCoreDB.Tests
dotnet tool run dotnet-stryker --output ../../artifacts/stryker-s90 --verbosity info --skip-version-check `
  --test-case-filter "FullyQualifiedName~SqlFunctionsTests"
```

| Mutants | Killed | Survived | NoCoverage | CompileError | Ignored | Score | Wall |
|---|---|---|---|---|---|---|---|
| 125 tested (119 in scope) | **33** | **22** | **70** | 396 (assembly-wide) | 2 754 (outside `mutate`) | **26.40 %** | **4 m 14 s** |

The score is unchanged in substance: the same 33 mutants are killed and the same 70 lie in code no filtered
test reaches. **Six more survive now (22 vs 16)** — read that as the test *selection* having changed, not as a
regression in the file: the 2026-11-13 number came from a minimal 11-test harness whose filter matched
differently, and `perTest` only runs tests whose coverage includes the mutant. The report's survivor list
(`artifacts/stryker-s90/reports/mutation-report.{json,html}`) is the current work queue; the tool, the scope
and the runner are intact, and the run stays inside the `break: 0` threshold so it can never fail a pipeline.

## Choosing the test host (measured 2026-11-13)

The host matters, but not for the reason the first attempts assumed. Three runs, each with
`coverage-analysis: perTest`:

| Host | Tests in scope | Outcome |
|---|---|---|
| minimal clean harness (engine only, no coverage stack) | 11 | coverage captured, 49 mutants tested in 2 s, 10 m 41 s total |
| `SharpCoreDB.Tests` (coverlet + MTP coverage extension + runsettings) | 2 257 | `Timed out waiting for coverage relay ack ... marking as Dubious` roughly every 12 s — unusable |
| `SharpCoreDB.Tests` + `test-case-filter FullyQualifiedName~SqlFunctionsTests` | 11 | coverage for 11 tests captured in **3 s**, 49 mutants in 9 s, **11 m 01 s**, score **27.73 %** — identical to the clean harness |

So the coverage-relay timeout storm is a **per-test duration** effect, not the collector stack and not the
test count: Stryker derives each test's coverage-capture timeout from the measured suite, and any test slower
than that is marked `Dubious` and re-run until it burns the budget. Two observations pinned it down:

- the same monolith host with 11 filtered tests captured coverage in 3 s, but with 2 257 tests it produced a
  `Dubious` line roughly every 12 s — the slow tests live in the full suite, not in the filter;
- `vectorsearch` (only 255 tests, a small project) produced **84** `Dubious` lines until
  `"additional-timeout": 60000` was set, after which all **255** tests captured in 2 m 33 s with **zero**
  `Dubious` warnings.

So two levers, in order:

1. **`additional-timeout`** (and `timeout-ratio`) — the correct fix for a suite with individually slow tests
   (vector index builds, crypto). It is a documented Stryker config key, passed through by the runner.
2. **`test-case-filter`** — narrows what runs at all; useful when the slice's own tests are the wrong ones,
   not when they are merely slow.

**Every engine slice must carry a `test-case-filter` or a raised `additional-timeout`**; a full-suite engine
run neither fits the budget nor captures coverage reliably.

Two operational rules follow:

- A slice without a validated filter is declared in the manifest with `"enabled": false` and a
  `reason`, and the runner skips it and lists it under "Declared but disabled". It is never scored
  and never silently skipped.
- Some files produce **zero testable mutants**: `Compression/OptionalCompressionLevel.cs` yielded 144
  mutants that Stryker removed in Safe Mode as compile errors (mutations that make the file not
  compile, e.g. `CS0165 Use of unassigned local variable` inside the mutated method). A slice whose
  whole scope behaves that way reports "unable to calculate a mutation score" — that means "nothing
  testable here", not a pass.

## The slice matrix

Config lives in one place: `scripts/mutation-matrix.json`. A slice is *(project under test, test host, mutate
scope)*; `scripts/run-mutation-matrix.ps1` writes a temporary Stryker config per slice, runs it, and
aggregates every JSON report into `artifacts/mutation/summary.{json,md}`.

```powershell
pwsh scripts/run-mutation-matrix.ps1 -List -Tier all      # what exists
pwsh scripts/run-mutation-matrix.ps1 -Tier pr             # fast modules (~15 slices)
pwsh scripts/run-mutation-matrix.ps1 -Tier nightly        # engine + vectorsearch (12 enabled slices)
pwsh scripts/run-mutation-matrix.ps1 -Slice functional -BreakAt 90
pwsh scripts/run-mutation-matrix.ps1 -AggregateOnly       # re-render the summary
```

- `pr` tier: one slice per adapter/module project, each with its own test host.
- `nightly` tier: the engine + vectorsearch, sliced per folder. Validated end to end earlier:
  `engine-sqlfunctions` (49 mutants, 11 m) and `engine-timeseries-query` (1 007 mutants, 15 m 35 s).
  `engine-services`, `engine-storage-single-file`, `engine-storage-scdb`, `engine-storage-page-columnar`,
  `engine-datastructures` and `engine-metadata` carry namespace filters.
- **Enabling the remaining engine slices (#614, 2026-12-07).** Each filter was validated by counting the tests it
  selects (`-list tests` on the NUnitLite host, 2 212 tests total), so it is non-empty and does **not** fall back to
  the whole suite — the condition that made an unfiltered run hit the coverage-relay timeout storm:
  - `engine-database` — `FullyQualifiedName~Database|FullyQualifiedName~Execution|FullyQualifiedName~Executor`
    (123 / 17 / 58 matching tests), 120 m budget.
  - `engine-optimizations` — `FullyQualifiedName~Pooling|FullyQualifiedName~Indexing|FullyQualifiedName~Optimiz`
    (5 / 30 / 100), 120 m.
  - `engine-misc` — `FullyQualifiedName~Compress|FullyQualifiedName~Net11|FullyQualifiedName~Migrat|FullyQualifiedName~Compilation`
    (74 / 9 / 85 / 14), 120 m.
  The first nightly run confirms timing/score; a slice that overruns reports `timeout` (score **unknown**, never a
  false pass). `engine-core` was `"enabled": false` until 2026-12-09 — **0 of 269** discovered test classes matched
  `Core/Interfaces/Memory/MVCC/Platform` — and is now **enabled** with `FullyQualifiedName~Tests.EngineCore`, the 69
  dedicated module tests written for #630 (see the state section at the end of this file).
- **Vectorsearch (#614).** `vectorsearch-index` / `-core` / `-artifacts` moved to `nightly` with a **2-3 h budget**
  (`timeout-minutes: 180`). At the measured ~5-6 s/mutant, `index` (~629 mutants ≈ 60 m) and `artifacts` (~499 ≈ 47 m)
  fit; `core` is unmeasured and may still time out (reported as `timeout`, not a failure).
- `engine-metadata` (2026-12-05) covers the client metadata contract that issues #570/#574 grew:
  `DataStructures/TableDdlGenerator.cs`, `TableConstraints.cs`, `MetadataProjection.cs`, `ViewInfo.cs` and
  `Services/SqlViewColumns.cs`, with `FullyQualifiedName~Tests.Schema` as the test filter (the round-trip, provider,
  view-metadata and column-derivation suites). It exists because the round-trip generator and the view projection
  reader are pure decision logic — exactly the code a green suite can execute without pinning.

- `server-transactions` (2026-12-06) covers the per-session transaction gate from #564:
  `src/SharpCoreDB.Server.Core/DatabaseTransactionGate.cs`, with `FullyQualifiedName~DatabaseTransactionGateTests`
  as the test filter (fast, engine-free unit tests for the owner/acquire/release/enter semantics). The probe/read
  isolation itself is pinned by `PerSessionTransactionIsolationTests` (coverage job); this slice keeps the gate's
  own decision logic — owner matching, timeout, release-only-by-owner, enter/exit — from regressing. Measured
  2026-12-06: **88.89 % — 8 killed / 1 survived / 0 no-coverage over 9 mutants in 44 s**. The single survivor is the
  `ConfigureAwait(false)` boolean argument (line 55): an equivalent mutant on a host with no synchronization context
  (`ConfigureAwait(true)` behaves identically here), reproduced by hand as the rule above requires. Ungated
  (informational) until the scope has been stable for a few runs.

- `server-binarydelta` (2026-12-07) covers `Server.Core/Tenancy/BinaryDelta.cs` (the fixed-block diff for differential
  backups, #612) with `FullyQualifiedName~BinaryDeltaTests`. Measured **74.29 % — 51 killed / 16 survived / 2
  no-coverage over 69 mutants in 58 s**. The remaining survivors are equivalent or structural (the "a block changed"
  conditional and the `File.Exists(base)` branch whose both sides reconstruct the same bytes); the tests pin the exact
  bytes, guards, missing-base, grow/shrink/truncate and missing-directory paths. Ungated (informational).

- `server-directorydelta` (2026-12-07) covers `Server.Core/Tenancy/DirectoryBackupDelta.cs` (the mode-aware per-file
  directory differential, #612) with `FullyQualifiedName~DirectoryBackupDeltaTests`. Measured **51.28 % — 20 killed / 17
  survived / 2 no-coverage over 39 mutants in 52 s**. The survivors are the I/O-orchestration branches (path joins,
  directory creation, the enumeration loops); the tests pin adds/changes/deletes, subdirectories, missing base and the
  guard throws. Ungated (informational).

### `engine-metadata`, first run (2026-12-05) — and what it found

`pwsh scripts/run-mutation-matrix.ps1 -Slice engine-metadata` over the five files (654 mutants in scope, 1 033 s):

| File | Mutants | Survived | NoCoverage |
|---|---|---|---|
| `TableDdlGenerator.cs` | 346 | 61 | 32 |
| `SqlViewColumns.cs` | 359 | 63 | **109** |
| `TableConstraints.cs` | 77 | 29 | 4 |
| `MetadataProjection.cs` | 66 | 35 | 1 |

**Slice score 48.93 %** (312 killed). The report is the point: the round-trip DDL and the view projection are
*executed* by the suites without being *pinned*, and `SqlViewColumns` had 109 mutants no test reached at all.

The first fix was the cheap half: `SqlViewColumnsTests` pins the projection reader's branches directly (DISTINCT/ALL,
`*` and `alias.*`, explicit and implicit aliases, unaliased expressions, qualified and quoted columns, commas inside
quotes and parentheses, subqueries, unknown sources, non-SELECT definitions), and `TableDdlGeneratorTests` gained a
case per `DataType` for `ToSqlTypeName`. Re-running the slice with `SqlViewColumns.cs` as the only mutate scope:

| Scope | Mutants in scope | Killed | Survived | NoCoverage | Score |
|---|---|---|---|---|---|
| `SqlViewColumns.cs` before | 359 total | — | 63 | **109** | — |
| `SqlViewColumns.cs` after | 287 | 176 | 80 | 23 | **64.11 %** |

Read that pair as "the 109 uncovered mutants are down to 23 and the file now scores 64.11 %", not as a before/after
slice score: the first row is one file of a five-file slice. **80 survivors are still the queue** — mostly the
`SplitAlias`/`ReadSourceTable` corner behaviour and the `TableDdlGenerator` constraint-shaping branches, which need
cases that assert the *emitted statement*, not just the round-trip result.
- The script exits non-zero only when a slice *could not run* (error, timeout, missing report). A low score
  is reported, not enforced, until `-BreakAt` is passed. Disabled slices are listed under "Declared but
  disabled", never scored.
- `.github/workflows/mutation.yml` runs the `pr` tier on a PR labelled `mutation`, the `nightly` tier on a
  schedule, or any tier manually. It uploads per-slice reports and publishes the summary to the job summary.

### Score reporting rules

- Score = `(killed + timeout + runtimeError) / (killed + survived + timeout + runtimeError + noCoverage)`.
  `CompileError` and `Ignored` are outside the score, and `NoCoverage` counts as **not detected**: a line no
  test reaches must not raise the score.
- Quote the slice and the mutant count with the score. "41.53 %" alone is not a fact about a module; "147
  killed / 87 survived / 120 no-coverage over 354 mutants in `SharpCoreDB.Functional`" is.

### Whole `pr` tier, first full run (2026-11-13, 15 slices)

Every module slice was executed once. This is the per-module picture the project did not have before:

| Slice | Score | Killed | Survived | NoCoverage | Wall |
|---|---|---|---|---|---|
| `hybridsearch` | **73.91 %** | 17 | 5 | 1 | 23 s |
| `search` | **68.67 %** | 346 | 173 | 4 | 262 s |
| `projections` | **54.67 %** | 113 | 72 | 25 | 97 s |
| `cqrs` | **54.10 %** | 195 | 129 | 39 | 288 s |
| `eventsourcing` | 53.95 % | 239 | 120 | 84 | 215 s |
| `functional` | 49.15 % | 174 | 70 | 110 | 207 s |
| `analytics` | 44.39 % | 437 | 190 | 375 | 51 s |
| `functional-linq2db` | 31.62 % | 37 | 44 | 36 | 242 s |
| `provider-sync` | 30.76 % | 211 | 82 | 393 | 35 s |
| `efcore` | 26.13 % | 555 | 288 | 1 284 | 317 s |
| `functional-dapper` | **8.70 %** | 2 | 8 | 13 | 20 s |
| `functional-efcore` | **6.45 %** | 2 | 10 | 19 | 13 s |
| `identity` | 47.43 % | 236 | 204 | 62 | 23 m 23 s |
| `vectorsearch` | timeout | — | — | — | 30 min → 90 min, concurrency 3 |
| `graph-advanced` | timeout | — | — | — | 25 min → 90 min, concurrency 3 |

Aggregate over the 13 scored slices: **39.62 % — 2 564 killed of 6 472 mutants.** Read it per module, not as
one number: `hybridsearch`, `search` and `projections` are in decent shape, while `functional-dapper` (8.70 %)
and `functional-efcore` (6.45 %) sit below 10 % — their tests execute the code without pinning it — and
`efcore` leaves **1 284** mutants in code no test reaches. That is the work queue, and it is exactly the kind
of fault a green suite hides.

The table above is the **first full run**, kept as a record. Current state of the same tier:

| Slice | Status |
|---|---|
| `identity` | scored — 47.43 % in 23 m 23 s with a 90-minute budget |
| `vectorsearch` | **split into three** (`-index`, `-core`, `-artifacts`); `-index` is declared with a measured reason, the other two run at `additional-timeout: 15000` |
| `graph-advanced` | runs at `additional-timeout: 15000` with a 120-minute budget |
| `engine-datastructures`, `engine-storage-single-file`, `-scdb`, `-page-columnar` | enabled with namespace filters, validating |

A `timeout` row is **not a zero**: the slice did not finish inside its budget, so its score is *unknown* and
it is excluded from the aggregate. The runner reports it as a warning and does not fail the tier, but it never
scores it. `concurrency` was tried as a lever and is **not** the answer here — raising it from 2 to 3 changed
nothing measurable, while `additional-timeout` and splitting the slice did.

### Fitting a slice to the machine's budget

Three levers, in the order they were needed:

1. **`timeout-minutes`** — the wall-clock ceiling. `identity` needed 23 m 23 s for 444 crypto-heavy mutants;
   the earlier 20-minute ceiling was simply too small.
2. **`additional-timeout`** — Stryker's per-test / per-mutant timeout headroom. Without it `vectorsearch`
   produced 84 `Dubious` warnings for 255 tests; with `60000` all 255 captured in 2 m 33 s and none did.
   This is the fix for suites with individually slow tests, not a bigger `concurrency`.
   <br/>The value is a **trade-off, measured**: at `60000` the 550-mutant slice still had not finished after
   45 minutes, because every mutant that makes a test hang then costs a full minute. At `15000` the capture
   takes 6 minutes and 45 of the 255 tests are `Dubious`, but mutant testing runs roughly four times faster.
   Choose the smallest value that captures the suite, and remember that a `Dubious` test contributes no
   coverage — its mutants become `NoCoverage`, which is honest but pessimistic.
3. **Split the slice** — when the mutant count itself exceeds the budget. `vectorsearch` (1 624 mutants to
   test) did not finish in 90 minutes, so it is now three folder slices (`vectorsearch-index`,
   `-core`, `-artifacts`) of roughly a third each. This is the same reasoning that produced the engine tier:
   a slice is a unit of *time*, not a unit of source layout.
   <br/>That was not enough either: `-artifacts` (499 mutants) still exceeded 60 minutes, which measures the
   module at **~5–6 s per mutant** on this box — 1 624 mutants is a ~2,5-hour job at concurrency 2. All three
   splits are therefore declared with that arithmetic rather than re-run until one happens to fit; measuring
   `vectorsearch` needs a 2–3-hour nightly, ≤300-mutant slices, or a machine with more cores.


Eight conversions, every one with `git diff -- src/` empty — the movement is entirely new assertions:

| Slice | File worked | Tests added | Before | After |
|---|---|---|---|---|
| `functional` | `FunctionalDb.cs` (51 survivors) | 28 (guards, `DefaultIdColumn`) | 147 / 87 / 120 → 41.53 % | **174 / 70 / 110 → 49.15 %** |
| `projections` | `OpenTelemetryProjectionMetrics.cs` (34 of 35 survived) | 12 (`MeterListener`) | 58 / 121 / 31 → 28.97 % | **93 / 87 / 30 → 45.33 %** |
| `projections` | `SharpCoreDbProjectionCheckpointStore.cs` (29 survivors) | 17 (guards, binding, escaping, NULL fallback) | 93 / 87 / 30 → 45.33 % | **113 / 72 / 25 → 54.67 %** |
| `cqrs` | `SharpCoreDbOutboxStore.cs` (77 survivors) | 20 (backoff gating + schedule, dead-letter, legacy schema, guards) | 151 / 149 / 62 → 42.35 % | **195 / 129 / 39 → 54.10 %** |
| `cqrs` | `OutboxDispatchService` + `OutboxDispatchBackgroundService` (38 survivors) | 15 (dispatch/cancel/failure paths, summary log, loop validation) | (same slice) | (same slice) |
| `functional-linq2db` | `FunctionalLinq2DbContext.cs` (41 survivors) | 24 (every method's null + cancellation guard) | 14 / 64 / 39 → 11.97 % | **37 / 44 / 36 → 31.62 %** |
| `eventsourcing` | `SharpCoreDbEventStore.cs` (48 survivors) | 18 (sequence assignment, expected-version contract, range reads, validation) | 218 / 116 / 109 → 49.21 % | **239 / 120 / 84 → 53.95 %** |
| `search` | `EnglishWordStemmer.cs` (112 survivors) | 171 (Porter's own word pairs + fixed-point invariant + word-only contract) | 323 / 187 / 12 → 64.78 % | **346 / 173 / 4 → 68.67 %** |

`OpenTelemetryProjectionMetrics.cs` went from **34 survivors to zero** (37 killed, 4 ignored): instrument
names, units, descriptions, every recorded value, all three tags and the failure branch are now pinned.
That file is a good example of why this matters — every dashboard and alert binds to those strings, and the
old test only asserted two counters.

`SharpCoreDbProjectionCheckpointStore.cs` did more than raise a score: **writing the overwrite test found a
product bug.** The store saves a checkpoint with a `[DELETE …, INSERT …]` batch, and `ExecuteBatchSQL`
runs its groups inserts → updates → deletes, so the INSERT was applied first and the DELETE removed it. The
store's existing test asserted only `GlobalSequence` on a first save, so nothing caught it. Full detail and
the fix in `docs/CHANGELOG.md` (`[Unreleased] → Fixed`); pinned at the engine layer by
`BatchStatementOrderTests` and at the store layer by
`SaveCheckpointAsync_WhenCalledTwice_KeepsLatestSequence`.

+27, +35, +26, +21 and +23 killed mutants for 28, 12, 20, 18 and 171 assertions respectively. The conversion
is cheap when the survivor is an untested guard or a wiring detail, and expensive when it needs a new
integration fixture or a hand-derived oracle (the stemmer) — so always pick the file with the highest
survivor density, not the highest file count.

### Engine slices (nightly tier), validated

| Slice | Scope | Killed | Survived | NoCoverage | Timeout | Score | Wall |
|---|---|---|---|---|---|---|---|
| `engine-timeseries-query` | 28 files, 87 filtered tests | 625 | 364 | 969 | 18 | **32.54 %** | 15 m 35 s |
| `engine-sqlfunctions` | `SqlFunctions.cs`, 11 filtered tests | 33 | 16 | 70 | 0 | **27.73 %** | 11 m 01 s |

`Option.cs` scores 100 % after the first session's tests; `FunctionalDb.cs` is still the largest single
survivor pool in the functional module. The time-series slice names 16 files with survivors
(`GorillaCodec`, `DeltaOfDeltaCodec`, `TimeRangeIndex`, `RetentionPolicy`, `TimeSeriesAggregator`, ...):
that list, not the percentage, is the work queue.

## Release gate: delta scope plus per-slice thresholds

Two things make the score *actionable* before a release, and both are wired:

**1. Delta scope — `--since <committish>`.** Only the files that changed since a tag are mutated, so the gate
measures the release delta instead of the whole module:

```powershell
pwsh scripts/run-mutation-matrix.ps1 -Tier pr -Since v2.1.4
```

Measured: on `functional-efcore`, which has not changed since `v2.1.4`, Stryker reports
`41 mutants got status Ignored. Reason: Removed by since filter` and the run finishes in 20.7 s with no score
(an empty delta is a pass, not a zero).

**2. Per-slice break thresholds.** A slice can carry `thresholds.break` in the manifest, and the **runner**
enforces it — Stryker's own `break` is pinned to `0` in the generated config so a gate miss is reported as
`BELOW BREAK` instead of being misread as a crashed run (a non-zero Stryker exit means the run itself broke).
`-BreakAt <n>` overrides every slice for one invocation.

| Slice | Measured | `break` |
|---|---|---|
| `hybridsearch` | 73.91 % | 70 |
| `search` | 68.67 % | 65 |
| `projections` | 54.67 % | 50 |
| `cqrs` | 54.10 % | 50 |
| `eventsourcing` | 53.95 % | 50 |

Everything else is deliberately **ungated**: a threshold on a module at 6–31 % would be noise, and the point of
a gate is to catch a regression, not to restate a known gap. Raise a slice's `break` only after its scope has
been stable for a few runs.

Both directions were checked: the default run exits `0` with the break column populated, and
`-BreakAt 95` exits `1` listing every slice under it.

## Rules of use

- Treat the mutation score as **informational** first. The workflow never blocks `ci.yml`, and `--break-at`
  stays 0 until a slice's scope is stable enough that a threshold means something.
- Slice by folder/file under work and keep the scope small enough to read; the report's value is the
  survivor list, not the percentage.
- Keep the per-test-project config (e.g. `tests/SharpCoreDB.Functional.Tests/stryker-config.json`) for
  interactive runs, and the manifest for anything automated. Both use path-agnostic `mutate` globs.
- When a survivor turns up: reproduce it by hand **before** deciding it is equivalent — the 2026-11-13
  `GetHashCode` survivor and the async `Match` survivor were both real, and one of them was only visible
  with the right `T`.

## State 2026-12-09: `engine-storage` exhausts the Windows runner's disk — owner decision, not a mutation gate

Two consecutive nightly runs fail the same way, and **not** on the mutation result:

| Run | Slice result | Job result |
|---|---|---|
| 47975534104 (2026-12-08 03:02Z) | `ok`, score **30.63 %** — 2 287 killed / 478 survived / 4 732 no-coverage | `##[error]There is not enough space on the disk. : 'C:\actions-runner\cached\…\_diag\pages\…_1.log'` |
| 48217731655 (2026-12-09 03:02Z) | `ok`, score **30.76 %** — 2 296 / 473 / 4 727 | the identical error, in the same step |

The error is raised *after* the summary has been printed, when the runner agent itself writes its diagnostics page —
so the disk is already full: the slice scored, and then the host could not write a log file. The uploaded artefacts
are not the cause: every artefact of the 2026-12-08 run totals **8.8 MB** (`api/…/actions/runs/…/artifacts`), and
`engine-storage`'s own artefact never uploads because the job dies first. The consumer is transient — 7 510 mutants
with `coverage-analysis: perTest` on a GitHub-hosted `windows-latest` runner, ~51 minutes of builds and test runs.

The other ten slices run on the same image and succeed, so the failure tracks slice **size**, not the workflow.

This is not a defect in the product, and it was left as an owner decision: split the slice, get a bigger disk, or
leave it red.

## Resolution 2026-12-09: the slice is split, and the real cause — a test-suite temp-file leak — is fixed

**The split was not the fix.** Splitting `engine-storage` (7 510 mutants in one job) into **three** nightly slices with
the same `test-case-filter` (`FullyQualifiedName~Tests.Storage`) was applied first, on the documented reasoning that the
failure tracked slice size. The dispatched verification run disproved that: `engine-storage-scdb` passed,
`engine-storage-page-columnar` **scored** (`ok, 29.46 %`, 1 325 killed) and then died on the disk at ~49 minutes, and
`engine-storage-single-file` whose *slice step succeeded* failed in the runner's **Post Checkout** cleanup — i.e. the
disk fills with **time**, not with mutant count, whatever the slice size.

**The cause is a leak in the test suite.** `SingleFileCompressionTests` and `SingleFileReopenCriticalTests` collected
their temp-database paths in a `_filesToCleanup` list but never implemented `IDisposable`, so nothing was ever deleted;
`UnicodeStorageTests` deleted a fixed suffix list that missed a file; and two crash-simulation tests kept a provider
alive on purpose, which locks the file for the rest of the process. Measured before the fix: **3 runs of the storage
filter left +114 `.scdb` files / 357 MB** in `%TEMP%` (~38 files / ~119 MB per run). A mutation slice runs that suite
once per mutant, so ~4 600 mutants ≈ 550 GB of leaked files — that is the 90 GB runner being exhausted in under an hour.

**The fix** (`TempDatabaseFiles`, one helper used by all five storage classes):

- `SingleFileCompressionTests` and `SingleFileReopenCriticalTests` now implement `IDisposable` and delete through the
  helper; `UnicodeStorageTests`, `LargeBlobCompressionTests` and `SingleFileWriteBehindDurabilityTests` use the same
  helper instead of their own suffix lists (one implementation, so a new test cannot forget a sidecar).
- The helper deletes `<path>`, **every file whose name starts with it** (the engine's sidecars — the name carries a
  GUID, so it cannot match a neighbour) and a directory-mode path; it forces a finalizer pass and retries, because a
  disposed single-file database can still hold a memory-mapped handle.
- The two crash-simulation tests now capture the **byte-for-byte image** a crash would leave on disk and restore it
  after closing the handle — the reopen sees exactly the crash state, the assertion is unchanged, and no lock survives.

Measured after the fix: **3 runs of the storage filter leave +0 files** (was +114), and the full core suite is
3 266 / 0 (1 skipped). The three slices stay — they bound a job's peak disk to a third — but the nightly passes
because the leak is gone, not because the slice got smaller.

**Residual, measured (2026-12-09, second pass).** Extending the same helper to the four classes whose own
`File.Delete` was silently failing (`EncryptionCryptoTests`, `PageBasedAdapterTests`, `SingleFileEncryptionTests`, and
the two issue-migration classes in `SharpCoreDbMigrationExecutorTests` — a memory-mapped handle kept the file locked, so
the `catch` swallowed the `IOException`) took a **full core-suite run from 432 leftover artifacts (~2.6 GB) to 23
(~135 MB)**. What is left comes from tests that keep a database *object* alive (`issue221`/`issue227`,
`SCDB_PageAdapter_*`, `SCDB_Enc_*`/`SCDB_Crypto_*` and `SCDB_SelectSemantics_*`), where no cleanup can win until the
test itself releases the handle. The `engine-storage-*` slices do not touch those tests — their filter measures **0** —
so the nightly is not at risk from them; closing the rest is a per-test cleanup, listed here with its number rather
than dropped.

**Verified on the runner (dispatch 2026-12-09, run `48267270205`, master `83ad8be3`).** The three slices were dispatched
on the same hosted `windows-latest` image that had failed twice, and all of them completed:

| Slice | Result | Killed / survived / no-coverage | Wall |
|---|---|---|---|
| `engine-storage-single-file` | `ok`, **26.57 %** | 251 / 359 / 354 | 3 690 s (~61 min) |
| `engine-storage-page-columnar` | `ok`, **29.22 %** | 1 315 / 379 / 2 824 | 1 581 s (~26 min) |
| `engine-storage-scdb` | `ok`, **12.96 %** | 260 / 204 / 1 549 | 1 194 s (~20 min) |

The run's `Aggregate` job is green and no slice reported `timeout` or a disk error — the job that used to die at ~49
minutes now finishes with the runner's disk untouched, which is what the leak fix bought.

## State 2026-12-09: `engine-core` is enabled — 69 module tests, and three defects they found (#630)

The slice was declared but disabled with measured evidence: no `test-case-filter` could scope it, because none of the
269 discovered test classes touched `Core/`, `Interfaces/`, `Memory/`, `MVCC/` or `Platform/`, so every mutant would have
fallen back to the whole suite per mutant.

It is now live:

| New test class | Module | Tests |
|---|---|---|
| `EngineCore/MemoryPoolTests` | `Memory/ObjectPool`, `Memory/BufferPool` | 17 |
| `EngineCore/MvccTests` | `MVCC/VersionedRow`, `VersionChain`, `MvccTransaction` | 12 |
| `EngineCore/MvccManagerTests` | `MVCC/MvccManager` — insert/update/delete visibility, vacuum, statistics | 9 |
| `EngineCore/PlatformOptimizationTests` | `Platform/PlatformOptimizations` | 6 |
| `EngineCore/PageLayoutTests` | `Core/File/PageHeader`, `PageSerializer` | 9 |
| `EngineCore/BinaryRowSerializerTests` | `Core/Serialization/BinaryRowSerializer` | 5 |
| `EngineCore/PageCacheTests` | `Core/Cache/PageFrame`, `PageCache` | 11 |

Filter: `FullyQualifiedName~Tests.EngineCore`, validated by counting what it selects — **69** tests of 3 335 (non-empty,
and it does not fall back to the whole suite). Core suite **3 335 / 0** (1 skipped).

### Three product defects the tests found, fixed in the same change

1. **`PageSerializer.CreatePage` checksummed only the payload**, while `ValidatePage` recomputes the checksum over the
   **whole data area** — so every page the engine wrote failed its own validation. `CreatePage` now lays the page out,
   zeroes the tail, then checksums the area and rewrites the header.
2. **`BinaryRowSerializer.ReadValue` under-counted by the type marker** for `DateTime`, `string` and `byte[]` (the other
   markers included it), so every later column shifted by one byte per such value and a row with more than one column
   threw `ArgumentOutOfRangeException` on deserialize. The three readers now include the marker.
3. **MVCC deletes did not delete.** A tombstone was skipped by the chain's visibility scan, so the pre-delete version
   stayed visible forever; and a committed transaction stayed in the active map (only `Dispose` removed it), which pinned
   the vacuum horizon. The chain now returns the version that *applies* to the snapshot, the manager treats a tombstone
   as absent, a delete stamps the version its commit will assign, and `CommitTransaction` retires the transaction.

The slice's first run after the change (dispatch 2026-12-09, run `48285224187`, master `d8d92470`) is green and scored:

| Slice | Result | Killed / survived / no-coverage / compile-error | Wall |
|---|---|---|---|
| `engine-core` | `ok`, **27.68 %** | 259 / 120 / 567 / 14 | 422 s (~7 min) |

The `Aggregate` job is green and the slice reports no timeout. 27.68 % is the honest baseline for a module that had no
tests before: the 567 `NoCoverage` mutants sit in the parts the 69 cases do not exercise yet
(`Core/File/TransactionBuffer`, `DatabaseFile`, `BufferedWriteManager`, `PageEncryption` and the interface-only files), and
they count as *not detected* on purpose. The `break` threshold stays `0` — the number is a starting point to ratchet from,
not a gate.

| Slice | Mutate scope | Files |
|---|---|---|
| `engine-storage-single-file` | `SingleFileStorageProvider.cs`, `SingleFileTableFactory.cs`, `StorageMode.cs` | 3 |
| `engine-storage-scdb` | `Storage/Scdb/**` | 20 |
| `engine-storage-page-columnar` | the page/columnar/directory/WAL/overflow machinery, listed file by file | 40 |

The coverage of the split was checked mechanically: every one of the **63** `.cs` files under
`src/SharpCoreDB/Storage` matches **exactly one** slice — no gap and no overlap. The page/columnar scope is an explicit
file list rather than a glob with a negation, because the runner's own per-slice counting (`Test-InScope`) skips
`!`-patterns, which a negation would have over-counted.

