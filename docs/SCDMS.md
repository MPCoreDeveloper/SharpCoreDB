# SCDMS — The UI has moved to a standalone repository

> **Status:** UI migration complete · **Date:** 2026-08-27

The graphical user interfaces of SharpCoreDB are **no longer part of this repository**.
They have been migrated to their own standalone repository:

## 🔗 [github.com/MPCoreDeveloper/SCDMS](https://github.com/MPCoreDeveloper/SCDMS)

**SCDMS** (Sharp Core Database Management System, by analogy to SSMS) contains the full UI layer:

| Formerly (this repo) | Now (SCDMS) |
|---|---|
| `tools/SharpCoreDB.Viewer` — Avalonia desktop viewer | SCDMS desktop / web management environment |
| `tools/SharpCoreDB.WebViewer` — Razor Pages web admin portal | SCDMS (web installation, self-contained binaries, update mechanism) |
| `src/SharpCoreDB.Server/WebAdmin` — embedded `/admin` Razor Pages (server-side) | removed from the server (2026-12-24); the folder keeps a [README pointer](../src/SharpCoreDB.Server/WebAdmin/README.md) — SCDMS is the management UI |
| `tests/SharpCoreDB.Viewer.Tests` | moved to SCDMS |
| `docs/viewer/*` — viewer documentation | moved/rewritten in SCDMS |

This repository (`MPCoreDeveloper/SharpCoreDB`) now only contains the **database engine and the
programmatic access layers**: `SharpCoreDB` core, ADO.NET / EF Core provider, `SharpCoreDB.Client`
(gRPC), `SharpCoreDB.Server`, function libraries and extension packages. There is no UI code or UI
project left in this solution (`SharpCoreDB.slnx`).

## Why

- The UI had its own release cadence, distribution model (self-contained single-file binaries) and
  install/update mechanism that is decoupled from the engine.
- SCDMS can release and build independently against `SharpCoreDB` (and the provider/client) through
  NuGet.org, so engine changes no longer block UI releases (or vice versa).

## For developers

