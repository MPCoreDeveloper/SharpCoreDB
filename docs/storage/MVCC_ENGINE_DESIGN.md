# MVCC engine design — the model for requirement R-CW

**Status:** design record; phase 1 (spike), phase 2a (**`MvccStore`**, a disk-backed MVCC store), phase 2b-1
(reader snapshot leases, the oldest-active-snapshot horizon, incremental `Purge()`, a checkpoint that runs with
snapshots open) and phase 2b-2 slices 1–7 (**`MvccTable`** — the `ITable` the SQL layer speaks, on the store; the
public contracts `IMvccStore`/`IMvccTransaction`/`IMvccSnapshot` + DI; the **`Database` seam**: a database opened with
`ConcurrencyMode.MultiWriter` keeps its tables on the store; a durable `DROP TABLE`; secondary indexes; the reopen
round-trip matrix on the multi-writer layout; the shared `SqlWhereEvaluator`; the store's log as the WAL, no second
WAL opened) are done — **phase 2b-2 is complete** — and **phase 3 is complete**:
the server hosts a multi-writer database — a session's transaction is its own `IMvccTransaction` — with the acceptance
tests R0–R6 green. The default stays `SingleWriter` for every configured database and the single-writer engine is
untouched. What remains is phase 4: `MultiWriter` as the default for new databases, with the write-path performance
gate (§6). Requirement:
[`CONCURRENT_WRITERS_REQUIREMENT.md`](CONCURRENT_WRITERS_REQUIREMENT.md) (issue `#917`).

---

## 1. Decision

Concurrent writers on one database are built on **MVCC with commit-LSN snapshots** — the PostgreSQL/Firebird family —
not on an SQL Server-style lock manager.

Why this model for this engine:

- The storage already writes **versions**: an update appends a new record and the primary-key index points at the
  current one (`Table.IsCurrentRecordVersion`), and **compaction** already drops superseded records. MVCC adds the one
  thing that is missing — a visibility rule *across transactions* — instead of replacing the row store.
- A lock manager (page latches, lock modes, escalation, deadlock detection) is built for a fix-sized page buffer.
  The directory layout is record-append and has no pages to latch; adopting locks first would mean a format rewrite
  before the first concurrent writer runs.
- Readers never block writers and writers never block readers, which is what R2 asks for, without the version store of
  a `tempdb`-style side file.
- Row locks stay possible on top: explicit `SELECT … FOR UPDATE [NOWAIT | SKIP LOCKED]` (R6, `#912`, `#914`) becomes a
  thin layer over the same rows.

What is deliberately taken from the other engines, and what is designed out from their later trouble, is the table in
the requirement document §4 (VACUUM bloat, xid wraparound, lock escalation, version-store growth, sweep stalls).

## 2. The rules

