# SharpCoreDB.Functional

Functional facade for `SharpCoreDB`.

**Version:** `v2.3.22`
**Package:** `SharpCoreDB.Functional`

## Patch updates in v2.3.22

-  **Aligned package metadata and version references to the synchronized 2.3.22 release line.**
-  Inherits the core 2.3.22 changes: PostgreSQL-wire TLS/password authentication, SCRAM-SHA-256, RBAC and database grants, RLS-safe catalog routing, SQL/JSON functions and indexes, EF Core 11 provider parity, DiskANN and vector-index improvements, covering and filtered indexes, broader T-SQL parity and the single-file rollback/registry-race fixes (#970).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Core types: `Option<T>`, `Fin<T>`, `Seq<T>`, and `Unit`
- Functional query/command style extensions over `Database` and `IDatabase`
- Works as base module for Dapper and EF Core functional adapters

## Changes in v2.3.22

- Functional package introduced and aligned to `v2.3.17`
- Documentation aligned with modular adapter ecosystem
- Maintains optional architecture with transitive dependency flow

## Installation

```bash
dotnet add package SharpCoreDB.Functional --version 2.3.22
```

## Related packages

- `SharpCoreDB.Functional.Dapper`
- `SharpCoreDB.Functional.EntityFrameworkCore`

## Documentation

- `docs/INDEX.md`

## MVP API

- `Database.Functional()` / `IDatabase.Functional()` entry points
- `GetByIdAsync<T>(...) -> Task<Option<T>>`
- `FindOneAsync<T>(...) -> Task<Option<T>>`
- `QueryAsync<T>(...) -> Task<Seq<T>>`
- `InsertAsync<T>(...) -> Task<Fin<Unit>>`
- `UpdateAsync<T>(...) -> Task<Fin<Unit>>`
- `DeleteAsync(...) -> Task<Fin<Unit>>`
- `CountAsync(...) -> Task<long>`

## Functional SQL Syntax (v2.3.22)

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
var dbf = database.Functional();

var result = await dbf
    .GetByIdAsync<User>(Tables.Users, userId, cancellationToken: ct)
    .Map(opt => opt.Map(user => user with { LastSeenUtc = DateTime.UtcNow }))
    .Map(opt => opt.ToFin(Errors.UserNotFound));

result.Match(
    Succ: _ => Console.WriteLine("updated"),
    Fail: err => Console.WriteLine(err.Message));

