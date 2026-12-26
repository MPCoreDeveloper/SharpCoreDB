# SQL contract — index usage and redundancy (issue #933)

## Views

```sql
SELECT table_catalog, table_schema, table_name, index_name, index_type, is_primary,
       seeks, scans, rows_returned, last_used
FROM information_schema.index_usage
[WHERE …] [ORDER BY …] [LIMIT … [OFFSET …]];
```

- One row per catalogue index (the key's own rows included), whether used or not.
- `seeks`, `scans`, `rows_returned` are `long`; `last_used` is UTC ISO-8601 text or `NULL`.
- `SELECT COUNT(*)` and the view's declared column list are available through
  `SqlParser.InformationSchemaViewColumns("index_usage")`.

```sql
SELECT table_catalog, table_schema, table_name, index_name, index_columns, redundant_with, reason
FROM information_schema.index_redundancy
[WHERE …] [ORDER BY …] [LIMIT … [OFFSET …]];
```

- Zero or more rows, one per redundant index, in catalogue order.
- `reason` ∈ {`PRIMARY KEY`, `DUPLICATE`, `LEADING PREFIX`, `SUBSET`}.

## Pragmas

```sql
PRAGMA index_usage('table');
SELECT * FROM pragma_index_usage('table');
SELECT * FROM pragma_index_usage(t.name) …;   -- correlated table-valued form
```

- Columns: `index_name, index_type, is_primary, seeks, scans, rows_returned, last_used`.
- Unknown table → no rows (SQLite pragma semantics).
- `PRAGMA index_list('table')` and `PRAGMA index_info('index')` keep their SQLite shapes.

## Corrections to existing surfaces

- `information_schema.indexes.is_primary`: `YES` only on the key's own index rows. A user index declared on the key
  column reports `NO`; a composite key reports `YES` on each key column of `<table>_pkey`.
