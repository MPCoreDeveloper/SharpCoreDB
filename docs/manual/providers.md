# 10. Providers & Adapters

> SharpCoreDB plugs into the standard .NET data ecosystem. Deep dives:
> [`src/SharpCoreDB.Data.Provider/README.md`](../../src/SharpCoreDB.Data.Provider/README.md) ·
> [`src/SharpCoreDB.EntityFrameworkCore/README.md`](../../src/SharpCoreDB.EntityFrameworkCore/README.md) ·
> [`docs/efcore-provider/Guid-Navigation-Support.md`](../efcore-provider/Guid-Navigation-Support.md)

---

## 10.1 ADO.NET provider (`SharpCoreDB.Data.Provider`)

A first-class `DbProviderFactory` implementation: `SharpCoreDBConnection`,
`SharpCoreDBCommand`, `SharpCoreDBDataReader`. Works with Dapper and other ADO.NET tooling.

```csharp
using var conn = new SharpCoreDBConnection(connectionString);
conn.Open();
using var cmd = conn.CreateCommand();
cmd.CommandText = "SELECT id, name FROM customers WHERE name = @n";
cmd.Parameters.AddWithValue("@n", "Ada");
using var reader = cmd.ExecuteReader();
while (reader.Read())
    Console.WriteLine($"{reader.GetInt32(0)} {reader.GetString(1)}");
```

v2.0 provider fast paths:
- `OPTIONALLY` keyword check avoids a full SQL parse per `ExecuteReader`
- span-based single-file mode detection and `sqlite_master`-compatibility detection
  (no per-call allocations)

**Transactions.** `BeginTransaction()` opens the engine's batch-update transaction: `Commit()` makes the staged
rows visible **on the same connection** immediately (the primary-key index is rebuilt before it returns), and
`Rollback()` discards them — including on disk, so a reopen does not resurrect a rolled-back insert. See
[`database.md`](database.md) §3.2.

**Schema discovery (2.3).** Three routes, all backed by the same engine model:

```csharp
// 1. The engine's metadata contract — the only one that reports the key identity
var metadata = ((SharpCoreDBConnection)conn).DbInstance as IMetadataProvider;
var tables  = metadata.GetTables();          // PrimaryKeyColumns, UniqueConstraints, RowIdColumn
var columns = metadata.GetColumns("users");  // IsPrimaryKey, IsUnique, IsAutoIncrement, DefaultValue, …

// 2. SQLite's probe, in SQL — what FluentMigrator and most tools send
conn.CreateCommand().CommandText = "PRAGMA table_info('users')"; // cid, name, type, notnull, dflt_value, pk

// 3. ADO.NET's own collections
var tablesTable  = conn.GetSchema("Tables");                  // TABLE_NAME, TABLE_TYPE
var columnsTable = conn.GetSchema("Columns", ["users"]);     // TABLE_NAME, COLUMN_NAME, DATA_TYPE,
                                                              // ORDINAL_POSITION, IS_NULLABLE
```

`GetSchema("Columns")` deliberately stays the **standard** ADO.NET shape — it does not carry key flags; read
those from `IMetadataProvider` (route 1) or `PRAGMA table_info` (`pk` column, route 2).

**Factory registration.** Loading `SharpCoreDB.Data.Provider` registers `SharpCoreDBProviderFactory.Instance` under
the invariant name `SharpCoreDB` through a module initializer (#1218), so
`DbProviderFactories.GetFactory("SharpCoreDB")` works without a manual `RegisterFactory` call;
`AddSharpCoreDBDataProvider(...)` registers both `SharpCoreDB` and `SharpCoreDB.Data.Provider`.

## 10.2 EF Core provider (`SharpCoreDB.EntityFrameworkCore`)

- Full `IQueryable` LINQ support, migrations, Guid/ULID keyed entities
- Native `Include` + filtered navigation queries and `AsSplitQuery()` for Guid keys (the earlier two-query
  workaround is optional; see [`Guid-Navigation-Support.md`](../efcore-provider/Guid-Navigation-Support.md))
- Concurrency tokens (`IsConcurrencyToken()` / `[ConcurrencyCheck]`) are included in `UPDATE`/`DELETE` predicates
  and a zero-row update/delete throws `DbUpdateConcurrencyException` (#1219)
- 338/338 EF Core tests including end-to-end seed CRUD

```csharp
services.AddDbContext<AppContext>(o =>
    o.UseSharpCoreDB(@"C:\data\appdb.scdb", password: "s3cret!"));
```

Guide: [`docs/graphrag/EF_CORE_COMPLETE_GUIDE.md`](../graphrag/EF_CORE_COMPLETE_GUIDE.md) ·

## 10.3 Functional adapters

| Package | Adapter | Highlights |
|---------|---------|-----------|
| `SharpCoreDB.Functional.Dapper` | Dapper | `Option<T>`, `Fin<T>`, `Seq<T>` results |
| `SharpCoreDB.Functional.EntityFrameworkCore` | EF Core | functional composition over `IQueryable` |
| `SharpCoreDB.Functional.Linq2DB` | linq2db | `BulkCopyAsync` batching, full type mapping (ULID/GUID/DateTime), compile-safe LINQ — ideal for high-throughput AI/agentic workloads. linq2db's SQLite dialect generates the SQL; the connection, the storage and the encryption are SharpCoreDB's |

```csharp
// linq2db functional example
var result = await db.GetTable<Customer>()
    .Where(c => c.Age >= 18)
    .ToFinAsync();
```

See [`src/SharpCoreDB.Functional.Linq2DB/README.md`](../../src/SharpCoreDB.Functional.Linq2DB/README.md).

## 10.4 YesSql / OrchardCore

`SharpCoreDB.Provider.YesSql` provides the YesSql abstraction used by OrchardCore CMS.

## 10.5 Dotmim.Sync (`SharpCoreDB.Provider.Sync`)

Bidirectional cloud/edge data sync provider built on Dotmim.Sync. Docs:
[`docs/sync/README.md`](../sync/README.md) · [`docs/sync/CHANGELOG.md`](../sync/CHANGELOG.md)

## 10.6 Migrations (FluentMigrator via `SharpCoreDB.Extensions`)

FluentMigrator integration for embedded and server modes ships in the **`SharpCoreDB.Extensions`**
package (`AddSharpCoreDBFluentMigrator()` / `AddSharpCoreDBFluentMigratorGrpc()`); there is no
separate `SharpCoreDB.FluentMigrator` package. Scenarios, syntax modes and overrides are documented
in [`docs/migration/README.md`](../migration/README.md):

```csharp
[Maintenance(MigrationStage.BeforeAll)]
[Migration(202601011200)]
public class CreateCustomers : Migration
{
    public override void Up() => Create.Table("customers")
        .WithColumn("id").AsInt64().PrimaryKey()
        .WithColumn("name").AsString(200).NotNullable();
    public override void Down() => Delete.Table("customers");
}
```

