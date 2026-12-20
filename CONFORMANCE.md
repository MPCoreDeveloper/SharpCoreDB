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
| D1 | FK enforcement and referential actions (ON DELETE/UPDATE CASCADE/RESTRICT/SET NULL, orphan INSERT rejection, DEFERRABLE) | Not supported | — |
| D2 | Computed generated columns (GENERATED ALWAYS AS (expr) [STORED\|VIRTUAL]) | Supported | AnsiPhase4gTests |
| D3 | Identity columns (GENERATED {ALWAYS\|BY DEFAULT} AS IDENTITY) | Supported | AnsiPhase4eTests |
| D4 | Named table constraints (PRIMARY KEY, CHECK) on both storages | Supported | AnsiPhase4aTests, AnsiPhase4dTests, TableCheckConstraintTests |
| D5 | CREATE TABLE AS SELECT (CTAS) | Supported | AnsiPhase4aTests |
| D6 | TRUNCATE TABLE | Supported | AnsiPhase4aTests |
| D7 | MERGE (USING table/subquery, WHEN [NOT] MATCHED UPDATE/DELETE/INSERT) | Supported | AnsiPhase4hTests |
| D8 | ALTER TABLE defaults and constraints (SET/DROP DEFAULT, ADD/DROP CONSTRAINT) | Supported | AnsiPhase4cTests, AnsiPhase4dTests |
| D9 | View column lists | Supported | AnsiPhase4bTests |
| D10 | WITH [LOCAL\|CASCADED] CHECK OPTION | Supported | AnsiPhase4bTests |
| D11 | Schemas (CREATE/DROP SCHEMA, schema-qualified names) | Not supported | — |
| D12 | Sequence objects (CREATE/DROP SEQUENCE, NEXT VALUE FOR) | Supported | AnsiPhase4fTests |
| D13 | INSERT DEFAULT VALUES and ON CONFLICT upserts | Supported | AnsiPhase4aTests, OnConflictUpsertTests |
| E | Transaction statements through SQL (BEGIN/START TRANSACTION, COMMIT, ROLLBACK, SET TRANSACTION ISOLATION LEVEL) | Supported | AnsiPhase5Tests |
| E2 | Savepoints (SAVEPOINT, RELEASE SAVEPOINT, ROLLBACK TO SAVEPOINT) | Not supported | — |

## Declared optional packages

Only the packages listed here are declared; every other optional package is outside the profile.

| Package | Feature area | Status | Pinned by |
|---------|--------------|--------|-----------|
| T121 WITH | Non-recursive common table expressions (including WITH before DML) | Supported | CommonTableExpressionTests, CommonTableExpressionEdgeTests |
| T611 OLAP | Basic OLAP operations — window functions, named WINDOW, ROWS/RANGE/GROUPS frames | Supported | WindowFunctionTests, WindowFunctionErrorTests |
| Grouped operations | ROLLUP, CUBE, GROUPING SETS, GROUPING(), aggregate FILTER, LISTAGG … WITHIN GROUP | Supported | AnsiPhase3Tests, AnsiPhase3bTests |
| SQL/PSM procedures | CREATE PROCEDURE / EXEC stored procedures | Partial | DdlProcedureViewTriggerTests |
| SQL/JSON | JSON query functions (JSON_VALUE, JSON_QUERY, JSON_TABLE, IS JSON) | Not supported | — |
| SQL/XML | XML functions and XML type | Not supported | — |
| System-versioned temporal tables | PERIOD FOR SYSTEM_TIME, SYSTEM_TIME clauses | Not supported | — |
| MATCH_RECOGNIZE | Row pattern recognition | Not supported | — |

## Open Core gaps

The Core areas marked `Not supported` above are the remaining Core gaps of this profile:

- **D1 — FK enforcement.** Foreign keys are parsed and stored on both layouts, but an orphan `INSERT` and the
  referential actions (`ON DELETE`/`ON UPDATE` CASCADE, RESTRICT, SET NULL, SET DEFAULT) are not enforced yet, and
  `DEFERRABLE` is accepted without a deferred check.
- **D11 — Schemas.** `CREATE SCHEMA` / `DROP SCHEMA` are not implemented; a schema-qualified name such as `s1.x` does
  not resolve in UPDATE/DELETE (CREATE TABLE / INSERT / SELECT accept the dotted table name as-is).
- **E2 — Savepoints.** Neither storage engine has nested-transaction or undo-log machinery; `SAVEPOINT`,
  `RELEASE SAVEPOINT` and `ROLLBACK TO SAVEPOINT` raise `NotSupportedException` naming that limitation.
