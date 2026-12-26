# Quickstart — SQL/JSON (epic #959)

Build the test project and run the SQLite oracle (the measuring stick for every SQLite JSON spelling):

```powershell
dotnet build tests\SharpCoreDB.Tests\SharpCoreDB.Tests.csproj -c Release -f net11.0
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -class SharpCoreDB.Tests.SqliteSyntaxOracleTests
$env:SQLITE_ORACLE_FILTER = 'json'      # only the JSON cases of tests/Probes/Sqlite/08-json.json
```

Run the T-SQL probe (tier 3a expectations come from a live SQL Server 2022 container):

```powershell
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -filterVSTest 'FullyQualifiedName~TsqlDifferentialProbeTests'
pwsh scripts\run-tsql-probe.ps1
```

The ANSI class and the conformance gate (tier 3b):

```powershell
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -filterVSTest 'FullyQualifiedName~SqlJsonAnsiTests'
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -class SharpCoreDB.Tests.ConformanceProfileTests
```

Manual walk-through once tier 0/1 land (both layouts):

```sql
SELECT json_extract('{"a":{"b":[1,2]}}', '$.a.b[1]');        -- 2
SELECT '{"a":1}' -> '$.a', '{"a":1}' ->> '$.a';              -- 1 | 1
SELECT json_object('id', 1, 'tags', json_array('x', 'y'));   -- {"id":1,"tags":["x","y"]}
SELECT key, value, type FROM json_each('{"a":1,"b":[2,3]}'); -- SQLite's rows
SELECT json_group_array(name) FROM t;                        -- [] over no rows
```

Adding an oracle case (tier 0): append an object to `tests/Probes/Sqlite/08-json.json` with `setup` / `query` /
`expected`, run it against live SQLite (the harness does that), then assert it in-process. An expectation is never
hand-written — SQLite produces it. For tier 3a, the expectation comes from `scripts/run-tsql-probe.ps1`.

Forbidden shortcuts: no `DataType` for JSON before tier 4, no per-profile "close enough" semantics (a missing path is
`NULL` where the profile says so and an error where it says so), and no new infrastructure — the function dispatch,
the aggregate registry and the FROM-source mechanism are the ones the engine already has.
