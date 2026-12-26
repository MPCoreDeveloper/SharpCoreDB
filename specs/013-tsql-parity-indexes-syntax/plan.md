# Implementation Plan: T-SQL parity for indexes and syntax (epic #943)

**Feature**: `specs/013-tsql-parity-indexes-syntax/spec.md` | **Created**: 2026-12-26

**Delivery rule**: this plan is executed **issue by issue**; each child issue (#934–#942) is a self-contained slice with
its own red proof, tests and CHANGELOG entry. No product code was written with this plan.

## Technical context

- **Language/stack**: C# 15 / `net11.0`; tests are xunit.v3 through the Microsoft.Testing.Platform executable
  (`tests/SharpCoreDB.Tests/bin/Release/net11.0/SharpCoreDB.Tests.exe -filterVSTest 'FullyQualifiedName~<class>'`) —
  `dotnet test` does not work in this repository.
- **Area**: `src/SharpCoreDB/Services` (`SqlParser.TSql*.cs`, `CreateIndexInclude.cs`, `SqlParser.DDL.cs`,
  `SqlParser.TSql.Catalog.cs`, `TsqlSqlFunctions.cs`, `TsqlBatchSplitter.cs`), `src/SharpCoreDB/DataStructures`
  (`IndexCatalog.cs`), `src/SharpCoreDB/DatabaseExtensions.cs` (single-file DDL), `src/SharpCoreDB/Database/
  DatabaseCatalogDto.cs` (`PersistedIndexDto`), `tests/SharpCoreDB.Tests/DialectProbeTestRunner.cs`,
  `tests/Probes/Tsql/*.json`, `scripts/run-tsql-probe.ps1`, `docs/CHANGELOG.md`, `docs/manual/query.md`.
- **Constraints**: no persisted-format break (any DTO field added is optional and additive); both storage layouts
  (directory and single-file) behave the same; no allocation on the hot path; no Docker in the default CI run; the
  SQLite oracle (88 cases) and the PostgreSQL probe (10 cases) stay green; Sonar gate green.

## Design

### 1. Probe harness — `tests/SharpCoreDB.Tests/DialectProbeTestRunner.cs` (issue #935)

- `RunCase` gains the optional case fields `error` (expected error substring, ordinal), `reopen` (bool), `profiles`
  (default: the caller's dialect), `layouts` (default `["directory","single-file"]`), `compareError`.
- One fresh database per (case, layout); `reopen` closes and recreates the handle between `setup` and `query`.
- A case with `error` passes when the statement throws a message containing the text; a case with `expected` keeps
  failing on any exception. The failure text names the layout.
- The corpus splits into `tests/Probes/Tsql/01-indexes.json`, `02-ddl-constraints.json`, `03-query-syntax.json`,
  `04-functions.json`, `05-errors-and-refusals.json`; `tests/Probes/Tsql/README.md` documents the workflow and the rule
  that `expected` comes from a SQL Server run. `scripts/run-tsql-probe.ps1` learns to assert `error` cases too.
- The SQLite oracle (`SqliteOracleHarness`) is the reference for the field names and comparison rules.

### 2. Index DDL reader — `Services/CreateIndexInclude.cs` (issues #936, #934)

- One place decides what follows the key list: `WHERE` (refuse — #936 Phase 1), `WITH ( … )` options (allow-list,
  unknown option refused by name), `ON [filegroup]`/`ON [PRIMARY]` (no-op), `ON ps(col)` (refuse), `USING`/`INCLUDE`
  (as today).
- Both callers consume it: the parser path (`SqlParser.ExecuteCreateIndex`, `SqlParser.DDL.cs:927-1045`) and the
  single-file path (`DatabaseExtensions.ExecuteCreateIndexInternal`, `DatabaseExtensions.cs:2583-2653`).
- `DROP INDEX` reads the optional `ON table` (`SqlParser.ExecuteDropIndex` `:1183-1204`; single-file
  `ExecuteDropIndexInternal` `:2655-2684`) and validates the table under `TSql`.
- `ALTER INDEX { ix | ALL } ON t { REBUILD | REORGANIZE } [WITH ( … )]` becomes a dispatch case that returns no rows;
  `DISABLE`/`REENABLE`/`SET ( … )` are refused with a named message.

### 3. Constraint spellings — `SqlParser.DDL.cs` + `DatabaseExtensions.cs` (issue #939)

- Column- and table-level `PRIMARY KEY [CLUSTERED|NONCLUSTERED]`, `UNIQUE [CLUSTERED|NONCLUSTERED]`, per-column
  `ASC`/`DESC`, and the trailing `WITH ( … ) ON [filegroup]` are read by a shared constraint-tail reader beside
  `CreateIndexInclude` (so the two layouts cannot drift — the #931 pattern).
- `PRIMARY KEY CLUSTERED` is accepted because the declared primary key **is** the table's one ordered index (spec D6);
  `CREATE CLUSTERED INDEX` keeps its refusal (`CreateIndexInclude.ClusteredNotSupported`).
- The declared constraint name is kept where #874 already stores declared constraint names.

### 4. Index catalog — `Services/SqlParser.TSql.Catalog.cs` (issue #937)

- `BuildTsqlIndexRows` reads `IndexCatalog.DescribeWithKey` / `DistinctIndexes`
  (`DataStructures/IndexCatalog.cs:45-81`) instead of `RegisteredIndexDefinitions` directly: the primary key's index is
  `index_id 1`, `type_desc 'CLUSTERED'`, `is_primary_key 1`; declared indexes `index_id 2..`,
  `type_desc 'NONCLUSTERED'`; a keyless table gets the `index_id 0`, `type_desc 'HEAP'` row. The engine kind stays on
  `information_schema.indexes.index_type` (spec D5).
- New catalog views `sys.index_columns`, `sys.key_constraints`; `sp_helpindex` through the existing procedure path;
  `OBJECT_NAME`/`COL_NAME` in `TsqlSqlFunctions` beside `OBJECT_ID`/`TYPE_NAME`.
- The `sys.*` matcher (`TsqlSysCatalogPattern`, `SqlParser.TSql.Catalog.cs:16-19`) grows the new view names.

### 5. T-SQL preprocessor and session state — `SqlParser.TSql.cs`, `SqlParser.TSql.Variables.cs` (issues #940, #941, #938)

- Hints (`WITH ( … )`, `(NOLOCK)`, `OPTION ( … )`) are stripped quote-aware before parsing; the allow-lists live in one
  constant each (`TsqlTableHints`, `TsqlQueryHints`).
- `TOP` is rewritten at token level (`(n)`, `n`, `PERCENT`, `WITH TIES`, `DISTINCT`, and `TOP` on `UPDATE`/`DELETE`),
  replacing the statement-anchored `TsqlTopPattern`.
- `SELECT … INTO <table>` rewrites to `CREATE TABLE … AS SELECT`; `INTO #temp` is refused.
- `CROSS APPLY`/`OUTER APPLY` rewrite to `JOIN LATERAL`/`LEFT JOIN LATERAL` (`EnhancedSqlParser.Select.cs:1419`).
- Session flags (`NOCOUNT`, `ANSI_NULLS`, `QUOTED_IDENTIFIER`, `XACT_ABORT`, `DATEFORMAT`, `IDENTITY_INSERT table`) live
  in the same per-session table as `@variables` (`_tsqlVariableSessions`, keyed by `DialectContext.CurrentSessionKey`),
  so two sessions never see each other's flags.

### 6. Scalar functions — `Services/TsqlSqlFunctions.cs` (issue #942)

- New names go through `TsqlSqlFunctions.IsTsqlFunction` / `Evaluate`, routed where the profile is active
  (`SqlFunctions.cs:279`, `SqlScalarExpression.cs:1421`/`:2341`), with arity checks in the existing style.
- `CONVERT`'s style argument becomes a real parameter of the rewriter (`SqlParser.TSql.Variables.cs:22-25`) instead of
  being swallowed.

## Constitution check

| Principle | How it is satisfied |
|---|---|
| I. Security & durability | No write path, WAL, encryption or reopen guarantee touched; index DDL changes are statement-time only; `SET IDENTITY_INSERT` advances the existing identity counter through its normal path. |
| II. SQLite compatibility floor | Additive T-SQL spellings; the SQLite oracle keeps its 88 cases and gains expected-error cases for shared refusals (`CREATE INDEX … WHERE`). No SQLite capability removed. |
| III. Measured performance | Hint stripping and TOP rewriting are preprocess steps on statement text; no per-row work. Allocation canaries stay in the default run. |
| IV. Verified quality | Every issue ships a test that fails before and passes after (red proof recorded), a probe case with a SQL Server-verified expectation, and a wider-suite run. |
| V. Optional, modular | No package/version change; the profile stays switchable per database/connection/session; no default-behaviour change outside `TSql`. |

## Complexity tracking

- The only cross-cutting new code is the shared clause reader (index options + constraint tail) and the probe-case
  schema extension; everything else is a rewrite local to `SqlParser.TSql*.cs`.
- Drift between the directory parser and the single-file DDL is held down by putting every new clause in `Services/`
  next to `CreateIndexInclude` (the #931 pattern).

## Phase 0 — research (resolved)

- `DialectProbeTestRunner` already isolates each case in a fresh database per name, so adding a layout loop and a
  `reopen` step is local to `RunCase`.
- `IndexCatalog.DescribeWithKey` already produces the primary-key rows and the `<table>_pkey` composite name; `sys.indexes`
  does not use it — that is the whole of the primary-key gap in the T-SQL catalog.
- `TsqlBatchSplitter` already honours `GO n`; the preamble issue therefore covers `SET …` and `USE` only.
- Statements whose exact current behaviour is **not** yet pinned (they are the first probe cases of #935):
  `PRIMARY KEY CLUSTERED` in `CREATE TABLE`, `FROM t WITH (NOLOCK)`, `SET NOCOUNT ON`, `ALTER INDEX …`,
  `DROP INDEX ix ON t`, `SELECT TOP 2 PERCENT`, `N'…'` literals, `LEN('abc  ')`, `CONVERT(…, 120)`.

## Phase 1 — artifacts

- `data-model.md`: probe-case schema, `sys.indexes`/`sys.index_columns`/`sys.key_constraints` shapes,
  `PersistedIndexDto.FilterExpression` (Phase 2), the T-SQL session-flag record.
- `contracts/tsql-index-syntax.md`: the SQL contract — accepted, no-op and refused statements with their messages.
- `quickstart.md`: validation commands (build, probe class, live SQL Server re-run, SQLite oracle).
- `tasks.md`: the ordered task list mapped to issues #934–#942.
- `checklists/requirements.md`: the spec-kit quality checklist for this feature.


