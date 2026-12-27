# Tasks: T-SQL parity for indexes and syntax (epic #943)

**Feature**: `specs/013-tsql-parity-indexes-syntax` | **Created**: 2026-12-26

**Status**: **complete — epic #943 closed 2026-12-26, and its last open item (#936 phase 2, T012) finished 2026-12-27.**
Every task below is ticked; T032 carries the SC-1..SC-6 numbers.
**Done:** Phase 1 (T001–T004); Phase 2 (#935: T005, T006, T008–T010);
Phase 3 — T011 (#936 phase 1: filtered index refused), T013, T014 (#934), T015 (#939), T016 (#937 passes 1–3), T018;
Phase 4 — T019, T020, T021 (#940: the `SET` matrix, `USE`, `SET IDENTITY_INSERT` statement **and** INSERT side, commits
`734d1daa`, `0e2e2d7c`, `9c8c46d2`); Phase 5 — T023–T025 (#941: `N'…'`, `SELECT … INTO`, `CROSS`/`OUTER APPLY`,
`TOP n PERCENT`, `TOP n WITH TIES`, `UPDATE`/`DELETE TOP (n)` and the token-level `TOP` rewrite, commits `887686b0`,
`e37bd0e1`, `814fbd8a`, `cf8594b5`, `8c02dc8c`), T026 (#938 hints, `b70acd2c`); Phase 6 — T028–T030 (#942 functions,
`ad2fca81`); Phase 7 — T031 (docs), T033 (live probe run) and **T007/T017/T033 with a live SQL Server 2022 container**:
90 probe cases in `tests/Probes/Tsql/`, every `expected` row and `error` substring produced by SQL Server 2022,
`pwsh scripts/run-tsql-probe.ps1` → `T-SQL probes passed: 90 case(s) against mcr.microsoft.com/mssql/server:2022-latest`,
`TsqlDifferentialProbeTests` green on both layouts (commit `eefe9aed`).
**Issues closed:** #934, #935, #937, #938, #939, #940, #941, #942, the epic #943 and — after the owner reversed the
decision on 2026-12-27 — **#936** with both phases (phase 1 the refusal in `0ba2c53e`, phase 2 the real filtered index,
T012). Nothing is open on this epic.
**Outside the plan, from the outside review of 26 December 2026 (spec 017), this session also fixed #979 (E.13) and
#972 (E.1): directory index entries and covering payloads are rebuilt after `ROLLBACK`
(`Table.RebuildIndexesAfterRollback`, commits `53c5eb84` and `dda67e64`).**

## Phase 1 — Plan and issues (done, no product code)

- [x] T001 Read the SQLite oracle harness (`SqliteSyntaxOracleTests`, `SqliteOracleHarness`), the PostgreSQL probe
  (`PostgresDifferentialProbeTests`, `run-postgres-probe.ps1`) and the T-SQL probe
  (`TsqlDifferentialProbeTests`, `DialectProbeTestRunner`, `tests/Probes/Tsql/probes.json`) and record the capability
  difference (spec §1).
- [x] T002 Read the T-SQL profile sources (`SqlParser.TSql*.cs`, `TsqlSqlFunctions.cs`, `TsqlBatchSplitter.cs`,
  `SqlErrors.cs`, `CreateIndexInclude.cs`, `SqlParser.DDL.cs` index paths, `DatabaseExtensions.cs` single-file index
  DDL, `IndexCatalog.cs`, `DatabaseCatalogDto.cs`) and record each gap with file and line (spec §1.1).
- [x] T003 Write `specs/013-tsql-parity-indexes-syntax/spec.md`, `plan.md`, `tasks.md`, `data-model.md`,
  `contracts/tsql-index-syntax.md`, `quickstart.md` and `checklists/requirements.md`.
- [x] T004 Open the child issues (#934–#942) with context, proposal, acceptance and references, and the epic #943 that
  links them, states the measurable parity bar (SC-1..SC-6) and the binding decisions (D1..D12).

## Phase 2 — Harness (issue #935, blocks every corpus task)

- [x] T005 Extend `DialectProbeTestRunner` with the optional case fields `error`, `reopen`, `profiles`, `layouts`,
  `compareError`; run every case on directory and single-file with a fresh database per (case, layout).
  **Done 2026-12-26:** the runner reads a file or a folder, runs every case on both layouts, compares `error`
  substrings, reopens on `reopen`, and names file/case/profile/layout in each failure;
  `tests/SharpCoreDB.Tests/DialectProbeTestRunnerTests.cs` pins the harness itself (5 cases, green).
- [x] T006 Split the T-SQL corpus into `01-indexes.json`, `02-ddl-constraints.json`, `03-query-syntax.json`,
  `04-functions.json`, `05-errors-and-refusals.json`; move the 11 existing cases.
  **Done 2026-12-26** for 02–05 (11 cases moved, plus a `reopen` case and three error-wording cases = 13);
  `01-indexes.json` waits for SQL Server-verified index cases (with #937/#939).
- [x] T007 Add the expected-error cases for the statements whose current behaviour is unpinned (`PRIMARY KEY CLUSTERED`,
  `WITH (NOLOCK)`, `SET NOCOUNT ON`, `ALTER INDEX …`, `DROP INDEX ix ON t`, `TOP n PERCENT`, `N'…'`, `LEN('abc  ')`,
  `CONVERT(…, 120)`) and verify each expectation against SQL Server 2022. **Partially done 2026-12-26:** the three
  error cases in `05-errors-and-refusals.json` (`Invalid object name 'missing'.`, `Invalid column name 'nope'.`,
  `Invalid column name 'rowid'.`, SQL Server's wording already pinned by `TsqlProfileTests`); the unpinned statements
  need a live SQL Server 2022 run (`pwsh scripts/run-tsql-probe.ps1`, Docker) to record their expectations.
  **Done 2026-12-26 with a live SQL Server 2022 container (Docker 29.1.3):** the corpus now carries **90** cases —
  `01-indexes.json` (13), `02-ddl-constraints.json` (11), `03-query-syntax.json` (20), `04-functions.json` (35),
  `05-errors-and-refusals.json` (11) — and **every `expected` row and every `error` substring was produced by running
  the same batch on SQL Server 2022**; `pwsh scripts/run-tsql-probe.ps1` → `T-SQL probes passed: 90 case(s) against
  mcr.microsoft.com/mssql/server:2022-latest`, and `TsqlDifferentialProbeTests` passes all 90 on directory and
  single-file. `PRIMARY KEY CLUSTERED`, `WITH (NOLOCK)`, `SET NOCOUNT ON`, `ALTER INDEX …`, `DROP INDEX ix ON t`,
  `TOP n PERCENT`, `N'…'`, `LEN('abc  ')`, `CONVERT(…, 120)` are all pinned in the corpus.
- [x] T008 Refusal matrix (spec 010 §4.2, FR-2): one case per foreign construct in `05-errors-and-refusals.json`, and
  the documented-superset rows written down explicitly. **Done 2026-12-26:** `Services/TsqlForeignSyntax.cs` refuses
  `LIMIT`, `RETURNING`, `ON CONFLICT`, `ILIKE`, `::`, `AUTOINCREMENT` and `PRAGMA` by name under `TSql` (called from
  `PreprocessTSqlSql` before the OUTPUT rewrite, and from the single-file DDL/DML and schema-pragma shortcuts);
  `tests/SharpCoreDB.Tests/TsqlForeignSyntaxRefusalTests.cs` — 17 cases (7 refusals × 2 layouts + the T-SQL spellings
  beside them + literal/bracketed guards + Native still accepting LIMIT/PRAGMA), **red 14/17 before, 17/17 green
  after**. The refusals are pinned by that xunit class rather than by `05-errors-and-refusals.json`: their expected
  text is the engine's refusal wording, while the probe corpus records SQL Server's own messages (its 3 error cases).
- [x] T009 `tests/Probes/Tsql/README.md`; extend `scripts/run-tsql-probe.ps1` to assert `error` cases.
  **Done 2026-12-26:** README written; the script loads every `*.json` in the folder and asserts an `error` case by
  SQL Server's exit code and message substring.
- [x] T010 Red proof and wider suite for #935; `docs/CHANGELOG.md` entry. **Done 2026-12-26:** harness proof is the
  runner's own class (5/5) plus the probe classes (`TsqlDifferentialProbeTests` 13 cases × 2 layouts,
  `PostgresDifferentialProbeTests`); the refusal matrix red proof is 14/17 failing before `TsqlForeignSyntax`;
  **full default suite** (CI filter): **10173 total, 0 failed, 1 skipped**; `docs/CHANGELOG.md` entries added (harness
  and refusal matrix). Still open for #935: T007's live-SQL-Server expectations and the corpus growth to ≥ 30 cases.

## Phase 3 — Indexes (issues #936, #934, #939, #937)

- [x] T011 [US1] #936 Phase 1: `CreateIndexInclude` refuses `WHERE` in `CREATE INDEX` on both layouts and under
  `Sqlite`; probe case for the unique-filtered case.
  **Done 2026-12-26:** refusal is profile-independent (`CreateIndexInclude.FilteredIndexNotSupported`, both callers pass
  the index name); red proof 12/12 failed before the change, 12/12 green after
  (`tests/SharpCoreDB.Tests/Schema/FilteredIndexRefusalTests.cs`: three layouts, three dialect profiles, reopen, plus
  the guard that an unfiltered `INCLUDE` index still works, plus the legacy-definition `partial = 0` row);
  `SqlPragma.Indexes` reports `partial = 0` for every index; `SqliteSchemaIntrospectionTests` lost the case that
  asserted `partial = 1` for a filtered index; `docs/CHANGELOG.md` `### Fixed`. Probe case stays with #935 (the T-SQL
  probe harness has no expected-error field yet). Suites after the change: `FilteredIndexRefusalTests` 15/15,
  `CreateIndexIncludeClauseTests` 23/23, `SqliteSchemaIntrospectionTests` 208/208. **Full default suite** (CI filter,
  2026-12-26): **10125 total, 2 failed, 1 skipped** — both failures were `PromiseLedgerTests` on README drift committed
  in `7bc49e42` (the DiskANN README bullet vs ledger row P-005), unrelated to this change; fixed in the same session
  (P-005 quotes the new bullet, `DiskAnnIndexTests` added as proof) and the gate re-run **2/2 green**.
- [x] T012 [US1] #936 Phase 2: `PersistedIndexDto.Filter`, filter-aware uniqueness on both layouts,
  `sys.indexes.has_filter`/`filter_definition`.
  **Done 2026-12-27 — the earlier "not taken" decision was reversed by the owner, with performance as the condition
  ("zero cost when unused").** `CreateIndexInclude.ReadTrailingClauses` now reads the `WHERE` predicate instead of
  refusing it (`ReadFilterPredicate`: up to the next top-level `WITH (`, `ON <name>`, `;` or the end, skipping string
  literals and parenthesised sub-expressions), and both callers store it in `PersistedIndexDto.Filter` (additive JSON).
  A filtered **non-unique** index is metadata only: the engine index still holds every row, so a lookup answers a
  superset and writes pay nothing. A filtered **`UNIQUE`** index registers a **non-unique** engine index — so
  `HashIndex._isUnique` never refuses a row the predicate excludes — and enforces uniqueness over the matching rows:
  directory layout `Table.UniqueKeys.ValidateFilteredUniqueValues` + `ValidateFilteredKeyChanges` (insert, batch, update
  end-state), single-file `UniqueKeySet.Filter` with `Covers` at every enforcement point (insert, batch, update,
  `INSERT OR IGNORE`/`REPLACE`, `ON CONFLICT`, `IndexRow`/`UnindexRow`), and `VerifyUniqueIndexCanBeCreated(columns,
  filter)` on both. Candidates come from the hash-index bucket (`FindCompositeKeyHolders`), never a scan; the predicate is
  the engine's own evaluator (`SqlWhereEvaluator` / `EvaluateCondition`, memoized per predicate text).
  `sys.indexes` emits `has_filter` and `filter_definition` from the definition.
  **Performance:** every new check opens with a `Count > 0` test on an empty list, so a table without a filtered index
  runs exactly the code it ran before; `UpdateTouchesKeyColumns` returns early only when a filtered unique definition
  exists; the hash/B-tree paths and `INCLUDE` covering payloads are untouched.
  Tests: `FilteredIndexTests` **23/23** (three layouts × insert, update into and out of the predicate, composite, reopen,
  the refusal over existing rows, whole-predicate parsing, the unfiltered `INCLUDE` guard; `sys.indexes` on both
  layouts); probe cases `filtered-index-sys-indexes`, `filtered-index-allows-multiple-nulls`,
  `filtered-index-refuses-duplicate-inside-predicate` in `tests/Probes/Tsql/01-indexes.json` (corpus 90 → 93), expected
  rows and message from a live SQL Server 2022. `FilteredIndexRefusalTests` deleted with the refusal it pinned.
  *Superseded note (2026-12-26): phase 2 was declined because the single-column `UNIQUE` enforcement lives inside
  `HashIndex` (no SQL evaluator) and a predicate would have to reach every write path — the design that avoids that is
  the one implemented above.*
- [x] T013 [US2] #934: `DROP INDEX ix ON table` validates the table under `TSql` (both layouts); `ALTER INDEX …
  REBUILD|REORGANIZE` accepted as a no-op; `DISABLE`/`REENABLE`/`SET ( … )` refused.
  **Done 2026-12-26:** shared `Services/IndexMaintenanceSql.cs` (reader + refusals) for the parser path
  (`SqlParser.ExecuteDropIndex`, `SqlParser.ExecuteAlterIndex`, dispatch case `("ALTER","INDEX")`) and the single-file
  path (`DatabaseExtensions.ExecuteDropIndexInternal`, `ExecuteAlterIndexInternal`, dispatch `ALTER INDEX`);
  `tests/SharpCoreDB.Tests/Schema/IndexMaintenanceSyntaxTests.cs` — 14 cases, **red 11/14 before, 14/14 green after**;
  `FilteredIndexRefusalTests` 15/15, `CreateIndexIncludeClauseTests` 23/23. `ALTER INDEX` is accepted in every profile
  (a documented no-op is a superset, not a foreign dialect answer); the `ON` table validation is T-SQL-only as the issue
  scopes it, and the other profiles keep the SQLite/ANSI `DROP INDEX ix` search.
- [x] T014 [US2] #934: `CREATE INDEX` `WITH ( … )` option allow-list and `ON [filegroup]`; unknown option refused by
  name; `DROP_EXISTING = ON` decided and pinned; `ON ps(col)` refused.
  **Done 2026-12-26:** `CreateIndexInclude.IndexOptionNames` allow-list (13 options), `WithOptionNotSupported`,
  `ReadWithOptionList` and `ReadStorageTarget` in the shared reader; `DROP_EXISTING = ON` drops the declared definition
  before the new one is registered on both layouts; `tests/SharpCoreDB.Tests/Schema/CreateIndexOptionClauseTests.cs` —
  12 cases, **red 6/12 before, 12/12 green after**; `IndexMaintenanceSyntaxTests` 14/14, `FilteredIndexRefusalTests`
  15/15 after the change.
- [x] T015 [US1] #939: `PRIMARY KEY [NON]CLUSTERED`, `UNIQUE [NON]CLUSTERED`, per-column `ASC`/`DESC` and the
  `WITH ( … ) ON [PRIMARY]` tail in `CREATE TABLE`/`ALTER TABLE`, both layouts; declared constraint name reported.
  **Pass 1 (CREATE TABLE) done 2026-12-26:** shared `Services/TableConstraintClause.Normalize` reduces a T-SQL
  `PRIMARY KEY [NON]CLUSTERED (cols… [ASC|DESC]) [WITH (…)] [ON [filegroup]]` / `UNIQUE [NON]CLUSTERED (… [WITH (…)]
  [ON [PRIMARY]]]` definition to the canonical `PRIMARY KEY (cols…)` / `UNIQUE (cols…)` the readers already understand
  (quote- and paren-aware; a column `UNIQUE VARCHAR(10)` is left alone), called in `SqlParser.DDL.cs` after
  `StripConstraintName` and in `DatabaseExtensions.ExecuteCreateTableInternal` after `StripSingleFileConstraintName`.
  **Pass 2 (`ALTER TABLE ADD`) done 2026-12-26:** the same reduction in `TableKeyAlterations.TryRead` after the
  optional `CONSTRAINT name`, so `ALTER TABLE [Orders] ADD CONSTRAINT [PK_Orders] PRIMARY KEY CLUSTERED ([Id] ASC)
  WITH (…) ON [PRIMARY]` and `ADD CONSTRAINT [UQ_Pairs] UNIQUE NONCLUSTERED ([Tenant] ASC, [Seq] DESC)` are read on
  both layouts; a second primary key stays refused (existing message — SQL Server's own wording for it needs a live
  run, see T033).
  `tests/SharpCoreDB.Tests/TsqlKeyConstraintSyntaxTests.cs` — 12 cases (6 × both layouts: SSMS-shaped named PK/UQ
  enforced + reported under their declared names, column-level `PRIMARY KEY CLUSTERED`/`UNIQUE NONCLUSTERED`,
  composite `([Tenant] ASC, [Seq] DESC)` incl. drop + recreate from the stored DDL, unnamed `PRIMARY KEY CLUSTERED` +
  `UNIQUE NONCLUSTERED`, `ALTER TABLE … ADD` PK + UNIQUE with the storage tail, `ALTER TABLE … ADD` composite UNIQUE with
  sort directions), **red 6/8 for pass 1, red 4/12 for pass 2, 12/12 green after**; `FullyQualifiedName~Constraint`
  216/216; full default suite **10181 total, 0 failed, 1 skipped** after pass 1 and **10185 total, 0 failed, 1 skipped**
  after pass 2.
- [x] T016 [US3] #937: `sys.indexes` from `IndexCatalog.DescribeWithKey` (SQL Server vocabulary, PK row, heap row),
  `sys.index_columns` (`key_ordinal`, `is_included_column`), `sys.key_constraints`, `sp_helpindex`,
  `OBJECT_NAME`/`COL_NAME`. **Pass 1 done 2026-12-26:** new `IndexCatalog.DistinctDefinitions` (name, leading column,
  kind, unique, primary key — the row set `information_schema.indexes` already reads);
  `BuildTsqlIndexRows` rewritten to SQL Server's shape (key index `index_id` 1 / `type` 1 / `CLUSTERED` /
  `is_primary_key` 1, declared indexes from `index_id` 2 / `NONCLUSTERED`, the `index_id` 0 `HEAP` row with a NULL name
  for a keyless table — the hidden `_rowid` is not an index row — plus `is_unique_constraint`, `has_filter`,
  `filter_definition`, `is_disabled`, `fill_factor`); `OBJECT_NAME` / `COL_NAME` added to `TsqlSqlFunctions` over
  `GetTsqlObjectName` / `GetTsqlColumnName`; a row-level expression now reaches the profile functions, so
  `WHERE object_id = OBJECT_ID('t')` no longer fails with `no such function: OBJECT_ID`
  (`SqlParser.DML.cs` `EvalFallback`). `tests/SharpCoreDB.Tests/TsqlIndexCatalogTests.cs` — 6 cases, **red 6/6
  before, 6/6 green after**; `TsqlPhase4CompletionTests` updated for the new PK row (`["id", "idx_t_name"]`); all
  `~Tsql*` classes 53/53. **Pass 2 done 2026-12-26:** `sys.index_columns` (key columns `key_ordinal` 1.. then `INCLUDE`
  columns `key_ordinal` 0 / `is_included_column` 1, `column_id` as `sys.columns` numbers it) and `sys.key_constraints`
  (`PK`/`UQ`, declared or deterministic name, `unique_index_id`, `is_system_named`) built from one shared
  `ReadTsqlIndexEntries` list so all three views number an index alike; the `sys.*` rewrite answers a view after `JOIN`
  too (`(?<prefix>FROM|JOIN)`), so `sys.index_columns ic JOIN sys.columns c ON …` resolves. `TsqlIndexCatalogTests`
  grew to 14 cases (JOIN form, composite key in key order, constraint names, reopen on both layouts) — **red 8/14
  before, 14/14 green after**; targeted classes 113/113. Also cleared the SonarCloud code smells this work introduced
  (`S107` 9-parameter row builder, `S127` loop-counter updates in `TableConstraintClause`, `S3776` cognitive complexity
  in `TsqlForeignSyntax.Refuse` and `CreateIndexInclude.ReadTrailingClauses` / `ReadWithOptionList`). **Pass 3 done
  2026-12-26:** `EXEC sp_helpindex 't'` answered as a query (`TryExecuteTsqlHelpIndex` in
  `SqlParser.TSql.Catalog.cs`, hooked in `ExecuteQueryInternal` so the cached-plan route answers too), with SQL Server's
  `index_name` / `index_description` / `index_keys`, the `EXECUTE dbo.sp_helpindex N't'` spelling, no rows for a heap
  and a named refusal for an unknown table; the single-file `ExecuteQuery` gate lets the call reach the parser.
  `TsqlIndexCatalogTests` 16 cases (**red 2/16 before**), T-SQL + procedure classes 63/63; full default suite
  **10201 total, 0 failed, 1 skipped**; commits `dfc6e5c0`, `801ec1bb`, `fd1a8356`; CI green for all three.
  **T016 closed 2026-12-26** — the only open parts of #937 are T017 (the live SQL Server 2022 probe rows) and T031
  (`docs/manual/query.md`).
- [x] T017 [US3] #937: probe cases whose rows come from a SQL Server 2022 run; check `information_schema.indexes` and the
  PostgreSQL catalog views agree (D5). **Done 2026-12-26:** `01-indexes.json` (13 cases, rows from a live SQL Server
  2022) pins `sys.indexes` (`type_desc`/`is_primary_key`), `sys.index_columns` (`key_ordinal`, `is_included_column`),
  `sys.key_constraints` (`type`), `OBJECT_NAME`/`COL_NAME` and the index names in the catalogue; both views read
  `IndexCatalog` (`information_schema.indexes` unchanged, #933 tests green).
- [x] T018 [US1–US3] Red proofs, wider suite and `docs/CHANGELOG.md` entries for #934/#936/#937/#939.
  **Done 2026-12-26:** red proofs recorded per change (11/14 for T013, 6/12 for T014, 6/8 + 4/12 for T015, 6/6 + 8/14 +
  2/16 for T016, 12/12 for T011); `docs/CHANGELOG.md` `[Unreleased]` carries the #936 (`Fixed`), #934, #939 and #937
  (`Added`) entries; the full default suite ran green after every pass — 10125 (T011) · 10173 (Phase 2) · 10181 · 10185
  (T015) · 10191 · 10199 · 10201 (T016) · 10203 (#979) · 10221 (#940 pass 1); CI/CD Pipeline green for `908c58c5`,
  `dfc6e5c0`, `801ec1bb`, `fd1a8356` and (on re-run) `53c5eb84`; SonarCloud gate `OK` throughout.

## Phase 4 — Script preamble (issue #940)

- [x] T019 [US4] `SET` option parser beside `TryExecuteTsqlDeclaration`: `NOCOUNT`, `ANSI_NULLS`, `QUOTED_IDENTIFIER`,
  `ANSI_PADDING`/`ANSI_WARNINGS`/`ARITHABORT`/`CONCAT_NULL_YIELDS_NULL`/`NUMERIC_ROUNDABORT`, `XACT_ABORT`,
  `DATEFORMAT`, `STATISTICS IO|TIME`; honoured / no-op / refused per the spec table; unknown option refused by name.
  **Done 2026-12-26 (issue #940, first pass):** `Services/TsqlSessionPreamble.Decide` (quote-aware tokenizer + decision
  table), called from `TryExecuteTsqlDeclaration` so every parse path (`ExecuteQueryInternal`, `Execute`, the directory
  `ExecuteSQL`) answers alike. No-ops: `NOCOUNT`, `XACT_ABORT`, `STATISTICS IO|TIME`, `DATEFORMAT ymd`; `ON` only:
  `ANSI_NULLS`, `QUOTED_IDENTIFIER`, `ANSI_PADDING`, `ANSI_WARNINGS`, `ARITHABORT`, `CONCAT_NULL_YIELDS_NULL`,
  `NUMERIC_ROUNDABORT`; every `OFF` of those, `DATEFORMAT mdy` and an unknown option are refused naming the option and
  the T-SQL profile; `SET TRANSACTION ISOLATION LEVEL …` returns not-handled so the ANSI path keeps it.
  `tests/SharpCoreDB.Tests/TsqlPreambleTests.cs` — 9 cases (no-op preamble + a query, 11 refusals × option name and
  profile, `USE`, isolation under TSql, the Native guard), **red 6/9 before, 9/9 green after**; T-SQL + `AnsiPhase5`
  102/102.
- [x] T020 [US4] `SET IDENTITY_INSERT t ON|OFF` honoured per session (explicit values into the identity column, counter
  advanced, second table refused); `USE [db]` current/unknown. **`USE` done 2026-12-26 (issue #940, first pass):**
  `USE [db]` accepted when it names the current database (`GetTsqlDatabaseName()`), refused with SQL Server's Msg 911
  wording otherwise (`TsqlPreambleTests.Use_CurrentDatabaseIsAccepted_AnyOtherIsRefused`, both layouts).
  **`SET IDENTITY_INSERT` statement half done 2026-12-26 (issue #940, second pass):** `TsqlSessionPreamble` parses
  `SET IDENTITY_INSERT <table> ON|OFF` (bare, bracketed, quoted, schema-qualified) and
  `SqlParser.TSql.Variables` keeps the active table **per session** next to `@variables`; the table must exist and
  have an identity column (`Object '…' does not exist or does not have an identity column.`), one table at a time
  (Msg 8107 wording `IDENTITY_INSERT is already ON for table '…'. Cannot perform SET operation for table '…'.`),
  `OFF` accepted when nothing is on. `TsqlPreambleTests` grew to 13 cases (red 4/13 before, 13/13 after); T-SQL
  classes 76/76. **INSERT side done 2026-12-26 (issue #940, third pass):** `Services/TsqlIdentityInsert.cs` refuses an
  explicit identity value while the flag is off (Msg 544 wording), requires a column list while it is on (Msg 8101
  wording), on both the VALUES and the `INSERT … SELECT` path, and moves the identity counter past every value
  written (`Table.AdvanceAutoIncrementPast` for the directory layout, `SingleFileTable.ApplyAutoIncrementLastUsed` for
  the single-file layout) so the next implicit insert continues the sequence. `TsqlPreambleTests` 17 cases (red 2/17
  before, 17/17 after).
- [x] T021 [US4] The SSMS preamble script end-to-end on both layouts; `SET TRANSACTION ISOLATION LEVEL` under `TSql`
  still works; probe cases.
  **Done 2026-12-26:** every statement of the script runs on both layouts (`TsqlPreambleTests` 17 cases:
  `SET ANSI_NULLS/QUOTED_IDENTIFIER/NOCOUNT … ON`, `USE [current]`, `SET IDENTITY_INSERT [dbo].[Statuses] ON`,
  `INSERT … ([Id],[Name]) VALUES (10,'New')`, `OFF`), `SetTransactionIsolation_StillWorks_UnderTsql` keeps the ANSI
  path, and the probe corpus pins the preamble's error wording — Msg 544
  (`05-errors-and-refusals/identity-insert-off-refused`), Msg 8101, Msg 8107 and Msg 911
  (`Database 'other_db' does not exist.`), plus the `SET IDENTITY_INSERT` rows in `02-ddl-constraints.json`.
- [x] T022 [US4] Red proof, wider suite, `docs/CHANGELOG.md` entry for #940.
  **Done 2026-12-26:** red proofs recorded (4/13 failed before the statement half, 2/17 before the INSERT side),
  T-SQL classes 1484/1484 including the differential probe corpus, full suite 10291 total / 0 failed / 1 skipped at
  `9c8c46d2`, `docs/CHANGELOG.md` carries the three #940 entries.

## Phase 5 — Query syntax and hints (issues #941, #938)

- [x] T023 [US5] Token-level `TOP` rewrite: `(n)`, `n`, `DISTINCT`, `PERCENT`, `WITH TIES`, `TOP` on `UPDATE`/`DELETE`;
  never inside a literal or a bracketed name; a `TOP` in a subquery rewritten in place. Replace `TsqlTopPattern`.
  **Done 2026-12-26 (issue #941, slices 3–5):** `TsqlTopPattern` is deleted; `TsqlQuerySyntax.RewriteTop` walks the
  statement and rewrites each `SELECT … TOP` at the end of its own scope (`LIMIT n` / `FETCH FIRST n PERCENT ROWS
  ONLY` / `FETCH FIRST n ROWS WITH TIES`), wrapping a TOP on one arm of a set operation in parentheses, and refuses
  `TOP n WITH TIES` without an `ORDER BY` in its scope with SQL Server's wording; `TsqlQuerySyntax.RewriteTopOnDml`
  plus the row-limited `Table`/`SingleFileTable` overloads cover `UPDATE TOP (n)` / `DELETE TOP (n)`.
  `TsqlQuerySyntaxTests` 21 cases (red proofs 4/14 then 2/16 before, 18/18 and 21/21 after).
  **Partial 2026-12-26 (issue #941, slice 3):** `TOP n PERCENT` → `FETCH FIRST n PERCENT ROWS ONLY` with the count
  read from the result set (`SelectNode.LimitPercent`, `SetOperationNode.LimitPercent`, `ParseFetchClause` reading
  `PERCENT`, `ApplyWindowing` taking `ceiling(n × rows / 100)`) and `TOP n WITH TIES` → `FETCH FIRST n ROWS WITH TIES`,
  refused without a top-level `ORDER BY` with SQL Server's wording (`TsqlQuerySyntax.HasTopLevelOrderBy`).
  `TsqlQuerySyntaxTests.TopPercent_CountsInSqlServersRounding` / `TopWithTies_KeepsTheRowsTiedOnTheOrderKey` (red 4/14
  before, 14/14 after); T-SQL + paging/set-operation classes 321/321. **`UPDATE`/`DELETE TOP (n)` done 2026-12-26
  (issue #941, slice 4):** `TsqlQuerySyntax.RewriteTopOnDml` appends a trailing `LIMIT n` (read by
  `SqlDmlTarget.Parsed.RowLimit`) and `Table`/`SingleFileTable` cap the matched rows
  (`UpdateAffectedCount(where, updates, rowLimit)`, `DeleteAffectedRows(where, rowLimit)` plus the predicate forms for
  the subquery routes); `ITable` has the four members as default-refusing members.
  `TsqlQuerySyntaxTests.UpdateTop_AndDeleteTop_TouchAtMostTheNamedRows` (red 2/16 before, 18/18 after). **Still open:**
  the token-level rewrite (`TsqlTopPattern` is still one statement-anchored regex, so a `TOP` inside a subquery is not
  rewritten in place).
- [x] T024 [US5] `SELECT … INTO <table>` -> `CREATE TABLE … AS SELECT`; `INTO #temp` refused with the named message.
  **Done 2026-12-26 (issue #941, slice 1):** `Services/TsqlQuerySyntax.RewriteSelectInto` walks the statement (quote-,
  bracket- and parenthesis-aware, so an `INTO` in a literal or a nested query is left alone) and rewrites
  `SELECT <list> INTO <table> <rest>` to `CREATE TABLE <table> AS SELECT <list> <rest>`; `#name` is refused with
  `SELECT ... INTO #name: local temporary tables are not supported under the T-SQL profile — the name '#name' is a
  session-scoped temporary table in SQL Server.` Wired in `SqlParser.TSql.PreprocessTSqlSql` (directory layout) and in
  `DatabaseExtensions` `SingleFileDatabase.ExecuteSQLCore` before the routing, because `SELECT … INTO` arrives as a
  query and the single-file DML parser has no table factory. `TsqlQuerySyntaxTests.SelectInto_CreatesTheTableWithItsRows`,
  `SelectInto_TempTableIsRefusedByName`, `PlainSelectWithIntoInALiteral_IsNotRewritten` (both layouts).
- [x] T025 [US5] `CROSS APPLY` / `OUTER APPLY` -> `JOIN LATERAL` / `LEFT JOIN LATERAL`; `N'…'` accepted wherever a
  string literal is read. **`N'…'` done 2026-12-26 (issue #941, slice 1):**
  `TsqlQuerySyntax.RewriteUnicodeLiterals` drops the prefix outside quoted regions and bracketed names only (an `N`
  before a quote inside a literal is data); `TsqlQuerySyntaxTests.UnicodeStringLiteral_KeepsItsValue`. **`CROSS/OUTER
  APPLY` done 2026-12-26 (issue #941, slice 2):** `TsqlQuerySyntax.RewriteApply` rewrites an applied subquery —
  `CROSS APPLY ( … ) x` to `CROSS JOIN LATERAL ( … ) x`, `OUTER APPLY ( … ) x` to `LEFT JOIN LATERAL ( … ) x ON 1 = 1`
  — reusing the executor's per-outer-row lateral join; an APPLY that is not applied to a subquery is left for the
  parser to refuse. `TsqlQuerySyntaxTests.CrossApply_AndOuterApply_AnswerAsSqlServerDoes` (red 2/10 before, 10/10
  after); T-SQL + LATERAL classes 118/118. **T025 closed.**
- [x] T026 [US5] #938: table hints (`WITH ( … )`, legacy `(NOLOCK)`), `INDEX(ix)` existence validation, `OPTION ( … )`
  allow-list; lock-promising hints refused by name. **Done 2026-12-26:** `Services/TsqlTableHints.cs` validates and
  strips every hint before the statement reaches the evaluator — no-ops `NOLOCK`, `READUNCOMMITTED`, `READCOMMITTED`,
  `ROWLOCK`, `NOWAIT`, the legacy `FROM t (NOLOCK)` (only when the parenthesis holds nothing but hint words after a
  table reference, so an `IN ( … )` list is never touched), `INDEX(ix)` validated against `IndexCatalog` (SQL Server's
  `Index 'x' on table 't' (specified in the FROM clause) does not exist.`), and `OPTION ( … )` with its own allow-list
  (`RECOMPILE`, `MAXDOP n`, `OPTIMIZE FOR (…)`/`UNKNOWN`, `HASH JOIN`/`LOOP JOIN`/`MERGE JOIN`, `FORCE ORDER`,
  `KEEP PLAN`). `UPDLOCK`, `XLOCK`, `HOLDLOCK`, `TABLOCK`, `TABLOCKX`, `PAGLOCK`, `SERIALIZABLE`, `READPAST`,
  `FORCESEEK`, `FORCESCAN`, `NOEXPAND` and any unknown hint/option are refused by name
  (`Table hint 'X' is not supported under the T-SQL profile: the engine takes no row, page or table locks.`).
  `TsqlTableHintTests` 11 cases (red 8/11 before, 11/11 after); T-SQL + CTE + index-option classes 313/313; the
  allow-list is documented in `docs/manual/query.md` §6.5.
- [x] T027 [US5] Red proofs, wider suite, `docs/CHANGELOG.md` entries for #941 and #938.
  **Done 2026-12-26:** red proofs per slice (2/10 for APPLY, 4/14 for `TOP … PERCENT`/`WITH TIES`, 2/16 for
  `UPDATE`/`DELETE TOP`, 8/11 for the hints); wider suites 118/118, 321/321, 333/333, 354/354 and 1486/1486
  (incl. the SQLite oracle and the PostgreSQL probe); `docs/CHANGELOG.md` carries the five #941 entries and the #938
  entry.

## Phase 6 — Scalar functions (issue #942)

- [x] T028 [US6] String group (`CHARINDEX`, `PATINDEX`, `STUFF`, `REPLICATE`, `SPACE`, `LEFT`, `RIGHT`, `LEN` trailing
  blanks, `DATALENGTH`, `QUOTENAME`); pin `LEN`'s current answer first. **Done 2026-12-26 (issue #942):**
  `TsqlSqlFunctions` answers all ten; `LEN('abc  ')` is 3 (the ANSI `LEN`/`LENGTH` path keeps the blanks and stays
  untouched for other profiles); `PATINDEX` follows SQL Server's anchored pattern (`'%b%'` → 2, `'%b'` → 0 on `'abc'`,
  `'c%'` → 0); `CHARINDEX` answers 0 for an empty needle and for a start past the end. Values read from SQL Server 2022.
- [x] T029 [US6] Date group (`DATEPART`, `DATENAME`, `DATEFROMPARTS`, `DATETIMEFROMPARTS`, `EOMONTH`); conversion group
  (`TRY_CAST`, `TRY_CONVERT`, `CONVERT` style codes as a real parameter of the rewriter); `@@TRANCOUNT`, `@@ERROR`,
  `@@VERSION`, `@@SERVERNAME`, `@@SPID`. **Done 2026-12-26:** `DATEPART` (incl. `week` = week of 1 January and
  `weekday` under DATEFIRST 7), `DATENAME`, `DATEFROMPARTS`, `DATETIMEFROMPARTS`, `EOMONTH`, `ISDATE`;
  `TsqlConvertPattern` captures the style and emits `TSQLCONVERTSTYLE` (styles `120`, `126`, `112`, `23`, `101`; an
  unknown style refused by name; a text source passes through, as SQL Server ignores the style for a string);
  `TRY_CAST`/`TRY_CONVERT` rewritten to `TSQLTRYCAST` (NULL where the cast fails); `@@TRANCOUNT` (0 outside, 1 inside
  `BEGIN TRAN`, via `SqlParser.HostDatabase.IsBatchUpdateActive`), `@@ERROR` (0), `@@VERSION`, `@@SERVERNAME`,
  `@@SPID`; `BEGIN`/`COMMIT`/`ROLLBACK TRAN` accepted as the `TRANSACTION` abbreviation. `TsqlScalarFunctionTests`
  8/8 on both layouts (red 6/6 before).
- [x] T030 [US6] Probe cases in `04-functions.json` (SQL Server-verified), wider suite, `docs/CHANGELOG.md` for #942.
  **Done 2026-12-26:** 35 function cases in `04-functions.json`, every `expected` from SQL Server 2022;
  `TsqlDifferentialProbeTests` green; `docs/CHANGELOG.md` entry written.

## Phase 7 — Close-out (epic #943)

- [x] T031 Docs: `docs/manual/query.md` dialect section (hint allow-lists, index vocabulary mapping, function table),
  `tests/Probes/Tsql/README.md`, `docs/FEATURE_MATRIX.md` row for T-SQL parity. **Partly done 2026-12-26:** the `TSql`
  clause of the dialect table in `docs/manual/query.md` §6.5 now carries the index vocabulary mapping (`sys.indexes`
  `index_id` 1/2../0, `type_desc`, `is_primary_key`, `is_unique_constraint`, `sys.index_columns`, `sys.key_constraints`,
  `sp_helpindex`, `OBJECT_NAME`/`COL_NAME`), the `CREATE INDEX` option allow-list / `ALTER INDEX` no-ops, the `SET`
  preamble matrix and `USE`, and the refusal matrix; `tests/Probes/Tsql/README.md` exists (T009). Still open: the hint
  allow-lists (#938), the function table (#942) and the `docs/FEATURE_MATRIX.md` row. **All done 2026-12-26:** the hint
  allow-/refusal lists (#938), the scalar function table (#942) and the `T-SQL dialect profile (spec 013)` table in
  `docs/FEATURE_MATRIX.md` (index DDL/catalogue, constraint DDL, preamble, query syntax, hints, functions, 90-case
  differential probe); `tests/Probes/Tsql/README.md` lists all five corpus files with their case counts.
- [x] T032 Measure SC-1..SC-6: corpus count per file, layout coverage, catalog columns present, suites green
  (`SqliteSyntaxOracleTests`, `PostgresDifferentialProbeTests`, allocation canaries, reopen round-trip matrix), Sonar
  gate `OK`; write the numbers into this file.
  **Measured 2026-12-26 (commit `f2a799a0`):**
  - **SC-1 corpus** — **90** T-SQL probe cases in five topic files: `01-indexes.json` 13, `02-ddl-constraints.json` 11,
    `03-query-syntax.json` 20, `04-functions.json` 35, `05-errors-and-refusals.json` 11 (≥ 60 total, ≥ 10 error: the
    corpus has 11 error cases, and every `expected` row and `error` substring was produced by a live SQL Server 2022
    run — `pwsh scripts/run-tsql-probe.ps1` → `T-SQL probes passed: 90 case(s) against
    mcr.microsoft.com/mssql/server:2022-latest`).
  - **SC-2 harness** — every case runs on **directory and single-file** (180 runs), supports `error`, `reopen`,
    `profiles`, `layouts` and `compareError`; the failure text names the case, the profile and the layout;
    `TsqlDifferentialProbeTests` green.
  - **SC-3/SC-4 index surface** — index DDL and catalogue pinned by 13 probe cases plus `IndexMaintenanceSyntaxTests`
    (14), `CreateIndexOptionClauseTests` (12), `TsqlKeyConstraintSyntaxTests` (12), `TsqlIndexCatalogTests` (16) and
    `FilteredIndexRefusalTests`; `sys.indexes` (`index_id`, `type_desc`, `is_primary_key`, `is_unique_constraint`,
    `has_filter`, `filter_definition`), `sys.index_columns` (`key_ordinal`, `is_included_column`), `sys.key_constraints`
    (`type`), `OBJECT_NAME`/`COL_NAME` all answer in SQL Server's vocabulary on both layouts.
  - **SC-5 syntax surface** — preamble `TsqlPreambleTests` (17), query syntax `TsqlQuerySyntaxTests` (21), hints
    `TsqlTableHintTests` (11), functions `TsqlScalarFunctionTests` (8) + 35 probe cases, foreign-syntax refusal
    `TsqlForeignSyntaxRefusalTests` (17), key constraints `TsqlKeyConstraintSyntaxTests` (12).
  - **SC-6 no regression** — full suite at `f2a799a0`: **10355 total, 0 errors, 1 failed, 1 skipped** in 1216 s; the
    single failure was `ConformanceProfileTests.Profile_KeepsItsSectionsAndRowsGated` reading a **stale test assembly**
    (the other session's `DdlInTransactionTests` was merged by the rebase after the build) — the same commit rebuilt
    answers that gate green in 0.18 s. The one skip is the pre-existing single-file UNIQUE skip
    (`UniqueConstraintTests.Insert_DuplicateIntoUniqueColumn_IsRejectedOnSingleFile`). `SqliteSyntaxOracleTests`,
    `PostgresDifferentialProbeTests`, the allocation canaries and the reopen round-trip matrix ran inside that suite;
    SonarCloud gate was `OK` on the earlier commits of the day and runs on CI for the closing commit.
- [x] T033 Record a live `pwsh scripts\run-tsql-probe.ps1` run against SQL Server 2022 in the closing PR of each issue.
  **Done 2026-12-26:** `pwsh scripts/run-tsql-probe.ps1` →
  `T-SQL probes passed: 90 case(s) against mcr.microsoft.com/mssql/server:2022-latest`
  (container `scdb-tsql-probe`, image 2022-latest, Docker 29.1.3). Two script fixes came out of the run: the corpus
  resets the schema per case (the cases share table names), and a failed batch is detected by the `Msg NNNN,` header
  because `sqlcmd` answers exit code 0 on an error.
