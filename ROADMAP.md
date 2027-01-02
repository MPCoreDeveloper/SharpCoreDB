# SharpCoreDB Roadmap

<div align="center">

**Last updated: 2.3.24 · 2027-01-02 · Maintained by [@MPCoreDeveloper](https://github.com/MPCoreDeveloper)**

</div>

> This roadmap reflects what is **actually in the codebase today** and what is planned next.
> Features are derived from real source files, not marketing copy.
> Community votes on [GitHub Issues](https://github.com/MPCoreDeveloper/SharpCoreDB/issues) directly influence priority order.

---

## Legend

| Symbol | Meaning |
|--------|---------|
| ✅ | Shipped and production-ready |
| 🔶 | Partially implemented — foundation exists, full feature in progress |
| 🗓️ | Planned near-term (target: v2.4 / v2.5) |
| 🔭 | Long-term research / high-complexity item |
| 💬 | Needs community input before scoping |

---

## Server Mode: Scope and Direction

**Server mode targets (A):** `SharpCoreDB.Server` hosts one or more databases for .NET applications that have
outgrown a single process — a few services, overlapping write transactions and optional multi-writer databases — with
the security and operations story around them (TLS, RBAC, tenants, backups, metrics). The shape is a deliberately
**optional RDBMS**, Firebird-style: the same engine, the same database file and the same SQL, embedded in your process
or served over the network — with SQL Server's operating furniture (`master`, `model`, `msdb`, `tempdb`, logins,
roles, grants, backups). `Server:Databases` is a list: each hosted database is its own `DatabaseInstance` with its own
engine and its own concurrency mode, next to the system databases and the per-tenant databases a tenant gets
provisioned with.

**What that means for concurrency:**

- Writes serialize **per database** in the default `SingleWriter` mode: two databases on one server write in parallel.
  Within one `SingleWriter` database there is one open storage transaction: `BeginTransaction` is logical (two sessions
  can begin concurrently), the first write takes `DatabaseTransactionGate`, and every other statement waits for it to
  commit or roll back (bounded 10 s, then `TransactionBusy` / SQLSTATE `55P03`). See
  [`docs/cqrs/EXTERNAL_API_TRANSACTIONS.md`](docs/cqrs/EXTERNAL_API_TRANSACTIONS.md) §4.4.
- `ConcurrencyMode.MultiWriter` (directory layout only) puts tables on the MVCC store: each session's transaction is
  its own `IMvccTransaction`, reads use a pinned snapshot, and overlapping writers are resolved with per-row
  first-committer-wins conflicts (`MvccWriteConflictException`, gRPC `Aborted`, SQLSTATE `40001`). Multiple databases
  on one server can each choose their own mode.
- For workloads needing PostgreSQL's wider ecosystem (extensions, tooling, replication products), PostgreSQL remains
  the right choice; for embedded-to-network .NET deployments with optional multi-writer databases, SharpCoreDB server
  supports both modes.

**Follow-ups from discussion [#907](https://github.com/MPCoreDeveloper/SharpCoreDB/discussions/907)** — all
delivered in 2.3.18: `NoticeResponse` for dropped row-locking clauses (#912), the published kill -9 / restart
durability suite under concurrent writes (#913), advisory locks including shared variants and `pg_advisory_unlock_all`
(#914, #920), `LISTEN`/`NOTIFY` with transactional delivery (#915), and SQL RLS policies via `CREATE POLICY` (#916).

---

## ✅ Already Shipped (≤ v1.9.6)


### Core Engine
- ✅ **AES-256-GCM single-file encrypted database** — full at-rest encryption: block data AND
  the block registry, free-space map and WAL are ciphertext (no metadata leakage); envelope
  key model (password → PBKDF2 → wrapped DEK) with password/key rotation APIs
  (`ChangeEncryptionPasswordAsync` / `RotateEncryptionKeyAsync`)
- ✅ **ACID transactions + WAL** (`RecoveryManager`, crash recovery tests passing)
- ✅ **B-tree and hash indexing**
- ✅ **Full-text search**
- ✅ **SIMD acceleration** — `Vector256.LoadUnsafe` in columnar aggregate hot paths
- ✅ **Memory pooling + JIT-oriented performance optimizations**
- ✅ **100+ aggregate functions** (COUNT, SUM, AVG, STDDEV, PERCENTILE, CORRELATION, …)
- ✅ **Window functions** (ROW_NUMBER, RANK, DENSE_RANK, LAG, LEAD)
- ✅ **Query plan cache** (`QueryPlanCache`, `ExecutionPlan`, `QueryOptimizer`)

### Network Server
- ✅ **gRPC over HTTPS** (HTTP/2 + HTTP/3) — primary protocol
- ✅ **Binary TCP handler, REST API, WebSocket streaming** — secondary protocols
- ✅ **Multi-database hosting + system databases** (`master`, `model`, `msdb`, `tempdb`) — one `DatabaseInstance` and one transaction gate per hosted database
- ✅ **PostgreSQL wire endpoint** — PostgreSQL-shaped catalog (`pg_class`, `pg_attribute`, `pg_index`, `pg_sequences`, `pg_get_functiondef`) and PostgreSQL dialect profile; `FOR UPDATE` / `SKIP LOCKED` are handled as a write (2.3.16–2.3.18)
- ✅ **TLS 1.2+ enforced** — no plain HTTP endpoints
- ✅ **JWT authentication + optional mTLS**
- ✅ **RBAC** (Admin / Writer / Reader roles)
- ✅ **Rate limiting** (fixed-window, per-IP, configurable)
- ✅ **Connection pooling** (1,000+ concurrent connections)
- ✅ **Health checks + Prometheus-compatible metrics endpoint**
- ✅ **Graceful shutdown + production deployment** (Docker, Windows Service, Linux systemd, macOS launchd)

### Security
- ✅ **Row-Level Security (RLS)** — `RowLevelPolicyEngine` with `Enforced`/`Audit` modes and per-tenant discriminator-column filtering (`src/SharpCoreDB.Server.Core/Security/`)

### Analytics & Search
- ✅ **Vector search** — HNSW indexing with SIMD acceleration, 10M+ vector workloads validated
- ✅ **Graph traversal** — BFS, DFS, bidirectional, A* pathfinding
- ✅ **GraphRAG** — community detection (Louvain, LPA), centrality metrics (degree, betweenness, eigenvector), subgraph analysis

### Optional Packages
- ✅ **`SharpCoreDB.EventSourcing`** — append-only per-stream storage, global ordered feed, in-memory + persistent stores, snapshot policy
- ✅ **`SharpCoreDB.Projections`** — checkpoint persistence, OpenTelemetry-ready projection metrics
- ✅ **`SharpCoreDB.CQRS`** — command/handler abstractions, aggregate root, outbox with dead-letter workflow
- ✅ **`SharpCoreDB.EntityFrameworkCore`** — full Guid-keyed entity CRUD, relationship materialization, 22/22 integration tests passing
- ✅ **`SharpCoreDB.Distributed`** — multi-master replication with vector clocks, distributed transactions (2PC)
- ✅ **`SharpCoreDB.Provider.Sync`** — Dotmim.Sync provider for bidirectional cloud/edge data sync
- ✅ **Time-series cold tiering** — `BucketTier.Hot/Cold`, archival manager, retention policies (`src/SharpCoreDB/TimeSeries/`)

### Tooling
> **Note:** the graphical UI (formerly `SharpCoreDB.Viewer` / `SharpCoreDB.WebViewer`) has moved to
> the standalone repo **[MPCoreDeveloper/SCDMS](https://github.com/MPCoreDeveloper/SCDMS)**.
- ✅ **SCDMS** — the management UI (table browser, query runner, live connection status) lives in its own repository, [MPCoreDeveloper/SCDMS](https://github.com/MPCoreDeveloper/SCDMS); the server no longer ships a web admin
- ✅ **.NET client SDK** (`SharpCoreDB.Client`, ADO.NET-style)
- ✅ **JavaScript/TypeScript SDK** (npm)
- ✅ **Python client** (`PySharpDB`)

---

## ✅ Shipped in v2.0 (performance-first release)

> v2.0 closes the v1.x benchmark gap (was **16–52x slower than SQLite** on point reads/updates/deletes).
> Measured results: **point reads beat SQLite**, every CRUD op beats LiteDB, SIMD analytics ~682x vs SQLite.

- ✅ **Zero-allocation reads** — first-class `ExecuteQueryStruct(sql, params)` + cached `VariableLengthSchema`; Direct API (`FindByPrimaryKey`/`FindByIndex`) point reads
- ✅ **Zero-reparse SELECT fast path** — `SimpleSelectPlan` resolves `SELECT … WHERE key = @p` from the plan cache without re-lexing
- ✅ **SIMD numeric WHERE filters** — `Vector<T>` batch predicates for Integer/Long columns
- ✅ **Compiled regexes** on all hot paths; regex-free `NormalizeSql` with allocation short-circuit
- ✅ **Keyed index maintenance** — `HashIndex.Add/Remove` without full row copies; no `new Dictionary(row)` in `UpdateMultiple`
- ✅ **Cross-page record relocation on UPDATE (WP10)** — the engine returns the actual post-write `(page, slot)` reference so the PK index and dirty-tracking re-point to the real record after a growing update moves it
- ✅ **In-place fixed-size UPDATE patches (WP11)** — single-row UPDATE and PK-lookup batch paths overwrite only the changed fields at cached fixed column offsets instead of a deserialize → re-serialize round trip (safe fallback to full serialization for growing variable-length fields)
- ✅ **Unified DELETE core (WP12)** — shared `DeleteRecordsCore` + key-only hash index cleanup; `DeleteByPrimaryKey` skips row reads when no hash indexes are loaded
- ✅ **Exact-size row serialization (WP13)** — one allocation per insert/update instead of `ArrayPool.Rent` + `Span.ToArray()` (double allocation + extra copy); per-update index maintenance snapshots only the PK + indexed keys instead of a full row dictionary copy
- ✅ **Schema-aware delta codec (WP13)** — `DeltaCodec.EncodeDelta/ApplyDelta` operate on the real field layout (no more fixed 8-byte blocks); `EnableDeltaUpdates` wiring records per-update delta byte savings (`TotalDeltaUpdates` / `DeltaBytesSaved`) for monitoring
- ✅ **`LookupPositionsUnsafe`** — no-copy position lookup with explicit write-lock contract
- ✅ **Cached DI** — `IGraphRagProvider` resolved once, not per call
- ✅ **Removed hot-path debug I/O** — no more stray `D:\*.log` writes per SELECT/execute/transaction/INSERT
- ✅ **Provider fast paths** — `OPTIONALLY` keyword check, span-based single-file/sqlite_master detection
- ✅ **Native AOT readiness** — AOT-safe `TypeConverter`, `Option<T>` reader, source-gen DTOs/JSON; `tools/SharpCoreDB.AotSmoke` publishes + runs (exit 0)
- ✅ **2,412 tests / 0 failures** across all 15 test projects
- ✅ **Fixed regression** — positional `?` placeholders now fall back to the legacy binder (were treated as literals)
- ✅ **Envelope encryption + full at-rest metadata encryption** — password-based per-file DEK (PBKDF2-HMAC-SHA256), encrypted block registry / FSM / WAL; `ChangeEncryptionPasswordAsync` / `RotateEncryptionKeyAsync` rotation APIs (#341 follow-on)
- ✅ **Block-level Brotli/GZip compression** — single-file (`.scdb`) storage, per-block, before-encryption / after-decryption (#344)
- ✅ **Configurable metadata region sizes** — `FsmSizePages` / `BlockRegistrySizePages` / `TableDirectorySizePages` + byte-based file extension (~10 MB regardless of PageSize) (#345)
- ✅ **Unicode & large-blob regression coverage** — CJK/emoji/RTL/combining characters, 16 MB blob block chaining (#346)

> 📊 Full details + honest guidance: [`docs/manual/performance.md`](docs/manual/performance.md) · plan: [`docs/performance/V2_PERFORMANCE_PLAN.md`](docs/performance/V2_PERFORMANCE_PLAN.md)

---

## ✅ Shipped in v2.1 – v2.3 (October – December 2026)

> The net11.0 / C# 15 line on `master`, promoted 2026-10-10. Every item below is released on NuGet.org;
> the notes for each version live in [`docs/CHANGELOG.md`](docs/CHANGELOG.md).

### v2.1 — the net11.0 / C# 15 line and the fixed-width write path

- ✅ **.NET 11 GA / C# 15 line** — `11.0.100` pinned in `global.json`, Runtime Async defined once for
  every project (0 B/call on an awaited, synchronously-completing `Task<T>`), the opt-in `SharpCoreDB.Unions`
  surface, and the parked net10.0 line moved to `release/v2.0` (`ci-net10.yml`).
- ✅ **Fixed-width record layout** — default for tables with an explicit `PRIMARY KEY`; in-place fixed-size
  patches (WP11), cross-page relocation (WP10), exact-size serialization (WP13) and the schema-aware delta
  codec. Stays **opt-in** for PK-less tables, where it measured a −24 % regression.
- ✅ **Quoted-identifier DDL**, the statement-path literal scanner, and the linq2DB adapter fix (issue #497).

### v2.2 — dependencies, EF Core 11 and SQLite expression parity

- ✅ **.NET 11 dependency majors** (EF Core / ASP.NET Core / Extensions 11.0.0, Aspire.Hosting 17.0.0,
  MailKit/MimeKit 5.0.0, Serilog 11.0.0) and **EF Core 11 compatibility** (2.2.0).
- ✅ **SQLite expression parity for `INSERT`/`UPDATE`** (option 2 of issue #525) with a 511-case
  differential matrix.
- ✅ **Quality patch 2.2.1** — four new suites over surfaces that had none and the six defects they found,
  all fixed red→green.

### v2.3 — schema discovery, column defaults, client metadata (issues #546)

- ✅ **Key identity on the metadata contract** — `ColumnInfo.IsPrimaryKey`/`IsUnique`/`IsAutoIncrement`/
  `DefaultValue`/`DefaultExpression`, `TableInfo.PrimaryKeyColumns`/`UniqueConstraints`/`RowIdColumn`,
  `ITable.PrimaryKeyOrdinals`, one `MetadataProjection` for both storage layouts.
- ✅ **`PRAGMA table_info(name)`** on directory *and* single-file storage (SQLite's row shape), so
  FluentMigrator's `ColumnExists`/`DefaultValueExists` work.
- ✅ **`information_schema` constraint views** — `table_constraints`, `key_column_usage`,
  `referential_constraints`, `constraint_column_usage`, `check_constraints` — populated, with deterministic
  names; the PostgreSQL-wire catalog executes them, and `pg_constraint`/`pg_index`/`pg_indexes` are no
  longer empty.
- ✅ **gRPC `GetSchema`** implemented (it was declared and answered `UNIMPLEMENTED`) and **REST
  `/api/v1/schema`** rebuilt on the same reader — keys, constraints, indexes, `ordinal`, `row_id_column`.
- ✅ **`CREATE TABLE … DEFAULT`** parsed, enforced and persisted on both layouts, with one coercion for the
  column's type; **column-level `REFERENCES`**; **bare `OFFSET` rejected**; **case-insensitive clause
  lookup**; **single-file `ALTER TABLE`** (ADD/DROP/RENAME COLUMN, `RENAME TO`) persisted.
- ✅ **Patch 2.3.1** — five defects found by re-running #546's own cases against the *published* 2.3.0:
  a committed transaction destroyed the primary-key index, a folded constant default crashed the insert, a
  default read from metadata JSON failed to convert, directory `ALTER TABLE` left rows unreadable, and a
  rolled-back insert reappeared after a reopen.
- ✅ **2.3.2 (2026-12-04)** — the container release path (#550): default `docker run` startup fixed (duplicate
  `master`), gRPC `Connect` made public, the minted JWT returned in `ConnectResponse`, grant check aligned;
  the image is produced by the release.
- ✅ **2.3.3 (2026-12-04)** — server-mode correctness (#553–#560): real gRPC transactions, `sqlite_master`,
  zero-row projections, real column types + bounded execution, real `rowsAffected`, client `GetSchema`,
  monitoring RPCs and the `ServerProbe` release gate.
- ✅ **2.3.4 (2026-12-05)** — toolchain, tests, CI: C# 15 GA, server-core unit tests + Stryker coverage, the
  server integration suite wired into CI, and a Windows-only test flake fixed.
- ✅ **2.3.6 (2026-12-05)** — the **#566** fix: the .NET client ends its server session on close (best-effort
  `Disconnect`), so a graceful close releases the storage transaction immediately; the engine assembly now
  reports its declared version (`GenerateAssemblyInfo` was off); and a nightly probe watches
  `sharpcoredb-server:latest`.

- ✅ **2.3.5 (2026-12-05)** — the **#563** fix: an abandoned session no longer leaves the storage transaction
  open — every session-removal path rolls it back, and a reaper now runs the expiry sweep that nothing
  scheduled before.

### v2.3.24 - durability fixes, change notifications and automatic maintenance (2027-01-02)

- **Crash durability (p1)** Single-file `FullSync` statements are durable flush points (#1287) and directory whole-file metadata writes use an atomic temporary-file replace, so a kill can no longer leave `meta.dat` empty (#1289); single-file flush serializes with statements; both fixes were confirmed by the reporter across kill matrices.
- **Change notifications and streaming** Opt-in server change notifications with gRPC/WebSocket/PostgreSQL-wire subscriptions, resume tokens and `scdb_changes_<table>` NOTIFY channels (#1230–#1243), TLS-only cross-node fan-out (#1244–#1249) and the EventSourcing/CQRS/Projections change-feed bridge (#1250–#1254).
- **Storage, maintenance and search** Opt-in DELETE slot reuse with PageBased metrics (#1260–#1264), optional automatic maintenance with guarded VACUUM and adaptive index plans (#1267–#1272), faster catalog reads for wide schemas, and SIMD VNNI/SVE2 quantized kernels (#1255).
- **SQL details** Chaos/differential SQLite fixes (#1274–#1280, #1285–#1286) and the JS client `glob` security bump.

Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) - `[2.3.24]`.

### v2.3.23 - issue sweep and documentation audit (2027-01-01)

- **Issues #1181–#1184, #1186–#1222** Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC prepare/commit and shard validation, backup snapshot re-keying/counts and atomic temporary-target copies, Serilog sink ownership, Functional SQL predicates, analytics floating-point/overflow handling, tokenizer fixes, `Error` equality, password-hasher empty-hash handling, single-file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, `NetworkServer` gRPC-port startup guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator.
- **Documentation** Active docs, package READMEs and examples audited so resolved behaviour no longer appears as a current shortcoming; historical records stay dated.

Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) - `[2.3.23]`.

### v2.3.22 - PostgreSQL-wire security, SQL/JSON, EF Core 11 and parity (2026-12-29)

- **Security** PostgreSQL-wire TLS and password authentication (GHSA-7fhm-ff59-2gx2), SCRAM-SHA-256, role/database-grant enforcement and RLS-safe catalog routing (GHSA-xxm7-gph5-rvqp); binary-protocol security defaults; single-file wire rollback.
- **SQL/JSON and parity** JSON constructors, accessors and aggregates, JSON path indexes, table-valued `json_each`/`json_tree`, ANSI SQL:2023 and T-SQL JSON spellings; T-SQL query/index/function/catalog parity; one `WHERE` evaluator across both layouts and DDL-in-transaction/rollback fixes.
- **EF Core 11** JSON columns and SQL/JSON translations, vector mapping/search, temporal and complex-type mappings, ordered string aggregation and the migrations generator.
- **Search and indexes** DiskANN configuration, persistence and optional sq8 traversal; vector-index maintenance and filtered graph queries; covering and filtered B-tree indexes; index-usage statistics.
- **Durability** single-file ROLLBACK leaves the next open readable and transaction boundaries wait for in-flight registry snapshots (#970, #969, #1004).

Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) - `[2.3.22]`.

### v2.3.21 - crash-atomic transactions on both layouts, SQL Server's covering-index DDL, grouped ORDER BY NULLS/COLLATE (2026-12-26)

- **#930** A process kill during a transaction no longer destroys or half-applies data. Single-file: a page-level undo log (`<db>.scdb.txn.bak`) logs only the pages a transaction changes — a header with the file's old length, one CRC per entry, one write and one flush per captured range — and the restore replays the entries and truncates back; the log file is opened once per handle and reused. Directory: `batch.commit` is the single commit point (appends, in-place overwrites and tombstone markers with an end marker: present = replay, absent = roll back). A 2.3.20 whole-file image is verified block by block before it replaces a database. Pinned by `TransactionCrashAtomicityTests` and `RandomKillLoopTests` (four random kills per layout in the default CI filter); 2.3.20 was unlisted on NuGet.
- **#931** SQL Server's covering-index spelling: `CREATE [UNIQUE] [NON]CLUSTERED INDEX ... ON t (c) [USING BTREE|HASH] INCLUDE (c, ...)`. `NONCLUSTERED` is accepted, `CLUSTERED` is refused with its own message, the `INCLUDE` list is validated (visible column, not a key column, no duplicates) and stored with the definition (`PersistedIndexDto.IncludedColumns`) on all three layouts and through a logical copy; `information_schema.indexes` gains `included_columns`; a `USING` written after `INCLUDE` is honoured. Pinned by `CreateIndexIncludeClauseTests`.
- **Grouped ORDER BY** reads `NULLS FIRST|LAST` and `COLLATE` (found by the seeded SQLite oracle).

Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) - `[2.3.21]`.

### v2.3.20 - multi-writer transactions for every embedded entry point, the layout guard and conversion, crash-atomic transactions (2026-12-25)

- **#927/#929** MultiWriter transactions on the MVCC store for ADO.NET `BeginTransaction()`, SQL `BEGIN`, the engine API and EF Core (`UseSharpCoreDB` carries `ConcurrencyMode`); per-connection handles, isolation between connections, closing a connection rolls its transaction back.
- **#926** A directory holding single-writer table data is refused as MultiWriter (before the marker or the metadata is touched), and `DatabaseFactory.ConvertToMultiWriter` converts an existing database in place.
- **#928** An uncommitted transaction is undone after a process kill on both layouts (directory `batch.undo` journal tombstoned before `Load`; single-file `<db>.scdb.txn.bak` image restored on open), with a real process-kill test in the default CI filter.
- **#921 follow-up** The single-file flush tail persists a registry that turned dirty again.

Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) - `[2.3.20]`.

### v2.3.19 — multi-writer through the ADO.NET provider, the layout marker, the single-file flush race (2026-12-25)

**A patch on the concurrent-writers release.** `ConcurrencyMode` is now an ADO.NET connection-string option
(`SingleWriter` default, `MultiWriter`; an unknown value throws) that `SharpCoreDBConnection` passes into
`DatabaseConfig` and that both connection pools key on, so a single-writer and a multi-writer handle of one path never
share an instance; a `.scdb` path opened as `MultiWriter` is refused by the factory with `NotSupportedException`
instead of silently returning a single-writer database (#917).

**The multi-writer layout is recorded.** `Database.EnsureConcurrencyLayout` writes `mvcc.layout` into a multi-writer
database's directory, and a single-writer open of a directory that carries that marker (or the store's `mvcc.log`, for
a directory from before the marker) is refused with an `InvalidOperationException` naming
`ConcurrencyMode.MultiWriter` — instead of loading the table descriptors, finding no record files and reporting an
empty database (requirement R-CW, phase 4 readiness).

**The single-file flush race (#921).** A flush that ran between `WriteBlockAsync` raising the pending flag and queueing
the write cleared the flag on an empty queue, so the write that landed right after it sat in the queue with the flag
down: the following `FlushAsync()` early-returned, the registry snapshot kept the previous block offset, and a reopen
read the previous block (an `UPDATE t SET tag = ''` coming back as the old `'c3'`). The flag is raised after the
enqueue, and a flush clears it only when the queue is empty and the registry holds nothing dirty, re-draining anything
that arrived meanwhile. Pinned in a fixed order by
`SingleFileWriteQueueFlushTests.AWriteQueuedWhileAFlushIsInItsTail_IsPersistedByThatFlush` (red on the pre-fix logic,
green with the fix).
Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.19]`.

### v2.3.18 — concurrent writers (R-CW, #917), PostgreSQL-wire feature pass, temporal and queue fixes (2026-12-25)

**The concurrent-writers release.** Requirement R-CW lands end to end: `ConcurrencyMode.MultiWriter` puts a database's
tables on an MVCC store — commit-LSN snapshots, append-only row versions with per-row first-committer-wins conflicts, a
crash-safe log that is its own WAL, durable `DROP TABLE`, secondary indexes on the store, one shared `WHERE` evaluator
for both layouts, and the server hosting a multi-writer database (a session's transaction is its own handle on the
store, a write conflict answers retryable `40001` / gRPC `Aborted`, and the kill -9 / restart harness runs on that
layout). `SELECT … FOR UPDATE [NOWAIT | SKIP LOCKED]` locks rows rather than the database, and a write statement's
`IN (SELECT … FOR UPDATE SKIP LOCKED)` — with a literal or a bound `LIMIT $n` — or a `WITH` CTE body carrying the clause
claims the rows it chose, so queue workers skip each other's rows instead of colliding.

Over the **PostgreSQL wire**: advisory locks (`pg_advisory_xact_lock` / `pg_try_advisory_xact_lock`,
`pg_advisory_lock` / `pg_try_advisory_lock`, the shared forms, `pg_advisory_unlock_shared` / `pg_advisory_unlock_all()`,
`hashtext` / `hashtextextended` keys over literals and parameters), `LISTEN` / `NOTIFY` with transactional delivery and
an idle listener woken without polling, row-level security through `CREATE POLICY` / `DROP POLICY` / `ALTER TABLE …
ENABLE ROW LEVEL SECURITY`, a `NoticeResponse` when a row-locking clause is dropped, and the kill -9 / restart
durability suite published under concurrent writes. A session that closes gives its session back, and a tenant at its
session quota is refused with `53300` instead of a failed login (#925); a `WITH … UPDATE … RETURNING` answers its rows
instead of breaking the connection.

**EF Core**: `DateTime` (UTC instants), `DateTimeOffset`, `DateOnly`, `TimeOnly` and `TimeSpan` round-trip, plain and
nullable (#922, #924); two live `DbContext`s on one file share the process-wide engine pool (#918). **Single-file
storage**: `DROP TABLE` takes the table's blocks with it (#919). **Queue-safe writes**: `SELECT CHANGES()` and
`ExecuteNonQuery()` report the connection's own last statement on any thread (#923).
Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.18]`.

### v2.3.17 — schema and metadata contract (#874), PostgreSQL-wire catalog parity, single-file durability fixes (2026-12-24)

**The schema and metadata release.** Issue #874 lands end to end: `TableInfo.Schema`/`LocalName` split a
schema-qualified name, `CREATE SCHEMA`/`DROP SCHEMA` and `IMetadataProvider.GetSchemas()` report the schemas, and
tables, views, indexes, sequences and procedures carry their schema on both storage layouts — in
`information_schema`, in the `pg_catalog` views and over gRPC. Sequences join the contract (`CREATE SEQUENCE`,
`NEXT VALUE FOR`, `information_schema.sequences`, `IMetadataProvider.GetSequences()`), `GENERATED … AS IDENTITY`
honours `START WITH`/`INCREMENT BY` and refuses an explicit value, `ColumnInfo` gains the computed/identity metadata,
and `ALTER TABLE … ADD [CONSTRAINT name] UNIQUE | PRIMARY KEY | FOREIGN KEY` plus `DROP CONSTRAINT` work on both
layouts.

Over the **PostgreSQL wire** the catalog answers in PostgreSQL's own shapes: catalog columns in their PostgreSQL
types, `pg_sequences`/`pg_sequence`, `CALL name(args)` with a PostgreSQL-shaped `pg_get_functiondef`, honest index
access methods (`relam` 403/405, `USING btree`/`USING hash` in `pg_get_indexdef` and `pg_indexes`),
schema-qualified objects listed in their schema, `pg_attrdef`/`pg_depend` with or without the `pg_catalog.` prefix,
`'\x0102ff'::bytea` hex literals, `RETURNING *` on a schema-qualified INSERT, and result columns typed from the
schema (joins and the known aggregates included), with a `numeric` encoder for Npgsql.

**Single-file storage** carries the durability fixes of #899 and #903–#906: a queued block write is pending until its
bytes are committed, the raw write stream takes the storage lock, a no-op VACUUM returns its page, the corruption
detector hashes the stored bytes (a corrupt block is reported instead of self-healed), and a raw/delta write clears
the Compressed flag.

Also in 2.3.17: the EF Core provider formats SQL literals culture-invariantly (`2.5`, never `2,5`) and leaves
generated columns to the database; `SharpCoreDB.Server` removes the embedded WebAdmin portal (management lives in
SCDMS); `CAST` over a derived table or join and a correlated subquery's derived table, join condition and recursive
CTE read the enclosing row correctly; and the new-code SonarCloud backlog burnt down 660 → 248 with the gate green.
No public signature removed. Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.17]`.

### v2.3.16 — SQLite / PostgreSQL / T-SQL compatibility and dialect profiles (2026-12-22)

**The compatibility release.** A live **SQLite syntax oracle** checks every corpus case against real SQLite
(3.55) on both storage layouts, the **PostgreSQL wire** answers its catalog queries (`pg_class`, `pg_attribute`,
`pg_constraint`, `pg_proc`, `pg_index`, …) from real catalog rows, and the **dialect-profile** foundation lands
with the **PostgreSQL** (Phase 3a) and **T-SQL** (Phase 4) profiles next to Native/Sqlite (spec 010) — including
dialect and SQLite-rowid selection through ADO.NET, EF Core and server configuration. Also in 2.3.16:
`sqlite_master` as a real table and the schema pragmas, composite foreign keys and SQLite's `ALTER TABLE … ADD`
forms, views read anywhere a table is read, `t.*` and `ON CONFLICT` targets, the ANSI SQL phases (schemas,
foreign-key enforcement and referential actions, `MERGE`, savepoints, computed generated columns and the declared
conformance profile in `CONFORMANCE.md`), **cryptographic agility** (#767 — closed suite registry, agile v3
format, suite migration, hybrid wrap/signatures), EF Core temporal period mappings (#802), the `BindAddress`
binding fix for gRPC and the HTTPS API, and the single-file storage-class fix (`150.0` stays `real` across
reopen). Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.16]`.

### v2.3.15 — milestone: ahead of SQLite on all four CRUD axes (2026-12-18)

**A major milestone, and one that was never the goal:** for the first time SharpCoreDB is **ahead of SQLite on
every CRUD axis** of the fair-PK `--pk-default` chart arm — INSERT, READ, UPDATE *and* DELETE. On the quiet box
(2×24-rep, 48 pooled reps) every cell reads above parity: INSERT **1.090x** (42/48, p < 0.0001), READ **1.495x**
(43/48, p < 0.0001), UPDATE **1.451x** (38/48, p = 0.0001), DELETE 1.197x (25/48, p = 0.89 — ahead on the point
estimate, not yet significant). The append-only **record read cache** (`Storage.RecordReadCache.cs`) serves a
point-read record from a cached table-file page instead of one `RandomAccess.Read` per row,
generation-invalidated on every mutation, pooled page buffers, writable handles only,
`SHARPCOREDB_RECORD_READ_CACHE=0` dial; the INSERT regression it first caused (`ConcurrentDictionary.IsEmpty`
acquiring every lock on the buffered per-record `AppendBytes` path) was root-caused and fixed with one `volatile
bool` guard. No public signature removed; the core package is validated against the published 2.3.14 API
baseline. Core suite **5 551 / 0 failed / 0 errors / 1 skipped** (2026-12-18).

> Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.15]`; analysis in
> [`docs/performance/SQL_UPDATE_PARITY_DEEP_DIVE.md`](docs/performance/SQL_UPDATE_PARITY_DEEP_DIVE.md) §0.4 and
> [`docs/performance/CRUD_PARITY_FEASIBILITY_REVIEW.md`](docs/performance/CRUD_PARITY_FEASIBILITY_REVIEW.md) §9;
> chart: [`docs/performance/sharpcoredb-pk-default-prev-vs-curr-2026-12-18.png`](docs/performance/sharpcoredb-pk-default-prev-vs-curr-2026-12-18.png).

### v2.3.14 — fair-PK CRUD parity and a DROP TABLE handle fix (2026-12-18)

Fair-PK CRUD parity and a DROP TABLE handle fix; no public signature removed. **DELETE no longer decrypts the
record payload** on the encrypted, deferred-index contiguous path (PK B-tree position + 4-byte length-prefix
proof, decrypt-verify fallback), the contiguous UPDATE batch buffers under one `appendLock`, a primary-key
point READ answers straight from the PK B-tree (one pread, straight-into-result decrypt, memoised
encrypted-header probe, no per-read closure), the commit-time tombstone batch writes only the touched pages
(uniform-slot slot size), the literal-SQL UPDATE classifier parses numeric SET literals as spans behind a
per-batch shape memo, `DROP TABLE` releases the storage-level cached handles and per-path memos of the
table's file, `DatabaseProbe` requires a JSON object prefix before reading a directory `meta.dat` as plaintext
(#768), and the SQLite INSERT/READ harness arms hold one prepared command. On the quiet box (8 paired reps) the
fair-PK SQL-free batch arm is ahead of SQLite on UPDATE (+72 %), DELETE (+16 %) and INSERT (+11 %) and at
parity on READ; the literal-SQL chart arm is 0.88x on UPDATE (per-statement parse). The core package is
validated against the published 2.3.13 API baseline. Core suite **5 252 / 0 failed / 0 errors / 1 skipped**
(2026-12-18).

> Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.14]`; analysis in
> [`docs/performance/CRUD_PARITY_FEASIBILITY_REVIEW.md`](docs/performance/CRUD_PARITY_FEASIBILITY_REVIEW.md)
> and [`docs/performance/SQL_UPDATE_PARITY_DEEP_DIVE.md`](docs/performance/SQL_UPDATE_PARITY_DEEP_DIVE.md).

### v2.3.13 — performance, SQLite compatibility and security (2026-12-17)

Performance, SQLite compatibility and security; no public signature removed. **The two published security advisories
are closed** (GHSA-86xv single-file encryption / plaintext refusal and GHSA-64x6 ADO.NET pool key), the strict
parser refuses unreadable SQL instead of running it truncated (#685), SQLite function/expression parity and
PostgreSQL transactions with Npgsql parity land (#704–#708, #709–#723), the tool surface (#676) and both-layout
cross-process lock (#675) are in, parameters no longer travel through SQL text (#674), and the .NET 11 / C# 15
performance campaign trims INSERT/READ/parser allocations (#758–#763). The core package is validated against the
published 2.3.12 API on every pack (#764). The pre-release core suite was **5 216 / 0 failed / 0 errors / 1 skipped**
(2026-12-17).

> Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.13]`.

### v2.3.12 — the password-rotation fix and the security sinks (2026-12-12)

A patch release with one behaviour fix and four security sinks closed, no public signature changed. **A directory
database is fully released on `DisposeAsync` (issue #663):** the asynchronous teardown never closed `Services.Storage`'s
cached file handles, so `<table>.dat` and the overflow arena `<table>.ovf` stayed open and the folder swap behind
`DatabaseFactory.ChangePassword` failed with `Access to the path '<db dir>' is denied` in any process that had opened the
database once. Both dispose paths now share one teardown, the handles are closed again after the tables are disposed, and
the swap reports the cause — and retries a transient Windows refusal — instead of a bare "access denied". **The four
SonarCloud `VULNERABILITY` findings are fixed at the sink:** no path-existence probe in `Database.ResolveDataFilePath`,
`PersistVectorArtifacts`, `SingleFileStorageProvider.Open` or the four `Storage` read members. Validated by the core suite
**3 576 / 0 failed / 1 skipped** and server integration **408 / 0 / 0** (2026-12-12).

> Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.12]`.

### v2.3.11 — catalog completeness and backup parity (2026-12-11)

Three gaps closed, none of them changing an existing signature. **Stored procedures reach every metadata consumer:**
`IMetadataProvider.GetProcedures()` (additive default member) with the public `ProcedureInfo` record, populated
`information_schema.routines`/`parameters` (both answered empty by design), gRPC `GetSchema(include_procedures)`,
REST `?includeProcedures=true`, and the ADO.NET `Views`/`Procedures` collections — a schema tool that walked
`MetaDataCollections` used to stop at tables. **The embedded engine gets a backup API:** `DatabaseFactory.CreateBackup`
with `BackupMode.LogicalCopy` (the default, reusing the logical copy the storage conversion ships) and
`BackupMode.Snapshot` (a `.scdb` copy under an exclusive handle, refused with its reason while the database is open and
for the directory layout — never a silently torn copy), plus a live-handle overload. **The .NET client gets typed backup
operations:** `ListBackupsAsync`/`StartBackupAsync`/`RestoreBackupAsync` over the connection's own channel and token,
with the differential `baseId` rule enforced locally.

> Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.11]`.

### v2.3.10 — log hygiene (2026-12-10)

`SingleFileDatabase.ExecuteQuery` wrote the first row's column name **and its value** into the batch log when batch logging
was enabled, so any query result could put a caller's data into a log file. It now reports only whether the result set
carries data (`result set contains data` / `result set is empty`) — the same rule 2.3.7's log-forging sweep applied to
statements. Closes CodeQL alerts **156** (clear-text storage of sensitive information) and **157** (exposure of private
information), which both pointed at that line; landed as PR #657.

> Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.10]`.

### v2.3.9 — catalog persistence, vector-index artifacts and honest projections (2026-12-10)

A schema object that only the creating session can see is not schema, and a migration that reports success on an empty
database is worse than none. Both layouts now persist the whole catalogue — CHECK constraints, views, stored procedures,
declared index definitions — and the **built vector index itself**: `CREATE VECTOR INDEX` serializes the HNSW graph into an
artifact carrying a SHA-256 fingerprint of the vector column, restores it at open instead of rebuilding, and discards it when
the vectors moved. Single-file storage gained `UNIQUE` enforcement, a user store and (for the first time) a vector optimizer.
A cross-layout migration became a real logical copy that takes both master passwords, and an existing database's password
can be changed in place. The dependency set moved to the newest stable with no deprecated or vulnerable package, and four
join shapes that had been answering with **no rows** were fixed (an empty joined side, a join after a derived table, a
chained `FULL`/`LEFT OUTER` join, an `ON` literal) while the unknown-column rule was tightened to qualified names.

> Validated by the core suite **3 516 / 0 / 1**, the server integration suite **408 / 0 / 0** and all 17 test projects
> (**5 772 tests / 0 failed / 1 skipped**). Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.9]`.

### v2.3.7 — hardening, studio parity and the Operate surface (2026-12-09)

> The release that made the network surface honest: what the official studio advertises was verified contract by
> contract ([`docs/SCDMS.md`](docs/SCDMS.md)), and what that check and CI found was fixed in the same pass. Notes:
> [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.7]`.

- ✅ **Server security** — a configured `AllowedDatabases` scope is authoritative (it failed open because the binder
  appended `*` to the default), `/api/v1/schema` and `/api/v1/databases` run the read path's two-layer
  authorization, a per-principal login lockout (`429` + `Retry-After`), constant-time password comparison,
  request-size limits shared by REST and gRPC, health payloads without exception text, and statement text kept out
  of log lines.
- ✅ **Log hygiene** — one resolver (`LogText.OneLine`) for every request-derived value that reaches a log line; the
  **90 `cs/log-forging`** code-scanning findings it closes, and the source guard that refuses a second copy.
- ✅ **Engine correctness** — an unevaluable `WHERE` raises instead of matching every row, `COUNT(*)` keeps the rest
  of the select list and honours its alias, `VACUUM;` is valid, an empty result set reports its columns, a table name
  cannot escape the database directory (`S2083`), and `SUM`/`AVG`/`MIN`/`MAX`/`COUNT(column)` handle `NULL` the way
  SQL does in both storage modes.
- ✅ **The `.scdb` header crash** — `ScdbFileHeader.WriteTo` copied 512 bytes out of a 432-byte struct (an 80-byte
  over-read that put stack memory in the file and could abort the process with `AccessViolationException`); now
  copied at its own size with deterministic zero padding.
- ✅ **Backups** — full, incremental and differential create/list/restore over gRPC *and* REST, scheduled full
  backups with retention (#572, #612).
- ✅ **Operate surface** — live activity (`GetActivity`, #573), `EXPLAIN` (`Explain`, #569), the security-audit stream
  (`GetSecurityAudit`, #576), the capability contract (`GrpcCapabilityContract`, #575), queryable views (#570),
  constraint/DDL metadata and per-session transactions (#564 slice 1 + the buffered overlay #613), extended by
  `MultiWriter` MVCC server transactions (#917).
- ✅ **Studio parity** — all 32 gRPC RPCs implemented, and SCDMS's capability ids verified one by one; per-session
  transactions are documented in [`docs/cqrs/EXTERNAL_API_TRANSACTIONS.md`](docs/cqrs/EXTERNAL_API_TRANSACTIONS.md) §4.4
  (`SingleWriter` gate or `MultiWriter` MVCC), and the engine assembly identity carries its declared version.


### Vector and artifact round (2.2 – 2.3)

- ✅ **Content-verified artifacts (manifest v2)** — logical `idx2-…` id from the `BuildSpec` hash, physical
  `ArtifactId` from the plan, `IVerifiableIndex` fail-closed verification.
- ✅ **Sealed artifacts** — `ShardWriter` → `SealedArtifact` → `OpenShard` with component hashes, a sealed
  lexical leg, a sealed graph component (HNSW/DiskANN) and probes.
- ✅ **Diagnostics and routing** — `CandidateDiagnostics` for every engine, `LexicalPlan`, hydration policy
  (residency classes, leases, watermarks), `MultiPoolSearch` with mixed-domain detection.
- ✅ **Incremental DiskANN** (insert links, prune, tombstone + compaction) and **`HybridSearchOptions.FusionAlpha`.

---

## 🔶 In Progress


### Legacy `ScdbFile` prototype
- **Status:** public API in the shipped package, but unused and unfinished - `ReadBlock` returns an empty span, `WriteBlock` registers neither a block nor a WAL entry, `AllocatePages` only appends, and `Flush` writes nothing
- **Deprecated (2026-12-16):** the type carries `[Obsolete]` pointing at `SingleFileStorageProvider`
  (regression test `tests/SharpCoreDB.Tests/Storage/ScdbFileDeprecationTests.cs`); the type itself stays until the owner decides
- **What's needed:** decide its fate - finish it against `BlockRegistry` / `FreeSpaceManager` / `WalManager`, or remove it in the next major (breaking change, so it is an owner call)
- **Why it is listed:** `docs/scdb/README.md` used to advertise it as the way to use `.scdb`; the docs now point at `SingleFileStorageProvider`, and the class must not go back to being invisible dead API

### Visual Query Execution Plan Explorer
- **Status:** Plan cache and optimizer internals exist; SCDMS UI not built yet
- **What's needed:** Tree/graph view in SCDMS showing join types, cost estimates, and row counts per node — similar to pgAdmin's EXPLAIN visualizer
- **Tracking:** [#issue](https://github.com/MPCoreDeveloper/SharpCoreDB/issues)

### Column-Level Security (CLS)
- **Status:** RLS is fully shipped. CLS (per-column GRANT masks and data redaction) is the next security layer
- **What's needed:** Column redaction policies, `MASKED WITH` syntax, integration with the RBAC engine

---

## 🗓️ Near-Term Roadmap (v2.4 / v2.5)

### Performance: Close the UPDATE/DELETE gap vs SQLite (carried from v2.1)
>> **Why:** v2.0 closed the read/insert gap; single-row UPDATE/DELETE is still behind SQLite because
>> row-store writes on the default (append-only) layout are append-on-update instead of in-place.

- ✅ **In-place record updates for columnar/append-only (#6)** — fixed-width/unchanged-length
  records overwrite their slot; no file growth
- ✅ **Single-pass SQL DELETE/UPDATE (#7/#8)** — no more double materialization for RETURNING /
  `CHANGES()`; PK fast path in `Delete`/`DeleteMultiple`/`UpdateMultiple`
- ✅ **Fixed-width record layout for hot tables** — shipped as the default for tables with an explicit
  `PRIMARY KEY` (the like-for-like arm against SQLite's `INTEGER PRIMARY KEY`). It stays **opt-in** for
  PK-less tables: measured a −24 % regression there, so flipping that default is not planned.
- ⬜ Storage-level DELETE reuse (free-slot reuse above the tombstone marker, PageBased compaction policy)
- Track in [`docs/performance/V2_PERFORMANCE_PLAN.md`](docs/performance/V2_PERFORMANCE_PLAN.md)

---

### Munarium-inspired Vector & Artifact features — shipped (2.1 – 2.3)

> The round that started as "inspired by munarium" is released: manifest v2, sealed artifacts, the lexical
> and graph legs, diagnostics and routing. What is left is refinement, not foundation.

- ✅ **Content-verified immutable artifacts** (`ArtifactManifest`, canonical SHA-256 `artifact_id`, `IVerifiableIndex`, content-addressed `Verify()` with `BuildResult`).
- ✅ **Hybrid fusion scoring** (`HybridSearchOptions.FusionAlpha`, `HybridFusionAlpha` on `VectorSearchOptions`, per-leg diagnostics; a zero-weight leg is not executed).
- ✅ **DiskANN-style index** (`DiskAnnIndex`, `DiskAnnConfig`, recall-focused graph, crossover testing helper — inspired by munarium-datastore `vector_diskann.rs`) + `CREATE VECTOR INDEX … USING DISKANN` DDL, now with incremental insert/tombstone/compaction.
- ✅ **True C# 15 union types** — shipped as the opt-in `SharpCoreDB.Unions` namespace
  (`QueryOutcome`, `ExecuteOutcome`, `TableLookup`; `src/SharpCoreDB/Net11/Unions/UnionOutcomes.cs`).
  `BuildResult` is deliberately **not** retrofitted onto a union — that would be a breaking change to a
  shipped type, so it stays a `record` hierarchy. See `docs/net11/UNION_TYPES_DESIGN.md`.
- ✅ **HNSW diagnostics** — `HnswIndex` implements `IVectorDiagnosable`, so every engine (flat, HNSW, DiskANN)
  reports the beam, the nodes it visited and the distances it computed.
- ✅ **Sealed-artifact store** — verified shipped (audit #11, session 106): `IArtifactStore` / `LocalFileStore` persist
  components (range reads, path re-normalization), `ShardWriter.Seal` writes every component into the store and
  `SealedArtifact.PublishManifest` publishes `manifest.json` last, and `OpenShard.Open` re-verifies the manifest and
  component hashes on read (a sealed-only artifact is refused). Covered by `ArtifactStoreTests`, `ShardWriterTests`,
  `ShardRoundTripTests`, `ShardLexicalTests`, `ShardGraphTests` and `ShardProbeTests`; VectorSearch suite 372/0.
  Not included (separate follow-ups): catalog/GC, tenant-scope prefixing beyond the store root, remote stores.

### .NET 11 / C# 15 line — shipped (v2.1, current line 2.3.24)
>> **Branch model:** **`master` is the net11.0 / C# 15 line** (promoted 2026-10-10 —
>> see `docs/net11/PROMOTION_TO_MAIN.md`), currently **2.3.24**. The v2.0 stable packages stay on
>> **net10.0 / C# 14**, parked on `release/v2.0` and built by `ci-net10.yml`.

- ✅ Runtime Async enabled on **every** net11.0 project (one definition in `Directory.Build.targets`)
- ✅ Native Zstandard compression (`ZstandardStream`) with quality presets + frame checksum
- ✅ AVX-VNNI / AVX-512 VNNI and ARM64 SVE2 quantized kernels (epic #1255) — `QuantizedDotProduct`
  int8/uint8 dot products + SVE2/NEON binary Hamming, parity tests and ratio benchmarks landed on
  `master`; SVE2/NEON measured on ARM64, AVX-VNNI tiers await x64 VNNI hardware verification. See
  [`docs/performance/SIMD_VNNI_SVE2.md`](docs/performance/SIMD_VNNI_SVE2.md).
- ⬜ SIMD lane construction/composition APIs remain open for a later pass

---

### ✅ Clean remaining Native AOT warnings (closed 2026-12-16)
>> **Why:** AOT smoke passes; the analyzer build now reports **0 IL2026/IL3050 warnings** on the engine
>> (measured 2026-12-16, `dotnet build … -p:IsAotCompatible=true`), and the switch is in the csproj so it
>> stays that way. Details: `docs/net11/NET11_C15_AUDIT.md` §3.5, §4.6, §6.1.

- ✅ Refactor B-tree index activation from reflection to an interface-based factory — `BTreeIndexManager.CreateBTreeIndex`
  is a closed-generic switch over `DataType` (`BTreeIndexManager.cs:327-330,379-391`); no `Activator.CreateInstance`
  or `GetMethod` on the path.
- ✅ Move `.scdb` / `ParseVectorValue` JSON to source-generated context — `SingleFileCatalog` uses
  `AotJsonSerializer.Options.GetTypeInfo<DatabaseCatalogDto>()` (`SingleFileCatalog.cs:70-72`), and
  `VectorBinaryCodec.TryParse` goes through `AotJsonSerializer.Deserialize<float[]>` with `float[]` on
  `SharpCoreDBAotJsonContext` (`VectorBinaryCodec.cs:256`, `SharpCoreDBAotJsonContext.cs:24`).
- ✅ `<IsAotCompatible>true</IsAotCompatible>` in `src/SharpCoreDB/SharpCoreDB.csproj` — the AOT/trim analyzers
  now run on every build instead of a one-off command line.

---

### Let's Encrypt / ACME Auto-Renewal (v2.4)
> **Why:** Today the server requires manual PFX/PEM cert paths. Self-hosted deployments must manage certificate rotation by hand.

- Integrate ACME protocol (via [Certes](https://github.com/fszlin/certes) or `LettuceEncrypt`) into Kestrel startup
- Zero-touch certificate provisioning and auto-renewal for self-hosted server
- `appsettings.json` switch: `"AcmeEnabled": true` alongside existing `TlsCertificatePath`
- Target: Linux/Docker-first, then Windows Service

```json
"Security": {
  "AcmeEnabled": true,
  "AcmeDomain": "mydb.example.com",
  "AcmeEmail": "admin@example.com"
}
```

---

### Enterprise Backup Orchestrator (v2.4)
> **Why:** the on-box half shipped in 2.3.7 (scheduling, retention, all three kinds, REST + gRPC). What remains is the
> off-box half: remote targets, an integrity test-restore, and a dedicated package.

- ✅ **Scheduled full backups + retention (2.3.7)** — `Server:Backups` (`Enabled`, `IntervalMinutes`, `RetentionCount`)
- ✅ **Full, incremental and differential kinds (2.3.7)** — created, listed and restored as a chain (#612)
- ✅ **REST + gRPC management endpoints (2.3.7)** — `StartBackup` / `ListBackups` / `RestoreBackup`, `/api/v1/backup/*`
- 🗓️ Remote target support: **Azure Blob Storage**, **AWS S3**, **SFTP**
- ✅ **Backup catalog with integrity verification (checksum + test-restore)** — `contentSha256` per manifest
  (SHA-256 over the payload), verified by restore/reconstruct before the live database is touched, plus
  `VerifyAsync` / `POST /api/v1/backup/verify` / gRPC `VerifyBackup` / client `VerifyBackupAsync` (audit #10, 2026-12-16)
- 🗓️ `SharpCoreDB.Backup` optional NuGet package — today the service lives in `SharpCoreDB.Server.Core`

---

### Visual Query Execution Plan Explorer (SCDMS) (v2.4)
> **Why:** `QueryPlanCache` and `ExecutionPlan` already expose all node data. Only the UI is missing.

- Interactive tree/graph visualizer in SCDMS
- Show operator type, estimated/actual row count, cost, index used
- Highlight bottleneck nodes (slowest % of total cost)
- Export plan as JSON or SVG

---

### Column-Level Security (CLS / Data Masking) (v2.5)
> **Why:** Completes the security story started with RLS in v1.9.3.

- `MASKED WITH (FUNCTION = ...)` DDL syntax
- Built-in masking functions: `default()`, `email()`, `partial()`, `random()`
- Policy enforcement inside the SQL execution engine (not at API proxy layer)
- `GRANT UNMASK` privilege to bypass masking for privileged roles

---

## 🔭 Long-Term Roadmap (v2.x+)

### Point-in-Time Recovery (PITR)
> **Why:** Application bugs or human errors in high-throughput clusters carry a high risk of data loss without microsecond-level rollback.

- **Prerequisite:** Enterprise Backup Orchestrator (above) must ship first
- Continuous WAL/transaction log shipping to remote storage
- LSN-stamped log stream with sub-second granularity
- `RESTORE DATABASE mydb TO TIMESTAMP '2025-06-01 14:32:00.000'`
- Distributed-node replay coordination (builds on existing `TransactionLog` in `SharpCoreDB.Distributed`)
- Target: no data loss window under 1 second in single-node, <5 seconds in distributed cluster

---

### Automated Data Tiering (Hierarchical Storage)
> **Why:** At huge scale, keeping all data on local NVMe is cost-prohibitive. Cold historical blocks should transparently migrate to object storage.

- **Status:** Time-series `ArchivalManager` already implements `BucketTier.Hot/Cold` for time-series data. Needs to extend to general page-based storage.
- Transparent hot (NVMe) → cold (Azure Blob / AWS S3) block migration
- Query router continues to serve cold data without schema or SQL changes
- Policy-driven tiering rules (age threshold, access frequency, size)
- Read-back warming cache for frequently accessed cold blocks
- `SharpCoreDB.Tiering` optional NuGet package

---

### Deep Query Execution Plan Visualizer (Advanced)
> Beyond the near-term SCDMS plan explorer — advanced profiling tooling.

- Runtime query profiling with actual vs estimated row counts
- Per-operator memory and CPU time breakdown
- Historical plan regression detection (alert when plan changes cause slowdowns)
- Exportable plan traces compatible with external tools

---

### Telemetry & Observability Expansion
> **Status:** Prometheus metrics and OpenTelemetry projection metrics already ship. This expands coverage.

- Full distributed tracing (OTel spans across gRPC + embedded operations)
- Query-level trace context propagation
- Built-in Grafana dashboard template (`SharpCoreDB.Grafana.json`)
- Structured log enrichment (query ID, database, user, latency histogram)

---

### Management Dashboard Expansion (SCDMS Pro)
> **Status:** SCDMS (the management UI) has moved to github.com/MPCoreDeveloper/SCDMS. These additions are planned in SCDMS.

- 📊 Live connection monitor (active queries, blocked sessions, lock waits)
- 📈 Performance dashboard (QPS, latency P50/P95/P99, cache hit rate)
- 🗄️ Backup / restore management UI
- 🔒 Security audit log viewer (RLS policy hits, failed auth attempts)
- 📋 Query history + plan comparison
- 🧩 Schema designer with type picker (including ULID and GUID)

---

## 💬 Community Input Needed

These are ideas raised by the community that need more design work or votes before committing to a release target:

| Feature | Discussion |
|---------|-----------|
| **Zero-Knowledge Sync** | E2E encrypted sync where the server never sees plaintext |
| **Offline Queue** | Queue writes while disconnected, replay on reconnect |
| **Vector Sync** | Sync embeddings between edge and server for local-first AI |
| **Graph Sync** | Sync graph edges/nodes in the Provider.Sync pipeline |
| **WebSocket Push** | Real-time data push instead of poll-based sync |
| **Selective Column Sync** | Sync only specific columns per table |

> 👉 **Vote or add ideas at:** [GitHub Issues](https://github.com/MPCoreDeveloper/SharpCoreDB/issues)

---

## How Priority Is Determined

1. **Community votes** — Issues with the most 👍 reactions get prioritized
2. **Security and reliability** — Security features and data safety items move up automatically
3. **Ecosystem completeness** — Features that unlock new use cases (PITR, CLS, ACME) over pure performance work
4. **Effort/impact ratio** — Let's Encrypt (medium effort, huge DevEx win) ships before PITR (very high effort)

---

## Version Targets (Tentative)

| Version | Focus |
|---------|-------|
| **v2.0** ✅ | **Performance-first release** — closed the 16–52x benchmark gap (point reads beat SQLite, all ops beat LiteDB), zero-allocation reads, SIMD filters, Native AOT readiness |
| **v2.1** ✅ | .NET 11 / C# 15 line, fixed-width record layout for PK tables, in-place UPDATE, quoted-identifier DDL, AOT-verified packages |
| **v2.2** ✅ | .NET 11 dependency majors + EF Core 11, SQLite expression parity (#525), quality patch 2.2.1 |
| **v2.3** ✅ | **Schema discovery (issue #546)** — key identity, `PRAGMA table_info`, `information_schema` constraints, gRPC `GetSchema`, REST `/schema`, `CREATE TABLE … DEFAULT`, single-file `ALTER TABLE`; patches through 2.3.6 |
| **v2.4** | Native AOT warning cleanup, Let's Encrypt/ACME, remote backup targets + backup integrity test-restore, plan explorer in SCDMS, HNSW diagnostics, sealed-artifact store |
| **v2.5** | Column-Level Security (masking + `GRANT UNMASK`), storage-level DELETE slot reuse |
| **v2.x** | PITR (requires the backup foundation), Automated Data Tiering, full OTel distributed tracing, advanced plan profiling |

> Targets are indicative. Issues and PRs from the community can accelerate any item.

---

## Contributing

Have a feature idea? Found a bug? Want to work on a roadmap item?

- 🐛 [Open a bug report](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/new)
- 💡 [Propose a feature](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/new)
- 🔀 [Submit a PR](https://github.com/MPCoreDeveloper/SharpCoreDB/pulls)

All contributions follow the standards in `.github/CODING_STANDARDS.md`.

---

**Made with ❤️ for the .NET community**
