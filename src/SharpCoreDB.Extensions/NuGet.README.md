# SharpCoreDB NuGet Package

This package is part of SharpCoreDB, a high-performance embedded database for .NET 11 (`net11.0`, the 2.3.22 line).

## What's New in v2.3.22

- **FluentMigrator**: `AddSharpCoreDBFluentMigrator()` keeps its SQLite-compatible generator/processor defaults and Dapper/health-check wiring (unchanged in 2.3.22).
- Inherits the 2.3.22 engine improvements (PostgreSQL-wire security, SQL/JSON, EF Core 11 parity, DiskANN/vector indexing, covering and filtered indexes and single-file rollback race fixes).
- Zero breaking changes.

## Documentation

For full documentation, see: https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md

## Quick Start

See the main repository for usage examples.

# SharpCoreDB.Extensions 2.3.22
**Dapper Integration and ASP.NET Core Extensions**

Dapper ORM integration and ASP.NET Core health check extensions for SharpCoreDB.

##  What's New in v2.3.22

-  **FluentMigrator**: `AddSharpCoreDBFluentMigrator()` keeps its SQLite-compatible generator/processor defaults (unchanged in 2.3.22)
-  Inherits the 2.3.22 engine improvements (PostgreSQL-wire security, SQL/JSON, EF Core 11 parity, DiskANN/vector indexing, covering and filtered indexes and single-file rollback race fixes).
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
dotnet add package SharpCoreDB.Extensions --version 2.3.22
```

**Requires:** SharpCoreDB v2.3.22+

---

**Version:** 2.3.22 | **Status:**  Production Ready

