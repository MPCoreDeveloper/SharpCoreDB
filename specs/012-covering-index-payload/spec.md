# Feature Specification: Covering index — store INCLUDE columns in the index entry and answer index-only reads (issue #932)

**Feature Branch**: `[012-covering-index-payload]`

**Created**: 2026-12-26

**Status**: **Phase 1 + Phase 2 implemented (2026-12-26)** — payload in the hash index (point lookups) and in the
B-tree (range scans), the covered point read and covered range scan with fallback, the `CoveredIndexReads` /
`IndexRowReads` diagnostics, `CoveringIndexPayloadTests` (6 cases) and `CoveringIndexRangeTests` (11 cases), and the
measurement in `docs/benchmarks/2026-12-26-covering-range/README.md` (covered range 1.7–2.0× faster than the row read on
100 rows of a 200-char payload; control 0.98× before the change). Red proofs: covered point path disabled → 2 of 6
fail; covered range path disabled → 2 of 11 fail. Wider suite: Phase 1 10101 tests 0 failed; phase 2 re-run recorded in
`tasks.md`. Not yet released, so issue #932 stays open until the release ships.

**Related**: issue #932 (this feature), issue #931 (the DDL/catalogue half, shipped in 2.3.21), issue #933 (index usage
statistics — its counters make a covered read visible in `information_schema.index_usage`)

## 1. Problem statement

Issue #931 made `CREATE [UNIQUE] [NON]CLUSTERED INDEX … INCLUDE (…)` parse, validate, persist and report. The included
columns are **catalogue metadata only**: every SharpCoreDB index maps *key → row position*
(`BTreeIndex<TKey>` is `BTree<TKey, List<long>>`, the hash indexes store positions the same way), so a query whose
predicate and projection are covered by the index still reads the row from storage for every hit.

This specification is the half that makes the index *cover* the query:

1. store the included column values beside the row position in the index entry;
2. answer a covered query from the index when its predicate and projection only touch key + included columns;
3. keep the payload exact on every write path, and never answer from it when it is not known to be current.

## 2. Decisions (the open questions of the issue)

| # | Question in the issue | Decision |
|---|---|---|
| D1 | Where is the payload stored? | In the **engine index the definition already uses** — the hash index on the definition's leading key column (`HashIndex`). Index data is derived data: definitions are persisted, index + payload are rebuilt from the rows on open, so nothing in the catalogue changes. |
| D2 | Composite key storage first? | **No.** The engine's hash/B-tree registry is per column: a declared `CREATE INDEX` registers one engine index on the leading key column, and a composite `UNIQUE` gets a tuple check beside it. The payload rides on that engine index; a composite-key index is not a prerequisite for covering a query whose predicate is equality on the leading column, which is the classic SQL Server pattern (`CREATE NONCLUSTERED INDEX ix ON t(id) INCLUDE (c1, c2)`). |
| D3 | When is a read "covered"? | Equality predicate on the definition's leading key column (`WHERE k = @p|literal`), and every column the statement asks for is either the key column, an `INCLUDE` column, or the table's primary key column(s). `SELECT *` is not covered unless every visible column is. |
| D4 | How is "no row read" proved? | A per-table diagnostic counter pair (internal, visible to tests through `InternalsVisibleTo`): `CoveredIndexReads` (a covered read served) and `IndexRowReads` (a storage row read performed by an index access path). Accepted only when the covered query shows `CoveredIndexReads = 1, IndexRowReads = 0` and the same query with a non-covered projection shows `IndexRowReads = 1`. |
| D5 | May a covered read answer from a stale entry? | **Never.** The payload entry is a `(position, values)` pair and a covered read requires a payload entry for **every** position the index returned; a position without one falls back to the row-reading path. Positions that wait for a commit-time tombstone (`IsPendingTombstone`) or are not the row's current version (the primary-key pointer) are rejected exactly as the row-reading path rejects them. |
| D6 | Which columns are in the payload? | The definition's `INCLUDE` columns plus the table's primary key column(s) — SQL Server implicitly includes the clustering key for the same reason: the engine needs it to prove the entry is current. Hidden storage columns (`_rowid`, `__scdb_vrowid`) are included when they are the key. |
| D7 | B-tree range scans (Phase 2)? | **Shipped in this follow-up**, after the measurement the issue asked for (`docs/benchmarks/2026-12-26-covering-range/README.md`): the payload is keyed by storage position (what `FindRange` returns) and carried by `BTreeIndex<TKey>` through the shared `ICoveringIndex`/`CoveringPayloadSet`, so the B-tree value type (`BTree<TKey, List<long>>`) is unchanged. |

## 3. Functional requirements (Phase 1)

