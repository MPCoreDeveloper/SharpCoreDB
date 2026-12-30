# Spec 019 T024 — decode only projected columns before full row decode

Issue: #1137 (epic #1116, User Story 5, audit item 2.4). Date: 2026-12-30.
Status: **implemented with measured modest gain; parity + allocation canary green; provisional on NOISY box**.

## 1. What changed

- `src/SharpCoreDB/DataStructures/StructRow.cs` — new `CopySelectedValuesBoxed(target, columns, selectedOrdinals)`:
  for the variable-length schema it walks the encoded column sizes once and deserialises/boxes only the selected
  ordinals (fixed schema uses direct offsets); unselected columns are skipped without decoding.
- `src/SharpCoreDB/Services/Compilation/QueryExecutor.cs` — `ConvertStructRowsToDictionaries` resolves the sorted
  selected ordinals from `ExecutionPlan.SelectColumns` for a simple column projection (`!IsSelectAll`, non-empty
  `SelectColumns`, all names match table columns) and calls `CopySelectedValuesBoxed`. Wildcard plans, plans without a
  projection delegate, or projections naming an unknown column fall back to the existing full-row decode.
- Tests: `tests/SharpCoreDB.Tests/ProjectionDecodeTests.cs` (R12, 10 cases including allocation canary).

## 2. Baseline vs after (narrow projection decode profile)

Temporary measurement of `QueryExecutor.Execute` on a 200-row × 8-column encrypted directory table, 120 measured
operations (allocation deterministic; timing not asserted):

| Plan | Allocation per row |
|---|---:|
| Narrow projection `SELECT id, c1` (post-T024 selected decode) | 3,550.6 B/row |
| Full-row decode (`SELECT *` / pre-T024 simple projection) | 3,760.6 B/row |
| Change | **−5.6%** |

The remaining allocation is `StructRow` materialisation for the scan result (~3.3 KB/row), which dominates and caps
the gain. The main SQL parser path still materialises full dictionaries; changing its decode paths for every
fixed-width/variable-length/page-based layout was judged too risky for the remaining upside and is left as the
preserved general fallback.

## 3. R12 parity tests and mutation check

`ProjectionDecodeTests` verifies:

- compiled-plan narrow projection (`id`, `name`) returns only those two columns, values intact, no `notes` column;
- general SELECT projection shapes preserve output names/order/values: plain columns, duplicate columns (`id`, `id:1`),
  aliases (`ident`, `label`), `SELECT *`, expressions (`age + 1 AS next_age`), quoted/bracketed identifiers
  (`"id"`, `[name]`), aggregate `COUNT(*) AS total`;
- ORDER BY / LIMIT / OFFSET and DISTINCT keep projected results;
- allocation canary asserts narrow projection allocates less than full-row decode in the same run.

Mutation check: dropping the second projected ordinal in `ResolveProjectedOrdinals` made
`CompiledPlan_NarrowProjection_DecodesOnlyTheProjectedColumns` fail (1/1 failed); restoring it returns the suite
green (10/10).

## 4. Fallbacks / rails

No SQL syntax/semantic reduction; wildcard, expression, aggregate, collation, temporal and unknown-column shapes keep
the existing full-row path; no on-disk format or public API break.
