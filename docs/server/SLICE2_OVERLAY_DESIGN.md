# Design — #564 slice 2: non-blocking buffered read-through overlay (issue #613)

**Status:** implemented (buffered read-through overlay; groundwork #619, overlay in the #613 slice-2 PR). Slice 1
(logical begin + serialized write-transaction ownership, #607/#608) remains the fallback for reads that cannot be
overlaid. Context lives in [`PER_SESSION_TRANSACTION_ISOLATION.md`](PER_SESSION_TRANSACTION_ISOLATION.md).

## Goal

Remove slice 1's serialization window: two transactions can be open at the same time and read/write without waiting on
each other, with per-session write buffering plus a read-your-writes overlay and no dirty reads.

## The enabling finding

`Table.EvaluateWhere(Dictionary<string, object> row, string where)` and `MatchesWhere`
(`DataStructures/Table.Scanning.cs`) already evaluate a WHERE over a row dictionary, and the single-file path has its
own `SingleFileTable.EvaluateCondition`. The overlay therefore does **not** need its own SQL evaluator — it needs a
mode-agnostic predicate surface (see decision 2).

## Decisions (owner, 2026-12-07)

1. **Auto-increment ids are visible at commit**, not at statement time: an in-transaction `SELECT` does not show a new
   id until commit. (Reserving ids at buffer time is deferred.)
2. **Expose the evaluator through `public MatchesPredicate(Dictionary<string, object> row, string? where)` wrappers on
   both concrete table types** — `Table` (delegates to `EvaluateWhere`) and `SingleFileTable` (delegates to
   `EvaluateCondition`). An explicit contract, and **no `ITable` change** (adding a member to the interface would break
   every other implementer/mock). The overlay resolves whichever concrete type the hosted table is. Visibility only, no
   storage-semantics change.

## Model (per-session `SessionTransaction`)

- **Begin** = logical (no storage tx, no gate).
- **Write in tx** = row-level policy validation → **buffer** an ordered `List<BufferedStatement>`. Nothing reaches the
  engine.
- **Read in tx** = run the query against committed state, then apply the overlay:
  - `INSERT` (single row): add the row when the query WHERE matches (`MatchesWhere`).
  - `UPDATE`/`DELETE` (conjunctive equality/literal predicates): find the affected committed rows via `MatchesWhere`,
    then apply the delta.
  - `ORDER BY`/`LIMIT` applied in memory over the combined set.
- **Commit** = take the gate + `BeginStorageTransactionOnly`, replay the buffer with `ExecuteSQL`,
  `CommitStorageTransaction`, release the gate. Atomic and serialized.
- **Rollback** = discard the buffer (free). **Vanishing session** = discard the buffer (stronger than #563).

## Supported subset (slice 2)

Single-row `INSERT`; `UPDATE`/`DELETE` with conjunctive equality/literal predicates; `SELECT` on the same table
(WHERE/ORDER/LIMIT); no JOIN/aggregate-UDF/vector/graph in-tx; tables without a primary key allow `INSERT` + read-overlay
only (no `UPDATE`/`DELETE` in-tx). Anything else inside a transaction → `FailedPrecondition` (never answered wrongly).

## Concurrency / conflicts

Last-writer-wins for slice 2; an optimistic write-write check is a later addition. The storage transaction exists only
during commit.

## Tests (red first)

1. Two sessions begin and write concurrently without blocking.
2. A's buffered write is invisible to B and visible to A.
3. A's rollback leaves no row.
4. A's commit is visible to a later B read.
5. Concurrent commits serialize.
6. An unsupported statement inside a transaction fails with `FailedPrecondition`.
7. The non-transactional path + reopen matrix + format canaries + write-path gate stay green.

## Components

- New `src/SharpCoreDB.Server.Core/Transactions/`: `SessionTransactionCoordinator.cs`, `BufferedStatement.cs`,
  `StatementClassifier.cs`, `RowDelta.cs`, `OverlayEvaluator.cs`.
- `public MatchesPredicate` wrappers on `Table` and `SingleFileTable` (engine visibility only; no `ITable` change).
- Hooks in `DatabaseService` (`ExecuteNonQuery`, `ExecuteQuery`, `Begin`/`Commit`/`Rollback`) and
  `SessionManager.RemoveSessionAsync`.
