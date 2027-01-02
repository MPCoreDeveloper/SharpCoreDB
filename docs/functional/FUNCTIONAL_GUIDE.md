# SharpCoreDB.Functional — practical guide and worked examples

**Scope:** SharpCoreDB 2.3.24, .NET 11 / C# 15, optional `SharpCoreDB.Functional` package.

`SharpCoreDB.Functional` is a thin functional facade over the normal `IDatabase` API. It does not replace the
engine or add a second query language: it wraps row lookups in `Option<T>`, write results in `Fin<T>`, and
result sets in an immutable `Seq<T>`. Use it when you want missing data and operation failures represented in
the type system instead of `null` checks and exception-driven control flow.

## 1. Install and open

```bash
dotnet add package SharpCoreDB --version 2.3.24
dotnet add package SharpCoreDB.Functional --version 2.3.24
```

```csharp
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.Functional;
using SharpCoreDB.Interfaces;

var services = new ServiceCollection();
services.AddSharpCoreDB();
var provider = services.BuildServiceProvider();
var factory = provider.GetRequiredService<DatabaseFactory>();

var db = factory.Create("orders.scdb", "change-me");
var fdb = db.Functional();                  // extension method on Database and IDatabase
```

`Functional()` returns a `FunctionalDb` wrapper around the same database instance. It does not open a second
connection and does not copy data. If your id column is not named `Id`, construct the wrapper directly:

```csharp
var orders = new FunctionalDb(db) { DefaultIdColumn = "OrderId" };
```

## 2. The four types

| Type | Meaning | Useful members |
|---|---|---|
| `Option<T>` | A value that may be absent (`Some(value)` or `None`) | `Map`, `Bind`, `Match`, `IfSome`, `IfNone`, `ToFin` |
| `Fin<T>` | An operation that may fail (`Succ(value)` or `Fail(error)`) | `Map`, `Bind`, `Match`, `IfSucc`, `IfFail` |
| `Seq<T>` | An immutable sequence of results | `Count`, `IsEmpty`, indexer, `Map`, `Filter`, `ToList`, `ToArray`, `AsSpan` |
| `Unit` | The "no value" success type (`Prelude.unit`) | returned by `InsertAsync`, `UpdateAsync`, `DeleteAsync` |

`Error` carries a message and an optional inner exception (`Error.New("Order not found")`,
`Error.New(exception)`). `using static SharpCoreDB.Functional.Prelude;` brings `Some`, `None<T>`,
`Optional`, `FinSucc`, `FinFail`, `unit` and `toSeq` into scope.

`Option<T>.Some(null)` throws `ArgumentNullException`; use `Prelude.Optional(value)` (or the implicit
conversion from `T?`) when a nullable value should become `None` instead.

## 3. CRUD with `Option<T>` and `Fin<Unit>`

### 3.1 A complete repository example

```csharp
using SharpCoreDB.Functional;
using SharpCoreDB.Interfaces;
using static SharpCoreDB.Functional.Prelude;

public sealed record OrderRow
{
    public int Id { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string? Email { get; set; }
    public decimal Total { get; set; }
    public string Status { get; set; } = "Draft";
}

public sealed class OrderRepository(FunctionalDb fdb)
{
    public Task<Fin<Unit>> AddAsync(OrderRow order, CancellationToken ct = default) =>
        fdb.InsertAsync("Orders", order, ct);

    public Task<Option<OrderRow>> GetAsync(int id, CancellationToken ct = default) =>
        fdb.GetByIdAsync<OrderRow>("Orders", id, cancellationToken: ct);

    public Task<Fin<Unit>> SaveAsync(OrderRow order, CancellationToken ct = default) =>
        fdb.UpdateAsync("Orders", order.Id, order, cancellationToken: ct);

    public Task<Fin<Unit>> RemoveAsync(int id, CancellationToken ct = default) =>
        fdb.DeleteAsync("Orders", id, cancellationToken: ct);

    public async Task<Seq<OrderRow>> GetOpenAsync(decimal minimumTotal, CancellationToken ct = default)
    {
        var rows = await fdb.QueryAsync<OrderRow>(
            "SELECT * FROM Orders WHERE Status = @status AND Total >= @minimumTotal ORDER BY Id",
            new Dictionary<string, object?> { ["status"] = "Open", ["minimumTotal"] = minimumTotal },
            ct);
        return rows.Filter(order => order.Total >= minimumTotal);
    }

    public Task<long> CountOpenAsync(CancellationToken ct = default) =>
        fdb.CountAsync("Orders", "Status = @status",
            new Dictionary<string, object?> { ["status"] = "Open" }, ct);
}
```

