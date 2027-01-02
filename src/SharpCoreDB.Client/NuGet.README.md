# SharpCoreDB.Client 2.3.24
.NET client library for `SharpCoreDB.Server` — the gRPC connection a studio, a service or a test harness uses.

## What's new in 2.3.x

- **Change notifications (2.3.24)** — `SubscribeAsync`, `SubscribeQueryAsync`, `OnChange` and `UnsubscribeAsync` consume the
  server change notifications described in `docs/server/CHANGE_NOTIFICATIONS.md` over gRPC streaming and WebSocket with
  resume tokens and backpressure (#1230-#1243).
- **A graceful close ends the session (2.3.6)** — `CloseAsync`/`DisposeAsync` send a best-effort `Disconnect`
  before dropping the channel, so the storage transaction the session held is released immediately instead of
  waiting for the 30-minute reaper. A client that truly vanishes is still reclaimed by that reaper.
- **The minted JWT comes back from `Connect` (2.3.2)** — `ConnectResponse.access_token` is bound to the session the
  caller receives, and the client sends it as `authorization: Bearer …` on every call
  (`SharpCoreDBConnection.AccessToken`). A `CallInvoker` constructor supports caller-owned channels.
- **Real server transactions (2.3.3)** — `BeginTransaction`/`CommitTransaction`/`RollbackTransaction` enlist the
  session's engine transaction, so several statements commit (or roll back) as one.
- **Named parameters travel the wire** — `Parameters` are forwarded on gRPC, the binary (PostgreSQL) protocol and
  WebSocket, with token-aware binding (`@t` vs `@tid`).
- **Result metadata is real** — column names *and* types, also for a zero-row result, plus `rowsAffected` on
  non-queries and `GetSchema` for the inspector.
- **Schema discovery reports procedures** — `GetSchemaAsync(includeProcedures: true)` fills
  `SchemaResponse.procedures`; the same records `IMetadataProvider.GetProcedures()` answers.
- **Backup operations are wrapped** — `ListBackupsAsync`, `StartBackupAsync` (full/incremental/differential),
  `RestoreBackupAsync` and `VerifyBackupAsync` ride the connection's own channel, TLS configuration and bearer token,
  with typed `BackupKind`/`BackupDescriptor`/`RestoreOutcome`/`BackupVerificationOutcome`, the differential `baseId`
  rule checked locally, one documented `BackupPermissionException` for the administrator-only refusal (issue #659) and
  `BackupIntegrityException` when a backup fails its checksum/test-restore (audit #10). `VerifyBackupAsync` throws
  `BackupIntegrityException` when the server reports `ChecksumVerified=false` or `TestRestoreValidated=false` for a
  requested test restore (#1212). `BackupKindNames.Parse` rejects unknown non-empty wire kinds with `ArgumentException`;
  list responses keep an unknown wire kind in `RawKind` and display it as `Full` (#1213).

## Features

- ADO.NET-style connection/command/data-reader API with async execution
- Parameterized commands and streaming queries
- gRPC-first connectivity (`HTTP/2`, `HTTP/3`), TLS 1.2+ enforced by the server
- Connection-level access token, `CallInvoker` support and caller-owned channels
- Schema discovery (tables, columns, keys, constraints, indexes, views and procedures) and typed backup operations

## Installation

```bash
dotnet add package SharpCoreDB.Client --version 2.3.24
```

## Documentation

- `docs/INDEX.md`
- `docs/server/CLIENT_GUIDE.md`
- `docs/SCDMS.md` — the contract a studio consumes over this client, verified per capability

