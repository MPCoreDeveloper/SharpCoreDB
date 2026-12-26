---
name: Bug report
about: Create a report to help us improve
title: ''
labels: ''
assignees: ''

---

**Describe the bug**
A clear and concise description of what the bug is.

**To Reproduce**
Steps to reproduce the behavior:
1. Go to '...'
2. Click on '....'
3. Scroll down to '....'
4. See error

**Expected behavior**
A clear and concise description of what you expected to happen.

**Screenshots**
If applicable, add screenshots to help explain your problem.

**Desktop (please complete the following information):**
 - OS: [e.g. iOS]
 - Browser [e.g. chrome, safari]
 - Version [e.g. 22]

**Smartphone (please complete the following information):**
 - Device: [e.g. iPhone6]
 - OS: [e.g. iOS8.1]
 - Browser [e.g. stock browser, safari]
 - Version [e.g. 22]

**Additional context**
Add any other context about the problem here.

**Acceptance** *(issue #986 — outside review of 26 December 2026, appendix G; a database bug is judged against a reference, not against an opinion)*

Invariants (what must never happen)
- [ ] I1: <e.g. after a ROLLBACK no read can observe a value that was rolled back>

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
