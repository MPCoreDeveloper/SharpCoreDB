# 2. Feature Overview

> Everything SharpCoreDB ships in v2.3.24, organized by area. Each item links to the deep-dive docs.

---

## 2.1 Core Engine (`SharpCoreDB`)

| Feature | Description | Docs |
|---------|-------------|------|
| Directory & single-file storage | `DirectoryStorageProvider` (default) and `.scdb` single-file (block-based, compressed metadata) | [`docs/storage/README.md`](../storage/README.md) |
| Append-only engine | Highest-throughput sequential writes for bulk loads | [`docs/storage/STORAGE_MODE_GUIDANCE.md`](../storage/STORAGE_MODE_GUIDANCE.md) |
| Page-based engine | In-place updates for OLTP workloads | same |
| DELETE slot reuse (opt-in) | `DatabaseConfig.EnableSlotReuse` recycles exact-size deleted append-only slots with no on-disk format change (default off) | [`docs/performance/SPEC026_SLOT_REUSE_PAGEBASED_VERDICT.md`](../performance/SPEC026_SLOT_REUSE_PAGEBASED_VERDICT.md) |
| Automatic maintenance (opt-in) | `AutoVacuum`/`AutoVacuumMode`/`FragmentationThreshold` after a durable flush, guarded full/incremental VACUUM, crash recovery, `AdaptiveIndexManager` maintenance plans | [`docs/scdb/PRODUCTION_GUIDE.md`](../scdb/PRODUCTION_GUIDE.md) |
| Columnar storage | SIMD-accelerated analytics, per-table `STORAGE = COLUMNAR` | [`docs/analytics/README.md`](../analytics/README.md) |
| ACID + WAL | Transactions, crash recovery, group-commit WAL, batched durability | [`docs/storage/README.md`](../storage/README.md) |
| AES-256-GCM encryption | Encrypted metadata + data; encrypted single-file or per-record at rest | [`docs/storage/README.md`](../storage/README.md) |
| ULID primary keys | Auto-generated sortable IDs (`_rowid` support, SQLite-style) | [`docs/features/AUTO_ROWID.md`](../features/AUTO_ROWID.md) |
| Collation | `BINARY`, `NOCASE`, `RTRIM`, `UNICODE_CI`, `LOCALE("xx_XX")` | [`docs/collation/COLLATION_GUIDE.md`](../collation/COLLATION_GUIDE.md) |

## 2.2 Data Modeling

- **Data types:** `TEXT`, `INTEGER`, `LONG`, `REAL`, `DECIMAL`, `BOOLEAN`, `DATETIME`, `GUID`, `ULID`, `BLOB`, `ROWREF`
- **Constraints:** `PRIMARY KEY`, `FOREIGN KEY`, `UNIQUE`, `NOT NULL`, `CHECK`, `DEFAULT`
- **Auto-increment** counters persisted across restarts; **auto-ULID** and **auto-GUID** columns
- **Internal `_rowid`** (SQLite-compatible hidden column) for tables without an explicit PK

See [Data Modeling](data-modeling.md) and [`docs/serialization/README.md`](../serialization/README.md).

## 2.3 Querying (SQL)

- Full DML + DDL: `SELECT`, `INSERT` (multi-row, `INSERT … SELECT`), `UPDATE`, `DELETE`, `CREATE/DROP TABLE/INDEX/VIEW/TRIGGER/PROCEDURE`
  — **upserts are supported**: `INSERT … ON CONFLICT … DO UPDATE` / `DO NOTHING`, `INSERT OR IGNORE` and
  `INSERT OR REPLACE` (see [Querying](query.md) §6.5 and `CONFORMANCE.md`); inside `ExecuteBatchSQL` the single-file
  batch path honours `ON CONFLICT` as well since issue #1059
- `WHERE` with `=, <>, >, <, >=, <=, IN, NOT IN, BETWEEN, LIKE, GLOB, REGEXP`, `AND/OR`, `NOT <comparison>`, `IS NULL`
- **ORDER BY, LIMIT, OFFSET, DISTINCT**, `COLLATE` clauses
- **SQL aggregates:** `COUNT`, `SUM`, `AVG`, `MIN`, `MAX`, `GROUP_CONCAT` / `STRING_AGG` (with the in-aggregate
  `ORDER BY`) with `GROUP BY` / `HAVING`, and **window functions** (`ROW_NUMBER`, `RANK`, `LAG`/`LEAD`, frames, named
  `WINDOW`; `CONFORMANCE.md` T611); the 100+ statistical aggregates — `STDDEV`, `VARIANCE`, `PERCENTILE`,
  `CORRELATION` — are the **`SharpCoreDB.Analytics` C# API**, not SQL; see [Querying](query.md) §6.3
- **Joins** (INNER/LEFT/RIGHT/FULL/CROSS), **subqueries** (derived tables, a correlated scalar subquery, recursive CTEs
  with `WITH RECURSIVE`), **set operations** (`UNION`, `UNION ALL`, `INTERSECT`, `EXCEPT`)
- **Parameterized queries** via `@name`, `:name`, or positional `?` placeholders

[`docs/internals/OPTIMIZER_GUIDE.md`](../internals/OPTIMIZER_GUIDE.md).

## 2.4 Indexing

