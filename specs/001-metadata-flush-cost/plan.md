# Implementation Plan: Metadata flush cost + at-rest encryption default documentation

**Branch**: `[001-metadata-flush-cost]` | **Date**: 2026-11-29 | **Spec**: `specs/001-metadata-flush-cost/spec.md`

**Input**: Feature specification from `/specs/001-metadata-flush-cost/spec.md`

## Summary

Issue #532 is an engine defect: `Database.Flush()` calls `SaveMetadata()` unconditionally, so a
data-only flush re-serializes every table's `TableMetadataDto` and rewrites `meta.dat`. The fix
introduces a schema-dirty signal (`_schemaDirty`) — distinct from the existing data-dirty flag
(`_metadataDirty`, set by INSERT/UPDATE/DELETE for SELECT visibility) — and gates the `SaveMetadata()`
call in `Flush()` on it. The data flush itself (WAL batch buffer, tables, storage provider, storage
engine) is untouched, so durability is preserved. Issue #531 is a documentation fix (changelog +
property XML doc) and a security-posture pin test; #171 is dispositioned out of scope (the graphical
UI belongs to `MPCoreDeveloper/SCDMS`).

## Technical Context

**Language/Version**: C# 15 preview / `net11.0` (SDK `11.0.100` pinned in `global.json`)

**Primary Dependencies**: `System.Text.Json` (source-generated resolver), Microsoft.Testing.Platform (xunit.v3)

**Storage**: directory mode (`meta.dat` via `IStorage.Write`) and single-file mode (`sys:metadata` block)

**Testing**: `Microsoft.Testing.Platform` executable, `xunit.v3`; run
`tests/SharpCoreDB.Tests/bin/Release/net11.0/SharpCoreDB.Tests.exe -filterVSTest 'FullyQualifiedName~…'`

**Target Platform**: Windows / Linux / macOS, embedded engine

**Project Type**: library (engine + providers)

**Constraints**: no encryption weakening, no durability trade (constitution §I); `dotnet test` does not work here — use the MTP exe.

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

- **I. Security and Durability Non-Negotiable** — PASS. The fix only removes a redundant metadata
  serialization; the data flush and WAL/storage-engine durability are unchanged (guarded by
  `Flush_DataOnlyChange_KeepsDataDurableOnReopen`). No encryption touched; #531's secure default stays
  `true` and is pinned.
- **II. SQLite Compatibility** — PASS. No SQL surface changes.
- **III. Measured Performance, Reported Honestly** — PASS. The mechanism is pinned by a red→green
  test (`MetadataSaveCount`) rather than an inferred ratio; the reporter's absolute numbers are cited
  as the reporter's, not re-derived here.
- **IV. Verified Quality (red→green, green canaries)** — PASS. New tests are named
  `MethodName_StateUnderTest_ExpectedBehavior`, use `xunit.v3`, and were proven red before the fix
  (2 of 4 cases failed: count 1 vs 2 and 1 vs 21) then green after.
- **V. Optional, Modular Capability** — PASS. No new public API; `MetadataSaveCount` is `internal`.

No violations — Complexity Tracking is empty.

## Project Structure

### Documentation (this feature)

```text
specs/001-metadata-flush-cost/
├── spec.md      # this feature's specification
├── plan.md      # this file
└── tasks.md     # task breakdown
```

### Source Code (repository root)

```text
src/SharpCoreDB/
├── Database/Core/Database.Core.cs         # _schemaDirty, MetadataSaveCount, Flush() gate, SaveMetadata() clear
├── Database/Execution/Database.Execution.cs  # _schemaDirty = true in the 4 DDL branches
├── Database/Execution/Database.Batch.cs      # _schemaDirty = true in the batch schema branch
└── DatabaseConfig.cs                       # EnableAtRestRecordEncryption doc: flip + point-read cost + batch interaction

tests/SharpCoreDB.Tests/
├── DatabaseFlushMetadataTests.cs           # #532 red→green regression tests (4 cases)
└── DatabaseConfigDefaultsTests.cs          # #531 security-posture pin (2 cases)

docs/CHANGELOG.md                           # 2.2.0 Changed entry for the encryption default flip
```

**Structure Decision**: single project (the engine and its test project). The fix is confined to the
`Database` partial class and two of its partials; no new files under `src/`. Tests live in the
existing `tests/SharpCoreDB.Tests` project.

## Phase 0 — Research (resolved during investigation)

- **`_metadataDirty` is data-dirty, not schema-dirty.** It is set to `true` by every DML path
  (`ExecuteSQL` else-branches, `UpdateByPrimaryKey`, `DeleteByPrimaryKey`, `FinishClassifiedBatch`)
  and consumed by the SELECT-visibility flush. The issue's suggested fix ("consult `_metadataDirty`")
  would therefore not work — a data-only INSERT sets it. Hence the dedicated `_schemaDirty` flag.
- **DDL is already persisted eagerly.** `IsSchemaChangingCommand` → `ForceSave()` → `SaveMetadata()`;
  the batch dispatcher calls `SaveMetadata()` directly for schema-changing batches; `Dispose` and
  `Load` migration also save. So `Flush()` never needs to save metadata; `_schemaDirty` is a
  defensive gate.
- **Auto-increment counters are re-derived on reopen** (`InitializeAutoIncrementCountersFromData`),
  so a skipped data-only metadata save cannot lose them.

## Phase 1 — Design

- Add `private bool _schemaDirty;` and `internal int MetadataSaveCount { get; private set; }` to
  `Database` (`Database.Core.cs`).
- `SaveMetadata()` increments `MetadataSaveCount` and clears both `_metadataDirty` and `_schemaDirty`.
- `Flush()` replaces the unconditional `SaveMetadata();` with `if (_schemaDirty) { SaveMetadata(); }`.
- Set `_schemaDirty = true` before `ForceSave()` in the four `ExecuteSQL` DDL branches and before the
  batch dispatcher's `SaveMetadata()`.
- Document the #531 flip on the property and in the changelog; add the pin tests.

## Complexity Tracking

*(No constitution violations — empty.)*
