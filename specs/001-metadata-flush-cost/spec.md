# Feature Specification: Metadata flush cost + at-rest encryption default documentation

**Feature Branch**: `[001-metadata-flush-cost]`

**Created**: 2026-11-29

**Status**: Implemented (spec-kit plan produced and applied in the same session)

**Input**: Issues #532, #531 and #171 from MPCoreDeveloper/SharpCoreDB. Issue #532 is the primary
engineering work (an engine performance defect with a red→green regression test); #531 is a
documentation/expectation fix plus a security-posture pin; #171 is dispositioned as out of scope for
this repository.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Data-only flush must not rewrite schema metadata (Priority: P1)

A caller that uses `IDatabase.Flush()` as a per-row durability barrier (a durable queue write, a log
append, a move or a delete) must not pay a full schema serialization + `meta.dat` rewrite on every
row. Today `Flush()` calls `SaveMetadata()` unconditionally, so a data-only flush re-serializes every
table's `TableMetadataDto` and rewrites `meta.dat` — ~1.45 ms of metadata work per operation on NTFS
and ~24.8 ms on ReFS (issue #532, measured by the reporter against the ServiceMq provider).

**Why this priority**: it is the only engine-behaviour change in this spec and it directly costs
throughput on a real, shipped consumer path.

**Independent Test**: In directory mode, capture `Database.MetadataSaveCount` after `CREATE TABLE`,
then `INSERT` + `db.Flush()`; the counter must not advance. Repeat 20× and it still must not advance.
A reopen round-trip must still find the table and its rows.

**Acceptance Scenarios**:

1. **Given** a table whose schema is already persisted, **When** the caller inserts data and calls `db.Flush()`, **Then** `SaveMetadata()` is not invoked and `meta.dat` is not rewritten.
2. **Given** a caller that flushes per row across 20 inserts, **When** each insert is followed by `db.Flush()`, **Then** the schema is serialized exactly as often as it changed (not once per row).
3. **Given** a schema change, **When** a `CREATE`/`DROP`/`ALTER` statement runs, **Then** the metadata is persisted eagerly and the table survives a reopen.
4. **Given** rows written through data-only flushes, **When** the database is reopened, **Then** every row is present (durability unchanged).

---

### User Story 2 - Document the 2.2.0 at-rest-record-encryption default flip (Priority: P2)

Consumers upgrading from 2.0.0.3 (where `EnableAtRestRecordEncryption` defaulted to `false`) to 2.2.0
(where it defaults to `true`) see a ~40% point-read regression with no obvious cause. The default is
the posture the constitution requires (Principle I), so the fix is documentation and expectation
management, not flipping it back.

**Why this priority**: it does not change behaviour but prevents a documented, secure default from
being misread as a regression — and pins it so an accidental flip-back is a failing build.

**Independent Test**: `new DatabaseConfig()` and `DatabaseConfig.Default` must have
`EnableAtRestRecordEncryption == true` and `NoEncryptMode == false`; the raw-speed opt-out is still
available. The `docs/CHANGELOG.md` 2.2.0 section and the property XML doc must state the flip and
its point-read cost.

**Acceptance Scenarios**:

1. **Given** a fresh `DatabaseConfig`, **When** its defaults are read, **Then** per-record at-rest encryption is on and `NoEncryptMode` is off.
2. **Given** the 2.2.0 changelog and the property docs, **When** a consumer reads them, **Then** both record the default flip, the ~40% point-read cost, and the `EnableBatchEncryption` interaction.

---

### User Story 3 - Dispose of the samples/CLI-GUI-tool request (Priority: P3)

Issue #171 asks for more examples, C# code samples and a CLI/GUI database tool. The graphical UI
lives in the standalone `MPCoreDeveloper/SCDMS` repository (constitution Principle V: it MUST NOT be
re-added here). This spec dispositions #171 rather than implementing it.

**Why this priority**: it is a roadmap/enhancement request, not a defect, and its tool half is out of
scope for this repository.

**Acceptance Scenarios**:

1. **Given** issue #171, **When** this feature is reviewed, **Then** it is explicitly marked out of scope for SharpCoreDB and pointed at `MPCoreDeveloper/SCDMS`.

---

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: `Database.Flush()` MUST continue to flush all pending data (WAL batch buffer, tables, storage provider, storage engine) — data-durability semantics MUST NOT change.
- **FR-002**: `Database.Flush()` MUST NOT serialize table metadata / rewrite `meta.dat` when only data changed since the last save.
- **FR-003**: `Database.Flush()` MUST persist metadata when a schema change is pending (defensive gate; the DDL path already persists eagerly).
- **FR-004**: Schema changes (`CREATE`/`DROP`/`ALTER`/`CREATE INDEX`) MUST be persisted on the DDL path (`ForceSave`) and by the batch dispatcher, so a reopen finds the schema.
- **FR-005**: `DatabaseConfig.EnableAtRestRecordEncryption` MUST default to `true` and `DatabaseConfig.NoEncryptMode` to `false`; flipping either requires an explicit owner decision (constitution Principle I).
- **FR-006**: The `docs/CHANGELOG.md` 2.2.0 section and the `EnableAtRestRecordEncryption` XML doc MUST record the default flip, the ~40% point-read cost and the `EnableBatchEncryption` interaction.
- **FR-007**: Issue #171 MUST be dispositioned as out of scope for this repository (graphical UI belongs to `MPCoreDeveloper/SCDMS`).

### Key Entities

- **Schema-dirty signal** (`_schemaDirty`): true when the table/column/constraint set changed since the last `SaveMetadata()`. Distinct from the existing data-dirty flag (`_metadataDirty`), which is set by INSERT/UPDATE/DELETE for SELECT visibility.
- **Metadata save counter** (`MetadataSaveCount`): internal diagnostic that counts `SaveMetadata()` invocations; the deterministic observation point for the #532 regression test.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: A data-only `db.Flush()` performs **zero** additional `SaveMetadata()` calls (red→green test, `DatabaseFlushMetadataTests`).
- **SC-002**: After 20 insert+flush cycles the metadata save count equals the count immediately after `CREATE TABLE` (no per-row re-serialization).
- **SC-003**: A table created and flushed is found after a reopen, and rows written through data-only flushes are all present after a reopen.
- **SC-004**: `new DatabaseConfig().EnableAtRestRecordEncryption` is `true` and `NoEncryptMode` is `false`, pinned by `DatabaseConfigDefaultsTests`.
- **SC-005**: The regression canaries (`ReopenRoundTripMatrixTests`, `SingleFileDirectoryParityTests`, `WritePathProfilerTests`, `FixedWidth*`, `FormatCompatPolicyTests`) stay green.

## Assumptions

- The reporter's ServiceMq harness measured against the prior build; this session reproduces the mechanism with an in-repository red→green test rather than the external harness. Re-running the reporter's harness against a fixed build is a follow-up for issue #532's close (per `.clinerules/30-issue-closure.md`).
- Directory mode is the storage path whose `SaveMetadata()` writes `meta.dat`; single-file mode writes the `sys:metadata` block and is gated the same way (the fix is storage-agnostic).
- Auto-increment counters persisted in the DTO are re-derived from data on reopen (`InitializeAutoIncrementCountersFromData`), so skipping a data-only metadata save is not a correctness risk; `Flush_DataOnlyChange_KeepsDataDurableOnReopen` guards the data path.

