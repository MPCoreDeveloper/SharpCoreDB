# Implementation Plan: Close the SQLite UPDATE/DELETE gap

**Branch**: `[002-sqlite-update-delete-parity]` | **Date**: 2026-11-29 | **Spec**: `specs/002-sqlite-update-delete-parity/spec.md`

**Input**: Feature specification from `/specs/002-sqlite-update-delete-parity/spec.md`

## Summary

The only column behind SQLite on the fair-PK arm is UPDATE (0,73×) and DELETE (0,82×), and their one
structural remaining cost is the per-statement batch classification: `TryScanCanonicalDml` +
`TryParseUpdateForBatch` (`Database.Batch.cs`) materialise 5 strings + a `Dictionary<string,object>`
(~432 B, ~0,6–0,8 µs) per statement, which the UPDATE core then consumes. The fix replaces that with a
**deferred-span / single-assignment** representation (C# 15 `ref struct` over the statement + a typed
key/value), threading a single-assignment shape into `UpdateMultiplePrepared`/`UpdateMultipleCore`, so
the `Dictionary` and the value strings are only materialised on the `SelectInternal` fallback. It is
default-off behind a `DatabaseConfig` flag and ships only on a measured win.

## Technical Context

**Language/Version**: C# 15 preview / `net11.0` (SDK `11.0.100` pinned in `global.json`)

**Primary Dependencies**: `System.Runtime.Intrinsics` (SIMD keyword scan), `System.Buffers`/`SearchValues<char>`

**Storage**: AppendOnly fixed-width (the `--pk` arm) and PageBased; no format change

**Testing**: Microsoft.Testing.Platform / `xunit.v3`; allocation canary via `GC.GetAllocatedBytesForCurrentThread`

**Target Platform**: Windows / Linux / macOS, embedded engine

**Constraints**: no encryption/durability/format change; no `System.Numerics.Vector<T>` (SIMD_STANDARDS)

## Constitution Check

- **I. Security & Durability** — PASS. Classification-only; no WAL/format/encryption change.
- **II. SQLite Compatibility** — PASS. No SQL surface change; a full statement/parameter/type matrix guards the refactor.
- **III. Measured Performance, Honest** — PASS. Ratios only, same-run SQLite, encrypted + `NoEncryptMode` side by side; the wall is noise-dominated, so the deterministic allocation column carries the verdict.
- **IV. Verified Quality** — PASS. Allocation canary (red→green), wider suite, standing canaries, `--gate` capability.
- **V. Optional/Modular** — PASS. New flag is default-off; no public API break.

No violations — Complexity Tracking empty.

## Project Structure

```text
specs/002-sqlite-update-delete-parity/
├── spec.md      # specification
├── plan.md      # this file
└── tasks.md     # task breakdown

src/SharpCoreDB/
├── Database/Execution/Database.Batch.cs      # TryScanCanonicalDml / TryParseUpdateForBatch / TryParseDeleteForBatch
├── DataStructures/Table.CRUD.cs              # UpdateMultiplePrepared / UpdateMultipleCore / TryBulkUpdateContiguousFixedWidth
└── DatabaseConfig.cs                         # default-off flag

tests/SharpCoreDB.Tests/Net11/
└── BatchUpdateClassificationAllocationTests.cs   # the allocation canary
```

## Phase 0 — Research (resolved)

- The identity-remap INSERT fast path is refuted (894→891 B/row); `new Dictionary(1)` saves nothing; `UnquoteSqlLiteral` is already allocation-free; flipping the FW layout default is a measured −24 % regression (forbidden). Do not retry these.
- Session 76 already moved the WHERE key "claim while spans"; the remaining allocation is the `Dictionary` + `table`/`setCol`/`setValRaw`/`whereCol`/`whereValRaw` strings.
- The DELETE per-key index cost is already removed (`EnableDeferredDeleteIndexes`); DELETE shares this classification cost.

## Phase 1 — Design

1. Add `DatabaseConfig.EnableDeferredSpanClassification` (default **false**).
2. `TryScanCanonicalDml` returns `ReadOnlySpan<char>` halves; `TryParseUpdateForBatch` materialises strings only where required (table/column lookups) and, when the flag is on, builds an `UpdateAssignment` (single `string Column, object Value`) instead of a `Dictionary`.
3. Add `UpdateMultiplePreparedSingle` / a single-assignment overload of `UpdateMultipleCore` that runs the identical body; the fallback materialises the `Dictionary` only when `SelectInternal` is reached.
4. SIMD keyword/quote scans (`TryConsumeKeyword`, `TryReadLiteralUntilWhere`) with `Vector128/256` + scalar tail (no AVX-512: statements are < 1024 chars) — as an opt-in micro-opt behind its own measurement.

## Complexity Tracking

*(No constitution violations.)*

## Measured baseline (this session, same build, `--pk-profile`)

`UPDATE … WHERE id = ?` — 10.000 statements in one `ExecuteBatchSQL` over 100.000 rows, AppendOnly
fixed-width plaintext:

| stage | total ms | calls | share | alloc | B/call |
|---|---:|---:|---:|---:|---:|
| **parse (classification)** | 27,9 | 10.000 | **35,0 %** | 4,7 MB | **497** |
| row-locate (whole-file snapshot) | 24,0 | 1 | 30,2 % | 6,2 MB | 6.462.272 |

The timed `--pk` arm on the same box reads UPDATE **548.970 ops/s (1,82 µs/update)**, DELETE 636.395,
INSERT 230.983, READ 138.795, against a same-run SQLite of 752.439 / 780.019 / 171.670 / 107.380. The
`parse` stage being the largest *attributable* per-statement share — and 497 B/call matching the plan's
recorded ~500 B/statement — is what makes the deferred-span classification the target (and why the
whole-file `row-locate` snapshot is a separate, one-call cost, not a per-operation one). ⚠️ The profiled
pass dilates `parse` (profiler overhead); the timed arm is the ratio source, the stage shares the
attribution — never mix the two.

