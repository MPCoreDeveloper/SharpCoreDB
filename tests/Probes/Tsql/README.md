# T-SQL differential probe corpus

`TsqlDifferentialProbeTests` runs every JSON file in this folder against SharpCoreDB's T-SQL profile
(`SqlDialectKind.TSql`) on **directory and single-file** storage, then compares the normalised rows (`|` separated,
`NULL` as `NULL`) or the expected error text with what this folder records. The expected rows are the normalised SQL
Server answers; `scripts/run-tsql-probe.ps1` re-runs the same files against a disposable SQL Server 2025 container
(the `JSON_CONTAINS` cases of issue #1051 exist only on SQL Server 2025).

## Files

| File | Cases | Topic |
|---|---|---|
| `01-indexes.json` | 16 | `CREATE [UNIQUE] INDEX`, composite keys, `INCLUDE` columns, `DROP INDEX`, filtered indexes (`WHERE` → `sys.indexes.has_filter`, two NULLs allowed, the duplicate inside the predicate refused with Msg 2601), and the index catalogue in SQL Server's vocabulary (`sys.indexes`, `sys.index_columns`, `sys.key_constraints`, `OBJECT_NAME`/`COL_NAME`) |
| `02-ddl-constraints.json` | 11 | `IDENTITY(seed, step)`, `SET IDENTITY_INSERT` (on, off, counter continues), composite primary key, `DEFAULT`, `ALTER TABLE ADD`, `UNIQUE NONCLUSTERED`, `DROP TABLE` |
| `03-query-syntax.json` | 20 | `TOP n` / `TOP (n)` / `TOP n PERCENT` / `TOP n WITH TIES`, `TOP` in a subquery, `UPDATE`/`DELETE TOP`, `SELECT … INTO`, `CROSS`/`OUTER APPLY`, `N'…'`, `WITH (NOLOCK)` and the legacy `(NOLOCK)`, `OPTION (RECOMPILE)` / `(MAXDOP 1)`, `WITH (INDEX(ix))`, `OFFSET … FETCH` |
| `04-functions.json` | 35 | `LEN` (trailing blanks), `CHARINDEX`, `PATINDEX` (anchored), `STUFF`, `REPLICATE`, `SPACE`, `LEFT`/`RIGHT`, `DATALENGTH`, `QUOTENAME`, `ISNULL`, `CONVERT` + styles `120`/`112`/`23`, `TRY_CAST`/`TRY_CONVERT`, `DATEPART`/`DATENAME`, `DATEFROMPARTS`, `EOMONTH`, `ISDATE`, `DATEADD`/`DATEDIFF`, `@@TRANCOUNT`/`@@VERSION`/`@@SPID` |
| `05-errors-and-refusals.json` | 19 | SQL Server's error wording: `Invalid object name 'nope'.` (SELECT/INSERT/UPDATE/DELETE), `Invalid column name 'nope'.` (list, WHERE, ORDER BY, qualified), Msg 8107 (`IDENTITY_INSERT is already ON for table …`), Msg 8101 (a value needs a column list), Msg 911 (`Database 'other_db' does not exist.`), Msg 13609 (`JSON text is not properly formatted`) for `JSON_VALUE`/`JSON_QUERY`/`JSON_MODIFY`/`OPENJSON`, and the `JSON_CONTAINS` refusals (Msg 13609 malformed document, Msg 13607 malformed path, Msg 189 argument count) |
| `07-json.json` | 71 | SQL Server's JSON surface: `JSON_VALUE`, `JSON_QUERY`, `ISJSON` (with `VALUE`/`SCALAR`/`ARRAY`/`OBJECT`), `JSON_PATH_EXISTS`, `JSON_MODIFY`, `JSON_CONTAINS` (issue #1051, SQL Server 2025: `CAST( … AS json)` documents, the search value's SQL type deciding the match, wildcards, `mode` 1 as LIKE, a missing path as NULL), and `OPENJSON( … )` as a row-producing FROM source — the default `key`/`value`/`type` schema on an object and on an array, `WITH ( … )` typed columns with paths, `AS JSON`, the path second argument, a missing path (no rows), a NULL document (no rows), type conversions and `decimal(p, s)` scale |

172 cases in total; **every `expected` row and every `error` substring was produced by a live SQL Server run** of
the same batch (`scripts/run-tsql-probe.ps1`, or `sqlcmd -S '(localdb)\MSSQLLocalDB' -E -h -1 -W -s '|'` for a
corpus file on a machine with SQL Server LocalDB). The corpus is a *differential* one: it passed unchanged on SQL
Server 2022 and on SQL Server 2025 until issue #1051 added the `JSON_CONTAINS` cases, which only SQL Server 2025
answers — so the oracle is now SQL Server 2025 (LocalDB 2025 RTM-CU3, `17.0.4025.3`, is the local one) and the
Docker image of `scripts/run-tsql-probe.ps1` is `mcr.microsoft.com/mssql/server:2025-latest`.

## Adding a case

Append an object to the matching file:

```json
{
  "name": "unique_case_name",
  "setup": ["CREATE TABLE [t] ([id] INTEGER, [name] TEXT)", "INSERT INTO [t] ([id], [name]) VALUES (1, 'a')"],
  "query": "SELECT TOP 1 [id], [name] FROM [t] ORDER BY [id]",
  "expected": ["1|a"]
}
```

- `setup`: statements executed before `query` on both engines.
- `query`: the statement under test. A `SELECT` (or `RETURNING`-shaped) statement returns rows; other DDL/DML
  statements are executed through `ExecuteSQL` and compared on success or error.
- `expected`: the normalised rows (`|` separated, `NULL` as `NULL`). **Produced by a SQL Server run** — never
  hand-written (`scripts/run-tsql-probe.ps1`).
- `error`: expected error substring (ordinal) instead of rows — a case has `expected` **or** `error`, never both.
  `compareError: false` accepts any error message (for cases where SharpCoreDB adds detail SQL Server does not word the
  same way).
- `reopen`: `true` closes and reopens the database between `setup` and `query` (persistence and identity checks).
- `profiles`: SharpCoreDB dialect profiles to run (`TSql` by default).
- `layouts`: storage layouts to run (`["directory", "single-file"]` by default).

A case name is unique inside its file; the failure text names the file, the case, the profile and the layout, e.g.
`03-query-syntax/top [TSql, single-file]: expected [1|a, 2|b], actual [1|a]`.

## Re-running against SQL Server

```powershell
pwsh scripts/run-tsql-probe.ps1
```

The script loads every `*.json` in this folder, runs each case in a disposable
`mcr.microsoft.com/mssql/server:2025-latest` container, compares the rows with `expected` and — for an `error` case —
asserts that SQL Server's message contains the recorded substring. The in-process test asserts the same expectations
against SharpCoreDB; no Docker is needed for the default CI run.

On a machine with SQL Server LocalDB (or any reachable instance) the same corpus can run without Docker:

```powershell
pwsh scripts/run-tsql-probe.ps1 -Instance '(localdb)\MSSQLLocalDB'
```

That path uses the Windows `sqlcmd` with Windows authentication and a scratch database (`scdb_tsql_probe`, created and
dropped by the script), so the instance's own databases are untouched. The corpus is a *differential* one: the local
oracle is SQL Server 2025 (LocalDB 2025 RTM-CU3, `17.0.4025.3`), which is what makes `expected` an oracle rather than a
recording of one build — the `JSON_CONTAINS` cases (issue #1051) need 2025, so a Docker oracle needs the
`2025-latest` image and a 2022 LocalDB can no longer run the whole folder.