Wire it up and run a workflow:

```csharp
db.ExecuteSQL("""
    CREATE TABLE Orders (
        Id INTEGER PRIMARY KEY,
        CustomerName TEXT,
        Email TEXT,
        Total REAL,
        Status TEXT
    )
    """);

var repository = new OrderRepository(fdb);

var inserted = await repository.AddAsync(new OrderRow
{
    Id = 1,
    CustomerName = "Ada Lovelace",
    Email = "ada@example.com",
    Total = 199.95m,
    Status = "Open",
});

inserted.Match(
    Succ: _ => Console.WriteLine("inserted"),
    Fail: error => Console.WriteLine($"insert failed: {error.Message}"));

var found = await repository.GetAsync(1);
var label = found
    .Map(order => order.CustomerName)
    .Bind(name => string.IsNullOrWhiteSpace(name) ? Option<string>.None : Option<string>.Some(name))
    .IfNone("unknown customer");
Console.WriteLine(label);                       // "Ada Lovelace"

var missing = await repository.GetAsync(999);   // Option<OrderRow>.None
Console.WriteLine(missing.IsNone);              // True
```

### 3.2 Turning absence into an error with `ToFin`

`ToFin` converts `None` into a failed `Fin<T>` and leaves `Some` untouched; it composes with `Fin.Map`/`Match`:

```csharp
static async Task<Fin<OrderRow>> ConfirmAsync(
    FunctionalDb fdb,
    int orderId,
    CancellationToken ct = default)
{
    var order = await fdb.GetByIdAsync<OrderRow>("Orders", orderId, cancellationToken: ct);
    if (order.IsNone)
    {
        return Error.New($"Order {orderId} was not found.");
    }

    var confirmed = order.Map(row => row with { Status = "Confirmed" });
    return await confirmed.Match(
        Some: async row =>
        {
            var saved = await fdb.UpdateAsync("Orders", row.Id, row, cancellationToken: ct);
            return saved.Map(_ => row);
        },
        None: () => Task.FromResult(Fin<OrderRow>.Fail(Error.New($"Order {orderId} was not found."))));
}

var confirmation = await ConfirmAsync(fdb, 1);
confirmation.Match(
    Succ: order => Console.WriteLine($"{order.Id}: {order.Status}"),
    Fail: error => Console.WriteLine(error.Message));
```

This is the pattern the package README's chaining example intends: `await` the `Task<Option<T>>`, then chain
synchronous `Option`/`Fin` combinators. The facade's CRUD methods return `Task<Option<T>>`,
`Task<Fin<Unit>>`, `Task<Seq<T>>` or `Task<long>` — apply `Map`/`Bind` to the awaited value rather than to the
`Task` itself.

### 3.3 How rows map to `T`

`GetByIdAsync<T>`, `FindOneAsync<T>`, `QueryAsync<T>` and the Functional SQL methods map each database row to
a new `T()` by matching public settable property names case-insensitively. Supported conversions include
numbers, strings, booleans, enums, `Guid`, `DateTime`, `DateTimeOffset` and nullable value types. A row that
cannot be materialised is treated as `None` (or skipped in `QueryAsync`) rather than throwing; check the SQL
projection and DTO property types when a query unexpectedly returns `None`/an empty `Seq<T>`.
`Dictionary<string, object>` is supported as `T` for raw rows. `T` must have a public parameterless
constructor.

## 4. Functional SQL syntax

The facade can translate a handful of Option-aware SQL keywords before sending the statement to the normal
engine:

| Keyword | Purpose |
|---|---|
| `SELECT ... OPTIONALLY FROM table` | Marks the query as optional; `ExecuteFunctionalSqlAsync<T>` returns `Seq<Option<T>>` |
| `WHERE column IS SOME` | Keeps rows where the column has a non-empty, non-NULL value |
| `WHERE column IS NONE` | Keeps rows where the column is NULL, empty/whitespace, or the literal text `NULL` |
| `MATCH SOME column` / `MATCH NONE column` | Additional semantic filters on a column |
| `UNWRAP column AS alias DEFAULT 'value'` | Replaces an absent value with the default and exposes it under `alias` |

```csharp
public sealed record CustomerContact
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string SafeEmail { get; set; } = string.Empty;
}

var contacts = await fdb.ExecuteFunctionalSqlUnwrappedAsync<CustomerContact>(
    "SELECT Id, Name, UNWRAP Email AS SafeEmail DEFAULT 'none' FROM Customers WHERE Email IS NONE");

var withEmail = await fdb.ExecuteFunctionalSqlAsync<CustomerRow>(
    "SELECT Id, CustomerName, Email OPTIONALLY FROM Orders WHERE Email IS SOME");

foreach (var maybeOrder in withEmail)
{
    maybeOrder.IfSome(order => Console.WriteLine($"{order.Id}: {order.Email}"));
}
```

