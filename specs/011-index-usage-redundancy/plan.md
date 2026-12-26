# Implementation Plan: Index usage statistics and redundancy report (issue #933)

**Feature**: `specs/011-index-usage-redundancy/spec.md` | **Created**: 2026-12-26

## Technical context

- **Language/stack**: C# 15 / `net11.0` (`LangVersion=preview`-family), xunit.v3 tests run through the Microsoft.Testing.Platform
  executable (`tests/SharpCoreDB.Tests/bin/Release/net11.0/SharpCoreDB.Tests.exe -filterVSTest ...`).
- **Area**: `src/SharpCoreDB/DataStructures` (Table index paths, counters), `src/SharpCoreDB/Services`
  (`SqlParser.InformationSchema`, `SqlParser.SchemaTables`, `SqlPragma`), `docs/CHANGELOG.md`.
- **Constraints**: no persisted format change; no allocation on the hot path; counters are per handle; all catalogue
  surfaces keep their existing shapes apart from the `is_primary` correction.

## Design

### 1. Counters — `DataStructures/IndexUsageCounter.cs` + `Table.IndexUsage.cs`

- `IndexUsageCounter` (internal sealed class): four `long` fields (`seeks`, `scans`, `rowsReturned`, `lastUsedUtcTicks`)
  mutated with `Interlocked.Increment`/`Add` and a `Volatile.Write` of `DateTime.UtcNow.Ticks`. One object per
  catalogue index name, created on first use.
- `Table.IndexUsage` partial: `ConcurrentDictionary<string, IndexUsageCounter> indexUsage` keyed by index name
  (case-insensitive) and a cached `Dictionary<string, string[]>? indexNamesByLeadingColumn` (leading key column →
  catalogue index names), rebuilt lazily and invalidated by `RegisterIndexDefinition`/`RemoveIndexDefinition`.
- `RecordIndexUsage(string? column, bool isScan, long rowsReturned)` is the single entry point: no-ops when the table has
  no catalogue index on the column (no allocation), otherwise credits every catalogue index whose leading key column is
  the column, and the primary key's index rows when the column is the key column (spec D5).
- `GetIndexUsage()` returns a snapshot per catalogue index name for the views.

### 2. Recording sites

| Path | Call |
|---|---|
| `Table.CRUD.SelectInternal` hash lookup (`hashIndex.LookupPositions`) | `RecordIndexSeek(column, positions.Count)` |
| `Table.CRUD.SelectInternal` primary-key lookup (`Index.Search`) | `RecordIndexSeek(keyColumn, 1)` |
| `Table.CRUD.TrySelectIndexedPointLookup` (B8 fast path, PK + hash branches) | `RecordIndexSeek(column, n)` |
| `Table.CRUD.FindByIndex` | `RecordIndexSeek(column, positions.Count)` |
| `Table.BTreeIndexing.TryBTreeRangeScan` (`FindRange`) | `RecordIndexScan(column, counted)` |

### 3. Surfaces — `Services/SqlParser.InformationSchema.cs`, `SqlParser.SchemaTables.cs`, `SqlPragma.cs`

- `InformationSchemaIndexUsageColumns` = `table_catalog, table_schema, table_name, index_name, index_type, is_primary,
  seeks, scans, rows_returned, last_used`; `BuildInformationSchemaIndexUsageRows(catalog)` walks
  `IndexCatalog.DescribeWithKey(table)` deduplicated by index name and reads `ITable.IndexUsageSnapshot(indexName)`.
- `InformationSchemaIndexRedundancyColumns` = `table_catalog, table_schema, table_name, index_name, index_columns,
  redundant_with, reason`; rows come from the new `DataStructures/IndexRedundancy.cs` analyser (pure function over
  `IndexCatalog.DescribeWithKey`).
- Both views are registered in `InformationSchemaViewColumns` and `BuildInformationSchemaRows`.
- `PRAGMA index_usage('t')` / `pragma_index_usage('t')`: new entry in `PragmaColumns`, the pragma regex, `PragmaRows`
  and `PragmaObjectNames` (object = table name).
- `is_primary` (FR-6): `BuildInformationSchemaIndexesRows` switches from `IndexCatalog.Describe` + column-name compare to
  `IndexCatalog.DescribeWithKey` and reports the returned `IsPrimaryKey` flag.

### 4. Catalogue surface for the counters

`ITable` gains one member the views read: `IndexUsageSnapshot? GetIndexUsage(string indexName)` returning
`(long Seeks, long Scans, long RowsReturned, DateTime? LastUsedUtc)`; `Table` implements it, `SingleFileTable` and
`MvccTable` return the zero snapshot (their catalogue rows still appear). Default interface implementation not used:
the three implementors are in-repository.

## Constitution check

| Principle | How it is satisfied |
|---|---|
| I. Security & durability | No write path touched, no format change, counters in memory only. |
| II. SQLite compatibility floor | An additive `information_schema` view; `PRAGMA index_usage` is new pragma surface, none removed; `index_list`/`index_info` unchanged. |
| III. Measured performance | No hot-path allocation; the existing allocation canaries stay in the default run. |
| IV. Verified quality | New tests fail before / pass after (red proof recorded), wider suite re-run. |
| V. Optional, modular | No package/version change, no default behaviour change. |

## Complexity tracking

None: the analyser is a pure function; the counters add one class and one partial.

## Phase 0 — research (resolved)

- `IndexCatalog.DescribeWithKey` already computes the key's own rows (`IsPrimaryKey`), so FR-6 is a switch to it, not a
  new computation.
- The engine's live registry is per column (`Table.registeredIndexes`, `_btreeManager`), which is why attribution is per
  leading key column (spec D5).
- Single-file tables own their declared definitions in the catalogue only (`SingleFileCatalog.SetTableIndexes`); their
  reads never touch a declared index, so zero counters are the honest answer.

## Phase 1 — artifacts

- `data-model.md`: the two view shapes, the counter record.
- `contracts/index-usage.sql.md`: the SQL contract (views + pragma) with example queries.
- `quickstart.md`: validation commands.
