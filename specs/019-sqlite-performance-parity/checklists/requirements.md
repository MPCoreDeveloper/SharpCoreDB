# Requirements Checklist: SQLite-performance parity and improvement (spec 019)

**Purpose**: Validate that the specification, plan, acceptance contract and task breakdown are complete, measurable,
implementable by a later agent/person, and consistent with the repository constitution. **Planning only — no code.**

**Created**: 2026-12-30
**Feature**: `specs/019-sqlite-performance-parity/`

## Content Quality

- [x] No implementation leakage into `spec.md` beyond outcome-level constraints required for acceptance (file-level
      and design details live in `plan.md`, `research.md` and `tasks.md`).
- [x] Focused on user value and measured outcomes: READ parity, INSERT lead, UPDATE/DELETE robustness, SQL/ORM and
      mixed workloads, guarded structural design.
- [x] Written for non-technical and technical stakeholders (Dutch user request plus English contributor docs).
- [x] All mandatory sections completed: User Scenarios & Testing, Requirements, Success Criteria, Assumptions,
      Out of Scope, Dependencies.

## Requirement Completeness

- [x] No unresolved `[NEEDS CLARIFICATION]` markers: owner decision on priority is explicit (bugs p1; this epic
      p2/p3); rails are fixed by constitution; implementation deferred by owner instruction.
- [x] Requirements are testable and unambiguous (`FR-001`–`FR-012`, `SC-001`–`SC-007`, `R1`–`R14` in contract).
- [x] Success criteria are measurable: ratios with ranges/sign tests, allocation ceilings (≤1,100 B/op stretch
      ≤1,000; INSERT ≥1.15x; UPDATE/DELETE ≥1.00x), B/row baselines.
- [x] Success criteria are technology-agnostic in outcome (the technical method and file paths are in plan/tasks;
      contract defines the measurement protocol).
- [x] All acceptance scenarios defined for US1–US6 (at least one independent test per story).
- [x] Edge cases identified: noise/drift, SQLite provider change, DDL invalidation, quoted/rowid/temporal/collation,
      no-PK/composite PK/MVCC, encryption/plain side-by-side, allocation category, second flush/durability.
- [x] Scope clearly bounded: bugs p1 outrank; no SQL features/server/other specs; no code in this delivery.
- [x] Dependencies and assumptions identified (research reports/commits, machine/box, provider, xunit v3/SDK,
      quiet gate, other specs 013–018 boundaries).

## Feature Readiness

- [x] All functional requirements have clear acceptance criteria and at least one task (`FR-001/002` → T004–T006,
      T012, T017, T021; `FR-003` → T007–T012; `FR-004` → T013–T017; `FR-005` → T018–T021; `FR-006` → canaries in all
      tasks; `FR-007` → issue guide template + T012/T017/T021/T030; `FR-008` → T022; `FR-009` → T023–T026;
      `FR-010` → T027–T028; `FR-011` → epic/issue labels; `FR-012` → T029–T030).
- [x] User scenarios cover primary flows US1–US6 and are independently testable.
- [x] Feature meets measurable outcomes defined in Success Criteria (baseline numbers from 2026-12-30 research and
      prototype evidence recorded).
- [x] Implementation details are confined to plan/research/contracts/tasks; spec remains outcome-driven.
- [x] Every task has a guide for a later implementer: goal, files/lines, constraints/rails, tests/canaries,
      measurement/acceptance, out-of-scope, labels/priority/size/dependencies (see `tasks.md`; issue bodies mirror
      the guide template in `contracts/performance-acceptance.md`).

## Priority and Label Sanity

- [x] Epic priority is `priority:p2` roadmap / `priority:p3` for high-risk or later work; **no** `priority:p1` and
      **no** `bug` label on any child: real bugs stay highest priority (owner instruction 2026-12-30).
- [x] Labels use existing repository labels only: `type:epic`, `enhancement`, `performance`, `investigation`,
      `documentation`, `priority:p2`, `priority:p3` (no invented `area:performance`).
- [x] P1/P2/P3 in spec-kit user stories are explained as relative within-epic priority, not GitHub priority:p1.
- [x] Structural tasks T027–T028 are design-only and owner-gated; T016 is design-only.

## Ambiguities / Risks Recorded

- [x] Quiet-box verdict on the ARM box was NOISY; all baseline claims are provisional until T006 produces a QUIET
      run or a quiet reference box is used. Recorded in spec edge cases, plan risk table and contract.
- [x] T010/T011 are conditional on T012 measurement; T019/T020 depend on T018 evidence; T013 has an abandon/close
      condition if removing the PK hash index breaks an invariant or yields no gain. Recorded in tasks/plan.
- [x] Cross-spec overlap (T-SQL/Postgres probes/specs 013–018) is explicitly excluded; parser changes must keep
      those suites green.

## Notes

- Validation of implementation outcomes is **not applicable** to this delivery (no source/test code changed); the
  checklist validates the planning artifacts. The existing research and benchmark archives are the evidence base.
- Re-check this checklist after any later change to `spec.md`/`plan.md`/`tasks.md` before implementation starts.