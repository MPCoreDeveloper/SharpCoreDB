# Feature Specification: The outside review of 26 December 2026 — the open behaviour differences, the error surface and the harness gaps

**Feature Branch**: `[017-outside-review-2026-12]`

**Created**: 2026-12-26

**Status**: **Plan and issues only — no product code in this delivery** (owner instruction, 2026-12-26). Every fix is an
open GitHub issue; nothing in `src/` or `tests/` is changed by this spec.

**Input**: User description: "ik heb deze informatie gekregen over sharpcoredb, ik wil dat je geen code schrijft alleen
specs aanmaak en eventueel issues met bug en/of prio en deze op github post … het gaat om dit project waar nu ook al
een andere agent aan werkt (t-sql) … ik wil nie dat jullie elkaar in de weg zitten"

**Source of the findings**: the outside review of 25/26 December 2026 by `YBazanPro` (audit at `eef5ae81`, revised on
26 December for **2.3.21** and `master` at `54eeda2a`). Every statement in §1 is the review's measurement, not this
session's; the file:line references were re-checked on `master` at `dfc6e5c0` and are marked where they were not.

**Attachments of the review** (in the review package, not in this repository): `report.md` (the review, 1,015 lines),
`audit-oracle-cases-matching.json` (72 SQLite-oracle cases that already match on both layouts — safe to add to
`tests/Probes/Sqlite/`), `audit-oracle-cases-differing.json` (the 7 that differ — **do not** add that file before the
fixes: the oracle loads every file in the folder and CI would turn red), `sequence-oracle-prototype.cs` (the random
statement-sequence probe of report §5.2).

**The cover email** (the PDF of the package: `SharpCoreDB_ some leads for the project and its harness.pdf` — Yannick
Bazan to `posseth-software@outlook.com`, 26 December 2026 14:43, attachments `report.md`, the prototype and the two JSON
files; read 2026-12-26, text extracted — the only image is a 72×72 sender avatar). It carries no finding that is not in
`report.md`; it states the reviewer's own priority in its words — "if you only have time for three things": **1.** fix
the two single-file data-loss problems, *with tests that reopen the file*; **2.** let the seeded generator also produce
transactions, DDL and reopens and compare with SQLite after every step; **3.** run the other 11 test projects in CI.
It also names "two cheaper habits": a short **state checklist** for each new feature (after a rollback, after a reopen,
inside its own transaction) and a **fresh agent session** that tries to break a feature before it is called done. All
of it is in this set: **#969/#970** (1), **#983** (2), **#984** (3), **#986** (the two habits). The phase order of
`plan.md` follows the email: the two data-loss fixes first, then the harness.

**Issues**: epic **#971**; children **#972** (E.1), **#973** (E.2), **#974** (E.3), **#975** (E.12), **#976** (E.14),
**#977** (E.4), **#978** (E.5), **#979** (E.13), **#980** (pgwire SQLSTATE), **#981** (swallowed scan/sort failures),
**#982** (documentation claims), **#983** (sequence oracle), **#984** (CI test projects), **#985** (shared provider
corpus), **#986** (acceptance block, state checklist, sibling checklist, fresh session), **#987** (CI locale job),
**#988** (mechanical hygiene), **#989** (epic: converge the duplicated logic), **#990** (move the OrchardCore example).
Pre-existing and labelled in this delivery: **#969** (E.10) and **#970** (E.11) — `bug`, `priority:p1`, commented
with a link to this spec.

## 1. What is open (findings, measured, with the issue that owns the fix)

The review's own state table: E.0 (a killed transaction left its writes) is fixed in 2.3.20; E.6 (EF Core date/time
types), E.7/E.8 (`MultiWriter`: lost table, `ROLLBACK` without effect) and E.9 (a random kill destroyed or half-applied
data) are fixed in 2.3.20/2.3.21. **Everything below is open**; E.1–E.5 are unchanged on 2.3.21, E.10–E.14 are new on
2.3.20/2.3.21.

