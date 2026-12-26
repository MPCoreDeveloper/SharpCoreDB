# Contract — SQL/JSON surface (epic #959)

What a statement may send, per profile, and which engine produces the expected answer. `Native` and `Sqlite` speak
SQLite's JSON1; `TSql` speaks SQL Server's JSON; the ANSI spellings are pinned by tests.

## Tier 0 — accessors and operators (issue #953)

| Construct | SQLite (`Native`/`Sqlite`) | `TSql` |
|---|---|---|
| `json_valid(x[, flags])` | 1/0; flags per SQLite (1..15) | — (`ISJSON` instead) |
| `json_type(x[, path])` | `null`, `true`, `false`, `integer`, `real`, `text`, `array`, `object`; malformed → error | — |
| `json_extract(x, path, ...)` | one path → SQL value; several paths → JSON array; missing → `NULL`; malformed doc/path → error | — |
| `json_array_length(x[, path])` | length, `0` for non-arrays, `NULL` for `NULL` | — |
| `json_quote(x)` | JSON literal for an SQL value | — |
| `json_error_position(x)` | 0 when valid, else the first error's byte position | — |
| `doc -> path` | JSON text of the value (scalars included) | — |
| `doc ->> path` | SQL value of the value | — |

Rules that must hold: a malformed document raises the profile's error text, not a generic one; a `NULL` document yields
`NULL`; the `path` argument must be a valid JSON path (else the profile's error); `->`/`->>` never rewrite text inside
string literals or comments.

## Tier 1 — constructors and mutators (issue #952)

| Function | Rules |
|---|---|
| `json_object(k, v, ...)` | even argument count (else SQLite's message); keys are text; `json()`-wrapped values emitted verbatim |
| `json_array(v, ...)` | values as JSON; `json()` wrappers verbatim |
| `json_insert(doc, path, v, ...)` | inserts only where nothing exists |
| `json_replace(doc, path, v, ...)` | replaces only existing values |
| `json_set(doc, path, v, ...)` | insert or replace |
| `json_remove(doc, path, ...)` | removes; missing path is a no-op |
| `json_patch(target, patch)` | RFC 7396 merge patch (`null` deletes, objects merge, arrays replace) |
| `json(x)` | validates and minifies; marks the text as JSON for the writers above |

Output is SQLite's compact form; key order is preserved; duplicate-key handling follows SQLite.

## Tier 1b — aggregates and predicate (issue #954)

| Construct | Rules |
|---|---|
| `json_group_array(x)` | `[]` for no rows; SQL `NULL` → JSON `null`; `json()` wrappers verbatim |
| `json_group_object(k, v)` | `{}` for no rows; rows with a `NULL` key skipped; key text as given |
| `IS [NOT] JSON [VALUE|SCALAR|ARRAY|OBJECT] [WITH|WITHOUT UNIQUE KEYS]` | SQL:2023 rules: `''` is not JSON; `WITH UNIQUE KEYS` checks every object level |

## Tier 2 — table-valued functions (issue #956)

| Construct | Columns / rules |
|---|---|
| `json_each(doc[, path])` | `key`, `value`, `type`, `atom`, `id`, `parent`, `fullkey`, `path`; top level only; `NULL` doc → no rows |
| `json_tree(doc[, path])` | the same columns; emits the root row and descends recursively |

Both may take an argument that is a **column of another source** (`FROM t JOIN json_each(t.doc) j`) and compose with
`WHERE`, `ORDER BY`, `GROUP BY`, `LIMIT`, `EXISTS (SELECT 1 FROM json_each(t.doc) WHERE value = ...)`.

## Tier 3a — T-SQL spellings (issue #955)

| Construct | Rules (SQL Server, lax mode by default) |
|---|---|
| `JSON_VALUE(expr, path)` | scalar at path; missing → `NULL`; object/array at path or malformed path → error |
| `JSON_QUERY(expr[, path])` | JSON fragment (object/array) at path; missing → `NULL` |
| `ISJSON(expr[, VALUE|SCALAR|ARRAY|OBJECT])` | 1 / 0; `NULL` on `NULL` |
| `JSON_MODIFY(expr, path, value)` | set/replace/append; `NULL` value deletes |
| `JSON_PATH_EXISTS(expr, path)` | 1 / 0 (SQL Server 2022) |
| `JSON_CONTAINS(expr, value[, path[, mode]])` | 1 / 0 (SQL Server 2025) |
| `OPENJSON(expr[, path]) [WITH (col type 'PATH' ...)]` | rows; default columns `key`, `value`, `type`; `WITH` projects typed columns |

Under `Native`/`Sqlite`/`Postgres` these spellings stay invalid (only the T-SQL profile routes them) — spec 010 §4.2.

## Tier 3b — ANSI SQL:2023 spellings (issue #958)

| Construct | Clauses to support |
|---|---|
| `JSON_VALUE(doc, path)` | `RETURNING type`, `{ERROR|NULL|DEFAULT v} ON EMPTY`, `... ON ERROR` |
| `JSON_QUERY(doc, path)` | `RETURNING`, `WITH|WITHOUT [ARRAY] WRAPPER`, `ON EMPTY`, `ON ERROR` |
| `JSON_EXISTS(doc, path)` | `{TRUE|FALSE|UNKNOWN|ERROR} ON ERROR` |
| `JSON_OBJECT(...)` / `JSON_ARRAY(...)` | `[KEY] k VALUE v`, `NULL|ABSENT ON NULL` |
| `JSON_ARRAYAGG(v [ORDER BY ...])` / `JSON_OBJECTAGG(k VALUE v)` | `NULL|ABSENT ON NULL`, ordering inside the aggregate |
| `JSON_TABLE(doc, path COLUMNS (...))` | `PATH`, `FOR ORDINALITY`, `EXISTS`, `NESTED PATH`, `{ERROR|EMPTY} ON ERROR` (default `EMPTY`) |

`CONFORMANCE.md:43` flips from *Not supported* to `Partial`/`Supported` with `SqlJsonAnsiTests` in the *Pinned by*
column; `tests/Probes/Sqlite/README.md:61` stops calling SQL/JSON out of profile.

## Tier 4 — indexes and type (issue #957)

| Construct | Rule |
|---|---|
| `CREATE JSON INDEX name ON table(col) FOR ('$.path')` | new persisted index kind `JSON`; `information_schema.indexes.index_type = 'JSON'`; maintained on insert/update/delete; rebuilt on open |
| predicate usage | used only for a predicate on exactly the indexed path (`json_extract`/`->>`/`JSON_VALUE` equality or range); everything else scans |
| `json` / `JSON` column type | stored as `TEXT`, validated on write, reported as `json` in `information_schema.columns.data_type` |
| `DROP INDEX` / `ALTER INDEX … REBUILD` | as any index (#934) |

## Out of scope (no contract)

PostgreSQL `jsonb` and its operators (`@>`, `#>`, `#>>`, GIN opclasses); SQL Server `FOR JSON` / `FOR XML`; JSON Schema
validation; JSON Patch beyond RFC 7396; full-text search over JSON; EF Core provider changes (epic #951).
