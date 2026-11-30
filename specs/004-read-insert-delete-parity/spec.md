# Feature Specification: READ / INSERT / UPDATE / DELETE parity with SQLite — what is actually left

**Feature Branch**: `[004-read-insert-delete-parity]`

**Created**: 2026-11-29

**Status**: Investigation complete; US1 (prepared DELETE) delivered this session; US2–US4 are measured findings, not open code tasks

**Input**: Owner request: "I thought we were only still behind on UPDATE and INSERT — give that extra
attention besides the READ finding, and write a good spec-kit plan." Grounded in
`docs/performance/INSERT_UPDATE_PERFORMANCE_PLAN.md` (§4/§6/§7/§9/§11),
`docs/performance/NET11_C15_PERFORMANCE_PLAN.md` (§2/§4 P2), `specs/002-sqlite-update-delete-parity/`
(Phases 7–10), and `docs/performance/WORKLOG.md` sessions 62–87.

## Why this spec exists — the premise corrected by reading the code

The owner's premise was "only UPDATE and INSERT are still behind". Reading the actual execution paths
overturned two of the four assumptions, and this spec records the corrected picture so the next session
does not re-litigate it.

| arm | measured (same-run SQLite, `--pk`) | verdict | where the cost actually is |
|---|---|---|---|
| **INSERT plaintext** | 199.364–230.983 vs 185.766 | **1,07–1,35× ahead** | nothing — the inline-capacity + no-overflow work (session 62/64) holds |
| **INSERT at-rest (default)** | 167.421 vs 185.766 | ~0,90× | the deliberate **encryption tax** (~1,34×, down from 1,90×) — SQLite's arm is plaintext |
| **READ Direct (`FindByIndex`)** | ~1,3× | **ahead** | `StructRow`, no `Dictionary` materialisation |
| **READ SQL (`ExecuteQuery`)** | 107.380 vs 138.795 ops/s in the 0,73× run | 0,7–1,0× | the `List<Dictionary<string,object>>` **materialisation** (boxing), *not* parsing |
| **UPDATE raw** | 632.755 vs 710–726K | ~0,83–0,89× | contiguous fix landed (Phase 7); remainder = write-volume + fsync (Phase 10) |
| **UPDATE prepared** | — | **4,69×** raw | `ExecuteBatchPrepared` (PR #534) |
| **DELETE raw** | 636.395 vs 780.019 | 0,82× | per-statement classification (same lever as UPDATE) |
| **DELETE prepared** | — | **delivered this session** | `ExecuteBatchPrepared` now accepts the canonical DELETE template |

**The READ finding, corrected.** The earlier hypothesis was "the SQL READ re-parses every call, so a
compiled SELECT plan is the lever". Reading `Database.Execution.ExecuteQuery` →
`SqlParser.ExecuteQuery(CachedQueryPlan)` shows the point-lookup shape **already skips the parse**:
`SimpleSelectPlan.TryCreate` + `TrySelectIndexedPointLookup` resolve `WHERE indexed_col = @param` straight
through the hash index with no WHERE-string rebuild and no SQL re-parse. The benchmark's READ arm is exactly
that shape (`SELECT * FROM docs WHERE name = @name`). The residual gap is the `Dictionary<string,object>`
materialisation (`DeserializeRowWithSimd`/`DeserializeRowFixedWidth` box one `object` per column) — which is
**inherent to the `ExecuteQuery` contract**, and the StructRow fast path for SQL already exists:
`ExecuteQueryStruct`. So there is no "compiled SELECT" to build; the honest lever for a caller that wants
Direct-READ speed through SQL is `ExecuteQueryStruct`.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Prepared DELETE (Priority: P1) — DELIVERED

A caller issuing one canonical `DELETE FROM <t> WHERE <key> = @param` shape thousands of times can classify
the template **once** and bind the typed key per row, instead of re-scanning/re-parsing every raw statement —
the DELETE twin of the prepared UPDATE API that landed in PR #534.

**Why this priority**: it is the only remaining **safe, contained** lever (no durability, no format, no
encryption change) and it is the DELETE half of the shape the `--pk` arm already measures for UPDATE.

**Independent Test**: `ExecuteBatchPreparedTests` — a 100-row PK batch and a 100-row indexed-column batch
both delete every targeted row and return the count; a non-parameter DELETE template throws
`ArgumentException`. Proven red→green (2 failures before the change, 0 after).

**Acceptance Scenarios**:

1. **Given** `DELETE FROM docs WHERE id = @id` and 100 parameter sets, **When** `ExecuteBatchPrepared` runs, **Then** all 100 rows are deleted and 100 is returned.
2. **Given** `DELETE FROM docs WHERE name = @name` on an explicitly indexed non-PK column, **When** the prepared batch runs, **Then** the hash-index resolver deletes every target.
3. **Given** `DELETE FROM t WHERE id = 0` (literal, not a parameter), **When** the prepared batch runs, **Then** `ArgumentException` is thrown.

---

### User Story 2 - READ: use the StructRow path instead of "building a compiled SELECT" (Priority: P1) — FINDING

A caller that needs Direct-READ throughput through SQL should call `ExecuteQueryStruct` (StructRow) rather
than `ExecuteQuery` (`List<Dictionary<string,object>>`). The point-lookup parse is already skipped; the
remaining `ExecuteQuery` gap is the per-row `Dictionary` + boxing.

**Why this priority**: it corrects the earlier "compiled SELECT" premise and prevents a wasted build.

**Independent Test**: `ExecuteQueryStruct` exists and is already exercised by the comparative benchmark's
Direct/StructRow arm; the point-lookup fast path is pinned by the existing `SimpleSelectPlan` tests.

**Acceptance Scenarios**:

1. **Given** `SELECT * FROM docs WHERE name = @name` on an explicitly indexed column, **When** executed repeatedly, **Then** it resolves through `TrySelectIndexedPointLookup` with no WHERE-string rebuild and no SQL re-parse (already true — pinned by the fast-path tests).
2. **Given** a caller mapping rows by ordinal that needs StructRow, **When** it switches from `ExecuteQuery` to `ExecuteQueryStruct`, **Then** it gets the Direct-READ shape without changing storage or format.

---

### User Story 3 - INSERT: separate "ahead on plaintext" from "the deliberate encryption tax" (Priority: P2) — FINDING

INSERT is **ahead** of SQLite on the plaintext arm. The default (at-rest) arm trails by the encryption tax,
which is the price of the constitution's encrypted-by-default posture, not a code inefficiency. The only
remaining knob is `EnableBatchEncryption` (opt-in, already implemented), and the honest floor is the GCM
framing (28 B/record) plus the AES work.

**Why this priority**: it stops a hunt for a "code win" that is actually a security posture.

**Independent Test**: the comparative benchmark already reports the plaintext and at-rest arms side by side;
`DatabaseConfigDefaultsTests` pins the encryption default.

**Acceptance Scenarios**:

1. **Given** the plaintext arm, **When** INSERT is measured against same-run SQLite, **Then** it is ≥ 1,0× (measured 1,07–1,35×).
2. **Given** the at-rest arm, **When** INSERT is measured, **Then** the gap is documented as the encryption tax, with `EnableBatchEncryption` named as the opt-in lever.

---

### User Story 4 - UPDATE/DELETE raw: the remaining lever is write-volume, which is durability (Priority: P2) — FINDING, OWNER-GATED

> **Settled 2026-11-29 by measurement (`specs/005-commit-full-page-write`).** Both halves of this item were
> built and measured, and both are **refuted** as levers: the flush is page-granular read-modify-write, so a
> field-level patch changes neither the page count, the reads nor the writes (its only saving is transient
> buffer memory — wall-neutral); and the comparator's SharpCoreDB arm already runs `WalDurabilityMode = Async`
> with OS-buffered overwrite writes and an empty transaction-buffer flush, so the measured `commit` contains
> **no fsync** — SQLite's `synchronous=NORMAL` posture is already matched, and `FullSync` stays the durable
> default. The surviving candidate (write a fully covered page without reading it) measured `commit`
> **10,6 → 32,0 ms** and was reverted. This story is kept as the record of that decision, not as open work.

The raw UPDATE/DELETE gap that remains after the contiguous patch (Phase 7) and the prepared API is the
**write volume**: a same-length in-place UPDATE rewrites the whole ~620 B fixed-width record even when one
8 B field changed (10.000 × 620 B = 6,2 MB per batch), and the commit fsyncs it. A field-level write and a
WAL-fsync policy change are **durability/write-path changes** — owner decisions, not drive-bys.

**Why this priority**: it is the single largest remaining modelled lever and must be recorded as
owner-gated, not silently attempted.

**Independent Test**: `--pk-profile` pins the stage split (`parse` 35,4 %, `row-locate` 30,5 %, `commit` +
`commit-ovw-*` ~19 %); the profile is already in `specs/002` Phase 10.

**Acceptance Scenarios**:

1. **Given** a full `--pk-profile`, **When** the stages are read, **Then** `commit`/`commit-ovw-*` is the write-volume artifact, not I/O syscalls (already refuted: `commit-ovw-write` 0,1 %).
2. **Given** a proposed field-level write or fsync-policy change, **When** it is raised, **Then** it is recorded as an owner-gated durability decision with evidence, never landed opportunistically.

---

### Edge Cases

- A prepared DELETE template whose key column is the primary key: routed through the PK search / contiguous fixed-width resolver.
- A prepared DELETE template whose key column carries an explicit hash index: routed through the hash-index resolver (the benchmark's fair shape).
- A prepared DELETE template whose key column is unindexed: the structured fallback builds the predicate text per key — correct, just not text-free.
- A null key value in a parameter set: `DeleteBatchStructured` rejects it (`ArgumentException`) rather than silently no-op deleting.
- A DELETE template with a literal key (`WHERE id = 0`): rejected with `ArgumentException` — the prepared path requires parameters.
- A non-canonical UPDATE/DELETE (multi-column SET, ranges, `IN`, missing WHERE): rejected with `ArgumentException`; the caller falls back to `ExecuteBatchSQL`.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: `IDatabase.ExecuteBatchPrepared` MUST accept the canonical DELETE template `DELETE FROM <t> WHERE <key> = @whereParam` in addition to the canonical UPDATE template, with the same one-classification-per-batch contract.
- **FR-002**: The DELETE branch MUST route the already-typed key into `Table.DeleteBatchStructured`, so it shares the primary-key / hash-index / contiguous resolvers the SQL batch DELETE path uses.
- **FR-003**: A prepared DELETE template whose WHERE value is not an `@parameter` MUST throw `ArgumentException`; a parameter set missing the WHERE parameter MUST throw `ArgumentException`.
- **FR-004**: The change MUST NOT alter storage format, encryption, durability or WAL semantics (constitution §I; NET11 non-goals §6). The prepared DELETE takes the exact `RunInBatchTransaction` durability point every other batch path takes.
- **FR-005**: The change MUST NOT regress the canonical UPDATE prepared path (`ExecuteBatchPrepared_Update_AppliesEveryParameterSet`) or the non-parameter rejection (`ExecuteBatchPrepared_NonParameterTemplate_Throws`).
- **FR-006**: The READ/INSERT/UPDATE findings (US2–US4) MUST be recorded as measured conclusions, so no future session re-opens "build a compiled SELECT" or "find an INSERT code win".

### Key Entities

- **Canonical DELETE template**: `DELETE FROM <t> WHERE <key> = @param` — the shape a prepared caller issues.
- **Prepared DELETE batch**: the template classified once by `TryScanCanonicalDml` (which already returned the DELETE halves) + one typed `(KeyColumn, KeyValue)` per parameter set.
- **Encryption tax**: the measured at-rest overhead (~1,34× INSERT, ~2× UPDATE/DELETE) SQLite never pays because its benchmark arm is plaintext.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: `ExecuteBatchPrepared` deletes every targeted row for the PK shape and the indexed-column shape (100/100 both), and returns the deleted count.
- **SC-002**: The two new positive tests fail before the change (2 failures) and pass after (0 failures) — proven by reverting only `Database.Batch.cs`.
- **SC-003**: The canonical UPDATE prepared path and the existing non-parameter rejection still pass unchanged (5/5 in `ExecuteBatchPreparedTests`).
- **SC-004**: Build green; wider core suite green; the standing canaries (`ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`, `FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`, `WritePathProfilerTests`, `FixedWidthInlineValueTests`, `SingleFileDirectoryParityTests`) stay green.
- **SC-005**: The READ/INSERT/UPDATE findings are recorded with their measured ratios, encrypted and plaintext side by side, never one alone (constitution §III).

## Assumptions

- The wall-clock win of the prepared DELETE is the same class as the prepared UPDATE (4,69× on the benchmark schema): it removes the per-statement `TryScanCanonicalDml` scan and literal-to-typed conversion. The deterministic claim proven here is correctness + the one-classification-per-batch contract; the wall number is measured by the `--pk-prepared`-style arm when a DELETE arm is added.
- The INSERT at-rest gap is not a defect: the constitution mandates encryption by default, and SQLite's reference arm is plaintext. The honest comparison is plaintext-vs-plaintext (INSERT is ahead) plus the documented tax.
- `ExecuteQueryStruct` is the supported StructRow SQL read; changing `ExecuteQuery`'s return type would be a breaking API change and is out of scope.
- Field-level write and fsync-policy work stay owner-gated durability decisions (constitution §I; `INSERT_UPDATE_PERFORMANCE_PLAN.md` §0.1 decisions 5/6).

