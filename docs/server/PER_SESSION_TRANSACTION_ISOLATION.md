# Per-session transaction isolation — design note (historical, resolved)

**Status:** ✅ Resolved — issues #563, #564 and #613 are closed. Slice 1 (logical begin + serialized write-transaction ownership) and slice 2 (buffered read-through overlay) shipped, and `DatabaseInstanceConfiguration.ConcurrencyMode = MultiWriter` hosts the database on the MVCC store so each session's transaction is its own `IMvccTransaction` (`ClientSession.MvccTransaction`, driven by `Transactions/MvccSessionTransactions`), statements run inside `MvccContext.Use(...)`, reads use a pinned snapshot, and the single-writer gate is not taken. Current behaviour is documented in [`docs/cqrs/EXTERNAL_API_TRANSACTIONS.md`](../cqrs/EXTERNAL_API_TRANSACTIONS.md) §4.4 and [`docs/manual/server.md`](../manual/server.md) §9.8; the gate model below describes the `SingleWriter` path and remains the historical design record.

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

## B1-b — chosen design (detailed)

Direction chosen: **B1-b** (per-session write buffer + read-through overlay). The sections below describe that
target. Slice 1 implements the safe half of it — logical begin plus serialized write-transaction ownership — because
the buffered overlay needs a per-session evaluator the engine does not have yet (see "Slice 1 implemented model").

### Slice 1 implemented model (what actually ships)

The first slice keeps the engine's proven single storage transaction and makes *beginning* concurrent:

- **Begin is logical** — `BeginTransaction` opens no storage transaction, so two sessions can begin at the same time.
- **First write takes ownership** — that write takes the per-database `DatabaseTransactionGate` and calls
  `BeginStorageTransactionOnly()`; the owner reads its own uncommitted writes through the engine.
- **Everyone else is serialized** — any other statement (transaction or not) enters the gate for its duration and
  waits (bounded, 10s) for the owner to commit or roll back, so it never observes uncommitted rows and never executes
  inside another session's transaction. This also closes the old window where a non-transactional write could join an
  open transaction.
- **Commit / rollback / session removal release the gate**; a read-only transaction commits or rolls back trivially.

The buffered read-through overlay (writes gathered per session and applied only at commit) is **deferred**: serving
`read-your-writes` for arbitrary `SELECT` without the engine requires either an in-memory shadow database or a
reusable predicate evaluator, and the engine currently exposes neither. Building it half-way would trade correctness
for a claim the code cannot back, so slice 1 lands the correct, serialized model and slice 2 can revisit buffering if
an evaluator/shadow is added.

### Semantics

- **Begin is logical.** `BeginTransaction` no longer calls `BeginStorageTransactionOnly()`; nothing is locked, so two
  sessions can hold transactions at the same time (acceptance 1).
- **Writes inside a transaction are buffered, not applied.** `ExecuteNonQuery` validates the row-level policy as
  today, then records the statement on the session instead of running it. Nothing touches the engine before commit.
- **Reads inside a transaction** run against committed engine state and then apply the session's overlay
  (read-your-writes). No dirty reads: another session's buffer is never visible.
- **Commit** takes the global storage transaction (serialized by one commit gate per database), replays the buffer in
  order with `ExecuteSQL`, then commits. A replay failure rolls the storage transaction back and leaves the session
  transaction open with an error.
