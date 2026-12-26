# Implementation Plan: Covering index payload and index-only point reads (issue #932)

**Feature**: `specs/012-covering-index-payload/spec.md` | **Created**: 2026-12-26

## Technical context

- **Language/stack**: C# 15 / `net11.0`; xunit.v3 tests through the Microsoft.Testing.Platform executable.
- **Area**: `src/SharpCoreDB/DataStructures/HashIndex.cs` (+ new `CoveringPayload`), `Table.IndexDefinitions.cs`
  (register the payload with the definition), `Table.CRUD.cs` (`TrySelectCoveredPointLookup`),
  `Services/SqlParser.Core.cs` (the simple-SELECT fast path).
- **Constraints**: no catalogue/persisted change; payload derived and rebuilt; never answer from a stale entry;
  no cost for definitions without `INCLUDE`.

## Design

### 1. `DataStructures/CoveringPayload.cs` (new, internal)

- `CoveringPayload`: one per declared index definition that has `IncludedColumns`.
  - `string IndexName`, `string[] Columns` (the payload columns: `INCLUDE` columns + primary key column(s), deduped,
    in that order), `string KeyColumn` (the definition's leading key column).
  - `Dictionary<object, List<Entry>> _entries` where `Entry` is a readonly struct `(long Position, object?[] Values)`.
  - `Add(Dictionary<string, object> row, long position)`: extracts the values and appends `(position, values)` for the
    row's key value (normalized the same way `HashIndex` normalizes its keys — the payload is stored in the hash index
    and shares its key comparer).
  - `Remove(object key)` / `Remove(object key, long position)`: drop the entries.
  - `TryGet(object key, long position, out object?[] values)` / `TryGetAll(object key, IReadOnlyList<long> positions)`.
  - `Clear()`.
- Memory shape: one `object?[]` per indexed row (only for covering indexes).

### 2. `HashIndex` integration

- `HashIndex` gains `private CoveringPayload[] _payloads = [];` and `internal void RegisterPayload(CoveringPayload)`
  (called before the index is first built — from `Table.ApplyIndexDefinition` when the definition has
  `IncludedColumns`).
- `Add(Dictionary<string, object> row, long position)`: after the position is added, `foreach (var p in _payloads)
  p.Add(row, position);`. `Remove(row)`, `Remove(row, position)`, `Remove(key, position)`, `Clear()`, `Dispose()`
  mirror the drop. `_payloads` is empty for every table without an `INCLUDE` index → no cost.
- `internal bool TryGetCoveredRows(object key, IReadOnlyList<long> positions, IReadOnlyList<string> requiredColumns,
  out List<Dictionary<string, object>> rows)`: picks the payload whose column set covers `requiredColumns`; requires a
  payload entry for **every** position (D5); builds the row dictionaries from the payload values.

### 3. `Table` — covered point read

- `internal bool TrySelectCoveredPointLookup(string column, object value, string requiredColumn, out List<Dictionary<string, object>> results)`:
  - only when the column has a registered hash index with a payload and binary collation (mirrors
    `TrySelectIndexedPointLookup`), the column is the payload's key column, and `requiredColumn` is covered;
  - looks the key up with `LookupPositions` (copy, safe under the read lock path), filters
    `IsPendingTombstone(pos)`, and for the surviving positions verifies the entry is current
    (`IsCurrentRecordVersion(row, pos)`-equivalent over the payload's primary key values) — rejected positions make
    the call return `false` (fallback to the row path, which owns the exact semantics);
  - on success increments `CoveredIndexReads` and returns the rows (with the key column plus the payload columns);
  - when a position has no payload entry → returns `false` (fallback).
- `IndexRowReads` is incremented in the index access paths right before `engine.Read(Name, pos)`s
  (`SelectInternal` hash + PK, `TrySelectIndexedPointLookup`, `FindByIndex`, `TryBTreeRangeScan`) so the acceptance
  (D4) is measured.

### 4. `Services/SqlParser.Core.cs` — wire the fast path

- In `TryExecuteSimpleSelect`, before `concrete.TrySelectIndexedPointLookup(...)`: when the plan selects one bare
  column (`simple.SelectColumn`) and the WHERE value resolved, try
  `concrete.TrySelectCoveredPointLookup(simple.WhereColumn, whereValue, simple.SelectColumn, out var coveredRows)`.
  On success apply the same `LIMIT`/`OFFSET`, dedup and `_rowid` stripping the existing branch does, then return
  `true`. `SELECT *` is not routed here (D3).

## Constitution check

| Principle | How it is satisfied |
|---|---|
| I. Security & durability | No format change, no write-path contract change; payload is derived and rebuilt with the index. |
| II. SQLite compatibility floor | Pure optimisation behind the existing SELECT semantics; fallback keeps byte-identical results. |
| III. Measured performance | The acceptance is a measured counter pair (D4); no claim without the counter. |
| IV. Verified quality | Covered tests fail before / pass after; wider suite re-run; allocation canaries untouched. |
| V. Optional, modular | Cost only where a user declared an `INCLUDE` index. |

## Complexity tracking

- One new type (`CoveringPayload`) and one client-side hook in `HashIndex`; no change to `BTreeIndex` in Phase 1 (D7).

## Phase 0 — research (resolved)

- `HashIndex.Add(Dictionary<string,object> row, long position)` is the single write entry point used by every table
  write path (`Table.CRUD`, `Table.BatchUpdate*`, `DeferredIndexUpdater`, `Table.Compaction`, `EnsureIndexLoaded`), so
  the payload rides on it.
- `IsPendingTombstone` and the primary-key pointer check are in-memory, so D5 needs no storage read.
- `ProjectSimpleBareColumn` projects one bare column from the returned rows, so a covered row holding only the covered
  columns is a valid answer for that plan shape.

## Phase 1 — artifacts

- `data-model.md`, `contracts/covered-read.md`, `quickstart.md` in this folder.
