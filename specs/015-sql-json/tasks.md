# Tasks: SQL/JSON in SharpCoreDB (epic #959)

**Feature**: `specs/015-sql-json` | **Created**: 2026-12-26

**Status**: phases 1-8 delivered and closed (2026-12-28). Phase 1 (plan + issues) plus the implementation tasks of
phases 2-8, each owned by a GitHub issue that is now closed; T005 stays unticked (partial - see the close-out at the end).

## Phase 1 — Plan and issues (done, no product code)

- [x] T001 Feasibility check against the engine (scalar dispatch, aggregate registry, FROM-source with correlated
  argument, TEXT storage, live SQLite oracle) and against the two epics waiting on it (#943 T-SQL, #951 EF Core 11).
- [x] T002 Write `specs/015-sql-json/spec.md`, `plan.md`, `tasks.md`, `data-model.md`, `contracts/json-surface.md`,
  `quickstart.md`, `checklists/requirements.md`.
- [x] T003 Open the child issues (#952–#958) and the epic #959; comment on #943 and #951 that their JSON rows unblock
  through this epic.

## Phase 2 — Tier 0: JSON value, JSONPath, core accessors, operators (issue #953, foundation)

- [x] T004 `Services/JsonValue.cs`: parse (strict JSON, error position), serialize (SQLite compact form), the ordered
  object with last-wins lookup, literal-preserving numbers. *(Done inside `Services/JsonSqlFunctions.cs` — parse/serialize
  on `JsonDocument`/`JsonElement`, error position from `JsonException`; no separate file.)*
- [ ] T005 `Services/JsonPath.cs`: compiled path (`$`, `.key`, `"quoted"`, `[n]`, `[#]`, `[#-n]`, `[*]`, `.*`, `**`),
  evaluation returning `Value`/`Missing`/`Error`, bounded per-statement compile cache. *(Path parser + evaluator live in
  `JsonSqlFunctions.cs` with `$`, `.key`, `."quoted"`, `[n]`, `[#-n]`, `[*]`, `.*`; `[#]` parses and selects nothing as
  SQLite's `json_extract` answers NULL for it; `**` and the compile cache are not in tier 0.)*
- [x] T006 `Services/JsonSqlFunctions.cs` on the `SqlFunctions.EvaluateFunction` dispatch: `json_valid`, `json_type`,
  `json_extract`, `json_array_length`, `json_quote`, `json_error_position`. *(Also wired into
  `SqlScalarExpression.InvokeScalarFunction`, `ScalarFunctions` and `SqlFunctionNames` — the three gates a call in a
  FROM-less `SELECT` has to pass.)*
- [x] T007 `->` / `->>` in the expression parser/lexer with SQLite precedence, quote/comment-safe scanning, usable in
  `SELECT`/`WHERE`/`ORDER BY`/`UPDATE SET`/`INSERT VALUES`. *(Precedence 7, the one of `||`; read before the single
  `-` in `PeekBinaryOperator`; evaluated in `EvalBinary`, the path `SqlScalarExpression.EvaluateBinary` shares with
  the AST executor.)*
- [x] T008 `tests/Probes/Sqlite/08-json.json` (>= 20 cases for tier 0), oracle-verified on both layouts incl. error texts;
  red proof (cases fail with `no such function` before); `docs/CHANGELOG.md`. *(Shipped as `09-json.json` — `08-` is
  the outside review's corpus: 35 cases, 24 functions + 11 operators; red run: 70 case failures.)*

## Phase 3 — Tier 1: constructors and mutators (issue #952)

- [x] T009 `json_object`, `json_array`, `json_insert`, `json_replace`, `json_set`, `json_remove`, `json_patch`, `json()`;
  `json()` wrapper semantics for nested writers; SQLite's compact output and key order.
- [x] T010 Oracle cases for every function (NULL, missing path, wrong type, malformed input, RFC 7396 patch cases,
  key order / duplicate keys); red proof; `docs/CHANGELOG.md`.

## Phase 4 — Tier 1b: aggregates and IS JSON (issue #954)

- [x] T011 `json_group_array`, `json_group_object` in the aggregate registry (`EnhancedSqlParser.Select.cs:791/1025`,
  `AstExecutor.Window.cs:294`) with SQLite semantics (NULL element, NULL key, empty group, `json()` wrapper).
- [x] T012 `IS [NOT] JSON [VALUE|SCALAR|ARRAY|OBJECT] [WITH|WITHOUT UNIQUE KEYS]` in the expression parser + evaluator
  (SQL:2023 rules), pinned by ANSI-style tests.
- [x] T013 Oracle cases for the aggregates; red proof; `docs/CHANGELOG.md`.

## Phase 5 — Tier 2: table-valued JSON (issue #956)

- [x] T014 `json_each`/`json_tree` as FROM sources in the schema-pragma mechanism (`SqlParser.SchemaTables.cs:30-60`):
  fixed columns (`key`, `value`, `type`, `atom`, `id`, `parent`, `fullkey`, `path`), literal/parameter/column argument,
  alias, two-argument form.
- [x] T015 Composability: `WHERE`, `ORDER BY`, `GROUP BY`, `LIMIT`, `JOIN`, `EXISTS (SELECT 1 FROM json_each(col) ...)`;
  `NULL` doc -> no rows; malformed -> SQLite's error text.
- [x] T016 Oracle cases (scalar doc, array, nested, correlated over a column, `json_tree` depth, `EXISTS` form);
  red proof; `docs/CHANGELOG.md`.

## Phase 6 — Tier 3a: T-SQL profile JSON (issue #955)

- [x] T017 [US5] `JSON_VALUE`, `JSON_QUERY`, `ISJSON`, `JSON_MODIFY`, `JSON_PATH_EXISTS`, `JSON_CONTAINS` in
  `TsqlSqlFunctions` with SQL Server lax-mode rules and error behaviour.
- [x] T018 [US5] `OPENJSON(expr[, path]) [WITH (col type 'PATH' ...)]` on the FROM-source mechanism of T014.
- [x] T019 [US5] `tests/Probes/Tsql/07-json.json` with SQL Server-verified expectations (`run-tsql-probe.ps1`); refusal
  by name for JSON constructs not implemented (`FOR JSON`); `docs/CHANGELOG.md`.

## Phase 7 — Tier 3b: ANSI SQL:2023 spellings (issue #958)

- [x] T020 [US6] `JSON_VALUE`, `JSON_QUERY`, `JSON_EXISTS`, `JSON_OBJECT`, `JSON_ARRAY` with `RETURNING`, `ON EMPTY`,
  `ON ERROR`, wrapper and `NULL|ABSENT ON NULL` clauses per SQL:2023.
- [x] T021 [US6] `JSON_ARRAYAGG`/`JSON_OBJECTAGG` (aggregate registry, `ORDER BY` inside the aggregate) and
  `JSON_TABLE` (`COLUMNS`, `PATH`, `FOR ORDINALITY`, `EXISTS`, `NESTED PATH`, `EMPTY ON ERROR`).
- [x] T022 [US6] `SqlJsonAnsiTests`; `CONFORMANCE.md:43` row flipped with the pinning class and
  `ConformanceProfileTests` green; `tests/Probes/Sqlite/README.md:61` updated; `docs/CHANGELOG.md`.

## Phase 8 — Tier 4: JSON path indexes and declared type (issue #957), close-out

- [x] T023 [US7] `CREATE JSON INDEX name ON table(col) FOR ('$.path')`: persisted `Kind = JSON` in `PersistedIndexDto`,
  maintained on insert/update/delete, rebuilt on open, reported by `information_schema.indexes` (`index_type = 'JSON'`
  + the path), dropped by `DROP INDEX`, covered by `ALTER INDEX … REBUILD` (#934).
- [x] T024 [US7] Planner use for a predicate on exactly the indexed path (`json_extract`/`->>`/`JSON_VALUE` equality or
  range) — asserted, not inferred; everything else scans.
- [x] T025 [US7] Declared `json`/`JSON` column type: validated `TEXT`, `information_schema.columns.data_type = 'json'`,
  `sqlite_master.sql` round-trip; EF `CreateJsonIndexOperation` referenced from #950.
- [x] T026 [US1-US7] Close-out: `docs/manual/query.md` JSON section, `docs/CHANGELOG.md`, EF matrix rows in
  `specs/014-efcore-11-features/contracts/efcore-11-matrix.md` updated when their tier lands, SC-1..SC-7 measured into
  this file, comment on #943 and #951 with the unblocked rows.

## Close-out (2026-12-28) - SC-1..SC-7 measured

Every child issue is closed (#952-#958, #1029, #1051). This section records the numbers the success criteria name.

| Criterion | Measured |
|---|---|
| SC-1 | The JSON oracle lives in `tests/Probes/Sqlite/09-json.json` (62 cases), `10-json-write.json` (33) and `11-json-aggregates.json` (9) - **104 cases**, every `expected` produced by live SQLite, run on directory and single-file by `SqliteSyntaxOracleTests` (the spec named `08-json.json`; `08-` is the outside review's 72-case corpus). |
| SC-2 | `SqliteSyntaxOracleTests` green on both layouts with the tier 0/1/1b corpora, SQLite's own error text for malformed input where the tier names one. |
| SC-3 | `json_each`/`json_tree`: 27 of the 62 cases in `09-json.json` (correlated over a column, `JOIN`, `WHERE`, `EXISTS`). |
| SC-4 | `tests/Probes/Tsql/07-json.json` - **71 cases**, every expectation from a live SQL Server through `scripts/run-tsql-probe.ps1` (the instance here is SQL Server 2025 RTM-CU3 17.0.4025.3, newer than the spec's 2022); `TsqlJsonProfileScopeTests` keeps the spellings T-SQL-only. |
| SC-5 | `SqlJsonAnsiTests` (17 facts) pins the ANSI spellings; `CONFORMANCE.md` line 43 SQL/JSON = `Partial`; `ConformanceProfileTests` green. |
| SC-6 | `tests/SharpCoreDB.Tests/Schema/JsonPathIndexTests.cs` (9 facts): a `CREATE JSON INDEX` is used for a predicate on exactly its path, stays exact over insert/update/delete/reopen, and a declared `json` column refuses malformed input. |
| SC-7 | Engine suite, the SQLite oracle, the EF Core suite and linq2db were green at the #957 merge; the only persisted-format change is the additive `JSON` index kind; Sonar gate OK. |

**Deliberately not delivered, recorded rather than ticked:**

- **T005** stays unticked: the path parser/evaluator covers `$`, `.key`, `."quoted"`, `[n]`, `[#-n]`, `[*]`, `.*`; the recursive `**` wildcard and the per-statement compile cache are not delivered (no tier needs them; `[#]` parses and selects nothing, like SQLite's `json_extract`).
- T024: the index is used for equality predicates (literal or parameter); a *range* predicate still scans.
- T025: the EF `CreateJsonIndexOperation` half belongs to the EF epic (#950's migration generator), not to this one.
- `JSON_CONTAINS` (#1051) landed after the tier list; `FOR JSON` is refused by name (#1029).
