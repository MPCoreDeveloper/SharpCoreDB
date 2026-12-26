# Quickstart — EF Core 11 feature support for the SharpCoreDB provider (epic #951)

Build and run the EF Core provider tests through the Microsoft.Testing.Platform executable (`dotnet test` does not work
in this repository):

```powershell
dotnet build tests\SharpCoreDB.EntityFrameworkCore.Tests\SharpCoreDB.EntityFrameworkCore.Tests.csproj -c Release -f net11.0
tests\SharpCoreDB.EntityFrameworkCore.Tests\bin\Release\net11.0\SharpCoreDB.EntityFrameworkCore.Tests.exe -filterVSTest 'FullyQualifiedName~EfCore11CompatibilityTests'
```

Run the existing temporal and migrations classes while working on #947 / #950:

```powershell
tests\SharpCoreDB.EntityFrameworkCore.Tests\bin\Release\net11.0\SharpCoreDB.EntityFrameworkCore.Tests.exe -filterVSTest 'FullyQualifiedName~TemporalPeriodMappingTests'
tests\SharpCoreDB.EntityFrameworkCore.Tests\bin\Release\net11.0\SharpCoreDB.EntityFrameworkCore.Tests.exe -filterVSTest 'FullyQualifiedName~SharpCoreDBMigrationsSqlGeneratorTests'
```

The engine-side capabilities the EF Core 11 SQL leans on can be checked directly in the core suite:

```powershell
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -filterVSTest 'FullyQualifiedName~JoinNaturalUsingCommaTests'
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -filterVSTest 'FullyQualifiedName~AnsiPhase3Tests'
```

Print the SQL EF Core 11 generates for a query while investigating a matrix row (the `ToQueryString()` pattern the new
compatibility tests use):

```csharp
var sql = context.Blogs
    .Where(b => b.Posts.Exists(p => p.Title.Contains("EF")))
    .ToQueryString();
```

Sources of truth for the matrix (updated 2026-12-14):

- https://learn.microsoft.com/en-us/ef/core/what-is-new/ef-core-11.0/whatsnew
- https://learn.microsoft.com/en-us/ef/core/what-is-new/ef-core-11.0/breaking-changes
- checked-in copy of both pages used while writing this spec: `contracts/efcore-11-matrix.md` rows quote them.

Adding a matrix row (issue #944): add the item to `contracts/efcore-11-matrix.md` with a status, then add the pinning
test to `tests/SharpCoreDB.EntityFrameworkCore.Tests/EfCore11CompatibilityTests.cs` (rows on directory **and**
single-file, plus the `ToQueryString()` assertion). A row never moves from `blocked` or `provider` to `free` without the
test that proves it.
