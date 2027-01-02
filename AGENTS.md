## SharpCoreDB

Embedded + networked database engine for .NET with AES-256-GCM encryption, a gRPC server, and a
package family spanning ADO.NET, EF Core, Dapper, linq2DB, YesSql, Sync, Analytics, VectorSearch,
Graph, EventSourcing, CQRS and Projections. C#/.NET, `LangVersion=preview`. Deep documentation lives
in `docs/` (start at `docs/INDEX.md`); the live performance mission is
`docs/performance/AUTONOMOUS_AGENT_BRIEF.md`. `master` is the `net11.0` / C# 15 line (2.3.24 — the
.NET 11 GA line; see `docs/net11/PROMOTION_TO_MAIN.md`). The net10.0 / C# 14 stable line is parked on
`release/v2.0` for 2.0.x servicing and is built by `ci-net10.yml`.

## Policy


- Never force-push, rewrite history, delete the worklog, change `global.json`, modify release/version
  metadata or package versions, or pack/publish.
- **A project is only finished when Sonar is green.** A green build, suite and smoke test are necessary,
  not sufficient: the SonarCloud quality gate on the branch/PR must read `OK` with every condition, the
  three ratings at A, **0 open vulnerabilities** and every hotspot reviewed. A red gate is a defect to
  fix in the same session — the working and non-working routes are in
  `.clinerules/40-definition-of-done.md`, never weaken a guarantee to clear a finding.
- Never disable encryption to win, and never trade durability — WAL semantics, crash-consistency and
  the reopen round-trip matrix stay green (Brief §11).
- Never flip the fixed-width layout default: it is a measured −24% regression on the PK-less shape
  (Brief §8 trap 3).
- All documentation in English — docs, READMEs, specs, plans and code comments alike.
- Full SQLite compatibility is required: supported SQLite syntax and features must never be less than
  SQLite's; extra capability is fine.
- Server ships multiple databases plus system databases, and enforces HTTPS/TLS with minimum TLS 1.2 —
  never a plain-HTTP endpoint.
- New features stay optional; Event Sourcing ships as its own NuGet package; issue-driven user
  features outrank server-mode work.
- gRPC is the flagship server protocol; binary/HTTP are secondary.
- The graphical UI lives in the standalone repo `MPCoreDeveloper/SCDMS`, not here.

## Where things are

- Performance mission and its absolute rules: `docs/performance/AUTONOMOUS_AGENT_BRIEF.md`
- Performance plan (single source of truth): `docs/performance/INSERT_UPDATE_PERFORMANCE_PLAN.md`.
  Its only reporting channel is `docs/performance/WORKLOG.md` (append-only) — resume from the last
  `NEXT:` line, never from memory.
- Status, history and feature matrix: `docs/PROJECT_STATUS.md`, `docs/CHANGELOG.md`,
  `docs/FEATURE_MATRIX.md`, `docs/INDEX.md`
- Spec-Driven Development: Cline slash commands in `.clinerules/workflows/speckit-*.md`, backed by
  `.specify/` (templates, PowerShell scripts, `memory/constitution.md`). Run `/speckit-constitution`
  before the first `/speckit-specify`.
- Research artefacts behind the performance plans: `docs/performance/research/`.
- SIMD code must satisfy `.github/SIMD_STANDARDS.md` — `System.Runtime.Intrinsics` only, never
  `System.Numerics.Vector<T>`.
- Regression canaries that must stay green: `ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`,
  `FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`,
  `WritePathProfilerTests`, `FixedWidthInlineValueTests.Reopen_KeepsInlineAndOverflowValues`,
  `SingleFileDirectoryParityTests`

## Running and verifying

- The .NET 11 GA SDK is pinned in `global.json` (`11.0.100`, `rollForward: latestPatch`; GA since
  2026-11-10 — an RC SDK no longer satisfies the pin). Target `net11.0` / C# 15 here; do not
  change the pin and do not assume a pre-.NET 11 context.
- **`dotnet test` does not work in this repository** — Microsoft.Testing.Platform rejects the VSTest
  target on .NET 10 SDK+. Run the MTP executable directly instead:
  `tests/SharpCoreDB.Tests/bin/Release/net11.0/SharpCoreDB.Tests.exe -filterVSTest 'FullyQualifiedName~MyTestClass'`
  (build it first; the same form writes TRX via `-result-trx <path>`).
- Build the test project directly while iterating:
  `dotnet build tests/SharpCoreDB.Tests/SharpCoreDB.Tests.csproj -c Release -f net11.0` — about 22s.
- CI runs the core suite with `Category!=Debug&Category!=Manual&Category!=Performance`; 30
  `Performance` and 3 `Debug` tests exist and are excluded by default. Tag new slow or benchmark
  tests `[Trait("Category","Performance")]` so they stay out of the default run.
