# SharpCoreDB Feature Matrix (2.3.24)

> Consolidated feature coverage by package. The **published** release is **2.3.24** (`master`, net11.0 / C# 15); the
> v2.0.x record is the parked net10.0 / C# 14 line on `release/v2.0`.
> Status measured 2026-12-30 on `master` (Release build, CI filter): core suite **10 966 / 0 failed / 1 skipped**
> (coverage **65.48%** over five suites, floor 18%); Functional **99 / 0**; the other package suites as last measured:
> server integration **999 / 0 / 0**, VectorSearch **372 / 0**, EF Core **328 / 0** (re-measured 2026-12-28 for
> issue #1079), linq2db **99 / 0**, plus Analytics 393, CQRS 99, EventSourcing 90, Functional.Dapper 3,
> Functional.EntityFrameworkCore 3, HybridSearch 20, Projections 44, Provider.Sync 137, Search 272 —
> **13 924 tests across the suites at their own measurement dates, 0 failed**;
> `SharpCoreDB.CI.slnf` **0 errors** · Native AOT smoke verified (exit 0) · no deprecated, vulnerable or outdated
> package in `SharpCoreDB.sln`.
> **2.3.24** is a reliability and feature release: single-file `FullSync` statements are durable flush points
> (#1287) and directory metadata replacement is atomic (#1289), fixing both p1 data-loss reports; the
> chaos/differential SQLite fixes (#1274–#1280, #1285–#1286), single-file concurrent flush integrity and faster
> catalog reads land beside the optional new capabilities — automatic maintenance (epic #1272: `AutoVacuum` off by
> default, guarded full/incremental VACUUM, crash recovery, real `AutoMaintenanceService`, `StorageStatistics`
> observability and opt-in `AdaptiveIndexManager` maintenance plans), the secure change notification service
> (epic #1230: commit-time gRPC/WebSocket subscriptions, client SDK streams, resume tokens and PostgreSQL
> `scdb_changes_<table>` auto-NOTIFY channels, off by default under `Notifications:Enabled`; see
> `docs/server/CHANGE_NOTIFICATIONS.md`), cross-node fan-out (epic #1244: TLS peer streams with
> origin/commit-sequence de-duplication and resume; `docs/server/CROSS_NODE_FAN_OUT.md`), the EventSourcing/Projections
> change-feed bridge (epic #1250: ordered event-store entries with persistent checkpoints, projection catch-up and
> rebuild; `docs/cqrs/CHANGE_FEED_BRIDGE.md`), opt-in DELETE slot reuse (`DatabaseConfig.EnableSlotReuse`, default off:
> 11.23x/11.57x churn throughput encrypted/NoEncrypt with zero file growth while PageBased stays opt-in after the
> UPDATE evaluation — [`docs/performance/SPEC026_SLOT_REUSE_PAGEBASED_VERDICT.md`](performance/SPEC026_SLOT_REUSE_PAGEBASED_VERDICT.md))
> and SIMD VNNI/SVE2 quantized kernels (#1255) — see [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.24]`.
> **2.3.23** was an issue-care, reliability and documentation release: issues #1181–#1184 and #1186–#1222 are fixed,
> regression-tested and closed (Graph/GraphRAG/FullTextIndex, distributed 2PC and shard validation, backup snapshot
> re-keying and atomic copies, Serilog ownership, Functional SQL, analytics overflow, tokenizer/Error/password-hasher/
> truncation fixes, outbox ids/retries, directory single-writer enforcement, Provider.Sync metadata/crash recovery,
> protocol deduplication, backup client integrity/kind parsing, `NetworkServer` gRPC-port guard, ADO.NET factory
> auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator), and active documentation no
> longer describes resolved behaviour as a shortcoming — see [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.23]`.
> **2.3.22** is a security, SQL/JSON, EF Core 11 and parity release: PostgreSQL-wire TLS and password authentication,
> SCRAM-SHA-256, RBAC/database grants and RLS-safe catalog routing; JSON constructors, accessors, aggregates, path
> indexes and table-valued functions; EF Core 11 provider parity (JSON columns, SQL/JSON translations, vector support,
> temporal/complex types, migrations); persisted/configured DiskANN and vector indexing; covering and filtered indexes;
> broader T-SQL and SQLite parity; single-file rollback and registry-flush race fixes (#970) — see
> [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.22]`.
> **2.3.21** makes a process kill during a transaction harmless on both layouts: single-file logs only the pages a
> transaction changes to a reused undo log (`<db>.scdb.txn.bak`, one write and one flush per captured range), directory
> storage commits through one `batch.commit` journal with an end marker, and a 2.3.20 whole-file image is verified
> block by block before it replaces a database (#930; 2.3.20 was unlisted on NuGet). It accepts SQL Server's
> covering-index DDL (`CREATE [UNIQUE] [NON]CLUSTERED INDEX ... INCLUDE (...)`, validated and reported in
> `information_schema.indexes.included_columns`; `CREATE CLUSTERED INDEX` refused with its own message; #931) and reads
> `NULLS FIRST|LAST` and `COLLATE` in a grouped `ORDER BY` — see [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.21]`.
> **2.3.20** was a patch on the concurrent-writers release: multi-writer transactions on the MVCC store for every
> embedded entry point (ADO.NET `BeginTransaction`, SQL `BEGIN`, the engine API and EF Core; #927, #929), a
> single-writer directory refused as MultiWriter with `DatabaseFactory.ConvertToMultiWriter` beside it (#926), and
> crash-atomic uncommitted transactions on both layouts (#928) — see [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.20]`.
> **2.3.18** was the concurrent-writers release (requirement R-CW, issue #917) plus a PostgreSQL-wire feature pass:
> `ConcurrencyMode.MultiWriter` on an MVCC store (commit-LSN snapshots, first-committer-wins row conflicts, a
> crash-safe log that is its own WAL, durable `DROP TABLE`, secondary indexes, one shared `WHERE` evaluator, the
> server hosting that layout), row locks over the wire (`FOR UPDATE` / `NOWAIT` / `SKIP LOCKED`, including a
> `SKIP LOCKED` subquery with a literal or bound `LIMIT $n` and a `WITH` CTE body), advisory locks with the shared
> forms and `pg_advisory_unlock_all()`, `LISTEN`/`NOTIFY`, `CREATE POLICY` row-level security, a `NoticeResponse` for
> a dropped locking clause and the kill -9 durability suite (#912–#916, #920), the session released on close with
> `53300` at the quota (#925), `WITH … UPDATE … RETURNING` answered instead of breaking the connection, EF Core
> temporal types (`DateTimeOffset`, `DateOnly`, `TimeOnly`, `TimeSpan`, plain and nullable) and one engine pool for
> two live `DbContext`s (#918, #922, #924), single-file `DROP TABLE` removing the table's blocks (#919) and the
> per-connection `CHANGES()` (#923) — see [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.18]`.
> **2.3.17** was the schema and metadata contract (issue #874) plus a PostgreSQL-wire catalog pass: schemas end to
> end, sequences and identity columns, computed/identity column metadata, `ALTER TABLE … ADD [CONSTRAINT name] …` /
> `DROP CONSTRAINT`, the PostgreSQL-shaped catalog (`pg_sequences`, `CALL` and `pg_get_functiondef`, index access
> methods, hex `bytea`, `RETURNING *`), the single-file durability fixes (#899, #903–#906), culture-invariant EF Core
> SQL literals and the WebAdmin removal from `SharpCoreDB.Server`.
> **2.3.16** was the SQLite/PostgreSQL/T-SQL compatibility release: the live SQLite syntax oracle (every corpus case
> checked against real SQLite 3.55 on both layouts), the PostgreSQL wire catalog (`pg_class`, `pg_attribute`,
> `pg_constraint`, `pg_proc`, `pg_index` from real catalog rows), the dialect-profile foundation with the PostgreSQL
> (Phase 3a) and T-SQL (Phase 4) profiles next to Native/Sqlite, `sqlite_master` and the schema pragmas, composite
> foreign keys and `ALTER TABLE … ADD` forms, views read anywhere a table is read, the ANSI SQL phases (schemas,
> foreign keys, `MERGE`, savepoints, generated columns, `CONFORMANCE.md`), cryptographic agility (#767), the EF Core
> temporal period mappings (#802) and the `BindAddress` binding fix — see [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.16]`.
> **2.3.15** was the milestone release: **ahead of SQLite on all four CRUD axes of the fair-PK `--pk-default`
> chart arm for the first time** — the append-only record read cache (`Storage.RecordReadCache.cs`:
> generation-invalidated table-file pages, ciphertext pages, pooled buffers, writable handles only) serves a
> point-read record from a cached page instead of one pread per record, and the INSERT regression it first
> caused (`ConcurrentDictionary.IsEmpty` acquiring every lock on the buffered per-record `AppendBytes` path)
> was root-caused and fixed with one `volatile bool` guard. Quiet box, 2×24-rep, 48 pooled reps: INSERT
> **1.090x** (42/48, p < 0.0001), READ **1.495x** (43/48, p < 0.0001), UPDATE **1.451x** (38/48, p = 0.0001),
> DELETE 1.197x (25/48, p = 0.89 — ahead on the point estimate, not yet significant) — see
> [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.15]`.
> **2.3.14** was the fair-PK CRUD parity release: DELETE without a payload decrypt (prefix proof), one-lock
> contiguous UPDATE commit, the PK point-lookup READ fast path (single pread, header-probe memo, no per-read
> closure), the uniform-slot tombstone commit, the literal-SQL UPDATE classifier's span fast paths, `DROP TABLE`
> releasing the storage handles/memos of the table's file, and the fair SQLite INSERT/READ harness arms — see
> [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.14]`. On the quiet box (8 paired reps) the SQL-free batch arm was ahead
> of SQLite on UPDATE (+72 %), DELETE (+16 %) and INSERT (+11 %) and at parity on READ.
> **2.3.13** was the performance, SQLite-compatibility and security release: the two published security advisories
> (#686 — GHSA-86xv plaintext single file, GHSA-64x6 pool key), the strict parser and the SQL it refused or dropped
> silently (#685/#688), the tool surface for database tools (#676: `GetSchema("Indexes"|"DataTypes")`,
> `SharpCoreDBErrorCode`, `DatabaseProbe.Identify`, `docs/DATABASE_FILES.md`, `docs/TOOL_AUTHORS.md`,
> `SampleDatabase.Seed`, `ServerVersion`), the cross-process lock on both layouts (#675), read-only guarantees with
> `ReadOnlyViolation` (#676 item 5), PostgreSQL transactions with Npgsql parity (#704–#708), SQLite
> function/expression parity (#709–#723), parameters no longer rendered into the SQL text on the read path (#674),
> set operations that honour their arms, compiled queries with parameters, and the .NET 11 / C# 15 INSERT/READ/parser
> allocation campaign (#758–#763) under the core PackageValidation gate (#764, baseline 2.3.12) — see
> [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.13]`.
> 2.3.12 was the patch release that fully released a directory database on `DisposeAsync`, so the folder swap behind
> `DatabaseFactory.ChangePassword` works in the process that opened the database (issue #663), and fixed the four
> SonarCloud sinks (no path-existence probe anywhere in the engine) — see [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.12]`.
> 2.3.11 adds the procedure metadata contract (both SQL views, gRPC, REST and the ADO.NET `Views`/`Procedures`
> collections), the embedded backup API and the client's typed backup operations — see [`CHANGELOG.md`](CHANGELOG.md) ›
> `[2.3.11]`.
> 2.3.9 carries the catalog persistence (CHECK/views/procedures/index definitions), the persisted vector-index artifact,
> the logical migration + in-place password change, single-file `UNIQUE`/user-store/vector parity, and the projection/join
> fixes — see [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.9]`.
>
> **What is new since 2.1.0:** schema discovery for clients (issue #546 — key identity, `PRAGMA table_info`,
> `information_schema` constraint views, gRPC `GetSchema`, REST `/schema`), `CREATE TABLE … DEFAULT` persisted
> on both layouts, single-file `ALTER TABLE` persistence, the manifest-v2 / sealed-artifact round, and the
> 2.2.x dependency + SQLite-expression-parity releases. See
> [`CHANGELOG.md`](CHANGELOG.md) › `[2.2.0]`, `[2.2.1]`, `[2.3.0]`, `[2.3.1]`, `[2.3.2]`, `[2.3.3]`, `[2.3.4]`.
>
> **Single-file mode SQL** shares the **same** `SqlParser` for DML and SELECT with the directory layout: `JOIN`
> (INNER/LEFT/RIGHT/FULL), `GROUP BY` (including `ROLLUP`/`CUBE`/`GROUPING SETS` and `GROUPING(...)`), `HAVING`,
> subqueries, aggregates (`COUNT`/`SUM`/`AVG`/`MIN`/`MAX`, `GROUP_CONCAT`/`STRING_AGG`, `FILTER (WHERE …)`,
> `LISTAGG … WITHIN GROUP`), `UNION`/`INTERSECT`/`EXCEPT`, `CASE`, a correlated scalar subquery, `IS [NOT] NULL`,
> `ORDER BY`, `LIMIT`/`OFFSET`, `ALTER TABLE` and `DELETE`/`UPDATE` without `WHERE` all return the same rows in both
> layouts — measured row-for-row (re-checked 2026-12-15). What differs: a `.scdb` file holds one storage layout (the
> `STORAGE = COLUMNAR` hint is accepted and ignored) and builds no physical index (a declared `UNIQUE INDEX` is still
> enforced). The measured matrix, with the remaining known gap (`JOIN` against a view):
> [`docs/storage/SINGLE_FILE_SQL_LIMITATIONS.md`](storage/SINGLE_FILE_SQL_LIMITATIONS.md).

## Performance (v2.3.24 provisional fair-PK headline)

Fair-PK comparative harness, product-default encrypted arm vs same-run SQLite, warm-up + median of three
16-rep runs on a **NOISY ARM64 box** (paired medians, provisional — see the caveats and ranges in the
[Performance Guide](manual/performance.md) §7.1/§7.14):

| Operation | SharpCoreDB v2.3.24 | Same-run SQLite | Paired ratio |
|-----------|--------------------:|----------------:|-------------:|
| INSERT | 836,740 ops/s | 744,521 ops/s | **1.14x** |
| READ | 624,367 ops/s | 623,029 ops/s | **1.04x** |
| UPDATE | 1,548,946 ops/s | 1,487,895 ops/s | **1.09x** |
| DELETE | 3,295,544 ops/s | 1,881,467 ops/s | **1.79x** |

> These are provisional same-run paired ratios, not a QUIET-box baseline; the historical v2.0 numbers are
> kept in [`docs/manual/performance.md`](manual/performance.md) §7.1.1 and the dated benchmark reports.
> Spec 019 also delivered parameterized UPDATE ~470 → ~37k ops/s, parameterized DELETE ~3.4k → ~43.6k ops/s,
> deleted-key point reads ~387 ms → ~2.4 ms and mixed 70R/20U/10D 0.0039x → 0.1687x SQLite provisionally.

## Engine fast paths (current v2.3.24 line)

| Capability | Detail |
|------------|--------|
| `ExecuteQueryStruct(sql, params)` | First-class zero-allocation struct-row SQL reads + cached `VariableLengthSchema` |
| `FindByPrimaryKey` / `FindByIndex` | No-SQL direct point reads (Direct API tier) |
| `SimpleSelectPlan` | Zero-reparse SELECT fast path for `SELECT … WHERE key = @p` plans |
| `NormalizeSql` (regex-free) | Allocation short-circuit for query-plan-cache key generation |
| Compiled regexes | Batch UPDATE/DELETE parsing, provider fast paths |
| SIMD numeric WHERE | `Vector<T>` batch filters for Integer/Long columns |
| SIMD quantized kernels (epic #1255) | `QuantizedDotProduct` int8/uint8 dot products with AVX-VNNI / AVX-512 VNNI (x64, runtime-dispatched; hardware verification pending) and ARM64 SVE2 `SDOT`/`UDOT` + NEON fallback; `BinaryQuantizer.HammingDistance` gains SVE2/NEON popcount from 64 bytes. Ratio benchmarks and parity tests in [`docs/performance/SIMD_VNNI_SVE2.md`](performance/SIMD_VNNI_SVE2.md) |
| `DatabaseConfig.EnableSlotReuse` (epic #1260) | Opt-in reuse of exact-size deleted append-only slots from an in-memory tombstone-derived free list, no on-disk format change; 11.23x encrypted / 11.57x `NoEncryptMode` churn throughput with 0 B growth; PageBased stays opt-in ([verdict](performance/SPEC026_SLOT_REUSE_PAGEBASED_VERDICT.md)) |
| Automatic maintenance (epic #1272) | `AutoVacuum`/`AutoVacuumMode`/`FragmentationThreshold` after a completed durable flush; guarded full/incremental VACUUM (16 MiB file floor, 1 MiB free-space floor, 2x headroom), crash recovery, `AutoMaintenanceService`, `StorageStatistics` observability and opt-in `AdaptiveIndexManager` plans |
| Change notifications and fan-out (epics #1230, #1244) | Off-by-default server change feed over gRPC streaming, HTTPS WebSocket and PostgreSQL-wire `scdb_changes_<table>` NOTIFY channels with resume tokens and backpressure, plus TLS-only cross-node peer fan-out with origin/commit-sequence de-duplication |
| Keyed `HashIndex.Add/Remove` | No full row copies on index maintenance |
| `LookupPositionsUnsafe` | No-copy position lookup with explicit write-lock contract |
| Cached `IGraphRagProvider` DI | No per-call `GetService` in `GetSharedSqlParser` |
| Removed hot-path debug I/O | No stray `D:\*.log` writes on SELECT/execute/transaction/INSERT |
| Native AOT readiness | AOT-safe `TypeConverter`, `Option<T>` reader, source-gen DTOs/JSON (`tools/SharpCoreDB.AotSmoke`) |

## T-SQL dialect profile (spec 013, `SqlDialectKind.TSql`)

| Capability | Detail |
|------------|--------|
| Index DDL | `CREATE [UNIQUE] [NON]CLUSTERED INDEX … INCLUDE (…) WHERE <predicate> WITH (…) ON [filegroup]`, `DROP INDEX … ON t`, `ALTER INDEX … REBUILD/REORGANIZE` (executes the rebuild hook on directory tables since 2.3.24), filtered indexes (the predicate is recorded and a `UNIQUE` filter is enforced over the rows it selects only), `CREATE CLUSTERED INDEX` refused (the primary key is the one ordered index) |
| Index catalogue | `sys.indexes` in SQL Server's vocabulary (`index_id` 1 clustered key, 2.. nonclustered, 0 heap), `sys.index_columns` (`key_ordinal`, `is_included_column`), `sys.key_constraints`, `OBJECT_NAME`/`COL_NAME`, `EXEC sp_helpindex 't'` |
| Constraint DDL | `PRIMARY KEY [NON]CLUSTERED`, `UNIQUE [NON]CLUSTERED`, per-column `ASC`/`DESC`, declared `CONSTRAINT [name]`, trailing `WITH (…) ON [PRIMARY]` through the `CREATE INDEX` option allow-list |
| Script preamble | `SET NOCOUNT`/`ANSI_NULLS`/`QUOTED_IDENTIFIER`/`ANSI_PADDING`/`ANSI_WARNINGS`/`ARITHABORT`/`CONCAT_NULL_YIELDS_NULL`/`NUMERIC_ROUNDABORT`/`XACT_ABORT`/`STATISTICS IO|TIME`/`DATEFORMAT ymd` (the `OFF` spellings that would change an answer are refused), `USE [db]`, `SET IDENTITY_INSERT t ON|OFF` honoured per session (Msg 544/8101/8107 wording), `GO` batches, `BEGIN`/`COMMIT`/`ROLLBACK TRAN` |
| Query syntax | `TOP n`, `TOP (n)`, `TOP n PERCENT` (ceiling of percent × rows), `TOP n WITH TIES`, `TOP` in a subquery, `UPDATE`/`DELETE TOP (n)`, `SELECT … INTO` (CTAS; `INTO #temp` refused), `CROSS`/`OUTER APPLY`, `N'…'`, `OUTPUT INSERTED/DELETED`, `OFFSET … FETCH` |
| Hints | `WITH (NOLOCK)` and the legacy `(NOLOCK)` as no-ops; `UPDLOCK`/`XLOCK`/`HOLDLOCK`/`TABLOCK`/`TABLOCKX`/`PAGLOCK`/`SERIALIZABLE`/`READPAST`/`FORCESEEK`/`FORCESCAN`/`NOEXPAND` refused by name; `WITH (INDEX(ix))` validated; `OPTION (RECOMPILE | MAXDOP n | OPTIMIZE FOR (…) | HASH JOIN | … )` allow-list |
| Scalar functions | `LEN` (trailing blanks), `CHARINDEX`, `PATINDEX`, `STUFF`, `REPLICATE`, `SPACE`, `LEFT`/`RIGHT`, `DATALENGTH`, `QUOTENAME`, `ISNULL`, `CONVERT` + styles `120`/`126`/`112`/`23`/`101`, `TRY_CAST`/`TRY_CONVERT`, `DATEPART`/`DATENAME`, `DATEFROMPARTS`/`DATETIMEFROMPARTS`, `EOMONTH`, `ISDATE`, `DATEADD`/`DATEDIFF`, `GETDATE`, `SCOPE_IDENTITY`, `@@TRANCOUNT`/`@@ERROR`/`@@VERSION`/`@@SERVERNAME`/`@@SPID`/`@@IDENTITY`/`@@ROWCOUNT` |
| Differential probe | 90 cases in `tests/Probes/Tsql/` (indexes, DDL, query syntax, functions, error wording), every expectation read from a live SQL Server 2022 run; `TsqlDifferentialProbeTests` asserts them on directory and single-file, `scripts/run-tsql-probe.ps1` re-runs the corpus against a disposable SQL Server 2022 container |

## Core platform

| Package | Purpose | Key capabilities in v2.0 |
|---------|---------|--------------------------|
| `SharpCoreDB` | Embedded core engine | AES-256-GCM encryption, SQL engine, ACID + WAL, hash/B-tree/expression/partial indexes, FTS, SIMD optimization, columnar storage, zero-allocation reads, time-series, GraphRAG SQL, `OPTIONALLY` + `IS SOME`/`IS NONE` optional SQL |
| `SharpCoreDB.Server` | Network server runtime | gRPC-first (HTTP/2 + HTTP/3), REST, WebSocket, JWT/RBAC, optional mTLS, multi-database hosting, health/metrics, RLS |
| `SharpCoreDB.Client` | .NET client | ADO.NET-style commands/readers, async access, parameterized execution, server connectivity |

## Data access and framework integrations

| Package | Purpose | Key capabilities in v2.0 |
|---------|---------|--------------------------|
| `SharpCoreDB.Data.Provider` | ADO.NET provider | `DbConnection`/`DbCommand`/`DbDataReader`, transactions, parameterized queries; `DbProviderFactories.GetFactory("SharpCoreDB")` works on assembly load through a module initializer (#1218); v2.0 provider fast paths (span-based detection, `OPTIONALLY` check) |
| `SharpCoreDB.EntityFrameworkCore` | EF Core provider | Provider services, query translation, Guid/ULID keyed entities, native `Include` + filtered navigation queries and `AsSplitQuery()` for Guid keys (`Guid-Navigation-Support.md`), concurrency tokens (`IsConcurrencyToken()`) in UPDATE/DELETE predicates with `DbUpdateConcurrencyException` on zero affected rows (#1219), temporal period mappings — `HasPeriodStart`/`HasPeriodEnd`, `<table>_History`, `TemporalAll`/`TemporalAsOf` (`TemporalPeriodMappingTests`), migrations applied by `Database.Migrate()` (`SharpCoreDBHistoryRepository`, issue #1079; `EfCore11MigrationTests`) |
| `SharpCoreDB.Extensions` | Productivity extensions | Dapper helpers, health checks, optional FluentMigrator integration with the SQLite generator and processor registered by default (`AddSharpCoreDBFluentMigrator()`; #1221) |
| `SharpCoreDB.Provider.YesSql` | YesSql integration | Storage provider components for YesSql/Orchard-style patterns |
| `SharpCoreDB.Provider.Sync` | Dotmim.Sync provider | Sync adapter, tracking/tombstones, metadata/scope builders, SQL-to-CLR/`DbType` metadata mapping and primary-key completion from schema metadata (#1206, #1207), cloud/offline sync |
| `SharpCoreDB.Serilog.Sinks` | Logging sink | Batch-oriented structured logging into SharpCoreDB |

## Analytics, vector, graph, and GraphRAG

| Package | Purpose | Key capabilities in v2.0 |
|---------|---------|--------------------------|
| `SharpCoreDB.Analytics` | Analytics API (C#) — **not SQL functions** | 100+ aggregates, window functions, statistical analysis (`STDDEV`, `VARIANCE`, `PERCENTILE`, `CORRELATION`) through the package's C# API; measured 2026-12-15 the SQL engine does **not** evaluate `STDDEV(…)`/`OVER (…)` in a `SELECT` (see [`docs/analytics/README.md`](analytics/README.md)) |
| `SharpCoreDB.VectorSearch` | Vector retrieval | HNSW indexing, SIMD distance computations, quantization, sub-ms p50 at 10M+ vectors; a built index is persisted and restored on the next open (both storage layouts), so a restart does not rebuild the graph |
| `SharpCoreDB.Graph` | Graph traversal engine | BFS/DFS/bidirectional traversal, A* pathfinding, graph query helpers |
| `SharpCoreDB.Graph.Advanced` | Advanced graph analytics + GraphRAG | Community detection, centrality metrics, subgraph analysis, graph-aware ranking, DI-cached provider |

## Distributed and synchronization

| Package | Purpose | Key capabilities in v2.0 |
|---------|---------|--------------------------|
| `SharpCoreDB.Distributed` | Distributed runtime components | Multi-master replication, vector clocks, streaming replication, distributed transactions (2PC) |

## Event-driven optional architecture packages

| Package | Purpose | Key capabilities in v2.0 |
|---------|---------|--------------------------|
| `SharpCoreDB.EventSourcing` | Event persistence | Append-only streams, global ordered feed, snapshots, snapshot-aware loading, upcasting hooks; in-memory store validates null events and read windows (#1203) |
| `SharpCoreDB.Projections` | Read model projection scaffold | Projection registration/runners (names resolved from runtime `IProjection.Name`, #1204), durable checkpoints, background hosted execution, OTel metrics |
| `SharpCoreDB.CQRS` | Command/outbox scaffold | Command handlers/dispatchers, aggregate root base, in-memory/persistent outbox (payload-hash `MessageId` so same-tick events do not collide, #1200), shared retry-policy validation and dead-letter workflows (#1202) |

## Functional package family

| Package | Purpose | Key capabilities in v2.0 |
|---------|---------|--------------------------|
| `SharpCoreDB.Functional` | Functional façade | `Option<T>`, `Fin<T>`, `Seq<T>`, functional-first database APIs |
| `SharpCoreDB.Functional.Dapper` | Functional Dapper adapter | Functional wrappers over Dapper read/write/query patterns |
| `SharpCoreDB.Functional.EntityFrameworkCore` | Functional EF Core adapter | Functional wrappers over `DbContext` workflows |
| `SharpCoreDB.Functional.Linq2DB` | linq2db adapter | Compile-time safe LINQ + `Option<T>`/`Fin<T>`/`Seq<T>` railway patterns, `BulkCopyAsync`, ULID/GUID/DateTime mappings, low-overhead queries |

## Schema discovery and client metadata (v2.3 — issue #546)

| Surface | Contract |
|---------|----------|
| `IMetadataProvider` (embedded) | `GetTables()` → `TableInfo` with `PrimaryKeyColumns`, `UniqueConstraints`, `RowIdColumn`; `GetColumns()` → `ColumnInfo` with `IsPrimaryKey`, `IsUnique`, `IsAutoIncrement`, `IsNullable`, `DefaultValue`, `DefaultExpression`, `Collation`, `IsHidden`, and for computed/identity columns `IsGenerated`, `GenerationExpression`, `GeneratedStorage`, `IsIdentity`, `IdentityGeneration`, `IdentityStart`, `IdentityIncrement` (issue #874; also in `information_schema.columns`, gRPC `ColumnMetadata` 12–18 and `GetCreateTableScript`). Both storage layouts report through one projection. |
| `PRAGMA table_info(name)` | SQLite's row shape (`cid, name, type, notnull, dflt_value, pk`) on directory **and** single-file storage, quoted/bracketed/backticked, `PRAGMA table_info = name`, schema-qualified; unknown table → no rows. The values are what the CREATE TABLE text declares, as in SQLite: the declared type as written (`VARCHAR(20)`, empty when none), `notnull` for a declared NOT NULL only, the DEFAULT as written (`'x'`, `1 + 2`), a composite key's positions; a view answers too. |
| `PRAGMA index_list` / `index_info` / `foreign_key_list` | SQLite's rows and order on both layouts, the automatic `sqlite_autoindex_<table>_<n>` indexes of a PRIMARY KEY or UNIQUE constraint included. |
| Table-valued pragmas | `pragma_table_info('t')`, `pragma_index_list`, `pragma_index_info`, `pragma_foreign_key_list` in any SELECT, with a correlated argument too: `FROM sqlite_master m JOIN pragma_table_info(m.name) p`. |
| `sqlite_master` / `sqlite_schema` | A table of `type, name, tbl_name, rootpage, sql` read by the ordinary SELECT path (projection, WHERE, GROUP BY, joins), on both layouts and through ADO.NET. `sql` is each table's CREATE TABLE text as SQLite stores it, kept by ALTER TABLE and across a reopen; `rootpage` is 0. |
| `information_schema` | `tables`, `columns`, `schemata`, `indexes` plus the constraint views `table_constraints`, `key_column_usage`, `referential_constraints`, `constraint_column_usage`, `check_constraints` and the routine views `routines`/`parameters` (one row per procedure and per declared parameter, issue #658; a `sales.p` is listed in schema `sales` as `p`), and `sequences` (one row per `CREATE SEQUENCE` with `start_value`, `increment`, the `bigint` bounds and the SharpCoreDB extension `current_value`; a `sales.seq` reports `sequence_schema = sales`, issue #874). `indexes` lists the **declared** indexes (hash/B-tree/vector) from one reader (`IndexCatalog`) and they survive a reopen on both layouts; the engine's automatic per-column hash indexes are not reported, because a reopened handle could never reproduce them. Every view splits a schema-qualified name (`sales.orders` → `table_schema = sales`, `table_name = orders`; unqualified → `public`), and `schemata` also lists a schema a table name implies (issue #874). A name declared with `CONSTRAINT name` is reported for every kind (issue #874); unnamed constraints keep deterministic names: `PRIMARY_KEY:<table>`, `UNIQUE:<table>:<cols>`, `NOT_NULL:<table>:<col>`, `CHECK:<table>:<n>`, `FOREIGN_KEY:<table>:<col>:<ref>`. SQL may quote each part of a schema-qualified name on its own (`"sales"."orders"`, `[sales].[orders]`, `"my schema"."t"`) wherever a table is named (issue #874). |
| gRPC `GetSchema` | Tables, columns (+`ordinal`), `row_id_column`, `type`, `schema_name`, constraints (with a foreign key's target, referenced key and `ON UPDATE`/`ON DELETE`), indexes, an optional round-trip `create_table_script` and — with `include_procedures` — the stored procedures with their parameters (issue #658), and — with `include_sequences` — the sequences with their current value and a `CREATE SEQUENCE` script (issue #874), plus the database's `schemas` (issue #874); a session may only read its own database. Additive proto fields only. |
| REST `/api/v1/schema` | Same reader as the RPC; columns carry `name`, `type`, `nullable`, `isPrimaryKey`, `isUnique`, `isAutoIncrement`, `ordinal`, `defaultValue`, `defaultExpression`; `RestTableInfo.type`/`rowIdColumn`/`constraints`, `procedures` — with `?includeProcedures=true` — and `createTableScript` with `?includeScripts=true`. |
| ADO.NET `GetSchema` | Collections `Tables`, `Columns` (with the key identity flags), `Constraints`, `ForeignKeys`, `CheckConstraints`, `TableScripts`, `Views` and `Procedures`; each accepts a table-name restriction where it makes sense, and `MetaDataCollections` names all of them (issues #570, #658). The `Procedures` row carries `PARAMETER_COUNT` and a `PARAMETERS` column spelled the way `CREATE PROCEDURE` accepts it. |
| Views | A view is listed by `GetTables` with `Type = VIEW`, its columns are derived statically from its projection (never by executing it) and `information_schema.columns` answers the same list; `IMetadataProvider.GetViews()` carries the definition and the `MATERIALIZED` flag. A view **survives a reopen on both layouts**: the registry is persisted with the schema (`catalog` key in the directory metadata document, `sys:catalog` block in `.scdb`) and re-seeded lazily when the parser is created, so a read-only metadata handle pays nothing for it. Same for stored procedures (`CREATE/DROP PROCEDURE`, `EXEC`), which are per-database — they are no longer a process-wide registry. `MATERIALIZED` is a **declared** flag: the definition is re-executed per query, results are not cached and there is no `REFRESH`. Pinned by `ViewPersistenceTests`, `ProcedurePersistenceTests`, `MaterializedViewSemanticsTests` and `ProcedureMetadataTests` (procedures are reported by `IMetadataProvider.GetProcedures()` with their declared parameters, issue #658). |
| gRPC capability contract | `GrpcCapabilityContract` lists every RPC the proto declares with its state and every optional package with `overGrpc`/`overSql`; `supported_features` is generated from it, so the server cannot advertise a feature whose RPC answers `UNIMPLEMENTED`. Matrix: `docs/server/GRPC_CAPABILITY_MATRIX.md`; pinned by `GrpcCapabilityContractTests`. |
| Live activity (Operate, #573) | `GET /api/v1/management/activity` (admin) reports the queries in flight (session, database, user, bounded SQL preview, elapsed) and the transaction conflicts — a write that waited on another open transaction until the gate timed out, with the holder named when it can be identified. In-memory and bounded (last 50 conflicts); also exposed over gRPC as `GetActivity` (admin, `Permission.ViewDiagnostics`). Pinned by `ManagementActivityTests`, `GrpcCapabilityContractTests` and `RbacServiceTests`. |
| Query plan (EXPLAIN, #569) | `EXPLAIN <select>` returns a versioned JSON plan (`version`, `format`, `plan`); the same model over gRPC as the `Explain` RPC. Logical plan derived from the statement (operator tree: Project/Limit/Sort/Aggregate/Filter/Join/Scan); estimated/actual rows and cost are `null` in v1. Pinned by `QueryPlanExplainTests` and `GrpcCapabilityContractTests`. |
| Security audit stream (#576) | `rpc GetSecurityAudit` (admin) returns recent security events — RLS policy hits (filtered/denied), failed connections and grant/provisioning events — from the bounded store; the REST `tenant-security/audit` endpoint serves the same data. Retention = last N (default 10 000), drop-oldest backpressure. Pinned by `GrpcCapabilityContractTests` and `RbacServiceTests`. |
| Backups (Operate, #572/#612) | `POST /api/v1/backup/start?database=[&kind=full|differential|incremental][&baseId=]` (admin) flushes the engine and writes a backup under `<database root>/backups/<utc>-<kind>-<random>/` with a `manifest.json`; a **full** copies the database path, a **differential** stores the blocks changed since a named full, an **incremental** the blocks changed since the previous backup of any kind (`baseId` defaults to the newest). `GET /api/v1/backup/list` returns the manifests newest first (each with `baseId`), `POST /api/v1/backup/restore?database=&backupId=` restores any of them over the live database with validation and rollback, reconstructing a delta chain first. Also over gRPC: `StartBackup` (`kind`, `base_id`) / `ListBackups` / `RestoreBackup` (admin). Scheduled backups + retention are config-driven (`Server:Backups`, `DatabaseBackupSchedulerService`), and retention keeps every backup a retained one descends from. Pinned by `DatabaseBackupServiceTests`, `DatabaseBackupDifferentialTests`, `DatabaseBackupIncrementalTests`, `GrpcCapabilityContractTests` and `RbacServiceTests`. **Embedded** backups are separate and public since issue #660: `DatabaseFactory.CreateBackup` with `BackupMode.LogicalCopy` (schema as DDL, rows as SQL, catalogue replayed — either layout, either direction, a different target password) or `BackupMode.Snapshot` (a `.scdb` file copy under an exclusive handle, refused while the database is open and for a directory database; it re-keys the copy to the requested target password when different and reports its table and row counts). Both modes build at a temporary sibling path and move the target into place only when complete, so a failed or killed backup leaves no partial target; `BackupResult` reports `TablesCopied`/`RowsCopied`. Pinned by `EmbeddedBackupTests`. |
| PostgreSQL wire | `pg_constraint`, `pg_index`, `pg_indexes` and every `information_schema` view are answered by executing the engine's views, so no protocol describes a table differently: a schema-qualified object is in its schema (`sales.orders` → `table_schema = 'sales'`, `table_name = 'orders'`) in `columns` as in `tables`, `schemata` lists the schemas `pg_namespace` lists, and every `*_catalog` column names the session's database (`PgInformationSchemaSchemaTests`, `NpgsqlInformationSchemaSchemaTests`). Each result column is described and sent in PostgreSQL's type for it (`oid`, `name`, `int2`, `bool`, `"char"`, `int2vector`, `int2[]`; information_schema domains as `name`, `int4`, `varchar`), in text and binary, simple and extended protocol; an expression of unknown type stays text. Pinned by `NpgsqlCatalogToolTests` and `NpgsqlTypedCatalogTests`. |
| PostgreSQL wire: client tools | `SET`/`SHOW`/`RESET`/`DISCARD` (settings kept per connection, unsupported values refused), read-only connections and transactions (`default_transaction_read_only`, `BEGIN READ ONLY`, `SET TRANSACTION READ ONLY`; writes refused with 25006), `"public"."t"` names, `SELECT … FOR UPDATE`, `RETURNING`, untyped (`unknown`) parameters, `EXPLAIN` as text or `FORMAT JSON`, and `pg_database`. Casts (`::`) and `ILIKE` need the PostgreSQL dialect (`options='-c dialect=postgres'` or the database's `Dialect`). Pinned by `NpgsqlClientToolTests`. |
| PostgreSQL wire: sequences | `pg_sequences`, `pg_sequence` and the relkind `S` rows of `pg_class` list the engine's sequences with their schema (`pg_namespace` includes created and implied schemas), start, increment, `bigint` bounds and `last_value`, so pgAdmin, DBeaver and DB Deck show them. Identity columns are not sequence-backed: `pg_get_serial_sequence` is NULL. Pinned by `PgSequenceCatalogTests` and `NpgsqlSequenceCatalogTests`. |
| DDL | `CREATE TABLE … DEFAULT` (constants, folded constants, `CURRENT_TIMESTAMP`/`GETDATE`/`GETUTCDATE`/`NEWID`/`NEWSEQUENTIALID`) parsed, enforced and persisted on both layouts; column-level `REFERENCES`; `ALTER TABLE` ADD/DROP/RENAME COLUMN and `RENAME TO` persisted on both layouts, with existing rows rewritten under the new column set. `CHECK` constraints (column- and table-level) are parsed, **enforced** and persisted on both layouts — single-file storage keeps the column expression in the column entry's reserved tail and the table-level ones in its catalog block. `COLLATE LOCALE(…)` persists its culture too. Declared indexes (`CREATE [UNIQUE] INDEX`, `CREATE VECTOR INDEX`) are persisted on both layouts and survive a reopen; a `UNIQUE` index keeps rejecting duplicates on both — single-file storage has no index objects, so it enforces the index's column list through the table's unique-key sets and rebuilds them on open. Database users (`CreateUser`/`Login`, plus `UserExists`/`GetUsers`/`DeleteUser`/`ChangeUserPassword`) work on both layouts: `users.json` beside a directory database, a `sys:users` block inside a `.scdb` file. `ALTER TABLE t ALTER [COLUMN] c SET DEFAULT … / DROP DEFAULT` changes a column's default on both layouts and survives a reopen (`AnsiPhase4cTests`). `GENERATED {ALWAYS|BY DEFAULT} AS IDENTITY` columns are generated keys on both layouts (the `AUTOINCREMENT` mechanism in standard spelling, `AnsiPhase4eTests`). `UPDATE … SET col = DEFAULT` (also in `DO UPDATE SET` and `MERGE`) stores the column's default on both layouts: the next identity or auto value from the counter inserts use, the declared `DEFAULT`, or NULL (`UpdateSetDefaultTests`). Computed columns — `GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]` — are evaluated on every INSERT and UPDATE on both layouts and their expressions persist across a reopen (`AnsiPhase4gTests`); a statement that writes one is refused with SQLite's message, and an INSERT without a column list leaves them out of its implicit column list (`GeneratedColumnWriteTests`). `MERGE INTO target [alias] USING source [alias] ON condition WHEN [NOT] MATCHED [AND condition] THEN UPDATE SET … | DELETE | INSERT [(cols)] VALUES (…)` runs on both layouts — table or subquery source, scalar-evaluated conditions and action expressions over target and source columns, matched pairs decided before the first write, actions applied in a transaction (`AnsiPhase4hTests`). The declared ANSI SQL profile — Core areas and optional packages with status and pinned tests, open Core gaps named — lives in `CONFORMANCE.md` and is gated in CI by `ConformanceProfileTests`. Schemas work on both layouts — `CREATE SCHEMA [IF NOT EXISTS]`, `DROP SCHEMA [IF EXISTS] [CASCADE|RESTRICT]`, schema-qualified names `s1.t` in CREATE TABLE/INSERT/SELECT/UPDATE/DELETE/DROP TABLE, with the registry persisted across a reopen and listed in `information_schema.schemata` (`AnsiPhase4iTests`). Foreign keys are **enforced** on both layouts — `REFERENCES` / `FOREIGN KEY`, `ON DELETE`/`ON UPDATE` CASCADE / RESTRICT / NO ACTION / SET NULL, orphan INSERT rejection, recursive cascades with a depth guard (`AnsiPhase4jTests`); `DEFERRABLE` is accepted and checks run at statement time. Composite keys — `FOREIGN KEY (x, y) REFERENCES p (a, b)` — are checked and applied over all their columns on both layouts (a NULL in any key column references nothing, as SQLite's MATCH SIMPLE), single-file storage keeps foreign keys across a reopen in its catalog block, and a table another table references is not dropped on either layout (`SqliteDdlCompatibilityTests`). `REFERENCES p` with no column list references the parent's primary key, and foreign keys follow `ALTER TABLE … RENAME TO` / `RENAME COLUMN` of the parent or the child on both layouts (`SqliteNameAndReferenceTests`). `ALTER TABLE t ADD c …` takes the COLUMN keyword as optional and the type as optional, and refuses a column name already in use, case ignored, on both layouts; a quoted column name with a space, comma or parenthesis (`"a b" INT`) is one name in CREATE TABLE on both layouts. Transaction statements run as SQL on both layouts — `BEGIN`/`START TRANSACTION`, `COMMIT`, `ROLLBACK`, `SET TRANSACTION ISOLATION LEVEL …` (`AnsiPhase5Tests`); savepoints — `SAVEPOINT`, `RELEASE SAVEPOINT`, `ROLLBACK TO SAVEPOINT` — run inside an active transaction through per-layout snapshots (directory: the write-behind storage transaction buffers; single-file: table rows) with rollback/release, nesting and same-name shadowing (`AnsiPhase5SavepointTests`). Sequences work on both layouts — `CREATE SEQUENCE [START WITH n] [INCREMENT BY n]`, `DROP SEQUENCE`, and `NEXT VALUE FOR name` in scalar expressions, with the current value persisted across a reopen (`AnsiPhase4fTests`). Named table constraints (`CONSTRAINT name CHECK (…)`) keep and persist their names on both layouts (single-file storage no longer reads them as a `CONSTRAINT` column), and `ALTER TABLE … ADD [CONSTRAINT name] CHECK (…)` / `DROP CONSTRAINT [IF EXISTS] name` validate stored rows, enforce later writes and survive a reopen (`AnsiPhase4dTests`). `ALTER TABLE … ADD [CONSTRAINT name] UNIQUE | PRIMARY KEY | FOREIGN KEY …` validates the stored rows and then enforces the key as `CREATE TABLE` would (a keyless table's rows are rewritten under an added primary key), and `DROP CONSTRAINT [IF EXISTS] name [CASCADE]` drops those kinds by declared or deterministic name, refusing a key another table references unless `CASCADE`, with PostgreSQL's messages, identically on both layouts and across a reopen (`AlterTableKeyConstraintTests`). Pinned by `TableCheckConstraintTests`, `ConstraintPersistenceTests`, `IndexPersistenceTests`, `SingleFileUniqueIndexTests`, `SingleFileUserStoreTests`, `VectorArtifactPersistenceTests` and `VectorIndexPersistenceTests`. A vector index is stored as **data**, not only as its definition: the built graph is serialized into an artifact with a SHA-256 fingerprint of the vector column, written beside a directory database (`vec_<table>_<column>.bin`) or into a `sys:vec:<table>.<column>` block of a `.scdb` file, restored on open, and discarded when the vectors have changed since the build. |
| Paging and ordering | `LIMIT n`, `LIMIT n OFFSET m`, `LIMIT m, n`, `LIMIT -1 OFFSET m`, `LIMIT 0`; a bare `OFFSET` is rejected (SQLite's syntax error) rather than ignored; `ORDER BY` reads the whole list — direction, expressions, aliases, ordinals, `COLLATE`, `NULLS FIRST|LAST`, quoted identifiers; clause keywords are matched case-insensitively. |

## Server mode (2.3.2 – 2.3.6)

| Surface | Contract |
|---------|----------|
| gRPC transactions | `BeginTransaction` is logical — two sessions can begin concurrently. In `SingleWriter` mode the first write takes the database's single storage transaction (per-database `DatabaseTransactionGate`); `CommitTransaction` persists it, `RollbackTransaction` discards it, and every other statement serializes behind the owner (bounded 10 s, then `TransactionBusy`/SQLSTATE `55P03`) so it never sees uncommitted rows (#560, #564 slice 1). In `MultiWriter` mode (directory layout) each session's transaction is its own `IMvccTransaction` on the MVCC store with snapshot reads and per-row first-committer-wins conflicts (`MvccWriteConflictException`, gRPC `Aborted`, SQLSTATE `40001`; #917). |
| Session removal | a session that ends — `Disconnect`, 30-minute expiry, quota cleanup or REST — rolls back its active storage transaction before it is dropped (`SessionManager.RemoveSessionAsync`). An abandoned client no longer leaves the database in batch mode for the life of the process (#563, 2.3.5). A graceful close sends `Disconnect` first, so the transaction is released immediately (#566, 2.3.6). |
| Session reaping | `SessionReaperService` runs `CleanupExpiredSessionsAsync` every minute against the 30-minute session timeout, so the expiry path is actually scheduled (#563, 2.3.5). |
| Catalog over gRPC | `sqlite_master`/`sqlite_schema` answered from the engine metadata, honouring the SELECT projection and `ORDER BY`, with real `CREATE` DDL (#558). |
| Result shape | zero-row results still carry their projection (#554); column metadata reports real types (#556); `rowsAffected` is the engine's own count (#557). The REST surface resolves the same projection through `QueryResultColumns` (2026-12-09), including correct ordinals. |
| Client schema | `SharpCoreDBConnection.GetSchemaAsync` calls the `GetSchema` RPC with the session's own token (#559), forwarding `includeCreateTableScript` and `includeProcedures` (#574, #658). |
| Client backups | `SharpCoreDBConnection.ListBackupsAsync`/`StartBackupAsync`/`RestoreBackupAsync`/`VerifyBackupAsync` wrap the server's backup RPCs over the connection's own channel and token (#659): typed `BackupKind`/`BackupDescriptor`/`RestoreOutcome`, the differential `baseId` rule enforced locally, one documented `BackupPermissionException` for the administrator-only refusal, and `BackupIntegrityException` when verification reports `ChecksumVerified=false` or a requested test restore is not validated (#1212). `BackupKindNames.Parse` rejects unknown non-empty wire kinds with `ArgumentException`; server list responses keep an unknown wire kind in `RawKind` and display it as `Full` (#1213). Pinned by `BackupClientTests`. |
| Observability | `GetServerInfo`, `GetMetrics`, `GetActivity`, `Explain` and `GetSecurityAudit` implemented; no RPC answers `UNIMPLEMENTED` (#555, #569, #573, #576). |
| Backups | `StartBackup`/`ListBackups`/`RestoreBackup` over gRPC and REST `/api/v1/backup*`, full + incremental + differential, restorable as a chain, scheduled with retention (#572, #612 — since 2.3.7). |
| Hardening (since 2.3.7) | a configured `AllowedDatabases` scope is authoritative; `/api/v1/schema` and `/api/v1/databases` require the same two-layer authorization as a read; per-principal login lockout (`429` + `Retry-After`); constant-time password comparison; request limits shared by REST and gRPC (1 MiB statement, 1 000 statements / 4 MiB batch); health payloads carry an error code, never exception text; one resolver (`LogText.OneLine`) for every request-derived log value. |
| Release gate | `tools/SharpCoreDB.ServerProbe` exercises a published image with only the client stack, wired into `docker-publish.yml` (#553); a nightly workflow probes `sharpcoredb-server:latest` (2.3.6). |

## Quality and compatibility summary

- **10 966 core tests / 0 failures / 0 errors / 1 skipped** through the CI filter on `master` (2026-12-30, 2.3.23 line)
- **Native AOT smoke test** publishes and runs successfully (CREATE/INSERT/query/StructRow/reopen, exit 0)
- 2.x is **drop-in backward compatible** with 1.9.x — no public API breaking changes; 2.3.x add
  members and proto fields, they remove none
- **.NET 11 / C# 15 is the `master` line (2.3.24)**; .NET 10 / C# 14 is the parked v2.0.x line on `release/v2.0`
- **A studio consumes it end to end:** SCDMS pins the 2.3.x packages and every contract it advertises is verified —
  see [`SCDMS.md`](SCDMS.md)

## Related docs

- `INDEX.md`
- `manual/README.md` — full manual
- `manual/performance.md` — performance guide
- `../README.md`

