# Durability contract — what survives a crash, per mode (issue #913)

A server that loses acknowledged commits in a crash is not a database. This page states what each durability mode
guarantees when the server process dies without warning, and points at the suite that pins it —
`tests/SharpCoreDB.Server.IntegrationTests/DurabilityKill9Tests.cs`, run by `tests/DurabilityKill9/run-kill9.ps1`.

## The contract

An INSERT is **acknowledged** when the server has answered it on the wire (the `CommandComplete` with the row count;
for the PostgreSQL protocol the `INSERT 0 1` tag that Npgsql returns from `ExecuteNonQueryAsync`).

| Mode | Where it is set | After a kill -9 and a restart |
|---|---|---|
| **FullSync** (default) | `Server:Databases[i]:DurabilityMode` (absent = `FullSync`) → `DatabaseConfig.WalDurabilityMode` | **every acknowledged commit is present** — exactly once, whole; the database opens without recovery errors; a further write works |
| **Async** | `Server:Databases[i]:DurabilityMode = "Async"` | the database **opens cleanly** and every row that is present is whole; the most recent commits *may* be missing — no acknowledgement is a durability promise in this mode |

Both modes are also available to embedded users as `DatabaseConfig.WalDurabilityMode`
(`SharpCoreDB.Services.DurabilityMode`).

## How the default earns it

- A commit appends its rows and a commit record to the WAL and calls `Flush(flushToDisk: true)` **before** it is
  visible to anyone or acknowledged on the wire (`WalDurabilityMode.FullSync`; with `UseGroupCommitWal` enabled,
  `GroupCommitWAL.Batching` flushes before it completes the pending commits).
- A server-hosted database is built as `new DatabaseConfig { SqlDialect, SqliteRowIdMode, WalDurabilityMode }`
  (`DatabaseRegistry`), so its WAL is `FullSync` and `UseGroupCommitWal` stays at its default (`false`).
- Recovery after a crash reads the WAL, discards a torn last record, and replays **what was committed**; an
  uncommitted transaction is not replayed on either layout. The directory layout's commit point is the
  `batch.commit` marker (`Storage.CommitLog`, issue #930): with the marker the write set is replayed, without it
  the transaction was never committed and the storage layer's undo log restores the in-place overwrites it
  patched; single-file storage replays its own WAL of block writes. The crash-consistency suites in
  `SharpCoreDB.Tests` pin these rules, this suite pins the server-level promise.

## How the suite pins it

`DurabilityKill9Tests` (tagged `Category=Manual` — run it with the script, not the default suite):

1. Starts the **real server process** (`src/SharpCoreDB.Server` Release build) with a patched configuration: its own
   ports, its own `dotnet dev-certs` certificate, its own data directory, and the durability mode under test.
2. Opens four concurrent PostgreSQL-wire writers (Npgsql) that each insert numbered rows as fast as the server
   acknowledges them, recording every acknowledged id.
3. **Kills the process with `Process.Kill(entireProcessTree: true)`** — `TerminateProcess`, no graceful shutdown, no
   flush of its own — at three points: after a fixed number of acknowledgements (120), at a random instant while the
   writers run, and with a commit in flight on every writer.
4. Restarts the server on the same data directory (readiness by `GET /api/v1/health`), then asserts for `FullSync`
   that every acknowledged id is present exactly once with its whole row, that the database answered a plain read (it
   opened without recovery errors), and that a further write works. The `Async` arm repeats two kill points and
   asserts the weaker contract.

Run:

```pwsh
./tests/DurabilityKill9/run-kill9.ps1
```

Each run keeps its temporary directory (`%TEMP%/scdb_kill9_*`): the data directory, every server start's stdout and
stderr, and `kill9-results.txt`.

## Recorded run on master

Windows, Release, net11.0 — 2026-12-25 (`run-kill9.ps1 -SkipBuild`: 2 passed, 0 failed, 17.3 s):

| Arm | Writers | Kill points | Acknowledged | Lost after restart |
|---|---|---|---|---|
| `FullSync` | 4 | 3 (fixed count, random, commit in flight) | 1 395 | **0** |
| `Async` | 4 | 2 (fixed count, random) | 843 | 0 (loss allowed, not required) |

### A note on kill -9 versus power loss

A process kill leaves the operating system's page cache intact: writes that were handed to the OS but not yet
`fsync`ed normally survive it, which is why the `Async` arm often loses nothing under kill -9. That does **not**
weaken the contract: `FullSync` is the mode whose acknowledgement is a durability promise (it survives the machine
losing power), while `Async` promises only that the database opens cleanly. The suite reports loss in `Async` when it
happens; it does not require it.
