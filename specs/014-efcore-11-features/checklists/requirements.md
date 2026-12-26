# Specification Quality Checklist: EF Core 11 feature support for the SharpCoreDB provider (epic #951)

**Purpose**: validate specification completeness and quality before implementation starts
**Created**: 2026-12-26
**Feature**: [spec.md](../spec.md)

## Content Quality

- [x] Every EF Core 11 What's New section and breaking change has a row in `contracts/efcore-11-matrix.md` with a
  status (`free` / `provider` / `blocked` / `n/a`)
- [x] Provider gaps are evidenced from the repository (file and line), not asserted
- [x] The blocked rows name the engine gap (`CONFORMANCE.md` SQL/JSON; no full-text SQL surface)
- [x] All mandatory sections completed (problem statement, decisions, requirements, scenarios, acceptance, non-goals,
  risks, references)

## Requirement Completeness

- [x] No `[NEEDS CLARIFICATION]` markers remain - the nine open questions are decided in §3 (D1–D9)
- [x] Requirements are testable and unambiguous (each FR names its test class and the issue that owns it)
- [x] Success criteria are measurable (SC-1..SC-7: matrix coverage, suite counts, SQL assertions, round-trips)
- [x] Acceptance scenarios are concrete EF Core 11 code / SQL (see `contracts/efcore-11-matrix.md` and
  `quickstart.md`)
- [x] Edge cases identified (blocked JSON mapping must fail by name; unserialisable vector shapes; LISTAGG fallback;
  split-query concurrency throw; owned-instance reuse throw; no-migrations throw)
- [x] Scope is bounded (§6: Cosmos and SQL Server-only items are n/a; SQL/JSON and full-text are blocked, not
  in scope)
- [x] Dependencies and assumptions identified (EF Core 11.0.1 already referenced; engine capabilities listed in §1;
  no engine feature is added by this epic)

## Feature Readiness

- [x] Every functional requirement maps to a child issue (#944–#950) and a task in `tasks.md`
- [x] User scenarios cover the primary flows (matrix pinning, complex types, vector search, temporal, migrations)
- [x] Feature meets the measurable outcomes defined in the Success Criteria by construction
- [x] Ordering and dependencies are explicit (#944 first; #945/#950 as the model+migration pair; #946 largest; #947 small)

## Notes

- This delivery is a **plan and issues only** (owner instruction 2026-12-26): `tasks.md` phase 1 is checked, the rest
  is open and owned by the GitHub issues.
- Rows whose *current* SharpCoreDB behaviour is not yet measured (e.g. whether `FULL JOIN` emitted by EF 11 parses,
  whether `QuerySqlGenerator` emits `FULL JOIN` at all) are the first tests of #944 — the spec does not claim them
  either way.