- **Hash index** — O(1) point lookups; the v2.0 fast path uses it for zero-allocation reads
- **B-tree index** — range scans, `BETWEEN`, `ORDER BY` optimization
- **Expression index**, **partial index**, **unique index**
- **Adaptive index manager** — picks hash vs B-tree based on query shape
- **`ALTER INDEX … REBUILD | REORGANIZE`** — executes the rebuild hook on directory tables (2.3.24)

See [Indexing](indexing.md) and [`docs/internals/OPTIMIZER_ARCHITECTURE.md`](../internals/OPTIMIZER_ARCHITECTURE.md).

## 2.5 Analytics & Vector (`SharpCoreDB`, `SharpCoreDB.Analytics`, `SharpCoreDB.VectorSearch`)

- **Columnar SIMD analytics** — SUM/AVG/MIN/MAX on millions of rows in milliseconds
  (`Vector128/256/512`, AVX2/AVX-512/NEON with scalar fallback)
- **Vector search** — HNSW index, SIMD distance kernels, 10M+ vector workloads
- **Quantized SIMD kernels (2.3.24)** — `QuantizedDotProduct` int8/uint8 dot products (AVX-VNNI/AVX-512 VNNI/ARM64 SVE2) and SVE2/NEON binary Hamming kernels ([SIMD VNNI/SVE2](../performance/SIMD_VNNI_SVE2.md))
- **GraphRAG** — community detection (Louvain, LPA), centrality (degree/betweenness/eigenvector),
  subgraph analysis, hybrid graph + vector retrieval
- **Graph traversal** — BFS, DFS, bidirectional, A* pathfinding

See [SIMD & Vector Engine](simd-vector.md), [`docs/Vectors/README.md`](../Vectors/README.md),
[`docs/graphrag/00_START_HERE.md`](../graphrag/00_START_HERE.md).

## 2.6 Time-Series

- Bucketed storage (`BucketManager`), hot/cold tiering + archival, retention policies
- `Gorilla`/`XOR`/`Delta-of-Delta` compression codecs, downsampling engine, time-range pushdown

See [`docs/features/README.md`](../features/README.md) and `src/SharpCoreDB/TimeSeries/`.

## 2.7 Server Mode (`SharpCoreDB.Server`)

- gRPC over HTTP/2 + HTTP/3, REST, binary TCP, WebSocket streaming
- JWT + optional mTLS, RBAC (Admin/Writer/Reader), rate limiting, connection pooling
- Multitenancy, system databases (`master`, `msdb`, `tempdb`), Prometheus metrics, health checks
- Optional change notifications (2.3.24) — commit-time gRPC streaming, HTTPS WebSocket and PostgreSQL-wire `scdb_changes_<table>` NOTIFY subscriptions with filters, resume tokens and backpressure ([`server/CHANGE_NOTIFICATIONS.md`](../server/CHANGE_NOTIFICATIONS.md))
- Optional cross-node fan-out (2.3.24) — TLS peer-to-peer change propagation with origin/commit-sequence de-duplication ([`server/CROSS_NODE_FAN_OUT.md`](../server/CROSS_NODE_FAN_OUT.md))
- Deployable as Docker container, Windows service, systemd, launchd

See [Server Mode](server.md) and [`docs/server/README.md`](../server/README.md).

## 2.8 Providers & Ecosystem

- **ADO.NET** (`SharpCoreDB.Data.Provider`) — `DbConnection`/`DbCommand`/`DbDataReader`
- **EF Core** (`SharpCoreDB.EntityFrameworkCore`) — full provider with Guid/ULID key support
- **Dapper / EF Core / linq2db functional adapters** — `Option<T>`, `Fin<T>`, `Seq<T>`
- **YesSql / OrchardCore** provider
- **Dotmim.Sync** bidirectional sync provider
- **EventSourcing, Projections, CQRS, Distributed** architecture packages
- **Change-feed bridge (2.3.24)** — EventSourcing/Projections adapters consume the server change feed with persistent checkpoints and projection catch-up/rebuild ([`cqrs/CHANGE_FEED_BRIDGE.md`](../cqrs/CHANGE_FEED_BRIDGE.md))

See [Providers & Adapters](providers.md) and [Architecture Packages](ecosystem.md).

## 2.9 Performance (v2.3.24 provisional fair-PK headline)

Fair-PK comparative harness, product-default **encrypted** arm vs same-run SQLite, warm-up + median of three
16-rep runs on a **NOISY ARM64 box** (paired medians, provisional; ranges and caveats in the
[Performance Guide](performance.md) §7.1/§7.14):

| Workload | Result |
|----------|--------|
| INSERT | **1.14x SQLite** (836,740 vs 744,521 ops/s) |
| READ | **1.04x SQLite** (624,367 vs 623,029 ops/s) |
| UPDATE | **1.09x SQLite** (1,548,946 vs 1,487,895 ops/s) |
| DELETE | **1.79x SQLite** (3,295,544 vs 1,881,467 ops/s) |

These are provisional same-run paired ratios, not a QUIET-box baseline; the historical v2.0/v2.1 numbers
remain in the Performance Guide §7.1.1 and the dated benchmark reports. Spec 019 also lifted parameterized
UPDATE ~470 → ~37k ops/s, parameterized DELETE ~3.4k → ~43.6k ops/s, deleted-key point reads ~387 ms → ~2.4 ms
and mixed 70R/20U/10D 0.0039x → 0.1687x SQLite provisionally. Full details + how to get these numbers:
**[Performance Guide](performance.md)**.
