# SharpCoreDB.Functional

Functional facade for `SharpCoreDB`.

**Version:** `v2.3.24`
**Package:** `SharpCoreDB.Functional`

## Patch updates in v2.3.24

-  **Aligned package metadata and version references to the synchronized 2.3.24 release line.**
-  Inherits the core 2.3.24 changes: the single-file FullSync and directory meta.dat durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity and faster catalog reads, plus the optional new capabilities - automatic maintenance (#1272), secure change notifications (#1230), cross-node fan-out (#1244), the EventSourcing/Projections change-feed bridge (#1250), DELETE slot reuse (#1260) and SIMD VNNI/SVE2 kernels (#1255).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Core types: `Option<T>`, `Fin<T>`, `Seq<T>`, and `Unit`
- Functional query/command style extensions over `Database` and `IDatabase`
- Works as base module for Dapper and EF Core functional adapters

## Changes in v2.3.24

- Functional package introduced and aligned to `v2.3.17`
- Documentation aligned with modular adapter ecosystem
- Maintains optional architecture with transitive dependency flow

## Installation

```bash
dotnet add package SharpCoreDB.Functional --version 2.3.24
```

## Related packages

- `SharpCoreDB.Functional.Dapper`
- `SharpCoreDB.Functional.EntityFrameworkCore`

## Documentation

- [`docs/INDEX.md`](../../docs/INDEX.md)
- [SharpCoreDB.Functional — practical guide and worked examples](../../docs/functional/FUNCTIONAL_GUIDE.md)
- [Functional null safety](../../docs/FUNCTIONAL_NULL_SAFETY.md)
- `src/SharpCoreDB.Functional/README.md` (this file)

## MVP API

- `Database.Functional()` / `IDatabase.Functional()` entry points
- `GetByIdAsync<T>(...) -> Task<Option<T>>`
- `FindOneAsync<T>(...) -> Task<Option<T>>`
- `QueryAsync<T>(...) -> Task<Seq<T>>`
- `InsertAsync<T>(...) -> Task<Fin<Unit>>`
- `UpdateAsync<T>(...) -> Task<Fin<Unit>>`
- `DeleteAsync(...) -> Task<Fin<Unit>>`
- `CountAsync(...) -> Task<long>`

## Functional SQL Syntax (v2.3.24)

The functional facade supports SQL extensions that map directly to `Option<T>` behavior.

### Example

```sql
SELECT Id, Name, Email OPTIONALLY FROM Users
WHERE Email IS SOME;
```

### Execute from C#

```csharp
var fdb = database.Functional();

var users = await fdb.ExecuteFunctionalSqlAsync<UserDto>(
    "SELECT Id, Name, Email OPTIONALLY FROM Users WHERE Email IS SOME");
```

### Supported keywords

- `OPTIONALLY FROM`
- `IS SOME`
- `IS NONE`
- `MATCH SOME <column>`
- `MATCH NONE <column>`
- `UNWRAP <column> AS <alias> [DEFAULT '<value>']`

### Verification tests

```bash
# dotnet test is not supported in this repo (xUnit v3 runs on Microsoft.Testing.Platform)
dotnet build tests/SharpCoreDB.Functional.Tests/SharpCoreDB.Functional.Tests.csproj -c Release -f net11.0
tests/SharpCoreDB.Functional.Tests/bin/Release/net11.0/SharpCoreDB.Functional.Tests.exe -filterVSTest "FullyQualifiedName~FunctionalSqlSyntaxTests"
```

Source: `tests/SharpCoreDB.Functional.Tests/FunctionalSqlSyntaxTests.cs`

## Chaining example

```csharp
static async Task<Fin<OrderRow>> ConfirmOrderAsync(
    FunctionalDb fdb,
    int orderId,
    CancellationToken ct = default)
{
    var order = await fdb.GetByIdAsync<OrderRow>("Orders", orderId, cancellationToken: ct);
    if (order.IsNone)
    {
        return Error.New($"Order {orderId} was not found.");
    }

    var updated = order.Map(row => row with { Status = "Confirmed" });
    return await updated.Match(
        Some: async row =>
        {
            var save = await fdb.UpdateAsync("Orders", row.Id, row, cancellationToken: ct);
            return save.Map(_ => row);
        },
        None: () => Task.FromResult(Fin<OrderRow>.Fail(Error.New($"Order {orderId} was not found."))));
}

var result = await ConfirmOrderAsync(fdb, 42, ct);
result.Match(
    Succ: order => Console.WriteLine($"{order.Id}: {order.Status}"),
    Fail: error => Console.WriteLine(error.Message));
```

The facade returns `Task<Option<T>>` / `Task<Fin<T>>`; `await` it first, then chain `Option`/`Fin` combinators
such as `Map`, `Bind`, `ToFin` and `Match`. `Option<T>.ToFin(errorFactory)` turns `None` into a failure, and
`Fin<T>.Map` transforms only successful values. See the
[functional guide](../../docs/functional/FUNCTIONAL_GUIDE.md) for complete CRUD, Functional SQL, error-handling
and adapter examples.

