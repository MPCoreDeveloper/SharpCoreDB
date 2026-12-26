# Feature Specification: Index usage statistics and redundancy report (issue #933)

**Feature Branch**: `[011-index-usage-redundancy]`

**Created**: 2026-12-26

**Status**: **Implemented (2026-12-26)** — `information_schema.index_usage`, `information_schema.index_redundancy`,
`PRAGMA index_usage` / `pragma_index_usage`, the `is_primary` correction and `IndexUsageAndRedundancyTests`
(12 cases). Red proof: with the counters disabled and `is_primary` reverted, 5 of the 12 fail. Wider suite: 10101 tests,
0 failed, 1 skipped (844 s); index/metadata regression classes 437/437 after the final refactor. Not yet released, so
issue #933 stays open until the release ships (`.clinerules/30-issue-closure.md`).

**Related**: issue #933 ("Index usage statistics and redundancy report - used does not mean needed"), issue #931
(`information_schema.indexes.included_columns`), issue #932 (covering-index payload — the follow-up)

## 1. Problem statement

A DBA post about redundant and unused indexes makes the point that an index showing seeks and scans in a usage report
is not automatically an index you need: the table's primary key can serve the same access path. SharpCoreDB has **no
surface that says which indexes are used at all** and **no redundancy analysis**. A user can declare
`CREATE INDEX ix_plain ON test (id)` on a table whose declared primary key is `id`, and nothing in the catalogue says
that the new index serves no lookup the key does not already serve.

Two concrete gaps, as measured on `2f6b2425`:

- The SQL engine keeps no usage counters per index. `Indexing/AdaptiveIndexManager.cs` has `IndexUsageStats`
  (`UsageCount`, `RowsScanned`, `ExecutionTime`) and `RecordIndexUsage`, but nothing in the engine calls them (grep: the
  class itself only), and it is an advisory library type with its own `IndexRecommendation` list.
- `information_schema.indexes` lists declared indexes (`index_name`, `column_name`, `index_type`, `is_unique`,
  `is_primary`, `included_columns`); `PRAGMA index_list` and `PRAGMA index_info` describe a table's indexes the SQLite
  way. There is no usage column and no advice row.
- Quirk in the catalogue: `information_schema.indexes.is_primary` is `YES` for **any** index whose column is the primary
  key column, not only for the key's own index rows (`SqlParser.InformationSchema.BuildInformationSchemaIndexesRows`
  compares the reported column with `Columns[PrimaryKeyIndex]`). A user index created on the key column
  (`CREATE INDEX ix_plain ON test (id)`) is therefore reported exactly like the key's own index — which makes a
  redundancy report call a user's index "primary" while comparing it with the real primary key.

## 2. Decisions (the open questions of the issue)

| # | Question in the issue | Decision |
|---|---|---|
| D1 | Are the counters persisted? | **No.** In-memory per table handle, reset when the database is opened. Persisting usage would add a write to every indexed lookup for a value that is a running observation, not data. |
| D2 | Which surface? | `information_schema.index_usage` (one row per catalogue index) plus the SQLite-shaped, table-scoped `PRAGMA index_usage('table')` / `pragma_index_usage('table')`. The advice is a second view, `information_schema.index_redundancy` — usage and redundancy are different questions and mixing them into one row makes both harder to read. |
| D3 | Redundancy: drop or advise? | **Advice only.** No automatic index drop, no index advisor that rewrites queries (issue non-goal). |
| D4 | Fix the `is_primary` quirk in the same pass? | **Yes.** `is_primary` is `YES` only for the rows of the key's own index (`IndexCatalog.DescribeWithKey`); a user index on the key column is reported `NO` and the redundancy report names the primary key as the index that covers it. |
| D5 | How is a lookup attributed to "an index" when the engine keeps one access path per column? | Every catalogue index whose **leading key column** is the looked-up column is credited, and the primary key's index rows are credited when the key column is looked up. The engine's hash/B-tree registry is per column (`registeredIndexes`, `_btreeManager`), so two declarations on one leading column are served by the same engine structure; crediting both is the honest statement and the redundancy report explains the overlap. |

## 3. Functional requirements

- **FR-1 — Counters per index.** The query paths that use an index count, per catalogue index name, with no per-lookup
  allocation: `seeks` (point lookups: hash equality lookup, primary-key lookup, direct `FindByIndex`, the simple-SELECT
  point-lookup fast path), `scans` (B-tree range scans), `rows_returned` (index positions the lookup/scan produced) and
  `last_used` (UTC timestamp of the last recorded use).
- **FR-2 — Reset on open.** Counters are in-memory per handle; opening (or reopening) a database starts them at zero. A
  database is never written to record usage.
- **FR-3 — `information_schema.index_usage`.** One row per catalogue index: `table_catalog`, `table_schema`,
  `table_name`, `index_name`, `index_type`, `is_primary`, `seeks`, `scans`, `rows_returned`, `last_used`. Every
  catalogue index appears (also the never-used ones — zeros and a `NULL` `last_used`), the rows are the same before and
  after a reopen, and the view supports the projection/WHERE/ORDER BY/COUNT(*) the other `information_schema` views
  support.
