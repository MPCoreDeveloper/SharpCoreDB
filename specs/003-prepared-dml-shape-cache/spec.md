# Feature Specification: Prepared DML shape cache (close the UPDATE `parse` cost)

**Feature Branch**: `[003-prepared-dml-shape-cache]`

**Created**: 2026-11-29

**Status**: Implemented and measured (2026-11-29) — prepared-statement API + `--pk-prepared` arm; **4.69× faster than the raw path**. (The internal shape-cache remains refuted, below.)

**Refutation (internal shape-cache, 2026-11-29).** The plan above assumed a template cache could skip
the per-statement structural scan. It cannot, and the measurement/analysis says so:

- To build the template key (`SET score = ? WHERE id = ?`) you must first **scan the statement** to find
  the literals — the same `TryScanCanonicalDml` pass the classifier already pays. A cache hit therefore
  cannot skip the scan; it can only skip the *structure resolution that follows it*
  (`Columns.IndexOf`, `IsComputedSetValue`, `IsBareColumnIdent`, `IsSimpleWhereValueSpan`).
- That structure resolution is **microscopic**: `IsComputedSetValue` short-circuits on a plain literal
  (`IsPlainSetLiteral`) with no column scan, `Columns.IndexOf` is ~6 string compares, and the two span
  predicates are short. The 497 B/call of `parse` is the **5 string allocations** (each used as a
  dictionary key or typed value) + the **`ParseValue`** of each literal + the scan — none of which a
  shape cache can remove.
- An **exact-SQL** cache (no normalisation) would skip everything on a hit, but the benchmark's batch is
  `UPDATE … SET score = {v} WHERE id = {i}` for 10.000 **distinct** `i`/`v`, so it **misses every time** —
  which is exactly why the DML half of the compiled-plan cache reads as "unused" (session 75).

So an internal shape cache is **structurally neutral on the raw-SQL arm** (the same lesson as Phase 9 and
Phase 10: the safe, contained levers are exhausted on this shape). Do not re-open it as an internal
cache.

**The real path: a prepared-statement batch API.** The only way to skip the per-statement scan is for the
**caller** to supply the template once and the parameters per row —
`ExecuteBatchPrepared(string template, IReadOnlyList<Dictionary<string, object>> parameters)` — so the
engine classifies the template **once** (keyed by its exact text, which now repeats) and binds parameters
per row. That is a real, buildable feature, but it measures a **different (prepared) workload**, not the
raw-SQL arm the SQLite comparison uses — so it belongs in its own benchmark arm (`--pk-prepared`), never
as a replacement for the raw arm. Its acceptance is "prepared beats raw by a measured margin", measured
against the same-run raw arm, not against SQLite's raw arm as if it were the same shape.

---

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

## Result — implemented 2026-11-29

`IDatabase.ExecuteBatchPrepared(string template, IReadOnlyList<Dictionary<string, object?>> parameterSets)`
is implemented on directory storage (`Database.Batch.cs`) and measured by the new `--pk-prepared`
benchmark arm. It classifies the template once via `TryScanCanonicalDml`, then builds each operation
directly from the caller's typed parameters and hands the batch to the shared `UpdateMultiplePrepared`
core — no per-statement scan, no `ParseValue`, no 5-string/materialisation. Single-file storage keeps
the raw path (`NotSupportedException`, documented).

First measurement (`--pk-prepared`, AppendOnly, fixed-width plaintext, 100.000 rows / 10.000 updates,
same data, same run):

| arm | time | ops/sec |
|---|---:|---:|
| RAW `ExecuteBatchSQL` | 117,4 ms | 85.201 |
| **PREPARED `ExecuteBatchPrepared`** | **25,0 ms** | **399.672** |
| prepared / raw | — | **4,69×** |

Verification: `SELECT score FROM docs WHERE id = 500` reads **49.950** (= 500 × 99,9) after the prepared
batch, matching the raw path. Correctness pinned by `ExecuteBatchPreparedTests` (2: every parameter set
applied + a non-parameter template throws); wider suite **3087 / 0 failed / 22 skipped**.

**Scope note (unchanged):** this is the *prepared* workload, not the raw-SQL arm the SQLite comparison
uses. It does not "close" the raw UPDATE gap (~0.83×, the contiguous-patch win) — it proves the engine
serves prepared callers far faster than raw SQL, which is the honest, correct claim.

## Provider threading (2026-11-29)

The prepared path is threaded through the **ADO.NET connection** — the base layer that Dapper and
linq2DB sit on:

- **`SharpCoreDBConnection.ExecuteBatchPrepared(template, parameterSets)`** (`SharpCoreDB.Data.Provider`)
  delegates to `IDatabase.ExecuteBatchPrepared`, so an ADO.NET / Dapper / linq2DB caller that holds a
  `SharpCoreDBConnection` can use the prepared batch directly (connection must be open; raw path kept
  everywhere else). It is a thin, additive delegate — no existing execution path changes.

**What does *not* auto-fit, and why (recorded so it is not re-attempted blindly):**
- **EF Core**: `SharpCoreDBModificationCommandBatchFactory` creates `SingularModificationCommandBatch`
  — one command per batch — so EF's `SaveChanges` executes each modification individually through EF's
  own `IRelationalCommand`, never an engine batch call. Using prepared-batch from EF needs a **custom
  `ModificationCommandBatch`** that collects canonical parameterised UPDATEs and calls
  `ExecuteBatchPrepared`; that changes EF's batching behaviour and needs its own statement/parameter
  matrix, so it is a separate feature, not a wire-through.
- **Dapper / linq2DB**: they execute *singular* parameterised commands (Dapper's `Execute(sql, list)`
  loops per parameter set; linq2DB issues a set-based `UPDATE`), so there is no same-shaped batch at
  that layer to hook automatically. Their callers use the connection helper explicitly.
- **Single-file storage**: `NotSupportedException` — the raw `ExecuteBatchSQL` path only.

