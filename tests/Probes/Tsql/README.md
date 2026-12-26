# T-SQL differential probe corpus

`TsqlDifferentialProbeTests` runs every JSON file in this folder against SharpCoreDB's T-SQL profile
(`SqlDialectKind.TSql`) on **directory and single-file** storage, then compares the normalised rows (`|` separated,
`NULL` as `NULL`) or the expected error text with what this folder records. The expected rows are the normalised SQL
Server answers; `scripts/run-tsql-probe.ps1` re-runs the same files against a disposable SQL Server 2022 container.

## Files

| File | Topic |
|---|---|
| `02-ddl-constraints.json` | `IDENTITY(seed, step)`, reopen persistence, `sys.tables` / `sys.views` / `INFORMATION_SCHEMA.TABLES` |
| `03-query-syntax.json` | `TOP`, `OUTPUT INSERTED`, `DECLARE`/`@variables`, string `+`, `UPDATE … FROM`, `DELETE … FROM` |
| `04-functions.json` | `LEN`, `ISNULL`, `CONVERT`, `DATEADD`, `DATEDIFF` |
| `05-errors-and-refusals.json` | SQL Server's error wording (`Invalid object name 'x'.`, `Invalid column name 'rowid'.`) |

`01-indexes.json` joins the folder with the index issues of the T-SQL parity epic (#934, #936, #937, #939).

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
`mcr.microsoft.com/mssql/server:2022-latest` container, compares the rows with `expected` and — for an `error` case —
asserts that SQL Server's message contains the recorded substring. The in-process test asserts the same expectations
against SharpCoreDB; no Docker is needed for the default CI run.