- **FR-4 — `PRAGMA index_usage('table')` and `pragma_index_usage(...)`.** The same columns as FR-3 without the
  `table_*` columns, for one table, answering no rows for an unknown table (SQLite pragma semantics), and usable as a
  table-valued source including the correlated `pragma_index_usage(t.name)` form.
- **FR-5 — `information_schema.index_redundancy`.** One row per redundant index: `table_catalog`, `table_schema`,
  `table_name`, `index_name`, `index_columns`, `redundant_with`, `reason`. Reasons: `PRIMARY KEY` (the key's index
  serves every lookup), `DUPLICATE` (the same key columns are already indexed by another index — for unique indexes the
  same constraint), `LEADING PREFIX` (the index's key columns are a strict leading prefix of another index's key
  columns), `SUBSET` (its key columns are a subset of another index's key columns with the same leading column). A
  non-unique index is redundant with an index that serves it; a unique index is redundant only with an index that
  already enforces the same key columns (a unique index on a prefix of the primary key is **not** redundant — dropping
  it would drop a constraint). Vector indexes are not analysed.
- **FR-6 — `is_primary` fix.** `information_schema.indexes.is_primary` is `YES` only on the rows of the key's own index
  (one row per key column for a composite key), `NO` on a user index declared on a key column.
- **FR-7 — Layouts.** Directory, page-based and single-file: the catalogue-based rows (`index_usage`,
  `index_redundancy`) answer the same rows before and after a reopen on all three. Single-file storage keeps declared
  definitions as catalogue metadata only (its reads are served by the primary-key map, not by declared indexes), so its
  counters stay at zero — honest, and visible as such.
- **FR-8 — No behaviour change for existing queries.** A table with no declared index records nothing and pays no
  allocation; existing catalogue rows (`information_schema.indexes`, `PRAGMA index_list`, `PRAGMA index_info`,
  `sqlite_master`) keep their shape and meaning except for the FR-6 correction.

## 4. User scenarios

### US1 — "Which of my indexes are never used?" (Priority: P1)

A user declares three indexes on a table, runs point lookups and one range query against two of them, then reads
`SELECT index_name, seeks, scans, rows_returned, last_used FROM information_schema.index_usage WHERE table_name = 't'`.
The unused index shows zeros and a `NULL` `last_used`; the used ones show the lookups and a timestamp.

### US2 — "Is this index redundant?" (Priority: P1)

A user declares `CREATE INDEX ix_plain ON test (id)` on a table whose primary key is `id`. `information_schema.indexes`
now reports `ix_plain` with `is_primary = NO` (FR-6) and `information_schema.index_redundancy` reports
`ix_plain | id | id | PRIMARY KEY`: the key's own index (`id`) serves every lookup the new index serves.

### US3 — "The report survives a reopen" (Priority: P2)

After a close and reopen the same usage and redundancy rows are answered for the same catalogue (counters reset by
D1/FR-2).

## 5. Acceptance tests

New test class `tests/SharpCoreDB.Tests/Schema/IndexUsageAndRedundancyTests.cs` (default CI filter):

1. counters move for an index-backed point lookup and for a B-tree range scan, and stay at zero for a declared index
   that is never used (directory);
2. `information_schema.index_usage` answers the same rows before and after a reopen on all three layouts (counters may
   reset to zero);
3. `PRAGMA index_usage('t')` and the table-valued `pragma_index_usage('t')` answer the same numbers, and an unknown
   table answers no rows;
4. redundancy: duplicate key columns, leading prefix of another declared index, subset with the same leading column,
   and an index on the primary key column (`PRIMARY KEY`); a unique index on a prefix of a composite primary key is
   **not** reported; a plain non-redundant index produces no row;
5. `is_primary` is `NO` for a user index on the key column and `YES` for the key's own rows (single and composite keys);
6. the red proof: the new tests fail on the previous build.

## 6. Non-goals

- No automatic index drop, no query rewriting, no index advisor.
- Usage is not persisted and not merged across handles.
- Single-file storage does not gain secondary-index lookups here (the definitions stay catalogue metadata; the issue's
  acceptance asks for the report to be queryable on every layout, which the catalogue-based rows satisfy).
- MVCC tables (`MvccTable`, own `FindByIndex`) keep zero counters: their index path is a separate implementation and
  recording there is a follow-up; the report still lists their catalogue rows.

## 7. Risks

- **Hot-path cost.** One string-keyed dictionary lookup plus one `ConcurrentDictionary` probe per index-backed lookup,
  only when the column has a catalogue index. No allocation.
- **Attribution.** Two declarations on one leading column show the same numbers (D5); recorded here so it is not read as
  a bug later.
- **Catalogue consistency.** The `is_primary` correction changes an existing column's value for user indexes on key
  columns; `InformationSchemaTests` and the server schema routes are re-run.
