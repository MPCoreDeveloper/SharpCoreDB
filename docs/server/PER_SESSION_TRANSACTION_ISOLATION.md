# Per-session transaction isolation — design note (tracked from #563)

**Status:** Proposed · **Direction agreed (Track B)** · **Tracked as [#564](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/564)** · **Not implemented**

## Why this note exists

[Issue #563](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/563) showed that one abandoned client could
disable transactions for the whole server process. The *fixed* defect is the leak: a session that disappears now
releases the storage transaction it opened (see `CHANGELOG.md` › `[2.3.5]`). The issue's "ideally" — two
sessions holding **independent** transactions at the same time — is a larger change than moving a flag, and this
note records why.

## What the engine actually does today

1. **One `Database` per hosted database.** `DatabaseInstance` creates a single `SharpCoreDB.Database`, and the
   `ConnectionPool` hands out `PooledConnection` wrappers that all point at it
   (`src/SharpCoreDB.Server.Core/DatabaseRegistry.cs`). A "connection" is a pool slot, not an independent engine
   instance.
2. **The storage layer is single-transaction by construction.**
   - `SharpCoreDB.Services.Storage` owns one `TransactionBuffer` guarded by one `transactionLock`
     (`Services/Storage.Core.cs`).
   - `DirectoryStorageProvider` and `SingleFileStorageProvider` each carry a single `_isInTransaction`, and
     `WalManager.BeginTransaction()` throws `"Transaction already in progress"` when one is open.
   - `Table.*` consults `engine.IsInTransaction` / `storage.IsInTransaction` to decide whether to wrap its own
     work, so a transaction is a global, non-reentrant resource per database.
3. **`_batchUpdateActive` is an extra layer**, keyed by database path in a static dictionary
   (`Database.BatchUpdateTransaction.cs`). It gates the deferred-index batch mode; `BeginStorageTransactionOnly`
   (2.3.3, #560) sets it alongside `storage.BeginTransaction()`.

Consequence: moving `_batchUpdateActive` to the session/connection would **not** let two sessions run transactions
concurrently — the buffer and the WAL beneath it are still one.

## Options

### B1 — Server-side transaction coordinator (recommended first step)

Each session gets a **logical** transaction: statements issued inside it are buffered per session, reads inside
the session see the buffer (read-your-writes), and `Commit` applies the buffer atomically under the global storage
transaction (acquired only for the duration of the apply). `Rollback` discards the buffer.

- **Pros:** no storage-engine change; sessions can be *open* concurrently; a vanished session is released by the
  same `RemoveSessionAsync` guarantee already in place.
- **Cons:** isolation is "read-your-writes + serialized commit", not full MVCC; cross-session visibility inside an
  open transaction must be defined (recommended: a session sees only committed state plus its own buffer); the
  coordinator must cap buffer size and statement kinds.
- **Validation:** re-run `ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`, the fixed-width canaries and the
  write-path gate; the coordinator must not regress the non-transactional path (it is only engaged on
  `BeginTransaction`).

### B2 — True concurrent storage transactions

Per-session `Storage` / `IStorageProvider` / `WalManager` handles over the same file, merged on commit (shared file
lock + conflict detection) or a multi-version WAL.

- **Pros:** real isolation.
- **Cons:** large, high-risk; touches WAL semantics, crash consistency and the reopen matrix — the hard rails in
  `AGENTS.md` and brief §11. Cross-handle visibility and recovery need a new on-disk contract.
- **Verdict:** not recommended without a separate design review and a durability/performance case.

## Recommendation

Land B1 only after a design review; keep the #563 correctness fix (shipped in 2.3.5) as the
guarantee that an abandoned session can never poison the database. B2 stays a research item.

## What already ships (so this note cannot be read as "nothing was done")

- `SessionManager.RemoveSessionAsync` rolls back an active storage transaction on every removal path.
- `SessionReaperService` schedules the 30-minute expiry sweep.
- The .NET client sends a best-effort `Disconnect` on `CloseAsync`/`DisposeAsync` (#566), so the common graceful
  case releases the transaction immediately rather than waiting for the reaper.
- `SessionAbandonmentTests` pins both removal paths, and `ServerProbe` guards the published image.
