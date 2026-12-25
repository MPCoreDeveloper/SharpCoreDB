# Requirement R-CW — concurrent write transactions on one database

**Status:** met (opt-in), issue open until the work ships in a release. R0–R6 are green on the MVCC engine: a database
opened with `ConcurrencyMode.MultiWriter` keeps its tables on the `MvccStore` log, a session's transaction is its own
`IMvccTransaction`, two writers on different rows both commit, a reader never waits for a writer, a conflict is the
contested row (gRPC `Aborted` / SQLSTATE `40001`), every acknowledged commit survives kill -9, and `FOR UPDATE` locks
rows. `MultiWriter` is **opt-in per database** today; making it the default for new databases (phase 4) is held back by
the feature gaps listed in [`MVCC_ENGINE_DESIGN.md`](MVCC_ENGINE_DESIGN.md) §6 ("Phase 4 readiness"). The problem
description and the red run below are the record of the state before the fix.

**Applies to:** the storage/transaction engine and everything above it (server, every protocol, embedded). For what is
built today see [`../server/PER_SESSION_TRANSACTION_ISOLATION.md`](../server/PER_SESSION_TRANSACTION_ISOLATION.md).

---

## 1. The requirement

One database must let two sessions hold **open write transactions that overlap in time** without one waiting for the
other. Every row below is testable; the tests live in
`tests/SharpCoreDB.Server.IntegrationTests/ConcurrentWriterRequirementTests.cs`.

