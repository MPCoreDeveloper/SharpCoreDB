# SharpCoreDB.Provider.Sync 2.3.24

> Current package version **2.3.24**; the release notes below describe the version they name.
**Dotmim.Sync Provider for SharpCoreDB**

Bidirectional synchronization with SQL Server, PostgreSQL, MySQL, and SQLite - Phase 10.1 complete with enterprise conflict resolution.

## Patch updates in v2.3.24

-  **Inherits the core 2.3.24 changes**: single-file `FullSync` and directory `meta.dat` durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity, faster catalog reads, and the optional automatic maintenance, change notifications, cross-node fan-out, change-feed bridge, DELETE slot reuse and SIMD VNNI/SVE2 kernels.
-  Aligned package metadata and version references to the synchronized 2.3.24 release line.

## Patch updates in v2.3.23

-  **Provider.Sync metadata and crash recovery in 2.3.23** - SQL columns map to CLR/`DbType` metadata and missing primary keys are completed (#1206, #1207); killed sync workers reopen with the Items schema intact (#1215). The 2.3.18 fixes (change tracking records changes again; a Windows Sync path is read on Linux and macOS) stand.
-  Inherits the core 2.3.23 changes: the #1181?#1222 issue sweep (Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC and shard validation, backup snapshot re-keying/atomic copies, Serilog ownership, Functional SQL predicates, analytics overflow, tokenizer fixes, Error equality, password-hasher empty hash, file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator) and the documentation audit.
-  Aligned package metadata and version references to the synchronized 2.3.23 release line.

## Features

-  Phase 10.1 complete: Dotmim.Sync provider
-  Bidirectional sync with SQL Server, PostgreSQL, MySQL, SQLite
-  Shadow table change tracking
-  Multi-tenant filtering for local-first AI agents
-  Enterprise conflict resolution and compression

##  Key Features

- **Bidirectional Sync**: SharpCoreDB ↔ SQL Server/PostgreSQL/MySQL/SQLite
- **Change Tracking**: Shadow tables for incremental sync
- **Multi-Tenant**: Filter data by tenant for isolation
- **Conflict Resolution**: Automatic resolution with custom strategies
- **Compression**: 60-75% bandwidth reduction for large syncs
- **Retry Logic**: Enterprise-grade retry with exponential backoff

##  Performance

- **Initial Sync (1M rows)**: 45 seconds
- **Incremental Sync (10K changes)**: <5 seconds
- **Compression**: 60-75% bandwidth reduction
- **Throughput**: 22K rows/sec (SQL Server → SharpCoreDB)

##  Use Cases

- **Local-First AI Agents**: Sync local SharpCoreDB with cloud SQL Server
- **Offline-First Apps**: Mobile/desktop with cloud sync
- **Edge Computing**: Edge devices syncing with central database
- **Multi-Region**: Regional databases syncing with central hub

##  Quick Example

```csharp
using Dotmim.Sync;
using SharpCoreDB.Provider.Sync;

var localProvider = new SharpCoreDBSyncProvider(
    localConnectionString,
    new SyncProviderOptions { AutoProvisionScopeTables = true, EnableAutoTracking = true });
var remoteProvider = new SqlSyncProvider(sqlConnectionString);

var agent = new SyncAgent(localProvider, remoteProvider, new SyncOptions());
var setup = new SyncSetup(new[] { "Users", "Orders", "Products" });

var result = await agent.SynchronizeAsync(setup);
Console.WriteLine($"Synced {result.TotalChangesDownloaded} changes from cloud");
```

##  Documentation

- [Sync Overview](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/sync/README.md)
  (tutorial and conflict resolution are covered there)
- [Full Documentation](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md)

##  Installation

```bash
dotnet add package SharpCoreDB.Provider.Sync --version 2.3.24
```

**Requires:** SharpCoreDB v2.3.24+, Dotmim.Sync.Core v1.3.0+

---

**Version:** 2.3.24 | **Status:**  Production Ready | **Phase:** 10.1 Complete