### 1.1 Behaviour differences (base table `t(id INTEGER PRIMARY KEY, a TEXT, n INTEGER)`, rows `(1,'x',10) (2,'y',20) (3,'z',30)`; reference: live SQLite 3.x)

| # | Layout | Statement sequence | SharpCoreDB | Reference | Issue |
|---|---|---|---|---|---|
| E.10 | single-file | `BEGIN; CREATE TABLE u(id INTEGER PRIMARY KEY); ROLLBACK`, then `UPDATE` + `INSERT`, then **reopen** | `ROLLBACK`/`COMMIT` fail; later writes report success but are **gone after the reopen** (sum 10, not 27) | sum 27 | #969 |
| E.11 | single-file | `BEGIN; UPDATE; ROLLBACK;` then a kill — or `BEGIN; UPDATE;` then close | next open: `Checksum mismatch for block 'table:t:data'` (10 of 10 runs on 2.3.21) | readable | #970 |
| E.1 | directory | `CREATE INDEX ix ON t(a); BEGIN; UPDATE t SET a='chg' WHERE id=1; ROLLBACK;` then `SELECT id FROM t WHERE a='x'` | no rows — the index is left stale (the row is restored) | `1` | #972 |
| E.2 | both | `DELETE FROM t WHERE CASE WHEN n > 15 THEN 1 ELSE 0 END = 1` | accepted, **deletes nothing** (same in `UPDATE`); the same predicate in a `SELECT` returns 2 and 3 | deletes 2, 3 | #973 |
| E.3 | both | `BEGIN; DROP TABLE t; ROLLBACK;` / `BEGIN; CREATE TABLE u(...); ROLLBACK;` | the table stays gone / the new table stays | restored / gone | #974 |
| E.12 | directory | `BEGIN; UPDATE t SET n=0 WHERE id=1; SELECT id,a,n FROM t` (and `SUM(n)`) | the scan and the aggregate see the **old** value; the keyed read sees the new one; own `INSERT` visible | `0` | #975 |
| E.14 | directory | `CREATE INDEX ix ON t(n)`; rows `(9,'q',7)` then `(5,'q',7)`; `SELECT id FROM t WHERE n=7 ORDER BY id` | `9, 5` — `ORDER BY` ignored when the index answers the `WHERE` | `5, 9` | #976 |
| E.4 | both | `DELETE FROM t WHERE n > 15 AND` | accepted; directory deletes 2 rows, single-file deletes none | syntax error, nothing deleted | #977 |
| E.5 | directory | rows `(1,'x',10)`, `(2,'x',20)`; `CREATE UNIQUE INDEX ux ON t(a)` | succeeds, both rows stay | error; single-file refuses | #978 |
| E.13 | directory | `CREATE INDEX ix ON t(a) USING BTREE INCLUDE (n); BEGIN; UPDATE t SET n=0 WHERE id=1; ROLLBACK; SELECT n FROM t WHERE a BETWEEN 'w' AND 'xx'` | returns the rolled-back `n = 0` until a reopen (on `master` at `54eeda2a`, unreleased) | `10, 20` | #979 (**owned by spec 013 / #932**, see §6) |

### 1.2 The error surface (report §1.5, recommendation 4)

| Item | Today | Issue |
|---|---|---|
| PostgreSQL wire error codes | `ErrorCode` (`src/SharpCoreDB.Server.Core/BinaryProtocolHandler.cs:731-741`) maps three exception types to `55P03`/`40001` and **everything else to `42601`** — a duplicate key (`23505`), `NOT NULL` (`23502`), `CHECK` (`23514`), foreign key (`23503`) and a missing table (`42P01`) all read as syntax errors (measured with Npgsql against PostgreSQL 18 on `f9431b82`; re-read, not re-run, on 2.3.21) | #980 |
| Swallowed failures (read in the code, not run) | `Table.PageBasedScan.cs:84` skips an undecodable record and `:98` returns what it has ("logged only in Debug"); `Table.QueryHelpers.cs:360-362` — `// If sorting fails, return unsorted` | #981 |

