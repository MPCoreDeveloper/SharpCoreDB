# SharpCoreDB.Client

.NET client library for `SharpCoreDB.Server`.

**Version:** `v2.3.24`
**Package:** `SharpCoreDB.Client`

## Patch updates in v2.3.24

-  **Aligned package metadata and version references to the synchronized 2.3.24 release line.**
-  Inherits the core 2.3.24 changes: the single-file FullSync and directory meta.dat durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity and faster catalog reads, plus the optional new capabilities - automatic maintenance (#1272), secure change notifications (#1230), cross-node fan-out (#1244), the EventSourcing/Projections change-feed bridge (#1250), DELETE slot reuse (#1260) and SIMD VNNI/SVE2 kernels (#1255).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Async connection, command, and data-reader workflows
- Parameterized command execution
- gRPC-first client model for SharpCoreDB server deployments

## Changes in v2.3.24

- Change notification subscriptions: `SubscribeAsync`, `SubscribeQueryAsync`, `OnChange` and `UnsubscribeAsync` over gRPC streaming and WebSocket (#1230–#1243)
- Package/docs synchronized to `v2.3.24`
- Documentation aligned to current client API surface
- Works with server-side v2.3.24 security and protocol stack

## Installation

```bash
dotnet add package SharpCoreDB.Client --version 2.3.24
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Client/NuGet.README.md`

