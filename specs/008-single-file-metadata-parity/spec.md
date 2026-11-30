# Feature Specification: Single-file metadata parity

**Feature Branch**: `[008-single-file-metadata-parity]`

**Created**: 2026-11-30

**Status**: Plan approved (roadmap item, `docs/PROJECT_STATUS.md` › Roadmap / TODO).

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
