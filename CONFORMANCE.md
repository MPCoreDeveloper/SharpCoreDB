# ANSI SQL Conformance Profile — SharpCoreDB

Target profile (issue #789): **ISO/IEC 9075:2023 Core** as a closed, self-assessed profile, plus a declared list of
optional feature packages. No public official conformance suite exists for SQL:2023, so every row below is pinned by
tests in this repository and guarded by `ConformanceProfileTests` (CI): the gate fails when this file loses a required
section, a row loses its status, or a pinned test class disappears from the suite.

Status: `Supported` (implemented and pinned) · `Partial` (implemented subset, pinned) · `Not supported` (open gap).

## Core feature areas

| Area | Feature area | Status | Pinned by |
|------|--------------|--------|-----------|
| A | Core literals & expressions (typed/temporal literals, ISO-8601 temporal values, EXTRACT/SUBSTRING/TRIM/POSITION, IS [NOT] DISTINCT FROM, BETWEEN SYMMETRIC, SIMILAR TO, quantified comparisons, CAST) | Supported | AnsiPhase1bTests, AnsiExpressionCompatTests, SqlLiteralCultureTests |
| B | Table expressions, joins and standard paging (OFFSET/FETCH WITH TIES, VALUES, derived tables, LATERAL, comma/NATURAL/USING joins, set operations) | Supported | AnsiPhase2Tests, AnsiPhase2bTests, JoinNaturalUsingCommaTests, SetOperationTests |
| C | Grouping and filtered aggregates (ROLLUP, CUBE, GROUPING SETS, GROUPING, aggregate FILTER, LISTAGG) | Supported | AnsiPhase3Tests, AnsiPhase3bTests |
| D1 | FK enforcement and referential actions (ON DELETE/UPDATE CASCADE/RESTRICT/SET NULL, orphan INSERT rejection, DEFERRABLE) | Supported | AnsiPhase4jTests |
| D2 | Computed generated columns (GENERATED ALWAYS AS (expr) [STORED\|VIRTUAL]; a write to one is refused, as in SQLite) | Supported | AnsiPhase4gTests, GeneratedColumnWriteTests |
| D3 | Identity columns (GENERATED {ALWAYS\|BY DEFAULT} AS IDENTITY) | Supported | AnsiPhase4eTests |
| D4 | Named table constraints (PRIMARY KEY, CHECK) on both storages | Supported | AnsiPhase4aTests, AnsiPhase4dTests, TableCheckConstraintTests |
| D5 | CREATE TABLE AS SELECT (CTAS) | Supported | AnsiPhase4aTests |
| D6 | TRUNCATE TABLE | Supported | AnsiPhase4aTests |
| D7 | MERGE (USING table/subquery, WHEN [NOT] MATCHED UPDATE/DELETE/INSERT) | Supported | AnsiPhase4hTests |
| D8 | ALTER TABLE defaults and constraints (SET/DROP DEFAULT, ADD/DROP CONSTRAINT) | Supported | AnsiPhase4cTests, AnsiPhase4dTests |
| D9 | View column lists | Supported | AnsiPhase4bTests |
| D10 | WITH [LOCAL\|CASCADED] CHECK OPTION | Supported | AnsiPhase4bTests |
| D11 | Schemas (CREATE/DROP SCHEMA, schema-qualified names) | Supported | AnsiPhase4iTests |
| D12 | Sequence objects (CREATE/DROP SEQUENCE, NEXT VALUE FOR) | Supported | AnsiPhase4fTests |
| D13 | INSERT DEFAULT VALUES and ON CONFLICT upserts | Supported | AnsiPhase4aTests, OnConflictUpsertTests |
| E | Transaction statements through SQL (BEGIN/START TRANSACTION, COMMIT, ROLLBACK, SET TRANSACTION ISOLATION LEVEL) | Supported | AnsiPhase5Tests, DdlInTransactionTests, SavepointFollowupTests, TransactionReadYourWritesTests |
| E2 | Savepoints (SAVEPOINT, RELEASE SAVEPOINT, ROLLBACK TO SAVEPOINT) | Supported | AnsiPhase5SavepointTests |

## Declared optional packages

Only the packages listed here are declared; every other optional package is outside the profile.

| Package | Feature area | Status | Pinned by |
|---------|--------------|--------|-----------|
| T121 WITH | Non-recursive common table expressions (including WITH before DML) | Supported | CommonTableExpressionTests, CommonTableExpressionEdgeTests |
| T611 OLAP | Basic OLAP operations — window functions, named WINDOW, ROWS/RANGE/GROUPS frames | Supported | WindowFunctionTests, WindowFunctionErrorTests |
| Grouped operations | ROLLUP, CUBE, GROUPING SETS, GROUPING(), aggregate FILTER, LISTAGG … WITHIN GROUP, an ORDER BY inside an aggregate's parentheses (`group_concat(x, sep ORDER BY k DESC)`, SQLite 3.44) | Supported | AnsiPhase3Tests, AnsiPhase3bTests, SqliteSyntaxOracleTests |
| SQL/PSM procedures | CREATE PROCEDURE / EXEC stored procedures | Partial | DdlProcedureViewTriggerTests |
| SQL/JSON | SQL:2023 JSON query and constructor functions in the default (`Native`) surface: `JSON_VALUE`, `JSON_QUERY` (`RETURNING`, `WITH\|WITHOUT [ARRAY] WRAPPER`, `ON EMPTY`, `ON ERROR`), `JSON_EXISTS` (`[TRUE\|FALSE\|UNKNOWN\|ERROR] ON ERROR`), `JSON_OBJECT` / `JSON_ARRAY` (`[KEY] k VALUE v`, `NULL\|ABSENT ON NULL`), `JSON_ARRAYAGG` / `JSON_OBJECTAGG` (inner `ORDER BY`, `DISTINCT`, `NULL\|ABSENT ON NULL`), `JSON_TABLE … COLUMNS ( … )` (`PATH`, `FOR ORDINALITY`, `EXISTS`, one level of `NESTED PATH`, `EMPTY\|ERROR ON ERROR`) and the `IS JSON` predicate — alongside SQLite's `json_*` spellings. Outside the subset: the SQL/JSON path language beyond the engine's `$`-paths (filters, lax array unwrapping, strict-mode errors — a leading `lax`/`strict` word is accepted and ignored), column-level `ON EMPTY`/`ON ERROR` clauses, `NESTED PATH` more than one level deep (refused by name), `FILTER (WHERE …)` on the JSON aggregates, and `JSON_SERIALIZE` | Partial | SqlJsonAnsiTests |
| SQL/XML | XML functions and XML type | Not supported | — |
| System-versioned temporal tables | SQL `PERIOD FOR SYSTEM_TIME` / `SYSTEM_TIME` clauses are not supported; the EF Core provider supports temporal period mappings — `HasPeriodStart`/`HasPeriodEnd`, the `<table>_History` table, the write path that versions UPDATE/DELETE, and the `TemporalAll`/`TemporalAsOf` query operators. Period columns map to regular CLR properties through the EF Core 11 temporal table builder (`IsTemporal(t => t.HasPeriodStart(e => e.PeriodStart))`), and `TemporalPeriodPropertyBuilder.IsHidden(false)` makes them join the entity `SELECT` (hidden by default; the SQL Server `HIDDEN` DDL keyword itself has no engine flag) | Partial | TemporalPeriodMappingTests, TemporalPeriodClrPropertyTests |
| MATCH_RECOGNIZE | Row pattern recognition | Not supported | — |

## Open Core gaps

None — every Core area above is `Supported` on both storage layouts. The optional packages marked `Not supported`
(SQL/XML, `MATCH_RECOGNIZE`) are declared out of scope, not Core gaps; SQL/JSON is `Partial` (the ANSI SQL:2023
`JSON_VALUE`/`JSON_QUERY`/`JSON_EXISTS`, the `JSON_OBJECT`/`JSON_ARRAY` constructors, the `JSON_ARRAYAGG`/
`JSON_OBJECTAGG` aggregates, `JSON_TABLE` with one level of `NESTED PATH` and the `IS JSON` predicate are implemented
and pinned by `SqlJsonAnsiTests`; the SQL/JSON path language beyond the engine's `$`-paths and the column-level
`ON EMPTY`/`ON ERROR` clauses are not); system-versioned temporal tables are `Partial` (SQL `SYSTEM_TIME` clauses
unsupported, EF Core period mappings supported).

Savepoints run inside an active transaction through per-layout snapshots: the directory layout snapshots its
write-behind storage transaction buffers (`Storage.CaptureTransactionSavepoint`), single-file storage snapshots the
tables' rows. `SAVEPOINT` without an active transaction is rejected. DDL joins the transaction (issue #974, decision
D1, as in SQLite): a `CREATE TABLE`, `DROP TABLE` or `ALTER TABLE … ADD COLUMN` inside an active transaction is undone
by `ROLLBACK` and by `ROLLBACK TO SAVEPOINT` past it, and kept by `COMMIT`, the same way on both storage layouts (a
dropped table leaves the catalogue at once and its data file is removed at the commit point). `DEFERRABLE INITIALLY
DEFERRED` foreign keys are accepted and their checks run at statement time.

Still open in row E (the follow-ups of issue #974 and the open findings of #969/#995/#974): `CREATE INDEX` / `DROP INDEX`
and `CREATE VIEW` / `DROP VIEW` run inside a transaction are not in the DDL transaction log yet — a `ROLLBACK` leaves
them in place — and the multi-writer MVCC layout's DDL path is not exercised by the DDL-in-transaction tests. The
reported cases themselves (writes after `CREATE TABLE` in a transaction, `ROLLBACK TO SAVEPOINT` after a read, DDL
undone by `ROLLBACK`) are fixed on master and pinned by `CreateTableInTransactionTests`, `SavepointFollowupTests` and
`DdlInTransactionTests`; those three issues stay open until the reporter's confirmation run.
