# Contract — covered point read (issue #932, phase 1)

## SQL surface

Covered (answered from the index entry, no storage row read):

```sql
CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, classification1 INTEGER, classification2 INTEGER);
CREATE NONCLUSTERED INDEX ix ON t (id) INCLUDE (classification1, classification2);
SELECT classification1 FROM t WHERE id = 7;         -- covered
SELECT classification1 FROM t WHERE id = @p;        -- covered (parameter)
SELECT id FROM t WHERE id = 7;                      -- covered (the key column itself)
```

Not covered — falls back to the existing index + row-read path, identical results:

```sql
SELECT * FROM t WHERE id = 7;                       -- SELECT * is not covered
SELECT name FROM t WHERE id = 7;                    -- name is not an INCLUDE column
SELECT classification1 FROM t WHERE id = 7 ORDER BY id;  -- ORDER BY is owned by the general path
SELECT classification1 FROM t WHERE id > 5;         -- not an equality predicate
CREATE INDEX ix ON t (id);                          -- no INCLUDE list: no payload at all
```

## Required behaviour

| Property | Rule |
|---|---|
| Projection | every requested column is the key column, an `INCLUDE` column or a primary key column |
| Predicate | equality on the definition's leading key column |
| Collation | binary only (mirrors the hash-index route) |
| Missing payload entry | fall back to the row read (never a partial answer) |
| Pending tombstone | fall back |
| Not the current version (PK pointer) | fall back |
| Stale primary-key index (deferred deletes) | fall back |
| Definition without `INCLUDE` | no payload, no behaviour change |

## Range surface (phase 2, B-tree index)

Covered:

```sql
CREATE TABLE t (id INTEGER PRIMARY KEY, k INTEGER, c1 INTEGER, c2 INTEGER, note TEXT);
CREATE INDEX ix ON t (k) USING BTREE INCLUDE (c1, c2);
SELECT c1 FROM t WHERE k BETWEEN 15 AND 35;   -- covered (also >=, >, <=, <)
SELECT c1, c2 FROM t WHERE k >= 15;           -- covered (several bare columns)
SELECT k, c1 FROM t WHERE k <= 35;            -- covered (the key column itself)
```

Not covered — row-reading path, identical results:

```sql
SELECT note FROM t WHERE k BETWEEN 15 AND 35;           -- not an INCLUDE column
SELECT c1 FROM t WHERE k BETWEEN 15 AND 35 ORDER BY c1 DESC;
SELECT DISTINCT c1 FROM t WHERE k BETWEEN 15 AND 35;
SELECT * FROM t WHERE k BETWEEN 15 AND 35;
SELECT c1 AS x FROM t WHERE k BETWEEN 15 AND 35;        -- alias / expression select list
CREATE INDEX ix ON t (k) USING BTREE;                   -- no INCLUDE list: no payload
```

| Property | Rule |
|---|---|
| Predicate | a range on the B-tree's indexed column (`BETWEEN x AND y`, `>=`, `>`, `<=`, `<`) |
| Projection | every select item is a bare column (optionally `table.col`) and every named column is in the payload |
| Order | rows come back in index (key) order, as the row path's B-tree scan does; `ORDER BY` keeps the general path |
| Missing payload entry / pending tombstone / not the current version / stale primary-key index | fall back to the row read |

## Diagnostics (internal, `InternalsVisibleTo("SharpCoreDB.Tests")`)

`Table.CoveredIndexReads` — covered point lookups and range scans answered from the payload.
`Table.IndexRowReads` — storage row reads made by an index access path (hash lookups, primary-key lookups,
`FindByIndex`, B-tree range scans).

Acceptance: `SELECT classification1 FROM t WHERE id = 7` → `CoveredIndexReads` +1, `IndexRowReads` +0;
`SELECT name FROM t WHERE id = 7` → `CoveredIndexReads` +0, `IndexRowReads` ≥ +1;
`SELECT c1 FROM t WHERE k BETWEEN 15 AND 35` → `CoveredIndexReads` +1, `IndexRowReads` +0;
`SELECT note FROM t WHERE k BETWEEN 15 AND 35` → `CoveredIndexReads` +0, `IndexRowReads` ≥ +1.
