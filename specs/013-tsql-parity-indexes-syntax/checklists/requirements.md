# Specification Quality Checklist: T-SQL parity for indexes and syntax (epic #943)

**Purpose**: validate specification completeness and quality before implementation starts
**Created**: 2026-12-26
**Feature**: [spec.md](../spec.md)

## Content Quality

- [x] No implementation details leak into the user-facing requirements (file/line references are evidence in §1 and
  pointers in §3; the requirements in §4 stay behavioural)
- [x] Focused on user value: a SQL Server script, tool or client works against SharpCoreDB, or gets a named refusal
- [x] Every gap is evidenced from the repository (file and line) rather than asserted
- [x] All mandatory sections completed (problem statement, decisions, requirements, scenarios, acceptance, non-goals,
  risks, references)

## Requirement Completeness

- [x] No `[NEEDS CLARIFICATION]` markers remain — the twelve open questions are decided in §3 (D1–D12)
- [x] Requirements are testable and unambiguous (each FR names its probe case or test class)
- [x] Success criteria are measurable (SC-1..SC-6: case counts, layouts, catalog columns, suite gates)
- [x] Acceptance scenarios are concrete SQL (see `contracts/tsql-index-syntax.md`)
- [x] Edge cases are identified (filtered unique index, wrong `ON` table in `DROP INDEX`, unknown index option,
  `INTO #temp`, `QUOTED_IDENTIFIER OFF`, `TOP n PERCENT` rounding, `LEN` trailing blanks, `DialectContext` sessions)
- [x] Scope is bounded (§6 non-goals: temp tables, control flow, PIVOT, FOR JSON/XML, dynamic SQL, statistics,
  partitions, `CREATE CLUSTERED INDEX`, `sp_help`)
- [x] Dependencies and assumptions identified (spec 010 §4.2 policy, #931/#932/#933 index work, SQL Server 2022 Docker
  container for the expectations)

## Feature Readiness

- [x] Every functional requirement maps to a child issue (#934–#942) and a task in `tasks.md`
- [x] User scenarios cover the primary flows (index script, filtered unique index, introspection, migration preamble,
  query syntax, functions)
- [x] Feature meets the measurable outcomes defined in the Success Criteria by construction (the counts are the FRs)
- [x] Ordering and dependencies are explicit (harness #935 blocks the corpus tasks; #936 blocks #937's `has_filter`)

## Notes

- This delivery is a **plan and issues only** (owner instruction 2026-12-26): `tasks.md` Phase 1 is checked, Phases 2–7
  are open and owned by the GitHub issues.
- Three rows the implementer must pin with a probe before choosing the wording (not assumptions): the exact SQL Server
  message for `DROP INDEX ix ON wrong_table`, the rounding of `TOP n PERCENT`, and the current SharpCoreDB outcome for
  `PRIMARY KEY CLUSTERED`, `WITH (NOLOCK)`, `SET NOCOUNT ON`, `ALTER INDEX …`, `N'…'`, `LEN('abc  ')`,
  `CONVERT(…, 120)`.
