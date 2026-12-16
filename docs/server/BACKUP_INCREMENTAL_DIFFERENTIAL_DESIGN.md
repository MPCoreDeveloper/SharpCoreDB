# Design — incremental / differential backups (issue #612)

**Status:** **implemented 2026-12-09** — differential, incremental and the restore chain are live; the route that
shipped is the block-delta model recorded at the end of this file, **not** the page/LSN sketch below it.
**Tracked as [#612](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/612)** · scheduling + retention shipped in
#616 (2026-12-07), mode-aware differential in #626, the incremental chain and retention safety on 2026-12-09.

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

## Integrity (audit #10, roadmap v2.4 — implemented 2026-12-16)

`manifest.json` now carries `contentSha256`: the SHA-256 over every payload file under the backup's own directory
(except `manifest.json`), ordered by normalized relative path; each file contributes its relative path, a zero
byte, its length (int64 little-endian) and the SHA-256 of its bytes (`DatabaseBackupService.ComputeContentSha256`).
`CreateAsync` and the delta kinds record it. `RestoreAsync` and `ReconstructAsync` verify the payload — and for a
delta every link of the chain — *before* anything touches the live database; a mismatch throws
`BackupIntegrityException` with the expected/computed digest. A manifest written before audit #10 (no hash) keeps
the previous behaviour and reports `ChecksumVerified=false` (`DatabaseRestoreInfo`). `VerifyAsync` (and the
`GET /api/v1/backup/verify` REST endpoint, the `VerifyBackup` gRPC RPC and the client's `VerifyBackupAsync`) verifies
the checksum and, unless `testRestore` / `skip_test_restore` disables it, restores the backup to a temp path and
opens it read-only (`DatabaseInstance`, `IsReadOnly=true`) with the live database's layout and encryption settings.
The live database is never touched and the temporary path is always removed.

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

## Implemented 2026-12-09 — the block-delta route, and why it replaced the LSN sketch

The engine change sketched above turned out **not** to be necessary. The 2026-12-07 blocker was that a live `.scdb`
could not be read from the server layer; the measured reason was the *share mode* of the open, not the engine's
ownership of the file: the provider holds the database with `FileShare.ReadWrite`, while a plain
`File.ReadAllBytes` asks for `FileShare.Read` and is refused. Reading the live path with
`FileShare.ReadWrite` (`BinaryDelta.ReadAllBytesShared`) works, so a delta can be computed against a consistent
post-`Flush()` copy without any engine API or format change.

What that buys, and what it costs:

- **Both layouts, one model.** A single-file database is diffed as one file (`BinaryDelta`, 64 KiB blocks); a
  directory database per file (`DirectoryBackupDelta`, which reuses `BinaryDelta` and records deletions in
  `files.json`). This supersedes the 2026-12-07 owner decision that "directory mode always takes full" — the "per-file
  hash diff" that decision listed as a later option is what shipped.
- **No page identity, no epoch.** The delta addresses byte blocks, so a compact, rebuild or format change cannot make
  it point at the wrong page; it also means a delta is only as small as the bytes that changed, not as small as the
  pages that changed. For the database sizes this path already copies whole, that is the right trade.
- **Kinds.** `differential` measures against a named **full**; `incremental` against the previous backup of **any**
  kind (default: the newest), so a schedule can take one full and then deltas. Both share one implementation
  (`CreateDeltaAsync`) and differ only in the base they are handed.
- **Restore.** `ReconstructAsync` walks `BaseId` up to the full and applies each delta in order, so the chain is one
  code path for both kinds; a missing link or a loop is reported rather than producing a wrong rebuild. `RestoreAsync`
  reconstructs any delta before replacing the live database.
- **Retention** keeps every backup a retained one descends from. Without that rule, keeping the newest N backups could
  delete the full a kept incremental still needs — and a delta's `Path` is its own directory, so the retention path
  computation had to be layout-aware as well.
- **Still open (optimisation, not a requirement):** the LSN/page route below would avoid reading the whole file per
  delta and would bound a delta by changed pages. It stays the recorded direction for very large single-file
  databases; nothing in the shipped chain depends on it.

Tests: `DatabaseBackupDifferentialTests` (directory end-to-end), `DatabaseBackupIncrementalTests` (directory and
single-file chains, retention invariants, restore-from-incremental, the two rejected shapes),
`GrpcCapabilityContractTests` (kind over the contract) and `BinaryDeltaTests` / `DirectoryBackupDeltaTests`.
