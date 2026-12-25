# Kill -9 durability harness (issue #913)

`run-kill9.ps1` runs `DurabilityKill9Tests` (`tests/SharpCoreDB.Server.IntegrationTests`): the real
`SharpCoreDB.Server` process, four concurrent PostgreSQL-wire writers, **kill -9** at three points, a restart on the
same data directory, and the assertions of the database's durability contract
([`docs/server/DURABILITY.md`](../../docs/server/DURABILITY.md)).

```pwsh
./tests/DurabilityKill9/run-kill9.ps1            # builds the server + tests in Release, then runs the suite
./tests/DurabilityKill9/run-kill9.ps1 -SkipBuild # already built
```

On Windows, where the PowerShell execution policy may refuse a script file, run
`powershell -ExecutionPolicy Bypass -File tests\DurabilityKill9\run-kill9.ps1`.

The class is tagged `Category=Manual`, so the default test run stays fast; this script (or
`-filterVSTest "FullyQualifiedName~DurabilityKill9Tests"` on the test executable) is how it is run. A lost
acknowledged commit fails the test — a build breaker, not a warning.

What the harness does, per test:

| Step | Detail |
|---|---|
| Server | `src/SharpCoreDB.Server` Release build (`bin/Release/net11.0/sharpcoredb-server.dll`), started with `--contentRoot <temp>` and a patched `appsettings.kill9.json` (own ports, a `dotnet dev-certs` certificate, its own data directory, the durability mode under test) |
| Writers | 4 Npgsql connections, each `INSERT`ing numbered rows as fast as the server acknowledges them; an id counts as acknowledged only after the server answered that INSERT |
| Kill points | after a fixed number of acknowledgements (120), at a random instant under load, and with a commit in flight on every writer (`Process.Kill(entireProcessTree: true)` — `TerminateProcess`, no graceful shutdown) |
| Restart | same data directory and config, port-for-port; readiness by `https://127.0.0.1:<port>/api/v1/health` |
| Asserts | `FullSync`: every acknowledged id is present — once, whole — and a further write works; `Async`: the database opens and every row present is whole (loss allowed and reported) |

Every run keeps its temporary directory (`%TEMP%/scdb_kill9_*`): `data/` (the database), `logs/` (each server start's
stdout/stderr) and `kill9-results.txt` (the outcome line).
