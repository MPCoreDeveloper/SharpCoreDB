# Feature Specification: Dialect profiles, native ULID row identity, persisted virtual SQLite rowid, and ULID SQL functions

**Feature Branch**: `[010-dialect-profiles-ulid-rowid]`
**Created**: 2026-12-21
**Status**: **IN PROGRESS — Phase 1 merged (PR #840, `23f6a427`); Phase 2 foundation merged (PR #842, `3aafe9ba`) plus join rowid fix (PR #843, `24bb4df6`); ADO.NET/EF/server dialect & rowid selection merged (PR #844, `31b071af`); full `VirtualInteger` rowid SQL surface merged (PR #846, `43f0e8bf`); Phase 5 migration helper implemented (`feat/phase5-rowid-migration`, issue #849). Phase 3 (PostgreSQL profile, issue #847) completed in feat/phase3-postgres-complete (dollar-quoted strings, $1 parameters, ILIKE, DELETE USING, sequence functions, PostgreSQL NULL ordering/LIKE/error wording, Docker PostgreSQL differential probe harness); Phase 4 (T-SQL profile, issue #848) completed in feat/phase4-tsql-complete (TOP, OUTPUT, DECLARE/GO, IDENTITY, UPDATE/DELETE FROM, T-SQL functions/catalogs, SQL Server error wording, T-SQL probe harness).**
**Related**: issue #839 (design discussion, `@CastleSoft` notified), PR #827, PR #828, issue #788 (SQLite compatibility audit), issue #789 (ANSI audit)

## 1. Problem statement

SharpCoreDB is an embedded, encrypted, strongly typed database with two storage layouts:

- **Directory storage** (`Database`, one file per table plus metadata): a table created without an explicit
  `PRIMARY KEY` receives a hidden `_rowid` column of type `ULID` (`AUTO`, `NOT NULL`, primary key).
  This is the AUTO_ROWID identity and the SQLite-style rowid concept, but with a ULID instead of a monotonic
  integer.
- **Single-file storage** (`SingleFileDatabase`, `.scdb`): the DDL path constructs `SingleFileTable`
  directly and never injected the hidden `_rowid` column. `SingleFileTable.HasInternalRowId` exists only
  for schema compatibility and is inert. A keyless single-file table therefore has no stable row locator
  at all (`docs/manual/query.md` §6.8: “a keyless single-file table has no stable locator”).

The two layouts also differ from SQLite's `rowid` rules. SQLite gives every rowid table an integer rowid;
`rowid`, `oid` and `_rowid_` are aliases for it, and when a table declares `INTEGER PRIMARY KEY` that column
is the rowid. PR #827 implemented the `INTEGER PRIMARY KEY` half on both layouts (52/52 probe cases) and
refused `rowid` on a keyless table with a clear error, instead of silently answering `NULL`.

At the same time we want to support **PostgreSQL** and **T-SQL (SQL Server)** as future SQL surfaces. Those
dialects conflict with SQLite and with each other on semantics, not only syntax. A single global "rowid mode"
or a set of independent booleans (`UseSqliteIntegerAffinity`, `RowIdMode`, `AnsiNulls`, ...) cannot express
those conflicts: it would allow impossible combinations and silently change answers.

This specification records the design agreed with the maintainer:

1. **ULID is the native physical row identity** of SharpCoreDB and is preserved — it is temporally sortable,
   distributed, coordination-free and a deliberate improvement over a monotonic integer.
2. **Both storage layouts get the same hidden ULID `_rowid` identity** for new keyless tables.
3. **SQLite rowid compatibility is an opt-in, persisted virtual mapping** inside the SQLite compatibility
   dimension, not a replacement for the ULID. The integer is hidden and materialised as a persisted
   mapping, so `rowid = N` keeps SQLite's uniqueness, stability, `max + 1` assignment and `last_insert_rowid`.
4. **ULID features are exposed to SQL** so queries can use the timestamp/epoch embedded in the ULID.
5. **Dialect support is a session/connection profile** (Native, SQLite, PostgreSQL, T-SQL), never per-statement
   auto-detection and never a mix of contradictory global flags. Phases 2–5 define the profile contract.

The full conflict matrix and phased roadmap follow below.

## 2. Design principles

- **No silent wrong answers.** If a name or syntax belongs to an inactive dialect, refuse it with a clear,
  actionable error instead of interpreting it with another dialect's semantics (the rule the SQLite sweep
  work in PRs #827/#828 and the probe suites enforce).
- **One active dialect per session/connection.** Embedded callers select it in options; a server endpoint
  selects it from the protocol (pgwire → PostgreSQL, gRPC/REST/native → Native, a future T-SQL endpoint →
  T-SQL). A statement is never auto-detected from its text.
- **Native identity is not dialect-specific.** `_rowid` (ULID) is a SharpCoreDB extension available in every
  profile; SQLite's aliases (`rowid`, `oid`, `_rowid_`) are SQLite-only semantics. Note the spelling
  difference: our hidden column is `_rowid` (one leading underscore); SQLite's third alias is `_rowid_`
  (underscore on both sides). They do not collide.
- **Opt-in compatibility changes are persisted or clearly scoped.** A mode that changes visible SQL answers
  (`SqliteRowIdMode.VirtualInteger`, `UseSqliteIntegerAffinity`) is opt-in, documented, and tested across
  reopen. Native behaviour stays the default.
- **Backward compatibility.** Existing files stay readable. New hidden columns appear only for new tables
  (or after an explicit migration); existing tables keep their recorded schema. New serialized columns and
  formulas are covered by reopen and format-compatibility canaries.
- **Strong typing is a feature.** SQLite's dynamic typing is deliberately not copied into storage; dialect
  profiles can map declared SQL type names differently (`INTEGER` 64-bit in SQLite affinity vs 32-bit in
  PostgreSQL/T-SQL) without changing the engine's runtime column types.

## 3. Dialect conflict matrix

The following table is the normative reference for the dialects we intend to support. Where two dialects
disagree, the active profile selects one behaviour; the other dialect's syntax is rejected or produces
that dialect's expected error under its own profile.

| Area | Native / SQLite | PostgreSQL | T-SQL (SQL Server) |
|---|---|---|---|
| `rowid`, `oid`, `_rowid_` | SQLite rowid names; `INTEGER PRIMARY KEY` is the alias; keyless tables depend on `SqliteRowIdMode` (see §5) | No rowid; `oid` is legacy/system; `ctid` is a physical tuple pointer that changes on update/vacuum | No rowid; identity via `IDENTITY` and `SCOPE_IDENTITY()` / `OUTPUT INSERTED.*` |
| Native identity extension | `_rowid` ULID hidden column (both storages) | `_rowid` ULID may remain as a SharpCoreDB extension; `rowid` is still invalid | Same `_rowid` extension; `rowid` is invalid (`Invalid column name 'rowid'`) |
| Auto keys | `INTEGER PRIMARY KEY` (rowid alias), `INTEGER PRIMARY KEY AUTO` / `AUTOINCREMENT` | `GENERATED ... AS IDENTITY`, `SERIAL`/`BIGSERIAL`, sequences | `IDENTITY(seed, increment)`; `SCOPE_IDENTITY()`, `@@IDENTITY` |
| Paging | `LIMIT n [OFFSET m]`, `LIMIT m, n`, `FETCH FIRST` where accepted | `LIMIT`/`OFFSET`, `FETCH FIRST ... ROWS ONLY`, `LIMIT ALL` | `TOP n`, `OFFSET n ROWS FETCH NEXT m ROWS ONLY` (requires `ORDER BY`) |
| Default NULL ordering | NULLS FIRST on ASC, NULLS LAST on DESC | NULLS LAST on ASC, NULLS FIRST on DESC (opposite) | NULL is lowest: first on ASC, last on DESC |
| `LIKE` case | ASCII case-insensitive by default | Case-sensitive; `ILIKE` is case-insensitive | Depends on collation (commonly case-insensitive) |
| Identifier case | ASCII case-insensitive matching (PR #807) | Unquoted folds to lower case; quoted is case-sensitive | Typically case-insensitive collation; `[bracket]` identifiers |
| String concatenation | `||` (plus SQLite coercion rules) | `||`; `+` is numeric only | `+` (with implicit conversions); `CONCAT`, `STRING_AGG` |
| Declared `INTEGER` | 64-bit affinity (`UseSqliteIntegerAffinity` opt-in today; SQLite profile implies it) | 32-bit `integer`; `BIGINT`/`int8` for 64-bit | 32-bit `int`; `BIGINT` for 64-bit |
| Upsert | `INSERT OR REPLACE`, `INSERT OR IGNORE`, `ON CONFLICT ... DO UPDATE/NOTHING` | `ON CONFLICT ... DO UPDATE/NOTHING` | `MERGE`, no `ON CONFLICT` |
| Returning | `RETURNING` | `RETURNING` | `OUTPUT INSERTED.*` / `OUTPUT DELETED.*` |
| Update/delete with second relation | `UPDATE ... FROM` (SQLite 3.33+), subqueries | `UPDATE ... FROM`, `DELETE ... USING` | `UPDATE ... FROM` and `DELETE ... FROM` with T-SQL semantics |
| Functions (examples) | `LENGTH`, `IFNULL`, `datetime('now')`, `strftime`, `last_insert_rowid()` | `LENGTH`, `COALESCE`, `NOW()`, `to_char`, `lastval()`, `gen_random_uuid()` | `LEN`, `ISNULL(a,b)`, `GETDATE()`, `DATEADD`, `CONVERT`, `SCOPE_IDENTITY()` |
| Catalogs | `sqlite_master` / `sqlite_schema`, `information_schema` extension | `information_schema`, `pg_catalog` | `INFORMATION_SCHEMA`, `sys.*` |
| Parameters | `?`, `:name`, `@name` | `$1`, `$2` (pgwire translates these today) | `@p`, `@@IDENTITY` |
| Quoting | `"x"`, `[x]`, `` `x` `` | `"x"`; `[ ]` is array/subscript syntax | `[x]`, `"x"` (QUOTED_IDENTIFIER ON) |
| Batch / procedural | `BEGIN`/`COMMIT`/`SAVEPOINT` | Dollar quoting `$$...$$`, `DO`, `CALL`, nested block comments | `GO` batch separator, `DECLARE @x`, `IF`/`TRY...CATCH`, `EXEC` |

Consequences:

- `SELECT rowid FROM t` is **not** portable. It is resolved only in the SQLite/Native profile; PostgreSQL and
  T-SQL profiles answer their own "column does not exist" error.
- `ORDER BY` NULL order, `LIKE`, `INTEGER` width, string `+`, `rowid` identity and type mapping are
  **semantic** choices. A tolerant parser cannot decide them per statement; a session profile must.
- `_rowid` (ULID) is intentionally orthogonal: a SharpCoreDB extension, hidden from `SELECT *` and schema
  discovery, available in every dialect when explicitly named. It does not make `rowid` valid in
  PostgreSQL or T-SQL.

## 4. Dialect profile architecture (Phases 2–5)

### 4.1 Profile selection

Introduce one active profile per connection/session:

```csharp
public enum SqlDialectKind
{
    Native,   // default: SQLite semantics plus SharpCoreDB extensions (current behaviour)
    Sqlite,   // strict SQLite compatibility profile
    Postgres, // PostgreSQL semantics
    TSql      // SQL Server semantics
}
```

- Embedded callers choose the profile in `DatabaseOptions` / connection string (for example `Dialect=Sqlite`).
- The server selects it from the protocol: pgwire connections use `Postgres`; gRPC/REST/native connections
  use `Native`; a future T-SQL endpoint uses `TSql`.
- No per-statement auto-detection. Ambiguous statements are evaluated by the active profile.
- The stored data format is independent of the profile. DDL is interpreted at statement time and the
  resolved `DataType` is persisted in table metadata; opening an existing database under another dialect
  never reinterprets stored column types. Identity/rowid metadata (`HasInternalRowId`, virtual rowid column)
  is schema data, not dialect state.

### 4.2 Profile contract

`ISqlDialect` / `Services/SqlDialect.cs` already exists as a small formatter skeleton (`TranslateFunction`,
`FormatLimitClause`, `QuoteIdentifier`) and is barely used by the parser. The profile replaces that skeleton
with a semantic contract consumed by the parser, planner, evaluator and metadata layers:

- grammar/feature validation (`TOP`, `LIMIT`, `FETCH`, `OUTPUT`, `RETURNING`, `MERGE`, `ILIKE`, `::`,
  `[ident]`, `GO`, dollar quoting);
- semantics hooks (default NULL ordering, `LIKE`/`ILIKE` case, identifier folding/case, string concatenation
  and coercion, integer division, strict vs affinity typing);
- type-name mapping to `DataType` (including `INTEGER` 32 vs 64 and identity clauses);
- scalar/aggregate function table (name and behaviour);
- identity/rowid policy (see §5);
- catalog views and error wording;
- parameter syntax.

The parser may accept a shared superset of syntax, but every construct is validated against the active
profile and foreign-dialect constructs are rejected with a message naming the construct, the active dialect
and the dialect that owns it.

### 4.3 Conformance harness

Each dialect gets a probe suite whose expected results come from the real engine:

- SQLite: existing sweeps (`SqliteSweepTests`, `RowIdTests`, `SelectAliasTests`, probe sets described in
  PR #828: 536-case sweep, 1136/1138 SELECT, 100/100 DML, 52/52 rowid, ...).
- PostgreSQL: a differential probe against a real PostgreSQL instance, using the same normalisation model
  as the SQLite probes, covering the matrix above.
- T-SQL: a probe against SQL Server (or checked-in expected results documented from SQL Server), covering
  the matrix above.
- **Conflict-matrix tests**: the same statements run under each profile and must produce that engine's
  result or that engine's error — never another dialect's silent answer. Examples:
  - `SELECT rowid FROM t` (SQLite/Native: integer or configured error; PostgreSQL/T-SQL: column does not exist);
  - `SELECT a = 'X'` on `a='x'`, `ORDER BY` with NULLs, `LIKE` case;
  - `CREATE TABLE t(id INTEGER)` column width / overflow;
  - `SELECT TOP 2 ...` vs `LIMIT 2` vs `FETCH FIRST 2 ROWS ONLY`;
  - `INSERT ... RETURNING ...` vs `OUTPUT INSERTED.*`;
  - `SELECT _rowid FROM t` (SharpCoreDB ULID extension).

## 5. Phase 1 — native ULID identity, persisted virtual rowid, ULID SQL functions

Phase 1 is implemented in the first PR and keeps default behaviour backward compatible.

### 5.1 Single-file hidden ULID `_rowid`

- A keyless table created through the single-file DDL path (`DatabaseExtensions.ExecuteCreateTableInternal`)
  receives the same first-column hidden `_rowid` as directory storage:
  - name `_rowid` (`PersistenceConstants.InternalRowIdColumnName`), type `DataType.Ulid`, `AUTO`, `NOT NULL`,
    primary key at ordinal 0, `HasInternalRowId = true`.
- Inserts generate `Ulid.NewUlid()` when `_rowid` is omitted or explicitly `NULL` (single-row and batch,
  SQL and API paths). `SELECT *` hides `_rowid`; explicit `SELECT _rowid` returns the 26-character ULID;
  `WHERE _rowid = '...'`, UPDATE and DELETE by `_rowid` work.
- `HasInternalRowId` is persisted through the existing single-file schema (`PrimaryKey`/`AutoIncrement`
  column flags and the first-column pattern) and restored on reopen; the ULID value persists with the row.
- Metadata (`IMetadataProvider`, `PRAGMA table_info`, gRPC/REST schema) reports `RowIdColumn = "_rowid"` and
  marks the column hidden, matching directory storage.
- Existing keyless single-file tables keep their old schema (no `_rowid`) and remain readable; a migration
  helper for them is Phase 5.

### 5.2 `SqliteRowIdMode` — native ULID vs persisted virtual integer

New configuration on `DatabaseConfig`:

```csharp
public enum SqliteRowIdMode
{
    NativeUlid = 0,      // default: ULID _rowid; rowid/oid/_rowid_ only on INTEGER PRIMARY KEY
    VirtualInteger = 1   // SQLite compatibility: keyless tables get a persisted virtual integer rowid
}
```

The setting is scoped to the SQLite rowid names (`rowid`, `oid`, `_rowid_`). It does not replace `_rowid`
and is independent of future PostgreSQL/T-SQL profiles, where those names are invalid.

#### `NativeUlid` (default)

- `INTEGER PRIMARY KEY`: `rowid`/`oid`/`_rowid_` alias the key column on both storages (PR #827 behaviour).
- Keyless tables (`_rowid` ULID, no `INTEGER PRIMARY KEY`): `rowid`/`oid`/`_rowid_` are refused with the
  existing clear error naming the table; `SELECT _rowid` returns the ULID.

#### `VirtualInteger` (persisted mapping)

For a keyless table (no explicit `PRIMARY KEY`; a table with an explicit non-integer key is out of Phase 1 scope),
the schema carries two hidden columns:

1. `_rowid` — the native ULID identity, exactly as above.
2. `__scdb_vrowid` (`PersistenceConstants.VirtualRowIdColumnName`) — an internal hidden `DataType.Long`
   **persisted virtual rowid mapping** column, `AUTO`, `NOT NULL`, one distinct positive integer per row.

The integer column is the *persisted virtual mapping*: it is materialised per row and survives reopen, while
never being part of the user-facing schema. It is hidden from `SELECT *`, `IMetadataProvider`, `PRAGMA
table_info`, `GetSchema`, and INSERT column arity without a column list. The ULID remains the physical
primary key/index identity; the integer is an alternate persisted address used only for SQLite rowid names.

Semantics:

- On INSERT, `__scdb_vrowid` is assigned `max(existing __scdb_vrowid) + 1`, or `1` when the table is empty
  (SQLite rowid semantics without `AUTOINCREMENT`). Assignment is per table, across single-row, batch and
  `INSERT ... SELECT` paths.
- On UPDATE, `__scdb_vrowid` never changes, even when user columns change or a row's `_rowid` is explicitly
  changed (the ULID stays the primary key; the virtual integer remains stable like SQLite's rowid).
- On DELETE the row and its mapping disappear; other rows keep their integers.
- `SELECT rowid FROM t` (and `oid`/`_rowid_`) returns the integer; arithmetic, comparisons, `ORDER BY`,
  aggregates, `WHERE rowid = N`, `UPDATE ... WHERE rowid = N`, `DELETE ... WHERE rowid = N`, joins, aliases
  and subqueries behave like any `LONG` column. An explicit alias is preserved; an unaliased rowid name
  projects as `rowid`, and the internal column name is never leaked to the result.
- `_rowid` remains the ULID: `SELECT _rowid FROM t` returns the 26-character ULID even in `VirtualInteger`
  mode. `SELECT rowid, _rowid FROM t` therefore exposes both the virtual integer and the ULID.
- `last_insert_rowid()` reports the assigned virtual integer when a keyless table in `VirtualInteger` mode
  is inserted into (and keeps current behaviour for `INTEGER PRIMARY KEY` tables).
- Tables with `INTEGER PRIMARY KEY` are unchanged in both modes: that column is the rowid, no virtual column
  is added.
- Existing tables keep their recorded schema; enabling `VirtualInteger` affects newly created tables. A
  migration helper for pre-existing keyless tables (directory tables already have `_rowid`; single-file
  tables gain `_rowid` first) is Phase 5. Until then, `rowid` on an existing keyless table without the
  virtual column is refused with a clear error, never answered silently.
- The virtual column is added only in `VirtualInteger` mode, so `NativeUlid` pays no storage cost for it.
  `DataType.Long` is fixed-width 8 bytes in both serialization paths; a round trip across reopen preserves
  every value.

### 5.3 ULID SQL functions

Expose the timestamp already embedded in a ULID to SQL, in every dialect where scalar functions work:

| Function | Behaviour | Example |
|---|---|---|
| `ULID()` / `ULID_NEW()` / `NEWULID()` | Returns a new 26-character ULID (same generator as auto `_rowid`). | `SELECT ULID()` → `01...` |
| `ULID_EPOCH(ulid)` | Returns the 48-bit millisecond Unix epoch as an integer, or `NULL` when the argument is `NULL` or not a valid ULID. | `SELECT ULID_EPOCH(_rowid) FROM t` |
| `ULID_TIMESTAMP(ulid)` | Returns the embedded timestamp as UTC ISO-8601 text `yyyy-MM-ddTHH:mm:ss.fffZ`, or `NULL` for `NULL`/invalid input. | `SELECT ULID_TIMESTAMP(_rowid) FROM t` |

They are registered in the shared scalar-function evaluator and the AST/function fallback, so they work in
`SELECT`, `WHERE`, `ORDER BY`, `UPDATE SET`, `INSERT ... VALUES` and SELECT without `FROM`, on both storages.
Argument rules: no arguments for `ULID()`/`ULID_NEW()`/`NEWULID()`; exactly one for `ULID_EPOCH` and
`ULID_TIMESTAMP`; wrong arity follows the engine's existing function-arity error style. Parsing reuses
`Ulid.GetTimestampFromUlid`/`Ulid.ToEpoch` and allocates no RNG.

Examples:

```sql
SELECT rowid, _rowid, ULID_TIMESTAMP(_rowid) FROM logs ORDER BY ULID_EPOCH(_rowid);
SELECT * FROM logs WHERE ULID_EPOCH(_rowid) >= 1766300000000;
INSERT INTO logs (message) VALUES ('from ' || ULID_TIMESTAMP(ULID()));
```

## 6. Phased roadmap

### Phase 1 — this PR (implemented)

- This specification and the shared GitHub issue (CastleSoft notified for review/feedback).
- Single-file hidden ULID `_rowid` parity with directory storage; autogeneration; metadata visibility.
- `DatabaseConfig.SqliteRowIdMode` with `NativeUlid` (default, unchanged) and `VirtualInteger`.
- Persisted virtual integer mapping (`__scdb_vrowid` hidden LONG column) for keyless tables in
  `VirtualInteger` mode on both storages, including SELECT/WHERE/ORDER/UPDATE/DELETE/INSERT/reopen and
  `last_insert_rowid()`.
- SQL functions `ULID()`, `ULID_NEW()`, `NEWULID()`, `ULID_EPOCH(ulid)`, `ULID_TIMESTAMP(ulid)` on both
  storages and in every scalar-expression path.
- Tests (see §7), docs/CHANGELOG updates.

### Phase 2 — dialect profile foundation (implemented in this PR)

- `SqlDialectKind` (`Native`, `Sqlite`, `Postgres`, `TSql`) and `Services.DialectProfile` (`For`,
  `EnsureImplemented`, `SupportsSqliteRowIdNames`, `ImpliesSqliteIntegerAffinity`, `IsImplemented`).
- `DatabaseConfig.SqlDialect` (default `Native`); `Sqlite` implies `UseSqliteIntegerAffinity = true` (so
  declared `INTEGER` maps to 64-bit `DataType.Long` on both storages) while `Native` keeps its existing
  opt-in behaviour. `DatabaseOptions.Validate()` rejects the not-yet-implemented `Postgres` (Phase 3) and
  `TSql` (Phase 4) profiles with a clear `NotSupportedException` instead of silently executing them with
  Native semantics.
- Connection strings: `ConnectionStringBuilder.Dialect` parses/builds `Dialect=Native|Sqlite|Postgres|TSql`
  (aliases `postgresql`, `pgsql`, `sqlserver`, `mssql` accepted); `DatabasePool.GetDatabase(connectionString)`
  creates a connection with the requested dialect and keys the pool by it. `SqlDialectFactory.Create(kind)`
  maps the profile kind to the existing formatter skeleton.
- Still planned for the next PRs inside Phase 2/3: parser-level rejection of foreign dialect syntax,
  evaluator semantics hooks (NULL ordering/LIKE/identifier folding), PostgreSQL/T-SQL semantics and their
  real-engine probe suites. No PostgreSQL/T-SQL behaviour is claimed yet.

### Phase 3 — PostgreSQL profile

- **Implemented (issue #847):** `SqlDialectKind.Postgres` opens on both storages; `expr::type` casts are
  rewritten to `CAST`; `SERIAL`/`BIGSERIAL`/`SMALLSERIAL` and `GENERATED … AS IDENTITY` map to auto-increment
  integer columns; dollar-quoted strings (`$$…$$`, `$tag$…$tag$`), positional `$1` parameters, `ILIKE`,
  `DELETE … USING`, `nextval()`/`currval()`/`setval()`/`lastval()` over the persisted sequence catalog,
  `NOW()`, `gen_random_uuid()`, `to_char()` and PostgreSQL default NULL ordering/case-sensitive `LIKE`/error
  wording are implemented; SQLite `rowid`/`oid` names are refused with PostgreSQL wording. Tests:
  `PostgresProfileTests`, `PostgresPhase3Tests`, `PostgresDifferentialProbeTests`; the checked-in probe cases
  (`tests/Probes/Postgres/probes.json`) are verified against a real PostgreSQL 17 container by
  `scripts/run-postgres-probe.ps1`. Server sessions select the profile explicitly through
  `ServerConfiguration.Dialect` and the per-session option (`DialectContext`); protocol-level auto-selection for
  pgwire remains optional future work.
- Enable `Postgres` for pgwire sessions (auto-selected by protocol; explicit for embedded/connection string).
- Grammar: `::`, `ILIKE`, `RETURNING`, `ON CONFLICT`, `LIMIT`/`FETCH`, dollar-quoted strings, `$1` params,
  `GENERATED ... AS IDENTITY`/`SERIAL`, sequences, `DELETE ... USING`.
- Semantics: NULLS LAST on ASC/FIRST on DESC, case-sensitive `LIKE`, strict type rules and 32-bit
  `INTEGER`, lowercase unquoted identifier folding, PG error wording (`relation "x" does not exist`,
  `column "rowid" does not exist`).
- Functions/catalogs: `NOW()`, `to_char`, `gen_random_uuid()`, `lastval()`, `pg_catalog` +
  `information_schema` shapes used by common clients.
- Differential probe against a real PostgreSQL instance, normalised like the SQLite sweeps; checked-in
  expected results; conflict-matrix tests.

### Phase 4 — T-SQL profile

- **Implemented (issue #848):** `SqlDialectKind.TSql` opens through `DatabaseConfig.SqlDialect`, connection strings
  (`Dialect=TSql`/`sqlserver`/`mssql`), ADO.NET/EF and `ServerConfiguration.Dialect`. Grammar: `TOP`/`TOP (n)`,
  `[ident]`, `DECLARE @var`/`SET @var`, `IDENTITY(seed, step)` (real seed/step persisted per column on both
  storages and across reopen), `OUTPUT INSERTED/DELETED`
  (insert/update/delete rewritten to `RETURNING`), `MERGE`, `OFFSET … FETCH NEXT … ROWS ONLY`, `GO` batch splitting
  (sync/async, both storages), and `UPDATE/DELETE … FROM` join rewrites. Semantics: T-SQL string `+`,
  case-insensitive `LIKE`/identifiers, SQLite-compatible NULL ordering and SQL Server error wording
  (`Invalid object name 'x'.`, `Invalid column name 'rowid'.`). Functions/catalogs: `LEN`, `ISNULL`,
  `GETDATE`/`GETUTCDATE`/`SYSDATETIME`, `DATEADD`, `DATEDIFF`, `CONVERT`, `SCOPE_IDENTITY()`,
  `@@IDENTITY`/`@@ROWCOUNT`, `OBJECT_ID()`/`DB_NAME()`/`SCHEMA_NAME()`/`TYPE_NAME()`, and
  `sys.tables`/`sys.columns`/`sys.objects`/`sys.views`/`sys.indexes`/`sys.procedures`/`sys.schemas`/`sys.databases`/
  `sys.types` plus the existing `INFORMATION_SCHEMA` views. Per-session/protocol selection is implemented through
  `ClientSession.Dialect` + `Services.DialectContext` with gRPC `ConnectionProperties["dialect"]`, binary startup
  `dialect`/`options=-c dialect=TSql`, WebSocket `dialect` and REST `X-SharpCoreDB-Dialect`/`?dialect=`; T-SQL
  `@variables` are session-scoped. Tests: `TsqlProfileTests` and `TsqlPhase4CompletionTests`; checked-in probe cases
  (`tests/Probes/Tsql/probes.json`) are asserted by `TsqlDifferentialProbeTests` and re-runnable against a SQL
  Server container with `scripts/run-tsql-probe.ps1`.

### Phase 5 — migration, docs and tooling

- **Implemented (issue #849):** `db.MigrateKeylessRowIds(new RowIdMigrationOptions { AddVirtualIntegerRowId = true })`
  (extension on `IDatabase`) adds/backfills the hidden persisted virtual integer rowid on pre-existing
  keyless directory and single-file tables, and adds the hidden ULID `_rowid` to legacy single-file keyless
  tables that predate it; explicit-primary-key tables are untouched, the operation is idempotent, persists
  across reopen, refuses read-only databases, and returns a `RowIdMigrationReport` (scanned/migrated tables,
  ULID/virtual rows backfilled). Tests: `RowIdMigrationTests`.
- Migrate/backfill helper for pre-existing keyless tables (add `_rowid` ULID and, when requested, the
  persisted virtual integer mapping) on both storages; document upgrade/downgrade and canary coverage.
- Document profile selection, rowid/ULID guidance, SQLite/PostgreSQL/T-SQL migration cookbook; update
  `docs/manual/query.md`, `docs/manual/migration.md`, `docs/FEATURE_MATRIX.md`, `docs/CHANGELOG.md`.
- Expose `SqliteRowIdMode`/dialect selection through ADO.NET connection strings and server configuration.
  - **Implemented:** core `ConnectionStringBuilder` and `DatabasePool` accept `Dialect=` and
    `SqliteRowIdMode=`; the ADO.NET `SharpCoreDBConnectionStringBuilder` exposes typed `Dialect` /
    `SqliteRowIdMode` properties and the provider passes the resulting `DatabaseConfig` into pooled and
    unpooled opens (the provider pool keys non-default profiles separately); EF Core's connection uses the
    same core builder/config; `DatabaseInstanceConfiguration.Dialect` / `SqliteRowIdMode` configure each
    hosted server database and fail closed on unimplemented profiles at startup.

## 7. Acceptance tests (Phase 1)

New tests (both directory and single-file unless stated):

1. Single-file keyless table: `CREATE TABLE t(a INTEGER, b TEXT)` → hidden `_rowid` ULID, `HasInternalRowId`
   true, `SELECT *` has only `a,b`, `SELECT _rowid` is 26 chars, `INSERT` without and with a column list
   both generate ULIDs, `WHERE _rowid = '...'`, `UPDATE ... SET b='y' WHERE _rowid='...'`, `DELETE ... WHERE
   _rowid='...'`, reopen keeps the same ULID, metadata `RowIdColumn == "_rowid"`, `PRAGMA table_info` hides
   `_rowid`.
2. `NativeUlid` on both storages: existing `RowIdTests` refusal on keyless tables still passes; keyed tables
   still resolve `rowid`/`oid`/`_rowid_` to `INTEGER PRIMARY KEY`.
3. `SqliteVirtualInteger` on both storages:
   - keyless table gets `_rowid` + hidden `__scdb_vrowid`; `SELECT *` hides both; metadata/PRAGMA hide both;
   - `SELECT rowid, oid, _rowid_, _rowid` returns `(1,1,1,ULID)` etc.; `SELECT rowid FROM t ORDER BY rowid`;
   - `WHERE rowid = N`, `WHERE rowid > N`, `WHERE rowid IN (...)`, aggregates `MAX/MIN/COUNT(rowid)`,
     joins/aliases; `UPDATE ... WHERE rowid = N`; `DELETE ... WHERE rowid = N`; result column names are the
     requested rowid name (or alias);
   - INSERT without column list works (hidden columns do not count toward tuple arity); explicit columns
     work; batch/multi-row INSERT assigns consecutive integers; `INSERT ... SELECT` assigns them;
   - virtual integer is stable across UPDATE; next INSERT after deleting the highest row follows SQLite
     `max + 1`; reopen preserves every mapping; `last_insert_rowid()` equals the assigned integer;
   - tables with `INTEGER PRIMARY KEY` remain unchanged; `_rowid` still returns ULID; rowid names never
     leak the internal column name.
4. ULID functions on both storages: `SELECT ULID()`/`ULID_NEW()`/`NEWULID()` (26 chars, parseable, epoch
   near now), known ULID `01ARZ3NDEKTSV4RRFFQ69G5FAV` → `ULID_EPOCH` = `1469922850259` and
   `ULID_TIMESTAMP` = `2016-07-30T23:54:10.259Z`, usage in WHERE/ORDER BY/UPDATE/INSERT, `NULL`/invalid
   inputs return `NULL`, wrong arity raises the engine's arity error.
5. Reopen/format canaries: directory and single-file reopen preserve hidden ULID, virtual integer values
   and ULID function results; existing databases without the new hidden columns remain readable.
6. Regression: full core suite, provider suites and SQLite probes remain green.

## 8. Risks and non-goals

- **Format compatibility**: new hidden columns appear only for newly created tables; existing table metadata
  is untouched. Single-file schema persistence uses existing column flags; reopen tests and format canaries
  must pass. Downgrade cannot read a new hidden column as a user column because hidden columns are omitted
  from user DDL/metadata.
- **Performance**: default `NativeUlid` adds ULID generation only where a keyless single-file table now
  gets `_rowid` (previously none); `VirtualInteger` adds one `LONG` per row and a `max + 1` lookup, cached
  where practical; no impact on `INTEGER PRIMARY KEY` tables or `NativeUlid` directory tables beyond current
  ULID generation.
- **Semantics limit**: SQLite `rowid` semantics without `AUTOINCREMENT` are implemented; `AUTOINCREMENT`
  never-reuse is out of scope for Phase 1 (documented in §5.2).
- **Not in Phase 1**: PostgreSQL/T-SQL dialect behavior, flexible typing, migration helper for existing
  keyless tables, and `ctid`/`OUTPUT`/`MERGE` semantics.
- **Sharing**: the issue is visible to repository collaborators; `@CastleSoft` is a collaborator and is
  mentioned in the issue and PR for review. Mention notifications depend on his GitHub notification settings;
  the issue itself is the durable shared record.







