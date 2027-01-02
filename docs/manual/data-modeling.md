# 4. Data Modeling

> Types, keys, constraints, collation, and schema management. Deep dives:
> [`docs/features/AUTO_ROWID.md`](../features/AUTO_ROWID.md) ·
> [`docs/collation/COLLATION_GUIDE.md`](../collation/COLLATION_GUIDE.md) ·
> [`docs/serialization/README.md`](../serialization/README.md)

---

## 4.1 Data types

| SQL type | .NET type | Notes |
|----------|-----------|-------|
| `TEXT` | `string` | UTF-8, collation-aware |
| `INTEGER` | `int` | 32-bit; `INTEGER PRIMARY KEY` acts as rowid alias (SQLite-compatible) |
| `LONG` | `long` | 64-bit |
| `REAL` | `double` | IEEE-754 |
| `DECIMAL` | `decimal` | 28-digit fixed point |
| `BOOLEAN` | `bool` | stored as 0/1 |
| `DATETIME` | `DateTime` | UTC, tick precision |
| `GUID` | `Guid` | 16-byte |
| `ULID` | `Ulid` | 16-byte sortable ID |
| `BLOB` | `byte[]` | binary payloads |
| `ROWREF` | internal | row reference/pointer |

### 4.1.1 Type affinity and type aliases

The declared type of a column is resolved once, in `SqlTypeAffinity` (`src/SharpCoreDB/Services/SqlTypeAffinity.cs`),
and every DDL path uses that resolver — `CREATE TABLE`, `ALTER TABLE … ADD COLUMN` in both the multi-file and
single-file engines. A size argument is ignored for the mapping (`VARCHAR(255)` and `DECIMAL(10,2)` behave like
`VARCHAR` and `DECIMAL`), and a column declared without a type gets **BLOB** affinity, as in SQLite.

Recognised aliases (same .NET type as the canonical name above):

| Declared type | Maps to | |
|---------------|---------|---|
| `INT`, `INT2`, `INT4`, `INT16`, `INT32`, `SMALLINT`, `TINYINT`, `MEDIUMINT` | `INTEGER` | `UseSqliteIntegerAffinity` also applies here |
| `INT8`, `INT64`, `BIGINT` | `LONG` | |
| `VARCHAR`, `NVARCHAR`, `NCHAR`, `CHARACTER`, `CLOB`, `CHAR` | `TEXT` | |
| `DOUBLE`, `FLOAT`, `FLOAT4`, `FLOAT8`, `DOUBLE PRECISION` | `REAL` | |
| `BOOL` | `BOOLEAN` | |
| `DATE`, `TIMESTAMP`, `TIMESTAMPTZ` | `DATETIME` | |
| `NUMERIC`, `NUMBER` | `DECIMAL` | |
| `UUID` | `GUID` | |
| `BYTEA`, `BINARY`, `VARBINARY` | `BLOB` | |
| `VECTOR(1536)` | `VECTOR` | dimension is kept in the declaration |

Any other name is classified with SQLite's affinity rules: a name containing `INT` gets INTEGER affinity
(so `INT8`, `SMALLINT`, `UNSIGNED BIG INT` and even `POINT` land in the integer bucket), one containing
`CHAR`, `CLOB` or `TEXT` gets TEXT, one containing `BLOB` gets BLOB, and one containing `REAL`, `FLOA` or
`DOUB` gets REAL. A name in none of those buckets keeps the engine's historical **TEXT** mapping rather than
SQLite's NUMERIC affinity: a SQLite NUMERIC column may hold a number *or* non-numeric text, while an engine
column has exactly one .NET type, so TEXT is the honest choice for an unknown name (it is also what every
previous release did, so existing schemas are unaffected).

> Only newly created columns are affected by a change here. The column types of an existing table are stored
> in its metadata (multi-file: the table JSON; single-file: the SCDB table entry) and are read back on reopen,
> so a database written by an earlier release keeps the types it was written with.

Regression coverage: `DeclaredTypeAffinityTests` (the affinity and extraction tables, `CREATE TABLE`,
`ALTER TABLE` on both storage modes, and the views that report `data_type`).

