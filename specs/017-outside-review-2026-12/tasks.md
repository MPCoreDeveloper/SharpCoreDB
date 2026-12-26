# Tasks: The outside review of 26 December 2026 — per issue, per phase

**Feature**: `specs/017-outside-review-2026-12` | **Created**: 2026-12-26

**Status**: planning only. Phase 0 (intake, contract, issues) is **done**; every task below is the work of the issue it
names and **none of it is started** by this delivery. The phase order follows the reviewer's cover email ("if you only
have time for three things"): the two single-file data-loss fixes (#970, #969) first, then the harness (#983, #984, and
the rest beside them), then the remaining differences.

**Issues**: epic **#971** — children **#972** (E.1), **#973** (E.2), **#974** (E.3), **#975** (E.12), **#976** (E.14),
**#977** (E.4), **#978** (E.5), **#979** (E.13), **#980** (pgwire SQLSTATE), **#981** (swallowed failures), **#982**
(docs), **#983** (sequence oracle), **#984** (CI test projects), **#985** (shared corpus), **#986** (rules texts),
**#987** (locale job), **#988** (hygiene), **#989** (converge epic), **#990** (OrchardCore example); pre-existing and
labelled: **#969** (E.10), **#970** (E.11).

Sizes: **S** = one focused session, **M** = one long session or two, **L** = needs its own design pass (the review
sizes the convergence epic in weeks).

## Phase 0 — Intake, contract and issues (done, no product code)

- [x] T001 Read the review (`report.md` + appendices E and G + the two JSON files + `sequence-oracle-prototype.cs`);
      re-check the claims that need no code: `docs/manual/database.md:50-53`, `docs/server/DURABILITY.md:27`,
      `docs/quality/PROMISE_LEDGER.md:32,38`, `CONFORMANCE.md` row E (line 30), `Directory.Build.props:22-30`,
      `AsyncTests.cs:9`, `BlockRegistryBatchingTests.cs:22`, `BinaryProtocolHandler.cs:731-741`, `:464`, `:1669`,
      `:1994`, `:2521`, `Table.PageBasedScan.cs:84,98`, `Table.QueryHelpers.cs:360-362`, `WalManager.cs:536`, and the
      open-issue list (no audit issue existed beyond #969/#970).
- [x] T002 Open epic **#971** and children **#972–#990**; label **#969/#970** `bug` + `priority:p1` and comment a link
      to the epic and to this spec.
- [x] T003 Write `spec.md`, `plan.md`, `tasks.md`, `contracts/acceptance-matrix.md`, `checklists/requirements.md`.
- [x] T004 Record the ownership boundary against spec 013 / epic #943 in `spec.md` §6 (E.13 stays with that owner;
      nothing here touches `SqlParser.TSql*.cs`, the `Tsql*` classes or the T-SQL/Postgres probe corpora).

## Phase 1 — The two data-loss fixes first (reviewer priority 1)

- [ ] T020 **#970** *(M, E.11)* Single-file: after a `ROLLBACK`, the file on disk must be valid before the call returns
      — a kill, or a second transaction closed, must not leave `Checksum mismatch for block 'table:t:data'`. Re-run
      both measured sequences (10 of 10 unreadable on 2.3.21) and pin them with a reopen in the test. Do this one
      first: #969 sits in the same undo path.
- [ ] T021 **#969** *(M, E.10)* Single-file: a table created inside a transaction joins it (or the statement is
      refused), and a failed `COMMIT`/`ROLLBACK` never leaves the connection silently inside the transaction. Test
      **with a reopen** (the open connection shows the right values).

## Phase 2 — Harness (guards every later fix)

- [ ] T010 **#983** *(M, reviewer priority 2)* Extend the SQLite oracle with statement sequences: `BEGIN`/`COMMIT`/`ROLLBACK`/`SAVEPOINT`/
      `ROLLBACK TO`, `CREATE TABLE`, `CREATE INDEX`, DML, `REOPEN`; compare the whole table and one indexed read after
      every step, and the error state; shorten a failing sequence and print seed + sequence. Fixed seeds in the
      default gate, new seeds nightly. Red proof: the four sequences of `spec.md` §5.2 (SC-002).
- [ ] T011 **#984** *(S–M, reviewer priority 3)* Add the 11 test projects CI never runs to the CI filter (or state "not covered by CI" in
      the package readme); remove the class-level `Performance` trait from `AsyncTests` and
      `BlockRegistryBatchingTests`; fix whatever the first full run reports.
- [ ] T012 **#985** *(M)* Run the shared corpus through the engine **and** the ADO.NET provider (and EF Core where it
      applies), compare the state after a failed statement, and add `audit-oracle-cases-matching.json` as a new
      `tests/Probes/Sqlite/` file (the 72 cases that already match). The 7 differing cases wait for Phase 3.
- [ ] T013 **#986** *(S)* Put the three appendix-G texts into the workflow: the acceptance block into the issue
      template, the sibling checklist into the fix rule (`.clinerules/00-bug-fix-duty.md`) with "answered in the commit
      message", the state checklist into the spec template; add the independent-session check to `AGENTS.md`; make
      the promise ledger name the test method and its failing case.
