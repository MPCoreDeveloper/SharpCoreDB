# Feature Specification: SQL/JSON in SharpCoreDB — JSON functions, JSONPath, table-valued JSON, T-SQL/ANSI spellings and JSON path indexes

**Feature Branch**: `[015-sql-json]`

**Created**: 2026-12-26

**Status**: **Plan and issues only — no product code in this delivery** (owner instruction, 2026-12-26). Every
implementation task is an open GitHub issue.

**Input**: User question and instruction: "kunnen we wel SQL/JSON ondersteunen als we dat zouden willen?" /
"maak daarvoor dan ook een plan met epic en issues en/of voeg het toe aan bestaande"

**Related**: epic #959; child issues #953 (tier 0: JSON value + path evaluator, core accessors, `->`/`->>`),
#952 (tier 1: constructors and mutators), #954 (tier 1b: aggregates and `IS JSON`), #956 (tier 2: `json_each`/
`json_tree`), #955 (tier 3a: T-SQL spellings + `OPENJSON`), #958 (tier 3b: ANSI SQL:2023 spellings + the
`CONFORMANCE.md` row), #957 (tier 4: JSON path indexes + declared `json` type).
Feeds: **T-SQL parity** (`specs/013-tsql-parity-indexes-syntax/`, epic #943) and **EF Core 11**
(`specs/014-efcore-11-features/`, epic #951 — its blocked JSON rows).

## 1. Problem statement

SQL/JSON is the one optional package `CONFORMANCE.md` declares **Not supported** (`CONFORMANCE.md:43` — "JSON query
functions (JSON_VALUE, JSON_QUERY, JSON_TABLE, IS JSON)"; `:51` lists it among the declared out-of-scope packages). The
SQLite oracle corpus deliberately leaves it out (`tests/Probes/Sqlite/README.md:61`: "SQL/JSON functions and operators,
`STRICT` tables and `WITHOUT ROWID` are outside SharpCoreDB's declared profile").

None of it exists: 0 hits for `json_*` functions, `JSON_VALUE`/`JSON_QUERY`/`ISJSON`/`JSON_PATH_EXISTS`/`JSON_CONTAINS`,
`json_each`/`json_tree`/`OPENJSON`/`JSON_TABLE`, or the `->` / `->>` operators in `src/SharpCoreDB`. A JSON call
answers `no such function: json_extract` (`Services/SqlFunctionNames.cs:192`).

Two plans already written are waiting on it:

- **EF Core 11** (epic #951): the *blocked* rows — JSON columns / `ToJson()` complex types, `EF.Functions.JsonPathExists`,
  `EF.Functions.JsonContains`, `JSON_CONTAINS` translations, JSON indexes (`HasIndex("Contact.Address.City")`).
- **T-SQL parity** (epic #943): `JSON_VALUE`, `JSON_QUERY`, `ISJSON`, `JSON_MODIFY`, `JSON_PATH_EXISTS`,
  `JSON_CONTAINS`, `OPENJSON` are what a T-SQL client sends.

### 1.1 Why it is buildable (the engine's hooks, checked 2026-12-26)

| Need | Existing hook |
|---|---|
| Scalar functions | one dispatch, `SqlFunctions.EvaluateFunction` (`Services/SqlFunctions.cs:276`), with per-profile plug-ins in the same shape (`SqlDateTimeFunctions`, `UlidSqlFunctions`, `PostgresSqlFunctions`, `TsqlSqlFunctions`) and the public `Interfaces/ICustomFunctionProvider.cs` |
| Aggregates | `group_concat`/`STRING_AGG`/`LISTAGG` are registered in the aggregate regex (`Services/EnhancedSqlParser.Select.cs:791`, `:1025`), the aggregate/window executor (`Services/AstExecutor.Window.cs:294`) and `SqlFunctions.GroupConcat` (`:124`) — new aggregate names join the same lists |
| Table-valued functions | FROM sources with an argument — **including a column of another source** — already exist: `sqlite_master`/`pragma_table_info('t')` (`Services/SqlParser.SchemaTables.cs:30-60`; `FROM sqlite_master m JOIN pragma_table_info(m.name) p` works; dispatch at `Services/SqlParser.DML.cs:638`) |
| Storage | JSON is `TEXT` (SQLite's JSON1 works on text); `DataTypes.cs` has no `Json` member and needs none for tiers 0–3 (the last member is `Vector`) |
| Error model | `SqlFunctionNames.NoSuchFunction` (`:192`) already reports SQLite's `no such function: name` — the red state is visible |
| The measuring stick | the **live SQLite oracle**: `SqliteOracleHarness.RunSqlite` (`tests/SharpCoreDB.Tests/SqliteOracleHarness.cs:70`) runs checked-in cases against real SQLite (JSON1 is built in since 3.38; the pinned package is SQLite 3.55) and compares rows **and** error text (`:161`) on directory and single-file — JSON cases need no new infrastructure |

### 1.2 What is genuinely hard

- **The JSONPath evaluator** (shared by every function and operator): SQLite's path grammar plus the per-profile rules
  (missing path → `NULL` under SQLite and SQL Server lax mode; SQL:2023 clauses differ; malformed input raises the
  profile's error text).
- **Table-valued JSON**: `OPENJSON … WITH (…)` and `JSON_TABLE(… COLUMNS (… PATH …))` add a column-projection grammar
  on top of the FROM-source mechanism, and `NESTED PATH` adds row multiplication.
- **JSON path indexes** (tier 4): a new persisted index kind, maintenance on every write path and planner use for the
  exact path only.

## 2. Tiers and the measurable bar

| Tier | Issue | What it adds | Expected values come from |
|---|---|---|---|
| 0 — foundation | #953 | JSON value model + JSONPath evaluator; `json_valid`, `json_type`, `json_extract`, `json_array_length`, `json_quote`, `json_error_position`; `->` / `->>` | live SQLite |
| 1 — write | #952 | `json_object`, `json_array`, `json_insert`/`json_replace`/`json_set`/`json_remove`, `json_patch`, `json()` | live SQLite |
| 1b — aggregate + predicate | #954 | `json_group_array`, `json_group_object`; `IS [NOT] JSON [VALUE|SCALAR|ARRAY|OBJECT] [WITH|WITHOUT UNIQUE KEYS]` | live SQLite; ANSI tests |
| 2 — table-valued | #956 | `json_each`, `json_tree` as FROM sources (correlated argument, `EXISTS (...)`) | live SQLite |
| 3a — T-SQL profile | #955 | `JSON_VALUE`, `JSON_QUERY`, `ISJSON`, `JSON_MODIFY`, `JSON_PATH_EXISTS`, `JSON_CONTAINS`, `OPENJSON` | SQL Server 2022 |
| 3b — ANSI SQL:2023 | #958 | `JSON_VALUE`/`JSON_QUERY`/`JSON_EXISTS`/`JSON_TABLE`, `JSON_OBJECT`/`JSON_ARRAY`, `JSON_ARRAYAGG`/`JSON_OBJECTAGG`; the `CONFORMANCE.md` row | pinned ANSI tests |
| 4 — indexes + type | #957 | `CREATE JSON INDEX … FOR ('$.path')`, index usage for the exact path, declared `json` column type, EF migration operation | SQLite/oracle for the SQLite spelling, tests for the T-SQL spelling |

Measurable success criteria:

- **SC-1** `tests/Probes/Sqlite/08-json.json` has **≥ 60** cases, every `expected` produced by live SQLite, run on
  directory **and** single-file.
- **SC-2** Under `Native`/`Sqlite` the full SQLite JSON1 set of tiers 0/1/1b exists and matches the oracle — rows and
  error texts for malformed input.
- **SC-3** `json_each`/`json_tree` correlate to an outer row, compose with `JOIN`/`WHERE`/`EXISTS` and match SQLite.
- **SC-4** Under `TSql` the spellings of tier 3a return SQL Server 2022's values (probe cases verified through
  `scripts/run-tsql-probe.ps1`).
- **SC-5** The ANSI spellings are pinned by `SqlJsonAnsiTests`; `CONFORMANCE.md`'s SQL/JSON row moves off *Not
  supported* (`Partial`, or `Supported` once `JSON_TABLE` nested paths land) and `ConformanceProfileTests` is green.
- **SC-6** Tier 4: a `CREATE JSON INDEX` is used by a predicate on exactly its path (asserted), stays exact over
  insert/update/delete/reopen, and a declared `json` column refuses malformed input.
- **SC-7** No regression: engine suite, the 88-case SQLite oracle, EF Core suite (180 tests), linq2db; no
  persisted-format break beyond the additive `JSON` index kind; Sonar gate green.

## 3. Decisions (open questions resolved)

| # | Question | Decision |
|---|---|---|
| D1 | Does JSON need a new type? | No. JSON is `TEXT` (SQLite's JSON1 works on text). No `DataType` until tier 4's **declared** `json`/`JSON` column type, which is validated `TEXT`. |
| D2 | One JSON implementation or one per dialect? | One JSON value model and one JSONPath evaluator shared by every function, operator and profile; **each profile applies its own semantics** — SQLite JSON1 under `Native`/`Sqlite`, SQL Server lax mode under `TSql`, SQL:2023 clause rules for the ANSI spellings. Never a blended best-effort. |
| D3 | Where do expected values come from? | From the engine that owns the spelling: live SQLite (`SqliteOracleHarness`, JSON1 in the pinned 3.55) for SQLite spellings, SQL Server 2022 (`scripts/run-tsql-probe.ps1`) for T-SQL spellings, pinned ANSI tests for the SQL:2023 clauses. Never hand-written. |
| D4 | Where do the functions live? | `Services/JsonSqlFunctions.cs` behind the existing `SqlFunctions.EvaluateFunction` dispatch (`:276`), the `SqlDateTimeFunctions` pattern. No new `ICustomFunctionProvider` requirement. |
| D5 | Aggregates? | Through the existing aggregate registry: `json_group_array`/`json_group_object` are the SQLite spellings, `JSON_ARRAYAGG`/`JSON_OBJECTAGG` the ANSI ones. T-SQL has none of these (it uses `FOR JSON`, out of scope). |
| D6 | How are table-valued functions built? | On the FROM-source mechanism the schema pragmas already use (`SqlParser.SchemaTables.cs:30-60`), including the correlated argument. `OPENJSON … WITH` and `JSON_TABLE … COLUMNS` add a column-projection grammar on top. |
| D7 | What does tier 4 index? | `CREATE JSON INDEX … FOR ('$.path')` first (the SQL Server 2025 / EF Core 11 spelling). An index answers only a predicate on **exactly** its path; everything else scans. SQLite expression indexes are optional in that issue. |
| D8 | What happens when something is not supported in the active profile? | It is refused **by name** (spec 010 §4.2); malformed JSON raises the profile's error text; a missing path is `NULL` where that profile says so and an error where it says so. Nothing silently "close enough". |
| D9 | How does this unblock the other epics? | Only through this epic: tiers 0–1b unblock `ToJson()` complex types and `EF.Functions.JsonPathExists` (#951), tier 2 unblocks `Contains` over JSON collections, tier 4 unblocks JSON indexes; the T-SQL spellings of tier 3a belong to the T-SQL profile of #943. `FOR JSON`/`FOR XML` stays out of scope. |

## 4. Functional requirements

### FR-1 — Tier 0: JSON value, JSONPath, core accessors, `->`/`->>` (issue #953)

One JSON value model (ordered object with last-wins lookup, literal-preserving numbers, compact SQLite serialization)
and one JSONPath evaluator (`$`, `.key`, quoted keys, `[n]`, `[#]`, `[#-n]`, `[*]`, `.*`, `**`) returning
`Value`/`Missing`/`Error`. Functions `json_valid(x[, flags])`, `json_type(x[, path])`, `json_extract(x, path, ...)`,
`json_array_length(x[, path])`, `json_quote(x)`, `json_error_position(x)`, plus the operators `->` (JSON text) and
`->>` (SQL value) with SQLite precedence, quote/comment-safe scanning, usable in `SELECT`/`WHERE`/`ORDER BY`/
`UPDATE SET`/`INSERT VALUES`. Malformed documents raise SQLite's error text; a `NULL` document yields `NULL`.

### FR-2 — Tier 1: constructors and mutators (issue #952)

`json_object`, `json_array`, `json_insert`, `json_replace`, `json_set`, `json_remove`, `json_patch` (RFC 7396) and
`json()` (validate + minify + mark as JSON so a nested writer emits it verbatim). SQLite's rules: even argument count for
`json_object`, compact output, key order, duplicate-key handling, missing-path no-op for `json_remove`, `NULL` in → `NULL`
out.

### FR-3 — Tier 1b: aggregates and `IS JSON` (issue #954)

`json_group_array(x)` and `json_group_object(k, v)` through the existing aggregate registry with SQLite's semantics
(empty group → `[]`/`{}`, SQL `NULL` → JSON `null` in the array, `NULL` key rows skipped in the object, `json()`
wrappers verbatim, `GROUP BY` and ungrouped use, expressions not only bare columns). `IS [NOT] JSON [VALUE|SCALAR|ARRAY|
OBJECT] [WITH|WITHOUT UNIQUE KEYS]` per SQL:2023 (`''` is not JSON; `WITH UNIQUE KEYS` checks every level).

### FR-4 — Tier 2: table-valued JSON (issue #956)

`json_each(doc[, path])` and `json_tree(doc[, path])` as FROM sources with the eight SQLite columns
(`key`, `value`, `type`, `atom`, `id`, `parent`, `fullkey`, `path`), an argument that is a literal, a parameter or a
**column of another source**, an optional alias and the two-argument form. Composable with `WHERE`, `ORDER BY`,
`GROUP BY`, `LIMIT`, `JOIN` and `EXISTS (SELECT 1 FROM json_each(col) WHERE ...)`; `NULL` document → no rows; malformed
→ SQLite's error text.

### FR-5 — Tier 3a: T-SQL profile JSON (issue #955)

Under `SqlDialectKind.TSql`: `JSON_VALUE`, `JSON_QUERY`, `ISJSON`, `JSON_MODIFY`, `JSON_PATH_EXISTS`, `JSON_CONTAINS`
and `OPENJSON [WITH (col type 'PATH' ...)]`, with SQL Server's lax-mode rules (missing → `NULL`, wrong type or
malformed path → error, `ISJSON(NULL)` → `NULL`), on the shared value + path evaluator. Expectations come from a live
SQL Server 2022 run (`scripts/run-tsql-probe.ps1`, `tests/Probes/Tsql/07-json.json`). Constructs the profile does not
implement (`FOR JSON`) are refused by name; the other profiles keep these spellings invalid.

### FR-6 — Tier 3b: ANSI SQL:2023 spellings and the conformance row (issue #958)

`JSON_VALUE`/`JSON_QUERY`/`JSON_EXISTS` with their clauses (`RETURNING`, `ON EMPTY`, `ON ERROR`, `WITH/WITHOUT
[ARRAY] WRAPPER`), `JSON_OBJECT`/`JSON_ARRAY`, `JSON_ARRAYAGG`/`JSON_OBJECTAGG` (with `ORDER BY` inside the aggregate)
and `JSON_TABLE` (`COLUMNS`, `PATH`, `FOR ORDINALITY`, `EXISTS`, `NESTED PATH`, `EMPTY ON ERROR` default). Pinned by
`SqlJsonAnsiTests`; `CONFORMANCE.md:43` moves off *Not supported* with that class in the *Pinned by* column so
`ConformanceProfileTests` gates it; `tests/Probes/Sqlite/README.md:61` no longer excludes SQL/JSON.

### FR-7 — Tier 4: JSON path indexes and the declared `json` type (issue #957)

`CREATE JSON INDEX name ON table(col) FOR ('$.path')` as an additive persisted index kind (`JSON`), maintained on
insert/update/delete, rebuilt on open, reported by `information_schema.indexes`; used by the planner only for a
predicate on exactly the indexed path. A declared `json`/`JSON` column type stored as validated `TEXT`, reported as
`json`; the EF migration operation for JSON indexes is provided for #950. No format break for existing databases.

### FR-8 — No regression and process (every issue)

No new `DataType` before tier 4; no persisted-format break (the `JSON` kind is additive); both storage layouts; every
expectation oracle- or probe-verified, never hand-written; a construct unsupported in the active profile is refused by
name (spec 010 §4.2); the 88-case SQLite oracle, engine suite, EF Core suite (180 tests) and linq2db stay green; Sonar
gate green; an English `docs/CHANGELOG.md` entry per issue.

## 5. User scenarios

### US1 — read JSON in SQL (Priority: P1)

`SELECT json_extract('{"a":{"b":[1,2]}}', '$.a.b[1]')` → `2`; `SELECT doc ->> '$.status' FROM orders WHERE doc -> '$.tags'`
— the SQLite spellings return exactly what live SQLite returns, on directory and single-file, including the error text
for malformed JSON.

### US2 — build and patch JSON (Priority: P1)

`SELECT json_object('id', id, 'tags', json_array('x', 'y'))` → `{"id":1,"tags":["x","y"]}`;
`UPDATE t SET doc = json_set(doc, '$.status', 'done')`; `json_patch(doc, '{"a":null}')` removes `a` (RFC 7396).

### US3 — aggregate JSON (Priority: P2)

`SELECT json_group_array(name) FROM t` → `[]` over no rows, `[null,…]` with a NULL, matching SQLite;
`SELECT '{"a":1}' IS JSON` → 1, `'{"a":1,"a":2}' IS JSON WITH UNIQUE KEYS` → 0.

### US4 — query inside a JSON document (Priority: P2)

`SELECT t.id FROM t WHERE EXISTS (SELECT 1 FROM json_each(t.tags) WHERE value = 'x')`;
`SELECT key, value, type FROM json_each('{"a":1,"b":[2,3]}')` — SQLite's rows, correlated to the outer row.

### US5 — a T-SQL client sends SQL Server JSON (Priority: P1)

Under `TSql`: `JSON_VALUE('{"a":1}', '$.a')` → `1`; `ISJSON('x')` → 0; `JSON_PATH_EXISTS(doc, '$.a')` → 1/0;
`JSON_MODIFY(doc, '$.a', NULL)` deletes; `SELECT * FROM OPENJSON(doc) WITH (id int '$.id')` — all equal to what SQL
Server 2022 returns in the probe run.

### US6 — the standard spellings (Priority: P3)

`JSON_VALUE('{"a":1}', '$.a' RETURNING INT)`; `JSON_EXISTS('{"a":1}', '$.a')`;
`JSON_ARRAYAGG(x ORDER BY x DESC)`; `JSON_TABLE('{"items":[{"id":1},{"id":2}]}', '$.items[*]' COLUMNS (id INT PATH
'$.id'))` → rows (1, 2) — pinned by `SqlJsonAnsiTests`, and `CONFORMANCE.md` no longer says *Not supported*.

### US7 — index a JSON path (Priority: P2)

`CREATE JSON INDEX ix ON t(doc) FOR ('$.a.b')`; `SELECT … WHERE json_extract(doc, '$.a.b') = 42` uses the index
(asserted), other paths scan; the index stays exact across insert/update/delete/reopen.

## 6. Non-goals

PostgreSQL `jsonb` binary format and its operators (`@>`, `#>`, `#>>`, GIN opclasses); SQL Server `FOR JSON` / `FOR XML`
output shaping; JSON Schema validation; JSON Patch beyond RFC 7396; full-text search over JSON; JSON path indexes over
computed expressions beyond the decided spelling; any EF Core provider change (that is epic #951 — this epic only makes
the engine capable); a `DataType` for JSON before tier 4.

## 7. Phases and issue mapping

| Phase | Issue | Content | Blocks |
|---|---|---|---|
| 0 | epic #959 | this spec, plan, tasks, data-model, contract, quickstart, checklist | — |
| 1 | #953 | JSON value + JSONPath evaluator; core accessors; `->` / `->>`; `08-json.json` | every other tier |
| 2 | #952 | constructors and mutators (`json_object`, `json_array`, `json_set` family, `json_patch`, `json()`) | #958 (uses `JSON_OBJECT`-style writing) |
| 3 | #954 | `json_group_array`/`json_group_object`, `IS JSON` | #958 (`JSON_ARRAYAGG`/`JSON_OBJECTAGG` reuse the registry) |
| 4 | #956 | `json_each`/`json_tree` as FROM sources | #955 (`OPENJSON`), #958 (`JSON_TABLE`) |
| 5 | #955 | T-SQL profile JSON spellings + `OPENJSON` | feeds #943 |
| 6 | #958 | ANSI SQL:2023 spellings + the `CONFORMANCE.md` row | — |
| 7 | #957 | `CREATE JSON INDEX … FOR ('$.path')`, index usage, declared `json` type, EF migration operation | feeds #950 / #951 |
| 8 | epic #959 | close-out: `docs/manual/query.md`, README updates, SC-1..SC-7 measured, comments on #943 and #951 | — |

## 8. Acceptance tests

| Class (new unless stated) | Issue | What it pins |
|---|---|---|
| `SqliteSyntaxOracleTests` + `tests/Probes/Sqlite/08-json.json` (existing class, new corpus file) | #953, #952, #954, #956 | every SQLite JSON1 case against live SQLite, rows **and** error texts, directory and single-file |
| `SqlJsonCoreTests` | #953, #952 | the value model and the path evaluator directly (missing vs malformed, `[#]`/`[#-n]`, `->` vs `->>`, `json()` wrapper, literal-preserving numbers, key order) |
| `SqlJsonAggregateTests` | #954 | `json_group_array`/`json_group_object` (empty group, NULL element, NULL key, `GROUP BY`) and `IS JSON` clauses |
| `SqlJsonTableValuedTests` | #956 | `json_each`/`json_tree` rows, correlated argument, `JOIN`/`WHERE`/`EXISTS` composition, `NULL` doc |
| `TsqlDifferentialProbeTests` + `tests/Probes/Tsql/07-json.json` | #955 | the T-SQL JSON spellings and `OPENJSON`, SQL Server 2022-verified |
| `SqlJsonAnsiTests` | #958 | the SQL:2023 clauses and `JSON_TABLE`; the pinning class in the `CONFORMANCE.md` row |
| `JsonIndexTests` | #957 | `CREATE JSON INDEX`, index used vs scan (asserted), maintenance over insert/update/delete/reopen, `information_schema.indexes`, declared `json` type validation |
| `ConformanceProfileTests` (existing) | #958 | the SQL/JSON row keeps its status and its pinning class |
| `EfCore11CompatibilityTests`, EF Core suite (180), engine suite, `SqliteSyntaxOracleTests` (88 + JSON) | all | no regression |

## 9. Risks

- **Semantics per profile.** SQLite, SQL Server (lax) and SQL:2023 disagree on missing paths, wrong types and malformed
  input. Mitigation: one evaluator with a result kind (D2), each profile maps it to its own answer, and the answer is
  always an oracle row or a probe row — never a judgement call.
- **JSONPath surface creep.** SQL:2023 path expressions go far beyond SQLite's (filters, methods, `lax`/`strict`). The
  spec scopes the evaluator to the path forms the three spellings actually need (`contracts/json-surface.md`) and lists
  the rest as non-goals; an unsupported path form is refused by name.
- **`JSON_TABLE` grammar.** `COLUMNS (...)` with `NESTED PATH` is the largest parser addition and brings row
  multiplication. Mitigation: it ships last in #958, after the FROM-source mechanism is proven on `json_each` (#956).
- **Performance.** Parsing per row could dominate a query. Mitigation: path compiles once per statement (bounded cache),
  document parse once per row, no regex on the hot path; allocation canaries stay in the default run.
- **Tier 4 format addition.** A new `JSON` index kind touches `PersistedIndexDto` and the catalogue. Mitigation: additive
  only (older files deserialize unchanged), rebuild-on-open like every index, and the reopen round-trip matrix stays
  green.
- **Scope drift into EF Core or T-SQL plans.** This epic makes the engine capable; the provider work stays in #951 and
  the T-SQL syntax work in #943. Mitigation: §6 excludes both, and the two epics carry comments pointing here.

## 10. References

- Epic #959; child issues #953, #952, #954, #956, #955, #958, #957.
- Consumers: `specs/013-tsql-parity-indexes-syntax/` (epic #943), `specs/014-efcore-11-features/` (epic #951, the blocked
  JSON rows in `contracts/efcore-11-matrix.md`).
- `CONFORMANCE.md:43/51` (SQL/JSON row), `tests/Probes/Sqlite/README.md:61`.
- Engine hooks: `src/SharpCoreDB/Services/SqlFunctions.cs:276`, `SqlFunctionNames.cs:192`, `SqlDateTimeFunctions.cs`,
  `UlidSqlFunctions.cs`, `PostgresSqlFunctions.cs`, `TsqlSqlFunctions.cs:20-22`, `EnhancedSqlParser.Select.cs:791/1025`,
  `AstExecutor.Window.cs:294`, `SqlParser.SchemaTables.cs:30-60`, `SqlParser.DML.cs:638`,
  `Interfaces/ICustomFunctionProvider.cs`, `DataTypes.cs`.
- Oracle and probes: `tests/SharpCoreDB.Tests/SqliteOracleHarness.cs:70/161`, `tests/Probes/Sqlite/*.json`,
  `tests/SharpCoreDB.Tests/TsqlDifferentialProbeTests.cs`, `scripts/run-tsql-probe.ps1`.
- `AGENTS.md`, `.clinerules/40-definition-of-done.md`, `.specify/memory/constitution.md`.





