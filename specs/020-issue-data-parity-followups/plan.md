# Implementation Plan: Data-correctness follow-ups #1160–#1163

**Spec**: `specs/020-issue-data-parity-followups/spec.md`

## Technical Approach

### #1160 Close rollback and directory ALTER lock
- `SharpCoreDBConnection.Close` and `Database.RollbackOpenBatchTransactionOnDispose` call `CancelBatchUpdate()` so a
  successful rollback discards the transaction's recovery image (`DiscardTransactionUndoImage`, delete `batch.undo`,
  restore/delete `ddl.undo`), matching SQL `ROLLBACK`. Remove the keep-image variant.
- Update `UncommittedTransactionKillTests.AnAbandonedTransaction_IsUndoneOnTheNextOpen` to assert close-time rollback
  and journal cleanup; process-kill coverage stays in the existing child-process probe tests.
- Add a shared-access `ReadAllBytes` helper (open with `FileShare.ReadWrite | FileShare.Delete`) and use it for the
  pre-DDL data-file snapshot in `SqlParser.DDL` (bytesBeforeAlter/bytesBeforeDrop) and
  `Database.BatchUpdateTransaction.SnapshotDdlUndoFile`, because the cached in-place write handle allows only
  shared read/write/delete opens.

### #1161 Parameterized UPDATE foreign keys and key coercion
- Expose `SqlForeignKeyEnforcement.HasForeignKeyWork` internally; in `ExecuteUpdateWithParameters`, return `false`
  (binder/text fallback) when the table has foreign-key work so `SqlForeignKeyEnforcement.BeforeUpdate` runs.
- Add exact key conversion (`TryConvertKeyParameter`) for the parameterized PK fast paths in UPDATE and DELETE:
  accept integral values that fit, reject fractions, non-numeric text and overflow, and fall back to the general
  predicate/text path so SQLite comparison semantics decide (no row).

### #1162 UPDATE/DELETE triggers
- In `ExecuteUpdate` / `ExecuteDelete` and their AST subquery routes, when `HasTriggersFor(table, Update/Delete)`:
  capture matching old rows, compute new rows, fire `BEFORE`, perform the write, fire `AFTER` per row with
  `oldRow` and `newRow`. When no triggers exist the fast path is untouched.
- Parameterized update/delete fast paths return `false` (binder/text fallback) when triggers exist, so triggers fire
  through the trigger-aware text path.
- Tests for BEFORE/AFTER UPDATE/DELETE with literals and parameters, both layouts, plus a tracking-table trigger.

### #1163 Column collation in compiled predicates
- Add an optional column-collation resolver to `RowView` and `Condition` evaluation in `SqlScalarExpression`.
  Resolve effective comparison collation with SQLite precedence: explicit `COLLATE` on left, explicit on right,
  declared collation of left column, declared of right column, else BINARY. Apply to `CompareCondition`,
  `IsCondition`, `DistinctCondition`, `InCondition` (left operand), `BetweenCondition` (value operand).
- `SqlWhereEvaluator` only falls back to its legacy path for unsupported collations/locales; NOCASE and RTRIM are
  answered by the compiled evaluator with a resolver closed over the table's column collations. Thread the optional
  resolver through `TryCompileStructPredicate`, `TryCompileDictionaryPredicate`, `TryEvaluateAnyCondition`, and
  `AstExecutor` (parameterized DML) using the target table's collations.
- Extend `WherePredicateParityTests` with a NOCASE column matrix (SELECT/UPDATE/DELETE on both layouts).

## Files
- `src/SharpCoreDB/Services/SqlWhereEvaluator.cs`, `SqlScalarExpression.cs`
- `src/SharpCoreDB/Services/SqlParser.DML.cs`, `SqlParser.DML.Parameters.cs`, `SqlParser.DML.Subqueries.cs`
- `src/SharpCoreDB/Services/SqlForeignKeyEnforcement.cs`, `SqlParser.DDL.cs`,
  `Database/Transactions/Database.BatchUpdateTransaction.cs`, `Database/Core/Database.Core.cs`, `DatabaseExtensions.cs`
- `src/SharpCoreDB.Data.Provider/SharpCoreDBConnection.cs`
- tests under `tests/SharpCoreDB.Tests/Storage/` and `tests/SharpCoreDB.Tests/`