- **Engine/API work** (this repo): no UI components anymore; build with `dotnet build SharpCoreDB.slnx`.
- **UI work**: go to [MPCoreDeveloper/SCDMS](https://github.com/MPCoreDeveloper/SCDMS).
- Historical UI plans and documentation (such as `web-viewer-razor-pages-plan.md` and
  `scdms-standalone-plan.md`) are not preserved in this repository; the current plan and
  documentation live in the SCDMS repository.

---

## What SCDMS needs from this repository

**Verified 2026-12-10** against SCDMS `1.x` (which pins **`SharpCoreDB` 2.3.6** for the engine, the ADO.NET
provider, `SharpCoreDB.Client` and `SharpCoreDB.Aspire.Hosting`) and against this repository's `master`
(`2.3.15` at the time of that verification; `2.3.23` today). SCDMS states its requirements in
[ADR-0004](https://github.com/MPCoreDeveloper/SCDMS/blob/main/docs/adr/0004-capability-contract.md) and in
`CapabilityContractBuilder`; this section maps each of them to the contract that serves it here.

### The gRPC surface

Every method SCDMS can reach is implemented — `DatabaseService` overrides all **32** RPCs declared in
[`sharpcoredb.proto`](../src/SharpCoreDB.Server.Protocol/Protos/sharpcoredb.proto). The ones a studio uses:

`Connect` · `Disconnect` · `Ping` · `ExecuteQuery` · `ExecuteNonQuery` · `ExecuteBatch` · `GetSchema` ·
`BeginTransaction` · `CommitTransaction` · `RollbackTransaction` · `GetServerInfo` · `GetMetrics` ·
`HealthCheck` · `StartBackup` · `ListBackups` · `RestoreBackup`

### Capability by capability

| SCDMS capability id | What SCDMS does with it | Contract in this repo | Status |
|---|---|---|---|
| `sql.query` | streaming `SELECT` over gRPC | `ExecuteQuery` (server-stream) | ✅ |
| `sql.parameters` | named parameters on every statement | `QueryRequest.Parameters`, token-aware binding | ✅ |
| `sql.transactions` | staged edits in one server transaction | `Begin/Commit/RollbackTransaction` over the session's engine transaction | ✅ (one writer at a time — see limits) |
| `schema.metadata` | inspector: columns, types, keys, indexes, triggers, DDL | `GetSchema` (2.3.0) + `information_schema` constraint views + `sqlite_master`; the generated `create_table_script` round-trips primary key, uniques, foreign keys, `CHECK` constraints and defaults, and every constraint survives a reopen | ✅ CHECK constraints now persist and are enforced on both layouts (this release), so the studio's earlier "CHECK is not persisted" limitation no longer applies — drop the `DoesNotContain("CHECK")` assertion against a build carrying this fix |
| `data.browse` | bounded, sorted preview | `SELECT … ORDER BY … LIMIT/OFFSET` on both layouts | ✅ |
| `data.edit` | `UPDATE`/`DELETE` with `rowsAffected` | `ExecuteNonQuery` → `NonQueryResponse.RowsAffected` | ✅ |
| row identity | edit without guessing from values | `TableInfo.PrimaryKeyColumns` / `RowIdColumn` (`_rowid` for keyless tables) | ✅ |
| zero-row results | render headers for an empty filter | projection resolved from the statement, not from row 0 | ✅ gRPC since #554; REST since the 2026-12-09 fix |
| `analytics.aggregations` | aggregation over SQL | engine aggregates, incl. aliased `COUNT(*)` | ✅ engine / ⛔ studio (SCDMS side) |
| `search.fulltext` | full-text | FTS **indexes** (`IIndexKey.FullText`, `SharpCoreDB.Search`); `MATCH(…) AGAINST(…)` in `WHERE` is **not** implemented and now raises instead of matching everything | ⚠️ engine provides FTS, not the SQLite FTS5 syntax SCDMS's label implies |
| `admin.vacuum` | maintenance | `VACUUM;` and `VACUUM <table>` are valid and succeed (2026-12-09 fix) | ✅ engine / ⛔ studio (SCDMS side) |
| `admin.backup` | backup/restore | `StartBackup`/`ListBackups`/`RestoreBackup` over gRPC, REST `/api/v1/backup*`, full + incremental + differential | ✅ engine / ⛔ studio (SCDMS side) |
| `server.metrics` | server dashboard | `GetMetrics`, `GetServerInfo`, `GetActivity` | ✅ engine / ⛔ studio (SCDMS side) |

### The three things a consumer must know

1. **Transaction concurrency depends on the database mode.** In the default `SingleWriter` mode, `Begin` is logical
   (two sessions can begin concurrently), but the first write takes the per-database `DatabaseTransactionGate`; other
   statements serialize behind it (bounded, 10 s, then `TransactionBusy`/SQLSTATE `55P03`), so a studio with two
   write transactions on one database sees that wait. Opening a hosted database with
   `ConcurrencyMode.MultiWriter` (directory layout) puts it on the MVCC store: each session has its own transaction
   with snapshot reads and per-row first-committer-wins conflicts (`40001`). Issue #564 is closed; the current model is
   documented in [`docs/cqrs/EXTERNAL_API_TRANSACTIONS.md`](cqrs/EXTERNAL_API_TRANSACTIONS.md) §4.4 and
   [`docs/server/PER_SESSION_TRANSACTION_ISOLATION.md`](server/PER_SESSION_TRANSACTION_ISOLATION.md).
2. **A closed or abandoned session releases its transaction.** `CloseAsync`/`DisposeAsync` send `Disconnect`
   (#566, 2.3.6) and every removal path rolls the storage transaction back, with a 30-minute reaper for a client
   that vanishes (#563, 2.3.5).
3. **The assembly identity is back on the line.** `AssemblyVersion` is `2.3.0.0` and `FileVersion` derives from the
   package version (`2.3.23`) since 2.3.9; until then the identity was stale at `2.2.0.0` while `Version`/`FileVersion`
   moved, which is why SCDMS resolves the engine version from the informational version first and keeps an embedded
   fallback (ADR-0004). The identity moves with a major.minor line, never with a patch, so a 2.3.x upgrade does not
   change what an already-compiled consumer's reference resolves to.

### What is in 2.3.10 and later

**2.3.12 removes the studio's one password-rotation limitation.** Disposing a directory database asynchronously used to
leave `<table>.dat`/`<table>.ovf` open, so `DatabaseFactory.ChangePassword` — which swaps the folder — failed with
`Access to the path '<db dir>' is denied` in the very process that had opened the database (issue #663). Both dispose
paths now release every handle, the swap reports the cause instead of a bare "access denied", and a transient Windows
refusal is retried. A studio that rotates a directory database's master password through the embedded engine no longer
needs the ADR-0006 known-limitation note; a process that keeps a database **open** still cannot rename its folder, by
design.

**2.3.11** adds the surface a studio's object explorer needs from the engine: stored procedures are readable everywhere
(`IMetadataProvider.GetProcedures()`, `information_schema.routines`/`parameters`, gRPC
`GetSchema(include_procedures: true)`, REST `/api/v1/schema?includeProcedures=true` and the ADO.NET `Views`/`Procedures`
collections), and the embedded engine plus `SharpCoreDB.Client` each gained a backup surface
(`DatabaseFactory.CreateBackup` and `ListBackupsAsync`/`StartBackupAsync`/`RestoreBackupAsync`).

The 2026-12-10 catalog work shipped in **2.3.9**, and **2.3.10** is a log-hygiene patch on top of it (`ExecuteQuery` no longer writes a result value into the batch log): the whole catalogue persists (CHECK constraints, views, stored procedures,
declared index definitions) on both layouts, the **built vector index is serialized** with a fingerprint of the vector
column and restored on open, a cross-layout migration became a real logical copy that takes both master passwords, an
existing database's password can be changed in place, single-file storage gained `UNIQUE` enforcement, a user store and a
vector optimizer, four join shapes that answered with **no rows** were fixed, and the dependency set moved to the newest
stable with no deprecated or vulnerable package. A consumer pinned to an older 2.3.x does not have them; see
[`CHANGELOG.md`](CHANGELOG.md) › `[2.3.9]`.

### What shipped in 2.3.7

The 2026-12-09 work shipped in **2.3.7**: the server hardening (authoritative `AllowedDatabases`, authorization on
`/schema` and `/databases`, per-principal login lockout, shared request limits, health endpoints without exception
text, `VACUUM;`, `COUNT(*)` alias, a refusing unevaluable `WHERE`, and the REST zero-row column list), the
log-injection sweep (`LogText.OneLine`) and the `.scdb` header fix (`ScdbFileHeader.WriteTo` no longer reads past its
struct). A consumer pinned to an older 2.3.x does not have them; see [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.7]`.


