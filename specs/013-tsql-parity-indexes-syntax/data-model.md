# Data model — T-SQL parity for indexes and syntax (epic #943)

Nothing here is persisted by this delivery. Two shapes are **additive and optional** (#936 Phase 2, #937 catalog
columns) and one is test-only (#935 probe case).

## 1. Probe case (`tests/Probes/Tsql/*.json`, `DialectProbeTestRunner`, issue #935)

| Field | Type | Today | Target |
|---|---|---|---|
| `name` | string | required, unique per file | unchanged (unique per file) |
| `setup` | string[] | required | unchanged |
| `query` | string | required | unchanged |
| `expected` | string[] | required, `"|"`-joined rows | unchanged; **produced by a SQL Server run** |
| `error` | string | - | optional: expected error substring (ordinal). A case has `expected` **or** `error` |
| `reopen` | bool | - | optional (default `false`): close and reopen between `setup` and `query` |
| `profiles` | string[] | - | optional (default: the caller's dialect) |
| `layouts` | string[] | - | optional (default `["directory","single-file"]`) |
| `compareError` | bool | - | optional (default `true` for `error` cases, like the SQLite oracle) |

## 2. `sys.indexes` — SQL Server's shape (issue #937)

Built from `IndexCatalog.DescribeWithKey` / `DistinctIndexes` (`DataStructures/IndexCatalog.cs:45-81`), one row per
index, not per column.

| Column | Meaning here |
|---|---|
| `object_id` | the deterministic id `OBJECT_ID()` returns (`SqlParser.TSql.Catalog.cs:239-280`) |
| `name` | the index name: the key column's name for a single-column primary key, `<table>_pkey` for a composite key (`IndexCatalog.AddPrimaryKeyRows`), the declared name for a declared index |
| `index_id` | `0` heap (keyless table), `1` the primary key's ordered index, `2..` declared indexes in catalogue order |
| `type` | `0` heap, `1` clustered, `2` nonclustered |
| `type_desc` | `HEAP` / `CLUSTERED` / `NONCLUSTERED` (spec D5 — the engine kind stays on `information_schema.indexes.index_type`) |
| `is_unique` | `1` for the key's index and for a declared `UNIQUE` index |
| `is_primary_key` | `1` on the key's index rows only |
| `is_unique_constraint` | `1` for a declared `UNIQUE` constraint (`CONSTRAINT … UNIQUE`) |
| `has_filter`, `filter_definition` | `0` / `NULL` while #936 Phase 1 refuses filtered indexes; populated if Phase 2 lands |
| `is_disabled` | always `0` (there is no disabled state — `ALTER INDEX … DISABLE` is refused) |
| `fill_factor` | `0` (no fill factor is stored) |
| `table_name` | kept for the existing query shape (`TsqlPhase4CompletionTests` reads `name` only) |

## 3. `sys.index_columns` (issue #937)

| Column | Meaning |
|---|---|
| `object_id`, `index_id` | join key with `sys.indexes` |
| `column_id` | `sys.columns.column_id` of the same table |
| `key_ordinal` | `1..n` for a key column, `0` for an `INCLUDE` column |
| `partition_ordinal` | `0` (no partitions) |
| `is_descending_key` | from a declared `DESC` where it was recorded (#939, spec D7), else `0` |
| `is_included_column` | `1` for an `INCLUDE` column of #931, else `0` |

## 4. `sys.key_constraints` and `sp_helpindex` (issue #937)

- `sys.key_constraints`: `name`, `parent_object_id`, `type` (`PK`/`UQ`), `type_desc`
  (`PRIMARY_KEY_CONSTRAINT`/`UNIQUE_CONSTRAINT`), `unique_index_id` (the `sys.indexes.index_id` of the same table).
- `sp_helpindex 'table'` rows: `index_name`, `index_description`, `index_keys` built from `sys.indexes` +
  `sys.index_columns`.

## 5. `PersistedIndexDto.FilterExpression` — Phase 2 only (issue #936)

| Member | Type | Meaning |
|---|---|---|
| `FilterExpression` | string? | the declared `WHERE` predicate, `null` when absent (additive; existing files deserialize unchanged) |

Validated at parse time (every column exists, expression is a boolean scalar); persisted through `TableMetadataDto`
and the single-file catalog; carried by `LogicalDatabaseCopy`. Engine indexes keep only positions, so a filtered index
must not answer a read whose predicate does not imply the filter.

## 6. T-SQL session flags (issue #940)

Per-session record beside the `@variables` table (`_tsqlVariableSessions`, keyed by
`DialectContext.CurrentSessionKey`), never persisted:

| Flag | Values | Effect |
|---|---|---|
| `IdentityInsertTable` | table name or `null` | `ON` lets explicit values into that table's identity column |
| `DateFormat` | `dmy`/`mdy`/`ymd`/… or `null` | applied when an ambiguous date string is converted |
| `NoCount`, `XactAbort`, `StatisticsIo`, `StatisticsTime` | bool | accepted no-ops (spec §3 D2) |
| `AnsiNulls`, `QuotedIdentifier`, `AnsiPadding`, `AnsiWarnings`, `ArithAbort`, `ConcatNullYieldsNull`, `NumericRoundAbort` | `ON` only | `OFF` refused where it would change an answer |
