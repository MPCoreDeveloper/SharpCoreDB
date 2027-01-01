# gRPC capability matrix (state 2026-12-05, issue #575)

What a network client can actually call, and where an optional package is callable. The single source of truth is
`src/SharpCoreDB.Server.Core/GrpcCapabilityContract.cs`; this page is its documentation and
`GrpcCapabilityContractTests` enforces both halves — every RPC the proto declares must be listed, and every RPC must
answer the way it is listed here.

Why it exists: the server advertised `Analytics` and `Graph` in `ConnectResponse.supported_features` while
`ExecuteAnalytics`, `GraphTraverse` and `GraphShortestPath` answered `UNIMPLEMENTED`, so a studio could not label a
feature "remote" or "local only" honestly (SCDMS ADR-0004, the capability contract).

## RPCs

`Proto` = declared in `sharpcoredb.proto`. **Status** is what this build answers, not what the protocol allows.

| RPC | Status | Reach the capability instead with |
|---|---|---|
| `Connect` | ✅ implemented | — |
| `Disconnect` | ✅ implemented | — |
| `Ping` | ✅ implemented | — |
| `ExecuteQuery` | ✅ implemented | — |
| `ExecuteNonQuery` | ✅ implemented | also the path for all DDL |
| `ExecuteBatch` | ⛔ `UNIMPLEMENTED` | separate `ExecuteNonQuery` calls, or one script |
| `PrepareStatement` | ⛔ `UNIMPLEMENTED` | parameterised `ExecuteQuery`/`ExecuteNonQuery` (the engine prepares internally) |
| `ExecutePrepared` | ⛔ `UNIMPLEMENTED` | re-issue the parameterised statement |
| `ClosePrepared` | ⛔ `UNIMPLEMENTED` | nothing to close |
| `BeginTransaction` / `CommitTransaction` / `RollbackTransaction` | ✅ implemented | `SingleWriter`: logical begin with one storage transaction at a time (gate wait 10 s → `TransactionBusy`/`55P03`; #560, #563, #564); `MultiWriter` (directory layout): per-session MVCC transactions with row conflicts (`40001`; #917) |
| `VectorSearch` | ✅ implemented | — |
| `VectorSearchBatch` | ⛔ `UNIMPLEMENTED` | one `VectorSearch` per query |
| `GetSchema` | ✅ implemented | tables, columns, constraints (with foreign-key detail) and indexes; opt-in round-trip script (#574) |
| `CreateTable` / `AlterTable` / `DropTable` | ⛔ `UNIMPLEMENTED` | `ExecuteNonQuery` with the DDL |
| `CreateIndex` / `DropIndex` | ⛔ `UNIMPLEMENTED` | `ExecuteNonQuery` with the DDL |
| `GraphTraverse` / `GraphShortestPath` | ⛔ `UNIMPLEMENTED` | local-only: `SharpCoreDB.Graph` is not exposed over gRPC |
| `ExecuteAnalytics` | ⛔ `UNIMPLEMENTED` | SQL aggregates/window functions through `ExecuteQuery` |
| `HealthCheck` | ✅ implemented | — |
| `GetServerInfo` | ✅ implemented | `supported_features`, statistics and the database list |
| `GetMetrics` | ✅ implemented | — |
| `GetActivity` | ✅ implemented | live activity snapshot (active queries + transaction conflicts); administrator only, mirrors `GET /api/v1/management/activity` (#573) |
| `Explain` | ✅ implemented | versioned JSON query plan (v1); the same model as SQL `EXPLAIN` (#569) |
| `GetSecurityAudit` | ✅ implemented | recent security audit events (RLS hits, failed auth, grant changes); administrator only (#576) |
| `StartBackup` | ✅ implemented | take a full backup of a hosted database; administrator only (#572) |
| `ListBackups` | ✅ implemented | list backups newest first; administrator only (#572) |
| `RestoreBackup` | ✅ implemented | restore a full backup over the live database; administrator only (#572); verifies the payload checksum first (audit #10) |
| `VerifyBackup` | ✅ implemented | verify a backup's payload SHA-256 and (unless `skip_test_restore`) test-restore it to a temp path; administrator only (audit #10) |
| `Subscribe` / `SubscribeChanges` | ✅ implemented | server-streaming change notifications for a table or `SELECT` query; requires `Notifications:Enabled=true`, Read/RBAC permission and an authenticated session (`docs/server/CHANGE_NOTIFICATIONS.md`, #1230) |
| `Unsubscribe` | ✅ implemented | remove a subscription owned by the session; requires Read/RBAC permission (#1230) |

An unimplemented RPC answers gRPC `UNIMPLEMENTED` with the method name — it never silently returns an empty result, so
a client can branch on it.

## Optional packages

| Package | Over gRPC | Over SQL | Caveat |
|---|---|---|---|
| `SharpCoreDB.Analytics` | local-only | aggregates/window functions (`AVG`, `STDDEV`, `PERCENTILE`, `ROW_NUMBER`, …) | `ExecuteAnalytics` is `UNIMPLEMENTED`; the SQL surface covers the same functions |
| `SharpCoreDB.VectorSearch` | `VectorSearch` RPC | `CREATE VECTOR INDEX` + SQL | single searches only (`VectorSearchBatch` is `UNIMPLEMENTED`) |
| `SharpCoreDB.Graph` | local-only | graph tables are SELECT-able | `GraphTraverse`/`GraphShortestPath` are `UNIMPLEMENTED` |
| `SharpCoreDB.Graph.Advanced` | local-only | graph tables are SELECT-able | community detection and centrality run in-process |
| `SharpCoreDB.Search` | local-only | none — the core parser does not implement `MATCH … AGAINST`, and since 2026-12-09 it refuses the clause instead of silently matching every row | no dedicated RPC |
| `SharpCoreDB.HybridSearch` | local-only (vector leg via `VectorSearch`) | the vector leg through SQL | fusion/routing options are not exposed over gRPC |
| Time-series | local-only | the time-series tables are ordinary tables | archival/tiering controls are in-process only |

## Advertised features

`ConnectResponse.supported_features` and `ServerInfoResponse.supported_features` both come from
`GrpcCapabilityContract.SupportedFeatures`:

```
SQL, Transactions, VectorSearch, Schema, Monitoring, RBAC
```

A feature is only advertised when the matching RPC answers — that is what the contract test asserts, and it is why
`Analytics`, `Graph` and `PreparedStatements` are **not** in the list.

## Other protocols

| Protocol | Status |
|---|---|
| gRPC over HTTPS (HTTP/2, optional HTTP/3) | flagship; the matrix above |
| Binary TCP | handshake, query, non-query and DDL |
| REST (`/api/v1/*`) | query, execute, batch, schema (#574), health, metrics, databases (filtered to the caller's grants), management activity (#573), tenant audits, backups (full/incremental/differential + verify, #572, audit #10) |
| WebSocket | streaming query results and optional `Subscribe`/`Unsubscribe`/`Notification` change frames over HTTPS (#1230) |
| PostgreSQL wire | catalog (`pg_catalog`, `information_schema`) and query forwarding |

## What a studio (SCDMS) needs — verified 2026-12-09

SCDMS's capability contract (`CapabilityContractBuilder`) reports five features as `Unknown` and its roadmap lists
four Operate gaps. All of them were checked against a running server on 2026-12-09 (two databases, an admin token and
a reader scoped to one database):

| Studio need | SharpCoreDB surface | State |
|---|---|---|
| Query, parameters, browse, edit | REST `/query`, `/execute`, `/batch`; gRPC `ExecuteQuery` (+`parameters`), `ExecuteNonQuery` | available |
| Transactions, safe mode | gRPC `Begin/Commit/RollbackTransaction`; REST per-request session | available: `SingleWriter` serializes writes through the database gate (#560, #564); `MultiWriter` gives each session an independent MVCC transaction (#917) |
| Schema, ER, typed designer | REST `/schema?includeScripts=true`, gRPC `GetSchema` | available, **including foreign keys and checks**: `constraints=[PRIMARY KEY, NOT NULL, CHECK, FOREIGN KEY]` and the round-trip script contains `FOREIGN KEY` and `CHECK` |
| DDL execution | `ExecuteNonQuery` with the DDL (`CreateTable`/`AlterTable`/… are `UNIMPLEMENTED`) | available via SQL |
| Analytics (group-by, windows) | SQL aggregates/window functions through `ExecuteQuery` | available via SQL; `ExecuteAnalytics` is `UNIMPLEMENTED` |
| Full-text / hybrid search | `SharpCoreDB.Search` (in-process BM25); the core SQL parser does not implement `MATCH … AGAINST` and now refuses it instead of matching every row | **local-only**; the Search Studio needs the package in-process |
| Vector search | gRPC `VectorSearch`; SQL `CREATE VECTOR INDEX` | available (single search; `VectorSearchBatch` is `UNIMPLEMENTED`) |
| Graph traversal | graph tables are SELECT-able; `GraphTraverse`/`GraphShortestPath` are `UNIMPLEMENTED` | **local-only over the network** |
| Query plan | gRPC `Explain` (versioned JSON, v1) and `QueryOptions.include_execution_plan`; SQL `EXPLAIN` | available |
| Health, latency, storage | REST `/health`, `/health/detailed`, `/metrics`; gRPC `HealthCheck`, `GetServerInfo`, `GetMetrics` | available |
| Active queries, blocked sessions | REST `/management/activity`, gRPC `GetActivity` (admin) | available (#573); verified `403` for a non-admin |
| Lock waits | in `SingleWriter` mode one storage transaction per database (#560) means a writer that waits on the gate and times out is reported as a transaction conflict; in `MultiWriter` mode a same-row conflict is an immediate `40001`/`Aborted` | available **as such**, by design |
| Audit | REST `/tenant-access/audit`, `/tenant-security/audit`; gRPC `GetSecurityAudit` (admin) | available (#576) |
| Backup / restore | REST `backup/start|list|restore|verify` (kind=full|incremental|differential, `baseId` for the deltas; `verify` = checksum + test-restore), gRPC `StartBackup`/`ListBackups`/`RestoreBackup`/`VerifyBackup` | available (#572, #612, audit #10) |
| Vacuum, flush | SQL `VACUUM` through `ExecuteQuery`/`ExecuteNonQuery` | available via SQL (verified 2026-12-09) |
| Metrics consumption | REST `/api/v1/metrics` (JSON snapshot; there is no Prometheus text endpoint in this build) | available |

The two capabilities a remote studio cannot get are **graph traversal** and **`ExecuteAnalytics`**; both have a
documented SQL/in-process path, and `ConnectResponse.supported_features` deliberately does not claim them.


## Keeping it honest

1. Add or change an RPC → update `GrpcCapabilityContract.Rpcs`.
2. Run `GrpcCapabilityContractTests`; it reflects over `DatabaseServiceBase`, so a proto RPC that is missing from the
   contract fails `Contract_ListsEveryRpcTheProtoDeclares`, and an RPC whose behaviour disagrees with its entry fails
   `EveryRpc_BehavesAsTheContractSays`.
3. Update this page (the test does not compare it; a reviewer does).
