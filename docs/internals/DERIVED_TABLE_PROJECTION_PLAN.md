# Derived-table and join projection — making a row authoritative for its columns

**Status:** ✅ **done** (2026-12-10) — phases 1–4 complete; pinned by `JoinProjectionColumnTests` (11 cases × 2 layouts) and
`ViewMissingColumnTests` (4 cases × 2 layouts). **8 of the 20 cases that existed before the chained-join work failed against
the pre-part-13 build**, the chained `FULL OUTER` case (2 more) failed against part 13, and the three defects behind that
follow-up (`ON` literal, `LEFT OUTER` vocabulary, chained placeholders) are pinned by **6 of 22** cases that fail against the
build before them.
**Scope:** the engine's SELECT projection paths.
**Related:** `internals/JOIN_IMPLEMENTATION.md` (the row-shape contract this established), `sharpcoredb-known-issues.md` §13
(the `no such column` rule, now without a leniency), `docs/CHANGELOG.md` 2.3.9 parts 7, 11 and 13.

## 1. The requirement

A row a projection receives has to answer, honestly, for the columns of the sources it came from:

- every column the sources expose must resolve through a bare or a qualified reference;
- a name no source exposes must be **refused** as SQLite refuses it (`no such column: <name>`), not written out as `NULL`.

2.3.9 got the second half right for the view/table case and had to scope it back (part 11) because the first half is not
true everywhere: when the row genuinely lacks a column the engine itself should have produced, refusing it turns an
engine defect into a user-visible failure in a consumer as central as EF Core.

## 2. What happens today (measured 2026-12-10)

```
SELECT id, name FROM companies                                     -> id=1, name=Acme
SELECT c.id, c.name FROM companies c                               -> id=1, name=Acme
SELECT v.id FROM (SELECT c.id, c.name FROM companies c) v           -> id=1
SELECT v.name FROM (SELECT c.id, c.name FROM companies c) v         -> name=Acme
SELECT v.missing FROM (SELECT c.id, c.name FROM companies c) v      -> missing=NULL   (SQLite: no such column)
```

And the case that started this plan — `SharpCoreDB.EntityFrameworkCore.Tests`, 6 of 116 cases red until part 11 scoped the
rule back:

```
SELECT v.CompanyId FROM ( … ) v     row keys were: c0.Id, Id, c0.Address, Address, c0.Name, Name
```

The row carries **only the company side**. `JoinExecutor.MergeRows` prefixes every column of both inputs, so a real join
cannot produce that row: what reached the projection was a single company scan, and the projection asked for a vacancy
column of a derived table that had been reduced to its company half. That is an engine-side loss of the derived table's
own select list, not a projection-rule problem.

## 3. Root causes — confirmed by measurement, and what they turned out to be

The plan listed three candidates. Phase 1 measured which one is real, and two of the three were wrong:

| # | Candidate | Verdict (2026-12-10) |
|---|---|---|
| A | A derived table does not attach its own alias | **Refuted.** `AstExecutor.ResolveSourceRows` re-qualifies derived output with its alias (`v.id` next to `id`), and `QualifyRow` does the same for a base table (bare, `alias.`, `table.`). A qualified reference to an exposed column resolves exactly. |
| B | The derived table's select list is reduced before the outer projection | **Partly right, different mechanism.** Nothing reduced the select list: a `FROM (SELECT …) c0 LEFT JOIN t v` **never ran the join at all** — the derived branch of `ResolveSourceRows` returned before the join loop, so the row carried the derived side only and every `v.*` reference resolved to nothing. |
| C | Three projection paths disagree | **Partly right.** Derived-table queries always route to `AstExecutor` (`HasSubqueryStart` detects the `(SELECT` in the statement and sends it down the AST path), so there are two *paths* but **two join implementations** with different NULL handling: `AstExecutor`'s had a null-template for an empty side, `JoinExecutor`'s (the legacy path, used when the statement has no `(SELECT`) derived its placeholders from a sample row and produced **no keys at all** for a side with zero rows. |

Two defects followed from that, and both are fixed:

1. **A join attached to a derived FROM was dropped** (`FROM (SELECT …) c0 LEFT JOIN t v`). Fixed by restructuring
   `ResolveSourceRows` so the derived and base branches both produce the left side and then share one join loop.
