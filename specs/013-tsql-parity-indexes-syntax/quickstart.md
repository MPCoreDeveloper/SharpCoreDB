# Quickstart — T-SQL parity for indexes and syntax (epic #943)

Build the test project and run the T-SQL probe through the Microsoft.Testing.Platform executable (`dotnet test` does
not work in this repository):

```powershell
dotnet build tests\SharpCoreDB.Tests\SharpCoreDB.Tests.csproj -c Release -f net11.0
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -filterVSTest 'FullyQualifiedName~TsqlDifferentialProbeTests'
```

The profile-level classes (the T-SQL probe's companions):

```powershell
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -class SharpCoreDB.Tests.TsqlProfileTests
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -class SharpCoreDB.Tests.TsqlPhase4CompletionTests
```

Re-run the checked-in corpus against a disposable SQL Server 2022 container (Docker; manual, not CI):

```powershell
pwsh scripts\run-tsql-probe.ps1                       # mcr.microsoft.com/mssql/server:2022-latest
pwsh scripts\run-tsql-probe.ps1 -Image mcr.microsoft.com/mssql/server:2022-latest
```

The SQLite oracle (the harness this spec brings T-SQL up to) and the PostgreSQL probe must stay green:

```powershell
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -class SharpCoreDB.Tests.SqliteSyntaxOracleTests
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -class SharpCoreDB.Tests.PostgresDifferentialProbeTests
$env:SQLITE_ORACLE_FILTER = 'quoted_star'             # single SQLite case while iterating
```

Manual SQL walk-through of the index surface the spec targets (run under `SqlDialectKind.TSql` on both layouts once the
issues land):

```sql
CREATE TABLE [dbo].[Users] (
    [Id] INT IDENTITY(1,1) NOT NULL,
    [Email] NVARCHAR(256) NOT NULL,
    CONSTRAINT [PK_Users] PRIMARY KEY CLUSTERED ([Id] ASC) WITH (PAD_INDEX = OFF) ON [PRIMARY],
    CONSTRAINT [UQ_Users_Email] UNIQUE NONCLUSTERED ([Email] ASC)
);
CREATE UNIQUE NONCLUSTERED INDEX [IX_Users_Email] ON [dbo].[Users]([Email] ASC) INCLUDE ([Email]);
SELECT name, type_desc, is_primary_key, has_filter FROM sys.indexes WHERE object_id = OBJECT_ID('Users');
EXEC sp_helpindex 'Users';
ALTER INDEX ALL ON [dbo].[Users] REBUILD;
DROP INDEX [IX_Users_Email] ON [dbo].[Users];
```

Adding a probe case (after #935): append an object to the matching `tests/Probes/Tsql/*.json` file, run it against SQL
Server with `scripts/run-tsql-probe.ps1` to obtain `expected` (or `error`), then assert it in-process with
`TsqlDifferentialProbeTests`. An expectation is never hand-written.
