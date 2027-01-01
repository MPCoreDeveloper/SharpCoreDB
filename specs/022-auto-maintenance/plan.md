# Implementation Plan: Optional automatic maintenance for single-file databases

**Branch**: `022-auto-maintenance` | **Date**: 2027-01-01 | **Spec**: [spec.md](spec.md)

## Summary

Replace the dead `AutoVacuum` options and `AutoMaintenanceService` stub with a guarded, opt-in single-file maintenance path, real background service, optional index maintenance policy, crash recovery for full VACUUM, and documentation/observability.

## Technical Context

**Language/Version**: C# 15 / .NET 11 (`net11.0`)
**Primary dependencies**: `Microsoft.Extensions.Logging` (already in core), zero new external dependencies
**Storage**: Single-file `.scdb` (`SingleFileStorageProvider`, `FreeSpaceManager`, WAL/undo log); directory layout VACUUM remains no-op
**Testing**: xUnit v3 via Microsoft.Testing.Platform executable
**Target Platform**: Windows/Linux/macOS, x64/ARM64
**Performance Goals**: Maintenance runs only after a completed durable flush; cheap stats check otherwise; bounded time budget for incremental work
**Constraints**: Never weaken encryption, WAL/durability, reopen round-trip canaries, fixed-width default, or package versions

## Constitution Check

- Security/durability: automatic work only after durable flush, never inside commit; crash recovery restores backup; encryption options preserved in temp VACUUM file. PASS.
- SQLite compatibility: no SQL surface changes; automatic maintenance is storage-internal. PASS.
- Measured performance: benchmarks not claimed; only writes/space reclamation proven by tests. PASS.
- Verified quality: red-to-green tests for guards, service, rebuild and crash recovery; canaries run. PASS.
- Optional capability: all opt-in/default off; presets corrected. PASS.

## Project Structure

```text
src/SharpCoreDB/Services/AutoMaintenanceService.cs
src/SharpCoreDB/Storage/SingleFileStorageProvider.cs
src/SharpCoreDB/Indexing/AdaptiveIndexManager.cs
src/SharpCoreDB/Storage/IStorageProvider.cs
src/SharpCoreDB/DatabaseOptions.cs
src/SharpCoreDB/DatabaseExtensions.cs
tests/SharpCoreDB.Tests/Storage/AutoMaintenanceTests.cs
specs/022-auto-maintenance/
docs/scdb/PRODUCTION_GUIDE.md, docs/CHANGELOG.md, docs/FEATURE_MATRIX.md
```

## Phase 0: Research

- **Decision**: Keep VACUUM manual semantics unchanged; automatic path delegates to `VacuumAsync`.
- **Decision**: Share a single `AutoMaintenancePolicy` evaluator between the engine trigger and `AutoMaintenanceService`.
- **Decision**: Freeze/guard automatic maintenance by checking transaction, pending writes and a single-flight flag; full rewrite crash recovery happens on open before any file read.
- **Decision**: `AdaptiveIndexManager` remains the policy/reporting layer; actual engine rebuild is an explicit opt-in action invoked by the service/caller.
- **Alternatives**: Background timer-only scheduling was rejected because it can overlap writes; option-only wiring without guards was rejected.

## Phase 1: Design and Contracts

- `AutoVacuumDecision` / `AutoMaintenancePolicy`: thresholds (16 MiB min file, 1 MiB min wasted, 2x full headroom, 16 GiB downgrade), effective mode and reason.
- `StorageStatistics` additive fields: `LastMaintenance`, `LastMaintenanceReclaimedBytes`, `LastMaintenanceError`, `NextMaintenance` (nullable; populated from the active `AutoMaintenanceService` schedule, `null` when no timer is active).
- `AutoMaintenanceService` public constructor keeps existing signature with optional `ILogger<AutoMaintenanceService>?` and options, adds async `RunMaintenanceAsync` and `LastResult`.
- `AdaptiveIndexManager`: `RecordIndexHealth`, `PlanMaintenance`, `ExecuteMaintenance` callback hooks; options `AutoRebuildIndexes`, `IndexFragmentationThreshold`, `IndexDeleteRatioThreshold`.
- Quickstart validation: tests listed below.

## Phase 2: Implementation

1. Fix `GetStatistics().FragmentationPercent` to use actual FSM fragmentation and persist header value.
2. Add policy, guard checks and auto trigger after durable flush.
3. Add full-vacuum crash recovery and temp/backup handling.
4. Wire `AutoMaintenanceService` real steps, logging, single-flight, interval, cancellation and bounded work.
5. Add optional index maintenance policy and actual `Table.RebuildIndex` support for non-columnar layouts.
6. Correct presets, docs, changelog and feature matrix.

## Phase 3: Validation

- Targeted new tests red before implementation where feasible.
- Build `SharpCoreDB.Tests` and run `AutoMaintenance` / `FreeSpaceManager` / `IndexEnhancement` / durability canaries.
- Run SQLite sequence oracle with maintenance enabled.
- Run format/check if applicable, build CI solution filter.
