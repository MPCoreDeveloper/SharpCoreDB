# 9. Server Mode

> The `SharpCoreDB.Server` family turns the embedded engine into a production network database.
> Deep dives: [`docs/server/README.md`](../server/README.md) ·
> [`docs/server/QUICKSTART.md`](../server/QUICKSTART.md) ·
> [`docs/server/REST_API.md`](../server/REST_API.md) ·
> [`docs/server/SECURITY.md`](../server/SECURITY.md)

---

## 9.1 Protocols

| Protocol | Transport | Status |
|----------|-----------|--------|
| **gRPC** | HTTP/2 + HTTP/3, TLS 1.2+ | Primary |
| REST | HTTPS | Supported |
| Binary TCP | custom framed protocol (`docs/server/BINARY_PROTOCOL_SPEC.md`) | Supported |
| WebSocket | streaming | Supported |

## 9.2 Hosting

- Docker container, Windows Service, Linux systemd, macOS launchd
- Multi-database hosting with system databases: `master`, `msdb`, `tempdb`
- Connection pooling (1,000+ concurrent connections), graceful shutdown

See [`docs/server/INSTALLATION.md`](../server/INSTALLATION.md).

## 9.3 Security

- TLS 1.2+ enforced — no plain-HTTP endpoints
- JWT authentication, optional mTLS
- RBAC roles: Admin / Writer / Reader
- **Row-Level Security** — `RowLevelPolicyEngine`, `Enforced`/`Audit` modes, per-tenant
  discriminator-column filtering
- Rate limiting (fixed-window, per-IP, configurable)
- System-database security: [`docs/server/SYSTEM_DATABASES_SECURITY.md`](../server/SYSTEM_DATABASES_SECURITY.md)

## 9.4 Multitenancy

- Per-tenant databases and shared-schema tenancy with RLS
- Tenant-scoped backup/restore and operations runbook
- Reference: `../server/README.md`, `../server/SECURITY.md`.

## 9.5 Observability

- Prometheus-compatible metrics endpoint, health checks
- OpenTelemetry-ready projection metrics
- Structured logs; setup guide:

## 9.6 Client access

- `.NET` gRPC clients (`docs/server/CLIENT_GUIDE.md`)
- ODBC/JDBC strategy for BI tools:
  [`docs/server/ODBC_JDBC_STRATEGY.md`](../server/ODBC_JDBC_STRATEGY.md)
- Admin tooling: [`docs/server/ADMIN_TOOLING_GUIDE.md`](../server/ADMIN_TOOLING_GUIDE.md)
- Which RPC actually answers (and where an optional package is callable): [`docs/server/GRPC_CAPABILITY_MATRIX.md`](../server/GRPC_CAPABILITY_MATRIX.md)

## 9.7 Schema discovery over gRPC (`GetSchema`)

`rpc GetSchema(SchemaRequest) returns (SchemaResponse)` answers the same metadata contract the embedded
`IMetadataProvider` exposes, so a network client can find the primary key, the unique constraints and a stable
row locator before it stages an edit. The REST endpoint `/api/v1/schema` is built from the same reader
(`SharpCoreDB.Server.Core.Catalog.SchemaCatalog`), so the two protocols cannot describe one database differently.