2. **An outer join whose side has no rows produced no keys for that side.** Fixed in both implementations the same way: the
   side's **declared columns** answer when there is no sample row — `JoinExecutor` gained an optional
   `rightColumns`/`leftColumns` (fed from `ITable.Columns` by the legacy path, which is also lazy so a strict `ITable` mock
   in a unit test never sees an unexpected `Columns` call), and `AstExecutor` gained `BuildNullTemplateFor` for its
   swapped-side RIGHT join.

With the row authoritative, the unknown-column rule was tightened back to what it promised (phase 3): a **qualified**
reference to a name the row does not carry is refused too, with the qualifier in the message (`no such column: v.missing`).
The refusal still resolves through the shared predicate `SqlParser.RowHasKey`, used by both projection paths.

### The measured matrix (phase 1 exit criterion)

| Shape | Path | Before | After |
|---|---|---|---|
| `SELECT c.id, c.name FROM t c` | `ProjectColumns` | resolves | resolves |
| `SELECT v.id FROM (SELECT …) v` | `AstExecutor` | resolves (alias re-qualified) | resolves |
| `… FROM (SELECT …) c0 LEFT JOIN t v` (right side empty) | `AstExecutor` | `v.*` absent → `NULL`, then refused after part 7 | `v.*` present as `NULL` |
| `… FROM (SELECT …) c0 LEFT JOIN t v` (right side has a row) | `AstExecutor` | **join dropped** → `NULL` | the joined value |
| `… FROM t c LEFT JOIN u v` (right side empty) | `JoinExecutor` | `v.*` absent → `no such column: title` (6 EF Core cases) | `v.*` present as `NULL` |
| `… FROM u v RIGHT JOIN t c` (left side empty) | both | left keys absent | left keys present as `NULL` |
| nested derived tables | `AstExecutor` | resolves | resolves |
| `SELECT v.missing FROM (SELECT …) v` | `AstExecutor` | `NULL` | `no such column: v.missing` |
| `SELECT 1` inside a derived table | `AstExecutor` | literal (part 11) | literal |


## 4. What shipped, phase by phase

**Phase 1 — characterise.** Done: §3's measured matrix was produced by running every shape against the engine, and the two
join implementations were read to attribute each shape to its path. Two of the plan's three candidates were wrong, which is
why the plan was written down before any code changed.

**Phase 2 — make the row authoritative.** Done, in three pieces:
- `AstExecutor.ResolveSourceRows` no longer returns from its derived branch: derived and base sources both produce the left
  side and share one join loop, so a JOIN after `FROM (SELECT …)` is executed instead of dropped;
- an outer join's empty side emits its declared columns as `NULL` (`JoinExecutor`'s new optional
  `rightColumns`/`leftColumns`, `AstExecutor.BuildNullTemplateFor` for the swapped-side RIGHT join) — the declared columns
  are read lazily, so a strict `ITable` mock in a unit test never sees an unexpected `Columns` call;
- one membership predicate (`SqlParser.RowHasKey`) answers "does this row carry this column" for both projection paths
  (started in part 11, kept).

**Phase 2b — the chained outer join, and the two defects behind it, found by asking "is that not a future bug?".** The plan
had left a chained `RIGHT`/`FULL` join (an outer join *after* another join) as an accepted approximation: the placeholder
keys came from the first FROM source only. Measuring it opened three silent defects in the legacy join path:

- `… INNER JOIN … FULL OUTER JOIN …` answered with **zero rows**: the look-ahead knew `FULL` but not `FULL OUTER`, so the
  first join's `ON` clause swallowed the second join entirely;
- **`LEFT OUTER JOIN` / `RIGHT OUTER JOIN` were not in the join parser's vocabulary at all** — as a second join the first
  `ON` swallowed them, as a first join nothing matched the pattern, and both failed silently (0 rows, or a join that simply
  never happened);
- **a literal in an `ON` predicate never matched** (`ON c.id = 1`, `ON c.name = 'Acme'`): every side was resolved as a
  column name on both rows, so the predicate never held and the join returned no rows.

All three are fixed: the pattern accepts `(?:LEFT|RIGHT|FULL|INNER|CROSS)(?:\s+OUTER)?` in both the capture and the
look-ahead and the join type is compared by prefix; an `ON` side that is a literal is compared as a value
(`IsLiteralProjection` + `ParseLiteralScalarValue`); and `LeftKeysForNulls()` collects the columns of **every** source merged
so far (qualified, because `MergeRows` receives a null left alias on a chained join). Pinned by
`ChainedFullOuterJoin_KeepsTheUnmatchedRightRow`, `ChainedFullOuterJoin_ReturnsBothUnmatchedSides`,
`ChainedRightJoin_EmptyMergedLeftSide_ProjectsNullForEveryLeftSource`, `ChainedLeftOuterJoin_IsExecuted` and
`InnerJoin_OnALiteral_Matches` (all both layouts) — **6 of the 22 cases fail against the build before these three fixes**.

