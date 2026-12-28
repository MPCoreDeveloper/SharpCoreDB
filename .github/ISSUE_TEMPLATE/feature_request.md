---
name: Feature request
about: Suggest an idea for this project
title: ''
labels: ''
assignees: ''

---

**Is your feature request related to a problem? Please describe.**
A clear and concise description of what the problem is. Ex. I'm always frustrated when [...]

**Describe the solution you'd like**
A clear and concise description of what you want to happen.

**Describe alternatives you've considered**
A clear and concise description of any alternative solutions or features you've considered.

**Additional context**
Add any other context or screenshots about the feature request here.

**Acceptance** *(issue #986 — outside review of 26 December 2026, appendix G; a feature with a reference, or with state outside the rows, is judged against the reference, not against an opinion)*

Invariants (what must never happen)
- [ ] I1: <e.g. a covering index answers with the restored value after a ROLLBACK>

Reference rows (engine and version: <SQLite 3.x / PostgreSQL 18>)
| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|

A row without a test name is not done. A test that contradicts a row is a defect in the test.

**State checklist** — for anything that keeps state outside the rows (an index, a cache, a counter), each line on both layouts
- [ ] after COMMIT, after ROLLBACK, after ROLLBACK TO a savepoint
- [ ] a second transaction after a ROLLBACK
- [ ] read inside the transaction that wrote it
- [ ] after CREATE, ALTER or DROP TABLE in the same transaction
- [ ] after close and reopen
- [ ] closed, or killed, inside a transaction
