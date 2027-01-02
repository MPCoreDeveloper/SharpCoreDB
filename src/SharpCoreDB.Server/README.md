# SharpCoreDB.Server

Network database server package for `SharpCoreDB`.

**Version:** `v2.3.24`
**Package:** `SharpCoreDB.Server`

## Patch updates in v2.3.24

-  **Change notifications and cross-node fan-out**: the optional, off-by-default change notification service (`Notifications:Enabled`) delivers commit-time changes over gRPC streaming, HTTPS WebSocket and PostgreSQL-wire `scdb_changes_<table>` NOTIFY channels with resume tokens, and TLS-only peer fan-out propagates changes across nodes (#1230-#1249).
-  **Catalog reads of wide schemas no longer time out** — parser, hash-join and correlated-subquery improvements answer `pg_attribute`/`pg_class` probes for many tables in linear time.
-  Inherits the core 2.3.24 durability fixes (#1287, #1289) and the synchronized 2.3.24 release line.

## Patch updates in v2.3.23

-  **The embedded WebAdmin portal is removed from `SharpCoreDB.Server`** - `/admin`, the Razor Pages UI, the admin cookie scheme and the `EnableWebAdmin`/`WebAdminPath` keys are gone; the management UI lives in SCDMS. The host is API-only: gRPC, REST, the wire protocols, metrics, health and backups.
-  **PostgreSQL-wire catalog parity**: catalog columns in their PostgreSQL types, `pg_sequences`/`pg_sequence`, `CALL name(args)` with a PostgreSQL-shaped `pg_get_functiondef`, honest index access methods (`USING btree`/`USING hash`, `relam`), schema-qualified tables/views/indexes listed in their schema, `\x0102ff` hex bytea literals and `RETURNING *` on a schema-qualified INSERT.
-  gRPC and `information_schema` carry the #874 metadata contract: schemas, sequences, computed and identity columns, declared constraint names.
-  Aligned package metadata and version references to the synchronized 2.3.23 release line.

## Features

- HTTPS REST API and WebSocket streaming support
- JWT auth, RBAC, TLS 1.2+, optional mTLS
- Multi-database hosting and production operations support

## Changes in v2.3.24

- Package/docs synchronized to `v2.3.24`
- Documentation aligned to production server capabilities
- Companion client/SDK guidance updated for current release line

## Installation

The server host is a standalone executable and is **not** published as a NuGet package
(`IsPackable=false`). Run it from the repository or use the container image:

```bash
dotnet run --project src/SharpCoreDB.Server -c Release
# or
docker run -p 5001:5001 -p 8443:8443 ghcr.io/mpcoredeveloper/sharpcoredb-server:latest
```

The packable server-side libraries are:

```bash
dotnet add package SharpCoreDB.Server.Core --version 2.3.24
dotnet add package SharpCoreDB.Server.Protocol --version 2.3.24
```

## Documentation

- `docs/INDEX.md`
- `docs/server/README.md`
- `src/SharpCoreDB.Server/NuGet.README.md`

