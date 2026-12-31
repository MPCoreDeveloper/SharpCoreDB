# SharpCoreDB.Serilog.Sinks 2.3.23

> Current package version **2.3.23**; the release notes below describe the version they name.
**Serilog Sink for SharpCoreDB**

Efficient batch logging to SharpCoreDB with AES-256-GCM encryption and AppendOnly storage for maximum write speed.

## Patch updates in v2.3.23

-  **Aligned package metadata and version references to the synchronized 2.3.23 release line.**
-  Inherits the core 2.3.23 changes: the #1181?#1222 issue sweep (Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC and shard validation, backup snapshot re-keying/atomic copies, Serilog ownership, Functional SQL predicates, analytics overflow, tokenizer fixes, Error equality, password-hasher empty hash, file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator) and the documentation audit.
-  No public API removed and no breaking change from 2.3.16.

## Features

-  Inherits the engine changes of SharpCoreDB v2.3.23
-  Efficient batch logging
-  Enterprise encryption
-  Production ready

##  Key Features

- **Batch Logging**: Write-optimized for high-throughput logging
- **Encryption**: AES-256-GCM transparent encryption
- **Database ownership**: the path-based overload owns its database and flushes/disposes it on `Log.CloseAndFlush()`, so the log file reopens cleanly (#1189)
- **AppendOnly**: Maximum write performance
- **Async Support**: Full async/await support
- **Structured Logging**: Rich context preservation

##  Quick Example

```csharp
using Serilog;
using SharpCoreDB.Serilog.Sinks;

Log.Logger = new LoggerConfiguration()
    .WriteTo.SharpCoreDB(
        path: "logs.scdb",
        password: "logpassword",
        batchPostingLimit: 1000)
    .CreateLogger();

Log.Information("Application started");
Log.Error(ex, "An error occurred");
Log.CloseAndFlush();
```

##  Documentation

- [Full Documentation](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md)

##  Installation

```bash
dotnet add package SharpCoreDB.Serilog.Sinks --version 2.3.23
```

**Requires:** SharpCoreDB v2.3.23+, Serilog v2.13+

---

**Version:** 2.3.23 | **Status:**  Production Ready

