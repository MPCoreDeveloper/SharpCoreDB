# Spec 019 Round 2 — parameterized DML fast path (T031–T033)

> **Later verification note:** the full-core figure below (10,957 / 0 failed / 1 skip) is the round-2 snapshot.
> Current final status after round 3, `#1155`, the T025 follow-up and the Functional/docs round: full core
> **10,966 / 0 failed / 1 skip**, coverage **PASS 65.48%** over five suites (`97,416` / `63,785` lines;
> T025-fix snapshot 65.21%), SonarCloud PR #1158 gate OK at `650a5621`; see
> [`docs/manual/performance.md`](../manual/performance.md) §7.14.

**Issues:** #1149 (T031), #1150 (T032), #1151 (T033); epic #1116 round 2. **Date:** 2026-12-30.
**Status:** implemented, verified and documented; benchmark numbers are **provisional on the NOISY ARM64 box**.

## 1. Problem found

The round-1 T018/T021/T025 evidence left repeated **parameterized SQL DML** as the dominant cost on the
provider/ORM path:

- `SqlParser.TryExecuteDmlWithParameters` called `ParseStrictWithEnhancedParser(sql)` on every statement:
  the regex-driven `EnhancedSqlParser` spent **~530 µs and ~302,696 B per UPDATE parse** (DELETE ~299 µs).
- A parameterized `UPDATE … SET … WHERE id = @id` evaluated the AST predicate over every row
  (`Table.ResolveUpdateRows(Func<…>)` → `SelectInternal(null)`), materialising the whole table per call.
- Parameterized DELETE had no structured path at all: it fell through `ParameterBinder` string binding and the
  full text parser before reaching `DeleteAffectedRows`.

Same-shape probe (500-row `items(id INTEGER PRIMARY KEY, name TEXT, score REAL, grp INTEGER)`, directory layout,
no-encryption config, one storage transaction, warm-up before measuring, allocations from
`GC.GetAllocatedBytesForCurrentThread`, ARM64 Windows .NET 11.0.1):

| Operation (500 rows) | Before ops/s | Before B/op | After ops/s | After B/op |
|---|---:|---:|---:|---:|
| `SELECT * FROM items WHERE id = @id` | 293,100 | 855.9 | 296,635 | 855.9 |
| `UPDATE items SET name=@name, score=@score WHERE id=@id` | **470** | **1,180,609.4** | **37,274** | **8,794.5** |
| `UPDATE items SET … WHERE id=<literal>` (context) | 23,188 | 7,923.5 | 28,899 | 8,204.6 |
| `DELETE FROM items WHERE id=@id` | **3,446** | **166,692.0** | **43,555** | **3,730.4** |
| `DELETE FROM items WHERE id=<literal>` (context) | 5,356 | 96,445.7 | 6,726 | 96,445.1 |
| `EnhancedSqlParser.Parse` of the UPDATE template | — | — | 609.5 µs | 302,590.9 B/parse |

Deterministic allocation is the primary evidence; timings are provisional on the NOISY box. The literal
DELETE context is unchanged by this round (it still pays the text path), which is why the parameterized path
is now faster than the literal spelling on this shape.

## 2. What changed

`src/SharpCoreDB/Services/SqlParser.DML.Parameters.cs` only:

- **Bounded parsed-DML AST cache** (`_dmlAstCache`, max 128 exact SQL templates) for `InsertNode`/`UpdateNode`/
  `DeleteNode`. The AST is a pure function of the SQL text, so schema changes are still resolved per execution
  by the table; a failed parse is never cached and keeps the established fallback.
- **T031 parameterized UPDATE PK equality:** when the AST WHERE is a single `column = parameter|literal`
  (either operand order, unqualified column) on the table's binary-collation primary key, the value is
  converted to the column type and executed through `Table.UpdateMultipleStructured` (the existing typed
  structured UPDATE core: PK B-tree locate, in-place fast patch, same validation/index maintenance/WAL/
  `LastChanges`). NULL keys and every other shape keep the old AST predicate path.
- **T032 parameterized DELETE PK equality:** added `DeleteNode` handling for the same exact simple PK equality;
  `SqlForeignKeyEnforcement.BeforeDelete` runs with the equivalent predicate first so `ON DELETE CASCADE` /
  `RESTRICT` semantics stay identical, then `Table.DeleteBatchStructured` performs the PK lookup and shared
  delete core. RETURNING, aliases, compound predicates, subqueries, non-binary PK collation, NULL keys and
  non-`Table` implementations return `false` to the established binder/text path unchanged.

