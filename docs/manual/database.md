# 3. Database Core

> Storage modes, transactions, security, and metadata. Deep dives:
> [`docs/storage/README.md`](../storage/README.md) · [`docs/storage/STORAGE_MODE_GUIDANCE.md`](../storage/STORAGE_MODE_GUIDANCE.md) ·
> [`docs/storage/SINGLE_FILE_SQL_LIMITATIONS.md`](../storage/SINGLE_FILE_SQL_LIMITATIONS.md) ·

---

## 3.1 Storage modes

### Directory mode (default)

Each table, index, and column family is stored as a file under a directory, with encryption
applied per record. Best for OLTP workloads with many tables and for debuggability.

```csharp
using var db = factory.Create(@"C:\data\appdb", masterPassword: "s3cret!");
```

### Single-file mode (`.scdb`)

A single encrypted file built from 4 KB blocks with a block allocation map, index pages, and
compressed metadata. Ideal for portable/app-store scenarios.

```csharp
using var db = factory.Create(@"C:\data\appdb.scdb", masterPassword: "s3cret!");
```

> Both layouts share the same `SqlParser` for DML and SELECT; the measured parity matrix and the remaining
> layout-specific differences (for example, a `JOIN` against a view and the absence of physical secondary index
> objects on `.scdb`) are recorded in
> [`docs/storage/SINGLE_FILE_SQL_LIMITATIONS.md`](../storage/SINGLE_FILE_SQL_LIMITATIONS.md).

### Columnar storage (per table)

`CREATE TABLE … STORAGE = COLUMNAR` stores each column in its own SIMD-friendly segment.
Analytic queries (SUM/AVG/MIN/MAX/GROUP BY) run at memory-bandwidth speed via `Vector<T>`.

### Engine mode guidance

| Workload | Recommended mode |
|----------|------------------|
| Bulk ingestion / append-heavy | Append-only engine |
| OLTP with many in-place updates | Page-based engine |
| Analytics / aggregations | Columnar storage |
| Embedded portable app | Single-file `.scdb` |

See [`docs/storage/STORAGE_MODE_GUIDANCE.md`](../storage/STORAGE_MODE_GUIDANCE.md).

## 3.2 Transactions & WAL