**Phase 3 — tighten the rule.** Done: `AstExecutor.ApplyProjection` refuses a **qualified** reference the row does not carry
(`no such column: v.missing`), and `ViewMissingColumnTests.Select_AQualifiedColumnTheRowDoesNotCarry_IsRefused` pins it.
**EF Core stays 116/116** — the rail held because the engine now produces the columns instead of being let off.

**Phase 4 — documentation.** `JOIN_IMPLEMENTATION.md` states the row shape as a contract (§"Row shape"), §13 of
`sharpcoredb-known-issues.md` drops the leniency note, and the CHANGELOG records the fix as part 13 of 2.3.9.

## 5. Tests that pin it

`tests/SharpCoreDB.Tests/Query/JoinProjectionColumnTests.cs` (6 cases × both layouts) and
`tests/SharpCoreDB.Tests/Query/ViewMissingColumnTests.cs` (4 cases × both layouts). **8 of those 20 cases fail with the `src`
change stashed**, one for each behaviour that changed:

| Case | Pins |
|---|---|
| `LeftJoin_EmptyRightTable_ProjectsNullForItsColumns` | the legacy `JoinExecutor` path emits the empty side's columns |
| `LeftJoin_ThroughADerivedTable_ReturnsTheJoinedColumn` | a JOIN after a derived FROM is executed (was dropped) |
| `RightJoin_EmptyLeftTable_ProjectsNullForItsColumns` | the swapped-side RIGHT join emits the empty left side's columns |
| `Select_AQualifiedColumnTheRowDoesNotCarry_IsRefused` | the tightened rule (was `NULL`) |
| `NestedDerivedTables_ResolveThroughTheAliasChain` | the alias chain survives the restructure |
| `SameBareColumnOnBothSides_QualifiedProjectionGetsEachSide` | two `id` columns do not collapse onto one another |
| `Join_UnknownQualifiedColumn_IsRefused` | a joined row's unknown qualified name is refused |
| `ChainedFullOuterJoin_KeepsTheUnmatchedRightRow` | `… INNER JOIN … FULL OUTER JOIN …` keeps the unmatched right row (the ON clause of the first join used to swallow `FULL OUTER`, and the query answered **zero rows**) |
| `ChainedRightJoin_EmptyMergedLeftSide_ProjectsNullForEveryLeftSource` | a chained outer join takes its placeholder keys from **every** source merged so far, not just the first |
| `ChainedLeftOuterJoin_IsExecuted` | `LEFT OUTER JOIN` is in the parser's vocabulary (it was not: as a second join the first `ON` swallowed it, as a first join nothing matched) |
| `InnerJoin_OnALiteral_Matches` | a literal on either side of an `ON` predicate is compared as a value (`ON c.id = 1`, `ON c.name = 'Acme'`) |
| `Select_ALiteral_ProjectsTheLiteral` | part 11's literal rule still holds inside a derived table |

Rail runs after the change: core suite **3504 passed / 0 failed / 1 skipped**, `SharpCoreDB.EntityFrameworkCore.Tests`
**116/116**, AOT probe **0 IL2026/IL3050** and PASS.

## 6. Risks and rails — and how they held

- **Phantom child rows did not come back.** `GetValue`'s alias isolation is untouched; the fix makes the exact key exist
  instead of loosening the fallback, so a LEFT JOIN `Include` still separates parent from child rows (EF suite 116/116).
- **Row width is unchanged for the common path.** Only a shape with an *empty* joined side gains keys now; a matched join
  already carried both sides. `SingleFileDirectoryParityTests` and `WritePathProfilerTests` stayed green.
- **Encryption and durability were not touched** — this is a projection/row-shape change only.
- **Part 11 remained the floor throughout:** the two original refusal cases stayed green in every state, including the
  stashed (pre-fix) one.

## 7. Out of scope

- The append-only WAL/durability paths, the vector-index artifacts (part 10) and the catalog work (parts 1–9).
- SQLite's full derived-table surface (LATERAL, `WITH` materialization hints) — only what the engine already accepts.


