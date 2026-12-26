# Data model — index usage and redundancy (issue #933)

## Counter record (`DataStructures/IndexUsageCounter.cs`)

| Field | Type | Meaning |
|---|---|---|
| `seeks` | `long` | Point lookups served by the index (hash equality lookup, primary-key lookup, `FindByIndex`, the simple-SELECT point lookups). |
| `scans` | `long` | B-tree range scans served by the index. |
| `rows_returned` | `long` | Index positions those lookups and scans produced. |
| `last_used` | `DateTime?` (UTC) | Time of the last recorded use; `null` when never used. |

One `IndexUsageCounter` per catalogue index name, created on first use, held by the table handle. Reset on open.

## `information_schema.index_usage` (one row per catalogue index)

| Column | Type | Note |
|---|---|---|
| `table_catalog` | string | database name |
| `table_schema` | string | schema of the table (empty when unqualified) |
| `table_name` | string | |
| `index_name` | string | catalogue index name (the key's own index included) |
| `index_type` | string | `HASH`, `BTREE` or the vector algorithm |
| `is_primary` | `YES`/`NO` | `YES` only for the key's own index rows |
| `seeks` | `long` | |
| `scans` | `long` | |
| `rows_returned` | `long` | |
| `last_used` | string (ISO-8601 UTC `yyyy-MM-ddTHH:mm:ss.fffZ`) or `NULL` | |

## `PRAGMA index_usage('table')` / `pragma_index_usage('table')`

Same as the view without the `table_*` columns: `index_name, index_type, is_primary, seeks, scans, rows_returned,
last_used`. Unknown table → no rows.

## `information_schema.index_redundancy` (one row per redundant index)

| Column | Type | Note |
|---|---|---|
| `table_catalog` | string | |
| `table_schema` | string | |
| `table_name` | string | |
| `index_name` | string | the redundant index |
| `index_columns` | string | its key columns, comma-joined in declaration order |
| `redundant_with` | string | the catalogue index that already serves it (the key's index name for `PRIMARY KEY`) |
| `reason` | string | `PRIMARY KEY`, `DUPLICATE`, `LEADING PREFIX` or `SUBSET` |

Rules (ranked): `PRIMARY KEY` — the index's key columns are equal to or a leading prefix of the primary key's key
columns (and it is not unique with a stronger constraint); `DUPLICATE` — another index has the same key columns (the
later declaration for two non-unique or two unique indexes; a non-unique index beside a unique one); `LEADING PREFIX` —
the key columns are a strict leading prefix of another index's key columns; `SUBSET` — the key columns are a subset of
another index's key columns with the same leading column.
