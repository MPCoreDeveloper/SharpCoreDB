# Tasks: Data-correctness follow-ups #1160–#1163

- [x] T001 [#1160] Discard recovery images after successful close-time rollback (connection close + dispose).
- [x] T002 [#1160] Read data files with shared access in DDL snapshot/undo capture.
- [x] T003 [#1160] Regression tests for later-commit survival and directory ALTER after UPDATE/DELETE.
- [x] T004 [#1161] Fall back parameterized UPDATE when foreign-key work exists.
- [x] T005 [#1161] Exact key coercion for parameterized PK UPDATE/DELETE fast paths.
- [x] T006 [#1161] Regression tests: FK scenarios and key parameter type/overflow matrix on both layouts.
- [x] T007 [#1162] Fire BEFORE/AFTER UPDATE and DELETE triggers on text and AST paths; fast-path fallback.
- [x] T008 [#1162] Regression tests: UPDATE/DELETE triggers, literal and parameterized, both layouts, sync triggers.
- [x] T009 [#1163] Thread column-collation resolver into compiled condition evaluator; support NOCASE/RTRIM.
- [x] T010 [#1163] Regression tests: NOCASE predicate matrix (SELECT/UPDATE/DELETE, both layouts).
- [x] T011 Build, prove new tests red before fixes where practical, run targeted and wider suites.
- [x] T012 Reply to reporter, update issue evidence, push branch and open PR.
