# Tasks: T-SQL parity for indexes and syntax (epic #943)

**Feature**: `specs/013-tsql-parity-indexes-syntax` | **Created**: 2026-12-26

**Status**: planning only. Phase 1 (the plan and the issues) is done; Phases 2–7 are the implementation tasks, each
owned by a GitHub issue and **not started** by this delivery.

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

- [ ] T005 Extend `DialectProbeTestRunner` with the optional case fields `error`, `reopen`, `profiles`, `layouts`,
  `compareError`; run every case on directory and single-file with a fresh database per (case, layout).
- [ ] T006 Split the T-SQL corpus into `01-indexes.json`, `02-ddl-constraints.json`, `03-query-syntax.json`,
  `04-functions.json`, `05-errors-and-refusals.json`; move the 11 existing cases.
- [ ] T007 Add the expected-error cases for the statements whose current behaviour is unpinned (`PRIMARY KEY CLUSTERED`,
  `WITH (NOLOCK)`, `SET NOCOUNT ON`, `ALTER INDEX …`, `DROP INDEX ix ON t`, `TOP n PERCENT`, `N'…'`, `LEN('abc  ')`,
  `CONVERT(…, 120)`) and verify each expectation against SQL Server 2022.
- [ ] T008 Refusal matrix (spec 010 §4.2, FR-2): one case per foreign construct in `05-errors-and-refusals.json`, and
  the documented-superset rows written down explicitly.
- [ ] T009 `tests/Probes/Tsql/README.md`; extend `scripts/run-tsql-probe.ps1` to assert `error` cases.
- [ ] T010 Red proof and wider suite for #935; `docs/CHANGELOG.md` entry.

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
  `CreateIndexIncludeClauseTests` 23/23, `SqliteSchemaIntrospectionTests` 208/208; full default suite: see T032.
- [ ] T012 [US1] #936 Phase 2 (owner decision, not before T011): `PersistedIndexDto.FilterExpression`, index maintenance,
  planner use, `sys.indexes.has_filter`/`filter_definition`.
- [ ] T013 [US2] #934: `DROP INDEX ix ON table` validates the table under `TSql` (both layouts); `ALTER INDEX …
  REBUILD|REORGANIZE` accepted as a no-op; `DISABLE`/`REENABLE`/`SET ( … )` refused.
- [ ] T014 [US2] #934: `CREATE INDEX` `WITH ( … )` option allow-list and `ON [filegroup]`; unknown option refused by
  name; `DROP_EXISTING = ON` decided and pinned; `ON ps(col)` refused.
- [ ] T015 [US1] #939: `PRIMARY KEY [NON]CLUSTERED`, `UNIQUE [NON]CLUSTERED`, per-column `ASC`/`DESC` and the
  `WITH ( … ) ON [PRIMARY]` tail in `CREATE TABLE`/`ALTER TABLE`, both layouts; declared constraint name reported.
- [ ] T016 [US3] #937: `sys.indexes` from `IndexCatalog.DescribeWithKey` (SQL Server vocabulary, PK row, heap row),
  `sys.index_columns` (`key_ordinal`, `is_included_column`), `sys.key_constraints`, `sp_helpindex`,
  `OBJECT_NAME`/`COL_NAME`.
- [ ] T017 [US3] #937: probe cases whose rows come from a SQL Server 2022 run; check `information_schema.indexes` and the
  PostgreSQL catalog views agree (D5).
- [ ] T018 [US1–US3] Red proofs, wider suite and `docs/CHANGELOG.md` entries for #934/#936/#937/#939.

## Phase 4 — Script preamble (issue #940)

- [ ] T019 [US4] `SET` option parser beside `TryExecuteTsqlDeclaration`: `NOCOUNT`, `ANSI_NULLS`, `QUOTED_IDENTIFIER`,
  `ANSI_PADDING`/`ANSI_WARNINGS`/`ARITHABORT`/`CONCAT_NULL_YIELDS_NULL`/`NUMERIC_ROUNDABORT`, `XACT_ABORT`,
  `DATEFORMAT`, `STATISTICS IO|TIME`; honoured / no-op / refused per the spec table; unknown option refused by name.
- [ ] T020 [US4] `SET IDENTITY_INSERT t ON|OFF` honoured per session (explicit values into the identity column, counter
  advanced, second table refused); `USE [db]` current/unknown.
- [ ] T021 [US4] The SSMS preamble script end-to-end on both layouts; `SET TRANSACTION ISOLATION LEVEL` under `TSql`
  still works; probe cases.
- [ ] T022 [US4] Red proof, wider suite, `docs/CHANGELOG.md` entry for #940.

## Phase 5 — Query syntax and hints (issues #941, #938)

- [ ] T023 [US5] Token-level `TOP` rewrite: `(n)`, `n`, `DISTINCT`, `PERCENT`, `WITH TIES`, `TOP` on `UPDATE`/`DELETE`;
  never inside a literal or a bracketed name; a `TOP` in a subquery rewritten in place. Replace `TsqlTopPattern`.
- [ ] T024 [US5] `SELECT … INTO <table>` -> `CREATE TABLE … AS SELECT`; `INTO #temp` refused with the named message.
- [ ] T025 [US5] `CROSS APPLY` / `OUTER APPLY` -> `JOIN LATERAL` / `LEFT JOIN LATERAL`; `N'…'` accepted wherever a
  string literal is read.
- [ ] T026 [US5] #938: table hints (`WITH ( … )`, legacy `(NOLOCK)`), `INDEX(ix)` existence validation, `OPTION ( … )`
  allow-list; lock-promising hints refused by name.
- [ ] T027 [US5] Red proofs, wider suite, `docs/CHANGELOG.md` entries for #941 and #938.

## Phase 6 — Scalar functions (issue #942)

- [ ] T028 [US6] String group (`CHARINDEX`, `PATINDEX`, `STUFF`, `REPLICATE`, `SPACE`, `LEFT`, `RIGHT`, `LEN` trailing
  blanks, `DATALENGTH`, `QUOTENAME`); pin `LEN`'s current answer first.
- [ ] T029 [US6] Date group (`DATEPART`, `DATENAME`, `DATEFROMPARTS`, `DATETIMEFROMPARTS`, `EOMONTH`); conversion group
  (`TRY_CAST`, `TRY_CONVERT`, `CONVERT` style codes as a real parameter of the rewriter); `@@TRANCOUNT`, `@@ERROR`,
  `@@VERSION`, `@@SERVERNAME`, `@@SPID`.
- [ ] T030 [US6] Probe cases in `04-functions.json` (SQL Server-verified), wider suite, `docs/CHANGELOG.md` for #942.

## Phase 7 — Close-out (epic #943)

- [ ] T031 Docs: `docs/manual/query.md` dialect section (hint allow-lists, index vocabulary mapping, function table),
  `tests/Probes/Tsql/README.md`, `docs/FEATURE_MATRIX.md` row for T-SQL parity.
- [ ] T032 Measure SC-1..SC-6: corpus count per file, layout coverage, catalog columns present, suites green
  (`SqliteSyntaxOracleTests`, `PostgresDifferentialProbeTests`, allocation canaries, reopen round-trip matrix), Sonar
  gate `OK`; write the numbers into this file.
- [ ] T033 Record a live `pwsh scripts\run-tsql-probe.ps1` run against SQL Server 2022 in the closing PR of each issue.
