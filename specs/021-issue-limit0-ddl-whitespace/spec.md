# Feature Specification: P1 correctness follow-ups #1165–#1166

**Feature Branch**: `mpcoredeveloper-fix-p1-issues-1165-1166` (spec-kit feature directory `021-issue-limit0-ddl-whitespace`)

**Created**: 2026-12-31

**Status**: Implemented — fixes and regression tests for issues #1165 and #1166; new suites red before the fixes
and green after.

**Input**: Two priority-p1 bug reports against 2.3.22:

- #1165 — `SELECT COUNT(*) ... LIMIT 0` returns one row instead of zero.
- #1166 — `CREATE TABLE` with two spaces, a newline or a tab between `CREATE` and `TABLE` throws
  `ArgumentNullException(_tableFactory)`.

## User Scenarios & Testing

### User Story 1 — Aggregate and simple SELECT queries honour `LIMIT 0` (#1165, P1)

`LIMIT 0` returns zero rows for aggregate and non-aggregate SELECT on both storage layouts, for encrypted and
plaintext single-file databases, while every positive/negative LIMIT form keeps its SQLite result.

**Invariants**:
- No query may return a row when its applied `LIMIT` is 0.
- `OFFSET` past the single aggregate row yields zero rows.
- `LIMIT -1` keeps meaning "no limit" and returns the aggregate row.
- Positive limits on aggregate and non-aggregate queries are unchanged.

**Reference rows** (SQLite 3.x is the reference; all rows run on directory, plaintext single-file and encrypted
single-file unless noted):

| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| 1 | `SELECT COUNT(*) AS cnt FROM t LIMIT 0` over 5 rows | 0 rows | `LimitZeroIssue1165Tests.CountStar_LimitZero_ReturnsZeroRows` |
| 2 | `SELECT COUNT(*) AS cnt FROM t LIMIT 0 OFFSET 0` / `LIMIT 1 OFFSET 1` / `LIMIT 1, 0` | 0 rows | `LimitZeroIssue1165Tests.CountStar_LimitZero_ReturnsZeroRows` |
| 3 | `SELECT COUNT(*) AS cnt FROM t WHERE id <= 3 LIMIT 0` | 0 rows | `LimitZeroIssue1165Tests.CountStar_LimitZero_ReturnsZeroRows` |
| 4 | `SELECT COUNT(v) AS cnt FROM t LIMIT 0` and `SELECT SUM(id) AS s FROM t LIMIT 0` | 0 rows | `LimitZeroIssue1165Tests.CountStar_LimitZero_ReturnsZeroRows` |
| 5 | `SELECT v, COUNT(*) AS n FROM t GROUP BY v LIMIT 0` | 0 rows | `LimitZeroIssue1165Tests.CountStar_LimitZero_ReturnsZeroRows` |
| 6 | `SELECT COUNT(*) AS cnt FROM t a JOIN t b ON a.id = b.id LIMIT 0` | 0 rows | `LimitZeroIssue1165Tests.CountStar_LimitZero_ReturnsZeroRows` |
| 7 | `SELECT COUNT(*) AS cnt FROM t LIMIT 1` / `LIMIT -1` / `LIMIT 2 OFFSET 0` / `LIMIT 0, 1` | 1 row, value 5 | `LimitZeroIssue1165Tests.CountStar_PositiveOrNegativeLimit_ReturnsTheAggregateRow` |
| 8 | `SELECT id FROM t LIMIT 0`, `SELECT * FROM t LIMIT 0`, `SELECT id FROM t WHERE id = 1 LIMIT 0` | 0 rows | `LimitZeroIssue1165Tests.SimpleSelect_LimitZero_ReturnsZeroRows` |
| 9 | Parameterized compiled plan `SELECT Name FROM Users LIMIT 0` over 2 rows | 0 rows | `CompiledQueryExecutorTests.ExecuteParameterized_LimitZero_ReturnsNoRows` |
| 10 | Projection streaming helper with `LIMIT 0` over one row | 0 rows | `CompiledQueryExecutorTests.ProjectionExecutor_LimitOffsetWithLimitZero_ReturnsNoRows` |

**State checklist**: no index, cache, counter or transaction state is changed by these SELECTs; the cached-plan and
typed-projection paths are covered by rows 9–10 and repeated execution of row 1 in the same test.

### User Story 2 — DDL keyword whitespace is equivalent on both layouts (#1166, P1)

`CREATE  TABLE`, `CREATE\nTABLE`, `CREATE\r\nTABLE` and `CREATE\tTABLE` create a usable table on both layouts, in
encrypted and plaintext modes, and the table survives close and reopen. Sibling DDL statements with the same
whitespace forms route through the same paths without throwing.

**Invariants**:
- No whitespace spelling of `CREATE TABLE` throws `ArgumentNullException`.
- The created table accepts `INSERT` and returns the row from `SELECT` now and after reopen.
- `CREATE TABLE IF NOT EXISTS` with extra whitespace stays a no-op when the table exists.
- No schema change is lost on close because schema-change detection missed a newline or tab after `CREATE`,
  `ALTER` or `DROP`.

**Reference rows** (SQLite 3.x is the reference; rows run on directory, plaintext single-file and encrypted
single-file):

| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| 1 | `CREATE  TABLE t (...)`, `CREATE\nTABLE t (...)`, `CREATE\r\nTABLE t (...)`, `CREATE\tTABLE t (...)`, mixed case with leading whitespace | table created, row round-trips after reopen | `DdlWhitespaceIssue1166Tests.CreateTable_AnyWhitespaceBetweenCreateAndTable_CreatesAndUsesTheTable` |
| 2 | `CREATE  TABLE  IF  NOT  EXISTS t (...)` | duplicate is a no-op | `DdlWhitespaceIssue1166Tests.CreateTable_AnyWhitespaceBetweenCreateAndTable_CreatesAndUsesTheTable` |
| 3 | Reporter sequence: control table + double-space, newline and tab tables on one connection | all four tables exist and connection remains usable | `DdlWhitespaceIssue1166Tests.ReporterSequence_DoubleSpaceNewlineAndTab_AllCreateAndConnectionRemainsUsable` |
| 4 | `CREATE  TABLE`, `ALTER  TABLE`, `CREATE  INDEX`, `CREATE\tVIEW`, `CREATE  TABLE  IF  NOT  EXISTS`, `DROP  VIEW`, `DROP\tTABLE` | every statement routed; view returns the inserted row; dropped table is gone | `DdlWhitespaceIssue1166Tests.SiblingDdlStatements_WhitespaceBetweenKeywords_AreRouted` |
| 5 | PostgreSQL wire `CREATE  TABLE` / `CREATE\nTABLE` / `CREATE\tTABLE` / `DROP  TABLE` | `CREATE TABLE` / `DROP TABLE` command tags | `BinaryProtocolCommandTagTests.HandleQueryAsync_DdlWithWhitespaceBetweenKeywords_ShouldReportTheDdlTag` |

**State checklist**: DDL catalog/directory entries are exercised by the reopen in row 1 on both layouts; duplicate
`IF NOT EXISTS`, view creation/drop and table drop are covered by rows 2 and 4; there is no transaction state in
these statements (existing DDL transaction tests remain green).
