# Spec 019 T023 — compiled WHERE predicates once per scan

Issue: #1136 (epic #1116, User Story 5, audit items 1–2). Date: 2026-12-30.
Status: **implemented, parity + allocation canary green; provisional on the NOISY box**.

## 1. What changed

- `src/SharpCoreDB/Services/SqlScalarExpression.cs` — condition evaluation now passes a `RowView` instead of a
  `Dictionary<string, object>` internally. `RowView` is either the existing dictionary or a `StructRow` plus the
  table's column-name-to-ordinal map; `RowView.Resolve` looks up a column ordinal and reads the row's value directly.
  The existing `ConditionCompiler`/three-valued condition tree is reused unchanged (no second evaluator):
  `CompileStructPredicate` and `CompileDictionaryPredicate` compile once through the gated `CheckCache`.
- `src/SharpCoreDB/Services/SqlWhereEvaluator.cs` — `TryCompileStructPredicate` / `TryCompileDictionaryPredicate`
  compile the WHERE once per scan and return `false` for conditions touching a schema-declared collation/locale or
  outside the compiled subset, so those keep the legacy collation-aware path.
- `src/SharpCoreDB/Database/Execution/Database.PerformanceOptimizations.cs` — `ExecuteQueryFast` builds the column
  map once per query, compiles the predicate once and filters `StructRow` directly (no per-row dictionary/boxing).
  The legacy `EvaluateWhereOnStructRow` remains only as fallback. Unbound `@name` placeholders now throw the same
  `ArgumentException("Missing required parameter: @name")` as `ExecuteQuery` instead of silently matching no rows.
- `src/SharpCoreDB/DataStructures/Table.Scanning.cs` — `ScanRowsWithSimd` compiles its WHERE once before the row
  loop; `MatchesWhere` fallback is kept per row only for collated/unsupported shapes.
- `src/SharpCoreDB/DataStructures/Table.StructScanning.cs` / `SqlCompiler` path: `ExecutionPlan` gained an optional
  `WhereText` init property (existing constructor untouched); `QueryExecutor.FilterStructRowsWithParameters` uses the
  compiled StructRow predicate when `WhereText` is present and the scan is not parameterised, and otherwise reuses a
  single dictionary + `CopyValuesBoxed` instead of allocating a dictionary per row.
- `src/SharpCoreDB/DataStructures/StructRow.cs` — found while writing NULL parity tests: `SerializeValue` only
  checked `value is null`, while materialised rows carry `DBNull.Value`, so `FromDictionary` threw
  `InvalidCastException` on any NULL column of a StructRow-materialised table. Fixed to treat `DBNull` as SQL NULL.
- Tests: `tests/SharpCoreDB.Tests/CompiledWhereParityTests.cs` (R12, 45 cases including the allocation canary).

## 2. Baseline vs after (filtered StructRow scan)

Profile (temporary harness, same tree before/after, directory layout, encrypted default config, 10,000 rows,
`SELECT * FROM docs WHERE age > 30 AND score < 4000.0` returning 6,240 rows, 20 measured scans after warm-up):

| Metric | Before T023 | After T023 | Change |
|---|---:|---:|---:|
| `ExecuteQueryFast` ops/s | 15 | 20 | **1.33x** |
| Allocation per scan | 23,569,082 B | 19,276,266 B | **−18.2%** |
| Allocation per scanned row | 2,356.9 B | 1,927.6 B | −18.2% |
| General `ExecuteQuery` context | 38–45 ops/s | 38–45 ops/s | unchanged path |

The remaining allocation is dominated by `StructRow` materialisation for the result list; the eliminated portion is
the per-row filter dictionary + boxing. Timings are provisional (NOISY box); allocation bytes are deterministic.

## 3. R12 parity and mutation check

`CompiledWhereParityTests` covers (fast `ExecuteQueryFast` vs general `ExecuteQuery`):

- `=`, `<>`, `!=`, `<`, `<=`, `>`, `>=`; boundary test asserts `age > 30` excludes the exact-age-30 row (id 11) and
  includes age 31 (id 12), independently of the general path;
- `AND`, `OR`, `NOT`, nested parentheses, three-valued NULL truth (`NOT (age > 30)`, `age = 30 OR age IS NULL`,
  `age NOT IN (21, 22, NULL)`), `IS NULL` / `IS NOT NULL`;
- `IN` / `NOT IN`, `BETWEEN` / `NOT BETWEEN`, `LIKE` / `NOT LIKE` / `LIKE … ESCAPE`, `GLOB`, computed `length()`;
- affinity/coercion (`age = '30'`, `id = 5.0`, `score = 5.0`), quoted identifiers (`"age"`, `[age]`, `` `age` ``)
  and qualified columns (`docs.age`, `docs."age"`);
- declared `COLLATE NOCASE` column falls back to the collation-aware evaluator and matches both `Ada` and `ada`;
- DROP TABLE + recreate with a different schema invalidates the schema/predicate mapping;
- unbound `@age` throws the same missing-parameter `ArgumentException` on both paths, while `'@age'` inside a
  literal is not treated as a parameter;
- allocation canary (`[Trait("Category","Allocation")]`): 1,000-row filtered scan stays under
  **2,100 B per scanned row** (measured ~1,928 B in the 10k profile; the before-T023 per-row filter dictionary
  measured 2,357 B).

Mutation check: changing `">" => c > 0` to `">" => c >= 0` in `CompareCondition` made
`FastPath_StrictComparison_RespectsTheBoundaryAndNulls_IndependentOfTheGeneralPath` fail (1 failed / 45 total);
reverting restored 45/45. Targeted set (new + existing compiled WHERE + `ExecutionPlanTests`) 72/72 green; broader
WHERE/collation/compiled-query corpus 490/490 green.

## 4. Fallbacks retained

- Conditions reading a column with declared non-binary collation or locale (`TouchesNonBinaryCollation`) use the
  existing `SqlWhereEvaluator.Matches` collation path (per-row dictionary fallback on `ExecuteQueryFast`).
- Conditions outside `ConditionCompiler`'s subset (REGEXP, MATCH, subquery, tuple IN) keep the legacy evaluator.
- `QueryExecutor` plans built without `WhereText` (external custom plans) keep the delegate path; the dictionary is
  reused across rows now. Parameterised plans keep the delegate path because parameter binding is part of the
  delegate closure.
- No SQL syntax/feature reduction, no format/API break, no encryption/durability change.
