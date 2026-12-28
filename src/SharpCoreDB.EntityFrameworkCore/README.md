# SharpCoreDB.EntityFrameworkCore

Entity Framework Core 10 provider for `SharpCoreDB`.

**Version:** `v2.3.21`
**Target framework:** `.NET 11`
**Status:** Production-ready provider package

## Patch updates in v2.3.21

-  **Culture-invariant SQL literals**: `FormatSqlValue` writes `IFormattable` values with `CultureInfo.InvariantCulture`, so a machine with a decimal comma sends `2.5` instead of `2,5` in the VALUES tuple of an INSERT. `SqlValueFormattingTests` pins the contract for both formatter copies.
-  **A generated (computed) column stays out of the statements SaveChanges writes** - the database computes it, as SQLite does, and a statement that assigns one is refused.
-  Aligned package metadata and version references to the synchronized 2.3.21 release line.

## Test coverage

`tests/SharpCoreDB.EntityFrameworkCore.Tests` runs in the CI gate. The shared SQLite oracle corpus
(`tests/Probes/Sqlite/*.json`) runs through this provider as well (issue #985, outside review §7 recommendation 5):

- `SqliteSyntaxOracleTests.SqliteSyntaxCorpus_MatchesLiveSqliteThroughEfCore` runs every case of
  `08-outside-review-2026-12.json` through a `DbContext` — the setup statements through `Database.ExecuteSqlRaw`, the
  query through this provider's own connection, command and data reader — on both storage layouts, compared against
  live SQLite with the same comparison as the engine and ADO.NET arms.
- `SqliteSyntaxOracleTests.SqliteSyntaxCorpus_MatchesLiveSqliteThroughEfCoreLinq` runs the LINQ translation where the
  corpus applies to the model: the 71 cases that ask for `SELECT id, a, n FROM t ORDER BY id` over the corpus table
  `t(id INTEGER PRIMARY KEY, a TEXT, n INTEGER)` answer with a LINQ query (`OrderBy` + projection) instead of the SQL
  text.
- `SqliteSyntaxOracleTests.FailedStatement_LeavesTheSameStateOnBothEngines` compares the state a refused statement
  leaves through the `DbContext` too.

The corpus does not cover this provider's migrations, `SaveChanges` or vector/temporal extensions — those are exercised
by `tests/SharpCoreDB.EntityFrameworkCore.Tests` only.

## What this package covers

`SharpCoreDB.EntityFrameworkCore` gives EF Core applications a maintained provider entry point for SharpCoreDB with:

- `UseSharpCoreDB(...)` provider registration
- Relational provider services and type mappings
- Migration and update SQL generation support
- Raw SQL query/command workflows over SharpCoreDB storage
- Connection-string driven configuration for embedded encrypted databases

## Installation

```bash
dotnet add package SharpCoreDB.EntityFrameworkCore --version 2.3.21
```

## Migrations

`Database.Migrate()` runs the migrations of the context's assembly: the provider keeps EF Core's history table
(`__EFMigrationsHistory`) through its own `SharpCoreDBHistoryRepository` (issue #1079) and writes the DDL through
`SharpCoreDBMigrationsSqlGenerator`.

EF Core 11 changed three things a migrations project notices, and the provider's answer to each:

- **The EF tools packages no longer reference `Microsoft.EntityFrameworkCore.Design`** (dotnet/efcore#37739). A project
  that scaffolds migrations with `dotnet ef` must reference it directly — neither the tools nor this provider brings it
  in transitively:

  ```xml
  <PackageReference Include="Microsoft.EntityFrameworkCore.Design" Version="11.0.1" PrivateAssets="all" />
  ```

- **Scaffolded migration class names include the migration ID** — the migration with id `20261118152232_AddBlog` becomes
  the class `_20261118152232_AddBlog` (the underscores can trip CA1707 if that rule is an error in your project). The
  provider applies such migrations unchanged; `EfCore11MigrationTests` pins one.
- **The snapshot records the latest migration id** (`ModelSnapshot.LastMigrationId`) and EF Core warns
  (`OldMigrationVersionWarning`) instead of throwing when the snapshot was created by an older EF major version;
  `Migrate()` lets the warning through and applies the migration.

Two limits worth knowing before you reach for the CLI:

- `Migrate()` with no migrations in the assembly logs EF 11's `MigrationsNotFound` error and returns; EF Core 11.0.1
  defines that event at `LogLevel.Error`, so the exception the docs describe needs
  `options.ConfigureWarnings(w => w.Throw(RelationalEventId.MigrationsNotFound))`. Either way the call no longer silently
  does nothing.
- The idempotent script writer (`dotnet ef migrations script --idempotent`) is refused with a named
  `NotSupportedException`: the engine has no `IF … END IF` block, so the provider cannot emit the guarded script. Use
  `dotnet ef database update` (`Database.Migrate()`) instead.

Not supported yet (issue #1079): `EnsureCreated` on a model with an owned type (`OwnsOne`) — the database creator writes
one `CREATE TABLE` per entity type, so the owned type asks for the owner's table a second time and the engine answers
"Table … already exists". Complex types mapped to columns (issue #945) are unaffected.

## DateTime Handling (Reliable Pattern)

`SharpCoreDB.EntityFrameworkCore` handles the temporal CLR types using the same proven approach as the official SQLite provider and LiteDB:

- Automatic `ValueConverter` per temporal type, plain and `Nullable<T>` (issue #924), storing values as **ISO-8601 text**:
  - `DateTime` / `DateTimeOffset` → the UTC instant in round-trip format (`"o"`)
  - `DateOnly` → `yyyy-MM-dd`, `TimeOnly` → `HH:mm:ss.fffffff`, `TimeSpan` → the invariant round-trip form (`"c"`)
- Column type forced to `TEXT`
- Global registration via `SharpCoreDBModelCustomizer` + per-entity fallback

A `DATETIME` column holds UTC, so a `DateTimeOffset` comes back as the **same instant with its milliseconds** in UTC
(`+00:00`): the original offset is not stored. Compare `DateTimeOffset` values by instant (`==` / `Equals`), which is
what EF Core sends to the engine.

**Recommended pattern for DateTime filters:**

```csharp
// Reliable way to filter by DateTime (avoids early NRE in EF Core's expression visitor)
var cutoff = new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc);

var results = dbContext.Entities
    .AsEnumerable()                    // Client-side evaluation for DateTime comparisons
    .Where(e => e.CreatedAt > cutoff)
    .ToList();
```

This pattern is stable and matches real-world usage with SQLite and LiteDB when using custom EF Core providers.

## Relationship Queries – Avoid Client-Side Filtering

** Anti-pattern (common mistake):**

```csharp
var companies = await dbContext.Companies
    .Include(x => x.Vacancies)
    .AsNoTracking()
    .OrderBy(x => x.Name)
    .ToListAsync(cancellationToken);

return companies
    .Where(static x => x.Vacancies.Any(v => v.IsActive))   // Client-side!
    .ToList();
```

** Correct (server-side – EF Core emits EXISTS):**

```csharp
return await dbContext.Companies
    .Include(x => x.Vacancies.Where(v => v.IsActive))
    .AsNoTracking()
    .Where(x => x.Vacancies.Any(v => v.IsActive))
    .OrderBy(x => x.Name)
    .ToListAsync(cancellationToken);
```

Always filter parents on the server when possible. The example in `Examples/AspNetCoreExample.cs` demonstrates the correct approach using `Product.IsActive`.

## Quick start

```csharp
using Microsoft.EntityFrameworkCore;
using SharpCoreDB.EntityFrameworkCore;

public sealed class Product
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public decimal Price { get; set; }
}

public sealed class AppDbContext : DbContext
{
    public DbSet<Product> Products => Set<Product>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.UseSharpCoreDB(
            "Data Source=./shop.scdb;Password=StrongPassword!;Pooling=true",
            sharpCoreOptions =>
            {
                sharpCoreOptions.CommandTimeout(30);
                sharpCoreOptions.MaxBatchSize(128);
            });
    }
}
```

```csharp
await using var db = new AppDbContext();
await db.Database.EnsureCreatedAsync();

await db.Database.ExecuteSqlRawAsync(
    "INSERT INTO Products (Id, Name, Price) VALUES ({0}, {1}, {2})",
    1,
    "Laptop",
    999.99m);

var expensiveProducts = await db.Products
    .FromSqlRaw("SELECT * FROM Products WHERE Price >= {0}", 500m)
    .ToListAsync();
```

## Connection string

The provider expects the SharpCoreDB connection string format used by `UseSharpCoreDB(...)`:

```text
Data Source=<path>;Password=<password>;Pooling=true
```

Common settings:

- `Data Source` - database file or directory path
- `Password` - encryption password for secured databases
- `Pooling` - accepted for compatibility; the provider always shares one database engine per file per process (the
  same per-process pool the ADO.NET provider uses, issue #918), so `Pooling=true` and `Cache=Shared` change nothing

## Temporal tables (period mappings)

Issue #802 adds temporal-period mappings to the provider: map two regular `DateTime`/`DateTimeOffset` properties
(not the primary key) with `HasPeriodStart()` / `HasPeriodEnd()` and the provider keeps every version.

```csharp
public sealed class Product
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public decimal Price { get; set; }
    public DateTime PeriodStart { get; set; }
    public DateTime PeriodEnd { get; set; }
}

protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.Entity<Product>()
        .HasPeriodStart(p => p.PeriodStart)
        .HasPeriodEnd(p => p.PeriodEnd);
}
```

- `EnsureCreated` / the migrations SQL generator create the history table `<table>_History` beside the table; the
  period columns are `TEXT` in round-trip ISO-8601 UTC (`o`) format and are database-generated and read-only.
- INSERT stamps `PeriodStart = now`, `PeriodEnd = 9999-12-31T23:59:59.0000000Z`. UPDATE and DELETE first copy the
  current version into `<table>_History` (closing its period at `now`), then UPDATE re-opens the row's period.
- Read history with the query operators on the `DbSet` root (apply them before other LINQ operators):

```csharp
var all = await context.Products.TemporalAll().AsNoTracking().ToListAsync();
var asOf = await context.Products.TemporalAsOf(pointInTime).AsNoTracking().ToListAsync();
```

`TemporalAll()` returns the current rows plus every historical version; `TemporalAsOf(pointInTime)` returns the
version whose period contains the point in time (UTC). With tracking enabled, EF identity resolution returns a
single tracked instance per key, so use `AsNoTracking()` or a fresh context to see both versions of the same row.
SQL `PERIOD FOR SYSTEM_TIME` / `SYSTEM_TIME` clauses are not supported; see `CONFORMANCE.md`.

## Recommended docs

- `USAGE.md` - Maintained usage guide with end-to-end setup notes
- `NuGet.README.md` - Package summary for NuGet consumers
- `../../docs/INDEX.md` - Canonical documentation hub
- `../../docs/FEATURE_MATRIX.md` - Package ecosystem coverage

## Notes

- Keep this README and `USAGE.md` as the maintained EF Core documentation pair.
- Older duplicate package guides should be removed instead of updated in parallel.

## Debugging Guid Foreign Key Issues (Recommended Diagnostic)

When using `Guid` primary keys with relationships (`Include` + navigation filters), you may encounter cases where the foreign keys appear not to be written correctly.

**Recommended diagnostic** (works 100% through the EF Core provider, no raw storage access):

```csharp
public static class SharpCoreDbDiagnostics
{
    /// <summary>
    /// Call this right after SaveChangesAsync() to verify Guid FKs were persisted.
    /// </summary>
    public static void DumpGuidForeignKeys<TContext, TChild>(
        TContext context, string label = "Guid FK Diagnostic")
        where TContext : DbContext
        where TChild : class
    {
        Console.WriteLine($"\n=== {label} ===");
        var children = context.Set<TChild>().AsNoTracking().ToList();

        foreach (var child in children)
        {
            var companyId = child.GetType().GetProperty("CompanyId")?.GetValue(child);
            var title = child.GetType().GetProperty("Title")?.GetValue(child)
                     ?? child.GetType().GetProperty("Name")?.GetValue(child);

            Console.WriteLine($"  Title: \"{title}\", CompanyId: {companyId}");
        }
        Console.WriteLine("=== End ===\n");
    }
}

// Usage (right after SaveChangesAsync):
// SharpCoreDbDiagnostics.DumpGuidForeignKeys<YourDbContext, YourChildEntity>(dbContext);
```

This pattern helped identify that Guid foreign keys were not being correctly established during insert in certain navigation scenarios.