- Tag allocation-ceiling canaries `[Trait("Category","Allocation")]`. They stay in `Build and Test`, but the
  **coverage** job adds `&Category!=Allocation`, because instrumentation changes what the JIT may do: measured
  2026-11-12, code coverage made the Runtime Async elision disappear (0 → 71.424 bytes per 1.000 awaited calls,
  exactly the classic figure) and pushed a batch-INSERT canary from 894 to 902 B/row.
- A clean build still emits ~299 warnings. Do not chase them as part of unrelated work.
- CI restores and builds `SharpCoreDB.CI.slnf` — not the whole solution — with
  `--configfile NuGet.Config /p:UseSharpCoreDBPackage=false`.
- Coverage floor is 18% (codecov allows up to a 2% project drop; 50% of new lines in a PR must be
  covered). Verify it before calling work ready for commit.
- **Read the SonarCloud gate before calling anything done** (the rule: `.clinerules/40-definition-of-done.md`):
  `(Invoke-RestMethod 'https://sonarcloud.io/api/qualitygates/project_status?projectKey=MPCoreDeveloper_SharpCoreDB').projectStatus`
  for the verdict and its conditions, `api/issues/search?...&resolved=false&types=VULNERABILITY` for the
  open vulnerabilities, and `...&sinceLeakPeriod=true` for the new-code window a PR is judged by. Add
  `&pullRequest=<n>` to read a PR before merging — automatic analysis only re-reads `master` after the
  push, so a green PR is the evidence that ships.

## Conventions that differ from defaults

- Every NuGet version lives in `Directory.Packages.props` (central package management is on). Never
  add a version to an individual `.csproj`; `Directory.Build.props` additionally pins
  `Microsoft.Data.Sqlite` 10.0.10 and suppresses a large `NoWarn` set.
- Test projects must reference `xunit.v3` 4.0.0 — never `xunit` v2. Keep `xunit.runner.visualstudio` at
  4.0.0+ and `Microsoft.NET.Test.Sdk` at 18.9.0+.
- Prefer Microsoft-backed packages and avoid prerelease ones, the deliberately pinned preview SDK
  being the exception.
- Name tests `MethodName_StateUnderTest_ExpectedBehavior`.
- Prefer targeted test runs over full-suite scans while iterating; query the failing tests directly
  rather than broadening when one hanging test is the bottleneck.

## Known pitfalls

- **`.gitignore` line 262 is `Backup*/`** — a new folder named `Backup/` under `src/` is silently ignored, so its files
  never reach the commit and CI fails with `CS0234` while the local build passes (2026-12-06: `DatabaseBackupService`
  had to move to `src/SharpCoreDB.Server.Core/Tenancy/`). Run `git ls-files <path>` after `git add` for any new
  directory, and prefer an existing folder.

- Quote **ratios, never absolutes**, when comparing against SQLite — SQLite's own reference drifts
  between sessions and even runs. Report encrypted (default) and `NoEncryptMode=true` numbers side by
  side, never one alone.
- Only the `--pk` arm is like-for-like: SQLite's `INTEGER PRIMARY KEY` is rowid with in-place page
  edits, while the default job's SharpCoreDB arm uses a non-key predicate.
- Never infer a verdict from a ratio before reading the code that produces it — this plan has paid
  four times for acting on an inferred reading.
- **"We need a quiet machine" is not a blocker on this box — it is a script.** Check it with
  `pwsh scripts/quiet-machine.ps1` (exit 0 = `QUIET`, 1 = `NOISY`) and clear what it names with
  `-Apply [-StopServices] -BenchTempDir D:\scdb-bench-tmp`. Run it from the repository root or pass the
  absolute path to `scripts/quiet-machine.ps1`: typed from any other directory the *path* fails to resolve
  before the script starts, so nothing runs and it looks like "it does nothing". Only *recording a baseline* needs the `QUIET`
  verdict (`--write-baseline`, reason in the commit message); gate *verdicts* are not blocked by the one
  standing finding (`WSearch` — the gate has passed on this box with it running: attempts 9/10 and
  sessions 64, 65, 66-rerun, 67). Stopping `WSearch` needs an elevated shell, so an unfixable finding is a
  *privilege* limit — never grounds to call the machine unusable or the verdict unobtainable.
- Document competitor developer experience honestly; if an API is hard to use or its docs disagree
  with the API, that is a real benchmark finding. Ease of integration counts as much as raw numbers.
- Check roadmap status against open issues before calling anything done, and mark the matching issue
  draft document resolved when roadmap work completes.

## Push and landing — amended by the owner, 2026-10-11

- The agent may **push feature branches** (`perf/autonomous-*`), open and update pull requests, and keep a
  feature branch current with `master`. The blanket "Never push / never commit to `master`" line was
  removed from this file's policy section and from Brief §9; this section is where that decision
  persists.
- **Merging into `master` or `release/*` stays an owner decission** That push runs `pack` and "Push to
  NuGet.org" (`.github/workflows/ci.yml`), and `pack/publish` is still a standing rail — so the agent
  prepares the branch and the pull request and stops there unless the owner tells so to do
