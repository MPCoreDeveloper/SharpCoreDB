# Derived-table and join projection — making a row authoritative for its columns

**Status:** proposed, not started (2026-12-10). **Scope:** the engine's SELECT projection paths.
**Related:** `internals/JOIN_IMPLEMENTATION.md` (runtime behaviour), `sharpcoredb-known-issues.md` §13 (the
`no such column` rule and its current scope), `docs/CHANGELOG.md` 2.3.8 parts 7 and 11.

## 1. The requirement

A row a projection receives has to answer, honestly, for the columns of the sources it came from:

- every column the sources expose must resolve through a bare or a qualified reference;
- a name no source exposes must be **refused** as SQLite refuses it (`no such column: <name>`), not written out as `NULL`.

2.3.8 got the second half right for the view/table case and had to scope it back (part 11) because the first half is not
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

## 3. Root causes to confirm — three candidates, one experiment each

| # | Candidate | How to discriminate |
|---|---|---|
| A | A derived table does not attach its own alias to the rows (`v.id` resolves only because the resolver falls back to the bare name) | Run `SELECT v.id …` with a source column whose bare name collides (`SELECT a.id, b.id …`): today the bare fallback picks one silently |
| B | The derived table's inner select list is reduced before the outer projection sees it (the EF row above) | Capture the exact SQL EF sends (a temporary echo in `SqlParser.Execute`, or EF's `LogTo`), then run it by hand and compare stage by stage |
| C | Three execution paths answer the same projection differently — `SqlParser.ProjectColumns` (simple selects), `AstExecutor.ApplyProjection` (derived tables/JOINs) and a derived-table rewrite in `SqlParser` | `SELECT v.missing …` returns `NULL` although `ProjectColumns`' own guard would refuse it, which proves the shape does **not** run through `ProjectColumns`; log which path runs per shape |

Candidate C is the one that makes the others hard to see, and it is the one the fix has to remove: one resolution rule, one
membership predicate, used by every path (part 11 already reduced two guards to `SqlParser.RowHasKey`).

## 4. Approach

**Phase 1 — characterise (no behaviour change).** A test matrix (see §5) that records, for every shape, which path ran and
what the row keys were. Exit: a table in this document listing shape → path → keys → verdict, and the EF query reproduced
by hand from its own SQL.

**Phase 2 — make the row authoritative.** For each shape that fails:
- a derived table re-qualifies its output with its own alias (`v.id` next to `id`), so a qualified reference is exact and a
  colliding bare name cannot win by accident;
- the derived table's select list is carried through untouched (candidate B) — this is the fix that makes the EF query
  work, and it must be pinned before any rule is tightened;
- one membership resolver answers "does this row carry this column", used by both projection paths.

**Phase 3 — tighten the rule back, per shape.** Once phase 2 makes rows authoritative, the refusal applies to qualified
references too, and the temporary leniency documented in `sharpcoredb-known-issues.md` §13 and
`ViewMissingColumnTests.Select_AQualifiedColumnTheRowDoesNotCarry_IsNotRefused` is replaced by the refusal it should be.
Exit: that test flips from `NULL` to `no such column: <name>`, and the EF Core suite stays 116/116.

**Phase 4 — documentation.** `JOIN_IMPLEMENTATION.md` states the row shape as a contract; §13 and the CHANGELOG drop the
leniency note.

## 5. Test matrix (both storage layouts where the engine differs)

| Shape | Expectation |
|---|---|
| `SELECT c.id, c.name FROM t c` | resolves |
| `SELECT v.id FROM (SELECT …) v` | resolves |
| `SELECT v.id, v.name FROM (SELECT c.id, c.name …) v` | resolves, exact alias |
| Two sources with the same bare column (`a.id`, `b.id`), qualified | each resolves to its own side |
| `SELECT v.missing FROM (SELECT …) v` | `no such column: v.missing` (phase 3) |
| INNER / LEFT / RIGHT / FULL JOIN with a projection on the outer side | every column of both sides present |
| Nested derived tables (`(SELECT … FROM (SELECT …) x) y`) | alias chain resolves |
| Composite-key EF shape (`TenantId`/`OrderNumber`), `Include`, split query | EF suite stays 116/116 |
| `SELECT 1` inside a derived table | literal, not a column (pinned by part 11) |

## 6. Risks and rails

- **Do not reintroduce phantom child rows.** `GetValue`'s alias isolation exists because a LEFT JOIN `Include` materializes
  child rows from `c0.Id` keys; a laxer qualified fallback created phantom children. Re-qualifying derived output (phase 2)
  is the safe direction: it makes the exact key exist instead of loosening the fallback.
- **Row width.** Adding `alias.` keys multiplies the per-row dictionary; measure memory and the read-path profile before
  merging (`WritePathProfilerTests`, `SingleFileDirectoryParityTests` stay green).
- **Encryption and durability are untouched** by this work: it is a projection/row-shape change only.
- **Part 11 is the floor.** Whatever changes here, the EF Core suite must stay 116/116 and `ViewMissingColumnTests` must
  keep its two refusal cases green.

## 7. Out of scope

- The append-only WAL/durability paths, the vector-index artifacts (part 10) and the catalog work (parts 1–9).
- SQLite's full derived-table surface (LATERAL, `WITH` materialization hints) — only what the engine already accepts.

