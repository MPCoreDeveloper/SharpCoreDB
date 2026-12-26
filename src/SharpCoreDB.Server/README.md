# SharpCoreDB.Server

Network database server package for `SharpCoreDB`.

**Version:** `v2.3.21`
**Package:** `SharpCoreDB.Server`

## Patch updates in v2.3.21

-  **The embedded WebAdmin portal is removed from `SharpCoreDB.Server`** - `/admin`, the Razor Pages UI, the admin cookie scheme and the `EnableWebAdmin`/`WebAdminPath` keys are gone; the management UI lives in SCDMS. The host is API-only: gRPC, REST, the wire protocols, metrics, health and backups.
-  **PostgreSQL-wire catalog parity**: catalog columns in their PostgreSQL types, `pg_sequences`/`pg_sequence`, `CALL name(args)` with a PostgreSQL-shaped `pg_get_functiondef`, honest index access methods (`USING btree`/`USING hash`, `relam`), schema-qualified tables/views/indexes listed in their schema, `\x0102ff` hex bytea literals and `RETURNING *` on a schema-qualified INSERT.
-  gRPC and `information_schema` carry the #874 metadata contract: schemas, sequences, computed and identity columns, declared constraint names.
-  Aligned package metadata and version references to the synchronized 2.3.21 release line.

## Features

- HTTPS REST API and WebSocket streaming support
- JWT auth, RBAC, TLS 1.2+, optional mTLS
- Multi-database hosting and production operations support

## Changes in v2.3.21

- Package/docs synchronized to `v2.3.21`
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
dotnet add package SharpCoreDB.Server.Core --version 2.3.21
dotnet add package SharpCoreDB.Server.Protocol --version 2.3.21
```

## Documentation

- `docs/INDEX.md`
- `docs/server/README.md`
- `src/SharpCoreDB.Server/NuGet.README.md`