- **Owner delegation (2026-12-04): merging and pushing are authorized on an explicit owner instruction.** The
  owner said "from now on you can merge and push again when I say so, and that is how it must be": when a
  session carries that instruction, the agent merges the pull request into `master` (merge commit, the repo's
  convention — branches are kept) and pushes the release commit that carries the version bump and its tag.
  This is the "unless the owner tells so to do" clause above, made explicit. What does **not** change: no
  force-push, no history rewrite, and no `pack`/`publish` from the workstation — packing stays the `pack` job
  on a master push and NuGet publishing stays `publish.yml` (trusted publishing) after a green CI run, so a
  merge *is* the publish trigger and a `dotnet nuget push` typed here is still off limits.
 

## Working rules that outrank convenience (owner directive, 2026-09-26)

- **A bug you find is yours to fix, in the same session.** A finding never leaves a session as a bare
  note, a `TODO`, a worklog bullet or a hand-off. The bar is: a test that fails before and passes
  after, build clean, core suite green, and the evidence recorded (worklog here, `docs/CHANGELOG.md`
  when the behaviour is user-visible).
- Fix the cause, not the symptom: read the code that produces the wrong behaviour before choosing a
  fix, and when the logic is duplicated, fix every copy.
- Run the wider suite after the fix, not only the new tests — the full suite has twice caught a
  regression the focused tests missed.
- Never "fix" a defect by weakening a guarantee: no disabling encryption, no trading durability, no
  editing a test until it passes.
- Only a safety-rail conflict (brief §11), an owner decision, or a defect outside this repository may
  be handed on — and then it is logged with evidence and marked `BLOCKED`, never dropped.
- Two defects were fixed under this rule in session 62 (the five-copy DDL type map and the
  disconnect-logged-as-auth-failure); the mechanical rules live in `.clinerules/00-bug-fix-duty.md`.
- **An issue is closed only after the reporter's own case has been re-run in this session and passes, and
  a regression test named for it exists in the repository.** "Fixed in master", a green unit test and a
  fix inferred from the code are not a test of their case; the closing comment names the version that was
  actually executed and what it did. For **external reports** whose fix is on `master` but unreleased, the
  issue stays open pending reporter feedback; **internal issues raised by us** may be closed immediately
  once they have been fixed and tested (owner clarification, 2026-12-31).
  The mechanical rules — including how to prove the regression test red, and the 2026-11-13 worked example
  (issue #497, where re-running the reporter's second code path found two further defects *after* the
  first close) — live in `.clinerules/30-issue-closure.md`.

- **A change with a reference or concurrency is judged against the reference, and a fresh session tries to break it
  before "done" (owner decision, 2026-12-26 — outside review appendix G, issue #986).** The issue carries the
  **acceptance block**: invariants ("what must never happen") and reference rows
  (`# | statement, with the state it runs in | reference result | test name`), the reference being live SQLite 3.x,
  PostgreSQL 18 or SQL Server where they apply — and the **state checklist** for anything that keeps state outside the
  rows (an index, a cache, a counter). A row without a test name is not done; a test that contradicts a row is a defect
  in the test. The loop runs in order: the invariant and the state checklist are written in the issue **before** the
  code; the sequence oracle (`SqliteSequenceOracleTests`, #983) runs for a minute with the new feature's statements;
  then a **fresh session** that did not write the change receives the acceptance block, the design and the public API —
  not the code — and tries to make an invariant fail before the work is called done. The reference comparison sits
  beside the Sonar gate in `.clinerules/40-definition-of-done.md`; the sibling checklist is answered in the commit
  message (`.clinerules/00-bug-fix-duty.md`).

## Measurement environment — closed, never re-litigate (owner directive, 2026-09-26)

- **The box is quietable, and that is proven, not assumed.** `scripts/quiet-machine.ps1` exists for it:
  session 18 returned `VERDICT: QUIET` (exit 0) after `-Apply -StopServices`; the Defender path/process
  exclusion it applied is **still in force** (session 69 live probe: control ÷ data opens **1,26×**, 4/5
  rounds ≥ 1,10×); the power plan is High performance on AC, there is no throttling (100 % MaxFreq) and the
  disk queue is 0.
- **The write-path gate has PASSED on this box five times**: attempts 9 and 10 (2026-09-21), then sessions
  64, 65, 66-rerun and 67 (`artifacts/s67-gate.txt` — `GATE PASSED`, 8/8 metrics `ok`), the last four with
  `WSearch` still running. **So never write "the gate cannot produce a verdict here" again.** A run can
  still come out `INCONCLUSIVE` — session 69's two runs did, 3,15× and 2,64×, both on the UPDATE cell and
  neither of them cold-start — and that is a statement about *that run*: record its per-rep shape, run the
  quiet check once, and carry on. It is never a reason to park work, and never a reason to re-run until a
  green appears.
- **The only genuine limits are privilege and the baseline:** stopping `WSearch` needs an elevated shell,
  and *recording* a baseline (changing the guard's reference, §9 row 7) is an owner decision. Neither is a
  reason to call a verdict unobtainable.

