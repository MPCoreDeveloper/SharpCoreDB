# For tool authors

What a database tool may rely on when it drives SharpCoreDB through `SharpCoreDB.Data.Provider` (issue #676 item 7). Each
statement here is pinned by a test; the file names are given so you can check.

## Identifiers and literals

| Form | Example | Notes |
|---|---|---|
| Bare identifier | `books`, `Books` | case-insensitive: identifiers are compared with `OrdinalIgnoreCase` |
| Double quotes | `"order"` | for a reserved word or a space (`"my table"`) |
| Square brackets | `[order]` | Microsoft style, accepted |
| Backticks | `` `order` `` | MySQL style, accepted |
| String literal | `'it''s fine'` | the escape is a **doubled** quote; a backslash is not an escape (same as SQLite) |
| Number | `42`, `-1.5`, `1e3` | parsed with the invariant culture |
| Vector | `[1, 0.5, -1]` | the vector literal for a `VECTOR(n)` column |

`SELECT` list items may be aliased with `AS name`, which is the name a reader reports.

## Parameters

- **Named**: `@name` — `cmd.Parameters.Add(new SharpCoreDBParameter("@name", value))`, and the same shape for
  `ExecuteSQL(sql, Dictionary<string, object?>)`. A key may be given with or without its `@`.
- On a `SELECT` the value is not rendered into the statement (issue #674, steps 1 and 2): the template keeps the
  `@name` placeholder and the evaluator resolves it by name, and `INSERT … VALUES` / `UPDATE … SET … [WHERE …]` build
  their row / SET values from the parameter objects. What still goes through the binder: a `JOIN`, a positional `?`,
  `IN (VALUES (…))`, a subquery, a `CASE` / string-aggregate select item, a `sqlite_master` / `information_schema` /
  `GRAPH_RAG` query, a statement the parser cannot read in full, `INSERT … SELECT` / `ON CONFLICT` / `INSERT OR …` /
  `RETURNING`, a computed SET value (`SET n = n + 1`), and `DELETE`. Treat binding as the correct API for every case — it
  is the fallback for all of the above and it applies the same values.

Reader tips: `PRAGMA table_info(t)` and `SELECT * FROM information_schema.columns` both answer, and
`GetSchema("Columns" | "Indexes" | "DataTypes")` answers without a catalog query at all.

## Paging

```sql
SELECT id, title FROM books ORDER BY id LIMIT 10 OFFSET 20;
SELECT id FROM books ORDER BY id LIMIT -1 OFFSET 20;   -- skip without a cap
```

`OFFSET` without a `LIMIT` is refused (`OFFSET requires a LIMIT`, SQLite's own wording) rather than ignored: a client that
believed it had page 2 would otherwise silently receive page 1.

## Which statements change data

A tool that opens `ReadOnly=true` can refuse the rest up front:

| Changes data | Leaves data alone |
|---|---|
| `INSERT`, `UPDATE`, `DELETE` | `SELECT`, `WITH … SELECT`, `EXPLAIN` |
| `CREATE`, `ALTER`, `DROP` (table, index, view, procedure, vector index) | `PRAGMA table_info`, `information_schema` queries |
| transaction control that commits a write (`BEGIN`, `COMMIT`, `ROLLBACK` of one) | |

Two forms are **not** part of the dialect yet, so a generator that emits them will fail loudly rather than silently:
`INSERT OR IGNORE` / `INSERT OR REPLACE` (the statement router only accepts `INSERT INTO`) and `MERGE`. If your tool needs
upserts today, run `UPDATE`, then `INSERT` when the update affected no row.

A write on a read-only connection throws `SharpCoreDBException` with
`Code == SharpCoreDBErrorCode.ReadOnlyViolation` (the engine's own type is `ReadOnlyDatabaseException`), and the message
names the operation. See `docs/DATABASE_FILES.md` for the full read-only guarantee.

## Type names

| SQL name | `DataType` | Reported by `DataTypes` |
|---|---|---|
| `INTEGER`, `INT`, `INT2`, `INT4`, `SMALLINT`, `TINYINT`, `MEDIUMINT` | `Integer` | `System.Int32` |
| `BIGINT`, `INT8`, `LONG` | `Long` | `System.Int64` |
| `TEXT`, `VARCHAR`, `NVARCHAR`, `CHAR`, `CLOB` | `String` | `System.String` |
| `REAL`, `FLOAT`, `DOUBLE`, `DOUBLE PRECISION` | `Real` | `System.Double` |
| `DECIMAL`, `NUMERIC`, `NUMBER` | `Decimal` | `System.Decimal` |
| `BOOLEAN`, `BOOL` | `Boolean` | `System.Boolean` |
| `DATETIME`, `DATE`, `TIMESTAMP`, `TIMESTAMPTZ` | `DateTime` | `System.DateTime` |
| `BLOB`, `BYTEA`, `BINARY`, `VARBINARY` | `Blob` | `System.Byte[]` |
| `GUID`, `UUID` / `ULID` / `ROWREF` | `Guid` / `Ulid` / `RowRef` | `System.Guid` / `System.String` / `System.String` |
| `VECTOR` or `VECTOR(n)` | `Vector` | `System.Single[]` |

An unknown name falls back to SQLite's affinity rules (`SqlTypeAffinity`), so `VARCHAR2(50)` is text and `JUNK` is
numeric-or-text by affinity rather than an error.

## `EXPLAIN` — the plan contract

```sql
EXPLAIN SELECT * FROM books WHERE author_id = 1;
```

One row, three columns, and the shape is versioned (`QueryPlanExplainer`):

| Column | Value |
|---|---|
| `version` | plan schema version (currently `1`) |
| `format` | `json` |
| `plan` | the plan as a JSON document: chosen access path, index used, estimated rows, and the reason for the choice |

The plan JSON is the same model the server's `Explain` RPC returns, so a plan viewer can render either without scraping
engine internals (issue #569). `EXPLAIN` of a table that does not exist fails, exactly as the `SELECT` would.

## Supported-version policy

- `ServerVersion` and `SharpCoreDBConnection.ServerVersion` report the **assembly** version (`2.3.16` today; 2.3.17 next), not a constant.
- The single-file **format version** is `2` (`1` is the legacy fixed-region layout; a read-write open migrates it and keeps
  a copy, a read-only open refuses it). `DatabaseProbe.Identify` reports it before you open anything.
- Security advisories are published as GitHub Security Advisories with `patched_versions`. If you are below the listed
  version, upgrade: the advisories name the exact behaviour that was wrong.
- The supported line is the current minor (`2.3.x`); a database written by it is readable by the next minor, and the
  format-version check above is the only migration gate.

## A sample to test against

```csharp
var db = factory.Create(path, password);   // either layout
SampleDatabase.Seed(db);                   // tables, keys, a unique index, an index, a view, a procedure, a vector column
```

Two authors, three books, one view (`recent_loans`), one procedure (`books_by_author`), a unique index on
`authors(name)`, an index on `books(author_id)` and a `VECTOR(3)` column with unit vectors — pinned by
`SampleDatabaseTests` in both storage layouts, so a difference you see is a real difference.