| Id | Requirement (testable) | Test | State on `master` |
|---|---|---|---|
| **R1** | Two sessions with open write transactions on **different rows** both make progress; neither waits for the other's transaction. | `R1_TwoSessionsWithOpenUpdateTransactions_BothMakeProgress` | **green** — the fixture hosts the database `ConcurrencyMode.MultiWriter` (the trait is off) |
| **R2** | A **reader** (SELECT) is not blocked by another session's open write transaction. | `R2_AReaderIsNotBlockedByAnotherSessionsOpenWriteTransaction` | **green** — the reader reads a pinned snapshot |
| **R3** | A session's **COMMIT** does not wait for another session's open transaction. | `R3_CommittingASecondSession_DoesNotWaitForAnotherOpenTransaction` | **green** — the commit is the session's own `IMvccTransaction` |
| **R4** | A conflict is confined to what the transactions touch: two writers of **the same row** wait for each other (or one is refused) — not the whole database. | `R4_TheContestedRowIsRefused_NotTheDatabase` (acceptance file) · `PgWireMvccTransactionsTests.TheContestedRow_IsRefusedWithSerializationFailure40001` (the wire: SQLSTATE `40001`) | **green** — the second writer gets the retryable answer (gRPC `Aborted` / `40001`) naming the row, and keeps its other rows; the `Internal` mapping is gone |
| **R5** | Every acknowledged commit survives a kill -9, restart and reopen. | `DurabilityKill9Tests.FullSync_MultiWriter_EveryAcknowledgedCommitSurvives_TwoKillPoints` (the #913 harness on the multi-writer database; `Category=Manual`, needs the server built in Release) | **green** — 941 acknowledged commits across two kill points, all present after the restarts; the store's log recovered and the schema came back from the metadata descriptor |
| **R6** | `SELECT … FOR UPDATE [NOWAIT \| SKIP LOCKED]` locks **rows**, not the database, so two workers claim different rows. | `PgWireMvccRowLockTests` (4, pg-wire on a multi-writer fixture): `TwoWorkers_ForUpdateSkipLocked_ClaimDifferentRows_AndTheLockEndsWithTheTransaction`, `ForUpdateNowait_OnARowAnotherSessionHolds_Answers55P03`, `TwoWorkers_ForUpdateOnDifferentRows_DoNotWaitForEachOther`, `AdvisoryLocks_AnswerBesideAnOpenWriteTransaction` | **green** — the rows the statement selected are claimed in the database's `RowLockRegistry`; `SKIP LOCKED` leaves held rows out, `NOWAIT` answers 55P03, plain `FOR UPDATE` waits (bounded) and then 55P03; locks end with the transaction or the session; no "clause dropped" notice on a multi-writer database |

"Does not wait" is measured with a **2 s window** (`ProgressWindow`). On the single-writer engine the gate timeout is
10 s, so a blocked statement is not a fast error — it is a wait, which is the point. The acceptance fixture hosts
`testdb` with `ConcurrencyMode.MultiWriter` (the MVCC store); the single-writer gate model it used to exercise is
still what a `SingleWriter` database runs, and the rest of the server suite pins it.

### Not part of the requirement

- **Pooling.** Connections are already multiplexed: one `ConnectionPool` per hosted database (`DatabaseRegistry.cs`),
  one `IDatabase` per database file shared by every pooled connection. Pooling manages connection overhead; it does
  not create write concurrency and no pool layout changes R1–R3.
- **Dirty reads.** A transaction never sees another transaction's uncommitted rows. The floor is Read Committed.

## 2. The problem, reproducible today

Run the acceptance tests by hand (they are tagged `Category=Manual`, which CI excludes, so the default suite stays
green until the requirement is met):

```
tests\SharpCoreDB.Server.IntegrationTests\bin\Release\net11.0\SharpCoreDB.Server.IntegrationTests.exe ^
  -filterVSTest "FullyQualifiedName~ConcurrentWriterRequirementTests"
```

Observed on `14bddcea` (Windows, Release, `net11.0`): **Total 4, Failed 3, 9.94 s**

| Test | Result | Message |
|---|---|---|
| R0 (already met) | green | two buffered single-row INSERTs (`#613`) both complete while both transactions are open |
| R1 | **red** | `session two's UPDATE on another row waited for session one's open transaction — one storage transaction and one gate per database serialize writers for the whole transaction.` |
| R2 | **red** | `a reader waited for another session's open write transaction — reads enter the database gate too.` |
| R3 | **red** | `session two's COMMIT waited for session one's open transaction — the buffered INSERT materialises under the gate at commit.` |

Why, in the code:

- One `Database` per hosted database carries **one** `TransactionBuffer` and **one** open storage transaction at a
  time; `DatabaseTransactionGate` (`DatabaseRegistry.cs:449`) is a `SemaphoreSlim(1, 1)` whose ownership is taken by
  the first *materialised* write and held until commit or rollback (`DatabaseService.ExecuteWriteAsync`,
  `DatabaseService.cs:70`; `PgWireTransaction.RunAsync`).
- Every other statement **enters the gate** unless the session owns it — reads included
  (`DatabaseService.ExecuteQuery`, `DatabaseService.cs:503-513`).
- Slice 2 (`#613`) buffers a **single-row INSERT** (`Transactions/TransactionCoordinator.cs`) without taking the gate —
  that is why R0 passes. An `UPDATE`, a `DELETE`, a multi-row INSERT or a commit that materialises the buffer takes
  the gate, and then everything in R1–R3 waits.

## 3. Definition of done

- R1–R3 pass **without changing what they assert**; R4–R6 are added and pass; the `Category=Manual` trait comes off
  the requirement tests so CI enforces them.
- The rails stay green: the reopen round-trip matrix, the crash-consistency suites (and the #913 kill-9 harness), the
  write-path performance gate, and format compatibility — existing databases still open.
- The durability and isolation contract is documented (`docs/server/`, `docs/manual/database.md`) and recorded in
  `docs/CHANGELOG.md`.

## 4. Design freedom — build what meets the requirement

**The model chosen is MVCC with commit-LSN snapshots**, written down in
[`MVCC_ENGINE_DESIGN.md`](MVCC_ENGINE_DESIGN.md) together with the disk-backed `MvccStore` that implements its rules
(`src/SharpCoreDB/Storage/Mvcc/`; proof in `tests/SharpCoreDB.Tests/Mvcc/MvccStoreTests.cs` — 23 green tests: R1–R4,
rollback, delete versions, torn-tail/checksum recovery, reopen, checkpoint, the phase 2b-1 snapshot leases, horizon,
`Purge()` and checkpoint-with-snapshots-open, and the dispose-rolls-back and DI-resolution cases). Phase 2b-2 slice 1
adds `MvccTable` — the `ITable` the SQL layer already speaks, on the store — with an ambient transaction scope
(`MvccContext`) and table scans (`Scan`/`ScanAt`); `tests/SharpCoreDB.Tests/Mvcc/MvccTableTests.cs` — 13 green tests,
including the R1/R2/R4 shapes at the table level (an open writer does not block a reader; two transactions on different
rows both commit; the conflict is the contested row). Phase 2b-2 slice 2 turns the engine's surface into contracts —
`IMvccStore`, `IMvccTransaction`, `IMvccSnapshot`, `MvccRow`, `MvccWriteConflictException`, `MvccContext` and the DI
registration `AddMvccStore` — so a host depends on interfaces and the composition root decides the implementation.
Phase 3 slice 1 wires the server to the store: `DatabaseInstanceConfiguration.ConcurrencyMode = MultiWriter` hosts a
database on it, a session's transaction is an `IMvccTransaction` on `ClientSession` (driven by
`SharpCoreDB.Server.Core/Transactions/MvccSessionTransactions`, no gate), and the acceptance file runs on that fixture
with the `Manual` trait off — **R0–R3 pass**.
Phase 2b-2 slice 3 lands the `Database` seam: `DatabaseConfig.ConcurrencyMode = ConcurrencyMode.MultiWriter` puts a
database's tables on the store (`MvccTableFactory` via the existing `ITableFactory` seam, `MvccTable.ApplySchema` for
the DDL schema, the store log `<database>/mvcc.log`, schema persisted in the metadata descriptor and rebuilt on reopen);
`IMultiWriterDatabase` (`ConcurrencyMode`, `MvccStore`) is the engine-side host contract. `tests/SharpCoreDB.Tests/Mvcc/MvccDatabaseTests.cs` — 10 green tests: SQL on the store, reopen, a transaction's write isolated until commit while a reader never waits, two transactions on different rows both commit, the contested row is the conflict, the refused schemas, no record-file placeholder, `DROP TABLE` refused. **The default is still `SingleWriter`** — the mode is opt-in per database — and the server hosts a `MultiWriter` database since phase 3 slice 1, where the acceptance tests R0–R3 pass.

