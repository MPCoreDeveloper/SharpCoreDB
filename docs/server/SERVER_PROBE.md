# ServerProbe — the consumer-shaped release gate (issue #553)

`tools/SharpCoreDB.ServerProbe` is a console app that exercises a **published server image** the way a real client
does, using only `SharpCoreDB.Client`. It exists because several server-mode defects only surfaced from a consumer
after the image had been published (`org.mpcoredeveloper.*` follow-ups in #550, #554, #557, #558, #560), never from
the test suites.

## What it checks

| Area | Check | Issue |
|---|---|---|
| Connect | session id and bearer token are issued and accepted | #550 |
| Version | `ConnectResponse.ServerVersion` equals the expected release version | #550 |
| DML | single-row, multi-row INSERT and multi-row UPDATE report the real `rowsAffected` | #557 |
| Zero rows | a `SELECT` with no rows still returns its projection (names + count) | #554 |
| Types | a `REAL` column is reported as a numeric type, not `String` | #556 |
| Catalog | `SELECT name FROM sqlite_master WHERE type='table'` returns real names with the projection honoured | #558 |
| Schema | `GetSchema` returns the table with its columns/constraints/indexes | #559 |
| Transaction | `Begin → INSERT → Rollback` leaves no row | #560 |
| Surface | `GetServerInfo`/`GetMetrics` answer; an unimplemented RPC answers `Unimplemented` **with a message** | #555 |
| Graceful close | `DisposeAsync()` ends the session, so a fresh client can begin a transaction immediately — no raw `Disconnect` detour | #566 |

> The vanished-client path (#563 — a client that never closes and is reclaimed by the 30-minute reaper) is pinned
> in-process by `SessionAbandonmentTests`; waiting out a session timeout does not belong in a release gate.

> `SHARPCOREDB_SERVER` accepts `host` or `host:port`; the probe always connects over HTTP/2
> (`PreferHttp3=false`) because the published image serves TCP only.

## Running it

The server refuses to start without a TLS certificate, so use the wrapper script (it mounts a cert directory, waits
for `/health`, runs the probe, then tears the container down):

```pwsh
./scripts/run-server-probe.ps1 -Image ghcr.io/mpcoredeveloper/sharpcoredb-server:2.3.5 -Version 2.3.5 `
    -CertDir ./certs -ProbePassword $env:SERVER_PROBE_PASSWORD
```

Or against an already-running instance, set the environment and run the probe directly:

```pwsh
$env:SHARPCOREDB_SERVER    = 'localhost:5001'
$env:SHARPCOREDB_DATABASE  = 'master'
$env:SHARPCOREDB_USER      = 'admin'
$env:SHARPCOREDB_PASSWORD  = '<password>'
$env:SHARPCOREDB_TLS       = 'true'
$env:SHARPCOREDB_EXPECTED_VERSION = '2.3.5'   # optional
dotnet run --project tools/SharpCoreDB.ServerProbe/SharpCoreDB.ServerProbe.csproj -c Release
```

Exit code `0` = all checks passed (`PROBE OK`); non-zero = at least one check failed, and the failing checks are
printed as `FAIL <name>: <reason>`.

## CI wiring

`.github/workflows/docker-publish.yml` runs the probe after the image is pushed and before the summary. It is
gated behind the repository variable `SHARPCOREDB_SERVER_PROBE=true` because the container needs a certificate and
credentials to boot. Once enabled, a failed check fails the publish job, so a broken image cannot be released.
Required provisioning: `SERVER_PROBE_CERT_DIR` (runner path to the certificate directory), the
`SERVER_PROBE_PASSWORD` secret, and optional `SERVER_PROBE_USER` / `SERVER_PROBE_DATABASE` variables.

`.github/workflows/server-probe-nightly.yml` is the "spot it earlier" companion: it runs the same probe daily
(and on demand) against `ghcr.io/mpcoredeveloper/sharpcoredb-server:latest`. It provisions its own self-signed
certificate and the image's development `admin` account, so a regression in a fresh image is caught before a
consumer upgrades into it — the exact class of defect (#563/#566) that used to surface only during an upgrade.
