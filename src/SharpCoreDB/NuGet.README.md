# SharpCoreDB 2.3.15 — Performance-First Database Engine

**High-Performance Embedded AND Networked Database for .NET 11 (C# 15)**

> **This is the 2.3.x release line (current: 2.3.15)** — it targets **net11.0 only** with
> **C# 15** (`LangVersion=15.0`, GA). The net10.0 / C# 14 packages are the v2.0 stable
> line, parked on `release/v2.0`. See `docs/net11/UPGRADE.md` for what the .NET 11 line adds.

SharpCoreDB is a modern, encrypted, file-based database engine with SQL support, built for production applications. Now available as both embedded database and network server.

[![NuGet](https://img.shields.io/nuget/v/SharpCoreDB.svg)](https://www.nuget.org/packages/SharpCoreDB)
[![NuGet downloads](https://img.shields.io/nuget/dt/SharpCoreDB.svg)](https://www.nuget.org/packages/SharpCoreDB)
[![.NET 11](https://img.shields.io/badge/.NET-11-blue.svg)](https://dotnet.microsoft.com/download)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)
[![SonarCloud Quality Gate](https://img.shields.io/sonar/quality_gate/MPCoreDeveloper_SharpCoreDB?server=https%3A%2F%2Fsonarcloud.io&logo=sonarcloud)](https://sonarcloud.io/dashboard?id=MPCoreDeveloper_SharpCoreDB)

## What's New in 2.3.x

The 2.3 line is what a database studio actually needs from the engine. Everything below is released on
NuGet.org; the per-version notes live in `docs/CHANGELOG.md`.

- **2.3.15 — milestone: ahead of SQLite on all four CRUD axes of the fair-PK `--pk-default` chart arm.** The
  append-only record read cache (`Storage.RecordReadCache.cs`: generation-invalidated table-file pages, ciphertext
  pages, pooled buffers, writable handles only) answers a point-read record from a cached page instead of one
  `RandomAccess.Read` per record, and the INSERT regression it first caused (`ConcurrentDictionary.IsEmpty`
  acquiring every lock on the buffered per-record `AppendBytes` path) was fixed with one `volatile bool` guard.
  Quiet box, 2×24-rep, 48 pooled reps: INSERT **1.090x** (42/48, p < 0.0001), READ **1.495x** (43/48,
  p < 0.0001), UPDATE **1.451x** (38/48, p = 0.0001), DELETE 1.197x (25/48, p = 0.89 — ahead on the point
  estimate, not yet significant). The milestone was never the goal and was not expected to be reachable.
- **2.3.14 — fair-PK CRUD parity and a DROP TABLE handle fix.** DELETE without a payload decrypt (PK B-tree
  position + length-prefix proof), one-lock contiguous UPDATE commit, the PK point-lookup READ fast path (single
  pread, memoised header probe, no per-read closure), the uniform-slot tombstone commit, the literal-SQL UPDATE
  classifier's span fast paths, the `DROP TABLE` handle fix, the `DatabaseProbe` JSON prefix fix (#768), and the
  fair SQLite INSERT/READ harness arms.
- **2.3.13 — performance, SQLite compatibility and security.** The two published security advisories are closed
  (a single-file database created with a password is encrypted and a plaintext `.scdb` is refused when a password is
  supplied; the ADO.NET instance pool is keyed by database path and exact password), the strict parser refuses SQL it
  cannot read (#685), and SQLite parity reaches scalar functions, `CASE`, `NOT EXISTS`, `group_concat`, correlated
  scalar subqueries and set operations (#709–#723). The PostgreSQL endpoint takes part in transactions and speaks
  Npgsql's protocol (#704–#708); the tool surface (#676) and both-layout process lock (#675) are in; parameters no
  longer travel through SQL text (#674); and the .NET 11 / C# 15 performance campaign trims INSERT/READ/parser
  allocations (#758–#763) under the core package's `PackageValidation` gate (#764, baseline 2.3.12).
- **2.3.12 — a patch release with two fixes you can feel.** A **directory** database is now fully released when you
  dispose it asynchronously: `DisposeAsync()` never closed the cached `<table>.dat` / `<table>.ovf` handles, so
  `DatabaseFactory.ChangePassword` — which swaps the folder on a directory layout — failed with
  `Access to the path '<db dir>' is denied` in any process that had opened the database once (issue #663). Both dispose
  paths now share one teardown, and the swap reports the cause (and retries a transient Windows refusal) instead of a
  bare "access denied". The four SonarCloud vulnerability findings that were open on `master` are fixed at the sink:
  the engine no longer asks the filesystem whether a path exists before using it (the metadata data-file path oracle,
  the vector-artifact directory enumeration, `SingleFileStorageProvider.Open` and the four `Storage` read members).
- **2.3.11 — catalog completeness and backup parity.** Stored procedures reach every metadata consumer:
  `IMetadataProvider.GetProcedures()` (additive default member) and the public `ProcedureInfo` record, populated
  `information_schema.routines`/`parameters` (both answered empty by design), gRPC `GetSchema(include_procedures)`,
  REST `?includeProcedures=true`, and the ADO.NET `Views`/`Procedures` collections (the procedure one carries
  DDL-ready parameter declarations). The embedded engine gets a real backup API — `DatabaseFactory.CreateBackup` with
  `BackupMode.LogicalCopy` (the default) and `BackupMode.Snapshot`, the latter refused with its reason while the
  database is open and for the directory layout, never a silently torn copy — plus a live-handle overload for a
  database you already have open. `SharpCoreDB.Client` wraps the server's backup RPCs
  (`ListBackupsAsync`/`StartBackupAsync`/`RestoreBackupAsync`) over the connection's own channel and token.
- **2.3.10 — log hygiene.** `ExecuteQuery` no longer writes the first row's column value into the batch log: it reports
  `result set contains data` or `result set is empty` instead (CodeQL alerts 156 and 157, both pointing at that line).
- **2.3.9 — catalog persistence, vector-index artifacts and honest projections.** CHECK constraints, views, stored
  procedures and index definitions survive a reopen on both storage layouts, and so does the **built vector index**: the
  HNSW graph is serialized with a SHA-256 fingerprint of the vector column, restored on open instead of rebuilt, and
  discarded when the vectors moved. A cross-layout migration is a real logical copy that takes both master passwords, an
  existing database's password can be changed in place, single-file storage enforces `UNIQUE` and hosts a user store, and
  four join shapes that used to answer with **no rows** are fixed (empty joined side, join after a derived table, chained
  `FULL`/`LEFT OUTER`, `ON` literals). The dependency set is on the newest stable with no deprecated or vulnerable package.
- **2.3.7 — hardening and studio parity.** An unevaluable `WHERE` raises instead of returning every row, `COUNT(*)`
  keeps the rest of the select list and honours its alias, `VACUUM;` is valid, an empty result set reports its
  columns, a table name can no longer escape the database directory, and the 512-byte `.scdb` header is written
  deterministically — it used to be copied from an over-read of the 432-byte struct, which put stack memory in the
  file and could abort the process with `AccessViolationException`.
- **2.3.6** — the .NET client ends its server session on close (a best-effort `Disconnect`), so a graceful
  close releases the storage transaction immediately; the engine assembly reports its real version.
- **2.3.5** — an abandoned session no longer leaves the storage transaction open: every removal path rolls
  it back, and a reaper runs the 30-minute expiry sweep.
- **2.3.4** — C# 15 GA, a unit-test suite for the server-core code, Stryker coverage, and the server
  integration suite wired into CI on three operating systems.
- **2.3.3** — real gRPC transactions, `sqlite_master` over gRPC, zero-row projections, real column types,
  bounded execution, real `rowsAffected`.
- **2.3.2** — the container release path: `Connect` is public, the minted JWT travels in
  `ConnectResponse.access_token`, and the grant check shares the session rule.
- **2.3.1** — the patch that re-ran issue #546's own cases against the published 2.3.0: a committed
  transaction no longer destroys the primary-key index, a folded constant `DEFAULT` converts to the column's
  type, `ALTER TABLE … ADD/DROP COLUMN` keeps existing rows readable, and a rolled-back insert stays gone
  after a reopen.
- **2.3.0 — schema discovery.** `ColumnInfo`/`TableInfo` carry the key identity (`IsPrimaryKey`, `IsUnique`,
  `IsAutoIncrement`, defaults, `PrimaryKeyColumns`, `UniqueConstraints`, `RowIdColumn`),
  `PRAGMA table_info(name)` answers on both storage layouts, the `information_schema` constraint views are
  populated, `CREATE TABLE … DEFAULT` is parsed/enforced/persisted, a column-level `REFERENCES` is honoured,
  a bare `OFFSET` is rejected, lower-case SQL keeps its clauses, and single-file `ALTER TABLE` persists.

```sql
-- 2.3.0, both storage layouts
CREATE TABLE notes (
    id      INTEGER PRIMARY KEY,
    title   TEXT NOT NULL DEFAULT 'untitled',
    body    TEXT,
    created TEXT DEFAULT (2 * 3)      -- folded constants are evaluated
);
PRAGMA table_info(notes);              -- id, title, body, created with types + NOT NULL
ALTER TABLE notes ADD COLUMN pinned INTEGER NOT NULL DEFAULT 0;   -- persisted, rows re-shaped
```

## What's New in 2.2.0

A minor release: the .NET 11 dependency majors (**EF Core / ASP.NET Core / Extensions 11.0.0**,
**Aspire.Hosting 17.0.0**, **MailKit/MimeKit 5.0.0**, **Serilog 11.0.0**), **EF Core 11 compatibility** for the
provider, and **option 2 of issue #525** — an unquoted value in `UPDATE … SET` / `INSERT … VALUES` is now
evaluated as an expression, the way SQLite evaluates it:

```sql
CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER, s TEXT);
INSERT INTO t (id, n) VALUES (1, 2 * 3);   -- INTEGER: stores 6 (was an error)
INSERT INTO t (id, s) VALUES (1, 'x');
UPDATE t SET s = upper(s);                 -- TEXT: stores 'X'
```

A bare word that names no column (`SET status = active`) keeps the lenient literal reading, where SQLite itself
raises *"no such column"*; an unquoted date in a `DATETIME` column stays a date. `ExecuteBatchSQL`'s INSERT
fast path follows the same rule, and a multi-argument call such as `substr('abcdef', 2, 3)` in a VALUES tuple is
one value. Validated by **4,886 tests / 0 failed / 6 skipped across all 17 test projects**, including a
**511-case differential matrix**.

## What's New in 2.1.4

**Quoted identifiers are no longer catalogued with their quoting**, so a schema generated by a query builder
works end to end. `CREATE TABLE [notes] ([id] INTEGER, [body] TEXT)` — what linq2db's SQLite dialect, EF Core
and FluentMigrator emit — used to register the table as `[notes]` and the columns as `[id]`/`[body]`, while
every later statement resolves the bare names: on a data source that is not a `.scdb` file the INSERT threw
*Table notes does not exist*, then `ArgumentOutOfRangeException` from a `-1` column index. `CREATE TABLE` and
`ALTER TABLE … ADD COLUMN` now read the name as one identifier token, quoted names with spaces included.
Found by re-running issue #497's own reproduction against the 2.1.3 packages; pinned by
`QuotedIdentifierDdlTests` (11 cases, 9 red before) and the reporter's no-password `StorageTests` case.

## What's New in 2.1.3 — LINQ to DB executes on SharpCoreDB

The **LINQ to DB adapter executes on SharpCoreDB** instead of on a SQLite file. `SharpCoreDBDataConnection`
used to pass its connection string to `ProviderName.SQLite`, which resolves to Microsoft.Data.Sqlite and the
native `e_sqlite3` library: a password was refused, and without one the rows landed in an unencrypted
`SQLite format 3` file. linq2db still generates the SQL with its SQLite **dialect**; the connection, the file
and the AES-256-GCM encryption are SharpCoreDB's.

```csharp
await using var db = new SharpCoreDBDataConnection("Data Source=app.scdb;Password=…");
await db.CreateTableAsync<Note>();
await db.InsertAsync(new Note { Id = 1, Body = "it's a probe" });
```

Seven engine defects that blocked generated SQL are fixed with it: pretty-printed `INSERT`s, SELECT-list
projection (order and aliases), bare and negated boolean `WHERE`, `LIKE … ESCAPE`, scalar `EXISTS`, hex
`byte[]`/`Guid` literals, and a reader that threw `Invalid read position` when asked for a type before the
first `Read()`. Full list: `docs/CHANGELOG.md` › `[2.1.4]`.

## What's New in 2.1.2

**A data-correctness patch with no API changes** — a bound text parameter now reaches storage exactly as
you passed it:

- **A bound string holding an apostrophe, a doubled quote or a backslash is no longer re-scanned as SQL.**
  `ExecuteSQL(sql, parameters)` does not bind at the engine level: it renders each value into the
  statement text and hands that text to the ordinary parser, so the formatter and the statement scanners
  have to agree about escaping. They disagreed — the `VALUES` scanner dropped the quote of a doubled pair
  and let a backslash suppress a quote toggle — and the damage was silent rather than an error: a passage
  written through a parameter could land in the **neighbouring column**, and a value ending in a backslash
  could not be written at all. One scanner (`Services/SqlLiteralScanner.cs`) now owns SQL's and SQLite's
  rules and every literal reader on the statement path uses it: the `VALUES` / `SET` splitters, the
  matching-parenthesis scan, all four parameter extractors, the batch `INSERT` parsers,
  `FastSqlLexer.ReadString`, the expression tokenizer, the `WHERE` tokenizer — which used to split on
  spaces and truncate *any* quoted value at its first space — and the server's `$n` → `?` translation.

  ```csharp
  // 2.1.1: the value landed in the next column, or the statement threw
  //        "Mismatched parentheses in VALUES clause".
  // 2.1.2: it round-trips byte-for-byte, and so does every Windows path.
  db.ExecuteSQL("INSERT INTO Docs (Id, Body) VALUES (@id, @body)", new Dictionary<string, object?>
  {
      ["@id"] = 1,
      ["@body"] = @"It's C:\src\app\, see docs\draft.pdf"
  });
  ```

- **A parameter holding a single quote no longer stores an empty string.** `ParseValue` removes exactly
  one quote pair and collapses the doubling; the old strip loop removed every edge quote, so a value of
  `'` stored `""` and `'it''s'` reached storage as `it''s`. A quoted empty literal (`''`) now stores an
  empty string, as SQLite does, where a trailing `''` used to become `NULL`.
- **`UPDATE … SET col = @v` splits at the first `=`**, not at every `=` — a value containing `=` used to
  drop that assignment silently. A tuple that cannot fit its statement now throws before any row is
  written, naming the table, the tuple index, both counts and the column list, instead of shifting
  values right.
- **Verified on this tree:** core **2,107** tests / 0 failed, VectorSearch **255** / 0, EF Core **116** /
  0, linq2db **24** / 0; `SharpCoreDB.CI.slnf` builds clean. A two-file runnable reproduction with the
  before/after console output ships in `docs/sharpcoredb-known-issues.md` §7, and the consumer that
  reported it — SharpAgent's code-evidence index, which writes source text and Windows paths as `TEXT` —
  runs its 144 indexing tests green against this build with no code change.
- Full list: `docs/CHANGELOG.md` › `[2.1.2]`.

## What's New in 2.1.1

**A patch release with no API changes**, cut from the commits since the `v2.1.0` tag:

- **A `float[]` parameter bound to a `VECTOR(n)` column now arrives as a vector.** It used to be
  formatted as the literal text `"System.Single[]"`, and a `VECTOR(N)` column stored nothing that
  could be read back (the vector case was missing from eight row codecs, five tokenizers, the
  single-file JSON reader and both parameter binders).
- **`ORDER BY vec_distance_*() LIMIT k` now reaches the vector index**, and `CREATE VECTOR INDEX`
  builds one. The planner branch had been stubbed out and was never wired to `SqlParser`, so both
  paths silently declined and every query scanned. What an ascending top-k cannot answer — a `DESC`
  order, a non-empty `WHERE` — still falls back to a full scan instead of returning a wrong shape.
- **`information_schema` is answered by the engine itself**, so the embedded API and the REST
  endpoint see the same catalog the PostgreSQL handshake does.
- **The 18 % coverage floor is measured and enforced in CI** (`.github/workflows/ci.yml` +
  `tools/measure-coverage.ps1`), instead of being carried unmeasured.
- **Re-verified on the 2.1.1 tree:** build 0 errors, `pack` produces 27 packages, and **2,532 tests
  / 0 failed** across the four CI suites (core 2,137 · VectorSearch 255 · EF Core 116 · linq2db 24).
- Full list: `docs/CHANGELOG.md` › `[2.1.1]`.

## What's New in 2.1.0

- **The fixed-width inline capacity now ships at 16 by default on both storage paths.** A
  fixed-width record used to keep *every* variable-length value in the overflow arena; short values
  now live in the record slot. Measured on the tracked batched shape (20,000 rows, 1,000
  rows/statement, median of 5): **62,545 → 70,145–74,634 rows/s (+12 to +19 %)** and the arena file
  halved (1,006,670 → 488,890 B) for a 2.4× larger table file. `0` remains available per database
  for the historical layout.
- **The overflow arena no longer opens its file once per value.** `IOverflowArena.WriteMany`
  receives a row's payloads at once and appends them with a single `AppendBytesMultiple` call;
  the profiler's `arena-append` call count fell from 3 per row to **exactly 1**. Measured
  **1,428 → 523.51 µs/row** on the fixed-width multi-row INSERT path (**2.73×**).
- **The fair-PK write path is now ahead of SQLite on UPDATE and DELETE.** In-place record
  updates plus deferred index maintenance put the fixed-width layout at **~0.8× SQLite UPDATE**
  and **~0.5× SQLite DELETE** (median-of-3, product-default regime). The legacy
  variable-length layout and the PageBased engine remain behind on UPDATE and are tracked openly
  in `docs/performance/INSERT_UPDATE_PERFORMANCE_PLAN.md`.
- **`INSERT` remains the open column.** The batched multi-row shape converts to a measured win,
  the single-row statement path does not (the residual is the SQL/engine path plus per-value
  write-through durability, not the I/O). Recorded rather than glossed.
- **Validation:** the RC.3 record carried into 2.1.0 unchanged — **2,897 tests across 16 suites, 0 failed,
  0 errors, 16 skipped** (core 1,916), plus the comparative / fair-PK / pure-default / PageBased /
  multi-row harness arms and the write-path regression gate (PASSED). Re-verified on the 2.1.0 tree:
  build 0 errors and **2,383 tests / 0 failed** across the four CI suites (core 1,995 · VectorSearch 248 ·
  EF Core 116 · linq2db 24).
- Full report: `docs/CHANGELOG.md` (`[2.1.0-RC.3]` / `[2.1.0]` for the RC.3 validation record).

## What's New in 2.0.0.2

- **Commit & overwrite writes are batched per storage page** — tombstone markers (C5) and buffered
  in-place UPDATE overwrites (C6) are flushed with one write per touched page instead of one/two
  pwrites per row; the fixed-width contiguous path (B8/B9) no longer does a B-tree search per key
  (decode verification instead) and removes PK entries with one `DeleteBulk`.
- **Legacy (variable-length) ascending-PK batches** resolve with one sequential decode pass +
  early exit; duplicate-key hash removal is no longer quadratic.
- **Production hardening** — `StorageEngineType.Auto` never silently selects PageBased (not yet
  OLTP-ready); upgrade/downgrade policy documented with format-compat regression tests; a
  pure-default-config benchmark arm (`--pk-default`) and a same-window interleaved A/B mode
  (`--pk-ab`) now guard the numbers.
- **Reopen data-integrity fixes** — a reopen round-trip hardening sweep fixed three silent-data-loss
  edge cases: empty TEXT/BLOB values no longer truncate the overflow-arena reload; the single-file
  fixed-width overflow arena persists freed slots as markers (no misaligned zero gaps); and legacy
  (1.x-upgrade) variable-length tables purge older row versions when a row is deleted, so deleted
  rows can no longer resurrect after a reopen. Locked in by the new `ReopenRoundTripMatrixTests`
  and outbox/CQRS integration coverage.
- **Measured performance (fair-PK, median-of-3, tuned harness):** UPDATE **~163–245K ops/s**,
  DELETE **~106–172K ops/s**, INSERT **~125–152K ops/s**, READ **~72–110K ops/s**. Honest
  default-config caveat: the pure default config runs ~1.3–1.6x slower (file-level wrapper still
  pays AES work while per-record at-rest encryption is off — `NoEncryptMode` root cause, P3d).
- Full report (incl. the 2.x-vs-1.9.x major steps): `docs/CHANGELOG.md` › `[2.0.0.2]`.

## What's New in 2.0.0.1

### 🚀 Performance-first engine
- v2.0 closes the v1.x benchmark gap: point reads **beat SQLite** on the default engine, batch INSERTs
  are at parity, and the WP10–WP13 storage-engine work narrowed single-row UPDATE/DELETE to ~1–2x SQLite.
- Zero-allocation struct-row SQL reads via `ExecuteQueryStruct`.
- Batch UPDATE / READ / INSERT fast paths: position-aware batch `UPDATE`, zero-deserialize in-place
  field patches, direct hash-index point lookups and memoized SQL normalization (B7–B9).

### 🔒 Envelope encryption + full at-rest encryption
- **Password-based key model**: `DatabaseOptions.EncryptionPassword` creates a random per-file
  data-encryption-key (DEK) wrapped by a PBKDF2-HMAC-SHA256-derived key (per-file salt, OWASP-2024
  iteration default). Raw `EncryptionKey` mode remains fully supported.
- **Full at-rest metadata encryption** (beyond issue #341's block data): the block registry,
  free-space map and WAL are encrypted too (`EncryptionMode = 2`), so block/table names, offsets,
  lengths and allocation patterns are not visible in plaintext on disk.
- **Key & password rotation**: `IDatabase.ChangeEncryptionPasswordAsync(...)` re-wraps the DEK (O(1),
  no data rewrite); `IDatabase.RotateEncryptionKeyAsync(...)` fully re-keys the database via a
  crash-safe temp-file swap.
- Wrong key/password now fails loudly at open (GCM authentication failure).

### 📦 Block-level compression (Issue #344)
- Transparent per-block **Brotli / GZip / Zstd** compression for single-file (`.scdb`) storage — applied before
  encryption on write, removed after decryption on read.
- Configurable presets: `DatabaseOptions.BlockCompressionLevel` / `MetadataCompressionLevel`
  (`Fastest`, `Optimal`, `SmallestSize`); `CompressionThreshold` controls the minimum block size.
- Compressed and uncompressed blocks can coexist in one file; defaults to `None` (backward compatible).
- New options: `DatabaseOptions.BlockCompression`, `CompressionThreshold`, `BlockCompressionLevel`.

### ⚙️ Configurable metadata sizing (Issue #345)
- The FSM, Block Registry and Table Directory are no longer hard-coded to 4 pages:
  `FsmSizePages`, `BlockRegistrySizePages` and `TableDirectorySizePages` support databases beyond 512 MB.
- Minimum file extension is now byte-based (~10 MB) regardless of `PageSize`.

## 🚀 Key Features

✅ **Embedded Database** - Single-file storage, no server required  
✅ **Network Server Mode** - gRPC/HTTP/WebSocket protocols (NEW!)  
✅ **Encrypted** - AES-256-GCM encryption built-in  
✅ **SQL Support** - Full SQL syntax, prepared statements  
✅ **High Performance** - 6.5x faster than SQLite for bulk operations  
✅ **Modern C# 15** - Latest language features, NativeAOT ready  
✅ **Cross-Platform** - Windows, Linux, macOS, ARM64 native  
✅ **Production Ready** - 5,772 tests, zero known critical bugs  
✅ **Multi-Language** - .NET, Python, JavaScript/TypeScript clients  

## 📊 Performance

- **Bulk Insert (1M rows):** 2.8 seconds
- **Analytics (COUNT 1M):** 682x faster than SQLite
- **Vector Search:** 50-100x faster than SQLite
- **Metadata Compression:** <1ms overhead
- **gRPC Query Latency:** 0.8-1.2ms (p50)
- **Concurrent Connections:** 1000+ (server mode)

## 🔗 Package Ecosystem

This package installs the core database engine. Extensions available:

**Functional Programming (NEW in v1.9.6):**
- **SharpCoreDB.Functional** - Functional façade with `Option<T>`, `Fin<T>`, and `Seq<T>`-style APIs
- **SharpCoreDB.Functional.Dapper** - Functional Dapper adapter module
- **SharpCoreDB.Functional.EntityFrameworkCore** - Functional EF Core adapter module

**Server Mode (NEW!):**
- **SharpCoreDB.Server** - Network database server with gRPC/HTTP/WebSocket
- **SharpCoreDB.Client** - .NET client library (ADO.NET-style)

**Analytics & Search:**
- **SharpCoreDB.Analytics** - 100+ aggregate & window functions (C# API; not SQL functions) (150-680x faster)
- **SharpCoreDB.VectorSearch** - SIMD-accelerated semantic search (50-100x faster)
- **SharpCoreDB.Graph** - Lightweight graph traversal (30-50% faster)

**Distributed Features:**
- **SharpCoreDB.Distributed** - Multi-master replication, sharding, transactions
- **SharpCoreDB.Provider.Sync** - Dotmim.Sync integration (bidirectional sync)

**Optional Integrations:**
- **SharpCoreDB.EntityFrameworkCore** - EF Core provider
- **SharpCoreDB.Extensions** - Helper methods and utilities
- **SharpCoreDB.Serilog.Sinks** - Database logging sink

## 🌐 Multi-Language Support

**Python Client (PyPI):**
```bash
pip install pysharpcoredb
```

**JavaScript/TypeScript (npm):**
```bash
npm install @sharpcoredb/client
```

## 📚 Documentation

**Full docs:** https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md

**Server Quick Start:** https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/server/QUICKSTART.md

**Canonical package docs:**
- [Core documentation index](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/README.md)
- [Event Sourcing package guide](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/src/SharpCoreDB.EventSourcing/README.md)
- [Projections package guide](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/src/SharpCoreDB.Projections/README.md)
- [CQRS package guide](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/cqrs/README.md)

## 💻 Quick Example

```csharp
using SharpCoreDB;

// Create database
var factory = new DatabaseFactory();
var db = factory.Create("myapp.scdb", "master-password");

// Execute SQL
db.ExecuteSQL("CREATE TABLE users (id INT PRIMARY KEY, name TEXT)");
db.ExecuteSQL("INSERT INTO users VALUES (1, 'Alice')");

// Query data
var results = db.ExecuteQuery("SELECT * FROM users WHERE id = 1");
foreach (var row in results)
{
    Console.WriteLine($"{row["id"]}: {row["name"]}");
}

db.Flush(); // Persist to disk
```

## 🏆 Production Features

- **ACID Compliance** - Full transaction support with WAL
- **Backup & Recovery** - Point-in-time recovery, checkpoint management
- **Concurrency** - Thread-safe operations, connection pooling
- **Multi-Tenant** - Row-level security, schema isolation
- **Enterprise Sync** - Bidirectional sync with PostgreSQL, SQL Server, MySQL
- **Monitoring** - Health checks, metrics, performance stats

## 🔒 Security

- AES-256-GCM encryption for sensitive data
- Password-based key derivation (PBKDF2)
- No plaintext passwords or keys in memory
- Audit logging support

## 📈 Performance Optimizations

- Tiered JIT with PGO (1.2-2x improvement)
- SIMD vectorization where applicable
- Memory-mapped I/O for fast reads
- Batched writes for high throughput
- Query plan caching

## 🛠️ Use Cases

- **Time Tracking Apps** - Embedded, encrypted, offline-first
- **Invoicing Systems** - Multi-tenant, backup-friendly
- **AI/RAG Agents** - Vector search, knowledge base
- **IoT/Edge Devices** - ARM64 native, minimal footprint
- **Mobile Apps** - Sync with cloud database
- **Desktop Applications** - Single-file deployment

## 📦 Installation

```bash
dotnet add package SharpCoreDB --version 2.3.15
```

**Optional companion packages:**

```bash
dotnet add package SharpCoreDB.Functional --version 2.3.15
dotnet add package SharpCoreDB.Functional.Dapper --version 2.3.15
dotnet add package SharpCoreDB.Functional.EntityFrameworkCore --version 2.3.15
dotnet add package SharpCoreDB.Graph.Advanced --version 2.3.15
```

## 🔄 Upgrading from v1.9

**Backward compatible for existing databases — with one important note:**

- **Directory-storage databases** open unchanged (the table file format is byte-for-byte identical).
- **Single-file (`.scdb`) databases** are migrated automatically to the v2 dynamic-metadata format on
  first open; the original file is preserved as `<file>.backup`. The migration is **one-way** — after
  opening with v2.0.0.1 the file can no longer be read by v1.9 (use the `.backup` for a v1.9 copy).
- The public API is **additive** (`EncryptionPassword`, `BlockCompressionLevel`, `MetadataCompressionLevel`,
  `BlockCompressionMode.Zstd`, …) — existing application code compiles and runs unchanged.

## 🐛 Bug Reporting

Found an issue? Report it on GitHub: https://github.com/MPCoreDeveloper/SharpCoreDB/issues

## 📄 License

MIT License - See LICENSE file in the repository

## 🙏 Contributing

We welcome contributions! Check the repository for contribution guidelines.

---

**Latest Version:** 2.3.15 (December 2026)  
**Target:** .NET 11 GA / C# 15 (GA)  
**Tests:** core suite 5,551 / 0 failed / 0 errors / 1 skipped (2026-12-18) · full CI suites run on release  
**Status:** ✅ Released — 2.3.15 (net11.0-only performance line)  
**Versioning:** SharpCoreDB now uses 4-part versions (`n.n.n.n`).



