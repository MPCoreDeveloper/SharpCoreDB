# Acceptance matrix — reference rows, invariants and checklists per finding

**Feature**: `specs/017-outside-review-2026-12` | **Created**: 2026-12-26

**How to read this**: every row is a **reference result measured from SQLite 3.x (live, through the project's oracle)**
unless the column says PostgreSQL 18. A row without a test name is not done; a test that contradicts a row is a defect
in the test. The three blocks at the end (state checklist, sibling checklist, acceptance block) are the review's own
appendix G, adopted verbatim (decision D3).

Base table for every SQL row: `CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)` with rows `(1,'x',10)`,
`(2,'y',20)`, `(3,'z',30)`, unless the row changes it. "Both" = directory layout and single-file layout.

## E.10 — #969 · single-file · `BEGIN; CREATE TABLE u(id INTEGER PRIMARY KEY); ROLLBACK`, then `UPDATE t SET n=7 WHERE id=1`, `INSERT INTO t (2,20)`, then **reopen**

Invariants: (I1) a table created inside a transaction is undone by `ROLLBACK` or the statement is refused; (I2) a failed
`COMMIT`/`ROLLBACK` never leaves the connection silently inside the transaction; (I3) no later write reports success
while a transaction is open.

| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| 1 | `CREATE TABLE t(id INTEGER PRIMARY KEY, n INTEGER)`; `INSERT (1,10)`; `BEGIN`; `CREATE TABLE u(id INTEGER PRIMARY KEY)`; `ROLLBACK`; reopen | table `u` does not exist; sum 10 | `Rollback_AfterCreateTable_RemovesTable_SingleFile` |
| 2 | …then `UPDATE t SET n=7 WHERE id=1`; `INSERT INTO t VALUES (2,20)`; reopen; `SELECT SUM(n) FROM t` | `27` | `WritesAfterTransaction_CreateTableInTransaction_SurviveReopen_SingleFile` |
| 3 | same with `COMMIT` instead of `ROLLBACK` | `u` exists; sum `27` | `Commit_AfterCreateTable_KeepsBothTableAndWrites_SingleFile` |
| 4 | same through `BeginTransaction()` / `Commit()` / `Rollback()` | the same results as SQL `BEGIN` | `AdoTransaction_CreateTableInTransaction_MatchesSqlBegin_SingleFile` |
| 5 | SQL `BEGIN` again while the previous one is still open | either a clean refusal or a working new transaction — never a write that reports success and is lost | `Begin_WhilePreviousTransactionLeftOpen_DoesNotLoseWrites_SingleFile` |

## E.11 — #970 · single-file · after a `ROLLBACK` the file must be valid on disk before the call returns

Invariants: (I1) `ROLLBACK` followed by a process kill leaves a readable database; (I2) `ROLLBACK` followed by a second
transaction that is closed, or is killed, leaves a readable database; (I3) no uncommitted value survives.

| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| 1 | 50 rows; `BEGIN`; `UPDATE t SET n=0 WHERE id=1`; `ROLLBACK`; **process kill**; reopen | `SELECT SUM(n) FROM t` = `1275` (2.3.21: 10 of 10 unreadable) | `Rollback_ThenProcessKill_ReopenReadsDatabase_SingleFile` |
| 2 | 50 rows; tx1 `UPDATE` disposed without commit; `BeginTransaction()`; `UPDATE`; **close the connection**; reopen | sum `1275` (2.3.21: 10 of 10 unreadable) | `Rollback_ThenSecondTransactionClosed_ReopenReadsDatabase_SingleFile` |
| 3 | #1 with a normal close after the `ROLLBACK` | readable, sum `1275` (the control that already passes) | `Rollback_ThenNormalClose_ReopenReadsDatabase_SingleFile` |
| 4 | #1 followed by a committed write | readable; both the restored and the committed value present | `Rollback_ThenCommittedWrite_ReopenReadsDatabase_SingleFile` |

## E.1 — #972 · directory · `ROLLBACK` must restore the index with the row

Invariants: (I1) after `ROLLBACK`, no read — indexed or scan — returns a rolled-back value; (I2) the indexed read and the
read without the index agree; (I3) I1/I2 hold after a reopen.

| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| 1 | `CREATE INDEX ix ON t(a)`; `BEGIN`; `UPDATE t SET a='chg' WHERE id=1`; `ROLLBACK`; `SELECT id FROM t WHERE a='x'` | `1` | `Rollback_IndexedRead_FindsOriginalValue_BothLayouts` |
| 2 | same sequence; `SELECT id FROM t WHERE a='chg'` | empty | `Rollback_IndexedRead_FindsNoRolledBackValue_BothLayouts` |
| 3 | `CREATE INDEX ix ON t(n)`; `BEGIN`; `DELETE FROM t WHERE id=1`; `ROLLBACK`; `SELECT id FROM t WHERE n=10` | `1` | `Rollback_IndexedDelete_RestoresIndexEntry_BothLayouts` |
| 4 | #1, then close and reopen, then `SELECT id FROM t WHERE a='x'` | `1` | `Rollback_ThenReopen_IndexedRead_FindsOriginalValue_BothLayouts` |

## E.12 — #975 · directory · a transaction sees its own `UPDATE`/`DELETE` through every read

Invariant: (I1) inside a transaction, the keyed read, the scan, the aggregate and the join see the same state; (I2) they
never disagree on either layout.

| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| 1 | `BEGIN`; `UPDATE t SET n=0 WHERE id=1`; `SELECT id, a, n FROM t ORDER BY id` | row 1 has `n=0` | `Transaction_OwnUpdate_Scan_SeesNewValue_BothLayouts` |
| 2 | …then `SELECT SUM(n) FROM t` | `50` | `Transaction_OwnUpdate_Aggregate_SeesNewValue_BothLayouts` |
| 3 | `BEGIN`; `DELETE FROM t WHERE id=1`; `SELECT COUNT(*) FROM t` | `2` | `Transaction_OwnDelete_Scan_SeesDeletion_BothLayouts` |
| 4 | `BEGIN`; `INSERT INTO t VALUES (4,'w',40)`; `SELECT SUM(n) FROM t` | `100` | `Transaction_OwnInsert_Scan_SeesRow_BothLayouts` |
| 5 | #1, `ROLLBACK`, `SELECT SUM(n) FROM t` | `60` | `Transaction_OwnUpdate_AfterRollback_Scan_SeesOriginal_BothLayouts` |

## E.14 — #976 · directory · `ORDER BY` is honoured when an index answers the `WHERE`

Invariants: (I1) with an index on the `WHERE` column the order matches the same query without the index; (I2) the order
does not depend on the number of selected columns.

Table: `CREATE INDEX ix ON t(n)`, rows `(9,'q',7)` then `(5,'q',7)`.

| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| 1 | `SELECT id FROM t WHERE n=7 ORDER BY id` | `5,9` | `Select_IndexedWhereWithOrderBy_ReturnsRequestedOrder_BothLayouts` |
| 2 | same with `SELECT id, a …` | `5,9` | `Select_IndexedWhereWithOrderBy_TwoColumns_SameOrder_BothLayouts` |
| 3 | same with `ORDER BY id DESC` | `9,5` | `Select_IndexedWhereWithOrderByDesc_ReturnsRequestedOrder_BothLayouts` |
| 4 | same with `ORDER BY id LIMIT 1` | `5` | `Select_IndexedWhereWithOrderByAndLimit_ReturnsFirstRow_BothLayouts` |
| 5 | the same statement without the index | `5,9` | `Select_NoIndexWithOrderBy_ReturnsRequestedOrder_BothLayouts` |

## E.2 — #973 · both · `CASE` in the `WHERE` of `UPDATE`/`DELETE` matches the rows the `SELECT` matches

Invariants: (I1) for any predicate `P`, `UPDATE`/`DELETE`/`SELECT … WHERE P` select the same rows; (I2) a DML statement
that cannot evaluate `P` does not report success.

| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| 1 | `DELETE FROM t WHERE CASE WHEN n > 15 THEN 1 ELSE 0 END = 1`; `SELECT id FROM t ORDER BY id` | `1` | `Delete_CaseInPredicate_RemovesMatchingRows_BothLayouts` |
| 2 | `UPDATE t SET a='q' WHERE CASE WHEN n > 15 THEN 1 ELSE 0 END = 1`; `SELECT a FROM t ORDER BY id` | `x,q,q` | `Update_CaseInPredicate_ChangesMatchingRows_BothLayouts` |
| 3 | the same predicate in a `SELECT` | `2,3` | `Select_CaseInPredicate_MatchesSameRowsAsDml_BothLayouts` |
| 4 | `SELECT CHANGES()` after #1 | `2` | `Delete_CaseInPredicate_ReportsAffectedRows_BothLayouts` |

## E.3 — #974 · both · DDL inside a transaction (rows valid for decision D1: DDL joins the transaction)

Invariants: (I1) `ROLLBACK` never leaves a table created or dropped inside it half applied; (I2) both layouts answer the
same way; (I3) under D2 (refuse), the refusal names the statement and no later write reports success.

| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| 1 | `BEGIN`; `DROP TABLE t`; `ROLLBACK`; `SELECT COUNT(*) FROM t` | `3` | `Rollback_AfterDropTable_RestoresTable_BothLayouts` |
| 2 | `BEGIN`; `CREATE TABLE u(x INTEGER)`; `ROLLBACK`; `SELECT COUNT(*) FROM sqlite_master WHERE name='u'` | `0` | `Rollback_AfterCreateTable_RemovesTable_BothLayouts` |
| 3 | `BEGIN`; `CREATE TABLE u(x INTEGER)`; `COMMIT`; reopen | `u` exists | `Commit_AfterCreateTable_KeepsTableAfterReopen_BothLayouts` |
| 4 | `BEGIN`; `ALTER TABLE t ADD COLUMN c INTEGER`; `ROLLBACK` | column gone | `Rollback_AfterAlterTable_RestoresSchema_BothLayouts` |
| 5 | D2: `BEGIN`; `CREATE TABLE u(x INTEGER)` | error, transaction not left open | `Begin_CreateTableInTransaction_IsRefused_BothLayouts` |

## E.4 — #977 · both · a dangling operator is refused, never executed as a prefix

Invariants: (I1) a statement that cannot be parsed in full is refused on both layouts; (I2) a refused `DELETE`/`UPDATE`
changes no row.

| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| 1 | `DELETE FROM t WHERE n > 15 AND` | error; `SELECT COUNT(*) FROM t` = `3` | `Delete_DanglingAnd_IsRefusedAndDeletesNothing_BothLayouts` |
| 2 | `UPDATE t SET n=0 WHERE n > 15 AND` | error; `SELECT SUM(n) FROM t` = `60` | `Update_DanglingAnd_IsRefusedAndChangesNothing_BothLayouts` |
| 3 | `SELECT * FROM t WHERE n > 15 OR` | error | `Select_DanglingOr_IsRefused_BothLayouts` |
| 4 | `DELETE FROM t WHERE (n > 15` | error | `Delete_UnbalancedParenthesis_IsRefused_BothLayouts` |

## E.5 — #978 · directory · `CREATE UNIQUE INDEX` over existing duplicates is refused

Invariants: (I1) the statement fails and leaves no index when the rows violate the key; (I2) after a successful unique
index the key is enforced on both layouts.

| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| 1 | rows `(1,'x',10) (2,'x',20)`; `CREATE UNIQUE INDEX ux ON t(a)` | error; no index | `CreateUniqueIndex_OverExistingDuplicates_IsRefused_BothLayouts` |
| 2 | rows `(1,'x',10) (2,'x',20) (3,'x',10)`; `CREATE UNIQUE INDEX ux ON t(a,n)` | error | `CreateUniqueIndex_CompositeOverExistingDuplicates_IsRefused_BothLayouts` |
| 3 | rows `(1,'x',10) (2,'x',20)`; `CREATE UNIQUE INDEX ux ON t(a,n)` | succeeds | `CreateUniqueIndex_CompositeOverDistinctPairs_Succeeds_BothLayouts` |
| 4 | after a successful unique index: `INSERT INTO t VALUES (4,'x',99)` | error | `Insert_DuplicateKeyAfterUniqueIndex_IsRefused_BothLayouts` |
| 5 | after the refusal in #1: reopen and list the indexes | no `ux` | `CreateUniqueIndex_Refused_LeavesNoIndex_BothLayouts` |

## E.13 — #979 · directory · a covering B-tree index returns the restored payload after `ROLLBACK`

Invariants: (I1) after `ROLLBACK`, an index-only read returns the restored value; (I2) the covering index and the base
table agree on both index kinds. **Owned by spec 013 / #932** (see `spec.md` §6).

| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| 1 | `CREATE INDEX ix ON t(a) USING BTREE INCLUDE (n)`; `BEGIN`; `UPDATE t SET n=0 WHERE id=1`; `ROLLBACK`; `SELECT n FROM t WHERE a BETWEEN 'w' AND 'xx' ORDER BY n` | `10` (only `'x'` is in the range: `'y'` sorts after `'xx'`) | `Rollback_CoveringBtreeIndex_ReturnsRestoredPayload_BothLayouts` |
| 2 | same; `SELECT id, n FROM t WHERE a='x'` (index-only read) | `1,10` | `Rollback_CoveringBtreeIndex_IndexOnlyRead_ReturnsRestoredValue_BothLayouts` |
| 3 | same with the hash covering index | `10` (only `'x'` is in the range: `'y'` sorts after `'xx'`) | `Rollback_CoveringHashIndex_ReturnsRestoredPayload_BothLayouts` |
| 4 | #1 then close and reopen | `10` | `Rollback_CoveringBtreeIndex_ThenReopen_KeepsRestoredValue_BothLayouts` |

## SQLSTATE — #980 · reference: PostgreSQL 18 (real server, Npgsql, single-writer mode)

Invariants: (I1) a client distinguishes duplicate key, `NOT NULL`, `CHECK`, foreign key and missing table from a syntax
error by the SQLSTATE alone; (I2) every path that reports a statement failure on pgwire uses the same mapping.

| # | Statement, with the state it runs in | Reference SQLSTATE | Test name |
|---|---|---|---|
| 1 | `INSERT` a duplicate primary key | `23505` | `Insert_DuplicatePrimaryKey_Reports23505` |
| 2 | `INSERT` a duplicate unique key | `23505` | `Insert_DuplicateUniqueKey_Reports23505` |
| 3 | `INSERT NULL` into a `NOT NULL` column | `23502` | `Insert_NullIntoNotNull_Reports23502` |
| 4 | `INSERT` violating a `CHECK` | `23514` | `Insert_CheckViolation_Reports23514` |
| 5 | `INSERT` violating a foreign key | `23503` | `Insert_ForeignKeyViolation_Reports23503` |
| 6 | `SELECT` from a table that does not exist | `42P01` | `Select_MissingTable_Reports42P01` |
| 7 | a genuine syntax error | `42601` | `Select_SyntaxError_Reports42601` |

## Swallowed failures — #981 · reference: the project's own rule (a failed read fails the statement)

Invariants: (I1) a read that cannot decode a record or page fails the statement; (I2) a sort that cannot run fails the
statement; (I3) the same on both layouts and through the providers. The review read these in the code and did not run
them — the tests have to create the fault (fault-injecting wrapper or a corrupted block after the fact).

| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| 1 | scan over a table with one undecodable record | error, not a shorter row set | `Scan_UndecodableRecord_FailsStatement` |
| 2 | the same on the single-file layout | error | `Scan_UndecodableRecord_FailsStatement_SingleFile` |
| 3 | an `ORDER BY` whose comparison throws | error, not insertion order | `OrderBy_ComparisonFails_FailsStatement` |
| 4 | `SELECT SUM(n)` over a table with an undecodable row | error | `Aggregate_UndecodableRow_FailsStatement` |

## Appendix G, block 1 — the acceptance block for an issue (adopted verbatim)

```markdown
## Acceptance
Invariants (what must never happen)
- [ ] I1: <e.g. N workers claiming M jobs give exactly M claims>

Reference rows (engine and version: <SQLite 3.x / PostgreSQL 18>)
| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|

A row without a test name is not done. A test that contradicts a row is a defect in the test.
```

## Appendix G, block 2 — the state checklist, for anything that keeps state outside the rows (each line on both layouts)

```markdown
- [ ] after COMMIT, after ROLLBACK, after ROLLBACK TO a savepoint
- [ ] a second transaction after a ROLLBACK
- [ ] read inside the transaction that wrote it
- [ ] after CREATE, ALTER or DROP TABLE in the same transaction
- [ ] after close and reopen
- [ ] closed, or killed, inside a transaction
```

## Appendix G, block 3 — the sibling checklist for the fix rule (answered in the commit message)

```markdown
- [ ] the other storage layout
- [ ] the other statement kinds (SELECT / UPDATE / DELETE / MERGE)
- [ ] the other providers (ADO.NET / EF Core / linq2db)
- [ ] the other protocols (embedded / gRPC / PostgreSQL wire)
- [ ] sync and async
- [ ] other readers of the same state
- [ ] neighbouring types
```

## Finding → issue map

| Finding | Issue | Finding | Issue |
|---|---|---|---|
| E.10 | #969 | E.4 | #977 |
| E.11 | #970 | E.5 | #978 |
| E.1 | #972 | E.13 | #979 |
| E.2 | #973 | SQLSTATE | #980 |
| E.3 | #974 | swallowed failures | #981 |
| E.12 | #975 | documentation | #982 |
| E.14 | #976 | harness / CI / hygiene | #983–#990 |



