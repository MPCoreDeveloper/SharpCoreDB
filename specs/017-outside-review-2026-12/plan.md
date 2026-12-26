# Implementation Plan: The outside review of 26 December 2026 (spec 017)

**Feature**: `specs/017-outside-review-2026-12/spec.md` | **Created**: 2026-12-26

**Delivery rule**: this delivery is **plan, contract and issues only** — no product code. The work below is executed
**issue by issue** (one issue, one session, claimed with a comment), in the phase order below. The order is the
reviewer's own ("if you only have time for three things", cover email of 26 December 2026): **1.** the two single-file
data-loss fixes, *with tests that reopen the file* (#970, #969); **2.** the sequence oracle (#983); **3.** the other 11
test projects in CI (#984) — with the rest of the harness beside them, because every later fix is judged by it; then
the remaining measured differences, hygiene, and the convergence epic last.

## Technical context

- **Stack**: C# 15 / `net11.0`; xunit.v3 through the Microsoft.Testing.Platform executable (`dotnet test` does not work
  here — run `tests/SharpCoreDB.Tests/bin/Release/net11.0/SharpCoreDB.Tests.exe -filterVSTest
  'FullyQualifiedName~<class>'`). CI builds `SharpCoreDB.CI.slnf` with `--configfile NuGet.Config
  /p:UseLocalProjectReferences=true`.
- **Reference**: live SQLite 3.x through the project's oracle (`SqliteSyntaxOracleTests`, `SqliteOracleHarness`) for the
  SQL findings; PostgreSQL 18 for the SQLSTATE table (#980).
- **Layouts**: every statement finding is on the directory layout unless the issue says single-file; every acceptance
  row is **both** layouts.
- **Constraints**: `global.json` pin, `Directory.Packages.props`, version metadata and `SharpCoreDB.CI.slnf` are not
  touched. No encryption or durability guarantee may be weakened. No new `WHERE` evaluator, no third `SELECT` executor.
- **Out of bounds for this spec's sessions**: `src/SharpCoreDB/Services/SqlParser.TSql*.cs`, `tests/**/Tsql*Tests.cs`,
  `tests/Probes/Tsql/**`, `tests/Probes/Postgres/**` — spec 013's area (§6 of `spec.md`).

## Constitution check

| Principle | How this plan satisfies it |
|---|---|
| **Security and durability** | No change to encryption or the commit path. Two of the issues (#969, #970) are durability defects and are fixed by making the transaction undo complete — never by disabling an arm of the reopen matrix. No fix toggles encryption to win. |
| **SQLite compatibility is a floor** | The reference for every behaviour is live SQLite; the oracle is the judge, not a hand-written expectation. An unsupported predicate is refused rather than answered wrongly (E.2, E.4). |
| **Measured performance, honestly** | Nothing here is a performance target; the review ran no benchmark and this plan makes no performance claim. `#988` (hygiene) and `#989` (convergence) must not smuggle a performance change in. |
| **Verified quality, red-to-green** | Every fix starts with a failing test, re-runs the reviewer's own sequence **with a reopen**, and answers the sibling checklist in the commit message. The four sequences of report §5.2 are the red proof of the sequence oracle. |
| **Optional, modular capability** | No new package, no protocol change beyond the SQLSTATE mapping (#980), no public API break (package validation stays on for the core). |
| **Workflow** | This plan, `tasks.md` and the issues are the deliverables; the definition of done stays SonarCloud **plus** the reference comparison (#986). |

**Verdict**: no violations; nothing to justify in Complexity Tracking.

## Phases and order

### Phase 0 — Intake, contract and issues (this delivery; done, no product code)

- [x] T001 Read the review (`report.md`, appendices E and G, the two JSON files and the prototype) and re-check what can
      be checked without code: docs sentences, `Directory.Build.props` `NoWarn`, the two `Performance` traits,
      `BinaryProtocolHandler.ErrorCode`, the `catch` sites in `Table.PageBasedScan.cs` / `Table.QueryHelpers.cs`,
      `WalManager.cs:536`, the promise ledger rows P-003/P-009, `CONFORMANCE.md` row E.
- [x] T002 File epic **#971** and children **#972–#990**; label the pre-existing **#969/#970** `bug` + `priority:p1`
      and link them to the epic (no duplicates filed).
- [x] T003 Write `spec.md`, `plan.md`, `tasks.md`, `contracts/acceptance-matrix.md`, `checklists/requirements.md`.

### Phase 1 — The two data-loss fixes first (reviewer priority 1)

| Order | Issue | Finding | Layout | Size |
|---|---|---|---|---|
| 1 | **#970** | E.11 — after a `ROLLBACK` the single-file file can be unreadable (a process kill, or the connection closed inside the next transaction) | single-file | M |
| 2 | **#969** | E.10 — a `CREATE TABLE` inside a transaction loses the later writes after a reopen | single-file | M |

Both are fixed **with a test that reopens the file** — the open connection shows the right values, the review says so
for both findings, and the reviewer's own sequences are in the issues. No harness is needed to start these two. **#970
first**: both sit in the same undo path, and #974 (E.3) depends on them if D1 is chosen.

### Phase 2 — Harness (guards every later fix)

| Issue | What | Why now |
|---|---|---|
| **#983** | sequence oracle: `BEGIN`/`COMMIT`/`ROLLBACK`/`SAVEPOINT`/`DDL`/`REOPEN`, compare after each step, shorten a failing sequence, fixed seeds in the gate, new seeds nightly | the reviewer's priority 2; the prototype found E.10, E.11, E.12, E.14 in 12 s per layout; it is the red proof for Phase 3 |
| **#984** | CI runs the 11 missing test projects; retag `AsyncTests` / `BlockRegistryBatchingTests` | the reviewer's priority 3; 626 test methods over published packages start counting |
| **#985** | one shared corpus through engine / ADO.NET / EF Core / wire; add the 72 matching cases | 4 of the 5 SQLite diffs would have been caught by it |
| **#986** | acceptance block, state checklist, sibling checklist, fresh-session check in the rule files | the reviewer's "two cheaper habits" plus the paste-ready texts of appendix G — and Phase 3's issues already use them |
| **#987** | one CI job in a non-UTC time zone and a non-English culture | makes a whole class of defects visible to CI |

Note the gate order: #983/#985 must not turn CI red on the open findings — start from the fixed case set, or gate the
known sequences by seed — and they must turn red on the four sequences **before** Phase 3 fixes them (that is the
proof).

### Phase 3 — The remaining measured behaviour differences

Order inside the phase: the silent wrong answers first, then the decisions, then the error surface. Each issue is
closed only after its reviewer sequence is re-run in the closing session (`.clinerules/30-issue-closure.md`).

| Order | Issue | Finding | Layout | Size |
|---|---|---|---|---|
| 1 | **#972** | E.1 — `ROLLBACK` leaves an index stale | directory | S–M |
| 2 | **#975** | E.12 — a transaction does not see its own `UPDATE`/`DELETE` in a scan | directory | M |
| 3 | **#976** | E.14 — `ORDER BY` ignored when an index answers the `WHERE` | directory | S |
| 4 | **#973** | E.2 — `CASE` in the `WHERE` of `UPDATE`/`DELETE` matches nothing | both | M |
| 5 | **#974** | E.3 — DDL inside a transaction is not rolled back; **owner decides** D1 (join) or D2 (refuse) first | both | M |
| 6 | **#977** | E.4 — a dangling `AND` is accepted; the layouts delete different rows | both | S |
| 7 | **#978** | E.5 — `CREATE UNIQUE INDEX` over existing duplicates succeeds | directory | S |
| 8 | **#980** | pgwire SQLSTATE mapping (constraint errors, missing table) | server | M |
| 9 | **#981** | swallowed scan/sort failures (read in the code — write the repro first) | both | M |
| 10 | **#982** | the documentation claims: manual, `DURABILITY.md`, promise ledger, `CONFORMANCE.md`; the `RecoveryManager` decision | docs | S |

Dependencies: **#969/#970 (Phase 1) before #974** if D1 (DDL joins the transaction) is chosen — the single-file DDL
path is the same code. **#972 before #979** (same rollback path, plain index first). **#974 before #982** (the manual
sentence about DDL in a transaction follows the decision). **#981 before #980** is not required, but a typed constraint
exception family serves both — do #981 and #980 in the same session if they share the exception work.

### Phase 3b — #979 (E.13), the one overlap

**#979** is filed but belongs to the covering-index code of #932 / spec 012 / spec 013 (directory index maintenance on
`ROLLBACK`). It is worked by whoever owns that code, not by a session on the other spec-017 items. If that owner takes
it, #972's fix and #979's should share the same rollback hook — coordinate in the issue, not by editing each other's
branch.

### Phase 4 — Hygiene, weight, locale

- **#988** mechanical hygiene: nullability codes out of the root `NoWarn` (project by project), one version property,
  one solution file, one reference switch — mechanical commits, no behaviour change, bisectable.
- **#990** move the OrchardCore example out (2,502 of 5,426 tracked files).
- **#987** the locale/time-zone CI job (listed in Phase 2 because it is a harness gate).

### Phase 5 — Convergence (epic #989), gated

Only after #983 (sequence oracle) and #985 (shared corpus) are in place: predicate evaluator → uniqueness → DDL →
retire the token-based `SELECT` path → replace the 27 `is SingleFileTable` downcasts. One behaviour per step, each
guarded by the oracle. **Not before Phase 2 is done** — the review says so explicitly.

## Impact map (where each issue is expected to land)

Entry points are the review's file:line references on `master` at `54eeda2a`/`dfc6e5c0`; the implementer confirms them
before editing (AGENTS.md: read the code that produces the wrong behaviour).

| Issue | Finding | Expected surface |
|---|---|---|
| #970 | E.11 | `Storage/SingleFileStorageProvider.cs` (undo log / `*.txn.bak` handling), `SingleFileTable` transaction rollback; `ReopenRoundTripMatrixTests`, `RandomKillLoopTests` as canaries |
| #969 | E.10 | `SingleFileTable.CommitTransaction` / `RollbackTransaction`, the single-file DDL path (`DatabaseExtensions.cs` from `:1673`), later-write guard while a transaction is open |
| #972 | E.1 | directory transaction rollback (row state is restored — the index entries are not), index objects / `Table.UniqueKeys.cs`; `SingleFileDirectoryParityTests` |
| #975 | E.12 | directory scan + aggregate read path (`DataStructures/Table.CRUD.cs`, the transaction write set the keyed read already consults) |
| #976 | E.14 | the index-answered read path and the sort decision (`DataStructures/Table.QueryHelpers.cs`) |
| #973 | E.2 | the DML `WHERE` evaluators (`SqlWhereEvaluator`, `SingleFileTable.EvaluateCondition:3881`) and the tree evaluator (`SqlParser.DML.cs` ~9305) — converge, do not add one |
| #974 | E.3 | `Services/SqlParser.DDL.cs`, `DataStructures/DatabaseExtensions.cs:1673` (single-file DDL), the transaction state machine; `CONFORMANCE.md` after the decision |
| #977 | E.4 | the DML dispatch / predicate parse (`Services/SqlParser.DML.cs:298-470` and the predicate parse it calls) |
| #978 | E.5 | index DDL (`SqlParser.DDL.cs:1017-1044`, `DatabaseExtensions.cs:2605-2650`) and the uniqueness check the directory layout performs for `ALTER TABLE … ADD UNIQUE` |
| #979 | E.13 | `Services/CreateIndexInclude.cs`, covering payload maintenance in the directory index — **spec 013's area** |
| #980 | — | `src/SharpCoreDB.Server.Core/BinaryProtocolHandler.cs:731-741` (+ the four report call sites), the new typed constraint exceptions in the core |
| #981 | — | `DataStructures/Table.PageBasedScan.cs:84,98`, `DataStructures/Table.QueryHelpers.cs:360-362` |
| #982 | — | `docs/manual/database.md:50-53`, `docs/server/DURABILITY.md:27`, `docs/quality/PROMISE_LEDGER.md:32,38`, `CONFORMANCE.md` row E; the `RecoveryManager` / `WalManager.cs:169-173,536` decision |
| #983 | — | `tests/SharpCoreDB.Tests/SqliteGeneratedOracleTests*` (+ a sequence generator/harness beside it), `tests/Probes/Sqlite/` |
| #984 | — | `.github/workflows/ci.yml`, `SharpCoreDB.CI.slnf`, `AsyncTests.cs:9`, `BlockRegistryBatchingTests.cs:22` |
| #985 | — | `tests/SharpCoreDB.Tests/SqliteSyntaxOracleTests.cs`, `SqliteOracleHarness`, ADO.NET/EF Core provider paths, a new `tests/Probes/Sqlite/08-*.json` file |
| #986 | — | `.clinerules/00-bug-fix-duty.md`, `30-issue-closure.md`, `40-definition-of-done.md`, `AGENTS.md`, `.github/ISSUE_TEMPLATE/` |
| #987 | — | `.github/workflows/ci.yml` |
| #988 | — | `Directory.Build.props:22-30`, `SharpCoreDB.sln`/`.slnx`, `Directory.Packages.props`, the 28 project files (version) |
| #989 | — | `SqlWhereEvaluator`, `SingleFileTable`, `Table.*`, the DDL files, `SqlParser.DML.cs` — one behaviour per step |
| #990 | — | `Examples/Web/Orchardcore`, the solutions and the CI filter |

## Risks and mitigations

| Risk | Mitigation |
|---|---|
| **Two sessions, one working tree.** Spec 013's session is editing `SqlParser.TSql.Catalog.cs` and `TsqlIndexCatalogTests.cs` while this spec exists. | The boundary of `spec.md` §6; one issue one session with a claim comment; this delivery commits only `specs/017-outside-review-2026-12/**`; no rebase, no amend of another session's work. |
| **A fix in a shared predicate/DDL path regresses the sibling.** E.2, E.3, E.4, E.1, E.5 all sit in code that is written twice. | The sibling checklist answered in the commit message; run the wider suite after the fix; the oracle cases stay the judge. |
| **The oracle turns red in CI by accident.** Adding the 7 differing cases early. | `audit-oracle-cases-differing.json` waits for its fixes (#983/#985); the 72 matching cases are the safe add. |
| **A wrong answer is "fixed" by refusing too much.** E.2 and E.4 especially. | The reference row decides: SQLite deletes rows 2 and 3 for the `CASE` predicate (E.2) and errors for the dangling `AND` (E.4); a refusal where SQLite answers is a defect in the test. |
| **The sequence oracle surfaces more defects than this list.** | Expected and welcome: each becomes its own issue with an acceptance row and a line in epic #971 — not a reason to narrow the generator. |
| **The documentation issue lands before the fixes.** | #982 corrects the false claims either way (annotate while open, state the new behaviour when fixed); #974's decision comes before the DDL sentence. |
| **The convergence epic swallows the phase.** | #989 is gated on #983/#985 and is one behaviour per step; nothing in Phase 1 or 3 waits for it. |
| **Hygiene changes hide a behaviour change.** | #988 is mechanical, separate commits, no behaviour change in the same commit, CI green after each step. |

## Verification per issue (the definition of done of this set)

1. A regression test named `MethodName_StateUnderTest_ExpectedBehavior`, **red before** the change, run through the MTP
   executable (`-filterVSTest 'FullyQualifiedName~<class>'`).
2. The reviewer's own sequence re-run in the session, on **both** layouts, with a **reopen** before the value is read
   (the open connection hid E.10 and E.11).
3. The sibling checklist answered in the commit message.
4. Full core suite under the CI filter (`Category!=Debug&Category!=Manual&Category!=Performance`), then the wider
   suite where the canaries are: `ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`, `FixedWidthBulkUpdateTests`,
   `FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`, `WritePathProfilerTests`,
   `FixedWidthInlineValueTests.Reopen_KeepsInlineAndOverflowValues`, `SingleFileDirectoryParityTests`.
5. `docs/CHANGELOG.md` when user-visible, `CONFORMANCE.md` where it claims coverage; the closing comment names the
   version executed and what it did (`.clinerules/30-issue-closure.md`).
6. SonarCloud gate `OK` with every condition, three ratings at A, 0 open vulnerabilities
   (`.clinerules/40-definition-of-done.md`).



