# Tasks: Metadata flush cost + at-rest encryption default documentation

**Input**: Design documents from `/specs/001-metadata-flush-cost/`

**Prerequisites**: `plan.md` (required), `spec.md` (required for user stories)

**Tests**: This feature explicitly requests regression tests (owner directive: prevent regression), so
test tasks are included and were written first, proven red, then made green.

**Organization**: Tasks are grouped by user story. `[P]` = parallelizable; `[USn]` = user story.

## Phase 1: Setup

- [x] T001 Confirm the defects against master: `Flush()` calls `SaveMetadata()` unconditionally; `_metadataDirty` is set by DML, not only DDL.

## Phase 2: Foundational

- [x] T002 Add `internal int MetadataSaveCount { get; private set; }` to `Database` and increment it at the top of `SaveMetadata()` (`src/SharpCoreDB/Database/Core/Database.Core.cs`) — the deterministic observation point.
- [x] T003 [P] Add `private bool _schemaDirty;` (schema-dirty signal) next to `_metadataDirty`, with an XML doc explaining the data-dirty vs schema-dirty split.

## Phase 3: User Story 1 — data-only flush must not rewrite metadata (P1) 🎯 MVP

**Goal**: `Flush()` serializes the schema only when it changed; durability unchanged.

**Independent Test**: `DatabaseFlushMetadataTests` (4 cases).

### Tests for User Story 1 (written first, proven red) ⚠️

- [x] T004 [P] [US1] `Flush_DataOnlyChange_DoesNotRewriteMetadata` — `MetadataSaveCount` unchanged after an insert+flush (`tests/SharpCoreDB.Tests/DatabaseFlushMetadataTests.cs`).
- [x] T005 [P] [US1] `Flush_RepeatedDataOnlyFlushes_DoNotRepeatedlySerializeSchema` — 20 insert+flush cycles do not advance the count.
- [x] T006 [P] [US1] `Flush_SchemaChange_StillPersistsMetadataOnReopen` — a created+flushed table survives a reopen.
- [x] T007 [P] [US1] `Flush_DataOnlyChange_KeepsDataDurableOnReopen` — rows written through data-only flushes survive a reopen.
- [x] T008 [US1] Prove red: build the test project and run `-filterVSTest 'FullyQualifiedName~DatabaseFlushMetadataTests'`. Recorded: 2 failed (`Expected 1, Actual 2` and `Expected 1, Actual 21`), 2 passed.

### Implementation for User Story 1

- [x] T009 [US1] Gate the `SaveMetadata()` call in `Flush()` on `_schemaDirty` and clear `_schemaDirty` in `SaveMetadata()` (`Database.Core.cs`).
- [x] T010 [US1] Set `_schemaDirty = true` before `ForceSave()` in the four `ExecuteSQL` schema branches (`Database.Execution.cs`).
- [x] T011 [P] [US1] Set `_schemaDirty = true` before the batch dispatcher's `SaveMetadata()` (`Database.Batch.cs`).
- [x] T012 [US1] Prove green: rebuild and re-run `DatabaseFlushMetadataTests` — `Total: 4, Failed: 0`.

**Checkpoint**: #532 mechanism fixed and pinned.

---

## Phase 4: User Story 2 — document the 2.2.0 default flip + pin the posture (P2)

**Goal**: the at-rest encryption default flip is documented and cannot silently flip back.

**Independent Test**: `DatabaseConfigDefaultsTests` (2 cases).

- [x] T013 [P] [US2] Add to the `EnableAtRestRecordEncryption` XML doc: the 2.2.0 flip, the ~40% (~1.66×) point-read cost, and the `EnableBatchEncryption` interaction (`src/SharpCoreDB/DatabaseConfig.cs`).
- [x] T014 [P] [US2] Add a `[2.2.0] → Changed` changelog entry for the flip (`docs/CHANGELOG.md`).
- [x] T015 [P] [US2] `DatabaseConfig_Default_EncryptsPerRecordAtRest` + `DatabaseConfig_DefaultPreset_EncryptsPerRecordAtRest` (`tests/SharpCoreDB.Tests/DatabaseConfigDefaultsTests.cs`).

---

## Phase 5: User Story 3 — disposition #171 (P3)

- [x] T016 [US3] Record #171 as out of scope for this repository (graphical UI belongs to `MPCoreDeveloper/SCDMS`); no code. (Tracked in `spec.md` US3.)

---

## Phase 6: Polish & Cross-Cutting

- [x] T017 Build the test project: `dotnet build tests/SharpCoreDB.Tests/SharpCoreDB.Tests.csproj -c Release -f net11.0` — 0 errors.
- [x] T018 Run the wider core suite (CATEGORY filter excludes Debug/Manual/Performance) plus the canaries to confirm no regression.
- [ ] T019 Post the #532 close comment with the red→green evidence; keep #532 open until the reporter's ServiceMq harness is re-run against the fixed build (`.clinerules/30-issue-closure.md`).

## Dependencies & Execution Order

- Setup (T001) → Foundational (T002–T003) → US1 tests (T004–T008, red) → US1 fix (T009–T011) → US1 green (T012).
- US2 (T013–T015) is independent of US1 and can run in parallel.
- Polish (T017–T019) last. T018 (wider suite) gates the claim of "no regression".

## Implementation Strategy

MVP = US1 fixed and pinned (T001–T012). US2 is documentation + a canary. US3 is a disposition. The
wider-suite run (T018) and the reporter-harness re-run (T019) are the remaining closure gates.
