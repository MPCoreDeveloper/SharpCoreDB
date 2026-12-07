# Design — incremental / differential backups (issue #612)

**Status:** design agreed · **Tracked as [#612](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/612)** ·
**Not implemented** (scheduling + retention shipped in #616).

## Goal

Beyond `full`, produce `differential` (delta since the last full) and `incremental` (delta since the previous backup of
any kind) and restore them, without changing the durability contract.

## Current state

- `DatabaseBackupService.CreateAsync` = `IDatabase.Flush()` + copy the whole database path + write `manifest.json`
  (`kind`, `createdUtc`, `sizeBytes`, `path`).
- The engine already tracks change on a page basis: `Core/File/TransactionBuffer.cs` has `DirtyPage.SequenceNumber`, a
  WAL (`walPath` / `walStream`) and `PageHeader` marks "modified since last checkpoint". This is the LSN basis.

## Decision (owner, 2026-12-07)

- Incremental/differential is **page/LSN based**, which fits **single-file (`*.scdb`) / page-based** databases.
- **Directory** mode has per-table `*.dat` files with no page LSN, so it **always takes `full`** (documented). A
  per-file hash diff is a later option.

### Implementation note (2026-12-07)

`BinaryDelta` (`Server.Core/Tenancy/BinaryDelta.cs`) is a fixed-block (64 KiB) byte diff with `Compute`/`Apply` that
reconstructs an exact file from base + changed blocks; it is unit-tested (`BinaryDeltaTests`) and valid for **offline or
already-copied** files.

**Blocker for the live case (2026-12-07):** a differential against a *running* single-file database cannot use it — the
engine holds the live `.scdb` open and a direct read from the server layer fails with `UnauthorizedAccessException`
(found while wiring `CreateDifferentialAsync`; the test registered a `.scdb` database and the read of the live file was
denied). Computing a delta from the live file is therefore not possible at the server layer.

Consequence: a correct live differential requires the **engine** to expose the changed pages — the original
`GetChangeVersion()` / `GetChangedPages(sinceVersion)` sketch below — or a consistent-snapshot / copy API that reads
through the engine while it owns the file. `BinaryDelta` then applies only to snapshots the engine hands out (and to
restore, which reads already-copied backup files). Directory mode stays on `full`. Slice 1b is therefore blocked on that
engine addition, not a server change.

## Engine API (minimal, no format change)

1. `long GetChangeVersion()` on `IDatabase` — a monotonic counter bumped on every commit (reuse / promote the existing
   `SequenceNumber`).
2. `IReadOnlyList<ChangedPage> GetChangedPages(long sinceVersion)` (single-file) — page id + bytes for pages with
   version greater than `sinceVersion`.
3. `Flush()` already exists (WAL → pages checkpoint).

## Manifests

Add to `manifest.json`: `kind: full|differential|incremental`, `baseId` (the backup the delta is based on),
`changeVersion` (LSN at backup time). A delta keeps the page files it needs; restore chains them.

## Backup

- `full` — current flow, plus record `changeVersion`.
- `differential` — `GetChangedPages(base.full.changeVersion)`.
- `incremental` — `GetChangedPages(parent.changeVersion)`.
- Directory mode — always `full`.

## Restore

- `full` — current flow.
- delta — unpack the base recursively, overlay the delta pages, then reopen/validate with the original settings. All
  path I/O stays in `TenantBackupRestoreService` (containment / S2083-S6549 defence).

## Risks

- **Page identity must stay stable** across compacts/rebuilds; otherwise a delta addresses the wrong page. Mitigation:
  put a format/epoch version in the manifest and refuse a delta whose epoch does not match its base. Land
  `GetChangeVersion` + page identity first, then deltas.

## Tests (red first)

- full + differential restores exactly the same rows as a full.
- full → incremental → incremental chain restores identically.
- a delta taken with no writes in between is empty.
- `ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`, the fixed-width canaries and the write-path gate stay green.

## Sonar

`GetChangedPages` writes pages into the database's own file (no new user-controlled path I/O) — no new S2083/S6549
expected.

## Slices

- **Slice 1** — `GetChangeVersion` + page-identity/epoch + `differential`.
- **Slice 2** — `incremental` chain.
- **Slice 3** (optional) — directory-mode file-hash differential.
