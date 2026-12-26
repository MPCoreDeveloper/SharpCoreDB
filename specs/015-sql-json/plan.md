# Implementation Plan: SQL/JSON in SharpCoreDB (epic #959)

**Feature**: `specs/015-sql-json/spec.md` | **Created**: 2026-12-26

**Delivery rule**: executed **issue by issue, tier by tier** (#953 → #952/#954 → #956/#955 → #958 → #957); each child has
its own red proof, tests and CHANGELOG entry. No product code was written with this plan.

## Technical context

- **Stack**: C# 15 / `net11.0`; xunit.v3 through the Microsoft.Testing.Platform executable
  (`tests/SharpCoreDB.Tests/bin/Release/net11.0/SharpCoreDB.Tests.exe -filterVSTest 'FullyQualifiedName~<class>'`).
- **Area**: `src/SharpCoreDB/Services` (new `JsonSqlFunctions.cs`, `JsonPath.cs`, `JsonValue.cs`; `SqlFunctions.cs`,
  `SqlScalarExpression.cs`, `EnhancedSqlParser.Select.cs`, `AstExecutor.Window.cs`, `SqlParser.SchemaTables.cs`,
  `SqlParser.DML.cs`, `TsqlSqlFunctions.cs`, `SqlErrors.cs`), `Database/DatabaseCatalogDto.cs` (tier 4 index kind),
  `DataStructures/IndexCatalog.cs`, `tests/Probes/Sqlite/08-json.json`, `tests/Probes/Tsql/07-json.json`,
  `CONFORMANCE.md`, `docs/manual/query.md`, `docs/CHANGELOG.md`.
- **Constraints**: no new `DataType` before tier 4 (JSON is `TEXT`); no persisted-format break (the `JSON` index kind
  is additive); both storage layouts; existing SQLite oracle (88 cases), engine suite and EF suite stay green; no
  allocation on the hot path (a path parses once per statement, a document once per row).

## Design

### 1. One JSON value model and one JSONPath evaluator (#953, `Services/JsonValue.cs`, `Services/JsonPath.cs`)

- `JsonValue` — the DOM used by every function: object (ordered key/value list), array, string, number (keep the
  literal text so `1.0`/`1e2` round-trip as SQLite does), `true`/`false`, `null`. Parsing is strict JSON (no trailing
  commas, no comments, UTF-8), and the parse error carries the byte position SQLite reports in `json_error_position`.
- `JsonPath` — the compiled path: root `$`, `.key`, `"quoted key"`, `[n]`, `[#-n]`, `[#]`, `[*]`, `.*`, `**` (SQLite
  `json_tree` only). One parser, one evaluator, with a result kind (value / missing / error) so each profile maps it to
  its own answer: SQLite `json_extract` → value or SQL `NULL`; SQL Server lax mode → `NULL`; SQL:2023 `JSON_VALUE` →
  the clause in force (`NULL`/`ERROR`/`DEFAULT` `ON EMPTY`/`ON ERROR`).
- Serialization is SQLite's compact form (`{"a":1}`, no whitespace, non-ASCII kept, control characters escaped) so
  `json_object`/`json_set` results compare byte-for-byte with the oracle.
- A bounded per-statement path cache (path text → compiled path) keeps the hot path allocation-free; the compile itself
  is a single pass with no regex.

### 2. Scalar functions and the `->` / `->>` operators (#953, #952)

- `Services/JsonSqlFunctions.cs` follows `Services/SqlDateTimeFunctions.cs` (internal static, `IsJsonFunction(name)` /
  `Evaluate(name, arguments)`), routed from `SqlFunctions.EvaluateFunction` before the custom-provider fallback.
- Tier 0: `json_valid(x[, flags])`, `json_type(x[, path])`, `json_extract(x, path, ...)`, `json_array_length(x[, path])`,
  `json_quote(x)`, `json_error_position(x)`.
- Tier 1: `json_object`, `json_array`, `json_insert`, `json_replace`, `json_set`, `json_remove`, `json_patch`, `json(x)`.
  `json(x)` marks its result as *JSON text* so a nested call inside `json_object`/`json_array` is emitted verbatim
  (SQLite's wrapper rule).
- Operators `->` and `->>` in the expression parser/lexer (`SqlScalarExpression.cs`): both take (`doc`, `path`); `->`
  returns JSON text (including for scalars, as SQLite does), `->>` returns the SQL value. Precedence: as SQLite's
  (higher than comparison, lower than unary), left-associative; the tokenizer must not break `->` inside string
  literals or comments.
- Every case lands in `tests/Probes/Sqlite/08-json.json` and is compared against live SQLite on both layouts,
  including the malformed-input error text.

### 3. Aggregates and the `IS JSON` predicate (#954)

- `json_group_array(x)` and `json_group_object(k, v)` join the aggregate lists (`EnhancedSqlParser.Select.cs:791/1025`,
  `AstExecutor.Window.cs:294`) with SQLite's semantics (NULL → JSON `null` in the array; NULL key skipped in the
  object; empty group → `[]`/`{}`; `json()` wrappers verbatim).
- `IS [NOT] JSON [VALUE|SCALAR|ARRAY|OBJECT] [WITH|WITHOUT UNIQUE KEYS]`: parsed next to `IS [NOT] NULL` in the
  expression parser and evaluated over `JsonValue` (an empty string is not JSON; `WITH UNIQUE KEYS` checks every level).

### 4. Table-valued JSON (#956, #955, #958)

- `json_each`/`json_tree` register in the FROM-source mechanism of `Services/SqlParser.SchemaTables.cs:30-60`: a fixed
  column list (`key`, `value`, `type`, `atom`, `id`, `parent`, `fullkey`, `path`), an argument that may be a column of
  another source, optional alias, the two-argument form (`json_each(doc, '$.items')`), composability with
  `WHERE`/`JOIN`/`EXISTS`/`GROUP BY`/`LIMIT`.
- `OPENJSON(expr[, path]) [WITH (col type 'PATH' ...)]` (#955) and `JSON_TABLE(doc, path COLUMNS (...))` (#958) add a
  column-projection grammar on top: `PATH`, `FOR ORDINALITY`, `EXISTS`, `NESTED PATH` (row multiplication), `EMPTY ON
  ERROR` default for `JSON_TABLE`.
- `json_tree` emits the root row and descends; `json_each` the top level only; `json_each(NULL)` yields no rows.

### 5. T-SQL profile JSON (#955)

- `JSON_VALUE`, `JSON_QUERY`, `ISJSON`, `JSON_MODIFY`, `JSON_PATH_EXISTS`, `JSON_CONTAINS` join
  `TsqlSqlFunctions.IsTsqlFunction`/`Evaluate` (`TsqlSqlFunctions.cs:20-22`) on top of the shared value + path
  evaluator, with SQL Server's lax-mode rules (missing -> `NULL`, wrong type / malformed path -> error, `ISJSON(NULL)`
  -> `NULL`).
- `OPENJSON` reuses the FROM-source mechanism of §4; `WITH (...)` projects typed columns via `PATH`.
- Expectations come from a live SQL Server 2022 run through `scripts/run-tsql-probe.ps1` (spec 013 D2/D12); the probe
  harness of #935 (both layouts, expected errors) is the home of `tests/Probes/Tsql/07-json.json`.

### 6. ANSI SQL:2023 spellings (#958)

- `JSON_VALUE`, `JSON_QUERY`, `JSON_EXISTS`, `JSON_OBJECT`, `JSON_ARRAY` with the standard clauses (`RETURNING`,
  `ON EMPTY`, `ON ERROR`, `WITH/WITHOUT [ARRAY] WRAPPER`, `NULL|ABSENT ON NULL`); `JSON_ARRAYAGG`/`JSON_OBJECTAGG` in
  the aggregate registry with `ORDER BY` inside the aggregate; `JSON_TABLE` per §4.
- `CONFORMANCE.md:43` moves from `Not supported` to `Partial` (then `Supported` once `JSON_TABLE` nested paths land)
  and gains `SqlJsonAnsiTests` in the *Pinned by* column — `ConformanceProfileTests.cs:57` lets a `Not supported` row
  go unpinned, so that is what makes the gate real. `tests/Probes/Sqlite/README.md:61` is rewritten too.

### 7. JSON path indexes and the declared `json` type (#957)

- A fourth persisted index `Kind = JSON` in `PersistedIndexDto` (beside `HASH`, `BTREE`, `VECTOR`), carrying the indexed
  path; created by `CREATE JSON INDEX name ON table(col) FOR ('$.path')`, maintained on every write path, rebuilt on
  open, reported by `information_schema.indexes` (`index_type = 'JSON'`), dropped by `DROP INDEX`, covered by
  `ALTER INDEX … REBUILD` (#934).
- The planner uses the index only for a predicate on **exactly** its path (`json_extract(col, '$.p') = @v`,
  `col ->> '$.p' = @v`, `JSON_VALUE(col, '$.p') = @v`); anything else scans — never a wrong answer.
- A declared `json`/`JSON` column type is stored as `TEXT`, validated on write, reported as `json` in
  `information_schema.columns.data_type`, and round-trips `sqlite_master.sql`.
- The EF migration operation (`CreateJsonIndexOperation` in `SharpCoreDBMigrationsSqlGenerator`) is referenced from
  #950 so `HasIndex("Contact.Address.City")` over a `ToJson()` complex type becomes emittable.

## Constitution check

| Principle | How it is satisfied |
|---|---|
| I. Security & durability | No storage/WAL/encryption/reopen guarantee touched; JSON is `TEXT`; the new index kind is derived data rebuilt on open, like every other index. |
| II. SQLite compatibility floor | The SQLite JSON1 surface is added with live-SQLite-verified rows **and** error texts; nothing removed; the oracle corpus grows from 88 cases. |
| III. Measured performance | A path compiles once per statement (bounded cache), a document parses once per row; no regex on the hot path; allocation canaries stay in the default run. |
| IV. Verified quality | Every case is an oracle case or a SQL Server-verified probe case; red proofs recorded; suites re-run. |
| V. Optional, modular | Tier 4's `json` type and JSON index are opt-in; no package/version change; tiers 0–3 add functions only. |

## Complexity tracking

- The shared JSONPath evaluator is the riskiest piece; every function and operator calls it, so its result kind
  (`Value`/`Missing`/`Error`) is the contract (data-model §2) and its tests come first (#953).
- `JSON_TABLE`'s column grammar and `NESTED PATH` row multiplication are the broadest parser work; they stay in #958,
  after the FROM-source mechanism has proven itself on `json_each` (#956).
- Tier 4 touches write paths and the planner; it comes last and carries the only format addition.

## Phase 0 — research (resolved)

- Feasibility check of 2026-12-26: every hook exists (scalar dispatch, aggregate registry, FROM-source with correlated
  argument, TEXT storage, live SQLite oracle). No new infrastructure is needed for tiers 0–3.
- `json_error_position`, `->` vs `->>`, `json()` wrapper semantics, `[#]`/`[#-n]`, NULL vs JSON `null` and the
  malformed-input messages are all **SQLite-defined** — the oracle produces them; the spec does not guess them.
- SQL Server lax mode differs from SQLite on missing paths and wrong types; that is exactly why each profile keeps its
  own semantics (D2) instead of one blended behaviour.
- EF Core's JSON translations (SQLite: `json_extract`, `json_each`, `json_group_array`, `json_type`, `json_valid`, `->`,
  `->>`; SQL Server: `JSON_VALUE`, `JSON_QUERY`, `JSON_PATH_EXISTS`, `JSON_CONTAINS`, `OPENJSON`) are the concrete
  consumer list that decides tier scope.

## Phase 1 — artifacts

- `data-model.md`: JSON value model, path AST, per-profile function tables, FROM-source row shapes, tier-4 additions.
- `contracts/json-surface.md`: the SQL contract per profile.
- `quickstart.md`: the oracle and probe commands, a manual walk-through.
- `tasks.md`: T001–T026 mapped to #952–#958.
- `checklists/requirements.md`: the spec-kit quality checklist.


