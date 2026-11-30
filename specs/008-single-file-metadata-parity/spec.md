# Feature Specification: Single-file metadata parity

**Feature Branch**: `[008-single-file-metadata-parity]`

**Created**: 2026-11-30

**Status**: **DELIVERED (2026-11-30).** `SingleFileDatabase` now declares `IMetadataProvider`; the parity test
pins the probe and the metadata.

## Delivery record (2026-11-30)

`SingleFileDatabase` (`DatabaseExtensions.cs`) already had `GetTables()` / `GetColumns(string)` — `IDatabase`
declares them — but the class did not list `IMetadataProvider`, so `db is IMetadataProvider` was **true for a
directory database and false for a `.scdb` file**. One interface was added to the class declaration (implicit
implementation, the same shape `Database` uses in `Database.Metadata.cs`); the two methods already answered
from the single-file catalog.

Pinned by `SingleFileMetadataParityTests.MetadataProvider_ProbeAndMetadata_AgreeAcrossStorageModes`: both modes
must answer the probe, both must list the table, and the column metadata (table, name, data type, ordinal,
nullability, collation) must be equal column for column. Proven red by removing the interface again — the test
then fails on `single-file database must be an IMetadataProvider` — and green with it. Verification: build
0 errors, wider suite **2988 / 0 / 6**, canaries **60 / 0**, `--gate` **PASSED**. No storage-format, encryption
or durability change.

## Why


Some consumers probe metadata with `db is IMetadataProvider`. Directory-mode `Database` implements it;
`SingleFileDatabase` does not, so the same probe answers differently for the two storage modes — the
roadmap's explicit acceptance is that probing works consistently for both.

## User Story - `SingleFileDatabase` implements `IMetadataProvider` explicitly (P1)

Expose the metadata surface (table names/schemas/column types as the interface defines them) from the
single-file database, explicitly implementing `IMetadataProvider`.

**Independent test**: the same probe (`db is IMetadataProvider`) and the same metadata assertions run against
a directory database and a single-file database and agree.

## Requirements

- **FR-001**: `SingleFileDatabase` MUST implement `IMetadataProvider` explicitly, answering from its own catalog.
- **FR-002**: The directory-mode behaviour MUST be unchanged.
- **FR-003**: No storage format, encryption or durability change.

## Success Criteria

- **SC-001**: A parity test asserts the interface probe and the same metadata for both modes.
- **SC-002**: Core suite + provider suites green.

## Assumptions

- The metadata contract is already defined; this is a parity/exposure item, not a new capability.