`ExecuteFunctionalSqlAsync<T>` returns `Seq<Option<T>>` (rows that fail to map become `None`);
`ExecuteFunctionalSqlUnwrappedAsync<T>` returns the flat `Seq<T>` of `Some` rows. Standard SQL without the
functional keywords also works through these methods; `IS SOME`/`IS NONE` treat empty strings and whitespace
as absent in the post-filter, not only SQL `NULL`.

## 5. Error handling and railway composition

- Writes (`InsertAsync`, `UpdateAsync`, `DeleteAsync`) catch engine exceptions and return
  `Fin<Unit>.Fail(Error.New(exception))`; they do not throw for normal database failures (argument validation
  can still throw for null arguments before the call).
- `Fin<T>.Match` has synchronous value/action overloads and an async overload for `Task<T>`;
  `Fin<T>.Bind` chains another `Fin`; `Fin<T>.Map` transforms only the success value.
- `Option<T>.Map`/`Bind` never throw for `None`; they short-circuit and return `None`.
- `QueryExtensions.MapSuccess` and `IfSomeOrNoneAsync` are convenience helpers for existing pipelines.

```csharp
var result = await repository.AddAsync(new OrderRow
{
    Id = 2,
    CustomerName = "Grace Hopper",
    Email = null,
    Total = 42m,
    Status = "Open",
});

var summary = result
    .Map(_ => "order stored")
    .Match(
        Succ: text => text,
        Fail: error => $"storage failed: {error.Message}");
Console.WriteLine(summary);
```

## 6. Functional adapters

The core facade works on a SharpCoreDB `Database`/`IDatabase`. The companion packages expose functional
signatures over other data-access surfaces:

- `SharpCoreDB.Functional.Dapper` — `Option`/`Fin`/`Seq` helpers for Dapper connections.
- `SharpCoreDB.Functional.EntityFrameworkCore` — functional helpers for EF Core `DbContext` workflows.
- `SharpCoreDB.Functional.Linq2DB` — `FunctionalLinq2DbContext` with `Option<T>` lookups, `Seq<T>` queries,
  `Fin<T>` batch operations and `BulkCopyAsync`-backed batch inserts.

See the package READMEs under `src/SharpCoreDB.Functional.*/README.md` for API-specific details and
transaction/error behaviour.

## 7. Limits and good practice

- Keep the facade at the application/repository edge; raw SQL and the core API remain available for queries
  that need joins, aggregates or performance-sensitive struct reads.
- The facade is reflection-based for DTO mapping; cache DTO types in hot loops or use `Dictionary<string,
  object>`/core APIs for allocation-sensitive paths.
- Do not rely on `Option<T>` to validate data semantics: `Option<T>` represents absence, `Fin<T>` represents
  a failed operation. Validate business rules explicitly and return `Fin<T>` failures.
- Functional SQL keywords are translated by `FunctionalSqlTranslator`; unsupported/unknown syntax still goes
  through the normal SQL parser and parser errors surface as exceptions from `ExecuteQuery` (the
  `ExecuteFunctionalSql*` methods do not catch translation/query exceptions).
- `Seq<T>` is immutable (`ImmutableArray<T>` backed); `Map`/`Filter` allocate a new sequence. Use `AsSpan()`
  or `ToList()` when interoperating with span-based or mutable APIs.

## 8. Tests and verification

```powershell
dotnet build tests/SharpCoreDB.Functional.Tests/SharpCoreDB.Functional.Tests.csproj -c Release -f net11.0
tests/SharpCoreDB.Functional.Tests/bin/Release/net11.0/SharpCoreDB.Functional.Tests.exe -filterVSTest "FullyQualifiedName~FunctionalDbTests"
tests/SharpCoreDB.Functional.Tests/bin/Release/net11.0/SharpCoreDB.Functional.Tests.exe -filterVSTest "FullyQualifiedName~FunctionalSqlSyntaxTests"
```

Related documentation:

- [`src/SharpCoreDB.Functional/README.md`](../../src/SharpCoreDB.Functional/README.md)
- [`docs/FUNCTIONAL_NULL_SAFETY.md`](../FUNCTIONAL_NULL_SAFETY.md)
- [`docs/NULLABLE_VS_OPTIONAL_REBUTTAL.md`](../NULLABLE_VS_OPTIONAL_REBUTTAL.md)
- [`docs/manual/providers.md`](../manual/providers.md)
