# SharpCoreDB.Server.Core / SharpCoreDB.Server.Protocol 2.3.10

> Current package version **2.3.10**; the release notes below describe the version they name.
Network database server libraries for `SharpCoreDB` — the gRPC-first server that a database studio (SCDMS), an
application or a service connects to.

> **The server host is a standalone executable, not a NuGet package.** `src/SharpCoreDB.Server` is
> `IsPackable=false` and is distributed as the `sharpcoredb-server` binary and the
> `ghcr.io/mpcoredeveloper/sharpcoredb-server` container image. The packable server-side libraries are
> **`SharpCoreDB.Server.Core`** (hosting, gRPC/REST wiring) and **`SharpCoreDB.Server.Protocol`**
> (wire contracts) — install those, then run the server from the repository or the container image.

## What's new in 2.3.x (server side)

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
dotnet add package SharpCoreDB.Server.Core --version 2.3.10
dotnet add package SharpCoreDB.Server.Protocol --version 2.3.10
```

## Documentation

- `docs/INDEX.md`
- `docs/server/README.md`
- `docs/server/QUICKSTART.md`
- `docs/server/SECURITY.md` — TLS, JWT, RBAC, login lockout, rate limiting, log hygiene
- `docs/SCDMS.md` — what a database studio (SCDMS) consumes, verified contract by contract



