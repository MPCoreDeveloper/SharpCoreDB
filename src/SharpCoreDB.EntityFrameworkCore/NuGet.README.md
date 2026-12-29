# SharpCoreDB.EntityFrameworkCore 2.3.22

> Current package version **2.3.22**; the release notes below describe the version they name.
**Entity Framework Core Provider for SharpCoreDB**

Full EF Core integration with SharpCoreDB's encryption and performance for modern .NET applications.

## Patch updates in v1.9.1

-  Fixed critical Guid foreign key persistence bug when using `Include` + navigation filters (e.g. `Where(x => x.Children.Any(...))`).
- Root cause was missing Guid normalization during INSERT parameter binding (now aligned with DateTime handling).
- The recommended pattern now works reliably with Guid primary keys and foreign keys.

## Patch updates in v2.3.22

-  **EF Core 11 provider parity in 2.3.22** - JSON columns (`ToJson`) and SQL/JSON translations (`JsonPathExists`, `JsonContains`), vector mapping (`float[]`/VECTOR, `HasVectorIndex`, `VectorDistance`, `VectorSearch`/`WithApproximate`), temporal period properties, complex types, ordered string aggregation (`LISTAGG`), the full migrations generator and type/member translation parity (#944-#950, #1035, #1078-#1079, #1082).
-  Aligned package metadata and version references to the synchronized 2.3.22 release line.

## Features

-  Inherits the engine changes of SharpCoreDB v2.3.22
-  Entity Framework Core integration
-  Enterprise distributed features support
-  Zero breaking changes
-  Production ready

##  Key Features

- **Full EF Core Support**: LINQ queries, migrations, relationships
- **Encryption**: Transparent AES-256-GCM encryption
- **Performance**: High-speed data access with built-in caching
- **MVCC**: Multi-version concurrency control
- **Transactions**: ACID guarantees across operations

##  Quick Example

```csharp
using Microsoft.EntityFrameworkCore;
using SharpCoreDB.EntityFrameworkCore;

public class AppDbContext : DbContext
{
    public DbSet<User> Users { get; set; }
    public DbSet<Order> Orders { get; set; }

    protected override void OnConfiguring(DbContextOptionsBuilder options)
    {
        options.UseSharpCoreDB("mydb.scdb", "password");
    }
}

using var context = new AppDbContext();
var users = await context.Users.Where(u => u.IsActive).ToListAsync();
```

##  Documentation

- [Full Documentation](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md)
- [Entity Framework Integration](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/manual/providers.md)

##  Installation

```bash
dotnet add package SharpCoreDB.EntityFrameworkCore --version 2.3.22
```

**Requires:** SharpCoreDB v2.3.22+, EntityFrameworkCore v8.0+

---

**Version:** 1.9.1 | **Status:**  Production Ready (Guid FK fix included)

