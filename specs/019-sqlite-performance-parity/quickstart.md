# Quickstart: reproduce and validate spec 019 performance work

**All paths relative to the repository root** (the feature branch checkout for spec 019).
No `pwsh` is installed in the ARM64 session; use Windows PowerShell (`powershell`) for the scripts. Never run
`dotnet test`; use the Microsoft.Testing.Platform executable.

## 0. Read first

1. `specs/019-sqlite-performance-parity/spec.md` — requirements, acceptance, priority rule (no `priority:p1`).
2. `specs/019-sqlite-performance-parity/plan.md` — sequencing, file touchpoints, rails.
3. `specs/019-sqlite-performance-parity/contracts/performance-acceptance.md` — invariants, reference rows, state
   checklist, issue/implementation guide template.
4. `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md` — long-form evidence and commands.
5. `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md` — published ARM64 results and machine specs.

## 1. Environment and rails

- Machine (reference): ASUS Zenbook A16 UX3607OA, Snapdragon X2 Elite Extreme X2E94100 (Oryon), 18 cores up to
  4.8 GHz, 47.6 GB RAM, Windows 11 Home build 10.0.28000 ARM64, .NET 11.0.1 / SDK 11.0.101, Release/JIT.
- Branch: the spec 019 epic feature branch (currently `mpcoredeveloper-spec-019-epic-acceptance`); no force-push, no history rewrite.
- Never disable encryption, trade WAL/FullSync durability, flip the fixed-width default, change on-disk format,
  break public API, or use `System.Numerics.Vector<T>` (SIMD uses `System.Runtime.Intrinsics`).
- Real bugs are `priority:p1` and outrank this epic; this epic is roadmap `priority:p2`/`priority:p3`.

## 2. Quiet gate (required for quotable claims)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\quiet-machine.ps1 -BenchTempDir D:\scdb-bench-tmp
# exit 0 = QUIET, exit 1 = NOISY
# clear what it names:
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\quiet-machine.ps1 -Apply -StopServices -BenchTempDir D:\scdb-bench-tmp
```

Record the verdict in the run notes/issue. If NOISY, the claim is **provisional**; do not call a cell a win/loss
from that run. The 2026-12-30 ARM box was NOISY (Balanced power plan, WSearch/SysMain/DiagTrack, Defender path
exclusion ineffective, non-elevated shell); same binary moved 1.6–1.8x between runs.

## 3. Build engine, tests and harness (Release, net11.0)

```powershell
dotnet build src\SharpCoreDB\SharpCoreDB.csproj -c Release -f net11.0 --configfile NuGet.Config /p:UseSharpCoreDBPackage=false
dotnet build tests\SharpCoreDB.Tests\SharpCoreDB.Tests.csproj -c Release -f net11.0 --configfile NuGet.Config /p:UseSharpCoreDBPackage=false
dotnet build tests\benchmarks\SharpCoreDB.Benchmarks.Comparative\SharpCoreDB.Benchmarks.Comparative.csproj -c Release -f net11.0 --configfile NuGet.Config /p:UseSharpCoreDBPackage=false
```

## 4. Baseline / after benchmark commands

```powershell
$env:SHARPCOREDB_BENCH_TEMP = 'D:\scdb-bench-tmp'
$env:SHARPCOREDB_BENCH_REPS = '8'          # per-rep rows are archived; paired interleaving is the default for --pk-default
$env:SHARPCOREDB_LADDER_REPS = '3'
$env:SHARPCOREDB_PK_DEFAULT_VARIANT = 'tuned'   # product default on 2.3.22; default arm also available
$exe = 'tests\benchmarks\SharpCoreDB.Benchmarks.Comparative\bin\Release\net11.0\SharpCoreDB.Benchmarks.Comparative.exe'