- **Transactions** are atomic and durable, and serializable by construction: the engine runs one write
  transaction at a time behind a single write lock on both storage layouts. `COMMIT` publishes the
  transaction's writes together — on the directory layout the `batch.commit` log is the single commit point
  (issue #930), single-file storage commits by publishing its block registry — and `ROLLBACK` restores the
  rows **and the indexes** (primary-key index, loaded hash indexes, B-trees with their covering payloads; issue
  #972). What a commit and a rollback guarantee is pinned case by case in
  *What a commit and a rollback guarantee* below.
- Write-ahead log with **group commit** and **batched durability** — many writers coalesce into
  one fsync, which is why v2.0 INSERT throughput is competitive with SQLite.
- Crash recovery: an interrupted transaction is undone by the storage layer's own undo log — the directory
  layout restores the in-place overwrites it patched (`Storage`'s undo log) and treats the `batch.commit`
  marker as the commit point; single-file storage replays its WAL of block writes (`WalManager`). No code path
  of the engine constructs `RecoveryManager`: the class and its own tests remain, but it is not on the
  recovery path (issue #982).

```csharp
using (var tx = db.BeginTransaction())
{
    db.ExecuteSQL("INSERT INTO customers (name) VALUES ('A')");
    db.ExecuteSQL("INSERT INTO customers (name) VALUES ('B')");
    tx.Commit();
}
```

`db.Flush()` forces buffered writes to disk. `db.Commit(force: true)` / `db.Commit(force: false)`
control durability batching on the hot path.

On single-file (`.scdb`) storage, `DatabaseConfig.WalDurabilityMode` is honoured by the statement path as well
(issue #1287): in the default `FullSync` mode a statement that returns outside a transaction (`ExecuteSQL`,
`ExecuteSQLAsync`, a DML query with `RETURNING`, or the ADO.NET provider) is a durable flush point — its table block,
block registry and header are fsynced before it returns, so a `Process.Kill()` cannot lose or undo it, exactly as in
directory storage. `Async` keeps the write-behind queue: `Flush()`, a transaction commit and a clean close are its
durability boundaries, and after a kill the database still opens cleanly with every remaining row whole. Single-row
`ExecuteSQL` on `.scdb` in `FullSync` pays one fsync per statement; use `ExecuteBatchSQL` or a transaction for bulk
loads.

The same transaction engine is reachable through SQL text, on both storage layouts:

```sql
START TRANSACTION;                 -- or BEGIN / BEGIN TRANSACTION / BEGIN IMMEDIATE TRANSACTION
INSERT INTO customers (name) VALUES ('A');
COMMIT;                            -- or COMMIT WORK / COMMIT TRANSACTION
-- ROLLBACK undoes the statement's INSERTs, UPDATEs and DELETEs the same way the API does
```

`SET TRANSACTION ISOLATION LEVEL {READ UNCOMMITTED | READ COMMITTED | REPEATABLE READ | SERIALIZABLE}`
(optionally with `READ ONLY`/`READ WRITE` and `[NOT] DEFERRABLE`) is validated and accepted: the engine
runs one write transaction at a time behind a single write lock, which already gives the strongest level.
`SAVEPOINT name`, `RELEASE SAVEPOINT name` and `ROLLBACK TO SAVEPOINT name` run inside an active transaction on
both layouts: rolling back restores the inserts, updates and deletes made after the savepoint and keeps the savepoint
(later savepoints are discarded), releasing keeps the work, and same-name savepoints shadow each other. The snapshot
is taken per layout — the directory layout copies its write-behind transaction buffers, single-file storage copies the
tables' rows — and is discarded by commit or rollback; a `SAVEPOINT` without `BEGIN` is rejected
(`AnsiPhase5SavepointTests`).

DDL joins the transaction, as in SQLite (issue #974, owner decision D1, pinned by `DdlInTransactionTests` on both
storage layouts):

- `BEGIN; CREATE TABLE u (x INTEGER); ROLLBACK;` leaves no table `u` (before or after a reopen); the same with
  `COMMIT` keeps it.
- `BEGIN; DROP TABLE t; ROLLBACK;` restores `t` with its rows. Inside the transaction `t` is already gone for every
  later statement, as SQLite reports it; its data file is only removed at `COMMIT`.
- `BEGIN; ALTER TABLE t ADD COLUMN c INTEGER; ROLLBACK;` removes the column again and leaves the rows as they were.
- `BEGIN; DROP TABLE t; CREATE TABLE t (…); …; COMMIT;` keeps only the re-created table and its rows; with `ROLLBACK`
  the original table and its rows are back (issue #1097, pinned by `DdlTransactionEdgeTests` on both layouts).
- `ALTER TABLE … DROP COLUMN` and `ALTER TABLE … RENAME TO` inside a transaction join the transaction as well:
  `UPDATE; DROP COLUMN; COMMIT` keeps every row, `DROP COLUMN; ROLLBACK` restores the column, and `RENAME TO` moves the
  table and its data back on `ROLLBACK` (the update before a `RENAME TO; COMMIT` is kept under the new name).
- Closing a connection with a transaction still open rolls it back, as SQLite does, and the next `BEGIN` succeeds; the
  crash-recovery image stays on disk for the next open.
- A process killed while a directory transaction holds schema changes (`CREATE TABLE`, `DROP TABLE`, `DROP TABLE` +
  `CREATE TABLE` of the same name, `ALTER TABLE … ADD/DROP COLUMN`, `RENAME TO`) is recovered on the next open: the
  pre-transaction data and metadata files are restored and the uncommitted rows are discarded, so committed rows and the
  old schema survive and the new schema does not (`DirectoryDdlKillTests`, issue #1097).
- `ROLLBACK TO SAVEPOINT` undoes the DDL made after the savepoint as well.

**What a commit and a rollback guarantee** (pinned by `AdoNetProviderTransactionTests`, both storage layouts):

- After `Commit()`, the rows are visible **on the same connection** without reopening — the commit path
  rebuilds the primary-key index before it returns, so a subsequent `SELECT` (and `FindByPrimaryKey`) sees
  them.
- After `Rollback()`, the rows are gone **and stay gone**: a rolled-back `INSERT` is not merely removed from
  the in-memory index, its record is tombstoned (directory storage) or the restored cache is re-persisted
  (single-file), so reopening the database does not resurrect it.
- A `NOT NULL` column without a `DEFAULT` added by `ALTER TABLE` to a non-empty table is refused, as SQLite
  refuses it; otherwise the added column takes its declared `DEFAULT`, or NULL.

## 3.3 Encryption (AES-256-GCM)

Encryption is on by default when a `masterPassword` is supplied:

- Encrypted metadata (catalog, schema) and per-record data
- Key hierarchy: master password → KEK → DEK; per-database random salt
- Optional `NoEncryptMode = true` for unencrypted development databases

```csharp
var config = new DatabaseConfig { NoEncryptMode = true };
using var db = factory.Create(@"C:\data\devdb", masterPassword: "x", config: config);
```

> ⚡ **Performance tip:** encryption adds measurable overhead on the write path. For benchmark
> comparisons vs SQLite/LiteDB, both sides should run unencrypted (or the encrypted-write delta
> should be documented explicitly). See the [Performance Guide](performance.md).

### Changing the master password

`DatabaseFactory.ChangePassword(dbPath, currentPassword, newPassword)` re-keys an existing database. The cost depends on
the layout:

| Layout | What happens | Cost |
|---|---|---|
| Directory | every record and `meta.dat` are encrypted with a key derived from the password, so the database is rewritten by a logical copy into a sibling directory and swapped in atomically (rows, CHECKs, indexes, views, procedures and `users.json` all travel) | full rewrite |
| `.scdb` | the header holds a random DEK wrapped by a password-derived key (`KdfSalt`/`WrappedDek`/`KdfIterations`, with an `EncryptionKeyId` counter); the same DEK is re-wrapped under a fresh salt | **O(1)**, one header write, no data rewritten |

```csharp
var change = factory.ChangePassword("C:\\data\\db", "old-secret", "new-secret");
if (!change.Success)
{
    Console.WriteLine(change.ErrorMessage);   // e.g. "The current password and the new password are the same."
}
```

A wrong current password is refused and the database is left exactly as it was. An **unencrypted** `.scdb` has no key
material to re-wrap, so the call reports that rather than pretending to change something.

### Single-file encryption: supplying a password *is* the statement of intent

Since 2.3.13 (GHSA-86xv-48fp-47r6), `factory.Create("app.scdb", password)` — or `CreateWithOptions` with a
`masterPassword`, `options.EncryptionPassword` or a raw `options.EncryptionKey` — **creates an encrypted file**. Before
this, `CreateSingleFileDefault()` left `EnableEncryption = false` and the password sat unused in `EncryptionPassword`, so
the file was written in plain text and then opened with *any* password — the password protected nothing.

```csharp
// Encrypted: the password (or a raw key) turns encryption on
using var encrypted = factory.Create("C:\\data\\db.scdb", "master-secret");

// Plaintext on purpose: the explicit opt-out
var plain = DatabaseOptions.CreateSingleFileDefault();
plain.DatabaseConfig = new DatabaseConfig { NoEncryptMode = true };
using var db = factory.CreateWithOptions("C:\\data\\plain.scdb", "unused", plain);
```

- Opening an existing **encrypted** file needs only the password: the provider detects the encrypted header and uses the
  password the factory received.
- Opening a **plaintext** `.scdb` *with* a password is refused with an `InvalidOperationException` whose message names
  the way out: open it once without a password and run `DatabaseFactory.ChangePassword`, or rewrite it with
  `StorageFormatSwitcher` and `EnableEncryption = true`. `DatabaseOptions.AllowPlaintextFileWithPassword` keeps the old
  behaviour for a host that must keep serving such a file while it migrates. **Existing `.scdb` files may be plaintext**
  — check them before upgrading (`DatabaseProbe.Identify` reports `IsEncrypted`).

### Database users

`CreateUser`/`Login` work in both layouts; only where the store lives differs:

| Layout | User store | Notes |
|---|---|---|
| Directory | `users.json` beside the tables, encrypted by the database's storage | read and written through `IStorage` |
| `.scdb` | the `sys:users` block inside the file | covered by the file's own encryption, written and flushed like a schema write |

Both hold the same document — a JSON map of user name to a random 128-bit salt and the key derived from the password — so a
migration carries the users across in either direction and every user keeps the password they had. A missing store simply
means "no users"; a corrupted one is reported and treated as empty rather than making the database unopenable.

The store is manageable, not just populatable:

```csharp
db.CreateUser("alice", "secret");
bool exists = db.UserExists("alice");                     // true
var names   = db.GetUsers();                              // ["alice"] — names only, never hashes

bool rotated = db.ChangeUserPassword("alice", "secret", "better");   // verifies the current one, rotates the salt
bool removed = db.DeleteUser("alice");                    // true once, false the next time
```

`ChangeUserPassword` is the **user's** password, not the database's master password (that is
`DatabaseFactory.ChangePassword`). It needs the current password and issues a fresh random salt, so an old salt+hash pair
cannot be replayed.

**Concurrency, stated plainly.** The store is one document, so a user operation is a read-modify-write of the whole thing:

| Situation | Behaviour |
|---|---|
| Two read-write handles on a **directory** database, one process | Rejected with `DatabaseInUseException` in the default `SingleWriter` mode; with `ConcurrencyMode.MultiWriter` multiple handles can coexist and mutations are serialized per document and re-read inside the gate, so deleting a user through one handle is not undone by a write from the other |
| Two read-write handles on a **`.scdb`** file, one process | Rejected with `DatabaseInUseException` (single-file is single-writer); manage users through one write handle. A read-only handle beside the writer sees committed changes |
| Two **processes** | The cross-process lock allows one read-write writer at a time; the second process is refused with `DatabaseInUseException`. After the writer closes, a new open sees the committed document |

> The user store is a **soft** authorization layer: it separates the applications and clients that share a database, not
> people who already know the master password — anyone with it can decrypt the file.

## 3.4 Metadata & catalog

The catalog (tables, columns, indexes, statistics) is versioned and cached in memory:

- `GetTableMetadata(tablename)` returns column order, types, nullable flags, PK, indexes
- `TableMetadataDto` is **source-generated** for Native AOT (no runtime reflection)
- The v2.0 `VariableLengthSchema` cache avoids re-parsing column layouts on every read

**Client-facing schema discovery (2.3).** `IMetadataProvider` reports the key identity as well as the
shape — `TableInfo.PrimaryKeyColumns` / `UniqueConstraints` / `RowIdColumn` and `ColumnInfo.IsPrimaryKey` /
`IsUnique` / `IsAutoIncrement` / `DefaultValue` / `DefaultExpression`, plus the computed-column and identity fields
`IsGenerated` / `GenerationExpression` / `GeneratedStorage` / `IsIdentity` / `IdentityGeneration` / `IdentityStart` /
`IdentityIncrement` (issue #874) — on both storage layouts. The same
model answers `PRAGMA table_info(name)`, the five `information_schema` constraint views, the gRPC `GetSchema`
RPC and REST `/api/v1/schema`, so no protocol describes a table differently. The persisted catalog also carries what is
not a table — views, stored procedures, the declared index definitions — together with each table's column- and
table-level `CHECK` constraints, so a handle opened after a restart reports the whole schema; those objects are restored
lazily, when the shared parser is created, which is why a read-only metadata handle pays nothing for them. Index
definitions are replayed through the same registration path the DDL uses, so a `UNIQUE` index keeps rejecting duplicates
after a reopen. Full syntax and boundaries:
[`query.md`](query.md) §6.8 and [`server.md`](server.md) §9.7.

## 3.5 Concurrency & threading model

- Multiple concurrent readers are supported, including read-only handles beside a writer
- In the default `SingleWriter` mode, writers are serialized per database and a second read-write handle for a
  directory database in the same process is rejected with `DatabaseInUseException` (a single-file second
  read-write handle is rejected the same way); close the first handle before opening another
- `ConcurrencyMode.MultiWriter` (directory layout only) puts tables on the MVCC store, allowing overlapping
  writers with per-row first-committer-wins conflicts (`MvccWriteConflictException`) and snapshot readers
- `ReadWriteLock` with upgradable semantics; the v2.0 `LookupPositionsUnsafe` fast path
  documents its write-lock contract explicitly
- Use `db.Flush()` + `db.Dispose()` in proper order; dispose of `IDatabase` deterministically

## 3.6 Database lifecycle helpers

| API | Purpose |
|-----|---------|
| `DatabaseFactory.Create(path, password, isReadOnly, config, securityConfig)` | Open or create a database (directory or `.scdb` single-file) |
| `factory.CreateWithOptions(path, password, DatabaseOptions)` | Advanced creation (storage mode, engine, encryption options) |
| `db.Flush()` / `db.ForceSave()` | Durability: flush buffered writes; force checkpoint |
| `db.Dispose()` / `DisposeAsync()` | Close deterministically |
| `db.GetTables()` / `db.GetColumns(table)` | Catalog introspection |
| `db.GetViews()` / `db.GetProcedures()` | Catalog objects: view definitions and stored procedures (name, parameters, body) |
| `db.GetSchemas()` | Schema names (built-in, created and implied by a table name); `TableInfo.Schema` / `LocalName` split each table's name |
| `db.GetSequences()` | Sequences: name, schema, `START WITH`, `INCREMENT BY`, current value and `GetCreateScript()` (issue #874) |
| `factory.CreateBackup(...)` | Consistent backup of a directory or `.scdb` database (see below) |
| `db.GetLastInsertRowId()` | Last inserted row id |
| `db.VacuumAsync(mode)` | Reclaim space / defragment single-file databases |
| `DatabaseOptions.AutoVacuum` / `AutoVacuumMode` / `FragmentationThreshold` | Opt-in guarded automatic maintenance after a durable flush (off by default; see `docs/scdb/PRODUCTION_GUIDE.md` §VACUUM Strategy) |
| `AutoMaintenanceService` | Opt-in background maintenance service with `ILogger`, single-flight, interval and cancellation guards |
| `AutoMaintenanceServiceOptions.IndexOptions` / `AutoIndexMaintenanceResult` | Optional opt-in adaptive index rebuild/drop plan executed by `AutoMaintenanceService`, reported via `LastIndexMaintenance` |
| `db.NeedsLegacyUlidMigration()` / `db.MigrateLegacyUlids()` | Upgrade pre-1.9.5 ULIDs one-time |
| `db.Prepare(sql)` / `ExecutePrepared` / `ExecuteCompiledQuery` | Prepared statement lifecycle |
| `db.ClearQueryCache()` | Drop cached query plans |

> **Backup** has a public API since issue #660 — `DatabaseFactory.CreateBackup` (below) — and repair is still handled
> by `RepairTool` for `.scdb` files ([`docs/scdb/PRODUCTION_GUIDE.md`](../scdb/PRODUCTION_GUIDE.md)). Server-mode
> backup/restore (scheduling, retention, delta backups) stays in the server; see
> [`docs/manual/server.md`](server.md) §9. **Converting** a database between the directory and single-file layouts is
> available through `ScdbMigrator`/`StorageFormatSwitcher` (both layouts persist the same catalogue, so CHECK
> constraints, views, procedures and user stores travel with it), and the same logical copy is the default backup
> mode — see [`docs/migration/MIGRATION_GUIDE.md`](../migration/MIGRATION_GUIDE.md).

### Backups (embedded, issue #660)

```csharp
var result = factory.CreateBackup(
    sourcePath: "/data/app",
    sourcePassword: "pw",
    targetPath: "/backups/app-2026-12-11.scdb",   // .scdb target = single-file, anything else = directory
    targetPassword: "pw-backup",
    mode: BackupMode.LogicalCopy);                 // the default

if (!result.Success)
{
    Console.Error.WriteLine(result.ErrorMessage);  // nothing was written; an existing target is never overwritten
}
else
{
    Console.WriteLine($"{result.TablesCopied} table(s), {result.RowsCopied} row(s) -> {result.TargetPath}");
}
```

Two modes, and the mode names the guarantee:

| Mode | What it does | Guarantee |
|------|--------------|-----------|
| `BackupMode.LogicalCopy` (default) | Replays the schema as DDL, copies the rows with SQL and replays the catalogue (views, declared indexes, procedures, CHECK constraints, user store, auto-increment counters). Either layout, either direction, a different target password. | A new, portable, constraint-checked database. Cost is O(rows); needs both passwords. Works while the source is open. Writes to a temporary sibling path and moves the target into place only when complete, so a failed or killed backup leaves no partial target (issue #1188). |
| `BackupMode.Snapshot` | Copies the `.scdb` file verbatim under an exclusive handle on the source, re-keys the copy to `targetPassword` when it differs from `sourcePassword`, verifies the copy opens, and reports its table and row counts. | Consistent by construction, and O(file). **Refused** while another handle has the database open, and **refused** for a directory database (there is no whole-database handle to serialize against, so a file copy could capture a write in progress). The refusal names the reason and points at `LogicalCopy`. The copy is built at a temporary sibling path and moved into place only when complete (issues #1187, #1188). |

A caller that already holds the database open does not need its path:
`factory.CreateBackup(db, targetPath, targetPassword)` performs the same logical copy through the live handle.
The embedded equivalent of a restore is "open the backup"; scheduling, retention and delta backups are server-side.
