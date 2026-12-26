# 6. Querying

> SQL dialect, aggregates, window functions, joins, subqueries, and query APIs.
> [`docs/internals/SUBQUERY_IMPLEMENTATION.md`](../internals/SUBQUERY_IMPLEMENTATION.md) ·
> [`docs/internals/JOIN_IMPLEMENTATION.md`](../internals/JOIN_IMPLEMENTATION.md) ·
> [`docs/QUERY_PLAN_CACHE.md`](../QUERY_PLAN_CACHE.md)

---

## 6.1 Query APIs (pick by performance need)

| API | Allocates? | SQL support | Best for |
|-----|-----------|-------------|----------|
| `ExecuteQuery(sql, params)` | per-row `Dictionary` | full | interactive/adhoc, dynamic columns |
| ⚡ `ExecuteQueryStruct(sql, params)` | **zero-alloc** | full | hot read loops — the v2.0 fast path |
| ⚡ `FindByPrimaryKey(table, key)` / `FindByIndex(table, col, value)` | per-row `Dictionary` | — | **Direct API**: no SQL parsing, fastest point reads |
| `ExecuteSQL(sql)` | — | DML/DDL | writes |
| `Insert(table, row)` / `InsertBatch(table, rows)` | — | — | single-row / bulk writes (see Performance Guide) |
| `InsertBatch(table, rows, columns)` | — | — | dictionary-free bulk writes: column-ordered `object[]` rows (1,10–1,25× the dictionary overload) |
| `UpdateBatch(table, ops)` / `DeleteBatch(table, keys)` | — | — | bulk updates/deletes with typed keys — no SQL text (1,4–2,0× `ExecuteBatchSQL` on the measured shapes) |

## 6.2 SELECT examples

```sql
-- Point lookup with parameter
SELECT * FROM customers WHERE email = @email;

-- Range + sort using B-tree index
SELECT id, created, total
FROM orders
WHERE created >= @from AND created <= @to
ORDER BY created DESC
LIMIT 100;

-- IN list
SELECT * FROM customers WHERE id IN (10, 20, 30);

-- Aggregation
SELECT status, COUNT(*) AS n, SUM(total) AS sum, AVG(total) AS avg
FROM orders
GROUP BY status
ORDER BY n DESC;
```

## 6.3 Aggregates & window functions

