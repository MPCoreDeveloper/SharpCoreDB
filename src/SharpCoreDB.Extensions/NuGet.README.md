# SharpCoreDB NuGet Package

This package is part of SharpCoreDB, a high-performance embedded database for .NET 11 (`net11.0`, the 2.3.24 line).

## What's New in v2.3.24

- Inherits the 2.3.24 engine improvements: single-file `FullSync` and directory `meta.dat` durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity, faster catalog reads, and the optional automatic maintenance, change notifications, cross-node fan-out, change-feed bridge, DELETE slot reuse and SIMD VNNI/SVE2 kernels.
- Zero breaking changes.

## What's New in v2.3.23

- **FluentMigrator**: `AddSharpCoreDBFluentMigrator()` now registers the SQLite SQL generator and SharpCoreDB migration processor automatically (#1221); Dapper/health-check wiring is unchanged.
- Inherits the 2.3.23 engine improvements (the #1181?#1222 issue sweep (Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC and shard validation, backup snapshot re-keying/atomic copies, Serilog ownership, Functional SQL predicates, analytics overflow, tokenizer fixes, Error equality, password-hasher empty hash, file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator) and the documentation audit).
- Zero breaking changes.

## Documentation

For full documentation, see: https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md

## Quick Start

See the main repository for usage examples.

# SharpCoreDB.Extensions 2.3.24
**Dapper Integration and ASP.NET Core Extensions**

Dapper ORM integration and ASP.NET Core health check extensions for SharpCoreDB.

##  What's New in v2.3.24

- Inherits the 2.3.24 engine improvements: single-file `FullSync` and directory `meta.dat` durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity, faster catalog reads, and the optional automatic maintenance, change notifications, cross-node fan-out, change-feed bridge, DELETE slot reuse and SIMD VNNI/SVE2 kernels.
- Zero breaking changes.

##  What's New in v2.3.23

-  **FluentMigrator**: `AddSharpCoreDBFluentMigrator()` now registers the SQLite SQL generator and SharpCoreDB migration processor automatically (#1221), so no separate `AddSQLite()` call is required.
-  Inherits the 2.3.23 engine improvements (the #1181?#1222 issue sweep (Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC and shard validation, backup snapshot re-keying/atomic copies, Serilog ownership, Functional SQL predicates, analytics overflow, tokenizer fixes, Error equality, password-hasher empty hash, file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator) and the documentation audit).
-  `Microsoft.Extensions.Logging.Abstractions` updated to 10.0.7
-  Zero breaking changes

##  Key Features

- **Dapper Integration**: Lightweight ORM for SharpCoreDB
- **Health Checks**: ASP.NET Core health check extensions
- **Dependency Injection**: Seamless DI integration
- **Connection Pooling**: Built-in connection management
- **Query Caching**: Automatic query plan caching
- **FluentMigrator**: Defaults to SQLite-compatible migration processing for `AddSharpCoreDBFluentMigrator()`

## FluentMigrator Default Behavior

When you register FluentMigrator with:

```csharp
services.AddSharpCoreDBFluentMigrator();
```

the extension now aligns both sides of the pipeline by default:

- FluentMigrator uses the `sqlite` generator
- the SharpCoreDB processor defaults `ProviderSwitches` to `syntax=sqlite`

This ensures SQLite-incompatible migration operations fail fast with clear errors instead of producing mismatched SQL behavior.

To opt into a different syntax mode, configure `ProcessorOptions.ProviderSwitches` explicitly after registration.

##  Quick Example

```csharp
using Dapper;
using SharpCoreDB.Extensions;

using var connection = new SharpCoreDbConnection("mydb.scdb", "password");

var users = connection.Query<User>(
    "SELECT * FROM users WHERE active = @active",
    new { active = true }
);

var userId = connection.QuerySingle<int>(
    "SELECT id FROM users WHERE email = @email",
    new { email = "user@example.com" }
);
```

##  Documentation

- [Full Documentation](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md)

##  Installation

```bash
dotnet add package SharpCoreDB.Extensions --version 2.3.24
```

**Requires:** SharpCoreDB v2.3.24+

---

**Version:** 2.3.24 | **Status:**  Production Ready

