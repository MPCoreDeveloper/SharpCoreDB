# SQLite syntax oracle corpus

`SqliteSyntaxOracleTests` runs every JSON case in this folder against **live SQLite** and against SharpCoreDB on
both storage layouts (directory and single-file), then compares the rows and errors. The expected result is never
hand-written: the SQLite library itself produces it, so a case only has to describe a script.

The test project references `Microsoft.Data.Sqlite` plus the centrally pinned `SQLite` package (3.55.0 at the time
of writing, newer than the SQLite 3.53 scripts CastleSoft uses). `Oracle_UsesModernSqlite` fails if the native
library is older than 3.53.

## Adding a case

Append an object to any `*.json` file here (or add a new file):

```json
{
  "name": "unique_case_name",
  "setup": ["CREATE TABLE t(a INTEGER, b TEXT)", "INSERT INTO t VALUES (1, 'x')"],
  "query": "SELECT a, b FROM t",
  "foreignKeys": false,
  "profiles": ["Native"],
  "reopen": false,
  "compareError": true
}
```

- `setup`: statements executed before `query` on both engines.
- `query`: the statement under test. A `SELECT`, `WITH`, `VALUES` or `RETURNING` statement returns rows; other DDL/DML
  statements are executed through `ExecuteSQL`/`ExecuteNonQuery` and compared on success or error.
- `foreignKeys`: runs `PRAGMA foreign_keys = ON` in SQLite (SharpCoreDB enforces declared keys).
- `profiles`: SharpCoreDB dialect profiles to run (`Native` by default; `Sqlite` for strict SQLite refusals). The
  SQLite oracle always runs once per case.
- `reopen`: closes and reopens the SharpCoreDB database between setup and query (persistence and rename checks).
- `compareError`: `false` keeps SQLite's richer diagnostic wording on SharpCoreDB's side (for example NOT NULL/FK
  detail), while still requiring both engines to fail; `true` (default) compares the messages too.

Run just one case while iterating:

```powershell
$env:SQLITE_ORACLE_FILTER = 'quoted_star'
.\tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -class SharpCoreDB.Tests.SqliteSyntaxOracleTests
```

Remove the variable to run the whole corpus. Keep the corpus growing when a new SQLite syntax feature or a
CastleSoft-style regression is found; if SQLite returns a different row than SharpCoreDB on either storage layout,
the test fails with the case name, profile, storage and both values.

## The same corpus through the ADO.NET provider and EF Core

`SqliteSyntaxOracleTests` runs every case through the engine's `IDatabase` surface **and** through the ADO.NET provider
(`SharpCoreDBConnection`, `Dialect=<profile>` in the connection string), on both storage layouts — the provider's error
is compared by its innermost message, which is the engine's, so the wording comparison stays the same.

The same cases also run through the EF Core provider (issue #985):

- `SqliteSyntaxCorpus_MatchesLiveSqliteThroughEfCore` — every case of `08-outside-review-2026-12.json` through a
  `DbContext`: the setup statements through `Database.ExecuteSqlRaw`, the query through the provider's own connection,
  command and data reader (a second implementation of the ADO.NET surface, distinct from `SharpCoreDB.Data.Provider`),
  on both layouts.
- `SqliteSyntaxCorpus_MatchesLiveSqliteThroughEfCoreLinq` — the LINQ translation where the corpus applies to the EF
  model: the 71 cases that ask for `SELECT id, a, n FROM t ORDER BY id` over `t(id INTEGER PRIMARY KEY, a TEXT,
  n INTEGER)` run their setup through the `DbContext` and answer with a LINQ query (`OrderBy` + projection) instead of
  the SQL text.
- `FailedStatement_LeavesTheSameStateOnBothEngines` — the state a refused statement leaves (duplicate key, `NOT NULL`,
  `CHECK`, unique and foreign-key violations, a multi-row insert with one bad row), through the ADO.NET provider **and**
  through the `DbContext`.

Not in the shared corpus: the wire (`SharpCoreDB.Server`) and linq2db — their own suites cover those paths.

`08-outside-review-2026-12.json` holds the 72 cases of the outside review of 26 December 2026 that already matched
SQLite on both layouts (issue #985); the review's 7 differing cases stay out until their issues (#973–#978) are fixed.

## Current coverage

Views in aggregates/joins/subqueries/CTEs/UNION/nested views and declared column lists; qualified stars over
tables, views, CTEs, derived tables and quoted names; `ON CONFLICT` PK moves, target order, `DO NOTHING`, `DO UPDATE
WHERE` and defaults; `RETURNING` (insert/update/delete, multi-row, expressions, aliases); `UPDATE ... FROM`;
`LIMIT`/`OFFSET` expressions and comma form; CTE materialization hints, recursive CTEs and `WITH` before DML;
window frames and aggregate `FILTER`; an `ORDER BY` inside an aggregate's parentheses (SQLite 3.44:
`group_concat(x, sep ORDER BY k DESC, …)`, issue #949); RIGHT/FULL JOIN; `IS [NOT] DISTINCT FROM`;
`NULLS FIRST/LAST`; `VALUES`
table constructors; compound set operations; `concat`/`concat_ws`/`iif`/`if`/`octet_length`/`hex`/`unhex`/`timediff`;
`INSERT OR REPLACE|IGNORE` and `DEFAULT VALUES`; generated VIRTUAL/STORED columns (including SQLite's shorthand);
`sqlite_master`/`sqlite_schema`, `PRAGMA table_info`/`index_list`/`index_info`/`foreign_key_list` and their
table-valued forms; composite FK actions, `REFERENCES` without a column list, column/table renames and reopen;
quoted identifiers in all quoting styles; strict `Sqlite`-profile INSERT shape and arity errors; SQLite's JSON
functions (`json_extract`, the writers and aggregates, the `->`/`->>` operators) and the table-valued JSON sources
`json_each`/`json_tree` — their eight columns, `$`-paths, the JSONB-offset `id`/`parent`, the two-argument form and
the correlated join, `EXISTS`, `WHERE`, `GROUP BY` and `LEFT JOIN` uses (issue #956). The ANSI SQL:2023 spellings
(`JSON_VALUE`, `JSON_QUERY`, `JSON_EXISTS`, `JSON_OBJECT`/`JSON_ARRAY` with `k VALUE v` and `NULL|ABSENT ON NULL`,
`JSON_ARRAYAGG`/`JSON_OBJECTAGG`, `JSON_TABLE … COLUMNS ( … )` with `NESTED PATH`) answer in the same engine and are
pinned by `SqlJsonAnsiTests` rather than by this SQLite corpus — they are not SQLite syntax (issue #958).

`STRICT` tables and `WITHOUT ROWID` are outside SharpCoreDB's declared profile (see `CONFORMANCE.md`) and are
intentionally not part of the gating corpus. SQL/JSON is `Partial` there since issue #958: SQLite's `json_*`
functions and the `->`/`->>` operators are pinned by this corpus, and the ANSI SQL:2023 spellings by
`SqlJsonAnsiTests`.
