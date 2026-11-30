# Implementation Plan: READ / INSERT / UPDATE / DELETE parity — what is actually left

**Branch**: `[004-read-insert-delete-parity]` | **Date**: 2026-11-29 | **Spec**: [spec.md](./spec.md)

**Input**: Feature specification from `/specs/004-read-insert-delete-parity/spec.md`

## Summary

The investigation found that **three of the four arms are already at or beyond SQLite on the fair plaintext
comparison**, and the remaining gaps are (a) the deliberate encryption tax (a security posture, not a
defect), (b) the `Dictionary` materialisation inherent to `ExecuteQuery`'s contract (with `ExecuteQueryStruct`
as the StructRow fast path), and (c) write-volume/fsync, which is a durability decision. The one remaining
**safe, contained** code lever is the **prepared DELETE**: extending `ExecuteBatchPrepared` (UPDATE-only today)
to accept the canonical `DELETE FROM <t> WHERE <key> = @param` template, routing the typed key into the
existing `Table.DeleteBatchStructured` resolver. That is delivered in this session, red→green.

## Technical Context

**Language/Version**: C# 15 preview / .NET 11 (`LangVersion=preview`, `net11.0`)

**Primary Dependencies**: none new — `System.*` only; SIMD stays on `System.Runtime.Intrinsics`

**Storage**: SharpCoreDB's own append-only / page-based / single-file engines; the change touches no storage
format, no encryption, no WAL semantics

**Testing**: xUnit v3 4.0.0 via the Microsoft.Testing.Platform executable
(`tests/SharpCoreDB.Tests/bin/Release/net11.0/SharpCoreDB.Tests.exe -filterVSTest …`); `dotnet test` is not
usable in this repository

**Target Platform**: `net11.0`, Windows/Linux

**Project Type**: library (embedded database engine + ADO.NET provider)

**Performance Goals**: prepared DELETE is the same class as the prepared UPDATE (4,69× raw on the benchmark
schema); no regression to the existing UPDATE prepared path

**Constraints**: no storage/format/encryption/durability change; no public API break; no weakening of
encryption or durability (constitution §I)

**Scale/Scope**: one method (`Database.ExecuteBatchPrepared`), three doc comments, one test class

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

| Gate | Verdict |
|---|---|
| §I Encrypted by default / no weakening | **PASS** — the DELETE branch encrypts/tombstones exactly as `DeleteBatchStructured` already does; nothing bypasses encryption |
| §I Durability (WAL, crash consistency, reopen round-trip) | **PASS** — the branch runs inside the shared `RunInBatchTransaction` (the same `CommitSync` + `FlushTransactionBuffer` pair every batch path pays) |
| §II SQLite compatibility is a floor | **PASS** — canonical DELETE shape accepted; non-canonical shapes still rejected to the general path |
| §III Ratios, encrypted + plaintext side by side | **PASS** — the spec records both arms; this change's proof is correctness + red→green, not an absolute ops/s claim |
| §VI No package/version changes | **PASS** — none |
| §11 SIMD standards | **N/A** — no SIMD added |

**Result: PASS. No complexity violation to justify.**

## Project Structure

### Documentation (this feature)

```text
specs/004-read-insert-delete-parity/
├── spec.md              # this feature's requirements + corrected findings
├── plan.md              # this file
└── tasks.md             # task list + delivery status
```

### Source Code (repository root)

```text
src/
├── SharpCoreDB/
│   ├── Database/Execution/Database.Batch.cs     # ExecuteBatchPrepared: UPDATE + DELETE branch (CHANGED)
│   ├── Interfaces/IDatabase.cs                  # contract doc (CHANGED, doc only)
│   └── DataStructures/Table.StructuredDml.cs    # DeleteBatchStructured (unchanged, reused)
└── SharpCoreDB.Data.Provider/
    └── SharpCoreDBConnection.cs                 # passthrough doc (CHANGED, doc only)

tests/SharpCoreDB.Tests/
└── ExecuteBatchPreparedTests.cs                 # +3 tests (2 positive DELETE, 1 rejection)
```

**Structure Decision**: single project, partial-class layout unchanged. The DELETE branch is an additive
branch inside the existing `ExecuteBatchPrepared`, not a new class — it reuses `TryScanCanonicalDml`
(which already returned the DELETE halves) and `DeleteBatchStructured` (which the SQL batch DELETE path and
the SQL-free `DeleteBatch` already share).

## Phase 0 — Research (conclusions, not open questions)

1. **Where does the SQL READ time go?** Not the parse: `SimpleSelectPlan.TryCreate` +
   `TrySelectIndexedPointLookup` already skip it for `WHERE indexed_col = @param`. The residual is the
   `Dictionary<string,object>` materialisation (`DeserializeRowWithSimd` / `DeserializeRowFixedWidth` box one
   `object` per column), which is the `ExecuteQuery` contract. `ExecuteQueryStruct` is the StructRow fast path.
2. **Why is INSERT "behind" in the default arm?** It is not behind on plaintext (1,07–1,35× ahead). The
   at-rest arm pays the encryption tax (~1,34×, already reduced from 1,90× by cipher pooling / the nonce
   counter). SQLite's arm is plaintext, so the comparison is not like-for-like.
3. **What is left on UPDATE?** The contiguous patch (Phase 7 of `specs/002`) and the prepared API (PR #534)
   closed the safe levers. The remainder is write-volume (`commit`/`commit-ovw-*`): a same-length in-place
   UPDATE rewrites the whole ~620 B record for one 8 B field. That is a durability/write-path change (owner).
4. **What is the safe DELETE lever?** `ExecuteBatchPrepared` accepted only UPDATE; the canonical DELETE
   halves were already produced by `TryScanCanonicalDml` but discarded. Bind them into `DeleteBatchStructured`.

## Phase 1 — Design (delivered)

**`Database.ExecuteBatchPrepared` new shape** (one classification per batch, both verbs):

1. `TryScanCanonicalDml` succeeds → `setCol` empty means DELETE, non-empty means UPDATE.
2. `whereValRaw` must be `@param` (both verbs); `setValRaw` must be `@param` for UPDATE.
3. Table must resolve to a `DataStructures.Table`.
4. DELETE: build `List<(string KeyColumn, object? KeyValue)>` from the parameter sets, then
   `RunInBatchTransaction(() => concrete.DeleteBatchStructured(keys))`.
5. UPDATE: unchanged — build the single-assignment ops and call `UpdateMultiplePrepared`.

**Why this ordering**: the parameter validation stays ahead of the table lookup, so
`ExecuteBatchPrepared_NonParameterTemplate_Throws` keeps throwing `ArgumentException` (not
`InvalidOperationException`) for a non-parameter UPDATE template — verified by the existing test staying green.

## Complexity Tracking

> No violations. The change is +~30 lines in one method, an additive branch with no new type, no new file,
> no interface change (the signature is unchanged), and no storage/durability surface.

