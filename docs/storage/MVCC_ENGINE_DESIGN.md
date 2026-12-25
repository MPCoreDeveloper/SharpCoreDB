# MVCC engine design — the model for requirement R-CW

**Status:** design record with a proven spike. Not in the product code: the spike lives in the test tree
(`tests/SharpCoreDB.Tests/Mvcc/`) and nothing in `src/` is touched. Requirement:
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
other rows are untouched (R1, R4). Whether the second writer is refused at once (the spike) or waits and re-checks
(READ COMMITTED behaviour) is an open question in §6.

**Commit** = assign `commitLsn` → append the write set + a commit record to the WAL → `Flush(flushToDisk: true)` →
only then make the versions visible and advance the watermark. When `Commit` returns, the commit is durable; when it
does not return (kill), no record is on disk and nothing is visible after a reopen (R3, R5).

**Recovery** replays the WAL in order: a torn last record is discarded, a transaction without a commit record is
ignored, a committed one is applied at its commit LSN. A torn tail is terminated before new records are appended, or
the next record would be glued to it (the spike's crash test found exactly that).

## 3. The spike — what it proves, and what it does not

`tests/SharpCoreDB.Tests/Mvcc/MvccSpikeEngine.cs` is a ~370-line prototype of exactly the rules above: an in-memory
version list with commit-LSN visibility, per-row claims, and a text WAL with a commit record, flushed on commit.
`MvccSpikeEngineTests` is its proof — **9 tests, green in 0.31 s** (Windows, Release, net11.0):

| Test | What it shows |
|---|---|
| `R1_TwoTransactionsWritingDifferentRows_BothMakeProgressAndCommit` | two open transactions write and commit without touching each other |
| `R1_TwentyConcurrentTransactions_EachOnItsOwnRow_AllCommitAndAllAreVisible` | 20 parallel writers, 20 commit LSNs, every row visible |
| `R2_AReaderIsNotBlockedByAnOpenWriter_AndSeesItsSnapshot` | a reader behind an open writer reads the old committed value; after the commit its snapshot still sees it; a later transaction sees the new one |
| `R3_CommitOfOneTransaction_DoesNotWaitForAnotherOpenTransaction` | a commit lands while another transaction is open; the open one's write stays invisible |
| `R4_WritersOfTheSameRow_ConflictIsConfinedToThatRow` | the conflicting writer is refused with the row named; its other rows still commit; the row frees when the holder ends |
| `Rollback_DiscardsTheWrites_AndReleasesTheRow` | nothing is left behind, the version count returns, the row is free |
| `Crash_ACommittedTransactionIsOnDisk_AnOpenOneIsNot` | after a "kill" (instance dropped) a reopen finds the acknowledged commit and not the open write, and the watermark resumes |
| `Crash_ATornLastRecord_IsDiscarded_AndTheNextWriteStillLands` | a half-written record is ignored, recovery terminates it, and the next commit survives the next reopen |
| `Reopen_AppliesCommitsInLsnOrder_SoTheLatestVersionWins` | two commits on the same row: the reopen returns the later version |

It does **not** prove, and the production work still has to:

- the **buffer/page layout** (this spike holds all versions in memory — a real store needs a version record on disk and
  a way to find the visible one without a full scan: a per-row version chain or an index that is version-aware);
- **indexes** (hash/B-tree entries are not versioned today);
- **statement atomicity** (the spike commits whole transactions; a multi-row statement's intermediate states and
  savepoints are not modelled);
- **DDL**, catalog and schema changes;
- **performance** (the write-path gate has to show the cost of LSN + versions + purge);
- the server side: `DatabaseTransactionGate` becomes a snapshot/lock manager and the `session.HasActiveTransaction`
  semantics get reworked — that is where R1–R3 of `ConcurrentWriterRequirementTests` flip to green.

## 4. Purge (designed here, not built in the spike)

A version whose `endLsn` is at or below the **oldest active snapshot** can never be visible again. Purge = drop those.
The rules to keep it out of PostgreSQL's trouble:

- 64-bit LSN, so nothing ever wraps; no "freeze" pass.
- Purge is incremental and piggybacked on the **existing compaction** — no separate VACUUM-like process, no
  stop-the-world sweep.
- A bounded version store: a long-lived snapshot is the only thing that keeps versions alive, and that is a session's
  own transaction — end it and the next compaction reclaims.

## 5. Open questions (to settle before production)

1. **Conflict policy for the second writer of a row**: refuse at once (spike) or wait until the holder commits and then
   re-check (PostgreSQL READ COMMITTED)? Refusal is simpler and deadlock-free; waiting matches client expectations
   more closely.
2. **Statement-level snapshots** for autocommit: watermark at statement start (Read Committed) — as designed — or the
   transaction's snapshot everywhere (the spike)?
3. **Where the version chain lives**: a per-row chain pointer in the PK index, or the index pointing at the "current"
   version plus rule §2 (the engine's `IsCurrentRecordVersion` is one `beginLsn` away from it).
4. **DDL**: schema lock (Sch-M in SQL Server terms) over a database, or keep DDL on a (now rarely held) gate?
5. **Single-file layout**: its pages/blocks could carry the same per-version LSN, or the new engine starts as a new
   format version (`StorageFormatSwitcher`) and old files keep the single-writer engine.

## 6. How it would land (phases, no dates)

| Phase | Work | Gate |
|---|---|---|
| 1 — **done (spike)** | model + rules + crash recovery, proven in the test tree | 9 green spike tests; nothing in `src/` |
| 2 — engine | version records on disk in one storage layout, version-aware PK index, WAL with txid/LSN through the existing `GroupCommitWAL`, recovery | reopen round-trip matrix + the #913 harness on the new mode |
| 3 — server | `DatabaseTransactionGate` → snapshot/lock manager; `session.HasActiveTransaction` reworked; pg-wire row locks (`FOR UPDATE`/`NOWAIT`/`SKIP LOCKED`) on top | `ConcurrentWriterRequirementTests` R1–R3 turn green, trait off |
| 4 — default | opt-in `ConcurrencyMode = MultiWriter` per database, then default for new databases; single-writer stays a mode | write-path gate, format compatibility, docs |

## 7. References

- `tests/SharpCoreDB.Tests/Mvcc/MvccSpikeEngine.cs`, `MvccSpikeEngineTests.cs` — the spike and its proof.
- [`CONCURRENT_WRITERS_REQUIREMENT.md`](CONCURRENT_WRITERS_REQUIREMENT.md) — R-CW, the requirement and its red
  acceptance tests (`tests/SharpCoreDB.Server.IntegrationTests/ConcurrentWriterRequirementTests.cs`).
- Engine pieces the production work builds on: `Table.IsCurrentRecordVersion`, `GroupCommitWAL.Batching`
  (`Flush(flushToDisk: true)`), `StorageFormatSwitcher`, `Table.Compaction`.
- Issues: `#917` (requirement), `#913` (kill-9 harness), `#912` / `#914` (row-locking clauses, advisory locks).