**LSN.** One monotonic counter, 64-bit: `commitLsn`. A commit takes the next value. (64-bit on purpose: no wraparound
of the kind PostgreSQL's 32-bit xid has.)

**A transaction** begins with `snapshotLsn = highest committed LSN at that moment`. It reads at that snapshot until it
ends — Repeatable Read inside the transaction; an autocommit statement uses the watermark of its own moment
(Read Committed). It never waits for another transaction to read.

**A version** is `(table, key, value, beginTx, beginLsn?, endLsn?)`:

- `beginLsn` is set when its transaction commits; a version with no `beginLsn` is invisible to everyone but its writer.
- `endLsn` is set on the previous version of the same row when the new one commits (delete = a version with a null
  value).
- **Visible at snapshot S** iff `beginLsn <= S` and (`endLsn` is null or `endLsn > S`). The writer also sees its own
  uncommitted versions first.

**Conflicts** are per row, first-committer-wins: a row is claimed by the transaction that writes it; a second open
transaction that writes *the same row* is refused with a conflict that names the row — **not the database**. Writes to
other rows are untouched (R1, R4). The refusal is immediate — decision 1 in §5.

**Commit** = assign `commitLsn` → append the write set + a commit record to the WAL → `Flush(flushToDisk: true)` →
only then make the versions visible and advance the watermark. When `Commit` returns, the commit is durable; when it
does not return (kill), no record is on disk and nothing is visible after a reopen (R3, R5).

**Recovery** replays the WAL in order: a torn last record is discarded, a transaction without a commit record is
ignored, a committed one is applied at its commit LSN. A torn tail is terminated before new records are appended, or
the next record would be glued to it (the spike's crash test found exactly that).

## 3. The proven model — the spike, promoted to `MvccStore`

Phase 1 proved the rules of §2 in the test tree: `MvccSpikeEngine` (in-memory versions, text WAL) with 9 tests green
in 0.31 s. Phase 2a **promoted** it: `src/SharpCoreDB/Storage/Mvcc/MvccStore.cs` is now the one implementation
(`internal`, `InternalsVisibleTo` the test project) and the spike files are gone — two copies of the same rules would
drift apart.

What the store adds over the spike:

| Concern | Spike | `MvccStore` |
|---|---|---|
| Versions | in-memory list | **log-structured on disk**: append-only log of version records (`W`) plus one commit record (`C`) per transaction |
| Record framing | newline-terminated text | `[int32 payloadLength][payload][uint64 FNV-1a]`; a torn tail is found by its length or its checksum and **truncated** at recovery, so the next append is clean |
| Durability | `Flush(flushToDisk: true)` on commit | same: write set + commit record are written and flushed before anything becomes visible; `Commit` returns after the flush |
| Lookup | list scan | **version-aware index**: one chain per `(table, key)`; the visible version is the chain member with `beginLsn <= S < endLsn` |
| Concurrency | one lock | `ReaderWriterLockSlim` over the in-memory state (readers in parallel; a commit's apply is one short write lock) + a log lock so `commitLsn` order == log order; a reader never waits for an open transaction |
| Growth | none | `Checkpoint()` compacts the log to the live rows (one version per row, tombstones dropped) into `.compact`, flushed and moved over the log atomically; refused while a transaction is open |
| Values | UTF-8 string | `byte[]?` (`null` = the row is deleted) — the shape the row store uses |

`MvccStoreTests` (Windows, Release, net11.0) — **18 tests, green in 0.49 s**:

| Test | What it shows |
|---|---|
| `R1_TwoTransactionsWritingDifferentRows_BothMakeProgressAndCommit` | two open transactions write and commit without touching each other |
| `R1_TwentyConcurrentTransactions_EachOnItsOwnRow_AllCommitAndAllAreVisible` | 20 parallel writers on one store, 20 commit LSNs, every row visible |
| `R2_AReaderIsNotBlockedByAnOpenWriter_AndSeesItsSnapshot` | a reader behind an open writer reads the old committed value; after the commit its snapshot still sees it; a later transaction sees the new one |
| `R3_CommitOfOneTransaction_DoesNotWaitForAnotherOpenTransaction` | a commit lands (and is flushed) while another transaction is open; the open one's write stays invisible |
| `R4_WritersOfTheSameRow_ConflictIsConfinedToThatRow` | the conflicting writer is refused with the row named; its other rows still commit; the row frees when the holder ends |
| `Rollback_DiscardsTheWrites_AndReleasesTheRow` | nothing is left behind, the version count returns, the row is free |
| `Delete_IsAVersion_SoAnEarlierSnapshotStillSeesTheRow` | a delete is a null version: a snapshot older than the delete still reads the row |
| `Reopen_AfterADelete_StillSeesTheRowAsDeleted` | the tombstone survives a reopen |
| `Reopen_AppliesCommitsInLsnOrder_SoTheLatestVersionWins` | three commits on one row plus an open transaction dropped: the reopen returns the third version, ignores the open one, and the log keeps accepting commits |
| `Reopen_ATornLastRecord_IsDiscarded_AndTheStoreStillOpens` | a half-written record is cut off, the store opens at the last good record, and a new commit lands |
| `Reopen_AfterATornTailRecovery_TheNextCommitIsOnDiskToo` | the commit after a torn-tail recovery survives the next reopen |
| `Reopen_ACorruptedRecord_IsRejectedByItsChecksum` | a flipped byte with an intact length is caught by the checksum and the replay stops before it |
| `Reopen_RestoresManyRows` | 250 rows in one transaction come back after a reopen |
| `Crash_ACommittedTransactionIsOnDisk_AnOpenOneIsNot` | after a "kill" (instance dropped) the reopen finds the acknowledged commit and not the open write |
| `Checkpoint_CompactsTheLogToTheLiveRows` | 6 versions become 2 live rows, the log shrinks, state and LSN continue |
| `Checkpoint_StateAndLsnSurviveReopen` | a checkpointed store reopens with its rows and watermark and keeps committing |
| `Checkpoint_WithAnOpenTransaction_IsRefused` | the one rule a checkpoint has |
| `Checkpoint_OnAnEmptyStore_KeepsTheWatermarkAcrossReopen` | an empty checkpoint and a commit with no writes still advance the watermark, and a reopen finds it |

### Phase 2b-1 — snapshots in the sessions (done)

The store now carries the §4 rules that need snapshots outside a transaction:

| Piece | What it does |
|---|---|
| `AcquireSnapshot()` → `MvccSnapshotLease` | pins a read snapshot for an autocommit reader (R2): `lease.Read(table, key)` applies the visibility rule without a transaction, and the lease never waits for a writer |
| `OldestActiveSnapshot` | the lowest snapshot of the open transactions and the leases, or the last commit LSN when there are none — the horizon |
| `Purge()` | drops the versions no snapshot can see: superseded versions whose end LSN is at or below the horizon, and the chain of a tombstone every live snapshot is past |
| `Checkpoint()` with snapshots open | allowed now (it threw before): per row it keeps the version the oldest active snapshot reads as well as the live one, with their own LSNs — checkpoint log records (types 3 and 4) instead of the LSN rewrite, so a reader's repeatable read survives the rewrite and a reopen lands on the live state |

Pinned by `MvccStoreTests` (`SnapshotLease_ReadsTheCommittedStateAtItsMoment_AndPinsTheHorizon`,
`Purge_DropsOnlyTheVersionsNoSnapshotCanSee`, `Checkpoint_WithAnOpenTransaction_RunsAndKeepsWhatItReads`,
`Checkpoint_WithASnapshotLease_KeepsTheLeaseVersion_AndTheLogReopensToTheLiveState`) — 21 tests.

### Phase 2b-2, slice 1 — the row table on the store (done)

The SQL layer already speaks `ITable`: `SqlParser` calls `Insert`/`Update`/`Delete`/`Select`/`FindByPrimaryKey` and
reads a scan through `Select(where: null, orderBy: null, asc: true, noEncrypt)` (`ReadTableRows`). So the smallest
step that puts SQL on the store is a table that implements that interface over `MvccStore` — no new SQL surface, no
parser change:

| Piece | What it does |
|---|---|
| `MvccTable : ITable` | rows are `BinaryRowSerializer` bytes under the primary key as invariant text — the store's chain key; a row is a new version, never an in-place change; `Insert`/`Update`/`Delete`/`FindByPrimaryKey`/`UpdateByPrimaryKey`/`DeleteByPrimaryKey`/`InsertBatch`, `Select` with the table's `WHERE` evaluator and `ORDER BY` sort, `GetCachedRowCount`/`RefreshRowCount` |
| `MvccContext` (ambient context) | `ITable` carries no transaction parameter, so the transaction a statement belongs to is an `AsyncLocal` scope: `MvccContext.Use(tx)` / `Use(snapshot)`; with no scope a write is an autocommit transaction of its own and a read looks through a fresh snapshot (R2) |
| `MvccStore.Scan(tx, table)` / `ScanAt(lsn, table)` | the visible rows of one table — own uncommitted writes first (latest wins), then the snapshot's version per chain; a deleted row is absent |
| the `WHERE` evaluator | injected (`matches`), so a predicate means the engine's own; with none a non-empty `WHERE` is **refused** rather than matching every row |

Refused loudly on purpose (`NotSupportedException`): secondary hash/B-tree indexes, constraints beyond the primary
key, generated columns, `ALTER TABLE`, `InsertBatchFromBuffer`.

Pinned by `MvccTableTests` — 12 tests: a transaction's write is visible to it and hidden from everyone else until
commit; a reader keeps its snapshot after a later commit; **an open writer does not block a reader** (R2) and its
value appears on commit; **two transactions on different rows both commit** (R1); **the conflict is the contested row**
(R4); delete/`DeleteByPrimaryKey`/`UpdateByPrimaryKey`; `WHERE` filtering and `ORDER BY`; rollback; a `WHERE` with no
evaluator refused; a table with no explicit primary key refused.

Delivered by the slices after this one: the database-level seam (slice 3), the durable `DROP TABLE` and the reopen
matrix (slice 5), the secondary indexes (slice 6) and the shared `SqlWhereEvaluator` — the table no longer holds a
schema-only shadow `Table` (slice 7). Remaining: the WAL txid/LSN through `GroupCommitWAL`.

### Phase 2b-2, slice 2 — the public engine contracts (done)

The engine's MVCC surface is interfaces, so a host — embedded or the server — depends on contracts and the composition
root decides the implementation:

| Contract | What it is |
|---|---|
| `IMvccStore` | the store: `LastCommitLsn`, `OldestActiveSnapshot`, `VersionCount`, `OpenTransactions`, `Begin()` → `IMvccTransaction`, `AcquireSnapshot()` → `IMvccSnapshot`, `Purge()`, `Checkpoint()`, `Dispose()` |
| `IMvccTransaction` | a unit of work: `Id`, `SnapshotLsn`, `IsFinished`, `Read`, `Write` (throws `MvccWriteConflictException` naming the row), `Scan`, `Commit` → commit LSN, `Rollback`; **disposing an unfinished transaction rolls it back** |
| `IMvccSnapshot` | a pinned reader snapshot (R2): `SnapshotLsn`, `Read`, `Scan` |
| `MvccRow` | `readonly record struct (Key, Value)` — one visible row of a scan |
| `MvccWriteConflictException` | the contested row: `Table`, `Key`, `OwnerTransactionId` |
| `MvccContext` | the ambient scope of a statement: `Use(IMvccTransaction)` / `Use(IMvccSnapshot)`, `CurrentTransaction`, `CurrentSnapshot` — flows with the async context, so it never leaks to another session's statements |
| `MvccServiceCollectionExtensions.AddMvccStore(...)` | the DI registration: a log path, a factory, or a custom `IMvccStore` implementation |

`MvccStore` is the public implementation (the disk-backed store the registration news up); `MvccTransaction` and
`MvccSnapshotLease` stay `internal` behind their interfaces. The transaction is now the object that acts —
`transaction.Write(...)`, `snapshot.Read(...)`, `transaction.Scan(...)` — instead of the store being called with a
handle, and `MvccTable` depends on `IMvccStore`/`IMvccTransaction`/`IMvccSnapshot` only.

Pinned by `MvccStoreTests` (23 tests; new: `DisposingAnUnfinishedTransaction_RollsItBack_AndReleasesItsRow`,
`TheStore_IsResolvedThroughDependencyInjection_AsTheInterface`) and `MvccTableTests` (13 tests; new:
`APinnedSnapshotScope_KeepsTheReaderOnItsMoment_WhileWritersCommit`).

### Phase 2b-2, slice 3 — the `Database` seam (done)

A database can now be opened **multi-writer**: `DatabaseConfig.ConcurrencyMode = ConcurrencyMode.MultiWriter` puts
its tables on the MVCC store, and ordinary SQL — `CREATE TABLE`, `INSERT`, `SELECT`, `UPDATE`, `DELETE` — runs on it,
because `MvccTable` is the `ITable` the SQL layer already speaks. The SQL layer and the parser did not change.

| Piece | What it does |
|---|---|
| `ConcurrencyMode` + `DatabaseConfig.ConcurrencyMode` | `SingleWriter` (the default; every existing database is one) or `MultiWriter`; the mode is read at open and never changes for the instance. A single-file database refuses `MultiWriter` (`NotSupportedException`, directory layout only) |
| `IMultiWriterDatabase` (`Database` implements it) | the host contract: `ConcurrencyMode` and `MvccStore` — the store whose `Begin()`/`AcquireSnapshot()` a host opens per session and per statement; `MvccStore` throws `InvalidOperationException` on a single-writer database, which never creates one |
| the store's log | `<database directory>/mvcc.log`, created lazily on first use and disposed with the database |
| `MvccTableFactory : ITableFactory` | `CREATE TABLE`'s existing factory seam (`_tableFactory.CreateTable` → `ApplySchema`) builds an `MvccTable` instead of a `Table`; the `WHERE` evaluator is the engine's own: a schema-only `Table` the factory hands in (read-only, never initialised for storage) receives the same schema, so a predicate means the same in both layouts |
| `MvccTable.ApplySchema` | the DDL path's single schema call (`TableSchemaDefinition`) fills the table; a schema it does not implement yet is **refused** (`NotSupportedException`) instead of silently ignored: no explicit `PRIMARY KEY`, `AUTOINCREMENT`/`IDENTITY`, generated columns, `CHECK`, `UNIQUE`, `FOREIGN KEY` |
| metadata | a multi-writer table persists its schema in the same `TableMetadataDto` descriptor; on reopen `Load()` rebuilds the `MvccTable` from it (`Database.CreateMvccTable` → `ApplySchema`) instead of opening single-writer record files, and the rows come back from the MVCC log |

Pinned by `MvccDatabaseTests` — 8 tests: SQL on the store (`CREATE`/`INSERT`/`SELECT`/`UPDATE`/`DELETE`); a reopen keeps
schema and rows (and an `INSERT` without a column list works again); **a transaction opened on the store isolates its
write until commit and the reader never waits for the open writer** (R2) and sees the value on commit; **two
transactions on different rows both commit and the same row is the conflict** (R1/R4 at the SQL level —
`MvccWriteConflictException` names `jobs.1`); a keyless table and a `UNIQUE` table are refused; a single-writer
database has no store and still works as before; a single-file database refuses the mode.

Follow-up in the same slice: `CREATE TABLE` asks the factory first, so a multi-writer table gets **no** 0-byte
`<table>.dat` placeholder (the record file is created for a single-writer table only), and `DROP TABLE` on a
multi-writer table is **refused** (`NotSupportedException`) — removing only the catalog entry would let a new table of
the same name read the old rows from the store's log, so the drop waits for a durable drop record there. SQL's `NULL`
arrives from the parser as `DBNull`, which the serializer's type tags do not know: `MvccTable.Encode` maps it to the
null tag, so `''` and `NULL` stay different across a reopen. Pinned by
`MvccDatabaseTests.CreateTable_LeavesNoRecordFile_AndDropIsRefused` and `AReopenRoundTrip_KeepsTypesNullsAndEmptyValues`
(10 `MvccDatabaseTests` in all, 46 MVCC tests).

Known follow-ups (the rest of 2b-2, then phase 3): a durable `DROP TABLE` record in the store (and `ALTER TABLE`);
no secondary indexes yet (a predicate is a scan); the WAL txid/LSN through `GroupCommitWAL`; the reopen round-trip
matrix and the `#913` kill-9 harness on the new mode; and the server side — phase 3 — where `DatabaseTransactionGate`
becomes a snapshot/lock manager in `SharpCoreDB.Server.Core` and R1–R3 of `ConcurrentWriterRequirementTests` flip
green.

What is **not** in the store yet (phase 2b-2, then phase 3):

- **the row store itself**: `Database`/`Table` still write the directory layout; the store's log is its own format
  until the version record moves into the layout (`Table.IsCurrentRecordVersion` + `beginLsn`/`endLsn`) and the WAL
  goes through `GroupCommitWAL`;
- **indexes** (hash/B-tree entries are not versioned today);
- **statement atomicity inside a transaction** (the transaction is the unit; intermediate states of a multi-row
  statement and savepoints are not modelled);
- **DDL**, catalog and schema changes;
- **performance** (the write-path gate has to show the cost of LSN + versions + purge/checkpoint);
- the server side: `DatabaseTransactionGate` becomes a snapshot/lock manager and the `session.HasActiveTransaction`
  semantics get reworked — that is where R1–R3 of `ConcurrentWriterRequirementTests` flip to green.

## 4. Purge and checkpoints

A version whose `endLsn` is at or below the **oldest active snapshot** can never be visible again. Purge = drop those.
The rules to keep it out of PostgreSQL's trouble:

- 64-bit LSN, so nothing ever wraps; no "freeze" pass.
- Purge is incremental and piggybacked on the **existing compaction** — no separate VACUUM-like process, no
  stop-the-world sweep.
- A bounded version store: a long-lived snapshot is the only thing that keeps versions alive, and that is a session's
  own transaction — end it and the next compaction reclaims.

The store's form of this is `Checkpoint()`: with no snapshot open it rewrites the log to the live rows only (one
version per row, tombstones dropped), writes the rewrite to `.compact`, flushes it and moves it over the log
atomically — a kill during a checkpoint leaves either the old log or the new one. With snapshots open (phase 2b-1) it
keeps what the oldest active snapshot reads as well, and `Purge()` drops what no snapshot can see any more, so version
growth is bounded by the oldest open reader — a session's own transaction.

## 5. Decisions (the open questions, settled)

1. **Conflict policy — refuse at once.** A second writer of the same row gets `MvccWriteConflictException` naming the
   row; nothing waits and no deadlock is possible, and the refused transaction keeps every other row it wrote. A
   blocking variant (wait for the holder to commit, re-check) is a server-layer retry policy on top of the same
   first-committer-wins rule and needs no engine change; mapping the refusal to a retryable SQLSTATE (`40001`
   serialization failure) belongs to the server.
2. **Autocommit snapshots — one transaction per statement.** `Begin()` takes the watermark of its moment: an autocommit
   statement is Read Committed by construction, an explicit transaction is Repeatable Read at its BEGIN snapshot. No
   second snapshot mode.
3. **Version chain — a per-row chain in the store's index**, rebuilt from the log on open; the log records carry
   `(tx, table, key, value)` and the commit record the LSN. When phase 2b puts the version into the row store, the PK
   index points at the row's newest version and the chain hangs off it — the existing `IsCurrentRecordVersion` shape
   plus `beginLsn`/`endLsn`.
4. **DDL — stays exclusive.** No DDL inside the store. When the server gate becomes a snapshot/lock manager (phase 3),
   a DDL statement takes an exclusive lock on the database; MVCC transactions run between DDL statements, not during
   one.
5. **Single-file layout — untouched for now.** The new engine has its own format (the `.mvcc` log today; a versioned
   block layout or a new `StorageFormatSwitcher` format when it lands in a database file). Existing `.scdb` files and
   the directory layout keep the single-writer engine; `ConcurrencyMode` is per database (phase 4).

### Layering — which package owns what (SoC)

Server mode is a host on top of the engine, not a mode inside it: a capability that only exists because there is a
server (sessions, wire protocol, per-session coordination, retry policy) belongs in `SharpCoreDB.Server.Core`, and the
engine offers the store and the table it needs through its **public** API. The boundary for this work:

| Piece | Package | Why |
|---|---|---|
| `IMvccStore`, `IMvccTransaction`, `IMvccSnapshot`, `MvccRow`, `MvccWriteConflictException` (contracts); `MvccStore` (implementation), `MvccContext`, `AddMvccStore` (DI), `MvccTable : ITable` | `SharpCoreDB` (`Storage/Mvcc/`) | the public engine contracts and their implementation: log, LSNs, visibility, per-row first-committer-wins, the ambient statement scope and the table the SQL layer speaks — the same for an embedded database and a server |
| the `Database` seam: `ConcurrencyMode`, `IMultiWriterDatabase`, the table factory and catalog metadata (`Load`/`SaveMetadata`) | `SharpCoreDB` | the database format and catalog are the engine's |
| the session registry, the snapshot/lock manager that replaces `DatabaseTransactionGate`, `session.HasActiveTransaction`, the retry policy that maps a conflict to SQLSTATE `40001`, advisory locks, pg-wire `FOR UPDATE` row locks, pg catalogs, RLS/tenant settings | `SharpCoreDB.Server.Core` | server mode: sessions and wire — nothing of it is needed by an embedded `Database` |
| `ConcurrentWriterRequirementTests`, `#913` harness | `tests/` | the acceptance side |

The server consumes the engine through public API only. `InternalsVisibleTo("SharpCoreDB.Server.Core")` was removed:
the three engine SQL utilities the wire layer genuinely needs — `QualifiedName` (schema-qualified identifier
splitting), `SqlLiteralScanner` (the parser's literal rules, so `$n` translation reads quotes the same way) and
`SqlParser.InformationSchemaViewColumns` — are public engine API now; everything else the server calls was already
public.

### Phase 3, slice 1 — the server's sessions on the store (done)

A hosted database can be opened multi-writer: `DatabaseInstanceConfiguration.ConcurrencyMode = ConcurrencyMode.MultiWriter`
(server config, default `SingleWriter`) → `DatabaseConfig.ConcurrencyMode` at open. `DatabaseInstance.IsMultiWriter`
tells the paths apart and `DatabaseInstance.MvccStore` hands out the store (`IMultiWriterDatabase.MvccStore`); a
session's open transaction is an `IMvccTransaction` held on the session (`ClientSession.MvccTransaction`). One class
owns the server's side of the deal — `SharpCoreDB.Server.Core/Transactions/MvccSessionTransactions` — so the rest of the
server calls it and never touches a store directly:

| Hook | What it does on a multi-writer database |
|---|---|
| `MvccSessionTransactions.Begin` (from `DatabaseService.BeginTransaction` and `PgWireTransaction.Start`) | `store.Begin()` — the snapshot is the committed watermark now; two sessions may begin at once |
| `MvccSessionTransactions.WriteAsync` / `Run` (from `DatabaseService.ExecuteWriteAsync` and `PgWireTransaction.RunAsync`) | inside the session's `MvccContext.Use(tx)` when it has one, otherwise an autocommit statement — **no gate, no buffered-INSERT coordinator** |
| `MvccSessionTransactions.ReadAsync` + the query path's scope in `DatabaseService.ExecuteQuery` (`PgWireTransaction.RunAsync` for pg-wire) | inside the session's transaction when it has one, otherwise at `store.AcquireSnapshot()` — a reader never waits for an open writer (R2) and never sees an uncommitted version |
| `MvccSessionTransactions.End` (from `EndTransactionAsync` and `PgWireTransaction.EndAsync`) | `tx.Commit()` / `tx.Rollback()` + dispose; a failed commit is rolled back before it is reported |
| `SessionManager.RemoveSessionAsync` | a vanished session's transaction is rolled back, so no version stays live and its row claims are released |

The single-writer engine is untouched: every path branches on `DatabaseInstance.IsMultiWriter`, and the gate, the
storage transaction and the #613 coordinator keep running exactly as before for a `SingleWriter` database.

Pinned by `tests/SharpCoreDB.Server.IntegrationTests/MvccServerTransactionsTests.cs` — 4 tests through the gRPC service
on a multi-writer fixture: **R1** (two open UPDATEs on different rows both complete, both commit and their rows read
back), **R2** (a reader completes while a writer is open and sees the committed row, not the writer's version), **R3**
(committing a second session does not wait for the first, and its row is visible afterwards), **R4** (the contested row
is refused — the RPC error names `cw_mvcc.1` — and the session's other row still commits). The default CI run includes
them (no `Category=Manual`).

The acceptance file is flipped with this slice: `ConcurrentWriterRequirementTests` hosts its database
`ConcurrencyMode.MultiWriter`, the `Category=Manual` trait is off, and **R0–R3 pass unchanged (4/4)** — the default CI
run enforces them.

Still to do for phase 3 (after slices 2–3 below): R6 — pg-wire `FOR UPDATE` / `NOWAIT` / `SKIP LOCKED` row locks and
the advisory locks on the store; `PgWireTransaction`'s pg-wire shapes are pinned for the concurrent-writer cases by
`PgWireMvccTransactionsTests`.

### Phase 3, slice 2 — the conflict as a retryable answer, R4 in the acceptance file, the wire pinned (done)

| Piece | What it does |
|---|---|
| the conflict on gRPC | `DatabaseService.ExecuteNonQuery` maps `MvccWriteConflictException` to `RpcException(StatusCode.Aborted, …)` — the retryable status, the gRPC counterpart of SQLSTATE `40001` — instead of the generic `Internal` |
| the conflict on the wire | `BinaryProtocolHandler.ErrorCode` maps it to SQLSTATE `40001` (`serialization_failure`), beside the gate's `55P03` |
| R4 in the acceptance file | `ConcurrentWriterRequirementTests.R4_TheContestedRowIsRefused_NotTheDatabase`: the second writer of the same row gets `Aborted` with `cw_req.1` in the detail, the session keeps its other row, and both transactions commit |
| the wire path pinned | `PgWireMvccTransactionsTests` (Npgsql loopback, multi-writer fixture): two open transactions on different rows commit while a reader sees the committed state and each writer its own uncommitted write; a contested row answers SQLSTATE `40001` with the row named |

The acceptance file now runs R0–R4 in the default CI run; R5 is covered by the #913 harness (slice 3 below). What
remains for phase 3 is R6 — the pg-wire `FOR UPDATE` / `NOWAIT` / `SKIP LOCKED` row locks and the advisory locks on the
store.

### Phase 3, slice 3 — R5: the #913 kill-9 harness on the multi-writer database (done)

The durability harness (`tests/SharpCoreDB.Server.IntegrationTests/DurabilityKill9Tests.cs`, `Category=Manual`) now has a
multi-writer variant: `Kill9Server.StartAsync(durability, ct, concurrencyMode: "MultiWriter")` puts
`"ConcurrencyMode": "MultiWriter"` in the hosted database's config and points it at a directory path (the mode is the
directory layout's). `FullSync_MultiWriter_EveryAcknowledgedCommitSurvives_TwoKillPoints` drives four PostgreSQL-wire
writers over Npgsql, kills the server process twice (once after a fixed number of acknowledged commits, once at a random
instant under load, with no graceful shutdown), restarts it on the same directory and asserts the contract: every
acknowledged row is present exactly once and whole, the database opens without recovery errors, and a further write
works. Measured: **941 acknowledged commits across two kill points, all present after the restarts** — the data
directory holds `meta.dat` (the schema descriptor) and `mvcc.log` (the store, recovered from its log; a torn tail is cut
off at the last good record and an uncommitted transaction is ignored).

### Phase 3, slice 4 — R6: row locks on the store (done)

`SELECT … FOR UPDATE [NOWAIT | SKIP LOCKED]` locks **rows**, not the database, on a multi-writer database:

| Piece | What it does |
|---|---|
| `RowLockRegistry` (per hosted database, `DatabaseInstance.RowLocks`) | the row locks: a claim is a `(table, key)` → session; `TryClaim` (no wait), `WaitAsync` (bounded by the gate's timeout), `ReleaseSession`. One lock manager for the rows of the database, never one lock for the database |
| `BinaryProtocolHandler.ApplyRowLocksAsync` | after a statement whose locking clause was rewritten (`PgWireSql.RewriteWithOutcome`), the selected rows are claimed for the session: `SKIP LOCKED` leaves the rows another session holds out of the result, `NOWAIT` answers SQLSTATE `55P03`, plain `FOR UPDATE` waits (the gate's timeout) and then answers `55P03`; the key is the row's primary-key value in invariant text (from `ITable.PrimaryKeyIndex`) |
| the notice | none on a multi-writer database — the clause is applied, not dropped (`PgWireLockingNoticeAsync` still sends the issue #912 notice on the single-writer engine, where the statement runs under the gate) |
| when the locks end | with the transaction (`PgWireTransaction.EndAsync`, `DatabaseService.EndTransactionAsync`) or with the session (`SessionManager.RemoveSessionAsync`); in autocommit the claim is checked but not remembered, because the transaction is the statement |
| advisory locks | unchanged — their own registry beside the row locks and the gate on either engine; pinned beside an open write transaction |

Pinned by `PgWireMvccRowLockTests` (4, Npgsql loopback on a multi-writer fixture): two workers claim different rows with
`SKIP LOCKED` (worker one holds row 1, worker two is handed row 2, a second ask for row 1 is empty) and the lock ends
with the commit (row 1 free again); `NOWAIT` on a row another session holds answers SQLSTATE `55P03`; plain `FOR UPDATE`
on a different row does not wait for the other open transaction; and `pg_try_advisory_xact_lock` answers beside an open
write transaction.

With R0–R6 met, the requirement's functional surface is complete; slices 5–8 below land the durable `DROP TABLE`, the
reopen matrix on the multi-writer layout, the store-backed secondary indexes, the shared `SqlWhereEvaluator` and the
store's log as the WAL. Phase 2b-2 is complete; what remains is phase 4 (opt-in then default `MultiWriter` per
database).

### Phase 2b-2, slice 5 — durable `DROP TABLE` and the reopen matrix on the multi-writer layout (done)

| Piece | What it does |
|---|---|
| `IMvccStore.DropTable(table)` | writes a drop record (log payload type 5: commit LSN + table name) and flushes it to disk **before** the table's version chains and row claims are removed — a reopen of the log never resurrects the rows. DDL is exclusive (design §5 decision 4): the drop is refused (`InvalidOperationException`) while a transaction or a snapshot lease is open. Recovery replays the record: it removes the chains built so far and any pending write to the table |
| `SqlParser` DDL | `DROP TABLE` on an `MvccTable` drops the store's rows through the database's `IMultiWriterDatabase.MvccStore` instead of refusing; the catalog entry and the (absent) record file follow the existing path, so a new table of the same name — in the same session or after a reopen — starts empty |
| the reopen matrix | `ReopenRoundTripMatrixTests` gains the variant `directory-mvcc-multi-writer` (`DatabaseConfig { ConcurrencyMode = MultiWriter }`): the same empty ↔ non-empty scenario the four single-writer variants run (seed, reopen, updates flipping empty↔non-empty, delete-after-update, inserts, three reopens), now over the store's log + the schema descriptor |

Pinned by `MvccStoreTests` (`DropTable_RemovesTheRowsDurably_AndAReopenNeverResurrectsThem`,
`DropTable_WithAnOpenTransactionOrLease_IsRefused` — 25 in all), `MvccDatabaseTests`
(`CreateTable_LeavesNoRecordFile_AndDropRemovesTheRows`, `ADroppedMultiWriterTable_DoesNotComeBackAfterAReopen` — 11
in all) and `ReopenRoundTripMatrixTests` (6 — 5 theory cases + 1 fact).

### Phase 2b-2, slice 6 — secondary indexes on the store's table (done)

| Piece | What it does |
|---|---|
| the declaration | `MvccTable` keeps the declared index definitions (`RegisterIndexDefinition`, `CreateHashIndex`/`CreateBTreeIndex`, `HasIndex`, `RemoveIndexDefinition`, `RegisteredIndexDefinitions`) in the same `PersistedIndexDto` shape a single-writer table uses, so `CREATE INDEX` in the DDL path, `information_schema.indexes` and the metadata descriptor all see it. An index covers **one column** and is **not** unique: a multi-column index or a `UNIQUE`/vector index is refused with `NotSupportedException` — the primary key stays the one enforced key |
| the map | per indexed column a value → row keys map, built from the rows the current context sees (`ReadRows`) and rebuilt on the first lookup after any write (`RunWrite`/`ApplySchema` flag it dirty). An index only narrows the candidates: every candidate row is re-read through the reader's own transaction/snapshot, so a stale entry can cost time but can never change an answer |
| persistence | the definitions travel in the table descriptor (`Indexes` in `SaveMetadata`), and the reopen path registers them again (`ReadIndexDefinitions` in the multi-writer branch of `Load`); the map itself is rebuilt from the store's rows |
| lookups | `FindByIndex` uses the map when the column has an index and scans otherwise; `GetHashIndexStatistics` reports `(UniqueKeys, TotalRows, AvgRowsPerKey)` from the map; `Database.FindByIndex(table, column, value)` reaches it through the `ITable` seam |

Pinned by `MvccTableTests` (`AnIndex_AnswersLookupsAcrossWrites_AndReportsItsStatistics`,
`AnIndex_SeesATransactionsOwnWrites_AndNotAConcurrentWriters`, `AUniqueIndex_IsRefused_AndAnIndexCanBeRemoved` — 16 in
all) and `MvccDatabaseTests` (`CreateIndex_OnAMultiWriterTable_ServesLookups_AndSurvivesAReopen`,
`AUniqueIndex_OnAMultiWriterTable_IsRefused` — 13 in all): 54 MVCC tests green.

### Phase 2b-2, slice 7 — the shared WHERE evaluator, no shadow table (done)

| Piece | What it does |
|---|---|
| `SqlWhereEvaluator` (`Services`, internal) | the engine's WHERE semantics in one class: three-valued `NOT`, bare truth tests, computed operands (`strftime(...) = ...`), `IN`/`NOT IN`, `LIKE`/`BETWEEN`/`GLOB`, collation- and locale-aware string comparison, affinity-aware comparison of numbers, and the memoized top-level tokenization. The schema — column order, collations, locale names — is read through the delegates the owner hands in, so the evaluator follows the owner's schema as it changes instead of keeping a copy that could drift |
| `Table` | `EvaluateWhere`, `EvaluateConditionWithCollation`/`EvaluateConditionWithLocale` (public API, kept) now delegate to its `SqlWhereEvaluator`; the duplicated cache and `EvaluateInOperator` helpers are gone from the table |
| `MvccTable` | takes no `matches`/`evaluator` constructor arguments and the factory creates no schema-only `Table` per table: the table builds the shared evaluator over its **own** columns/collations/locales. `MvccTableFactory` is `MvccTableFactory(IMvccStore store)` — the `IStorage`/`DatabaseConfig` it needed only for the shadow table are gone |

Pinned by `MvccTableTests.Where_IsTheEnginesSharedEvaluator_NoInjectedEvaluatorAndNoShadowTable` (comparison, key
range, `LIKE`, `IN`, `IS NULL`, compound `AND`/`OR` on a table that was handed no evaluator at all) — 16 tests in the
class, 54 MVCC tests green; the single-writer path keeps its own suite (WHERE/collation/SqlParser filters green).

### Phase 2b-2, slice 8 — the store's log *is* the WAL (done; closes phase 2b-2)

Decision: a multi-writer database is not given a second WAL. `<db>/mvcc.log` already is one — every commit writes its
write set and a commit record carrying the transaction id and the commit LSN, checksummed, and `Flush(flushToDisk:
true)` before the commit is acknowledged; recovery replays exactly that log (torn tail cut at the first bad record) and
restores the watermark, the next transaction id and the next LSN from it. `GroupCommitWAL` (the single-writer engine's
optional async batching WAL, `UseGroupCommitWal`) has a different record format, no LSN semantics and a background
flusher, so routing the store's log through it would be a rewrite of the durability path for no correctness gain.

| Piece | What it does |
|---|---|
| `Database` | `UseGroupCommitWal` no longer creates a `GroupCommitWAL` when `ConcurrencyMode == MultiWriter` — a multi-writer database directory has `mvcc.log` and no `wal-<instance>.log`; the rows' durability never depended on that file and nothing replays it |
| the contract | the WAL's identity is on the public surface: `IMvccTransaction.Id` (the transaction id the records carry), `IMvccTransaction.SnapshotLsn`/`IMvccSnapshot.SnapshotLsn`, and `IMvccStore.LastCommitLsn` (the durable watermark) |
| pinned | `MvccStoreTests.TheLogIsTheWal_EveryCommitCarriesItsTransactionIdAndCommitLsn_AcrossAReopen` (ids 1→2→3, LSNs 1→2→3, `LastCommitLsn` and the next LSN and id restored from the log after a reopen) and `MvccDatabaseTests.AMultiWriterDatabase_DoesNotOpenTheEngineWal_ItsOwnLogIsTheWal` (`mvcc.log` present, no `wal-*.log`, data intact after a reopen with `UseGroupCommitWal = true`) — 56 MVCC tests green |

Open performance item (not a correctness gap, recorded so it is not lost): **group commit** — batching concurrent
commits' fsyncs into one `Flush(true)`. Today each commit pays its own fsync; the log's record order (LSN) is the order
of the flushes, and the kill-9 harness (R5) pins the durability. Batching needs an ordered apply phase (a commit whose
LSN is n must not become visible before n−1), which is why it is a separate, measured change rather than a pass-by.

## 6. How it would land (phases, no dates)

| Phase | Work | Gate |
|---|---|---|
| 1 — **done** (spike) | model + rules + crash recovery, proven in the test tree | 9 green spike tests; nothing in `src/` |
| 2a — **done** | `MvccStore`: log-structured version records on disk, commit records + fsync, version-aware index, RW locks, length+checksum torn-tail recovery, checkpoint | 18 green `MvccStoreTests`; `internal` in `src/`, not wired |
| 2b-1 — **done** | snapshots in sessions: `AcquireSnapshot`/`MvccSnapshotLease`, `OldestActiveSnapshot`, `Purge()`, a checkpoint with snapshots open (log record types 3/4) | 21 green `MvccStoreTests` (4 new) |
| 2b-2 — **done** (slices 1–8) | slice 1: `MvccTable : ITable` on the store, ambient scope, `Scan`/`ScanAt`. Slice 2: the public engine contracts `IMvccStore`/`IMvccTransaction`/`IMvccSnapshot` (+ `MvccRow`, `MvccWriteConflictException`, `MvccContext`, `AddMvccStore` DI). Slice 3: the `Database` seam — `ConcurrencyMode.MultiWriter`, `IMultiWriterDatabase`, `MvccTableFactory`, `MvccTable.ApplySchema`, metadata persist/reopen on the store. Slice 4 (follow-up): no record-file placeholder, `NULL` round-trips, `Database_Index_Lookup_FasterThanScan` de-flaked. Slice 5: durable `DROP TABLE` (drop record type 5 + recovery), `DROP TABLE` in the DDL path, the reopen round-trip matrix variant `directory-mvcc-multi-writer`. Slice 6: secondary indexes on `MvccTable` — declared definitions (`CREATE INDEX`, `information_schema.indexes`, descriptor persistence), a per-reader value → row keys map rebuilt after writes, `FindByIndex`/`GetHashIndexStatistics`, `UNIQUE`/multi-column/vector refused. Slice 7: the shared `SqlWhereEvaluator` — the predicate semantics move out of `Table` into one class both layouts call, `MvccTable` takes no injected evaluator and `MvccTableFactory` creates no schema-only shadow `Table`. Slice 8: the store's log **is** the WAL — no `GroupCommitWAL` for a multi-writer database, txid/LSN pinned across a reopen; group commit (fsync batching) recorded as a measured perf follow-up | slice 1: 12 `MvccTableTests`; slice 2: `MvccStoreTests` 23 + `MvccTableTests` 13; slice 3: 10 `MvccDatabaseTests`; slice 5: `MvccStoreTests` 25 + `MvccDatabaseTests` 11 (49 MVCC tests) + `ReopenRoundTripMatrixTests` 6; slice 6: `MvccTableTests` 16 + `MvccDatabaseTests` 13 (54 MVCC tests); slice 7: same 54 + 701 WHERE/collation/SqlParser single-writer tests; slice 8: `MvccStoreTests` 26 + `MvccDatabaseTests` 14 (56 MVCC tests) |
| 3 — server (slices 1–4 **done**) | slice 1: the server hosts a multi-writer database — `DatabaseInstanceConfiguration.ConcurrencyMode`, `DatabaseInstance.IsMultiWriter`/`MvccStore`, `ClientSession.MvccTransaction`, `MvccSessionTransactions`, hooks in `DatabaseService`, `PgWireTransaction`, `SessionManager`; the acceptance fixture moved to `MultiWriter` and the `Category=Manual` trait came off. Slice 2: the conflict is a retryable answer (gRPC `Aborted`, SQLSTATE `40001`), R4 in the acceptance file, the pg-wire path pinned. Slice 3: R5 — the #913 kill-9 harness on the multi-writer database. Slice 4: R6 — row locks on the store (`RowLockRegistry`: `FOR UPDATE`/`NOWAIT`/`SKIP LOCKED`, released with the transaction or the session) and advisory locks pinned beside an open write transaction | slice 1: 4 `MvccServerTransactionsTests` + `ConcurrentWriterRequirementTests` R0–R3; slice 2: R4 + 2 `PgWireMvccTransactionsTests`; slice 3: `DurabilityKill9Tests.FullSync_MultiWriter_…` (Manual); slice 4: 4 `PgWireMvccRowLockTests` |
| 4 — default | opt-in `ConcurrencyMode = MultiWriter` per database, then default for new databases; single-writer stays a mode | write-path gate, format compatibility, docs |

### Phase 4 readiness — what a default flip still needs

The opt-in path is complete and in use by the server (`DatabaseInstanceConfiguration.ConcurrencyMode`); flipping the
**default** for new databases is held back by feature parity, not by the concurrency core. A multi-writer table
refuses, with `NotSupportedException` (never silently), the DDL a default database would hit every day:

| Gap | Why it blocks the default |
|---|---|
| `AUTOINCREMENT` / `IDENTITY`, a table without an explicit `PRIMARY KEY` (the hidden `_rowid`) | the store's chain key *is* the primary key text; `id INTEGER PRIMARY KEY` is required today |
| `UNIQUE` constraints and `UNIQUE` / multi-column / vector indexes | only the primary key is an enforced key |
| `CHECK`, `FOREIGN KEY`, generated columns | not evaluated on the store |
| `ALTER TABLE` (add/drop/rename column) | the schema is fixed for the life of a table's descriptor; DDL is exclusive |
| `InsertBatchFromBuffer` | the batch import path writes the record files, not the store |
| group commit (fsync batching) | each commit pays its own `Flush(true)`; the write-path performance gate has to be measured before a default moves |
| ~~a format marker for the layout~~ — **landed** (unreleased, after 2.3.18) | a multi-writer directory now carries `mvcc.layout` (`Database.EnsureConcurrencyLayout`), and a single-writer open of a directory holding that marker — or the store's `mvcc.log`, for a directory that predates it — is refused with an `InvalidOperationException` that names `ConcurrencyMode.MultiWriter`, instead of reading the single-writer record files (which hold none of the rows) and reporting an empty database. Pinned by `MvccDatabaseTests` (marker written, single-writer open refused, log-only directory refused, single-writer database untouched) |

Until those land, `MultiWriter` stays opt-in per database and `SingleWriter` stays the default — which keeps the
single-writer engine, its format and its performance exactly as they are.

## 7. References

- `src/SharpCoreDB/Storage/Mvcc/`: `IMvccStore.cs`, `IMvccTransaction.cs`, `IMvccSnapshot.cs`, `MvccRow.cs`,
  `MvccWriteConflictException.cs` and `MvccServiceCollectionExtensions.cs` (the public contracts and the DI
  registration); `MvccStore.cs` (the disk-backed implementation, with `MvccTransaction.cs` and `MvccSnapshotLease.cs`
  behind their interfaces), `MvccContext.cs` (the ambient statement scope), `MvccTable.cs` (the row table on the
  store) and `MvccTableFactory.cs` (the `ITableFactory` of a multi-writer database). The `Database` seam:
  `src/SharpCoreDB/ConcurrencyMode.cs`, `Interfaces/IMultiWriterDatabase.cs` and
  `Database/Mvcc/Database.Mvcc.cs` (`MvccStore`, `CreateMvccTable`, `ToMvccSchema`), wired from
  `Database/Core/Database.Core.cs` (`Load`/`SaveMetadata`/dispose) and `Database/Execution/Database.Execution.cs`
  (the factory). Proof: `tests/SharpCoreDB.Tests/Mvcc/` — `MvccStoreTests.cs`, `MvccTableTests.cs`,
  `MvccDatabaseTests.cs`. The phase-1 spike files were promoted into the store and removed.
- [`CONCURRENT_WRITERS_REQUIREMENT.md`](CONCURRENT_WRITERS_REQUIREMENT.md) — R-CW, the requirement and its red
  acceptance tests (`tests/SharpCoreDB.Server.IntegrationTests/ConcurrentWriterRequirementTests.cs`).
- Engine pieces the production work builds on: `Table.IsCurrentRecordVersion`, `GroupCommitWAL.Batching`
  (`Flush(flushToDisk: true)`), `StorageFormatSwitcher`, `Table.Compaction`.
- Issues: `#917` (requirement), `#913` (kill-9 harness), `#912` / `#914` (row-locking clauses, advisory locks).