- **SQL aggregates** (`SELECT … FROM t [GROUP BY …] [HAVING …]`): `COUNT`, `SUM`, `AVG`, `MIN`, `MAX`, and the
  string aggregates `GROUP_CONCAT` / `STRING_AGG` — `GROUP_CONCAT(col[, sep])` skips `NULL`, and a group holding only
  `NULL`s answers `NULL` (SQLite's rule). They work the same in both storage layouts and with or without `GROUP BY`.
- **ANSI aggregate extensions**: aggregate `FILTER (WHERE …)`, `LISTAGG(value, separator) WITHIN GROUP (ORDER BY …)`,
  `GROUP BY ROLLUP(…)` / `CUBE(…)` / `GROUPING SETS ((…), ())` and `GROUPING(term, …)` are supported on both layouts.
- **Statistical aggregates and window functions are the `SharpCoreDB.Analytics` package API**, not SQL syntax:
  `STDDEV`/`VARIANCE`, `MEDIAN`/`PERCENTILE_*`, `CORRELATION`/`COVAR`, `ROW_NUMBER`, `RANK`, `DENSE_RANK`, `NTILE`,
  `LAG`, `LEAD`, `FIRST_VALUE`, `LAST_VALUE`, running sums and frame clauses live in
  `SharpCoreDB.Analytics` (`SharpCoreDB.Analytics.Tests/WindowFunctionTests.cs` pins them). Put in a `SELECT` list, a
  window call or `STDDEV(...)` is **not** evaluated by the SQL engine: measured 2026-12-15 a plain `SELECT STDDEV(n)
  FROM t` answered the table's rows unchanged in both layouts, and the AST path (`GROUP BY`) throws
  `NotSupportedException: Aggregate function 'STDDEV' is not supported`. Use the Analytics API for those, or aggregate
  in SQL with the list above.

```sql
-- SQL aggregation with GROUP BY
SELECT status, COUNT(*) AS n, SUM(total) AS sum, AVG(total) AS avg, MAX(total) AS mx
FROM orders
GROUP BY status
ORDER BY n DESC;
```

```csharp
// Window function through the Analytics package (not SQL)
using SharpCoreDB.Analytics.WindowFunctions;
var rank = new RankFunction();
```

## 6.4 Joins, subqueries and set operations

```sql
-- INNER / LEFT / RIGHT / FULL / CROSS
SELECT c.name, o.total
FROM customers c
LEFT JOIN orders o ON o.customer = c.id;

-- Derived table
SELECT * FROM (SELECT customer, SUM(total) s FROM orders GROUP BY customer) WHERE s > 100;

-- Correlated scalar subquery in the select list
SELECT c.name, (SELECT COUNT(*) FROM orders o WHERE o.customer = c.id) AS orders FROM customers c;

-- Set operations (both storage layouts; arms may carry WHERE, parameters and ORDER BY)
SELECT id FROM orders WHERE status = 'open'
UNION
SELECT id FROM orders WHERE total > 100
ORDER BY id;
```

**CTE.** Plain and recursive common table expressions are supported: `WITH c AS (SELECT …) SELECT … FROM c`, column
lists (`WITH c(x, y) AS (…)`), multiple CTEs, `MATERIALIZED`, set operations inside a CTE, and `WITH … INSERT/UPDATE/DELETE`
(pinned by `CommonTableExpressionTests`, both storage layouts). The recursive form
`WITH RECURSIVE name[(cols)] AS (anchor UNION ALL step) SELECT …` works as below. `UNION`, `UNION ALL`, `INTERSECT` and
`EXCEPT` are answered by the set-operation executor; every arm's `WHERE`, a parameter inside an arm, and a trailing
`ORDER BY` are honoured.

```sql
-- Recursive CTE
WITH RECURSIVE org(id, path) AS (
  SELECT id, CAST(id AS TEXT) FROM employees WHERE manager IS NULL
  UNION ALL
  SELECT e.id, org.path || '>' || e.id FROM employees e JOIN org ON e.manager = org.id
)
SELECT * FROM org;
```

## 6.5 SQL dialect extensions

SharpCoreDB adds engine-specific keywords:

| Extension | Meaning |
|-----------|---------|
| `CREATE TABLE … STORAGE = COLUMNAR` | per-table columnar storage |
| `OPTIONALLY` | optional SQL option clauses (skips full parse on hot paths) |
| `RETURNING`-style result helpers | post-write row access |
| `_rowid`, `PRIMARY KEY AUTO` | hidden ULID row id (both storages) + monotonic integer auto-increment |
| `ULID()`, `ULID_NEW()`, `NEWULID()` | create a new 26-character ULID; `ULID_EPOCH(ulid)` returns its 48-bit Unix epoch in ms; `ULID_TIMESTAMP(ulid)` returns UTC ISO-8601 `yyyy-MM-ddTHH:mm:ss.fffZ` (`NULL` for NULL/invalid input) |
| `DatabaseConfig.SqliteRowIdMode = VirtualInteger` | opt-in persisted integer mapping for `rowid`/`oid`/`_rowid_` on keyless tables (`max + 1`, stable; hidden from `SELECT *`/metadata); `_rowid` remains the ULID. Default `NativeUlid` refuses those names on keyless tables |
| `DatabaseConfig.SqlDialect = Sqlite` / `Dialect=Sqlite` connection string | selects the SQLite profile (implies 64-bit `INTEGER` affinity; can combine with `SqliteRowIdMode`; refuses, with SQLite's messages, the INSERTs Native reads leniently: a VALUES tuple or SELECT row whose length is not the column count, an empty tuple, and an `ON CONFLICT` target that is no key of the table). Default `Native` keeps existing behaviour; `Postgres` enables the PostgreSQL profile (`::` casts, `SERIAL`, dollar-quoted strings, `$1` parameters, `ILIKE`, `DELETE … USING`, `nextval()`/`currval()`/`setval()`, PostgreSQL NULL ordering/LIKE/errors); `TSql` enables the T-SQL profile (`TOP`, `[ident]`, `DECLARE @var`/`SET`, `IDENTITY(seed, step)`, `OUTPUT INSERTED/DELETED`, `GO` batches, `UPDATE`/`DELETE … FROM`, T-SQL scalar functions and `sys.*`/`INFORMATION_SCHEMA` catalogs, SQL Server error wording; `IDENTITY(seed, step)` persists real seed/step on both storages; `sys.views`/`sys.indexes`/`sys.procedures` and `OBJECT_ID()`/`DB_NAME()`/`SCHEMA_NAME()`/`TYPE_NAME()` included; also `PRIMARY KEY [NON]CLUSTERED` and `UNIQUE [NON]CLUSTERED` with per-column `ASC`/`DESC` and the `WITH ( … ) ON [PRIMARY]` tail, `CREATE INDEX … WITH ( … ) ON [filegroup]` with an option allow-list, `ALTER INDEX … REBUILD`/`REORGANIZE` accepted as no-ops, the index catalogue in SQL Server's vocabulary — `sys.indexes` (`index_id` 1 clustered key, 2.. nonclustered, 0 heap, `type_desc`, `is_primary_key`, `is_unique_constraint`), `sys.index_columns` (`key_ordinal`, `is_included_column`), `sys.key_constraints` and `EXEC sp_helpindex 't'`, with `OBJECT_NAME()`/`COL_NAME()` as the inverse of `OBJECT_ID()`; the script preamble `SET` options (`NOCOUNT`, `ANSI_NULLS`, `QUOTED_IDENTIFIER`, `ANSI_PADDING`, `ANSI_WARNINGS`, `ARITHABORT`, `CONCAT_NULL_YIELDS_NULL`, `NUMERIC_ROUNDABORT`, `XACT_ABORT`, `STATISTICS IO`/`TIME`, `DATEFORMAT ymd` — the `OFF` spellings that would change an answer are refused by name) and `USE [current database]`; SQLite/PostgreSQL spellings are refused by name under this profile (`LIMIT`, `RETURNING`, `ON CONFLICT`, `ILIKE`, `::`, `AUTOINCREMENT`, `PRAGMA`)) |
| `SqliteRowIdMode=VirtualInteger` connection string / `DatabaseInstanceConfiguration.SqliteRowIdMode` | same persisted virtual integer rowid mapping as `DatabaseConfig.SqliteRowIdMode`, selectable from ADO.NET/EF connection strings and per server-hosted database configuration |
| `ConcurrencyMode=MultiWriter` connection string / `DatabaseConfig.ConcurrencyMode = MultiWriter` / `ServerConfiguration.ConcurrencyMode` | opt-in multi-writer database (requirement R-CW): tables live on the MVCC row store with overlapping writers, snapshot readers and first-committer-wins row conflicts (`MvccWriteConflictException`, gRPC `Aborted`, SQLSTATE `40001`); directory layout only (a `.scdb` path refuses the mode); default `SingleWriter` keeps the single-writer engine |
| Per-session dialect on the server | gRPC `ConnectRequest.ConnectionProperties["dialect"] = "TSql"`, binary startup parameter `dialect=TSql` (or `options=-c dialect=TSql`), WebSocket auth `"dialect": "TSql"`, or REST header `X-SharpCoreDB-Dialect: TSql` / `?dialect=TSql`; applies to that session only on the shared database handle, and T-SQL `@variables` stay session-local |

SQLite's table-valued schema probe is also available: `SELECT * FROM pragma_table_info('t')` (or with a
parameter, alias, `WHERE` and `ORDER BY`) returns the same columns as `PRAGMA table_info('t')`. A view defined
as `SELECT * FROM t` keeps its columns once when queried with `SELECT * FROM view`. In `VirtualInteger` mode
the next rowid is cached per table so single-row inserts do not rescan the table; explicit rowid writes,
UPDATE/DELETE and schema rewrites invalidate the cache and retain SQLite `max + 1` semantics.
| `COLLATE` everywhere | per-expression collation |

