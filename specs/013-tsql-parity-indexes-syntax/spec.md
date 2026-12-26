# Feature Specification: T-SQL parity for indexes and syntax — bring the T-SQL profile to the SQLite/PostgreSQL bar

**Feature Branch**: `[013-tsql-parity-indexes-syntax]`

**Created**: 2026-12-26

**Status**: **Plan and issues only — no product code in this delivery** (owner instruction, 2026-12-26). Every
implementation task is an open GitHub issue; nothing in `src/` or `tests/` is changed by this spec.

**Input**: User description: "use spec-kit to bring our T-SQL parity for SharpCoreDB to the same level as we already
do for SQLITE and PostgreSQL; make only a plan and issues, code nothing yet; put enough info in the issues for another
process to pick it up; focus mainly on indexes and syntax"

**Related**: epic #943; child issues #934 (index maintenance DDL), #935 (probe harness), #936 (filtered index),
#937 (index catalog), #938 (hints), #939 (key constraints), #940 (script preamble), #941 (query syntax),
#942 (scalar functions). Predecessors: spec 010 (dialect profiles, Phases 2–4, issues #839/#847/#848/#849),
#931 (covering-index DDL), #932 (covering payload, spec 012), #933 (index usage/redundancy, spec 011).

## 1. Problem statement

