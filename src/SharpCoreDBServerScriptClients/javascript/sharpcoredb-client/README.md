# @sharpcoredb/client

TypeScript/JavaScript client SDK for SharpCoreDB Server.

## Patch updates in v2.3.17

-  **Aligned docs and examples to the SharpCoreDB 2.3.17 server release line** (the client package keeps its own version line).
-  The server side of this release needs no client change: the PostgreSQL-wire catalog and `CALL`/`pg_get_functiondef` parity fixes and the #874 metadata contract travel over the existing endpoints.

## Features

- gRPC-first connection support with protocol fallbacks
- Promise-based async API for query and command execution
- Connection pooling and runtime metrics helpers
- TypeScript definitions for typed integration

## Changes in v2.3.17

- SDK documentation aligned to the SharpCoreDB `v2.3.17` server line
- Protocol and connection guidance refreshed
- Example references updated for current server endpoints

## Installation

```bash
npm install @sharpcoredb/client
```

## Docs

- `docs/INDEX.md`
- `docs/server/CLIENT_GUIDE.md`

