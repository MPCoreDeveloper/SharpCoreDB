# Tasks: SQLite-performance parity and improvement (spec 019)

**Feature**: `specs/019-sqlite-performance-parity`
**Created**: 2026-12-30
**GitHub issues**: epic **#1116** — children **#1117–#1143** (the map below and each checklist item carry the issue number; every issue body mirrors its guide block).

**Status**: **implemented and acceptance-tested (2026-12-30/31); rounds 2 and 3 delivered.** Phases 1–9 are complete: T004–T009,
T012–T015, T017–T026 and T029 delivered the allocation cuts, paired verdicts, benchmark harnesses and
documentation; T010/T011 closed measured-not-needed with evidence; T016/T027/T028 delivered design notes only
(owner go/no-go required before any implementation); T030 closed the acceptance gate. Measurement caveat: every
benchmark archive was collected on the NOISY ARM64 box and is provisional until the QUIET 24-rep confirmation.
Round 1 build 0 errors; regression/task canaries 105/105 plus allocation 23/23 (sequential) and gate tests 6/6;
full core suite 10,951 tests, 0 failed, 1 documented skip; coverage 65.17% merged; SonarCloud PR #1148 gate OK at
`7644503f` (ratings A/A/A, 0 bugs, 0 vulnerabilities, hotspots reviewed 100%). Round 2 (T031–T033, #1149–#1151):
parameterized DML AST cache + structured PK UPDATE/DELETE fast paths; full core suite 10,957/0/1 skip, EF Core
337/337, linq2db 99/99; probe UPDATE 470 → 37,274 ops/s (1.18 MB → 8.8 KB/op), DELETE 3,446 → 43,555 ops/s
(166.7 KB → 3.7 KB/op); mixed archive 12,805 ops/s / 0.0325x SQLite (provisional NOISY). Round 3 (T034–T035,
#1152–#1153): authoritative PK miss fast path for simple equality SELECT (deleted/missing key 242,644 → 216 B/op;
same-shape probe 386.7 → 2.4–2.6 ms / 1,000 reads provisional); full core suite 10,965/0/1 skip, allocation 25/25
sequential, EF Core 337/337, linq2db 99/99, coverage 65.20% merged; final mixed archive 52,630 ops/s / 0.1687x
same-run SQLite (same-session check 0.2126x; provisional NOISY). Guides for reference are in the "Implementer guides" section below (each block is
also mirrored into the matching GitHub issue body).

**Goal**: improve SharpCoreDB CRUD performance versus SQLite honestly on ARM64 (Snapdragon X2 Elite Extreme,
18 cores up to 4.8 GHz, 47.6 GB, Windows 11 build 28000, .NET 11.0.1), starting from the 2026-12-30 research and
benchmarks. **Priority rule**: real bugs (`priority:p1`) outrank this epic; the epic is roadmap `priority:p2`/`p3`
and every child carries `performance` + `priority:p2`/`priority:p3` — **never `priority:p1`, never `bug`**.

**Input**: `spec.md`, `plan.md`, `research.md`, `quickstart.md`, `contracts/performance-acceptance.md`; full evidence
`docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md` and
`docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`.

**Tests**: xunit.v3 only; never `dotnet test` — use the MTP executable (see `quickstart.md`). Allocation canaries
get `[Trait("Category","Allocation")]`; slow benchmarks `[Trait("Category","Performance")]`. Regression canaries:
`ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`, `FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`,
`FixedWidthPatchTests`, `WritePathProfilerTests`, `FixedWidthInlineValueTests.Reopen_KeepsInlineAndOverflowValues`,
`SingleFileDirectoryParityTests`.

**Organization**: tasks are grouped by phase and user story (US1–US6, priority order inside the epic) so each story
is independently testable and can be delivered incrementally. Sizes: **S** = one focused session, **M** = one long
session or two, **L** = needs its own design pass.

**Format**: `- [ ] Tnnn [P?] [USn?] Description with exact file path`. `[P]` = can run in parallel with other `[P]`
tasks in its phase (different files, no dependency); US labels apply to user-story phases only.

## Phase 1: Setup, intake and spec-kit artifacts (done, no product code)

- [x] T001 Intake: read `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`,
      `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`, `docs/performance/CRUD_PARITY_PLAN.md`,
      `docs/performance/SQL_UPDATE_PARITY_DEEP_DIVE.md`, `docs/performance/PERFORMANCE_AUDIT_2026-12-23.md`, and the
      ARM64 archives under `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/`; confirm the NOISY-box
      evidence and the spec 013–018 ownership boundaries.
- [x] T002 Write the spec-kit artifacts: `specs/019-sqlite-performance-parity/spec.md`, `plan.md`, `research.md`,
      `quickstart.md`, `contracts/performance-acceptance.md`, `checklists/requirements.md`, `tasks.md` (in English,
      repo policy; Dutch user request preserved in spec Input).
- [x] T003 Create the GitHub epic and one child issue per open task with the guide, labels
      (`performance`, `enhancement`/`investigation`/`documentation`, `priority:p2`/`priority:p3` — never
      `priority:p1`/`bug`), size and dependencies; link every child from the epic and record the issue map here.

## Phase 2: Foundational (blocking prerequisites for all user stories)

- [x] T004 **#1117** [P] Publish the quiet-box measurement protocol and archive naming runbook in `docs/performance/` (no
      engine code; blocks every final claim) — guide G004.
- [x] T005 **#1118** [P] Add the READ allocation diagnostic probe and `ReadPathAllocationTests` canary scaffold in
      `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/Program.cs` and `tests/SharpCoreDB.Tests/` (blocks US2
      red/green proof) — guide G005.

## Phase 3: User Story 1 — trustworthy ARM64 measurement baseline and guard

- [x] T006 **#1119** [US1] Record the quiet-box baseline archives (pooled paired reps, `--readtest`, `--pk-prepared`,
      `--pk-ab`, ladder) and publish the acceptance-threshold table in `docs/performance/` + `WORKLOG.md` (no engine
      change; depends on T004/T005) — guide G006.

## Phase 4: User Story 2 — SQL point READ parity via allocation-driven cuts

- [x] T007 **#1120** [P] [US2] Cache PK catalogue index names in `src/SharpCoreDB/DataStructures/Table.IndexUsage.cs` with
      invalidation on every index/schema mutation (`RecordPrimaryKeySeek` 504 → 0 B/op) — guide G007.
- [x] T008 **#1121** [P] [US2] Cache the connection-scope requirement on `CachedQueryPlan`
      (`src/SharpCoreDB/DataStructures/CachedQueryPlan.cs`, `src/SharpCoreDB/Services/SqlScalarExpression.cs`,
      `src/SharpCoreDB/Services/SqlParser.Core.cs`) — guide G008.
- [x] T009 **#1122** [US2] Remove LINQ closure/list/per-row temporal-scan waste from the simple SELECT wrapper
      (`src/SharpCoreDB/Services/SqlParser.Core.cs` `TryExecuteSimpleSelect` / `NormalizeTemporalRows`; depends on
      T008 because same file) — guide G009.
- [x] T010 **#1123** [US2] Cache validated simple-plan state per table schema in `SqlParser.Core.cs` / `CachedQueryPlan.cs`
      (conditional on T012 measurement: only if READ target still missed) — guide G010.
- [x] T011 **#1124** [US2] Design and A/B the optional numeric PK B-tree span lookup (`BTree.cs`, `Table.CRUD.cs`,
      `SqlParser.Core.cs`; design-only until T012 shows it is needed; no format change) — guide G011.
- [x] T012 **#1125** [US2] Run the READ paired A/B verification (16–24 pooled interleaved reps, `--pk-default`, `--readtest`,
      allocation canary), archive JSON, publish ratio/range/sign-test verdict in `WORKLOG.md` + benchmark report
      (depends on T007–T009; T010/T011 conditional) — guide G012.

## Phase 5: User Story 3 — INSERT clear lead on the fair-PK shape

- [x] T013 **#1126** [US3] Audit and (if invariants hold) remove the redundant auto hash index maintained on PK columns in
      `src/SharpCoreDB/DataStructures/Table.Indexing.cs` / `Table.cs` / `Table.CRUD.cs`; feature-flagged A/B and
      full constraint/lookup/reopen tests — guide G013.
- [x] T014 **#1127** [P] [US3] Optimise hash-index batch growth and key-slice reuse in
      `src/SharpCoreDB/DataStructures/HashIndex.cs` and `Table.CRUD.cs` (`UpdateHashIndexes`/`AddBatchKeys`) —
      guide G014.
- [x] T015 **#1128** [P] [US3] Precompute the batch INSERT validation plan in `Table.CRUD.cs` / `Table.Serialization.cs`
      (preserve exact constraint errors/messages; measure B/row) — guide G015.
- [x] T016 **#1129** [US3] Design only: batch engine insert with `ReadOnlySpan<byte>`/pooled row slices
      (`Table.Serialization.cs`, storage engines; owner-gated, no implementation) — guide G016.
- [x] T017 **#1130** [US3] Run the INSERT paired A/B verification (`--pk-default` + `--pk-default-batch`, engine B/row before/
      after), archive JSON, update `WORKLOG.md`/benchmark report (depends on T013–T015) — guide G017.

## Phase 6: User Story 4 — UPDATE/DELETE tail and encrypted cost

- [x] T018 **#1131** [US4] Measure the at-rest tax with the interleaved `plain` vs `tuned` A/B and attribute the second
      `db.Flush()` inside the timed window in the benchmark harness; publish paired archive/notes (no engine change;
      gates T019/T020) — guide G018.
- [x] T019 **#1132** [US4] Reduce the encrypted contiguous UPDATE per-row buffer chain (`Table.CRUD.cs:5565` and storage
      buffered-overwrite copy policy; depends on T018; high correctness gate) — guide G019.
- [x] T020 **#1133** [US4] Evaluate and (only if T018 justifies it) implement DELETE without payload decrypt with PK-slot
      proof, fallback on mismatch and disagreement/reopen canary (`Table.CRUD.cs`, storage; depends on T018;
      design-gated) — guide G020.
- [x] T021 **#1134** [US4] Run UPDATE/DELETE pooled paired A/B verification (16–24 reps, default/tuned/at-rest, range/slow-rep
      report), archive JSON and update `WORKLOG.md` (depends on T018–T020) — guide G021.

## Phase 7: User Story 5 — SQL/ORM and mixed workloads

- [x] T022 **#1135** [US5] Profile and promote prepared/batch APIs in ADO.NET/EF Core/linq2db paths and document the
      recommended shape (`docs/manual/performance.md`, provider/ORM benchmarks; measure raw vs prepared vs SQL-free)
      — guide G022.
- [x] T023 **#1136** [US5] Compile WHERE predicates once per scan and remove per-row StructRow filter dictionary
      materialisation (`Table.Scanning.cs`, `QueryExecutor.cs`, `Database.PerformanceOptimizations.cs`; audit items
      1–2) — guide G023.
- [x] T024 **#1137** [US5] Decode only projected columns before full row decode (`QueryExecutor.cs`, `SqlParser.DML.cs`; audit
      item 2.4) — guide G024.
- [x] T025 **#1138** [US5] RecordReadCache page-range invalidation + per-file LRU and mixed-workload cache test
      (`Storage.RecordReadCache.cs`, benchmark `Program.cs`, cache tests) — guide G025.
- [x] T026 **#1139** [US5] Add opt-in EventCounters and the mixed 70R/20U/10D benchmark mode (`Database.Statistics.cs`,
      benchmark `Program.cs`, docs; no hot-path cost when disabled) — guide G026.

## Phase 8: User Story 6 — structural options (design only, owner-gated)

- [x] T027 **#1140** [US6] Design note: integer PK B-tree / rowid-like key (format/migration/API impact, expected gain, risk;
      **no code without owner go/no-go**) — guide G027.
- [x] T028 **#1141** [US6] Design note: storage-level DELETE slot reuse (v2.5 roadmap) and PageBased evaluation
      (**no code without owner go/no-go**) — guide G028.

## Phase 9: Polish and cross-cutting acceptance

- [x] T029 **#1142** [US5] Sync documentation and claims: `docs/manual/performance.md`,
      `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`, `docs/performance/WORKLOG.md`, `docs/CHANGELOG.md` (only if
      user-visible), version labels to latest; record unflattering/withdrawn claims — guide G029.
- [x] T030 **#1143** [US5] Epic acceptance and closure gate: regression canaries + full core suite + coverage floor (18% /
      50% new lines) + build clean/ApiCompat + Sonar gate OK for every completed phase; update epic checklist and
      close issues with evidence links; keep design-only items owner-gated (depends on all completed tasks) —
      guide G030.

## Phase 10: Round 2 — parameterized DML execution parity (2026-12-30)

- [x] T031 **#1149** Cache parsed DML ASTs (bounded, exact SQL template) and route a simple primary-key equality
      parameterized UPDATE through the typed structured UPDATE core instead of re-parsing and scanning every row
      — probe 470 → 37,274 ops/s and 1,180,609 → 8,794 B/op; `ParameterizedDmlFastPathTests`.
- [x] T032 **#1150** Parameterized primary-key DELETE fast path (`DeleteNode`, typed key, `DeleteBatchStructured`
      with `SqlForeignKeyEnforcement.BeforeDelete`) — probe 3,446 → 43,555 ops/s and 166,692 → 3,730 B/op; cascade/
      restrict/fallback tests green.
- [x] T033 **#1151** Verify and document round 2: full core 10,957/0/1 skip; EF Core 337/337; linq2db 99/99;
      coverage 65.19% (floor 18%); mixed archive `mixed_workload_20261230_160224.json` (12,805 ops/s, ratio
      0.0325x, provisional NOISY); provider archive `provider_paths_20261230_160836.json`;
      `SPEC019_ROUND2_PARAMETERIZED_DML.md`, manual §7.12, CHANGELOG, WORKLOG; SonarCloud PR #1148 gate OK at
      `7644503f` (0 bugs, 0 vulnerabilities, hotspots reviewed 100%).

## Phase 11: Round 3 — authoritative primary-key miss fast path (2026-12-30)

- [x] T034 **#1152** Make a simple PK equality `SELECT` on a missing or deleted key answer empty from the
      authoritative PK B-tree instead of falling through to a full table scan (`Table.TryResolvePrimaryKeyLookupKey`,
      `TrySelectIndexedPointLookup`, `SelectInternal`), preserving SQLite affinity literals, non-binary collations
      and PageBased fallback; deleted-key probe 386.7 ms / 242,644 B/op → 2.4–2.6 ms / 216 B/op; new
      `PrimaryKeyMissingLookupTests` (6 tests incl. red-before/green-after allocation canary).
- [x] T035 **#1153** Verify and document round 3: full core 10,965/0/1 skip (includes #1155's 2 tests);
      allocation 25/25 sequential; EF Core 337/337; linq2db 99/99; coverage 65.20% PASS (core 72.01%); final mixed archive
      `mixed_workload_20261230_164606.json` 52,630 ops/s / 0.1687x same-run SQLite (check archive 0.2126x;
      provisional NOISY); `SPEC019_ROUND3_POINT_LOOKUP.md`, manual §7.13, CHANGELOG, WORKLOG, INDEX; round 3 PR
      #1154 against `master` (rounds 1-2 merged in PR #1148); SonarCloud PR #1154 gate result recorded on the
      PR/issues after final push.

## Dependencies

- **T004/T005 → T006 → all final verdicts** (T012, T017, T021, and later verification): measurement baseline and
  canary scaffold block any quotable performance claim.
- **T007 and T008 can run in parallel** (different files). **T009 depends on T008** (same `SqlParser.Core.cs` file).
  **T010 and T011 depend on T012 measurement** (only start if READ target is still missed).
- **T013, T014, T015** are largely disjoint; T014/T015 touch `Table.CRUD.cs` so serialise them if editing the same
  methods; **T016 design only** does not block T017. **T017 depends on T013–T015** for the final INSERT verdict.
- **T018 → T019 and T020**: do not code encrypted-update/delete changes before the at-rest tax + flush attribution
  is measured. **T021 depends on T018–T020**.
- **T022–T026 are independent P3 items**; each has its own parity/allocation test and may run in parallel where files
  do not overlap (T023/T024 both touch `QueryExecutor.cs` — serialise).
- **T027/T028 design only**; gated on measured T012/T017/T021 results and explicit owner go/no-go.
- **T029/T030 last**; closure requires evidence from every completed task and green Sonar; real bugs stay `p1`.

## Parallel Execution Examples

- **US2 first wave**: T007 (`Table.IndexUsage.cs`) and T008 (`CachedQueryPlan.cs`, `SqlScalarExpression.cs`,
  `SqlParser.Core.cs`) in separate sessions/files; T009 after T008 lands.
