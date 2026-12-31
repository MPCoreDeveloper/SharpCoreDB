# SharpCoreDB.Provider.Sync 2.3.22

> Current package version **2.3.22**; the release notes below describe the version they name.
**Dotmim.Sync Provider for SharpCoreDB**

Bidirectional synchronization with SQL Server, PostgreSQL, MySQL, and SQLite - Phase 10.1 complete with enterprise conflict resolution.

## Patch updates in v2.3.22

-  **No Dotmim.Sync provider change in 2.3.22** - the provider fixes that shipped in 2.3.18 (change tracking records changes again; a Sync database name given as a Windows path is read on Linux and macOS) stand.
-  Inherits the core 2.3.22 changes: PostgreSQL-wire TLS/password authentication, SCRAM-SHA-256, RBAC and database grants, RLS-safe catalog routing, SQL/JSON functions and indexes, EF Core 11 provider parity, DiskANN and vector-index improvements, covering and filtered indexes, broader T-SQL parity and the single-file rollback/registry-race fixes (#970).
-  Aligned package metadata and version references to the synchronized 2.3.22 release line.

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
dotnet add package SharpCoreDB.Provider.Sync --version 2.3.22
```

**Requires:** SharpCoreDB v2.3.22+, Dotmim.Sync.Core v1.3.0+

---

**Version:** 2.3.22 | **Status:**  Production Ready | **Phase:** 10.1 Complete

