# SharpCoreDB Project Status

**Version:** 2.3.24 (`master`, net11.0 / C# 15) · 2.0.0.3 (net10.0 / C# 14 stable, parked on `release/v2.0`)
**Status:** ✅ v2.3.24 release (2027-01-02) · ✅ p1 durability fixes #1287/#1289 confirmed by the reporter · ✅ change notifications, cross-node fan-out, change-feed bridge, automatic maintenance, DELETE slot reuse and SIMD VNNI/SVE2 · ✅ SonarCloud gate OK · ✅ v2.0 stable line parked on `release/v2.0` · ✅ Performance-first line
**Last Updated:** January 2, 2027

**Definition of done:** this project — like every project in this repository — is finished only when **Sonar is green**:
the SonarCloud quality gate `OK` on every condition, `security` / `reliability` / `maintainability` all at **A**, **0
open vulnerabilities** and every security hotspot reviewed. A green build and a green suite are necessary, not
sufficient. The rule and the commands that read the gate are in
[`../.clinerules/40-definition-of-done.md`](../.clinerules/40-definition-of-done.md); the running state of the gate is in
[`quality/SONAR_AND_COVERAGE.md`](quality/SONAR_AND_COVERAGE.md).

## Current Status

**The Sonar gate is green, read on `master` on 2026-12-31.** `status = OK` on every
condition, with **0 open vulnerabilities**; the PR #1225 gate was also `OK` with **0 open issues**.
The 2.3.22 work cleared the two `S6680` findings that had kept the gate red: the HTTP backup `database` name had been
carried through the registry's dictionary lookup into `instance.Database.Flush()` and the fixed-width loops. The
registry now resolves exact names from its untainted entries, with the same ordinal comparison and no engine hot-path
change (`src/SharpCoreDB.Server.Core/DatabaseRegistry.cs`, PR #1111). Earlier, 2.3.12 had cleared four real security
sinks — see [`quality/SONAR_AND_COVERAGE.md`](quality/SONAR_AND_COVERAGE.md) › *State 2026-12-29* and *State 2026-12-12*.

**2.3.24 release (2027-01-02).** A reliability and feature release on the .NET 11 / C# 15 line:

- **Crash durability (p1):** single-file `FullSync` statements are durable flush points (#1287) and directory
  whole-file metadata writes use an atomic temporary-file replace, so a killed process can no longer leave an empty
  `meta.dat` (#1289); the reporter (CastleSoft) confirmed both fixes across kill matrices (100/100 acknowledged rows
  kept; 0/320 unopenable databases).
- **Change notifications and streaming:** optional, off-by-default server change notifications with gRPC/WebSocket/
  PostgreSQL-wire subscriptions and resume tokens (#1230–#1243), TLS-only cross-node fan-out (#1244–#1249) and the
  EventSourcing/CQRS/Projections change-feed bridge (#1250–#1254).
- **Storage, maintenance and performance:** opt-in DELETE slot reuse and PageBased metrics (#1260–#1264), optional
  automatic maintenance with guarded VACUUM and adaptive index plans (#1267–#1272), single-file concurrent flush
  integrity, and faster catalog reads of many tables.
- **SIMD and SQL details:** AVX-VNNI/AVX-512 VNNI/SVE2 quantized kernels and SVE2/NEON binary Hamming (#1255);
  chaos/differential SQLite fixes (#1274–#1280, #1285–#1286) and the JS client `glob` security bump.

The SonarCloud gate on `master` is `OK` (read 2027-01-02) — see [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.24]`.

**The previous release was `2.3.23` (2027-01-01, scheduled release PR + PR #1225 fix sweep + PR #1226 documentation audit).**
Issues #1181–#1222 are fixed, regression-tested and closed: Graph edge-table traversal and GraphRAG
validation/idempotent init; FullTextIndex duplicate ids; distributed 2PC prepare/commit, replica/shard validation;
embedded backup snapshot re-keying/counts and atomic temporary-target copies; Serilog sink database ownership;
Functional SQL `IS SOME`/`IS NONE`/`MATCH` rewrites; Analytics `SUM`/`AVG` floating-point and overflow handling;
tokenizer scientific/dotted/slash tokens; `Error` equality operators; password hasher empty-hash handling; single-file
truncation detection on open; outbox payload-hash ids and shared retry-policy validation; in-memory event-store
validation; projection runtime names; directory single-writer enforcement; Provider.Sync metadata type/primary-key
mapping and killed-sync recovery; README quick-start corrections; protocol deduplication; backup client
integrity/kind parsing; `NetworkServer` gRPC-port startup guard; ADO.NET factory registration; EF Core
concurrency-token predicates and zero-row concurrency exceptions; FluentMigrator SQLite generator registration. The
documentation audit updated active docs, package READMEs and examples so resolved behaviour no longer appears as a
current shortcoming. All 38 issues are closed and CI (Windows/macOS/Ubuntu Build and Test, Coverage, Locale, Server
Compatibility Smoke, CodeQL, Codecov patch) and SonarCloud are green — see [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.23]`.

The **previous release was `2.3.22` (2026-12-29)** — **PostgreSQL-wire security, SQL/JSON, EF Core 11 and parity**.
PostgreSQL-wire sessions now require TLS and password authentication (GHSA-7fhm-ff59-2gx2) and support
SCRAM-SHA-256; role/tenant/database-grant authorization and RLS-safe catalog routing are enforced (GHSA-xxm7-gph5-rvqp),
and single-file wire `ROLLBACK` discards writes and DDL. SQL/JSON ships constructors, accessors, aggregates, path
indexes and table-valued `json_each`/`json_tree` across the Native and T-SQL profiles; EF Core 11 gains JSON columns
and SQL/JSON translations, vector mapping/search, temporal and complex-type mappings, ordered string aggregation and
the full migrations generator. DiskANN indexes are configured/persisted with optional sq8 traversal, vector indexes
stay in step with writes and filtered graph queries, covering and filtered B-tree indexes plus usage statistics land,
and T-SQL/SQLite parity expands (one `WHERE` evaluator, DDL in transactions, trailing semicolons). Single-file
`ROLLBACK` and registry-flush race fixes are pinned by `RollbackDurabilityTests` and
`RegistryFlushTransactionBoundaryTests`. Notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.22]`.

**Performance status (2026-12-30, provisional NOISY ARM64 box):** the Spec 019 SQLite-parity epic's fair-PK
product-default encrypted arm now measures INSERT **1.14x**, READ **1.04x**, UPDATE **1.09x** and DELETE **1.79x**
vs same-run SQLite (warm-up + median of three 16-rep runs; paired medians, wide ranges). This includes the
T025 cache-invalidation follow-up fix (`469ee272`), which restored UPDATE/DELETE from 0.72x/1.10x to the
pre-T025 control levels (1.10x/1.77x). The later rounds also delivered parameterized UPDATE ~470 -> ~37k ops/s,
parameterized DELETE ~3.4k -> ~43.6k ops/s, mixed workload 0.0039x -> 0.1687x SQLite and deleted-key point read
~387 ms -> ~2.4 ms. Every benchmark claim remains provisional until re-measured on a QUIET box; see
[`manual/performance.md`](manual/performance.md) §7.1 and §7.11–§7.14 and
[`performance/WORKLOG.md`](performance/WORKLOG.md).

The **previous release was `2.3.21` (2026-12-26)** — **crash-atomic transactions on both layouts, SQL Server's
covering-index DDL and grouped `ORDER BY` NULLS/COLLATE**. A process kill during a transaction no longer destroys or
half-applies a database: single-file logs only the pages a transaction changes to a reused undo log
(`<db>.scdb.txn.bak`, a header with the file's old length and a CRC per entry, one write and one flush per captured
range) and replays them on the next open; directory storage commits through one `batch.commit` journal whose end
marker is the commit point; a 2.3.20 whole-file image is restored only after block-by-block verification (#930; 2.3.20
was unlisted on NuGet). `CREATE [UNIQUE] [NON]CLUSTERED INDEX ... INCLUDE (...)` is accepted: the included columns are
validated and stored with the definition (`PersistedIndexDto.IncludedColumns`), `information_schema.indexes` reports
`included_columns`, and `CREATE CLUSTERED INDEX` is refused with its own message (#931). A grouped `ORDER BY` reads
`NULLS FIRST|LAST` and `COLLATE`. Pinned by `TransactionCrashAtomicityTests`, `RandomKillLoopTests` and
`CreateIndexIncludeClauseTests`. Core suite on the release tree: 10 081 tests, 0 failed, 1 skipped.
Notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.21]`.

The **2.3.20 release (2026-12-25)** was **a patch on the concurrent-writers release**: multi-writer
transactions on the MVCC store for every embedded entry point (ADO.NET `BeginTransaction()`, SQL `BEGIN`, the engine
API and EF Core, with per-connection handles; #927, #929), a single-writer directory refused as MultiWriter before
anything is written, with `DatabaseFactory.ConvertToMultiWriter` to convert one (#926), and crash-atomic uncommitted
transactions on both layouts (`batch.undo` journal and the single-file pre-transaction image; #928). 2.3.20 was
unlisted on NuGet.org after the #930 report.

The **2.3.18 release (2026-12-25)** was **the concurrent-writers release (requirement R-CW, issue #917) plus
a PostgreSQL-wire feature pass**. `ConcurrencyMode.MultiWriter` puts a database's tables on an MVCC store:
commit-LSN snapshots, append-only row versions with per-row first-committer-wins conflicts, a crash-safe log that is its
own WAL, durable `DROP TABLE`, secondary indexes on the store, one shared `WHERE` evaluator for both layouts, and the
server hosting that layout — a session's transaction is its own handle on the store, a write conflict answers retryable
`40001` (gRPC `Aborted`), and the kill -9 / restart harness runs on it. `SELECT … FOR UPDATE [NOWAIT | SKIP LOCKED]`
locks rows rather than the database; a write statement's `IN (SELECT … FOR UPDATE SKIP LOCKED)` (literal or bound
`LIMIT $n`) and a `WITH` CTE body carrying the clause claim the rows they chose, so queue workers skip each other's rows.
Over the **PostgreSQL wire**: advisory locks (`pg_advisory_xact_lock`/`pg_advisory_lock`, the shared variants,
`pg_advisory_unlock_all()`, `hashtext`/`hashtextextended` keys), `LISTEN`/`NOTIFY` with transactional delivery, row-level
security through `CREATE POLICY`/`DROP POLICY`, a `NoticeResponse` when a row-locking clause is dropped, and the kill -9
durability suite (#912–#916, #920). A closed connection gives its session back and a tenant at its session quota is
refused with `53300` (#925); a `WITH … UPDATE … RETURNING` answers its rows instead of breaking the connection. **EF
Core**: `DateTime` UTC instants, `DateTimeOffset`, `DateOnly`, `TimeOnly` and `TimeSpan` round-trip, plain and nullable
(#922, #924), and two live `DbContext`s on one file share the process-wide engine pool (#918). **Single-file storage**:
`DROP TABLE` takes the table's blocks with it (#919). **Queue-safe writes**: `SELECT CHANGES()` and `ExecuteNonQuery()`
report the connection's own last statement on any thread (#923). Suites on the release tree: 15 projects, 12 800 tests,
0 failed; `SharpCoreDB.CI.slnf` 0 errors. Notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.18]`.

The **previous release was `2.3.17` (2026-12-24)** — **the schema and metadata contract (issue #874) plus a
PostgreSQL-wire catalog pass**: schemas end to end (`TableInfo.Schema`/`LocalName`, `CREATE SCHEMA`/`DROP SCHEMA`,
schema-qualified tables, views, indexes, sequences and procedures on both layouts, in `information_schema`, `pg_catalog`
and gRPC), sequences and `GENERATED … AS IDENTITY`, computed/identity column metadata,
`ALTER TABLE … ADD [CONSTRAINT name] …` / `DROP CONSTRAINT`, the PostgreSQL-shaped catalog (`pg_sequences`, `CALL` and
`pg_get_functiondef`, index access methods, hex `bytea` literals, `RETURNING *`), the single-file durability fixes
(#899, #903–#906), culture-invariant EF Core SQL literals and the WebAdmin removal from `SharpCoreDB.Server`.
Notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.17]`.

The **previous release was `2.3.16` (2026-12-22)** — **the SQLite/PostgreSQL/T-SQL compatibility release**. A live
**SQLite syntax oracle** checks every corpus case against real SQLite 3.55 on both storage layouts, the
**PostgreSQL wire** answers its catalog queries (`pg_class`, `pg_attribute`, `pg_constraint`, `pg_proc`, `pg_index`,
…) from the real catalog rows, and the **dialect-profile** foundation ships with the **PostgreSQL** (Phase 3a) and
**T-SQL** (Phase 4) profiles next to Native/Sqlite (spec 010), including dialect and SQLite-rowid selection through
ADO.NET, EF Core and server configuration. Also in 2.3.16: `sqlite_master` as a real table and the schema pragmas,
composite foreign keys and SQLite's `ALTER TABLE … ADD` forms, views read anywhere a table is read, `t.*` and
`ON CONFLICT` targets, the ANSI SQL phases (schemas, foreign-key enforcement and referential actions, `MERGE`,
savepoints, computed generated columns and the declared conformance profile in `CONFORMANCE.md`), **cryptographic
agility** (#767 — closed suite registry, agile v3 format, suite migration, hybrid wrap/signatures), EF Core
temporal period mappings (#802), the `BindAddress` binding fix for gRPC and the HTTPS API, and the single-file
storage-class fix (`150.0` stays `real` across a reopen). Notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.16]`.

The **previous release was `2.3.15` (2026-12-18)** — **milestone: ahead of SQLite on all four CRUD axes of the
fair-PK `--pk-default` chart arm for the first time**. On the quiet box (2×24-rep, 48 pooled reps) every cell
reads above parity: INSERT **1.090x** (42/48, p < 0.0001), READ **1.495x** (43/48, p < 0.0001), UPDATE **1.451x**
(38/48, p = 0.0001) and DELETE 1.197x (25/48, p = 0.89 — ahead on the point estimate, not yet significant). The
append-only **record read cache** (`Storage.RecordReadCache.cs`) serves a point-read record from a cached
table-file page instead of one `RandomAccess.Read` per row, generation-invalidated on every mutation, pooled page
buffers, writable handles only, `SHARPCOREDB_RECORD_READ_CACHE=0` dial; the INSERT regression it first caused
(`ConcurrentDictionary.IsEmpty` acquiring every lock on the buffered per-record `AppendBytes` path) was
root-caused and fixed with one `volatile bool` guard. The milestone was never a target and was not expected to be
reachable — it is a bonus on top of the CRUD-parity campaign. The core package validates against the published
2.3.14 baseline. Notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.15]`.

The **previous release was `2.3.14` (2026-12-18)** — **fair-PK CRUD parity and a DROP TABLE handle fix**. The
encrypted contiguous DELETE no longer decrypts the record payload (PK B-tree position plus 4-byte length-prefix
proof, with the decrypt-verify fallback), the contiguous UPDATE batch buffers under one `appendLock`, a
primary-key point READ answers straight from the PK B-tree (one pread, straight-into-result decrypt, memoised
encrypted-header probe, no per-read closure), the commit-time tombstone batch writes only the touched pages, the
literal-SQL UPDATE classifier parses numeric SET literals as spans behind a per-batch shape memo, `DROP TABLE`
releases the storage-level cached handles and per-path memos of the table's file, and the SQLite INSERT/READ
harness arms hold one prepared command. On the quiet box (8 paired reps) the fair-PK SQL-free batch arm is ahead
of SQLite on UPDATE (+72 %), DELETE (+16 %) and INSERT (+11 %) and at parity on READ. The core package validates
against the published 2.3.13 baseline. Notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.14]`.

The **previous release was `2.3.13` (2026-12-17)** — **performance, SQLite compatibility and security**. The two
published advisories are closed (GHSA-86xv single-file encryption / plaintext refusal and GHSA-64x6 ADO.NET pool
key), the strict parser refuses unreadable SQL instead of running it truncated (#685), SQLite function/expression
parity and PostgreSQL transactions with Npgsql parity land (#704–#708, #709–#723), the tool surface (#676) and the
both-layout process lock (#675) are in, parameters no longer travel through SQL text (#674), and the .NET 11 / C# 15
performance campaign trims INSERT/READ/parser allocations (#758–#763) under the core PackageValidation gate (#764),
validated against the published 2.3.12 baseline. Notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.13]`.

The **previous release was `2.3.12` (2026-12-12)** — **the password-rotation fix and the security sinks**. A directory
database is now fully released by `DisposeAsync`: the async teardown never closed `Services.Storage`'s cached
`<table>.dat`/`<table>.ovf` handles, so `DatabaseFactory.ChangePassword` — whose directory path ends in a folder swap —
failed with `Access to the path '<db dir>' is denied` in any process that had opened the database once (issue #663).
Both dispose paths now share one teardown, the swap reports the cause instead of a bare "access denied" and retries a
transient Windows refusal, and the four SonarCloud sinks above are closed. Notes: [`CHANGELOG.md`](CHANGELOG.md) ›
`[2.3.12]`.

The **previous release was `2.3.11` (2026-12-11)** — **catalog completeness and backup parity**. Stored procedures are
now readable by every metadata consumer (`IMetadataProvider.GetProcedures()`, `information_schema.routines` /
`parameters`, gRPC `GetSchema(include_procedures)`, REST `?includeProcedures=true` and the ADO.NET `Views`/`Procedures`
collections); the embedded engine has a public backup API (`DatabaseFactory.CreateBackup` with an honest
`LogicalCopy`/`Snapshot` split); and `SharpCoreDB.Client` wraps the server's backup RPCs over the connection's own
channel and token. Notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.11]`.

The **previous release was `2.3.10` (2026-12-10)** — a **log-hygiene patch**. `SingleFileDatabase.ExecuteQuery` wrote the
first row's column name **and its value** into the batch log when batch logging was enabled, so any query result could put a
caller's data into a log file; it now reports only whether the result set carries data (`result set contains data` /
`result set is empty`). That closes CodeQL alerts **156** (*clear-text storage of sensitive information*) and **157**
(*exposure of private information*), which both pointed at that line, and landed as PR **#657**. Notes:
[`CHANGELOG.md`](CHANGELOG.md) › `[2.3.10]`.

The **previous release was `2.3.9` (2026-12-10)** — the catalog-persistence release. A schema object that only the creating
session could see is not schema, and a migration that reports success on an empty database is worse than none:

- **The catalogue survives a reopen.** CHECK constraints (column- and table-level), views, stored procedures and declared
  index definitions persist on both layouts; single-file storage enforces CHECK and `UNIQUE` for the first time (through the
  table's unique-key sets, since it has no index objects) and refuses a duplicate-creating `CREATE UNIQUE INDEX` instead of
  registering a constraint the data violates; an unknown column in a projection is refused as SQLite refuses it.
- **The built vector index is persisted, not just declared.** `CREATE VECTOR INDEX` serializes the HNSW graph into an
  artifact (`vec_<table>_<column>.bin` beside a directory database, a `sys:vec:<table>.<column>` block in a `.scdb`) carrying
  a SHA-256 fingerprint of the vector column and the row count; the next open restores it instead of rebuilding, a
  fingerprint that no longer matches (an insert, a delete, an edited embedding) discards it, and a close after such a write
  deletes it rather than re-stamping a stale graph. `SingleFileDatabase` attaches a vector optimizer here for the first time —
  before 2.3.9 a `.scdb` built nothing and every vector query scanned.
- **Migration and passwords.** `ScdbMigrator` / `StorageFormatSwitcher` perform a real logical copy in both directions given
  both master passwords (schema through the metadata contract, rows through SQL, the user store carried), refuse an existing
  target, and leave no half-written target behind; `DatabaseFactory.ChangePassword` re-wraps a `.scdb`'s data key in O(1) or
  rewrites a directory database atomically, leaving it untouched on a wrong current password.
- **Projections and joins are honest.** Four shapes that had been answering with **no rows** are fixed: an outer join whose
  side has no rows contributed no columns, a JOIN after `FROM (SELECT …)` was dropped entirely, a chained
  `FULL`/`LEFT OUTER` join lost its second join (the parser did not know `LEFT OUTER` at all), and a literal in an `ON`
  predicate never matched. A literal in a select list is projected as a value, and the unknown-column rule covers qualified
  names (`no such column: v.missing`). Investigation and the measured matrix:
  [`internals/DERIVED_TABLE_PROJECTION_PLAN.md`](internals/DERIVED_TABLE_PROJECTION_PLAN.md).
- **Dependencies.** Newest stable only, never deprecated and never vulnerable: `Serilog.Sinks.PeriodicBatching` removed in
  favour of Serilog 4.x's native batching, `Microsoft.Bcl.Cryptography` 11.0.1 closes CVE-2026-128145,
  `Microsoft.Identity.Web` 4.16.1 closes CVE-2026-80092, and `MessagePack` / `Google.Protobuf` / `AWSSDK.Core` /
  `Elastic.Clients.Elasticsearch` / `HtmlSanitizer` / `MailKit` moved to their newest stable.
- **Assembly metadata.** `AssemblyVersion` is back on the line (2.3.0.0, from 2.2.0.0) and `FileVersion` now derives from
  the package version, so the "stale `AssemblyVersion` a consumer must work around" note below no longer applies.

Validated by the core suite **3 516 / 0 failed / 1 skipped**, the server integration suite **408 / 0 / 0** and all **17**
test projects (**5 772 tests / 0 failed / 1 skipped**). Notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.9]`.

The **previous release was `2.3.7` (2026-12-09)** — the hardening and studio-parity release. Everything the official
studio (SCDMS) needs over the network was verified contract by contract ([`SCDMS.md`](SCDMS.md)), and what that check
and CI found was fixed in the same pass:

- **Server security.** A configured `AllowedDatabases` tenant scope is authoritative (the binder appended `*` to the
  default list, so a scoped principal could enumerate and read every database), `GET /api/v1/schema` and
  `GET /api/v1/databases` run the read path's two-layer authorization, a per-principal login lockout answers `429` with
  `Retry-After` (5 failures / 5 min → 60 s), password hashes are compared in constant time, request limits are shared
  by REST and gRPC, health payloads carry an error code instead of exception text, and a failed statement is logged as
  a class plus a length instead of its text.
- **Log hygiene.** One resolver (`LogText.OneLine`) reduces every request-derived value that reaches a log line to a
  single printable line. It closed **90 `cs/log-forging`** code-scanning findings across 13 server files — only two of
  which were ever *open*, because CodeQL reuses a dismissal for the same location — and a source guard refuses a
  second copy of the strip.
- **Engine correctness.** An unevaluable `WHERE` raises instead of returning every row, `COUNT(*)` keeps the rest of
  the select list and honours its alias, `VACUUM;` is valid, an empty result set reports its columns, a table name
  cannot escape the database directory (`S2083`), and `SUM`/`AVG`/`MIN`/`MAX`/`COUNT(column)` handle `NULL` the way
  SQL does in both storage modes.
- **The `.scdb` header crash.** `ScdbFileHeader.WriteTo` copied `HEADER_SIZE` (512) bytes out of a 432-byte struct, so
  the header's last 80 bytes were an over-read of the stack — non-deterministic file bytes — and on a thread-pool
  continuation it could abort the process with `AccessViolationException` (it did, in the coverage job). Now copied at
  its own size with deterministic zero padding, pinned by `ScdbFileHeaderTests`.
- **Operate surface.** Full, incremental and differential backups with scheduling and retention (#572, #612), live
  activity (`GetActivity`, #573), `EXPLAIN` (`Explain`, #569), the security-audit stream (`GetSecurityAudit`, #576), a
  capability contract (`GrpcCapabilityContract`, #575), queryable views (#570), constraint/DDL metadata and
  per-session transactions (#564).
- **Studio parity.** All **32** gRPC RPCs are implemented (none answers `UNIMPLEMENTED`) and every capability id SCDMS
  advertises is served. At the time of 2.3.7, per-session transactions were still serialized
  ([#564](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/564), later resolved by the `MultiWriter` MVCC path in
  2.3.18 and documented in [`cqrs/EXTERNAL_API_TRANSACTIONS.md`](cqrs/EXTERNAL_API_TRANSACTIONS.md) §4.4), and the stale
  `AssemblyVersion` (2.2.0.0) was fixed in 2.3.9, which puts the assembly identity back on the line (2.3.0.0) and derives
  `FileVersion` from the package version.

Validated by the core suite **3 353 / 0 failed / 1 skipped**, the server integration suite **408 / 0 / 0**, all **17**
test projects (**5 609 tests / 0 failed**) and the regression canaries (60 / 0). Notes:
[`CHANGELOG.md`](CHANGELOG.md) › `[2.3.7]`.

The **previous release was `2.3.6` (2026-12-05)** — the
**[#566](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/566) fix**, the engine-version metadata fix and a
nightly probe:

- **The .NET client ends its server session on close (#566).** `CloseAsync`/`DisposeAsync` send a best-effort
  `Disconnect` before dropping the channel, so a graceful close releases the storage transaction immediately
  instead of waiting for the 30-minute reaper (a client that truly vanishes is still reclaimed by that reaper,
  the #563 guarantee). Pinned by `SharpCoreDBConnectionDisconnectTests` (6 facts; the two close-path facts were
  red on the pre-fix source) and the end-to-end `ServerProbe` graceful-close check (`PROBE OK` against the
  published 2.3.5 image).
- **The engine assembly reports its real version.** `GenerateAssemblyInfo=false` had suppressed the
  `Version`/`FileVersion` attributes, so the DLL shipped `FileVersion 0.0.0.0` and no `InformationalVersion`
  (consumers such as SCDMS saw a placeholder). Pinned by `EngineAssemblyVersionTests` (3 facts, red before /
  green after).
- **Nightly server probe.** `.github/workflows/server-probe-nightly.yml` probes
  `ghcr.io/mpcoredeveloper/sharpcoredb-server:latest` daily, so an upstream regression surfaces before a
  consumer upgrades into it.

Notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.6]`.

The **previous release was `2.3.5` (2026-12-05)** — the
**[#563](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/563) fix**: an abandoned session no longer leaves
the storage transaction open. `SessionManager.RemoveSessionAsync` rolls an active transaction back on every
removal path (disconnect, expiry, quota cleanup, REST) and `SessionReaperService` schedules the 30-minute expiry
sweep. Pinned by `SessionAbandonmentTests` (3 facts; all 3 failed on the pre-fix sources). Notes:
[`CHANGELOG.md`](CHANGELOG.md) › `[2.3.5]`.

The **release before that was `2.3.4` (2026-12-05)** — the modern-toolchain and release-discipline release: C# 15
pinned as GA, a full unit-test suite for the 2.3.3 server-core code, Stryker mutation coverage for it, the
**server integration tests wired into CI** (294 / 0 / 0), and a deterministic fix for a Windows-only test flake.
It carries the **2.3.3 server-mode correctness** work (#553–#560) and the 2.3.2 container-path fixes (#550).

Before that, **`2.3.2` (2026-12-04)** — the server-mode patch for
[issue #550](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/550): the published `2.3.1` image could not be
used by `SharpCoreDB.Client` end-to-end. Reproduced against the image, fixed here, re-run against the published
artifacts.

1. **A default `docker run` of the server image could not start** — `DatabaseRegistry` registered `master`/`model`
   on top of the `Server:Databases` entries the shipped `appsettings.json` already lists (with
   `SystemDatabases:Enabled` defaulting to `true`), so startup died with `Database 'master' is already
   registered`. The configured entry now wins; the derived path stays a fallback.
2. **gRPC `Connect` was never public** — the interceptor's public-method list and the RBAC map keyed method names
   without the proto's package version (`sharpcoredb…` vs the wire's `sharpcoredb.v1…`), so `Connect`/`HealthCheck`
   were rejected as `Unauthenticated` while **every** other method fell through the RBAC lookup as "unknown"
   (public). Both now resolve through one `GrpcMethodName`.
3. **`Connect` discarded the JWT it minted** — it now travels in `ConnectResponse.access_token` (field 5, bound to
   the session the caller receives) and `SharpCoreDB.Client` sends it as `authorization: Bearer …` on every call
   (`SharpCoreDBConnection.AccessToken`), with a `CallInvoker` constructor for caller-owned channels.
4. **The interceptor's grant check denied every grant-less principal**, contradicting `SessionManager`; it now
   shares that rule (`HasAnyGrantsAsync`). A `Connect` without a password answers `InvalidCredentials` instead of
   `SERVER_UNAVAILABLE`.

Validated by the core suite **3,156 / 0 / 1** and the server integration **237 / 0 / 0** (2026-12-04), with 13 of
the 46 focused facts failing on the pre-fix sources, plus a live run of the reporter's call shape against the
server started from the shipped configuration. Notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.3.2]`.

The **previous release was `2.3.1` (2026-12-04)** — the patch that re-ran
[issue #546](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/546)'s own cases against the **published**
`2.3.0` packages and fixed the five defects that found: a committed transaction made every table with a primary
key unreadable on the same connection, a folded constant `DEFAULT` crashed the insert, a default read back from
the metadata JSON was a `JsonElement`, `ALTER TABLE … ADD/DROP COLUMN` left existing rows unreadable on directory
storage, and a rolled-back insert reappeared after a reopen. Notes:
[`CHANGELOG.md`](CHANGELOG.md) › `[2.3.1]`.

Before that, **`2.3.0` (2026-12-03)** — the schema-discovery release: the metadata contract gained
the key identity, `PRAGMA table_info(name)` answers on both layouts, the five `information_schema` constraint
views are populated, the gRPC `GetSchema` RPC answers and REST `/api/v1/schema` returns real columns, all from
one reader; `CREATE TABLE … DEFAULT` is parsed, enforced and persisted, a column-level `REFERENCES` is honoured,
a bare `OFFSET` is rejected, lower-case SQL keeps its clauses, and single-file `ALTER TABLE` persists. Notes:
[`CHANGELOG.md`](CHANGELOG.md) › `[2.3.0]`.

Before that, **`2.2.1` (2026-11-30)** was the quality patch, **published to NuGet.org on
2026-11-30**: four new test suites over public surfaces that had none (`PageBasedAdapter`,
`CorruptionDetector`, `SimdHelper`, single-file key moves) and **six defects they found, all fixed red→green**
(storage-provider read-your-writes, `PageBasedAdapter` persistence on dispose, single-file UPDATE atomicity on
all four paths, `RTRIM` and collation-aware key uniqueness, `HorizontalSum` on 4–7-element spans,
`DeserializeBatchDouble`'s null flags), plus the closing owner-decision work (composite keys, `COLLATE`
persistence). Validated by **4,968 tests / 0 failed / 1 skipped across all 17 test projects**; line coverage
**49.00 %** (engine assembly **56.92 %**). Notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.2.1]`.

Before that, **`2.2.0` (2026-11-28)** was a minor release: the .NET 11 dependency majors (EF Core /
ASP.NET Core / Extensions **11.0.0**, Aspire.Hosting **17.0.0**, MailKit/MimeKit **5.0.0**, Serilog **11.0.0**),
**EF Core 11 compatibility** for the provider, and **option 2 of issue
[#525](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/525)** — an unquoted value in `UPDATE … SET` /
`INSERT … VALUES` is now evaluated as an expression, as SQLite evaluates it, with the lenient literal reading
kept for a bare word that names no column and an unquoted date in a `DATETIME` column kept as a date. Validated
across all 17 test projects: **4,886 tests / 0 failed / 6 skipped**, including a 511-case differential matrix.
Notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.2.0]`.

Before that, **`2.1.3` (2026-11-12)** was the LINQ to DB patch: `SharpCoreDBDataConnection` used to
hand its connection string to `ProviderName.SQLite`, so a password was refused and the rows went into an
unencrypted `SQLite format 3` file; it now executes on SharpCoreDB's own connection, with SQLite kept as the
SQL **dialect** only. Seven engine defects that blocked generated SQL were fixed with it: pretty-printed
`INSERT`s, SELECT-list projection (order and aliases), bare and negated boolean `WHERE`, `LIKE … ESCAPE`,
scalar `EXISTS`, hex `byte[]`/`Guid` literals, and the reader's type-before-`Read()` throw. Validated on the
`2.1.3` tree: core **2,149 tests / 0 failed**, linq2DB **25 / 0**, EF Core **116 / 0**, Functional **38 / 0**,
Dapper **3 / 0**. Notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.1.3]`; the report is issue
[#497](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/497).

The **v2.1 line (`2.1.0`)** is validated and packaged, and was promoted to `master` on **2026-10-10**
(see [`net11/PROMOTION_TO_MAIN.md`](net11/PROMOTION_TO_MAIN.md)): **2,897 tests across 16
suites — 0 failed, 0 errors, 16 skipped** (core 1,916), the write-path regression gate **passed**, and
the full benchmark arm set (comparative, fair-PK, pure-default, PageBased, multi-row INSERT) measured
in the product-default regime. Release notes: [`CHANGELOG.md`](CHANGELOG.md) › `[2.1.0-RC.3]`.
`2.1.1` followed on **2026-10-25** with the SQL vector fixes; `2.1.2` (2026-10-26) with the statement-path
literal scanner; `2.1.3` added the LINQ to DB adapter fix; `2.1.4` (2026-11-13) was the quoted-identifier patch; `2.2.0` (2026-11-28) was the dependency-majors release; `2.2.1` (2026-11-30) was the quality patch; `2.3.0` (2026-12-03) was the schema-discovery release; `2.3.1` (2026-12-04) was the transaction-and-ALTER patch; `2.3.2` (2026-12-04) was the container-path patch; `2.3.3` (2026-12-04) was the server-mode correctness patch; `2.3.4` (2026-12-05) was the toolchain/tests release; `2.3.5` (2026-12-05) was the abandoned-session fix; `2.3.6` (2026-12-05) is the current release.

### .NET 11 GA upgrade (released as 2.1.3 on 2026-11-12)

`master` now builds on the **.NET 11 GA SDK** (`11.0.100`; `global.json` no longer allows prerelease) and
Runtime Async is defined once for every net11.0 project instead of three hand-copied ones — an awaited,
synchronously-completing `async Task<T>` allocates **0 B/call** (was 71,4 B) and `SharpCoreDB.dll` carries
**2** compiler async state machines instead of 163 (the async iterators). The opt-in `SharpCoreDB.Unions`
surface ships with it, and the write-path gate now compares the **best-of-reps capability** when a baseline
carries it, because the UPDATE cell's median is disturbance-dominated on this box.

Validated on the branch: `SharpCoreDB.CI.slnf` **0 errors**, core suite **2,149 / 0 failed / 0 errors**,
the eight standing canaries **57 / 0**, gate **PASSED** (worst cell **1,08×** against the previous release's
baseline, UPDATE **faster** on both arms), docs consistency **9/9**, and the server image rebuilt on the GA
base images reporting runtime `11.0.0`. The release checklist is in
[`net11/GA_RELEASE_NOTES.md`](net11/GA_RELEASE_NOTES.md). The one blocker it recorded —
`Aspire.Hosting` 13.6.4 / GHSA-f7vh-h5g3-7jrh — is closed by the 13.6.5 bump ([PR #501](https://github.com/MPCoreDeveloper/SharpCoreDB/pull/501)),
and the version metadata read `2.1.3` in `Directory.Packages.props` and the 28 packable projects. The
tag and the publish remain owner actions.

The **v2.0 stable packages (`2.0.0.3`)** are the net10.0 / C# 14 line, parked on `release/v2.0`, including:

- `SharpCoreDB` (embedded engine — v2.0 performance release)
- `SharpCoreDB.Server` / `SharpCoreDB.Client`
- `SharpCoreDB.Data.Provider` / `SharpCoreDB.EntityFrameworkCore`
- `SharpCoreDB.Extensions` (including FluentMigrator integration)
- `SharpCoreDB.Analytics`, `SharpCoreDB.VectorSearch`, `SharpCoreDB.Graph`, `SharpCoreDB.Graph.Advanced`
- Optional Event Sourcing, Projections, CQRS, Distributed, Functional family packages

## v2.1.0 Release Status

- ✅ **Storage default changed and validated** — the fixed-width inline capacity ships at 16 on both
  storage paths (+12–19 % on the tracked batched multi-row INSERT shape)
- ✅ **2,897 tests / 0 failures / 16 skipped** across all 16 test projects
- ✅ **Write-path regression gate PASSED** (nothing slower than baseline × 1.5)
- ✅ **Fair-PK UPDATE/DELETE now ahead of SQLite** on the fixed-width layout (0.8× / 0.5×)
- ⚠️ **INSERT still ~1.4× behind SQLite** on the fair-PK shape (1.9× on the pure default config)
- ⚠️ **PageBased UPDATE still 4.9× behind** (instrumented, not yet fixed)
- ✅ **Backward compatible**: existing databases open unchanged; the layout change is upgrade-only
- ✅ **The RC.3 line was published to NuGet.org (2026-09-17)** — all 27 packages at `2.1.0-RC.3` from
  `release/v2.1.0.0-RC.3` (`Manual NuGet Publish` run 35244818191); `SharpCoreDB.Search`,
  `SharpCoreDB.HybridSearch` and `SharpCoreDB.Aspire.Hosting` ship on this line for the first time
- ✅ **2.1.0 was published from `master`, and `2.1.1` followed as a patch (2026-10-25)** — the publish
  trigger is the `push: branches: [master]` job in `.github/workflows/ci.yml`, which packs and pushes the
  28 packages; `2.3.18` is the current release. History: [`CHANGELOG.md`](CHANGELOG.md).
- ✅ **Linux/macOS data-integrity defect fixed** — the AES-GCM cipher caches were shared across threads,
  which is only safe on Windows (dotnet/runtime#53320); they are thread-affine now, so concurrent
  encryption cannot corrupt a cipher's native state or repeat a nonce off Windows

| Measured 2026-09-17 (median of 3, product-default regime) | SharpCoreDB fixed-width | SQLite | ratio |
|--------------------------|-------:|-------:|-------:|
| READ — fair PK | 105,652 | 93,551 | **1.13× ahead** |
| UPDATE — fair PK | 324,560 | 258,213 | **0.80× (ahead)** |
| DELETE — fair PK | 736,046 | 342,452 | **0.47× (ahead)** |
| INSERT — fair PK | 108,661 | 156,946 | 1.44× behind |
| UPDATE — pure default config | 79,337 | 284,996 | 3.6× behind |
| PageBased UPDATE — fair PK, fixed-width | 58,464 | 289,159 | 4.9× behind |

> Absolutes are from a loaded development machine and are **not** portable — SQLite's own reference
> columns moved between sessions, so the ratios are the comparable part. Full tables and caveats:
> [`CHANGELOG.md`](CHANGELOG.md) › `[2.1.0-RC.3]`.

## v2.0 Release Status

- ✅ **Performance-first release shipped** — benchmark gap vs SQLite closed (16–52x → parity/win)
- ✅ **2,412 tests / 0 failures** across all 15 test projects
- ✅ **Native AOT smoke** publishes + runs (exit 0)
- ✅ **100% backward compatible** with v1.9.x

| Measured (two-run range) | v2.0 | SQLite | LiteDB |
|--------------------------|-----:|-------:|-------:|
| READ — Direct / StructRow | 70–126K ops/s | 87–97K | 14–16K |
| READ — SQL | 51–59K ops/s | 87–97K | 14–16K |
| INSERT (batch) | 91–133K ops/s | 145–150K | 66–77K |
| UPDATE (batch) | 41–59K ops/s | 241–296K | 10–11K |
| DELETE (batch) | 30–142K ops/s | 320–367K | 13–14K |

> Full analysis: [`docs/manual/performance.md`](manual/performance.md) ·
> plan: [`docs/performance/V2_PERFORMANCE_PLAN.md`](performance/V2_PERFORMANCE_PLAN.md)

## FluentMigrator Status

- Embedded mode integration: available
- gRPC migration mode integration: available
- `AddSharpCoreDBFluentMigrator()` registers the SQLite generator and SQLite-compatibility processor defaults automatically (#1221)

## Documentation Governance

- Canonical docs entry points: `README.md`, `docs/INDEX.md`, `docs/README.md`, `docs/manual/README.md`
- Obsolete/superseded phase-planning artifacts are removed during documentation maintenance.

## Roadmap Issue Closure Tracking

- ✅ `#125` Enforce database grants in Connect and session creation — completed and closed.
- ✅ `#124` Per-database grants model for tenant isolation — completed and closed.
- ✅ `#123` DatabaseRegistry runtime attach/detach APIs — completed and closed.
- ✅ `#122` Runtime tenant database provisioning APIs (gRPC + REST) — completed and closed.
- ✅ `#121` Tenant catalog in master database for SaaS lifecycle metadata — completed and closed.

## Roadmap / TODO (v2.3.24)

- [ ] **PostgreSQL single-file parity wave (filed 2027-01-02, issues #1294–#1313)** — open p1/p2 reports covering
  transaction, error-contract and parameter parity (#1295, #1299–#1301), type-system parity (#1297, #1304–#1307,
  #1309–#1310, #1312), dialect/UPSERT parity (#1296, #1302, #1303, #1308, #1311), catalog/ORM compatibility
  (#1298, #1313) and the pgvector/tsvector roadmap item (#1294).
- [x] **Close UPDATE/DELETE gap vs SQLite — delivered by Spec 019 epic #1116** (v2.3.22 provisional
  fair-PK product-default encrypted arm: INSERT **1.14x**, READ **1.04x**, UPDATE **1.09x**, DELETE **1.79x**
  same-run SQLite; see [`manual/performance.md`](manual/performance.md) §7.1/§7.14 and
  [`performance/WORKLOG.md`](performance/WORKLOG.md) for the earlier plan in `V2_PERFORMANCE_PLAN.md` §3.4/§3.5):
  - ✅ **In-place UPDATE for columnar/append-only (Issue #6)** — fixed-width / unchanged-length
    records overwrite their existing slot (`TryUpdateInPlace`); no new version, no file growth.
  - ✅ **Single-pass SQL DELETE/UPDATE (Issue #7/#8)** — `DeleteAffectedRows` / `UpdateAffectedCount`
    return the affected rows/count from the table operation itself, so the SQL paths no longer
    materialize matching rows twice for RETURNING / change-tracking.
  - ✅ **PK fast path in `Delete` / `DeleteMultiple` / `UpdateMultiple`** — a simple `pk = value`
    WHERE resolves via the primary-key B-tree directly (single search + one read) instead of
    full-row materialization + per-row re-search.
  - ✅ **Fixed-width record layout for hot tables (since 2.1.0-RC.3)** — the constant-stride record with
    the overflow arena is the default for new PK tables; the old v2.1.0-RC.3 claims are superseded by the
    current §7.14 measurements.
  - ✅ **Deferred index maintenance on bulk DELETE (since 2.1.0-RC.3)** — the contiguous bulk-delete fast
    path honours the deferred-index default; this is the lever that closed the DELETE column.
  - [x] Storage-level DELETE reuse (opt-in) — `DatabaseConfig.EnableSlotReuse` recycles exact-size deleted
    append-only slots from an in-memory tombstone-derived free list with no format change (2.3.24, #1261–#1264);
    durability/WAL semantics unchanged; PageBased slot reuse remains the owner-gated T028 note.
  - [x] **INSERT deficit on the fair-PK shape** — addressed in Spec 019 T013–T017 (auto PK hash index
    removal, key-slice reuse/capacity, validation plan; provisional fair-PK INSERT 1.14x SQLite); the
    original plan is in `docs/performance/INSERT_UPDATE_PERFORMANCE_PLAN.md` §11.
  - [ ] **PageBased UPDATE** — still open; the instrumentation landed in 2.3.24 (`StorageEngineMetrics.CustomMetrics`
    in-place/relocation/delete/cache metrics, #1264) and PageBased stays opt-in; the fixed-width default is deliberately unchanged.
- [ ] **.NET 11 / C# 15 line** — adopted as `master` since 2.1.0; Runtime Async ✅, optional Zstandard
  compression ✅ (`DatabaseOptions.BlockCompression = BlockCompressionMode.Zstd`, in-box .NET 11
  `ZstandardStream`, header-recorded mode enforced on open); AVX-VNNI/AVX-512 VNNI and ARM64
  SVE2 quantized kernels landed in `SharpCoreDB.VectorSearch` behind runtime `IsSupported`
  dispatch (#1255, see `docs/performance/SIMD_VNNI_SVE2.md`); SVE2/NEON measured on ARM64,
  AVX-VNNI tiers pending x64 VNNI hardware verification; general SIMD lane APIs still open.
- [x] **SIMD VNNI/SVE2 epic (#1255)** — quantized int8/uint8 dot-product kernels and SVE2/NEON
  binary Hamming landed on `master` with parity tests, ratio benchmarks and docs; SVE2/NEON
  measured on the ARM64 Snapdragon X2 host, x64 VNNI hardware verification remains documented
  in `docs/performance/SIMD_VNNI_SVE2.md`.
- [x] **Native AOT warning cleanup** — verified 2027-01-01: no `Activator.CreateInstance`/`GetMethod`
- [x] **Native AOT warning cleanup** — verified 2027-01-01: no `Activator.CreateInstance`/`GetMethod`
  calls remain in `src/SharpCoreDB`, the B-tree factory uses closed generics, JSON uses source-generated
  contexts, `ParseVectorValue` uses `VectorBinaryCodec`, and `IsAotCompatible` is on.
- [x] **Single-file metadata parity** — verified 2027-01-01: `SingleFileDatabase` implements
  `IMetadataProvider`, and the single-file PK operations are covered (known issue #3 is fixed).
- [ ] **Open epics (2027-01-01):** change notification service #1230, cross-node fan-out #1244,
  event sourcing / CQRS integration #1250, DELETE slot reuse / PageBased UPDATE #1260
  (owner-gated).