- **FR-1 — Payload per included index.** A declared index with `INCLUDE` columns stores the payload for every row of
  its key in the engine hash index of its leading key column: `Add(row, position)` captures it, `Remove(row)`,
  `Remove(row, position)`, `Remove(key, position)` and `Clear()` drop it. A definition without `INCLUDE` columns
  registers no payload (no memory, no per-write work).
- **FR-2 — Payload is rebuilt and never persisted.** The payload is populated by the same index build that fills the
  positions (lazy load on first query, reopen, compaction, batch writes).
- **FR-3 — Covered point read.** The simple-SELECT point-lookup path answers `SELECT <col> FROM t WHERE <key> = @p`
  from the payload when `<col>` is covered (D3), with the same rows and the same `LIMIT`/`OFFSET`/`ORDER BY` handling
  as the row-reading path.
- **FR-4 — Exactness.** A covered read returns the same values as the row read for every data type the payload supports,
  and it returns no row the row path would not return (deleted / tombstoned / superseded rows are filtered by D5).
- **FR-5 — Fallback.** Any shape the covered path does not own (non-covered projection, `SELECT *` that is not fully
  covered, non-equality predicate, missing payload entry, non-binary collation) falls back to the existing index +
  row-read path with identical results.
- **FR-6 — Diagnostics.** `Table` exposes `CoveredIndexReads` and `IndexRowReads` (internal) so the acceptance is
  measured, not inferred.
- **FR-7 — No regression.** Non-covering queries and tables without `INCLUDE` indexes take the same code path as
  before; the allocation canaries and the index regression classes stay green.

## 4. User scenarios

### US1 — covered point read answers without reading the row (Priority: P1)

```sql
CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, classification1 INTEGER, classification2 INTEGER);
CREATE NONCLUSTERED INDEX ix_t_id_include ON t (id) INCLUDE (classification1, classification2);
SELECT classification1 FROM t WHERE id = 7;
```

`information_schema.indexes` reports `included_columns = classification1,classification2` (#931). The query above is
answered from the index entry: `CoveredIndexReads` moves by one and `IndexRowReads` stays at zero. The same query
projecting `name` (not covered) reads the row: `IndexRowReads` moves by one.

### US2 — the payload follows the writes (Priority: P1)

After `UPDATE … SET classification1 = 99 WHERE id = 7`, `DELETE`, `INSERT`, a batch insert, a reopen or a compaction, the
covered read returns exactly what a row read returns — no stale included value.

### US3 — an included index that is not used keeps working (Priority: P2)

A definition without `INCLUDE` columns, a non-covered query and a table with no declared index behave exactly as before.

## 5. Acceptance tests

New test classes (default CI filter):

- `tests/SharpCoreDB.Tests/Schema/CoveringIndexPayloadTests.cs`: covered point read vs row read for the payload data
  types; the `CoveredIndexReads`/`IndexRowReads` counters (US1); fallback for a non-covered projection (FR-5).
- `CoveringIndexPayloadMaintenanceTests` (same folder): insert / update / delete / batch update / compaction / reopen
  update the payload (US2).
- Red proof: with the payload code reverted, the covered tests fail.

## 6. Non-goals

- No B-tree covered range scans in this session (Phase 2, D7).
- No change to the persisted catalogue beyond #931 (`PersistedIndexDto.IncludedColumns`).
- No new index type, no composite-key index, no automatic index-selection change.
- No covered read for single-file storage (it has no secondary index engine — its definitions remain catalogue
  metadata) and none for MVCC tables.

## 7. Phases

- **Phase 1 (delivered 2026-12-26)**: payload storage and maintenance in `HashIndex`, the covered point read +
  fallback, the diagnostic counters, `CoveringIndexPayloadTests` (6 cases), `docs/CHANGELOG.md`.
- **Phase 2 (delivered 2026-12-26)**: the payload became one position-keyed shape shared by `HashIndex` and
  `BTreeIndex<TKey>` (`ICoveringIndex`, `CoveringPayloadSet`), now also carrying the index's key column; the B-tree
  carries payloads and `Table.TrySelectCoveredRangeScan` answers a covered range query from them
  (`SqlParser.DML.ExecuteSelectQuery` routes a bare column list over a range predicate there). Benchmark recorded in
  `docs/benchmarks/2026-12-26-covering-range/README.md` (1.68×–2.03× on a 100-row range of a 200-char payload; control
  0.98× before the change); `CoveringIndexRangeTests` (11 cases); red proof 2 of 11.

## 8. Risks

- **Memory.** The payload holds the included values per indexed row; a covering index on a wide column costs what it
  costs in any engine. A definition without `INCLUDE` columns pays nothing.
- **Staleness.** Closed by D5: payload entry per returned position + tombstone/version checks; otherwise row read.
- **Write cost.** Payload extraction is per indexed row of a covering index only (dictionary lookups on the row the
  writer already holds).
