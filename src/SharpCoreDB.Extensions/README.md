<div align="center">
  <img src="https://raw.githubusercontent.com/MPCoreDeveloper/SharpCoreDB/master/SharpCoreDB.jpg" alt="SharpCoreDB Logo" width="200"/>

  # SharpCoreDB.Extensions

  **Dapper Integration · Health Checks · Repository Pattern · Bulk Operations · Performance Monitoring · FluentMigrator**

  **Version:** 2.3.23
  **Status:** Production Ready

  [![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)
  [![.NET](https://img.shields.io/badge/.NET-10.0-blue.svg)](https://dotnet.microsoft.com/download)
  [![C#](https://img.shields.io/badge/C%23-14-blueviolet.svg)](https://learn.microsoft.com/dotnet/csharp/)
  [![NuGet](https://img.shields.io/badge/NuGet-2.3.23-blue.svg)](https://www.nuget.org/packages/SharpCoreDB.Extensions)

</div>

---

Convenience extensions package for `SharpCoreDB`.

## Patch updates in v2.3.23

-  **Aligned package metadata and version references to the synchronized 2.3.23 release line.**
-  Inherits the core 2.3.23 changes: the #1181?#1222 issue sweep (Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC and shard validation, backup snapshot re-keying/atomic copies, Serilog ownership, Functional SQL predicates, analytics overflow, tokenizer fixes, Error equality, password-hasher empty hash, file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator) and the documentation audit.
-  No public API removed and no breaking change from 2.3.16.

## Features

- ASP.NET Core health check integration
- FluentMigrator integration hooks (optional)
- Repository/bulk utility helpers for common workflows
- Extension points for developer productivity in .NET applications

## FluentMigrator

`AddSharpCoreDBFluentMigrator()` uses FluentMigrator's SQLite generator by default and now also defaults the processor to SQLite syntax compatibility.

This means SQLite-specific migration restrictions are enforced automatically for the standard registration path, which matches the generated SQL dialect and avoids unsupported DDL slipping through at runtime.

```csharp
services.AddSharpCoreDB();
services.AddSingleton<DatabaseFactory>();
services.AddSingleton<IDatabase>(database); // the open SharpCoreDB database migrations run against
services.AddSharpCoreDBFluentMigrator();
```

### Default behavior

With the default registration:

- FluentMigrator generator id defaults to `sqlite`
- processor `ProviderSwitches` defaults to `syntax=sqlite`
- SQLite-incompatible operations such as `ALTER COLUMN`, `CREATE SEQUENCE`, and `ALTER TABLE ... ADD CONSTRAINT` are rejected with a clear `NotSupportedException`

### Override behavior

If you need a different syntax mode, configure `ProcessorOptions.ProviderSwitches` explicitly after registration.

```csharp
services.AddSharpCoreDBFluentMigrator();
services.Configure<ProcessorOptions>(options =>
{
    options.ProviderSwitches = "syntax=postgresql";
});
```

Explicit configuration is preserved and is not overwritten by the extension.

## Changes in v2.3.23

- Package/docs synchronized to `v2.3.23`
- Guidance updated for optional migration/health scenarios
- FluentMigrator now defaults to SQLite syntax compatibility when using `AddSharpCoreDBFluentMigrator()`
- Inherits the engine, wire and EF Core improvements of SharpCoreDB v2.3.23

## Installation

```bash
dotnet add package SharpCoreDB.Extensions --version 2.3.23
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Extensions/NuGet.README.md`

