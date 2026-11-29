# Feature Specification: Close the SQLite UPDATE/DELETE gap (deferred-span batch classification)

**Feature Branch**: `[002-sqlite-update-delete-parity]`

**Created**: 2026-11-29

**Status**: Plan approved; Phase A (spec + canary) delivered, Phase B (core refactor) gated

**Input**: Owner request: close the SQLite UPDATE/DELETE gap without regressing INSERT/READ, using
.NET 11 / C# 15 features. Grounded in `docs/performance/INSERT_UPDATE_PERFORMANCE_PLAN.md` (§4/§6/§7/§9/§11),
`docs/performance/NET11_C15_PERFORMANCE_PLAN.md` (§2/§4 P2), and the worklog queue head (session 87:
"deferred-span classification for UPDATE, gated on a measured timing win").

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Close the UPDATE gap on the fair-PK arm (Priority: P1)

On the fair-PK fixed-width plaintext arm (`--pk`), UPDATE is the only column behind SQLite on the
current build (measured 2026-11-29: **548.970 vs 752.439 ops/s, 0,73×**, same-run SQLite). A caller
issuing a batch of canonical `UPDATE t SET c = <lit> WHERE k = <lit>` statements pays a per-statement
classification that materialises 5 strings + a `Dictionary<string,object>` (~432 B, ~0,6–0,8 µs), which
is the largest attributable per-statement stage.

**Why this priority**: it is the single column the owner called out and the only structural lever the
plan still carries (NET11 P2).

**Independent Test**: `--pk` (FW plaintext) UPDATE ratio ≥ 1,0× against the same-run SQLite arm,
median-of-3, with INSERT and READ staying ≥ 1,0×; plus an allocation canary proving the per-statement
classification allocation drops.

**Acceptance Scenarios**:

1. **Given** a batch of canonical single-column UPDATE statements, **When** it is dispatched, **Then** the classifier no longer materialises a per-statement `Dictionary<string,object>` on the canonical path.
2. **Given** the same batch shape, **When** the change is measured against the same-run SQLite arm, **Then** the UPDATE ratio is ≥ 1,0× and INSERT/READ are ≥ 1,0×.

---

### User Story 2 - Close the DELETE gap (Priority: P1)

DELETE shares the same per-statement classification floor (measured **636.395 vs 780.019, 0,82×**).
Its per-key index cost was already removed by `EnableDeferredDeleteIndexes`; what remains is the same
classification cost.

**Why this priority**: same lever as US1, same acceptance shape.

**Independent Test**: `--pk` DELETE ratio ≥ 1,0×, same protocol.

**Acceptance Scenarios**:

1. **Given** a batch of canonical `DELETE FROM t WHERE k = <lit>` statements, **When** dispatched, **Then** no per-statement `Dictionary`/string blow-up occurs on the canonical path.
2. **Given** the measure, **Then** the DELETE ratio is ≥ 1,0× with INSERT/READ unregressed.

---

### User Story 3 - Prove the lever with a deterministic allocation canary (Priority: P1)

The wall-clock on this box is noise-dominated (§2 of both perf plans); the deterministic column is
per-statement allocation. The change is proven by a canary in the `InsertBatchAllocationTests` style.

**Why this priority**: the plan's own rail — "ship only on a measured timing win; allocation alone is
not enough for the verdict, but it is the deterministic floor".

**Independent Test**: `BatchUpdateClassificationAllocationTests` reads `GC.GetAllocatedBytesForCurrentThread()`
around a warmed batch of UPDATE statements and asserts a B/statement ceiling.

**Acceptance Scenarios**:

1. **Given** a warmed batch of 2.000 canonical UPDATE statements, **When** measured, **Then** the allocation is at most the pinned ceiling (and lower after P2 lands).

---

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: The batch classifier (`Database.Batch.cs` — `TryScanCanonicalDml`, `TryParseUpdateForBatch`, `TryParseDeleteForBatch`) MUST hand the UPDATE/DELETE core a **deferred-span / single-assignment** representation on the canonical path, materialising a `Dictionary`/strings only where the core genuinely needs them.
- **FR-002**: The change MUST be **default-off behind a `DatabaseConfig` flag** and reproduce the current behaviour byte-for-byte when off (full statement/parameter/type matrix).
- **FR-003**: The change MUST NOT alter storage format, encryption, durability or WAL semantics (constitution §I; NET11 non-goals §6).
- **FR-004**: The change MUST keep INSERT and READ at ≥ 1,0× vs the same-run SQLite arm (no regression).
- **FR-005**: A deterministic allocation canary MUST pin the per-statement classification allocation.

### Key Entities

- **Canonical DML statement**: `UPDATE <t> SET <c> = <lit> WHERE <k> = <lit>` / `DELETE FROM <t> WHERE <k> = <lit>` — the shape the `--pk` arm issues.
- **Deferred-span classification**: a `ref struct` carrying `ReadOnlySpan<char>` halves of the statement (C# 15 `ref` fields) + the typed key value; strings materialised lazily.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: `--pk` FW plaintext UPDATE ratio ≥ 1,0× against same-run SQLite (was 0,73×), median-of-3; INSERT and READ ≥ 1,0×.
- **SC-002**: `--pk` DELETE ratio ≥ 1,0× (was 0,82×), same protocol.
- **SC-003**: Encrypted (default) and `NoEncryptMode=true` reported side by side, never one alone (constitution §III).
- **SC-004**: The allocation canary passes; the wider core suite and the standing canaries stay green; `--gate` PASSED (capability statistic).
- **SC-005**: A change that measures "the same" is recorded as **not shipped**, never as a silent micro-change.

## Assumptions

- The wall-clock win is expected to be **single-digit %** (allocation ~12 % of per-statement cost per NET11 §2), so the verdict here is the **allocation** column plus the same-run ratio — not an absolute ops/s claim (constitution §III: ratios only).
- The full core refactor (threading a single-assignment struct through `UpdateMultiplePrepared` / `UpdateMultipleCore` / `TryBulkUpdateContiguousFixedWidth`) is a multi-step, gated item; this feature ships the plan + canary first and lands the refactor only on a measured win.