**T-SQL hints (issue #938).** Under `TSql` the table and query hints are validated and stripped before a statement
runs, so a hint never changes a result row. Honest no-ops: `WITH (NOLOCK)`, `READUNCOMMITTED`, `READCOMMITTED`,
`ROWLOCK`, `NOWAIT`, the legacy `FROM t (NOLOCK)` spelling, and the query hints
`OPTION (RECOMPILE | MAXDOP n | OPTIMIZE FOR (…) | OPTIMIZE FOR UNKNOWN | HASH JOIN | LOOP JOIN | MERGE JOIN |
FORCE ORDER | KEEP PLAN)`. `WITH (INDEX(ix))` must name indexes the table has; the hint is advisory once it does.
Refused by name — the engine takes no row, page or table locks: `UPDLOCK`, `XLOCK`, `HOLDLOCK`, `TABLOCK`, `TABLOCKX`,
`PAGLOCK`, `SERIALIZABLE`, `READPAST`, `FORCESEEK`, `FORCESCAN`, `NOEXPAND`, and any unknown hint or query option.

**T-SQL scalar functions (issue #942).** Under `TSql` these answer as SQL Server 2022 does — the values are pinned
by `tests/Probes/Tsql/04-functions.json`, whose expectations were read from a live SQL Server run:

| Group | Functions |
|---|---|
| String | `LEN` (trailing blanks excluded — `LEN('abc  ')` is 3), `CHARINDEX` (1-based, 0 when absent, optional start), `PATINDEX` (SQL Server's anchored pattern: `'%b%'` → 2, `'%b'` → 0 on `'abc'`), `STUFF`, `REPLICATE`, `SPACE`, `LEFT`, `RIGHT`, `DATALENGTH`, `QUOTENAME` |
| Date/time | `DATEPART` (`year`, `quarter`, `month`, `dayofyear`, `day`, `week`, `weekday` — DATEFIRST 7, `hour`, `minute`, `second`, `millisecond`), `DATENAME`, `DATEFROMPARTS`, `DATETIMEFROMPARTS`, `EOMONTH`, `ISDATE`, `DATEADD`, `DATEDIFF` |
| Conversion | `CONVERT(type, value)`; `CONVERT(type, value, style)` with styles `120`, `126`, `112`, `23`, `101` (an unknown style is refused by name, a text source passes through as on SQL Server); `TRY_CAST(expr AS type)` and `TRY_CONVERT(type, expr)` answer NULL where the plain cast fails |
| Session / system | `ISNULL`, `GETDATE`, `GETUTCDATE`, `SYSDATETIME`, `SCOPE_IDENTITY`, `OBJECT_ID`/`OBJECT_NAME`/`COL_NAME`, `DB_NAME`/`SCHEMA_NAME`/`TYPE_NAME`, `@@IDENTITY`, `@@ROWCOUNT`, `@@TRANCOUNT`, `@@ERROR`, `@@VERSION`, `@@SERVERNAME`, `@@SPID` |

`BEGIN TRAN` / `COMMIT TRAN` / `ROLLBACK TRAN` are the same statements as their `TRANSACTION` spellings.

**Upserts are supported.** `INSERT … ON CONFLICT [(columns)] DO NOTHING | DO UPDATE SET … [WHERE …] [RETURNING …]`
works on directory and single-file storage: a `(columns)` target filters which key conflicts react, DO UPDATE evaluates
`excluded.*`, existing/qualified columns, literals and scalar expressions, an optional WHERE can skip the update, and
RETURNING returns the stored row (or no row when the update is skipped) — pinned by `OnConflictUpsertTests`.
`INSERT OR IGNORE`, `INSERT OR REPLACE` and `REPLACE INTO` are supported in both modes (`InsertOrReplaceTests`).

**MERGE upserts in one statement.** `MERGE INTO t [alias] USING source [alias] ON condition WHEN [NOT] MATCHED
[AND condition] THEN action` works on directory and single-file storage; the source is a table or a parenthesised
subquery, `WHEN MATCHED` takes `UPDATE SET col = expr, …` or `DELETE`, and `WHEN NOT MATCHED` takes
`INSERT [(columns)] VALUES (exprs)`. Conditions and SET/VALUES expressions read the target columns (bare, `t.col` or
the alias) and the source columns (alias-qualified, or bare when the target has no such column). Every match is decided
before the first write and the actions run in a transaction, so a failing statement leaves no partial merge — pinned by
`AnsiPhase4hTests`.


## 6.6 Query plan cache & prepared statements

- Every parsed SQL statement is cached in `QueryPlanCache` keyed by **normalized SQL**
  (parameters replaced). v2.0 added a regex-free normalizer and an allocation short-circuit.
- `PreparedStatements` — `db.Prepare(sql)` compiles once (returns a `PreparedStatement`);
  `db.ExecutePrepared(stmt, params)` and `db.ExecuteCompiledQuery(stmt, params)` execute it many
  times. The recommended pattern for hot loops. The compiled executor answers a plain single-table
  filter/projection (with parameters, `ORDER BY`, `LIMIT`/`OFFSET`); a statement with an aggregate, a window
  function, `DISTINCT`, `GROUP BY`/`HAVING` or a `JOIN` is run by the parser on its own SQL text — the same rows
  `ExecuteQuery` returns (before 2026-12-15 a parameterised compiled query answered zero rows in directory mode and
  `SELECT COUNT(*)` answered one empty row per table row; `CompiledQueryParameterTests` pins both layouts now).
- v2.0 `SimpleSelectPlan` performs a **zero-reparse SELECT fast path**: simple
  `SELECT * FROM t WHERE key = @p` plans are resolved from the cache without re-lexing.

> ⚡ **Guidance:** parameterize everything, reuse `IDatabase` instances, and keep working-set
> statements under the cache size. See [`QUERY_PLAN_CACHE.md`](../QUERY_PLAN_CACHE.md).

## 6.7 `information_schema` metadata views

The engine answers the SQL-standard `information_schema` views directly from the live schema, so the
embedded API, the REST endpoint, the WebSocket endpoint and the PostgreSQL binary protocol all see
the same metadata. `sqlite_master` and `PRAGMA` are untouched — this is additive capability.

| View | Rows | Notes |
|---|---|---|
| `information_schema.tables` | base tables and views | views carry `table_type = 'VIEW'`; 12 PostgreSQL-compatible columns |
| `information_schema.columns` | one row per column of every base table **and view** | `ordinal_position`, `column_default`, `is_nullable`, `data_type`, `collation_name` and the identity/generated columns are populated; the remaining standard columns are `NULL`; a view's derived columns are listed, typed from its base table even when that table is schema-qualified (issue #570 — measured 2026-12-15, both layouts); a keyless table's hidden `_rowid` is not listed, and `ordinal_position` is the storage position, as `pg_attribute.attnum` |
| `information_schema.schemata` | `public`, `information_schema`, `pg_catalog`, then every created schema and every schema a table or view name implies | |
| `information_schema.views` | registered views | `view_definition` holds the SELECT text |
| `information_schema.triggers` | registered triggers | timing, event, table and body |
| `information_schema.indexes` | hash, B-tree and vector indexes | SharpCoreDB-specific (PostgreSQL uses `pg_indexes`); `index_type` is `HASH`, `BTREE`, `FLAT`, `HNSW` or `DISKANN`; `is_primary` is `YES` only on the key's own index rows (a user index on the key column is `NO`); `included_columns` is the comma-joined `INCLUDE (…)` list, `NULL` when there is none |
| `information_schema.index_usage` | one row per catalogue index | `seeks`, `scans`, `rows_returned`, `last_used`: in-memory counters since the database was opened (never persisted, reset on open). `last_used` is UTC ISO-8601 or `NULL` when the index was never used. A lookup is credited to every catalogue index whose leading key column is the looked-up column — the engine's access paths are per column (issue #933) |
| `information_schema.index_redundancy` | one advice row per redundant index | `index_name`, `index_columns`, `redundant_with`, `reason` (`PRIMARY KEY`, `DUPLICATE`, `LEADING PREFIX`, `SUBSET`). Advice only — nothing is dropped; a `UNIQUE` index is only redundant with an index that already enforces the same key columns (issue #933) |

```sql
SELECT table_schema, table_name FROM information_schema.tables LIMIT 5;
SELECT index_name, column_name, index_type FROM information_schema.indexes WHERE table_name = 'documents';
SELECT COUNT(*) FROM information_schema.tables;
SELECT index_name, seeks, scans, rows_returned, last_used FROM information_schema.index_usage WHERE table_name = 'documents';
SELECT index_name, redundant_with, reason FROM information_schema.index_redundancy WHERE table_name = 'documents';
PRAGMA index_usage('documents');
```

A declared index with `INCLUDE` columns is a **covering** index: the included values are stored in the index entry, so a
statement whose predicate and projection are covered is answered from the index without reading the row (issue #932) —
an equality on the leading key column of a `HASH` index (point lookup) and a range on the indexed column of a `BTREE`
index (`BETWEEN`, `>=`, `>`, `<=`, `<`). The measured effect on a 20,000-row table with a 200-char payload is 1.7–2.0× on
a 100-row range (`docs/benchmarks/2026-12-26-covering-range/README.md`). Everything the covered path does not own —
a non-covered projection, `SELECT *`, `ORDER BY`, `DISTINCT`, an alias or expression in the select list, a non-range
predicate — falls back to the normal index + row-read path with identical results.

Supported statement shapes: explicit column lists with `AS` aliases, `*`, `WHERE` (`=`, `<>`, `!=`,
`<`, `<=`, `>`, `>=`, `LIKE`, `NOT LIKE`, `IN`, `NOT IN`, `IS [NOT] NULL`, `AND`/`OR`, parentheses),
`ORDER BY` (multi-column, `ASC`/`DESC`, ordinals), `LIMIT`/`OFFSET` and `COUNT(*)` — which returns the
engine's usual `cnt` column. `table_catalog` reports the database name.

Over the PostgreSQL wire every `information_schema` view is answered from these engine rows, so a schema-qualified
object is in its schema there too (`sales.orders` → `table_schema = 'sales'`, `table_name = 'orders'`) and the
client's own SQL runs over them (joins, parameters, aggregates). `columns` keeps PostgreSQL's 44 columns (the
`generation_storage` extension is left out), `schemata` lists the schemas `pg_namespace` lists, and every
`*_catalog` column names the database the session opened, as `current_database()` does.

Nothing is guessed. A predicate on a column the view does not expose, a projection using an
expression, and an unknown view (`information_schema.foo`) all throw instead of answering the wrong
question. The **constraint views** — `table_constraints`, `key_column_usage`,
`referential_constraints`, `constraint_column_usage` and `check_constraints` — are populated from the
engine's own model (the same reader as `IMetadataProvider`, the gRPC `GetSchema` RPC and the REST
`/schema` endpoint). A constraint declared with `CONSTRAINT name` is reported under that name (issue #874);
an unnamed one under its deterministic name (`PRIMARY_KEY:<table>`, `UNIQUE:<table>:<c1,c2>`, …). A table without a declared key reports no `PRIMARY_KEY`; its stable
locator is the hidden `_rowid`, which the column list omits (as SQLite omits `rowid`). The routine
views (`routines`, `parameters`) are recognised and answer **empty** with their standard column list —
the engine keeps no routine catalog.

Covered by `tests/SharpCoreDB.Tests/InformationSchemaTests.cs` and by the REST metadata-discovery
step of `tests/CompatibilitySmoke`.

## 6.8 Paging, ordering and schema discovery

### Paging — the exact supported syntax

| Form | Meaning |
|---|---|
| `LIMIT n` | the first `n` rows |
| `LIMIT n OFFSET m` | `n` rows, starting after the first `m` |
| `LIMIT m, n` | SQLite's comma form — offset `m`, count `n` |
| `LIMIT -1 OFFSET m` | every row after the first `m` (a negative count means "no limit"; linq2db writes this for `Skip()` without `Take()`) |
| `LIMIT 0` | no rows |
| `OFFSET m` without a `LIMIT` | **rejected** with `ArgumentException` — SQLite answers `near "OFFSET": syntax error`, and this engine used to ignore the offset and silently return page 1 |

Paging applies after `ORDER BY`, so a paged read is deterministic only with a unique final sort key
(e.g. `ORDER BY "created" DESC, "id" DESC`).

### Ordering — quoting and direction

`ORDER BY` reads the whole list: every key carries its own direction, a key may be a column, a qualified
column (`[x].[name]`), an expression (`LENGTH("name")`), a result-column alias or a 1-based ordinal.
Quoted identifiers honour `ASC`/`DESC` exactly like unquoted ones, so a reserved word or a name with
punctuation can be sorted safely:

```sql
SELECT id FROM people ORDER BY "order" DESC, "full name" ASC;
SELECT id FROM people ORDER BY [grp] ASC, `id` DESC NULLS LAST;
```

Text compares with the key's `COLLATE`, else the column's declared collation, else BINARY; NULLs sort
first ascending and last descending unless `NULLS FIRST|LAST` says otherwise. The sort is stable.

### Schema discovery — primary keys, unique constraints and row identity

`IMetadataProvider` is the client-facing schema contract, implemented by both directory (`Database`) and
single-file (`SingleFileDatabase`) storage:

```csharp
if (database is IMetadataProvider meta)
{
    foreach (var table in meta.GetTables())
    {
        // table.PrimaryKeyColumns  -> e.g. ["id"], or [] when there is no declared key
        // table.UniqueConstraints  -> e.g. [["email"], ["tenant", "slug"]]
        // table.RowIdColumn        -> "_rowid" for a keyless directory table, else null
    }

    foreach (var column in meta.GetColumns("people"))
    {
        // column.IsPrimaryKey, column.IsUnique, column.IsAutoIncrement,
        // column.IsNullable, column.DefaultValue, column.DefaultExpression, column.IsHidden,
        // column.IsGenerated, column.GenerationExpression, column.GeneratedStorage,
        // column.IsIdentity, column.IdentityGeneration, column.IdentityStart, column.IdentityIncrement
    }
}
```

`PRAGMA table_info(name)` answers the same question in SQLite's row shape — `cid, name, type, notnull,
dflt_value, pk` — on both storage layouts, with or without quotes and in the `PRAGMA table_info = name`
form. A table that does not exist returns no rows, as in SQLite.

Boundaries that are reported rather than guessed:

- **No declared key.** Directory storage injects a hidden ULID `_rowid` column and reports it through
  `TableInfo.RowIdColumn`; it is stable, `SELECT`-able and usable in `WHERE`. Single-file storage does not
  inject one, so `RowIdColumn` is `null` there — a keyless single-file table has no stable locator, and a
  client must not offer key-based editing for it.
- **Composite `PRIMARY KEY (a, b)`.** Directory storage enforces it as a `UNIQUE` constraint over its
  columns (SQLite's rule for a rowid table) and reports it in `UniqueConstraints`; single-file storage
  records each key column and reports `PrimaryKeyColumns` for it.
- **Column defaults.** `DEFAULT <constant>` and the expressions the engine evaluates (`CURRENT_TIMESTAMP`,
  `GETDATE`, `GETUTCDATE`, `NEWID`, `NEWSEQUENTIALID`, with or without `()`) are read from `CREATE TABLE`,
  reported through `DefaultValue` / `DefaultExpression`, and applied when an `INSERT` omits the column.
  An explicit `NULL` is **not** replaced (SQLite's rule), and a `DEFAULT` containing a comma inside a
  quoted literal stays one value. Both layouts persist the declaration across a reopen: directory storage in
  its metadata JSON, single-file storage in the variable tail `ColumnDefinitionEntry` already reserves
  (`DefaultValueLength`; a file written before this stores zero there and reports no default, which is the
  behaviour those files had).
- **Computed and identity columns (issue #874).** A `GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]` column (or
  SQLite's `AS (expr)`) reports `IsGenerated`, its `GenerationExpression` as declared and `GeneratedStorage`
  (`STORED`, `VIRTUAL`, or `null` when the declaration names none; both are evaluated the same way). A statement that
  writes a computed column is refused, as SQLite refuses it: an `INSERT` naming it fails with
  `cannot INSERT into generated column "total"`, an `UPDATE` or upsert `DO UPDATE` assigning it with
  `cannot UPDATE generated column "total"` (PostgreSQL's wording under the PostgreSQL profile; `SET total = DEFAULT`
  is accepted), and an `INSERT` without a column list supplies values for the other columns only. The stored value
  always equals the expression. An identity column —
  `GENERATED {ALWAYS|BY DEFAULT} AS IDENTITY [(START WITH n INCREMENT BY m)]`, or T-SQL `IDENTITY(seed, step)`,
  reported as `BY DEFAULT` — reports `IsIdentity`, `IdentityGeneration`, `IdentityStart` and `IdentityIncrement`;
  `START WITH` / `INCREMENT BY` are honoured when keys are generated (PostgreSQL's `START n` / `INCREMENT n` too).
  `IsAutoIncrement` stays the "generates its own key" flag: true for every identity column, and true without
  `IsIdentity` for a plain `AUTO` / `AUTOINCREMENT` / `SERIAL` key. `ALWAYS` is recorded as declared; the engine does
  not refuse an explicit key value for it. `information_schema.columns` reports the same facts (`is_generated =
  'ALWAYS'`, `generation_expression`, the extension column `generation_storage`, `is_identity = 'YES'`,
  `identity_generation`, `identity_start`, `identity_increment`), `GetCreateTableScript` writes both clauses exactly
  as declared, and both layouts persist them across a reopen (a database written by 2.3.16 or earlier reads an identity
  column as a plain auto-increment key and a computed column without its storage keyword until the table is
  recreated).
- **gRPC.** `GetSchema` answers the same contract over the network — primary key, unique constraints,
  `NOT_NULL`, checks, foreign keys, indexes and `row_id_column` — and the REST `/api/v1/schema` endpoint is
  built from the same reader; see `docs/manual/server.md` §9.7. A column's ordinal is its position in
  `TableSchema.columns` *and* is sent explicitly in `ColumnMetadata.ordinal`, and a session may only read
  the schema of the database it connected to.