- [ ] T014 **#987** *(S)* One CI job with `TZ= Pacific/Auckland` and `LANG/LC_ALL=nl_NL.UTF-8` running the engine and
      EF Core suites (appendix G's YAML sketch); fix what it finds rather than excluding it.

## Phase 3 — The remaining measured behaviour differences (in this order)

- [ ] T022 **#972** *(S–M, E.1)* Directory: `ROLLBACK` restores the index entries with the row state; indexed read
      and scan agree after a rollback and after a reopen; sibling index kinds on the checklist.
- [ ] T023 **#975** *(M, E.12)* Directory: a transaction reads its own `UPDATE`/`DELETE` consistently through the
      scan, the aggregate and the keyed read; pin that single-file stays correct.
- [ ] T024 **#976** *(S, E.14)* Directory: `ORDER BY` is honoured when an index answers the `WHERE` (same answer as
      without the index, and independent of the number of selected columns); `DESC`, `LIMIT`/`OFFSET` rows too.
- [ ] T025 **#973** *(M, E.2)* `CASE` in the `WHERE` of `UPDATE`/`DELETE` matches the rows the `SELECT` matches, on
      both layouts; converge on `SqlWhereEvaluator`, do not add an evaluator.
- [ ] T026 **#974** *(M, E.3)* **First an owner decision** (D1: DDL joins the transaction, or D2: DDL is refused inside
      `BEGIN`), then the same answer on both layouts and the matching `CONFORMANCE.md` / manual sentence. Depends on
      T020/T021 if D1 is chosen.
- [ ] T027 **#977** *(S, E.4)* A dangling operator (`AND`, `OR`, …) is refused on both layouts with the same error
      shape; no statement runs up to the point the parser gave up; SQLite's reference rows decide.
- [ ] T028 **#978** *(S, E.5)* Directory: `CREATE UNIQUE INDEX` over existing duplicates is refused, and no index is
      left behind; after a successful unique index the key is enforced on both layouts.
- [ ] T029 **#980** *(M)* The pgwire SQLSTATE mapping: typed constraint exceptions in the engine and
      `23505`/`23502`/`23514`/`23503`/`42P01` in `BinaryProtocolHandler.ErrorCode`, on every path that reports a
      statement failure (the four call sites). Reference: PostgreSQL 18.
- [ ] T030 **#981** *(M)* A failed page-based scan or sort fails the statement; write the repro the review could not
      (fault injection). Both layouts, scan/aggregate/join/order paths.
- [ ] T031 **#982** *(S)* Documentation: the manual's ACID and `RecoveryManager` sentences, `DURABILITY.md:27`, the
      promise ledger P-003/P-009, `CONFORMANCE.md` row E; decide `RecoveryManager` (delete with its tests if the undo
      log replaces it) and note the `WalManager.LogWriteAsync` truncation trap. Comes with T026's decision.

## Phase 3b — #979 (E.13), owned by spec 013 / #932

- [ ] T035 **#979** *(S, E.13)* Directory: after `ROLLBACK`, a covering B-tree index (`INCLUDE`) returns the restored
      payload, not the rolled-back value; hash and single-file pinned correct. **Not worked by a session on the other
      spec-017 items** (claim rule: the owner of #932/spec 013 takes it; coordinate the rollback hook with T022).

## Phase 4 — Hygiene, weight

- [ ] T040 **#988** *(S per step, M total)* Nullability and hiding codes out of the root `NoWarn`, project by project;
      one version property; one solution file; one reference switch. Mechanical commits only.
- [ ] T041 **#990** *(S)* Move `Examples/Web/Orchardcore` out; no build/CI/solution reference left; the examples
      readme links to the new home.

## Phase 5 — Convergence (epic #989), gated on Phase 2

- [ ] T050 **#989 step 1** Predicate evaluator: route `SELECT` and DML on both layouts through `SqlWhereEvaluator`;
      the `WHERE` corpus green on both layouts; no new evaluator added.
- [ ] T051 **#989 step 2** Uniqueness: one key-enforcement path for `CREATE UNIQUE INDEX`, `ALTER TABLE … ADD UNIQUE`,
      `INSERT` and `UPDATE` (guarded by E.5's test).
- [ ] T052 **#989 step 3** DDL: one `CREATE`/`ALTER TABLE` implementation for both layouts.
- [ ] T053 **#989 step 4** Retire the token-based `SELECT` executor case by case as the tree executor covers it, with
      the routing guard in place until the end.
- [ ] T054 **#989 step 5** Replace the 27 `is SingleFileTable` downcasts with interface members as each behaviour moves.

## Dependencies

- **T010 (#983) and T012 (#985) before T050–T054 (#989).** The review says it explicitly: the convergence must not
  start before the oracle and the shared corpus exist.
- **T020 (#970) → T021 (#969) → T026 (#974, if D1)**: single-file transaction undo, in that order; the same path.
- **T022 (#972) → T035 (#979)**: the same rollback hook on the directory layout, plain index first.
- **T026 (#974) → T031 (#982)**: the manual sentence about DDL inside a transaction follows the decision.
- **T029 (#980) and T030 (#981) share the typed-exception work**; one session may carry both. T030's repro (fault
  injection) does not depend on T010.
- T011 (#984), T013 (#986), T014 (#987), T040 (#988), T041 (#990) are independent of Phase 3 and may run in any order
  after T010's generator shape is agreed (T011 adds suites that will use it).
- **Every Phase 1 and Phase 3 task closes only after its reviewer sequence is re-run in the closing session, with the version
  named** (`.clinerules/30-issue-closure.md`); a fix on `master` but unreleased keeps the issue open.

