# SharpCoreDB.EntityFrameworkCore 2.3.17

> Current package version **2.3.17**; the release notes below describe the version they name.
**Entity Framework Core Provider for SharpCoreDB**

Full EF Core integration with SharpCoreDB's encryption and performance for modern .NET applications.

## Patch updates in v1.9.1

-  Fixed critical Guid foreign key persistence bug when using `Include` + navigation filters (e.g. `Where(x => x.Children.Any(...))`).
- Root cause was missing Guid normalization during INSERT parameter binding (now aligned with DateTime handling).
- The recommended pattern now works reliably with Guid primary keys and foreign keys.

## Patch updates in v2.3.17

-  **Culture-invariant SQL literals**: `FormatSqlValue` writes `IFormattable` values with `CultureInfo.InvariantCulture`, so a machine with a decimal comma sends `2.5` instead of `2,5` in the VALUES tuple of an INSERT. `SqlValueFormattingTests` pins the contract for both formatter copies.
-  **A generated (computed) column stays out of the statements SaveChanges writes** - the database computes it, as SQLite does, and a statement that assigns one is refused.
-  Aligned package metadata and version references to the synchronized 2.3.17 release line.

## Features

-  Inherits metadata improvements from SharpCoreDB v2.3.17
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
dotnet add package SharpCoreDB.EntityFrameworkCore --version 2.3.17
```

**Requires:** SharpCoreDB v2.3.17+, EntityFrameworkCore v8.0+

---

**Version:** 1.9.1 | **Status:**  Production Ready (Guid FK fix included)

