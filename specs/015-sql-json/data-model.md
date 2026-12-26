# Data model — SQL/JSON (epic #959)

Nothing persisted in tiers 0–3. Tier 4 adds one additive index kind and one declared column type.

## 1. JSON value (`Services/JsonValue.cs`, internal, #953)

| Kind | Carries | Notes |
|---|---|---|
| Object | ordered `(string key, JsonValue value)` list | duplicate keys kept as written; lookups return the *last* value for a key as SQLite's path evaluation does |
| Array | `List<JsonValue>` | |
| String | string | |
| Number | the **literal text** + parsed value | `1.0`, `1e2`, `-0` round-trip as written |
| True / False / Null | — | `null` is a JSON value, distinct from SQL `NULL` |

Parse errors carry the byte position (`json_error_position`) and the message the profile reports (SQLite's text for
SQLite spellings, SQL Server's for the T-SQL spellings).

Serialization: SQLite's compact form — no whitespace outside strings, non-ASCII kept, `\"`, `\\`, `\b`, `\f`, `\n`,
`\r`, `\t` and control characters escaped as `\u00XX`.

## 2. JSON path (`Services/JsonPath.cs`, internal, #953)

| Step | Meaning |
|---|---|
| `$` | root |
| `.key` / `."quoted key"` / `.'key'` | object member |
| `[n]` | array element (`n >= 0`), negative index from the end where the profile allows it |
| `[#]` / `[#-n]` | array length / length-relative index (SQLite) |
| `[*]`, `.*` | wildcard |
| `**` | recursive descent (SQLite `json_tree` only) |

Evaluation returns a **result kind**: `Value`, `Missing`, `Error(message, position)` — the profile maps it (SQLite:
`json_extract` missing → SQL `NULL`, malformed → error; SQL Server lax: missing → `NULL`; SQL:2023: `ON EMPTY` /
`ON ERROR` clause in force). One compiled path is shared per statement (a small path → compiled cache).

## 3. Function tables per profile

| Profile | Scope | Where the expectations come from |
|---|---|---|
| `Native` / `Sqlite` | SQLite JSON1: `json_valid`, `json_type`, `json_extract`, `json_array_length`, `json_quote`, `json_error_position`, `json_object`, `json_array`, `json_insert`, `json_replace`, `json_set`, `json_remove`, `json_patch`, `json()`, `json_group_array`, `json_group_object`, `json_each`, `json_tree`, `->`, `->>` | live SQLite (`SqliteOracleHarness`, `tests/Probes/Sqlite/08-json.json`) |
| `TSql` | `JSON_VALUE`, `JSON_QUERY`, `ISJSON`, `JSON_MODIFY`, `JSON_PATH_EXISTS`, `JSON_CONTAINS`, `OPENJSON` (+ `WITH`) | SQL Server 2022 (`scripts/run-tsql-probe.ps1`, `tests/Probes/Tsql/07-json.json`) |
| ANSI spellings (`Native`) | `JSON_VALUE`/`JSON_QUERY`/`JSON_EXISTS`/`JSON_TABLE`, `JSON_OBJECT`/`JSON_ARRAY`, `JSON_ARRAYAGG`/`JSON_OBJECTAGG`, `IS JSON` | pinned tests (`SqlJsonAnsiTests`), `CONFORMANCE.md` row |

## 4. FROM-source rows (#956, #955, #958)

| Source | Columns |
|---|---|
| `json_each(doc[, path])` / `json_tree(doc[, path])` | `key`, `value`, `type`, `atom`, `id`, `parent`, `fullkey`, `path` |
| `OPENJSON(expr[, path])` | default `key`, `value`, `type`; `WITH (col type 'PATH' ...)` projects typed columns |
| `JSON_TABLE(doc, path COLUMNS (...))` | the declared columns: `PATH`, `FOR ORDINALITY`, `EXISTS`, `NESTED PATH` |

The argument may be a literal, a parameter or a **column of another source** (`FROM t JOIN json_each(t.doc) j`), the
same shape `FROM sqlite_master m JOIN pragma_table_info(m.name) p` already uses.

## 5. Tier 4 — persisted additions (#957)

| Addition | Shape |
|---|---|
| `PersistedIndexDto.Kind` | a fourth value `JSON` (beside `HASH`, `BTREE`, `VECTOR`) — additive, old files deserialize unchanged |
| the indexed path | carried in the definition (a `JsonPath`/`FilterExpression`-style optional field, decided in the issue) and in `information_schema.indexes.index_type = 'JSON'` + a path column |
| declared column type | `json`/`JSON` in DDL → stored as `TEXT`, validated on write, reported as `json` in `information_schema.columns.data_type` |
