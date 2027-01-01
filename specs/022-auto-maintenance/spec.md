# Feature Specification: Optional automatic maintenance for single-file databases

**Feature Branch**: `022-auto-maintenance`

**Created**: 2027-01-01

**Status**: Implemented

**Input**: Work through open issues #1272, #1267, #1268, #1269, #1270 and #1271 using Spec Kit.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Safe opt-in automatic VACUUM (Priority: P1)

An embedded application opts into automatic maintenance with `DatabaseOptions.AutoVacuum = true`. After a durable write flush, the single-file engine checks fragmentation and reclaims wasted space only when safe and worthwhile. Defaults stay off.

**Why this priority**: The existing options were dead and presets claimed automatic vacuuming that never happened. Unsafe automatic VACUUM could corrupt files or exhaust disk.

**Independent Test**: On a fragmented single-file database above threshold, maintenance runs; below threshold or with default options it does not; busy transactions and low disk headroom are refused without corruption.

**Acceptance Scenarios**:

1. **Given** `AutoVacuum = true` and fragmentation above `FragmentationThreshold`, **When** a durable flush completes, **Then** maintenance runs and statistics expose last run and reclaimed bytes.
2. **Given** fragmentation below threshold, a tiny file or fewer than 1 MiB wasted bytes, **When** a durable flush completes, **Then** no automatic VACUUM runs.
3. **Given** default options (`AutoVacuum = false`), **When** writes and flushes complete, **Then** no automatic VACUUM runs.
4. **Given** an open transaction or pending writes, **When** the trigger fires, **Then** it skips and retries after the next completed durable flush.
5. **Given** insufficient free disk space for Full VACUUM headroom, **When** maintenance is considered, **Then** it is refused with a diagnostic and no file rewrite starts.
6. **Given** a file at least 16 GiB, **When** Full mode is requested, **Then** bounded Incremental mode is used instead.
7. **Given** a crash between backup and temp promotion during Full VACUUM, **When** reopened, **Then** the original is restored and reopens consistently.

---

### User Story 2 - Real background maintenance service (Priority: P2)

`AutoMaintenanceService` performs real checkpoint/flush, threshold-gated VACUUM and statistics refresh through `ILogger`, with single-flight execution, minimum interval, cancellation on dispose and bounded work. Failures never crash the host.

**Why this priority**: The service stub only cleared the query cache and wrote to `Console`.

**Independent Test**: Trigger maintenance and verify storage activity/logging; trigger concurrently and verify single-flight; dispose during run and verify cancellation; assert no `Console.WriteLine` remains.

**Acceptance Scenarios**:

1. **Given** a threshold-gated database, **When** maintenance triggers, **Then** checkpoint/flush and gated vacuum run and statistics refresh.
2. **Given** two simultaneous triggers, **When** maintenance is already running, **Then** only one run executes.
3. **Given** disposal during maintenance, **When** dispose completes, **Then** the background run is cancelled without throwing.
4. **Given** a maintenance failure, **When** it runs, **Then** the host is unaffected and the failure is logged through `ILogger`.

---

### User Story 3 - Optional index maintenance policy (Priority: P3)

`AdaptiveIndexManager` accepts measured index health, reports rebuild candidates above fragmentation/delete thresholds, and reports or optionally drops unused indexes. It never creates or drops indexes without an explicit option and defaults off.

**Why this priority**: The manager only recommended indexes; maintenance needs measured thresholds and must preserve query correctness.

**Independent Test**: Record health crossing thresholds and verify the plan; default options produce no actions; rebuild an index and verify query results match a full scan before/after, across reopen and with concurrent writes; run the SQLite sequence oracle.

**Acceptance Scenarios**:

1. **Given** default options, **When** planning runs, **Then** no index is rebuilt or dropped.
2. **Given** `AutoRebuildIndexes = true` and health above thresholds, **When** planning runs, **Then** the index is reported for rebuild.
3. **Given** `AutoDropUnusedIndexes = false`, **When** an index is unused, **Then** it is reported only and not dropped.
4. **Given** `AutoDropUnusedIndexes = true`, **When** an index is unused beyond inactivity threshold, **Then** it is included in the drop plan.
5. **Given an optional rebuild, **When** queries run before/after and after reopen, **Then** results equal a full scan.

### Edge Cases