- **US3 wave**: T013 (index registration) + T014 (`HashIndex.cs`) + T015 (validation in `Table.CRUD.cs`) with T014/
  T015 serialised if same methods; T016 design can proceed independently.
- **US5 wave**: T025 (`Storage.RecordReadCache.cs`) and T026 (`Database.Statistics.cs` + benchmark `Program.cs`)
  parallel; T023 then T024 both in `QueryExecutor.cs`.

## Implementation Strategy

- **MVP = Phase 2 + US1 + US2 (T004–T012)**: measurement protocol, baseline, READ allocation cuts and paired verdict.
  This is the smallest independently valuable slice: it fixes the only fair-PK cell consistently behind SQLite.
- **Increment 2 = US3 (T013–T017)**: INSERT clear lead with low-risk index/validation cuts; span batch API stays
  design-only.
- **Increment 3 = US4 (T018–T021)**: at-rest tax + flush attribution first, then safe encrypted-update/delete cuts
  behind canaries.
- **Increment 4 = US5 (T022–T026)**: SQL/ORM/mixed-workload evidence and improvements; each independently shippable.
- **Increment 5 = US6 (T027–T028)**: design notes/owner decisions only.
- **Polish = T029–T030**: docs/claims sync and acceptance/closure.

**Definition of done per task**: red-before/green-after canary + regression canaries + targeted tests + full core
suite + paired archive (ratio/range/sign test, quiet verdict) + coverage floor + build clean/ApiCompat + Sonar gate
OK + WORKLOG and issue links; revert/close with evidence if no gain or an invariant fails. No task may weaken
encryption, WAL/FullSync durability, fixed-width default, on-disk format or API compatibility to win a benchmark.
---

## GitHub issue map