No on-disk format, encryption, durability, fixed-width default, SQL surface or public API change.

## 3. Tests

`tests/SharpCoreDB.Tests/ParameterizedDmlFastPathTests.cs` (6 tests):

- `UpdateParameterizedByPrimaryKey_UpdatesOnlyTargetAndSurvivesReopen` — row/target parity + reopen.
- `DeleteParameterizedByPrimaryKey_DeletesTargetAndCascadesForeignKey` — delete parity + ON DELETE CASCADE.
- `ParameterizedDml_CachedAst_ReusesTemplateAcrossParametersAndFallsBackForComplexShapes` — 20 repeated
  template executions with different values, repeated DELETE template, computed SET, compound WHERE, non-PK
  equality, alias UPDATE and compound DELETE fallback parity.
- `DeleteParameterizedWithRestrictForeignKey_StillThrows` — RESTRICT enforcement preserved.
- `ParameterizedPrimaryKeyTextWithApostropheAndNull_UsesStructuredPathSafely` — text PK quoting and NULL key.
- `ParameterizedUpdateAndDeleteByPrimaryKey_StayBelowPerStatementAllocationCeiling`
  (`[Trait("Category","Allocation")]`) — ≤50,000 B/op ceiling for both statements (measured ~8.8 KB / ~3.7 KB;
  before the change 1.18 MB / 166 KB). The test is red on the pre-change tree.

Verification: full core suite **10,957 total / 0 failed / 1 documented skip**; EF Core **337/337**;
linq2db **99/99**; new tests **6/6**; coverage measurement `tools/measure-coverage.ps1 -Floor 0.18` **PASS
65.19%** (97,351 lines / 63,462 covered; all four suites green under instrumentation: 10,933 + 518 + 337 + 99);
SonarCloud PR #1148 gate **OK** at commit `7644503f` (0 bugs, 0 vulnerabilities, hotspots reviewed 100%).

## 4. Mixed-workload and provider archives

- **Mixed 70R/20U/10D**, 16 paired reps, 500 rows, 2,000 ops/rep, one transaction per rep:
  `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/mixed_workload_20261230_160224.json`.
  SharpCoreDB median **12,805 ops/s** (9,970–24,742); SQLite same-run median **393,988 ops/s**
  (105,112–478,091); paired median ratio **0.0325x**. The prior T026 archive `mixed_workload_t026.json`
  (3 reps, prior code) recorded 1,307 ops/s and 0.0039x — the ~9.8x absolute move is across two NOISY runs and
  is reported as provisional; the paired same-run ratio is the quotable figure.
  Counters: record-cache hits 12,002 / misses 7,701; plan-cache hits 23,783 / misses 17; statement-lock-waits 0.
- **ProviderPaths** (500 rows, 5 reps, encrypted single-file):
  `tests/benchmarks/SharpCoreDB.Benchmarks.ProviderPaths/results/provider_paths_20261230_160836.json`.
  ADO `ExecuteBatchPrepared` UPDATE median 4,085 ops/s (T022: 2,500), DELETE 23,459 ops/s (T022: 6,565);
  ADO parameterized INSERT 2,400 (T022: 1,968). Provisional on the same NOISY box; ratios within the run only.

## 5. State checklist / rails

- AST cache: keyed by exact SQL template, bounded at 128 entries with clear-on-overflow, immutable trees reused
  across parameter values; failed parses not cached; no schema-dependent state is cached (column/table lookup
  still resolves per execution); clearing handled on overflow only.
- Structured UPDATE/DELETE: existing `UpdateMultipleStructured` / `DeleteBatchStructured` cores retain their
  PK-B-tree/hash-index, uniqueness, constraint, index-maintenance, rollback and reopen behavior; FK enforcement
  explicitly called on the DELETE path; PK collation is restricted to binary and all other shapes fall back.
- Rails: no format/default/encryption/durability/API change; no `System.Numerics.Vector<T>`; no pack/publish;
  PR #1148 remains open for owner merge decision. Round-2 changes are committed to the same feature branch
  (`7644503f`; SonarCloud PR #1148 gate OK: 0 bugs, 0 vulnerabilities, hotspots reviewed 100%).
- Remaining honest gap: mixed workload is still ~0.03x of SQLite's prepared plaintext commands (per-statement
  SQL/lock/transaction overhead on the product-default path); next levers would be literal DML plan reuse and a
  broader provider prepared-statement fast path, outside this round.
