# Contract — T-SQL index and syntax surface (epic #943)

The SQL a T-SQL client may send under `SqlDialectKind.TSql`: what is **honoured**, what is a documented **no-op**, and
what is **refused** (with a message naming the construct, the profile and the owning dialect — spec 010 §4.2). Every
row is pinned by a probe case in `tests/Probes/Tsql/` whose expectation was produced by SQL Server 2022.

## Index DDL (issues #936, #934, #939)

| Statement | Behaviour |
|---|---|
| `CREATE [UNIQUE] [NON]CLUSTERED INDEX ix ON t (a, b DESC) INCLUDE (c)` | honoured (#931); `ASC`/`DESC` accepted (ordering metadata) |
| `CREATE INDEX ix ON t (a) WHERE a IS NOT NULL` | **refused** (#936 Phase 1): `Filtered indexes are not supported: …`; no definition registered |
| `CREATE UNIQUE INDEX ux ON t (email) WHERE email IS NOT NULL` | **refused** the same way (today it silently enforces uniqueness on every row) |
| `CREATE CLUSTERED INDEX cx ON t (a)` | **refused** with `CreateIndexInclude.ClusteredNotSupported` (#931, unchanged; spec D6) |
| `CREATE INDEX ix ON t (a) WITH (PAD_INDEX = OFF, FILLFACTOR = 90, ONLINE = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, MAXDOP = 1, DATA_COMPRESSION = NONE, OPTIMIZE_FOR_SEQUENTIAL_KEY = OFF) ON [PRIMARY]` | accepted, hint options are documented no-ops (spec D4) |
| `CREATE INDEX ix ON t (a) WITH (BOGUS_OPTION = ON)` | **refused by name** |
| `CREATE INDEX ix ON t (a) WITH (DROP_EXISTING = ON)` | decided in #934: honoured (drop and recreate) or refused — never ignored |
| `CREATE INDEX ix ON t (a) ON ps(a)` (partition scheme) | **refused** |
| `DROP INDEX ix ON t` | honoured, the table is validated |
| `DROP INDEX ix ON wrong_table` | **refused**: the index is not on that table; nothing is dropped |
| `DROP INDEX IF EXISTS ix ON t` | silent when the index is missing; the table name is still validated |
| `DROP INDEX ix` (no `ON`) | unchanged (the SQLite/ANSI form) |
| `ALTER INDEX ALL ON t REBUILD` / `ALTER INDEX ix ON t REORGANIZE [WITH ( … )]` | accepted, returns no rows (index data is derived and rebuilt from the rows) |
| `ALTER INDEX ix ON t DISABLE` / `REENABLE` / `SET ( … )` | **refused** by name (no disabled-index state exists) |
| `PRIMARY KEY CLUSTERED ([Id] ASC) WITH ( … ) ON [PRIMARY]` (column or table constraint, `CREATE`/`ALTER TABLE`) | honoured; the declared name is kept (spec D6) |
| `UNIQUE NONCLUSTERED ([Email] ASC)` | honoured (composite uniqueness enforced as today, #910) |

## Index catalog (issue #937)

```sql
SELECT name, type_desc, is_primary_key, is_unique, has_filter
FROM sys.indexes WHERE object_id = OBJECT_ID('t');           -- PK row: CLUSTERED, is_primary_key = 1, index_id 1

SELECT c.name, ic.key_ordinal, ic.is_included_column
FROM sys.index_columns ic
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE ic.object_id = OBJECT_ID('t');                         -- key columns 1..n, INCLUDE columns key_ordinal 0

SELECT name, type_desc FROM sys.key_constraints WHERE parent_object_id = OBJECT_ID('t');
EXEC sp_helpindex 't';
SELECT OBJECT_NAME(OBJECT_ID('t')) AS n, COL_NAME(OBJECT_ID('t'), 1) AS c;
```

## Script preamble (issue #940)

| Statement | Behaviour |
|---|---|
| `SET NOCOUNT ON|OFF`, `SET XACT_ABORT ON|OFF`, `SET STATISTICS IO|TIME ON|OFF`, `SET ANSI_PADDING|ANSI_WARNINGS|ARITHABORT|CONCAT_NULL_YIELDS_NULL|NUMERIC_ROUNDABORT ON` | accepted, documented no-op |
| `SET ANSI_NULLS ON`, `SET QUOTED_IDENTIFIER ON` | accepted, no-op |
| `SET ANSI_NULLS OFF`, `SET QUOTED_IDENTIFIER OFF` | **refused** (the engine cannot make `= NULL` match, nor turn `"x"` into a string) |
| `SET DATEFORMAT dmy` | accepted and stored per session; applied to ambiguous date conversions |
| `SET IDENTITY_INSERT [dbo].[t] ON` … `OFF` | **honoured** per session; explicit identity values accepted, counter advanced past them; a second table while one is active is refused |
| `USE [current_db]` | honoured; `USE [other]` **refused** with SQL Server's wording |
| `SET TRANSACTION ISOLATION LEVEL …` | unchanged (ANSI path) |
| `GO`, `GO n` | unchanged (`TsqlBatchSplitter`) |
| unknown `SET <option>` | **refused by name** |

## Query syntax (issues #941, #938, #942)

| Statement | Behaviour |
|---|---|
| `SELECT TOP (2) …`, `SELECT TOP 2 …`, `SELECT DISTINCT TOP 2 …` | honoured (today) |
| `SELECT TOP 2 PERCENT …` | honoured with SQL Server's rounding, pinned by probe (today: invalid rewrite) |
| `SELECT TOP 2 WITH TIES … ORDER BY k` | honoured (today: invalid rewrite) |
| `UPDATE TOP (1) t SET …`, `DELETE TOP (1) FROM t` | honoured (today: not rewritten) |
| `SELECT a INTO copy FROM t` | honoured via `CREATE TABLE … AS SELECT` |
| `SELECT a INTO #tmp FROM t` | **refused**: local temporary tables are not supported |
| `FROM t CROSS APPLY (SELECT …) x` / `OUTER APPLY` | honoured via `LATERAL` / `LEFT JOIN LATERAL` |
| `SELECT N'abc'` | honoured |
| `FROM t WITH (NOLOCK)`, `WITH (READUNCOMMITTED|READCOMMITTED|ROWLOCK|NOWAIT)`, `FROM t (NOLOCK)` | accepted, documented no-op |
| `WITH (UPDLOCK|XLOCK|HOLDLOCK|TABLOCK|TABLOCKX|PAGLOCK|SERIALIZABLE|READPAST|FORCESEEK|FORCESCAN)` | **refused by name** (the engine takes no such lock and cannot be forced to an access path) |
| `WITH (INDEX(ix))` | accepted when `ix` exists on the table; **refused** when it does not |
| `OPTION (RECOMPILE|MAXDOP n|OPTIMIZE FOR …|OPTIMIZE FOR UNKNOWN|HASH JOIN|LOOP JOIN|MERGE JOIN|FORCE ORDER|KEEP PLAN)` | accepted, documented no-op |
| `OPTION (BOGUS)` | **refused by name** |
| `CHARINDEX`, `PATINDEX`, `STUFF`, `REPLICATE`, `SPACE`, `LEFT`, `RIGHT`, `LEN` (trailing blanks excluded), `DATALENGTH`, `DATEPART`, `DATENAME`, `DATEFROMPARTS`, `DATETIMEFROMPARTS`, `EOMONTH`, `TRY_CAST`, `TRY_CONVERT`, `CONVERT(type, x, style)` | honoured with SQL Server semantics (probe-verified) |
| `@@TRANCOUNT`, `@@ERROR`, `@@VERSION`, `@@SERVERNAME`, `@@SPID` | honoured |

## Foreign syntax under the T-SQL profile (issue #935, spec 010 §4.2)

| Construct | SQL Server's answer | SharpCoreDB today |
|---|---|---|
| `SELECT … LIMIT 2` | syntax error | accepted (superset) — **must be refused by name** |
| `INSERT … RETURNING *` | syntax error (`OUTPUT` is the T-SQL spelling) | accepted — **must be refused by name** |
| `INSERT … ON CONFLICT …` | syntax error | accepted — **must be refused by name** |
| `ILIKE`, `expr::type`, `AUTOINCREMENT`, `PRAGMA` | syntax error | accepted — **must be refused by name** |
| `SELECT rowid FROM t` | `Invalid column name 'rowid'.` | already refused (`SqlParser.RowId.cs:128`) |

The mirror direction (a T-SQL-only spelling accepted by `Native`, `Sqlite` or `Postgres`) is **recorded as a documented
superset**, not claimed as a refusal, unless a test pins the refusal.