**Epic**: [#1116](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1116) — *[Epic] SQLite performance parity and improvement roadmap (spec 019)* (labels `type:epic`, `enhancement`, `performance`, `priority:p2`).

| Task | Issue | Labels |
|---|---|---|
| T004 | [#1117](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1117) | `performance`, `investigation`, `area:docs`, `priority:p2` |
| T005 | [#1118](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1118) | `performance`, `enhancement`, `priority:p2` |
| T006 | [#1119](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1119) | `performance`, `investigation`, `area:docs`, `priority:p2` |
| T007 | [#1120](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1120) | `performance`, `enhancement`, `priority:p2` |
| T008 | [#1121](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1121) | `performance`, `enhancement`, `priority:p2` |
| T009 | [#1122](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1122) | `performance`, `enhancement`, `priority:p2` |
| T010 | [#1123](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1123) | `performance`, `enhancement`, `priority:p2` |
| T011 | [#1124](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1124) | `performance`, `investigation`, `priority:p3` |
| T012 | [#1125](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1125) | `performance`, `investigation`, `priority:p2` |
| T013 | [#1126](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1126) | `performance`, `enhancement`, `priority:p2` |
| T014 | [#1127](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1127) | `performance`, `enhancement`, `priority:p2` |
| T015 | [#1128](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1128) | `performance`, `enhancement`, `priority:p2` |
| T016 | [#1129](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1129) | `performance`, `investigation`, `priority:p3` |
| T017 | [#1130](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1130) | `performance`, `investigation`, `priority:p2` |
| T018 | [#1131](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1131) | `performance`, `investigation`, `priority:p2` |
| T019 | [#1132](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1132) | `performance`, `enhancement`, `priority:p3` |
| T020 | [#1133](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1133) | `performance`, `enhancement`, `priority:p3` |
| T021 | [#1134](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1134) | `performance`, `investigation`, `priority:p3` |
| T022 | [#1135](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1135) | `performance`, `enhancement`, `priority:p3` |
| T023 | [#1136](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1136) | `performance`, `enhancement`, `priority:p3` |
| T024 | [#1137](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1137) | `performance`, `enhancement`, `priority:p3` |
| T025 | [#1138](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1138) | `performance`, `enhancement`, `priority:p3` |
| T026 | [#1139](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1139) | `performance`, `enhancement`, `priority:p3` |
| T027 | [#1140](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1140) | `performance`, `investigation`, `priority:p3` |
| T028 | [#1141](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1141) | `performance`, `investigation`, `priority:p3` |
| T029 | [#1142](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1142) | `documentation`, `performance`, `area:docs`, `priority:p3` |
| T030 | [#1143](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1143) | `performance`, `investigation`, `priority:p3` |

## Implementer guides

> Each block below is the complete guide for a later agent/person and is mirrored into the matching GitHub child
> issue. Read `spec.md`, `plan.md`, `research.md`, `contracts/performance-acceptance.md` and `quickstart.md` first.
> Repo policy applies: English docs/comments, C# 15/.NET 11, xunit.v3 only, never `dotnet test`, no encryption or
> durability weakening, no fixed-width-default flip, no on-disk format change without owner decision, no
> `System.Numerics.Vector<T>`, real bugs (`priority:p1`) outrank this epic.

<!-- GUIDE:T004 -->
## T004 — Publish the quiet-box measurement protocol and archive naming runbook

**Level / labels / priority / size / dependencies**: Foundational (US1) · `performance`, `investigation`, `area:docs`, `priority:p2` · S · none

**Goal**: make every later performance claim reproducible without asking the research author questions. The
repository must contain an unambiguous, English runbook for the quiet gate, paired-rep protocol, archive metadata
and interpretation rules; no engine or test code changes.

**Context and evidence**: the 2026-12-30 ARM box was **NOISY** (Balanced power plan, WSearch/SysMain/DiagTrack,
Defender path exclusion ineffective, non-elevated shell). Identical binaries moved 1.6–1.8x between consecutive runs
and SQLite INSERT jumped 517K → 820K within an hour. The benchmark protocol already exists in
`docs/performance/CRUD_PARITY_PLAN.md` / `SQL_UPDATE_PARITY_DEEP_DIVE.md` §0.2: quiet box + interleaved paired reps
+ 16–24 pooled reps + sign test. The research report records the 2026-12-30 findings.

**Files / where to look**:
- `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md` (measurement sections, commands).
- `docs/performance/CRUD_PARITY_PLAN.md`, `docs/performance/SQL_UPDATE_PARITY_DEEP_DIVE.md` §0.2.
- `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md` (machine specs, caveats, same-run ratio rule).
- `scripts/quiet-machine.ps1` (read-only; do not weaken its gate).
- `specs/019-sqlite-performance-parity/quickstart.md` and `contracts/performance-acceptance.md` (align, do not
  duplicate contradictory text).

**Guide for the implementer**:
1. Read the files above and confirm the exact env knobs (`SHARPCOREDB_BENCH_TEMP`, `SHARPCOREDB_BENCH_REPS`,
   `SHARPCOREDB_LADDER_REPS`, `SHARPCOREDB_PK_DEFAULT_VARIANT=tuned`, `SHARPCOREDB_PK_AB_ARM_A/B`), modes
   (`--pk-default`, `--pk-default-batch`, `--pk`, `--pk-prepared`, `--readtest`, `--pk-ab`, `--pk-profile*`), and
   the existing archive filename pattern in `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/`.
2. Add a concise protocol section to `docs/performance/` (either a new `docs/performance/MEASUREMENT_PROTOCOL.md`
   linked from the research report/WORKLOG, or an appended authoritative section in the research report — do not
   delete existing evidence). Cover: machine/OS/.NET/engine identity; quiet-gate command and exit meanings; NOISY →
   provisional rule; interleaving and pooled rep count (≥16, target 24 final); paired median/min–max/sign test
   p<0.05; range spanning 1.00x is undecided; archive immutability; same-run SQLite-only ratios; encrypted vs
   plaintext side-by-side; `--pk*` like-for-like rule (no-PK ladder is not); SQLite provider difference between
   v2.1.0 `e_sqlite3` and v2.3.22 `sqlite3mc`; no deleting slow reps.
3. Document archive naming (`<mode>_<date>_<time>.json`, never overwrite) and the minimal metadata required in a
   run note (mode, env/config, quiet verdict, repo commit, machine specs, reps, paired result). Reference
   `quickstart.md` commands; remove/flag any conflicting wording in the research report without changing measured
   numbers.
4. Add the entry to `docs/performance/WORKLOG.md` (append-only, `NEXT:` line updated) recording the protocol task and
   the still-NOISY status of the ARM box. No source/test changes.

**Acceptance criteria**:
- [ ] A new contributor can follow the protocol doc + `quickstart.md` and produce a compliant run without asking
      questions; commands and env names verified against the harness code/help output.
- [ ] Protocol covers all rules in FR-001/FR-002 and the contract invariants; no conflicting duplicate statement
      remains ambiguous.
- [ ] Docs are English; WORKLOG appended; no `src/` or `tests/` change.
- [ ] Links/anchors valid; docs build/consistency tests (if any) pass.

**Out of scope / rails**: no quiet-script weakening, no benchmark code changes, no engine changes, no editing old
archives, no `priority:p1`/`bug` label.

<!-- /GUIDE:T004 -->

<!-- GUIDE:T005 -->
## T005 — Add the READ allocation diagnostic probe and `ReadPathAllocationTests` canary scaffold

**Level / labels / priority / size / dependencies**: Foundational (US2) · `performance`, `enhancement`, `priority:p2` · S · none (blocks T007–T012 red/green proof)

**Goal**: provide a repeatable way to measure B/op and throughput of the cached SQL point-read chain and a
red-before/green-after allocation canary, so T007–T010 can be judged by deterministic allocation counts rather than
noisy timings. This task adds diagnostics/tests only — no production-path optimisation.

**Context and evidence**: the research ran a temporary internals probe (session artifact, not committed) and
measured on ARM64 (10k iterations):
- `db.ExecuteQuery(Sql, reusedDict)`: **1,872 B/op**, ~190–210K ops/s
- `parser.ExecuteQuery(plan, dict)`: **1,734 B/op**, ~250–297K ops/s
- `Table.TrySelectIndexedPointLookup`: **1,446 B/op**, ~426K ops/s
- `db.FindByPrimaryKey` / `Table.FindByPrimaryKey`: **854 B/op**, ~590K/643K ops/s
- `Table.RecordPrimaryKeySeek(1)`: **504 B/op**, ~1.68M ops/s
- `GetOrAddPlan`: 24–96 B/op; `SqlStatementText.Normalize`: 0 B/op; `UseConnection`: 0 B/op (~0.22 µs);
  `ThrowIfPositionalUnbound`: 0 B/op.

**Files / where to look**:
- `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/Program.cs` (existing mode dispatch, `--readtest`,
  diagnostics output).
- `tests/SharpCoreDB.Tests/` (xunit.v3 test project; find existing allocation tests for style, e.g. classes tagged
  `[Trait("Category","Allocation")]` — grep for `GC.GetAllocatedBytesForCurrentThread`, `Allocation`, `ReadPath`).
- `src/SharpCoreDB/DataStructures/Table.IndexUsage.cs`, `Table.CRUD.cs` (`TrySelectIndexedPointLookup`,
  `FindByPrimaryKey`), `Services/SqlParser.Core.cs`, `DataStructures/CachedQueryPlan.cs`,
  `Services/SqlScalarExpression.cs` (read-only understanding; no production edits).
- Repository test naming rule: `MethodName_StateUnderTest_ExpectedBehavior`.

**Guide for the implementer**:
1. Find the existing internal APIs to reach `Table`, `SqlParser`, cached plan and `RecordPrimaryKeySeek` from a test
   or benchmark (the research probe in the session artifacts showed one way; use InternalsVisibleTo if available or
   public `ExecuteQuery`/`FindByPrimaryKey` paths otherwise; do not add public API just for a test).
2. Add a diagnostic mode to the comparative benchmark (e.g. `--read-alloc` with a clear usage line) that warms up,
   measures with `GC.GetAllocatedBytesForCurrentThread` over N iterations and prints B/op + ops/s for the probes
   above. Keep it opt-in so default runs are unchanged.
3. Add `tests/SharpCoreDB.Tests/Net11/ReadPathAllocationTests.cs` (or the existing net11 test folder — check repo
   conventions first) with `[Trait("Category","Allocation")]` and canaries:
   - full cached `ExecuteQuery` point-read allocation ceiling (initially record baseline with a diagnostic assert or
     a lenient baseline threshold that T009 tightens to ≤ 1,100 B/op; final acceptance belongs to T009/T012);
   - `RecordPrimaryKeySeek` warm-cache allocation canary (0 B/op target; will be red until T007);
   - a parity assertion that the cached simple point read returns the same row as the general parser (R1 baseline).
   Use deterministic repeat/GC settings consistent with existing allocation canaries (e.g. force full GC before
   measuring, reuse dictionary/parameters, warm up JIT) and avoid brittle single-timing asserts.
4. Print the baseline values in the issue and record them in `WORKLOG.md`/research evidence so the red-before proof
   exists before T007/T009 start. If the probe itself allocates due to test scaffolding, subtract/exclude it or
   structure the loop to measure only the target call.
5. Ensure the allocation trait keeps these tests out of the coverage job (`Category!=Allocation`) while they stay in
   normal `Build and Test` runs; verify the filter works with the MTP exe.

**Acceptance criteria**:
- [ ] `--read-alloc` (or equivalent documented mode) runs on the ARM64 box and prints B/op + ops/s for all probes;
      baseline numbers match the research within noise (documented in the issue/WORKLOG).
- [ ] `ReadPathAllocationTests` exists with `[Trait("Category","Allocation")]`, follows
      `MethodName_StateUnderTest_ExpectedBehavior`, and is demonstrably red for the target canaries before T007/
      T009 (record the failing output in the issue).
- [ ] R1 parity assertion exists; no production-code/API change; build clean; targeted MTP run passes/fails as
      expected; docs mention the diagnostic mode.
- [ ] CI/default filter behaviour verified (tests run in Build and Test, excluded in coverage via trait).

**Out of scope / rails**: no engine optimisation here (that is T007–T011), no changes to benchmark semantics or
existing JSON archives, no new package, no `System.Numerics.Vector<T>`, no `priority:p1`/`bug` label.

<!-- /GUIDE:T005 -->

<!-- GUIDE:T006 -->
## T006 — Record the quiet-box baseline archives and publish acceptance thresholds

**Level / labels / priority / size / dependencies**: US1 (P1 within epic) · `performance`, `investigation`, `area:docs`, `priority:p2` · S · depends on T004, T005

**Goal**: produce the accepted baseline on a quiet box (or document the best obtainable ARM64 baseline with all
noise caveats) and publish explicit acceptance thresholds so every later task compares against the same reference.

**Context and evidence**: published 2026-12-30 ARM64 numbers are provisional because the box was NOISY:
fair-PK `--pk-default` 8 paired reps Sharp/SQLite ratios 1.07 / 0.90 / 1.35 / 1.97 (READ range 0.44–1.14; UPDATE
range 0.84–1.76); `--pk` tuned plaintext READ 0.77x, at-rest 0.81x; `--readtest` SQL/Direct 2.12x; `--pk-prepared`
7.36x; `--pk-default-batch` batch/SQLite 0.98 / 0.99 / 1.45 / 1.66. The protocol requires quiet gate + interleaved
paired reps (16–24 pooled) + sign test.

**Files / where to look**:
- `scripts/quiet-machine.ps1` (run; do not edit unless a real defect is found and handled per bug duty).
- `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/` (archive destination; never overwrite old files).
- `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`,
  `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`, `docs/performance/WORKLOG.md`.
- `specs/019-sqlite-performance-parity/quickstart.md`, `contracts/performance-acceptance.md`.

**Guide for the implementer**:
1. Run `powershell -NoProfile -ExecutionPolicy Bypass -File scripts\quiet-machine.ps1 -BenchTempDir D:\scdb-bench-tmp`.
   Attempt `-Apply -StopServices` if needed; if `WSearch` requires elevation, record the privilege limitation
   honestly (per policy it is not grounds to call measurement impossible). If the ARM box cannot reach QUIET, check
   whether a quiet reference box is available for a confirmation run; otherwise mark ARM results provisional.
2. Build Release net11.0 (`quickstart.md` §3), then run the baseline modes with `SHARPCOREDB_BENCH_TEMP=D:\scdb-bench-tmp`:
   `--pk-default` with pooled paired reps (`SHARPCOREDB_BENCH_REPS=16` or 24 if time allows; capture per-rep shape),
   `--pk-default-batch` (8–16 reps), `--pk` (README says `Ladder_PK_DEFAULT=0`; follow the harness help/readme for
   the exact variant env), `--readtest`, `--pk-prepared`, `--pk-ab` (plain vs tuned interleaved), `--pk-profile*`
   (stage allocations), and the ladder with `SHARPCOREDB_LADDER_REPS=3` for context only (not like-for-like).
3. Save all archives under `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/` without overwriting the
   2026-12-30 set; note commit SHA (`git rev-parse HEAD`), machine/OS/.NET, quiet verdict, env vars and rep counts
   in a run note. Compute paired median ratios, min–max range and two-sided sign test p-values per metric (reuse or
   extend the existing pairing analysis from `CRUD_PARITY_PLAN.md`/research; if no script exists, compute and show
   the formula/workings in the run note).
4. Publish the baseline table + acceptance thresholds in `docs/performance/` (or the research report addendum) and
   `WORKLOG.md`: READ target ≥1.00x p<0.05 and ≤1,100 B/op (stretch ≤1,000); INSERT target ≥1.15x p<0.05; UPDATE/
   DELETE medians ≥1.00x with slow-rep range; engine B/row baselines (453 plain / 621 at-rest); `--readtest` gap
   2.12x; at-rest tax rule; note explicitly which numbers are provisional vs QUIET-confirmed.
5. Cross-link the new archive filenames in `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md` or a dated addendum; do
   not rewrite history or delete earlier archives.

**Acceptance criteria**:
- [ ] Quiet-gate verdict and commands/output recorded; if NOISY, all affected numbers clearly marked provisional and
      the reason listed.
- [ ] Archives saved (new files only) for the fair-PK default/batch, `--readtest`, `--pk-prepared`, `--pk-ab`,
      profiles and ladder; metadata/run note complete.
- [ ] Paired ratios/ranges/sign tests computed and written to the baseline note + `WORKLOG.md`; thresholds table
      matches `contracts/performance-acceptance.md`.
- [ ] No engine/test code changes; docs English; archive immutability respected.

**Out of scope / rails**: no engine tuning in this task; never drop slow reps or change SQLite pragmas/provider
mid-run; never trade durability/encryption; no `priority:p1`/`bug` label.

<!-- /GUIDE:T006 --><!-- GUIDE:T007 -->
## T007 — Cache PK catalogue index names in `Table.IndexUsage.cs` (504 → 0 B/op per read)

**Level / labels / priority / size / dependencies**: US2 (P1 within epic) · `performance`, `enhancement`, `priority:p2` · S · can run in parallel with T008; blocks T012

**Goal**: eliminate the per-read catalogue rebuild on the indexed PK point-read path: `RecordPrimaryKeySeek` must
allocate **0 B/op** on the warm path and perform no `IndexCatalog.DescribeWithKey` call per read, with correct
invalidation on every index/schema change. Expected impact: SQL cached point-read allocation −504 B/op (1,872 →
~1,368 before T008/T009), removing ~0.60 µs/read on the hot path.

**Context and evidence**: `src/SharpCoreDB/DataStructures/Table.IndexUsage.cs:68-85` `RecordPrimaryKeySeek` calls
`ResolveCatalogueIndexNames(includePrimaryKey: true)`; the PK branch ignores the cached map and calls
`PrimaryKeyIndexNames` (`:192`), which rebuilds catalogue names via `IndexCatalog.DescribeWithKey` on **every**
indexed PK point read. Measured 504 B/op and ~0.60 µs/read (1.68M ops/s). `InvalidateIndexUsageMap()` at `:95` is
the natural invalidation point. The reverted prototype confirmed 504 → 0 B/op and reduced
`TrySelectIndexedPointLookup` 1,446 → 942 B/op. Read the code before editing; line numbers drift.

**Files / where to look**:
- `src/SharpCoreDB/DataStructures/Table.IndexUsage.cs` (`RecordPrimaryKeySeek`, `InvalidateIndexUsageMap`,
  `ResolveCatalogueIndexNames`, `PrimaryKeyIndexNames`, any version/cache fields).
- `src/SharpCoreDB/DataStructures/IndexCatalog.cs` (`DescribeWithKey`, index name/definition representation).
- All DDL/index mutation call sites (`Table.Indexing.cs`, `Table.DDL.cs`/`SqlParser.DDL*.cs`, `Database*.cs` — grep
  for `InvalidateIndexUsageMap` and `IndexCatalog` mutation methods) to ensure invalidation.
- Tests: search existing `TableIndexUsage*`, `IndexUsage*`, `IndexCatalog*`, `PkPointReadTests`; add
  `TableIndexUsageCacheTests` (or extend existing class) under `tests/SharpCoreDB.Tests/Net11/`.

**Guide for the implementer**:
1. Read `Table.IndexUsage.cs` and trace every caller of `ResolveCatalogueIndexNames`/`PrimaryKeyIndexNames` to
   understand current caching (what map exists for non-PK; why PK bypasses it). Check concurrency: is the table
   accessed by multiple writers? Use the same locking/volatile discipline as the existing map.
2. Reproduce the red canary first (R2/R3): `TableIndexUsageCacheTests.RecordPrimaryKeySeek_WarmCache_AllocatesZeroBytes`
   and `CreateOrDropIndex_AfterWarmCache_InvalidatesCatalogueNames` using T005's probe/InternalsVisibleTo or the
   allocation API. Confirm it fails on baseline with ~504 B/op and stale-vs-cold mismatch scenarios.
3. Implement a cache of the PK catalogue names (e.g. a cached array/string list keyed by table schema/index
   version) populated once and reused on the PK branch of `ResolveCatalogueIndexNames`/`RecordPrimaryKeySeek`.
   Invalidate it wherever `InvalidateIndexUsageMap()` is called and at every DDL/index mutation (CREATE/DROP/ALTER
   INDEX, ALTER/DROP/RENAME TABLE, reopen, bulk rebuild). Avoid allocating a fresh closure/array per call; return a
   cached `ReadOnlySpan`/array or expose a read-only view to avoid leaking mutable internal lists. Keep
   `RecordPrimaryKeySeek` stats/behaviour identical (counts, last-used timestamps etc.).
4. Ensure `IndexCatalog.DescribeWithKey` is not called inside the warm `RecordPrimaryKeySeek` path (can assert via
   allocation or a test seam/counter if practical). Test edge cases: table with no indexes, composite PK,
   quoted/duplicate index names, DDL in same transaction/rollback, multi-writer handle.
5. Measure with T005 probe: `RecordPrimaryKeySeek` 0 B/op; `TrySelect…` 1,446 → ~942 B/op; parser/full query drop by
   ~504 B/op. Run targeted tests (`TableIndexUsage*`, `IndexUsage*`, `PkPointReadTests`, `IndexCatalog*`,
   `ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`), then T012's paired A/B (do not claim a READ ratio win
   from this cut alone; report combined US2 result). Update `WORKLOG.md` with the cut and archive paths.

**Acceptance criteria**:
- [ ] R2/R3 canaries red before / green after (names recorded in issue); `RecordPrimaryKeySeek` 0 B/op on warm path.
- [ ] `TableIndexUsageCacheTests` covers DDL invalidation (`CREATE INDEX`, `DROP INDEX`, `ALTER TABLE`,
      drop/rename table/index) and cold-vs-warm equality; `IndexCatalog.DescribeWithKey` not called per warm read.
- [ ] State checklist "PK catalogue-name cache" item answered in issue/commit; no stale names after DDL; stats
      unchanged; multi-writer/reopen behaviour unbroken.
- [ ] Targeted tests + regression canaries + full core suite green; build clean; coverage floor/ApiCompat/Sonar gate
      OK; WORKLOG updated; archive/verdict attached to T012 issue.
- [ ] No format/API change; no new lock regression on multi-writer path.

**Out of scope / rails**: do not change PK B-tree/on-disk key encoding (T011/T027 design-gated); do not alter SQL
results/metadata; no `System.Numerics.Vector<T>`; no `priority:p1`/`bug` label.

<!-- /GUIDE:T007 -->

<!-- GUIDE:T008 -->
## T008 — Cache the connection-scope requirement on `CachedQueryPlan`

**Level / labels / priority / size / dependencies**: US2 (P1 within epic) · `performance`, `enhancement`, `priority:p2` · S · can run in parallel with T007 (different files); T009 follows

**Goal**: remove the seven case-insensitive `Contains` scans executed on every SQL query (~0.22 µs/query) by
computing the connection-scope decision once per cached plan/SQL text, while preserving exact semantics for all
special functions and PostgreSQL/T-SQL profiles.

**Context and evidence**: `src/SharpCoreDB/Services/SqlParser.Core.cs:496` `ExecuteQueryPlan` calls
`SqlScalarExpression.UseConnection(this, plan.Sql)`; `src/SharpCoreDB/Services/SqlScalarExpression.cs:109`
`UseConnection` performs seven `Contains(..., StringComparison.OrdinalIgnoreCase)` checks (`CHANGES`,
`LAST_INSERT_ROWID`, `LASTVAL`, `VALUE FOR`, `NEXTVAL`, `CURRVAL`, `SETVAL`) per execution. Measured 0 B/op,
~0.22 µs per call. `CachedQueryPlan` (`src/SharpCoreDB/DataStructures/CachedQueryPlan.cs`) is the natural place to
store a computed flag; check whether a profile/enum distinguishes PostgreSQL/T-SQL/native execution already.

**Files / where to look**:
- `src/SharpCoreDB/Services/SqlScalarExpression.cs` (`UseConnection` and the special functions list).
- `src/SharpCoreDB/Services/SqlParser.Core.cs` (`ExecuteQueryPlan`, plan creation/cache key, `GetOrAddPlan`,
  profile handling).
- `src/SharpCoreDB/DataStructures/CachedQueryPlan.cs` (fields/construction/cache).
- Tests for scalar functions/sequences/T-SQL/Postgres: grep for `CHANGES`, `LAST_INSERT_ROWID`, `LASTVAL`,
  `VALUE FOR`, `NEXTVAL`, `CURRVAL`, `SETVAL`, `UseConnection`, `Tsql*`, `SqlScalarFunctionsTests`,
  `SqlParser` tests. Add `SqlParserConnectionScopeTests` (new or extend existing parser tests).

**Guide for the implementer**:
1. Read `UseConnection` and every caller (grep `UseConnection(`) to understand what "useConnection" actually controls
   (transaction/connection-scoped function evaluation, snapshot, profile). Confirm whether a plain
   `SELECT` contains `CHANGES`/`LASTVAL` only in literals/comments can still trigger the old Contains check
   (existing false positives): your cached flag must produce **exactly** the same result set as today's logic for
   every SQL string; do not silently "fix" a false-positive semantics unless a test proves no regression (keep
   conservative parity; you may preserve the substring check result once).
2. Add a flag (e.g. `RequiresConnectionScope`/`UsesConnectionScopedFunctions`) to `CachedQueryPlan`, computed once
   at plan creation from `SqlScalarExpression.UseConnection(...)` or the same seven checks (keep one source of
   truth; expose a helper overload taking precomputed flag). Ensure plan cache key distinguishes profiles so T-SQL/
   Postgres behavior is unchanged; check whether plans are cached per parser instance/SQL/profile and that dynamic
   SQL/DDL invalidations still work.
3. Update `ExecuteQueryPlan` (and any other hot caller) to pass the cached flag instead of rescanning; keep the
   public/internal `UseConnection` API compatible (or overload; ApiCompat must stay green). Avoid allocating a new
   plan/closure on cache hits.
4. Add `SqlParserConnectionScopeTests` covering: plain SELECT (flag false), each special function (flag true),
   case-insensitivity, function in WHERE/SELECT/ORDER BY, `VALUE FOR` in T-SQL/Postgres profile, literal containing
   the name, multiple statements/batches, cached repeated execution. Use a seam/counter or timing/allocation check
   to prove the scan is not repeated per execution if feasible; if not feasible, prove via source inspection +
   parity tests and report.
5. Run TSQL/Postgres parser suites + scalar function/sequence tests + regression canaries; verify no new
   allocations per execution; record in WORKLOG.

**Acceptance criteria**:
- [ ] R4 canary exists/red-before or parity+sentinel proof recorded; special-function behavior identical for native/
      Postgres/T-SQL profiles; `UseConnection` no longer scans 7 strings on each cached execution.
- [ ] `SqlParserConnectionScopeTests` covers plain vs special vs case/literal/profile/batch; TSQL tests and scalar
      function/sequence tests green.
- [ ] Plan cache state checklist item answered (keying, profile, invalidation, no cross-connection leak); public API
      compatible; no new lock/contention.
- [ ] Targeted + regression canaries + full core suite green; build clean; coverage/ApiCompat/Sonar OK; WORKLOG;
      evidence attached for T012.
- [ ] No benchmark gain claim from this cut alone; combined verdict belongs to T012.

**Out of scope / rails**: do not change SQL semantics, supported syntax, profile behavior or parser public API;
do not touch T-SQL parser files' semantics; no `System.Numerics.Vector<T>`; no `priority:p1`/`bug` label.

<!-- /GUIDE:T008 -->

<!-- GUIDE:T009 -->
## T009 — Remove LINQ closure/list/per-row temporal-scan waste from the simple SELECT wrapper

**Level / labels / priority / size / dependencies**: US2 (P1 within epic) · `performance`, `enhancement`, `priority:p2` · S · depends on T008 (same `SqlParser.Core.cs` file); depends on T007 for allocation target

**Goal**: remove the remaining per-read LINQ closures, spare list allocation and per-row temporal LINQ scan in
`TryExecuteSimpleSelect` / `NormalizeTemporalRows`, cutting cached SQL point-read allocation from ~1,368 B/op to the
target **≤ 1,100 B/op** (stretch ≤ 1,000 B/op; prototype measured 1,240 B/op with all three cuts) while keeping
exact parser parity on every edge case. R1 allocation canary is tightened to the target here.

**Context and evidence**: `src/SharpCoreDB/Services/SqlParser.Core.cs:555` `TryExecuteSimpleSelect` uses
`table.Columns.Any(col => ...)` LINQ closures at `:587` and `:618` (column existence/type checks), creates a spare
`results = []`, and `NormalizeTemporalRows` at `:456` runs
`row.Values.Any(value => value is DateTime or DateTimeOffset)` per row. Reverted prototype: parser 1,734 → 1,230 B/op
(incl. T007 cache), full SQL 1,872 → 1,368 after T007/T008, **1,240 B/op** after these changes; parser 1,102 after
all three. The remaining gap to Direct (854 B/op `FindByPrimaryKey`) is simple-select validation/spare wrapper work
(T010) — do not expand scope here unless T012 says it is required.

**Files / where to look**:
- `src/SharpCoreDB/Services/SqlParser.Core.cs` (`TryExecuteSimpleSelect`, `NormalizeTemporalRows`, `ExecuteQueryPlan`,
  column resolution helpers, `ColumnExists`/type checks).
- `src/SharpCoreDB/DataStructures/CachedQueryPlan.cs` (if the validation helper needs plan fields — coordinate with
  T008; avoid duplicate fields).
- Existing parser/parity tests: `SqlProjectionTests`, `SqlScalarFunctionsTests`, `PkPointReadTests`,
  `Tsql*`, `SqlParser*`; allocation tests from T005 (`ReadPathAllocationTests`).

**Guide for the implementer**:
1. Read `TryExecuteSimpleSelect` line by line and identify each allocation: LINQ closure captures, spare `results`
   list, per-row `row.Values.Any` enumeration, string formatting, dictionary/collection creation. Replace LINQ
   `Columns.Any(...)` with manual `for`/`foreach` loops that keep identical semantics (case sensitivity/quoting,
   hidden columns, collation, column ordinal/order); replace per-row `row.Values.Any` temporal scan with a manual
   `foreach`/indexed loop that short-circuits identically; remove the spare list only if no caller relies on its
   non-null identity/empty behavior (check all callers/return paths).
2. Keep the general parser fallback for anything the simple path cannot prove (e.g. ORDER BY/LIMIT/OFFSET,
   computed expressions, hidden/rowid aliases, non-binary collations, temporal columns if required); do not add new
   shortcuts that could alter results. Preserve exception surfaces for missing/invalid/unbound parameters (R14).
3. Write/extend parity tests before changing: R5 cases (quoted/doubled-quote identifiers, `rowid`/`oid`/`_rowid_`,
   hidden storage columns, DateTime/DateTimeOffset values, non-binary collation, ORDER BY/LIMIT/OFFSET) comparing the
   simple path result to the general parser/SQLite reference; ensure tests fail if a shortcut drops type/order.
   Tighten `ReadPathAllocationTests` R1 ceiling to ≤1,100 B/op (stretch ≤1,000) after measuring.
4. Measure with T005 probe: full SQL `ExecuteQuery` before/after, parser-only, `TrySelectIndexedPointLookup`
   (should drop further with T007), `GetOrAddPlan` unchanged; run `--readtest` and T012's paired A/B for the
   end-to-end READ ratio. Check GC/tiering by repeating (allocation deterministic; ops/s noisy).
5. Run targeted parser/TSQL/projection/scalar tests + regression canaries + full core suite; record numbers and
   archive paths in WORKLOG/issue. If allocation target cannot be reached without semantic risk, stop, record
   measured value and hand the remaining gap to T010 rather than forcing a risky shortcut.

**Acceptance criteria**:
- [ ] R1/R5/R14 parity tests green; all listed edge cases match general parser/SQLite; TSQL/Postgres parser suites
      green.
- [ ] Cached SQL point-read allocation ≤1,100 B/op (stretch ≤1,000; record actual in issue); `TrySelect…` below
      baseline; no unintended new allocations in simple path.
- [ ] `ReadPathAllocationTests` canary red before / green after recorded with T005 probe output.
- [ ] Targeted + regression canaries + full core suite green; build clean; coverage/ApiCompat/Sonar OK; WORKLOG
      updated; T012 verdict evidence attached.
- [ ] General parser fallback and public API unchanged; no SQL feature/syntax reduced.

**Out of scope / rails**: no validated-plan cache (T010) or B-tree key encoding change (T011); do not alter
`CachedQueryPlan` capacity; no SQL semantic changes; no `System.Numerics.Vector<T>`; no `priority:p1`/`bug` label.

<!-- /GUIDE:T009 --><!-- GUIDE:T010 -->
## T010 — Cache validated simple-plan state per table schema (conditional on T012 measurement)

**Level / labels / priority / size / dependencies**: US2 (P1 within epic) · `performance`, `enhancement`, `priority:p2` · M · starts only if T012 shows READ still <1.00x or allocation >1,000–1,100 B/op after T007–T009

**Goal**: remove the remaining ~0.5–0.8 µs / few-hundred-B/call simple-select validation overhead by caching the
validated simple-plan state (resolved column list/ordinals/types, temporal flag, fast-path eligibility) keyed by
table schema version, with strict invalidation on every schema/plan-cache change. Only proceed if the T012
measurement says it is needed; otherwise close the issue as measured-not-needed with the T012 archive.

**Context and evidence**: after T007–T009 prototype, cached SQL query was 1,240 B/op (parser 1,102) vs Direct
`FindByPrimaryKey` 854 B/op; the remaining gap is simple-select validation/spare wrapper allocation and parser
validation. `CachedQueryPlan` already caches plan shape; extending it to cache validation decisions is natural, but
schema changes (ALTER/DROP/RENAME/table rebuild/reopen) must invalidate. `GetOrAddPlan` itself allocates 24–96 B/op
and should not be replaced wholesale in this task.

**Files / where to look**:
- `src/SharpCoreDB/Services/SqlParser.Core.cs` (`TryExecuteSimpleSelect`, `ExecuteQueryPlan`,
  `GetOrAddPlan`/plan cache key).
- `src/SharpCoreDB/DataStructures/CachedQueryPlan.cs` (plan fields, cache lifetime/eviction).
- `src/SharpCoreDB/DataStructures/Table.cs` / `Table.DDL.cs` / schema/version metadata (whatever version/timestamp
  exists; otherwise identify the correct invalidation hooks).
- Tests: SQL parser tests, `PkPointReadTests`, `SqlProjectionTests`, TSQL/Postgres tests; add schema-change
  invalidation tests.

**Guide for the implementer**:
1. First do T012/verify measurement. If READ is already ≥1.00x p<0.05 and allocation within target, close this issue
   with the archive/measurement comment (do not implement speculative caching).
2. Design the cached state: a small immutable struct in `CachedQueryPlan` (e.g. resolved column ordinals/names,
   simple-path eligibility, temporal flag, schema/table version) computed on first successful validation. Determine
   the exact schema version source (table `SchemaVersion`/modified timestamp or equivalent; grep existing DDL
   invalidation mechanisms). Cache key must include SQL/profile/connection/table identity; plans must not leak
   across databases or connections.
3. Invalidate on: ALTER TABLE (add/drop/rename/change type/default), DROP/RENAME TABLE, CREATE/DROP INDEX if it
   affects fast-path eligibility, reopen/schema refresh, plan-cache clear/eviction, table rebuild/compaction that
   changes schema identity. Add tests: warm plan → ALTER/DROP/RENAME → next execution falls back/revalidates and
   returns the correct new result or error (matching general parser/SQLite); parameter type/binding changes still
   validate.
4. Keep exact parity/error surfaces (missing column, ambiguous column, wrong parameter count, unbound positional
   args, quoted/case-sensitive identifiers, hidden/rowid columns, collations). Benchmark allocation/ops/s with T005
   probe + T012 paired A/B; report incremental gain over T009 and any risk.
5. Run targeted + regression canaries + full core suite; update WORKLOG/issue. If caching complicates invalidation
   without meaningful gain, abandon with evidence (measured-not-needed) rather than adding risk.

**Acceptance criteria**:
- [ ] Prerequisite T012 measurement reviewed; if not needed, close with archive evidence (no code).
- [ ] If implemented: validation state cached in `CachedQueryPlan` (or equivalent), schema/plan invalidation tests
      cover ALTER/DROP/RENAME/reopen/different DB/connection; parity/error tests green; TSQL/Postgres tests green.
- [ ] Allocation/ops/s before/after measured with T005 probe + T012 paired archive; no API/format change.
- [ ] State checklist "Plan caches" answered; targeted + regression canaries + full core suite green; build clean;
      coverage/ApiCompat/Sonar OK; WORKLOG updated.

**Out of scope / rails**: no new global cache without bounded eviction/invalidations; no on-disk/API change; no
changes to WHERE/scans (T023) or B-tree key encoding (T011); no `priority:p1`/`bug` label.

<!-- /GUIDE:T010 -->

<!-- GUIDE:T011 -->
## T011 — Design and A/B the optional numeric PK B-tree span lookup

**Level / labels / priority / size / dependencies**: US2 (P1 within epic) · `performance`, `investigation`, `priority:p3` · M (design + conditional implementation) · starts only after T012 shows READ target missed; **no on-disk format change**

**Goal**: evaluate whether the PK B-tree point lookup can compare typed numeric keys via spans instead of calling
`value.ToString()`/serialized string comparisons per lookup, and if a low-risk win exists, implement it without
changing the on-disk key format, collation semantics or fixed-width layout. Design first; code only if T012
measurement requires it and the design is safe.

**Context and evidence**: `Table.CRUD.cs` `FindByPrimaryKey` / `TrySelectIndexedPointLookup` and `BTree.cs` compare
serialized keys; point reads may format/convert the PK per lookup. The research lists this as an optional next lever
after the allocation cuts; `--readtest` SQL-Direct gap and T012 results decide if it is worth the risk. On-disk key
encoding/format is out of bounds without an owner decision (T027 is the structural design note).

**Files / where to look**:
- `src/SharpCoreDB/DataStructures/BTree.cs` (key comparison/search methods, key type/conversion).
- `src/SharpCoreDB/DataStructures/Table.CRUD.cs` (`FindByPrimaryKey`, `TrySelectIndexedPointLookup`,
  `UpdateByPrimaryKey`, PK lookup conversion/serialization).
- `src/SharpCoreDB/DataStructures/Table.Indexing.cs` / PK metadata (key type, collation, ordering).
- Tests: `PkPointReadTests`, B-tree/index tests, collation tests, `FormatCompatPolicyTests`,
  `ReopenRoundTripMatrixTests`.

**Guide for the implementer**:
1. Read the PK lookup path and confirm (via T005 probe or a quick micro-probe) how much cost is key conversion vs
   B-tree comparison/IO/allocation. Do not assume; measure first and record numbers. If conversion cost is
   negligible or T012 READ already meets target, close as measured-not-needed with T011 design note only.
2. Write a short design (in the issue and/or a `docs/performance/` note or `research.md` amendment): typed key
   comparison/span search approach, numeric/string/DateTime/GUID/decimal/byte[] PK semantics, collation/order,
   encoding/format compatibility (must stay identical bytes), multi-column/composite PK handling, overflow/edge
   values (`long.MinValue`, decimals, negative/large integers, NaN for float), fallback for unsupported types.
3. If approved by measurement and design review, implement the smallest span/typed search path that preserves the
   exact on-disk key bytes and ordering. Add exhaustive parity tests against the current serialized comparison for
   boundary values, signed/unsigned, decimal scale, DateTime kinds, GUID, strings with collation; `ReopenRoundTrip`
   + `FormatCompatPolicyTests` + `PkPointReadTests` green.
4. Measure with T012 paired A/B and T005 allocation probe; report incremental gain/risk. If no meaningful gain or
   parity risk remains, revert/close with evidence.

**Acceptance criteria**:
- [ ] Cost decomposition measured and recorded; design note covers semantics/format/collation/edge cases.
- [ ] If implemented: byte-identical format/reopen compatibility, exhaustive boundary/collation parity tests,
      T005 allocation and T012 paired result recorded; all regression canaries + full core suite green; build
      clean; coverage/ApiCompat/Sonar OK; WORKLOG updated.
- [ ] If not needed/unsafe: issue closed with measurement/design evidence, no code merged.

**Out of scope / rails**: no on-disk key format change, no B-tree page layout change, no SQL equality/collation
semantic change, no integer-rowid redesign (T027 design only); no `priority:p1`/`bug` label.

<!-- /GUIDE:T011 -->

<!-- GUIDE:T012 -->
## T012 — Run the READ paired A/B verification and publish the verdict

**Level / labels / priority / size / dependencies**: US2 (P1 within epic) · `performance`, `investigation`, `priority:p2` · S · depends on T006, T007, T008, T009; T010/T011 conditional

**Goal**: prove or honestly reject the US2 READ claims with 16–24 pooled interleaved paired reps on a quiet box:
cached SQL point-read allocation ≤1,100 B/op (stretch ≤1,000), READ paired median ratio vs same-run SQLite ≥1.00x
with sign test p<0.05, and a material reduction of the `--readtest` SQL/Direct gap from 2.12x. Archive and publish
the verdict including any noise/provisional caveats.

**Context and evidence**: baseline READ paired ratio on `--pk-default` was 0.90x (range 0.44–1.14) on a NOISY box;
tuned plaintext READ 0.77x, at-rest 0.81x; `--readtest` SQL 374,263 vs Direct 794,963 ops/s; prototype allocation
1,872 → 1,240 B/op. Acceptance contract R1–R6 and per-phase exit gate P1 define the target.

**Files / where to look**:
- `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`,
  `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`, `docs/performance/WORKLOG.md`.
- `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/Program.cs` and `.exe` in Release net11.0.
- `tests/SharpCoreDB.Tests/Net11/ReadPathAllocationTests.cs` (from T005).
- `specs/019-sqlite-performance-parity/contracts/performance-acceptance.md` §4 P1 row.

**Guide for the implementer**:
1. Ensure T007–T009 (and T010/T011 if implemented) are merged in one build; record commit SHA. Build Release net11.0.
2. Run quiet gate (`scripts/quiet-machine.ps1 -BenchTempDir D:\scdb-bench-tmp`); record verdict. Run `--pk-default`
   with interleaved paired arms, pooling ≥16 (target 24) reps (use `SHARPCOREDB_BENCH_REPS` appropriately; verify
   harness pairing behaviour and archive per-rep values), plus `--pk` tuned plain/at-rest and `--readtest`. If box
   stays NOISY, repeat to quantify drift and mark provisional; do not drop slow reps.
3. Save new archive JSONs (never overwrite), compute paired median ratio, min–max range, sign test p-value, and
   allocation before/after (T005 probe + xunit canary run via MTP exe with `Category=Allocation` included).
4. Update the baseline/verdict table in `docs/performance/` (research addendum or dedicated results doc), benchmark
   report if claims changed, and append `WORKLOG.md` with archive names + commands. Include both plaintext and
   at-rest sides; state whether T010/T011 are needed or closed as measured-not-needed.
5. Verify R1–R6 + existing point-read/parser/TSQL/projection/collation tests + all regression canaries + full core
   suite; coverage floor (note allocation tests excluded from coverage job), build clean, ApiCompat, Sonar gate OK.
   Comment on child issues and tick the epic checklist.

**Acceptance criteria**:
- [ ] Quiet verdict + archive JSONs (pooled 16–24 paired reps) saved; paired median/range/sign test computed for
      READ (and allocation before/after); encrypted/at-rest and plaintext reported side by side.
- [ ] R1–R6/state checklist evidence recorded; allocation ≤1,100 B/op (stretch ≤1,000) and READ ≥1.00x p<0.05, or
      written provisional/undecided verdict with full evidence and next lever (T010/T011) named.
- [ ] `--readtest` SQL/Direct gap reported vs 2.12x baseline; targeted + regression canaries + full core suite
      green; coverage/ApiCompat/Sonar OK; WORKLOG/benchmark docs updated; issue/epic links updated.
- [ ] No claim from a single 3-rep median or from a cross-run absolute comparison.

**Out of scope / rails**: no new engine cuts in this task; no deleting old archives; no dropping slow reps; no
`priority:p1`/`bug` label.

<!-- /GUIDE:T012 -->

<!-- GUIDE:T013 -->
## T013 — Audit and remove the redundant auto hash index on PK columns (if invariants hold)

**Level / labels / priority / size / dependencies**: US3 (P2 within epic) · `performance`, `enhancement`, `priority:p2` · M · head of INSERT phase; A/B before commit; blocks T017

**Goal**: establish whether the automatic hash index created on PK column(s) is redundant with the authoritative PK
B-tree, and if so remove it from the INSERT path so a PK table with secondary index `name` no longer maintains hash
indexes for both `id` and `name` plus the PK B-tree. Expected share: `hash-index` is ~8.3% of profiled INSERT stage
time (23.6 ms / 16.1 MB per 100k rows); target INSERT paired ratio ≥1.15x comes from this + T014/T015, with all
lookup/constraint invariants green. **Abandon/close with evidence if removing it breaks any invariant or shows no
gain.**

**Context and evidence**: research probe confirmed a PK table maintains two hash indexes (`id`, `name`) plus the
PK B-tree; the PK hash index may be redundant. `UpdateHashIndexes` in `Table.CRUD.cs:1189` and auto-index setup in
`Table.Indexing.cs`/`Table.cs` are the places to inspect. Unique/PK enforcement must not depend on the auto hash
index. Existing tests include `HashIndexAutoCreationGateTests` and `HashIndex*` (find exact paths via grep).

**Files / where to look**:
- `src/SharpCoreDB/DataStructures/Table.Indexing.cs`, `Table.cs`, `Table.CRUD.cs` (`UpdateHashIndexes`, insert
  paths, index registration/auto-creation, `FindByIndex`/`FindByPrimaryKey`, unique checks).
- `src/SharpCoreDB/DataStructures/HashIndex.cs` (how index entries are maintained/looked up); `BTree.cs`/PK index
  authority.
- `src/SharpCoreDB/Services/IndexCatalog.cs` / `IndexUsage` stats (what "auto hash index" is visible to users,
  schema/reopen expectations, DDL `DROP INDEX`).
- Tests: `HashIndexAutoCreationGateTests`, `HashIndex*`, `PkPointReadTests`, `IndexUsage*`, constraint tests,
  `ReopenRoundTripMatrixTests`, `SingleFileDirectoryParityTests`.

**Guide for the implementer**:
1. Trace how auto hash indexes are created for PK vs secondary indexed columns, and every reader/writer of those
   indexes (`FindByIndex`, unique enforcement, index stats, drop index, schema persistence, snapshot/reopen,
   multi-writer/MVCC). Confirm which PK lookups actually use the PK B-tree vs hash index. If any path relies on the
   PK hash index, decide whether to route it to the B-tree (tested) or keep the index.
2. Build a feature-flagged A/B first (or a quick local toggle) to measure INSERT + memory/allocations with and
   without the auto PK hash index, on the T006 baseline build. Record stage-profile difference (`--pk-profile`,
   B/row). If no meaningful gain or any correctness doubt, stop and close the issue with the A/B evidence (document
   decision in WORKLOG), keeping current behaviour.
3. Implement the minimal change: skip auto hash-index creation/registration for PK columns when the PK B-tree is
   authoritative (do not remove user-created explicit indexes or secondary index hashes); ensure schema/reopen/drop
   index/DDL semantics and IndexUsage stats remain coherent and documented. Update any tests that asserted the old
   auto-index presence only if that assertion is not a compatibility/user contract (state why in the issue); add
   tests proving PK uniqueness, lookup, update/delete maintenance, DROP INDEX, reopen and stats.
4. Edge cases: composite PK, table with no secondary indexes, explicit `CREATE INDEX` on PK column (must still be
   honoured as explicit index), `DROP INDEX`, transaction rollback, multi-writer, snapshot/reopen, `FindByIndex`
   with PK column predicate vs `FindByPrimaryKey`, index usage reporting. Add R7 parity tests.
5. Run targeted + regression canaries + full core suite; measure with T005/T006 harness + T017 paired A/B; update
   WORKLOG/issue. Do not change on-disk format (if schema persistence stores auto indexes, verify reopen compatibility
   with existing databases; no format version bump without owner). Commit only if all invariants + measurable gain.

**Acceptance criteria**:
- [ ] A/B evidence for with/without auto PK hash index (INSERT ops/s, stage profile, B/row, memory) recorded in
      issue; decision recorded in WORKLOG.
- [ ] If kept out: PK unique/lookup/update/delete/DROP INDEX/explicit-index/reopen/multi-writer tests green; R7
      canary added/extended; no user-visible schema/format break; no duplicate lookup route lost.
- [ ] If abandoned: issue closed with A/B evidence; no code change; no invariant weakened.
- [ ] Targeted + regression canaries + full core suite green; build clean; coverage/ApiCompat/Sonar OK; WORKLOG
      updated; T017 evidence attached.

**Out of scope / rails**: do not remove explicit/secondary indexes, do not weaken unique/PK enforcement, no on-disk
format break, no fixed-width default flip, no `priority:p1`/`bug` label.

<!-- /GUIDE:T013 -->

<!-- GUIDE:T014 -->
## T014 — Optimise hash-index batch growth and key-slice reuse in `HashIndex` / `UpdateHashIndexes`

**Level / labels / priority / size / dependencies**: US3 (P2 within epic) · `performance`, `enhancement`, `priority:p2` · M · can run after T013 design or in parallel if `Table.CRUD.cs` edits are serialised; blocks T017

**Goal**: reduce hash-index INSERT overhead measured at 8.3% of stage time and 16.1 MB/100k rows: `HashIndex._index`
is an unbounded plain `Dictionary<object,long>` and `UpdateHashIndexes` allocates one key slice array per index per
batch. Improve growth/pre-sizing and reuse key-slice buffers across indexes in a batch without changing index
semantics or public API.

**Context and evidence**: `src/SharpCoreDB/DataStructures/HashIndex.cs:25` `_index`; `AddLocked:235`,
`AddBatchKeys:546`; `Table.CRUD.cs:1189` `UpdateHashIndexes` allocates a slice array per index per batch (and may
allocate key strings/objects). Research `--pk-profile` shows `index-maint` 44.4 ms (15.7%) / 20.8 MB, `hash-index`
23.6 ms (8.3%) / 16.1 MB per 100k rows. T013 may remove the PK hash index; coordinate so gains are counted once.

**Files / where to look**:
- `src/SharpCoreDB/DataStructures/HashIndex.cs` (`_index`, `AddLocked`, `AddBatchKeys`, growth/capacity, lookup/
  remove/clear/rebuild).
- `src/SharpCoreDB/DataStructures/Table.CRUD.cs` (`UpdateHashIndexes`, insert batch loop, slice/key creation).
- Tests: `HashIndex*`, `HashIndexAutoCreationGateTests`, constraint/unique tests, reopen/snapshot tests.

**Guide for the implementer**:
1. Read `HashIndex.cs` and `UpdateHashIndexes`; measure current allocations/time with `--pk-profile` and T005-style
   probe for a 10k/100k batch. Determine growth behaviour (default Dictionary resizing) and key-slice allocation
   count; identify if keys are strings/objects/slices where one reusable buffer per batch is safe (careful: dictionary
   keys cannot be mutated after insert; ensure any reused array is copied/keyed safely or the index stores its own
   copy only when required).
2. Consider: pre-sizing the dictionary when batch size/count is known (capacity hint based on existing count +
   batch size, avoiding huge over-allocation), cutting redundant per-key temporary arrays/strings, reusing one
   key-slice array per batch when keys are copied into owned storage, avoiding repeated count/lookup allocations
   in `UpdateHashIndexes`. Keep memory bounded and growth policy sane for incremental single inserts too.
3. Preserve `HashIndex` invariants: dictionary count/keys/values, duplicate key handling/unique violation semantics,
   remove/update on delete/update paths, clear/rebuild on rollback/DDL/compaction/reopen, multi-writer locking.
   Add regression tests for capacity/growth, count, duplicate keys, remove, rollback, snapshot/reopen, large batch.
4. Measure before/after: `--pk-profile` (hash-index ns/B), INSERT paired A/B (with T013+T015 combined contributes
   to T017 verdict), engine B/row. If no measurable gain or risk outweighs, revert/close with evidence.
5. Run targeted + regression canaries + full core suite; update WORKLOG/issue.

**Acceptance criteria**:
- [ ] Baseline vs after profile numbers (hash-index time/allocation, B/row) recorded; growth/capacity bounded and
      tested.
- [ ] `HashIndex` unit tests cover capacity growth, duplicate/unique, remove/update, clear/rebuild, batch
      `AddBatchKeys`; no mutation-after-key bug; no semantics/API change.
- [ ] Targeted + regression canaries + full core suite green; build clean; coverage/ApiCompat/Sonar OK; WORKLOG
      updated; T017 evidence attached.
- [ ] No format/API change; no new leak/retention of large buffers beyond safe batch lifetime.

**Out of scope / rails**: do not change on-disk format, unique/PK semantics, or remove secondary indexes; no
unsafe mutable dictionary keys; no `priority:p1`/`bug` label.

<!-- /GUIDE:T014 -->

<!-- GUIDE:T015 -->
## T015 — Precompute the batch INSERT validation plan and cut per-row validation overhead

**Level / labels / priority / size / dependencies**: US3 (P2 within epic) · `performance`, `enhancement`, `priority:p2` · M · coordinate with T013/T014 edits in `Table.CRUD.cs`; blocks T017

**Goal**: reduce validation cost (33.6% of profiled INSERT pass outer; `validate-only` 12.4% / 35.0 ms per 100k rows)
by computing schema/validation metadata once per batch/table shape where safe, avoiding repeated per-row/per-column
dictionary lookups and redundant checks for simple tables, while preserving exact constraint errors/types/messages
for NOT NULL, type, CHECK, UNIQUE/PK, defaults and computed/generated columns. No change to accepted/rejected rows.

**Context and evidence**: `--pk-profile` plaintext fixed-width ARM, 100k rows, 10 batches, 529K ops/s profiled:
`validate` outer 95.2 ms (33.6%, 13.7 MB) = `validate-only` 35.0 ms (12.4%, 0 MB) + `encode` 57.3 ms (20.2%,
13.7 MB). `Table.CRUD.cs` insert batch path (`InsertBatchCriticalSection` around `:948/1038`) and
`Table.Serialization.cs` encode path. Validation must remain exact; do not skip constraints.

**Files / where to look**:
- `src/SharpCoreDB/DataStructures/Table.CRUD.cs` (`InsertBatchCriticalSection`, batch validation/insert loops,
  column lookup/dictionary usage, PK key creation).
- `src/SharpCoreDB/DataStructures/Table.Serialization.cs` (encode/row layout helpers).
- Schema/column metadata (`Table.cs`/`TableSchema*`), defaults/generated columns handling.
- Tests: constraint/type/NULL/default/generated-column tests (grep `Constraint`, `NotNull`, `Check`, `Default`,
  `Generated`, `BatchInsert`), `HashIndexAutoCreationGateTests`, reopen tests.

**Guide for the implementer**:
1. Profile/mark the validation path; identify per-row `TryGetValue`/reflection/type checks/null checks/dictionary
   lookups/schema lookups that are invariant across the batch. Measure how much `validate-only` is schema lookup vs
   actual value checks; do not optimize blindly.
2. Design a per-batch validation plan (e.g. pre-resolved column ordinals/types/nullable/default/generated flags, a
   fast path for tables with no computed/generated columns and simple known types, with exact fallback to the
   general validation path on any unusual column/type/constraint/dictionary/DDL). Build it once per batch/table
   (careful with schema changes/transactions/parallel writers; validate under the existing lock).
3. Keep exact error semantics: same exception types, messages, parameter/column names, row indexes for NOT NULL,
   type mismatch, CHECK, UNIQUE/PK, value out of range, wrong column count, missing required columns, defaults and
   generated columns. Add parity tests comparing fast vs general path errors for each constraint and for
   weird types/columns.
4. Measure with `--pk-profile` (validate/validate-only/encode ms + B) and INSERT paired A/B; report B/row before/
   after. Skip any change that does not show measurable gain or risks error parity.
5. Run targeted constraint tests + regression canaries + full core suite; update WORKLOG/issue.

**Acceptance criteria**:
- [ ] Baseline vs after `validate`/`validate-only`/`encode` profile + engine B/row recorded; validation plan is
      computed once per batch/table shape under correct locking and falls back safely.
- [ ] Constraint/error parity tests (NOT NULL, type, CHECK, UNIQUE/PK, default, generated, wrong count) green;
      fast-path tests prove the plan is used where intended (counter/probe or allocation evidence).
- [ ] Targeted + regression canaries + full core suite green; build clean; coverage/ApiCompat/Sonar OK; WORKLOG
      updated; T017 evidence attached.
- [ ] No semantics/format/API change; no constraint skipped.

**Out of scope / rails**: no leniency in validation to win speed, no on-disk format change, no public API break;
encoding buffer redesign beyond safe reuse is T016 design; no `priority:p1`/`bug` label.

<!-- /GUIDE:T015 -->

<!-- GUIDE:T016 -->
## T016 — Design only: batch engine insert with span/slice rows (owner-gated, no implementation)

**Level / labels / priority / size / dependencies**: US3 (P2 within epic) · `performance`, `investigation`, `priority:p3` · L · design-only; independent of T017; **no implementation without owner approval**

**Goal**: produce a design note for a batch engine insert API/scratch path that avoids per-row `byte[]` allocations
(~137 B/row measured; 13.7 MB per 100k rows encode) using `ReadOnlySpan<byte>`/pooled buffers/slices, including
storage copy-policy, API surface, compatibility and expected gain. This task delivers a document/issue comment only;
no production code.

**Context and evidence**: harness diagnostics 453 B/row plaintext / 621 B/row at-rest; `encode` 57.3 ms (20.2%,
13.7 MB per 100k rows); per-row `byte[]` is the largest remaining INSERT allocation. Storage currently may retain
row arrays, so a pooled scratch buffer requires explicit copy semantics; the existing `ExecuteBatchPrepared`/SQL-free
batch arms and any internal batch APIs are starting points. Structural/reusable design may overlap T019/T027/T028.

**Files / where to look (read-only)**:
- `src/SharpCoreDB/DataStructures/Table.Serialization.cs` (row encode/format/layout, byte[] creation).
- `src/SharpCoreDB/DataStructures/Table.CRUD.cs` (`InsertBatchCriticalSection`, `ExecuteBatchPrepared`, storage write
  calls), storage engines (`Storage/` / AppendOnly buffered writes, copy/reference semantics).
- Public API surface: `DatabaseExtensions`, `IDatabase`, `Database`; check `ApiCompat` constraints (`PublicAPI.*`
  or package validation config) before proposing API.
- Benchmark harness `Program.cs` (`--pk-default-batch`, `--pk-prepared`) for measurement expectations.

**Guide for the implementer**:
1. Read encode/storage paths and confirm the per-row allocation chain and whether storage copies or retains arrays.
2. Write a design note (attach to issue; optionally add a dated section in `docs/performance/`; do not change
   `spec.md` scope): goals/non-goals, proposed internal/public API shape (span batch insert, pooled buffers,
   ownership/rent/return rules, exception safety), storage copy policy (copy on enqueue vs reader-owned), memory/
   security considerations (clear plaintext buffers, no secret leakage across pooled arrays), encoding layout fit,
   concurrency/locking, compatibility with existing APIs/ADO.NET/batch paths, expected gain from measured B/row, risks
   and rollback, open questions for owner.
3. Estimate acceptance metrics/canaries to be used if implemented later (B/row target, allocation count, parity,
   reopen matrix) and flag any on-disk format implication (none expected; state explicitly).
4. Present the note in the issue with a clear "owner decision required" line; do not create implementation PRs.

**Acceptance criteria**:
- [ ] Design note attached to the issue/repo: API shape, ownership/copy policy, security buffer clearing, expected
      gain, risks, compatibility, open questions and explicit owner go/no-go.
- [ ] No `src/`/`tests/` code changed; no new packages; links to evidence/line anchors included.
- [ ] The note does not promise format/API break; any required owner decision is clearly listed.

**Out of scope / rails**: no implementation, no format/API change without owner approval, no weakening encryption/
durability; no `priority:p1`/`bug` label.

<!-- /GUIDE:T016 -->

<!-- GUIDE:T017 -->
## T017 — Run the INSERT paired A/B verification and publish the verdict

**Level / labels / priority / size / dependencies**: US3 (P2 within epic) · `performance`, `investigation`, `priority:p2` · S · depends on T006, T013, T014, T015 (T016 design only, non-blocking)

**Goal**: verify whether INSERT on the fair-PK product-default arm moved from parity (1.07x, range 0.96–1.19) to a
clean **≥1.15x** paired median ratio vs same-run SQLite with sign test p<0.05 over 16–24 pooled interleaved reps on
a quiet box, and confirm engine B/row dropped from 453 plain / 621 at-rest, without constraint/format regressions.

**Context and evidence**: 2026-12-30 baseline `--pk-default` INSERT ratio 1.07x (range 0.96–1.19); `--pk-default-batch`
batch/SQLite INSERT 0.98x; `--pk-profile` shows index-maint 15.7% (`hash-index` 8.3%) and validate 33.6%; T013/T014/
T015 target those costs. Acceptance contract R7/R8 and P2 exit gate define success.

**Files / where to look**:
- `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/` (new archives).
- `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`,
  `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`, `docs/performance/WORKLOG.md`, `specs/019-.../contracts/performance-acceptance.md`.
- Harness modes `--pk-default`, `--pk-default-batch`, `--pk-profile`, `--readtest` if relevant.

**Guide for the implementer**:
1. Confirm T013–T015 implemented/rejected decisions are recorded; build Release net11.0 at a single commit SHA.
2. Run quiet gate; record verdict. Run `--pk-default` pooled ≥16 (target 24) interleaved paired reps, plus
   `--pk-default-batch` (8–16 reps) and `--pk-profile` (100k) for engine B/row/stage profile. If NOISY, repeat and
   mark provisional; never drop slow reps.
3. Save new archives; compute paired median ratio, min–max, sign test p-value for INSERT (report all four CRUD
   cells too, since T013–T015 touch index maintenance that may affect UPDATE/DELETE; note changes). Compare B/row
   and stage profile before/after.
4. Publish verdict in `WORKLOG.md` + research/benchmark addendum; state whether ≥1.15x p<0.05 was achieved or what
   remains (T016 design is not implementation). Run R7/R8 + constraint/HashIndex/reopen tests + regression canaries +
   full core suite; coverage floor, build clean, ApiCompat, Sonar gate OK; comment issues/update epic.

**Acceptance criteria**:
- [ ] Quiet verdict + archives (new files) saved; INSERT paired median/range/sign test and B/row before/after
      recorded; all CRUD cells checked for side effects.
- [ ] ≥1.15x p<0.05 and B/row reduction, or written provisional/undecided verdict with evidence and next lever.
- [ ] R7/R8/state checklist evidence; targeted + regression canaries + full core suite green; build clean; coverage/
      ApiCompat/Sonar OK; WORKLOG/benchmark docs updated; issue/epic links updated.
- [ ] No unflattering result omitted; no single-rep/cross-run absolute claim.

**Out of scope / rails**: no new engine cuts here; no deleting old archives; no durability/encryption/format change;
no `priority:p1`/`bug` label.

<!-- /GUIDE:T017 -->

<!-- GUIDE:T018 -->
## T018 — Measure the interleaved at-rest tax and attribute the second `db.Flush()`

**Level / labels / priority / size / dependencies**: US4 (P2 within epic) · `performance`, `investigation`, `priority:p2` · S · no engine change; gates T019/T020; blocks T021

**Goal**: settle the real at-rest/encryption UPDATE/DELETE cost with an interleaved `plain` vs `tuned` A/B on a
quiet box and attribute the second `db.Flush()` inside the timed window (real FullSync fsync vs redundant barrier).
Publish paired numbers and notes so T019/T020 are justified by measurement, not a 3-rep "4.67x tax".

**Context and evidence**: default `--pk-default` UPDATE 1.35x (0.84–1.76), DELETE 1.97x (1.36–2.77); at-rest `--pk`
UPDATE per-rep shape 873,911 / 374,750 / 346,572; DELETE 2,537,427 / 926,311 / 2,501,313 — a fast/slow mode, not a
uniform tax. The benchmark harness supports `SHARPCOREDB_PK_AB_ARM_A/B` (interleaved plain vs tuned) and there is a
second `db.Flush()` inside the timed window after `ExecuteBatchSQL` whose necessity/timing is not attributed.
Rails: never trade FullSync durability for Async, never disable encryption to win.

**Files / where to look**:
- `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/Program.cs` (`--pk-ab`, `SHARPCOREDB_PK_AB_ARM_A/B`,
  timed UPDATE/DELETE paths, second `db.Flush()`, `--pk-profile*`).
- `src/SharpCoreDB/Database.cs` / storage `Flush`/WAL fsync paths (read-only to understand what the second flush
  does; do not change durability).
- `docs/performance/SQL_UPDATE_PARITY_DEEP_DIVE.md` §0.2 protocol, `CRUD_PARITY_PLAN.md`,
  `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`, `WORKLOG.md`,
  `specs/019-sqlite-performance-parity/contracts/performance-acceptance.md` (R11).

**Guide for the implementer**:
1. Read the `--pk-ab` implementation and timed sections. Identify exactly where the second `db.Flush()` sits (inside
   timed window? after each batch? after ExecuteBatchSQL?), what it flushes (WAL fsync vs buffer), and whether the
   harness/benchmark can report timing with/without it **diagnostically without changing any default durability
   semantics**. Do not change product default `FullSync`; if you add a measurement-only label/counter, clearly mark it
   diagnostic and never publish it as the default arm.
2. Run quiet gate; run `--pk-ab` interleaved plain vs tuned with pooled reps (≥16 if feasible; at least the harness's
   per-rep interleaved set with raw values), plus `--pk-default` and `--pk-profile` for context. Archive JSONs; record
   machine/build/commit/env/quiet verdict. Compute paired median/range/sign test for UPDATE/DELETE and at-rest tax
   per mode. Report fast/slow mode counts honestly.
3. Attribute the second flush: use the profiler/stage output or a temporary diagnostic timer/instrumentation in the
   benchmark (not production default) to measure fsync/flush share; compare with a diagnostic no-second-flush label
   arm if the harness supports it, but label it clearly and never claim it as the product default (durability rail).
   If changing harness code, add a mode/flag with usage line and tests/build; keep default runs byte-compatible.
4. Write a concise note in the issue + WORKLOG + research addendum: paired tax, flush share, what T019/T020 should
   target (buffer allocations vs decrypt share vs flush), and whether T020's DELETE-no-decrypt is worth pursuing.
   Cross-link archives; update baseline/verdict docs as needed.

**Acceptance criteria**:
- [ ] Interleaved plain vs tuned archives + paired median/range/sign test recorded; quiet verdict and provisional
      caveats stated if NOISY; per-rep mode/tail shape reported.
- [ ] Second `db.Flush()` role/fsync attribution measured and documented; no durability flag changed in product
      defaults; diagnostic-only arms labelled.
- [ ] Recommendation for T019/T020 recorded (go/no-go based on evidence); WORKLOG/benchmark docs updated.
- [ ] Any harness code change built clean, targeted tests pass, docs updated; no `src/` engine change.

**Out of scope / rails**: no encryption or FullSync weakening, no Async substitution to win, no engine change in
this task; no deleting archives; no `priority:p1`/`bug` label.

<!-- /GUIDE:T018 -->

<!-- GUIDE:T019 -->
## T019 — Reduce the encrypted contiguous UPDATE per-row buffer allocation

**Level / labels / priority / size / dependencies**: US4 (P2 within epic) · `performance`, `enhancement`, `priority:p3` · M (high correctness risk) · depends on T018 evidence; blocks T021

**Goal**: reduce the encrypted contiguous fixed-width UPDATE allocation chain where
`TryReadContiguousFixedWidthRecords` creates one `new byte[layout.FixedSize]` per record because the storage
buffered-overwrite path stores the array reference. Use a safe batch-scratch/copy-policy design that preserves
durable bytes, API and encryption defaults; only implement if T018 confirms allocation/write amplification
meaningfully contributes to the slow tail. No cipher change.

**Context and evidence**: `src/SharpCoreDB/DataStructures/Table.CRUD.cs:5565`
`TryReadContiguousFixedWidthRecords` (row buffers around `:5625`) allocates per-record plaintext arrays; storage
buffered-overwrite stores the array reference, so a shared scratch buffer requires a storage copy policy. Encrypted
UPDATE/DELETE tails are bimodal and at-rest tax is being measured in T018. Guardrails: `FixedWidthBulkUpdateTests`,
`FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`, `ReopenRoundTripMatrixTests`, `SingleFileDirectoryParityTests`,
`FormatCompatPolicyTests`; encryption stays AES-256-GCM default-on; buffers cleared per existing secret policy.

**Files / where to look**:
- `src/SharpCoreDB/DataStructures/Table.CRUD.cs` (`TryReadContiguousFixedWidthRecords`, around `:5565`, contiguous
  update/delete/read paths, fixed-width update batch).
- Storage engine buffered-overwrite paths (`src/SharpCoreDB/Storage/`, AppendOnly buffered writes/page write,
  copy-on-write policy) and `CryptoService`/`Crypto/` encryption call sites (read-only unless verifying buffer
  ownership; no cipher changes).
- Tests: `FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`,
  `ReopenRoundTripMatrixTests`, `SingleFileDirectoryParityTests`, `FormatCompatPolicyTests`, `WritePathProfilerTests`;
  add `EncryptedUpdateAllocationTests` (or extend existing allocation tests) for R9.

**Guide for the implementer**:
1. Review T018 results/decision. If at-rest update allocation is not a meaningful share of the tail or T018 finds
   no safe benefit, close with evidence (no code). Otherwise read the entire contiguous update path + storage
   write/overwrite ownership contract; document who owns an array after `Write`/`BufferedOverwrite` and where
   encryption/decryption copies happen (do not assume; verify in code).
2. Write the design in the issue first: either (a) a batch scratch buffer with explicit copy when ownership outlives
   the loop, or (b) storage copy-policy change (copy on buffered-overwrite) if measurable/clean; include buffer
   clearing on exception/return, concurrency/locking (no shared scratch across writers), encrypted vs plaintext paths
   and why bytes remain identical. Prefer the smallest option that preserves guarantees.
3. Implement with a red/green canary: R9 test asserts reopen bytes identical to pre-change/plain baseline and
   measures per-row new-array/B/op reduction for encrypted contiguous UPDATE (e.g. `GC.GetAllocatedBytesForCurrentThread`
   or a counter in the update loop); add a test that a storage write surviving the loop still has correct bytes
   (ownership bug catches). Include multi-row updates across page/block boundaries, partial/overlapping updates,
   empty/single-row, transaction rollback, crash/reopen.
4. Measure with per-rep profiler/allocation probe + `--pk-ab`/`--pk-default` paired A/B; report encrypted plaintext
   side by side; confirm no ops/s regression on plaintext or DELETE path. If gain is negligible/unsafe, revert and
   close with evidence.
5. Run all fixed-width/reopen/format canaries + targeted + full core suite; coverage floor/ApiCompat/Sonar gate OK;
   update WORKLOG/issue.

**Acceptance criteria**:
- [x] T018 **#1131** decision recorded; design/copy-policy documented in issue (ownership, clearing, concurrency, encryption).
- [ ] R9 canary red before / green after; per-record allocation reduced measurably; reopen bytes identical;
      `FixedWidthBulkUpdateTests`/`FixedWidthBulkDeleteTests`/`FixedWidthPatchTests`/`ReopenRoundTripMatrixTests`/
      `SingleFileDirectoryParityTests`/`FormatCompatPolicyTests`/`WritePathProfilerTests` green.
- [ ] Paired A/B + allocation evidence archived/attached; encrypted/plain both reported; no durability/encryption
      weakening.
- [ ] Targeted + full core suite green; build clean; coverage/ApiCompat/Sonar OK; WORKLOG updated.

**Out of scope / rails**: no cipher/encryption-default change, no format change, no shared scratch across
concurrent writers, no un-cleared secret buffers, no durability trade; no `priority:p1`/`bug` label.

<!-- /GUIDE:T019 -->

<!-- GUIDE:T020 -->
## T020 — Evaluate/implement DELETE without payload decrypt with PK-slot proof and fallback

**Level / labels / priority / size / dependencies**: US4 (P2 within epic) · `performance`, `enhancement`, `priority:p3` · M (critical correctness) · depends on T018 evidence; **design-gated**; blocks T021

**Goal**: ONLY if T018 shows decrypting payloads on DELETE materially contributes to the at-rest slow tail, evaluate
and (if safe) implement tombstoning from index position + length prefix / PK-slot proof with a mandatory fallback to
decrypt-and-verify on any mismatch. A corrupted/mismatched slot must **never** tombstone the wrong record. If proof
cannot be made airtight, close with design/evidence and keep current verification.

**Context and evidence**: DELETE currently decrypts and verifies the PK slot. The CRUD parity plan phase 3 option
is "tombstone from index position + length prefix, fallback on mismatch". High risk: wrong tombstone is data loss.
Requires disagreement canary + reopen byte-identity tests. Rails: never remove integrity verification, never disable
encryption, no format change without owner decision.

**Files / where to look**:
- `src/SharpCoreDB/DataStructures/Table.CRUD.cs` (DELETE batch/single paths, PK slot read/decrypt/verify,
  tombstone write).
- Storage append/overwrite/tombstone/compaction paths (`src/SharpCoreDB/Storage/`) to understand what metadata is
  available without decrypting (index location, length prefix, slot bytes) and recovery/compaction effects.
- Existing tests: `FixedWidthBulkDeleteTests`, `FixedWidthBulkUpdateTests`, `ReopenRoundTripMatrixTests`,
  `SingleFileDirectoryParityTests`, `FormatCompatPolicyTests`; add `DeleteWithoutDecryptCanaryTests` (R10).

**Guide for the implementer**:
1. Check T018 evidence: if DELETE decrypt share is small/not the tail cause, close with evidence + short design note
   (no code). Otherwise read DELETE + encryption/verification code end-to-end; identify the exact bytes verified
   today (PK column encoded plaintext? hash? length prefix?) and whether an index-position/length-prefix proof can
   be validated **without** decrypting the payload while still detecting stale/mismatched/corrupted slots.
2. Write a threat/failure analysis in the issue: wrong record due to index stale entry, truncated/overflow record,
   variable-length/composite PK, encrypted vs plaintext layout, overflow arena, crash mid-delete, rollback,
   compaction/rewrite, multi-writer/transaction visibility, corrupted length prefix, stale B-tree/index. For each,
   specify the fallback/verification trigger. If any case cannot be proven safe cheaply, do NOT implement; close
   with the analysis.
3. If safe proof exists, implement with a feature gate/TDD: R10 `DeleteWithoutDecryptCanaryTests` must prove (a)
   valid slot deletes exactly the same row as baseline (same errors/counts), (b) deliberately corrupted/mismatched
   prefix/length/index position falls back to decrypt-and-verify and never deletes a different row, (c) reopen bytes
   and metadata match baseline (`FixedWidthBulkDeleteTests`, `ReopenRoundTripMatrixTests`,
   `SingleFileDirectoryParityTests`, `FormatCompatPolicyTests`), (d) rollback/partial failure leaves consistent
   state. Record a mutation check: break the fallback condition and see the canary fail.
4. Measure DELETE at-rest/plain with T018-style paired A/B + allocation/decrypt counters; report encrypted/plain
   side by side. If no clear gain or any doubt, revert/close with evidence.
5. Run all targeted + regression canaries + full core suite; coverage/ApiCompat/Sonar OK; update WORKLOG/issue.

**Acceptance criteria**:
- [x] T018 **#1131** decision + failure analysis recorded; if unsafe/not worthwhile, issue closed with design/evidence and no
      code (current verification retained).
- [ ] If implemented: R10 red-before / green-after disagreement canary + valid-delete parity + reopen byte identity;
      state checklist "Delete tombstone proof" answered; no integrity check removed; no format change; encrypted/
      plain side-by-side measurement archived.
- [ ] Targeted + regression canaries + full core suite green; build clean; coverage/ApiCompat/Sonar OK; WORKLOG
      updated.

**Out of scope / rails**: never tombstone without proof/fallback, never remove verification/checksum/encryption, no
on-disk format change, no `priority:p1`/`bug` label.

<!-- /GUIDE:T020 -->

<!-- GUIDE:T021 -->
## T021 — Run the UPDATE/DELETE pooled paired A/B verification and publish the verdict

**Level / labels / priority / size / dependencies**: US4 (P2 within epic) · `performance`, `investigation`, `priority:p3` · S · depends on T006, T018, T019, T020 (T019/T020 may close as no-code evidence)

**Goal**: verify UPDATE/DELETE stay ≥1.00x vs same-run SQLite with slower tails quantified over ≥16 pooled paired
reps, and publish the at-rest tax/flush attribution and any improvement from T019/T020 honestly (including if they
were closed without code).

**Context and evidence**: baseline `--pk-default` UPDATE 1.35x (0.84–1.76), DELETE 1.97x (1.36–2.77) on noisy box;
at-rest per-rep tails bimodal; `--pk-ab` interleaved plain/tuned; T019/T020 only proceed on T018 evidence. Contract
R9–R11 and P3 exit gate define success.

**Files / where to look**:
- `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/` (new archives).
- `docs/performance/WORKLOG.md`, `SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`,
  `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`, `specs/019-.../contracts/performance-acceptance.md`.
- Harness modes `--pk-default`, `--pk-ab`, `--pk`, `--pk-profile*`.

**Guide for the implementer**:
1. Build Release net11.0 at the commit containing accepted T019/T020 changes (or T018 baseline if none). Run quiet
   gate; record verdict.
2. Run `--pk-default` with ≥16 (target 24) interleaved paired reps, `--pk-ab` plain vs tuned interleaved, and
   `--pk` tuned/at-rest context; archive JSONs. Compute median/range/sign test and count slow-mode reps for UPDATE/
   DELETE (and INSERT/READ for regression check); report encrypted vs plaintext side by side, flush attribution from
   T018, and any difference T019/T020 made.
3. Update WORKLOG/research/benchmark docs with the verdict; explicitly state whether T019/T020 were implemented or
   closed no-code. Verify fixed-width/reopen/format/delete/update/patch/profiler canaries + targeted + full core
   suite; coverage/ApiCompat/Sonar gate OK; comment issues/update epic.
4. If NOISY box, repeat/quantify drift and mark provisional; no single-rep or cross-run absolute claims; no deleting
   slow reps/archives.

**Acceptance criteria**:
- [ ] Quiet verdict + archives; UPDATE/DELETE paired median/range/sign test + slow-rep shape recorded for default and
      at-rest/plain (encrypted/plain side by side); at-rest tax + flush attribution cited.
- [ ] Medians ≥1.00x, or written provisional/undecided verdict with evidence; T019/T020 outcomes documented.
- [ ] R9–R11/state checklist evidence; fixed-width/reopen/format/patch/profiler canaries + targeted + full core
      suite green; coverage/ApiCompat/Sonar OK; WORKLOG/benchmark docs updated; issue/epic links updated.
- [ ] No unflattering result omitted; no durability/encryption weakening.

**Out of scope / rails**: no new engine cuts in this task; no deleting old archives; no `priority:p1`/`bug` label.

<!-- /GUIDE:T021 -->

<!-- GUIDE:T022 -->
## T022 — Profile and promote prepared/batch APIs in ADO.NET/EF Core/linq2db paths

**Level / labels / priority / size / dependencies**: US5 (P3 within epic) · `performance`, `enhancement`, `priority:p3` · M · independent P3 item

**Goal**: make the fastest supported API shape visible and used through provider/ORM paths: raw literal SQL vs
prepared/batch vs SQL-free batch is 7.36x on ARM (10–13x on quiet Dell reference) in `--pk-prepared`. Profile the
ADO.NET/EF Core/linq2db paths, document recommended usage in `docs/manual/performance.md`, and if the provider
re-parses literals per row, add safe caching/preparation where API-compatible. Target: consumers can get the
prepared/batch benefit without hand-writing benchmark SQL; no semantic change.

**Context and evidence**: `--pk-prepared` ARM: RAW `ExecuteBatchSQL` 45.2 ms / 221,310 ops/s vs PREPARED
`ExecuteBatchPrepared` 6.1 ms / 1,628,479 ops/s. `--pk-default-batch` SQL-free arm near parity on INSERT/READ and
ahead on UPDATE/DELETE; `--pk-default` fair-PK is the product-default story. Existing provider/ORM benchmark projects
under `tests/benchmarks/` or docs (locate ADO.NET/EF/linq2db benchmarks/tests).

**Files / where to look**:
- Provider/ORM code: `src/SharpCoreDB.Data/`? / `SharpCoreDB.ADO.NET`? (locate actual provider projects in
  `src/` via grep `DbConnection`, `DbCommand`, `EFCore`, `linq2db`, `ExecuteBatchPrepared`, `ExecuteBatchSQL`).
- `src/SharpCoreDB/DatabaseExtensions.cs` / `Database.cs` (prepared vs raw batch APIs).
- `docs/manual/performance.md`, benchmark projects under `tests/benchmarks/`, `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`.
- Provider/ORM tests (find exact projects; ensure ApiCompat/package tests pass).

**Guide for the implementer**:
1. Identify how a normal consumer inserts/reads through ADO.NET `DbCommand`/`DbBatch`, EF Core `SaveChanges`/bulk
   extension, linq2db bulk copy, and repository examples; profile each with realistic 1k/10k rows. Compare raw
   literal SQL vs prepared statement vs SQL-free/batch API vs `--pk-prepared` harness, recording ops/s + allocations +
   SQL parsing time. Do not assume provider paths re-parse; measure.
2. Decide smallest safe change: if provider path re-parses SQL per row/parameter, add prepared-plan reuse/caching
   keyed by connection/SQL schema with parameter binding preserved; or if API already exists, document/promote it
   (sample code/tests) and add a benchmark row so the claim is reproducible. Preserve ADO.NET/EF/linq2db semantics,
   parameter types, transactions, error surfaces; no public API break (ApiCompat). No new package unless owner
   approves; prefer Microsoft-backed packages.
3. Add/extend provider/ORM benchmark(s) and tests (parity results vs current route, transactions, parameters, NULLs,
   schema changes). Update `docs/manual/performance.md` with recommended shapes and measured ratios (same-run;
   encrypted/plain side by side where relevant); note SQL literal remains published beside prepared cell.
4. Run targeted provider/ORM tests + regression canaries + full core suite (or relevant test projects); coverage/
   ApiCompat/Sonar gate OK; update WORKLOG/issue. If no provider code change is warranted, close with benchmark +
   docs deliverable and evidence.

**Acceptance criteria**:
- [ ] Profile of raw/prepared/batch across ADO.NET/EF/linq2db (where present) recorded with commands/archives; no
      assumption without measurement.
- [ ] Either a safe provider/path improvement with parity tests + benchmark, or documented promotion/samples +
      reproducible benchmark; docs manual updated with honest ratios and caveats.
- [ ] Targeted + regression canaries + full core suite green (or affected test projects + core canaries); build
      clean; coverage/ApiCompat/Sonar OK; WORKLOG updated.

**Out of scope / rails**: no SQL feature/semantic change, no new dependency without approval, no breaking API; do
not touch specs 013–018 T-SQL/pgwire features; no `priority:p1`/`bug` label.

<!-- /GUIDE:T022 -->

<!-- GUIDE:T023 -->
## T023 — Compile WHERE predicates once per scan and remove per-row StructRow filter dictionary

**Level / labels / priority / size / dependencies**: US5 (P3 within epic) · `performance`, `enhancement`, `priority:p3` · L · serialise with T024 (`QueryExecutor.cs`); audit items 1–2

**Goal**: address 2026-12-23 audit items 1–2: filtered struct-row scans re-parse/re-evaluate WHERE per row and
materialise a dictionary per row for filter evaluation. Compile the predicate once per scan/plan and compare columns
directly where the expression tree allows, with exact SQL three-valued logic/type/collation parity. Target:
per-row allocations and CPU for filtered scans drop; general path/SQLite parity preserved.

**Context and evidence**: `docs/performance/PERFORMANCE_AUDIT_2026-12-23.md` items 1–2; SQL path is 1.65–1.75x
slower than Direct on no-PK shape; `--readtest` shows SQL/Direct 2.12x for point read; filtered scans are a common
access path. Existing WHERE evaluator `SqlWhereEvaluator` (do not add a parallel evaluator; converge on it where
possible).

**Files / where to look**:
- `src/SharpCoreDB/DataStructures/Table.Scanning.cs` (filtered scan loops, row materialisation, WHERE invocation).
- `src/SharpCoreDB/Services/QueryExecutor.cs` (predicate compile/eval, StructRow filter dictionary creation).
- `src/SharpCoreDB/Database.PerformanceOptimizations.cs` (compiled predicate hooks), `SqlWhereEvaluator`.
- Tests: WHERE parity corpora (`SqlWhere*`, `*Where*`, `SqliteSequenceOracleTests` probes), T-SQL/Postgres
  compatibility tests; add `CompiledWhereParityTests` (R12).

**Guide for the implementer**:
1. Read audit items + `Table.Scanning.cs`/`QueryExecutor.cs`; locate where WHERE is re-parsed or a dictionary is
   materialised per row. Measure baseline for filtered scan (`SELECT * FROM t WHERE a = @p`, range, IN, LIKE, NULL,
   AND/OR/NOT) on 10k–100k rows: ops/s + B/row + stage profile; record in issue.
2. Design/implement a compiled predicate representation built once per scan/plan from the schema + parameter types
   (column ordinal/type accessor, constant/parameter slots, three-valued logic, collation comparison, LIKE/escape,
   arithmetic/function fallback). Reuse `SqlWhereEvaluator` semantics; fall back to the general path for unsupported
   expressions rather than reimplementing them. Remove per-row dictionary materialisation on the struct-row path where
   all referenced columns can be indexed directly; preserve dynamic parameter values per execution (compile once per
   execution/plan, bind parameter values per row/execution as semantics require — parameters don't change mid-scan).
3. Exhaustive parity tests R12 before/after against general parser/SQLite: `=`, `<>`, `<`, `<=`, `>`, `>=`, `IN`,
   `BETWEEN`, `LIKE`/`ESCAPE`, `IS NULL`/`IS NOT NULL`, `AND`/`OR`/`NOT`, parentheses, three-valued NULL truth,
   type coercion/affinity, collations/case sensitivity, quoted/aliased columns, parameters/unbound errors, DDL/schema
   change invalidation. Mutation-check: break a truth-table entry and see test fail.
4. Measure allocation/ops/s + paired A/B on filtered-scan benchmark; add R12 allocation canary. If no meaningful gain
   or parity risk high, revert/close with evidence.
5. Run targeted/WHERE oracle/TSQL/Postgres tests + regression canaries + full core suite; coverage/ApiCompat/Sonar
   OK; update WORKLOG/issue.

**Acceptance criteria**:
- [ ] Baseline vs after filtered-scan ops/s + B/row + profile recorded; compiled predicate built once per scan/plan
      with clear parameter binding/schema invalidation.
- [ ] R12 parity tests green for all operator classes/NULL/collation/parameter/error cases; mutation check recorded;
      `SqliteSequenceOracleTests`/WHERE corpus + TSQL/Postgres tests green.
- [ ] Allocation canary added; targeted + regression canaries + full core suite green; build clean; coverage/ApiCompat/
      Sonar OK; WORKLOG updated.
- [ ] No duplicated evaluator semantics; no SQL syntax/feature reduction; if abandoned, evidence recorded.

**Out of scope / rails**: do not alter SQL semantics/three-valued logic/collations, no new evaluator parallel to
`SqlWhereEvaluator`, no T-SQL feature changes, no `System.Numerics.Vector<T>`, no `priority:p1`/`bug` label.

<!-- /GUIDE:T023 -->

<!-- GUIDE:T024 -->
## T024 — Decode only projected columns before full row decode

**Level / labels / priority / size / dependencies**: US5 (P3 within epic) · `performance`, `enhancement`, `priority:p3` · M · serialise with T023 (`QueryExecutor.cs`); audit item 2.4

**Goal**: address audit item 2.4: `SELECT a,b FROM t` currently decodes every column before projecting. Resolve the
needed column indexes and decode only those on the scan/point path, with exact parity for aliases, expressions, `*`,
`COUNT(*)`, hidden/rowid aliases, collations and temporal values. Target: lower per-row allocations/CPU for narrow
projections; general path unchanged.

**Context and evidence**: `docs/performance/PERFORMANCE_AUDIT_2026-12-23.md` item 2.4; projection happens after full
decode in `QueryExecutor`/scan path. Related to T009 simple-select wrapper but applies to general SELECT/scan.

**Files / where to look**:
- `src/SharpCoreDB/Services/QueryExecutor.cs` (row decode/materialise/projection loop).
- `src/SharpCoreDB/Services/SqlParser.DML.cs` / core SELECT planner (projection list resolution, aliases,
  `*` expansion, expressions).
- `src/SharpCoreDB/DataStructures/Table.Serialization.cs` / row decode helpers (column decode by ordinal/type).
- Tests: `SqlProjectionTests`, `PkPointReadTests`, `SqlScalarFunctionsTests`, aggregation/ORDER BY/LIMIT tests,
  collation/temporal/hidden column tests; add `ProjectionDecodeTests` (R12).

**Guide for the implementer**:
1. Read projection planning + decode loop; measure baseline for `SELECT *`, `SELECT id`, `SELECT a,b`, expression
   projections, COUNT(*) on 10k–100k rows (B/row/ops/s); identify decoded columns vs used columns. Record baseline.
2. Design projection pushdown: compute the set of needed column ordinals from the resolved projection (only simple
   column refs; fallback full decode for expressions/aggregates/functions unless proven safe), pass to decode so only
   those ordinals/types are decoded; preserve column output names/aliases/order/types. Keep computed expressions,
   `*` (all columns), hidden/rowid aliases, DISTINCT/GROUP BY/ORDER BY columns and WHERE-required columns included
   in the needed set. Handle `SELECT COUNT(*)` needing no payload decode if safe (or leave to avoid risk).
3. Add R12 parity tests: quoted/doubled-quote identifiers, aliases, duplicate columns, `*`, expressions, functions,
   aggregates, `ORDER BY`/`LIMIT`/`OFFSET`, temporal/DateTime/DateTimeOffset, collation, hidden storage columns,
   rowid aliases, UNION/joins if in scope (fallback if not). Compare against general path/SQLite. Mutation check:
   remove a required ordinal and see a parity test fail.
4. Measure B/row/ops/s before/after + filtered-scan/point-read paired A/B as applicable; add allocation canary for
   narrow projection. If negligible gain or semantic risk, revert/close with evidence.
5. Run targeted/projection/scalar/aggregate/ORDER BY/TSQL/Postgres tests + regression canaries + full core suite;
   coverage/ApiCompat/Sonar OK; update WORKLOG/issue.

**Acceptance criteria**:
- [ ] Baseline vs after narrow-projection decode profile/B/row recorded; needed-ordinal computation documented with
      fallback cases.
- [ ] R12/projection parity tests green (aliases/expressions/aggregates/order/collation/temporal/rowid/hidden);
      mutation check recorded; TSQL/Postgres tests green.
- [ ] Allocation canary added; targeted + regression canaries + full core suite green; build clean; coverage/ApiCompat/
      Sonar OK; WORKLOG updated.
- [ ] No SQL syntax/semantic reduction; general fallback preserved.

**Out of scope / rails**: do not reimplement WHERE (T023) or alter expression semantics/types, no format/API break,
no `priority:p1`/`bug` label.

<!-- /GUIDE:T024 -->

<!-- GUIDE:T025 -->
## T025 — RecordReadCache page-range invalidation + per-file LRU and mixed-workload cache test

**Level / labels / priority / size / dependencies**: US5 (P3 within epic) · `performance`, `enhancement`, `priority:p3` · M · independent P3 item

**Goal**: fix mixed read/write cache cliffs: `RecordReadCache` invalidates all pages of a file on every mutation and
`Clear()`s globally on capacity overflow. Invalidate only the affected page range where known and replace global
clear with bounded per-file LRU, proving correctness on update/delete/compaction/reopen and measuring mixed 70R/20U/
10D hit-rate/throughput with no pure read/write regression.

**Context and evidence**: `src/SharpCoreDB/Services/Storage.RecordReadCache.cs:97,195,291,367`: invalidates all
pages of a file on mutation and global `Clear()` on capacity overflow. Mixed workloads lose cache warmth; no
range invalidation. Related to T026 counters/metrics.

**Files / where to look**:
- `src/SharpCoreDB/Services/Storage.RecordReadCache.cs` (cache map/LRU/eviction/invalidate/read/load).
- Storage mutation call sites (`Storage/` append/overwrite/delete/compaction/flush) that call invalidation; identify
  what page range is known at the point of mutation.
- Tests: find `RecordReadCache*` tests via grep; add `RecordReadCacheRangeInvalidationTests` (R13) and mixed
  workload benchmark in `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/Program.cs` (coordinate T026).

**Guide for the implementer**:
1. Read `RecordReadCache.cs` fully; measure baseline mixed 70R/20U/10D throughput + hit/evict counts (temporary counter
   or T026 if landed first); record pure read/write arms for regression comparison. Identify every mutation path and
   what page range (pages/offsets/lengths) it knows; determine safe conservative invalidation range for each (when
   unknown, keep full-file invalidation/fallback; correctness first).
2. Implement per-file LRU/eviction replacing global `Clear()`: preserve bounded total memory/capacity config, evict
   least-recently-used pages within the affected file or globally per policy; no cross-DB contamination; thread-safe
   (multi-writer concurrent read/write) with existing lock discipline. Implement range invalidation only for paths
   where the exact page set is known and verified; overflow records straddling pages / compaction / truncate /
   schema/table drop / rollback must invalidate correctly (fallback full-file/clear if uncertain).
3. Add R13 tests: single-page mutation keeps unaffected pages warm; update/delete page invalidated (no stale read);
   records straddling page boundaries/overflow arena; compaction/truncate/drop/reopen; multi-writer invalidation;
   capacity overflow eviction bounded/LRU; disabled cache/negative cache settings. Add mixed benchmark row and
   report hit/evict/throughput; verify pure read arm and pure write arm no regression.
4. Measure before/after; if correctness risk or no gain, revert/close with evidence. Run targeted cache tests +
   regression canaries + full core suite; coverage/ApiCompat/Sonar OK; update WORKLOG/issue.

**Acceptance criteria**:
- [ ] R13 canary red before / green after; range invalidation verified for all mutation paths that use it; safe
      fallback where page range unknown; per-file LRU bounded and thread-safe.
- [ ] Mixed 70R/20U/10D benchmark + hit/evict/throughput before/after archived; pure read/write arms no regression.
- [ ] Straddling/overflow/compaction/truncate/drop/reopen/multi-writer tests green; targeted + regression canaries +
      full core suite green; build clean; coverage/ApiCompat/Sonar OK; WORKLOG updated.
- [ ] No stale-read correctness trade; if abandoned, evidence recorded.

**Out of scope / rails**: no weakening cache correctness for hit rate, no format/API break, no unbounded memory;
no `priority:p1`/`bug` label.

<!-- /GUIDE:T025 -->

<!-- GUIDE:T026 -->
## T026 — Add opt-in EventCounters and the mixed 70R/20U/10D benchmark mode

**Level / labels / priority / size / dependencies**: US5 (P3 within epic) · `performance`, `enhancement`, `priority:p3` · M · independent P3 item; coordinate with T025 on benchmark `Program.cs`

**Goal**: provide additive, opt-in telemetry to measure production tails (lock wait/contention, read-cache hits/
evictions, plan-cache hit/miss, index-usage cache, mixed workload) with zero measurable hot-path cost when disabled,
plus a reproducible mixed 70R/20U/10D benchmark mode. Used by T025 and future performance work.

**Context and evidence**: no EventCounters/lock/cache tail visibility today; research asks for mixed workload
measurement; `Storage.RecordReadCache` has no hit/evict counters. Existing `Database.Statistics`/diagnostics may exist
(grep `EventCounter`, `DiagnosticListener`, `Meter`, `Statistics`). All telemetry must be opt-in/additive and not
break public API or allocate when no listener.

**Files / where to look**:
- `src/SharpCoreDB/Services/Database.Statistics.cs` (existing stats/counters), `Database.cs`, lock/transaction
  wait sites, `Storage.RecordReadCache.cs`, `Table.IndexUsage.cs`, plan cache in `SqlParser.Core.cs`/`CachedQueryPlan.cs`.
- `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/Program.cs` (mode dispatch, result JSON shape, README/help).
- `docs/manual/performance.md`, docs for EventCounters naming/units; tests for counter registration/no-op.

**Guide for the implementer**:
1. Read existing statistics/diagnostics; design additive `EventCounter`/`IncrementingEventCounter` (or
   `System.Diagnostics.Metrics` if repo prefers — check conventions and zero-dependency policy) names/units:
   lock wait/contention, record read cache hits/misses/evictions, plan cache hits/misses, index-usage cache hits,
   maybe row encode allocations. Off/no-op by default; subscribe-only cost; safe when no listener (avoid allocation,
   locks or exceptions on hot path); disposed with database.
2. Add mixed benchmark mode (e.g. `--mixed` or `--pk-mixed` with documented env/params, default ratio 70% read / 20%
   update / 10% delete, fair-PK product-default shape, same-run SQLite arm if practical, per-rep JSON). Keep existing
   modes/JSON schema compatible; add archive metadata (workload weights, warmup, concurrency).
3. Hook counters at chosen sites (minimal hot-path calls; `EventCounter.WriteMetric` guarded by enabled check if
   needed); tests verify listener sees increments and disabled path has no allocation regression; document how to
   collect (`dotnet-counters`, `EventListener`) and units in manual/research. Coordinate with T025 to report cache
   hit/evict/throughput and no pure arm regression.
4. Measure overhead with and without listener on T006 baseline/harness; ensure mixed benchmark survives and archives
   are created; run targeted + regression canaries + full core suite; coverage/ApiCompat/Sonar OK; update WORKLOG/
   issue.

**Acceptance criteria**:
- [ ] Counters added additively/opt-in, named/units documented, listener test green, zero/negligible cost when no
      listener; disposed cleanly; no public API break.
- [ ] Mixed 70R/20U/10D benchmark mode documented + works, produces archive JSON, reports same-run SQLite ratio (or
      clearly labelled measurement-only if SQLite arm not applicable) and cache/counter metrics.
- [x] T025 **#1138** coordination note (hit/evict/throughput + pure-arm checks); targeted + regression canaries + full core
      suite green; build clean; coverage/ApiCompat/Sonar OK; WORKLOG updated.
- [ ] No `System.Numerics.Vector<T>`, no new package without approval; no `priority:p1`/`bug` label.

**Out of scope / rails**: telemetry must not enable itself or allocate/listen when unused; no performance claim
from counters alone; no format/API break; no `priority:p1`/`bug` label.

<!-- /GUIDE:T026 -->

<!-- GUIDE:T027 -->
## T027 — Design note: integer PK B-tree / rowid-like key (owner-gated, no implementation)

**Level / labels / priority / size / dependencies**: US6 (P3 within epic) · `performance`, `investigation`, `priority:p3` · L · design-only; depends on T012/T017/T021 measured results; **no code without owner go/no-go**

**Goal**: write a design note for a typed integer PK B-tree / rowid-like key path (closer to SQLite's
`INTEGER PRIMARY KEY` rowid behaviour) that would improve point read/UPDATE/DELETE without changing SQL semantics or
breaking existing on-disk compatibility. This is a decision document only; no implementation.

**Context and evidence**: SQLite's `INTEGER PRIMARY KEY` is rowid with in-place page edits, while SharpCoreDB PK is a
serialized-key B-tree; structural integer/rowid key is a later lever after READ/INSERT/UPDATE cuts. Any on-disk
key/page layout format change requires an owner decision and migration/compatibility plan; fixed-width layout default
must not flip. Design must be informed by T012/T017/T021 measured results and `--readtest`/profile data.

**Files / where to look (read-only)**:
- `src/SharpCoreDB/DataStructures/BTree.cs`, `Table.CRUD.cs` (PK lookup/update/delete), `Table.Indexing.cs`,
  `Table.Serialization.cs` (row/key encoding), `Storage/` (page/block format).
- `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`,
  `docs/performance/CRUD_PARITY_PLAN.md`, `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`,
  `specs/019-sqlite-performance-parity/contracts/performance-acceptance.md`.
- Format compatibility tests `FormatCompatPolicyTests`, `ReopenRoundTripMatrixTests`; `docs/quality/` format/promise
  docs if present.

**Guide for the implementer**:
1. Read the PK/storage format code and T012/T017/T021 results; estimate the remaining headroom after the low-risk
   cuts (ops/s, allocation, B/row, SQLite gap) and whether rowid-like integer keys would materially help on the
   fair-PK ARM shape.
2. Write a design note (attach to issue and/or `docs/performance/`): problem statement + measured evidence; proposed
   integer/rowid key model and SQL semantics (rowid aliases, WITHOUT ROWID-like vs rowid table, PK type restrictions,
   composite/string PK fallback); on-disk format/page layout changes (if any) with explicit format-version/
   compatibility/migration/rollback plan; fixed-width layout implications; API/SQL compatibility (SQLite floor);
   expected gain with uncertainty; implementation phases/cost/risk; test plan (oracle, reopen matrix, perf paired
   protocol); alternatives rejected and why.
3. Include explicit questions requiring owner decision (format version bump? new table option? migration path?) and
   state that no code starts without go/no-go. Do not modify `src/`/`tests/` or promise an unapproved format change.

**Acceptance criteria**:
- [ ] Design note attached to issue/repo with measured motivation, semantics, format/migration/rollback, API impact,
      expected gain, risk, test plan and explicit owner decision questions.
- [ ] No `src/`/`tests/` code changed; links to evidence/line anchors; no guarantee weakened or assumed.
- [ ] Clear "design only — owner decision required" status; issue remains open or closes as design-complete per
      maintainer choice.

**Out of scope / rails**: no implementation, no format/default change without owner approval, no encryption/
durability change, no `priority:p1`/`bug` label.

<!-- /GUIDE:T027 -->

<!-- GUIDE:T028 -->
## T028 — Design note: storage-level DELETE slot reuse and PageBased evaluation (owner-gated, no implementation)

**Level / labels / priority / size / dependencies**: US6 (P3 within epic) · `performance`, `investigation`, `priority:p3` · L · design-only; depends on T018/T021 (UPDATE/DELETE evidence); **no code without owner go/no-go**

**Goal**: evaluate two structural options as design notes only: storage-level DELETE slot reuse/tombstone reuse
(roadmap v2.5 idea) and whether PageBased has a role in RD/optimized workloads versus AppendOnly. Deliver a
cost/risk/expected-gain decision document; no implementation.

**Context and evidence**: DELETE tail/at-rest cost is being quantified in T018/T021; roadmap v2.5 mentions storage
DELETE slot reuse; PageBased is the secondary engine with different trade-offs (no default flip allowed). Structural
storage changes need format/migration planning and owner decision. Research and audit docs are the evidence base.

**Files / where to look (read-only)**:
- `src/SharpCoreDB/Storage/` (AppendOnly/PageBased engines, tombstone/delete/compaction/slot allocation paths),
  `DataStructures/Table.CRUD.cs` (delete path), `Table.PageBased*.cs` / PageBased engine files.
- `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`, `PERFORMANCE_AUDIT_2026-12-23.md`,
  `docs/performance/CRUD_PARITY_PLAN.md`, roadmap docs mentioning v2.5/PageBased.
- Format/reopen/parity tests `ReopenRoundTripMatrixTests`, `SingleFileDirectoryParityTests`,
  `FixedWidthBulkDeleteTests`, `FormatCompatPolicyTests`.

**Guide for the implementer**:
1. Read the DELETE/storage/compaction code and T018/T021 results; estimate how much DELETE cost is tombstone append/
   storage growth vs decrypt/verify/fsync, and whether slot reuse would help a real workload (including crash
   consistency, multi-writer/transactions, overflow records, encryption, WAL/recovery).
2. Write separate short design notes for (a) DELETE slot reuse and (b) PageBased evaluation: goals/non-goals, measured
   evidence, format/page layout impact and compatibility/migration/rollback, correctness/crash-recovery risks,
   concurrency/compaction, expected gain/cost, SQL/API surface impact, test plan (oracle/reopen/perf protocol), and
   explicit owner questions. State clearly which option is recommended (if any) and under what preconditions.
3. Explicitly note no fixed-width-default flip and no format change without owner approval; attach notes to issue
   (optionally `docs/performance/` addendum). Do not modify `src/`/`tests/` or create implementation issues/PRs.

**Acceptance criteria**:
- [ ] Design notes attached covering slot reuse and PageBased with evidence, format/migration/rollback, risks,
      expected gain, test plan, recommendation and owner decision questions.
- [ ] No code/test changes; no guarantee/format/default assumed changed; clear "design only — owner decision required".
- [ ] Links to evidence/line anchors and dependencies on T018/T021.

**Out of scope / rails**: no implementation, no PageBased default change, no format/durability/encryption change,
no `priority:p1`/`bug` label.

<!-- /GUIDE:T028 -->

<!-- GUIDE:T029 -->
## T029 — Sync documentation, benchmark report, WORKLOG and CHANGELOG with outcomes

**Level / labels / priority / size / dependencies**: US5 / Polish · `documentation`, `performance`, `area:docs`, `priority:p3` · S · after completed phase results exist (can be updated per phase)

**Goal**: keep the public and contributor performance record accurate and honest after the epic's work: update
`docs/manual/performance.md`, `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md` (or a dated follow-up addendum),
`docs/performance/WORKLOG.md` and `docs/CHANGELOG.md` (only when user-visible) with the final outcomes, archive links,
ratios/ranges/caveats, quiet verdicts and any unflattering or withdrawn claims. Standardise version labels to the
latest version (per repo instructions). No engine code.

**Context and evidence**: Published 2026-12-30 ARM64 report is provisional (NOISY box) and shows READ behind SQLite
on some arms; the research report lists superseded readings (e.g. "4.67x tax" is a fast/slow mode) and open levers.
If tasks close as no-code/no-gain or claims change, the docs must say so and keep old archives linked.

**Files / where to look**:
- `docs/manual/performance.md`, `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`,
  `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`, `docs/performance/WORKLOG.md`,
  `docs/CHANGELOG.md`, `docs/INDEX.md` if new docs added.
- `specs/019-sqlite-performance-parity/` artifacts and all phase archive JSONs under
  `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/`.
- Version labels across touched docs; check repo docs tests/links (grep for docs validation scripts/CI).

**Guide for the implementer**:
1. Gather each completed task's verdict: issue #/task ID, commit, test/canary names, archive paths, paired
   ratios/ranges/sign test, quiet verdict, B/row allocation before/after, no-code/abandoned decisions.
2. Update the docs with a concise "what changed / what was measured / what remains" section per phase; keep the
   original 2026-12-30 numbers as history with a pointer to the new accepted baseline/verdict. Quote ratios never
   lone absolutes; include encrypted and plaintext sides; mark provisional/undecided results; record withdrawn claims
   (e.g. tax claim) explicitly. Standardise version labels to the latest version, per repo rule.
3. Add `CHANGELOG.md` entries only for user-visible behaviour/perf changes (with measured caveats and latest version);
   ensure English-only docs and valid links/images; update `docs/INDEX.md` if new performance docs were created.
4. Run any docs consistency/link checks available in repo/CI; ensure no stale contradictory claims remain in touched
   docs. No source/test code change unless a docs-test fixture requires an update (avoid unless necessary).

**Acceptance criteria**:
- [ ] All touched docs consistent, English, version labels standardised; benchmark report/manual/WORKLOG/CHANGELOG
      link the archives and issues; unflattering/withdrawn claims recorded.
- [ ] Ratios/ranges/sign test/quiet verdicts/encrypted+plain sides reported; no lone absolute or cross-run comparison
      presented as proof; no deleted history.
- [ ] Any docs consistency/link checks pass; no code/test changes; issue/epic links updated.

**Out of scope / rails**: do not rewrite/delete old evidence or archive JSONs, do not claim performance wins without
archives, do not bump versions/pack/publish; no `priority:p1`/`bug` label.

<!-- /GUIDE:T029 -->

<!-- GUIDE:T030 -->
## T030 — Epic acceptance and closure gate (canaries, suite, coverage, Sonar, links)

**Level / labels / priority / size / dependencies**: US5 / Polish · `performance`, `investigation`, `priority:p3` · S · depends on all completed tasks (T004–T029); design-only T016/T027/T028 remain owner-gated

**Goal**: run the final acceptance gate for the epic's completed work and close/update issues honestly: all regression
canaries and full core suite green, coverage floor passes (18% project / 50% new lines), build clean/ApiCompat,
SonarCloud quality gate OK (3 ratings A, 0 vulnerabilities, hotspots reviewed), docs/WORKLOG/CHANGELOG synced and
each closed issue linked to its archive/tests. Real bugs remain `priority:p1` and outrank this epic; this task does not
close design-only items without owner decision.

**Context and evidence**: repository definition of done `.clinerules/40-definition-of-done.md` requires Sonar gate green
and all conditions; coverage floor 18% (50% new lines); xunit.v3 MTP commands (never `dotnet test`); regression
canaries list in `spec.md`/`plan.md`; contract `contracts/performance-acceptance.md` per-phase exit gates.

**Files / where to look**:
- `.clinerules/40-definition-of-done.md`, `.clinerules/00-bug-fix-duty.md`, `.specify/memory/constitution.md`.
- `specs/019-sqlite-performance-parity/contracts/performance-acceptance.md`,
  `specs/019-sqlite-performance-parity/quickstart.md`, `tasks.md` (Dependencies/checklists).
- CI workflow `.github/workflows/ci.yml` (core suite filter, coverage job), MTP exe
  `tests/SharpCoreDB.Tests/bin/Release/net11.0/SharpCoreDB.Tests.exe`, results archives and `WORKLOG.md`.
- SonarCloud API endpoints documented in `.clinerules/40-definition-of-done.md` (project key
  `MPCoreDeveloper_SharpCoreDB`; branch/PR parameters as applicable).

**Guide for the implementer**:
1. Build Release net11.0 (src, tests, benchmark) at the target commit; run build with clean warning baseline (no new
   warnings; do not chase ~299 pre-existing warnings). Run ApiCompat/package validation if present.
2. Run the targeted/regression canaries: `ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`,
   `FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`, `WritePathProfilerTests`,
   `FixedWidthInlineValueTests`, `SingleFileDirectoryParityTests`, plus each task's named tests/canaries (`ReadPathAllocationTests`,
   `TableIndexUsageCacheTests`, `SqlParserConnectionScopeTests`, `InsertAllocationCanaryTests`, etc. — use MTP exe
   `-filterVSTest`). Run the full core suite with `Category!=Debug&Category!=Manual&Category!=Performance`; run
   allocation tests separately (`Category=Allocation`) and note coverage job excludes them.
3. Verify coverage floor (18% project; 50% of new lines in the change/PR per CI/codecov report) and SonarCloud gate:
   query `https://sonarcloud.io/api/qualitygates/project_status?projectKey=MPCoreDeveloper_SharpCoreDB` (and
   `&branch=`/`&pullRequest=` as applicable), open vulnerabilities (`types=VULNERABILITY`) and hotspots; all must be
   green/A/0 with hotspots reviewed. If red, fix under the same session/bug duty; never weaken guarantees to clear.
4. Verify each phase exit gate from contract (P0–P4): archives exist, paired ratios/ranges/sign tests/quiet verdicts
   recorded, state checklist answers in issues, docs/WORKLOG/CHANGELOG updated, issue labels still
   `performance` + `priority:p2`/`p3` (never `priority:p1`/`bug`). Design-only tasks T016/T027/T028 checked for
   design note + owner decision; leave open if awaiting owner.
5. Post an epic status comment with evidence links, tick/close completed child issues with archive/test/Sonar links,
   update epic checklist. If any task failed its target, record the provisional/negative result and follow-up lever
   rather than hiding it; keep the epic open for remaining owner-gated items if appropriate.

**Acceptance criteria**:
- [ ] Full core suite + all regression/task canaries + allocation run results recorded; build clean/ApiCompat OK.
- [ ] Coverage floor (18% project / 50% new lines) and Sonar gate OK (3 ratings A, 0 vulnerabilities, hotspots
      reviewed) with links in issue; red gate fixed or epic blocked with evidence (never weakened).
- [ ] Contract per-phase exit gates verified; archives/paired evidence/state checklists/docs linked from each closed
      issue; labels/priority sanity checked; design-only items owner-gated.
- [ ] Epic checklist and child issue statuses updated; summary comment with all evidence links; no `priority:p1`/`bug`
      label added.

**Out of scope / rails**: no force-push/pack/publish/version-metadata changes; no merging release branch; do not
close issues without evidence; do not lower/waive Sonar/coverage rules; no `priority:p1`/`bug` label.

<!-- /GUIDE:T030 -->