### 1.3 The harness (report §5.2, recommendations 2, 3, 5, 6, 7, 9)

| Item | Today | Issue |
|---|---|---|
| Statement sequences | the oracle draws rows and **statements**, never `BEGIN`/`COMMIT`/`ROLLBACK`/`DDL`/reopen; the review's prototype found E.10, E.11, E.12, E.14 within 12 s per layout; one fixed seed | #983 |
| CI coverage | CI runs **6 of 17** test projects (11,753 tests); 11 projects with 626 test methods covering published packages are never run; `AsyncTests.cs:9` and `BlockRegistryBatchingTests.cs:22` carry `[Trait("Category","Performance")]`, so correctness tests of the async API never run | #984 |
| One corpus, every path | no corpus runs the same statement through engine, ADO.NET, EF Core, linq2db and the wire; the review's 72 matching cases are ready to add | #985 |
| The rules | acceptance lists say what should work, not what must never happen; a feature is not crossed with the existing states (E.13); the same session that writes the change judges it; the definition of done ends on Sonar; the promise ledger proves a class exists, not what it proves ("ACID transactions" reads **Proven** while #969/#970 are open) | #986 |
| Time zone and culture | no test and no workflow sets a time zone (a UTC `DateTime` EF Core shift had just been reported and fixed); culture is set explicitly in 7 files | #987 |

### 1.4 Documentation (report §4 — three claims do not hold)

`docs/manual/database.md:50` "Full ACID: …" and `:53` "Crash recovery verified by dedicated test suites
(`RecoveryManager`)" — with #969/#970 open, and no code in `src` constructs `RecoveryManager` (only the class itself and
the comment `// Recovery manager will handle this` at `WalManager.cs:536`; 2.3.20/2.3.21 undo with their own undo log);
`docs/server/DURABILITY.md:27` "replays what was committed"; `docs/quality/PROMISE_LEDGER.md:32,38` (P-003, P-009 marked
**Proven**); `CONFORMANCE.md` row E lists no open transaction gap. → **#982**

### 1.5 Hygiene and weight (report §2.3, recommendations 8, 10, 11)

Root `Directory.Build.props:22-30` puts `CS8625`, `CS8602`, `CS8604`, `CS8601`, `CS8629`, `CS0108`, `CS0114` (and more)
in `<NoWarn>` for every project; `SharpCoreDB.sln` has 58 projects and `SharpCoreDB.slnx` 61, each with projects the
other lacks; three names for one reference switch; the version is written 28 times; `Examples/Web/Orchardcore` is 2,502
of 5,426 tracked files. → **#988**, **#990**; the structural item (two implementations of most behaviour, seven `WHERE`
evaluators, two `SELECT` executors) → **#989**

## 2. Requirements

- **FR-001** Every open behaviour difference in §1.1 has its own issue with a SQLite reference row, an invariant list
  and a state checklist (`contracts/acceptance-matrix.md`), and is closed only by a test that was **red before** the
  change and by re-running the reviewer's sequence **with a reopen** on both storage layouts.
- **FR-002** No fix may weaken a guarantee (no disabling encryption, no trading durability, no editing a test until it
  passes — `AGENTS.md`) and no fix may add an eighth `WHERE` evaluator or a third `SELECT` executor.
- **FR-003** After the fixes, a statement and its failed form leave the same state on both layouts, and the two layouts
  answer the same statement the same way (E.4, E.5, E.2, E.3 are layout-disagreement findings).
