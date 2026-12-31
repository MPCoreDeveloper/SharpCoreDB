# Tasks: P1 correctness follow-ups #1165–#1166

- [x] T001 [#1165] Apply `LIMIT`/`OFFSET` to the `COUNT(*)` fast path.
- [x] T002 [#1165] Apply zero `LIMIT` on simple point-lookup, compiled-parameterized and projection streaming fast paths.
- [x] T003 [#1165] Regression tests across directory, plaintext single-file and encrypted single-file, plus compiled/projection helpers.
- [x] T004 [#1166] Add allocation-free whitespace-tolerant keyword sequence matching in `SqlIdentifierScanner`.
- [x] T005 [#1166] Route single-file DDL/catalog prefixes, schema-change detection, validator and wire command tag through keyword matching.
- [x] T006 [#1166] Parse `IF NOT EXISTS` from the `CREATE TABLE` regex group instead of a literal substring.
- [x] T007 [#1166] Regression tests for reporter sequence, whitespace variants, reopen persistence, sibling DDL statements and wire command tags.
- [x] T008 Build, prove new tests red before fixes, run targeted and full suites.
- [x] T009 Update `docs/CHANGELOG.md`, commit, push branch and open PR.
