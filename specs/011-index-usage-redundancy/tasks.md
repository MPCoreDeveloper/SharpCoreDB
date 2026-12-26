# Tasks: Index usage statistics and redundancy report (issue #933)

**Feature**: `specs/011-index-usage-redundancy` | **Created**: 2026-12-26

## Phase 1 — Setup

- [x] T001 Read the index paths that will record (`Table.CRUD.SelectInternal`, `TrySelectIndexedPointLookup`,
  `FindByIndex`, `Table.BTreeIndexing.TryBTreeRangeScan`) and the catalogue builder
  (`Services/SqlParser.InformationSchema.cs`, `DataStructures/IndexCatalog.cs`).

## Phase 2 — Foundational (blocks every story)

- [x] T002 [P] Add `src/SharpCoreDB/DataStructures/IndexUsageCounter.cs`: the allocation-free counter record
  (`seeks`, `scans`, `rows_returned`, `last_used`) with `Interlocked` increments and a `Snapshot()`.
- [x] T003 Add `src/SharpCoreDB/DataStructures/Table.IndexUsage.cs`: the per-index counter registry on `Table`, the
  leading-column → catalogue index-name map (invalidated by `RegisterIndexDefinition`/`RemoveIndexDefinition`),
  `RecordIndexSeek`/`RecordIndexScan`/`RecordPrimaryKeySeek` and the `GetIndexUsage(indexName)` snapshot.
- [x] T004 Add the catalogue member to `ITable` (`GetIndexUsage(string indexName)`, default interface member returning
  `IndexUsageSnapshot.None`); `Table` overrides it, so `SingleFileTable` and `MvccTable` answer the zero snapshot.
- [x] T005 Add `src/SharpCoreDB/DataStructures/IndexRedundancy.cs`: the pure analyser over
  `IndexCatalog.DescribeWithKey` implementing FR-5 (`PRIMARY KEY`, `DUPLICATE`, `LEADING PREFIX`, `SUBSET`).

## Phase 3 — US1: usage counters in the query paths (P1)

- [x] T006 [US1] Record seeks in `Table.CRUD.SelectInternal` (hash lookup + primary-key lookup), `FindByIndex` and the
  simple-SELECT fast path `TrySelectIndexedPointLookup`.
- [x] T007 [US1] Record scans in `Table.BTreeIndexing.TryBTreeRangeScan`.
- [x] T008 [US1] Add the `information_schema.index_usage` view (`InformationSchemaIndexUsageColumns`,
  `BuildInformationSchemaIndexUsageRows`, registration in `InformationSchemaViewColumns` and
  `BuildInformationSchemaRows`) in `Services/SqlParser.InformationSchema.cs`.

## Phase 4 — US2: redundancy advice and the `is_primary` fix (P1)

- [x] T009 [US2] Add the `information_schema.index_redundancy` view in `Services/SqlParser.InformationSchema.cs`,
  built from `IndexRedundancy.Analyze`.
- [x] T010 [US2] Switch `BuildInformationSchemaIndexesRows` to `IndexCatalog.DescribeWithKey` so `is_primary` marks the
  key's own rows only (FR-6).
- [x] T011 [US2] Add `PRAGMA index_usage('table')` / `pragma_index_usage` to `Services/SqlParser.SchemaTables.cs` and
  `Services/SqlPragma.cs` (FR-4).

## Phase 5 — US3: layout parity and reopen (P2)

- [x] T012 [US3] Tests: `tests/SharpCoreDB.Tests/Schema/IndexUsageAndRedundancyTests.cs` (12 cases) covering spec §5
  items 1–5 over `directory`, `page-based` and `single-file`.
- [x] T013 [US3] Red proof (2026-12-26): with the counters disabled and `is_primary` reverted to the column-name
  comparison (`is_primary = column == Columns[PrimaryKeyIndex]`), **5 of the 12** cases in the class fail
  (`PointLookup_MovesTheSeeks…`, `BTreeRangeScan_MovesTheScans…`, `PragmaIndexUsage…`,
  `IndexOnTheKeyColumn…IsNotReportedPrimary`, `CompositeKey_ReportsIsPrimaryOnTheKeysOwnRowsOnly`); restored, 12/12 green.

## Phase 6 — Polish

- [x] T014 Document the two views, the pragma, the reset-on-open decision and the attribution rule in
  `docs/CHANGELOG.md` under `[Unreleased]` and in `docs/manual/query.md` (index section).
- [x] T015 Wider suite (default CI filter, Windows, net11.0): **Total 10101, Failed 0, Skipped 1** (844 s); the
  index/metadata regression classes (`InformationSchema*`, `IndexPersistenceTests`, `CreateIndexIncludeClauseTests`,
  `SqliteSchemaIntrospection*`, `IndexTests`, `CompositeUniqueIndexTests`): 420/420 before the final refactor.
