# Tasks: Covering index payload and index-only point reads (issue #932)

**Feature**: `specs/012-covering-index-payload` | **Created**: 2026-12-26

## Phase 1 — Setup

- [x] T001 Read `HashIndex` (`Add`, `Remove`, `Clear`), `Table.IndexDefinitions.ApplyIndexDefinition`,
  `Table.CRUD.TrySelectIndexedPointLookup` and `SqlParser.Core.TryExecuteSimpleSelect`.

## Phase 2 — Foundational

- [x] T002 [P] Add `src/SharpCoreDB/DataStructures/CoveringPayload.cs`: payload columns, `(position, values)` entries,
  `Add`/`Remove`/`Clear`/`Covers`/`Carries`/`TryBuildRows`.
- [x] T003 Add the payload hook to `src/SharpCoreDB/DataStructures/HashIndex.cs` (`_payloads`, `RegisterPayload`,
  Add/Remove/Clear/Rebuild wiring, `DropCoveringPayload`, `TryGetCoveredRows`).
- [x] T004 Register the payload from `Table.IndexDefinitions.ApplyIndexDefinition` for hash definitions with
  `IncludedColumns` (payload columns = included + primary key columns, deduped) through
  `Table.CoveringIndex.AttachCoveringPayload`.

## Phase 3 — US1: covered point read (P1)

- [x] T005 Add `Table.TrySelectCoveredPointLookup` (liveness via `IsPendingTombstone`, the primary-key pointer and the
  stale-PK-index guard, fallback when a position has no payload) plus the `CoveredIndexReads` / `IndexRowReads`
  diagnostics.
- [x] T006 Route the simple-SELECT fast path in `Services/SqlParser.Core.cs` through the covered read for a single bare
  column projection (no `ORDER BY`), keeping LIMIT/OFFSET.

## Phase 4 — US2: payload maintenance and tests (P1)

- [x] T007 [US2] Tests: `tests/SharpCoreDB.Tests/Schema/CoveringIndexPayloadTests.cs` (covered vs row read, counters,
  key-column coverage, fallback, update/delete, batch insert + reopen, no-INCLUDE definition).
- [x] T008 [US2] Payload maintenance on the write paths: `UpdateTouchesCoveringPayload` makes an UPDATE naming an
  included column an index-touching update (in-place refresh), and `DropDeletedCoveringPayloads` drops a deleted row's
  payload even when the delete's index maintenance is deferred.
- [x] T009 [US2] Red proof (2026-12-26): with the covered path disabled (`TrySelectCoveredPointLookup` returning
  `false`), **2 of the 6** cases fail (`CoveredPointLookup_AnswersFromTheIndex_WithoutReadingARow`,
  `CoveredPointLookup_FollowsABatchInsertAndAReopen`); restored, 6/6 green.

## Phase 5 — Polish

- [x] T010 `docs/CHANGELOG.md` under `[Unreleased]`; `docs/manual/query.md` covering-index note.
- [x] T011 Wider suite (default CI filter, Windows, net11.0): **Total 10101, Failed 0, Skipped 1** (844 s).
- [x] T012 Phase 2 benchmark **before** the change ("measure first"): `docs/benchmarks/2026-12-26-covering-range/README.md`
  — control run: covered-shape `SELECT c1 … BETWEEN` 965.5 µs vs row-shape `SELECT payload … BETWEEN` 945.0 µs
  (0.98×, same code path: no payload yet).

## Phase 6 — Phase 2: B-tree payload + covered range scan

- [x] T013 One payload shape for both engine indexes: `CoveringPayload` is keyed by the row's storage position (what
  both `HashIndex.LookupPositions` and `BTreeIndex.FindRange` return) and carries the key column plus the primary key
  column(s) in addition to the `INCLUDE` columns; `CoveringPayloadSet` + `ICoveringIndex` are the shared surface
  (`HashIndex` and `BTreeIndex<TKey>` implement them).
- [x] T014 `BTreeIndex<TKey>` carries payloads: `RegisterCoveringPayload`, `AddCoveringPayload`, `DropCoveringPayload`
  (also on `Remove`), `Clear`/`ClearCoveringPayloads`, `TryGetCoveringRows`.
- [x] T015 Capture on the B-tree insert paths (`Table.BTreeIndexing.IndexColumnValueInBTree`, both the dictionary and
  the column-ordered batch row overloads — the dictionary is built only when a B-tree of the table carries a payload),
  attach before the build (`CreateBTreeIndex`, `ApplyIndexDefinition` B-tree branch), refresh on in-place updates
  (`MoveHashIndexesInPlace`), drop on delete (`DropDeletedCoveringPayloads`).
- [x] T016 `Table.TrySelectCoveredRangeScan(where, requiredColumns, out rows)`: range predicate on the indexed column
  (`BETWEEN`, `>=`, `>`, `<=`, `<`), projection covered by the payload, `IsPendingTombstone` + `IsCurrentRecordVersion`
  guards, `EvaluateWhere` on the covered row, `RecordIndexScan` + `RecordCoveredIndexRead`.
- [x] T017 `SqlParser.DML.ExecuteSelectQuery`: a bare column select list over a range predicate is routed through the
  covered range scan; `ORDER BY`, `DISTINCT`, hidden columns, `SELECT *`, aliases and expressions stay on the row path
  (`TryParseBareSelectColumns`).
- [x] T018 Tests: `tests/SharpCoreDB.Tests/Schema/CoveringIndexRangeTests.cs` (11 cases: covered vs row read for every
  range shape, counters, non-covered fallback, ORDER BY/DISTINCT fallback, update/delete, reopen, no-`INCLUDE`
  definition).
- [x] T019 Red proof (2026-12-26): with the covered range path disabled, **2 of the 11** cases fail
  (`CoveredRangeScan_AnswersFromTheIndex_WithoutReadingARow`, `CoveredRangeScan_WorksAfterAReopen`); restored, 11/11 green.
- [x] T020 Phase 2 benchmark **after** the change (three runs, median of 15 reps): covered-shape 621.4 / 620.0 /
  515.8 µs vs row-shape 1202.7 / 1040.5 / 1048.8 µs → **1.68×–2.03×**; recorded in
  `docs/benchmarks/2026-12-26-covering-range/README.md`.
- [x] T021 `docs/CHANGELOG.md` and `docs/manual/query.md` updated for the covered range scan.
- [x] T022 Wider suite after phase 2 (default CI filter, Windows, net11.0): **Total 10112, Failed 0, Skipped 1**
  (877 s) — the 10101 of phase 1 plus the 11 new range cases.
