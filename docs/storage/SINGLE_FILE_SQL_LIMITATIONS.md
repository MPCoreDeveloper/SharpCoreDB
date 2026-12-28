# SingleFileDatabase SQL Support

**Applies to:** SharpCoreDB 2.3.x — `.scdb` single-file mode (`DatabaseOptions.CreateSingleFileDefault()`) **and**
directory mode (`DatabaseFactory.Create`), because the two are described together below.

> **How this file is kept honest:** every row in the matrices was **executed** against both storage modes (same DDL, same
> rows, same statements; a `.scdb` file and a directory database side by side), not read off the parser source. The
> matrices were first measured on 2026-12-06 and **re-measured on 2026-12-15** after the #685/#688/#696/#697 work — the
> rows below carry the 2026-12-15 observation. Re-run the matrix before turning a ✅ into a ⛔ or the reverse. The
> 2026-12-06 probe found five claims in the previous version of this file that were **wrong**, and four engine defects,
> all fixed then and recorded under **Verified gaps** below (tracked in
> [#580](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/580)); the 2026-12-15 probe found three more wrong claims
> (the `UNION`/window-function/aggregate rows and `information_schema.columns` for a view) and one engine defect (set
> operations never reached their executor) — all corrected here.

---

## TL;DR

Both modes share the **same** `SqlParser` for DML and SELECT; DDL goes through each mode's own entry point (the
directory-mode `SqlParser.DDL.cs`, the single-file regex path in `DatabaseExtensions.cs`). The parity is real and
measured: `JOIN` (INNER/LEFT/RIGHT/FULL), `GROUP BY`, `HAVING`, subqueries in `FROM` and `WHERE`, aggregates, window
functions, `UNION`, `CASE`, `DISTINCT`, `LIKE`, `IN`, `BETWEEN`, `IS [NOT] NULL`, `ORDER BY`, `LIMIT`/`OFFSET`, every
`ALTER TABLE` form and `DELETE`/`UPDATE` without `WHERE` all return the same rows in both modes.

All four defects first measured here are fixed on 2026-12-06: the aggregate-over-`NULL` throw (gap 3), the
`NULL`-predicate divergence (gap 2), the `sqlite_master`/`sqlite_schema` parity (gap 4) and querying a view (gap 1).
Details in **Verified gaps**.

---

## Architecture Overview

| Class | Mode | Storage | SQL engine (DML/SELECT) | SQL engine (DDL) |
|---|---|---|---|---|
| `Database` | Directory | `<name>/` folder | `SqlParser` (shared) | `SqlParser.DDL.cs` |
| `SingleFileDatabase` | Single-file | `<name>.scdb` | `SqlParser` (shared) | Regex path in `DatabaseExtensions.cs` |

Both delegate column mutations (`ADD COLUMN`, `DROP COLUMN`, `RENAME COLUMN`) through the shared `ITable` interface, so
a schema change behaves the same regardless of storage backend — and, since issue #546, persists on both: the rows are
re-serialized in the new shape, the column block and the directory entry are rewritten, and `RENAME TO` moves the
name-keyed blocks, so the change survives a reopen.

---

## SQL Support Matrix (measured 2026-12-06)

### DDL

| Statement | Single-File | Directory | Notes |
|---|---|---|---|
| `CREATE TABLE` | ✅ | ✅ | Quoted identifiers supported |
| `CREATE TABLE IF NOT EXISTS` | ✅ | ✅ | |
| `DROP TABLE` / `DROP TABLE IF EXISTS` | ✅ | ✅ | Quoted identifiers supported |
| `CREATE INDEX` | ✅ | ✅ | Persisted with the schema; single-file storage reports it but builds no physical index |
| `CREATE UNIQUE INDEX` | ✅ | ✅ | Enforced on both layouts. Single-file storage has no index objects, so it checks the index's column list through the table's unique-key sets (the primary-key machinery); the definition persists in the catalog block. A `NULL` key part is distinct, as in SQLite, and `CREATE UNIQUE INDEX` over rows that already hold a duplicate is refused |
| `DROP INDEX` | ✅ | ✅ | By declared name; persisted |
| `ALTER TABLE … RENAME TO` | ✅ | ✅ | Persisted — the name-keyed blocks move |
| `ALTER TABLE … ADD COLUMN` | ✅ | ✅ | Persisted; reads `NOT NULL`, `UNIQUE`, `AUTO`, `PRIMARY KEY`, `COLLATE`, `DEFAULT`; rejects `NOT NULL` without a default on a non-empty table |
| `ALTER TABLE … RENAME COLUMN … TO` | ✅ | ✅ | Persisted — schema, rows, unique constraints and foreign keys updated |
| `ALTER TABLE … DROP COLUMN` | ✅ | ✅ | Persisted — removes the column and its value from every row |
| `CREATE VIEW` / `CREATE VIEW IF NOT EXISTS` / `DROP VIEW` | ✅ accepted, queryable | ✅ accepted, queryable | The view is registered (`information_schema.tables` reports `table_type = VIEW`) and `SELECT … FROM <view>` expands it as a derived table (gap 1, fixed). `CREATE VIEW IF NOT EXISTS` used to register the view under the name `IF` — fixed 2.3.13 (#690) |
| `CREATE TRIGGER` / `DROP TRIGGER` | ✅ | ✅ | Triggers execute and persist on both layouts (`TriggerScopeAndPersistenceTests`, `TriggerCrossTableDmlTests`) |
| `STORAGE = COLUMNAR` | ⚠️ accepted, hint ignored | ✅ accepted | Single-file has one storage layout, so the hint cannot apply; the table is created normally (**verified**: it exists in both modes) |
| Column types | ✅ | ✅ | INTEGER, TEXT, REAL, DECIMAL, DATETIME, BLOB, BOOLEAN, LONG, GUID/UUID, ULID |
| `PRIMARY KEY`, `NOT NULL`, `AUTOINCREMENT` | ✅ | ✅ | |
| `UNIQUE` column constraint | ✅ | ✅ | |
| `DEFAULT` with comma-containing expressions | ✅ | ✅ | Quote-aware splitter |
| `FOREIGN KEY` | ⚠️ parsed, not enforced | ⚠️ parsed, not enforced | Reported by `GetConstraints` / `information_schema`; no referential enforcement yet |
| `CHECK` constraint | ✅ enforced | ✅ enforced | Enforced on INSERT and UPDATE on both layouts |

### DML — INSERT / UPDATE / DELETE

| Feature | Single-File | Directory | Notes |
|---|---|---|---|
| `INSERT INTO t VALUES (…)` | ✅ | ✅ | |
| `INSERT INTO t (cols) VALUES (…)` | ✅ | ✅ | |
| Multi-row `INSERT … VALUES (…), (…)` | ✅ | ✅ | |
| `UPDATE t SET col = val WHERE …` | ✅ | ✅ | |
| `UPDATE` without `WHERE` | ✅ | ✅ | Updates all rows |
| Expressions in `SET` (`col = col + 1`) | ✅ | ✅ | |
| `DELETE FROM t WHERE …` | ✅ | ✅ | |
| `DELETE FROM t` (no `WHERE`) | ✅ | ✅ | Deletes all rows |
| Parameterized queries (`@param`, `?`) | ✅ | ✅ | |
| `INSERT OR IGNORE` / `INSERT OR REPLACE` / `REPLACE INTO` | ✅ | ✅ | Supported in both modes (`InsertOrReplaceTests`); `ON CONFLICT [(columns)] DO NOTHING / DO UPDATE … [WHERE …] [RETURNING …]` works as well (`OnConflictUpsertTests`) |
| `BEGIN` / `COMMIT` / `ROLLBACK` / `SAVEPOINT` as SQL | ⛔ `Unsupported SQL statement` | ⛔ `Unsupported SQL statement` | **Not** "silently ignored": the statement is rejected in both modes. Use the API — `SharpCoreDBTransaction`, or gRPC `BeginTransaction`/`CommitTransaction`/`RollbackTransaction` — not SQL text |

### SELECT — Query

Identical in both modes (measured row-for-row):

| Feature | Notes |
|---|---|
| `SELECT *`, `SELECT col1, col2` | ✅ |
| `WHERE` with `=`, `<>`, `!=`, `<`, `>`, `<=`, `>=` | ✅ — a `NULL` never satisfies a comparison (gap 2, fixed) |
| `WHERE` with `AND` / `OR` | ✅ |
| `ORDER BY col ASC/DESC` | ✅ (a `NULL` sorts as a value) |
| `LIMIT` / `OFFSET`, `LIMIT -1 OFFSET n` | ✅ |
| `INNER JOIN`, `LEFT JOIN`, `RIGHT JOIN`, `FULL OUTER JOIN` | ✅ |
| `GROUP BY`, `HAVING` | ✅ |
| Aggregates `COUNT` / `SUM` / `MIN` / `MAX` / `AVG` | ✅ — a column holding `NULL` is skipped and `COUNT(col)` counts the non-`NULL` values (gap 3, fixed); `COUNT(*)` counts every row |
| `GROUP_CONCAT(col[, sep])` / `STRING_AGG(col, sep)` | ✅ — `NULL` values skipped; a group holding only `NULL`s answers `NULL` (SQLite's rule, 2026-12-15) |
| `STDDEV`, `VARIANCE`, `MEDIAN`, `PERCENTILE_*`, `CORRELATION` | ⛔ **not SQL** — these are `SharpCoreDB.Analytics` API functions |
| Window functions (`ROW_NUMBER() OVER …`, `RANK`, `DENSE_RANK`, `LAG`, `LEAD`, `NTILE`, `FIRST_VALUE`/`LAST_VALUE`/`NTH_VALUE`, frames and named `WINDOW`) | ✅ |
| `UNION` / `UNION ALL` / `INTERSECT` / `EXCEPT` | ✅ — each arm's `WHERE`, a parameter inside an arm and a trailing `ORDER BY` are honoured (measured 2026-12-15 in both layouts; see **Set operations** below) |
| `WHERE NOT <comparison>`, unary `NOT`, `NOT ( … )`, `NOT EXISTS ( … )` | ✅ (#685/#688; `NOT kind = 'r'` used to return no rows) |
| `CASE … WHEN … END` (simple and searched, including `WHEN x IS NULL`) | ✅ (#685/#688/#696) |
| Correlated scalar subquery in the select list | ✅ — `SELECT p.id, (SELECT COUNT(*) FROM t c WHERE c.id <= p.id) FROM t p` (#688) |
| `SELECT *` over a derived table | ✅ — each column once (#688) |
| `IS NULL` / `IS NOT NULL` | ✅ — also in an AST condition (`CASE WHEN x IS NULL`, `WHERE x IS NOT NULL`, #696) |
| `DISTINCT`, column aliases (`AS`) | ✅ |
| `LIKE` / `NOT LIKE` | ✅ — case-insensitive, `%`/`_`, `NULL` never matches (covered by `SingleFileDirectoryParityTests`) |
| `IN (…)`, `BETWEEN x AND y` | ✅ — `BETWEEN` inclusive; `IN`/`NOT IN` treat a `NULL` subject as UNKNOWN (gap 2, fixed) |
| Subqueries in `FROM` and in `WHERE` | ✅ |
| `EXPLAIN` | ✅ returns a versioned JSON plan (`version`/`format`/`plan`) in both modes — the same model the gRPC `Explain` RPC returns (issue #569) |

### Schema introspection

| Query | Single-File | Directory | Notes |
|---|---|---|---|
| `PRAGMA table_info(tableName)` | ✅ | ✅ | SQLite's row shape; a primary key reports `notnull=1` |
| `SELECT … FROM information_schema.tables` | ✅ | ✅ | Includes views with `table_type = VIEW` |
| `SELECT … FROM information_schema.columns` | ✅ | ✅ | Includes a view's derived columns (issue #570) |
| `SELECT … FROM sqlite_master …` | ✅ | ✅ | Lists tables and views with `type`, `name`, `tbl_name`, `rootpage`, `sql` (gap 4, fixed) |
| `sqlite_schema` alias | ✅ | ✅ | Alias of `sqlite_master` (gap 4, fixed) |
| `SELECT … FROM information_schema.indexes` | ✅ | ✅ | One row per indexed column; the key's own index is named `<table>_pkey` on both layouts (issue #1061), so no two tables' keys share an `index_name` |

### API surface (issue #1061)

| API | Single-File | Directory | Notes |
|---|---|---|---|
| `ExecuteQueryStruct(sql, params)` | ✅ | ✅ | Same rows, columns and `LIMIT`/`OFFSET` as directory storage; the single-file layout materialises one `StructRow` per row instead of walking record pages, so the zero-allocation promise belongs to directory storage |
| `ExecuteBatchPrepared(template, parameterSets)` | ✅ | ✅ | Same canonical `UPDATE`/`DELETE` templates, the same `ArgumentException`s, one transaction per batch; single-file storage runs each parameter set through the parameterised statement path |

### Verified gaps (measured 2026-12-06)

**Gap 1 — fixed 2026-12-06, both modes.** A view is now queryable: `SELECT … FROM <view>` expands the view's defining
SELECT as a derived table (`FROM (<view select>) AS <view>`) and runs through the existing derived-table path, so the
outer projection / `WHERE` / `ORDER BY` apply on top. Before, `CREATE VIEW` / `DROP VIEW` were accepted and the view was
described by `information_schema.tables` (`table_type = VIEW`) with its derived columns, but `SELECT … FROM <view>`
answered `Table <view> does not exist`. Pinned by `ViewQueryTests` and `ViewPersistenceTests` (directory + single-file,
including a reopen: the registry is persisted in the `sys:catalog` block and re-seeded when the parser is created). A
`JOIN` **against a view** is still not expanded — `SELECT … FROM t JOIN v ON …` answers `Table 'v' does not exist`
(measured 2026-12-15, both layouts). A **correlated scalar subquery** in the select list is answered since #688
(2026-12-15): `SELECT p.id, (SELECT COUNT(*) FROM t c WHERE c.id <= p.id) FROM t p`.

### Set operations (measured 2026-12-15)

`UNION`, `UNION ALL`, `INTERSECT` and `EXCEPT` are answered by the set-operation executor in **both** layouts, and each
arm's `WHERE`, a parameter inside an arm, and a trailing `ORDER BY` are honoured. Where this file said "UNION ✅" that
was not true until 2026-12-15: the routing in `SqlParser.ExecuteSelectQuery` never sent a set operation to the executor,
so the legacy single-table path read the second arm as part of the first arm's `WHERE` clause — measured
`SELECT id FROM t WHERE id = 1 UNION SELECT id FROM t WHERE id = 2` answered one row in directory mode and none in
single-file mode, `INTERSECT` answered both rows, `EXCEPT` answered the row it should have removed, and only a union of
two identical arms (the same table scanned twice) looked right. Fixed by routing a top-level `UNION`/`INTERSECT`/`EXCEPT`
to `AstExecutor.ExecuteSetOperation` (`SqlParser.HasTopLevelSetOperation`) and by re-parsing a parameterised set
operation from its bound text, because the enhanced parser reads `?` but not a named `@name` inside an expression.
Pinned by `SetOperationQueryTests` (7 cases × 2 layouts; 11 of the 14 were red on the previous code).


**Gap 2 — fixed 2026-12-06, both modes.** A `WHERE` predicate that met a `NULL` disagreed between the modes and both
departed from SQL's three-valued logic. Rows: `(1, 'Ann', 30)`, `(2, 'Bob', 40)`, `(3, 'Cid', NULL)`:

| Predicate | Before (directory / single-file) | Now = SQL |
|---|---|---|
| `age <> 30`, `age != 30` | 2 incl. Cid / 1 | 1 (Bob) |
| `age < 40` | 2 incl. Cid / 1 | 1 (Ann) |
| `NOT (age = 30)` | 3 (all) / 0 | 1 (Bob) |
| `age NOT IN (30)` | 2 incl. Cid / 2 incl. Cid | 1 (Bob) |
| `age <> 30 AND age IS NOT NULL` | 1 / 1 | 1 |

Cause: the engine projects a stored `NULL` as `DBNull.Value`. The directory scan guarded only `rowValue == null`, so the
sentinel reached the comparison (hence `<>`/`<` matched a NULL); `NOT (…)` was answered as the boolean complement of a
NULL-as-false comparison; and `NOT IN` negated "no match". Both evaluators (`Table.EvaluateWhere`,
`SingleFileTable.EvaluateCondition`) now treat a comparison with `NULL` as UNKNOWN (the row is not returned), implement
`NOT (col op literal)` UNKNOWN-preservingly, and route `IN`/`NOT IN` through `SqlInPredicate.MatchesWhere`, which drops a
`NULL` subject for both `IN` and `NOT IN`. Pinned by `NullPredicateTests` (directory + single-file; red on the previous
code). The `AND col IS NOT NULL` workaround is no longer required.

**Gap 3 — fixed 2026-12-06, both modes.** `SUM` / `AVG` / `MIN` / `MAX` over a column containing a `NULL` threw
`InvalidCastException: Object cannot be cast from DBNull to other types`, and `COUNT(column)` counted the `NULL` row
(`(100, NULL)` → 2 instead of 1). Cause: the engine projects a stored `NULL` as `DBNull.Value`, and the aggregate block
filtered on `v is not null` while `count` never looked at the column at all. Both are fixed in
`SqlParser.ExecuteAggregateQuery` — the aggregates now skip `null` **and** `DBNull`, and `COUNT(column)` counts the
non-NULL values while `COUNT(*)` still counts every row. Pinned by `NullAggregateTests` (directory + single-file; red on
the previous code).

**Gap 4 — fixed 2026-12-06, both modes.** `sqlite_master` and its `sqlite_schema` alias now answer the same rows on both
layouts: one row per table and view (`type`, `name`, `tbl_name`, `rootpage`, `sql`), honouring `WHERE type = '…'`,
`name = '…'` and `name LIKE '…'`. Before the fix, single-file answered `sqlite_master` with 0 rows (its handler
understood only `type = 'index'`) and the alias threw on directory mode. Both handlers now share the shape — the parser's
`ExecuteSqliteMasterQuery` and the single-file `DatabaseExtensions.ExecuteSqliteMasterQuery`. Pinned by
`SingleFileDirectoryParityTests.SqliteMaster_Matches_Directory` (directory + single-file; red on the previous code).
`information_schema.tables` / `.columns` remain the richer contract.

---

## Practical impact: FluentMigrator

| FluentMigrator operation | `.scdb` | directory | Notes |
|---|---|---|---|
| `Create.Table`, `Delete.Table` | ✅ | ✅ | |
| `Create.Index`, `Delete.Index` | ✅ | ✅ | Adds a declared index to the catalogue, which survives a reopen; single-file storage builds no physical index, but a `Create.Index` with `IsUnique` is **enforced** there through the table's unique-key sets |
| `Alter.Table(...).AddColumn / AlterColumn` | ✅ | ✅ | |
| `Rename.Column(...).OnTable(...)` | ✅ | ✅ | |
| `Insert.IntoTable(...).Row(...)` | ✅ | ✅ | |
| `Update.Table(...).Set(...).Where(...)` | ✅ | ✅ | |
| `Delete.FromTable(...)` (with or without a condition) | ✅ | ✅ | |
| `Create.ForeignKey(...)` | ⚠️ parsed, not enforced | ⚠️ parsed, not enforced | |
| Version table creation (`__SharpMigrations`) | ✅ | ✅ | |

---

## Choosing the Right Mode

```
Need a portable, encrypted single file?   → SingleFile mode (.scdb)
Need COLUMNAR/page-based storage hints?   → Directory mode (the hint is accepted and ignored on .scdb)
Need a trigger to run?                    → both modes (triggers execute and persist)
Need to query a view?                     → both modes (gap 1, fixed 2026-12-06); a JOIN against a view is still not expanded
Need sqlite_master / sqlite_schema?       → both modes (gap 4, fixed 2026-12-06)
Need UNION / INTERSECT / EXCEPT?          → both modes (set operations, fixed 2026-12-15)
```

```csharp
var singleFile = factory.CreateWithOptions("myapp.scdb", "password", DatabaseOptions.CreateSingleFileDefault());
var directory  = factory.Create("myapp", "password");
```

### Bulk inserts: prefer `ExecuteBatchSQL`

The single-file table keeps a table's rows in **one block** and rewrites that block on every flush, so a loop of
individual `ExecuteSQL` inserts pays for the whole table on every statement — O(n²) in the row count.
`ExecuteBatchSQL` is the supported fast path (one flush per table). Measured 2026-09-22 with
`SharpCoreDB.Benchmarks.Comparative --scdb`, 2,000 rows: **703 rows/s** via one `ExecuteSQL` per statement versus
**368,535 rows/s** via `ExecuteBatchSQL` (~525× faster, ~580× less allocation). A single multi-row
`INSERT … VALUES (…), (…)` statement is batched internally too.

One caveat that is **not** shape-dependent: a `.scdb` file is **14,733,312 B whatever it holds** (measured at 1, 100,
500 and 2,000 rows), because the first extension adds
`max(requiredPages, currentSize / 2, minExtensionPages)` with a 10 MiB historical minimum.
`DatabaseConfig.SingleFileMinExtensionBytes` trades size for growth steps (100 rows measured 6,369,280 B at 64 KiB);
it is read per open and is not part of the on-disk format. Pinned by `SingleFileFileGrowthTests`.

---

## Error Messages You Might See

| Error | Cause |
|---|---|
| `Unsupported SQL statement: BEGIN` (or `COMMIT`, `ROLLBACK`, `SAVEPOINT`) | Not part of the SQL surface — use the transaction API |
| `Table '<view>' does not exist` from a **JOIN against a view** | Still true (2026-12-15): a view is queryable on its own (`gap 1, fixed`) but not expanded inside a JOIN |
| `InvalidOperationException: Invalid CREATE TABLE syntax` | Malformed DDL (quoted identifiers before v1.7.2 — fixed) |
| `InvalidOperationException: Table 'X' not found` | Table does not exist in this `.scdb` file |
| `NotSupportedException: Query not supported in single-file mode` | A non-`SELECT` statement was passed to `ExecuteQuery`; DDL/DML goes through `ExecuteSQL` |

---

## Internal Architecture Note for Contributors

```
SingleFileDatabase.ExecuteSQL(sql)
  ├── CREATE TABLE          ──→  ExecuteCreateTableInternal()      (regex, registers schema)
  ├── DROP TABLE            ──→  ExecuteDropTableInternal()        (regex, removes schema)
  ├── CREATE/DROP INDEX     ──→  ExecuteCreate/DropIndexInternal() (tracked in _indexRegistry)
  ├── ALTER TABLE           ──→  ExecuteAlterTableInternal()       (delegates to ITable methods)
  └── everything else       ──→  ExecuteDMLInternal()  ──→  SqlParser (shared DML/SELECT engine)

Database.ExecuteSQL(sql)   [directory mode]
  └── SqlParser (DDL + DML + SELECT from one parser)
```

---

## See Also

- [`docs/storage/STORAGE_MODE_GUIDANCE.md`](STORAGE_MODE_GUIDANCE.md) — columnar vs page-based storage within a database
- [`docs/manual/query.md`](../manual/query.md) — the SQL dialect reference
- [`Examples/FluentMigrator/`](../../Examples/FluentMigrator/) — working FluentMigrator + SingleFileDatabase demo

---

*Last updated: 2.3.13 · 2026-12-15 — the matrices were re-measured by executing every row against both storage modes (2026-12-06), then re-checked and extended after the #685/#688/#696/#697/#674 work (2026-12-15).*



