# Data model — covering index payload (issue #932)

## `CoveringPayload` (`DataStructures/CoveringPayload.cs`, internal)

One payload per declared index whose definition lists `IncludedColumns`, carried by the engine index of its leading key
column — the hash index (point lookups) or the B-tree (range scans).

| Member | Type | Meaning |
|---|---|---|
| `IndexName` | string | the declared index name |
| `columns` | string[] | the payload columns, in declaration order: the `INCLUDE` columns, the index's key column and the table's primary key column(s), declared spelling, deduplicated |
| `entries` | `Dictionary<long, object?[]>` | storage position → the captured column values |

Entries are keyed by **storage position** because that is what both engine indexes return (`HashIndex.LookupPositions`
and `BTreeIndex.FindRange`), so one payload shape serves both. The key column is part of the payload because the B-tree
answers with positions only; the primary key is part of it because it is the witness that an entry is current.

Operations: `Add(row, position)` (capture or refresh; missing column → no entry), `Remove(position)`, `Clear()`,
`Covers(requiredColumns)`, `Carries(column)`, `TryBuildRows(positions, requiredColumns, out rows)`.

`TryBuildRows` returns `false` (never a partial answer) when the projection is not covered or any returned position has
no entry — the caller then takes the row-reading path.

## `CoveringPayloadSet` + `ICoveringIndex` (`DataStructures/CoveringPayloadSet.cs`, internal)

`ICoveringIndex` is the shared surface (`HashIndex` and `BTreeIndex<TKey>` implement it): `HasCoveringPayload`,
`RegisterCoveringPayload`, `AddCoveringPayload(row, position)`, `DropCoveringPayload(position)`, `ClearCoveringPayloads`,
`TryGetCoveringRows(positions, requiredColumns, out rows)`. `CoveringPayloadSet` holds the payloads of one index; it is
empty (and every call a no-op) unless a declared `INCLUDE` index lives on the column.

## `Table` integration

| Member | Purpose |
|---|---|
| `AttachCoveringPayload(definition, keyColumn)` | registers the payload at definition time, drops the loaded hash index (it rebuilds with the payload) and hands the payload to the B-tree of that column |
| `TrySelectCoveredPointLookup(column, value, requiredColumn, out rows)` | the covered point read (hash index): pending-tombstone check, payload build, current-version check, `CoveredIndexReads`, otherwise fall back |
| `TrySelectCoveredRangeScan(where, requiredColumns, out rows)` | the covered range scan (B-tree): range predicate on the indexed column, payload build in key order, pending-tombstone/current-version checks, `EvaluateWhere` on the covered row, `RecordIndexScan` + `RecordCoveredIndexRead`, otherwise fall back |
| `UpdateTouchesCoveringPayload(column)` | makes an UPDATE naming an included column an index-touching update |
| `RefreshBTreeCoveringPayloads(row, position)` | refreshes the B-tree payloads of an in-place update (called from `MoveHashIndexesInPlace`) |
| `DropDeletedCoveringPayloads(records)` | drops the hash **and** B-tree payload entries of deleted rows in the delete core |
| `CoveredIndexReads` / `IndexRowReads` | diagnostic counters the acceptance is measured with |