The T-SQL profile implements the happy path of the Phase 4 grammar (`specs/010-dialect-profiles-ulid-rowid/spec.md`
§6 Phase 4, issue #848): `TOP`, `[ident]`, `@variables`/`DECLARE`, `IDENTITY(seed, step)`, `OUTPUT INSERTED/DELETED`,
`MERGE`, `OFFSET … FETCH NEXT … ROWS ONLY`, `GO` batch splitting (with repeat counts, `TsqlBatchSplitter`),
`UPDATE`/`DELETE … FROM`, twelve scalar functions (`TsqlSqlFunctions.IsTsqlFunction`) and nine `sys.*` views.

What it does **not** have is the verification the other two profiles have, and the index surface. Measured today:

| Capability | SQLite | PostgreSQL | T-SQL |
|---|---|---|---|
| Differential corpus | **88 cases** in 7 files (`tests/Probes/Sqlite/*.json`) | 10 cases (`tests/Probes/Postgres/probes.json`) | **11 cases** in one file (`tests/Probes/Tsql/probes.json`) |
| Storage layouts covered | directory **and** single-file (`SqliteSyntaxOracleTests.cs:69`) | single-file | single-file |
| Error cases compared | yes, word for word (`SqliteOracleHarness.Compare`) | no | no |
| `reopen` between setup and query | yes (`reopen` field) | no | no |
| Profile dimension per case | `profiles: ["Native","Sqlite"]` | fixed `Postgres` | fixed `TSql` |
| Expected results come from | live SQLite (in-process `Microsoft.Data.Sqlite`, ≥ 3.53 gate) — default CI | a real PostgreSQL 17 via `scripts/run-postgres-probe.ps1` | a real SQL Server 2022 via `scripts/run-tsql-probe.ps1` |
| Catalog / metadata parity | `sqlite_master`, `PRAGMA index_list`/`index_info`/`table_info` in the oracle corpus | pgwire catalog (`pg_class`, `pg_index`, `pg_indexes`, `pg_constraint`, `pg_sequences`) | six-column `sys.indexes` without the primary key, no `sys.index_columns`, no `sys.key_constraints` |
| Foreign syntax refused by name (spec 010 §4.2) | pinned for `Sqlite` | pinned for `Postgres` | **not implemented** — only `rowid`/`oid`/`_rowid_` are refused (`SqlParser.RowId.cs:128`) |

### 1.1 The six gaps this spec closes

1. **The harness is the weakest of the three** (#935). `DialectProbeTestRunner.RunCase`
   (`tests/SharpCoreDB.Tests/DialectProbeTestRunner.cs:73`) opens `name + ".scdb"` — one layout — and `:82-88` compares
   rows only: an exception is an unconditional failure, `reopen` does not exist, and there is no expected-error case.
2. **Index DDL silently drops what it does not understand** (#936, #934, #939).
   `CreateIndexInclude.ReadTrailingClauses` (`src/SharpCoreDB/Services/CreateIndexInclude.cs:88-124`) reads `USING` and
   `INCLUDE` and `break`s at the first other token; both callers (`SqlParser.DDL.cs:1017-1044` and
   `DatabaseExtensions.cs:2605-2650`) discard the rest. So `CREATE INDEX … WHERE …` (filtered index) and the
   `WITH ( … ) ON [PRIMARY]` tail are accepted and ignored: a filtered **unique** index enforces uniqueness on the rows
   SQL Server excludes — a wrong answer, not an error. `DROP INDEX ix ON table` (`SqlParser.DDL.cs:1183-1204`,
   `DatabaseExtensions.cs:2655-2684`) never reads the `ON` table and drops `ix` wherever it lives. `ALTER INDEX`
   matches no dispatch case at all. `PRIMARY KEY CLUSTERED` / `UNIQUE NONCLUSTERED` (SSMS and EF Core
   `Script-Migration` spellings) are parsed nowhere — `CLUSTERED` exists only in the `CREATE INDEX` paths
   (`SqlParser.DDL.cs:951-963`, `DatabaseExtensions.cs:2585-2590`).

3. **The index catalog is not SQL Server-shaped** (#937). `BuildTsqlIndexRows`
   (`src/SharpCoreDB/Services/SqlParser.TSql.Catalog.cs:201-221`) lists declared definitions only, with
   `type_desc = Kind ?? "HASH"` — the engine's `HASH`/`BTREE`/`VECTOR` vocabulary rather than SQL Server's
   `HEAP`/`CLUSTERED`/`NONCLUSTERED` — and no `type`, `is_primary_key`, `is_unique_constraint`, `has_filter`,
   `filter_definition`, `is_disabled` or `fill_factor`. The primary key's own index has **no row at all**, and
   `index_id` starts at 1 for arbitrary declared indexes. There is no `sys.index_columns` (0 hits), so the `INCLUDE`
   columns of #931 are invisible to a T-SQL client; no `sys.key_constraints`; no `sp_helpindex`; no
   `OBJECT_NAME`/`COL_NAME`. `IndexCatalog.DescribeWithKey` (`DataStructures/IndexCatalog.cs:45-57`) already produces
   the primary-key rows `information_schema.indexes` and the PostgreSQL catalog read — the T-SQL view is the one
   disagreeing.
4. **The script preamble kills real scripts** (#940). `TryExecuteTsqlDeclaration`
   (`src/SharpCoreDB/Services/SqlParser.TSql.Variables.cs:84-106`) handles only `DECLARE @x` and `SET @x = …`. The
   `SET ANSI_NULLS ON` / `SET QUOTED_IDENTIFIER ON` / `SET NOCOUNT ON` preamble emitted by SSMS, `dotnet ef migrations
   script` and DbUp/Flyway fails on its first line; `USE [db]` and `SET IDENTITY_INSERT` do not exist.
5. **Query syntax stops at the simple `TOP`** (#941, #938, #942). `RewriteTsqlTop` (`SqlParser.TSql.cs:16-19`,
   `:58-78`) is one statement-anchored regex: `TOP n PERCENT` and `TOP n WITH TIES` become invalid SQL,
   `UPDATE TOP (n)` / `DELETE TOP (n)` are not rewritten, and a `TOP` in a subquery can rewrite the wrong statement.
   `SELECT … INTO` and `CROSS`/`OUTER APPLY` have no support (0 hits) while the engine has `CREATE TABLE … AS SELECT`
   and `LATERAL`; `WITH (NOLOCK)` (0 hits) and `OPTION (…)` fail. Ten scalar functions scripts use daily are absent
   (0 hits for `CHARINDEX`, `STUFF`, `DATEFROMPARTS`, `EOMONTH`, `TRY_CAST`, `TRY_CONVERT`, `DATALENGTH`, `DATENAME`,
   `REPLICATE`, `SPACE`), and `CONVERT`'s style code is discarded by the rewriter (`SqlParser.TSql.Variables.cs:22-25`).
6. **The conflict matrix of spec 010 §4.2 was never implemented for T-SQL** (#935). The policy is stated there —
   "every construct is validated against the active profile and foreign-dialect constructs are rejected with a message
   naming the construct, the active dialect and the dialect that owns it" — and the T-SQL profile still runs `LIMIT`,
   `RETURNING`, `ON CONFLICT`, `ILIKE`, `::` and `AUTOINCREMENT` as the shared superset.

## 2. Parity definition

"At the same level as SQLite and PostgreSQL" means, measurably:

- **Harness (SC-2)** — every T-SQL probe case runs on **directory and single-file**, supports an expected **error**
  message, supports a **reopen** between setup and query, and names the layout in its failure text: the SQLite oracle's
  capability set (`SqliteSyntaxOracleTests` + `SqliteOracleHarness`) on a SQL Server-derived expectation.
- **Corpus (SC-1)** — at least **60** T-SQL probe cases in five topic files, every `expected` produced by a SQL Server
  2022 run through `scripts/run-tsql-probe.ps1`, never hand-written.
- **Index surface (SC-3, SC-4)** — the index DDL spellings SQL Server tools emit parse, do what they say, or are
  refused with a named message (never silently ignored); `sys.indexes`, `sys.index_columns`, `sys.key_constraints` and
  `sp_helpindex` report SQL Server's shapes and vocabulary, agreeing with `information_schema.indexes`.
- **Syntax surface (SC-5)** — the script preamble, query syntax, hints and the scalar function table behave as SQL
  Server does, or refuse by name.
- **No regression (SC-6)** — `Native`/`Sqlite`/`Postgres` suites, the 88-case SQLite oracle, the allocation canaries,
  the reopen round-trip matrix and the Sonar gate stay green; no persisted-format break.

## 3. Decisions (open questions resolved)

| # | Question | Decision |
|---|---|---|
| D1 | What is the parity bar for a dialect with no in-process engine? | The SQLite oracle harness **capability** (both layouts, row + error comparison, `reopen`, per-case profile) applied to expectations produced by a real SQL Server through `scripts/run-tsql-probe.ps1`; the corpus is checked in and re-verified against the container, as the PostgreSQL probe does. |
| D2 | May a construct be accepted when its semantics differ? | **Never silently.** Honoured, or refused with a message naming the construct, the active profile and the owning dialect (spec 010 §4.2). Applies to filtered indexes, lock-promising hints, `QUOTED_IDENTIFIER OFF`, `ANSI_NULLS OFF`, `INTO #temp`, partition schemes. |
| D3 | Filtered indexes: implement or refuse? | **Refuse first** (Phase 1, #936) on both layouts and under `Sqlite` too, because silent acceptance is a correctness lie today. Implementation (`PersistedIndexDto.FilterExpression`, index maintenance, planner use, `has_filter`/`filter_definition`) is Phase 2, only if the owner takes it. |
| D4 | What happens to `WITH (PAD_INDEX = OFF, FILLFACTOR = 90, …) ON [PRIMARY]`? | Options that are performance hints with no meaning here (`PAD_INDEX`, `FILLFACTOR`, `SORT_IN_TEMPDB`, `STATISTICS_NORECOMPUTE`, `STATISTICS_INCREMENTAL`, `ONLINE`, `ALLOW_ROW_LOCKS`, `ALLOW_PAGE_LOCKS`, `MAXDOP`, `DATA_COMPRESSION`, `OPTIMIZE_FOR_SEQUENTIAL_KEY`, `IGNORE_DUP_KEY`) and `ON [filegroup]`/`ON [PRIMARY]` are accepted as documented no-ops; an **unknown option is refused by name**. `DROP_EXISTING = ON` changes behaviour and is honoured or refused, never ignored. `ON ps(col)` (partition scheme) is refused. |
| D5 | Which vocabulary does `sys.indexes` speak? | SQL Server's: the primary key's index is `CLUSTERED` at `index_id 1` with `is_primary_key = 1`; declared indexes are `NONCLUSTERED` at `index_id 2..`; a keyless table gets the `index_id 0`, `type_desc = 'HEAP'` row. The engine kind (`HASH`/`BTREE`/`VECTOR`) stays on `information_schema.indexes.index_type` and in `sqlite_master.sql`. Both views read `IndexCatalog.DescribeWithKey`, so they cannot disagree. |
| D6 | Is `PRIMARY KEY CLUSTERED` accepted when `CREATE CLUSTERED INDEX` is refused? | Yes. The declared primary key **is** the table's one ordered index — exactly why `CREATE CLUSTERED INDEX` is refused (`CreateIndexInclude.ClusteredNotSupported`) — so `PRIMARY KEY CLUSTERED` is the honest spelling of what the engine does; `NONCLUSTERED` is accepted too and changes nothing. |

| D7 | `ASC`/`DESC` on a key column? | Accepted as ordering metadata; query results do not depend on it. Recorded where the schema already has a place, otherwise documented as ignored. Never refuse an `ASC`. |
| D8 | `CROSS APPLY`/`OUTER APPLY`? | Rewrite to the existing `JOIN LATERAL` / `LEFT JOIN LATERAL` support (`EnhancedSqlParser.Select.cs:1419`), not a new join algorithm. |
| D9 | `SELECT … INTO`? | Plain `INTO table` rewrites to the existing `CREATE TABLE … AS SELECT`; `INTO #temp` is refused (no temporary tables in this engine). |
| D10 | `SET IDENTITY_INSERT`? | Honoured per session (like `@variables`): `ON` allows explicit values into the named table's `IDENTITY` column and advances the counter; `OFF` restores the generated-column refusal; a second `ON` for another table is refused with SQL Server's wording. |
| D11 | Which probe fields extend for T-SQL? | `error` (expected error substring), `reopen`, `profiles`, `layouts` (default both) and `compareError`, on the shared `DialectProbeTestRunner` — so `PostgresDifferentialProbeTests` keeps passing unchanged. |
| D12 | Expected values from memory or from the engine? | **From the engine.** `TOP n PERCENT` rounding, `LEN('abc  ')` trailing blanks, `CHARINDEX('', 'abc')`, `CONVERT` style strings, error texts and `sys.*` row shapes are all pinned by a live SQL Server run. |

## 4. Functional requirements

### FR-1 — Harness parity (issue #935)

Every T-SQL probe case runs on **directory and single-file** with a fresh database per (case, layout), supports an
expected `error` substring (rows **or** error, never both), supports `reopen` between `setup` and `query`, and names the
layout in its failure text. The corpus is split into five topic files; `tests/Probes/Tsql/README.md` documents the
workflow and `scripts/run-tsql-probe.ps1` asserts `error` cases too. `PostgresDifferentialProbeTests` and
`SqliteSyntaxOracleTests` keep passing on the shared runner.

### FR-2 — Conflict matrix: foreign syntax is refused by name (issue #935)

Under `SqlDialectKind.TSql` the constructs SQL Server has no syntax for — `LIMIT`, `RETURNING`, `ON CONFLICT`, `ILIKE`,
`expr::type`, `AUTOINCREMENT`, `PRAGMA` — are refused with a message naming the construct, the active profile and the
owning dialect (spec 010 §4.2; `rowid`/`oid`/`_rowid_` already are, `SqlParser.RowId.cs:128`). Each refusal is one
probe case. Where the engine keeps accepting a spelling as a documented superset, the matrix says so instead of
claiming a refusal nobody pinned.

### FR-3 — Filtered indexes are never silently dropped (issue #936)

`CREATE [UNIQUE] INDEX … WHERE <pred>` is **refused** on both layouts and under `Sqlite` with a message naming the
index and the clause (Phase 1). No index definition is registered by a refused statement. Phase 2 (owner decision,
spec D3) adds `PersistedIndexDto.FilterExpression`, keeps non-matching rows out of the engine index, uses the index
only when the query predicate implies the filter, and reports `sys.indexes.has_filter` / `filter_definition`.

### FR-4 — Index maintenance DDL (issue #934)

- `DROP INDEX ix ON table` validates that `ix` belongs to `table` under `TSql`: an unknown table or another table's
  index is refused and **nothing is dropped**. `IF EXISTS` keeps its silence for a missing index; the table name is
  still validated. `DROP INDEX ix` without `ON` stays as it is.
- `ALTER INDEX { ix | ALL } ON table { REBUILD | REORGANIZE } [WITH ( … )]` is accepted and returns no rows (index
  data is derived and rebuilt from the rows on open); `DISABLE`, `REENABLE` and `SET ( … )` are refused by name.
- `CREATE INDEX` accepts a documented allow-list of index options (spec D4) and `ON [filegroup]`/`ON [PRIMARY]` as
  no-ops; an unknown option is refused **by name**; `DROP_EXISTING = ON` is honoured or refused, never ignored;
  `ON ps(col)` (partition scheme) is refused.
- The rules live in the shared reader beside `CreateIndexInclude` so the parser path and the single-file path accept
  and refuse the same text.

### FR-5 — Key and unique constraint spellings (issue #939)

`PRIMARY KEY [CLUSTERED|NONCLUSTERED]`, `UNIQUE [CLUSTERED|NONCLUSTERED]`, per-column `ASC`/`DESC` and the trailing
`WITH ( … ) ON [filegroup]` parse at column and table level in `CREATE TABLE` and in `ALTER TABLE … ADD CONSTRAINT`, on
both layouts. The declared constraint name is kept and reported. `PRIMARY KEY CLUSTERED` is accepted (spec D6);
`CREATE CLUSTERED INDEX` keeps its refusal; `UNIQUE NONCLUSTERED (a, b)` keeps composite-uniqueness enforcement
(#910); adding a second primary key is refused with SQL Server's wording.

### FR-6 — Index catalog in SQL Server's shape (issue #937)

`sys.indexes` is built from `IndexCatalog.DescribeWithKey`/`DistinctIndexes` and reports `object_id`, `name`,
`index_id` (`0` heap, `1` the key's ordered index, `2..` declared), `type`, `type_desc` (`HEAP`/`CLUSTERED`/
`NONCLUSTERED`), `is_unique`, `is_primary_key`, `is_unique_constraint`, `has_filter`, `filter_definition`,
`is_disabled`, `fill_factor`, `table_name` (the exact rows: `data-model.md` §2). New views `sys.index_columns`
(`key_ordinal`, `is_descending_key`, `is_included_column`, `column_id` matching `sys.columns`) and `sys.key_constraints`
(`PK`/`UQ` names); `sp_helpindex 'table'`; `OBJECT_NAME(object_id)` and `COL_NAME(object_id, column_id)` beside
`OBJECT_ID`/`TYPE_NAME`. `information_schema.indexes` and the PostgreSQL catalog views keep their rows and agree on
names and kinds (spec D5). A reopen reports the same rows.

### FR-7 — Table and query hints (issue #938)

`WITH ( … )` and the legacy `(NOLOCK)` form after a table reference are parsed in `FROM`/`JOIN`/`UPDATE`/`DELETE`/
`INSERT … SELECT`. Allow-list as documented no-ops: `NOLOCK`, `READUNCOMMITTED`, `READCOMMITTED`, `ROWLOCK`, `NOWAIT`.
Refused by name: `UPDLOCK`, `XLOCK`, `HOLDLOCK`, `TABLOCK`, `TABLOCKX`, `PAGLOCK`, `SERIALIZABLE`, `READPAST`,
`FORCESEEK`, `FORCESCAN`. `INDEX(ix)` is accepted when every named index exists on the table and refused when not.
`OPTION ( … )` accepts an allow-list of query hints (`RECOMPILE`, `MAXDOP n`, `OPTIMIZE FOR …`, `OPTIMIZE FOR
UNKNOWN`, `HASH|LOOP|MERGE JOIN`, `FORCE ORDER`, `KEEP PLAN`) and refuses an unknown option by name. Hints are
stripped quote-aware before parsing; a hint never changes a result row or swallows a join's `ON` clause.

### FR-8 — Script preamble (issue #940)

`SET NOCOUNT`, `ANSI_NULLS`, `QUOTED_IDENTIFIER`, `ANSI_PADDING`, `ANSI_WARNINGS`, `ARITHABORT`,
`CONCAT_NULL_YIELDS_NULL`, `NUMERIC_ROUNDABORT`, `XACT_ABORT`, `DATEFORMAT`, `STATISTICS IO|TIME` are parsed as
session options: `ON` accepted as a no-op where the engine already behaves that way, `OFF` refused where it would
change an answer (`ANSI_NULLS`, `QUOTED_IDENTIFIER`, and the padding/null-yield ones), an unknown option refused by
name. `SET IDENTITY_INSERT t ON|OFF` is **honoured** per session (spec D10). `USE db` is honoured for the current
database and refused otherwise. `SET TRANSACTION ISOLATION LEVEL` and `GO`/`GO n` keep working. Flags are per session
(`DialectContext.CurrentSessionKey`) and never persisted.

### FR-9 — Query syntax (issue #941)

`TOP` is rewritten at token level: `TOP (n)`, `TOP n`, `[DISTINCT] TOP`, `TOP (n) PERCENT` (SQL Server's rounding),
`TOP n WITH TIES`, and `TOP` on `UPDATE`/`DELETE`; never inside a literal or a bracketed name; a `TOP` in a subquery is
rewritten in place. `SELECT … INTO <table>` becomes `CREATE TABLE … AS SELECT`; `INTO #temp` is refused by name.
`CROSS APPLY`/`OUTER APPLY` rewrite to the existing `JOIN LATERAL`/`LEFT JOIN LATERAL` (spec D8), including
`APPLY (SELECT …)` and `APPLY (VALUES …)`. `N'…'` is accepted wherever a string literal is read.

### FR-10 — Scalar functions (issue #942)

Under the T-SQL profile the following behave as SQL Server does, each pinned by a SQL Server-verified probe case:
`CHARINDEX`, `PATINDEX`, `STUFF`, `REPLICATE`, `SPACE`, `LEFT`, `RIGHT`, `LEN` (trailing blanks excluded), `DATALENGTH`,
`QUOTENAME` (optional); `DATEPART`, `DATENAME`, `DATEFROMPARTS`, `DATETIMEFROMPARTS`, `EOMONTH`; `TRY_CAST`,
`TRY_CONVERT`, and `CONVERT` with its style code honoured (`120`, `126`, `112`, `23`, `101`; an unknown style refused by
name); `@@TRANCOUNT`, `@@ERROR`, `@@VERSION`, `@@SERVERNAME`, `@@SPID`. A T-SQL function is routed only while the
profile is active, so ANSI behaviour in the other profiles is unchanged. `FORMAT`, `PARSE`/`TRY_PARSE` and
`STRING_AGG` are out of scope and refused by name if unsupported.

### FR-11 — Process and regression rules (every issue)

Every issue: a red proof (the new test fails before the change, recorded in `tasks.md`), both storage layouts, the
wider default suite re-run, the Sonar gate read, no persisted-format break, no package/version change, an English
`docs/CHANGELOG.md` entry under `[Unreleased]`, and — for a catalogue or syntax surface — a row in
`docs/manual/query.md`'s dialect section. The SQLite oracle (88 cases), the PostgreSQL probe (10 cases), the allocation
canaries and `ReopenRoundTripMatrixTests` stay green.

## 5. User scenarios

### US1 — a SQL Server index script runs, or is refused with a reason (Priority: P1)

```sql
CREATE TABLE [dbo].[Users] (
    [Id] INT IDENTITY(1,1) NOT NULL,
    [Email] NVARCHAR(256) NOT NULL,
    CONSTRAINT [PK_Users] PRIMARY KEY CLUSTERED ([Id] ASC)
        WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON) ON [PRIMARY],
    CONSTRAINT [UQ_Users_Email] UNIQUE NONCLUSTERED ([Email] ASC)
);
CREATE UNIQUE NONCLUSTERED INDEX [IX_Users_Email] ON [dbo].[Users]([Email] ASC) INCLUDE ([Email]);
ALTER INDEX ALL ON [dbo].[Users] REBUILD;
DROP INDEX [IX_Users_Email] ON [dbo].[Users];
```

Runs under `TSql` on both layouts. `DROP INDEX [IX_Users_Email] ON [Orders]` is refused and drops nothing. Adding
`WHERE [Email] IS NOT NULL` to the index is refused by name, never silently turned into an unfiltered unique index.

**Independent test**: the probe cases in `01-indexes.json` and `02-ddl-constraints.json` plus the in-process assertion
in `TsqlDifferentialProbeTests`.

### US2 — a filtered unique index never lies (Priority: P1)

`CREATE UNIQUE INDEX ux ON users(email) WHERE email IS NOT NULL` followed by two rows with a NULL email: SQL Server
accepts both (the predicate excludes them); today SharpCoreDB refuses the second. After #936 the statement is refused at
creation, so the client learns at DDL time instead of at insert time.

### US3 — a T-SQL tool introspects indexes (Priority: P2)

`SELECT name, type_desc, is_primary_key FROM sys.indexes WHERE object_id = OBJECT_ID('t')` returns the primary key's
row (`CLUSTERED`, `is_primary_key = 1`), `sys.index_columns` lists key columns then `INCLUDE` columns,
`sys.key_constraints` reports `PK`/`UQ` names, `EXEC sp_helpindex 't'` works — with SQL Server's vocabulary and the
same names `information_schema.indexes` reports.

### US4 — an SSMS / EF migration script runs (Priority: P1)

`SET ANSI_NULLS ON` / `SET QUOTED_IDENTIFIER ON` / `SET NOCOUNT ON` / `GO` / `USE [db]` /
`SET IDENTITY_INSERT [dbo].[Statuses] ON` / `INSERT …` / `SET IDENTITY_INSERT … OFF` runs end-to-end; an option the
engine cannot honour (`QUOTED_IDENTIFIER OFF`, `ANSI_NULLS OFF`) is refused by name instead of silently changing
answers.

### US5 — T-SQL query syntax behaves like SQL Server (Priority: P2)

`SELECT TOP 2 PERCENT …`, `SELECT TOP 2 WITH TIES … ORDER BY k`, `UPDATE TOP (1) …`, `DELETE TOP (1) …`,
`SELECT a INTO copy FROM t`, `FROM t CROSS APPLY (SELECT …) x`, `FROM t WITH (NOLOCK)`, `OPTION (RECOMPILE)` return
what SQL Server returns; `WITH (UPDLOCK)`, `OPTION (BOGUS)`, `WITH (INDEX(nope))` and `INTO #tmp` are refused by name.

### US6 — the daily scalar functions exist (Priority: P3)

`CHARINDEX`, `STUFF`, `DATEPART`, `DATENAME`, `DATEFROMPARTS`, `EOMONTH`, `TRY_CAST`, `TRY_CONVERT`,
`CONVERT(VARCHAR, d, 120)`, `LEN('abc  ')` = 3, `@@TRANCOUNT` return SQL Server's answers.

## 6. Non-goals

Temporary tables (`#tmp`, `##global`), control flow (`IF`, `WHILE`, `BEGIN … END`, `TRY … CATCH`, `THROW`,
`RAISERROR`, `PRINT`, `GOTO`, labels), table variables (`DECLARE @t TABLE`), `PIVOT`/`UNPIVOT`, `FOR JSON`/`FOR XML`,
`sp_executesql`/dynamic SQL, `CREATE STATISTICS`/`UPDATE STATISTICS`, partitioned tables and partition schemes
(`ON ps(col)`), `CREATE CLUSTERED INDEX` (kept refused, #931), `sp_help`/`sp_columns` beyond `sp_helpindex`,
`SET IDENTITY_INSERT` across linked/bulk paths, `FORMAT`/`PARSE`/`TRY_PARSE`/`STRING_AGG`, `WITH SCHEMABINDING`,
`ALTER SCHEMA`/`CREATE SCHEMA … AUTHORIZATION` beyond what #874 shipped, `MERGE … OUTPUT` (separate from this scope).

## 7. Phases and issue mapping

| Phase | Issue | Content | Blocks |
|---|---|---|---|
| 0 | epic #943 | this spec, plan, tasks, data-model, contracts, quickstart, checklist | — |
| 1 | #935 | harness: both layouts, `error`, `reopen`, corpus split, refusal matrix, README, probe script | every corpus task |
| 2a | #936 | filtered-index **refusal** (both layouts, `TSql` + `Sqlite`); Phase 2 design recorded, not started | #937 `has_filter` |
| 2b | #934 | `DROP INDEX … ON table` validation, `ALTER INDEX … REBUILD/REORGANIZE`, `WITH ( … )` option allow-list, `ON [filegroup]` | #939's `WITH` tail |
| 2c | #939 | `PRIMARY KEY CLUSTERED`, `UNIQUE NONCLUSTERED`, `ASC`/`DESC`, constraint `WITH ( … ) ON [filegroup]` | #937 `sys.key_constraints` |
| 2d | #937 | `sys.indexes` shape, `sys.index_columns`, `sys.key_constraints`, `sp_helpindex`, `OBJECT_NAME`/`COL_NAME` | — |
| 3a | #940 | `SET` preamble, `SET IDENTITY_INSERT`, `USE` | real scripts of 3b–3c |
| 3b | #941 | `TOP` token rewrite (PERCENT/WITH TIES/DML), `SELECT … INTO`, `APPLY`, `N'…'` | — |
| 3c | #938 | table hints, `INDEX(ix)`, `OPTION ( … )` | — |
| 3d | #942 | scalar functions + `CONVERT` style + `@@` variables | — |
| 4 | epic #943 | close-out: docs, SC-1..SC-6 measured, live SQL Server run recorded | — |

## 8. Acceptance tests

Test classes (default CI filter), mapped to the issues:

| Class (new unless stated) | Issues | What it pins |
|---|---|---|
| `TsqlDifferentialProbeTests` (existing) | #935, all | every corpus case on both layouts, rows **or** expected error, `reopen` |
| `TsqlIndexMaintenanceTests` | #934 | `DROP INDEX … ON` validation, `ALTER INDEX … REBUILD/REORGANIZE`, refused `DISABLE`, option allow-list, unknown option by name |
| `FilteredIndexRefusalTests` | #936 | `WHERE` refused on both layouts under `TSql`, `Sqlite` and `Native`; no definition registered; reopen shows none (phase 1 **implemented 2026-12-26**: red 12/12 → green 12/12) |
| `TsqlConstraintSyntaxTests` | #939 | `PRIMARY KEY CLUSTERED`, `UNIQUE NONCLUSTERED`, `ASC`/`DESC`, `WITH ( … ) ON [PRIMARY]`, constraint name, second PK refused |
| `TsqlIndexCatalogTests` | #937 | `sys.indexes` rows (PK `CLUSTERED` `is_primary_key=1`, declared `NONCLUSTERED`, heap), `sys.index_columns`, `sys.key_constraints`, `sp_helpindex`, `OBJECT_NAME`/`COL_NAME`, reopen parity |
| `TsqlHintTests` | #938 | no-op hints, refused lock hints, `INDEX(ix)` validation, `OPTION ( … )` allow-list, join `ON` preserved |
| `TsqlScriptPreambleTests` | #940 | the SSMS preamble, `SET IDENTITY_INSERT` honoured, refused `QUOTED_IDENTIFIER OFF`/`ANSI_NULLS OFF`, `USE`, per-session isolation |
| `TsqlTopAndQuerySyntaxTests` | #941 | `TOP … PERCENT`, `WITH TIES`, `TOP` on `UPDATE`/`DELETE`, subquery `TOP`, `SELECT … INTO`, refused `INTO #tmp`, `CROSS`/`OUTER APPLY`, `N'…'` |
| `TsqlFunctionParityTests` | #942 | every function row of `contracts/tsql-index-syntax.md`, `LEN` trailing blanks, `CONVERT` styles, `TRY_*`, `@@` variables |
| `SqliteSyntaxOracleTests` (existing) | #935, #936 | 88 cases stay green; the shared `CREATE INDEX … WHERE` refusal is pinned in the SQLite corpus as an expected error |
| `PostgresDifferentialProbeTests` (existing) | #935 | 10 cases stay green on the extended runner |

Every new class runs over `directory` and `single-file` (the `[Theory] [InlineData(false)] [InlineData(true)]` shape
`TsqlProfileTests` already uses) and records a red proof in `tasks.md`.

## 9. Risks

- **Refusal vs. compatibility.** Refusing `LIMIT`/`RETURNING` under `TSql` (#935) and `WHERE` in `CREATE INDEX`
  (#936) turns silent acceptance into an error. Mitigation: every refusal is one probe case with the SQL Server message
  it corresponds to, and the CHANGELOG names the behaviour change; other profiles are untouched.
- **Error-text drift.** SQL Server messages differ between versions and editions. Mitigation: the probe compares what
  the owner's SQL Server 2022 container returns (`scripts/run-tsql-probe.ps1`), and the in-process expectation is the
  checked-in string, never re-derived at test time.
- **`sys.indexes` vocabulary.** Reporting `CLUSTERED` for the primary key and `NONCLUSTERED` for the declared indexes
  changes what `TsqlPhase4CompletionTests` reads (`type_desc`), and the engine kind moves out of that column.
  Mitigation: spec D5 fixes the mapping, `information_schema.indexes.index_type` keeps the engine kind, and both views
  read `IndexCatalog.DescribeWithKey`; the existing test asserts the name only.
- **Preprocessor fragility.** `TOP`, hints and `APPLY` are text rewrites. Mitigation: quote-aware scanning through
  `SqlLiteralScanner`/`SqlIdentifierScanner`, a unit test per rewrite with literals and bracketed names in the
  statement, and the existing preprocessor tests stay green.
- **Single-file drift.** The single-file DDL has its own parser (`DatabaseExtensions`). Mitigation: every new clause
  lives in `Services/` beside `CreateIndexInclude` and both paths call it (#931 pattern).
- **Scope creep.** Temp tables, control flow and statistics are excluded in §6; if one is needed it becomes its own
  spec/issue rather than an extra clause here.

## 10. References

- Epic #943; child issues #934, #935, #936, #937, #938, #939, #940, #941, #942.
- `specs/010-dialect-profiles-ulid-rowid/spec.md` §3 (conflict matrix), §4.2 (profile contract), §6 Phase 4 (T-SQL).
- `specs/011-index-usage-redundancy/spec.md`, `specs/012-covering-index-payload/spec.md` (index catalogue sources).
- Issues #931 (covering-index DDL), #932 (covering payload), #933 (usage/redundancy), #910 (composite UNIQUE),
  #874 (metadata contract), #848 (T-SQL Phase 4), #789 (ANSI conformance).
- `tests/SharpCoreDB.Tests/SqliteSyntaxOracleTests.cs`, `SqliteOracleHarness.cs`, `PostgresDifferentialProbeTests.cs`,
  `TsqlDifferentialProbeTests.cs`, `TsqlProfileTests.cs`, `TsqlPhase4CompletionTests.cs`, `DialectProbeTestRunner.cs`.
- `tests/Probes/Sqlite/README.md`, `tests/Probes/Tsql/probes.json`, `scripts/run-tsql-probe.ps1`,
  `scripts/run-postgres-probe.ps1`.
- `src/SharpCoreDB/Services/CreateIndexInclude.cs`, `SqlParser.DDL.cs`, `SqlParser.TSql*.cs`, `TsqlSqlFunctions.cs`,
  `TsqlBatchSplitter.cs`, `SqlErrors.cs`; `src/SharpCoreDB/DatabaseExtensions.cs`; `src/SharpCoreDB/DataStructures/IndexCatalog.cs`;
  `src/SharpCoreDB/Database/DatabaseCatalogDto.cs`.
- `AGENTS.md`, `.clinerules/40-definition-of-done.md`, `.specify/memory/constitution.md`.






