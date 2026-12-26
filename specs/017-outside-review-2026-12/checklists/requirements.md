# Specification Quality Checklist: The outside review of 26 December 2026

**Purpose**: validate specification completeness and quality before implementation starts
**Created**: 2026-12-26
**Feature**: [spec.md](../spec.md)

## Content Quality

- [x] Every finding is sourced: the review, its version (`2.3.21`, `master` at `54eeda2a`), the layout and the statement
      sequence (`spec.md` §1) — nothing is asserted from memory
- [x] The claims that could be re-checked without writing code were re-checked on `master` at `dfc6e5c0`: the docs
      sentences, `Directory.Build.props` `NoWarn` lines, the two `Performance` traits, `ErrorCode` and its call sites,
      the `catch` sites, `WalManager.cs:536`, the ledger rows, `CONFORMANCE.md` row E, and the tracker (no audit issue
      existed beyond #969/#970)
- [x] The one finding that is **read in the code and not run** (#981) says so in its title, its issue and its
      contract section
- [x] The cover email of the package (the PDF, 26 December 2026 14:43) is read and cited: its "three things if time is
      short" map to #969/#970, #983 and #984, its "two cheaper habits" to #986, and the phase order of `plan.md` and
      `tasks.md` follows it (the two data-loss fixes first, then the harness)
- [x] All mandatory sections completed (findings, requirements FR-001…FR-014, out of scope, success criteria SC-001…
      SC-006, decisions D1–D8, coordination, assumptions, references)

## Requirement Completeness

- [x] No `[NEEDS CLARIFICATION]` marker remains — the one open design point (E.3: DDL joins the transaction or is
      refused) is named as an **owner decision** in #974 and as a task (`tasks.md` T026) with both routes spelled out
- [x] Requirements are testable and unambiguous (each FR names its issue and, where it applies, the reference engine)
- [x] Success criteria are measurable (SC-001 the 7 differing cases green and merged; SC-002 the four sequences red
      before / green after; SC-003 closing comment carries the re-run; SC-004 no contradicted claim; SC-005 CI coverage;
      SC-006 no file of specs 013–016 touched)
- [x] Acceptance scenarios are concrete (`contracts/acceptance-matrix.md`: reference rows, invariants, test names)
- [x] Edge cases identified (in-memory transaction state, the open connection that hides E.10/E.11, the
      `*.txn.bak` copy, the `Performance` trait hiding correctness tests, the oracle loading every file in
      `tests/Probes/Sqlite/`, the unreleased covering index behind E.13, the two layouts answering E.4 differently)
- [x] Scope is bounded (§3: no performance claim, no security review, nothing from specs 013–016, #969/#970 keep their
      own discussion, the review's "fixed" items are context only)
- [x] Dependencies and assumptions identified (§7; `plan.md` Phases and Dependencies: harness before fixes, #983/#985
      before #989, #970 → #969 → #974 if D1, #972 → #979)
- [x] The ownership boundary against the concurrent T-SQL session is written down (§6) and enforced by a decision (D4)

## Feature Readiness

- [x] Every finding maps to an issue (epic #971; #969/#970 labelled; #972–#990) and to a task (`tasks.md` T020–T035,
      T050–T054 for the harness/hygiene tasks T010–T014, T040–T041)
- [x] Priorities follow the review's effect-over-cost order (D8): bug p1 for silent data loss / wrong answers on the
      default statement sequences, p2 for the rest, p1 for the two guarding harness items
- [x] Each issue carries its measurement (version, layout, sequence, expected), its invariants, its reference rows and
      the two checklists, so another process can pick it up without this spec
- [x] No product code, no test and no configuration file is changed by this delivery (only `specs/017-outside-review-2026-12/**`)

## Constitution Check

- [x] Principle I (security and durability): no encryption change, no durability trade; #969/#970 are fixed by making
      the undo complete, never by disabling an arm of the reopen matrix
- [x] Principle II (SQLite compatibility is a floor): live SQLite is the reference for every SQL row; the 72 matching
      cases are added as they are; the 7 differing cases wait for the fixes
- [x] Principle III (measured, honest): the review ran no benchmark and this spec makes no performance claim; #988/#989
      must not smuggle a performance change in
- [x] Principle IV (red-to-green): every fix starts red; the reviewer sequence is re-run with a reopen; the sibling
      checklist is answered in the commit message; the eight regression canaries are named in `plan.md`
- [x] Principle V (optional, modular): no new package, no public API break, the CI filter and `global.json` untouched

## Notes

- This delivery is **plan and issues only** (owner instruction 2026-12-26): Phase 0 of `tasks.md` is checked, the
  issues are open, nothing in `src/` or `tests/` is changed.
- The two pre-existing audit issues (**#969**, **#970**) were labelled `bug` + `priority:p1` and linked to epic #971
  rather than duplicated: their bodies carry the reviewer's repro and stay as filed.
- The review's figures are quoted as measured (D5); the review's own "not verified" list (`report.md` appendix F)
  stands: no security review, no benchmark, the 11 test projects outside CI not run, Linux/macOS not covered.