- File below 16 MiB or below 1 MiB wasted bytes: ignore.
- Active transaction or pending writes: skip and retry after the next completed durable flush.
- Free disk space below 2x file size for Full: refuse before starting.
- Full on a file at least 16 GiB: downgrade to Incremental.
- Crash between backup and temp promotion: restore `.backup` on reopen and delete partial temp.
- Dispose during maintenance: cancel and await completion.
- Index drop option off: report only.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: `DatabaseOptions.AutoVacuum`, `AutoVacuumMode` and `FragmentationThreshold` MUST be evaluated by the single-file engine after a completed durable flush, never inside a commit.
- **FR-002**: Automatic maintenance MUST be off by default. Built-in presets MUST NOT claim `AutoVacuum = true`.
- **FR-003**: Automatic VACUUM MUST ignore files below 16 MiB and runs with less than 1 MiB wasted bytes.
- **FR-004**: Full automatic VACUUM MUST require 2x file-size free disk headroom and MUST surface a diagnostic without starting when insufficient.
- **FR-005**: Full maintenance on files at least 16 GiB MUST switch to Incremental mode with a bounded time budget.
- **FR-006**: Automatic maintenance MUST skip while a transaction or pending rewrite is active and remain single-flight.
- **FR-007**: Storage statistics MUST expose last maintenance run, reclaimed bytes and next-run information when known.
- **FR-008**: `AutoMaintenanceService` MUST perform checkpoint/flush, gated VACUUM and statistics refresh, log through `ILogger`, never write to `Console`, honour minimum interval, support cancellation on dispose and never crash the host on failure.
- **FR-009**: `AdaptiveIndexManager` MUST accept index health and produce an explicit opt-in maintenance plan; rebuild/drop/create remain off by default.
- **FR-010**: Full VACUUM crash recovery MUST restore the backup when the original is missing and delete the partial temp file.
- **FR-011**: Documentation, `docs/CHANGELOG.md`, feature matrix and production guide MUST describe opt-in options, guards, limits and observability.

### Key Entities

- **AutoVacuumDecision**: safe/unsafe decision with reason, effective mode, required headroom and thresholds.
- **StorageStatistics**: post-run observability including `LastVacuum`, `LastMaintenance`, `LastMaintenanceReclaimedBytes` and `NextMaintenance`.
- **IndexHealthSnapshot**: index name, live/deleted entries, fragmentation percent and last used time.
- **IndexMaintenancePlan**: rebuild candidates, unused indexes and optional drop candidates.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: Tests prove above-threshold maintenance runs, below-threshold/default-off does not, and busy/transaction paths skip.
- **SC-002**: Crash-injection recovery leaves the database reopenable and data-identical.
- **SC-003**: Service tests prove real work, single-flight, cancellation and no console output.
- **SC-004**: Index maintenance tests prove off-by-default, threshold planning, drop opt-in and full-scan equivalence before/after reopen.
- **SC-005**: Build and durability canaries remain green; coverage remains above 18%.

## Assumptions

- Only `StorageMode.SingleFile` implements automatic VACUUM; directory storage remains a no-op for VACUUM.
- "Wasted bytes" is free-space-map free space; fragmentation is `0..100` percent as exposed by `StorageStatistics`.
- Maintenance is a background safety net, not a replacement for fixing root-cause growth such as #1266.

## Acceptance and state checklist *(mandatory for a feature with a reference or with state outside the rows)*

Invariants (what must never happen)
- [x] I1: Automatic maintenance never corrupts or loses data, never runs inside a commit or active transaction, and never runs with default options.
- [x] I2: A full VACUUM crash between backup and temp promotion leaves the original database reopenable and consistent.
- [x] I3: A slow/failed maintenance run does not crash the host or run concurrently with itself.
- [x] I4: Index maintenance with options off never rebuilds or drops an index; an explicitly rebuilt index returns results identical to a full scan before/after reopen.

Reference rows (engine and version: SQLite 3.x)
| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| 1 | `CREATE TABLE`, churn to fragment > threshold, `AutoVacuum=true`, flush | fragmentation drops after maintenance | `ForceFlush_AutoVacuumOptions_ControlVacuumExecution` |
| 2 | Same below threshold or default off, flush | no maintenance run | `ForceFlush_AutoVacuumOptions_ControlVacuumExecution` |
| 3 | Crash between `.backup` move and temp promotion, reopen | original restored, rows intact | `VacuumFull_CrashBetweenBackupAndTempPromotion_RestoresOriginalAndReopens` |
| 4 | DELETE/churn + `SELECT * WHERE ix = ...` with optional rebuild | index query equals full scan before/after and after reopen | `AutoIndexMaintenance_RebuildPreservesFullScanEquivalenceAndReopen` |

State checklist, for anything that keeps state outside the rows (an index, a cache, a counter) — each line on both layouts:
- [x] after COMMIT, after ROLLBACK, after ROLLBACK TO a savepoint — maintenance counters reset only after a completed durable flush; skipped inside transactions.
- [x] a second transaction after a ROLLBACK — pending state remains safe and restartable.
- [x] read inside the transaction that wrote it — maintenance never runs inside the transaction.
- [x] after CREATE, ALTER or DROP TABLE in the same transaction — maintenance deferred until commit completes.
- [x] after close and reopen — last vacuum survives in header; free-space state reloads; temp/backup recovery runs.
- [x] closed, or killed, inside a transaction — existing undo-log/WAL recovery remains authoritative; maintenance never starts.
