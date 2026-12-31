# SharpCoreDB.Serilog.Sinks 2.3.22

> Current package version **2.3.22**; the release notes below describe the version they name.
**Serilog Sink for SharpCoreDB**

Efficient batch logging to SharpCoreDB with AES-256-GCM encryption and AppendOnly storage for maximum write speed.

## Patch updates in v2.3.22

-  **Aligned package metadata and version references to the synchronized 2.3.22 release line.**
-  Inherits the core 2.3.22 changes: PostgreSQL-wire TLS/password authentication, SCRAM-SHA-256, RBAC and database grants, RLS-safe catalog routing, SQL/JSON functions and indexes, EF Core 11 provider parity, DiskANN and vector-index improvements, covering and filtered indexes, broader T-SQL parity and the single-file rollback/registry-race fixes (#970).
-  No public API removed and no breaking change from 2.3.16.

## Features

-  Inherits the engine changes of SharpCoreDB v2.3.22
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
dotnet add package SharpCoreDB.Serilog.Sinks --version 2.3.22
```

**Requires:** SharpCoreDB v2.3.22+, Serilog v2.13+

---

**Version:** 2.3.22 | **Status:**  Production Ready

