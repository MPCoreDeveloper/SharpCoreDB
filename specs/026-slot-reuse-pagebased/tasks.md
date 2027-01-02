# Feature 026: Tasks

- [X] T001 [US1] Add `DatabaseConfig.EnableSlotReuse` opt-in option and docs (#1261/#1262).
- [X] T002 [US1] Implement in-memory tombstone-derived free list and immediate-write slot reuse in `Storage.Append`.
- [X] T003 [US1] Disable deferred DELETE index maintenance under slot reuse and add correct index/rollback tests.
- [X] T004 [US2] Add PageBased UPDATE/cache instrumentation metrics (#1263).
- [X] T005 [US3] Run paired self/SQLite benchmarks and write verdict/report (#1264).
- [X] T006 [US3] Update docs/changelog/feature matrix and close #1260–#1264 with evidence.
