# SharpCoreDB.Serilog.Sinks 2.3.17

> Current package version **2.3.17**; the release notes below describe the version they name.
**Serilog Sink for SharpCoreDB**

Efficient batch logging to SharpCoreDB with AES-256-GCM encryption and AppendOnly storage for maximum write speed.

## Patch updates in v2.3.17

-  **Aligned package metadata and version references to the synchronized 2.3.17 release line.**
-  Inherits the core 2.3.17 engine changes: schema-qualified names, sequences and identity/computed-column metadata, the PostgreSQL-wire catalog parity fixes, and the single-file storage durability fixes (#899, #903-#906).
-  No public API removed and no breaking change from 2.3.16.

## Features

-  Inherits metadata improvements from SharpCoreDB v2.3.17
-  Efficient batch logging
-  Enterprise encryption
-  Production ready

##  Key Features

- **Batch Logging**: Write-optimized for high-throughput logging
- **Encryption**: AES-256-GCM transparent encryption
- **AppendOnly**: Maximum write performance
- **Async Support**: Full async/await support
- **Structured Logging**: Rich context preservation

##  Quick Example

```csharp
using Serilog;
using Serilog.Sinks.SharpCoreDB;

Log.Logger = new LoggerConfiguration()
    .WriteTo.SharpCoreDB(
        databasePath: "logs.scdb",
        password: "logpassword",
        batchSize: 1000)
    .CreateLogger();

Log.Information("Application started");
Log.Error(ex, "An error occurred");
```

##  Documentation

- [Full Documentation](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md)

##  Installation

```bash
dotnet add package SharpCoreDB.Serilog.Sinks --version 2.3.17
```

**Requires:** SharpCoreDB v2.3.17+, Serilog v2.13+

---

**Version:** 2.3.17 | **Status:**  Production Ready

