# SharpCoreDB.Server.Core / SharpCoreDB.Server.Protocol 2.3.24

> Current package version **2.3.24**; the release notes below describe the version they name.
Network database server libraries for `SharpCoreDB` — the gRPC-first server that a database studio (SCDMS), an
application or a service connects to.

> **The server host is a standalone executable, not a NuGet package.** `src/SharpCoreDB.Server` is
> `IsPackable=false` and is distributed as the `sharpcoredb-server` binary and the
> `ghcr.io/mpcoredeveloper/sharpcoredb-server` container image. The packable server-side libraries are
> **`SharpCoreDB.Server.Core`** (hosting, gRPC/REST wiring) and **`SharpCoreDB.Server.Protocol`**
> (wire contracts) — install those, then run the server from the repository or the container image.

## What's new in 2.3.x (server side)

- **2.3.24 — crash-durability and change-notification release.** Single-file `FullSync` statements are durable flush points (#1287) and directory `meta.dat` replacement is atomic (#1289); the optional change notification service adds commit-time gRPC/WebSocket/PostgreSQL-wire subscriptions with resume tokens, plus TLS-only cross-node fan-out (#1230-#1249), and catalog reads of many tables no longer time out. See `docs/CHANGELOG.md` › `[2.3.24]`.
- **2.3.23 — PostgreSQL-wire security and parity release.** TLS and password authentication are required on the wire (GHSA-7fhm-ff59-2gx2), SCRAM-SHA-256 is supported, RBAC/database grants and RLS-safe catalog routing are enforced (GHSA-xxm7-gph5-rvqp), single-file wire rollback discards writes and DDL, and partition-read catalog queries are answered; plus all inherited engine fixes. See `docs/CHANGELOG.md` › `[2.3.23]`.
- **2.3.18 — multi-writer sessions, row locks over the wire, and the PostgreSQL-wire feature set.** A database hosted
  with `ConcurrencyMode.MultiWriter` runs each session's transaction on the MVCC store (a write conflict answers
  retryable `40001`, gRPC `Aborted`); `SELECT … FOR UPDATE [NOWAIT | SKIP LOCKED]` locks rows rather than the
  database, and a write statement's `SKIP LOCKED` subquery (literal or bound `LIMIT $n`) or `WITH` CTE body claims the
  rows it chose. Over the wire: advisory locks with the shared forms and `pg_advisory_unlock_all()`, `LISTEN`/`NOTIFY`,
  `CREATE POLICY` row-level security, a `NoticeResponse` when a row-locking clause is dropped, and the kill -9
  durability suite. A closed connection now releases its session (a tenant at its session quota is refused with
  `53300`), and a `WITH … UPDATE … RETURNING` answers its rows instead of breaking the connection. See
  `docs/CHANGELOG.md` › `[2.3.18]`.
- **2.3.17 — the WebAdmin portal is gone and the PostgreSQL wire speaks PostgreSQL.** The embedded Razor Pages admin
  UI, its cookie scheme and the `EnableWebAdmin`/`WebAdminPath` keys were removed from `SharpCoreDB.Server`
  (management lives in SCDMS); the host is API-only. The PostgreSQL-wire catalog now answers in PostgreSQL's own
  types and shapes — `pg_sequences`/`pg_sequence`, `CALL name(args)` with a PostgreSQL-shaped
  `pg_get_functiondef`, honest index access methods (`relam` 403/405, `USING btree`/`USING hash`), schema-qualified
  tables/views/indexes listed in their schema, hex `'\x0102ff'::bytea` literals and `RETURNING *` on a
  schema-qualified INSERT. gRPC and `information_schema` carry the #874 metadata contract: schemas, sequences,
  computed and identity columns and declared constraint names. See `docs/CHANGELOG.md` › `[2.3.17]`.
- **Real gRPC transactions (2.3.3)** — `BeginTransaction`/`CommitTransaction`/`RollbackTransaction` enlist the
  session's engine transaction, so a client can stage several statements and commit them as one.
- **`GetSchema` (2.3.0)** — the RPC that used to answer `UNIMPLEMENTED` now returns columns with ordinal, type,
  nullability, key identity and defaults, plus constraints and indexes, from one reader shared with REST `/schema`
  and the PostgreSQL-wire catalog.
- **Metadata and protocol fixes (2.3.3)** — `sqlite_master` over gRPC, zero-row projections, real column types,
  bounded execution and real `rowsAffected`.
- **Session lifecycle (2.3.5 / 2.3.6)** — an abandoned session no longer keeps the storage transaction open (every
  removal path rolls it back, with a 30-minute reaper), and a client that closes gracefully sends `Disconnect`, so
  the transaction is released immediately.
- **Container release path (2.3.2)** — `Connect` is public, the minted JWT travels in
  `ConnectResponse.access_token`, and a grant-less principal follows the session rule.
- **2.3.7 — hardening, log hygiene and the backup surface** — the backup surface
  (`StartBackup`/`ListBackups`/`RestoreBackup` over gRPC, REST `/api/v1/backup*`, full/incremental/differential,
  scheduled with retention) and the hardening of 2026-12-09: an authoritative `AllowedDatabases` tenant scope,
  authorization on `/api/v1/schema` and `/api/v1/databases`, a per-principal login lockout, request-size limits shared
  by REST and gRPC, health endpoints without exception text, and one resolver (`LogText.OneLine`) for every
  request-derived value that reaches a log line. See `docs/CHANGELOG.md` › `[2.3.7]`.

## Features

- gRPC-first protocol stack (HTTP/2 + HTTP/3) — 32 implemented RPCs, no `UNIMPLEMENTED` surface
- HTTPS REST API and WebSocket streaming, plus the binary/PostgreSQL wire protocol
- JWT, RBAC, TLS 1.2+ and optional mTLS; multi-database and multi-tenant hosting
- Health checks, metrics, live activity, `Explain`, security-audit stream and backups
- Per-database grants, row-level security and tenant quotas

## Installation

```bash
dotnet add package SharpCoreDB.Server.Core --version 2.3.24
dotnet add package SharpCoreDB.Server.Protocol --version 2.3.24
```

## Documentation

- `docs/INDEX.md`
- `docs/server/README.md`
- `docs/server/QUICKSTART.md`
- `docs/server/SECURITY.md` — TLS, JWT, RBAC, login lockout, rate limiting, log hygiene
- `docs/SCDMS.md` — what a database studio (SCDMS) consumes, verified contract by contract