& $exe --pk-default          # fair-PK product-default paired arm vs SQLite
& $exe --pk-default-batch    # SQL-free batch arm vs SQL
& $exe --pk                  # fixed-width plain / at-rest / legacy variable medians
& $exe --readtest            # SQL vs Direct vs LINQ read overhead
& $exe --pk-prepared         # raw ExecuteBatchSQL vs ExecuteBatchPrepared
& $exe --pk-ab               # interleaved plain vs tuned A/B (at-rest tax; see research §"Protocol")
& $exe --pk-profile          # stage profile (insert/update/delete, plain/enc variants)
```

For a **final claim**, pool ≥ 16 (target 24) paired reps with interleaved arms, archive the JSON under
`tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/` (never overwrite/delete old archives), and report:
median ratio, min–max range, rep count, two-sided sign test p-value, quiet verdict, machine/.NET/engine config,
and both encrypted and plaintext sides when relevant. A range that spans 1.00x is reported as undecided.

Internal allocation probe for READ (T005/T007–T010) should print B/op and ops/s for:
`db.ExecuteQuery(Sql, reusedDict)`, `parser.ExecuteQuery(plan, dict)`,
`Table.TrySelectIndexedPointLookup`, `db.FindByPrimaryKey`, `Table.FindByPrimaryKey`,
`Table.RecordPrimaryKeySeek`, `GetOrAddPlan`, `SqlStatementText.Normalize`, `UseConnection`,
`ThrowIfPositionalUnbound`. Baseline expected (noisy ARM, 10k iters): 1,872 / 1,734 / 1,446 / 854 / 854 / 504 /
24–96 / 0 / 0 / 0 B/op.

## 5. Run targeted tests (MTP executable, never `dotnet test`)

```powershell
$tests = 'tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe'
& $tests -filterVSTest "FullyQualifiedName~ReopenRoundTripMatrixTests"
& $tests -filterVSTest "FullyQualifiedName~FormatCompatPolicyTests"
& $tests -filterVSTest "FullyQualifiedName~FixedWidthBulkUpdateTests"
& $tests -filterVSTest "FullyQualifiedName~FixedWidthBulkDeleteTests"
& $tests -filterVSTest "FullyQualifiedName~FixedWidthPatchTests"
& $tests -filterVSTest "FullyQualifiedName~WritePathProfilerTests"
& $tests -filterVSTest "FullyQualifiedName~SingleFileDirectoryParityTests"
& $tests -filterVSTest "FullyQualifiedName~FixedWidthInlineValueTests"
# new READ allocation canary (T005): category Allocation; exclude from coverage job but run here
& $tests -filterVSTest "FullyQualifiedName~ReadPathAllocationTests"
# TRX: add -result-trx artifacts\read-tests.trx
```

Default CI core suite filter: `Category!=Debug&Category!=Manual&Category!=Performance`; coverage job adds
`&Category!=Allocation`. Tag slow/benchmark tests `[Trait("Category","Performance")]`; allocation canaries
`[Trait("Category","Allocation")]`.

## 6. Task workflow for a later contributor

1. Pick an open child issue from the epic; check dependencies in `tasks.md`/issue body; ensure no `priority:p1`
   bug work is waiting.
2. Read its guide, the linked research finding, and the acceptance contract. Confirm the baseline on a quiet box
   (T004–T006 artifact if available); otherwise own a provisional measurement.
3. Write the failing canary first (name `MethodName_StateUnderTest_ExpectedBehavior`; allocations/correctness, not a
   single timing), run it red on the baseline, then implement the smallest cut.
4. Run targeted tests + regression canaries + paired A/B (`--pk-default` 16–24 pooled reps); archive JSON; report
   ratio/range/sign test + allocations + quiet verdict. Record unflattering outcomes; revert if no gain.
5. Run full core suite, coverage floor (18% project, 50% new lines), build clean (no new warnings), ApiCompat,
   Sonar gate OK (3 ratings A, 0 vulnerabilities, hotspots reviewed). Update `WORKLOG.md` (append-only) and
   `docs/CHANGELOG.md` when user-visible; update benchmark docs/claims.
6. In the issue: link commit, archive path(s), test names, before/after ratios, Sonar evidence; mark complete and
   tick the epic checklist. Design-only issues stop at the design note + owner decision.

## 7. Deliverables of this planning delivery

- `specs/019-sqlite-performance-parity/` (spec, plan, research, tasks, quickstart, contracts, checklist).
- GitHub epic + one issue per open task with guides, labels (`performance`, `enhancement`/`investigation`/
  `documentation`, `priority:p2`/`priority:p3` — never `priority:p1`) and dependencies.
- No source or test code modified; `src/` and `tests/` remain identical to the base revision.