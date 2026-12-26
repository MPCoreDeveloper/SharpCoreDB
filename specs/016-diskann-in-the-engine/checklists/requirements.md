# Specification Quality Checklist: DiskANN in the engine

**Purpose**: validate specification completeness and quality before implementation starts
**Created**: 2026-12-26
**Feature**: [spec.md](../spec.md)

## Content Quality

- [x] The question is answered first: DISKANN already lives in `SharpCoreDB.VectorSearch`; Munarium.NET has zero DISKANN
      source and consumes `DiskAnnIndex` (evidence in §1 and §2) — so "move it" is not the answer and "reject" is not
      either
- [x] Every gap is evidenced from the repository by file and line (G1–G9, `spec.md` §3), not asserted
- [x] What the upstream adapter pins is cited (`vector_diskann.rs:65-72`, `:81-158`, `:676-825`,
      `tests/diskann_contract.rs`), so the plan mirrors a contract rather than an opinion
- [x] All mandatory sections completed (decision, evidence, gaps, ownership, scenarios, requirements, success criteria,
      rejected scope, assumptions, references)

## Requirement Completeness

- [x] No `[NEEDS CLARIFICATION]` markers remain — the two open design points (whether `TargetRecall` drives a beam
      policy or is informational; whether HNSW implements filtered search or refuses it) are named with their issue
      (E1 / T031) and their fallback
- [x] Requirements are testable and unambiguous (each FR names its file, its seam and its test class)
- [x] Success criteria are measurable (SC-001…SC-007: parameters round-trip, restored without rebuild, 10 rows instead of
      100 000, optimized == scan after write, filtered recall gate, contract test fails on a change, index-shaped cost)
- [x] Acceptance scenarios are concrete (`contracts/diskann-surface.md`, `quickstart.md`)
- [x] Edge cases identified (empty index, wrong dimension, non-finite, tombstoned neighbours, foreign magic, truncated
      body, parameter mismatch, read-only open with a stale artifact, keyless table, delete shifting `Select()` order,
      filter matching fewer than k, two databases with the same names)
- [x] Scope is bounded (§8: no Munarium implementation, no Rust crate/FFI, no on-disk engine before a measurement, no new
      graph algorithm, no enum/protocol change, no arbitrary-predicate filtering, no lexical index)
- [x] Dependencies and assumptions identified (xunit.v3/MTP, CI slnf, no new package, both layouts, the artifact seam
      is extended not duplicated)

## Feature Readiness

- [x] Every functional requirement maps to an epic and a task in `tasks.md` (FR-001…FR-016 → E1…E8 → T006…T046)
- [x] User scenarios cover the primary flows (declare, restart, query, write, filter, consume from the graph packages,
      identity)
- [x] The feature meets the measurable outcomes by construction (the counting `ITable` decorator, the persistence twin of
      `VectorIndexPersistenceTests`, the recall gate, the contract class)
- [x] Ordering and dependencies are explicit (`tasks.md` §Dependencies: E1 → E2; E3 before E4/E5; E6/E7 independent;
      E8 last and gated)

## Constitution Check

- [x] Principle I (durability): the write-path hook is post-commit and best-effort; a failure drops the index, never the
      write; no artifact written on a read-only handle
- [x] Principle III (measured, honest): E3 and E5 carry measurements with both encryption arms; E8 is gated on a
      measurement; no performance claim is made without a harness citation
- [x] Principle IV (red-to-green): every epic starts with a failing test; the durability canaries are named
- [x] Principle V (optional, modular): everything stays in `SharpCoreDB.VectorSearch`; the graph packages only gain an
      opt-in consumer; no version or `global.json` change

## Notes

- This delivery is a **plan only** (owner instruction 2026-12-26): `tasks.md` Phase 1 is checked, the epics are open and
  no GitHub issue has been filed yet (T005 is the first action of the implementation session).
- The rejected list (§8) is part of the deliverable: the owner asked for a plan **or** a rejection, and items 1–3 are
  rejected explicitly rather than silently dropped.