The requirement is engine-agnostic. **A new storage/transaction engine is allowed** — a new `IStorageEngine`
implementation (`StorageEngineType` already sits beside `AppendOnly` and `PageBased`), a new format version (there is a
`StorageFormatSwitcher` and a format-version check for the migration path), a new `ConcurrencyMode` per database.
Existing files must stay readable and the new mode stays opt-in first.

We are equally free to cherry-pick from the engines that solved this decades ago — and to design out the problems they
found later:

| Take | From | Their later trouble to design out |
|---|---|---|
| Snapshot visibility by commit LSN; one WAL many writers, short flushes at commit | PostgreSQL MVCC | VACUUM bloat and transaction-id wraparound → a 64-bit LSN, purge piggybacked on the **existing** compaction |
| Row locks + undo for conflicts | InnoDB | lock escalation, gap locks and deadlock storms → explicit row locks only (`FOR UPDATE`), conflict detection at row granularity |
| Page latches (short) separate from logical locks; optional row versioning for readers | SQL Server | version-store growth in tempdb → a bounded version store with a purge policy; no lock escalation |
| Single-writer WAL mode as a mode | SQLite | that is the limit being replaced → keep single-writer as an explicit, cheaper mode |
| Record versions + cooperative garbage collection | Firebird | sweep stalls → incremental GC, never stop-the-world |
| Undo + SCN visibility | Oracle | undo retention |

Build on what is already here: append-only **versioned rows** (an update writes a new version; the PK index points at
the current one — `Table.IsCurrentRecordVersion`) with **compaction** that already drops old versions, `GroupCommitWAL`
with a `Flush(flushToDisk: true)` group commit before commit completes, and the format-version / storage-switch
machinery.

## 5. Constraints that stay (`AGENTS.md`)

- No trade on durability, WAL semantics or crash consistency; the reopen round-trip matrix stays green.
- No flip of a default: existing databases and the current single-writer behaviour keep working.
- No dates and no promises in public text — the requirement is the commitment, the tests are the proof.

## 6. References

- `tests/SharpCoreDB.Server.IntegrationTests/ConcurrentWriterRequirementTests.cs` — the acceptance tests (R0–R3).
- [`../server/PER_SESSION_TRANSACTION_ISOLATION.md`](../server/PER_SESSION_TRANSACTION_ISOLATION.md) — why
  per-session isolation needs a storage-engine change (slice 1 of `#564`).
- [`../server/SLICE2_OVERLAY_DESIGN.md`](../server/SLICE2_OVERLAY_DESIGN.md) — the buffered-INSERT overlay (`#613`).
- Issues: `#917` (this requirement), `#564` (per-session transactions), `#613` (slice 2 overlay),
  `#912` (row-locking clauses dropped), `#913` (kill-9 durability), `#914` (advisory locks).

