<div align="center">
  <img src="https://raw.githubusercontent.com/MPCoreDeveloper/SharpCoreDB/master/SharpCoreDB.jpg" alt="SharpCoreDB Logo" width="200"/>

  # SharpCoreDB.Serilog.Sinks

  **High-Performance Serilog Sink for SharpCoreDB**

  **Version:** 2.3.23
  **Status:** Production Ready

  [![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)
  [![.NET](https://img.shields.io/badge/.NET-10.0-blue.svg)](https://dotnet.microsoft.com/download)
  [![NuGet](https://img.shields.io/badge/NuGet-2.3.23-blue.svg)](https://www.nuget.org/packages/SharpCoreDB.Serilog.Sinks)
  [![Serilog](https://img.shields.io/badge/Serilog-4.x-purple.svg)](https://serilog.net/)

</div>

---

Serilog sink package for `SharpCoreDB`.

**Version:** `v2.3.23`
**Package:** `SharpCoreDB.Serilog.Sinks`

## Patch updates in v2.3.23

-  **Aligned package metadata and version references to the synchronized 2.3.23 release line.**
-  Inherits the core 2.3.23 changes: the #1181?#1222 issue sweep (Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC and shard validation, backup snapshot re-keying/atomic copies, Serilog ownership, Functional SQL predicates, analytics overflow, tokenizer fixes, Error equality, password-hasher empty hash, file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator) and the documentation audit.
-  No public API removed and no breaking change from 2.3.16.

## Features

- Batch-oriented sink design for efficient write throughput
- Supports async logging pipelines
- Can benefit from SharpCoreDB encryption at rest
- Integrates with standard Serilog configuration flows
- The path-based `WriteTo.SharpCoreDB(path: …, password: …)` overload owns its database and flushes/disposes it on
  `Log.CloseAndFlush()`/dispose, so the log database reopens cleanly without a locked `*.txn.bak` (#1189; pinned by
  `SerilogSinkReopenIssue1189Tests`)

## Changes in v2.3.23

- Package/docs aligned to `v2.3.23`
- Documentation cleaned up for production sink usage
- Inherits SharpCoreDB core metadata/parser reliability fixes
- No intended breaking changes from v1.5.0

## Installation

```bash
dotnet add package SharpCoreDB.Serilog.Sinks --version 2.3.23
```

## Documentation

- `docs/INDEX.md`
- Root README: `README.md`