### 4.1.1a Strict typed values and identifier limits

Columns are **statically typed** in the native profile: a value that cannot be converted to the column's declared
type is rejected with `InvalidOperationException: Invalid value '…' for data type …` rather than stored as text
(as SQLite's dynamic typing would). This matches the PostgreSQL, T-SQL and ANSI SQL profiles.
`UseSqliteIntegerAffinity` / `SqlDialect = Sqlite` only widen `INTEGER` to `Int64`; they do not turn a column into
a dynamically typed one.

Identifiers are limited by the persisted metadata format: table names up to **63 bytes** (the same maximum as
PostgreSQL identifiers) and column names up to **31 bytes**. Longer names are refused with an explicit error
instead of being truncated. Directory-mode table names must also be portable file names, because a directory table
is stored as `<name>.dat`: `"` and a trailing space/dot are refused in directory mode (use single-file `.scdb`
storage for such SQL-quoted names). Single-file storage accepts SQL-standard doubled quotes (`"odd""name"`),
quoted keywords/spaces (`"order table"`, `"order by"`) and padded quoted names (`"  spaced  "`).

### 4.1.2 Schema changes (`ALTER TABLE`)

| Statement | Behaviour |
|---|---|
| `ALTER TABLE t ADD [COLUMN] c TYPE [constraints]` | appends the column. The constraints the DDL reads are `NOT NULL`, `UNIQUE`, `AUTO`, `PRIMARY KEY`, `COLLATE …` and `DEFAULT …`; existing rows take the declared default (NULL when there is none). Adding a `NOT NULL` column **without** a default to a table that already holds rows is rejected, as SQLite rejects it. |
| `ALTER TABLE t DROP [COLUMN] c` | removes the column and its value from every row. A primary-key column cannot be dropped. |
| `ALTER TABLE t RENAME COLUMN a TO b` | renames the column wherever it is referenced (rows, unique constraints, foreign keys). |
| `ALTER TABLE t RENAME TO u` | renames the table. An unqualified `u` keeps the table in its schema (`sales.orders RENAME TO orders2` is `sales.orders2`, as in PostgreSQL); a qualified one is taken as written. On single-file storage the name-keyed blocks move with it and the old name's blocks are removed. |
| `ALTER TABLE t ALTER [COLUMN] c SET DEFAULT value` | sets the column's default — a quoted or numeric constant, a folded constant, or an evaluated `CURRENT_TIMESTAMP`-family expression; `NULL` clears it. Rows already stored keep their values. |
| `ALTER TABLE t ALTER [COLUMN] c DROP DEFAULT` | removes the column's default; later inserts that omit the column store `NULL`. |
| `ALTER TABLE t ADD [CONSTRAINT name] CHECK (expr)` | adds a table-level CHECK. The rows already stored are validated first: a row that violates the expression refuses the statement, and the constraint is not added. A declared name is kept (and persisted) for a later `DROP CONSTRAINT`. |
| `ALTER TABLE t ADD [CONSTRAINT name] UNIQUE (a[, b])` | adds a UNIQUE constraint. The stored rows are validated first (NULLs are distinct): a duplicate refuses the statement with `could not create unique index "name": Key (a)=(…) is duplicated.` Later writes are checked exactly as for a UNIQUE declared in `CREATE TABLE`. |
| `ALTER TABLE t ADD [CONSTRAINT name] PRIMARY KEY (a[, b])` | makes the columns the table's key. Refused when the table already has one, or when a stored row has a NULL or a duplicate key. On a keyless table the hidden `_rowid` goes and the stored rows are rewritten under the key, as `CREATE TABLE … PRIMARY KEY` stores them; a composite key on directory storage is a UNIQUE over its columns beside the row id, as in `CREATE TABLE`. The key columns become NOT NULL. Directory storage converts COLUMNAR tables only (PAGE_BASED and HYBRID tables refuse the statement). |
| `ALTER TABLE t ADD [CONSTRAINT name] FOREIGN KEY (a[, b]) REFERENCES p [(x[, y])] [ON DELETE …] [ON UPDATE …]` | adds a foreign key. Without a column list it references p's primary key; named columns must be p's primary key or a UNIQUE. Every stored key without a NULL must exist in p, else `insert or update on table "t" violates foreign key constraint "name"`. Then enforced, with its actions, as a `CREATE TABLE` foreign key. |
| `ALTER TABLE t DROP CONSTRAINT [IF EXISTS] name [CASCADE \| RESTRICT]` | removes a table-level CHECK, a UNIQUE, a PRIMARY KEY or a FOREIGN KEY — by its declared name, or by the deterministic name an unnamed one is reported under (`CHECK:t:n`, `UNIQUE:t:a,b`, `PRIMARY_KEY:t`, `FOREIGN_KEY:t:a:p`). The constraint stops being enforced and its automatic index goes; a dropped primary key leaves the table keyless (stored with a new `_rowid` per row). A PRIMARY KEY or UNIQUE that a foreign key references is refused (`cannot drop constraint … because other objects depend on it`) unless `CASCADE`, which drops those foreign keys too. Without `IF EXISTS` an unknown name is an error. |

`ADD`/`DROP`/`RENAME COLUMN`, `ADD`/`DROP CONSTRAINT` and `RENAME TO` keep the recorded `CREATE TABLE` text (`sqlite_master.sql`) in step, schema-qualified tables
(`ALTER TABLE sales.orders …`) included: `ADD CONSTRAINT` writes the constraint after the last definition and
`DROP CONSTRAINT` takes it out with its comma, or takes a column's own `UNIQUE`/`PRIMARY KEY`/`REFERENCES` clause out of
the column definition (issue #874).

Both storage layouts persist these. Directory storage rewrites the table's metadata; single-file storage flushes
the rows in the new shape (the fixed-width record layout is positional, so an ADD/DROP re-serializes every record),
rewrites the column block and re-keys the table directory entry. Before this the single-file engine changed the
in-memory table only, so a reopen silently reverted the ALTER — pinned by `SingleFileAlterTableTests` (6 cases across
both row layouts).

## 4.2 Primary keys & auto-generated IDs

```sql
-- SQLite-style rowid alias (INTEGER PRIMARY KEY)
CREATE TABLE t1 (id INTEGER PRIMARY KEY, name TEXT);

-- Integer auto-increment (persisted across restarts)
CREATE TABLE t2 (id INTEGER PRIMARY KEY AUTO, name TEXT);

-- Hidden _rowid: when a table has NO explicit PRIMARY KEY,
-- SharpCoreDB injects a hidden _rowid (ULID, AUTO, PRIMARY KEY, NOT NULL)
-- exactly like SQLite's rowid — but ULID-based instead of monotonic integer:
CREATE TABLE t3 (name TEXT, email TEXT);   -- _rowid ULID auto-PK added automatically

-- Explicit ULID key (set values yourself, or leave null to auto-generate)
CREATE TABLE t4 (id ULID PRIMARY KEY, name TEXT);
```

- `_rowid` is a hidden auto-generated primary key of type **ULID** (`Ulid.NewUlid()`) — sortable by
  time, collision-free across nodes, and index-friendly.
- `id INTEGER PRIMARY KEY AUTO` gives the classic monotonic integer counter, persisted across
  restarts.
- **SQLite rowid compatibility is opt-in:** set `DatabaseConfig.SqliteRowIdMode = SqliteRowIdMode.VirtualInteger`
  when creating a database to give new keyless tables a hidden persisted integer mapping for SQLite's
  `rowid`/`oid`/`_rowid_` names (`max + 1`, stable across UPDATE/reopen, hidden from `SELECT *`/metadata).
  The native ULID stays in `_rowid`, and `ULID_EPOCH(_rowid)` / `ULID_TIMESTAMP(_rowid)` expose its embedded
  timestamp in SQL; `ULID()`/`ULID_NEW()`/`NEWULID()` create new ULIDs. Default `NativeUlid` mode refuses
  `rowid` on keyless tables with a clear error. Tables with `INTEGER PRIMARY KEY` alias `rowid` to that key in both modes.
- Explicit `GUID`/`ULID` columns auto-generate their value when inserted with a null/missing key.
- `id INTEGER GENERATED ALWAYS AS IDENTITY` and `GENERATED BY DEFAULT AS IDENTITY` follow PostgreSQL. A `BY DEFAULT`
  identity takes any value you give it. An `ALWAYS` identity refuses one: `INSERT INTO t (id, …) VALUES (50, …)` fails
  with `cannot insert a non-DEFAULT value into column "id"`, unless the statement says
  `INSERT INTO t (id, …) OVERRIDING SYSTEM VALUE VALUES (…)`, and `UPDATE t SET id = …` fails with
  `column "id" can only be updated to DEFAULT`. A NULL asks for the generated value (there is no `DEFAULT` inside
  `VALUES`). `OVERRIDING USER VALUE` is not supported. Backup, password change and
  migration copy the stored values as they are.
- `UPDATE t SET id = DEFAULT` gives each updated row the identity's next value (for `ALWAYS` and `BY DEFAULT` alike, and
  for an `AUTO`, `AUTOINCREMENT` or rowid `INTEGER PRIMARY KEY` key), drawn from the counter inserts use, so the key
  changes and the counter moves on. A referenced key follows the foreign key's `ON UPDATE` action. In general
  `SET col = DEFAULT` stores what an INSERT leaving the column out would: the declared `DEFAULT`, or NULL.
- An explicit key (`OVERRIDING SYSTEM VALUE`, or any value given to a `BY DEFAULT` identity or `AUTO` key on INSERT)
  keeps the counter above it, so a later generated key cannot collide with it. PostgreSQL does not move its sequence
  there.

See [`docs/features/AUTO_ROWID.md`](../features/AUTO_ROWID.md).

## 4.3 Constraints

```sql
CREATE TABLE orders (
  id        LONG PRIMARY KEY,
  customer  LONG NOT NULL,
  total     REAL DEFAULT 0,
  status    TEXT CHECK (status IN ('open','closed')),
  created   DATETIME DEFAULT current_timestamp,
  UNIQUE (customer, created)
);
```

Foreign keys are **enforced** on both storage layouts: an orphan `INSERT` is rejected, and `ON DELETE` / `ON UPDATE`
actions (`CASCADE`, `SET NULL`, `RESTRICT` / `NO ACTION`) run when the referenced key is deleted or changed. A
`DEFERRABLE INITIALLY DEFERRED` definition is accepted; checks run at statement time.

### 4.3.1 Computed columns

```sql
CREATE TABLE line_items (
  qty        INTEGER,
  price      REAL,
  line_total REAL GENERATED ALWAYS AS (qty * price) STORED,
  label      TEXT GENERATED ALWAYS AS ('Qty ' || qty) VIRTUAL
);
```

A column declared `GENERATED ALWAYS AS (expr)` is computed when the row is written — the expression reads the row as
the statement leaves it, defaults and auto keys included — and it is recomputed on every `UPDATE` of that row.
`STORED` and `VIRTUAL` are both accepted and share one model: the value is computed on each write, and the expressions
persist with the table, so a reopened database recomputes the same values. A computed column cannot be written, as
in SQLite: `INSERT INTO line_items (qty, price, line_total) …` fails with
`cannot INSERT into generated column "line_total"`, `UPDATE line_items SET line_total = …` with
`cannot UPDATE generated column "line_total"`, and `INSERT INTO line_items VALUES (2, 9.5)` fills `qty` and `price`
only — a computed column is left out of an INSERT's implicit column list. `GENERATED … AS IDENTITY` (no parenthesis)
stays the generated-key spelling of [4.2 Primary keys & auto-generated IDs](#42-primary-keys--auto-generated-ids).

## 4.4 Collation

| Collation | Behavior |
|-----------|----------|
| `BINARY` | byte-wise (default, fastest) |
| `NOCASE` | ASCII case-insensitive |
| `RTRIM` | ignores trailing spaces |
| `UNICODE_CI` | Unicode case-insensitive |
| `LOCALE("xx_XX")` | ICU/OS locale-aware |

```sql
CREATE TABLE users (name TEXT COLLATE NOCASE);
SELECT * FROM users WHERE name = 'ADA' COLLATE NOCASE;  -- matches 'ada'
```

> ⚡ `BINARY` collation is the only one that can be matched via pure SIMD byte compares.
> Prefer it on hot lookup columns. See [`docs/collation/COLLATION_GUIDE.md`](../collation/COLLATION_GUIDE.md).

## 4.5 Schema management APIs

- `db.CreateTable(...)`, `db.DropTable(...)`, `db.RenameTable(...)`, `db.AlterTable(...)`
- `db.AddColumn`, `db.DropColumn`, `db.RenameColumn`
- `db.GetTableMetadata(name)` for column/index introspection
- `db.GetTables()` enumerates the catalog

## 4.6 Schemas

```sql
CREATE SCHEMA sales;
CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, total REAL);
INSERT INTO sales.orders (id, total) VALUES (1, 10.0);
SELECT id, total FROM sales.orders;
DROP SCHEMA sales CASCADE;
```

`CREATE SCHEMA [IF NOT EXISTS] name [AUTHORIZATION owner]` registers a schema; `DROP SCHEMA [IF EXISTS] name
[CASCADE|RESTRICT]` removes it — `RESTRICT` (and the default) refuses while the schema has tables, `CASCADE` drops
them first. A schema is the namespace prefix of the table name: `s1.t` is a table in schema `s1` and works in
`CREATE TABLE`, `INSERT`, `SELECT`, `UPDATE`, `DELETE` and `DROP TABLE`. The registry persists with the catalog on
both storage layouts.

Every metadata surface splits the name the same way: `sales.orders` is schema `sales`, table `orders`, and an
unqualified name is in schema `public`. That holds for `information_schema.tables`, `columns`, `views`, `indexes`,
`triggers` and the constraint views (`table_schema`/`table_name`, `constraint_schema`, `event_object_schema`), for
`TableInfo.Schema`/`TableInfo.LocalName`, and for gRPC `TableSchema.schema_name`. `TableInfo.Name` stays the
canonical identifier (`sales.orders`) that `GetColumns`, `GetConstraints` and SQL accept.

A table can be created in a schema without `CREATE SCHEMA` (`CREATE TABLE newschema.t2 (…)`). That schema exists
for as long as one of its tables or views does: `information_schema.schemata`, `IMetadataProvider.GetSchemas()` and
gRPC `SchemaResponse.schemas` list it after `public`, `information_schema` and `pg_catalog`, and
`DROP SCHEMA newschema CASCADE` drops it with its tables.

Each part of a schema-qualified name may be bare or quoted on its own, with `"…"`, `[…]` or `` `…` ``: `sales.orders`,
`"sales"."orders"`, `sales."orders"`, `"sales".orders`, `[sales].[orders]` and `` `sales`.`orders` `` all name the
table registered as `sales.orders`, as schema tools for PostgreSQL, SQL Server and MySQL write it. A quoted part may hold
a space or a keyword: `CREATE TABLE "my schema"."my table" (…)` registers `my schema.my table`, in schema `my schema`.
That holds wherever a table is named — `CREATE`/`DROP`/`ALTER TABLE`, `TRUNCATE`, `INSERT`, `UPDATE`, `DELETE`,
`SELECT … FROM`/`JOIN` (with or without an alias, and in a comma join), `CREATE INDEX … ON`, `CREATE TRIGGER … ON`,
`REFERENCES`, a view's or a CTE's query and `PRAGMA table_info(…)` — on both storage layouts.

In an expression a dotted name keeps its SQL meaning: two parts are a table (or alias) and a column, so `o.id` and
`"o"."id"` are the column `id` of `o`; three parts are a schema, a table and a column (`"sales"."orders"."amount"`), and
`"sales"."orders".*` is every column of the table.

One quoted part that holds a dot is the flat name itself: `"sales.orders"` names the same table as `sales.orders`,
as it always has. That differs from PostgreSQL, where `"sales.orders"` is a table called `sales.orders` in the default
schema; a schema-qualified name is never stored as two levels here, so the two spellings cannot name different tables.
`GetCreateTableScript` writes the schema and the table quoted apart, each only when it needs it (`sales.orders`,
`"my schema"."order items"`), so its script runs again here and on PostgreSQL.
