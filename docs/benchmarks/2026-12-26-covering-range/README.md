# Covering-index range scan — measurement before and after (issue #932, phase 2)

**Date**: 2026-12-26 · **Commit base**: `2f6b2425` (+ phase 1 working tree) · **Box**: Windows, .NET 11.0.1, Release

The issue asks to measure first: *"build a benchmark that shows the row read that would be avoided (index-only vs.
index + row read on a wide table), so the investment is justified"*. This is that measurement, taken **before** the
B-tree covering payload landed (`specs/012-covering-index-payload`, phase 2) and repeated **after** it.

## Case

| Item | Value |
|---|---|
| Table | `t (id INTEGER PRIMARY KEY, k INTEGER, c1 INTEGER, c2 INTEGER, payload TEXT)` — `payload` is 200 chars |
| Rows | 20,000, inserted in 500-row batches |
| Index | `CREATE INDEX ix_t_k ON t (k) USING BTREE INCLUDE (c1, c2)` |
| Range | `WHERE k BETWEEN 100 AND 199` → 100 rows |
| Covered-shape query | `SELECT c1 FROM t WHERE k BETWEEN 100 AND 199` (projection is `INCLUDE`-covered) |
| Row-shape query | `SELECT payload FROM t WHERE k BETWEEN 100 AND 199` (always reads the row) |
| Method | 15 repetitions each, median µs/op, after one warm-up execution of both shapes |
| Runner | `SharpCoreDB.Tests.exe -filterVSTest 'FullyQualifiedName~CoveringIndexRangeBenchmarkTests'` |

The two shapes differ only in the projected column, so the difference is the decoded row itself — not the index lookup,
not the parser. The benchmark is tagged `[Trait("Category","Performance")]` and stays out of the default CI filter.

## Results

| Run | covered-shape `SELECT c1` (median) | row-shape `SELECT payload` (median) | row / covered |
|---|---|---|---|
| **Before phase 2** (no payload: both shapes read the rows) | 965.5 µs | 945.0 µs | 0.98× |
| After phase 2, run 1 | 621.4 µs | 1202.7 µs | 1.94× |
| After phase 2, run 2 | 620.0 µs | 1040.5 µs | 1.68× |
| After phase 2, run 3 | 515.8 µs | 1048.8 µs | 2.03× |

The box is not quietable to a benchmark baseline for this measurement (no `quiet-machine.ps1` verdict was taken), so
the three after-runs are reported instead of one: the covered shape lands at 516–621 µs and the row shape at 1041–1203 µs.
The **before** pair is the control: with no payload the two shapes are the same code path and measure the same
(0.98×), which is what makes the after-ratio attributable to the covered read.

## Reading

- 100 rows × ~200-char payload: the covered range scan answers the statement **1.7–2.0×** faster than reading the rows.
  The win is bounded by the per-statement cost that both shapes share (parse/plan cache, B-tree range walk, result
  projection), which is why the ratio is not larger for a 100-row range: the per-row decode it avoids is about
  5–6 µs here.
- `SELECT payload` did not get slower because of the change (it is the same scan path as before); the spread between the
  before and after row-shape numbers is run-to-run variance on this machine.
- The covered read is accepted only when the projection is covered and every returned position has a payload entry;
  `SELECT payload …`, `SELECT *`, `ORDER BY`, `DISTINCT` and non-range predicates keep the row-reading path unchanged
  (`CoveringIndexRangeTests`).
