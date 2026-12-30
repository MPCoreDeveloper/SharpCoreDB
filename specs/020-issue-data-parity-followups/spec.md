# Feature Specification: Data-correctness follow-ups #1160–#1163

**Feature Branch**: `mpcoredeveloper-handle-four-open-issues` (spec-kit feature directory `020-issue-data-parity-followups`)

**Created**: 2026-12-30

**Status**: Implemented — fixes and regression tests for issues #1160, #1161, #1162 and #1163; full core suite green
(11,098 tests, 0 failed), new suites red before the fixes and green after.

**Input**: Four follow-up reports from YBazanPro against 2.3.22 and `master` at `cf361ec5`:

- #1160 — Closing a connection with an open transaction can make later commits disappear after a reopen; directory
  `ALTER TABLE` inside a transaction after `UPDATE`/`DELETE` fails with the data file locked.
- #1161 — Parameterized `UPDATE` skips foreign-key enforcement; directory primary-key fast path throws when a key
  parameter has another type or overflows the key's storage type.
- #1162 — `UPDATE` and `DELETE` triggers are accepted but never fired; `Provider.Sync` change-tracking triggers depend
  on them.
- #1163 — Predicates on a `COLLATE NOCASE` column ignore the declared collation in several forms (`a='x'`, `IS`,
  `IN`, `BETWEEN`, column-to-column comparison), and `UPDATE`/`DELETE` inherit the wrong row selection.

## User Scenarios & Testing

### User Story 1 — Closing an open transaction rolls back and forgets its recovery image (#1160, P1)

A connection closed with an open transaction rolls the transaction back immediately and discards the transaction's
recovery artifacts (single-file undo image; directory batch/DDL undo journals), so later commits on the shared
database instance survive a reopen. A transaction that actually crashes (process kill) still recovers from its
on-disk image. `ALTER TABLE` inside a directory transaction after an `UPDATE` or `DELETE` reads the data file with
shared access and succeeds.

**Acceptance scenarios**:
1. Closing a connection with an open `INSERT`, `UPDATE`, `ALTER TABLE ADD COLUMN`, or `DROP`+`CREATE` transaction,
   then committing a later insert on another connection and reopening, keeps the later commit and none of the
   abandoned transaction's changes.
2. A real process kill inside a transaction still leaves the database rolled back on reopen (existing probes).
3. `UPDATE`/`DELETE` followed by `BEGIN; ALTER TABLE t ADD COLUMN d INTEGER; COMMIT` succeeds on the directory layout.

### User Story 2 — Parameterized statements match literal statements for foreign keys and key types (#1161, P1)

A parameterized `UPDATE` runs foreign-key validation and `ON UPDATE` actions exactly like the literal statement.
A parameterized `UPDATE`/`DELETE` whose key parameter does not convert exactly to the key type (or overflows it)
matches no rows instead of throwing; a parameter that is exactly equal to the key still takes the fast path.

**Acceptance scenarios**:
1. `UPDATE ch SET r = @p WHERE id = 1` with a missing parent is rejected; `UPDATE t SET id = @p WHERE id = @q`
   with an orphaned child is rejected; `ON UPDATE CASCADE` updates the child.
2. `UPDATE t SET n = 99 WHERE id = @p` and `DELETE FROM t WHERE id = @p` with `1.5`, `2.4m`, `"x"`, `""`, and
   `3000000000L` affect no rows on the directory layout, as SQLite and 2.3.22 do; `@p = 2` still affects row 2.

### User Story 3 — `UPDATE` and `DELETE` triggers fire on every SQL path (#1162, P1)

`BEFORE`/`AFTER` `UPDATE` and `DELETE` triggers execute with `OLD.*`/`NEW.*` values on both layouts, for literal and
parameterized statements, including primary-key fast paths and subquery DML. `INSERT` triggers keep working.
`Provider.Sync` change-tracking triggers then mark changed and deleted rows without `RecordChangeAsync`.

**Acceptance scenarios**:
1. Reporter’s `AFTER UPDATE` audit trigger inserts one row into `lg` after `UPDATE t SET n = 11`; the same holds for
   `BEFORE UPDATE`, `AFTER DELETE`, `BEFORE DELETE`, literals and parameters, both layouts.
2. Sync change-tracking `AFTER UPDATE`/`AFTER DELETE` triggers update the tracking table when a statement runs.

### User Story 4 — Declared `COLLATE NOCASE` applies to every WHERE predicate form (#1163, P1)

The compiled condition evaluator receives each column’s declared collation (NOCASE and RTRIM supported; other
collations keep the legacy path). `=`, `<>`, `>=`, `IS`, `IS NOT`, `IN`, `NOT IN`, `BETWEEN`, column-to-column
comparisons, with or without spaces, return the same rows as SQLite for SELECT, UPDATE and DELETE on both layouts.
Explicit `COLLATE` still overrides the declared collation.

**Acceptance scenarios**:
1. Reporter’s table `(1,'X'),(2,'x')`: `a = 'x'` and `a='x'` select `1 2`; `a IS 'x'` selects `1 2`; `a<>'x'`
   selects nothing; `DELETE FROM t WHERE a<>'x'` keeps both rows.
2. All predicate forms in the report return SQLite’s rows on both single-file and directory layouts, for SELECT,
   UPDATE and DELETE.
3. `WherePredicateParityTests` extended with a `COLLATE NOCASE` table case matrix.
