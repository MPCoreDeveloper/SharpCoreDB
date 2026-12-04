# SharpCoreDB Feature Matrix (2.3.1)

> Consolidated feature coverage by package, current for **2.3.1** (`master`, net11.0 / C# 15 preview);
> the v2.0.x record is the parked net10.0 / C# 14 line on `release/v2.0`.
> Status at 2.3.1 (2026-12-04): core suite **3 153 / 0 failed / 1 skipped**, server integration
> **219 / 0 / 0**, `SharpCoreDB.CI.slnf` **0 errors** · Native AOT smoke verified (exit 0).
>
> **What is new since 2.1.0:** schema discovery for clients (issue #546 — key identity, `PRAGMA table_info`,
> `information_schema` constraint views, gRPC `GetSchema`, REST `/schema`), `CREATE TABLE … DEFAULT` persisted
> on both layouts, single-file `ALTER TABLE` persistence, the manifest-v2 / sealed-artifact round, and the
> 2.2.x dependency + SQLite-expression-parity releases. See
> [`CHANGELOG.md`](CHANGELOG.md) › `[2.2.0]`, `[2.2.1]`, `[2.3.0]`, `[2.3.1]`.
>
> ⚠️ **Single-file mode SQL limitations**: `.scdb` single-file mode does **not** support JOIN,
> GROUP BY, subqueries, aggregates, DELETE without WHERE, and other advanced SQL. Full matrix:
> [`docs/storage/SINGLE_FILE_SQL_LIMITATIONS.md`](storage/SINGLE_FILE_SQL_LIMITATIONS.md).

## Performance (v2.0 headline — ops/sec, two-run range)

| Operation | SharpCoreDB v2.0 | SQLite | LiteDB |
|-----------|-----------------:|-------:|-------:|
| READ — Direct / StructRow | **70–126K** | 87–97K | 14–16K |
| READ — SQL | 51–59K | 87–97K | 14–16K |
| INSERT (batch) | 91–133K | 145–150K | 66–77K |
| UPDATE (batch) | 41–59K | 241–296K | 10–11K |
| DELETE (batch) | 30–142K | 320–367K | 13–14K |
| Columnar `GROUP BY` SUM (10M rows) | **~2 ms** | ~1,300 ms | n/a |

> ✅ Point reads beat SQLite · every CRUD op beats LiteDB · analytics 100s of x faster than SQLite.
> Full analysis: [`docs/manual/performance.md`](manual/performance.md)

## v2.0 engine fast paths

| Capability | Detail |
|------------|--------|
| `ExecuteQueryStruct(sql, params)` | First-class zero-allocation struct-row SQL reads + cached `VariableLengthSchema` |
| `FindByPrimaryKey` / `FindByIndex` | No-SQL direct point reads (Direct API tier) |
| `SimpleSelectPlan` | Zero-reparse SELECT fast path for `SELECT … WHERE key = @p` plans |
| `NormalizeSql` (regex-free) | Allocation short-circuit for query-plan-cache key generation |
| Compiled regexes | Batch UPDATE/DELETE parsing, provider fast paths |
| SIMD numeric WHERE | `Vector<T>` batch filters for Integer/Long columns |
| Keyed `HashIndex.Add/Remove` | No full row copies on index maintenance |
| `LookupPositionsUnsafe` | No-copy position lookup with explicit write-lock contract |
| Cached `IGraphRagProvider` DI | No per-call `GetService` in `GetSharedSqlParser` |
| Removed hot-path debug I/O | No stray `D:\*.log` writes on SELECT/execute/transaction/INSERT |
| Native AOT readiness | AOT-safe `TypeConverter`, `Option<T>` reader, source-gen DTOs/JSON (`tools/SharpCoreDB.AotSmoke`) |

## Core platform

| Package | Purpose | Key capabilities in v2.0 |
|---------|---------|--------------------------|
| `SharpCoreDB` | Embedded core engine | AES-256-GCM encryption, SQL engine, ACID + WAL, hash/B-tree/expression/partial indexes, FTS, SIMD optimization, columnar storage, zero-allocation reads, time-series, GraphRAG SQL, `OPTIONALLY` + `IS SOME`/`IS NONE` optional SQL |
| `SharpCoreDB.Server` | Network server runtime | gRPC-first (HTTP/2 + HTTP/3), REST, WebSocket, JWT/RBAC, optional mTLS, multi-database hosting, health/metrics, RLS |
| `SharpCoreDB.Client` | .NET client | ADO.NET-style commands/readers, async access, parameterized execution, server connectivity |

## Data access and framework integrations

| Package | Purpose | Key capabilities in v2.0 |
|---------|---------|--------------------------|
| `SharpCoreDB.Data.Provider` | ADO.NET provider | `DbConnection`/`DbCommand`/`DbDataReader`, transactions, parameterized queries; v2.0 provider fast paths (span-based detection, `OPTIONALLY` check) |
| `SharpCoreDB.EntityFrameworkCore` | EF Core provider | Provider services, query translation, Guid/ULID keyed entities, reliable two-query relationship materialization |
| `SharpCoreDB.Extensions` | Productivity extensions | Dapper helpers, health checks, optional FluentMigrator integration |
| `SharpCoreDB.Provider.YesSql` | YesSql integration | Storage provider components for YesSql/Orchard-style patterns |
| `SharpCoreDB.Provider.Sync` | Dotmim.Sync provider | Sync adapter, tracking/tombstones, metadata/scope builders, cloud/offline sync |
| `SharpCoreDB.Serilog.Sinks` | Logging sink | Batch-oriented structured logging into SharpCoreDB |

## Analytics, vector, graph, and GraphRAG

| Package | Purpose | Key capabilities in v2.0 |
|---------|---------|--------------------------|
| `SharpCoreDB.Analytics` | Analytical SQL extension | 100+ aggregates, window functions, statistical analysis (`STDDEV`, `VARIANCE`, `PERCENTILE`, `CORRELATION`) |
| `SharpCoreDB.VectorSearch` | Vector retrieval | HNSW indexing, SIMD distance computations, quantization, sub-ms p50 at 10M+ vectors |
| `SharpCoreDB.Graph` | Graph traversal engine | BFS/DFS/bidirectional traversal, A* pathfinding, graph query helpers |
| `SharpCoreDB.Graph.Advanced` | Advanced graph analytics + GraphRAG | Community detection, centrality metrics, subgraph analysis, graph-aware ranking, DI-cached provider |

## Distributed and synchronization

| Package | Purpose | Key capabilities in v2.0 |
|---------|---------|--------------------------|
| `SharpCoreDB.Distributed` | Distributed runtime components | Multi-master replication, vector clocks, streaming replication, distributed transactions (2PC) |

## Event-driven optional architecture packages

| Package | Purpose | Key capabilities in v2.0 |
|---------|---------|--------------------------|
| `SharpCoreDB.EventSourcing` | Event persistence | Append-only streams, global ordered feed, snapshots, snapshot-aware loading, upcasting hooks |
| `SharpCoreDB.Projections` | Read model projection scaffold | Projection registration/runners, durable checkpoints, background hosted execution, OTel metrics |
| `SharpCoreDB.CQRS` | Command/outbox scaffold | Command handlers/dispatchers, aggregate root base, in-memory/persistent outbox, retry/dead-letter workflows |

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
| `IMetadataProvider` (embedded) | `GetTables()` → `TableInfo` with `PrimaryKeyColumns`, `UniqueConstraints`, `RowIdColumn`; `GetColumns()` → `ColumnInfo` with `IsPrimaryKey`, `IsUnique`, `IsAutoIncrement`, `IsNullable`, `DefaultValue`, `DefaultExpression`, `Collation`, `IsHidden`. Both storage layouts report through one projection. |
| `PRAGMA table_info(name)` | SQLite's row shape (`cid, name, type, notnull, dflt_value, pk`) on directory **and** single-file storage, quoted/bracketed/backticked, `PRAGMA table_info = name`, schema-qualified; unknown table → no rows. |
| `information_schema` | `tables`, `columns`, `schemata`, `indexes` plus the constraint views `table_constraints`, `key_column_usage`, `referential_constraints`, `constraint_column_usage`, `check_constraints`. Deterministic names: `PRIMARY_KEY:<table>`, `UNIQUE:<table>:<cols>`, `NOT_NULL:<table>:<col>`, `CHECK:<table>:<n>`, `FOREIGN_KEY:<table>:<col>:<ref>`. |
| gRPC `GetSchema` | Tables, columns (+`ordinal`), `row_id_column`, constraints and indexes; a session may only read its own database. Additive proto fields only. |
| REST `/api/v1/schema` | Same reader as the RPC; columns carry `name`, `type`, `nullable`, `isPrimaryKey`, `isUnique`, `isAutoIncrement`, `ordinal`; `RestTableInfo.rowIdColumn`. |
| PostgreSQL wire | `pg_constraint`, `pg_index`, `pg_indexes` and the five `information_schema` constraint views are answered by executing the engine's views, so no protocol describes a table differently. |
| DDL | `CREATE TABLE … DEFAULT` (constants, folded constants, `CURRENT_TIMESTAMP`/`GETDATE`/`GETUTCDATE`/`NEWID`/`NEWSEQUENTIALID`) parsed, enforced and persisted on both layouts; column-level `REFERENCES`; `ALTER TABLE` ADD/DROP/RENAME COLUMN and `RENAME TO` persisted on both layouts, with existing rows rewritten under the new column set. |
| Paging and ordering | `LIMIT n`, `LIMIT n OFFSET m`, `LIMIT m, n`, `LIMIT -1 OFFSET m`, `LIMIT 0`; a bare `OFFSET` is rejected (SQLite's syntax error) rather than ignored; `ORDER BY` reads the whole list — direction, expressions, aliases, ordinals, `COLLATE`, `NULLS FIRST|LAST`, quoted identifiers; clause keywords are matched case-insensitively. |

## Quality and compatibility summary

- **3,153 core tests / 0 failures / 1 skipped** at 2.3.1 (server integration 219 / 0 / 0; 17 test projects in total)
- **Native AOT smoke test** publishes and runs successfully (CREATE/INSERT/query/StructRow/reopen, exit 0)
- 2.x is **drop-in backward compatible** with 1.9.x — no public API breaking changes; 2.3.0/2.3.1 add
  members and proto fields, they remove none
- **.NET 11 / C# 15 is the `master` line (2.3.1)**; .NET 10 / C# 14 is the parked v2.0.x line on `release/v2.0`

## Related docs

- `INDEX.md`
- `manual/README.md` — full manual
- `manual/performance.md` — performance guide
- `../README.md`

