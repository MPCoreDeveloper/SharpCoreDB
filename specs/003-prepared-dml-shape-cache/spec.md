# Feature Specification: Prepared DML shape cache (close the UPDATE `parse` cost)

**Feature Branch**: `[003-prepared-dml-shape-cache]`

**Created**: 2026-11-29

**Status**: Proposal (investigated; not implemented)

**Input**: The conclusion of `specs/002-sqlite-update-delete-parity/tasks.md` §Phase 9: the `parse`/
classification stage is 34.5 % of the profiled UPDATE pass and the deferred-span/allocation route is
wall-neutral (NET11 §2). The only material lever left on `parse` is to stop re-scanning the *shape* of
every distinct-literal statement.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Classify the statement shape once per batch (Priority: P1)

A caller that sends a batch of statements with the same shape and different literals — the SWE
benchmark's `UPDATE docs SET score = {v} WHERE id = {i}` for 10.000 distinct `i` — pays the full
structural scan (`TryScanCanonicalDml`, keyword/quote skipping, column lookups) on every statement,
because the existing compiled-plan cache is keyed by the exact SQL text (literals included) and
therefore misses every time.

**Why this priority**: it is the only lever that moves `parse` *time*; the deferred-span (allocation)
route is proven wall-neutral.

**Independent Test**: a batch of N distinct-literal canonical UPDATE statements, profiled with
`SHARPCOREDB_WRITE_PROFILE`: the `parse` stage's µs/call and B/call both fall, and the `--pk` UPDATE
ratio improves — against the same-run SQLite arm, INSERT and READ unregressed.

**Acceptance Scenarios**:

1. **Given** 10.000 `UPDATE t SET c = <lit> WHERE k = <lit>` statements with distinct literals, **When** dispatched as one batch, **Then** the structural classification runs once (per shape) and each subsequent statement only extracts + binds its literals.
2. **Given** a DDL change that alters the table's columns, **When** the next UPDATE of that shape arrives, **Then** the cached shape is invalidated and re-classified (no stale column index is used).
3. **Given** the flag is off, **Then** behaviour is byte-for-byte the current path.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: The classifier MUST recognise a canonical DML **shape** — literal values replaced by placeholders — and cache the resolved `(table, SET column index, WHERE column index, parameter positions)` keyed by that template.
- **FR-002**: On a template hit, the literal values MUST be extracted from the current statement and parsed exactly as `SqlParser.ParseValue` does today; the shape's column indices MUST be reused, not recomputed.
- **FR-003**: A shape entry MUST be invalidated when the table's schema changes (columns added/dropped/renamed) — keyed by a per-table schema version.
- **FR-004**: A statement that is not canonical (multi-column SET, expressions, non-`=` operators, quoted/qualified different shapes) MUST keep the current path — the cache is an accelerator, never a behaviour fork.
- **FR-005**: The feature MUST be default-off behind a `DatabaseConfig` flag, with a full statement/parameter/type matrix, and MUST ship only on a measured timing win (NET11 §2/§4 P2 rail).
- **FR-006**: No storage-format, encryption, durability or WAL change.

### Key Entities

- **Shape key**: the statement with every literal replaced by `?` (quotes/whitespace-normalised) — the cache key.
- **Shape plan**: `(Table, SetColumnIndex, WhereColumnIndex, [literal spans/positions])` — what a hit reuses.
- **Schema version**: bumps on any DDL that changes a table's column set; part of the invalidation key.

## Success Criteria *(measurable)*

- **SC-001**: `--pk` FW plaintext UPDATE `parse` µs/call and B/call fall measurably on the distinct-literal batch.
- **SC-002**: UPDATE ratio ≥ the current ~0.83–0.89× (target: close the remaining gap), INSERT/READ not regressed.
- **SC-003**: Full statement/parameter/type matrix green (canonical + every non-canonical fallback), the 8 canaries green, wider suite green, `--gate` PASSED.
- **SC-004**: Default-off; a run that measures "the same" is recorded as **not shipped**.

## Design sketch

Reuse the existing plan-cache plumbing (`GetOrAddPlan`, `CachedQueryPlan`, `CompiledPlanCacheCapacity`)
but key DML entries by the **template** (literals → `?`), not the literal-bearing SQL that made the old
DML plan-cache miss every time (and was removed in session 75 because nothing read it — this feature is
the reader). The classifier (`Database.Batch.cs` `TryParseUpdateForBatch`/`TryParseDeleteForBatch`)
checks the template cache first; a hit skips `TryScanCanonicalDml`'s structural scan and reuses the
resolved column indices, then extracts and parses the literals. A normaliser produces the template once
per distinct shape (charge it to the first statement); the cache is bounded by
`CompiledPlanCacheCapacity` with LRU eviction, and keyed additionally by a per-table schema version.

## Risks / non-goals

- **Normalisation correctness** is the whole risk: quotes, escapes, whitespace, operators and numeric
  formats must fold to the same template without merging statements that resolve differently. The
  matrix must include a statement that *looks* like a template but is not (a literal containing `?`).
- **Verdict-grade timing needs a quiet machine** (`scripts/quiet-machine.ps1`; WSearch needs elevation).
- Non-goals: allocation-only wins (wall-neutral, NET11 §2); any change that forks SQL semantics.

## Assumptions

- The distinct-literal batch is the shape that matters (the SWE benchmark's UPDATE/DELETE arms). A
  caller that reuses exact SQL already hits the existing exact-text path.
- A ~40–60 % cut of `parse` (structural scan skipped) is the realistic ceiling; on a 0.6–0.8 µs real
  parse that is ~0.3–0.4 µs/update, which is large enough to move the UPDATE ratio.
