# Tasks: Optional automatic maintenance for single-file databases

**Input**: Design documents from `specs/022-auto-maintenance/`

**Prerequisites**: plan.md, spec.md

## Phase 1: Setup

- [X] T001 Add shared `AutoVacuumDecision` / `AutoMaintenancePolicy` in `src/SharpCoreDB/Services/AutoMaintenancePolicy.cs`.
- [X] T002 Add additive observability fields to `StorageStatistics` in `src/SharpCoreDB/Storage/IStorageProvider.cs`.

## Phase 2: Foundational

- [X] T003 Compute real fragmentation from `FreeSpaceManager.GetDetailedStatistics()` in `SingleFileStorageProvider.GetStatistics`, update header value, and expose last maintenance data.
- [X] T004 Add full-vacuum crash recovery and safe swap in `SingleFileStorageProvider.OpenLocked` / `VacuumFullAsync`; preserve encryption.
- [X] T005 Add red-to-green tests for policy thresholds, default-off and crash recovery in `tests/SharpCoreDB.Tests/Storage/AutoMaintenanceTests.cs`.

## Phase 3: User Story 1 - Safe automatic VACUUM (P1)

- [X] T006 [US1] Wire `DatabaseOptions.AutoVacuum`/`AutoVacuumMode`/`FragmentationThreshold` into `SingleFileStorageProvider` after completed durable flush with transaction/pending/single-flight/headroom guards.
- [X] T007 [US1] Make preset factories in `DatabaseOptions.cs` keep automatic vacuum off.
- [X] T008 [US1] Add engine-level tests for above/below threshold, default off, busy transaction skip, low headroom refusal, large-file downgrade and reopen.

## Phase 4: User Story 2 - Real background service (P2)

- [X] T009 [US2] Replace `AutoMaintenanceService` stub with checkpoint/flush, gated vacuum, stats refresh, `ILogger`, single-flight, minimum interval, cancellation and dispose handling.
- [X] T010 [US2] Add service tests for real work, concurrent trigger single-flight, dispose during run and failure isolation; remove Console output.

## Phase 5: User Story 3 - Optional index maintenance (P3)

- [X] T011 [US3] Extend `AdaptiveIndexManager` with measured index health and opt-in maintenance plan (rebuild/drop default off).
- [X] T012 [US3] Make `Table.RebuildIndex` work for directory append-only/page-based layouts and expose a safe maintenance rebuild hook through `ITable`.
- [X] T013 [US3] Add index maintenance tests for off-by-default planning, thresholds, unused report/drop opt-in, full-scan equivalence before/after reopen and concurrent writes; run SQLite sequence oracle.

## Phase 6: Polish and Documentation

- [X] T014 Document options, guards, limits, trade-offs, presets and observability in `docs/scdb/PRODUCTION_GUIDE.md`, `docs/manual/database.md`, `docs/CHANGELOG.md` and `docs/FEATURE_MATRIX.md`.
- [X] T015 Build CI solution filter, run targeted core tests and durability canaries, verify coverage floor, update this task list to `[X]`.