| Request field | Meaning |
|---|---|
| `session_id` | required; the session created by `Connect` |
| `database_name` | optional; must match the session's database (a session is bound to one database, and a mismatch is refused with `PERMISSION_DENIED` rather than served) |
| `table_name` | optional; empty returns every table, an unknown name returns no tables |
| `include_indexes` | fill `SchemaResponse.indexes` |
| `include_constraints` | fill `TableSchema.constraints` |
| `include_create_table_script` | fill `TableSchema.create_table_script` with a round-trip `CREATE TABLE` (issue #574) |
| `include_procedures` | fill `SchemaResponse.procedures[]` with the database's stored procedures (issue #658) |
| `include_sequences` | fill `SchemaResponse.sequences[]` with the database's sequences (issue #874) |

| Response field | Meaning |
|---|---|
| `TableSchema.name` | table name |
| `TableSchema.type` | `TABLE`, or `VIEW` for a view (issue #570) |
| `TableSchema.schema_name` | the table's schema: the prefix of `name` (`sales` for `sales.orders`), or `public` for an unqualified name (issue #874) |
| `TableSchema.row_id_column` | the documented stable row locator (`_rowid`) for a table without a declared key, else empty |
| `TableSchema.columns[]` | `name`, `type`, `nullable`, and `ordinal` — the zero-based column position (also its position in the list) |
| `TableSchema.constraints[]` | `PRIMARY_KEY`, `UNIQUE`, `FOREIGN_KEY`, `CHECK`, `NOT_NULL` with `columns`, `expression` (check or foreign key), and — for a foreign key — `referenced_table`, `referenced_columns`, `referenced_constraint`, `on_update` and `on_delete` |
| `TableSchema.create_table_script` | a `CREATE TABLE` that recreates the table from metadata; empty unless `include_create_table_script` is set |
| `SchemaResponse.indexes[]` | `name`, `table_name`, `columns`, `is_unique`, `type` (`BTREE`, `HASH`, `VECTOR_HNSW`, `FLAT`, `DISKANN`, `FULLTEXT`) |
| `SchemaResponse.schemas[]` | every schema: `public`, `information_schema`, `pg_catalog`, then the created ones and those a table name implies, by name; always filled (issue #874) |
| `SchemaResponse.procedures[]` | `name`, `body` and `parameters[]` (`name` with its `@`, `type_name`, `mode` = `IN`/`OUT`/`INOUT`); filled only when `include_procedures` is set (issue #658) |
| `SchemaResponse.sequences[]` | `schema` (`public` when unqualified), `name` (the flat name `NEXT VALUE FOR` accepts, `sales.seq` for a qualified one), `start_with`, `increment_by`, `current_value` (absent before the first `NEXT VALUE FOR`; proto3 `optional`, so `HasCurrentValue` tells) and `create_script`; filled only when `include_sequences` is set (issue #874) |

### Views (issue #570)

A view is a catalog object like a table: it is listed with `TableSchema.type` = `VIEW`, its `columns` are derived
from the view's defining projection (`*` and `alias.*` expand to the base table, a plain column keeps its base type,
an aliased or computed column is named by its alias, an unaliased expression by its own text) and `constraints` is
empty. The query is **never executed** to describe the view. `create_table_script` stays empty for a view — it has no
`CREATE TABLE`; read `information_schema.views.view_definition` for its `SELECT`. The same answer is available from
REST `/api/v1/schema`, the ADO.NET `Tables`/`Columns` collections and `information_schema.columns`, because all of
them read the same contract. A view is **persisted** with the database's catalogue on both storage layouts (the
`catalog` key in the directory metadata document, the `sys:catalog` block in a `.scdb` file) and re-seeded when the
parser is created, so a client's per-call metadata handle reports it after a reopen.

### Procedures (issue #658)

A stored procedure is a catalog object too, and it was the last one no consumer could see: the definition was
persisted since 2.3.9, `information_schema.routines` answered empty by design and the proto had no procedure message.
`GetSchema(include_procedures: true)` now fills `SchemaResponse.procedures[]` from the engine's own registry — the
same records `IMetadataProvider.GetProcedures()` returns — with the name, the SQL body between `BEGIN` and `END`,
and the declared parameters in declaration order. The flag is opt-in for the same reason as
`include_create_table_script`: a client that only wants tables should not pay for the bodies. REST
`GET /api/v1/schema?includeProcedures=true` answers the same list, and SQL readers get the same facts from
`information_schema.routines` (`routine_name`, `routine_type` = `PROCEDURE`, `routine_definition`) and
`information_schema.parameters` (`ordinal_position`, `parameter_mode`, `parameter_name`, `data_type`). A database
without procedures answers an empty list and the same column shape.

Each constraint carries the name its DDL declared (`CONSTRAINT uq_amount UNIQUE (amount)`, for a PRIMARY KEY,
UNIQUE, FOREIGN KEY or table CHECK — issue #874), and an unnamed constraint a deterministic name: `PRIMARY_KEY:<table>`,
`UNIQUE:<table>:<c1,c2>`, `NOT_NULL:<table>:<col>`, `CHECK:<table>:<n>` and
`FOREIGN_KEY:<table>:<col>:<referenced table>`; a foreign key's `referenced_constraint` uses the name the referenced
key is reported under. A table without a declared key reports no `PRIMARY_KEY`
constraint and carries its locator in `row_id_column` — the hidden `_rowid` column, which `columns` does not list
(as SQLite omits `rowid`) but `SELECT _rowid` returns. A vector index reports its own engine (`FLAT`, `HNSW` or
`DISKANN`) because the protocol has those values since the schema RPC was implemented.

`NOT_NULL` is emitted for every non-nullable column as well as through `ColumnMetadata.nullable`, so a client that
only reads the constraint list still sees it. The same five constraint views are answered by SQL —
`information_schema.table_constraints`, `key_column_usage`, `referential_constraints`, `constraint_column_usage`
and `check_constraints` — and the PostgreSQL-wire catalog answers them by executing those views, so no protocol can
describe one table differently. Errors: an invalid session is `UNAUTHENTICATED`, a database mismatch is
`PERMISSION_DENIED`, and a transport-level failure is `INTERNAL` with the engine's message.

### Sequences (issue #874)

Sequences were persisted with the catalogue (issue #789) but no client could list them, so an export lost every
`CREATE SEQUENCE` and its position. `GetSchema(include_sequences: true)` fills `SchemaResponse.sequences[]` from the
records `IMetadataProvider.GetSequences()` returns, on both storage layouts and after a reopen; `create_script`
recreates the declared definition (`CREATE SEQUENCE name START WITH n INCREMENT BY n`). SQL readers get the same rows
from `information_schema.sequences`. The .NET client asks for them with `GetSchemaAsync(includeSequences: true)`.

### The round-trip script (issue #574)

`include_create_table_script` fills `TableSchema.create_table_script` with a `CREATE TABLE` produced by
`DataStructures/TableDdlGenerator` from the *same* metadata this RPC reports: single-column key inline
(`AUTOINCREMENT` included), composite key as a table constraint, a single-column CHECK inline and a table CHECK as
a constraint, uniques, `DEFAULT` as a literal or an expression, `NOT NULL`, and
`FOREIGN KEY (col) REFERENCES t(c) ON DELETE … ON UPDATE …`. A declared constraint name is written back as
`CONSTRAINT name …` (a named single-column key is then written as a table constraint, since the inline form has no
place for the name), and the table constraints are comma-separated with none after the last (issue #874). Identifiers are quoted only when the reader would
otherwise misread them and the injected `_rowid` is never scripted, so the statement can be executed against a
fresh database and the result describes the same table — which is what a schema compare needs. The flag is opt-in
because the script is built per table. `TableDdlGeneratorTests` executes every generated script on both storage
layouts and compares the metadata field by field.

### Computed and identity columns (issue #874)

`ColumnMetadata` fields 12–18 carry what the embedded `ColumnInfo` reports for computed and identity columns:
`is_generated`, `generation_expression` (as declared, e.g. `qty * price`) and `generated_storage` (`STORED`, `VIRTUAL`,
or empty when the declaration names none) for `GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]` and SQLite's `AS (expr)`;
`is_identity`, `identity_generation` (`ALWAYS` or `BY DEFAULT`), `identity_start` and `identity_increment` for
`GENERATED {ALWAYS|BY DEFAULT} AS IDENTITY [(START WITH n INCREMENT BY m)]` and T-SQL `IDENTITY(seed, step)` (reported
as `BY DEFAULT`). Proto3 defaults stand for "not set": empty strings and `0`. An identity column is also
`is_auto_increment`; a plain `AUTOINCREMENT` key is `is_auto_increment` without `is_identity`. `create_table_script`
writes both clauses exactly as declared — `total DECIMAL GENERATED ALWAYS AS (qty * price) STORED` and
`id INTEGER NOT NULL PRIMARY KEY GENERATED ALWAYS AS IDENTITY (START WITH 100 INCREMENT BY 5)` — and keeps
`AUTOINCREMENT` for a plain key. REST `/api/v1/schema` columns carry the same fields (`isGenerated`,
`generationExpression`, `generatedStorage`, `isIdentity`, `identityGeneration`, `identityStart`, `identityIncrement`).


## 9.8 Transactions

`rpc BeginTransaction` opens a session transaction; `CommitTransaction` persists it and `RollbackTransaction`
discards it. The concurrency model depends on the hosted database's `ConcurrencyMode`:

- **`SingleWriter` (default)** — begin is logical, so two sessions can begin at the same time. The first write takes
  the per-database `DatabaseTransactionGate` and opens the single storage transaction; other statements wait for it
  (bounded, 10 s) and then fail with `TransactionBusy` / SQLSTATE `55P03`. This is the #564 slice-1 model.
- **`MultiWriter`** (directory layout only) — tables live on the MVCC store; each session's transaction is its own
  `IMvccTransaction` with snapshot reads and per-row first-committer-wins conflicts (`40001`, gRPC `Aborted`). Sessions
  run concurrently without taking the single-writer gate.

A transaction never outlives its session. `SessionManager.RemoveSessionAsync` rolls an active transaction back
before dropping the session, so **every** removal path behaves the same: the explicit `Disconnect` RPC, the
30-minute expiry sweep (`SessionReaperService`), tenant quota cleanup and the REST session endpoints. A client
that disappears without `Disconnect` (crash, killed process, dropped network) therefore cannot leave the
database in batch mode and block the next client's `BeginTransaction` with *"Batch update already active."*
(#563). The recovery bound for a vanished client is the 30-minute session timeout.

For the full transaction API, gate behaviour, PostgreSQL-wire mapping and placement guidance see
[`docs/cqrs/EXTERNAL_API_TRANSACTIONS.md`](../cqrs/EXTERNAL_API_TRANSACTIONS.md) §4 and
[`PER_SESSION_TRANSACTION_ISOLATION.md`](../server/PER_SESSION_TRANSACTION_ISOLATION.md).

