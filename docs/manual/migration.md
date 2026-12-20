# 12. Migration to SharpCoreDB

> Migrating existing data and code from other engines. Deep dives:
> [`docs/migration/README.md`](../migration/README.md) ·
> [`docs/migration/MIGRATION_GUIDE.md`](../migration/MIGRATION_GUIDE.md) ·
> [`docs/migration/SQLITE_VECTORS_TO_SHARPCORE.md`](../migration/SQLITE_VECTORS_TO_SHARPCORE.md)

---

## 12.1 From SQLite

- **SQL dialect**: SharpCoreDB implements a SQLite-compatible dialect — `INTEGER PRIMARY KEY` as the
  rowid alias, the hidden `_rowid` column, `COLLATE`, `PRAGMA table_info`, `information_schema` and the
  usual `SELECT`/`INSERT`/`UPDATE`/`DELETE` surface — so most DDL/DML ports with minimal changes.
  **Not** supported (measured 2026-12-06 on both storage modes; see
  [`../storage/SINGLE_FILE_SQL_LIMITATIONS.md`](../storage/SINGLE_FILE_SQL_LIMITATIONS.md)): the
  `INSERT OR IGNORE` / `INSERT OR REPLACE` / `REPLACE INTO` spellings (`Unsupported SQL statement`)
  and `NOT (…)` / `NOT IN` around a nullable column. `BEGIN` / `START TRANSACTION` / `COMMIT` /
  `ROLLBACK` work as SQL text, wired to the same transaction engine as the API, and `SAVEPOINT`,
  `RELEASE SAVEPOINT` and `ROLLBACK TO SAVEPOINT` work inside a transaction (snapshot-based on both layouts).
  Port an `INSERT OR REPLACE` as a `SELECT` followed by an `UPDATE` or `INSERT`.
- **Data**: use the built-in migration tooling in `docs/migration/MIGRATION_GUIDE.md` to copy
  tables and rows programmatically.
- **Vectors**: replace SQLite vector extensions with `SharpCoreDB.VectorSearch`
  ([`SQLITE_VECTORS_TO_SHARPCORE.md`](../migration/SQLITE_VECTORS_TO_SHARPCORE.md)).
- **Performance**: switch hot read loops to `FindByPrimaryKey` / `ExecuteQueryStruct` and hot
  ingestion to `InsertBatch` — see the [Performance Guide](performance.md).

## 12.2 From LiteDB

- Replace BSON document access with typed SQL tables and rows.
- `LiteCollection<T>.FindById` → `db.FindByPrimaryKey(table, key)`.
- `InsertBulk` → `db.InsertBatch`.
- You gain SQL, encryption, vector search, and analytics you did not have.

## 12.3 From RavenDB / MongoDB (network engines)

- Embedded-first: use `SharpCoreDB` directly, or `SharpCoreDB.Server` for the gRPC network
  layer.
- RLS replaces per-document authorization filters.
- Document-centric schemas map cleanly to `TEXT`/`BLOB` columns with a ULID PK.

## 12.4 FluentMigrator

Add versioned migrations to any SharpCoreDB database with the FluentMigrator integration that ships
in the **`SharpCoreDB.Extensions`** package (`AddSharpCoreDBFluentMigrator()` /
`AddSharpCoreDBFluentMigratorGrpc()` — there is no separate `SharpCoreDB.FluentMigrator` package).
See [Providers](providers.md) §10.6 and the [FluentMigrator FAQ](../migration/README.md).

## 12.5 Check list

1. Port schema → `CREATE TABLE` (keep `INTEGER PRIMARY KEY` / ULID patterns for keys).
2. Port data via a scripted copy (per-table `ExecuteQuery` + `InsertBatch`).
3. Re-create indexes (`CREATE INDEX`, hash for point lookups, B-tree for ranges).
4. Switch hot loops to the v2.0 fast-path APIs.
5. Run the comparative benchmark to confirm target numbers on your machine.