- **Rollback** discards the buffer — free, because nothing was applied.
- **A vanishing session** discards its buffer (strictly stronger than the #563 guarantee).

### Supported statement subset (slice 1)

- `INSERT` of a single row.
- `UPDATE` / `DELETE` with conjunctive equality/literal predicates.
- `SELECT` from the **same table** with `WHERE`/`ORDER BY`/`LIMIT`; no `JOIN`, aggregate UDF, vector or graph search.
- Anything else inside a transaction is rejected with `FailedPrecondition` rather than answered wrongly.
- Tables **without a primary key** allow `INSERT` and read-overlay only; `UPDATE`/`DELETE` are rejected in a
  transaction.

### Overlay

- The buffer is an ordered list of `BufferedStatement { Verb, Sql, Params, Table, Delta? }`.
- `INSERT` → row values keyed by the primary key (`TableInfo.PrimaryKeyColumns`).
- `UPDATE`/`DELETE` → the affected committed rows are found by reusing the engine's own row evaluator
  (`SqlScalarExpression` / `SqlInPredicate` / `Table.Scanning`) over `Dictionary<string, object>` rows, so the read and
  the overlay share one predicate semantics.

### Concurrency and conflicts

- `SessionTransaction { Id, State, Buffer, CommitGate }` per session; the storage transaction exists only during
  commit.
- Commits are serialized per database; reads never take the global transaction.
- Last-writer-wins for slice 1; an optimistic write-write check (same primary key changed since the session's
  snapshot) is a later addition.

### Decisions recorded (slice 1)

1. **Auto-increment ids** become visible at commit time, not at statement time. An in-transaction `SELECT` therefore
   does not show a new id until commit. (Reserving ids at buffer time is deferred.)
2. **Write-write conflicts:** last-writer-wins for now.
3. **Unsupported SQL inside a transaction** is rejected (never silently applied with degraded isolation).

### Components

- New `src/SharpCoreDB.Server.Core/Transactions/`: `SessionTransactionCoordinator.cs`, `BufferedStatement.cs`,
  `StatementClassifier.cs`, `RowDelta.cs`, `OverlayEvaluator.cs`.
- Hooks in `DatabaseService`: `ExecuteNonQuery` (buffer), `ExecuteQuery` (committed + overlay), `BeginTransaction`
  (logical only), `CommitTransaction` (replay + commit), `RollbackTransaction` (discard), and
  `SessionManager.RemoveSessionAsync` (discard).
- The engine's `BeginStorageTransactionOnly` / `CommitStorageTransaction` / `RollbackStorageTransaction` stay the commit
  mechanism; no storage-layer change.

### Slices

- **Slice 0** — this design note.
- **Slice 1** — *implemented*: logical begin, per-database `DatabaseTransactionGate`, lazy write-transaction ownership,
  serialized execution, commit/rollback/removal release, and `PerSessionTransactionIsolationTests` (4 cases).
- **Slice 2** — non-blocking buffered read-through overlay. Design agreed in
  [`SLICE2_OVERLAY_DESIGN.md`](SLICE2_OVERLAY_DESIGN.md): the reusable evaluator is `Table.EvaluateWhere` /
  `MatchesWhere`, exposed through a **`public` `Table.MatchesWhere` wrapper**; in-transaction **auto-increment ids are
  visible at commit**. Tracked as [#613](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/613).

### Acceptance tests (red first, land with slice 1)

1. Two sessions `BeginTransaction` concurrently.
2. A's buffered insert is invisible to B and visible to A.
3. A's rollback leaves no row; B is unaffected.
4. A's commit is visible to a later B read.
5. Concurrent commits serialize; a vanished session discards its buffer and the database stays usable.
6. An unsupported statement inside a transaction fails with `FailedPrecondition`.
7. The non-transactional path is unchanged (existing suites, reopen matrix, format canaries, write-path gate).

## What already ships (so this note cannot be read as "nothing was done")

- **Slice 1 of the design** (#564): `BeginTransaction` is logical (concurrent begin), the first write takes the
  per-database `DatabaseTransactionGate`, other statements serialize behind it, and commit/rollback/removal release
  it. Pinned by `PerSessionTransactionIsolationTests`.

- `SessionManager.RemoveSessionAsync` rolls back an active storage transaction on every removal path.
- `SessionReaperService` schedules the 30-minute expiry sweep.
- The .NET client sends a best-effort `Disconnect` on `CloseAsync`/`DisposeAsync` (#566), so the common graceful
  case releases the transaction immediately rather than waiting for the reaper.
- `SessionAbandonmentTests` pins both removal paths, and `ServerProbe` guards the published image.
