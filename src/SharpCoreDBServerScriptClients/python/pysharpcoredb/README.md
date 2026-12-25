# PySharpDB

Python client SDK for SharpCoreDB Server.

## Patch updates in v2.3.19

-  **Aligned docs and examples to the SharpCoreDB 2.3.19 server release line** (the client package keeps its own version line).
-  The server side of this release needs no client change: the PostgreSQL-wire catalog and `CALL`/`pg_get_functiondef` parity fixes and the #874 metadata contract travel over the existing endpoints.

## Features

- Sync and async client APIs
- gRPC/HTTP/WebSocket transport targeting
- Connection and pooling abstractions
- TLS-aware connectivity patterns

## Changes in v2.3.19

- Documentation aligned to SharpCoreDB `v2.3.19`
- Current state clarified: Python transport parity is still in progress
- Examples and endpoint guidance refreshed

## Installation

```bash
pip install pysharpcoredb
```

## Docs

- `docs/INDEX.md`
- `docs/server/CLIENT_GUIDE.md`