- **FR-004** The engine refuses what it cannot parse in full instead of executing a prefix (E.4).
- **FR-005** A failed read or sort fails the statement; it never returns fewer rows or rows in an unrelated order (#981).
- **FR-006** The pgwire endpoint reports the SQLSTATE a PostgreSQL client expects for a constraint violation and a
  missing table (#980), and every wire path that reports a statement failure uses the same mapping.
- **FR-007** The SQLite oracle gains statement sequences (transactions, DDL, reopen), compares after every step,
  shortens a failing sequence, and runs fixed seeds in the gate and new seeds nightly (#983).
- **FR-008** CI runs every test project that ships a package, or the package readme says it is not covered; the two
  correctness classes behind the `Performance` trait run in the gate (#984).
- **FR-009** One shared corpus runs each case through the engine and the ADO.NET provider (and EF Core where it
  applies), compares the state after a failed statement, and includes the 72 matching cases; the 7 differing cases are
  not added before their fixes (#985).
- **FR-010** The acceptance block, the state checklist and the sibling checklist are part of the workflow (issue
  template, fix rule, definition of done) and the independent-session check is written into `AGENTS.md` (#986).
- **FR-011** Documentation describes what the engine does today: the manual's ACID and `RecoveryManager` sentences,
  `DURABILITY.md:27`, the promise ledger's P-003/P-009 and `CONFORMANCE.md` row E are corrected or annotated (#982).
- **FR-012** One CI job runs the gate in a non-UTC time zone and a non-English culture (#987).
- **FR-013** `Directory.Build.props` stops muting the nullability codes repository-wide, and the version, the solution
  file and the reference switch each exist once (#988); the OrchardCore example leaves the repository (#990).
- **FR-014** The duplicated per-layout behaviour is converged one behaviour at a time, behind the oracle — and **not
  before** #983 and #985 exist (#989).

## 3. Out of scope

- **Performance.** The review ran no benchmark and says nothing about the performance claims; nothing here is a
  performance target, and no change may be justified by a number it did not measure.
- **Security.** No security review was done; none of these findings is a security finding.
- **The T-SQL, EF Core 11, SQL·JSON and DiskANN work** (specs 013–016, epics #943, #951, #959, #968).
- **Closing #969/#970.** They keep their own bodies and discussion; this spec links, labels and adds the acceptance
  contract.
- **The review's "verified as fixed" items** (E.0, E.6–E.9) — they are context, not work.

## 4. Success criteria

- **SC-001** `audit-oracle-cases-differing.json` (7 cases) runs green in the SQLite oracle, and its content is merged
  into the corpus (the 72 matching cases plus the 7 fixed ones).
- **SC-002** The four shortened sequences of report §5.2 are reproduced by the new generator on a pre-fix build and
  pass after the fixes (#983).
- **SC-003** Every child issue has a named test (or a named checklist row) and the re-run evidence in its closing
  comment; a closed issue whose reviewer case was not re-run in the closing session is not closed
  (`.clinerules/30-issue-closure.md`).
- **SC-004** `CONFORMANCE.md`, `docs/manual/database.md`, `docs/server/DURABILITY.md` and the promise ledger contain no
  claim contradicted by an open finding.
- **SC-005** The CI gate runs every package-bearing test project; the two mis-tagged classes run in the gate.
- **SC-006** No issue in this set changes a file owned by specs 013–016 (`Services/SqlParser.TSql*.cs`, `Tsql*Tests.cs`,
  the probe corpora of those specs) except #979, which is that owner's to take.

## 5. Decisions

- **D1** One issue per finding; the measurement (version, layout, statement sequence, expected) is in the issue body,
  not only in this spec.
- **D2** The reference is the live SQLite oracle (3.x) for the SQL findings and PostgreSQL 18 for the SQLSTATE table —
  not a hand-written expectation.
- **D3** The review's appendix-G texts (acceptance block, state checklist, sibling checklist) are adopted verbatim as
  the issue template of this set; they are the review's proposal, so they stay attributable.
- **D4** E.13 (#979) is filed but **not** worked by a session on the other spec-017 items: it lives in the
  covering-index code of specs 012/013.
- **D5** The review's figures are quoted as measured (2.3.21, `54eeda2a`, `dfc6e5c0`); no figure is re-derived here.
- **D6** `audit-oracle-cases-matching.json` may be added as-is (#985); `audit-oracle-cases-differing.json` must wait
  for the fixes (#983/#985 note the gate).
- **D7** Documentation is corrected in one issue (#982) rather than per finding, because the same sentences serve
  several findings.
- **D8** Priorities follow the review's effect-over-cost order: bug p1 for silent data or wrong answers on the default
  statement sequences (E.1, E.2, E.3, E.10, E.11, E.12, E.14), p2 for the rest of the measured differences and the
  error surface, p1 for the two harness items that guard everything else (sequence oracle, CI coverage).

## 6. Coordination with the other work in this repository

At the time of writing, a **T-SQL session** is working spec 013 / epic #943 (issues #934–#942) with uncommitted changes
in `src/SharpCoreDB/Services/SqlParser.TSql.Catalog.cs` and `tests/SharpCoreDB.Tests/TsqlIndexCatalogTests.cs`. Specs
014 (EF Core 11), 015 (SQL·JSON) and 016 (DiskANN) are planning-only with open epic issues.

- **Boundary**: nothing in this spec touches `Services/SqlParser.TSql*.cs`, the `Tsql*` test classes or the
  `tests/Probes/Tsql|Postgres` corpora. The findings here are engine behaviours (transactions, DML predicates, index
  maintenance, `ORDER BY`, error mapping), not dialect work.
- **The one overlap is #979 (E.13)**: the covering-index code it lives in belongs to #932 / spec 012 / spec 013. The
  issue is filed with an ownership note and stays unclaimed by this set.
- **Claim rule**: one issue, one session — claim with a comment before starting, so two sessions never work the same
  issue (the #943/#934–#942 tracker shows that convention already).
- **The oracle files** (`tests/Probes/Sqlite/*.json`) are shared with spec 013's `DialectProbeTestRunner` work: adding
  a new file (#985) must not rename or restructure the existing ones.
- **`git`**: this delivery adds only `specs/017-outside-review-2026-12/**`; it does not commit, amend or rebase any
  other working-tree change.

## 7. Assumptions

- The review's measurements are taken as stated; this session re-verified only what it could without writing code
  (docs text, `NoWarn` lines, traits, `ErrorCode`, the `catch` sites, the tracker).
- The 2.3.21 package and `master` at `54eeda2a` behave the same on E.1–E.5 and E.10–E.14 (the review measured exactly
  that); the commits since `54eeda2a` (`f6b15fa7`, `908c58c5`, `dfc6e5c0`) are docs and T-SQL index/catalog work.
- `SharpCoreDB.CI.slnf`, `global.json` and the version metadata are not touched by any task in `tasks.md`.

## 8. References

- The review: `report.md` (§1 architecture, §2 organisation, §3 tests, §4 features/docs/CI/releases, §5 harness, §6 how
  issues get resolved, §7 recommendations 1–11, appendix E behaviour differences, appendix G paste-ready texts).
- `contracts/acceptance-matrix.md` — invariants, reference rows, state checklist and sibling checklist per finding.
- `plan.md` — phases, ownership and the file-level impact map. `tasks.md` — the task list per issue.
- `checklists/requirements.md` — the quality checklist of this spec.
- Repository rules: `AGENTS.md` (policy, working rules, issue closure), `.clinerules/00-bug-fix-duty.md`,
  `.clinerules/30-issue-closure.md`, `.clinerules/40-definition-of-done.md`.
- Siblings: `specs/012-covering-index-payload/`, `specs/013-tsql-parity-indexes-syntax/` (E.13's owner),
  `specs/014-efcore-11-features/`, `specs/015-sql-json/`, `specs/016-diskann-in-the-engine/`.




