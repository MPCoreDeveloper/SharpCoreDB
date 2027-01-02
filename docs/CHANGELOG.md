# Changelog

All notable changes to SharpCoreDB will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [2.3.24] - 2027-01-02

A reliability and feature release on the .NET 11 / C# 15 line. The two p1 data-loss issues reported after 2.3.23
are fixed — single-file `FullSync` statements are now durable flush points (#1287) and directory metadata is
replaced atomically (#1289) — together with the chaos/differential SQLite findings, and the line adds optional
change notifications, cross-node fan-out, the EventSourcing/CQRS change-feed bridge, automatic maintenance,
DELETE slot reuse and SIMD VNNI/SVE2 kernels.

### Added

- **DELETE slot reuse and PageBased UPDATE evaluation (epic [#1260](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1260),
  issues [#1261](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1261)–[#1264](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1264)):**
  `DatabaseConfig.EnableSlotReuse` (default `false`) lets append-only table INSERTs reuse an exactly matching
  deleted record slot. The free list is in-memory, rebuilt from tombstone markers on reopen and clear on file
  replacement; no on-disk format change. Slot reuse runs outside transactions/buffered appends, excludes overflow
  arenas and single-file storage, keeps per-record AES-GCM encryption, and eagerly removes DELETE index entries
  so recycled offsets never answer for old keys. In the paired 2,000-row/2,000-cycle churn benchmark, slot reuse
  improved AppendOnly throughput **11.23x encrypted** / **11.57x `NoEncryptMode`** with **0 B** file growth
  (vs +136 KB/+80 KB off). PageBased UPDATE gained in-place/relocation/delete/cache metrics in
  `StorageEngineMetrics.CustomMetrics`; the paired result kept PageBased opt-in (0.54x/0.58x of AppendOnly) and
  left the fixed-width AppendOnly default unchanged. Documented in
  [`docs/performance/SPEC026_SLOT_REUSE_PAGEBASED_VERDICT.md`](performance/SPEC026_SLOT_REUSE_PAGEBASED_VERDICT.md);
  covered by `SlotReuseTests` (16 cases) and `PageBasedInstrumentationTests` (2 cases).
- **Cross-node notification fan-out (epic [#1244](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1244),
  issues [#1245](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1245)–[#1249](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1249)):**
  optional peer-to-peer propagation of committed changes through a TLS-only gRPC `NotificationFanOut.StreamChanges`
  service authenticated by a shared peer API key. `CrossNodeFanOutService` pulls per-peer/per-database streams,
  reconnects with the last observed remote commit sequence, and applies events through
  `ChangeFeed.PublishExternal`, which de-duplicates by origin node + commit sequence + primary key + operation,
  preserves tenant metadata and never re-broadcasts external events (no loops). Endpoints must be `https://`
  (plain HTTP is rejected), peer keys require at least 16 characters, and slow/dead peers only affect their own
  stream task while local writers remain unblocked. Configuration (`Notifications:CrossNode:*`), connected/lag/
  duplicate/error metrics and a `cross_node_fan_out` health check are included; documented in
  `docs/server/CROSS_NODE_FAN_OUT.md` and covered by `CrossNodeFanOutTests` (7 tests).
- **Event Sourcing / CQRS change-feed bridge (epic [#1250](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1250),
  issues [#1251](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1251)–[#1254](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1254)):**
  the optional `SharpCoreDB.EventSourcing` package gains `ChangeFeedEventMapper` (typed table-change events with
  versioned JSON payload/metadata and commit sequence), in-memory and SharpCoreDB persistent change-feed checkpoint
  stores, and `ChangeFeedSubscriberAdapter` consuming the client SDK `ISharpCoreDbChangeFeedSource`. The adapter
  batches events per commit sequence, appends in order to in-memory or persistent event stores, skips replayed
  sequences on resume and surfaces `ResyncRequired`. `SharpCoreDB.Projections` adds `ChangeFeedProjectionBridge`
  for catch-up and rebuild from a commit sequence with projection checkpoint handling. Added persistent demo
  `Examples/EventSourcing/OrderManagement.ChangeFeedDemo`, guide `docs/cqrs/CHANGE_FEED_BRIDGE.md` and tests in
  `ChangeFeedBridgeTests` (5 tests) and `ChangeFeedProjectionBridgeTests` (2 tests).
- **Secure change notification service (epic [#1230](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1230),
  issues [#1231](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1231)–[#1243](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1243)):**
  opt-in, off-by-default server change feed with commit-time capture across gRPC, binary/PostgreSQL-wire and
  WebSocket write paths. Transactions buffer changes until commit; rollback discards them. Subscribers use
  table or `SELECT` subscriptions with operation, column and predicate filters, bounded per-subscriber queues
  (`DropAndResync`/`Disconnect`/non-blocking fallback), per-transaction commit sequence, in-memory retention
  and resume tokens with explicit `ResyncRequired` when outside retention. Delivery is available over
  server-streaming gRPC `Subscribe`/`SubscribeChanges` and `Unsubscribe`, HTTPS WebSocket
  `Subscribe`/`Unsubscribe`/`Notification`, and PostgreSQL wire auto-`NOTIFY` on
  `scdb_changes_<table>`. `SharpCoreDB.Client` adds `SubscribeAsync`, `SubscribeQueryAsync`, `OnChange` and
  `UnsubscribeAsync`. `Notifications:*` configuration, active/published/delivered/dropped/resync metrics and a
  health check flag are included; `docs/server/CHANGE_NOTIFICATIONS.md` and
  `Examples/Server/SharpCoreDB.ChangeNotificationsSample` document usage. Covered by
  `ChangeNotificationTests` (15 tests) and `WebSocketChangeNotificationTests`.
- **Optional automatic maintenance (epic [#1272](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1272), issues
  [#1267](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1267)–[#1271](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1271)):**
  `DatabaseOptions.AutoVacuum`, `AutoVacuumMode` and `FragmentationThreshold` are now wired into the single-file engine
  after a completed durable flush (never inside a commit or open transaction). The shared `AutoMaintenancePolicy`
  ignores files below 16 MiB, runs with fewer than 1 MiB free, and fragmentation below threshold; `Full` requires 2x
  file-size disk headroom and downgrades files of 16 GiB or more to bounded `Incremental` work. Full VACUUM recovers
  from a crash between the backup move and temp promotion on the next open. `AutoMaintenanceService` now performs a
  durable flush/checkpoint, threshold-gated VACUUM and statistics refresh through `ILogger`, with single-flight,
  minimum-interval, cancellation-on-dispose and failure isolation; its `Console.WriteLine` output is gone. Presets
  (`CreateSingleFileDefault`, `CreatePerformanceOptimized`, `CreateEmbeddedOptimized`) no longer claim automatic
  vacuuming by default. `StorageStatistics` adds `LastMaintenance`, `LastMaintenanceReclaimedBytes`,
  `LastMaintenanceReason`, `LastMaintenanceError` and `NextMaintenance` (populated from the active service schedule), child-process kill tests cover the full-VACUUM swap boundaries, and `FreeSpaceManager` computes fragmentation
  from the persisted free extents. `AdaptiveIndexManager` adds measured `IndexHealthSnapshot` reporting and an
  explicitly opt-in `PlanMaintenance`/`ExecuteMaintenancePlan` (rebuild and drop default off), with
  `Table.RebuildIndexForMaintenance` rebuilding non-columnar directory indexes from their records.
  `AutoMaintenanceServiceOptions.IndexOptions`/`IndexManager` wires the policy into background maintenance
  (`LastIndexMaintenance`), and `ALTER INDEX … REBUILD | REORGANIZE` executes the rebuild hook instead of
  being a no-op on directory tables. Documented in `docs/scdb/PRODUCTION_GUIDE.md`; covered by
  `AutoMaintenanceTests` (14 tests).
- **SIMD VNNI / SVE2 quantized kernels (epic [#1255](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1255)):**
  `SharpCoreDB.VectorSearch` gains `QuantizedDotProduct` for exact int8/uint8 dot products with
  AVX-VNNI (`AvxVnni`) / AVX-512 VNNI (`AvxVnni.V512`) → AVX2 → SSE2 tiers on x64 and ARM64 SVE2
  (`SDOT`/`UDOT`) → AdvSimd (NEON) → scalar tiers, with bit-identical 64-bit results and an
  always-executed scalar tail. `BinaryQuantizer.HammingDistance` now uses a dedicated
  `BinaryHammingKernel` with SVE2/NEON popcount tiers from 64 bytes (existing AVX2/ulong/scalar
  behavior preserved).
- **Tests, ratio benchmarks and docs:** parity/tier-selection tests (`QuantizedDotProductTests`,
  `BinaryHammingSimdTests`), a manual ratio benchmark suite (`SimdKernelRatioBenchmarkTests`) and
  BenchmarkDotNet harness (`SimdVnniSve2Benchmark`), plus
  [`docs/performance/SIMD_VNNI_SVE2.md`](performance/SIMD_VNNI_SVE2.md). Measured on an ARM64 SVE2
  host: QuantizedDotProduct 17–30x over scalar at 384–4096 dimensions, binary Hamming 2.7–10x over
  the ulong popcount from 64 bytes. AVX-VNNI/AVX-512 VNNI hardware execution remains unverified
  on the ARM64 verification host and is documented as a hardware-dependent gap.

### Fixed

- **Single-file FullSync statement durability (issue [#1287](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1287)):**
  on single-file (`.scdb`) storage a write made with `ExecuteSQL`/`ExecuteSQLAsync` outside a transaction was lost
  when the process was killed before `Flush()`, a transaction commit or a clean close, even with
  `WalDurabilityMode = FullSync`; `UPDATE`/`DELETE` on already-flushed rows were undone too, and the implicit undo log
  added for #1168/#1169 rewound returned statements to the last consistent flush point. In `FullSync`, a statement
  that returns outside a transaction is now a durable flush point on `.scdb`: the table block, block registry,
  free-space map and header are fsynced and the implicit undo log is cleared before the call returns (directory
  storage already behaved this way). `Async` keeps the write-behind behaviour and documents `Flush()`/commit/clean
  close as its durability boundaries. The single-file provider now tracks logical writes with a write generation and
  only advances the durable generation after a full fsync that includes them, so a queue-draining read or the
  registry timer cannot make the flush point early-return without fsyncing. Added
  `SingleFileFullSyncDurabilityTests` (12 child-process kill tests on both layouts: the reporter's 100-row
  `ExecuteSQL` scenario encrypted and plaintext, idle before kill, `ExecuteSQLAsync`, `UPDATE`/`DELETE`, and an
  acknowledged-ids-vs-reopened-rows test), updated `StorageCorruptionIssue1168Tests.ProcessKilledMidWrite_ReopenPreservesCommittedRows`
  to expect acknowledged probe rows to survive and every row to be whole, and documented the modes in
  `docs/server/DURABILITY.md`, `docs/scdb/PRODUCTION_GUIDE.md`, `docs/manual/database.md` and
  `DatabaseConfig.WalDurabilityMode`.
- **Directory storage: a process kill no longer leaves `meta.dat` empty ([#1289](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1289)):**
  whole-file writes (`Storage.Write`, `Storage.WriteBytes`, double-encrypted metadata repair, the `.crypto` key bootstrap
  and rewrap, `.salt`, DDL undo restore and table-file compaction/migration swaps) now write a sibling temporary file,
  flush it to disk, and replace the destination with an atomic rename, instead of truncating the destination in place
  with `File.WriteAllBytes`. A killed process therefore leaves the old or the new file, never a 0-byte `meta.dat` that
  made the next open fail with `DatabasePasswordIncorrectException`. Prepared statements now save metadata only when the
  statement changes the schema (matching `ExecuteSQL`), removing the metadata rewrite from every prepared INSERT.
  Opening a directory whose `meta.dat` is empty now reports the empty (0-byte) metadata file instead of implying a wrong
  password. On Windows, a destination held open by a delete-sharing reader falls back from `MoveFileEx` to `ReplaceFile`
  so `CREATE TABLE` completes, and opening a database for writing removes stale sibling `*.tmp` files left by a killed
  writer. Pinned by `DirectoryMetadataKillTests` (prepared-insert and CREATE TABLE kill loops, empty-metadata message
  on encrypted and `NoEncryptMode` databases, prepared metadata save counts, atomic replacement and concurrent
  `meta.dat` reads, open-reader replacement, stale temporary cleanup, and `.crypto` rewrap).
- **Chaos/differential SQLite findings (issues #1274–#1280, #1285–#1286):**
  - **#1274:** `SingleFileDatabase.DisposeAsync()` now rolls back an open transaction before flushing caches, so uncommitted rows do not become durable when a handle is closed without `COMMIT`/`ROLLBACK`.
  - **#1275:** a select-list alias named `oid`/`rowid`/`_rowid_` (with or without `AS`) is no longer rewritten as a rowid pseudo-column in JOIN queries.
  - **#1276:** the single-file identifier pattern accepts SQL-standard doubled quotes inside quoted table/column names (`"weird""name"`, `"col""q"`).
  - **#1277/#1278:** `SqlLiteralScanner.SplitStatement` keeps double-quoted, backticked and bracketed identifiers whole (including spaces, keywords and padded names) instead of splitting on the whitespace inside them.
  - **#1279:** `SingleFileTable.FindByIndex`/`CreateHashIndex`/`HasHashIndex`/`RemoveHashIndex`/`GetHashIndexStatistics` implement the single-file hash-index API over the authoritative row cache, matching SQL and staying correct across `INSERT`, `UPDATE`, `DELETE`, `ROLLBACK` and reopen; `CREATE INDEX` definitions are honoured.
  - **#1280:** `GetLastInsertRowId()` is published to the owning single-file database (and directory) after every insert path, returning the explicit/generated rowid instead of `0`.
  - **#1285:** `COMMIT`/`ROLLBACK` without an active transaction now report `cannot commit/rollback - no transaction is active` on both layouts instead of referring to an internal batch update.
  - **#1286:** concurrent writers racing `SingleFileStorageProvider.DisposeAsync()` get `ObjectDisposedException`/`OperationCanceledException` instead of an internal `ChannelClosedException`.
  - Pinned by `ChaosDifferentialFixesTests` (18 cases) and `FindByIndex` coverage on both storage layouts.
  - Deliberately unchanged multi-dialect/permissive findings: **#1281** strict column typing rejects non-numeric text in an `INTEGER` column in native/PostgreSQL/T-SQL/ANSI mode (SQLite dynamic affinity is a separate dialect); **#1282** the persisted table-directory metadata has a 63-byte identifier limit (matching PostgreSQL's 63-byte limit); **#1283** double-quoted string literals remain supported for SQLite DQS compatibility; **#1284** embedded NULs in .NET string values remain representable without crashing.

- **Single-file concurrent flush integrity:** `SingleFileDatabase.Flush()` and `DisposeAsync()` now hold the
  reentrant `_statementLock` while flushing table caches and persisting auto-increment/vector catalog state, so
  concurrent pooled connections cannot mutate or serialize `SingleFileCatalog`'s dictionaries at the same time.
  This fixes the Windows CI failure in
  `SingleFileConcurrentWriteTests.ConcurrentInserts_OfDistinctKeys_KeepEveryRow(mode: "single-file")`
  (`ArgumentNullException` from `DictionaryOfTKeyTValueConverter.OnWriteResume` via `SingleFileCatalog.Save()`).
  Added `ConcurrentAutoIncrementInserts_WithProviderFlushes_KeepCatalogValid` and
  `Flush_WaitsForStatementLock_BeforeTouchingSharedTablesAndCatalog` in `SingleFileConcurrentWriteTests` (6/6).
- **Catalog reads of a database with many tables no longer time out.** DB Deck (Passenger's database tool) reads every
  column with its type through a correlated subquery over `pg_attribute`, `pg_class` and `pg_namespace`. At 50 tables that
  passed its 60-second limit. Measured in-process: 563 ms at 50 tables and 1,183 ms at 200. Three causes, all in the engine:
  - The parser copied the rest of the statement for every token, so parsing took time in the square of a statement's
    length. It now matches in place. Any long statement gains, such as a large `VALUES` list.
  - A join on the AST path compared every pair of rows. It now hashes the right side on a `column = column` of its ON
    condition. Only text and whole numbers are hashed, and the whole condition still decides.
  - A correlated subquery over joined or derived sources read them again for each outer row. It now reads them once when
    they name nothing of that row, and looks rows up by its equalities. CTEs are still read each time.

  Pinned by `EqualityIndexTests`, which compares each answer with the same query written so that no index applies, on both
  storage layouts, and by `NpgsqlDeckSchemaObjectsTests.Completion_ColumnsOfSixtyTables_GiveEachColumnItsType`.
- **AutoMaintenanceService binary compatibility:** restored the published 2.3.22 constructor
  `AutoMaintenanceService(IDatabase, int intervalSeconds = 300, int writeThreshold = 1000)` delegating to the
  extended constructor, so the package API compatibility gate no longer reports `CP0002` during `dotnet pack`.

### Security

- **JS client dependency audit:** bumped the `glob` override in
  `src/SharpCoreDBServerScriptClients/javascript/sharpcoredb-client/package.json` from `^14.0.6` to
  `^15.0.21` (lockfile resolved `15.0.21`), resolving Dependabot alerts #659, #660, #663 and #666
  (GHSA-hp5p-9wvv-f553, GHSA-c2rc-mfgr-7g6v, GHSA-ph72-6qx5-m2gq, GHSA-w4g8-mp59-hhc3). `npm audit` reports
  0 vulnerabilities; `npm test` 16/16, `npm run typecheck` and `npm run build` pass.

## [2.3.23] - 2027-01-01

An issue-care, reliability and documentation release on the .NET 11 / C# 15 line: issues #1181–#1184 and
#1186–#1222 are fixed, regression-tested and closed, and the active documentation was audited so resolved
behaviour no longer appears as a current shortcoming.

### Added (documentation and examples)

- **CQRS + EventSourcing worked-examples guide:** `docs/cqrs/EVENT_SOURCING_CQRS_GUIDE.md` parallels
  `docs/cqrs/EXTERNAL_API_TRANSACTIONS.md` with complete examples for a persistent event-sourced aggregate
  (optimistic concurrency, snapshots, reopen/replay), CQRS projections with checkpoints, the event-to-outbox
  bridge inside a local batch transaction, event upcasting and embedded-vs-server placement, plus guarantees,
  limits and test guidance. Linked from `docs/INDEX.md`, the CQRS/EventSourcing/Projections READMEs and the
  manual ecosystem chapter.
- **Functional guide and runnable demo:** `docs/functional/FUNCTIONAL_GUIDE.md` documents the `Option`/`Fin`/
  `Seq`/`Unit`/`Error` facade with a complete repository/workflow, corrected composition examples, Functional
  SQL (`OPTIONALLY FROM`, `IS SOME`/`IS NONE`, `UNWRAP`) and limits; `Examples/Functional/OrderManagement.FunctionalDemo`
  runs end to end on .NET 11 / C# 15. The Functional package READMEs' documentation links and broken chaining
  example were corrected.
- **Documentation freshness audit (2026-12-30):** `docs/performance/DOCUMENTATION_AUDIT_2026-12-30.md` records
  the current v2.3.22 status, the updated documents and the deliberately historical benchmark snapshots.
  Active performance docs now lead with the current provisional fair-PK numbers (`manual/performance.md`
  §7.1/§7.14, `BENCHMARK_RESULTS.md`, `scdb/README.md`, `PROJECT_STATUS.md`, `FEATURE_MATRIX.md`, ARM64 report
  §9); old benchmark tables were marked historical; active version/install labels were aligned to **2.3.22**
  across manual, package READMEs and examples.

### Changed (coverage tooling)

- **Functional package measured by its own suite in the CI coverage job:** `tools/measure-coverage.ps1` now
  includes `SharpCoreDB.Functional.Tests` in its default five projects, and `codecov.yml`'s header matches the
  five suites. The Functional.Tests suite (99 tests) lifts `SharpCoreDB.Functional` line coverage from 9.68% to
  **67.53%** and the merged rate from 65.20% to **65.48%** (`97,416` lines / `63,785` covered), and closes the
  `codecov/patch` gap where new `FunctionalDb` UNWRAP lines were not exercised by the four older CI coverage
  suites. `tools/measure-coverage.ps1 -SelfTest` remains green (10/10).

### Fixed

- **Ecosystem, provider and server issue sweep (issues #1186–#1222):** distributed 2PC `PrepareTransactionAsync` now awaits the prepare command and marks the transaction `Prepared` before commit, while `CommitTransactionAsync` awaits the commit directly instead of routing it through the channel (#1186); replica promotion validates the shard and self-replication is rejected (#1191); shard creation validates connection strings before touching the filesystem (#1216); snapshot backups re-key to the requested target password and report table/row counts, logical copies and snapshots build at a temporary sibling path and move into place only when complete (#1187, #1188); the Serilog path-based sink owns and disposes its database (#1189); Functional SQL rewrites `IS SOME`/`IS NONE`/`MATCH SOME`/`MATCH NONE` predicates correctly (#1192); analytics `SUM`/`AVG` switch to a double accumulator for floating-point input and decimal overflow (#1193); `MunariumTokenizer` keeps signed/dotted scientific numbers, dotted/slash word chains and exponent suffixes (#1194, #1195); `Error` supports `==`/`!=` (#1196); `SharpCoreDbPasswordHasher.VerifyHashedPassword` returns `false` for empty stored hashes (#1197); `SingleFileStorageProvider` validates the full file layout on open and reports truncated regions as `ScdbCorruptionException` (#1198); internal snapshot helpers and private backup helpers no longer appear in public XML docs (#1199); outbox message ids include a payload hash (#1200); CQRS outbox retry-policy validation is shared between in-memory and SQL stores (#1202); in-memory event stores reject null events and invalid read windows (#1203); projection names resolve from runtime `IProjection.Name` (#1204); Provider.Sync maps SQL types to CLR/`DbType` metadata and fills missing primary keys (#1206, #1207); package README quick starts compile against the real APIs (#1208); client and server protocol stubs are shared rather than duplicated (#1210); backup verification throws `BackupIntegrityException` when checksum or test restore validation fails, and unknown wire kinds are rejected while list display tolerates them (#1212, #1213); `NetworkServer` fails fast and stays Stopped when its configured TLS gRPC port is not listening (#1214); killed sync workers reopen with the Items schema intact (#1215); the data provider registers its ADO.NET factory under `SharpCoreDB` via a module initializer (#1218); EF Core updates/deletes apply concurrency-token predicates and throw `DbUpdateConcurrencyException` on zero affected rows (#1219); FluentMigrator registration adds the SQLite processor (#1221); opening a directory database read-write a second time in the same process is rejected with `DatabaseInUseException` unless multi-writer mode is enabled (#1201). Pinned by targeted regression tests in the Graph, Search, Functional, Analytics, Identity, CQRS, EventSourcing, Projections, Distributed, Provider.Sync, EntityFrameworkCore, Server.IntegrationTests and core suites.
- **Graph edge-table traversal, GraphRAG validation and idempotent init (issues #1181–#1184, epic #1185):** `GraphTraversalEngine.TraverseUsingEdgeTable` now converts numeric edge endpoints through the shared coercion helper, so BFS/DFS/Dijkstra/bidirectional traverse source/target edge tables instead of returning only the start node; `GraphRagEngine.IndexEmbeddingsAsync` rejects wrong-dimension embeddings with `ArgumentException` before writing any row; `GraphRagEngine.InitializeAsync` skips schema creation when the embedding table already exists, making reopen initialization idempotent; `FullTextIndex.Add` treats an existing document id as a replacement, keeping `DocumentCount` distinct and maintaining average document length and postings. Pinned by `GraphEdgeTableTraversalTests`, `GraphRagEngineRegressionTests` and the updated `FullTextIndexTests`.
- **Single-file concurrency and crash safety (issues #1168, #1169, #1171, epic #1180):** one read-write provider per file per process is now enforced with a clear `DatabaseInUseException` for competing writers (the cross-process lock is reference-counted in-process, so two writers used to share the lock while keeping separate caches and corrupting blocks or returning stale counts); a read-only snapshot reader beside the writer keeps working. Autocommit writes are protected by an implicit page undo log between consistent flush points, so a process killed mid-write leaves a reopenable database with committed rows intact rather than a checksum mismatch; clean close discards the log. `PageBasedAdapter.Open` now owns and disposes its provider, and `ScdbMigrator` opens its source read-only. Pinned by `StorageCorruptionIssue1168Tests` (double-open rejection, 8-thread handle chaos, and a real child-process kill mid-write for encrypted and plaintext files).
- **NoEncryptMode reopen trap (issue #1170):** `DatabaseConfig.NoEncryptMode = true` is now an explicit opt-out of encryption on open as well as create, so a plaintext single-file database created with a password reopens with the same config and password instead of throwing under GHSA-86xv-48fp-47r6; plaintext files opened without `NoEncryptMode` remain refused with the convertible message. Pinned by `OpenIssues1170To1179Tests.NoEncryptMode_ReopenWithSameConfigAndPassword_ReadsPersistedRow`.
- **SQLite parity: `length()`, DDL validation and nested parentheses (issues #1172–#1176):** `length()` now counts Unicode code points before the first NUL on TEXT (matching SQLite for emoji, multibyte text and embedded NUL) and byte length on BLOB; `CREATE TABLE` rejects duplicate column names and unquoted reserved-keyword table names (`order` must be quoted) on both storage layouts; `DROP TABLE` on a missing table fails unless `IF EXISTS`; `SELECT (((((1)))))` evaluates to `1`. Pinned by `OpenIssues1170To1179Tests` across directory and single-file layouts.
- **SQLite-compatible implicit result column names (issue #1177):** unnamed aggregates and expressions are named by their SQL source text as written (`COUNT(*)`, `SUM(n)`, `MIN(n)`, `MAX(n)`, `COALESCE(name, 'NA')`, `CASE WHEN ... END`) instead of `cnt`, `sum`, `COALESCE`/`COALESCE:1`; repeated names keep the `:1` suffix convention. Pinned by `OpenIssues1170To1179Tests.ImplicitResultColumnNames_MatchSqliteExpressionText` and the updated aggregate/column-name suites.
- **Extensions package metadata and EF Core connection strings (issues #1178, #1179):** `SharpCoreDB.Extensions` now declares its FluentMigrator runtime dependencies instead of marking them `PrivateAssets="all"` (the public `FluentMigratorSharpRunner`/processor API needs them at run time), and the core `ConnectionStringBuilder` accepts the `Path=`/`Filename=` keywords emitted by `SharpCoreDBConnectionStringBuilder`, so `UseSharpCoreDB` accepts the official builder's connection string. Pinned by `OpenIssues1170To1179Tests`.
- **YesSql document table initialization (issue #1220):** `UseSharpCoreDB` now configures
  `Configuration.CommandInterpreter = new SqliteCommandInterpreter(configuration)` alongside the SQLite dialect and
  connection factory, so `store.InitializeAsync()` executes YesSql's DDL instead of silently skipping document table
  creation and failing later with `no such table: orc_Document`. Pinned by `YesSqlProviderTests` covering document
  save/query, map-index round-trip, reopen persistence, concurrent sessions and a manually assigned `SqliteDialect`.
- **Functional SQL `UNWRAP ... AS alias DEFAULT` lost its default:** the row carried the alias column while
  defaults were written back to the source-column key, leaving `SafeEmail` empty when `Email` was null. The
  default now updates the alias key (keeping its casing) or falls back to the source column when the result has
  no alias key; optimistic SQL `DEFAULT <literal>` placeholders continue to work. Found while running the new
  Functional demo. Pinned by `FunctionalSqlSyntaxTests.Unwrap_Default_AppliesToAliasColumn_WhenEmailIsMissing`
  (red before fix: `Expected "none", Actual ""`; green after; Functional suite 99/99).
- **Record read cache batch invalidation (Spec 019 T025 regression):** batch overwrite/tombstone/flush writers now invalidate the enclosing touched byte span once per batch instead of calling range invalidation for every record; a wide span falls back to the pre-T025 O(1) whole-file invalidation while single or sparse writes keep bounded range invalidation. This removes the per-record invalidation loop that slowed the product-default encrypted fair-PK benchmark after T025 (paired UPDATE median 0.720x -> 1.085x SQLite; DELETE 1.095x -> 1.790x; pre-T025 control 1.098x / 1.769x on the same NOISY box). Pinned by `RecordReadCacheRangeInvalidationTests.BatchOverwriteAndTombstone_InvalidateWarmReadCacheOncePerBatch` (red before: 200 range-invalidation generation bumps; green: 1).
- **Single-file row aliasing (issue #1155):** `SingleFileTable.Insert` and `InsertBatch` now cache a copy of each caller row dictionary instead of retaining the caller's instance. Mutating or reusing an input dictionary after the insert no longer changes the live cache or desynchronizes the primary-key index (the directory layout already serialized its own copy). Pinned by `SingleFileRowAliasingTests` (cache, index and reopen for both insert paths).
- **Data loss (issue #1146): the single-file new-block guard no longer rewrites a valid allocation below `FsmBlockEnd` to an unreserved offset after FSM relocation.** Since the dynamic-metadata layout (#345), `GrowFsmBlockAsync` frees the old FSM pages below the relocated block, and `AllocatePages` legitimately returns them for small new blocks. The guard now rejects only an allocated extent that truly overlaps the current FSM block (`[FsmBlockEnd - FsmBlockLength, FsmBlockEnd)`), throws `InvalidDataException` without leaking pages or persisting a block entry, and accepts extents that merely touch the FSM boundary; zero-length blocks keep offset `0` and allocate no pages. Pinned by `FsmRelocationAllocationTests` (`FsmRelocation_NewSmallBlock_UsesFreedOldFsmPages_AndRoundtripsAfterReopen`, `FsmRelocation_AllocationBelowFsmBlockEnd_DoesNotAliasWithFollowingBlock`, `WriteNewBlock_ExtentOverlappingFsmBlock_ThrowsInvalidDataException`, `WriteNewBlock_ExtentAdjacentToFsmBlock_IsAccepted`, `WriteNewBlock_ZeroLength_KeepsOffsetZero`).
- **Data loss (issue #1160): closing a connection with an open transaction now discards the transaction's recovery image after the rollback succeeds.** Previously the close kept the single-file page undo image and the directory batch/DDL undo journals, so a later commit on the shared instance was overwritten by the stale image on the next open. The directory pre-DDL data-file snapshot also reads with shared access (`FileShare.ReadWrite | FileShare.Delete`), so `ALTER TABLE` inside a transaction after an `UPDATE`/`DELETE` no longer fails with the data file locked. Pinned by `CloseTransactionRecoveryTests` and the updated `UncommittedTransactionKillTests.AnAbandonedTransaction_IsUndoneOnTheNextOpen` (process-kill probes unchanged).
- **Parameterized UPDATE foreign keys and key-parameter coercion (issue #1161):** a parameterized `UPDATE` on a table taking part in a foreign key now runs `SqlForeignKeyEnforcement.BeforeUpdate` (validation and `ON UPDATE` CASCADE/SET NULL) by falling back to the bound text path; parameterized primary-key `UPDATE`/`DELETE` fast paths convert the key parameter only when it matches the key's storage type exactly, so `1.5`, `2.4m`, text, empty text and overflowing longs match no row on the directory layout instead of throwing. Pinned by `DataParityIssue1161Tests` on both layouts.
- **UPDATE and DELETE triggers now fire (issue #1162):** `BEFORE`/`AFTER UPDATE` and `DELETE` triggers execute with `OLD.*`/`NEW.*` values (bare or quoted spellings) on every SQL path, including literal and parameterized statements, computed SET values, subquery DML and `Provider.Sync` change-tracking triggers. Tables without UPDATE/DELETE triggers keep the fast paths; trigger bodies are non-recursive per table and event. Pinned by `UpdateDeleteTriggerTests` and `ChangeTrackingProvisioningTests.ProvisionTracking_InsertUpdateDelete_TriggersTrackTheRowWithoutRecordChangeAsync`.
- **Declared `COLLATE NOCASE` in WHERE predicates (issue #1163):** the compiled condition evaluator now receives each column's declared collation (NOCASE and RTRIM supported; locale-aware collations keep the legacy path), applying SQLite's collation precedence to `=`, `<>`, `>=`, `IS`/`IS NOT`, `IN`/`NOT IN`, `BETWEEN`, column-to-column comparisons and CASE. All forms now return SQLite's rows for SELECT, UPDATE and DELETE on both layouts; simple `column = value` lookups no longer mistake a bare identifier for a key literal. Pinned by `CollationWherePredicateParityTests` and the extended `WherePredicateParityTests`.
- **`LIMIT 0` on aggregate and simple SELECT fast paths (issue #1165):** `SELECT COUNT(*) ... LIMIT 0` returned one aggregate row instead of zero. The `COUNT(*)` shortcut now applies `LIMIT`/`OFFSET` to its one aggregate row (`LIMIT 0` returns no rows, an offset past the row skips it), and the simple point-lookup, compiled-query parameterized and projection streaming fast paths now apply a zero limit instead of treating it as "no limit". Pinned by `LimitZeroIssue1165Tests` (9 cases across directory, plaintext single-file and encrypted single-file; 6 failed before the fix), plus `CompiledQueryExecutorTests.ExecuteParameterized_LimitZero_ReturnsNoRows` and `CompiledQueryExecutorTests.ProjectionExecutor_LimitOffsetWithLimitZero_ReturnsNoRows`.
- **DDL keyword whitespace (issue #1166):** `CREATE  TABLE`, `CREATE\nTABLE` and `CREATE\tTABLE` threw `ArgumentNullException(_tableFactory)` on the single-file layout because the DDL dispatch matched only the literal one-space prefix and fell through to the DML-only parser; the same single-space prefix checks in catalog DDL routing, schema-change detection, SQL validation and the PostgreSQL wire command tag now match keyword sequences across any whitespace. `CREATE TABLE IF NOT EXISTS` is read from the parsed clause rather than a literal substring. Pinned by `DdlWhitespaceIssue1166Tests` (12 cases across directory, plaintext single-file and encrypted single-file; 10 failed before the fix) and `BinaryProtocolCommandTagTests.HandleQueryAsync_DdlWithWhitespaceBetweenKeywords_ShouldReportTheDdlTag`.

### Changed (performance — Spec 019 SQLite parity epic, provisional on a NOISY ARM64 box)

- **INSERT / index maintenance:** no longer creates a redundant automatic hash index on primary-key columns (PK
  lookups route to the B-tree); batch INSERT key-slice reuse/capacity and per-batch validation planning reduce engine
  work. Paired INSERT measured 1.31x SQLite (24 reps, 1.02–1.49) and at-rest engine allocation 621 → 536 B/row
  provisionally.
- **Encrypted UPDATE:** batch-wide plaintext scratch + span sealing in contiguous fixed-width UPDATE lowered the
  encrypted bulk-update allocation canary 593.8 → 425.2 B/op (T019); paired UPDATE/DELETE measured 1.44x / 1.95x
  SQLite (24 reps, wide slow-tail ranges) provisionally. No encryption or durability change.
- **WHERE/scan:** WHERE is compiled once per scan and evaluated directly on `StructRow` without a per-row dictionary
  (filtered scan allocation −18.2%, 1.33x faster in the T023 profile); unbound `@parameter` placeholders now throw
  the same `Missing required parameter` error as `ExecuteQuery`; `StructRow` now treats `DBNull` as SQL NULL.
- **Projection:** `QueryExecutor` decodes only the projected StructRow columns for simple column projections
  (−5.6% allocation on the narrow-projection profile; `StructRow` materialisation still dominates).
- **Record read cache:** capacity overflow evicts the least-recently-used page per file instead of clearing the whole
  file cache; batch overwrite/tombstone/flush paths compute their enclosing touched byte span once and invalidate it
  once per batch (a wide span falls back to whole-file invalidation).
- **Observability:** additive opt-in `SharpCoreDB` EventCounters for record-cache hits/misses/evictions,
  plan-cache hits/misses, index-usage-cache hits/misses and statement-lock waits (inert without a listener);
  reproducible `--mixed` 70R/20U/10D benchmark mode added to the comparative harness. The mixed measurement exposed a
  large honest gap: product-default SharpCoreDB 1,307 ops/s vs plaintext prepared SQLite 335,531 ops/s (0.0039x).
- **Parameterized SQL DML (round 2):** parsed DML ASTs are cached per exact SQL template (bounded) and simple
  primary-key equality parameterized UPDATE/DELETE statements route through the typed structured update/delete
  cores instead of re-parsing (~302 KB AST per statement) and scanning every row; DELETE keeps foreign-key
  CASCADE/RESTRICT enforcement and every non-simple shape keeps the existing fallback. Same-shape probe:
  parameterized UPDATE 470 → 37,274 ops/s and 1,180,609 → 8,794 B/op; parameterized DELETE 3,446 → 43,555 ops/s
  and 166,692 → 3,730 B/op. Mixed 70R/20U/10D 16-rep archive: 12,805 ops/s vs same-run SQLite 393,988 (0.0325x;
  still provisional on the NOISY box and far behind prepared plaintext SQLite).
- **Primary-key point reads (round 3):** a simple primary-key equality `SELECT` on a missing or deleted key now
  answers empty from the authoritative PK B-tree instead of falling through to a full table scan; live-row
  allocation is unchanged, numeric/boolean parameters avoid an extra key string, and SQLite affinity literals,
  non-binary collations and PageBased keep the legacy predicate path. Same-shape probe (500 rows, 100 pending
  deletes): deleted-key parameterized read 386.7 ms / 242,644 B/op → 2.4–2.6 ms / 216 B/op (provisional NOISY box);
  mixed 70R/20U/10D 16-rep archive: SharpCoreDB median 52,630 ops/s vs same-run SQLite 311,969 (paired ratio
  0.1687x; prior round-2 archive 12,805 / 0.0325x, cross-run provisional). No format/encryption/durability/API
  change.
- **Providers:** documentation now promotes linq2db `BulkCopy`/`InsertBatchAsync` (1.87x per-row inserts measured)
  and explains EF Core `SaveChanges`/ADO transaction trade-offs; EF Core's literal SQL formatting was kept after
  parameterisation measured slower (1.50x slower UPDATE, 1.26x slower DELETE).
- Full evidence and caveats: `docs/manual/performance.md` §7.3.4–§7.3.5 and §7.11, `docs/performance/WORKLOG.md`,
  `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`; design-only owner-gated notes for integer PK rowid keys
  (T027) and DELETE slot reuse/PageBased (T028). No on-disk format, fixed-width default or encryption guarantee
  changed.

## [2.3.22] - 2026-12-29

### Fixed

- **Security (GHSA-fp84-x53p-3jgg, issue #1089): PostgreSQL-wire sessions now enforce the configured role, tenant/database scope, and opt-in database grants on every read/write path.** Simple queries preflight every statement in the batch before executing the first; the extended protocol authorizes Parse, portal Describe, and Execute, including a second check after a mid-session grant revocation. Reader sessions are refused DML, DDL, row-locking clauses, `nextval`/`setval`, and policy administration with SQLSTATE `42501` without changing rows, schema, sequence values, locks, or policies; Writer sessions cannot perform Admin-only operations; Admin sessions retain configured access under the same grant rule. The binary startup CONNECT check and gRPC/REST/session grant checks now share the canonical opt-in grant decision, so grantless role-governed users retain access while grant-scoped users need a matching active grant. The endpoint also reports `is_superuser=on` only for Admin sessions. Pinned by `PgWireStatementClassifierTests`, `PgWireAuthorizationReaderTests`, `PgWireAuthorizationWriterTests`, `PgWireAuthorizationAdminTests`, `PgWireAuthorizationGrantTests`, `PgWireAuthorizationStateTests`, and `PgWireAuthorizationDecisionTests`.

- **Single-file transaction boundaries wait for in-flight registry snapshots (issue #970 follow-up).** Registry flushes no longer report clean while their snapshot is still being written; rollback flushes and the next transaction wait for the serialized registry write before clearing or starting the undo image. `RegistryFlushTransactionBoundaryTests` deterministically reproduces the timing window and verifies recovery keeps the pre-transaction block readable.

- **DDL convergence (issue #1104, epic #989 step 3) is pinned across both storage layouts.** Transactional CREATE, ALTER and DROP behavior is covered for commit, rollback, savepoints, close/reopen and the second transaction after rollback; the DDL transaction edge and in-transaction suites pass for directory and single-file databases.

- **SELECT routing convergence (issue #1103, epic #989 step 4) is pinned across AST and legacy query shapes.** Set operations, joins, parameters, subqueries and AST-only SELECT items route through the guarded executor paths while the shared SQLite sequence, syntax and generated-oracle suites verify parity on both layouts.

- **Shared engine paths no longer downcast to `SingleFileTable` (issue #1101, epic #989 step 5).** Transaction begin/commit/rollback/reload/flush, batch update, rename, schema persistence, hidden-column selects, batched INSERT routing, cache-backed struct-row materialization and `INSERT OR IGNORE|REPLACE`/`ON CONFLICT` conflict resolution now go through `ITable` members with defaults, so the directory and single-file layouts cannot be silently skipped by a shared caller. Both layouts implement the unique/primary conflict contract, and the changelog's parity tests exercise it through `ITable` plus the transaction, DDL, insert and rowid regression suites.

- **Uniqueness enforcement is now one shared path for both storage layouts (issue #1105, epic #989 step 2).** `UniqueKeyRules` owns the canonical collation-aware key form (`NOCASE`, `UNICODE`, `RTRIM`), length-prefixed composite keys, row and batch verification, and the shared INSERT/UPDATE transition checks; directory `Table` and `SingleFileTable` both call it for `CREATE UNIQUE INDEX`, `ALTER TABLE … ADD UNIQUE`, INSERT and UPDATE instead of maintaining separate algorithms. `VerifyUniqueIndexCanBeCreated` and unique-constraint index refresh moved onto the `ITable` contract so both DDL parsers use the same validation, and single-file primary/unique tuple keys use the same canonical composite-key encoding. Pinned by `UniqueKeyRulesParityTests` (CREATE UNIQUE INDEX / ALTER ADD UNIQUE / INSERT / UPDATE with NOCASE and RTRIM on both layouts), `FilteredIndexTests` and the uniqueness/SQLite suites.

- **The remaining WHERE evaluator copies now route through the shared `SqlWhereEvaluator` / condition compiler (issue #1102, epic #989 step 1 follow-up).** The dead `DatabaseExtensions` evaluator, the legacy join/DML/per-parser WHERE readers, the separate `CompiledWherePredicate` and the `SubqueryExecutor` condition evaluator are gone; the AST condition bridge and `JoinConditionEvaluator` evaluate covered shapes through the shared compiler, and the AST SQL visitor now renders unary `NOT` correctly. `NOT n` in an AST query now excludes the NULL row as SQLite does, and `n IS NOT 10` works in subqueries and joins. Pinned by `WhereEvaluatorConvergenceTests`, `WherePredicateParityTests`, `CompiledWherePredicateTests`, `SubqueryTests`, `CollationJoinTests` and 4,473 query/join/AST/collation tests.

- **One WHERE evaluator for both storage layouts and every statement kind — `IS` / `IS NOT` with a value, arithmetic and unary-plus operands, `NOT` of NULL, and compound predicates without spaces now return SQLite's rows in SELECT, UPDATE and DELETE (issue #1098, epic #989 step 1).** The duplicate evaluator in `SingleFileTable` is gone: the table now calls the shared `SqlWhereEvaluator` (as `Table` and `MvccTable` already did), and `SqlWhereEvaluator.Matches` routes the whole condition through the compiled `SqlScalarExpression` condition first — the path that implements SQL's three-valued logic, `IS [NOT]`, arithmetic and expression operands. A condition that reads a column with a non-binary collation or a locale keeps the collation-aware path. `SqlInPredicate.SplitTopLevelLogical` recognises `OR` / `AND` at token boundaries, so `a='x'OR a='y'` and `((n<20)OR(n>25))` are read as the compounds they are instead of one malformed token. The directory UPDATE/DELETE hash-index fast paths only take a literal that converts directly to the column's index key (issue #1098: `UPDATE … WHERE n = 1e1` and `n = -(-10)` looked up the raw text in the hash index, found nothing and reported no row updated); any other literal falls back to the full predicate. Pinned by `WherePredicateParityTests` (32 predicates × SELECT/UPDATE/DELETE × both layouts) and the existing WHERE/collation suites.

- **A trailing `;` is no longer part of the WHERE clause: `WHERE id = 1;`, `WHERE n < @p;`, `WHERE n IN (10, 20);` and `UPDATE … WHERE id < 2;` now affect exactly the rows SQLite does on both layouts (issue #1096).** The terminator stayed attached to the last token (`1;` compared as text), so `=` matched nothing while `<` / `<>` matched every non-NULL row and `UPDATE … WHERE id < 2;` changed all three rows. `SqlStatementText.Normalize` strips comments, the trailing statement terminator and qualified-name spellings once, at every statement entry point (both databases and `SqlParser`). Pinned by `TrailingSemicolonTests` (SELECT, UPDATE, DELETE, parameters, `IN`, `IS NULL`, `LIKE`, `BETWEEN` on both layouts).

- **DDL inside a transaction: DROP + CREATE of the same table, UPDATE before DROP COLUMN / RENAME TO, rolled-back DROP COLUMN / RENAME TO, and closing a connection with a transaction open now behave as SQLite does on both layouts (issue #1097).** Both layouts track tables dropped inside the open transaction: a CREATE under the same name claims the name, starts with a fresh file (single-file storage keeps the old block bytes to put back on rollback), and the drop's commit teardown leaves the re-created table alone. Directory `ALTER TABLE … DROP COLUMN` inside a transaction now discards the stale transaction buffers, captures the pre-DROP bytes and records a schema-undo entry (the UPDATE; DROP COLUMN; COMMIT sequence lost rows before). Directory `RENAME TO` records a DDL undo entry and re-keys the storage transaction buffers to the moved data file; single-file `RENAME TO` carries the transaction snapshot to the renamed table, so COMMIT no longer fails with "Table v is not in a transaction" and ROLLBACK moves the table back. Closing a connection (or disposing a handle) rolls an open single-writer transaction back — keeping the crash-recovery image so the issue #928 kill-recovery contract still holds — so the next `BEGIN` succeeds and uncommitted writes do not survive. The process-kill case during DDL inside a directory transaction is recovered too: before a schema-changing statement rewrites, moves or deletes a file inside an open transaction (`CREATE TABLE`, `DROP TABLE` + `CREATE TABLE` of the same name, `ALTER TABLE … ADD/DROP COLUMN`, `RENAME TO`), the database appends the file's pre-transaction bytes — or a delete marker for a table the transaction creates — to a durable `ddl.undo` image beside `batch.undo`, together with the pre-change metadata; the next open restores those files when no commit log exists and replays the row journal only for the files the image did not restore, so committed rows and the old schema survive and uncommitted rows and schema changes are gone (or the dropped table is back) exactly as before the transaction began. A commit discards the image; closing a connection with an open DDL transaction keeps it beside the row journal for the idempotent replay. Pinned by `DdlTransactionEdgeTests` (8 cases × both layouts), `DirectoryDdlKillTests` (process-kill and close scenarios for `CREATE TABLE`, `DROP TABLE`, `DROP TABLE` + `CREATE TABLE`, `ADD`/`DROP COLUMN` and `RENAME TO`, plus a committed control), `DdlInTransactionTests`, `TransactionCrashAtomicityTests` and `UncommittedTransactionKillTests`.

- **PostgreSQL wire on the multi-writer (MVCC) store: a single `CREATE TABLE` over the extended protocol no longer fails with `42601 (DDL is exclusive)` (issue #1093).** `HandleExecuteAsync` opened an implicit MVCC transaction for every extended-protocol statement, including a standalone schema statement outside `BEGIN`, so the MVCC DDL-exclusivity guard refused it and the `DurabilityKill9Tests` multi-writer setup failed before its kill points. Top-level schema statements now skip the implicit MVCC transaction when no transaction is open; DDL inside an explicit transaction or a multi-statement implicit batch is still refused. Pinned by new `PgWireMvccTransactionsTests` cases for extended-protocol and simple-query `CREATE TABLE`, explicit-transaction refusal, and the previously failing `DurabilityKill9Tests.FullSync_MultiWriter_EveryAcknowledgedCommitSurvives_TwoKillPoints`.

- **Security (GHSA-xxm7-gph5-rvqp): a catalog name in a comment or string literal no longer bypasses row-level security.** `PgCatalogService` and `PgCatalogQuery` matched catalog names as substrings of the whole SQL text, so a user query that merely mentioned `pg_class` in a comment or string literal was routed through the catalog service and executed directly without `RowLevelPolicyEngine`. They now tokenize the statement with the PostgreSQL lexer, detect only genuine `FROM`/`JOIN` table sources, skip non-read statements, and refuse a catalog query that also reads a user table with an enforced row-level policy (`42501`) instead of returning unfiltered rows. Pinned by `PgWireRowLevelSecurityTests` for comments, block comments, string literals, extended-protocol parameters, joins, comma joins and subqueries. Full RBAC/database authorization across all wire paths remains #1089.

- **PostgreSQL wire on single-file storage: rollback now discards writes and DDL (issue #1092).** `SingleFileDatabase` inherited the no-op `IDatabase` storage-transaction seam, so a PgWire transaction's rollback left inserted and updated rows and created tables behind. `BeginStorageTransactionOnly`, `CommitStorageTransaction` and `RollbackStorageTransaction` now drive the single-file batch-update transaction (table snapshots, DDL undo log and transaction undo image), with commit and rollback idempotent once no transaction is active. Because committing reloads the table row cache from storage, a JSON-loaded `BLOB` column now decodes its base64 representation back to `byte[]` instead of returning a string. Pinned by `PgWireSingleFileRollbackTests` on both Directory and SingleFile storage (Npgsql `RollbackAsync`, SQL `BEGIN`/`ROLLBACK`, rolled-back `CREATE TABLE` and committed rows) and by `NpgsqlDeckSchemaObjectsTests.Update_HexByteaLiteral_StoresTheBytes` for a committed `BLOB`.

- **Security (GHSA-7fhm-ff59-2gx2): the PostgreSQL-wire listener now requires TLS and validates passwords.** Previously `BinaryProtocolHandler` admitted a startup after checking only that the configured username and database existed, answered `SSLRequest` with `N`, and left the session in plain text. The listener now answers `SSLRequest` with `S`, upgrades to `SslStream` with the server certificate and configured minimum TLS version, refuses a plaintext startup with `FATAL 08P01`, and challenges for a password (`AuthenticationCleartextPassword`, only inside TLS) before checking credentials through `UserAuthenticationService` (hash verification, lockout, and Binary audit events). Unknown users and wrong passwords return the same `28P01` failure, and database existence is checked only after authentication. `EnableBinaryProtocol` is now `false` by default; enable it explicitly when PostgreSQL-wire clients need the endpoint. `BinaryProtocolHandshakeTests` covers the TLS-required, no-password, wrong-password, and successful handshake cases.

- **PostgreSQL wire: a database tool that reads partitions can list and script tables again.** Passenger's DB Deck joins `pg_inherits` for its object tree, completion and Show DDL since its 0.5.9, and failed with `no such table` because the catalog did not have it. `pg_inherits` is now a catalog table with PostgreSQL's columns and no rows (the engine has no partitions), `pg_get_partkeydef` answers NULL, and `quote_ident` quotes a name as PostgreSQL does: mixed-case, spaced and reserved names, not plain ones. Pinned on both storage layouts by `NpgsqlDeckSchemaObjectsTests`.

- **A CQRS aggregate that raises two events in the same clock tick no longer loses the second one in the outbox.** `OutboxEventPublisher` builds the message id from `aggregateId-eventType-TimestampUtc.Ticks`; on macOS `DateTimeOffset.UtcNow` has ~1 ms resolution, so two back-to-back `RaiseEvent` calls shared a tick, the second message id collided and the store rejected it as a duplicate (`AggregateRoot_PublishPendingEventsToOutboxAsync_PublishesAllEvents`: Expected 2, Actual 1 - the macOS CI flake). `AggregateRoot.RaiseEvent` now keeps per-aggregate timestamps strictly increasing (a shared tick is bumped by one tick), so every raised event has its own id.

### Changed

- **The OrchardCore example moved to its own repository (issue #990).** `Examples/Web/Orchardcore` was 2,502 of the repository's 5,426 tracked files (46 %); it now lives at [MPCoreDeveloper/SharpCoreDB.OrchardCoreExample](https://github.com/MPCoreDeveloper/SharpCoreDB.OrchardCoreExample) with its package pins (`OrchardCore.Application.Cms.Targets` 3.0.1, the `SixLabors.ImageSharp` / `MySqlConnector` / `Microsoft.Identity.Web` transient pins) and its preview feeds in its own `Directory.Packages.props` and `NuGet.Config`. The folder left the tracked tree, the `.slnx`, and `Directory.Packages.props` lost the 13 package pins only the example used; `Examples/README.md` links to the new home.
- **One place for the build facts: the version, the reference switch, the solution - and the nullability suppressions moved to the projects that still need them (issue #988).** The package version is written once (`SharpCoreDBVersion` in `Directory.Packages.props`); the 28 package projects read `<Version>$(SharpCoreDBVersion)</Version>` instead of writing `2.3.21` a 28th time. `UseSharpCoreDBPackage` is the one reference switch: unset means project references inside the clone and NuGet packages outside it, and the two historical names (`UseLocalProjectReferences`, `UseLocalSharpCoreDbSources`) are gone - the workflows pass `/p:UseSharpCoreDBPackage=false`. One root solution remains: `SharpCoreDB.slnx` (`SharpCoreDB.CI.slnf` targets it; the three example projects that existed only in the deleted `SharpCoreDB.sln` moved in). The root `<NoWarn>` no longer mutes the nullability and member-hiding codes - `CS8601`, `CS8602`, `CS8604`, `CS8625`, `CS8629`, `CS0108`, `CS0114`, `CS8765` - they are re-added per project where the warning still fires (16 projects): with the root `NoWarn` bare the CI solution build reported 784 compiler warnings, after the per-project re-add it is 184, and those are the codes that were never suppressed (CS0419, CS8600, CS8603, CS1574, ...).

### Added

- **PostgreSQL wire: SCRAM-SHA-256 authentication (issue #1090).** The binary protocol listener now offers `AuthenticationSASL` (`SCRAM-SHA-256`, auth types 10/11/12) over TLS instead of challenging for a cleartext password by default. Users can configure a PostgreSQL-style `ScramVerifier` (`SCRAM-SHA-256$<iterations>:<salt>$<stored-key>:<server-key>`) or keep a versioned `pbkdf2-sha256` `PasswordHash`, from which the server derives the SCRAM keys without plaintext. Unknown users and legacy-only accounts complete the same-shaped exchange with a dummy verifier and fail with `28P01`, preserving lockout and Binary audit events; malformed, oversized or unsupported SASL messages fail with `08P01`. `Security:AllowCleartextPasswordFallback` defaults to `false`; setting it to `true` is the explicit legacy compatibility escape hatch for SHA-256 hex users during migration. Pinned by `ScramSha256Tests` (RFC 7677 vector, PBKDF2 derivation, verifier validation, legacy rejection, Npgsql over TLS success and `28P01` failure), `BinaryProtocolHandshakeTests` and the updated compatibility smoke client; documentation covers the wire flow and migration path.

- **DiskANN T045: the 1M-vector measurement (issue #1080, spec 016 E8) - the in-memory Vamana graph holds 1M x 128-dim vectors in 646 MB (774 MB with sq8) and answers 665-1 652 queries/s.** `tests/SharpCoreDB.VectorSearch.Tests/DiskAnnScaleMeasurement.cs` (env-gated `SCDB_DISKANN_MEASURE=1`, default off) runs both encryption arms (`encrypted` default and `NoEncryptMode=true`) x both traversals (`none`, `sq8` rescore 64) over the directory layout: `EstimatedMemoryBytes` 645,935,700 (646 B/vector, the 512 MB float32 store) unquantized and 773,883,892 (774 B/vector, 128 MB of codes) with sq8, working set 3.07-3.70 GB (peak 3.91 GB); graph build 727-768 s (`none`) and 1 519-1 663 s (`sq8`); seeding 8.9 s plaintext vs 14.2 s encrypted and index read+publish 2.4 s vs 5.0 s; 0.59-0.69 ms index-only (1 444-1 652 qps) and 0.69-0.87 ms through the optimizer for `none`, 1.19-1.49 ms / 665-830 qps for `sq8`. The full tables and the T046 verdict are in `docs/Vectors/PERFORMANCE_NOTES.md` section 8: the decision stands - no memory wall at 1M x 128 dims, the SSD-resident engine stays unbuilt; the 1 536-dimension arithmetic and recall@10 at 1M are named as not measured. T045 ticked in `specs/016-diskann-in-the-engine/tasks.md`.

- **EF Core 11: the remaining pins and audits — the seven breaking changes, the `EF1004` note, `NULLIF`, the complex-type migration, an EF 11-shaped migration and `Migrate()` itself (issue #1079, spec 014 T006/T007/T008/T012/T013/T028/T029/T030).** `Database.Migrate()` did not work at all on this provider: it registered no `IHistoryRepository` and no `IRelationalDatabaseCreator`, so the migrator threw "Unable to resolve service for type 'Microsoft.EntityFrameworkCore.Migrations.IHistoryRepository'" while it was being activated. The provider now carries `SharpCoreDBHistoryRepository` (the `__EFMigrationsHistory` table, the engine's `information_schema.tables` existence probe, the `IF NOT EXISTS` spelling of the create script, a no-op database lock — one engine instance per file per process, #918 — and named `NotSupportedException`s for the `IF … END IF` block scripts the engine cannot write, i.e. `dotnet ef migrations script --idempotent`) and registers `IRelationalDatabaseCreator` beside `IDatabaseCreator`. The model customizer stopped refusing owned types as well: it called `modelBuilder.Entity(entityType.ClrType)` for every primary key and for every temporal converter, which answers "cannot be configured as non-owned because it has already been configured as owned" for an owned collection item and "cannot be added to the model because its CLR type has been configured as a shared type" when one CLR type is owned by two navigations; it now writes the facets on the property metadata and leaves owned types alone (an owned type's key is its owner's). **Pinned:** `NULLIF` — EF Core 11 compacts a conditional that answers NULL into `NULLIF("b"."Name", 'alpha')`, which the engine answers (`SqlParser.DML.cs` `EvalNullIf`, SQLite's storage-class comparison), in `EfCore11CompatibilityTests.NullIf_…` (SQL text, rows, and `SELECT NULLIF(10, 10)`/`NULLIF(10, 20)` over the provider's connection); the `EF1004` analyzer (it ships in `Microsoft.EntityFrameworkCore.Analyzers`, the package EF Core itself brings in, so the provider has nothing to implement — the pin reads that assembly of 11.0.1 and holds the id and its code fix); the migration run to the complex-type model and the named refusal of a complex type mapped with `ToJson()` ("cannot have both a column name ('Address_PostalCode') and a JSON property name ('PostalCode') configured"); the null complex property through `ReloadAsync` (EF 11's dotnet/efcore#37559); an EF 11-shaped migration (`_20261118152232_AddBlog`, file-scoped namespace) applied by `Migrate()` with its history row, the snapshot's `LastMigrationId`, and EF 11's `OldMigrationVersionWarning` for a snapshot written by an older EF major; `--context "*"` and `--offline` as two contexts in one assembly whose migration lists are read without creating a database file. **The seven breaking changes** — `EfCore11BreakingChangesTests` holds the no-migrations row (EF 11.0.1 defines the event at `LogLevel.Error`, so `Migrate()` logs "No migrations were found in assembly …" and returns; `ConfigureWarnings(w => w.Throw(RelationalEventId.MigrationsNotFound))` is what turns it into the documented exception), `Property` vs primitive collections (`Property(t => t.Tags)` on a `List<int>` is a scalar now, the convention-discovered member is a primitive collection), the owned-instance reuse throw ("Owned entity types cannot have multiple owners pointing to the same instance"), and the owned-JSON-collection warning. **Recorded, not green:** the split-query concurrency exception (`DbQueryConcurrencyException`) does not fire on this provider's reader, so a dangling child row answers; the owned-type and TPT tables are still wrong, because `EnsureCreated` writes one `CREATE TABLE` per entity type — an owned type asks for the owner's table a second time ("Table … already exists") and a TPT derived table carries the base type's columns, with `OfType<Dog>()` then answering 0 rows. The provider README gained a *Migrations* section with the EF 11 `Microsoft.EntityFrameworkCore.Design` note (the EF tools packages no longer reference it transitively, dotnet/efcore#37739).
- **EF Core 11: a `ToJson()` complex type is one `json` column, read through the engine's `json_extract` (issue #1082, the rest of #1078, spec 014).** `ComplexProperty(c => c.Contact, b => b.ToJson())` now builds and round-trips on both layouts; the three measured blockers are gone. **Model building:** the flattened-column naming of #945 (`SharpCoreDBModelCustomizer.NameComplexTypeColumns`) no longer writes a column name onto a JSON-mapped complex type (`complexType.IsMappedToJson()`), which is what failed with "Property 'Contact.Address#Address.City' cannot have both a column name ('Address_City') and a JSON property name ('City') configured"; `SharpCoreDBFlattenedProperties.EnumerateFlattenedProperties` leaves a JSON-mapped complex type's members out as well, so the temporal converters, the vector auto-load and the DDL never take them for columns, and the new `EnumerateJsonComplexProperties` names the one column they share. The flattened naming still holds for the complex types that are *not* mapped to JSON — `Billing_Iban` beside `Contact json` on the same entity is pinned. **Type mapping:** `SharpCoreDBJsonTypeMapping : StructuralJsonTypeMapping` answers EF Core's `JsonTypePlaceholder` request in `SharpCoreDBTypeMappingSource` with the engine's declared `json` column type (issue #957); the mapping reads the column as text (`GetDataReaderMethod` -> `DbDataReader.GetString`) and hands the materializer a UTF-8 `MemoryStream` (`CustomizeDataReaderExpression`), as SQL Server's structural JSON mapping does. `SharpCoreDBDatabaseCreator` emits `Contact json` in the CREATE TABLE (and in a temporal entity's history table). **Writes:** the provider's own save path (`SharpCoreDBDatabaseProvider` / `SharpCoreDBRelationalDatabase`) builds its INSERT/UPDATE straight from the entity's properties, so `SharpCoreDBJsonColumns.Serialize` writes the document with EF's own `JsonValueReaderWriter` of each property (falling back to `System.Text.Json` where a provider mapping carries none), keyed by `GetJsonPropertyName()`; a nested complex type becomes a nested JSON object, a null complex property a SQL NULL, and an UPDATE rewrites the whole document. **Reads:** `SharpCoreDBQuerySqlGenerator.VisitJsonScalar` answers EF Core's `JsonScalarExpression` with the engine's tier-0 `json_extract(doc, '$.path')` (issue #953) — the spelling the engine's own JSON path index serves (issue #957) — instead of the relational base's "must be handled by the provider-specific visitor" refusal; an entity read still selects the whole document (`SELECT "a"."Id", "a"."Name", "a"."Contact"`) and EF materializes it with its JSON reader, while a projection or a predicate over one member is `json_extract("a"."Contact", '$.City')`. The engine's `json` column type refuses a malformed document at write time on INSERT and UPDATE, on both layouts. Pinned by `tests/SharpCoreDB.EntityFrameworkCore.Tests/JsonColumnTests.cs` (9 cases: round trip with a nested JSON object, a JSON null member and a NULL document; update; the one-column shape with `information_schema.columns` reporting `data_type = 'json'` and the DDL's `Contact json`; the `ToQueryString` pins; the engine's refusal of a malformed document). **Deduplication (the Sonar gate):** `SharpCoreDBRelationalDatabase` no longer carries its own copy of the SaveChanges pipeline — it forwards `SaveChanges`/`SaveChangesAsync` to a `SharpCoreDBDatabaseProvider` over the same connection (and keeps the internal `FormatSqlValue` forwarding for `SqlValueFormattingTests`), and the four identical `DATEADD`/`STRFTIME`/`GROUP_CONCAT`/`GRAPH_TRAVERSE` argument loops in `SharpCoreDBQuerySqlGenerator.VisitSqlFunction` share one `AppendFunctionCall` helper. Both were measured as duplicated new lines once the file was touched (~5% against the 3% gate). Not done here: an owned entity type mapped to JSON (`OwnsOne(...).ToJson()`), `ExecuteUpdate` of a JSON member (it would need `json_set`), a JSON column on TPT/TPC inheritance, and a JSON path read with a *dynamic* array index (emitted as a `||` concatenation, untested against the engine).


- **EF Core 11: the SQL/JSON rows the engine unblocked — `EF.Functions.JsonPathExists`, `EF.Functions.JsonContains`, JSON path indexes (issue #1078, spec 014).** `EF.Functions.JsonPathExists(json, path)` — EF Core 11.0.1's own relational API, which the SQL Server provider translates to `JSON_PATH_EXISTS` — becomes the engine's ANSI SQL:2023 `JSON_EXISTS(doc, path)` (issue #958): the one spelling every dialect profile answers, with the standard's `FALSE ON ERROR` default, so a malformed document answers 0 where SQL Server raises; the engine's 1/0 is the predicate itself, so the call filters in `WHERE` and reads back as a bool in a projection. `EF.Functions.JsonContains(json, search[, path[, mode]])` — the provider's own counterpart of SQL Server's experimental `EF9106` API (EF Core 11.0.1's relational base has no such method), marked experimental under the provider's `SCDB9106` exactly as `SCDB9105` mirrors `EF9105` — becomes the engine's `JSON_CONTAINS` (issue #1051) **only on a connection whose connection string carries `Dialect=TSql`** (the engine surfaces that spelling under the T-SQL profile only, spec 015 tier 3a); on any other dialect the translation raises a named `NotSupportedException` naming the profile instead of emitting SQL the engine would reject with its generic "WHERE predicate is not supported" text (the dialect is read from the context's options, which is what the provider's service provider is keyed on). `HasJsonIndex(d => d.Doc, "$.Address.City")` declares the engine's JSON path index (issue #957): `EnsureCreated` emits `CREATE JSON INDEX IX_<table>_<column>_<path token> ON table(column) FOR ('$.path')` and the declaration is also a real EF index carrying the path (`SharpCoreDB:JsonIndexPath`), so `SharpCoreDBMigrationsSqlGenerator` emits the same statement for a migration's `CreateIndexOperation` (create and rename) — the shape `HasVectorIndex` uses for vector indexes, with the path in the name so several indexes may sit on one document column. Pinned by `EfCore11CompatibilityTests.JsonPathExists_TranslatesToAnsiJsonExists_AndFiltersTheRows`, `JsonContains_TranslatesToJsonContains_OnTheTsqlProfile`, `JsonContains_IsRefusedByName_OnTheNativeProfile`, `HasJsonIndex_CreatesTheJsonPathIndex_ReportedInInformationSchema` and `MigrationsCreateJsonIndexSql_IsAcceptedByTheEngine`; the matrix rows flip from *blocked* to *free, pinned* / *shipped*. Not in this issue: mapping a complex property to a JSON column with `ToJson()` — it fails while the model is built (the provider's flattened-column naming of issue #945 writes a column name onto a JSON-mapped complex type) and needs a `StructuralJsonTypeMapping` plus a `QuerySqlGenerator.VisitJsonScalar`; that is provider work recorded in the matrix, no longer an engine gap.


- **DiskANN: optional scalar-quantized (sq8) traversal with a full-precision rescore depth, and the on-disk decision recorded (issue #966, spec 016 plan E8, T044/T046).** `DiskAnnConfig.Quantization = none|sq8` and `RescoreDepth`: with `sq8` the graph calibrates the existing `ScalarQuantizer`, keeps one byte per dimension beside the float32 store and traverses the codes (asymmetric), then re-measures its best `rescore_depth` candidates at full precision before the answer is cut to k. Default is `none`, and the manifest carries neither field, so every artifact built before #966 keeps its id; `sq8` writes `quantization = "sq8"` and the depth into the physical plan, so a quantized build is its own artifact. Measured at 2 000 vectors, dims 16, R 32, L_build 64: recall@10 at L_search 64 is 100.0 % with `rescore_depth = 64` (99.5 % with 0) against 100.0 % for the exact traversal; the traversal codes are 4x smaller (32 000 B against 128 000 B) while the float32 store stays resident for the re-score, the prune and the medoid. `docs/Vectors/PERFORMANCE_NOTES.md` section 8 carries the measurement and the T046 decision: the shipped engine stays the in-memory Vamana graph, an SSD-resident (mmap + PQ) engine is not built, and T045's 1M-vector number (memory, build time, qps, encrypted and `NoEncryptMode=true` beside each other) is what reopens it.

- **DiskANN: the engine identity is a pinned contract, and the claims the code does not support are corrected (issue
  #967, spec 016 §3 G9 / §5 US7, epic #968).** `tests/SharpCoreDB.VectorSearch.Tests/DiskAnnContractTests.cs` (14 cases)
  spells the three identity strings out by value — `EngineId = "diskann"`, `EngineRevision = "1.0.0-csharp-vamana"`,
  `FeatureBit = ArtifactFeatures.DiskAnn` (`vector.diskann.v1`) — and checks the manifest that carries them and the
  feature bit its reader requires, because **Munarium.NET** builds an index version's fingerprint as
  `EngineId + "@" + EngineRevision`: a silent revision change here renames somebody else's stored index versions. The
  same class pins the distance sign convention (`1 - cos`, so parallel 0, orthogonal 1, antiparallel 2 — through
  `DistanceMetrics`, through the norm-hoisted traversal form and through what `Search` reports), the effective beam
  `max(k, L_search)`, that a dimension mismatch and a non-finite coordinate are refused **before** the store touches its
  buffer, and that an **empty index is exhausted, not cut** (with a narrow-beam search over 400 vectors as the
  cut-not-exhausted counterpart). **The corrected claims** — documentation that overstated the engine, kept in the
  record because a correction belongs there: `VectorIndexType.DiskAnn`'s XML doc said "on-disk hierarchical graph …
  Combines memory-mapped layers with selective disk reads. Excellent for >10M vectors" and `DiskAnnConfig`'s summary
  claimed "selective disk access" — the engine is a **RAM-resident Vamana graph** with no memory-mapped adjacency and no
  product quantization on the search path; `VectorStorageFormat.IndexTypeSuffix` said the index type is
  "(FLAT or HNSW)"; `docs/Vectors/TECHNICAL_SPEC.md`'s scaling table listed `DiskANN (future Phase 5) … Disk-based`
  above 10M (nothing is measured past 100K); `docs/Vectors/README.md` claimed the graph knobs were only settable from C#
  (the `USING DISKANN ( … )` knob list has existed since #960) and never said the graph is in memory; and
  `docs/Vectors/DISKANN.md`, `docs/Vectors/DISKANN_SQL_DDL.md`, the root `README.md` and
  `docs/promo/linkedin/POST.md`'s "Do not say" list still described #960/#961/#964/#965/#967 as open work. Nothing here
  changes behaviour: it is a test class and a wording pass. The on-disk/quantization decision stays gated on the
  1M-vector measurement in #966.

- **ANSI SQL:2023 SQL/JSON spellings in the `Native` surface (issue #958, tier 3b of the SQL/JSON epic).** The standard
  spellings now answer beside SQLite's `json_*` ones: `JSON_VALUE(doc, path [RETURNING type] [{ERROR|NULL|DEFAULT e} ON
  EMPTY] [{ERROR|NULL|DEFAULT e} ON ERROR])`, `JSON_QUERY(doc, path [RETURNING type] [WITH|WITHOUT [ARRAY] WRAPPER]
  [ON EMPTY] [ON ERROR])`, `JSON_EXISTS(doc, path [{TRUE|FALSE|UNKNOWN|ERROR} ON ERROR])`,
  `JSON_OBJECT([KEY] k VALUE v, … [NULL|ABSENT ON NULL])`, `JSON_ARRAY(v, … [NULL|ABSENT ON NULL])`,
  `JSON_ARRAYAGG(v [ORDER BY …] [NULL|ABSENT ON NULL])`, `JSON_OBJECTAGG([KEY] k VALUE v [ORDER BY …]
  [NULL|ABSENT ON NULL])` and `JSON_TABLE(doc, path COLUMNS ( … ) [EMPTY|ERROR ON ERROR])` with `PATH`,
  `FOR ORDINALITY`, `EXISTS PATH` and one level of `NESTED PATH`. The clauses follow SQL:2023, not SQLite's lax
  behaviour: `NULL ON EMPTY`/`NULL ON ERROR` for the two query functions, `FALSE ON ERROR` for `JSON_EXISTS` and
  `EMPTY ON ERROR` for `JSON_TABLE` (a malformed document is no rows, not SQLite's `malformed JSON` exception); a
  leading `lax`/`strict` path word is accepted and ignored. `JSON_OBJECTAGG` raises on a NULL key and keeps the last
  value of a duplicated key at its first position. The clauses are read by both expression parsers (`RETURNING`,
  `WITH/WITHOUT [ARRAY] WRAPPER`, `ON EMPTY`/`ON ERROR`, `k VALUE v`, `NULL|ABSENT ON NULL`), the aggregates are
  evaluated by the AST executor over a group's rows (a statement calling them takes the AST route, `GROUP BY`
  included), and `JSON_TABLE` rides the table-valued FROM machinery of #956/#1029. The T-SQL profile keeps its own lax
  two-argument `JSON_VALUE`/`JSON_QUERY` (#1029/#955). `CONFORMANCE.md`'s SQL/JSON row moves from `Not supported` to
  `Partial`, pinned by the new `SqlJsonAnsiTests`. Not in this issue: the SQL/JSON path language beyond the engine's
  `$`-paths (filters, lax array unwrapping, strict-mode errors), column-level `ON EMPTY`/`ON ERROR` clauses,
  `NESTED PATH` more than one level deep (refused by name), `FILTER (WHERE …)` on the JSON aggregates and
  `JSON_SERIALIZE`.
- **JSON path indexes and the declared `json` column type (issue #957, SQL/JSON tier 4).**
  `CREATE JSON INDEX [IF NOT EXISTS] name ON table(column) FOR ('$.path')` — the statement SQL Server 2025 adds and
  EF Core 11 emits for `HasIndex("Contact.Address.City")` over a `ToJson()` complex property — declares a new persisted
  index kind (`PersistedIndexDto.JsonKind = "JSON"`, the declared path on the additive `PersistedIndexDto.Path`; no
  persisted-format break). The column must exist and the path must be one the tier-0 path parser reads *and* select at
  most one element; everything else is **refused by name** and registers nothing: `CREATE UNIQUE JSON INDEX`, a second
  path (`one path per index`), a wildcard/count path (`selects more than one element`), a bad path (the tier-0
  `JSON path error` wording is carried) and any trailing clause. The EF spelling — `[IX_…]`/`[Customers]`/`[Contact]`
  and the T-SQL Unicode literal `FOR (N'$.Address.City')` — is accepted. The declaration is catalogued on both storage
  layouts, survives a reopen, is reported by `information_schema.indexes` as `index_type = 'JSON'` with the new
  `index_path` column (`NULL` for every other kind), is dropped by `DROP INDEX`, and `sqlite_master.sql` carries the
  statement's text.
  **Usage:** a single-table SELECT whose WHERE holds `json_extract(doc, '$.p') = c`, `JSON_VALUE(doc, '$.p') = c`,
  `doc -> '$.p' = c` or `doc ->> '$.p' = c` (either operand order; a literal or a bound parameter; as one conjunct of
  an AND) is answered from the declared index when it covers exactly that column and path: the index's value buckets
  give the candidate rows — filed under a numeric-looking text's text *and* numeric key, so the candidate set is a
  superset the WHERE then filters exactly as over a scan — and the lookup moves that index's `seeks` in
  `information_schema.index_usage` / `PRAGMA index_usage`. A predicate on another path, a table without the index, and
  a column that holds a malformed document (which would swallow SQLite's `malformed JSON`) all scan. The buckets are
  derived from the rows and stamped with the table's mutation counters (`_cachedRowCount`/`_updatedRowCount`/
  `_deletedRowCount`), so an INSERT, UPDATE or DELETE rebuilds them on the next lookup: a row whose path value changes
  moves bucket. Single-file tables carry the declaration but scan (they have no index engine).
  **Declared type:** `CREATE TABLE t(doc json)` is a TEXT column (`SqlTypeAffinity` maps `json` → `DataType.String`)
  validated on write with the tier-0 JSON model — malformed input is refused with that message on INSERT and UPDATE,
  on both layouts — reported as `data_type = 'json'` (and `udt_name = 'json'`) by `information_schema.columns`, and
  round-trips its declaration through the stored CREATE TABLE text.
  Pinned by `tests/SharpCoreDB.Tests/Schema/JsonPathIndexTests.cs` (16 cases: the catalogue row and its `index_path` on
  directory and single-file plus a reopen, the EF spelling with `[brackets]` and `N'$.…'`, `DROP INDEX` with the query
  still answering, `IF NOT EXISTS`, the `json_extract` equality moving the index's `seeks` while another path leaves
  them at zero, exactness across INSERT/UPDATE/DELETE, the rebuild on reopen, the declared `json` type's refusals and
  reporting, and every by-name refusal). Suites: `JsonPathIndexTests` **16/16**; the JSON / `information_schema` /
  `TsqlIndexCatalog` / `SchemaCollections` classes **197/197**; the index classes **559/559** (6 pre-existing skips,
  0 failures). Not done here: composite JSON indexes over several paths, range predicates on a path (equality only),
  expression-path indexes (`CREATE INDEX … (json_extract(doc, '$.p'))`), the EF migration operation
  `CreateJsonIndexOperation` (#950), `MvccTable`, and index-usage narrowing for single-file tables. Known gap left in
  tier 0: the `->` / `->>` operators in a WHERE are mis-parsed by `EnhancedSqlParser` (`doc ->> '$.p'` reads as
  `>>` over `doc - …`) and answer no rows through the legacy WHERE evaluator, so the index serves the
  `json_extract` / `JSON_VALUE` spellings only until that parse is fixed.


- **EF Core 11 type and member/method translation parity (issue #948, spec 014 FR-6).** The provider now maps the two
  EF Core 11 types and translates the members and methods the SQLite and SQL Server providers gained, each pinned by a
  `ToQueryString()` assertion and a row-equality test on both database layouts
  (`TypeAndMemberTranslationParityTests`).
  - **`Half` -> `REAL`** (`Storage\HalfTypeMapping.cs`): the value travels as the `double` it equals (a `Half` is
    exactly representable in one), the literal is the invariant real, `Half <-> double` is the mapping's converter, the
    DDL asks for `REAL` in `SharpCoreDBDatabaseCreator.GetColumnType` and `SharpCoreDBMigrationsSqlGenerator`, and both
    `FormatSqlValue` copies write the invariant real — `Half` does not implement `IFormattable`, so the fallback arm
    had written the current culture's `0,5` and split the VALUES tuple. `SharpCoreDBCommand` binds the `double`.
  - **`UInt128` -> 39-digit zero-padded `TEXT`** (`Storage\UInt128TypeMapping.cs`): the column holds the invariant
    digits padded to the width of `UInt128.MaxValue`, so the lexicographic order the engine sorts text with is the
    numeric order (`10 < 42 < 10^20 < 2^128-1` in `ORDER BY` and `>`); both `FormatSqlValue` copies write the quoted
    padded text, `SharpCoreDBCommand` pads a bound parameter, and the DDL asks for `TEXT`.
  - **`TimeOnly.Hour`/`Minute`/`Second`** (`Query\SharpCoreDBMemberTranslator.cs`) translate to
    `CAST(strftime('%H'|'%M'|'%S', t) AS INTEGER)` over the converter's `HH:mm:ss.fffffff` text.
  - **`DateTimeOffset` parts** translate over the engine's `strftime` in the round-trip (`o`) UTC text the columns
    store, so a rendered instant compares as text with a stored column or a bound parameter: `DateTime`/`UtcDateTime`
    -> `strftime('%Y-%m-%dT%H:%M:%f0000Z', x)`, `LocalDateTime` -> the same with the engine's `'localtime'` modifier,
    `Offset` -> the constant `TimeSpan.Zero` (the model converter stores the UTC instant and no offset) and therefore
    `Offset.TotalMinutes` -> `0.0`. `ToOffset(o)` changes only the offset label and answers the column.
  - **`new DateTimeOffset(dateTime[, offset])`**: EF Core 11.0.1 hands no constructor to a provider's
    `IMethodCallTranslator` (a predicate carrying it was refused with "could not be translated"), so
    `SharpCoreDBQueryTranslationPreprocessor` rewrites the 1- and 2-argument constructors into
    `EF.Functions.MakeDateTimeOffset(...)`, which `SharpCoreDBDateTimeMethodCallTranslator` translates to `strftime`
    with a `±N minutes` modifier for a constant offset.
  - **The `Parse` family** (`Query\SharpCoreDBParseMethodCallTranslator.cs`): `int.Parse(e.Code) > 5` becomes
    `CAST(e.Code AS INTEGER) > 5` for `sbyte`/`byte`/`short`/`ushort`/`int`/`uint`/`long`/`ulong` (all `INTEGER`),
    `decimal` (`DECIMAL`) and `double`/`float` (`REAL`). The engine's `CAST` follows SQLite: text that is not a number
    converts to `0` instead of raising, which the matrix row records as the divergence from SQL Server (SQLite's own
    provider does the same); the styles/culture overloads stay untranslated.
  - **`EF.Functions.DateTrunc(part, value)`**: EF Core 11.0.1 ships no such method, so the provider's own
    `SharpCoreDBDbFunctionsExtensions.DateTrunc` is translated by `SharpCoreDBDateTruncTranslator` to `strftime`
    (`year`/`month`/`day`/`hour`/`minute`/`second`, e.g. `'%Y-%m-01T00:00:00.0000000Z'` for `month`); `week`,
    `quarter` and sub-second parts raise a named `NotSupportedException` ("not supported by SharpCoreDB") rather than
    emitting SQL the engine would answer with NULL.
  - **`byte[].Any()`** (`Query\SharpCoreDBByteArrayMethodCallTranslator.cs`): EF Core 11.0.1's relational translator
    does not map it, so it is `LENGTH(x) > 0` — empty and NULL blobs are not non-empty. The pin
    `EfCore11CompatibilityTests.ByteArrays_RoundTrip_AndByteArrayAnyIsStillNotTranslated` becomes
    `ByteArrays_RoundTrip_AndByteArrayAnyTranslatesToLengthGreaterThanZero`.
  - **`SharpCoreDBDataReader.GetFieldValue<T>`** converts the engine's value to the type EF's mapping asks for instead
    of throwing `InvalidCastException`: a computed integer (`CAST`, arithmetic, `LENGTH`) arrives as `long` and is
    narrowed, a date/time expression arrives as text and is parsed (UTC, as a `DATETIME` column stores), a `REAL` is
    narrowed to `Half`, and the padded digits to `UInt128`. A value already of the asked type is untouched.
  - The four new method translators are registered in `SharpCoreDBMethodCallTranslatorPlugin`; the matrix rows for
    these items are annotated with the pinned tests (`specs/014-efcore-11-features/contracts/efcore-11-matrix.md`).

- **T-SQL profile: `JSON_CONTAINS` (issue #1051, spec 015 FR-5) — SQL Server 2025's search predicate, with the
  semantics taken from the docs and from a live SQL Server 2025 (RTM-CU3, `17.0.4025.3`).** `JSON_CONTAINS(target,
  search [, path] [, mode])` (`Services/TsqlJsonFunctions.cs`, registered in `TsqlSqlFunctions.IsTsqlFunction` /
  `Evaluate` beside `ISJSON`/`JSON_VALUE`/`JSON_QUERY`/`JSON_PATH_EXISTS`/`JSON_MODIFY`) answers **1** when the search
  value is one of the nodes the path selects, **0** when it is not, and **NULL** when the target is NULL, when no path
  is given (the two-argument form answers NULL on SQL Server 2025 — the path is still required) or when the path
  selects nothing. The **search value's SQL type decides the match**: a character value matches JSON strings only
  (equality, or SQL Server's LIKE — `%`, `_`, `[a-z]`, `[^a-z]`, anchored, no default escape — with `mode` 1, where
  every other mode is equality); a numeric value matches JSON numbers by value (`1` equals `1.0`, `1.5` equals
  `DECIMAL 1.5`); a bit matches `true`/`false`; so a string never matches a number and a number never matches `true`
  (both 0 live). A **selected array or object is not searched** — SQL Server 2025 does not unwrap a selected array, so
  a wildcard has to name the elements (`$.arr[*]`, `$[*].a`) and `$` on a root array answers 0 — and a JSON `null`
  matches nothing. A malformed document answers SQL Server's `JSON text is not properly formatted.` and a malformed
  path its `JSON path is not properly formatted.` (`SelectLaxAll` shares the path wording with the rest of the
  profile).
  - **`CAST(x AS json)`** (`SqlScalarExpression.CastToDeclaredType`): the engine has no `json` data type, so the cast
    checks that the text is well-formed and passes it through — `JSON_CONTAINS(CAST('{"a":1}' AS json), 1, '$.a')`,
    the only form SQL Server 2025 accepts (a varchar argument is Msg 8116 there), works, and so does the plain text
    document.
  - **Documented differences from SQL Server 2025**: the document may be given as text (SQL Server 2025 rejects
    varchar/nvarchar for argument 1 with `Argument data type varchar is invalid for argument 1 of json_contains
    function.`); strings are compared ordinally, the engine's collation, instead of SQL Server's default
    case-insensitive collation; and this engine's `CAST(x AS BIT)` is still a number, so a `bit` search value is
    written as a boolean (`CAST(x AS BOOLEAN)`) — SQL Server's `CAST(0 AS BIT)` matching JSON `false` is not
    reproduced.
  - **Corpus**: `tests/Probes/Tsql/07-json.json` gains 27 `json-contains-*` cases and
    `05-errors-and-refusals.json` three (Msg 13609 malformed document, Msg 13607 malformed path, Msg 189 argument
    count); every `expected` row and every `error` substring comes from a live
    `sqlcmd -S '(localdb)\MSSQLLocalDB'` run on SQL Server 2025. `TsqlJsonProfileScopeTests` pins that
    `JSON_CONTAINS` stays `no such function` under `Native` and `Postgres`.
  - **The Docker oracle needs SQL Server 2025**: `scripts/run-tsql-probe.ps1` now defaults to
    `mcr.microsoft.com/mssql/server:2025-latest`, because the 2022 image does not have `JSON_CONTAINS`; the local
    oracle is the 2025 LocalDB (`(localdb)\MSSQLLocalDB`, 17.0.4025.3). `tests/Probes/Tsql/README.md` records the new
    case counts (172) and the 2025 requirement.
- **GraphRAG and the hybrid optimizer use the vector index the table declares, instead of a full cosine scan (issue
  #964, spec 016 G8/US6, epic DiskANN E6).** GraphRAG's semantic leg was an O(N) `CosineDistance` loop over a
  process-wide `EmbeddingCache` or over every row of the embedding table; the table it created declared a plain
  `CREATE INDEX … ON t(embedding)` on the `VECTOR` column — an index that cannot answer a similarity query at all; and
  `HybridGraphVectorOptimizer.EstimateVectorSearchCost` took `TableStatistics.HasVectorIndex` and ignored it (its own
  comment: "All rows must be scanned"), so graph-then-vector vs vector-then-graph was decided for a scan an index would
  have answered in log time.
  - **T035** — `GraphRagSqlOptions.UseVectorIndex`, an opt-in that defaults to **false**: no existing answer moves.
  - **T036** — `CreateEmbeddingTableAsync` takes the index kind
    (`CreateEmbeddingTableAsync(db, table, dims, VectorIndexType.DiskAnn)`) and declares
    `CREATE VECTOR INDEX … USING HNSW|DISKANN|FLAT` (the HNSW spelling is what #984 restored; the kind is new).
    `SemanticSimilaritySearchAsync(db, table, query, GraphRagSqlOptions, topK)` answers from the declared index when
    the opt-in is set: the declaration is read from `information_schema.indexes` (`index_type` HNSW / DISKANN / FLAT on
    the `embedding` column — a plain index there does not count) and the top-k comes from
    `ORDER BY vec_distance_cosine(embedding, @q) LIMIT k`, the statement the planner resolves against the live
    `IVectorIndex` and whose hits it turns into rows through the id → row-key map (#962). It is a statement and not a
    handle because the live graph belongs to the database's own scoped `VectorIndexManager` and that map is internal to
    `SharpCoreDB.VectorSearch`; when the engine declines the index (a graph that saw none of the rows, #1056 finding 2;
    a hit that no longer resolves, #962; a host that never registered `AddVectorSupport`) the same statement scans and
    the answer stays correct. Everything else is today's path, unchanged — the process cache when it holds the table,
    the column scan otherwise, the same `(nodeId, similarityScore)` shape and the same `1 - distance` clamp to [0, 1].
    `GraphRagEngine` accepts the options as an optional fifth constructor parameter, and `AddSharpCoreDBGraphRagSql`
    hands the options it registered to it, so the switch reaches `GRAPH_RAG` queries too.
  - **T037** — `HybridGraphVectorOptimizer.EstimateVectorSearchCost` reads `HasVectorIndex`: with an index the vector
    leg costs `log2(rows) × L_search` distance computations (`L_search` 50) plus one keyed row fetch per hit; without
    one it stays `rows × 0.01 ms`, byte for byte. With an index the recommended order is decided by the two estimates
    (graph-then-vector pays a per-row distance computation for every row the traversal kept, vector-then-graph pays one
    graph lookup per hit); without one the selectivity comparison is the rule it always was.
  - **T038** — `tests/SharpCoreDB.Graph.Advanced.Tests/GraphRagVectorIndexTests.cs` (8 cases: `UseVectorIndex` defaults
    to false, a DiskANN table declares `USING DISKANN`, the semantic leg answers the node the process cache cannot see,
    the opt-in keeps today's answer when no index is declared and when the switch is off, the index leg matches the
    exact top-k on a small corpus, a 120-vector DISKANN corpus holds the 0.9 recall gate, and `GraphRagEngine` carrying
    the options ranks that same index-only node out of `SearchAsync`) plus four cases in
    `tests/SharpCoreDB.Tests/Graph/HybridGraphVectorOptimizerTests.cs` (scan-shaped cost without an index, log-shaped
    with one, the order flipping to vector-first on the same statistics, and the selectivity rule kept without an
    index).
  - **T039** — `docs/Vectors/GRAPHRAG_WITH_DISKANN_EXAMPLE.md` rewritten to the API that exists: it showed
    `db.AddVectorSupport(…)`, `db.GetVectorIndex(…)`, `index.Manifest`, `GraphRagProjection`,
    `PerformGraphRagSearchAsync` and a `result.Manifest`, none of which exist.
  Totals: `GraphRagVectorIndexTests` 8/8, `GraphRag*` (vector-index + hybrid + GraphRag classes) 25/25, the whole
  `SharpCoreDB.Graph.Advanced.Tests` suite **77/77**, `HybridGraphVectorOptimizerTests` 12/12,
  `HybridGraphVectorOptimizerTests` + `VectorSearchIntegrationTests` 13/13, and `SharpCoreDB.VectorSearch.Tests`
  (`SqlVectorQueryTests` + `VectorQueryOptimizerTests` + `VectorQueryRowFetchTests` + `VectorIndexManagerTests`)
  **53/53**; all builds 0 errors. Not done here: the index leg reaches the graph through the planner rather than
  through an `IVectorIndex` handle (no public handle on a database's scoped manager exists); the fusion leg
  (`HybridSemanticSimilaritySearchAsync`) stays a scan — only `SemanticSimilaritySearchAsync` honours the opt-in; the
  index still does not see rows inserted after `CREATE VECTOR INDEX`, so a caller that wants the index must rebuild it
  after ingesting (that is the engine's #1056 finding 2 fallback, not a GraphRAG choice); and the index reports a hit's
  distance as a `float`, so the index leg agrees with the cache leg to ~1e-7, not byte for byte.

- **Writes keep the live vector index in step — or drop it (issue #963, spec 016 G5/US4, epic #968).** An `INSERT`,
  `UPDATE` or `DELETE` of an embedding never told the index anything: `index.Add` was called from one place in
  production (the bulk build), `SharpCoreDB` held no reference to `IVectorIndex` at all, and a row inserted after
  `CREATE VECTOR INDEX` could not be returned by `ORDER BY vec_distance_* LIMIT k` until the database was reopened.
  `IVectorQueryOptimizer` gains two **default interface members**, `OnRowChanged(table, tableName, rowKey, vectorOrNull)`
  and `OnRowRemoved(table, tableName, rowKey)`, plus `IsIndexInStep(table, tableName, columnName)` for the persistence
  rule — the core assembly still names no `SharpCoreDB.VectorSearch` type, and a custom optimizer keeps compiling.
  Every write path reports the row it just made durable (after the commit / flush, best-effort by design: a failure
  never fails the write): `Table.Insert` / `InsertBatch` (both the dictionary and the SQL array shape) /
  `UpdateAffectedCount` / `UpdateByPrimaryKey` / `UpdateMultiple` / `UpdateBatch*` / `Delete*` /
  `DeleteByPrimaryKey` / `DeleteMultiple*`, the `SingleFileTable` counterparts, and `MvccTable` for the multi-writer
  store. Only a table that declares a vector index pays anything: the indexed columns come from the table's own
  definitions (cached), and an UPDATE that leaves every indexed vector alone notifies nobody. `ITable.VectorQueryOptimizer`
  (default member, `null` when nobody drives the table) is what carries the optimizer to the table, attached by the SQL
  parser to every table it creates or adopts — so SQL writes reach the index, while a raw `ITable.Insert` on a handle
  that never ran SQL notifies nobody and its artifact is still discarded on close. `VectorIndexManager` translates the row
  key to the index id through the E3 id → row-key map (compared as canonical text, because a key read back from storage
  is a `long` while the same key on an inserted row is an `int`), appends the next id for a row the map never saw, reuses
  an id for a key that is deleted and inserted again, and marks a removed slot instead of shifting the ids after it; an
  HNSW index is given `Remove` + `Add` (it refuses a second `Add` under one id) while the exact scan and the Vamana graph
  overwrite in place. On **anything it cannot apply** — a row with no key, an index with no row-key map (a keyless table),
  an id outside the map, an engine that refuses the vector (a non-finite value), a table with two vector indexes where the
  one vector could belong to either — it **drops the live index** and the next query scans: a graph that has fallen
  behind answers a question nobody asked, which is worse than the scan it replaces. The DiskANN incremental path the fix
  leans on (a new node linked into the built graph, a delete tombstoned and compacted past a threshold) needed no change —
  `GraphBuildCount` stays put over 50 inserts and 40 deletes, recall stays above the gate. **Persistence (T027):** a
  close after incremental writes serialises the *current* graph — the payload carries the id → row-key map once a write
  has moved the id space (the sealed graph payload of #961 is unchanged while the ids are still the build order), and
  `PersistVectorArtifacts` accepts the graph when `IsIndexInStep` says the index holds exactly the table's keys; a write
  the index never heard about changes that key set and the artifact is discarded exactly as before, so the stale-vector
  discard rule of #961 keeps guarding the other side. Pinned by
  `tests/SharpCoreDB.VectorSearch.Tests/VectorIndexConsistencyTests.cs` (insert / update / delete / delete-then-insert of
  an embedding × FLAT / HNSW / DISKANN × directory / single-file, each compared with the scan of the same statement and
  counted by a recording optimizer so the *index* is what answered),
  `VectorIndexManagerWriteTests.cs` (the id translation, the drop on no map / a refused vector / two indexes, the
  dimension-mismatch skip, `IsIndexInStep`) and `VectorIndexWritePersistenceTests.cs` (a close after incremental writes
  restores the current graph on both layouts); `DiskAnnIncrementalTests` gains the recall gate after a delete storm.
  Suites: `SharpCoreDB.VectorSearch.Tests` **487/487** (450 before); `SharpCoreDB.Tests` canaries + write-path classes
  (`ReopenRoundTripMatrixTests`, `SingleFileDirectoryParityTests`, `FixedWidthBulkUpdateTests`,
  `FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`, `DiskAnnIndexPersistenceTests` with its stale-vector discard case,
  `VectorIndexPersistenceTests`, `VectorArtifactPersistenceTests`, `DeleteInsertSameKeyTests`, `PrimaryKeyUpdateTests`,
  `InPlaceUpdateTests`, `BatchUpdateRelocationTests`, `DeleteIndexCleanupTests`, `InsertRowIdAndDefaultsTests`,
  `DeleteWithoutWhereTests`, `MultiRowInsertBatchingTests`) **133/133**.
  Not done here: a rolled-back storage transaction after a notification can leave the index ahead of the table until a
  reopen, an `UPDATE` that moves the primary key degrades that index to the scan (`IsIndexInStep` reports false and the
  artifact is dropped), and the incremental vector path is not wired into `Database.Commit`/`Rollback`.
- **A filtered vector query uses the graph when its predicate is a key set (issue #965, spec 016 E5, epic #968).**
  `WHERE collection_id = ? ORDER BY vec_distance_*(embedding, …) LIMIT 10` — the per-collection / per-version /
  per-tenant shape Munarium.NET's retrieval asks for — used to scan, because `TryExecuteVectorOptimized` refused *any*
  `WHERE` and `IVectorIndex` had no way to express a predicate. `IVectorIndex` gains `IVectorCandidateFilter`
  (`bool Accept(long id)`, optional `int? MaxCandidates`) and a filtered `Search(query, k, filter)` as a **default
  interface member** that throws `NotSupportedException` (a pre-#965 index keeps compiling and the caller scans).
  `DiskAnnIndex` runs a **predicated beam**: the traversal is the unfiltered one — the frontier still expands through
  the rejected nodes — and only the emission is filtered; the beam starts at `max(k, L_search)`, doubles per refill up
  to `min(liveCount, 64 * k)` (`FilteredBeamCeilingFactor`), and stops at `k` accepted, a drained frontier or a spent
  `MaxCandidates` budget, with `SearchDiagnosed(query, k, filter)` reporting `Rejected`, `RejectionReason = "filter"`,
  `SearchList`, `RefillCount`, `WorkLimit` and `Exhausted` (a shorter answer is explained, never silent). `FlatIndex`
  filters during its exact scan (it reads every row anyway — and the filter is asked before the distance is computed);
  `HnswIndex` **refuses** a filter explicitly (its layered descent has no refill loop that could widen, so post-filtering
  would return fewer than k without saying so) — decided in the issue and recorded in the spec's edge cases. The SQL
  admission is narrow: `col = literal` or `col IN (literal, …)` over a hash-indexed column of a keyed table becomes a
  `VectorKeySetFilter` — the row keys `ITable.FindByIndex` returns, resolved to index ids through the E3 id → row-key
  map (`VectorIndexManager.TryMapRowKeysToIds`) — and everything else (a range, `AND`/`OR`, `NOT`, a NULL in the list,
  a locale-collated column, `ORDER BY … DESC`, an index that refuses the filter) still scans exactly as before.
  `IVectorQueryOptimizer.ExecuteOptimized(…, VectorKeySetFilter)` is an additive default member returning `null`
  ("scan"), and `GetExplainPlan(table, column, filter)` names the filter and the beam.
  Pinned by `tests/SharpCoreDB.VectorSearch.Tests/DiskAnnFilteredSearchTests.cs` (11 cases: a 10% predicate returns
  only matching ids, filtered recall@10 holds the gate the unfiltered graph meets on the same 30 queries, a predicate
  matching fewer than k returns exactly those with `RejectionReason = "filter"` + drained frontier, zero matches → 0
  rows, an unfiltered search is identical through `null` / an accept-all filter / the plain overload, the widening is
  reported (`RefillCount`, `SearchList`), `MaxCandidates` is a real bound, `FlatIndex` matches the exact filtered
  ranking, `HnswIndex` throws) and `VectorOptimizerFilterTests.cs` (12: equality and `IN` reach the filtered overload
  and return only matching rows, the answer equals the scan's, zero matches → 0 rows, a range / `AND` / `DESC` / a
  REAL literal on an INTEGER column never call the optimizer, an HNSW index falls back to the scan, an unfiltered
  query is unchanged, and the explain plan names filter + beam). Suites: `SharpCoreDB.VectorSearch.Tests`
  **450/450**; `SqlVectorQueryTests` + `VectorQueryOptimizerTests` + `VectorQueryRowFetchTests` 33/33.
  **Red proof** was not taken before the code (the
  tests were written after it in this change); the two behaviours they pin — the `WHERE` refusal at
  `SqlParser.DML.cs` and `IVectorIndex` having no predicate — are both gone in `git diff`. Not done here: a
  `BETWEEN` predicate (not an id set without enumerating a range) and a predicated HNSW beam.
- **EF Core provider: the EF Core 11 temporal shape maps the period columns to regular CLR properties, and
  `TemporalPeriodPropertyBuilder.IsHidden(false)` makes the period columns visible (issue #947, spec 014 FR-4).**
  `ToTable("Employees", b => b.IsTemporal(t => { t.HasPeriodStart(e => e.PeriodStart); t.HasPeriodEnd(e => e.PeriodEnd); }))`
  — `SharpCoreDBTemporalTableBuilderExtensions.IsTemporal` on the relational `TableBuilder`/`TableBuilder<TEntity>`, with
  `TemporalTableBuilder`/`TemporalTableBuilder<TEntity>` and `TemporalPeriodPropertyBuilder` beside EF's own builder
  types — writes the same `SharpCoreDB:TemporalPeriod` annotations the `PropertyBuilder.HasPeriodStart()`/`HasPeriodEnd()`
  chain of #802 writes, so the model customizer makes the period property `ValueGenerated.OnAddOrUpdate` and read-only
  (kept out of INSERT/UPDATE), the DDL creates `<table>_History` and `TemporalAll()`/`TemporalAsOf(…)` read it. The period
  property is a real CLR property: `Where(e => e.PeriodStart > …)` and `OrderBy(e => e.PeriodStart)` translate to SQL and
  a projection reads it. The EF Core 11 shape hides the period columns by default — a hidden period column still filters
  and orders in SQL but does not join the entity `SELECT` (`SharpCoreDBQuerySqlGenerator` projects the column's default
  literal under the same alias, so the shaper's ordinals stay intact and the CLR property keeps its default) — and
  `IsHidden(false)` puts the column back into the entity `SELECT`. The chained #802 form keeps its annotations **and** its
  visible period columns, so no existing model changes behaviour. `TemporalPeriodClrPropertyTests`: Total 8, Failed 0;
  `TemporalPeriodMappingTests`: Total 6, Failed 0; the EF Core provider suite: Total 250, Failed 0. Not yet:
  `UseHistoryTable(name)` (the history table name keeps the fixed `_History` suffix), the `IsTemporal(bool)` switch, and
  the SQL Server `HIDDEN` DDL keyword (the engine's `CREATE TABLE` has no such flag, so `IsHidden` is a query-level
  flag).
- **Ordered string aggregation: an `ORDER BY` inside an aggregate's parentheses in the engine, and `string.Join` /
  `string.Concat` over a grouping in the EF Core provider (issue #949, spec 014 FR-5).** The parser reads SQLite
  3.44's `group_concat(expr, sep ORDER BY key [DESC], …)` in both select-item paths — a bare aggregate
  (`ColumnNode.AggregateOrderBy`, beside `WITHIN GROUP (ORDER BY …)`) and an aggregate inside an expression
  (`FunctionCallNode.OrderBy`) — and the evaluator sorts the group's rows (or the window frame's, for
  `… OVER (…)`) by those keys before the aggregate reads them, over one or several keys, columns or expressions,
  ASC/DESC and NULLS FIRST/LAST, with `FILTER (WHERE …)` and `DISTINCT`; NULLs are skipped as `group_concat` skips
  them today. A statement that calls a string aggregate anywhere (EF Core 11's
  `COALESCE(group_concat(…), '')`) now goes to the AST path instead of the legacy aggregate path, which reads five
  aggregate names and refused the item. The provider's `SharpCoreDBStringAggregateMethodCallTranslator` (registered by
  `SharpCoreDBAggregateMethodCallTranslatorPlugin`) translates `string.Join(sep, g.OrderByDescending(x => x.Id)
  .Select(x => x.Title))` to `COALESCE(group_concat(COALESCE("p"."Title", ''), ', ' ORDER BY "p"."Id" DESC), '')` —
  the shape EF Core 11's SQLite provider emits, the values coalesced because `string.Join` joins a NULL as the empty
  string — through the new `SharpCoreDBAggregateFunctionExpression`, rendered by `SharpCoreDBQuerySqlGenerator` and
  visited by `SharpCoreDBSqlNullabilityProcessor` (registered by `SharpCoreDBParameterBasedSqlProcessorFactory`);
  the unordered form emits a plain `group_concat(value, separator)`, `string.Concat` the empty separator, a
  `.Where(…)` inside the aggregate a `CASE WHEN`, and a `DISTINCT` grouping `group_concat(DISTINCT value, separator)`
  (which this engine answers where SQLite refuses the shape and EF falls back to APPLY). 9 new live-SQLite oracle
  cases in `tests/Probes/Sqlite/06-more-modern.json` (ordered ASC/DESC, two keys, an expression key, NULLs skipped,
  no separator, `STRING_AGG` with `FILTER`, inside `COALESCE` and a concatenation);
  `SqliteSyntaxOracleTests` Total 5, Failed 0 (both storage layouts and the ADO.NET provider).
  `OrderedStringAggregationTests` (8 tests, directory and single-file): Total 16, Failed 0; the EF Core suite
  stays green (Total 258, Failed 0) and the engine's aggregate/window subsets (`GroupConcatTests`, `AnsiPhase3*`,
  `AggregateQueryTests`, `AggregateWithoutFromTests`, `WindowFunctionTests`, `CorrelatedDerivedSourceTests`,
  `JoinAggregateTests`, `SelectStatementCoverageTests`, 373 tests) too. Not done: `string.Join`
  over a *collection navigation* in a top-level projection (`b.Posts.Select(…)`) — EF Core 11 itself only translates
  the grouping shape, and the collection-navigation form stays on client evaluation.
- **`OPENJSON(expr[, path]) [WITH (col type [ '$.path' ] [ AS JSON ], …)]` as a row-producing FROM source under the
  T-SQL profile (issue #1029, spec 015 FR-5).** It rides on the table-valued FROM machinery of #956
  (`FromNode.JsonTableFunction`/`JsonTableArguments`, `EnhancedSqlParser.TryParseJsonTableFunction`, the executor's
  per-row source resolution) with three additions: `FromNode.OpenJsonColumns` carries the declared columns,
  `Services/TsqlOpenJson.cs` answers the rows and the type conversions, and `TsqlTableHints` leaves the `WITH ( … )`
  of an `OPENJSON` call alone (it declares columns, not table hints — the hint stripper used to refuse `id` as an
  unknown hint). The default schema answers SQL Server's `key`, `value`, `type` columns (type 0 null, 1 string,
  2 number, 3 boolean, 4 array, 5 object; numbers keep their lexemes, `NULL` for a JSON null, the fragment as written
  for an array or an object); `WITH` projects typed columns (`int`/`bigint`/`bit`/`float`/`decimal(p, s)`/
  `nvarchar(n)`/`nvarchar(max)`/`datetime2`/`uniqueidentifier`, with SQL Server's truncation to n and its decimal
  scale), each read through its path — the column name when the clause gives none — in lax mode, and `AS JSON`
  answers an array or an object as its JSON text (NULL for a scalar). The second argument is the path
  (`OPENJSON(doc, '$.items')`); a path that selects nothing yields no rows, a NULL document yields no rows, and
  malformed input raises SQL Server's `JSON text is not properly formatted.` Only the T-SQL profile routes the
  spelling: under `Native` and `Postgres` it stays `no such function: OPENJSON`.
  `tests/Probes/Tsql/07-json.json` adds 18 oracle cases and `05-errors-and-refusals.json` two malformed-JSON cases,
  every `expected` row from a live SQL Server 2025 LocalDB run: `TsqlDifferentialProbeTests` Total 1, Failed 0
  (before the implementation: every new case failed — `Invalid object name 'OPENJSON'.` and, for the `WITH` cases,
  `Table hint 'id' is not supported under the T-SQL profile`).
- **SQLite's table-valued JSON functions `json_each(doc[, path])` and `json_tree(doc[, path])` as FROM sources
  (issue #956, spec 015 FR-4).** They are real FROM sources of the AST executor rather than a text rewrite
  (`FromNode.JsonTableFunction` / `JsonTableArguments`, parsed by `EnhancedSqlParser.TryParseJsonTableFunction`), so
  the argument is an expression — a literal, a parameter or a column of another source — evaluated for each row of the
  sources to its left, and the statement takes the AST path (joins, GROUP BY, ORDER BY, LIMIT, CTEs, views, set
  operations, `INSERT ... SELECT` and the correlated `EXISTS (SELECT 1 FROM json_each(t.tags) WHERE value = 'x')` form
  included). `Services/JsonTableFunctions.cs` answers the eight columns — `key`, `value`, `type`, `atom`, `id`,
  `parent`, `fullkey`, `path` — with SQLite's exact semantics: `id`/`parent` are byte offsets of nodes in SQLite's
  JSONB layout (which the class rebuilds: a number's payload is its lexeme, a string's its source bytes, a container's
  the sum of its children, with SQLite's header sizes), `json_tree` emits the root row and descends depth first while
  `json_each` walks the top level, array keys are integers and labels text, containers answer JSON text in `value` and
  NULL in `atom`, and `fullkey`/`path` are `$`-paths with SQLite's quoting and escaping rules. A NULL document or a
  path that selects nothing yields no rows, malformed input raises SQLite's `malformed JSON` and a path the functions
  refuse its `bad JSON path: '<path>'`; the paths and the document model are reused from `JsonSqlFunctions`.
  `tests/Probes/Sqlite/09-json.json` adds 27 oracle cases (scalar/array/object documents, nested `json_tree` depth,
  the two-argument form, correlated joins over a column, `WHERE value = ...`, GROUP BY, LEFT JOIN, a derived table,
  `EXISTS`, labels needing quotes, escapes, a non-ASCII label, NULL documents and both errors, each on directory and
  single-file): `SqliteSyntaxOracleTests` Total 5, Failed 0.
- **T-SQL JSON: `FOR JSON PATH` / `FOR JSON AUTO` is refused by name, and the T-SQL JSON spellings stay invalid
  outside the T-SQL profile (issue #1029, the part of #955 that needs no table-valued FROM source).**
  `Services/ForJsonClause` refuses a `FOR JSON` clause on both statement sinks (`SqlParser.ExecuteInternal` and
  `SqlParser.ExecuteQueryInternal`) by name, naming the clause as written and the active profile: under the T-SQL
  profile `FOR JSON PATH is not supported under the T-SQL profile yet: …` (the clause used to reach the parser and
  answer parse noise), and under `Native`/`Postgres` `FOR JSON PATH is a T-SQL spelling and is not supported by this
  engine: …` — the SELECT path used to read the unknown trailing clause as nothing and answer the plain rows, which
  made it impossible to see that the clause was dropped. The scan is quote-aware, so a literal or a
  quoted/bracketed name that spells the phrase is data. The six T-SQL JSON function names (`ISJSON`, `JSON_VALUE`,
  `JSON_QUERY`, `JSON_PATH_EXISTS`, `JSON_MODIFY`, `OPENJSON`) stay unrouted outside the T-SQL profile, where they
  answer `no such function: …` — pinned by `TsqlJsonProfileScopeTests` (24 tests, both storage layouts). `OPENJSON`
  itself still waits for #956's table-valued FROM machinery and `JSON_CONTAINS` for a SQL Server 2025 oracle.
- **EF Core provider: the vector remainder of #946 — not loaded by default, a named experimental diagnostic, the
  migrations path and the matrix rows (issue #1035, spec 014 FR-3).** EF Core 11.0.1 already carries the facet
  (`IMutableProperty.IsAutoLoaded`), so the provider sets it to `false` for every `float[]`/`VECTOR` property
  (`SharpCoreDBModelCustomizer.ApplyVectorAutoLoad`; a consumer's own `IsAutoLoaded = true` wins because the facet's
  configuration source is checked first) and EF's own query pipeline leaves the column out of the default entity
  `SELECT` while `Select(d => new { d.Id, d.Embedding })` loads it and `WHERE`/`ORDER BY` still reference it —
  `ToQueryString()` pinned for both shapes. The vector API (`HasVectorIndex`, `EF.Functions.VectorDistance`,
  `VectorSearch(...).WithApproximate()`, `FloatArrayVectorTypeMapping`) carries
  `[Experimental("SCDB9105")]`, the provider's counterpart of EF Core 11's `EF9105` SQL Server vector id: a named
  warning with a named opt-in (`#pragma warning disable SCDB9105` / `NoWarn`), the id published as
  `SharpCoreDBDiagnostics.ExperimentalVectorApi`. `HasVectorIndex` is now also a real EF index annotated with the
  algorithm, so the migrations model differ emits a `CreateIndexOperation` for it and
  `SharpCoreDBMigrationsSqlGenerator` writes the same `CREATE VECTOR INDEX … USING <algorithm>` statement
  `EnsureCreated` emits (the algorithm is read from the operation or the target model's index — EF's relational model
  carries no `IIndex` annotation — and a multi-column operation is refused by name); a renamed vector index is
  recreated as a vector index too, and the generated statement is executed against the engine and reported in
  `information_schema.indexes`. `contracts/efcore-11-matrix.md`: the vector rows now read shipped (#946/#1034/#1035)
  and hybrid search is recorded as **blocked** — the engine has no full-text SQL (`IIndexKey.FullText` and nothing
  else). `VectorProviderTests` Total 14, Failed 0; `ComplexTypeTests` Total 5, Failed 0;
  `SharpCoreDBMigrationsSqlGeneratorTests` Total 25, Failed 0.
- **EF Core provider: `float[]` maps to the engine's `VECTOR` column and `HasVectorIndex(p => p.Embedding, "HNSW")`
  creates the HNSW index (issue #946, spec 014 FR-3, part 1).** `FloatArrayVectorTypeMapping` maps the CLR vector to
  `VECTOR` with the engine's bracketed literal (`[0.5, 0.25]`), both `FormatSqlValue` paths write it and
  `SharpCoreDBDatabaseCreator.GetColumnType` asks for `VECTOR`; values round-trip as `float[]` on both layouts.
  `HasVectorIndex` records `property|algorithm` in the `SharpCoreDB:VectorIndex` annotation and `EnsureCreated`
  emits `CREATE VECTOR INDEX IX_<table>_<column> ON <table>(<column>) USING <algorithm>` (FLAT, HNSW, DISKANN; an
  unknown algorithm is refused by name), reported by `information_schema.indexes` as `index_type` HNSW.
  `VectorProviderTests`: Total 5, Failed 0. Not yet: `EF.Functions.VectorDistance`, `VectorSearch(...).WithApproximate()`,
  the vector column omitted from the default SELECT, the hybrid-search matrix row.
- **EF Core provider: the migrations SQL generator covers the EF Core 11 operation set (issue #950, spec 014 FR-7).**
  `SharpCoreDBMigrationsSqlGenerator` now also translates `AddPrimaryKey`/`DropPrimaryKey`,
  `AddForeignKey`/`DropForeignKey`, `AddUniqueConstraint`/`DropUniqueConstraint`, `RenameColumn`,
  `RenameIndex` (drop + recreate from the target model), `EnsureSchema` (a comment, no `CREATE SCHEMA`),
  `UpdateData` (one `UPDATE` per key row, `IS NULL` for a null key part) and `SqlOperation` (passed through), and
  `CreateTable` emits the `CONSTRAINT … UNIQUE (…)` and `CONSTRAINT … FOREIGN KEY (…) REFERENCES … [ON DELETE/UPDATE …]`
  clauses the engine's `TableKeyAlterations` reads (referential actions limited to the four the engine parses —
  `SET DEFAULT` is not written). Anything not overridden still goes through EF's base generator.
  19 new tests in `SharpCoreDBMigrationsSqlGeneratorTests` (one per operation, a FK migration sequence, and the
  `ExcludeForeignKeyFromMigrations()` / `IsConstrained(false)` relationship cases asserting the FK is absent from the
  generated DDL while the index stays): Total 21, Failed 0.
- **SQL/JSON tier 1b: the JSON aggregates `json_group_array(x)` and `json_group_object(name, value)`, and the
  `IS [NOT] JSON [VALUE|SCALAR|ARRAY|OBJECT] [WITH|WITHOUT UNIQUE KEYS]` predicate (issue #954, spec 015 FR-3).**
  The aggregates follow SQLite: a NULL row is JSON `null` inside the array (`json_group_object` skips a NULL name and
  emits a NULL value as `null`), an empty group is `[]` / `{}`, and a `json(...)` / `json_object(...)` argument keeps
  its JSON wrapper so `json_group_array(json(x))` emits the wrapped value verbatim instead of quoting it.
  `json_group_object` is the engine's first two-column aggregate: the SELECT-list parser reads the second reference
  (with its table alias) into `ColumnNode.AggregateSecondColumn`, and both the column and the expression/HAVING paths
  evaluate the pair per row. `IS [NOT] JSON` is never unknown — NULL and the empty string are not JSON — and
  `WITH UNIQUE KEYS` walks every level for a repeated name; it parses in the AST expression parser and in the scalar
  expression parser (`AnsiExpressionCompatTests`, both storages). New oracle corpus
  `tests/Probes/Sqlite/11-json-aggregates.json` (9 cases, live SQLite): `SqliteSyntaxOracleTests` Total 5, Failed 0.
- **T-SQL profile: SQL Server's JSON spellings â€” `ISJSON`, `JSON_VALUE`, `JSON_QUERY`, `JSON_PATH_EXISTS` and
  `JSON_MODIFY` (issue #955, spec 015 FR-5).** SQL Server's lax-mode semantics over the SQL/JSON value model and path
  evaluator of the epic (`Services/TsqlJsonFunctions.cs`): a missing path or a selected value of the wrong shape
  answers NULL (`JSON_VALUE('{"a":{"b":1}}', '$.a')` â†’ NULL, `JSON_QUERY('{"a":1}', '$.a')` â†’ NULL), `JSON_PATH_EXISTS`
  answers 1/0, `ISJSON(expr, VALUE|SCALAR|ARRAY|OBJECT)` 1/0 with NULL on NULL â€” the bare shape word is quoted before
  parsing by the T-SQL rewrite (`RewriteIsJsonShapes`, beside the other T-SQL rewrites), because the expression parser
  would read it as a column name â€” and `JSON_MODIFY` sets or replaces, deletes for a NULL value and appends with
  `append $.a` on the tier-1 writers. Malformed input raises SQL Server's wording (`JSON text is not properly
  formatted.`), not the SQLite one. `tests/Probes/Tsql/07-json.json` adds 26 cases whose expected rows come from SQL
  Server LocalDB, and `05-errors-and-refusals.json` three malformed-JSON cases; both storage layouts. Not in this
  change: `JSON_CONTAINS` (SQL Server 2025 only â€” no oracle on this machine) and `OPENJSON` (needs the table-valued
  FROM-source mechanism of the JSON table functions, #956).
- **SQL/JSON tier 1: `json_object`, `json_array`, `json_set`, `json_insert`, `json_replace`, `json_remove`,
  `json_patch` and SQLite's `json()` wrapper (issue #952, spec 015 FR-2, epic #959).** The writers build and edit JSON
  in SQL over the value model and path parser tier 0 established (`Services/JsonWriteFunctions.cs`, a partial of the
  same `JsonSqlFunctions`): `json_object`/`json_array` take SQL values (NULL is JSON `null`, numbers keep their
  literal), the `json_set` family follows SQLite on creating versus replacing (missing parent, index past the end,
  `[#]` appends, `[#-n]`), `json_remove` deletes and leaves the document alone for a path that selects nothing,
  `json_patch` is RFC 7396 (objects merge, `null` removes, anything else replaces; a `null` patch is the text `null`).
  `json(x)` validates, minifies and **marks** its result as JSON text, so a nested writer emits it verbatim instead of
  quoting it â€” the mark travels as `JsonText` through the expression and is unwrapped at the statement's edge
  (`SqlScalarExpression.Evaluate`, `SqlParser.DML.EvaluateExpression`), with the legacy argument loop keeping it for a
  writer's arguments only. Malformed input raises SQLite's `malformed JSON`, a path a writer cannot read raises
  `bad JSON path: '<path>'`, an odd `json_object` pair count raises SQLite's message.
  `tests/Probes/Sqlite/10-json-write.json` adds 33 oracle cases; the JSON corpus is **68 cases** (35 tier 0 + 33 tier 1)
  green against live SQLite on directory and single-file.
- **EF Core 11: the provider projects aliased select items correctly, so `Queryable.FullJoin` works (issue #944, spec
  014 FR-1, epic #951).** `SharpCoreDBCommand.ExtractRequestedColumns` read a select item as its raw text — the alias
  of `"a"."Name" AS "Author"` included — and the projection then found no column by that name, so every row came back
  with **no columns at all** (EF shaped `null` for each member of a `FULL JOIN` projection; the engine's own answer for
  the same statement was right, 3 rows with `Author`/`Post`). A select item now answers under its alias
  (`SharpCoreDBCommand.TryGetSelectAlias`, skipping quoted text and call parentheses), which is the name the engine
  prints and the reader reads. Pinned by `EfCore11CompatibilityTests` (new, 8 pins on directory and single-file: `MaxBy`/
  `MinBy`, `List.Exists`, `Queryable.FullJoin`, `ChangeTracker.GetEntriesForState`, `RemoveDbContext`, the delegate-less
  `AddPooledDbContextFactory`), which is the first slice of the EF Core 11 compatibility matrix in
  `specs/014-efcore-11-features/contracts/efcore-11-matrix.md`. The same pins caught a second provider defect: `SharpCoreDBDatabaseProvider.FormatSqlValue` had no `byte[]` arm and wrote a blob as the text `System.Byte[]` (the engine refused it: "Invalid value 'System.Byte[]' for data type Blob"); it now writes the hex literal `X'â€¦'` and a `byte[]` column round-trips. `byte[].Any()` is still not translated by EF Core 11.0.1's relational translator (pinned as EF's refusal, the translator tracked under #948).
- **SQL/JSON tier 0: `json_valid`, `json_type`, `json_extract`, `json_array_length`, `json_quote`, `json_error_position`
  and the `->` / `->>` operators (issue #953, spec 015 FR-1, epic #959).** The engine answered
  `no such function: json_extract`; the six scalar functions and both operators now work on `TEXT` — no new
  `DataType`, no format change — with SQLite's behaviour under `Native`/`Sqlite`. One JSON value model and one
  JSONPath evaluator (`$`, `.key`, `."quoted"`, `[n]`, `[#-n]`, `[*]`, `.*`) back every function, so
  `json_extract`/`json_type`/`json_array_length` cannot disagree about what a path selects. Objects and arrays come
  back as compact JSON text (no whitespace, the source's number lexemes kept, SQLite's escapes);
  `json_extract` answers NULL unless a path selects exactly one element (a wildcard or a `[#]` count included);
  `json_valid(X, P)` reads SQLite's flag mask (1 JSON, 2 JSON5 — JSON5's own relaxations are outside this tier —
  4 JSONB is never text, an unknown bit such as 8 answers 0); malformed input raises SQLite's `malformed JSON`;
  and `->` / `->>` sit at the precedence of `||`, taking a JSON path, an integer index or a bare field name as the
  right operand. `tests/Probes/Sqlite/09-json.json` adds 35 oracle cases (the `08-` number was taken by the outside
  review's file), verified against live SQLite on directory and single-file; before the change they fail with
  `no such function: json_extract` (70 case failures across the two layouts).
- **The 100 000-row measurement behind #962's SC-003: a top-10 vector query materialises 10 rows, in both encryption
  arms (spec 016 E3, task T021, epic #968).** `tests/SharpCoreDB.VectorSearch.Tests/VectorQueryRowFetchMeasurement.cs`
  runs only with `SCDB_VECTOR_ROW_FETCH_MEASURE=1`, so the suite stays fast; it seeds two 100 000-row directory-layout
  tables — encrypted (the default) and `NoEncryptMode=true` — builds a FLAT index over each and counts what one
  top-10 cosine query reads with a `CountingTable` `ITable` decorator (the counters `FakeVectorTable` keeps in
  `VectorQueryRowFetchTests`, counted in rows) and the `CountingVectorOptimizer` decorator of #961. Counted per query,
  both arms: **10 rows, all 10 from `FindByPrimaryKey` point lookups and zero whole-table reads** (the same over the
  200-query timed loop: 2 000 rows, no `Select`), where the query used to copy the table. Median of 3 runs (20 warm-up
  + 200 measured queries per loop, `EnableQueryCache=false`, everything else at product defaults): optimizer
  **4.95 ms / 196 qps** encrypted against **4.58 ms / 215 qps** in `NoEncryptMode=true`. SQL end to end
  (`SELECT id, body, vec_distance_cosine(embedding, '…') AS distance FROM docs ORDER BY distance LIMIT 10`)
  **6.37 ms / 156 qps** encrypted against **5.77 ms / 169 qps** in `NoEncryptMode=true`, all 200 queries per arm
  answered by the optimizer and **0 declined**; the exact FLAT search alone is 4.42 / 4.30 ms, so the 10-row fetch is
  the remaining ~0.5 / 0.3 ms. The arms sit inside the run-to-run spread (±10–25% on that machine); what encryption
  does cost is the read #962 removed — one whole-table `Select()` of the same 100 000 rows is **267.7 ms** encrypted
  against **195.7 ms** in `NoEncryptMode=true`. Numbers, ranges and caveats in `docs/Vectors/PERFORMANCE_NOTES.md` §7;
  this closes the T021 remark of the #962 entry below.
- **A vector query reads k rows, not the table (issue #962, spec 016 E3, epic #968).** `VectorQueryOptimizer.ExecuteOptimized`
  materialised the whole table (`table.Select(...)`) and indexed into it with the id the index reported — a top-5 query
  over a million rows copied a million rows. The build now records each id's **row key** — the primary key value, or
  the hidden `_rowid` of a keyless single-file table, read through the new `ITable.SelectIncludingRowId` (which
  returns the hidden storage columns) — and the query resolves each hit through `ITable.FindByPrimaryKey`: k point
  lookups instead of a full read. `ExecuteOptimized` now returns `null` — "take the scan" — when an id cannot be
  resolved (a keyless table has no map; a hit whose row was deleted since the build), instead of answering with fewer
  or guessed rows. The map is rebuilt when an index is restored from its artifact (#961), and hidden storage columns
  are stripped from a row read by key, so `SELECT *` shows the same columns with an index as without one.
  Pinned by `tests/SharpCoreDB.VectorSearch.Tests/VectorQueryRowFetchTests.cs` (6 cases: 5 hits read with 5 point
  lookups and **zero** table reads, the Flat answer equals the scan, a delete that shifts the positions still returns
  the right rows, a vanished hit declines, a keyless table declines, and a single-file keyless table resolves through
  its hidden `_rowid` end to end). **Red proof**: with only `VectorQueryOptimizer` restored to the pre-#962 code, 4 of
  6 fail. Suites: `SharpCoreDB.VectorSearch.Tests` 410/410; `SharpCoreDB.Tests` DiskAnn + Vector classes 84/84.
  The 100K-row measurement (task T021) is **not** in this change — it needs a quiet machine — and stays in the issue.
- **A built DISKANN graph survives a restart (issue #961, spec 016 E2, epic #968).** Until now the engine's stored form
  was HNSW only: `VectorIndexManager.TrySerialize` answered `null` for a DISKANN index and `LoadSerialized` refused
  anything but `HNSW`, so every reopen fell back to a scan. The graph now travels as its sealed Vamana component
  (`DiskAnnIndex.ToGraphBytes` / `FromGraphBytes`, magic `SCDNDG01`, declared once as
  `VectorStorageFormat.DiskAnnMagic`) and is restored **without a rebuild** (`GraphBuildCount` stays 1, pinned).
  The artifact envelope (format v2, `Storage/VectorIndexArtifact.cs`) records two things beside the vector fingerprint
  it already carried: the **engine identity** — id and revision, `diskann@1.0.0-csharp-vamana` — and the **canonical
  parameter map** the definition carries from #960 (`USING DISKANN ( max_neighbors = 64, … )`). On open the graph is
  restored only when the fingerprint matches **and** the engine revision and the parameters equal the definition; an
  artifact another engine revision wrote, or a definition with other knobs, is discarded and the query scans. A v1
  envelope (written by 2.3.x, HNSW only — no identity, no parameters) is still read, so an existing database keeps its
  restored HNSW index. The optimizer describes its engines through the new default member
  `IVectorQueryOptimizer.DescribeEngine(indexType)`, so a custom optimizer keeps compiling and falls back to the older
  type + fingerprint rule.
  Pinned by `tests/SharpCoreDB.Tests/Vector/DiskAnnIndexPersistenceTests.cs` (9 cases: restart without a rebuild on
  both layouts, an insert discards the artifact, a dropped index leaves nothing, parameters differ → discarded, foreign
  engine revision → discarded, foreign payload → nothing live and the query scans) and
  `tests/SharpCoreDB.VectorSearch.Tests/DiskAnnGraphPersistenceTests.cs` (6: the serialized form is the graph
  component, restore answers the same neighbours with `GraphBuildCount` 1, foreign magic / truncated graph refused with
  no index left, FLAT has no stored form, `DescribeEngine` names each kind). **Red proof**: with only
  `VectorIndexManager` restored to the pre-#961 seam, 3 of 6 codec cases and **9 of 9** engine cases fail.
  `docs/Vectors/DISKANN_SQL_DDL.md` and `DISKANN.md` now state what persistence does. The CHANGELOG entry of the
  original vector-artifact work described HNSW only; this one is the DiskANN half.
- **`USING DISKANN ( key = value, … )` now configures the index the statement declared (issue #960, spec 016 E1, epic
  #968).** The parameter list was parsed and thrown away: `USING DISKANN(max_neighbors = 64)` silently built a graph
  with 32, and a typo (`max_neighbours`) was accepted just as silently. `CREATE VECTOR INDEX … USING DISKANN ( … )` now
  reads six knobs — `max_neighbors` (4‥256), `construction_list_size` / `query_list_size` (10‥10 000), `alpha` (finite,
  ≥ 1.0), `build_passes` (≥ 1) and `target_recall` ((0, 1]) — from **one** bound table
  (`Services/DiskAnnParameters.cs`) shared with `DiskAnnConfig.Validate`, so the statement and the graph cannot
  disagree. An unknown key, a non-numeric value or an out-of-range value refuses the statement **by name** and
  registers nothing.
  The canonical map (lower-case keys, sorted, invariant culture) is persisted on the definition
  (`PersistedIndexDto.Parameters`, additive JSON) and is what a reopen reads instead of re-parsing the stored SQL; a
  logical copy replays it as DDL, so the copy declares the same index. The build receives the map through a new
  **default interface member** (`IVectorQueryOptimizer.BuildIndex(…, parameters)`, so a custom optimizer keeps
  compiling) and `VectorIndexManager.BuildIndex(…, DiskAnnConfig? diskAnn = null)`; a knob the statement does not name
  is the configured default — `VectorSearchOptions.DefaultDiskAnnMaxNeighbors` / `ConstructionListSize` /
  `QueryListSize` / `Alpha` / `BuildPasses` — never a zero. `GetExplainPlan` names the graph's knobs and the engine:
  `Vector Index Scan (DiskAnn, count=…, R=64, L_build=200, L_search=200, diskann@1.0.0-csharp-vamana)`.
  `target_recall` is **informational**, decided here and recorded as such in the manifest and the docs: the beam is `k`
  and `query_list_size`, not a recall target. `USING HNSW(…)` / `USING FLAT` keep their behaviour.
  Pinned by `tests/SharpCoreDB.VectorSearch.Tests/DiskAnnDdlParameterTests.cs` (26 cases, **21 red** with the old
  parser restored: canonical map, bare defaults, 16 refusals, unterminated list, close/reopen on both layouts, the
  built graph's reported config, `EXPLAIN`, options defaults, the shared bound) and
  `tests/SharpCoreDB.Tests/Vector/DiskAnnParameterCopyTests.cs` (the logical copy, both layouts).
  `docs/Vectors/DISKANN_SQL_DDL.md` is rewritten to the syntax that exists (the old page documented a `WITH ( … )`
  clause no parser accepted). A DISKANN graph is still not persisted across a restart — that is issue #961.
- **A filtered index is real now: `CREATE [UNIQUE] INDEX … WHERE <predicate>` keeps its filter and a filtered `UNIQUE`
  index constrains exactly the rows the predicate selects (issue #936, phase 2).** Phase 1 refused the statement — honest,
  but it made SQL Server's and EF Core's `CREATE UNIQUE INDEX ux ON users(email) WHERE email IS NOT NULL` unusable. The
  definition now carries the predicate (`PersistedIndexDto.Filter`, additive JSON, so old files load unchanged):
  - a **non-unique** filtered index is metadata: the engine's index still holds every row, so a lookup answers a superset
    and the write path pays nothing at all;
  - a **filtered `UNIQUE`** index registers a non-unique engine index and enforces uniqueness over the rows the predicate
    selects only — `WHERE email IS NOT NULL` now sits beside any number of NULL rows and still refuses the second
    `a@example.com`. The predicate is evaluated with the engine's own WHERE semantics (`SqlWhereEvaluator` on directory
    storage, `EvaluateCondition` on single-file, both memoized per predicate text) and the candidate rows come from the
    hash index's bucket — an index lookup, never a scan;
  - inserts (one row and a batch), `UPDATE` (a row moving into or out of the predicate), `INSERT OR IGNORE` /
    `INSERT OR REPLACE`, `ON CONFLICT`, `CREATE UNIQUE INDEX` over rows that already violate it, and a reopen all
    honour it on **both** storage layouts;
  - `sys.indexes` reports `has_filter = 1` and the predicate in `filter_definition` (`0` / `NULL` for an index over every
    row), as SQL Server does.
  **No performance regression where the feature is unused:** a table with no filtered index runs the code it ran before —
  every new check opens with a `Count > 0` test on an empty list, so nothing is allocated and no predicate is parsed or
  evaluated; the hash/B-tree lookups and the `INCLUDE` covering payload are unchanged.
  Pinned by `tests/SharpCoreDB.Tests/Schema/FilteredIndexTests.cs` (23 cases: insert, batch, update into and out of the
  predicate, composite, reopen, the refusal over existing rows, whole-predicate parsing and a guard that an unfiltered
  `INCLUDE` index still works — each on directory, page-based and single-file — plus `sys.indexes` on both layouts) and
  three probe cases in `tests/Probes/Tsql/01-indexes.json` whose expected rows and message came from a live SQL Server
  2022. `scripts/run-tsql-probe.ps1` gained `-Instance` (the Windows `sqlcmd`, Windows authentication, a scratch database
  that is created and dropped), so the same corpus runs without Docker: **93/93 against the local SQL Server 2025 LocalDB
  too** — the corpus holds across the 2022 and 2025 builds, which is what makes it an oracle rather than a recording.
  `FilteredIndexRefusalTests` is gone: it pinned the refusal this replaces.
- **T-SQL scalar functions and a 90-case differential probe verified against SQL Server 2022 (spec 013 FR-10,
  issue #942).** `TsqlSqlFunctions` now answers the SQL Server semantics, each value read from a live SQL Server 2022
  run: the **string group** (`LEN` with SQL Server's trailing-blank rule — `LEN('abc  ')` is 3 — `CHARINDEX` with its
  optional start and 0 for an empty needle, `PATINDEX` with SQL Server's anchored pattern — `'%b%'` → 2 but `'%b'` → 0
  on `'abc'`, `STUFF`, `REPLICATE`, `SPACE`, `LEFT`, `RIGHT`, `DATALENGTH`, `QUOTENAME`), the **date group** (`DATEPART`
  incl. `week` = week of 1 January and `weekday` under DATEFIRST 7, `DATENAME`, `DATEFROMPARTS`,
  `DATETIMEFROMPARTS`, `EOMONTH`, `ISDATE`), **conversion** (`CONVERT(type, value, style)` for styles `120`, `126`,
  `112`, `23`, `101` with an unknown style refused by name and a text source passed through as SQL Server does;
  `TRY_CAST`/`TRY_CONVERT` answer NULL where the cast fails) and the **system variables** `@@TRANCOUNT` (0 outside,
  1 inside `BEGIN TRAN`), `@@ERROR`, `@@VERSION`, `@@SERVERNAME`, `@@SPID`; `BEGIN`/`COMMIT`/`ROLLBACK TRAN` are now
  accepted next to the `TRANSACTION` spelling. The ANSI paths keep their behaviour in the other profiles.
  **The probe corpus** (`tests/Probes/Tsql/`) grew to **90 cases** — `01-indexes` (13), `02-ddl-constraints` (11),
  `03-query-syntax` (20), `04-functions` (35), `05-errors-and-refusals` (11, incl. Msg 544/8101/8107/911 wording) —
  every `expected` row and every `error` substring produced by running the same batch on SQL Server 2022;
  `pwsh scripts/run-tsql-probe.ps1` → **`T-SQL probes passed: 90 case(s) against mcr.microsoft.com/mssql/server:2022-latest`**
  and `TsqlDifferentialProbeTests` passes all 90 on directory and single-file. The corpus forced two engine fixes —
  `Invalid column name 'nope'.` for a qualified `t.nope` (as SQL Server prints it) and the probe runner running a
  non-SELECT error statement through `ExecuteSQL` (the single-file `ExecuteQuery` path was answering "not supported"
  instead of the profile's own message) — and two script fixes (a per-case schema reset, and a failed batch read from
  the `Msg NNNN,` header because `sqlcmd` answers exit code 0 on an error).
- **T-SQL table and query hints: `WITH (NOLOCK)`, `FROM t (NOLOCK)`, `WITH (INDEX(ix))` and `OPTION ( … )`
  (spec 013 FR-7, issue #938).** `Services/TsqlTableHints.cs` validates every hint and strips it before the statement
  reaches the evaluator, so a hint never changes a result row. Honest no-ops — the engine takes no row locks, so a
  weaker isolation guarantee costs nothing: `NOLOCK`, `READUNCOMMITTED`, `READCOMMITTED`, `ROWLOCK`, `NOWAIT`, the
  legacy `FROM t (NOLOCK)` spelling (only when the parenthesis holds nothing but hint words and follows a table
  reference, so an `IN ( … )` list is never touched), and the query hints `RECOMPILE`, `MAXDOP n`, `OPTIMIZE FOR (…)`,
  `OPTIMIZE FOR UNKNOWN`, `HASH JOIN`, `LOOP JOIN`, `MERGE JOIN`, `FORCE ORDER`, `KEEP PLAN`. Refused **by name** —
  each one promises a lock or an access path the engine cannot give: `UPDLOCK`, `XLOCK`, `HOLDLOCK`, `TABLOCK`,
  `TABLOCKX`, `PAGLOCK`, `SERIALIZABLE`, `READPAST`, `FORCESEEK`, `FORCESCAN`, `NOEXPAND`, plus any unknown hint
  (`Table hint 'BOGUS' is not supported under the T-SQL profile: the engine takes no row, page or table locks.`) and
  any unknown query option (`Query hint 'BOGUS' is not supported under the T-SQL profile.`). `WITH (INDEX(ix))` is
  checked against the table's declared indexes and refused in SQL Server's wording when one does not exist
  (`Index 'nope' on table 'Orders' (specified in the FROM clause) does not exist.`); once it does, the hint is
  advisory. Quoted text and bracketed names are never touched, so `'WITH (NOLOCK)'` survives as data. Pinned by the
  new `TsqlTableHintTests` (11 cases, both layouts); **red proof 8/11 failed before, 11/11 green after**.
- **`TOP` is rewritten at the token level, so a subquery keeps its own limit (spec 013 FR-9, issue #941, slice 5 —
  closes T023).** The one statement-anchored `TsqlTopPattern` regex is gone; `TsqlQuerySyntax.RewriteTop` walks the
  statement (quotes, bracketed names and nesting all respected) and rewrites every `SELECT … TOP` in place at the end
  of **that SELECT's own scope**: `TOP n` → `LIMIT n`, `TOP n PERCENT` → `FETCH FIRST n PERCENT ROWS ONLY`,
  `TOP n WITH TIES` → `FETCH FIRST n ROWS WITH TIES`. So
  `SELECT [id] FROM [t] WHERE [id] IN (SELECT TOP 1 [id] FROM [t] ORDER BY [id] DESC)` limits the subquery (one row,
  id 3) instead of putting a `LIMIT` on the outer statement — which is what the regex did before. A `TOP` on one arm of
  a `UNION`/`INTERSECT`/`EXCEPT` is wrapped in parentheses so the limit stays on that arm, and a `TOP` on both levels
  each keeps its count. Pinned by `TsqlQuerySyntaxTests.RewriteTop_KeepsEachTopOnItsOwnScope` and
  `TopInASubquery_LimitsTheSubqueryNotTheOuterStatement` (both layouts); 21/21 green in the class.
- **`UPDATE TOP (n)` and `DELETE TOP (n)` (spec 013 FR-9, issue #941, slice 4 — T023's row-limited DML).**
  `TsqlQuerySyntax.RewriteTopOnDml` rewrites the statement's own verb: `UPDATE TOP (1) [t] SET [v] = 'x'` →
  `UPDATE [t] SET [v] = 'x' LIMIT 1`, `DELETE TOP (1) FROM [t] …` → `DELETE FROM [t] … LIMIT 1` (a `DELETE TOP (1) [t]`
  without `FROM` gains it). The trailing `LIMIT <n>` is read by `SqlDmlTarget` (`Parsed.RowLimit`, only when the T-SQL
  profile asks for it, so Native and Sqlite keep refusing a `LIMIT` left over after a DML statement) — at the statement's
  own level, so a `LIMIT` inside a subquery or a literal is untouched — and the row cap is enforced where the rows are:
  `Table.UpdateAffectedCount(where, updates, rowLimit)` / `DeleteAffectedRows(where, rowLimit)` (first *n* matched rows)
  and the same four overloads on `SingleFileTable`, with the predicate forms carrying a counting wrapper for the
  subquery routes (`DELETE TOP (1) FROM [u] WHERE [id] IN (SELECT …)` removes one row). `ITable` gained the four
  members with default implementations that refuse a limit for third-party tables. `UPDATE TOP (n)` with a value
  computed from the row (`SET col = expression`) is refused by name rather than updating every row.
  Pinned by `TsqlQuerySyntaxTests.UpdateTop_AndDeleteTop_TouchAtMostTheNamedRows`,
  `RewriteTopOnDml_TurnsTopIntoATrailingLimit` and `ParseUpdate_ReadsTheTrailingLimitAndKeepsTheSetList` (both layouts);
  **red proof 2/16 failed before, 18/18 green after**.
- **`TOP n PERCENT` and `TOP n WITH TIES` (spec 013 FR-9, issue #941, slice 3).** The T-SQL `TOP` rewrite now reads
  the two clauses SQL Server puts after the count: `TOP n PERCENT` becomes `FETCH FIRST n PERCENT ROWS ONLY` and the
  count is read from the result set — **ceiling(n × rows / 100)**, SQL Server's "fractional values are rounded up to
  the next integer value", so 2 % of ten rows is one row and 15 % is two; `TOP n WITH TIES` becomes
  `FETCH FIRST n ROWS WITH TIES` and keeps the rows tied with the last one on the `ORDER BY` key, and without an
  `ORDER BY` it is refused with SQL Server's wording (`A TOP N WITH TIES clause is not allowed without a
  corresponding ORDER BY clause.`). The engine side is `FETCH FIRST n PERCENT ROWS ONLY` —
  `SelectNode.LimitPercent`, `SetOperationNode.LimitPercent`, `ParseFetchClause` reading `PERCENT` and
  `ApplyWindowing` computing the count. Pinned by `TsqlQuerySyntaxTests.TopPercent_CountsInSqlServersRounding` and
  `TopWithTies_KeepsTheRowsTiedOnTheOrderKey` (both layouts); **red proof 4/14 failed before, 14/14 green after**;
  T-SQL + paging/set-operation classes 321/321. Still open on T023: `TOP` on `UPDATE`/`DELETE` and a token-level `TOP`
  rewrite so a `TOP` inside a subquery is rewritten in place.
- **T-SQL `CROSS APPLY` / `OUTER APPLY` (spec 013 FR-9, issue #941, slice 2).**
  `TsqlQuerySyntax.RewriteApply` rewrites an applied subquery into the lateral join the engine already evaluates per
  outer row: `FROM [t] CROSS APPLY (SELECT …) x` → `CROSS JOIN LATERAL (SELECT …) x`, and
  `FROM [t] OUTER APPLY (SELECT …) x` → `LEFT JOIN LATERAL (SELECT …) x ON 1 = 1`, so the OUTER form keeps an
  unmatched left row with NULLs while the CROSS form drops it — SQL Server's answers row for row. The applied
  subquery can read the outer row's columns, quoted regions and bracketed names are copied verbatim, and an APPLY
  that is not applied to a subquery (a table-valued function, a bare table) is left for the parser to refuse rather
  than being rewritten into something else. Pinned by
  `TsqlQuerySyntaxTests.CrossApply_AndOuterApply_AnswerAsSqlServerDoes` (both layouts); **red proof 2/10 failed before,
  10/10 green after**. This closes T025; `TOP … PERCENT` / `WITH TIES` and `TOP` on `UPDATE`/`DELETE` (T023) are the
  remaining part of #941.
- **T-SQL query spellings: `N'…'` literals and `SELECT … INTO <table>` (spec 013 FR-9, issue #941, slice 1).**
  `Services/TsqlQuerySyntax.cs` walks the statement instead of running a regular expression over it:
  `RewriteUnicodeLiterals` drops the `N` prefix of a T-SQL Unicode literal outside quoted regions and bracketed names
  only (an `N` before a quote inside a literal is data: `'xN''y'` stays `xN'y`), and `RewriteSelectInto` turns
  `SELECT [id], [name] INTO [copy] FROM [t]` into the engine's `CREATE TABLE [copy] AS SELECT [id], [name] FROM [t]`
  — the `INTO` clause is looked for at the statement's own level, so an `INTO` inside a literal or a nested query is
  left alone — and refuses `INTO #stage` by name (`local temporary tables are not supported under the T-SQL profile`).
  The rewrite is wired into the parser's T-SQL preprocessor (directory layout) and into
  `SingleFileDatabase.ExecuteSQLCore` before the statement routing, because `SELECT … INTO` arrives as a query and the
  single-file DML parser has no table factory. Pinned by the new `TsqlQuerySyntaxTests` (8 cases, both layouts);
  **red proof 6/8 failed before, 8/8 green after**. Still open on #941: `TOP … PERCENT` / `WITH TIES`, `TOP` on
  `UPDATE`/`DELETE`, `CROSS`/`OUTER APPLY`, and a token-level `TOP` rewrite for subqueries.
- **`SET IDENTITY_INSERT <table> ON|OFF` now governs INSERTs (issue #940, third pass — the INSERT side).** With the
  flag off (the default) an INSERT that gives the `IDENTITY` column a value is refused with SQL Server's wording,
  `Cannot insert explicit value for identity column in table 'Statuses' when IDENTITY_INSERT is set to OFF.`
  (Msg 544) — on the VALUES path and on the `INSERT … SELECT` path. With the flag on the value is stored, the
  statement must name its columns (`An explicit value for the identity column in table 'Statuses' can only be
  specified when a column list is used and IDENTITY_INSERT is ON.`, Msg 8101), and **the identity counter moves past
  every value written**: after `SET IDENTITY_INSERT [Statuses] ON; INSERT … (10, 'New'); SET IDENTITY_INSERT
  [Statuses] OFF;` the next `INSERT INTO [Statuses] ([Name]) VALUES ('Active')` gets **11**, not 1, on both the
  directory layout (`Table.AdvanceAutoIncrementPast`) and the single-file layout
  (`SingleFileTable.ApplyAutoIncrementLastUsed`). The rules live in `Services/TsqlIdentityInsert.cs`; a NULL in the
  identity column still asks for the generated key, and the Sqlite/Native profiles are untouched.
  `TsqlPreambleTests` 17 cases (red proof 2/17 failed before, 17/17 green after).
- **`SET IDENTITY_INSERT <table> ON|OFF` is read, with SQL Server's rules (issue #940, second pass — the statement
  half).** Under the T-SQL profile the statement turns the flag on for a table that has an `IDENTITY` column
  (`[Statuses]`, `[dbo].[Statuses]` and `"Statuses"` spellings alike), keeps it **per session** next to `@variables`,
  and is refused the way SQL Server refuses it: a second `ON` for another table fails with `IDENTITY_INSERT is already
  ON for table 'Statuses'. Cannot perform SET operation for table 'Others'.`, a table without an identity column and a
  table that does not exist fail with `Object '…' does not exist or does not have an identity column.`, and `OFF` is
  accepted when nothing is on. Pinned by `TsqlPreambleTests` (13 cases now: the ON/OFF rules, the schema-qualified
  spelling, the malformed statement, and the per-session isolation via `DialectContext.Push`); **red proof 4/13 failed
  before, 13/13 green after**; T-SQL classes 76/76. The INSERT side landed in the next pass (entry above).
- **The T-SQL script preamble is read: the `SET` options and `USE` (spec 013 FR-8, issue #940, first pass).** A T-SQL
  script that opens the way SSMS, `dotnet ef migrations script` and DbUp write it used to die on its first line with
  `Unsupported SQL statement: SET NOCOUNT`. Under the T-SQL profile `SET NOCOUNT` and `SET XACT_ABORT` are accepted as
  documented no-ops (the ADO provider returns row counts; a statement error already aborts the batch), `SET STATISTICS
  IO|TIME ON|OFF` and `SET DATEFORMAT ymd` likewise, and `SET ANSI_NULLS`, `QUOTED_IDENTIFIER`, `ANSI_PADDING`,
  `ANSI_WARNINGS`, `ARITHABORT`, `CONCAT_NULL_YIELDS_NULL`, `NUMERIC_ROUNDABORT` are accepted when `ON` — their `OFF`
  spelling is **refused** by name (`SET ANSI_NULLS OFF is not accepted in the T-SQL profile: …`), as is `SET DATEFORMAT
  mdy` and any option the engine does not model, because accepting them would change an answer. `USE [db]` is accepted
  for the current database (`DB_NAME()`) and refused otherwise (`Database 'other_db' does not exist. Make sure that the
  name is entered correctly.`). `SET TRANSACTION ISOLATION LEVEL …` and `SET @var = …` keep their own paths, and the
  other profiles still refuse the preamble. Pinned by `TsqlPreambleTests` (9 cases, both layouts, plus the Native
  guard); **red proof 6/9 failed before, 9/9 green after**; T-SQL + ANSI transaction classes 102/102; full default suite
  **10221 total, 0 failed, 1 skipped**. Still open on #940: `SET IDENTITY_INSERT` per session.
- **`EXEC sp_helpindex 't'` under the T-SQL profile (issue #937, third pass).** SQL Server's built-in procedure is
  answered as a query with SQL Server's three columns — `index_name`, `index_description` (`clustered, unique,
  primary key located on PRIMARY` / `nonclustered, unique located on PRIMARY` / `nonclustered located on PRIMARY`) and
  `index_keys` — read from the same index entries `sys.indexes` reports, so `EXEC sp_helpindex 't'` and
  `SELECT … FROM sys.indexes` describe one table the same way. `EXECUTE dbo.sp_helpindex N't'` works too, a heap
  returns no rows, an unknown table is refused (`The object '…' does not exist in database '…' or is invalid for this
  operation.`), and any other `EXEC` keeps its own stored-procedure path. `TsqlIndexCatalogTests` grew to 16 cases
  (**red 2/16 before, 16/16 green after**); T-SQL and procedure classes 63/63.
- **`sys.index_columns`, `sys.key_constraints` and `JOIN sys.<view>` (issue #937, second pass).** `sys.index_columns`
  lists one row per key column of an index (`key_ordinal` 1.., `is_included_column` 0) and per `INCLUDE` column
  (`key_ordinal` 0, `is_included_column` 1) with `column_id` numbered as `sys.columns` numbers it, so the T-SQL
  acceptance query `sys.index_columns ic JOIN sys.columns c ON …` resolves the column names. `sys.key_constraints` lists
  the primary key and every UNIQUE constraint under the name the engine reports them by (the declared
  `CONSTRAINT name`, else `<table>_pkey` for the key under this profile), with SQL Server's `PK`/`UQ` codes,
  `unique_index_id` 1 for the key and `is_system_named`. `sys.indexes`, `sys.index_columns` and `sys.key_constraints`
  now read one shared index-entry list, so an index has the same `index_id` in all three. The `sys.*` rewrite answers a
  catalogue view after `JOIN` as well as after `FROM`. Pinned by `TsqlIndexCatalogTests` (14 cases: the JOIN form, the
  key columns of a composite key in key order, the constraint names, and the catalog surviving a reopen on both
  layouts); **red proof 8 of 14 failed before**.
- **`sys.indexes` reports SQL Server's rows and vocabulary, and `OBJECT_NAME` / `COL_NAME` answer from the same
  catalog (issue #937, first pass).** The T-SQL view used to list the declared definitions only, in the engine's kinds
  (`HASH`/`BTREE`/`VECTOR`), so the primary key's index had no row at all. It now reads
  `IndexCatalog.DistinctDefinitions` — the source `information_schema.indexes` reads — and reports the key's index as
  `index_id` 1 with `type` 1 / `type_desc` `CLUSTERED` / `is_primary_key` 1, each declared index from `index_id` 2
  with `NONCLUSTERED`, and the `index_id` 0 `HEAP` row (name `NULL`) SQL Server gives a table that has no primary key
  (the engine's hidden `_rowid` storage key is not reported as an index). The rows also carry `is_unique`,
  `is_unique_constraint`, `has_filter`, `filter_definition`, `is_disabled` and `fill_factor` — the engine's kind stays
  on `information_schema.indexes.index_type` and in `sqlite_master.sql`. `OBJECT_NAME(object_id)` and
  `COL_NAME(object_id, column_id)` are the inverse of `OBJECT_ID()` (object ids and 1-based column ids as `sys.columns`
  numbers them), and — because a T-SQL client filters with them — `OBJECT_ID()` and its sibling profile functions now
  evaluate in a row-level expression (`WHERE object_id = OBJECT_ID('t')`) instead of failing with
  `no such function: OBJECT_ID`. Pinned by `TsqlIndexCatalogTests` (6 cases: PK + declared indexes with ids/types on
  both layouts, the heap row of a keyless table and its numbering from 2, `OBJECT_NAME`/`COL_NAME` including the
  misses); **red proof 6/6 failed before**. Still open on #937: `sys.index_columns`, `sys.key_constraints`,
  `sp_helpindex`, and the probe cases whose rows are recorded from a live SQL Server 2022 run.
- **`CREATE TABLE` reads the T-SQL spelling of a key constraint (issue #939).**
  `CONSTRAINT [PK_Users] PRIMARY KEY CLUSTERED ([Id] ASC) WITH (PAD_INDEX = OFF, …) ON [PRIMARY]` and
  `UNIQUE NONCLUSTERED ([Email] ASC)` — the layout keyword, the per-column `ASC`/`DESC` and the storage clauses after
  the list — are reduced by the new shared `Services/TableConstraintClause.Normalize` to the canonical
  `PRIMARY KEY (Id)` / `UNIQUE (Email)` before the key readers run (directory parser and the single-file DDL parser
  alike), so the key the statement declares is the key the table enforces and reports. Before the change the
  `PRIMARY KEY CLUSTERED (…)` definition matched neither the primary-key nor the unique branch and was read as a
  column called `PRIMARY` (directory) or dropped without an error (single-file), and `([Id] ASC)` did not resolve the
  key column — duplicates were accepted on both layouts. Column-level `PRIMARY KEY CLUSTERED` / `UNIQUE NONCLUSTERED`
  keep working and a trailing `ON [PRIMARY]` after the column list is accepted. The same reduction is applied by
  `TableKeyAlterations.TryRead`, so `ALTER TABLE [Orders] ADD CONSTRAINT [PK_Orders] PRIMARY KEY CLUSTERED ([Id] ASC)
  WITH (…) ON [PRIMARY]` and `ADD CONSTRAINT [UQ_Pairs] UNIQUE NONCLUSTERED ([Tenant] ASC, [Seq] DESC)` are read on
  both layouts as well (a second primary key stays refused). Pinned by `TsqlKeyConstraintSyntaxTests` (12 cases: six
  statements on both layouts, including a composite `([Tenant] ASC, [Seq] DESC)` key recreated from the stored DDL, the
  declared `PK_Users` / `UQ_Users_Email` / `PK_Orders` / `UQ_Pairs` names reported, and both `ALTER TABLE` forms);
  **red proofs: 6 of 8 failed for the `CREATE TABLE` cases and 4 of 12 for the `ALTER TABLE` cases**;
  `FullyQualifiedName~Constraint` 216/216 green.
- **The T-SQL profile refuses the constructions SQL Server has no syntax for — by name (issue #935, FR-2).** Under
  `SqlDialectKind.TSql` the shared superset no longer leaks through: `LIMIT`, `RETURNING`, `ON CONFLICT`, `ILIKE`, the
  PostgreSQL `::` cast, `AUTOINCREMENT` and `PRAGMA` fail with a message naming the construct, the active profile and
  what T-SQL uses instead (`TOP n` / `OFFSET … FETCH NEXT`; `OUTPUT INSERTED.* / OUTPUT DELETED.*`; `MERGE`; `LIKE`;
  `CAST(x AS type)` / `CONVERT`; `IDENTITY(seed, step)`; `sys.*` / `INFORMATION_SCHEMA`). The scan
  (`Services/TsqlForeignSyntax.cs`) is quote-aware — a string literal, a quoted or bracketed identifier and a
  `@variable` that spell a refused word are data — and runs before the OUTPUT→RETURNING rewrite and on the single-file
  path's own DDL/DML and schema-pragma shortcuts, so both layouts answer the same. The T-SQL spellings (`TOP`,
  `OFFSET … FETCH`, `OUTPUT`, `LIKE`, `CAST`, `IDENTITY`, `sys.*`) and the other profiles (`LIMIT`/`PRAGMA` under
  Native/Sqlite) are unchanged. Pinned by `TsqlForeignSyntaxRefusalTests` (17 cases: the seven refusals on both layouts,
  the T-SQL spellings beside them, a literal `'LIMIT 2'` and a bracketed `[limit]` column that stay data, and
  `LIMIT`/`PRAGMA` still accepted under Native); red proof: 14 of 17 failed before the change.
- **The T-SQL differential probe harness runs each case on both storage layouts, supports expected errors and a reopen
  (issue #935).** `DialectProbeTestRunner` now reads the optional case fields `error` (expected error substring,
  ordinal — a case declares `expected` rows or an `error`, never both), `reopen` (close and reopen the database between
  setup and query), `profiles` (default: the caller's dialect), `layouts` (default `directory` **and** `single-file`)
  and `compareError`; every failure names the file, the case, the profile and the layout, and a probe path may be a
  folder. The T-SQL corpus is split by topic into `tests/Probes/Tsql/02-ddl-constraints.json`,
  `03-query-syntax.json`, `04-functions.json` and `05-errors-and-refusals.json` (the 11 existing cases moved, plus a
  reopen case and three SQL Server error-wording cases), with a `README.md` for the corpus;
  `scripts/run-tsql-probe.ps1` loads the folder and asserts `error` cases against SQL Server.
  Pinned by `DialectProbeTestRunnerTests` (5 cases: a wrong error substring fails naming both layouts, a matching error
  passes, an error case that succeeds fails, rows are compared on both layouts, a case with rows *and* an error is
  rejected); `TsqlDifferentialProbeTests` (13 cases × 2 layouts) and `PostgresDifferentialProbeTests` stay green.
- **Index maintenance DDL: `DROP INDEX … ON table` validates the table and `ALTER INDEX … REBUILD/REORGANIZE` is
  accepted as a no-op (issue #934).** Under the T-SQL profile `DROP INDEX ix ON table` names the table its index lives
  on and the table is validated: an unknown table fails with `Table <t> does not exist` and an index that is not
  declared on that table fails with `Index <ix> does not exist on table <t>` — nothing is dropped. `IF EXISTS` stays
  silent about a missing index but still validates the table; the SQLite/ANSI spelling (`DROP INDEX ix`, no `ON`) keeps
  searching every table. `ALTER INDEX { ix | ALL } ON table REBUILD|REORGANIZE [WITH (…)]` is accepted and returns no
  rows, because index data is derived from the rows and rebuilt on open; `DISABLE`, `REENABLE`, `SET (…)` and an unknown
  action are refused by name (the engine has no disabled-index state and stores no index options), and a named index the
  table does not have is refused. Both statements go through the shared `IndexMaintenanceSql` reader on the parser path
  and the single-file path, so both storage layouts answer the same. Pinned by `IndexMaintenanceSyntaxTests` (14 cases:
  both layouts for the `ON` table check, `ALL`, `WITH (…)` after REBUILD, the three refusals, the missing-index case and
  the no-`ON` guard); red proof: 11 of the 14 failed before the change.
- **`CREATE INDEX … WITH ( … ) ON [filegroup]` is read instead of ignored (issue #934).** The SQL Server index options
  after the key list — the shape SSMS and EF Core's script generator emit — are accepted as documented no-ops from one
  allow-list (`PAD_INDEX`, `FILLFACTOR`, `SORT_IN_TEMPDB`, `STATISTICS_NORECOMPUTE`, `STATISTICS_INCREMENTAL`,
  `ONLINE`, `ALLOW_ROW_LOCKS`, `ALLOW_PAGE_LOCKS`, `MAXDOP`, `DATA_COMPRESSION`, `OPTIMIZE_FOR_SEQUENTIAL_KEY`,
  `IGNORE_DUP_KEY`, `DROP_EXISTING`) and `ON [PRIMARY]` / `ON <filegroup>` is a no-op too. An option outside the list is
  refused **by name** (`CREATE INDEX option BOGUS_OPTION is not supported: …`), and `ON ps(col)` — a partition scheme —
  is refused: the engine has no partitioned tables. `DROP_EXISTING = ON` is the one option that changes what the
  statement does: the declared definition is removed before the new one is registered, so re-running a script really
  recreates the index. Both layouts read it through `CreateIndexInclude` (the #931 reader). Pinned by
  `CreateIndexOptionClauseTests` (12 cases: the SSMS-shaped option list with `INCLUDE` and `ON [PRIMARY]`, the unknown
  option, the partition scheme and `DROP_EXISTING = ON` on directory, page-based and single-file); red proof: 6 of the 12
  failed before the change.
- **Index usage statistics and a redundancy report (issue #933).** `information_schema.index_usage` lists every
  catalogue index with its in-memory usage since the database was opened — `seeks` (point lookups: hash equality
  lookup, primary-key lookup, `FindByIndex`, the simple-SELECT point lookups), `scans` (B-tree range scans),
  `rows_returned` and `last_used` (UTC, `NULL` when never used, and zeros for an index that is never used). The
  SQLite-shaped `PRAGMA index_usage('table')` / `pragma_index_usage('table')` answers the same columns for one table.
  `information_schema.index_redundancy` reports an index whose key columns are a leading prefix of another index's (or
  of the primary key's), whose key columns are a subset of another index's with the same leading column, or that
  duplicates another index's key columns: `index_name`, `index_columns`, `redundant_with` and `reason`
  (`PRIMARY KEY`, `DUPLICATE`, `LEADING PREFIX`, `SUBSET`) — advice only, nothing is dropped, and a `UNIQUE` index is
  only redundant with an index that already enforces the same key columns. The counters live on the table handle (never
  persisted, reset on open) and a lookup is credited to every catalogue index whose leading key column is the looked-up
  column, because the engine's access paths are per column. Fixed in the same pass: `information_schema.indexes.is_primary`
  was `YES` for **any** index whose column is the primary key column, so a user index declared on the key column
  (`CREATE INDEX ix_plain ON test (id)`) was reported exactly like the key's own index; it is now `YES` only on the key's
  own rows (and on every key column of a composite key). Pinned by `IndexUsageAndRedundancyTests` (12 cases, all three
  layouts for the view's reopen behaviour).
- **Covering index payload: a covered point lookup no longer reads the row (issue #932, phase 1).** A declared index
  with `INCLUDE` columns (issue #931) now stores the included values beside the row position in its index entry, so
  `SELECT classification1 FROM t WHERE id = 7` on `CREATE NONCLUSTERED INDEX ix ON t (id) INCLUDE (classification1,
  classification2)` is answered from the index — measured by the per-table `CoveredIndexReads` / `IndexRowReads`
  counter pair (internal, used by the tests): 1 covered read and 0 row reads, where the same query projecting a
  non-covered column reads the row. The payload rides on the existing hash index of the definition's leading key column
  (`HashIndex.Add(row, position)` captures it, every remove/clear/rebuild drops it), so it is populated by the same build
  that fills the positions, follows in-place updates (an update naming an included column is an index-touching update),
  batch inserts, deletes (the payload of a tombstoned row is dropped even when the delete's index maintenance is
  deferred) and a reopen. A covered read never answers from a stale entry: every returned position needs a payload entry
  (otherwise the row-reading path decides) and the entry must be the row's current version (the primary-key pointer is
  the witness, and a stale primary-key index — deferred deletes — makes the covered path decline). Everything the covered
  path does not own (non-covered projection, `SELECT *`, `ORDER BY`, non-equality predicate, non-binary collation, a
  definition without `INCLUDE`) falls back to the existing path with identical results. B-tree covered range scans and
  the benchmark are phase 2 of `specs/012-covering-index-payload`. Pinned by `CoveringIndexPayloadTests` (6 cases).
- **Covering index phase 2: a covered range scan on a B-tree index no longer reads the rows (issue #932).** The payload
  moved to one shape for both engine indexes — keyed by the row's storage position, which is what `HashIndex`'s
  `LookupPositions` and the B-tree's `FindRange` both return — and now carries the index's key column and the primary key
  column(s) beside the `INCLUDE` columns, so a `CREATE INDEX … USING BTREE INCLUDE (…)` index covers a range query too:
  `SELECT classification1 FROM t WHERE k BETWEEN 15 AND 35` is answered from the index entries (one covered read, zero
  row reads on the `CoveredIndexReads` / `IndexRowReads` counters), in index order, with `EvaluateWhere` still applied to
  the covered row and the pending-tombstone / current-version guards unchanged. A bare column select list over a range
  predicate (`BETWEEN`, `>=`, `>`, `<=`, `<`) takes the covered path; `ORDER BY`, `DISTINCT`, `SELECT *`, aliases,
  expressions and non-covered columns keep the row-reading path. The payload follows the writes: captured on the B-tree
  insert paths (the column-ordered batch rows build a dictionary only when a B-tree of the table carries a payload),
  attached before the index build, refreshed by an in-place UPDATE (an UPDATE naming an included column is an
  index-touching update) and dropped on DELETE. Measured per the issue's "measure first"
  (`docs/benchmarks/2026-12-26-covering-range/README.md`): 20,000 rows, 200-char payload, 100-row range — control run
  before the change 965.5 µs vs 945.0 µs (0.98×, both shapes read the rows); after the change 515.8–621.4 µs vs
  1040.5–1202.7 µs (**1.68×–2.03×**). Pinned by `CoveringIndexRangeTests` (11 cases).

- **The SQLite oracle generates statement *sequences*, not only single statements (issue #983, outside review §5.2).**
  `SqliteSequenceOracleTests` draws a base table and a seeded sequence of DML, transactions (`BEGIN` / `COMMIT` /
  `ROLLBACK`), DDL and a `REOPEN` step, runs it on live SQLite and on SharpCoreDB on the single-file layout, and
  compares the whole table plus one indexed read after **every** step; a failing sequence is shortened one step at a
  time before it is reported, with its seed (`seed NNNN: …`), so the report is a minimal reproducer. The default run is
  the gate (8 fixed seeds, ~30 s, green); `SQLITE_SEQUENCE_SCOPE=all` widens the same generator to the directory layout
  and the covering-index statement (`CREATE INDEX … USING BTREE INCLUDE (n)`) — the nightly hunt, which is expected to
  keep finding the open review findings (E.12 / #975, E.14 / #976, E.13 / #979) until those are fixed.
  `SQLITE_SEQUENCE_SEED_START`, `SQLITE_SEQUENCE_SEEDS` and `SQLITE_SEQUENCE_FILTER` move the window and re-run one
  seed. The nightly run is `.github/workflows/sequence-oracle-nightly.yml` (gate scope with new seeds, blocking; all
  scopes with new seeds, informational). The sequence generator would have found E.10, E.11, E.12 and E.14 without
  being told where to look — the review's prototype did, in 12 seconds per layout; this is the same generator inside
  the project's own oracle.
- **The SQLite oracle runs its corpus through the ADO.NET provider too, and the outside review's 72 matching cases are
  in the gating corpus (issue #985, outside review §7 recommendation 5).** `08-outside-review-2026-12.json` holds the
  review's 72 cases that already matched SQLite on both layouts (its 7 differing cases stay out until #973–#978 are
  fixed). `SqliteSyntaxOracleTests` runs every case through `SharpCoreDBConnection` as well as through the engine's
  `IDatabase` surface — same setup, same query, same profile, both layouts; the provider's error is compared by its
  innermost message, which is the engine's — and `IsNonQuery` now knows the transaction statements (`BEGIN`, `COMMIT`,
  `ROLLBACK`, `SAVEPOINT`, `RELEASE`), which the provider refuses through a data reader but runs through
  `ExecuteNonQuery`. `FailedStatement_LeavesTheSameStateOnBothEngines` compares the state a refused statement leaves
  (duplicate key, `NOT NULL`, `CHECK`, unique, foreign key, a multi-row insert with one bad row) instead of only the
  happy path. The provider pass runs the review's file, which keeps the gate inside its budget; widening it to every
  file is one line. The ADO.NET provider readme states the coverage. **EF Core is part of it now** (same issue,
  follow-up): `SqliteSyntaxCorpus_MatchesLiveSqliteThroughEfCore` runs every case of the same file through a
  `DbContext` of the EF Core provider — the setup statements through `Database.ExecuteSqlRaw`, the query through the
  provider's own connection, command and data reader, a second implementation of the ADO.NET surface distinct from
  `SharpCoreDB.Data.Provider` — on both layouts against live SQLite, and
  `FailedStatement_LeavesTheSameStateOnBothEngines` runs its refused statement through that `DbContext` as well.
  `SqliteSyntaxCorpus_MatchesLiveSqliteThroughEfCoreLinq` adds the LINQ translation where the corpus applies to the EF
  model: the 71 cases that ask for `SELECT id, a, n FROM t ORDER BY id` over the corpus table
  `t(id INTEGER PRIMARY KEY, a TEXT, n INTEGER)` run their setup through the `DbContext` and answer with a LINQ query
  (`OrderBy` + projection) instead of the SQL text, compared with SQLite's answer to the case's own statement. Not in
  the shared corpus: the wire (`SharpCoreDB.Server`) and linq2db (their own suites).
- **CI runs every test project that ships a package, and the two correctness classes behind the `Performance` trait
  run in the gate (issue #984, outside review §3.1).** The gate ran 6 of the 17 test projects; the other 11 —
  Analytics, CQRS, EventSourcing, Functional, Functional.Dapper, Functional.EntityFrameworkCore, Graph.Advanced,
  HybridSearch, Identity, Projections and Search, 626 test methods over published packages — were never run, and
  `AsyncTests` (the asynchronous API) and `BlockRegistryBatchingTests` carried `[Trait("Category", "Performance")]` at
  class level, so CI's `Category!=Performance` filter excluded them. The eleven test projects are in
  `SharpCoreDB.CI.slnf` and run in the `Build and Test` job with the same filter and TRX output as the six that were
  there; the class-level trait is gone from `AsyncTests` and `BlockRegistryBatchingTests` (the `PerformanceTests`
  collection stays — the 30 genuinely slow tests keep their own trait).

- **CI runs the engine and EF Core suites in a second time zone and culture (issue #987, outside review §7
  recommendation 9).** The gate ran in one time zone and one culture — no test and no workflow set a time zone, and a
  UTC `DateTime` read back through EF Core had just been reported as shifted by the machine's UTC offset. The
  `test-other-locale` job now runs `SharpCoreDB.Tests` and `SharpCoreDB.EntityFrameworkCore.Tests` under
  `TZ=Pacific/Auckland` and `LANG`/`LC_ALL=nl_NL.UTF-8`.

- **The workflow asks for the reference before the fix, and for a session that did not write the change before "done"
  (issue #986, outside review §5.2–§5.3 and §7 recommendations 6 and 7).** The review's appendix-G texts are now the
  repository's own. Both issue templates (`.github/ISSUE_TEMPLATE/bug_report.md`, `feature_request.md`) and the spec
  template (`.specify/templates/spec-template.md`) carry the **acceptance block** — invariants ("what must never
  happen") and reference rows (`# | statement, with the state it runs in | reference result | test name`, the
  reference being live SQLite 3.x, PostgreSQL 18 or SQL Server) — and the **state checklist** that any feature keeping
  state outside the rows (an index, a cache, a counter) answers on both layouts: after `COMMIT` / `ROLLBACK` /
  `ROLLBACK TO` a savepoint, a second transaction after a `ROLLBACK`, a read inside the transaction that wrote it,
  after `CREATE`/`ALTER`/`DROP TABLE` in the same transaction, after close and reopen, and closed or killed inside a
  transaction. A row without a test name is not done, and a test that contradicts a row is a defect in the test. The
  fix rule (`.clinerules/00-bug-fix-duty.md`) carries the **sibling checklist** — the other storage layout, statement
  kinds, providers, protocols, sync and async, other readers of the same state and neighbouring types — answered in the
  commit message with `checked, test X` or `n/a, because …`. The definition of done
  (`.clinerules/40-definition-of-done.md`) puts the **reference comparison beside the Sonar gate** and adds the loop:
  the invariant in the issue before the code, the sequence oracle (`SqliteSequenceOracleTests`, #983) for a minute with
  the feature's statements, and a **fresh session** — given the issue and the public API, not the code — that tries to
  break the invariant before the verdict. The promise ledger's rule (`docs/quality/PROMISE_LEDGER.md`) now asks a proof
  to name the test **method** (`Class.Method`), the method name being the case it would fail on;
  `PromiseLedgerTests` checks the method exists under `tests/`, and P-003 and P-009 — "ACID transactions" — stopped
  reading `Proven` while #969/#970 were open: both are `Partial`, with the covering rollback and reopen cases named.

### Fixed

- **Single-file surface inconsistencies (issue #1061).** Two things a `.scdb` application hit only at runtime.
  First, `information_schema.indexes` reported a single-column primary key under the **key column's name**, so two
  tables whose key column is called `id` both listed an index named `id` — `SELECT index_name, index_type FROM
  information_schema.indexes` answered `id:BTREE | id:BTREE | idx_trips_v:HNSW`, a duplicate for any consumer keyed by
  `index_name` (it was not single-file-only: both layouts answered the same, because the rows come from one reader,
  `IndexCatalog`). The key's own index is now named as PostgreSQL names it — `<table>_pkey` — for a single-column key
  as it already was for a composite one (`plain_pkey`, `trips_pkey`, `idx_trips_v`), on every surface that reads the
  catalogue: `information_schema.indexes`, `information_schema.index_usage`, `information_schema.index_redundancy`,
  `PRAGMA index_usage`, `sys.indexes` / `EXEC sp_helpindex`, gRPC `GetSchema`, the ADO.NET schema collection and
  `GetIndexes` — which also makes `sys.indexes` agree with the `sys.key_constraints` name the T-SQL profile already
  synthesized (`u_pkey`). The primary-key constraint's own name (`PRIMARY_KEY:<table>` / the declared `CONSTRAINT`
  name) is unchanged, the PostgreSQL wire still names a key's index itself, and a table without a declared key still
  reports its hidden storage key. Tests that pinned the old name were updated (`InformationSchemaTests`,
  `IndexUsageAndRedundancyTests`, `IndexPersistenceTests`, `SchemaCollectionsTests`, `CorrelatedDerivedSourceTests`,
  `TsqlIndexCatalogTests`). Second, `ExecuteQueryStruct` and `ExecuteBatchPrepared` threw `NotSupportedException` on
  single-file storage — documented API tiers with no layout qualifier, so the failure showed up only at runtime.
  Both are implemented for the single-file layout: `StructRowQueryEnumerable` now also carries materialised rows
  (`SingleFileStructRows` reads them through the table's own `Select` filter, so the WHERE/`LIMIT`/`OFFSET` semantics
  and the ORDER BY refusal are the directory layout's), and `ExecuteBatchPrepared` classifies the template through the
  same `Database.ClassifyPreparedBatchTemplate` the directory layout reads (same acceptances, same
  `ArgumentException`s), validates every parameter set before the first statement runs, and runs the batch in one
  transaction (`BeginBatchUpdate`/`EndBatchUpdate`, or the caller's when one is open). Pinned by
  `SingleFileSurfaceParityTests` (21 cases, both layouts: the issue's repro with a vector index, catalogue parity row
  for row, `is_primary`, the composite key, the struct point lookup / literal WHERE / full scan / LIMIT / ORDER BY
  refusal, the prepared UPDATE and DELETE batches, the non-parameter template and a missing parameter set refused
  with nothing written). Suites run: core index/schema/metadata/struct/batch classes, **0 failures** (totals in the
  pull request). Not covered: the single-file struct reader materialises one `StructRow` per row instead of walking
  record pages, so the zero-allocation promise of the API belongs to directory storage.
- **`ExecuteBatchSQL` on the single-file layout: `ON CONFLICT … DO UPDATE` is honoured and a mixed batch keeps its
  statement order (issue #1059, defects 1 and 2).** The single-file batch path had never received the fixes the
  directory layout got: `ParseInsertStatement` read the VALUES tuple to the LAST `)`, so
  `VALUES ('d','new4') ON CONFLICT (id) DO UPDATE …` mangled the last value into `new4') ON CONFLICT (id` and dropped
  the conflict clause (the row then hit `UNIQUE constraint failed`); it now accepts exactly one parenthesised tuple
  that ends the statement (`FindValuesTupleEnd`, quote-aware) and lets everything else fall through to the statement
  path, which applies the conflict clause. A batch that mixes inserts, updates and other statements now runs
  statement by statement in caller order inside the same transaction (a `DELETE` after an `INSERT` stays after it) —
  the grouped inserts→updates→deletes executor is only used for a homogeneous batch, the same contract as the
  directory layout. Defect 3 (`INSERT OR REPLACE` of a NULL-holding row hangs) is not reproducible on master —
  it is pinned by a watchdog regression test instead. `ExecuteBatchIssue1059Tests` (16, both layouts) and the
  batch-related classes (402): Failed 0.
- **Vector findings from the 2.3.21 report (issue #1056, findings 2 and 3).** `CREATE VECTOR INDEX` on an empty
  `VECTOR(n)` column now uses the declared dimension instead of the 1536 “OpenAI embedding” fallback (new
  `ITable.GetDeclaredColumnType(string_column)` reads the `CREATE TABLE` declaration, default-implemented so existing
  tables and implementations keep compiling — an index on an empty `VECTOR(3)` column is built for 3 dimensions, so a
  later insert and `ORDER BY vec_distance_*` no longer throws "Query vector has 3 dimensions, index requires 1536").
  `CREATE VECTOR INDEX IF NOT EXISTS name ON t (col) USING …` is accepted as the idempotent form (creates when absent,
  no-op when present). A multi-database host can now register one optimizer per database: the new default-implemented
  `IDatabase.SetVectorQueryOptimizer(IVectorQueryOptimizer?)` installs a scoped optimizer
  (`VectorQueryOptimizer.CreateScoped(database)`) on that database's parser, where the DI-registered optimizer is a
  process-wide singleton. Tests: `VectorIndexEmptyColumnTests`, `CreateVectorIndexIfNotExistsTests`,
  `ScopedVectorOptimizerRegistrationTests` — `SharpCoreDB.VectorSearch.Tests` Total 427, Failed 0. Finding 1
  (`vec_distance_*` in a SELECT list) is already fixed on master by #1034.
- **EF Core provider: complex types (`ComplexProperty`) map to flattened columns — `Address_Street`, `Address_PostalCode`
  (issue #945, spec 014 FR-2).** `entityType.GetProperties()` does not include a complex type's properties, so the
  provider never created, wrote or read their columns (`no such column: c.Address_PostalCode`): every column
  enumeration in the provider (`SharpCoreDBDatabaseCreator`, `SharpCoreDBDatabaseProvider`,
  `SharpCoreDBRelationalDatabase`, `SharpCoreDBModelCustomizer`, `SharpCoreDBTemporalQueryExtensions`) now walks
  `EnumerateFlattenedProperties()` (own properties, then each complex property recursively). A complex type's
  properties answer their bare name from `GetColumnName()`, so two complex properties with a same-named member
  collided (`Address.PostalCode` and `Shipping.PostalCode` both asked for `PostalCode`): the model customizer names
  them `{prefix}_{property}` (`Address_PostalCode`, nested levels joined with `_`), and the DDL asks
  `IsColumnNullable()` so an optional complex property's NOT NULL member still yields a nullable column.
  `ComplexTypeTests` (both layouts, `HasIndex(c => c.Address.PostalCode)`): insert/read round trip, nested comparison,
  `ExecuteUpdate` writing the flattened column, index on a complex-type property in the model and in the generated
  `CreateIndexOperation` SQL — Total 5, Failed 0.
- **API compatibility gate (master CI, Pack NuGet Packages): `IMvccStore.HasOpenTransactionOrSnapshot` no longer
  breaks the published 2.3.20 contract.** #1017 added the member to the public interface abstractly, so `dotnet pack`
  (which validates the package against 2.3.20) failed with `CP0006: Cannot add interface member` on every master push
  since that merge. The member now has a default implementation — the pattern `IDatabase.UserExists` and
  `IStorage.HasBufferedOverwrite` already use — and `MvccStore` overrides it with the real open-transaction check.
- **EF Core provider: a string value that reads like its column's name is no longer answered as NULL (issue #1024).**
  `SharpCoreDBDataReader.ResolveColumnValue` and `GetValue` applied a "the value is really the item text" rule from
  before the engine stopped answering an unevaluated item as its own text: a column `First` holding `"first"` (an
  OrdinalIgnoreCase match with the column name) came back NULL through the provider. That is exactly the shape EF Core 11
  emits for `FirstOrDefault()` per row â€” a correlated scalar subquery in the select list â€” so
  `Authors.Select(a => new { a.Name, First = ctx.Posts.Where(p => p.AuthorId == a.Id).OrderBy(p => p.Id).Select(p => p.Title).FirstOrDefault() })`
  shaped `null` for every row although the engine answered the statement correctly (`ann|first`, `bob|NULL`). The rule is
  gone from both places; pinned by `tests/SharpCoreDB.EntityFrameworkCore.Tests/DataReaderValueTests.cs` (4 pins on
  directory and single-file; with the rule in place 2 of 4 fail).
- **Every schema statement is refused inside an open multi-writer (MVCC) transaction, not only `DROP TABLE` (issue
  #1017, the follow-up of #974).** On the multi-writer layout DDL is exclusive by design (design §5 decision 4) and
  `MvccStore.DropTable` enforced that for one statement; `CREATE TABLE`, `CREATE`/`DROP INDEX`, `CREATE`/`DROP VIEW`
  and `ALTER TABLE` were accepted inside an open MVCC transaction and a `ROLLBACK` left them behind (the DDL transaction
  log keys on the single-writer transaction). `IMvccStore.HasOpenTransactionOrSnapshot` exposes the store's state
  (`_open.Count > 0 || _snapshots.Count > 0`, the same condition `DropTable` checks) and `SqlParser` asks it through
  `EnsureMvccDdlExclusive` before the six statements, answering the wording `DROP TABLE` raises:
  `CREATE INDEX on the MVCC store needs no open transaction or snapshot (DDL is exclusive).` Single-writer databases
  are untouched (the guard is a no-op there). Pinned by `MvccDdlExclusivityTests`: one row per statement on
  `ConcurrencyMode.MultiWriter` (red on master — the six statements were accepted, only `DROP TABLE` was refused) plus
  the same statements accepted once the transaction is closed; canaries `MultiWriterTransactionTests`,
  `MultiWriterProviderTests`, `DdlInTransactionTests`, `DdlIndexViewInTransactionTests` 53/53.

- **A flush that returns no longer leaves a tail write behind the write-behind worker's uncommitted batch (issue #993,
  the intermittent Coverage-job failure of `SingleFileWriteQueueFlushTests`).** `FlushInternalAsync` decided "anything
  left to persist?" — and cleared the pending flag — by reading the queue length and the registry's dirty state without
  the write-batch lock. Between `WriteHeaderAsync` (which takes that lock) and the check, the write-behind worker can
  take the lock, dequeue the tail write and still be mid-write: the queue reads empty, the registry is not dirty yet,
  the flush returned, and the registry snapshot on disk did not name the block the flush was supposed to persist.
  Both decisions now go through `NothingPendingLocked()`, which reads the queue and the dirty count under
  `_writeBatchLock` — the lock the worker holds across dequeue + commit — so the check waits for the in-flight batch
  and then sees its dirty entry, and the flush flushes the registry before returning. `FlushPendingWritesAsync`'s own
  flag clear uses the same check. Pinned by
  `SingleFileWriteQueueFlushTests.AWriteQueuedWhileTheWorkerHoldsADequeuedBatch_IsNotLostByTheFlushThatReturns`: the new
  test seam `SingleFileStorageProvider.WriteBatchDequeuedForTesting` parks the worker between dequeue and commit, and
  `FlushTailForTesting` (now invoked after the header write, right before the pending decision) parks the flush at its
  decision — red on master (the flush returns, the snapshot lacks the block), green with the fix; class +
  `SingleFileBlockChecksumTests` 26/26.

- **The PostgreSQL wire reports a constraint violation and a missing table with PostgreSQL's SQLSTATE instead of
  42601 (issue #980, outside review §1.5).** `BinaryProtocolHandler.ErrorCode` mapped only the busy/locked/conflict
  exceptions and answered every other statement failure with `42601` (syntax error): a duplicate primary key or unique
  key, a `NOT NULL`, `CHECK` or foreign-key violation and a missing table all looked like a typo to the client, so
  retry logic keyed on `23505`/`42P01` never fired. New `PgSqlState.From(Exception)` (Server.Core) walks the
  exception chain: the three existing types keep their codes (`PgTransactionBusyException`/`PgRowLockedException` →
  `55P03`, `MvccWriteConflictException` → `40001`), `SqlSyntaxException` and the default stay `42601`, and the engine's
  constraint wordings map to PostgreSQL 18's values — `UNIQUE constraint failed` / `violates unique constraint` →
  `23505`, `cannot be NULL` → `23502`, `CHECK constraint violation` → `23514`, `violates foreign key constraint` →
  `23503`, `no such table:` / `relation "x" does not exist` / `Table 'x' does not exist` → `42P01`. Every pgwire error
  path that reports a statement failure uses that one function (`ErrorCode(ex)` at the simple, extended and EXPLAIN
  handlers); the dialect startup check keeps `42601` (it is a syntax error in the startup parameter). Pinned by
  `PgWireSqlStateTests` — the seven reference rows through Npgsql on **both** storage layouts, the extended protocol
  with bound parameters, a statement failing inside an explicit transaction (the block rolls back, the session stays
  usable), and the gRPC sibling (still `RpcException`/`Internal` with the constraint message). Red on master: the same
  18 wire checks with the message mapping disabled give `42601` — 16 of 18 failed; after the fix 19/19 green, canaries
  `PgWireAdvisoryLockTests` / `PgWireMvccRowLockTests` / `ErrorHandlingTests` 40/40.
- **`CREATE`/`DROP INDEX` and `CREATE`/`DROP VIEW` inside a transaction are undone by `ROLLBACK` (issue #974 follow-up,
  decision D1).** The DDL transaction log covered `CREATE TABLE`, `DROP TABLE` and `ALTER TABLE … ADD COLUMN`, but an
  index or a view created inside `BEGIN` survived the rollback and a dropped one stayed gone — SQLite undoes those
  too. Both layouts now record the step in `DdlTransactionLog`: `SqlParser` for the directory layout
  (`ExecuteCreateIndex`, `ExecuteDropIndex` — both the SQLite and the T-SQL `ON table` spelling —, `ExecuteCreateView`,
  `ExecuteDropView`), the single-file database for its own index path (`ExecuteCreateIndexInternal`,
  `ExecuteDropIndexInternal`, which also rewrites the table's catalog entry) and its view path (`ExecuteCatalogDdl`
  restores the parser's view registry and the catalog block). A replaced definition (a second `CREATE INDEX` of the same
  name, `DROP_EXISTING = ON`) is restored, not just removed. Pinned by `DdlIndexViewInTransactionTests` (6 cases × both
  layouts, each checked after a reopen: rollback/commit after `CREATE INDEX`, rollback after `DROP INDEX`, rollback/commit
  after `CREATE VIEW`, rollback after `DROP VIEW`): red on master 8 of 12 (the four rollback cases on both layouts),
  green 12/12; canaries `DdlInTransactionTests`, `SavepointFollowupTests`, `ViewPersistenceTests`,
  `CreateUniqueIndexDuplicatesTests` 67/67. Still open on the multi-writer (MVCC) layout, recorded for a follow-up:
  `DROP TABLE` inside an open MVCC transaction is refused ("DDL is exclusive"), while `CREATE INDEX` / `CREATE VIEW`
  there are accepted and not undone by `ROLLBACK`.

- **`ALTER TABLE … ADD COLUMN` after a write in the same transaction no longer loses committed rows (issue #1004).**
  On the directory layout `BEGIN; UPDATE t SET n = 0 WHERE id = 1; ALTER TABLE t ADD COLUMN c INTEGER; COMMIT;` left
  only `(1, 0)` after a reopen (rows 2 and 3 gone), and `DELETE` before the `ALTER` lost row 2 — the transaction
  committed without an error. The ADD COLUMN rewrite swaps in a data file that already carries the transaction's rows
  (the pre-ALTER read is overlay-aware since #975), but the storage transaction buffers — appends, in-place overwrites
  and commit-time tombstones — were laid out against the old file and were re-applied at COMMIT on the new layout, over
  rows they no longer belonged to. `Storage.DiscardTransactionBuffers` (called through
  `Database.DiscardTransactionBuffersAfterRewrite`) drops the buffers and the batch-insert journal of the rewritten
  file, and the indexes are rebuilt from the new file. Pinned by `AlterTableInTransactionTests` (5 cases × both layouts:
  `ALTER`; `INSERT`+`ALTER`; `UPDATE`+`ALTER`; `DELETE`+`ALTER` then `COMMIT`; `INSERT`+`ALTER` then `ROLLBACK`, all
  checked after a reopen); the directory repro gave `1:0` and `3:30` before the fix and matches single file / SQLite
  after; `DdlInTransactionTests` 20/20 and `SavepointFollowupTests` 6/6 still green.
- **A read that cannot decode a record fails the statement instead of returning a shorter or empty row set; a sort
  that throws fails the statement instead of returning rows in insertion order (issue #981, outside review §1.5).**
  On the directory layout the page-based scan (`Table.PageBasedScan.cs`) skipped an undecodable record and returned
  what it had when the scan threw, the parallel scan skipped the same records, `Table.Scanning.cs`'s columnar scan
  dropped them, and `Table.QueryHelpers.cs`'s `ApplyOrdering` answered a failed comparison with the rows unsorted; the
  fixed-width codec (`FixedWidthCodec.DeserializeRow`) turned a truncated record into a row with the columns decoded
  so far. A detected fault had become a wrong answer. Now a record that cannot be decoded throws
  `InvalidDataException` naming the record/table, a failed sort throws `InvalidOperationException` naming the ORDER BY
  column, and the sort comparer of `ApplyOrdering` has an internal test seam (`Table.OrderingComparerOverride`) plus
  `Table.EngineForTests` / `Database.StorageProviderForTests` / `SingleFileDatabase.StorageProviderForTests` to inject
  a corrupt record in a test. Pinned by `SwallowedScanFailureTests` — the four reference rows of the acceptance table:
  `Scan_UndecodableRecord_FailsStatement` (a raw record inserted through the page-based engine: red on master — it
  answered 4 rows, one of them empty), `Scan_UndecodableRecord_FailsStatement_SingleFile` (a flipped byte in the
  table's `table:t:data` block: already refused by the block checksum, now pinned), `OrderBy_ComparisonFails_FailsStatement`
  (red on master: returned the rows in insertion order), `Aggregate_UndecodableRow_FailsStatement` (red on master:
  `SELECT SUM(n)` answered over the shortened row set). Canaries: `AggregateQueryTests` 84/84, FixedWidth / legacy
  migration / StructRowQuery 97/97.
- **The manual, the durability page, the promise ledger and the conformance table now say what the engine does for a
  transaction (issue #982, outside review §4).** `docs/manual/database.md` claimed "Full ACID" and named
  `RecoveryManager` as the crash-recovery suite; no code path of the engine constructs `RecoveryManager` (the class and
  its tests remain, off the recovery path). The section now states what holds on both layouts — one write transaction at
  a time (serializable by construction), the `batch.commit` log as the directory layout's single commit point (#930) and
  the block registry for single-file, `ROLLBACK` restoring the rows **and the indexes** (#972) — and that an interrupted
  transaction is undone by the storage layer's own undo log (directory) and the WAL of block writes (single-file).
  `docs/server/DURABILITY.md` now says explicitly that an uncommitted transaction is not replayed on either layout.
  `docs/quality/PROMISE_LEDGER.md` P-003 and P-009 move from `Proven` to `Partial`, name the newly pinning tests
  (`DdlInTransactionTests`, `SavepointFollowupTests`, `TransactionReadYourWritesTests`,
  `TransactionCrashAtomicityTests.ReplayCommitLog_FinishesTheCommitTheKillInterrupted`) and say what is not pinned yet
  (`CREATE`/`DROP INDEX` and `CREATE`/`DROP VIEW` inside a transaction — the #974 follow-ups — and the multi-writer MVCC
  layout). `CONFORMANCE.md` row E lists those open follow-ups and the pinning classes. `PromiseLedgerTests` 2/2 green.
- **A comparison written without spaces (`WHERE n<20`) is evaluated on the directory layout (issue #1003).** The
  whitespace splitter kept `n<20` as one token, so the operator was invisible and the truth test read the whole token
  as a column name: `WHERE n<20` matched no row without an error (`n<20`, `t.n<20`, `n<20 AND id>0`, `n<20 OR id=3` all
  gave 0 while `n < 20` gave 1), `WHERE NOT n<20` matched every row, `UPDATE … WHERE n<20` changed nothing and
  `DELETE … WHERE n<@p` deleted nothing. `SqlWhereEvaluator.Matches` now routes a single-token comparison — and `NOT`
  before one — to the compiled predicate (`SqlScalarExpression.TryEvaluateAnyCondition`; there is no whitespace to key
  the gate on), keeps SQL three-valued logic for `NOT`, and refuses a token that cannot be compiled
  (`WHERE predicate is not supported: …`) instead of matching nothing or everything — the rule of #977. Pinned by
  `WhereWithoutSpacesTests` (28 predicate rows across both layouts: `< > >= <= <> != =`, `t.n`, `"n"`, `AND`, `OR`,
  parentheses, `NOT`; SELECT/UPDATE/DELETE; parameter in DELETE; unknown text refused), and the #977/#973/#976 canaries
  (86/86 green). Red on master `a7c21ea7`, directory: `n<20` → 0, `NOT n<20` → 3, `UPDATE` → 0,
  `DELETE n<@p` → 0; after the fix all match single file and SQLite.
- **DDL joins the transaction on both storage layouts (issue #974, outside review E.3 — owner decision D1, SQLite
  behaviour).** A `CREATE TABLE`, `DROP TABLE` or `ALTER TABLE … ADD COLUMN` inside `BEGIN` used to half-apply: the
  directory layout rolled the rows back and left the DDL in place (`BEGIN; DROP TABLE t; ROLLBACK` lost the table,
  `BEGIN; CREATE TABLE u …; ROLLBACK` kept it), and the single-file layout did the same — #969 only stopped
  `COMMIT`/`ROLLBACK` from failing. New `DdlTransactionLog` (one per database, like `SqlSavepointManager`) records an
  undo action — and, where the work must wait for the commit point, a commit action — for every DDL statement of the
  open transaction; `ROLLBACK` runs them newest first, `COMMIT` runs the commit actions, `ROLLBACK TO SAVEPOINT`
  unwinds to the mark the savepoint took. `CREATE TABLE` in a transaction is removed again on rollback (catalogue,
  object, data file); `DROP TABLE` leaves the catalogue at once, as SQLite reports it, while its object and file live
  until `COMMIT` and a rollback puts the table back with its rows; `ALTER TABLE … ADD COLUMN` is undone by dropping the
  column again and rewriting the records to the old layout (directory: `DropColumn` + `RewriteRecordsForSchemaChange`;
  single file: `DropColumn` + persisted schema). Pinned by `DdlInTransactionTests` (8 cases × both layouts: rollback
  after DROP TABLE restores the table and its rows, rollback after CREATE TABLE removes it, commit keeps it after a
  reopen, rollback after ALTER TABLE removes the column, commit after DROP TABLE removes the table after a reopen,
  `ROLLBACK TO SAVEPOINT` undoes DDL after the savepoint, CREATE + ALTER + DROP in one transaction, a second
  transaction after the rollback); **red proof 11 of 16 failed before the fix, 16/16 green after**; the #969 case that
  pinned the old behaviour (a rolled-back table staying as an empty table) is updated to D1. `CONFORMANCE.md` row E and
  `docs/manual/database.md` §3.2 state the rule. The ALTER undo restores the pre-ALTER data-file bytes instead of
  rewriting rows, so the transaction's own uncommitted `UPDATE`/`DELETE` is not baked into the file — the regression
  the reporter measured on #975 after #1001 (`UPDATE t SET n = 0 WHERE id = 1; ALTER TABLE t ADD COLUMN c INTEGER;
  ROLLBACK` left `(1, 0)`) — and the `ROLLBACK` path rebuilds the primary-key B-tree after the storage rollback
  (`RebuildPrimaryKeyIndexAfterRollback`), so a scan sees the restored rows again — pinned by the two
  `Rollback_AfterAlterTableWithUncommitted…` cases in `DdlInTransactionTests` (10 cases × both layouts, 20/20). Canaries
  `Savepoint|RollbackDurability|CreateTableInTransaction|TransactionCrashAtomicity|DropTable|AlterTable|CreateTable|
  DdlInTransactionTests` 357/357.
- **`ROLLBACK TO SAVEPOINT` on the directory layout also undoes what a read had already flushed, frees the key and
  refreshes a covering index (issue #995, the three follow-up cases the reporter found).** After the first fix (the
  provider no longer flushes per statement) three directory cases still differed from SQLite: (1) a read inside the
  transaction (`SELECT n FROM t WHERE id = 9` or `COUNT(*)`) between the insert and the `ROLLBACK TO` brought the
  problem back — a read flushes the write-behind appends to the file, the savepoint snapshot (the transaction buffers)
  no longer held the row, and the following `COMMIT` wrote it; (2) the primary key of the rolled-back row stayed
  reserved (`UNIQUE constraint failed` on re-insert); (3) a covering B-tree index
  (`CREATE INDEX … USING BTREE INCLUDE (n)`) answered with the rolled-back value. A directory savepoint now also
  captures each table data file's length: restoring it truncates a file a read had grown, then rebuilds the table's
  indexes — the primary-key B-tree (`RebuildPrimaryKeyIndexFromDisk`), the named B-trees with their covering payloads
  and the loaded hash indexes (the rebuild the full `ROLLBACK` runs) — and forgets the batch-insert records of the rows
  that reached the file after the savepoint. Pinned by `SavepointFollowupTests` (3 cases × both layouts: read then
  `ROLLBACK TO` after a reopen, re-insert the key, covering index before and after a reopen); **red proof 3 of 6 failed
  before the fix** (the three directory cases; single file was correct and is pinned); canaries
  `Savepoint|RollbackDurability|AnsiPhase5|IndexRollback|TransactionCrashAtomicity` 65/65.
- **GraphRAG declares a real HNSW vector index again (issue #984).** `VectorSearchIntegration.CreateEmbeddingTableAsync`
  built its index with `CREATE INDEX … WITH (index_type='hnsw', m=16, ef_construction=200)` — a spelling the engine
  never honoured (the options were dropped in silence and a plain index was registered on the `VECTOR` column). The
  unknown-option refusal of #934 turned that into an `InvalidOperationException`, which the `Graph.Advanced` suite
  (CI never ran it before this issue) reported as 11 failures. The table now declares its index with the supported
  `CREATE VECTOR INDEX … USING HNSW` (docs/Vectors), whose defaults are `M=16` and `ef_construction=200` — the values
  that statement always meant. `SharpCoreDB.Graph.Advanced.Tests` is 54/54 green.
- **A `ROLLBACK TO SAVEPOINT` through the ADO.NET provider removes the rows inserted after the savepoint again (issue
  #995).** `SharpCoreDBCommand.ExecuteNonQuery` (and its async form) flushed the database after every
  `INSERT`/`UPDATE`/`DELETE` — also inside an open transaction. On the directory layout a transaction is write-behind and
  its savepoint snapshots the transaction buffers (`SqlSavepointManager` → `Storage.CaptureTransactionSavepoint`), so a
  row the per-statement flush had already drained from those buffers survived the `ROLLBACK TO SAVEPOINT` and was
  written by the following `COMMIT`; the single-file layout was correct (its savepoint snapshots the rows). The
  provider now skips the per-statement flush while `IsBatchUpdateActive`: `COMMIT` and `ROLLBACK` flush through
  `EndBatchUpdate` / `CancelBatchUpdate`, so an acknowledged write is durable at commit and an uncommitted one is not
  durable before it. Pinned by `SavepointProviderRollbackTests` (4 cases: insert and update after the savepoint, both
  layouts; the directory-insert case was red before the fix with 30 instead of 10).
- **`ORDER BY` is honoured when an index answers the `WHERE` (issue #976, outside review E.14).** On the directory
  layout `SELECT id FROM t WHERE n = 7 ORDER BY id` with an index on `n` came back in insertion order (9, 5) while the
  same statement without the index, or with two columns in the select list (`SELECT id, a …`), came back sorted (5, 9):
  the `SimpleSelectPlan` fast path (one bare column or `*`, `WHERE col = value`, optional `ORDER BY`/`LIMIT`/`OFFSET`)
  answered through the indexed point lookup, which applies `LIMIT`/`OFFSET` but never the plan's ordering, and its
  `WHERE`-string fallback sorted with the machine's culture instead of SQLite's comparison. A plan with an `ORDER BY`
  now goes to the general path (which sorts with `SqlOrderBy.Sort`: BINARY text, numeric compare, NULLs first
  ascending), so the order no longer depends on whether an index exists or how many columns are selected. The
  `ExecuteQueryStruct` reader — which has no ordering and dropped it the same way — refuses an `ORDER BY` plan with
  `NotSupportedException` (its documented contract). Pinned by `OrderByWithIndexTests` (9 cases × both layouts:
  one/two columns, `DESC`, `LIMIT`, without an index, index created after the rows, updated indexed column, text
  BINARY order, after reopen) and `StructRowQueryTests.ExecuteQueryStruct_OrderBy_ThrowsNotSupported`; the single-file
  layout was correct and is pinned. `FullyQualifiedName~StructRow|~OrderBy|~SimpleSelect` 141/141,
  `~ParserAudit9|~CompiledQuery` 32/32.
- **A transaction reads its own `UPDATE` and `DELETE` in a scan, an aggregate and a point lookup alike (issue #975,
  outside review E.12).** On the directory layout a transaction is write-behind: an in-place `UPDATE` is held as a
  sealed overwrite and a `DELETE` as a commit-time tombstone, while the table file still holds the old record. The point
  lookup (`Storage.ReadBytesFrom`) overlaid both, but the record walk the scan and the aggregate read
  (`Storage.ReadAllRecords`, and the plaintext module of `ReadBytesWithRecordOffsets`) only merged buffered appends — so
  inside one transaction `BEGIN; UPDATE t SET n=0 WHERE id=1` returned `0` from `SELECT n FROM t WHERE id=1` and `10`
  from `SELECT n FROM t ORDER BY id` / `SUM(n)`, and a deleted row was still counted and still found by a point lookup.
  `ReadAllRecords` now skips tombstoned records and substitutes the buffered overwrite payload, `ReadBytesFrom` returns
  nothing for a pending tombstone, `ReadBufferedAppends` skips a row appended and deleted in the same transaction, and
  `ReadBytesWithRecordOffsets` re-packs the record walk (physical offsets preserved, so the stale-row check still holds)
  when the file has buffered changes — the raw read stays the fast path when it has none. Pinned by
  `TransactionReadYourWritesTests` (10 cases × both layouts: own UPDATE seen by point read / scan / aggregate / an index
  `WHERE`; own DELETE removed from scan, count and point read; own INSERT; after ROLLBACK, after `ROLLBACK TO SAVEPOINT`,
  a second transaction, after COMMIT and reopen); **red proof 6 of 20 failed before the fix, 20/20 green after**; the
  single-file layout was correct and is pinned. Canaries `Savepoint|RollbackDurability|CreateTableInTransaction|
  TransactionCrashAtomicity` 60/60, `AtRestScan|AppendUpdate|BatchUpdate|Compaction|Durab|CommitLog` 61/61,
  `Update|Delete` 665/665.
- **`CREATE UNIQUE INDEX` refuses to build over rows that already violate the key, on the directory layout too (issue
  #978, outside review E.5).** With rows `(1,'x',10)` and `(2,'x',20)` the directory layout accepted
  `CREATE UNIQUE INDEX ux ON t(a)` and left a "unique" index holding two rows with the same key — a declared constraint
  that was not enforced, created by a statement that reported success; the single-file layout and SQLite refuse it
  (`UNIQUE constraint failed: t.a`). The single-file path validated through `SingleFileTable.VerifyUniqueIndexCanBeCreated`
  before recording the definition; the directory `ExecuteCreateIndex` did not.
  `Table.VerifyUniqueIndexCanBeCreated` is the directory twin — it walks the table's rows and builds each key with the
  shared `CompositeKey` (collation-aware, composite keys included, a NULL in any key column never conflicts, as in
  SQLite) — and `ExecuteCreateIndex` calls it before the index is registered, so a refused statement leaves no index in
  the catalogue and none after a reopen. Pinned by `CreateUniqueIndexDuplicatesTests` (6 cases × both layouts: unique
  over existing duplicates, composite over existing duplicates, composite over distinct pairs succeeding and then
  refusing a duplicate `INSERT`, duplicate `INSERT` and `UPDATE` after a successful unique index, no index left behind
  after the refusal on the open connection and after a reopen); **red proof 3 of 12 failed before the fix, 12/12 green
  after**; canaries `Unique|CreateIndex|IndexDefinition|CompositeIndex` 193/193 (1 pre-existing skip).
- **A statement that stops in the middle is refused instead of half-executed (issue #977, outside review E.4).**
  `DELETE FROM t WHERE n > 15 AND` was accepted on both layouts and answered two different things — the directory layout
  deleted rows 2 and 3, a single file deleted nothing — where SQLite reports `incomplete input` and touches no row: the
  token evaluators split the predicate on `AND`/`OR` into an empty operand, which read as "match everything" in one and
  "match nothing" in the other. The predicate is now syntax-checked before any statement runs
  (`SqlPredicateSyntax.ThrowIfIncomplete`, called from the `DELETE`, `UPDATE`, `SELECT`, `COUNT(*)` and aggregate paths):
  unbalanced parentheses (`WHERE (n > 15`, `WHERE n IN (15,`, an unclosed quote) and a trailing operator or keyword
  (`AND`, `OR`, `NOT`, `LIKE`, `IN`, `IS`, `BETWEEN`, `=`, `>`, `<`, `+`, `-`, `,`, …; a trailing dot on a number stays
  SQLite's own `1.` literal) raise `incomplete input: … (position N)` on both layouts and change no row. Pinned by
  `DanglingPredicateSyntaxTests` (7 cases × both layouts: dangling `AND` in `DELETE` and `UPDATE`, dangling `OR` in
  `SELECT`, unbalanced parenthesis, dangling operator, `IN (15,`, and a complete `AND` predicate that still runs);
  **red proof 12 of 14 failed before the fix, 14/14 green after**; canaries `SqliteSyntaxOracleTests|SqlWhere|
  ParserAudit|Case` 387/387.
- **A `CASE` expression in the `WHERE` of an `UPDATE` / `DELETE` matches the rows the `SELECT` matches (issue #973,
  outside review E.2).** On both layouts `DELETE FROM t WHERE CASE WHEN n > 15 THEN 1 ELSE 0 END = 1` and the `UPDATE`
  with the same predicate reported success with 0 rows affected while `SELECT … WHERE` the same predicate returned
  rows 2 and 3. Two defects in the shared condition evaluator behind `SqlWhereEvaluator` (directory) and
  `SingleFileTable.EvaluateCondition` (single file): the lexical gate in front of the compiled evaluator
  (`SqlScalarExpression.MayBeComputedCondition`) had no `CASE` word, so the predicate was left to the token readers,
  which took `CASE` for a column name and matched nothing; and the compiler found the `>` inside the CASE as the
  condition's top-level operator (it could also split on an `AND`/`OR` inside the CASE), so it did not compile even when
  claimed. `CASE` is now in the gate, and `SkipCaseExpression` — quotes skipped, nested CASEs counted — is used by
  `FindTopLevelSymbolOperator`, `FindTopLevelKeyword` and `SqlInPredicate.SplitTopLevelLogical`. The bare truth-test
  form `WHERE CASE … END` compiles too. Pinned by `CaseInDmlPredicateTests` (9 cases × both layouts: `DELETE`/`UPDATE`
  with CASE, the `SELECT` reference, `CHANGES()`, `AND` inside the CASE, a nested CASE, with an index on the predicate
  column, inside a transaction with `ROLLBACK`, after reopen); **red proof 16 of 18 failed before the fix, 18/18
  green after**; canaries `SqlWhere|SqlScalar|ParserAudit|Case` 383/383.
- **A `CREATE TABLE` inside a single-file transaction no longer breaks the transaction (issue #969, outside review
  E.10).** On 2.3.21 `BEGIN; CREATE TABLE u (id INTEGER PRIMARY KEY); ROLLBACK` failed with `Table u is not in a
  transaction` (and with `COMMIT` as `Table t is not in a transaction`): the table created inside the transaction had no
  snapshot, its `CommitTransaction`/`RollbackTransaction` threw, the loop stopped, the storage transaction stayed open
  and the writes that came after it — which reported success — were undone by the next open's replay of that still-open
  transaction (`SELECT SUM(n) FROM t` read 10 instead of 27). The single-file `CREATE TABLE` path now calls
  `BeginTransaction()` on the new table when a batch update is active, so it takes part in the commit/rollback like
  every table that existed at `BEGIN`; the commit/rollback loops skip a table that is not in the transaction
  (`SingleFileTable.IsInTransaction`) instead of throwing, and `_isBatchUpdateActive` is cleared in a `finally` so the
  connection is out of the transaction whatever happens. Pinned by `CreateTableInTransactionTests` (4 cases: the
  `ROLLBACK` and the `COMMIT` sequence on both layouts, with the reopen; the two single-file cases failed before with
  the reviewer's own messages, the directory cases already passed).
- **A single-file `ROLLBACK` leaves a file the next open can read (issue #970, outside review E.11).** The review
  measured two sequences 10 of 10 times on 2.3.21: `BEGIN; UPDATE; ROLLBACK;` followed by a process kill, and
  `BEGIN; UPDATE; ROLLBACK;` followed by a second transaction in which the connection is closed (no crash at all). The
  next open failed with `Checksum mismatch for block 'table:t:data'`: `ROLLBACK` returned while the restored rows were
  still in the write-behind queue, the undo log was dropped at that point, and the undo capture had stopped before the
  restore wrote (and flushed) its data pages, the block registry and the header — so the log's pre-images and the file
  on disk no longer described one state. `CancelBatchUpdate` (and the failed-commit path) now flush the restored state
  to the OS through `SingleFileStorageProvider.FlushRolledBackState` **before** the undo log is discarded, and the undo
  log keeps capturing every page written until it is cleared or a new transaction begins (`RollbackTransaction` keeps
  stopping capture for the page-based adapter; the database paths call the new `RollbackTransactionKeepingUndoCapture`).
  A connection closed inside a transaction leaves the log for the next open, and that replay now restores data pages
  and registry as one consistent state. Pinned by `RollbackDurabilityTests` (2 cases, both red before the fix with the
  reviewer's own message: the kill case by copying the files at the moment the rollback returned, and the
  closed-inside-the-next-transaction case).
- **A covering index answers with the restored value after `ROLLBACK` (issues #979 and #972, outside review E.13 and
  E.1).** On directory storage the in-memory index state was maintained from the rows a transaction wrote and never
  rebuilt on rollback: `CREATE INDEX ix ON t(a) USING BTREE INCLUDE (n)`, `BEGIN; UPDATE t SET n = 0 WHERE id = 1;
  ROLLBACK;` followed by the covered read `SELECT n FROM t WHERE a BETWEEN …` answered `0` instead of `10` until the
  database was reopened (the hash covering index answered the same way), and the plain index of E.1 kept the rolled-back
  key — `CREATE INDEX ix ON t(a)`, `UPDATE t SET a = 'chg' WHERE id = 1`, `ROLLBACK`, then `SELECT id FROM t WHERE a =
  'x'` answered no rows. `CancelBatchUpdate` and `RollbackStorageTransaction` now call
  `Table.RebuildIndexesAfterRollback`, which drops the B-trees and their covering payloads and the loaded hash indexes
  and rebuilds them from the storage engine the rollback just restored — the same build `CREATE INDEX` runs. Pinned by
  `tests/SharpCoreDB.Tests/Schema/CoveringIndexRollbackTests.cs` (B-tree range read and hash point lookup, inside the
  transaction and after the rollback, plus a reopen; **red proof 2/2 before**) and
  `tests/SharpCoreDB.Tests/Schema/IndexRollbackTests.cs` (E.1's script on a hash and a B-tree index, an indexed read
  against a scan, a rolled-back DELETE and a reopen; **red proof 3/5 before, 5/5 after**).
- **A filtered index (`CREATE [UNIQUE] INDEX … WHERE <pred>`) is refused instead of being created unfiltered
  (issue #936).** `CreateIndexInclude` read `USING` and `INCLUDE` after the key column list and stopped at the first
  other token, so a `WHERE` clause was dropped in silence: `CREATE UNIQUE INDEX ux ON users(email) WHERE email IS NOT
  NULL` registered an unfiltered unique index and then rejected rows the predicate excludes (two NULL emails could not
  coexist), and `PRAGMA index_list` reported `partial = 1` for an index that was not partial. The statement now fails
  on both storage layouts and under every dialect profile with `Filtered indexes are not supported: index '…' was
  declared with WHERE; drop the WHERE clause or create the index over all rows.`, and nothing is registered (after a
  reopen too). The shared trailing-clause reader keeps accepting `USING`/`INCLUDE` beside it, and `PRAGMA index_list`
  now reports `partial = 0` for every index — a definition that still carries a `WHERE` from before the refusal is
  loaded from the catalogue but its filter is not honoured, so claiming a partial index described one that does not
  exist. Pinned by `FilteredIndexRefusalTests` (15 cases: the three layouts, the three dialect profiles, the reopen,
  the legacy-definition `partial = 0` row, and a guard that an unfiltered index with `INCLUDE` still works); the
  schema-introspection corpus lost the row that asserted the `partial = 1` report for such an index. Filtered-index
  support itself is the second half of #936 (owner decision): `PersistedIndexDto.FilterExpression`, filter-aware index
  maintenance and `sys.indexes.has_filter`/`filter_definition`.

## [2.3.21] - 2026-12-26

### Added

- **SQL Server's covering-index DDL is accepted: `CREATE [UNIQUE] [NON]CLUSTERED INDEX … ON t (c) [USING BTREE|HASH] INCLUDE (c, …)` (issue #931).** `NONCLUSTERED` is what every SharpCoreDB index is, so the keyword is accepted (it used to fail with `Unsupported SQL statement: CREATE NONCLUSTERED`); `CLUSTERED` is refused with its own message — the declared primary key is the table's one ordered index — instead of `Unsupported SQL statement: CREATE CLUSTERED`. The `INCLUDE (...)` list is parsed on both storage layouts (the single-file DDL path handed the statement to the parser and the index definition never reached the catalog, so it was gone after a reopen), validated — every name must be a visible column of the table, may not repeat a key column and may not be listed twice — and stored with the definition (`PersistedIndexDto.IncludedColumns`), so it survives a reopen on all three layouts — and a logical copy (backup, password change, conversion, directory-to-single-file migration) rebuilds the index statement from the definition with the `INCLUDE` list included. `information_schema.indexes` gains an `included_columns` column with the comma-joined names in their declared spelling (`NULL` when the index has none). A `USING BTREE` written after `INCLUDE` is read now: before, the method was only looked for right after the column list, so the index silently became a hash index. The included columns are catalogue metadata only — the engine's indexes still store the key and a row position, so no query is answered from the list yet (issue #932). Pinned by `CreateIndexIncludeClauseTests`, and both layouts read the clause through one reader (`Services/CreateIndexInclude.cs`), like `USING` already did through `CreateIndexMethod`.

### Fixed

- **A process kill during a transaction no longer destroys or half-applies data (issue #930).** Single-file: the pre-transaction image is no longer a whole-file copy written under its final name — a kill during that copy left a fragment there and the next open copied the fragment over the good database ("no such table: acc" after 3 to 6 runs of the report's loop). `BeginTransaction` now opens a page-level undo log (`<db>.scdb.txn.bak`): one entry per page the transaction changes, each flushed to the OS *before* the write it protects, with a header carrying the file's old length and a CRC per entry. A kill can only leave the last entry short, and that entry describes a write that never ran; the restore replays the entries, truncates back to the old length and never touches a page the transaction did not change. Only the pages that actually differ are logged, so a one-row transaction no longer pays for a copy of the whole database (the report measured 27.7 ms per 6 MB transaction against 5.7 ms before; 87 MB went from 144 ms to 404 ms). The log file itself is opened once per database handle and reused: every transaction truncates it to its header at `BeginTransaction` and to nothing at commit (or after a completed rollback), instead of creating a file and deleting it again — that pair was a fixed cost per transaction (6.3 ms here for a 65 KB log; the reporter's 6 MB run spent ~22 ms on it). While the database is open the log file exists (empty between transactions); a cleanly closed database leaves none behind, and an empty one left by a kill is removed by the next open without restoring anything. A 2.3.20 whole-file image left by an older process is still restored, but only after the restored file has been verified block by block (every block its registry names inside the file, matching the SHA-256 it was written with) — the reporter's follow-up killed 2.3.20 while it wrote that image and found that a valid header proves nothing, so the database is now renamed aside instead of overwritten, an incomplete image is rolled back and the same open retries on the original database, and the copy aside is dropped only once the restored file checks out. Anyone still on 2.3.20 with a `.txn.bak` beside a database should copy both files and open it with 2.3.19 or a release that carries this fix. Directory: the storage commit and the deletion of `batch.undo` were two steps, so a kill in between tombstoned the inserts of a transaction that had committed (the report's "counter 17, log rows 16"). The commit now has one point: `batch.commit` holds the whole write set (appends, in-place overwrites, tombstone markers) with an end marker, and the marker is what decides — present, the next open replays every entry (idempotent, byte-exact) and deletes the journal instead of replaying it; absent, the record files were never touched and the journal rolls the transaction back. Pinned by `TransactionCrashAtomicityTests`, whose two data-loss cases fail on the 2.3.20 logic and pass now, and by `RandomKillLoopTests` — the reporter's own loop (a random kill 100–600 ms in, four times per layout, the invariant and "committed work never goes backwards" checked after every reopen) now in the default CI filter. 2.3.20 was unlisted on NuGet.org while the fix ships.

- **A grouped query's ORDER BY reads `NULLS FIRST|LAST` and `COLLATE` (found by the seeded SQLite oracle).** `SELECT a, count(*) FROM t GROUP BY a ORDER BY a NULLS LAST` threw `ORDER BY term is not supported: a NULLS LAST` and `ORDER BY b COLLATE NOCASE` failed the same way on both layouts, while `ORDER BY a DESC` placed NULLs first instead of last: the aggregate query's ORDER BY key parser read only `ASC|DESC` and the comparer always sorted NULLs first. The key parser now strips SQLite's key suffixes (`COLLATE name`, `ASC|DESC`, `NULLS FIRST|LAST`) and orders with `AggregateValues.OrderComparer` — collation aware, with the NULL placement independent of the key's direction. Pinned by `SqlAggregateOrderByTests` (8 statements on both layouts, each expected answer taken from live SQLite) and by `SqliteGeneratedOracleTests` seed 1, the first case the generator produced.

## [2.3.20] - 2026-12-25

### Added

- **Multi-writer transactions run on the MVCC store for every embedded entry point (issue #927).** `BeginBatchUpdate` / `EndBatchUpdate` / `CancelBatchUpdate` route to `IMvccStore.Begin/Commit/Rollback` when `ConcurrencyMode == MultiWriter`, and the `Database` wraps every executed statement in `MvccContext.Use(transaction)`. The ADO.NET connection owns its own MVCC handle (`BeginTransaction()` and SQL `BEGIN/COMMIT/ROLLBACK` both run on it), so a second connection never joins it and closing a connection with an open transaction rolls it back. Pinned by `MultiWriterTransactionTests`.
- **The EF Core provider carries `ConcurrencyMode` and real transactions on a multi-writer database (issue #929).** `BuildDatabaseConfig()` maps the connection string's `ConcurrencyMode` (it was parsed and dropped before), the EF connection owns its MVCC transaction, and `SaveChanges` runs in the connection's MVCC scope. Pinned by `MultiWriterEfCoreTests`.
- **SingleWriter to MultiWriter conversion (issue #926 follow-up).** `DatabaseFactory.ConvertToMultiWriter(dbPath, masterPassword)` copies schema and rows through the logical copy into a fresh multi-writer directory and swaps it in for the original; a failed conversion leaves the original untouched. Pinned by `MultiWriterConversionTests`.
- **Crash atomicity for uncommitted transactions (issue #928).** Directory layout: a `batch.undo` journal names every inserted row (data file | storage position), flushed to the OS as it is inserted, tombstoned before `Load()` on open, deleted on commit or a completed rollback. Single-file: `BeginTransaction` writes the pre-transaction image `<db>.scdb.txn.bak`, `OpenLocked` restores it before reading the header, registry or free-space map, and commit (after the flush) or a completed rollback discards it. Pinned by `UncommittedTransactionKillTests`, including a real child process killed inside a transaction on both layouts in the default CI filter.

### Fixed

- **A single-writer directory opened as MultiWriter is refused instead of wiping the database (issue #926).** The refusal comes before `mvcc.layout` is written and before `Load`/`SaveMetadata` rewrite the descriptors; the original still opens as SingleWriter with its rows.
- **The single-file flush tail persists a registry that turned dirty again (issue #921 follow-up).** The re-drain loop of `FlushInternalAsync` now flushes the registry too, closing the window the pin test caught under parallel load.
## [2.3.19] - 2026-12-25

### Added

- **The ADO.NET provider can open a multi-writer database (requirement R-CW, issue #917).** `ConcurrencyMode` was
  reachable only through `DatabaseConfig` (and the server's own configuration), so a tool that opens databases through
  `SharpCoreDB.Data.Provider` could not select the opt-in mode: its connection opened the directory as SingleWriter,
  which reads the single-writer record files a multi-writer table does not have. `SharpCoreDBConnectionStringBuilder`
  gains a `ConcurrencyMode` option (`SingleWriter` (default; aliases single, default) or `MultiWriter` (alias multi);
  an unknown value throws `ArgumentException`), `SharpCoreDBConnection` passes it into `DatabaseConfig.ConcurrencyMode`
  (also exposed as `SharpCoreDBConnection.ConcurrencyMode`) and the pool key (both `SharedDatabasePool` and the legacy
  `DatabasePool`) distinguishes the modes so a single-writer and a multi-writer handle of one path never share an
  instance. A `.scdb` path with `ConcurrencyMode=MultiWriter` is refused by the engine with its existing
  `NotSupportedException` (directory layout only): `DatabaseFactory.CreateSingleFileDatabase` now carries the
  refusal the `Database` constructor has, instead of returning a `SingleFileDatabase` that silently ignored the
  mode. Pinned by `MultiWriterProviderTests` (builder parsing, directory open on the MVCC store with a reopen,
  single-file refusal).
- **A multi-writer database records its layout, and a single-writer open of one is refused (requirement R-CW, phase 4
  readiness).** The mode was a config choice only: a single-writer open of a multi-writer directory loaded the table
  descriptors, found no record files (a multi-writer table has none) and reported an empty database — a silent "no
  data". `Database.EnsureConcurrencyLayout` now writes `mvcc.layout` into a multi-writer database's directory and
  refuses a single-writer open of a directory that holds that marker (or the store's `mvcc.log`, for a directory from
  before the marker) with an `InvalidOperationException` naming `ConcurrencyMode.MultiWriter`. Pinned by
  `MvccDatabaseTests` (`AMultiWriterDatabase_RecordsItsLayout_AndASingleWriterOpenOfItIsRefused`,
  `ADirectoryWithTheMvccLogOnly_IsRefusedAsSingleWriterToo`,
  `ASingleWriterDatabase_IsNotRefused_AndGetsNoLayoutMarker`); the remaining phase-4 gaps are listed in
  `docs/storage/MVCC_ENGINE_DESIGN.md` §6.

### Fixed

- **A single-file flush that races a queued write no longer leaves that write behind (issue #921).** The #921 report
  was a `singlefile-legacy-json` reopen where an `UPDATE t SET tag = ''` came back as the old `'c3'`, only under the
  instrumented coverage run. Reading the write queue for it turned up an ordering hazard: `WriteBlockAsync` raised
  `_hasPendingWrites` **before** the operation was queued, so a flush that ran in between saw an empty queue, cleared
  the flag, and the operation that landed right after it sat in the queue with the flag down — the next `FlushAsync()`
  (and `ForceFlushAsync()`) early-returned on "nothing pending", the registry was never persisted with the new block
  offset, and a reopen read the previous block. The flag is now raised after the enqueue, and `FlushInternalAsync` only
  clears it when the queue is empty and the registry holds nothing dirty, re-draining (bounded) anything that arrived
  while it ran. Pinned in a fixed order by
  `SingleFileWriteQueueFlushTests.AWriteQueuedWhileAFlushIsInItsTail_IsPersistedByThatFlush` — an internal
  `FlushTailForTesting` seam suspends the flush after its queue is drained and before the pending flag is decided, a
  write is queued there, and the flush that returns must have persisted it (the file's registry names the block and a
  reopened provider reads it). The test is red on the pre-fix logic (4/4 runs, on exactly that assertion) and green with
  the fix (3/3); the racing guard
  `SingleFileWriteQueueFlushTests.FlushesRacingConcurrentWrites_LeaveNoQueuedWriteBehind` (four writers and a flusher,
  then one flush and a reopen that must read every writer's last value) stays beside it. The CI `Coverage (net11.0)`
  job — the reporter's case — has been green on the commits that carry the fix.

## [2.3.18] - 2026-12-25

### Added

- **MVCC phase 2b-2, slice 8: the store's log *is* the WAL for a multi-writer database (requirement R-CW, issue #917).**
  `UseGroupCommitWal` no longer opens a `GroupCommitWAL` when `ConcurrencyMode == MultiWriter`: `<db>/mvcc.log` already
  writes each commit's write set and a commit record carrying the transaction id and the commit LSN, checksummed and
  flushed to disk before the commit is acknowledged, and recovery replays exactly that log (restoring the watermark, the
  next transaction id and the next LSN). A second WAL would only hold records no durability depends on and that nothing
  replays. The WAL's identity is on the public contract — `IMvccTransaction.Id`, `IMvccTransaction.SnapshotLsn`,
  `IMvccSnapshot.SnapshotLsn`, `IMvccStore.LastCommitLsn`. Pinned by
  `MvccStoreTests.TheLogIsTheWal_EveryCommitCarriesItsTransactionIdAndCommitLsn_AcrossAReopen` and
  `MvccDatabaseTests.AMultiWriterDatabase_DoesNotOpenTheEngineWal_ItsOwnLogIsTheWal` — 56 MVCC tests green. Group commit
  (batching concurrent commits' fsyncs) is recorded in the design doc as a measured performance follow-up, not a
  correctness gap. With this slice **phase 2b-2 is complete**; what remains is phase 4 (`MultiWriter` as the default for
  new databases).
- **MVCC phase 2b-2, slice 7: one shared `WHERE` evaluator for both layouts — no shadow `Table` (requirement R-CW,
  issue #917).** The engine's predicate semantics moved out of `Table` into `SqlWhereEvaluator` (`Services`, internal):
  three-valued `NOT`, bare truth tests, computed operands (`strftime(...) = ...`), `IN`/`NOT IN`, `LIKE`/`BETWEEN`/
  `GLOB`, collation- and locale-aware string comparison, affinity-aware numeric comparison and the memoized top-level
  tokenization. The schema is read through the delegates the owner hands in (column order, collations, locale names),
  so the evaluator follows the owner's schema as it changes. `Table.EvaluateWhere` and the public
  `EvaluateConditionWithCollation`/`EvaluateConditionWithLocale` delegate to it; `MvccTable` builds the same evaluator
  over its **own** schema — its constructor no longer takes an injected `matches`/`evaluator`, and `MvccTableFactory`
  (`MvccTableFactory(IMvccStore)`) creates no schema-only `Table` per table any more. Pinned by
  `MvccTableTests.Where_IsTheEnginesSharedEvaluator_NoInjectedEvaluatorAndNoShadowTable`; 54 MVCC tests green, plus the
  single-writer WHERE/collation/SqlParser filters.
- **MVCC phase 2b-2, slice 6: secondary indexes on a multi-writer table (requirement R-CW, issue #917).** `MvccTable`
  now declares, persists and serves indexes: `CREATE INDEX` (hash or B-tree, one column) lands in the same
  `PersistedIndexDto` shape a single-writer table uses — visible in `information_schema.indexes`, carried in the table
  descriptor (`Indexes`) and registered again on the reopen path — and `FindByIndex` looks the value up in a
  value → row keys map that is rebuilt from the rows the reader's own context sees after any write. A candidate row is
  always re-read through the reader's transaction or snapshot, so a stale entry can cost time but never change an
  answer. `GetHashIndexStatistics` reports `(UniqueKeys, TotalRows, AvgRowsPerKey)` from the map. A `UNIQUE` index, a
  multi-column index and a vector index are refused with `NotSupportedException` — the primary key stays the one
  enforced key. Pinned by `MvccTableTests` (`AnIndex_AnswersLookupsAcrossWrites_AndReportsItsStatistics`,
  `AnIndex_SeesATransactionsOwnWrites_AndNotAConcurrentWriters`, `AUniqueIndex_IsRefused_AndAnIndexCanBeRemoved`) and
  `MvccDatabaseTests` (`CreateIndex_OnAMultiWriterTable_ServesLookups_AndSurvivesAReopen`,
  `AUniqueIndex_OnAMultiWriterTable_IsRefused`) — 54 MVCC tests, all green.
- **MVCC phase 2b-2, slice 5: durable `DROP TABLE` on the store and the reopen round-trip matrix on the multi-writer
  layout (requirement R-CW, issue #917).** `IMvccStore.DropTable(table)` writes a drop record (log payload type 5:
  commit LSN + table name) and flushes it to disk before the table's version chains and row claims are removed, so a
  reopen of the log never resurrects the rows; the drop is refused while a transaction or a snapshot lease is open (DDL
  is exclusive), and recovery replays the record (chains built so far + any pending write to the table go). `DROP TABLE`
  in the DDL path drops an `MvccTable`'s rows through the database's `IMultiWriterDatabase.MvccStore` instead of
  refusing — a new table of the same name starts empty, in the same session and after a reopen.
  `ReopenRoundTripMatrixTests` gains the variant `directory-mvcc-multi-writer` (the same empty ↔ non-empty scenario the
  four single-writer variants run, over the store's log + the schema descriptor). Pinned by `MvccStoreTests`
  (`DropTable_RemovesTheRowsDurably_AndAReopenNeverResurrectsThem`, `DropTable_WithAnOpenTransactionOrLease_IsRefused`),
  `MvccDatabaseTests` (`CreateTable_LeavesNoRecordFile_AndDropRemovesTheRows`,
  `ADroppedMultiWriterTable_DoesNotComeBackAfterAReopen`) and the matrix — 49 MVCC tests, 6 matrix tests, all green.
- **MVCC phase 3, slice 4 — R6: `SELECT … FOR UPDATE [NOWAIT | SKIP LOCKED]` locks rows, not the database, on a
  multi-writer database (requirement R-CW, issue #917).** The rows a locking statement selected are claimed for the
  session in the hosted database's `RowLockRegistry` (`DatabaseInstance.RowLocks`): `SKIP LOCKED` leaves the rows
  another session holds out of the result, `NOWAIT` answers SQLSTATE `55P03`, a plain `FOR UPDATE` waits for the holder
  (the gate's timeout) and then answers `55P03`; the key is the row's primary-key value. The locks end with the
  transaction (`PgWireTransaction.EndAsync`, `DatabaseService.EndTransactionAsync`), with the session
  (`SessionManager.RemoveSessionAsync`), or — in autocommit — with the statement. On a multi-writer database no
  "row-locking clause dropped" notice is sent (the clause is applied, not dropped); the single-writer engine keeps its
  issue #912 notice and the gate. The advisory locks are unchanged and pinned beside an open write transaction. Pinned
  by `PgWireMvccRowLockTests` (4, Npgsql loopback on a multi-writer fixture): two workers claim different rows with
  `SKIP LOCKED` and the lock ends with the commit; `NOWAIT` on a held row answers `55P03`; plain `FOR UPDATE` on
  another row does not wait for the other open transaction; `pg_try_advisory_xact_lock` answers beside an open write
  transaction. With R0–R6 met, the requirement's functional surface is complete.
- **MVCC phase 3, slice 3 — R5: the kill-9 / restart durability harness on a multi-writer database (requirement R-CW,
  issue #917; #913 harness).** `DurabilityKill9Tests` gains `FullSync_MultiWriter_EveryAcknowledgedCommitSurvives_TwoKillPoints`
  and `Kill9Server.StartAsync(durability, ct, concurrencyMode: "MultiWriter")`, which puts `"ConcurrencyMode": "MultiWriter"`
  in the hosted database's config and points it at a directory path (the mode is the directory layout's). Four
  PostgreSQL-wire writers insert rows as fast as the server acknowledges them; the process is killed twice — once after
  a fixed number of acknowledged commits, once at a random instant under load, with no graceful shutdown — and after
  each restart every acknowledged row is present exactly once and whole, the database opens without recovery errors and
  a further write works. Measured: **941 acknowledged commits across two kill points, all present**; the data directory
  holds `meta.dat` (the schema descriptor, so the table comes back as an `MvccTable`) and `mvcc.log` (the store,
  recovered from its log — a torn tail is cut off at the last good record and an uncommitted transaction is ignored).
  `Category=Manual`, as the #913 harness is: it needs the server built in Release.
- **MVCC phase 3, slice 2: a write conflict is a retryable answer — gRPC `Aborted`, SQLSTATE `40001` on the wire — and
  R4 joins the acceptance file (requirement R-CW, issue #917).** On a multi-writer database a second writer of a row
  another open transaction owns is refused instead of blocking the database; the answer is now the one a client
  retries: `DatabaseService.ExecuteNonQuery` maps `MvccWriteConflictException` to `RpcException(StatusCode.Aborted)`
  (it used to fall into the generic `Internal`), and the PostgreSQL wire answers SQLSTATE `40001`
  (`serialization_failure`) beside the single-writer gate's `55P03` (`BinaryProtocolHandler.ErrorCode`). The acceptance
  file gains `ConcurrentWriterRequirementTests.R4_TheContestedRowIsRefused_NotTheDatabase` — the refusal is `Aborted`
  with `cw_req.1` in the detail, the session keeps its other row, both transactions commit — so R0–R4 run in the default
  CI run. The wire path is pinned by `PgWireMvccTransactionsTests` (Npgsql loopback, multi-writer fixture):
  `TwoOpenTransactionsOnDifferentRows_Commit_WhileTheReaderSeesTheCommittedState` (each writer reads its own uncommitted
  write, the reader sees the committed rows and is not blocked) and
  `TheContestedRow_IsRefusedWithSerializationFailure40001`. Still open for phase 3: R5 (the `#913` kill-9 harness on the
  multi-writer database) and R6 (pg-wire `FOR UPDATE` / `NOWAIT` / `SKIP LOCKED` row locks and advisory locks on the
  store).
- **MVCC phase 3, slice 1: the server hosts a multi-writer database — a session's transaction is its own handle on the
  MVCC store (requirement R-CW, issue #917).** `DatabaseInstanceConfiguration.ConcurrencyMode`
  (`SharpCoreDB.ConcurrencyMode.MultiWriter`, server config, default `SingleWriter`) opens the hosted database on the
  store; `DatabaseInstance.IsMultiWriter` / `MvccStore` tell the paths apart, and a session's open transaction is an
  `IMvccTransaction` held on `ClientSession`. One class owns the server's side —
  `SharpCoreDB.Server.Core/Transactions/MvccSessionTransactions` (`Begin`, `WriteAsync`/`ReadAsync`/`Run`, `End`) — and
  the existing paths call it: `DatabaseService.BeginTransaction`/`ExecuteWriteAsync`/`ExecuteQuery`/`EndTransactionAsync`,
  `PgWireTransaction.Start`/`RunAsync`/`EndAsync`, and `SessionManager.RemoveSessionAsync` (a vanished session's
  transaction is rolled back). On a multi-writer database a statement runs inside the session's transaction, or at a
  pinned snapshot for a read (a reader never waits for an open writer), or as an autocommit statement — with **no
  `DatabaseTransactionGate` and no buffered-INSERT coordinator**; a `SingleWriter` database keeps exactly the old path
  (every hook branches on `IsMultiWriter`). Pinned by `MvccServerTransactionsTests` — 4 tests through the gRPC service on
  a multi-writer fixture, included in the default CI run: two open UPDATEs on different rows both complete and commit
  (R1); a reader completes while a writer is open and sees the committed row (R2); a commit does not wait for the
  other open transaction (R3); the contested row is refused — the RPC error names `cw_mvcc.1` — and the session's other
  row still commits (R4). The acceptance file is flipped with it: `ConcurrentWriterRequirementTests` hosts its database
  `ConcurrencyMode.MultiWriter`, the `Category=Manual` trait is off, and R0–R3 pass unchanged (4/4) — the default CI run
  enforces them now. R4, the retryable conflict answer and the wire path landed in slice 2 (above); the pg-wire row
  locks and advisory locks on the store stay open.
- **MVCC phase 2b-2 slice 3: a database can be opened multi-writer — `ConcurrencyMode.MultiWriter` puts its tables on
  the MVCC store, and ordinary SQL runs on it (requirement R-CW, issue #917).** `ConcurrencyMode` (`SingleWriter` —
  the default, every existing database — or `MultiWriter`) on `DatabaseConfig`; `IMultiWriterDatabase` (`ConcurrencyMode`,
  `MvccStore`) is the engine-side host contract and `Database` implements it — the store's log is
  `<database>/mvcc.log`, created lazily and disposed with the database, and asking a single-writer database for it
  throws. `CREATE TABLE` keeps its existing factory seam (`ITableFactory`): for a multi-writer database
  `MvccTableFactory` builds an `MvccTable` instead of a `Table`, and `MvccTable.ApplySchema` fills the schema the DDL
  parsed — refusing, with `NotSupportedException`, what it does not implement yet (no explicit `PRIMARY KEY`,
  `AUTOINCREMENT`/`IDENTITY`, generated columns, `CHECK`, `UNIQUE`, `FOREIGN KEY`) instead of ignoring it. The `WHERE`
  evaluator is still the engine's own (a schema-only `Table`, never initialised for storage, receives the same schema).
  A multi-writer table persists its schema in the metadata descriptor; on reopen the table is rebuilt from it and the
  rows come back from the MVCC log. A single-file database refuses the mode. Pinned by `MvccDatabaseTests` — 8 tests:
  SQL on the store (`CREATE`/`INSERT`/`SELECT`/`UPDATE`/`DELETE`), reopen keeps schema and rows, a transaction opened
  on the store isolates its write until commit while the reader never waits (R2) and sees the value on commit, two
  transactions on different rows both commit and the same row is the conflict (`MvccWriteConflictException` naming
  `jobs.1`), keyless and `UNIQUE` tables refused, a single-writer database has no store and still works as before, a
  single-file database refuses the mode — 44 MVCC tests in all. Remaining for 2b-2: the shared predicate evaluator,
  WAL txid/LSN through `GroupCommitWAL`, versioned secondary indexes, the reopen matrix; then phase 3 (server).
- **MVCC phase 2b-2 slice 2: the engine's MVCC surface is public interfaces, registered through DI (requirement R-CW, issue
  #917).** The engine now publishes contracts instead of handles: `IMvccStore` (`Begin` → `IMvccTransaction`,
  `AcquireSnapshot` → `IMvccSnapshot`, `Purge`, `Checkpoint`, the LSN/version counters), `IMvccTransaction` (`Read`,
  `Write` — which throws `MvccWriteConflictException` naming the contested row and its owning transaction — `Scan`,
  `Commit` → commit LSN, `Rollback`, and disposing an unfinished transaction rolls it back), `IMvccSnapshot` (`SnapshotLsn`,
  `Read`, `Scan`), the `MvccRow(Key, Value)` record, the public `MvccWriteConflictException` (`Table`, `Key`,
  `OwnerTransactionId`), the ambient statement scope `MvccContext` (`Use(IMvccTransaction)` / `Use(IMvccSnapshot)`,
  `CurrentTransaction`, `CurrentSnapshot` — renamed from `MvccSession` so the name no longer collides with a server
  session) and `MvccServiceCollectionExtensions.AddMvccStore(...)` (a log path, a factory, or a custom `IMvccStore`
  implementation). `MvccStore` is the public implementation; `MvccTransaction` and `MvccSnapshotLease` stay `internal`
  behind their interfaces. The transaction is now the object that acts — `transaction.Write(...)`, `snapshot.Read(...)` —
  and `MvccTable` depends on `IMvccStore`/`IMvccTransaction`/`IMvccSnapshot` only. Pinned by `MvccStoreTests` (23, new:
  `DisposingAnUnfinishedTransaction_RollsItBack_AndReleasesItsRow`,
  `TheStore_IsResolvedThroughDependencyInjection_AsTheInterface`) and `MvccTableTests` (13, new:
  `APinnedSnapshotScope_KeepsTheReaderOnItsMoment_WhileWritersCommit`).
- **MVCC phase 2b-2 slice 1: the row table on the store — `MvccTable : ITable`, the ambient transaction, and scanning
  a table's visible rows (requirement R-CW, issue #917).** `MvccTable` (`internal`, not yet created by `Database` or
  called by the server) is the `ITable` the SQL layer already speaks — `SqlParser` calls `Insert`/`Update`/`Delete`/
  `Select`/`FindByPrimaryKey` and reads a scan through `Select(where: null, orderBy: null, asc: true, …)` — backed by
  `MvccStore` instead of the single-writer record files: a row is `BinaryRowSerializer` bytes under its primary key as
  invariant text (the store's chain key), a write is a new version and never an in-place change, and `Select` filters
  with the injected `WHERE` evaluator (with none, a non-empty `WHERE` is refused rather than matching every row) and
  sorts `ORDER BY`. Because `ITable` carries no transaction parameter, the transaction a statement belongs to is an
  `AsyncLocal` scope, `MvccContext.Use(tx)` / `Use(lease)`: with no scope a write is an autocommit transaction of its
  own and a read looks through a fresh snapshot lease, so a reader never waits for a writer (R2). `MvccStore` gains
  `Scan(tx, table)` (own uncommitted writes first, latest wins, then the snapshot's version per chain; a deleted row
  is absent) and `ScanAt(lsn, table)`. Secondary hash/B-tree indexes, constraints beyond the primary key, generated
  columns, `ALTER TABLE` and `InsertBatchFromBuffer` are refused with `NotSupportedException`. Pinned by
  `MvccTableTests` — 12 tests, including the R1/R2/R4 shapes at the table level: an open writer does not block a
  reader and its value appears on commit, two transactions on different rows both commit, and the conflict is the
  contested row (`MvccWriteConflictException` naming table and key). The remaining 2b-2 work (the `Database` seam for
  a multi-writer database, the engine's predicate evaluator shared with the table, WAL txid/LSN through
  `GroupCommitWAL`, versioned indexes, the reopen matrix) and phase 3 (the server gate becomes a snapshot/lock
  manager) are still open in #917.
- **MVCC phase 2b-1: snapshots in the sessions — reader leases, the oldest-active-snapshot horizon, `Purge()` and a
  checkpoint that runs with snapshots open (requirement R-CW, issue #917).** `MvccStore` (`internal`, still not wired
  into SQL or the server) gains what §4 of `docs/storage/MVCC_ENGINE_DESIGN.md` needs before concurrent transactions
  can run: `AcquireSnapshot()` returns an `MvccSnapshotLease` — an autocommit reader's pinned snapshot (R2) that reads
  with the visibility rule without opening a transaction and never waits for a writer; `OldestActiveSnapshot` is the
  lowest snapshot of the open transactions and the leases (or the last commit LSN); `Purge()` drops the versions no
  snapshot can see (superseded versions whose end LSN is at or below the horizon, and the chain of a tombstone every
  live snapshot is past); and `Checkpoint()` no longer refuses while snapshots are open — it keeps, per row, the
  version the oldest active snapshot reads as well as the live one with their own LSNs (two new checkpoint log record
  types, 3 and 4), so a reader's repeatable read survives the rewrite and a reopen lands on the live state. Pinned by
  `MvccStoreTests` (`SnapshotLease_ReadsTheCommittedStateAtItsMoment_AndPinsTheHorizon`,
  `Purge_DropsOnlyTheVersionsNoSnapshotCanSee`, `Checkpoint_WithAnOpenTransaction_RunsAndKeepsWhatItReads`,
  `Checkpoint_WithASnapshotLease_KeepsTheLeaseVersion_AndTheLogReopensToTheLiveState` — 21 in all). The remaining
  phases 2b-2 (version record in the directory layout, WAL txid/LSN, indexes) and 3 (the server's gate becomes a
  snapshot/lock manager) are still open in #917.
- **PostgreSQL wire: shared advisory locks and `pg_advisory_unlock_all()` (issue #920, follow-up of #914).** The five
  `*_shared` functions — `pg_advisory_lock_shared`, `pg_try_advisory_lock_shared`, `pg_advisory_xact_lock_shared`,
  `pg_try_advisory_xact_lock_shared`, `pg_advisory_unlock_shared` — and `pg_advisory_unlock_all()` are recognised by
  `PgAdvisoryLocks` and answered by the endpoint before the database's transaction gate, with the same key forms as
  #914 (a literal bigint or int4 pair in their separate spaces, `$n`/`?` parameters, `hashtext`/`hashtextextended`).
  `AdvisoryLockRegistry` keeps, per key, the exclusive holder and the shared holders by session: shared holds
  coexist, an exclusive hold excludes every other session's holds of either kind, a shared hold excludes another
  session's exclusive hold, a session's own holds never conflict (its shared hold does not block its own upgrade —
  the other holders do), each unlock form releases its own kind only (`pg_advisory_unlock` never releases a shared
  hold, `pg_advisory_unlock_shared` never an exclusive one), and `pg_advisory_unlock_all()` drops every session-scoped
  hold of the session, exclusive and shared, leaving transaction-scoped holds until the transaction ends. Pinned by
  the parser cases `TryParse_RecognisesTheSharedFunctions` (5) and `TryParse_RecognisesUnlockAll_AndRefusesItWithArguments`,
  the registry tests `SharedHolds_Coexist_AndExcludeAnExclusiveHold`,
  `AnExclusiveHold_ExcludesSharedHolds_AndEachUnlockFormReleasesItsOwnKindOnly` and
  `UnlockAll_ReleasesTheSessionsSessionHolds_AndLeavesTheTransactionsHolds`, and three wire tests over Npgsql
  (`SharedLocks_Coexist_AndExcludeAnExclusiveHolder`, `XactSharedLock_IsHeldUntilTheTransactionEnds`,
  `UnlockAll_ReleasesTheSessionScopedHolds_AndKeepsTheTransactions`) — 117 tests, green. **Red on the previous
  sources: without the handler's shared/unlock-all wiring all 3 wire tests fail.** Documented in
  `docs/server/BINARY_PROTOCOL_SPEC.md`.
- **PostgreSQL wire: row-level security through SQL — `CREATE POLICY` / `DROP POLICY` /
  `ALTER TABLE … ENABLE | DISABLE ROW LEVEL SECURITY` (issue #916).** Option A of the design: the statements are
  recognised by `PgPolicySql` and answered by the endpoint before the database's transaction gate, as a bridge onto
  the discriminator-column policy model (`RowLevelPolicy`, `RowLevelPolicyEngine`, `RowLevelPolicyRepository`), which
  the server host now wires for the binary protocol and gRPC (the engine comes from DI; `NetworkServer` initialises
  the `row_level_policies` catalog in the master database at startup and the repository loads the policies into the
  engine — a policy lives in the catalog and survives a restart; `RowLevelPolicy` gained an optional `PolicyName` and
  the catalog a `policy_name` column, added to an existing table with `ALTER TABLE … ADD COLUMN`).
  `CREATE POLICY name ON table USING (<column> = current_tenant())` — or `current_setting('app.tenant')`, with an
  optional `WITH CHECK` of the same shape — creates the table's policy (tenant `*`, enforced): one policy per table,
  a duplicate name or a second policy answers 42710, a table or column the database does not have answers 42P01 /
  42703, and a predicate or clause outside the shape is refused with 0A000 naming the supported shape rather than
  accepted silently. `DROP POLICY [IF EXISTS] name ON table` removes it (42704 when it is not there, `IF EXISTS`
  answers `DROP POLICY`). `ALTER TABLE … DISABLE | ENABLE ROW LEVEL SECURITY` switches the persisted policy off and
  on (ENABLE without a policy answers 0A000, DISABLE is a no-op). The session tenant a policy compares against is
  `SET app.tenant = …` when the connection set one — the SET parser now joins a dotted custom setting name back
  together (`SET app.tenant` was answered 42704 before), and a `SET LOCAL` of a setting that had no value before (a
  custom setting) now removes it at the transaction's end — else the session's JWT tenant. The read filter compares
  each row's discriminator column, so a result without that column is filtered out entirely (fail-closed;
  `SELECT *` or a projection that includes the column is filtered per tenant). Pinned by `PgPolicySqlTests` (25: 8
  recognised statements, 11 refused shapes with a message, 6 left to the engine), `PgWireTenantSettingTests` (4:
  `SET app.tenant` stores the custom setting, `SET app.tenant TO` too, `SET LOCAL` scopes it to the transaction and its
  end removes or restores the value) and `PgWireRowLevelSecurityTests` (6 wire tests over Npgsql: the migration
  statement accepted and its refusals, two sessions seeing only their own tenant's rows, INSERT/UPDATE of another
  tenant refused with 42501 while own rows pass, the policy reloaded from the catalog by a fresh engine, DROP POLICY
  and IF EXISTS, ALTER TABLE switching enforcement off and on) — 35 tests, green. **Red on the previous sources: with
  the handler's policy hook disabled all 6 wire tests fail.** Documented in `docs/server/SECURITY.md` (the supported
  predicate shape and every refusal) and `docs/server/BINARY_PROTOCOL_SPEC.md`.
- **PostgreSQL wire: `LISTEN` / `NOTIFY` — with transactional delivery and the listener woken while idle (issue #915).**
  `LISTEN channel`, `UNLISTEN channel`, `UNLISTEN *`, `NOTIFY channel [, 'payload']` and
  `SELECT pg_notify('channel' [, 'payload'])` are recognised by `PgNotifySql` and answered by the endpoint before the
  database's transaction gate, as SET/SHOW and the advisory locks are. `NotificationBus` lives on the `DatabaseInstance`
  beside its advisory locks, so a notification reaches the sessions of the database it was raised in and never
  another hosted database's; a channel is an identifier (unquoted folds to lower case, quoted keeps its case), a
  payload a single-quoted literal of at most PostgreSQL's 8000 bytes (a longer payload, or a channel name over 63
  bytes, is refused with SQLSTATE 22023). A `NOTIFY` outside a transaction is delivered when the statement completes;
  inside one — explicit, or the implicit transaction of statements sent together — it is queued on
  `PgWireTransaction` and published at `COMMIT`, and dropped by `ROLLBACK`, a failed transaction or a disconnect
  (`EndAsync` publishes only when the transaction committed; `EndTransactionOnCloseAsync` rolls back). The delivery
  is a `NotificationResponse` (`A`: the notifying session's pid — its backend key data value — the channel, the
  payload): each connection's notification pump writes it through the writer's new exclusive gate, which the message
  loop holds for the whole handling of a protocol message, so a notification arrives between responses — never inside
  one and never inside a row stream — and an idle listener needs no polling. Subscriptions end with the session
  (`SessionNotifications.Dispose`, `SessionManager.RemoveSessionAsync`). Pinned by `PgNotifySqlTests` (16 recognised
  statements, 18 shapes left to the engine), `NotificationBusTests` (6: fan-out, unlisten, unlisten all, duplicate
  listen, dispose, two databases) and `PgWireListenNotifyTests` (9 wire tests over the raw protocol and Npgsql: the
  notification arriving while the listener is idle, delivery at COMMIT and not before, a rolled-back NOTIFY never
  delivered, UNLISTEN and UNLISTEN *, 8001 bytes refused with 22023 while 8000 bytes pass, `pg_notify` answering void,
  another database's notification never arriving, and Npgsql's `Notification` event). **Red on the previous sources:
  with the handler's notify hook disabled all 9 wire tests fail** (the 22 parsing and bus cases test the new types
  directly). Documented in `docs/server/BINARY_PROTOCOL_SPEC.md`.
- **Server durability under kill -9, published as a suite (issue #913).** `DurabilityKill9Tests` (server integration,
  tagged `Category=Manual`; run by `tests/DurabilityKill9/run-kill9.ps1`) starts the real `SharpCoreDB.Server` Release
  build with its own ports, certificate and data directory, drives four concurrent PostgreSQL-wire writers over
  Npgsql until a kill point, kills the process (`Process.Kill(entireProcessTree: true)` — no graceful shutdown, no
  flush), restarts it on the same data directory, waits for `/api/v1/health`, and asserts the contract: for
  `FullSync` every acknowledged commit is present exactly once with its whole row, a plain read answers (the
  database opened without recovery errors) and a further write works; for `Async` the database opens cleanly and any
  row present is whole, with loss reported and allowed. Three kill points for `FullSync` (a fixed acknowledgement
  count, a random instant under load, a commit in flight on every writer), two for `Async`. A lost acknowledged
  commit fails the test. Recorded run on master (Windows, Release, net11.0): `FullSync` 1 395 acknowledged commits,
  **0 lost**; `Async` 843 acknowledged, 0 lost (allowed, not required — a process kill leaves the OS page cache
  intact, which the document explains). New per-database config `Server:Databases[i]:DurabilityMode`
  (`FullSync` default | `Async`) maps onto `DatabaseConfig.WalDurabilityMode` in `DatabaseRegistry`. The contract per
  mode is written down in `docs/server/DURABILITY.md`, the setting in `docs/server/CONFIGURATION_SCHEMA.md`, the
  harness in `tests/DurabilityKill9/README.md`.
- **PostgreSQL wire: advisory locks — `pg_advisory_xact_lock` / `pg_try_advisory_xact_lock`, `pg_advisory_lock` /
  `pg_try_advisory_lock` and `pg_advisory_unlock` (issue #914).** Leader election and migration locks through the
  endpoint no longer need a lock table: the five functions are recognised by `PgAdvisoryLocks` and answered before
  the database's transaction gate, as SET/SHOW are — a lock that waits for another session's lock never waits for a
  transaction behind the gate, and taking one takes nothing from the gate. `AdvisoryLockRegistry` lives on the
  `DatabaseInstance` beside its `TransactionGate`, so keys are per database. The key is one bigint or the `(int4,
  int4)` pair — **two key spaces that never overlap** (the follow-up's correction, verified on PostgreSQL 18.7: while
  `pg_advisory_lock(42)` is held, `pg_try_advisory_lock(0, 42)` answers `true` and `pg_advisory_unlock(42)` answers
  `false` for the holder of `(0, 42)`; `AdvisoryLockKey` carries the form). The follow-up also added **bound
  parameters** (`$n` — the handler's `?` once the extended protocol translated the markers — one parameter for the
  bigint form, `$1, $2` for the pair) and the **hash forms** `hashtext(text)` / `hashtextextended(text, seed)` over a
  parameter or a string literal, evaluated by `PgHash` with PostgreSQL's own lookup3 (the vectors are PostgreSQL
  18.7's). A parameter that was not bound answers 42P02, a key that is not an integer 22P02, a NULL key 22004 and a
  pair value outside int4 22003. The xact forms are released at the transaction's end — `PgWireTransaction.EndAsync` covers COMMIT and
  ROLLBACK, and the statement's implicit transaction, so a lock taken outside `BEGIN` lasts for its statement; the
  session forms are held until `pg_advisory_unlock` answers `true` or the connection closes
  (`EndTransactionOnCloseAsync` and `SessionManager.RemoveSessionAsync` both free them, so a vanished client holds
  nothing). `pg_try_*` answers `true`/`false` at once; the blocking forms wait with the gate's timeout (10 s) and
  answer SQLSTATE 55P03 through `PgTransactionBusyException`, as a statement waiting for the gate does. The boolean
  answers are a `bool` column (OID 16, `t`/`f`) and the blocking forms a void text column, described from the
  statement in the extended protocol too (`HandleDescribeAsync`). Only the one-call `SELECT` is recognised; the
  `_shared` variants, `pg_advisory_unlock_all` and other expressions go to the engine — tracked in the follow-up
  issue #920. Pinned by `PgAdvisoryLockParsingTests` (12 literal calls, the two key spaces, 13 parameter/hash shapes,
  21 rejected shapes), `AdvisoryLockResolutionTests` (8: literals, bound parameters in both forms, the three
  refusals, `hashtext`/`hashtextextended` over a parameter and a literal), `PgHashTests` (23 PostgreSQL 18.7
  vectors), `AdvisoryLockRegistryTests` (10: re-entrancy, the two key spaces never contending, the two release
  scopes, unlock semantics, waiting, timeout, cancellation) and `PgWireAdvisoryLockTests` (18 wire tests over Npgsql
  and the raw protocol: first-come try on two sessions, statement-scoped release, blocking until COMMIT, ROLLBACK
  release, the try answered while another session holds the gate, session lock across statements, unlock twice,
  release on disconnect, the two key forms as separate lock spaces, unlocking the other form answering false, bigint
  keys beyond int range, a bound `@key` parameter, `hashtext` over a parameter naming the same lock as its hash
  value, the positional `$1` of the raw protocol, 55P03 on timeout, Prepare/Describe, the bool column and its
  `SELECT 1` tag, the void answer, and extended-protocol Describe — **106 tests, green**). **Red on the previous
  sources: with the handler's advisory hook disabled all 14 wire tests the first cut added fail** (the parsing,
  resolution, hash and registry cases test the new types directly). Documented in `docs/server/BINARY_PROTOCOL_SPEC.md`.
- **PostgreSQL wire: a dropped row-locking clause now says so with a `NoticeResponse` (issue #912).** The endpoint
  removes `FOR UPDATE`, `NO KEY UPDATE`, `FOR SHARE`, `KEY SHARE`, `OF t`, `NOWAIT` and `SKIP LOCKED` from a statement
  and runs a locking statement as a write, which takes the database's single transaction gate
  (`PgWireSql.Rewrite`, 2.3.17). Safe and documented, but silent: a job-queue worker written around `SKIP LOCKED`
  meaning "several workers claim different rows" was serialized with no signal on the wire. `RewriteWithOutcome`
  now reports which clauses it dropped (`PgRewriteOutcome`), and the handler sends one `NoticeResponse` per statement —
  never per clause — with the text the reporter asked for:
  `FOR UPDATE SKIP LOCKED is not supported; the statement runs as a write and takes the database write lock, so
  statements serialize.` It names the clause(s) as written (`FOR UPDATE, FOR SHARE` when a statement carries several)
  and never says rows were skipped, because none were; a `NOWAIT` clause adds
  `NOWAIT is dropped with it: the statement may wait for the lock instead of failing with SQLSTATE 55P03.` — the
  reporter's point that `NOWAIT` asks for an error rather than a wait. The notice is gated on the session's
  `client_min_messages` (`PgWireSessionSettings.NoticesEnabled`: `notice` or below sends it, `warning` and above
  suppresses it; a value the server does not rank leaves the default in force), travels on both the simple and the
  extended protocol, and arrives before the rows and before `CommandComplete`. gRPC, REST and embedded paths are
  unchanged. Pinned by `PgLockingNoticeTextTests` (the rewrite report and the message text, including nested clauses
  and the `OF`/`NOWAIT`/duplicate-clause cases) and `PgWireLockingNoticeTests` (ten wire tests: rows and notice on the
  simple protocol, the notice's position, the gate, two clauses in one notice, `NOWAIT`, an empty result, the extended
  protocol, and the same statement through Npgsql's `Notice` event). **Red on the previous sources: 7 of the 10 wire
  tests fail** with the emission taken out (the three that pass are the "no notice expected" ones); the eleven unit
  cases pin the new report and its text.

### Changed

- **The server package no longer reaches into the engine's internals (`InternalsVisibleTo("SharpCoreDB.Server.Core")`
  removed) — separation of concerns: the engine offers public SQL API, server mode stays in the server package.** The
  server's boundary was an assembly-internals grant; the three engine SQL utilities the wire layer actually used are
  now public engine API — `QualifiedName` (splitting a schema-qualified identifier the way the catalog does),
  `SqlLiteralScanner` (the parser's own literal rules, so the wire's `$n` marker translation reads quotes and doubled
  quotes identically instead of carrying a second copy) and `SqlParser.InformationSchemaViewColumns` — and nothing else
  the server calls needed internals. `SharpCoreDB.Server.Core` builds against the public surface; the
  `InternalsVisibleTo` grants that remain are the test and provider assemblies. Where each piece of the concurrent-
  writer work lives (engine: `MvccStore`/`MvccContext`/`MvccTable` + the `Database` seam; server: sessions, the
  snapshot/lock manager, retry policy, row locks, catalogs) is recorded in `docs/storage/MVCC_ENGINE_DESIGN.md` §5
  "Layering — which package owns what".

### Fixed

- **`SKIP LOCKED` inside a CTE body skips the rows another session holds (issue #917, the reporter's third pass).**
  The lift only knew the `IN (SELECT … FOR UPDATE SKIP LOCKED)` shape, so the CTE form a queue sends —
  `WITH due AS (SELECT id FROM jobs WHERE state = 'p' ORDER BY id LIMIT 2 FOR UPDATE SKIP LOCKED) UPDATE jobs SET
  state = 'r' FROM due WHERE jobs.id = due.id` — reached the engine with its locking clause dropped and no row claim:
  the second worker collided with the first one's write (`40001`, *row jobs.1 is being written by open transaction*).
  `TryFindSkipLockedCte` now finds the CTE whose body carries the clause (its single column, from a column list or
  the select item) and the body is lifted like the subquery — run as its own locking SELECT, claimed, and replaced by
  the literal keys it chose (`SELECT 1 AS id UNION ALL SELECT 2 AS id`, or `SELECT NULL AS id` when none is free).
  Both forms share one implementation (`LiftSkipLockedSelect`), so the bound `LIMIT $1` and the parameter renumbering
  apply to the CTE form as well. Pinned by
  `PgWireMvccRowLockTests.SkipLockedInsideACte_SkipsTheRowsTheOtherSessionHolds` (A takes 1,2, B takes 3,4, a third
  claim takes nothing — B got 40001 before).
- **A `WITH … UPDATE … RETURNING` answers its rows instead of breaking the connection, and a `SKIP LOCKED` subquery
  with a bound `LIMIT` skips too (issue #917, the reporter's third real-server pass).** `PgWireSql.ReturnsRows` only
  counted a statement that *starts* with INSERT/UPDATE/DELETE, so for
  `WITH due AS (SELECT …) UPDATE jobs … RETURNING jobs.id` Describe answered NoData while Execute — which treats any
  WITH as row-returning — sent DataRows: Npgsql aborted the connection ("Received unexpected backend message DataRow")
  after the write had already committed, so the caller got no ids and the rows were marked as taken. `ReturnsRows` now
  also reads the top-level write of a CTE (`MainWriteWordIndex`) and `ReturningFields` describes the RETURNING list
  from that statement's table. The `IN (SELECT … LIMIT $1 FOR UPDATE SKIP LOCKED)` lift no longer skips subqueries
  with placeholders — the usual client form — the subquery runs with the parameters of its own `?` placeholders, the
  outer statement's are renumbered (`RenumberParameters`), and the lift runs inside the session's transaction so its
  locking SELECT sees the session's own writes. Pinned by `PgWireWithReturningTests` (both concurrency modes, through
  Npgsql, with and without the locking CTE, autocommit and in a transaction) and
  `PgWireMvccRowLockTests.SkipLockedInsideASubquery_WithABoundLimit_SkipsTheRowsTheOtherSessionHolds`.
- **A closed PostgreSQL-wire connection gives its session back, and a tenant at its session quota is refused with
  `53300` instead of a failed login (issue #925).** `BinaryProtocolHandler` created the session with
  `CreateSessionAsync` but never removed it: on close it only rolled an open transaction back, so every closed
  connection stayed in `SessionManager` until `SessionReaperService` expired it 30 minutes later, still counting
  against the tenant's active-session quota. With the default quota of 100 the server refused every login from the
  101st connection on — a client opening and closing one connection at a time reached it — and the refusal reached the
  client as `08006 connection failure`, with `TENANT_MAX_ACTIVE_SESSIONS_EXCEEDED` and `Authentication failed for user
  …` in the log. The handler now removes its session in its `finally` (the WebSocket, REST and gRPC paths already
  did), and a `TenantQuotaExceededException` during startup is answered as `FATAL 53300` — "sorry, too many clients
  already" — with the quota code in the log. Pinned by `PgWireSessionLifecycleTests`: 120 open/close cycles with the
  default quota on one Npgsql connection at a time, `53300` surfacing to Npgsql as `PostgresException.SqlState`, and
  the wire error plus log line for a refused login.
- **`DateTimeOffset`, `DateOnly`, `TimeOnly` and `TimeSpan` round-trip through EF Core, plain and nullable (issue
  #924, follow-up of #922).** Only `DateTimeOffset` in its non-nullable form had a value converter —
  `SharpCoreDBModelCustomizer` matched `property.ClrType == typeof(DateTimeOffset)`, and a nullable value type is a
  different CLR type — while `DateOnly`, `TimeOnly` and `TimeSpan` had none at all, so reading them threw
  `InvalidCastException: String to …`. The customizer now registers an ISO-8601 text converter for every temporal type
  in its plain and `Nullable<T>` form (`DateTime` and `DateTimeOffset` as the UTC instant, `DateOnly` as
  `yyyy-MM-dd`, `TimeOnly` as `HH:mm:ss.fffffff`, `TimeSpan` in the invariant round-trip form), and `FormatSqlValue`
  in `SharpCoreDBDatabaseProvider` (and its `SharpCoreDBRelationalDatabase` copy) writes those values as quoted ISO
  literals: the `IFormattable` fallback had written an unquoted `06/01/2026` — which the parser evaluated as a
  division and stored as `0` — and a `DateTimeOffset` as `06/01/2026 09:00:00 +00:00`, losing milliseconds and offset.
  A `DateTimeOffset` keeps its instant with milliseconds; its offset is not kept (a DATETIME column holds UTC), which
  the README documents. Pinned by `TemporalTypesRoundTripTests` (save, read and `Where` equality for all ten
  properties on both layouts, nulls included) and the new `SqlValueFormattingTests` cases for both formatters.
- **`SELECT CHANGES()` answers the connection's last statement again — and on whichever thread it ran (issue #923
  follow-up).** The #923 fix made the affected-row count per thread, which restored the ADO.NET return value but broke
  `CHANGES()` on one connection: after an `await` the next command often runs on another thread and read that thread's
  own counter (the reporter measured the right answer in 4 of 20 runs on single-file storage and 5 of 20 on directory;
  2.3.17: 20 of 20). SQLite's `changes()` belongs to the connection, so the count follows the connection now:
  `SqlConnectionScope` carries the provider's connection object as an ambient token for the duration of a command (an
  `AsyncLocal`, so it survives the awaits of an async command), and `SqlParser.LastChanges` keeps one counter per token
  beside the per-thread fallback that direct `IDatabase` callers keep. The ADO.NET command and the EF Core command both
  open the scope, so `SELECT CHANGES()` answers the DML that connection ran on any thread, and two connections on one
  shared engine answer their own counts instead of each other's. Pinned by `ChangesAcrossThreadsTests` (twenty rounds
  of `UPDATE` on one pooled thread and `SELECT CHANGES()` on another, both layouts; two connections on one engine
  answering 2 and 1).
- **On a multi-writer database a bound `LIMIT`, `SKIP LOCKED` inside a subquery, a computed `SET` and a `DELETE`
  through a subquery all work (issue #917, the reporter's second real-server pass).** Three gaps beside the fixed
  committed-write conflict: `SELECT … LIMIT $1 FOR UPDATE SKIP LOCKED` slipped past the detach (it only read a literal
  count), so the engine's limit cut the result before the locks and the second worker saw no row at all —
  `PgWireSql` now reads the LIMIT/OFFSET tail as a `PgLimitOffset` (literal or the 1-based `?` placeholder, also inside
  `CAST(? AS bigint)`) and the handler resolves the bound number from the portal's parameters before detaching it.
  The usual one-statement claim `UPDATE … WHERE id IN (SELECT … LIMIT 2 FOR UPDATE SKIP LOCKED) RETURNING id` did not
  skip — the engine's subquery has no row locks, so the second worker collided with the first one's write (40001; 60
  jobs took 122-131 refused attempts on four workers) — the endpoint now lifts that subquery
  (`LiftSkipLockedSubquery`): it runs it as its own locking SELECT, which claims what it returns and skips what another
  session holds, and names the rows it chose (`IN (1, 2)`, or `IN (NULL)` when none is free); a subquery with
  parameters, more than one column, a `NOT IN` or a locking clause anywhere else keeps the old behaviour. And
  `MvccTable` refused the shapes SQL sends for an expression: `UPDATE t SET n = n + 1`, `WITH … UPDATE … FROM` (its
  rewrite produces a computed SET) and `DELETE … WHERE id IN (SELECT …)` (the interface's row-predicate default) now
  run on the store — the matched rows are read first, every value is computed from the row as it was before the first
  write, and then each row is written as a new version. Pinned by
  `PgWireMvccRowLockTests.SkipLocked_WithABoundLimit_LimitsAfterTheLocks`,
  `SkipLockedInsideASubquery_SkipsTheRowsTheOtherSessionHolds` and `MvccDatabaseTests`
  (`AnUpdateWithAComputedSetExpression_RunsOnTheStore`, `ADeleteThroughASubquery_RunsOnTheStore`,
  `AWithUpdateFrom_RunsOnTheStore`).
- **Advisory locks: a hash over a concatenated key is a different lock per value, the int4 pair takes `hashtext(…)` and
  parameters in both halves, a column alias names the answer, and an unsupported argument form says so (issue #914
  follow-up).** `hashtextextended('jobs|' || $1 || '|run', 0)` took the same lock for every value of `$1` — the text was
  read as one literal, hashed, and the parameter ignored, with no error; a text source is now a concatenation of
  complete literals and bound parameters, resolved per bound value. Each half of the pair takes a literal, a parameter
  or `hashtext(…)` (`pg_try_advisory_lock(hashtext($1), hashtext($2))`, `pg_try_advisory_lock(7, $1)`), a trailing
  column alias (`AS "Value"`, what EF Core's `SqlQueryRaw<bool>` writes, or the bare form) is the reported column name,
  and a call whose arguments are still unsupported answers SQLSTATE `42883` with a message naming the function and the
  supported forms instead of "no such function". Pinned by `PgWireAdvisoryLockTests`
  (`Hashtextextended_OfAConcatenation_NamesAKeyPerValue` — the reporter's finding 1 —
  `HashPairs_AndAColumnAlias_AreAnswered`, `UnsupportedArgumentForm_AnswersAnErrorThatNamesTheFunction`) and the
  parser/resolution tests — 112 advisory-lock tests green.
- **A committed write is no longer overwritten by a transaction with an older snapshot (issue #917, the reporter's
  real-server run on `ConcurrencyMode: MultiWriter`).** First-committer-wins only looked at the *open* transactions
  (`_rowOwners`), so the commit that ended the winner's transaction freed the row again and a second transaction that
  had begun before that commit wrote over it: two workers claimed the same job and the first one's committed write was
  gone (4 workers and 60 jobs gave 70, 80, 85 and 82 successful claims in four runs; PostgreSQL gave 60). `MvccStore.Set`
  now also compares the row's newest committed version with the writer's snapshot — a version that landed after the
  snapshot is a conflict — so the second writer is refused with `MvccWriteConflictException`, which now names the
  committing transaction and says that is what happened (`OwnerCommitted`). The refusal is still that one row: the
  transaction keeps its other rows and retries, and a fresh transaction reads the committed value and may take the row.
  A committed delete is covered too — a tombstone is a version, and without the check an older snapshot resurrected the
  row. Pinned by `MvccStoreTests.R4_ACommittedWrite_IsNotOverwrittenByATransactionWithAnOlderSnapshot` (the reporter's
  A/B table) and `R4_ACommittedDelete_IsNotResurrectedByATransactionWithAnOlderSnapshot`.
- **`SKIP LOCKED` applies its `LIMIT`/`OFFSET` after the locks, and `WITH … UPDATE … FROM cte` runs (issue #917).**
  With 5 pending jobs, two workers asking for `ORDER BY id LIMIT 2 FOR UPDATE SKIP LOCKED` gave the first rows 1-2 and
  the second none, where PostgreSQL hands out 3-4: the engine's `LIMIT` cut the result before the row locks ran. On a
  multi-writer database a `SKIP LOCKED` statement's top-level `LIMIT`/`OFFSET` is taken off the statement
  (`PgWireSql.TryDetachLimitOffset`), the rows are scanned and claimed in order with a claim budget of `OFFSET + LIMIT`
  rows (a worker asking for one row no longer claims the whole table), and the limit/offset is applied after the locks —
  in both protocols, including the Describe path where Npgsql's query actually runs. `NOWAIT` and plain `FOR UPDATE`
  keep their shape. And `WITH due AS (…) UPDATE jobs SET … FROM due WHERE jobs.id = due.id` did nothing (directory) or
  failed with "no such column: due.id" (single file) because the UPDATE after a WITH skipped the single-source FROM
  rewrite the plain statement gets; `ExecuteWithDml` now rewrites it into the correlated EXISTS form whose subqueries
  read the CTE. Pinned by `PgWireMvccRowLockTests.SkipLocked_AppliesTheLimitAfterTheLocks_NotBefore` and four
  `WITH … UPDATE … FROM cte` rows in `WithBeforeDmlTests` (both layouts).
- **A UTC `DateTime` saved through EF Core comes back as the instant it was, with its milliseconds (issue #922).** A
  `DateTime` with `Kind = Utc` and milliseconds was stored shifted by the machine's own UTC offset — 12:00Z written as
  14:00 on a UTC+2 machine — and read back without its milliseconds (directory layout: local time, `Kind = Unspecified`,
  ms lost), so `Count(e => e.At == at)` answered 0 and a lease such as `WHERE LockedAt IS NULL OR LockedAt < @cutoff`
  always looked expired. Three places agreed on the wrong reading: the text → `DateTime` conversions
  (`SqlParser.ParseDateTime` and the `DateTime.Parse(…, InvariantCulture)` sites in `Table.QueryHelpers`,
  `Table.BTreeIndexing`, `Table.Serialization`, `Database.Batch`, `InsertBatchOptimized`, `PageBasedDataWriter`,
  `SqlScalarExpression`'s temporal `CAST` and `SqlParser.Helpers.EvaluateOperator`) used `DateTimeStyles.None`, which
  turns a trailing `Z` into *local* time, and then relabelled the result `Utc` — they all read through
  `SqlLiteralFormatter.TryParseUtc` / `ParseUtc` now (text with `Z` or an offset keeps its instant; text without an
  offset is UTC, what a `DATETIME` column stores); `SqlTemporalArithmetic.FormatForResult` rendered a result column as
  `yyyy-MM-dd HH:mm:ss`, so `.250` was gone before EF Core's value converter saw the text (the fraction is kept when it
  is non-zero, a whole-second value renders as before); and `SqlScalarExpression.TryCompare` turned the `DateTime` into
  text and compared the two spellings (`'2026-06-01 12:00:00.25'` against `'2026-06-01T12:00:00.2500000Z'`), so
  `WHERE At = @p` matched nothing — a temporal value against date/time text now compares the UTC instants. Two
  supporting fixes: a single-file legacy-JSON `DATETIME` column comes back as a `DateTime` after a reopen like the
  other layouts do (the JSON row held the ISO string), and EF Core's `DateTime`/`DateTimeOffset` converters and
  `SharpCoreDBDataReader.GetDateTime` read offset-less stored text as UTC (`RoundtripKind` alone leaves it
  `Unspecified`), so the value returns with `Kind = Utc`. Pinned by `UtcDateTimeRoundTripTests` (EF Core, 6 cases, both
  layouts — save/reload, `Count(e => e.At == at)`, `At < at.AddHours(-1)`, `ExecuteUpdate`; all 6 fail on the previous
  sources) and `UtcDateTimeStorageTests` (6 cases at the SQL layer on both layouts: a `'…Z'` text and a `DateTime`
  parameter keep the instant and the milliseconds, `WHERE at = @v` and `WHERE at = '…Z'` match, a `TEXT` column still
  stores the text verbatim; the four `DATETIME` cases fail on the previous sources).
- **The affected-row count belongs to the caller's own statement again: the winner of a conditional `UPDATE` claim sees
  `1`, not `0` (issue #923).** Eight connections running `UPDATE t SET owner = 'w<n>' WHERE id = 1 AND owner IS NULL` on
  a single-file database updated the row exactly once, as it should, and every one of them got `0` affected rows (15
  runs out of 15); the directory layout had the same race and just lost it less often. The counter was one field on the
  shared `SqlParser` (`_lastChanges`) — one parser per database engine, and the engine is one instance per file per
  process (#918 `SharedDatabasePool`) — and the ADO.NET / EF Core provider reads it *after* the statement returns, i.e.
  outside the statement lock, so the winner's `1` was overwritten by the next connection's `0` before it could be read.
  `SqlParser.LastChanges` is a per-thread value now (`ThreadLocal<int>`): the thread that ran the statement inside its
  critical section (the single-file statement lock, the directory layout's WAL lock) writes the count it computed and
  reads it back — SQLite's per-connection `changes()` in the shape a shared engine has. `CHANGES()` keeps reading the
  same value. Pinned by `ConcurrentAffectedRowCountTests` (6 cases, both layouts: the reporter's eight-task claim on one
  row — one winner sees `1` and the row names that winner — two connections one after the other answering 1 then 0, and
  eight workers on their own rows answering 8; the one-row case fails on the previous sources, where no winner sees `1`).
- **`DatabaseTests.Database_Index_Lookup_FasterThanScan` flaked on a loaded runner: the guard compared two single timed
  loops (12 ms against 91 ms, ratio 7.58x, on windows-latest in CI run 51765397506 — same code on both sides).** Each
  side is now the fastest of three rounds (`FastestRound`) with the same `ratio < 5.0` bound, so a GC pause or a disk
  flush landing in one sample can no longer fail the test while a shape that is really slower stays slower in every
  round; the denominator is floored at 1 ms so a zero-millisecond loop cannot divide by zero.
- **A multi-writer table no longer gets a 0-byte `<table>.dat` placeholder from `CREATE TABLE`, a `NULL` column no
  longer comes back as the empty string, and `DROP TABLE` on one is refused instead of half-done.** `MvccTable` keeps
  its rows in the database's MVCC log, so the DDL path asks the table factory first and creates the record file only for
  a single-writer table. SQL's `NULL` arrives from the parser as `DBNull`, which the row serializer's type tags do not
  know — `MvccTable.Encode` maps it to the null tag, so `''` and `NULL` stay different across a reopen (they both read
  back as `""` before). `DROP TABLE` on an `MvccTable` now throws `NotSupportedException`: removing only the catalog
  entry would let a new table of the same name read the old rows — it waits for a durable drop record in the store's
  log. Pinned by `MvccDatabaseTests.CreateTable_LeavesNoRecordFile_AndDropIsRefused` and
  `AReopenRoundTrip_KeepsTypesNullsAndEmptyValues` (10 `MvccDatabaseTests`, 46 MVCC tests).
- **Single-file `DROP TABLE` left the table's blocks behind: rows came back and refused inserts after `CREATE TABLE`
  re-created the name (issue #919).** `DROP TABLE t` removed the directory entry and the catalog entry but not the
  table's name-keyed blocks (`table:t:data`, `…:overflow`, `…:columns`, `…:indexes`), so `CREATE TABLE t` read the
  dropped rows back — `SELECT COUNT(*)` answered 1 — and the first insert failed with
  `UNIQUE constraint failed: t.id`, on the same connection and after a reopen; directory storage was not affected.
  `ExecuteDropTableInternal` now deletes the table's blocks after the directory is flushed (the same blocks the
  RENAME path already drops for the old name), so a re-created table starts empty and does not inherit the dropped
  table's columns or indexes. Pinned by `SingleFileDropTableTests` — 6 tests: the reporter's statements, reopen
  after the drop, the dropped indexes not inherited, a different column shape, a digested block name (a 30-character
  table name) and the fixed-width layout — **all 6 fail on the previous sources**.
- **EF Core: two live `DbContext` instances on one database lost rows or corrupted the file (issue #918).**
  `SharpCoreDBConnection.Open()` in the EF Core provider created a database engine per connection
  (`DatabaseFactory.Create`), so every context was its own engine writing one file — the ADO.NET provider shares one
  engine per file through its instance pool, the EF provider did not (and its `Cache=Shared` pool was constructed
  per connection, so it shared nothing either). The report: single-file `two` (one thread, two contexts) gave 6 of 10
  rows every run, parallel saves threw `ScdbCorruptionException` and left the table unreadable, the directory layout
  lost rows under parallel saves. The per-process pool now lives in core as `SharedDatabasePool`
  (`src/SharpCoreDB/Services/`, `InternalsVisibleTo` the two providers; the ADO provider's `SharpCoreDBInstancePool`
  moved into it, same key rules — path, password, read-only, dialect — including the GHSA-64x6-xm68-562m ones) and
  the EF Core provider takes its engine from the same pool: one engine per file per process, EF and ADO.NET
  connections alike. `Cache=Shared` is no longer a special case; a read-only connection stays unpooled. Two
  supporting fixes the pooling exposed: `SharpCoreDBRelationalConnection` counts Open/Close the way EF Core's own
  `RelationalConnection` does — EF's `RelationalCommand.CleanupCommandAsync` closes after every command and relies
  on the connection to count the opens; without the count each command closed the connection and released the shared
  engine mid-transaction — and `SharpCoreDBTransaction` (returned by `BeginTransaction`/`BeginTransactionAsync`)
  closes the open it began with on dispose. Pinned by `MultiContextWriteTests` — 8 tests: two live contexts saving
  in turn (10 of 10 rows, both layouts), one context seeing the other's committed row, 20 parallel contexts (all 20
  rows, both layouts) and the `Cache=Shared` spelling — **6 of the 8 fail on the previous sources** (the parallel
  single-file run throws `ScdbCorruptionException`) — plus the existing `EfCoreCommonCallTests` rollback cases. EF
  Core suite **160 / 0 / 0**.
- **A `DELETE` that gives the table a row alias ignored its `WHERE` and deleted every row (issue #908).**
  `DELETE FROM t AS a WHERE a.id = 1` — the statement EF Core's `ExecuteDelete` writes — matched the table in
  `DeleteRegex` (`src/SharpCoreDB/Services/SqlParser.DML.cs`), did not match the optional `WHERE` group (the regex had
  no end anchor and nothing checked what was left over), and ran as "delete every row": the table layer reads a null
  predicate as every row. `DELETE FROM t WHERE t.id = 1` answered correctly, so this was silent, complete data loss
  introduced when `WHERE` became optional (session 73) — before that the same statement was refused. The target of a
  `DELETE` and of an `UPDATE` is now read by `Services/SqlDmlTarget`: the table, an optional `[AS] alias`, then the
  clause, with the alias's qualifier rewritten to the bare column (`a.id` → `id`); any text left over after the
  statement is `Invalid DELETE syntax` / `Invalid UPDATE syntax` instead of being ignored. `DELETE FROM t` and
  `UPDATE t SET …` without a `WHERE` stay the one deliberate form, and an empty predicate (`DELETE FROM t WHERE`,
  `UPDATE t SET`) is refused. The unreachable `DatabaseExtensions.ExecuteDeleteInternal` copy reads through the same
  reader. Pinned by `DeleteAliasTests` and `UpdateAliasTests` on both layouts (the reporter's three statements, the
  quoted EF spellings, the AST subquery route, and every leftover-text refusal asserting the table is untouched).
  Red on the previous sources (only `src/` reverted, tests kept): **19 of the 26** `DeleteAliasTests` +
  `UpdateAliasTests` cases fail there.
- **`UPDATE t AS a SET …` — EF Core's `ExecuteUpdate()` — was refused with `Invalid UPDATE syntax` (issue #911,
  item 2).** The same reader, the same alias: `UpdateRegex` read `UPDATE <one identifier token> SET …` and EF writes
  `UPDATE Items AS i SET … WHERE i.Id = 1`. The alias support above fixes it; the failure was an error rather than a
  wrong answer, which is why #908 carried the data-loss severity.
- **Single-file: concurrent `INSERT … ON CONFLICT DO UPDATE` lost updates without an error (issue #909).** Twenty
  connections upserting the same row left `SELECT SUM(n)` between 2 and 16 of 20 — "most calls succeed", the word of
  the reporter. The directory layout runs the whole statement inside its per-database WAL lock
  (`Database.Execution.cs`); the single-file layout had no statement-level lock at all, and the only lock was
  `SingleFileTable._tableLock`, taken per call. `HandleDoUpdateConflict` is check-then-act across three of those calls
  (`FindByPrimaryKey` → compute `SET n = u.n + EXCLUDED.n` → `UpdateByPrimaryKey`), so two connections read the same
  row and both wrote `n + 1`; plain `INSERT`s of distinct keys lost rows the same way (14 and 19 of 20 observed).
  `SingleFileDatabase` now holds `_statementLock` for the whole of `ExecuteSQL` (reentrant, so a statement that runs
  another one keeps one critical section) — the statement-level serialisation `docs/manual/database.md` §3.5 already
  promised for both layouts. Pinned by `SingleFileConcurrentWriteTests`: the reporter's 20-connection upsert on five
  fresh databases per layout, plus 20 concurrent `INSERT`s of distinct keys, on single-file and directory.
  Red on the previous sources: **1 of the 4** cases fails there — the single-file upsert; the distinct-key INSERT
  race is intermittent and passed on that run, the directory cases already serialised.
- **A composite `CREATE UNIQUE INDEX ux ON t (a, b)` was not enforced on the directory layout (issue #910).** A
  second row with the same `(a, b)` was accepted, and `INSERT … ON CONFLICT (a, b) DO UPDATE` never found its
  conflict — single-file enforced it, `UNIQUE (a, b)` in `CREATE TABLE` was enforced on both, and
  `docs/storage/SINGLE_FILE_SQL_LIMITATIONS.md` listed `CREATE UNIQUE INDEX` as enforced on both. `ApplyIndexDefinition`
  (`Table.IndexDefinitions.cs`) registered a definition only when it named one column, so a composite one was
  catalogued and then enforced by nothing: the hash/B-tree registries are per column, and registering the leading
  column as unique would refuse rows SQLite allows. The definition now feeds the tuple check the composite `UNIQUE`
  constraints already run (`Table.UniqueKeys.CompositeUniqueConstraints`, used by the INSERT check, the UPDATE check
  and the `ON CONFLICT` lookup) and registers a non-unique hash index on its leading column for the candidate list,
  exactly as `EnsureUniqueConstraintIndexes` does for a composite constraint. Pinned by `CompositeUniqueIndexTests`:
  duplicate refused on INSERT and on UPDATE, a shared leading column accepted, enforcement restored after a reopen,
  the upsert on `(a, b)` updating the row, and `DROP INDEX` releasing it — on both layouts. Red on the previous
  sources: **4 of the 11** cases fail there (the directory ones; single-file already enforced the index).
- **EF Core `Any()` / `AnyAsync()` with a predicate threw `InvalidOperationException: Cannot read the Value property
  of a Nullable object that has no value` (issue #911, item 1).** EF translates `Any(predicate)` into
  `SELECT EXISTS (SELECT 1 FROM "Items" AS "i" WHERE "i"."Id" = 1)`, the engine answered it correctly
  (`TryExecuteExistsProjection` → `exists = 1`), and the EF provider's own command threw the answer away:
  `ExtractRequestedColumns` took the first `FROM` in the text — the one *inside* the subquery — read the select item
  as `EXISTS (SELECT 1`, found no such column in the row, and built a reader with zero columns, so the shaper read a
  null boolean. It now ends the select list at the first `FROM` at the query's own parenthesis depth, and skips column
  projection for select items the engine evaluates and names itself (aggregates, function calls, scalar subqueries,
  `CASE`, `EXISTS`). Pinned by `EfCoreCommonCallTests.Any_WithAPredicate_AnswersTrueForAMatchAndFalseForNone` on both
  layouts, sync and async. Red on the previous sources: **8 of the 8** `EfCoreCommonCallTests` cases fail there.
- **EF Core `Database.BeginTransaction()` / `BeginTransactionAsync()` on a fresh context threw `Connection not
  initialized` (issue #911, item 3).** `SharpCoreDBRelationalConnection` tested `_connection == null` and then opened
  the connection — and `_connection` is what the open creates — so the check was always one line too early and the
  call only worked after `Database.OpenConnectionAsync()`. Both overloads now open first and check the connection
  afterwards. Pinned by `EfCoreCommonCallTests.BeginTransactionAsync_OnAFreshContext_BeginsWithoutOpenConnection` (and
  the synchronous twin): commit is visible, rollback is discarded, no `OpenConnectionAsync()` first.

Suites on the build that carries these six (Windows, Release, `net11.0`): core **9 899 / 0 failed / 1 skipped**
(the skip is the long-standing single-file `UNIQUE` one), EF Core **152 / 0 / 0**, server integration
**720 / 0 / 0**.

### Testing

- **Requirement R-CW — concurrent write transactions on one database — is written down with reproducible acceptance
  tests.** [`docs/storage/CONCURRENT_WRITERS_REQUIREMENT.md`](storage/CONCURRENT_WRITERS_REQUIREMENT.md) states the
  requirement as six testable rows (R1–R6) and shows the problem as it stands: `ConcurrentWriterRequirementTests`
  (server integration, tagged `Category=Manual` so the default run stays green) runs **4 tests, 3 red** on 2.3.17 —
  R0 green pins what already works (two buffered single-row INSERTs, #613), while R1 (two open UPDATE transactions),
  R2 (a reader behind an open writer) and R3 (a second session's COMMIT) wait for the owning session's transaction,
  because a database has one storage transaction and one `DatabaseTransactionGate`. The document also records what is
  explicitly *not* the answer (connection pooling — it does not create write concurrency) and the design freedom: a new
  engine is allowed, cherry-picking from PostgreSQL / InnoDB / SQL Server / SQLite / Firebird / Oracle while designing
  out the problems those engines found later (VACUUM bloat, lock escalation, version-store growth, sweep stalls).
  Run by hand: `SharpCoreDB.Server.IntegrationTests.exe -filterVSTest "FullyQualifiedName~ConcurrentWriterRequirementTests"`.
- **MVCC store on disk — phase 2a of R-CW: the spike is promoted to `MvccStore`.** `src/SharpCoreDB/Storage/Mvcc/`
  now holds the one implementation of the model in [`docs/storage/MVCC_ENGINE_DESIGN.md`](storage/MVCC_ENGINE_DESIGN.md):
  `MvccStore` (log-structured version records on disk, a commit record and `Flush(flushToDisk: true)` per commit, a
  version-aware per-row chain index, `ReaderWriterLockSlim` so readers run in parallel, and `Checkpoint()` that
  compacts the log to the live rows via `.compact` + atomic move), `MvccTransaction`/`MvccVersion` and
  `MvccWriteConflictException`. The log is framed `[length][payload][FNV-1a]`: a torn record is caught by its length or
  its checksum and the file is truncated at recovery, so the next append is clean. The five open questions are settled
  in §5 of the design record (row conflicts refused at once, one transaction per statement, per-row chains, DDL stays
  exclusive, existing formats untouched). `internal`, and not called from SQL, the server or `Database` — the
  single-writer engine is untouched. Pinned by `MvccStoreTests` — **18 tests, green in 0.49 s** — which replace the
  9-test spike (its files were removed, not kept beside the store): R1–R4, rollback, delete versions, torn-tail and
  checksum recovery, 250-row reopen, crash with an open transaction, and four checkpoint tests.
- **MVCC engine design for R-CW — commit-LSN snapshots — proven by a spike in the test tree.**
  [`docs/storage/MVCC_ENGINE_DESIGN.md`](storage/MVCC_ENGINE_DESIGN.md) records the choice (MVCC rather than an
  SQL Server-style lock manager: the storage already writes append-only row versions and compacts them), the
  visibility rules (`beginLsn`/`endLsn`; snapshot = committed watermark at BEGIN; first-committer-wins per row; WAL
  flush before a commit returns; torn tail discarded and terminated on recovery), purge piggybacked on the existing
  compaction (64-bit LSN, no freeze pass), the open questions and a four-phase landing plan. The spike
  `tests/SharpCoreDB.Tests/Mvcc/MvccSpikeEngine.cs` implements those rules and `MvccSpikeEngineTests` — **9 tests,
  green in 0.31 s** — prove R1–R4, rollback and crash recovery (an acknowledged commit survives a reopen; an open
  transaction and a torn last record do not; the next write after recovery still lands). Nothing in `src/` changed.

## [2.3.17] - 2026-12-24

### Removed

- **The embedded WebAdmin portal is gone from `SharpCoreDB.Server`** — the Razor Pages admin UI that lived in
  `src/SharpCoreDB.Server/WebAdmin/Pages` (`/admin`: dashboard, databases, query, metrics, login/logout), its
  `WebAdmin` cookie authentication scheme, the `AddRazorPages` / `MapRazorPages` / antiforgery wiring, the
  `EnableWebAdmin` and `WebAdminPath` configuration keys (also dropped from `appsettings.json` and the
  compatibility-smoke settings) and the startup log line. The management UI now lives in its own repository,
  [MPCoreDeveloper/SCDMS](https://github.com/MPCoreDeveloper/SCDMS); `src/SharpCoreDB.Server/WebAdmin/README.md`
  points there, and `docs/SCDMS.md` / `docs/server/ADMIN_TOOLING_GUIDE.md` describe the remaining admin surface
  (gRPC, REST API, wire protocols, metrics, health, backups). `SharpCoreDB.Server` is an API-only host — there is
  no UI code left in this repository.

### Fixed

- **EF Core provider: a query built on a decimal-comma machine sent `2,5` where SQL wanted `2.5`.** Both
  `SharpCoreDBDatabaseProvider.FormatSqlValue` and `SharpCoreDBRelationalDatabase.FormatSqlValue` formatted a
  value with the current culture's `ToString()`, so on an `nl-NL` machine `GeneratedColumnSaveChangesTests`
  (`SaveChanges_OnATableWithComputedColumns_LeavesThemToTheDatabase`) failed with `Column count mismatch in
  INSERT INTO 'GenItems': VALUES tuple 0 produced 4 values but 3 can be consumed` (the comma split the VALUES
  tuple). They now format `IFormattable` values with `CultureInfo.InvariantCulture`; the EF Core suite is
  124/124 on `nl-NL` (was 122/124). Both formatters are `internal` now (`InternalsVisibleTo` for the EF test
  project) and the new `SqlValueFormattingTests` pins the SQL literal for **both** copies under a comma-decimal
  culture — 20 cases, 6 of them red against the old `value.ToString()` and green now. That test is also what
  turns `codecov/patch` green again: the second copy of the switch lives in `SharpCoreDBRelationalDatabase`, a
  class nothing in the repository instantiates, so its three changed lines were measured at 0 % and the
  `77a1e2f6` upload read **33.33 % of diff hit against the 50 % target**.
- **Two timing tests were made stable in Debug builds** (both passed in Release, like CI):
  `DatabaseTests.Database_Index_Lookup_FasterThanScan` now warms up before it times its two 100-query loops
  (the cold first loop measured 2862 ms against 506 ms for the warm second loop and tripped the 5x ratio guard),
  and `HashIndexPerformanceTests.HashIndex_MultipleQueries_ConsistentPerformance` keeps its 1200 ms budget in
  Release and uses a 12 000 ms budget in Debug, where the engine's per-row diagnostics dominate the wall clock
  (50 queries ~7-8 s in Debug versus the whole class 7.6 s in Release). Both pass in Debug and Release.
- **The new-code SonarCloud backlog was burnt down 660 → 248 findings and the quality gate is green again.**
  The mechanical clean-up across 122 files (`S1192` string constants, `S3267` LINQ loops, `S127` loop
  rewrites, `S3358` nested ternaries and the small rules — `e6db8a14`) and the 11 `S1751` findings its
  loop-to-LINQ conversions introduced (rewritten to `FirstOrDefault`/`Any` — `60a5f30d`) also cleared the one
  new-code bug that had turned the gate red on `6dc6c379` (`S2583` in `SingleFileStorageProvider.ReadStoredBlockBytes`).
  Remaining in the leak window: 183 `S3776` cognitive-complexity refactors (follow-up), 13 `S107` and 2 `S6932`.
- **Single-file storage: a crash could leave the block registry pointing at bytes that were never written** (issue
  #906). `WriteBlockAsync` registered the block in the registry when it queued the write, while the write-behind
  worker persisted the bytes later — the registry's timer flush could snapshot the entry first. A queued write now
  registers as *pending* (visible to readers immediately) and only the worker's commit — after the bytes reached the
  file — makes it snapshot-able; the registry snapshot also shares the write-batch lock with the commit path.
- **`GetWriteStream`'s raw stream wrote without the storage lock** (issue #905): `BlockStream` now takes the same
  write-batch lock as every other user of the shared file stream, so a concurrent write can no longer interleave
  into the stream's range.
- **An incremental VACUUM that moved nothing leaked the page it allocated** (issue #904): the unused allocation is
  returned to the free space map, so repeated no-op vacuums no longer shrink the free-page count.
- **`CorruptionDetector` reported healthy encrypted or compressed blocks as corrupt** (issue #903): it hashed the
  decrypted/decompressed block and compared that to the registry checksum, which covers the stored bytes. It now
  hashes the stored bytes, as the checksum was defined.
- **A delta or raw stream write on a compressed block kept the Compressed flag** (issue #899): the next read then
  tried to decompress the raw bytes. Both paths now clear the flag when they record the stored checksum.
- **`CREATE INDEX … (col) USING <method>` after the column list went through an old substring check** (issue #900):
  the directory parser now reads the clause through `CreateIndexMethod` like the before-list spelling, so an
  unsupported method is refused with its name in either position.
- **PostgreSQL wire: `CALL name(args)` was unsupported** (issue #901): the parser now runs a procedure through
  PostgreSQL's spelling — the positional arguments map onto the declared parameters in declaration order — and
  `pg_get_functiondef` prints PostgreSQL's `CREATE OR REPLACE PROCEDURE … LANGUAGE sql AS $procedure$ … $procedure$`
  shape instead of the engine's own `CREATE PROCEDURE … AS BEGIN … END`. A materialized view's columns were verified
  to keep their projected types in `pg_attribute`/`format_type` and are now pinned by a wire test.
- **PostgreSQL wire: result-column schema typing now extends to joins and the known aggregates** (issue #902):
  `SqlProjection.ResolveSchemaTypes` resolves `col`/`t.col` across every FROM source (INNER/LEFT/RIGHT/FULL/CROSS
  JOIN and comma-joined tables, with or without aliases), expands `*`/`t.*` over them, leaves an ambiguous
  unqualified column to the row values, and types `COUNT` as `Long` and `MIN`/`MAX` as their argument column's type.
- **PostgreSQL wire: a result column's type came from its first row, not from the schema.** A `DECIMAL`, `DATETIME`
  or `ULID` column arrived as `text`; a `GUID` or `BLOB` column arrived as `text` when its first value was NULL; and
  there was no `numeric` encoder, so Npgsql could not read a `DECIMAL` as `decimal`. A column that is a plain column of
  the table is now typed by the schema, as `information_schema.columns` and `pg_attribute` type it (`DECIMAL` is
  `numeric`, `DATETIME` `timestamp`, `GUID` `uuid`, `BLOB` `bytea`, `LONG` `bigint`, `REAL` `double precision`, `ULID`
  `text`), and only an expression is typed by its first value that is not NULL. Describe, Execute and a `RETURNING`
  list resolve the types alike, an empty result included, and `numeric` is written in both text and binary format
  (`NpgsqlResultColumnTypesTests`).
- **PostgreSQL wire: `pg_get_indexdef` left out `USING btree`, and directory storage refused `CREATE INDEX … USING btree`.**
  `pg_get_indexdef` and `pg_indexes.indexdef` printed `CREATE INDEX "ix" ON "t" ("a")`, so a client that rebuilds an
  index from the part after `USING` got a statement with no columns. They now print what PostgreSQL does,
  `CREATE [UNIQUE] INDEX ix ON public.t USING btree (a, b)`: the table always schema-qualified (`sales.orders` for a
  table in `sales`) and a name quoted only when it needs it. Every index row in `pg_class` now has `relam` 403, the btree
  row of `pg_am`. `CREATE INDEX ix ON t USING btree (a)` is read by both storage layouts, with the method before or after
  the column list: single-file storage skipped the statement without creating the index, directory storage refused it
  as an invalid statement. `USING hash` is accepted, any other method is refused with an error naming it, and a
  statement without `USING` is unchanged (`PgIndexUsingMethodTests`).
- **A composite `PRIMARY KEY (a, b)` on directory storage was described as a UNIQUE over the hidden `_rowid`.** Directory
  storage keeps such a key as a UNIQUE over its columns beside the row id, and every metadata surface reported that
  UNIQUE: `GetConstraints`, `information_schema.table_constraints` and `key_column_usage`, and over the PostgreSQL wire
  `pg_constraint` and `pg_get_constraintdef`, listed no PRIMARY KEY, lost its declared name (`CONSTRAINT pk_lines …`),
  and `GetTables`, `GetIndexes` and `pg_index` named `_rowid` as the key. The key is now reported as the PRIMARY KEY over
  `(a, b)` under its declared name, or the deterministic `PRIMARY_KEY:<table>`, on both layouts, after a reopen, after
  `ALTER TABLE … ADD PRIMARY KEY (a, b)`, and on a database written before this change: it is read from the metadata
  directory storage already persists (the recorded `CREATE TABLE` text and the UNIQUE), so `meta.dat` is written byte for
  byte as before and an older version reads it as it always did. A composite key's columns are reported NOT NULL in
  `GetColumns`, `information_schema.columns.is_nullable` and `pg_attribute` (enforcement and `PRIMARY KEY` in `PRAGMA
  table_info` are unchanged, as in SQLite). On both layouts a composite key's index is one unique index over every key
  column, `<table>_pkey`; single-file storage reported a one-column index on the last key column. Over the PostgreSQL
  wire a key's index is named as PostgreSQL names it — the key's declared name, else `<table>_pkey` — in `pg_index`,
  `pg_class`, `pg_indexes` and `pg_get_indexdef` (`CompositePrimaryKeyMetadataTests`, `NpgsqlDeckSchemaObjectsTests`).
- **PostgreSQL wire: a hash index was reported as btree.** `pg_class.relam` was always 403 (btree) and
  `pg_get_indexdef` / `pg_indexes.indexdef` always printed `USING btree`, so a client that rebuilds an index got a
  different access method than the one stored. An index created with `USING hash` is now honestly reported: `relam` 405
  (the `hash` row of `pg_am`) and `USING hash` in the index definitions; ordered indexes keep 403 / `USING btree`
  (`PgIndexUsingMethodTests`).
- **An unnamed PRIMARY KEY always reported the deterministic `PRIMARY_KEY:<table>` name, whatever the SQL dialect
  profile.** PostgreSQL names such a key `<table>_pkey`; the PostgreSQL and T-SQL profiles now do the same, so a client
  that compares or drops by name sees the dialect's own name, while the SQLite profiles keep `PRIMARY_KEY:<table>`
  unchanged. The name follows the table everywhere — `GetConstraints`, `information_schema.table_constraints`, the
  wire's `pg_constraint`, `ALTER TABLE … ADD PRIMARY KEY` and `DROP CONSTRAINT` on both storage layouts — and a declared
  `CONSTRAINT name` still wins. A reopened table keeps the name too: the directory load path now hands the deserialized
  table its `DatabaseConfig` again (the single-file path falls back to the storage provider's options), so the dialect
  profile survives opening an existing database (`DialectConstraintNamingTests`).
- **PostgreSQL wire: `information_schema.columns` and `information_schema.schemata` reported every object in
  `public`.** The wire built both views itself: a column of `sales.orders` was `table_schema = 'public'`,
  `table_name = 'sales.orders'`, so `WHERE table_schema = 'sales'` and `WHERE table_name = 'orders'` found nothing,
  and `schemata` listed only `public`, `pg_catalog` and `information_schema`. Every `information_schema` view on the
  wire is now the engine's own, so `sales.orders` is `orders` in `sales` there as in `tables`, `pg_class` and
  `pg_namespace`; `schemata` lists the schemas `pg_namespace` lists (created, implied by a table or view name, or named
  by a sequence); and every `*_catalog` column names the session's database, as `current_database()` does (the engine
  views named the database file). `columns` keeps PostgreSQL's 44 columns and now also reports `column_default`, the
  identity and generated columns, a `LONG` column as `bigint` (it was `text`) and a `REAL` column as `double precision`. `pg_attribute` describes the
  engine's `REAL` (a double) as `double precision` and `LONG` as `bigint`, as the wire sends their values; they were
  `real` and `text`. The unreachable hand-built `pg_tables`, `pg_class`, `pg_attribute`, `pg_namespace` and other
  legacy handlers were removed (`PgInformationSchemaSchemaTests`, `NpgsqlInformationSchemaSchemaTests`).
- **`information_schema.columns` listed a keyless table's hidden `_rowid` key and no collation.** `GetColumns`,
  `PRAGMA table_info` and the wire's `pg_attribute` hide it; the view now does too (the other columns keep their
  storage positions, so `ordinal_position` still equals `pg_attribute.attnum`), and a `COLLATE` column reports
  `collation_name`. A view over a schema-qualified table (`SELECT … FROM sales.orders`, or `"sales"."orders"`)
  reported every column as `text` in `information_schema.columns`, `GetViews()` and `pg_attribute`, because its source
  was looked up under the local name only; it now takes the base table's types (`InformationSchemaColumnsSchemaTests`).
- **A view in a schema could be created but not read.** `SELECT * FROM sales.big_orders` and
  `SELECT * FROM "sales"."big_orders"` failed with `Unexpected trailing content: '.big_orders'` on both storage
  layouts, because the view expansion only matched an unqualified name. A schema-qualified view now reads as its
  SELECT, alone, with an alias, in a join or a subquery, and after a reopen; it reads as its own name, as PostgreSQL
  names a qualified FROM item by its last part. A view over a table in a schema (`SELECT * FROM sales.orders`)
  also reports that table's columns in its metadata, `information_schema.columns` and `pg_attribute`; it reported
  none (`SchemaQualifiedViewReadTests`).
- **A procedure created in a schema was listed in `public` as `sales.p`.** `information_schema.routines` and
  `parameters`, and `pg_proc` over the PostgreSQL wire, now list `CREATE PROCEDURE sales.p` in schema `sales` as `p`,
  and `pg_get_functiondef` quotes the two parts apart (`"sales"."p"`).
- **`GENERATED BY DEFAULT AS IDENTITY` was read as a `DEFAULT` clause**, so the column reported the default
  `'AS IDENTITY (START WITH …)'` in its metadata and in `pg_attrdef`. It now reports no default, on both layouts and
  after a reopen (`IdentityByDefaultMetadataTests`).
- **PostgreSQL wire: identity and computed columns read as plain columns.** `pg_attribute.attidentity` is now `a`
  (ALWAYS) or `d` (BY DEFAULT), `attgenerated` `s` (STORED) or `v` (VIRTUAL), and a computed column's expression is its
  `pg_attrdef`, so `pg_get_expr` returns it; `information_schema.columns` reports `is_identity`,
  `identity_generation`, `identity_start`, `identity_increment`, `is_generated` and `generation_expression`. A tool
  that leaves such columns out of the INSERT and UPDATE it writes (DB Deck does) no longer writes into them.
- **PostgreSQL wire: `pg_get_constraintdef` wrote a table CHECK as `CHECK (CHECK (credit >= 0))`.** It now writes
  `CHECK (credit >= 0)`.
- **PostgreSQL wire: the key columns of a constraint or index on a directory-storage table with a composite key were
  numbered wrongly.** `conkey` and `indkey` counted the visible columns while `attnum` counts the hidden row id too, so
  a schema comparison read a foreign key of such a table with no columns. They now use each column's `attnum`.
- **PostgreSQL wire: `'\x0102ff'::bytea` stored the byte `0x30`.** PostgreSQL's hex bytea literal, which DB Deck and
  pg_dump write, is now the blob `X'0102ff'`.
- **PostgreSQL wire: `INSERT INTO "inv"."items" … RETURNING *` failed in Npgsql** with `Received unexpected backend
  message DataRow`. Describe resolved only the first part of a quoted schema-qualified table, so it answered NoData
  before Execute sent the row; it now reads the whole name (`NpgsqlDeckSchemaObjectsTests`).
- **A `ULID AUTO` or `GUID AUTO` column is generated on single-file storage, and an identity column keeps its declared
  position.** `CREATE TABLE t (id INTEGER PRIMARY KEY, token ULID AUTO)` read `AUTO` only when a space followed it, so
  a column that ended its definition was not an auto column on a single-file database and stayed NULL after every
  INSERT, while directory storage generated it. A column the INSERT left out was also appended after the supplied
  ones, so `SELECT *` listed the generated column last instead of where the table declares it. Both layouts now
- **A corrupt single-file block is reported instead of "self-healed".** When a block's bytes no longer matched the
  SHA-256 in its registry entry, `SingleFileStorageProvider.ReadBlockAsync` printed "Checksum mismatch ... attempting
  self-heal" to the console, recomputed the checksum from the bytes it had just read, persisted that in the registry
  and returned the bytes: a flipped bit on disk became the new truth and was never seen again. The read now throws
  `ScdbCorruptionException` naming the block and its offset, and leaves the registry as it was. The paths that used to
  rely on the repair now keep the checksum right at the source: a read writes any write still queued before it reads
  (one enqueued between the read's drain and its I/O gate was read as unwritten pages); `UpdateBlockAsync` and
  `GetWriteStream` drain the queue first, so a queued full write no longer lands on top of the delta, and record the
  checksum of what they wrote; `DeleteBlockAsync` writes a queued write of the block before freeing its pages (written
  later, it put the deleted block back in the registry and overwrote whichever block got those pages) and drops the
  cached entry (a read after a delete returned the old bytes instead of `null`); and an incremental `VACUUM` drains
  the queue and updates the cached offset of a block it moves (a later read followed the old, freed pages and returned
  whatever block was written there next). A file copied or left behind while a process was still writing can now
  report such a block where it used to return wrong bytes silently (`SingleFileBlockChecksumTests`).
- **Dotmim.Sync change tracking records changes again.** Every insert, update or delete on a tracked table failed with
  `Invalid value 'SYNC_TIMESTAMP()' for data type Long`: `SYNC_TIMESTAMP()` inside `INSERT … VALUES` or `UPDATE … SET`
  was stored as its own text, and the tracking triggers write exactly that. It is now evaluated wherever an expression
  is, as UTC ticks. Provisioning tracking for a table without a primary key is refused again, as the provider
  documents: the hidden row id such a table gets is not a key sync peers can match rows on. The
  `SharpCoreDB.Provider.Sync.Tests` suite now runs in CI, so a break there shows on the pull request.
- **`UPDATE t SET col = DEFAULT` stores the column's default, as PostgreSQL does.** The keyword was read as a literal:
  on both storage layouts an identity primary key failed with `Column 'id' cannot be NULL`, an identity column that is
  not the key was set to NULL, and a TEXT column declared `DEFAULT 'zz'` stored the text `DEFAULT` (an INTEGER one
  NULL). The keyword now takes what an INSERT leaving the column out would store: an identity (`ALWAYS` or
  `BY DEFAULT`), `AUTO`, `AUTOINCREMENT` or rowid `INTEGER PRIMARY KEY` column draws the next value from the counter
  inserts use, one per updated row, honouring `START WITH`/`INCREMENT BY`, and the counter survives a reopen; a column
  with a `DEFAULT` clause takes that value or expression; any other column becomes NULL; a computed column keeps its
  expression. The same holds in `ON CONFLICT … DO UPDATE SET`, `MERGE … UPDATE SET`, a parameterised UPDATE, an UPDATE
  with a subquery (its `RETURNING` reports the new value) and `ExecuteBatchSQL`. A moved key that another table
  references cascades the value the row was given under `ON UPDATE CASCADE`, and is refused under `NO ACTION`
  (`UpdateSetDefaultTests`).
- **An upsert `DO UPDATE` that changed the primary key duplicated the row after a reopen on directory storage.**
  `ON CONFLICT (id) DO UPDATE SET id = 40` filed the row under 40 but left the old version live in the file, so a
  reopen showed the row under both keys. The old version is now tombstoned (`UpdateSetDefaultTests`).
- **A single-file database that was not closed cleanly could overwrite its own rows on the next write.** The block
  registry reaches the disk on its own timer and on every durable write, the free-space map only on a full flush. A
  process that ended in between (killed, crashed, power lost) left a file whose registry pointed at pages its map
  listed as free, so the next session allocated those pages for a new block (a `CREATE TABLE`, a grown table) and
  overwrote live data. An encrypted file then failed with "The computed authentication tag did not match the input
  authentication tag" on the next read, DELETE or UPDATE of that table, after a "Checksum mismatch ... attempting
  self-heal" line. Not an upgrade problem: 2.3.15 has the same defect, and a clean 2.3.15 file opens and writes
  correctly with this release on both storage layouts. Opening a file now marks every page the registry, the registry
  root and the fixed metadata regions use as allocated, so a file left in that state keeps its rows; a block that was
  already overwritten cannot be recovered (`UncleanExitFreeSpaceTests`).
- **A `GENERATED ALWAYS AS IDENTITY` column refuses an explicit value, as PostgreSQL does.** Every explicit value was
  stored, on both storage layouts. An INSERT that names the column (or, without a column list, supplies a value as far
  as it) now fails with `cannot insert a non-DEFAULT value into column "id"` unless it says `OVERRIDING SYSTEM VALUE`,
  and an UPDATE or upsert `DO UPDATE` that assigns it fails with `column "id" can only be updated to DEFAULT`. A NULL still asks for the generated value, as there is
  no `DEFAULT` inside `VALUES`.
  `OVERRIDING USER VALUE` used to be read past, so the given values were stored; it is now refused as unsupported. A
  `BY DEFAULT` identity takes any value as before. The logical copy behind backup, password change and migration, and
  the Dotmim.Sync row inserts, write `OVERRIDING SYSTEM VALUE`, so they keep the stored keys (`IdentityAlwaysWriteTests`).
- **`CREATE TABLE … AS SELECT` over a DECIMAL column failed on directory storage** with `Type mismatch for column price:
  expected Real, got Decimal`. The copy declared the column REAL from its values; it now declares DECIMAL, keeping the
  exact value as PostgreSQL keeps the type. A REAL column also takes a decimal value (as a double), an INTEGER or BIGINT
  column a whole-number decimal, and a REAL column's text is read in the invariant culture (`'1.5'` was 15 where `,`
  is the decimal separator) (`CreateTableAsSelectDecimalTests`).
- **Single-file storage read every DECIMAL value back as a double after a reopen**: `9.99` came back as
  `9.990000000000000213` (`Double`) and `7` as an `Int32`. The stored digits are now read as a decimal
  (`CreateTableAsSelectDecimalTests`).
- **`pg_attrdef` and `pg_depend` without the `pg_catalog.` prefix were not catalog queries over the PostgreSQL wire.**
  Every other catalog relation was recognised by its bare name; these two went to the engine, which has no such table
  (`PgCatalogServiceTests.TryHandleCatalogQuery_UnqualifiedAttrdefAndDepend_AreCatalogQueries`).
- **PostgreSQL wire: catalog columns arrive in their PostgreSQL types, not all as text.** Every column a
  `pg_catalog` or `information_schema` query, or a session function such as `current_schema()`, returned was
  described as `text` (OID 25), so Npgsql's `GetBoolean` threw on `relhasindex`, and `relnatts`, `attnum` and
  every oid arrived as strings. Each column now has PostgreSQL's type: `oid`, `name`, `int2`, `int4`, `float4`,
  `bool`, `"char"`, `int2vector`, `oidvector`, `int2[]`, `oid[]`, `text[]`, and an information_schema domain's base
  type (`sql_identifier` `name`, `cardinal_number` `int4`, `yes_or_no` and `character_data` `varchar`). A result
  column that references a catalog column keeps its type through an alias, a qualifier, a derived table or a scalar
  subquery; `count(*)`, casts, comparisons, `CASE`, `format_type`, `pg_get_*def` and `has_*_privilege` get their
  result types; anything else stays text. Values are sent in their type in text and binary, through the simple and
  the extended protocol, and a prepared catalog statement is described with its parameters unbound
  (`NpgsqlTypedCatalogTests`, `PgCatalogResultTypesTests`). Npgsql's type loading now lists these types, the arrays
  as `typtype` `a` with their element type. `NpgsqlCatalogToolTests` reads booleans as `True`/`False` where it read
  `t`/`f`.

- **PostgreSQL wire: a database tool's schema reads, re-tested with DB Deck against 2.3.16.** DB Deck (Passenger's
  database tool) showed a table's columns and views after #870, but its keys, indexes, triggers, DDL and schema
  comparison failed. Each read is now a test, with DB Deck's query copied verbatim (`NpgsqlCatalogToolTests`).
  - `value::type` casts are rewritten as `CAST(value AS type)` before the catalog, the session settings or the
    engine read the statement (`PgWireCasts`). Every `::` was refused with 42601, including the
    `a.attidentity::text`, `k.contype::text` and `c.relkind::text` in DB Deck's DDL reads.
  - information_schema queries run over the views' rows, as pg_catalog queries do since #870. The select list, a
    parameterised WHERE, joins between views or to pg_catalog, aggregates (`string_agg(DISTINCT …)`) and ORDER BY
    now behave like ordinary SQL. Before this, `columns` ignored a parameterised WHERE and always sent all 44
    columns. `table_constraints` and `key_column_usage` ran the client's SQL during Describe without its parameter
    values, and the error closed the connection. `triggers`, `views`, `routines`, `parameters`,
    `check_constraints` and `indexes` are now read through the wire catalog too.
  - A single-file database reports its indexes (`IMetadataProvider.GetIndexes`). It had no override, so the
    interface's default answered none, and `pg_index`, `pg_indexes` and `pg_class` listed no index of a single-file
    database. Both layouts now share `MetadataProjection.DescribeIndexes`.
- **`CAST(value AS type)` over a derived table or a join.** The AST parser had no CAST, so
  `SELECT CAST(o.total AS text) FROM (SELECT …) o` was refused ("Expected ) after function arguments"), while the
  same cast over a plain table worked. The catalog rewrite produces exactly that shape, so every catalog query with a
  CAST fell back to the engine and failed with "no such table: pg_class".
- **A correlated subquery's derived table, join condition and recursive CTE read the enclosing row.**
  `(SELECT … FROM (SELECT … WHERE rel = o.id) d)`, `(SELECT … FROM k JOIN a ON a.rel = o.id)` and a recursive CTE
  whose anchor reads `o.keys` failed with "no such column". The derived table ran without the enclosing row, a join
  condition was evaluated without it, and a recursive CTE's arms were run without it. This is the shape the
  correlated `ARRAY(SELECT … FROM unnest(con.conkey) WITH ORDINALITY k(n, o) JOIN pg_attribute a ON
  a.attrelid = con.conrelid …)` takes once rewritten, which pgAdmin, DBeaver and DB Deck use to name a key's columns.
  A window function in such a subquery keeps its value: it was evaluated on the merged inner-and-outer row, where it
  read NULL (`CorrelatedDerivedSourceTests`).
### Added

- **Sequences over the PostgreSQL wire (issue #874 follow-up).** `pg_sequences`, `pg_sequence` and `pg_class`
  answered no sequence rows, so pgAdmin, DBeaver and DB Deck listed none. They are now built from
  `IMetadataProvider.GetSequences()`: a `pg_class` row per sequence (`relkind 'S'`, in its schema's namespace, a stable
  OID), a `pg_sequence` row (`int8`, start, increment, PostgreSQL's default bounds for the direction, cache 1, no
  cycle) and a `pg_sequences` row with `last_value` (NULL before the first `NEXT VALUE FOR`). `pg_namespace` now also
  lists the schemas `GetSchemas()` reports and those a sequence names. Identity columns are not sequence-backed, so no
  `pg_depend` link is invented (`PgSequenceCatalogTests` on both storage layouts with a reopen,
  `NpgsqlSequenceCatalogTests`).
- **`ALTER TABLE … ADD [CONSTRAINT name] UNIQUE | PRIMARY KEY | FOREIGN KEY …` and `DROP CONSTRAINT` for those kinds
  (issue #874 follow-up).** SQLite has none of these statements, so PostgreSQL is the reference; both storage layouts
  share one implementation (`TableKeyAlterations`) and behave identically.
  - `ADD UNIQUE (cols)` validates the stored rows (NULLs are distinct) and refuses a duplicate with PostgreSQL's
    `could not create unique index "name": Key (a)=(1) is duplicated.`; it is then enforced exactly like a UNIQUE
    declared in `CREATE TABLE` (the UNIQUE list and its automatic index on directory storage, the unique-key sets on
    single-file storage).
  - `ADD PRIMARY KEY (cols)` refuses a table that already has one (`multiple primary keys for table "t" are not
    allowed`), a NULL (`column "a" of relation "t" contains null values`) and a duplicate. On a keyless table the
    hidden ULID `_rowid` leaves the table and the stored rows are rewritten under the key, as `CREATE TABLE … PRIMARY
    KEY` stores them: the column becomes the storage key on directory storage, and every key column is recorded on
    single-file storage. A composite key on directory storage is a UNIQUE over its columns beside the row id, as a
    composite key in `CREATE TABLE` is. The key columns become NOT NULL. Directory storage converts COLUMNAR tables
    only; a PAGE_BASED or HYBRID table refuses the statement.
  - `ADD FOREIGN KEY (cols) REFERENCES p [(cols)] [ON DELETE …] [ON UPDATE …]` references p's primary key when no
    columns are named, refuses referenced columns that are not a primary key or UNIQUE (`there is no unique constraint
    matching given keys for referenced table "p"`), validates the stored rows (`insert or update on table "t" violates
    foreign key constraint "name": Key (a)=(9) is not present in table "p".`) and is then enforced with its actions.
  - `DROP CONSTRAINT [IF EXISTS] name [CASCADE | RESTRICT]` drops a UNIQUE, PRIMARY KEY or FOREIGN KEY by its declared
    name or by its deterministic name (`UNIQUE:<t>:<cols>`, `PRIMARY_KEY:<t>`, `FOREIGN_KEY:<t>:<col>:<ref>`), stops
    enforcing it and drops its automatic index; dropping a primary key stores the table keyless again (a new `_rowid`
    per row). A PRIMARY KEY or UNIQUE that a foreign key references is refused (`cannot drop constraint … because other
    objects depend on it`) unless `CASCADE`, which drops the referencing foreign keys too.
  - Every change reaches `GetConstraints`, the `information_schema` constraint views, gRPC `GetSchema`, the
    PostgreSQL-wire `pg_constraint`, `GetCreateTableScript` and the recorded `CREATE TABLE` text (`sqlite_master.sql`,
    which now also loses a dropped column-level `UNIQUE`/`PRIMARY KEY`/`REFERENCES` clause), and survives a reopen
    (`AlterTableKeyConstraintTests`, `AlterKeyConstraintSchemaTests`).
- **Schemas in the metadata contract (issue #874).** `TableInfo.Schema` and `TableInfo.LocalName` split a
  schema-qualified name (`sales.orders` → `sales` + `orders`; an unqualified name is in `public`), while
  `TableInfo.Name` stays the canonical identifier. `IMetadataProvider.GetSchemas()` lists every schema. gRPC gains
  `TableSchema.schema_name` (7) and `SchemaResponse.schemas` (5), and REST `/schema` gains `tables[].schema` and
  `schemas` (`SchemaMetadataTests`, `SchemaCatalogTests`).
- **Sequence metadata: `information_schema.sequences`, `IMetadataProvider.GetSequences()` and gRPC sequences
  (issue #874).** Sequences were persisted with the catalogue since issue #789, but no client could enumerate them, so
  a schema export silently lost every `CREATE SEQUENCE` and its current value.
  - `information_schema.sequences` lists one row per sequence through the normal projection/filter/order path:
    `sequence_catalog`, `sequence_schema`, `sequence_name`, `data_type` (`bigint`), `numeric_precision`,
    `numeric_precision_radix`, `numeric_scale`, `start_value`, `minimum_value`/`maximum_value` (the `bigint` range — the
    engine has no `MINVALUE`/`MAXVALUE`), `increment`, `cycle_option` (`NO`) and the SharpCoreDB extension
    `current_value` (NULL before the first `NEXT VALUE FOR`). Values are integers rather than PostgreSQL's text.
  - `IMetadataProvider.GetSequences()` (default `=> []`) returns `SequenceInfo { Name, Schema, LocalName, StartWith,
    IncrementBy, CurrentValue }` on directory and single-file storage, from the registry the catalogue persists, so a
    reopened database answers the same. `Name` is the flat name `NEXT VALUE FOR` accepts (`sales.seq` for a qualified
    sequence, as `TableInfo.Name` is for tables); `Schema` is `public` for an unqualified one.
    `SequenceInfo.GetCreateScript()` emits `CREATE SEQUENCE name START WITH n INCREMENT BY n`.
  - gRPC (additive): `SchemaRequest.include_sequences = 8` and `SchemaResponse.sequences = 4`
    (`SequenceSchema { schema, name, start_with, increment_by, optional current_value, create_script }`); the .NET
    client takes `GetSchemaAsync(includeSequences: true)`.
- **Computed and identity column metadata (issue #874, sections 3 and 4).** `ColumnInfo` gains `IsGenerated`,
  `GenerationExpression`, `GeneratedStorage` (`STORED`/`VIRTUAL`/`null` when not declared), `IsIdentity`,
  `IdentityGeneration` (`ALWAYS`/`BY DEFAULT`), `IdentityStart` and `IdentityIncrement`, filled by the one projection
  both storage layouts share. `IsAutoIncrement` stays the "generates its own key" flag: true for every identity column,
  and true without `IsIdentity` for a plain `AUTO`/`AUTOINCREMENT`/`SERIAL` key. T-SQL `IDENTITY(seed, step)` is an
  identity column reported as `BY DEFAULT`.
  - The storage keyword and the identity generation are persisted per column, additively: `TableMetadataDto.ColumnGenerationKinds`
    (directory) and `DatabaseCatalogDto.TableColumnGenerationKinds` (single-file). Older databases load unchanged and
    report an identity column as a plain auto-increment key and a computed column without its storage keyword.
  - `information_schema.columns` reports `is_generated = 'ALWAYS'` and `generation_expression` for computed columns,
    `is_identity = 'YES'`, `identity_generation`, `identity_start` and `identity_increment` for identity columns, and
    a SharpCoreDB extension column `generation_storage`.
  - gRPC `ColumnMetadata` gains `is_generated = 12`, `generation_expression = 13`, `generated_storage = 14`,
    `is_identity = 15`, `identity_generation = 16`, `identity_start = 17` and `identity_increment = 18` (additive;
    empty strings and `0` mean "not set"); REST `/api/v1/schema` columns carry the same fields.
- **Declared constraint names for every constraint kind (issue #874).** A `CONSTRAINT name` prefix on a PRIMARY KEY,
  UNIQUE or FOREIGN KEY — table-level or on the column itself — is now kept, as a table CHECK's already was:
  `GetConstraints` (`ConstraintDescriptor.Name`), the five `information_schema` constraint views (including
  `referential_constraints.unique_constraint_name` and a foreign key's `ReferencedConstraint`), the gRPC/REST schema
  and the PostgreSQL-wire catalog report it, and the new `ConstraintDescriptor.IsDeclaredName` says whether a name was
  declared. An unnamed constraint keeps its deterministic name (`PRIMARY_KEY:<table>`, `UNIQUE:<table>:<cols>`, …).
  The names persist on both storage layouts (directory metadata `DeclaredConstraintNames`, single-file catalog
  `TableConstraintNames`); files written before carry none and report exactly what they reported before.

### Fixed

- **The PostgreSQL wire catalog lists a schema-qualified table, view and index in its schema (issue #874 follow-up).**
  `pg_class`, `pg_tables`, `pg_views`, `pg_indexes` and `pg_constraint` put `sales.orders` in `public` under the name
  `sales.orders`, so a tool showed a `public."sales.orders"` that does not exist. Each is now `orders` in the `sales`
  namespace, and `pg_get_indexdef`/`pg_get_constraintdef` quote a qualified name part by part
  (`PgSchemaPlacementTests` on both storage layouts with a reopen).
- **Single-file storage: `CREATE INDEX … ON sales.orders (…)` created no index, and no single-file index was reported
  as metadata.** The table-name pattern took no dot, so the statement succeeded and did nothing; and single-file
  storage had no `IMetadataProvider.GetIndexes`, so its indexes never reached gRPC `GetSchema` or the PostgreSQL-wire
  `pg_class`, `pg_index` and `pg_indexes`. Both layouts now describe indexes with one shared projection
  (`SchemaMetadataTests.CreateIndex_OnAQualifiedTable_IsRecordedAndReported`).
- **A `pg_catalog.`-qualified catalog function over the PostgreSQL wire no longer fails to parse.** The catalog
  rewrite replaced `pg_get_userbyid(relowner)` but left the qualifier, so pgAdmin's
  `pg_catalog.pg_get_userbyid(relowner)` became `pg_catalog.'admin'` and the query failed with 42601. The qualifier is
  now replaced with the call (`NpgsqlSequenceCatalogTests.PgAdminSequenceList_WithoutCasts_ListsTheSchemasSequences`).
- **A schema-qualified name may be quoted part by part (issue #874).** `"sales"."orders"`, `sales."orders"`,
  `"sales".orders`, `[sales].[orders]` and `` `sales`.`orders` `` now name the table registered as `sales.orders` in
  every statement that names a table — `CREATE`/`DROP`/`ALTER TABLE`, `TRUNCATE`, `INSERT`, `UPDATE`, `DELETE`,
  `SELECT … FROM`/`JOIN`, comma joins, `CREATE INDEX … ON`, `CREATE TRIGGER … ON`, `REFERENCES`, views, CTEs and
  `PRAGMA table_info` — on both storage layouts, as do parts with a space (`"my schema"."my table"`). Before, directory
  storage read `"sales"."orders"` as the table `sales` (so `CREATE TABLE "sales"."orders"` created a table called
  `sales`) and single-file storage answered `no such table: sales`. A qualified column still reads as one:
  `"o"."id"` is a column of `o`, and `"sales"."orders"."amount"` / `"sales"."orders".*` are columns of the table. One
  quoted part holding a dot (`"sales.orders"`) still names the same flat key. The statement is read once by one
  shared reader (`SqlQualifiedNames`, on `QualifiedName.Normalize`) before any parser sees it
  (`QuotedQualifiedNameTests`).
- **A schema-qualified table in a JOIN, a view or `PRAGMA table_info` (issue #874).** `FROM sales.orders o JOIN …`
  failed with `Cannot parse FROM clause in JOIN query`, a view over `sales.orders` failed when read
  (`Expected ) after subquery`), and `PRAGMA table_info(sales.orders)` answered no rows because the schema was dropped
  as if it were SQLite's `main.`.
- **`GetCreateTableScript` quotes a schema-qualified name part by part (issue #874).** It wrote `"sales.orders"` and
  `REFERENCES "sales.orders"`, which PostgreSQL reads as one table with a dot in its name; it now writes `sales.orders`,
  or `"my schema"."order items"` when a part needs quoting.

- **information_schema reported `public` + `sales.orders` for a schema-qualified table everywhere but `tables`
  (issue #874).** `columns`, `views`, `indexes`, `triggers`, `table_constraints`, `key_column_usage`,
  `referential_constraints`, `constraint_column_usage` and `check_constraints` now report `table_schema = 'sales'`,
  `table_name = 'orders'` (and the matching `constraint_schema` / `event_object_schema`), so
  `WHERE table_name = 'orders'` finds the table's columns.
- **A schema only a table name implied was invisible (issue #874).** `CREATE TABLE newschema.t2` without
  `CREATE SCHEMA newschema` left `newschema` out of `information_schema.schemata`, and `DROP SCHEMA newschema
  CASCADE` said it did not exist. It is now listed and dropped like a created schema on both layouts, with no
  catalog change, so existing databases report it too.
- **`SELECT NEXT VALUE FOR seq` without an alias (issue #874).** The select list's implicit-alias rewrite read the
  sequence name as an alias (`NEXT VALUE FOR AS seq`) and the statement failed with "unsupported expression: NEXT VALUE
  FOR". The column is now named by its expression text, `NEXT VALUE FOR seq`, as SQLite names an unaliased expression.
- **Schema-qualified sequences (issue #874).** `CREATE SEQUENCE sales.seq` was accepted but `NEXT VALUE FOR sales.seq`
  failed; it now resolves, as do `"sales"."seq"` and a quoted part with a space (`sales."Odd Seq"`), in `CREATE`,
  `DROP` and `NEXT VALUE FOR`. The schema is not checked against `CREATE SCHEMA`.
- **Single-file storage kept a sequence advanced by a SELECT only until close (issue #874).** `SELECT NEXT VALUE FOR
  seq` (or `nextval()`/`setval()` in a SELECT) did not write the catalog block, so a reopen reported and restarted from
  the value before the SELECT; only `NEXT VALUE FOR` inside INSERT/UPDATE was persisted.
- **`GENERATED … AS IDENTITY (START WITH n INCREMENT BY m)` honours its options (issue #874).** The sequence options
  were ignored, so the key started at 1 and stepped by 1 on both storage layouts; PostgreSQL's `START n` /
  `INCREMENT n` spelling is accepted too, and `INCREMENT BY 0` is refused like `IDENTITY(seed, 0)`.
- **`GetCreateTableScript` keeps computed and identity clauses (issue #874).** The script (and the server's
  `create_table_script`) dropped `GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]` and wrote an identity column as
  `AUTOINCREMENT`; it now writes both clauses as declared, including `START WITH` / `INCREMENT BY`, and keeps
  `AUTOINCREMENT` for a plain key, so the script recreates an equivalent table.
- **`information_schema.columns` reports `is_nullable` and `column_default` for single-file tables.** Both were read
  from the directory-storage table type only, so every single-file column answered `is_nullable = 'YES'` and no default.
- **`ALTER TABLE sales.orders RENAME TO orders2` moved the table out of its schema (issue #874).** Both layouts
  registered it as the bare `orders2`, in `public`. An unqualified new name now stays in the table's schema
  (`sales.orders2`), as PostgreSQL renames, and the recorded `CREATE TABLE` text follows; a qualified new name is
  taken as written.
- **A renamed single-file table keeps its identity seed and step.** `ALTER TABLE … RENAME TO` built the renamed table
  without them, so for the rest of the session it stepped by 1 (`100, 101` for `INCREMENT BY 5`) and reported
  the default seed.
- **A statement that writes a computed column is refused, as in SQLite** (issue #874). The explicit value used to be
  ignored and the column recomputed, which hid the mistake. On both layouts and through every statement entry point
  (`ExecuteSQL` with or without parameters, prepared statements, `ExecuteBatchSQL`, `ExecuteBatchPrepared`, and so the
  ADO.NET, EF Core, PostgreSQL wire and gRPC paths): an `INSERT` (VALUES, `INSERT … SELECT`, `WITH … INSERT`,
  `INSERT OR REPLACE`, `REPLACE INTO`) whose column list names a generated column fails with
  `cannot INSERT into generated column "total"`; an `UPDATE`, `UPDATE … FROM` or upsert `ON CONFLICT … DO UPDATE SET`
  that assigns one fails with `cannot UPDATE generated column "total"`, before any row is written. Under the
  PostgreSQL profile the messages are PostgreSQL's (`cannot insert a non-DEFAULT value into column "total"`,
  `column "total" can only be updated to DEFAULT`), and `SET total = DEFAULT` is accepted in every profile.
  An `INSERT` without a column list now supplies values for the non-generated columns only, as SQLite's implicit
  column list does (`INSERT INTO items VALUES (1, 3, 2.5)` for `id, qty, price, total GENERATED …`); a value for the
  generated column is one too many: `table items has 3 columns but 4 values were supplied`. Internal row copies
  (ALTER TABLE rewrites, renames, reopen, backup, password change and crypto migration) are unaffected; the logical
  copy no longer names computed columns. The EF Core provider and the Dotmim.Sync provider leave computed columns out
  of the INSERT/UPDATE statements they write (`GeneratedColumnWriteTests`, `GeneratedColumnSaveChangesTests`,
  `ComputedColumnSyncTests`, oracle corpus `07-generated-column-writes.json`).
- **Computed columns went stale after some updates.** An upsert `ON CONFLICT … DO UPDATE` and
  `IDatabase.UpdateByPrimaryKey` on directory storage, `ExecuteBatchSQL` UPDATE batches on both layouts, and
  `ExecuteBatchPrepared` updates kept the old computed value when a base column changed (`UPDATE items SET qty = 10`
  left `total` at `qty * price` of the old row). Every one now recomputes from the updated row.
- **`GetCreateTableScript` wrote a trailing comma** before the closing parenthesis when the last table constraint was
  a CHECK (`CHECK (amount > 0),\n);`). Table constraints are now joined in one place, so the script is valid SQL for
  any mix of columns, PRIMARY KEY, UNIQUE, CHECK and FOREIGN KEY. Declared names are written back
  (`CONSTRAINT uq_amount UNIQUE (amount)`; a named single-column key is scripted as a table constraint), so the
  script re-executes into a table with the same constraint names (issue #874).
- **`ALTER TABLE` on a schema-qualified table left `sqlite_master.sql` stale** (issue #874): the recorded text was
  looked up under the bare name (`orders` instead of `sales.orders`). On single-file storage every `ALTER TABLE
  sales.orders …` was silently ignored, because the statement patterns accepted a bare table name only; they now
  accept a qualified one, and an `ALTER TABLE` no pattern recognises is refused instead of doing nothing.
- **`ALTER TABLE … ADD CONSTRAINT` / `DROP CONSTRAINT` kept the recorded `CREATE TABLE` text** in step: the text was
  dropped (and `sqlite_master` fell back to a column-only reconstruction without any constraint); the added constraint
  is now written after the last definition and a dropped one is taken out with its comma, by declared name or by the
  deterministic `CHECK:<table>:<n>` name.
- **Single-file `ALTER TABLE t ADD CONSTRAINT uq UNIQUE (c)`** (or `ADD PRIMARY KEY`/`ADD FOREIGN KEY`) added a column
  called `CONSTRAINT`; it is now read as the table constraint it is, on both layouts (see the `ALTER TABLE … ADD … UNIQUE
  | PRIMARY KEY | FOREIGN KEY` entry under Added).
- **Directory `ALTER TABLE … RENAME COLUMN` did not rename the column in the table's UNIQUE constraints**, so the
  constraint kept naming the old column, metadata reported it that way and the generated DDL dropped it; it now follows the
  rename, as on single-file storage.
- **Single-file `ALTER TABLE … RENAME TO` dropped the table's declared CHECK names from the live table** (the renamed
  instance was built without them, so `GetConstraints` reported `CHECK:<table>:<n>` until a reopen); the CHECK and the
  new PRIMARY KEY / UNIQUE / FOREIGN KEY names now move with the table.

## [2.3.16] - 2026-12-22

### Added

- **Live SQLite syntax oracle: every corpus case is checked against real SQLite on both storage layouts.**
  - `SqliteSyntaxOracleTests` loads `tests/Probes/Sqlite/*.json` and runs each script against live SQLite
    (`Microsoft.Data.Sqlite` with the centrally pinned `SQLite` 3.55.0 native library, newer than the SQLite 3.53
    scripts CastleSoft uses) and against SharpCoreDB on directory and single-file storage, comparing rows, errors and
    reopen behaviour. The corpus covers views, qualified stars, `ON CONFLICT`/`RETURNING`, `UPDATE ... FROM`,
    `LIMIT`/`OFFSET` expressions, CTEs (materialized/recursive/with DML), window frames and `FILTER`, RIGHT/FULL
    joins, generated columns, `sqlite_master`/schema pragmas, composite FK actions, quoted identifiers and strict
    `Sqlite`-profile insert errors; the first run immediately found and drove fixes for the gaps below.
  - `ON CONFLICT ... DO UPDATE SET pk = ... RETURNING` returned the pre-update row: the updated row lookup used the
    old key, which no longer exists after a primary-key move.
  - SQLite `UPDATE target SET ... FROM source [alias] [WHERE ...] [RETURNING ...]` is rewritten into a correlated
    update and `RETURNING` now works on an UPDATE holding a subquery (the matched rows are returned after update).
  - `LIMIT`/`OFFSET` accept integer expressions (`LIMIT 1 + 1 OFFSET 1`, `LIMIT 1, 1 + 1`) on both the token and
    AST parser paths; the SQLite 3.49 `if(cond, true, false)` alias of `iif` is supported; SQLite's shorthand
    generated column `c INTEGER AS (expr) VIRTUAL` is recognized alongside `GENERATED ALWAYS AS`.
  - Under the `Sqlite` profile, `INSERT ... SELECT` is checked for arity even when the SELECT returns no rows
    (including `SELECT *` against a known table); an unknown column in an `INSERT` column list is refused with
    SQLite's `table t has no column named c` instead of an `IndexOutOfRangeException`.
  - A correlated subquery's select list can read the enclosing row (`UPDATE t SET v = (SELECT v + u.w ...)`), and a
    quoted qualified wildcard (`SELECT "my table".* ...`) expands to the source's columns instead of one `*` column.
  - Single-file storage keeps a REAL column's storage class across reopen: a whole-number double (`150.0`) was read
    back as Int32 through the JSON row path, so `typeof(r)` answered `integer` while directory storage answered
    `real` (the storage bug CastleSoft reported alongside PR #867).
- **PostgreSQL wire: catalog queries run over catalog rows (issue #868).** `PgCatalogModel` builds `pg_class`,
  `pg_namespace`, `pg_attribute`, `pg_type`, `pg_constraint`, `pg_index`/`pg_indexes`, `pg_attrdef`, `pg_views`,
  `pg_tables`, `pg_trigger`, `pg_proc`, `pg_depend`, `pg_database`, `pg_roles` and the remaining catalog shapes
  from the engine metadata with stable name-derived OIDs. `PgCatalogQuery` rewrites the client's own query over
  these rows as derived tables, executes catalog functions (`format_type`, `pg_get_expr`, `pg_get_indexdef`,
  `pg_get_constraintdef`, `pg_get_viewdef`, `pg_get_triggerdef`, `pg_get_functiondef`,
  `pg_get_function_identity_arguments`, privilege/visibility helpers) as expressions over that metadata, and
  answers array shapes (`array_to_string(ARRAY(...))`, `unnest(...) WITH ORDINALITY`) for the query forms tools
  send. Catalog queries now honour projections, joins, WHERE, ORDER BY and subqueries instead of returning a
  guessed whole catalog table. Tests: `PgCatalogQueryTests` plus the existing `PgCatalogServiceTests` (24 pass).

- **PostgreSQL wire: what a database tool sends before and around its queries.** Found running DB Deck
  (Passenger's database tool), which opens the server as PostgreSQL, against it; pgAdmin and DBeaver send the same.
  - `SET`, `SHOW`, `RESET` and `DISCARD` are answered by the endpoint (`PgWireSessionSettings`). A setting the
    server has no use for (`search_path`, `statement_timeout`, `application_name`, the planner's) is kept and shown
    back. A value it cannot honour (`standard_conforming_strings = off`, a client encoding other than UTF8, a time
    zone other than UTC) is refused with SQLSTATE 0A000 rather than accepted and ignored; an unknown setting is
    42704. Settings given at connect (`options='-c name=value'`) are applied as PostgreSQL applies them, and the
    reported ones are sent as ParameterStatus when they change. All of these were "Unsupported SQL statement".
  - Read-only connections and transactions: `default_transaction_read_only` (also at connect),
    `SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY`, `SET TRANSACTION READ ONLY` and `BEGIN READ ONLY` make
    the connection refuse writes with PostgreSQL's 25006 ("cannot execute INSERT in a read-only transaction").
    They were accepted and ignored, so a read-only connection could write. DB Deck holds its read-only
    connections, including the one it gives AI agents, by exactly these.
  - `EXPLAIN` answers in PostgreSQL's `QUERY PLAN` column, as text or (`FORMAT JSON`) as PostgreSQL's JSON plan,
    built from the engine's own plan. `ANALYZE` and the YAML and XML formats are refused (0A000).
  - `pg_database` lists the session's database, in the columns the query selects.
- **Server: `BindAddress` now binds gRPC and the HTTPS API too.** They listened on every interface whatever it said,
  so a server bound to `127.0.0.1` was still reachable from the network; only the PostgreSQL-wire listener honoured
  it.

- **SQLite's schema tables: `sqlite_master` as a real table, CREATE TABLE text, and the schema pragmas.**
  - `sqlite_master` / `sqlite_schema` is a table of `type, name, tbl_name, rootpage, sql` rows that any SELECT reads:
    a projection, WHERE, GROUP BY, `count(*)`, a subquery or a join. Both storages answered with a handler that read
    only `type = '…'` and `name = '…'`, returned every column whatever the select list named, and gave
    `CREATE TABLE t (...)` as the text; the ADO.NET provider answered every such query with `name` and `type`
    (`'TABLE'`) alone. Indexes (the automatic `sqlite_autoindex_<table>_<n>` ones included) are listed, and
    `count(*)` no longer answers no row.
  - Each table keeps its CREATE TABLE text as SQLite stores it (`ITable.CreateSql`, persisted in both layouts' schema
    metadata; additive, older databases have none and report what their columns describe). ALTER TABLE edits it as
    SQLite does: ADD COLUMN, DROP COLUMN, RENAME COLUMN (constraints included) and RENAME TO.
  - `PRAGMA table_info` reports what the CREATE text declares: the declared type as written (`INT`, `VARCHAR(20)`,
    empty when none), `notnull` only for a declared NOT NULL (an `INTEGER PRIMARY KEY` reported 1), the DEFAULT as
    written (`'x'` was `x`; `1 + 2` was `3`; `CURRENT_TIMESTAMP` was NULL), each column of a composite primary key's
    position (directory storage reported 0), and `cid` from 0 on a table without a primary key (it started at 1).
    A view answers with its columns and their declared types.
  - `PRAGMA index_list`, `index_info` and `foreign_key_list` are answered with SQLite's rows and order (they were
    refused on both storages), and so are the table-valued forms `pragma_index_list(…)`, `pragma_index_info(…)` and
    `pragma_foreign_key_list(…)`. A table-valued pragma may take a column of another source as its argument:
    `FROM sqlite_master m JOIN pragma_table_info(m.name) p` reads every table's columns.
  - A select-list item with a word operator after its first operand (`name LIKE 't%'`, `a IS NULL`, `a BETWEEN 1 AND
    2`, `a IN (…)`) is read as an expression by the AST parser; it was refused as trailing content.
  - Tests: `SqliteSchemaIntrospectionTests` (102 SQLite 3.53 scripts on both storages, reopen after ALTER and RENAME
    TO, ADO.NET); 179 of its 210 cases fail before this change.
- **Composite foreign keys, and SQLite's `ALTER TABLE … ADD` forms.** `FOREIGN KEY (x, y) REFERENCES p (a, b)` is
  read on both storages — directory storage refused it ("Invalid FOREIGN KEY column reference: (x,") and single-file
  storage dropped it without an error — and enforced over all its columns: INSERT and UPDATE of the child check the
  whole key, and DELETE and UPDATE of the parent apply CASCADE, SET NULL or refusal to every key column. A NULL in any
  key column references nothing, as in SQLite. `ForeignKeyConstraint` gains `ColumnNames` / `ReferencedColumnNames`
  (written only for a composite key, so single-column metadata is unchanged), `KeyColumns`, `ReferencedKeyColumns`
  and `SetColumns`; `ConstraintDescriptor` gains `ReferencedColumns`, and information_schema, the DDL generator and the
  server's schema report every referenced column. A key column that is not a column of the table is refused, as
  SQLite refuses it. `ALTER TABLE t ADD c INTEGER` (no COLUMN keyword) and `ADD c` (no type) work on both storages.
  Pinned by `SqliteDdlCompatibilityTests`: 62 SQLite 3.53 scripts on both storages plus reopen checks; 58 of its 128
  cases fail before.
- **Views read anywhere a table is read; `t.*`; ON CONFLICT targets; and SQLite's INSERT refusals under the `Sqlite` profile.**
  - A view is expanded wherever a statement reads it, before the statement runs: in an aggregate (`count(*)`,
    `max(a)`, `GROUP BY` over a view answered no row), a join, a subquery, a CTE, a UNION arm and another view's
    body (each was `no such table: v`). An alias (`FROM v AS w`), a declared column list and a view body that starts
    with `WITH` are honoured. A table or CTE of the same name still wins, and a write to a view is refused with
    SQLite's `cannot modify v because it is a view` (it was `no such table: v`).
  - `t.*` in a select list reads every column of source `t` (a table, CTE, derived table or view); the newer parser
    left the star unread, so `SELECT v.* FROM v`, and a view or subquery whose list is `t.*, u.c`, were refused.
    `SELECT *` over a join with a view that selects `*` no longer repeats the view's columns.
  - `ON CONFLICT … DO UPDATE` that changes the conflicting row's primary key kept the row in directory storage: the
    row was filed under its old key and read as deleted (`ON CONFLICT (b) DO UPDATE SET a = 9` left the table empty).
  - An ON CONFLICT target matches a key whatever its column order, as in SQLite: `ON CONFLICT (b, a)` names
    `PRIMARY KEY (a, b)` or `UNIQUE (a, b)` (it was refused as a duplicate key).
  - Under `SqlDialect = Sqlite` only (spec 010: Native is SQLite plus extensions, Sqlite is strict), SQLite's
    refusals with SQLite's messages: a VALUES tuple or SELECT row whose length is not the column count
    (`table t has 3 columns but 2 values were supplied`, `1 values for 2 columns`), tuples of different lengths
    (`all VALUES must have the same number of terms`), an empty tuple, and an ON CONFLICT target that is no
    PRIMARY KEY, UNIQUE constraint or unique index (`ON CONFLICT clause does not match any PRIMARY KEY or UNIQUE
    constraint`, or `no such column: zz`). Native keeps filling missing values with NULL and finding no conflict
    on such a target.
  - Tests: `SqliteViewAndInsertShapeTests` (113 SQLite 3.53 scripts, both storages; 152 of 230 cases fail before).
- **Dialect-profile foundation (issue #839, spec 010 Phase 2).**
  - `SqlDialectKind` (`Native`, `Sqlite`, `Postgres`, `TSql`) and `Services.DialectProfile` (`For`,
    `EnsureImplemented`, `SupportsSqliteRowIdNames`, `ImpliesSqliteIntegerAffinity`, `IsImplemented`).
  - `DatabaseConfig.SqlDialect` (default `Native`): `Sqlite` implies `UseSqliteIntegerAffinity = true`
    (declared `INTEGER` maps to 64-bit `DataType.Long` on both storages) and combines with
    `SqliteRowIdMode`; `Native` keeps its existing opt-in behaviour. `Postgres` and `TSql` are declared
    profiles but fail closed at database creation with an actionable `NotSupportedException` naming Phase
    3/4 until their semantics are implemented.
  - Connection-string support: `ConnectionStringBuilder.Dialect` parses/builds
    `Dialect=Native|Sqlite|Postgres|TSql` (with PostgreSQL/SQL Server aliases), and
    `DatabasePool.GetDatabase(connectionString)` creates and keys pooled connections by that dialect.
    `SqlDialectFactory.Create(SqlDialectKind)` maps the profile kind to the dialect formatter.
  - Tests: `DialectProfileTests` (Native/Sqlite affinity on both storages, unsupported-profile rejection,
    SQLite profile + VirtualInteger rowid, connection-string/pool selection and factory mapping).
- **PostgreSQL dialect profile — Phase 3a (issue #847).**
  - `SqlDialectKind.Postgres` is now implemented and no longer fails closed: opens/creates databases on both
    storages with 32-bit `INTEGER` mapping.
  - PostgreSQL `expr::type` casts are rewritten to ANSI `CAST(expr AS type)` (including chained casts) while
    Native/SQLite keep the explicit refusal.
  - `SERIAL`/`SERIAL4`/`BIGSERIAL`/`SERIAL8`/`SMALLSERIAL`/`SERIAL2` map to their integer types with implicit
    auto-increment; PostgreSQL SQLite-rowid names (`rowid`/`oid`) are refused rather than rewritten.
  - Scalar functions `NOW()`, `gen_random_uuid()`, `lastval()` and a `to_char(value, pattern)` subset work through
    the shared scalar/AST evaluator (and `SqlFunctions`).
  - Tests: new `PostgresProfileTests` (both storages: opening/Int32, casts, SERIAL, functions, rowid refusal);
    updated `DialectProfileTests` / `ProviderDialectSelectionTests` (TSql remains fail-closed).
  - **Phase 3 complete (issue #847):** dollar-quoted strings (`$$…$$`, `$tag$…$tag$`), positional `$1` parameters in
    embedded queries, `ILIKE`, `DELETE … USING`, `nextval()`/`currval()`/`setval()`/`lastval()` over the persisted
    sequence catalog, PostgreSQL default NULL ordering (`ASC` → `NULLS LAST`, `DESC` → `NULLS FIRST`) and
    case-sensitive `LIKE`. PostgreSQL error wording for missing relations/columns/rowid names
    (`relation "x" does not exist`, `column "rowid" does not exist`). The checked-in differential probe cases in
    `tests/Probes/Postgres/probes.json` are asserted against SharpCoreDB (`PostgresDifferentialProbeTests`) and
    verified against a disposable real PostgreSQL container by `scripts/run-postgres-probe.ps1`.
- **T-SQL dialect profile — Phase 4 (issue #848).**
  - `SqlDialectKind.TSql` is now implemented and selectable via `DatabaseConfig.SqlDialect`, connection strings
    (`Dialect=TSql` / `sqlserver` / `mssql`), provider/EF and `ServerConfiguration.Databases[].Dialect`.
  - Grammar: `TOP`/`TOP (n)` (rewritten to `LIMIT`), `[ident]`, `DECLARE @var`/`SET @var`, `IDENTITY(seed, step)`
    (real seed/step persisted per column on both storages and across reopen), `OUTPUT INSERTED/DELETED`
    (insert/update/delete rewritten to `RETURNING`), existing
    `MERGE`, `OFFSET … FETCH NEXT … ROWS ONLY`, `GO` batch splitting (sync/async, directory and single-file), and
    `UPDATE/DELETE … FROM` join rewrites.
  - Semantics: T-SQL `+` string concatenation, case-insensitive `LIKE`/identifiers, SQLite-compatible NULL ordering,
    and SQL Server error wording (`Invalid object name 'x'.`, `Invalid column name 'rowid'.`).
  - Functions/catalogs: `LEN`, `ISNULL`, `GETDATE`/`GETUTCDATE`/`SYSDATETIME`, `DATEADD`, `DATEDIFF`,
    `CONVERT`, `SCOPE_IDENTITY()`, `OBJECT_ID()`, `DB_NAME()`, `SCHEMA_NAME()`, `TYPE_NAME()`,
    `@@IDENTITY`/`@@ROWCOUNT`, plus `sys.tables`, `sys.columns` (with `is_identity`), `sys.objects`,
    `sys.views`, `sys.indexes`, `sys.procedures`, `sys.schemas`, `sys.databases`, `sys.types` and the existing
    `INFORMATION_SCHEMA` views.
  - Per-session dialect selection on the shared server handle: `ClientSession.Dialect` / `Services.DialectContext`
    push the session profile for each statement without reopening the database. Select it with gRPC
    `ConnectRequest.ConnectionProperties["dialect"]`, binary startup parameter `dialect` or
    `options=-c dialect=TSql`, WebSocket auth `dialect`, or REST header `X-SharpCoreDB-Dialect` / `?dialect=`; T-SQL
    `@variables` are isolated per session id.
  - Differential probes: `tests/Probes/Tsql/probes.json` (11 cases, including `IDENTITY(10,5)` and `sys.views`)
    asserted by `TsqlDifferentialProbeTests` and re-runnable against a disposable SQL Server container with
    `scripts/run-tsql-probe.ps1`; the runner batches `CREATE VIEW/PROCEDURE/FUNCTION/TRIGGER` separately so SQL
    Server accepts them. Tests: `TsqlProfileTests` and `TsqlPhase4CompletionTests`.
  - Coverage/mutation hardening: new `engine-dialects` (nightly) and `server-dialect-selection` (pr) Stryker slices
    cover the T-SQL/PostgreSQL services and the session dialect parser; tests now cover zero/descending identity
    seeds and steps, `GO` repeat counts/comments/quotes, every `DATEADD`/`DATEDIFF` unit alias,
    `CONVERT`/`@@ROWCOUNT`/variable errors, quoted catalog objects/procedures, comma `UPDATE/DELETE ... FROM`,
    and all session-dialect aliases/startup options (including malformed input). `sys.objects` now also lists
    procedures.
- **Rowid follow-ups: cached virtual rowid max, `SELECT *` view projection, `pragma_table_info(...)` (issues #850–#852).**
  - `VirtualInteger` tables cache the highest virtual rowid (`_virtualRowIdMaxCache`) on both storage layouts so
    single-row INSERTs no longer scan the table; the cache advances on inserts (including explicit rowids), is
    invalidated on updates/deletes/schema rewrites/rollbacks, and preserves SQLite `max + 1` semantics after
    deleting the highest row.
  - A view defined as `SELECT * FROM t` now projects each column once (`v.a, a, v.b, b` duplicate keys removed)
    on both storages.
  - SQLite's table-valued `pragma_table_info('t')` / `pragma_table_info(?)` form is rewritten to a derived
    table and supports WHERE/ORDER/aliases, matching `PRAGMA table_info` rows and returning no rows for a
    missing table.
  - Tests: `RowIdFollowupTests` (6 cases, both storages).
- **Keyless-table rowid migration helper (issue #849, spec 010 Phase 5).**
  `db.MigrateKeylessRowIds(new RowIdMigrationOptions { AddVirtualIntegerRowId = true })` migrates pre-existing
  keyless tables on both storage layouts: adds/backfills the persisted hidden virtual integer rowid
  `__scdb_vrowid` (sequential `1..n`/max+1) and adds the hidden ULID `_rowid` with generated values to legacy
  single-file keyless tables that lack it. Explicit-primary-key tables are left alone; schema and rows persist
  across reopen; the helper is idempotent, refuses read-only databases, and returns a `RowIdMigrationReport`
  with scanned/migrated tables and backfilled row counts. Tests: `RowIdMigrationTests` (both storages,
  reopen, idempotence, legacy single-file schema, read-only refusal); docs updated in `docs/manual/migration.md`.
- **Dialect and SQLite rowid selection through ADO.NET, EF Core and server configuration (issue #839, spec 010 Phase 5 wiring).**
  `ConnectionStringBuilder` and `DatabasePool` now parse/build `Dialect=` and `SqliteRowIdMode=`
  (`NativeUlid`/`VirtualInteger`); the ADO.NET `SharpCoreDBConnectionStringBuilder` exposes typed
  `Dialect`/`SqliteRowIdMode` properties, `SharpCoreDBConnection` passes the config into pooled and read-only
  opens (the instance pool keys non-default profiles separately), and EF Core uses the same core builder /
  config. `DatabaseInstanceConfiguration.Dialect` and `SqliteRowIdMode` configure each server-hosted
  database; the not-yet-implemented `TSql` profile fails closed at startup (and provider open) with a clear
  `NotSupportedException`. Tests: `ProviderDialectSelectionTests`, `ServerDialectConfigurationTests` and
  extended `DialectProfileTests`.
- **`VirtualInteger` rowid answers as SQLite does in every clause and on every write (issue #839).**
  With `SqliteRowIdMode.VirtualInteger`, 74 of 172 SQLite-generated cases failed on both storages; all pass now.
  - A rowid named outside the select list is read: `ORDER BY rowid` sorted nothing, and `max(rowid)`,
    `IN (SELECT rowid …)` and a correlated `t2.rowid = t.rowid + 1` matched no row.
  - A rowid a statement sets is checked as SQLite checks it: a value in use is `UNIQUE constraint failed: t.rowid`
    (an UPDATE row by row in rowid order, so `SET rowid = rowid + 1` fails and `rowid + 10` does not), a value that
    is not an integer (or NULL in an UPDATE) is `datatype mismatch`, and `2.0` is rowid 2. Duplicate rowids were
    stored without an error. The check runs only for a statement that names the rowid.
  - `INSERT OR REPLACE`, `INSERT OR IGNORE` and `ON CONFLICT (rowid) DO NOTHING | DO UPDATE … WHERE …` act on the
    row holding the rowid; they inserted a second row with it, or left the old row unchanged.
  - The rowid resolves in a view and a CTE body (`no such column: rowid` before), and `RETURNING rowid` after an
    UPDATE returns it.
  - `SELECT rowid, *`, `RETURNING *` and `SELECT *` over a GROUP BY or a subquery no longer show `_rowid` or
    `__scdb_vrowid`.
  - Tests: `SqliteRowIdTests` (168 SQLite 3.53 cases plus reopen and schema discovery, both storages).
- **Virtual rowid columns resolve in JOIN queries (issue #839, spec 010 Phase 1 follow-up).**
  `rowid`/`oid`/`_rowid_` (and `_rowid`) selected or filtered on either side of an inner/outer/comma join now
  read the hidden storage column on both directory and single-file tables; previously the join path read rows
  without hidden columns and failed with `no such column: __scdb_vrowid`. Covered by
  `VirtualRowIdTests.VirtualRowId_IsSelectableInAJoin` (both storages, SELECT list and WHERE).
- **Native ULID row identity parity, persisted virtual SQLite rowid and ULID SQL functions (issue #839, spec 010).**
  - **Single-file AUTO-ROWID parity:** a keyless table created through the single-file DDL now receives the same
    hidden first-column ULID `_rowid` (`DataType.Ulid`, auto, primary key) as directory storage; inserts generate
    `Ulid.NewUlid()`, `_rowid` persists with the row and is inferred on reopen, `SELECT *`/metadata/`PRAGMA
    table_info` hide it, and `SELECT _rowid`, `WHERE _rowid = …`, UPDATE and DELETE by `_rowid` work. Metadata
    `RowIdColumn` now reports `_rowid` for single-file keyless tables too.
  - **`DatabaseConfig.SqliteRowIdMode`:** `NativeUlid` (default, unchanged) refuses `rowid`/`oid`/`_rowid_` on
    keyless tables with a clear error; `VirtualInteger` adds the persisted hidden `DataType.Long` column
    `__scdb_vrowid` to new keyless tables on both storages. It is assigned `max + 1` on INSERT (SQLite semantics
    without AUTOINCREMENT), never changes on UPDATE, persists across reopen, is hidden from `SELECT *`, metadata,
    `PRAGMA table_info`, `GetSchema` and INSERT arity, and drives `rowid`/`oid`/`_rowid_`, `WHERE`/`ORDER BY`/
    aggregates/UPDATE/DELETE and `last_insert_rowid()`. `_rowid` remains the native ULID; tables with
    `INTEGER PRIMARY KEY` are unchanged.
  - **ULID SQL functions:** `ULID()`/`ULID_NEW()`/`NEWULID()` create a new 26-character ULID;
    `ULID_EPOCH(ulid)` returns the embedded 48-bit Unix epoch in milliseconds; `ULID_TIMESTAMP(ulid)` returns
    UTC ISO-8601 `yyyy-MM-ddTHH:mm:ss.fffZ`; `NULL`/invalid input returns `NULL`. Available in SELECT, WHERE,
    ORDER BY, UPDATE and INSERT on both storages.
  - **Dialect roadmap:** `specs/010-dialect-profiles-ulid-rowid/spec.md` records the conflict matrix and phased
    plan for per-session Native/SQLite/PostgreSQL/T-SQL dialect profiles (no global mixed flags; no per-statement
    auto-detection). Issue #839 shares the design with `@CastleSoft` for review.
  - Tests: `SingleFileRowIdTests`, `VirtualRowIdTests`, `UlidSqlFunctionTests`; existing `RowIdTests`,
    `AutoRowIdTests`, `ClientMetadataIdentityTests` and the SQLite sweep remain green.
- **Cryptographic agility (issue #767) — phase P1: closed suite registry, policy and adapters (no wire change).**
  - New `SharpCoreDB.Services.Cryptography` namespace: closed numeric suite IDs (`AeadSuiteId`, `KdfSuiteId`,
    `KeyWrapSuiteId`, `SignatureSuiteId`, `HashSuiteId`), role contracts (`IAeadSuite`/`IAeadCipher`, `IKdfSuite`,
    `IKeyWrapSuite`, `ISignatureSuite`, `IHashSuite`) and `CryptoSuiteRegistry` (`Require*`/`TryGetAead`); unknown
    ids throw `UnknownCryptoSuiteException`, unavailable platforms throw `UnsupportedCryptoSuiteException`.
  - Built-in suites: `Aes256GcmV1`, `ChaCha20Poly1305V1`, `Pbkdf2Sha256V1`, `Pbkdf2Sha512V1`, `HkdfSha256V1`,
    `Aes256GcmWrapV1`, `EcdsaP256Sha256V1`, `Sha256V1`, `Sha512V1`.
  - `CryptoPolicy` (allowed read suites, write suite, write KDF, revoked suites, `AllowRevokedForMigration`,
    `RequireHybridWrap`, `MinKeyBits`, `AutoUpgradeOnOpen`) with fail-closed validation and
    `RevokedCryptoSuiteException` (message names `UpgradeCryptoSuiteAsync`); exposed as `DatabaseOptions.CryptoPolicy`
    (default writes the legacy AES-256-GCM suite).
  - `AesGcmEncryption`, `CryptoService` and `BufferedAesEncryption` now resolve their ciphers, KDF and key wrap
    through the registry; the legacy v2 wire format (`[nonce(12)][cipher][tag(16)]`, 60-byte wrapped DEK, PBKDF2
    SHA-256 600k) is byte-identical and the span hot paths stay allocation-free.
  - Tests: `CryptoAgilityRegistryPolicyTests`, `CryptoAgilityAeadAdapterTests`, `CryptoAgilityKdfHashTests`,
    `CryptoAgilityLegacyTests` (register/policy fail-closed, adapter compatibility, KDF/wrap/hash/signature vectors,
    legacy single-file header v2 round-trip, zero-allocation span paths).
- **Cryptographic agility (issue #767) — phases P2–P5: agile v3 format, suite migration, hybrid wrap/signatures, server credentials.**
  - **Agile v3 single-file format (opt-in via `CryptoPolicy.WithFormatV3()`):** `FormatVersion = 3`,
    `EncryptionMode = 3`, a checksum-verified TLV `CryptoBootstrap` (`SCCB`, random file id, closed suite ids,
    key id, wrap list with SHA-256 checksum and wrap AAD over the core + wrap metadata) placed after the 512-byte
    header; WAL layout starts after the bootstrap. v3 frames dispatch through the bootstrap's AEAD suite
    (`SuiteFrameCipher`) with AAD binding the format version, suite id, key id, file id and a context tag
    (`region`/`wal`/`block`), so tampered or swapped metadata fails closed. Legacy v2 files remain readable.
  - **Directory `.crypto` bootstrap:** directory databases with the v3 policy write a `.crypto` bootstrap beside
    `.salt` holding the DEK wrap; `DatabaseProbe.Identify` reports the AEAD/KDF suites and wrap count of v3 files
    and `.crypto` directories without a password; `GetCryptoInfo()` returns `CryptoInfo` (format, suites, key id,
    wraps, allowed/revoked policy).
  - **O(1) password change:** single-file v3 and directory `.crypto` rewrap only the password wrap (blocks stay
    byte-identical, header rotation counter/key id bumps).
  - **Suite migration (`UpgradeCryptoSuiteAsync(targetSuite, CryptoMigrationOptions)`):** single-file re-encrypts
    every block into a v3 temp file under the target suite, verifies it under a target-only policy and swaps it in
    with the original kept as `.backup.scdb`, reloading the open handle; directory copies logically into a sibling
    temp directory with a target-suite `.crypto`, verifies and swaps atomically keeping `.backup`; checkpoint
    callbacks support crash testing. Revoked suites fail closed with `RevokedCryptoSuiteException`
    (`UpgradeCryptoSuiteAsync` named); an admin policy with `AllowRevokedForMigration` can open a revoked file to
    migrate it.
  - **Hybrid cryptography (P4):** `HybridMlKem768EcdhP256WrapV1Suite` (ML-KEM-768 + ECDH P-256 combined through
    HKDF-SHA256, DEK wrapped with AES-256-GCM, capability-probed) and `CompositeMlDsa65EcdsaP256V1Suite`
    (Composite ML-DSA-65 + ECDSA P-256); unsupported platforms throw `UnsupportedCryptoSuiteException`.
  - **Server credentials (P5):** configured-user passwords use versioned PHC-style hashes
    (`pbkdf2-sha256$<iterations>$<salt>$<hash>`, 600k iterations) with fixed-time verification; legacy SHA-256 hex
    hashes keep working during the compatibility window; `JwtTokenService` accepts a signing-key ring and emits
    `kid`, validating against any ring key (legacy no-`kid` tokens honour `allowLegacyTokens`); default
    `MinimumTlsVersion` is `Tls13`.
  - Tests: `CryptoAgilityV3BootstrapTests`, `CryptoAgilityV3SingleFileTests`, `CryptoAgilityV3PolicyTests`,
    `CryptoAgilitySwapSingleFileTests`, `CryptoAgilitySwapDirectoryTests`, `CryptoAgilitySwapCrashTests`,
    `CryptoAgilityHybridTests` (22 crypto-agility tests) and `CryptoAgilityServerTests`; plan status updated.
- **EF Core temporal period mappings (issue #802).**
  - `HasPeriodStart()` / `HasPeriodEnd()` model-builder extensions (in the `Microsoft.EntityFrameworkCore` namespace)
    map regular CLR properties to a temporal entity's period columns; the model customizer requires a valid
    DateTime/DateTimeOffset pair outside the primary key, marks the entity temporal and configures the period columns
    as database-generated, read-only (`BeforeSaveBehavior`/`AfterSaveBehavior = Ignore`).
  - The DDL generators (`SharpCoreDBDatabaseCreator` and `SharpCoreDBMigrationsSqlGenerator`) create the history table
    `<table>_History` with the same column shape; period columns are stored as round-trip ISO-8601 text
    (`yyyy-MM-ddTHH:mm:ss.fffffffZ`), the exact shape of the entity's DateTime value converter, so lexical order is
    time order and `TemporalAsOf` filters translate as ordinary LINQ comparisons.
  - The write path keeps the history: INSERT stamps the open period (`PeriodStart = now`,
    `PeriodEnd = 9999-12-31T23:59:59.0000000Z`), UPDATE/DELETE first copy the current version into `<table>_History`
    with `PeriodEnd = now` (keeping the row's original `PeriodStart`, read back from the table when the tracked
    entity does not carry it), and UPDATE re-opens the row's period.
  - Query operators `TemporalAll()` and `TemporalAsOf(pointInTime)` on the entity's `DbSet` root: `TemporalAll`
    returns the current rows plus all historical versions, `TemporalAsOf` returns the versions valid at the given
    point in time; both compose with LINQ (`Where`, `OrderBy`, `AsNoTracking`, projections). Apply them to the
    `DbSet` query root before other operators.
  - `TemporalPeriodMappingTests` (6/6): insert stamps the generated period, update and delete close the previous
    version into the history table, a half period mapping is rejected, `TemporalAll` returns current and historical
    rows (use `AsNoTracking` or a fresh context to materialize two versions with the same key), and `TemporalAsOf`
    returns the version valid at the point in time.
- **ANSI SQL Phase 5b: savepoints — `SAVEPOINT`, `RELEASE SAVEPOINT`, `ROLLBACK TO SAVEPOINT` (issue #789, item E2).**
  - The three statements now run inside an active transaction on both storage layouts instead of raising
    `NotSupportedException`; `SAVEPOINT` without `BEGIN` is rejected with a clear message.
  - Per-layout snapshots, because neither engine has nested transactions or an undo log: the **directory** layout
    snapshots its write-behind storage transaction buffers (appends, in-place overwrites, delete tombstones —
    `Storage.CaptureTransactionSavepoint`/`RestoreTransactionSavepoint`), which is the complete picture of the work
    done since the savepoint; **single-file** storage snapshots every table's visible rows and restores them.
  - Semantics: `ROLLBACK TO SAVEPOINT` undoes the inserts, updates and deletes made after it and keeps the savepoint
    (discarding later savepoints); `RELEASE SAVEPOINT` keeps the work; same-name savepoints shadow each other; the
    snapshots are discarded by commit or rollback.
  - `AnsiPhase5SavepointTests` 16/16 (rollback/release of INSERT/UPDATE/DELETE, nesting, shadowing, no-PK tables,
    outside-transaction and unknown-savepoint errors on both layouts); `AnsiPhase5Tests` 14/14.
  - `CONFORMANCE.md`: E2 moves from "Not supported" to "Supported" — **every Core area of the profile is now
    Supported** and the open Core gaps section is empty.
- **ANSI SQL Phase 4j: foreign-key enforcement — orphan INSERT rejection and referential actions (issue #789, item D1).**
  - `INSERT` validates every foreign key on both layouts: a non-NULL value that does not exist in the referenced table
    is rejected (`FOREIGN KEY constraint failed…`), and a batch is validated before its first row is written.
  - Referential actions now execute on `DELETE` and `UPDATE` of the referenced key: `ON DELETE`/`ON UPDATE CASCADE`
    propagates to child rows, `SET NULL` clears the child reference, and `RESTRICT` / `NO ACTION` (the default)
    rejects the statement while a child row references the key; cascades run recursively with a depth guard.
  - A child `UPDATE` that changes its foreign-key column is validated against the parent, and a computed key value is
    coerced to the child column's declared type (`ON UPDATE CASCADE` with an `UPDATE p SET id = 5`).
  - `DEFERRABLE INITIALLY DEFERRED` is still accepted on the definition; checks run immediately at statement time.
  - One implementation for both layouts (`SqlForeignKeyEnforcement`, hooked at the shared parser's INSERT/UPDATE/DELETE
    paths): tables without foreign keys pay one scan of the foreign-key lists and allocate nothing, so the allocation
    canary tests stay green. `AnsiPhase4jTests` 12/12 (orphan INSERT, RESTRICT, CASCADE, SET NULL, ON UPDATE CASCADE,
    DEFERRABLE acceptance; both storages).
  - `CONFORMANCE.md`: D1 moves from "Not supported" to "Supported" — E2 (savepoints) is now the only open Core gap.
- **ANSI SQL Phase 4i: schemas — `CREATE SCHEMA`, `DROP SCHEMA`, schema-qualified names (issue #789, item D11).**
  - `CREATE SCHEMA [IF NOT EXISTS] name [AUTHORIZATION owner]` registers a schema; `DROP SCHEMA [IF EXISTS] name
    [CASCADE|RESTRICT]` removes it — RESTRICT (the default) refuses a non-empty schema and CASCADE drops its tables
    (through single-file storage's own drop path there, so a `.scdb` file is never the deletion target).
  - Schema-qualified table names `s1.t` now work through UPDATE and DELETE as well as CREATE TABLE, INSERT, SELECT and
    DROP TABLE on both layouts; `information_schema.schemata` lists the created schemas and
    `information_schema.tables` splits a qualified name into `table_schema` + `table_name`.
  - The schema registry persists with the catalog on both layouts (`DatabaseCatalogDto.Schemas`, restored by
    `CatalogSnapshot`), so a reopened database keeps its schemas.
  - `AnsiPhase4iTests`: three statement sets, reopen persistence and the error cases on both storages (10/10).
  - `CONFORMANCE.md` updated: D11 moves from "Not supported" to "Supported" — D1 (FK enforcement) and E2 (savepoints)
    remain the open Core gaps.
- **ANSI SQL Phase 6: declared conformance profile in `CONFORMANCE.md` (issue #789).**
  - `CONFORMANCE.md` declares the target profile: ISO/IEC 9075:2023 Core, sectioned like the issue #789 audit (A–E),
    with a status (`Supported` / `Partial` / `Not supported`) and the pinning test classes per area — plus a closed
    list of optional packages: T121 WITH, T611 OLAP and grouped operations as Supported, SQL/PSM procedures as
    Partial, and SQL/JSON, SQL/XML, system-versioned temporal tables and `MATCH_RECOGNIZE` declared out of scope.
  - The open Core gaps are named explicitly: D1 (FK enforcement and referential actions), D11 (schemas) and E2
    (savepoints).
  - `ConformanceProfileTests` gates the profile in CI: the required sections must exist, every row must carry a
    valid status, and every `Supported`/`Partial` row must pin at least one test class that exists in
    `SharpCoreDB.Tests` — a removed test or dropped row fails the build.
- **ANSI SQL Phase 4h: `MERGE INTO … USING … ON … WHEN [NOT] MATCHED THEN …` (issue #789, item D7).**
  - `MERGE INTO target [alias] USING source [alias] ON condition WHEN [NOT] MATCHED [AND condition] THEN action`
    runs on both storage layouts: the source is a table or a parenthesised subquery, `WHEN MATCHED` supports
    `UPDATE SET col = expr, …` and `DELETE`, and `WHEN NOT MATCHED` supports `INSERT [(columns)] VALUES (exprs)`.
  - Conditions and action expressions are evaluated with the shared scalar evaluator over a row carrying the target
    columns (bare, `target.col` and alias-qualified) and the source columns (alias-qualified, and bare where the
    target has no such column), so `SET n = t.n + s.n` reads both sides.
  - Every match is decided over the rows as they were before the first write; a target row matching more than one
    source row is an error, and the actions run in a transaction when none is active, so a failure leaves no partial
    merge. It used to answer `Unsupported SQL statement: MERGE INTO`.
  - `AnsiPhase4hTests`: six statement sets on both storages (12/12).
- **ANSI SQL Phase 4g: computed generated columns — `GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]` (issue #789, item D2).**
  - A column declared `b INTEGER GENERATED ALWAYS AS (a * 2) STORED` (or `VIRTUAL`) is computed on every INSERT and
    recomputed on every UPDATE on both storage layouts, from the shared scalar evaluator (`SqlScalarExpression`), and
    coerced to the column's type. Both spellings store the value — one model, computed on each write.
  - The expressions persist across a reopen — the metadata document on directory storage, the `sys:catalog`
    `TableGeneratedColumns` entry on single-file storage — so a reopened table recomputes the same values; metadata
    written before computed columns existed loads with plain columns.
  - `AnsiPhase4gTests`: five statement sets on both storages plus reopen persistence (12/12); the SELECT cases answer
    `NULL` in the computed column before the change.
- **ANSI SQL Phase 4f: sequence objects — `CREATE SEQUENCE`, `DROP SEQUENCE` and `NEXT VALUE FOR` (issue #789, item D12).**
  - `CREATE SEQUENCE [IF NOT EXISTS] name [AS type] [START WITH n] [INCREMENT BY n]` registers a sequence;
    `DROP SEQUENCE [IF EXISTS] name [CASCADE|RESTRICT]` removes it — an unknown name errors without `IF EXISTS` and a
    duplicate errors without `IF NOT EXISTS`.
  - `NEXT VALUE FOR name` evaluates in scalar expressions — an INSERT value, a SELECT list (`SELECT NEXT VALUE FOR s`,
    or per row with `FROM`), a WHERE/SET expression — and advances the sequence: the first call answers `START WITH`,
    every later one adds `INCREMENT BY`.
  - The registry and each sequence's current value persist with the catalog on both layouts (metadata document and the
    single-file `sys:catalog` `Sequences` entry), so a reopen continues where the sequence left off; single-file storage
    saves the catalog block after a statement that advanced a sequence.
  - `AnsiPhase4fTests`: six statement sets on both storages plus reopen persistence and invalid-operation cases per
    storage (16/16); all 16 fail before the change.
- **ANSI SQL Phase 5a: transaction statements through SQL (issue #789, section E).**
  - `BEGIN [DEFERRED|IMMEDIATE|EXCLUSIVE] [TRANSACTION]`, `START TRANSACTION [modes]`,
    `COMMIT [WORK|TRANSACTION]` and `ROLLBACK [WORK|TRANSACTION]` execute on both directory and single-file storage,
    wired to the transaction engine (`BeginBatchUpdate` / `EndBatchUpdate` / `CancelBatchUpdate`). They used to answer
    `Unsupported SQL statement: BEGIN`; a rollback discards the statement's INSERTs, UPDATEs and DELETEs on both
    layouts, and commit/rollback persist across a reopen.
  - `SET TRANSACTION ISOLATION LEVEL {READ UNCOMMITTED | READ COMMITTED | REPEATABLE READ | SERIALIZABLE}`
    (optionally with `READ ONLY`/`READ WRITE` and `[NOT] DEFERRABLE`) is validated and accepted — the engine's single
    write transaction already provides the strongest isolation; an unknown level is rejected.
  - `SAVEPOINT`, `RELEASE SAVEPOINT` and `ROLLBACK TO SAVEPOINT` raise `NotSupportedException` with a message naming
    the missing engine support, instead of the parser's generic "Unsupported SQL statement".
  - `AnsiPhase5Tests`: 14/14 on both storages (begin/commit/rollback, `START TRANSACTION` and modes, invalid
    sequences, savepoint refusal, reopen persistence, rollback of UPDATE/DELETE); all 14 fail before the change.
- **ANSI SQL Phase 4e: `GENERATED {ALWAYS|BY DEFAULT} AS IDENTITY` columns (issue #789, item D3).**
  - The standard identity clause is recognised in `CREATE TABLE` and `ALTER TABLE … ADD COLUMN` on both storages and
    makes the column a generated key: an INSERT that omits it (or writes `NULL`) receives the next value, and the
    high-water mark persists with the table on both layouts (directory auto-increment counters; single-file key
    sequence). It is the same mechanism as SQLite's `AUTOINCREMENT`, in standard spelling.
  - `AnsiPhase4eTests`: four statements on both storages plus a reopen case per storage (10/10); the non-key identity
    column case fails on both storages before the change.
- **ANSI SQL Phase 4d: named table constraints and `ALTER TABLE … ADD/DROP CONSTRAINT` (issue #789).**
  - `CONSTRAINT name CHECK (…)` in `CREATE TABLE` keeps its name on both storages — single-file storage used to read
    the definition as a column called `CONSTRAINT` (item D4 of the audit) — and reports it through
    `information_schema`/`TableConstraints`; unnamed constraints keep the deterministic `CHECK:table:n` name.
  - `ALTER TABLE t ADD [CONSTRAINT name] CHECK (expr)` validates the rows already stored (a violating row refuses the
    constraint) and is enforced for every later INSERT/UPDATE; `ALTER TABLE t DROP CONSTRAINT [IF EXISTS] name` removes
    a named constraint, whether declared in `CREATE TABLE`, added by `ALTER TABLE`, or addressed by its `CHECK:table:n`
    scheme name.
  - Names persist across a reopen on both layouts: the table metadata document (directory) and the catalog's
    `TableCheckNames` entry in `sys:catalog` (single-file).
  - Single-file storage: replacing a table's table-level CHECKs no longer drops its persisted index, unique and
    auto-increment catalog entries — `SetTableChecks` called `RemoveTable`, so an ALTER on a table without table-level
    CHECKs wiped the catalog's auto-increment high-water mark.
  - `AnsiPhase4dTests`: 7 statements on both storages plus the named-constraint column check, add/drop enforcement,
    refused-over-violating-rows and reopen persistence cases per storage (22/22).
- **ANSI SQL Phase 4c: `ALTER TABLE … ALTER [COLUMN] c SET DEFAULT` / `DROP DEFAULT` (issue #789).**
  - `ALTER TABLE t ALTER [COLUMN] c SET DEFAULT <value>` sets a column's default — quoted and numeric constants,
    folded constants and the evaluated `CURRENT_TIMESTAMP` family — and `… DROP DEFAULT` (or `SET DEFAULT NULL`)
    removes it, on both directory and single-file storage (the single-file parser used to ignore the statement).
  - Inserts that omit the column take the new default, and `NULL` after the drop; the default is persisted with the
    column definition (metadata document / column block), so a reopened database keeps it.
  - `AnsiPhase4cTests`: 7 statements on directory and single-file storage plus a set/drop reopen case and an
    unknown-column/table error case per storage (18/18).
- **ANSI SQL Phase 4b: view column lists and WITH [LOCAL|CASCADED] CHECK OPTION (issue #789).**
  - `CREATE VIEW v (x, y) AS SELECT …` declares the view's column names; they rename the projection when the view is
    queried, are reported by `GetViews()` / `information_schema.columns`, and survive a reopen on both storages.
  - `WITH [LOCAL|CASCADED] CHECK OPTION` is recognized on a view definition instead of remaining in the SELECT text
    or silently discarding the view; the flag and column list are persisted in the catalog for both storage layouts.
  - `AnsiPhase4bTests`: 7 query cases on directory and single-file storage plus a reopen/persistence case for each
    storage (16/16); related view/metadata suites 87/87.
- **ANSI SQL Phase 4a: CTAS, TRUNCATE TABLE and DDL/DML parity checks (issue #789).**
  - `CREATE TABLE name AS SELECT …` runs the query, creates the table from its result column names and inferred types
    (`INTEGER`/`REAL`/`TEXT`/`BLOB`), inserts the result rows and supports `IF NOT EXISTS` on both directory and
    single-file storage; an empty result derives its columns from the SELECT list.
  - `TRUNCATE TABLE name` deletes every row on both storages, with the same `changes()` and WAL behaviour as
    `DELETE FROM name`.
  - Verified existing D4 (named table constraints) and D13 (`INSERT … DEFAULT VALUES`) behaviour on both storages.
  - `AnsiPhase4aTests`: 7 cases on directory and single-file storage (14/14); related DDL/DML suites 201/201.
- **ANSI SQL Phase 3b: GROUP BY ROLLUP/CUBE/GROUPING SETS and GROUPING() (issue #789).**
  - `GROUP BY ROLLUP(…)`, `CUBE(…)` and `GROUPING SETS ((…), ())` execute one result set per grouping set; a term
    outside the active set outputs `NULL`, mixed ordinary terms cross with the grouping construct, and an empty
    grouping set returns the grand total (even for an empty source).
  - `GROUPING(term, …)` returns 0 when the term is grouped in the active set and 1 when its output is `NULL`
    (several arguments form a bitmask with the rightmost argument as the low bit), and is allowed in grouping-set
    SELECT lists, HAVING and expressions.
  - `AnsiPhase3bTests`: 11 statements on directory and single-file storage; related ANSI/aggregate/group-by/window
    suites 613/613.
- **ANSI SQL Phase 3a: aggregate FILTER and LISTAGG/WITHIN GROUP (issue #789).**
  - Aggregate `FILTER (WHERE …)` predicates (`count(*) FILTER (WHERE id > 2)`, `sum(n) FILTER (WHERE …)`,
    `COUNT(DISTINCT …) FILTER (…)`) are parsed on aggregate select items and evaluated over only the matching rows.
  - `LISTAGG(value, separator) WITHIN GROUP (ORDER BY …)` is parsed as a string aggregate, ordered by its
    `WITHIN GROUP` keys before joining; `LISTAGG` also works as an aggregate call name in expressions.
  - AST routing covers `FILTER (WHERE …)`, `WITHIN GROUP`, `LISTAGG`, grouping-set syntax and `GROUPING(...)`.
  - `AnsiPhase3Tests`: 10 statements on directory and single-file storage; related aggregate/group-by/window
    suites 401/401.
- **ANSI SQL Phase 2b: VALUES, derived-table column alias lists and LATERAL joins (issue #789).**
  - Standalone `VALUES (1, 'a'), (2, 'b')` query expressions return rows named `column1`, `column2`, … and evaluate
    arbitrary expressions per item; `(VALUES …) AS t(x, y)` works as a derived table in FROM and JOIN sources.
  - Derived tables accept column alias lists (`FROM (SELECT …) AS t(x, y)`, `FROM (VALUES …) AS t(x, y)`), renaming
    the projection/star column names and scoping WHERE/JOIN validation to the aliases.
  - `CROSS JOIN LATERAL (…)` / `JOIN LATERAL (…)` / `LEFT JOIN LATERAL (…)` evaluate the right-hand subquery or
    VALUES derived table per left row with that row as the outer scope; correlated references, derived aliases and
    unmatched LEFT null extension are supported.
  - `AnsiPhase2bTests`: 14 statements on directory and single-file storage; related suites 485/485.
- **ANSI SQL Phase 2a: standard paging, multiset set operations and parenthesized query expressions (issue #789).**
  - Standard paging `OFFSET n ROW[S]` and `FETCH FIRST|NEXT [n] ROW[S] ONLY|WITH TIES` is parsed and executed on
    single SELECTs and compound queries; `ORDER BY … NULLS FIRST|LAST` is now read by the AST path too, and
    `WITH TIES` keeps every row tied with the last fetched row on the ORDER BY keys.
  - `INTERSECT ALL` and `EXCEPT ALL` count duplicates (multiset intersection/difference), while `INTERSECT` and
    `EXCEPT` stay distinct; the set-operation keyword and visitor render the ALL forms.
  - Parenthesized query expressions (`(SELECT …) UNION ALL (SELECT …) ORDER BY 1`), including nested compounds and
    outer paging, are read and executed by the AST path.
  - `AnsiPhase2Tests`: 21 statements on directory and single-file storage.
- **Unknown-column detection as SQLite refuses it (issue #788 follow-up, PR #799).**
  - Single-table `SELECT`, `UPDATE` and `DELETE` validate the select list, `WHERE`, `GROUP BY`, `HAVING`,
    `ORDER BY` and `SET` values against the table's columns, its name/alias as a qualifier, its rowid names and
    the select-list aliases, raising `no such column: xs` (or `q.a` when qualified) before reading a row.
  - Joins, CTEs, subqueries and derived tables share the AST scope check, including correlated outer scopes;
    the legacy join executor runs the same check on its parsed form. A double-quoted unknown name stays SQLite's
    string literal, and a bare word in `SET` keeps its lenient literal reading.
  - `SimpleSelectPlan` now hands a `WHERE` column that is not one of the table's columns to the general path.
  - `UnknownColumnTests`: 144 cases on both storages (28 refused with SQLite's exact message, 33 valid statements
    that must still answer), plus the updated `JoinWhereCultureTests` expectation.
- **SQLite upsert completion and JOIN over derived tables (issues #788, #791).**
  - `INSERT … ON CONFLICT [(columns)] DO UPDATE … RETURNING` returns the stored updated row (and no row when the
    DO UPDATE `WHERE` skips it); `changes()` counts the updated row, and multi-row/`INSERT … SELECT` upserts return
    updated and inserted rows in statement order.
  - DO UPDATE `SET` evaluates scalar expressions over the existing row, table-qualified columns and `excluded.*`
    (`n = n + excluded.n`, `name = upper(excluded.name || '!')`, `n = t.n + 5`), and the DO UPDATE `WHERE` uses the
    same shared evaluator (for example `WHERE n + excluded.n > 100`).
  - A `(columns)` conflict target now filters conflicts in single-file storage as it already did in directory storage:
    a conflict on a key outside the target raises the UNIQUE error instead of updating the wrong row.
  - `JOIN (SELECT …) AS d` resolves derived tables on the right side of inner/outer/cross joins, including ON
    conditions over the derived alias, `SELECT *` column order, `USING` over derived columns and chained joins with
    derived tables on either side.
  - `OnConflictUpsertTests` (10 new cases) and `DerivedTableJoinTests` (8 cases × both storages); every expected value
    is SQLite 3.49's.
- **ANSI SQL Phase 1b: intervals, temporal arithmetic, ISO temporal rendering, CAST to temporal/NUMERIC(p,s)/BOOLEAN,
  SIMILAR TO, quantified comparisons and the UNIQUE (subquery) predicate (issue #789).**
  - `INTERVAL 'n' UNIT` (YEAR/MONTH/DAY/HOUR/MINUTE/SECOND, singular or plural) parses into an interval value that
    renders as an ISO 8601 duration (`P1D`, `PT2H`, `P1Y2M`); `DATE '…' ± INTERVAL`, `TIMESTAMP '…' ± INTERVAL`,
    `DATE − DATE`, `TIMESTAMP − TIMESTAMP` and `INTERVAL ± INTERVAL` evaluate in the shared binary evaluator
    (`SqlTemporalArithmetic`, calendar months clamp at the end of the month, differences are intervals).
  - DATE/TIMESTAMP column values render as ISO 8601 in query results (`yyyy-MM-dd`, or `yyyy-MM-dd HH:mm:ss` when a
    time is present) instead of the process date format. `CAST(x AS DATE|TIME|TIMESTAMP)` normalizes ISO text, takes
    the date/time part of a timestamp and refuses invalid values; `CAST(x AS NUMERIC(p,s)|DECIMAL(p,s))` rounds half
    away from zero to the declared scale; `CAST(x AS BOOLEAN)` accepts TRUE/FALSE text, numbers and booleans.
  - `SIMILAR TO` / `NOT SIMILAR TO` (`SqlSimilarTo`: whole-value match, `%`/`_` wildcards plus regex atoms such as
    `.`, `[...]`, `*`, `+`, `|`, `()`), read by the AST parser/evaluator and routed even without a FROM clause.
  - ANSI quantified comparisons `x = ANY|SOME (SELECT …)` / `x > ALL (SELECT …)` with SQL three-valued logic, and the
    `UNIQUE (SELECT …)` predicate (true when the subquery has no duplicate non-NULL row).
  - `AnsiPhase1bTests`: interval/temporal arithmetic, CASTs (including invalid values), ISO rendering, SIMILAR TO,
    ANY/ALL and UNIQUE cases on directory and single-file storage.
- **SQLite comparison affinity, storage-class comparisons and the unknown-column WHERE error (issue #788).**
  - Comparisons apply SQLite's affinity rules: a column's affinity converts the other operand (INTEGER `id = '1'` and
    `id = '1.0'` match 1, REAL `r = '5.0'` matches 5.0, TEXT `tx = 5` matches '5'), while two operands without
    affinity — literals, computed expressions, CAST results and function calls — compare by storage class (`'1' = 1`
    is 0, `'2' < 10` is 0, `10 < '2'` is 1; numbers before text before blobs). Parentheses around a column keep its
    affinity, and `COLLATE NOCASE` still compares text case-insensitively.
  - The same rules drive `IN` lists and subqueries, `BETWEEN`, simple `CASE`, `IS`/`IS NOT`/`IS [NOT] DISTINCT FROM,
    the scalar `MIN`/`MAX` and `NULLIF` (function arguments carry no affinity: `NULLIF('1', 1)` is '1' and
    `max('1', 1)` is the text '1') on the legacy scalar evaluator, the AST executor, the directory table scan and the
    single-file scan. The single-file scan also gained the missing REAL/DOUBLE/DECIMAL comparison, so `r = '5.0'`
    matched no row in single-file storage. The legacy NATURAL/USING join equality is now BINARY and affinity-aware
    instead of case-insensitive.
  - A `WHERE` on a column none of the query's sources expose raises SQLite's `no such column: xs` (with `t.xs` when
    qualified) instead of silently matching no row. Single-table scans validate the parsed condition (`Predicate`
    and `Condition` nodes expose their column references); the AST executor validates the WHERE against FROM/JOIN
    tables, CTEs, derived tables and correlated outer rows before filtering.
  - `SqliteComparisonAffinityTests`: 48 statement cases and 10 unknown-column cases on both storages; every expected
    value is SQLite 3.49's.
- **SQLite's CAST to INTEGER, NUMERIC affinity, ASCII-only `upper`/`lower`, `abs()` over text and integer SUM in
  windows and recursive CTEs (issue #788).**
  - `CAST(text AS INTEGER)` reads the integer prefix only: `CAST('1e3' AS INTEGER)` is 1 (was 1000), `'12.9'` is 12,
    `'0x10'` is 0, `' 12abc'` is 12; numbers truncate toward zero and an overflowing literal saturates at the 64-bit
    bounds. `CAST(… AS REAL)` and `CAST(… AS NUMERIC)` keep their numeric-prefix/integral behaviour.
  - A `NUMERIC` column stores an integral value as an integer, as SQLite's affinity does: `INSERT INTO ty VALUES
    ('12', 34, '3.5', '7.0')` reads back `12|34|3.5|7` with `typeof(n)` `integer` (it was the real `7.0`), while
    `'7.5'` stays real. This covers INSERT literals (`ParseValue`), bound parameters and UPDATE (`TryCoerceValue`,
    `CoerceToType`), and an integral decimal now computes as an integer (`n + 1`, `abs(n)`, `SUM`/`TOTAL`), while
    `avg()` stays a real. `SUM` over an integral decimal column returns an integer, and `AVG` no longer loses its
    type through a `decimal`/`double` conditional.
  - `upper` and `lower` map ASCII letters only, as SQLite does: `upper('héllo')` is `HéLLO`, `lower('HÉLLO')` is
    `hÉllo` (the invariant-culture mapping upper-cased `é` and lower-cased `É`). Shared by the legacy evaluator and
    the AST executor.
  - `abs()` of text or a blob is a real as in SQLite (`abs('-5')` is 5.0, `abs('12abc')` 12.0, `abs('abc')` 0.0);
    an integer stays an integer and a real stays a real. The AST switch answered NULL for text.
  - `SUM` in a window function or a recursive CTE over integers now answers an integer: `SumValues` ended in
    `allIntegral ? (long)total : total`, whose arms unified to `double`, so the value was boxed as a real
    (`typeof(sum(id) OVER (…))` was `real`, now `integer`; `typeof(sum(n))` over a recursive CTE likewise).
  - `SqliteTypeAffinityTests`: 30 cases on directory and single-file storage; every expected value and `typeof` is
    SQLite 3.49's.
- **NATURAL joins, USING joins and comma joins, and a self-join ON condition that matched as SQLite does (issue #788).**
  - `FROM a NATURAL [LEFT | RIGHT | FULL | INNER | CROSS] JOIN b`: the join matches every column the two sides share
    for equality. It was answered as a 12-row cross join, because the join regex took `NATURAL` for the first table's
    alias; `NATURAL JOIN` with no shared column now pairs every row, as SQLite does, and a `NATURAL` join with `ON` or
    `USING` is refused with SQLite's message (`a NATURAL join may not have an ON or USING clause`).
  - `FROM a [LEFT | RIGHT | FULL | INNER] JOIN b USING (col, …)`: each named column must exist on both sides (else
    `cannot join using column ⟨col⟩ - column not present in both tables`) and is matched for equality. The clause
    matched no join at all before and failed with `no such column`. Quoted names (`USING ("id")`) are read.
  - `FROM a, b` (comma join), `FROM a, b, c`, and a comma mixed with an explicit join (`FROM a JOIN b ON …, d`,
    `FROM a, b JOIN d ON …`) are joins without a condition, as in SQLite; the legacy single-table path used to answer
    only the first table's rows. A comma in the select list, a string literal or a subquery is not a join.
  - A self-join ON equality (`FROM a x JOIN a y ON y.b_id = x.id`) matched an extra row (`(2, 1)`): the fast path for
    `operand = operand` compared each side in both orientations against either row and fell back to a bare column name
    on the wrong row. Every ON condition now goes through the shared scalar evaluator over one alias-qualified row;
    a column only one side declares is also reachable unqualified, as SQLite resolves it.
  - The AST parser read each joined table through `ParseFrom`, so a chain of joins nested the second join under the
    first and the executor ran only the first; joins are now one flat list in FROM order. `CROSS JOIN … ON` is read
    (SQLite accepts it as an inner join on that condition), and `USING`/`NATURAL` joins work on the AST path too
    (aggregates, subqueries, parameters). `SELECT *` over a NATURAL/USING join answers the shared column once, from
    the left side.
  - Directory storage lists its internal `_rowid` among a table's columns; NATURAL/USING joins no longer match on it
    (row ids differ between tables, so directory joins found no row while single-file answered correctly).
  - `JoinNaturalUsingCommaTests`: 80 cases (legacy path, AST path, parameterised and refused joins) on directory and
    single-file storage; every expected result is SQLite 3.49's.
- **SQLite's `INTEGER PRIMARY KEY` rowid and `INSERT INTO t DEFAULT VALUES` on both storages, and a text aggregate
  that coerced instead of throwing (issue #788).**
  - A single-column `INTEGER`/`Long` primary key is generated when an INSERT omits it or writes NULL, as SQLite's
    rowid: directory storage refused the row (`Column 'id' cannot be NULL`) while single-file storage generated the
    key, and single-file storage stored an explicit NULL. The generator now observes explicit keys too (insert id 10,
    then omit the key, and the next row is 11) and its counter is initialised from existing data on reopen, so the two
    storages answer the same for `INSERT INTO d (name) VALUES (…)`, `VALUES (NULL, …)` and mixed explicit/generated
    keys.
  - `INSERT INTO t DEFAULT VALUES` inserts one row built from the column defaults and the generated key; it fell
    through to the VALUES path, found no tuple and inserted zero rows silently on both storages. `RETURNING` reports
    the row, the AST parser and parameter path read the clause, and the column-list form is refused.
  - `SUM`/`AVG`/`TOTAL` over text, blobs and booleans coerce the way SQLite does: a value is read by its numeric
    prefix (`'12abc'` is 12, `'abc'` is 0, blob `X'3132'` is 12) instead of `Convert.ToDouble` throwing a
    `FormatException`, and `SUM` stays an integer when every value is an integer or text that parses fully as one
    (`'2'` + 3 is 5 integer; `'2.0'`, `'2e0'` and `'12abc'` make it a real). The legacy aggregate routing now also
    recognises `TOTAL(` inside an expression, so `SELECT typeof(total(n)) FROM a` is aggregated instead of returning
    the scanned rows.
  - `InsertRowIdAndDefaultsTests` (6 tests) and `AggregateTextCoercionTests` (5 tests) run on directory and
    single-file storage; expected values are SQLite 3.49's.
- **SQLite's upsert clause `INSERT … ON CONFLICT [(columns)] DO NOTHING | DO UPDATE SET … [WHERE …]` is honoured
  (issue #788).** The AST parser read the clause into `InsertNode.OnConflictAction` but no execution path applied it —
  the text insert raised its key violation (`Primary key violation` / `UNIQUE constraint failed`) — and the conflict
  helper in `SqlParser.DML.InsertConflict.cs` had no call site. `ExecuteInsert` now reads the trailing clause (parsing
  the statement without it), applies it per row through `ShouldSkipInsertForConflictPolicy`: `DO NOTHING` skips a
  conflicting row (primary key or a UNIQUE column/index, honouring the `(columns)` target), `DO UPDATE SET` updates the
  stored row (`excluded.col`, a literal or a bare column; an optional `WHERE` can skip the update), the multi-row loop
  handles each row, the batched insert is skipped when the clause is present, and single-file storage finds the
  conflicting row through `SingleFileTable.FindConflictingPrimaryKeyKey` (the upsert updates through
  `ITable.UpdateByPrimaryKey`, which previously only the directory `Table` path supported).
  `OnConflictUpsertTests`: 7 tests on directory and single-file storage. (`DO UPDATE … RETURNING` still returns no
  row, SET expressions beyond `excluded.col`/literal/bare column are not evaluated, and the `(columns)` target does
  not filter conflicts in single-file storage.)
- **The SQLite expression operators that used to answer their own source text now work (issue #788).** Bitwise
  `& | ~ << >>` (SQLite precedence: tighter than comparisons, looser than `+ -`; 64-bit shifts saturate and a negative
  count reverses direction), a `COLLATE NOCASE` on either side of a comparison (text compared case-insensitively,
  numeric compares unchanged; `Table.TryParseSimpleWhereClause` leaves such a WHERE to the full scan), and
  `x IS [NOT] TRUE | FALSE | UNKNOWN` with SQLite's numeric truth (`'1'` true, `'x'`/`''` false) — the directory
  storage read `flag IS TRUE` as `IS NOT NULL`. Also `LOCALTIME`/`LOCALTIMESTAMP` (the standard forms of
  `CURRENT_TIME`/`CURRENT_TIMESTAMP`) and SQLite's `concat_ws(sep, …)` (NULL separator → NULL; NULL and empty values
  skipped). `SqliteExpressionOperatorTests`: 4 test methods over directory and single-file storage.
- **ANSI SQL Phase 1a: typed literals, standard string/date functions and predicates on both evaluators, and a
  select-list expression the engine cannot evaluate is refused instead of being answered as its own text
  (issue #789, issue #788).**
  - `DATE '2024-03-05'`, `TIME '12:30:00'` and `TIMESTAMP '2024-03-05 12:30:00'` (normalised to ISO-8601 text),
    `N'abc'` (national character string) and `X'41'` (binary string, decoded to its bytes — `length(X'0102')` is 2)
    in the shared scalar evaluator, the AST parser and a SELECT without FROM. Each was previously answered as its
    own source text (`"DATE '2024-03-05'"`, `"N'abc'"`) or refused as trailing content.
  - `CHARACTER_LENGTH` / `CHAR_LENGTH` / `LEN`, `OCTET_LENGTH`, `BIT_LENGTH` (UTF-8 octets of text, byte count of a
    blob), `EXTRACT(field FROM value)` (YEAR, MONTH, DAY, HOUR, MINUTE, SECOND), and the keyword-separated function
    syntax `SUBSTRING(x FROM a [FOR b])`, `TRIM([BOTH|LEADING|TRAILING] [chars] FROM x)` and
    `POSITION(needle IN haystack)`, rewritten onto `SUBSTR`, `TRIM`/`LTRIM`/`RTRIM` and `INSTR` in both the legacy
    scalar parser and the AST parser. Two-argument `TRIM`/`LTRIM`/`RTRIM` now answer on the AST path as well (it
    returned NULL for the character-set form) and `LENGTH` of a blob is its byte count.
  - `x IS [NOT] DISTINCT FROM y` (NULL-aware equality, never UNKNOWN) and `x [NOT] BETWEEN [SYMMETRIC] a AND b`, in
    the shared scalar condition compiler and in the AST parser/evaluator.
  - A select-list expression the engine cannot evaluate is now refused with `SqlSyntaxException`
    ("unsupported expression: …") instead of being answered as its own text: `SELECT LEN('abc')` returned
    `"LEN('abc')"`, `SELECT ('a' = 'A' COLLATE NOCASE)` and `SELECT (5 & 3)` their source, `SELECT GETDATE()` returned
    `"GETDATE()"`. `LEN` is answered as an alias of `LENGTH`; bitwise operators, `COLLATE` in an expression, `ILIKE`
    and `SIMILAR TO` are still unsupported and now say so.
  - Queries using the keyword-separated ANSI syntax or typed literals route to the AST parser (the legacy router read
    the `FROM` inside `SUBSTRING(… FROM …)` as the table clause), and `SqlInTableRewriter` no longer rewrites the `IN`
    of `POSITION(x IN y)` into `IN (SELECT * FROM y)`.
  - `AnsiExpressionCompatTests`: 32 statement cases plus binary-literal and refusal checks, on directory and
    single-file storage. Remaining Phase 1 items (INTERVAL and temporal arithmetic, `SIMILAR TO`, quantified
    comparisons, `UNIQUE (subquery)`, `LOCALTIMESTAMP`, ISO rendering of DATE/TIME columns) stay tracked in #789.
- **A `WITH` clause may now sit inside a subquery, as in SQLite.** `SELECT * FROM (WITH c AS (SELECT 1 AS x) SELECT * FROM c)`,
  `WHERE id IN (WITH c AS (…) SELECT …)`, `WHERE EXISTS (WITH …)`, a scalar subquery `SELECT (WITH c AS (…) SELECT …)` and
  `INSERT … SELECT … FROM (WITH …)` were refused at their `WITH` (`Expected ) after subquery`, `Expected ) after
  expression`): the parser recognised only `SELECT` as the start of a subquery's query. A subquery's WITH clause now
  evaluates into its own scope: its CTEs may shadow an enclosing CTE of the same name without leaking after the subquery
  (`WITH c AS (SELECT 1 AS x) SELECT x, (WITH c AS (SELECT 2 AS x) SELECT x FROM c) FROM c` → `1, 2`), a nested CTE can
  read the enclosing statement's CTEs, a recursive CTE, multiple CTEs and a set operation inside the clause work, and a
  correlated CTE reads the enclosing row — a FROM-less select in a correlated subquery now carries the outer row's
  columns, so `(SELECT id + 10)` and `(WITH c(v) AS (SELECT id + 10) SELECT v FROM c)` answer `11, 12, 13` over
  `id = 1, 2, 3` as SQLite does. `WithInSubqueryTests`: 32 cases on directory and single-file storage, all red before
  the change, every expected result SQLite 3.49's. (A JOIN over a derived table — with or without a WITH clause — and a
  comma-separated FROM list remain unsupported; both are separate, pre-existing gaps.)
- **SQLite's INSERT conflict clause: `INSERT OR REPLACE INTO …`, the `REPLACE INTO …` alias, `INSERT OR IGNORE INTO …`
  and the ABORT/FAIL/ROLLBACK verbs.** `INSERT OR REPLACE` deletes every row the new row conflicts with — the same
  primary key, or a UNIQUE column, index or constraint, several rows at once — before it inserts, as SQLite does;
  `INSERT OR IGNORE` skips a conflicting row; ABORT/FAIL/ROLLBACK run the insert and refuse a conflict. The clause works
  for VALUES (single and multi-row), `INSERT … SELECT`, `WITH … INSERT`, RETURNING, bound parameters and the batch
  dispatcher (the batch fast path no longer claims a conflict-clause INSERT, which it would have written as a plain
  insert). Before, `INSERT OR REPLACE INTO …` was refused as `Unsupported SQL statement: INSERT OR` and `REPLACE INTO …`
  as `Unsupported SQL statement: REPLACE INTO` — the statements EF Core migrations and the Sync provider emit. Under
  deferred DELETE index maintenance a unique hash index kept the deleted row's entry, so a re-claimed unique key failed
  its own uniqueness checks and `HashIndex.Add`; the delete core is now liveness-aware (a commit-time tombstone buffered
  in a transaction reads as gone) and a unique index drops its dead positions before accepting a new row for that key —
  a DELETE and an INSERT of one key in one transaction no longer collide. `InsertOrReplaceTests`: 14 tests on directory
  and single-file storage. (`WITH` inside a subquery remains refused — not part of this change.)
- **A WITH clause may now precede `INSERT`, `UPDATE` and `DELETE`, as in SQLite.** The parser reads the statement after
  the CTEs as a DML node and the statement runs through its usual handler with the CTEs in scope, so the statement's
  subqueries read a CTE by name before a table of the same name (`WITH c AS (SELECT id FROM a WHERE id > 1) DELETE FROM a
  WHERE id IN (SELECT id FROM c)`); it was refused as `Unsupported SQL statement: WITH before INSERT, UPDATE or DELETE`.
  A recursive CTE can feed an `INSERT … SELECT`, a bound parameter in the DML part is bound, and `RETURNING` returns its
  rows. `WithBeforeDmlTests`: 19 statements on directory and single-file storage plus RETURNING, a parameter and an
  INSERT whose source is itself a WITH.
- **An automatic index for correlated subqueries, as SQLite's automatic index.** A correlated subquery whose WHERE
  compares an inner column with the enclosing row (`b.aid = a.id`, `a.id = b.aid`, an unqualified inner column, or an
  outer expression such as `a.id + 1`, as a top-level AND conjunct) hashes the inner rows on that column once per
  statement and looks the matching rows up per outer row, instead of comparing every inner row for every outer row — on
  2,000 rows `UPDATE a SET name = (SELECT v FROM b WHERE b.aid = a.id)` took about 2 s. Keys follow
  `SqlParser.AreValuesEqual` (numeric values by exact decimal and by text, other values by upper-cased text, NULL never
  keyed), and OR / inequality conditions keep the general filter. `CorrelatedSubqueryAutoIndexTests` pins the answers on
  both storages (NULL cases included) and proves the index engages (`AutoIndexLookups`, the inner table read once).

### Fixed

- **PostgreSQL wire: names, locks, parameters and results a client tool relies on.**
  - `"public"."orders"` and `public.orders` name the table, as the catalog reports every table in `public`. They
    were "no such table: public", so DB Deck could neither show a table's rows nor save an edit.
  - `SELECT … FOR UPDATE` (and `FOR SHARE`, `NOWAIT`, `SKIP LOCKED`, `OF t`) returns its rows. The clause was read
    into the WHERE clause and matched nothing, so an edit that locks its row first found it gone. In a transaction
    the statement now runs as a write, which takes the database's transaction gate.
  - `pg_type` carries `unknown` (OID 705). Without it Npgsql refused a parameter of `NpgsqlDbType.Unknown` before
    it reached the server; DB Deck gives every value it saves that type, for the server to read as its column's.
  - `INSERT`/`UPDATE`/`DELETE … RETURNING` returns its rows over the wire; it returned none. Its columns are
    described from the table without running the write, which runs once, at Execute, in its transaction.
  - A `WITH` query and `EXPLAIN` are described before their rows are sent. Describe answered NoData and Execute
    then sent DataRows, so Npgsql dropped the connection.
- **Opening a database in a folder that does not exist said another process held it.** The lock file could not be
  created, which was reported as "already open by another process"; it is now a `DirectoryNotFoundException` that
  names the folder.
- **A quoted name holding its own quote character was not read by the row paths.** CREATE TABLE stored `"a""b"` as
  `a"b`, but SELECT answered NULL, WHERE matched nothing, INSERT with a column list failed with an index error and
  UPDATE refused the column, on both storages: those paths trim a name's quotes and kept the doubled one. A name that
  holds a doubled quote and names a table or column is now rewritten once to its bracketed form (`[a"b]`) before the
  statement runs, the scalar-expression reader collapses a doubled quote, and the select-list splitter reads a quote
  inside brackets as part of the name.
- **`REFERENCES p` with no column list** was refused by directory storage ("Invalid REFERENCES format") and dropped by
  single-file storage. It now references the parent's primary key, resolved when the key is checked, as SQLite does;
  a parent without one is SQLite's "foreign key mismatch".
- **Foreign keys did not follow `ALTER TABLE … RENAME`.** Renaming a parent table or column left the children's keys
  naming the old one, so the key stopped being checked (or refused every row) and CASCADE no longer reached the
  children; renaming a child's key column on directory storage left the key on the old name. RENAME TO and RENAME
  COLUMN now update every key that points at the table or column, on both storages, and the change is saved.
- **A single-file table answered no primary-key lookup after RENAME TO.** `SELECT … WHERE id = 1` (and every foreign
  key check against it) found no row while a scan found them all: the renamed table did not rebuild its key index.
- **Single-file CREATE TABLE cut a quoted column name at its first space.** `"a b" INT` made a column called `a`
  (the rest read as its type), so every statement naming `"a b"` missed it or failed. The name is now read as one
  identifier token, as directory storage reads it.
- **An UPDATE that set a column to NULL wrote over the next column** on a directory table without a primary key:
  `UPDATE t SET x = NULL, y = 6` read `y` back as 16777216, and a following read could fail with "Buffer too small".
  The in-place patch took a fixed-size column to be its full width even when it held NULL, which is one byte; it now
  reads every offset from the row and patches in place only when the field keeps its size.
- **Single-file storage lost every foreign key on reopen.** They are now kept in the catalog block beside the table's
  UNIQUE lists and CHECK expressions.
- **Single-file storage dropped a table that another table's foreign key references**; it is refused now, as directory
  storage refuses it.
- **`ALTER TABLE … ADD COLUMN` accepted a column name already in use**: always on single-file storage, and on
  directory storage when only the case differed. It is refused now, as SQLite answers "duplicate column name".

- **Whole-file batch snapshot no longer relies on `ArrayPool.Shared` retention across a Gen2 GC.**
  `ArrayPool<byte>.Shared` trims its buckets on a Gen2 collection, so the warm-up snapshot buffer was dropped by the
  `GC.Collect()` between warm-up and measurement and the next batch UPDATE/DELETE re-allocated the whole file
  (2.6 MB on a 1.2 MB table — `WholeFileSnapshotTests.LargeBatchUpdate_ReusesThePooledSnapshot` fails deterministically
  on a machine where the forced collection trims the pool). The snapshot now uses a single-slot buffer handed over
  with `Interlocked.Exchange`, which survives the GC and keeps the one-snapshot-at-a-time promise the batch paths
  need.
- **Phase 4e docs encoding:** the merge of #812 wrote `docs/CHANGELOG.md` and `docs/FEATURE_MATRIX.md` through a
  PowerShell pipeline that decoded UTF-8 as cp1252 and prepended a BOM, mangling every non-ASCII character in both
  files. Both are restored to UTF-8 without a BOM, with their non-ASCII text and the Phase 4e entries intact.
- **ApiCompat breaks in the 2.3.15 line (pack job on master):** `SetOperationType.IntersectAll` was declared before
  `Except`, shifting the shipped `Except` value from 3 to 4 — the new members now follow `Except`, so the 2.3.14 values
  stand. `ViewDefinition` (Phase 4b) widened its record primary constructor to five parameters, which removed the
  shipped `ViewDefinition(string, string, bool)` constructor and its three-argument `Deconstruct` from the metadata;
  `Columns` and `WithCheckOption` are init-only properties now with a five-argument secondary constructor, so the
  2.3.14 constructor and `Deconstruct` are back. Pinned by `PublicApiCompatibilityTests`.
- **Triggers are per database now — no longer one static process-wide registry — and they persist with the schema
  (issue #785).** `SqlParser._triggers` was `static`, keyed by trigger name, and `FireTriggers` matched on table name,
  timing and event only, so in a process with more than one database open a trigger created in database A fired on
  database B's table of the same name (the ubuntu CI failure on #782: `Column 'body' does not exist in table 't'`),
  both databases listed each other's triggers in `information_schema.triggers` and `sqlite_master`, and every trigger
  was gone after a reopen. The registry is now a field of the parser (one parser per database handle), so a trigger
  fires, is listed and is dropped within its own database only; triggers are persisted in the catalog document
  (`DatabaseCatalogDto.Triggers`, captured and restored by `CatalogSnapshot`, saved by the directory `SaveMetadata`
  path and the single-file `sys:catalog` block) and survive a reopen; `DROP TRIGGER` removes the persisted entry;
  single-file storage no longer silently ignores `CREATE TRIGGER`/`DROP TRIGGER` (routed through the parser like views
  and procedures) and lists triggers in its `sqlite_master` (`type = 'trigger'`). The test-suite workarounds the static
  registry required are gone: `SqlParser.ClearAllTriggersForTesting()` (five test classes) and the
  `SerialTriggerTests` serialization collection; `MultiRowInsertBatchingTests` now pins the trigger gate with a real
  trigger, and the single-file allocation canary that pinned the ignored `CREATE TRIGGER` fast path
  (`SingleFileQueryAllocationTests`) was retired with that path. `TriggerScopeAndPersistenceTests`: 9 cases on
  directory and single-file storage.
- **Directory-mode DDL resolves quoted identifiers like `CREATE TABLE` does — and `DROP TABLE IF EXISTS "t"` drops the
  table instead of silently leaving it in place (issue #778).** `DROP TABLE`, `DROP INDEX`, `CREATE INDEX` and
  `ALTER TABLE` took the whitespace-split token verbatim, so `DROP TABLE "t"`, `[t]` and `` `t` `` missed the bare-name
  catalogue entry (`Table "t" does not exist`) and the `IF EXISTS` variants returned success without dropping anything —
  the next `CREATE TABLE` then failed with `Table 't' already exists`. `CREATE INDEX "ix" ON "t" ("col")` catalogued the
  quotes into `information_schema.indexes` (`index_name = "ix"`, `column_name = "col"`), so the index column no longer
  matched the table's column and only `DROP INDEX "ix"` found the index that `CREATE INDEX ix` had created. Every DDL
  identifier is now read from the statement text as one identifier token (`SqlIdentifierScanner`) and unquoted, so quoted
  and unquoted spellings — and quoted names with spaces or a doubled quote — name the same object: `CREATE TABLE`,
  `DROP TABLE`, `CREATE [UNIQUE] INDEX` (index name, table, and the comma-separated column list, composite indexes
  catalogued per column), `DROP INDEX`, `ALTER TABLE` (`RENAME TO`, `ADD COLUMN`, `RENAME COLUMN`, `DROP COLUMN`),
  `CREATE VIEW`/`DROP VIEW`, `CREATE TRIGGER`/`DROP TRIGGER`, `CREATE PROCEDURE`/`DROP PROCEDURE`/`EXEC`, the vector-index
  pair, and the table targets of `SELECT … FROM`, `UPDATE`, `DELETE FROM` and `VACUUM <table>` (the last five split a
  quoted name with a space in their FROM/UPDATE/DELETE regex and token scan). Single-file storage's DDL patterns
  (`CREATE TABLE`, `DROP TABLE`, `CREATE INDEX`, `DROP INDEX`, the `ALTER TABLE` forms and `ParseAddedColumn`) now read
  the same identifier token — their `(\w+)` alternative looked up the fragment before a space inside a quoted name, so
  `DROP TABLE IF EXISTS "my table"` left the table in place there too. A composite index definition only
  registers an engine index for its single-column form — registering the first column of a composite `UNIQUE` index as
  unique would refuse rows SQLite allows. `QuotedIdentifierDropDdlTests`: 33 cases on directory and single-file storage,
  25 red before the fix, covering every dropped/created form with `IF EXISTS`/`IF NOT EXISTS`, a quoted name with a
  space, the rename sequence from the report, the catalogue rows, composite indexes, and the related statements.
- **`ALTER TABLE … ADD/DROP COLUMN` on directory storage no longer leaves a table unreadable when it keeps the legacy
  variable-length record layout** (a table without a declared `PRIMARY KEY`). Both columnar codecs are positional and the
  rows are now rewritten with the table's own codec — the next `SELECT` failed with `Data truncated during
  deserialization` and the next `INSERT` with `KeyNotFoundException` for the added column, because
  `Table.AddColumn`/`DropColumn` also kept a stale column-name-to-ordinal cache. The rows are read with their hidden
  `_rowid` so a row keeps its identity across the rewrite, an absent auto column gets a value per row, registered hash
  indexes are rebuilt after the rewrite, and adding a `NOT NULL` column without a default to a non-empty table is refused
  as SQLite and single-file storage refuse it. `AlterTableLegacyLayoutTests`: 6 cases, 5 red before the fix.

## [2.3.15] - 2026-12-18

> **Milestone: ahead of SQLite on all four CRUD axes of the fair-PK `--pk-default` chart arm for the first
> time; no public signature removed.** On the quiet box (2×24-rep `--pk-default`, 48 pooled reps) every cell is
> above parity: INSERT **1.090x** (42/48, p < 0.0001), READ **1.495x** (43/48, p < 0.0001), UPDATE **1.451x**
> (38/48, p = 0.0001) and DELETE 1.197x (25/48, p = 0.89 — ahead on the point estimate, not yet significant).
> The append-only **record read cache** (`Storage.RecordReadCache.cs`) answers a point-read record from a cached
> table-file page instead of one `RandomAccess.Read` per record, generation-invalidated on every mutation; the
> INSERT regression it first caused (`ConcurrentDictionary.IsEmpty` acquiring every lock on the buffered
> per-record `AppendBytes` path) was root-caused and fixed with one plain `volatile bool` guard. This milestone
> was never a target and was not expected to be reachable — it is a bonus on top of the CRUD-parity campaign.
> The core package validates against the published 2.3.14 API baseline.

### Added

- **Append-only record read cache (`Services/Storage.RecordReadCache.cs`).** A primary-key point read paid one
  `RandomAccess.Read` syscall per record — measured at 3.0-3.1 µs of the 4.3 µs `SELECT * FROM docs WHERE id = @id`
  (the append-only record path had no read cache, while SQLite answers from its page cache). The cache keeps raw
  table-file pages (page-aligned `config.PageSize` blocks, capacity `config.PageCacheCapacity`, gated by
  `config.EnablePageCache`; ciphertext for an at-rest encrypted file, decrypted per read exactly as before, so no
  encryption property changes). A record wholly inside one cached page is served from it; a record that straddles
  a page boundary, is larger than a page, or whose page cannot be loaded falls through to the existing pread path.
  Each page carries the file's cache generation: every mutating Storage entry bumps it (`AppendBytes`,
  `AppendBytesMultiple`, `WriteRecordInPlace`, `BufferOrWriteOverwriteInPlace`, `TryBufferInPlaceOverwrites`, the
  tombstone / buffer / flush helpers, `Write`, `WriteBytes`), and `InvalidateFileHandles` / `DropRecordReadCache`
  drop the pages (compaction, migration, `DROP TABLE`). Page buffers are rented from `ArrayPool<byte>.Shared` and
  returned in `CloseReadHandles`; the cache is enabled only for a writable handle (a read-only handle beside a
  writer stays on the direct pread path). `SHARPCOREDB_RECORD_READ_CACHE=0` turns the cache off for an A/B
  against itself.
- **`Storage` constructor overload kept binary-compatible.** The record read cache's opt-in
  `enableRecordReadCache` flag is a new 5-parameter public constructor overload; the original 4-parameter
  `Storage(ICryptoService, byte[], DatabaseConfig?, PageCache?)` signature is restored as an overload
  (delegating with the cache off), so a consumer compiled against 2.3.14 keeps binding and PackageValidation
  against the published 2.3.14 package passes.

### Fixed

- **The record-read-cache INSERT regression.** The first arm run read INSERT at 0.945x (15/48, p = 0.013) while
  READ had risen to 1.313x. Cause: the dictionary `InsertBatch` runs inside an engine transaction, so
  `AppendBytesMultiple` takes its buffered branch and calls `AppendBytes` once per record (100,000 calls per rep);
  the invalidation hook's guard `recordReadCaches.IsEmpty` (`ConcurrentDictionary.IsEmpty` acquires every lock of
  the dictionary, like `Count`, ~0.2 µs per call) cost ~20 ms per rep even with an empty cache (in-process per-rep
  alternation: `engine-write` 89 vs 69 ms/rep, all other stages equal). Fix: a plain `volatile bool
  recordReadCachePopulated` flag (set before the first page is stored, cleared in `ReleaseRecordReadCaches`) gates
  the invalidation hooks and `DropRecordReadCache`; the per-record path pays one volatile read. Same-binary on/off
  A/B after the fix (6 pairs, quiet gate QUIET): INSERT on/off 0.96-1.06 (median 1.02; A/B-vs-SQLite ratio 1.039
  vs 1.042 — equal), READ 1.30-2.04 (median 1.44).

### Changed

- **Measured result (quiet gate QUIET, 2×24-rep `--pk-default`, archives `pk_default_20261218_173237.json`,
  `..._173305.json`, 48 pooled reps):** INSERT **1.090x** (42/48, p < 0.0001), READ **1.495x** (43/48,
  p < 0.0001), UPDATE **1.451x** (38/48, p = 0.0001), DELETE 1.197x (25/48, p = 0.89). Interleaved A/B vs master
  `de339746` (6 pairs × 8 reps, order alternated): engine ops READ +50.2 % (6/6 pairs, median pair ratio 1.53),
  INSERT equal (median pair ratio 1.02), UPDATE +19.3 %, DELETE cell 0.958x → 1.014x. Cross-session absolute
  ops/sec are not comparable (box drift); the same-session interleaved A/B and the pooled-rep rule of
  `SQL_UPDATE_PARITY_DEEP_DIVE.md` §0.2 are the claim.

### Documentation

- `docs/performance/sharpcoredb-pk-default-prev-vs-curr-2026-12-18.png` — the corrected comparison chart
  (bottom panel is the same-session interleaved A/B, no cross-session box drift);
  `docs/performance/SQL_UPDATE_PARITY_DEEP_DIVE.md` §0.4 (record read cache: profile, design, the INSERT fix,
  final table and A/B); `docs/performance/CRUD_PARITY_FEASIBILITY_REVIEW.md` §9 (the milestone);
  `docs/performance/WORKLOG.md` session 134 and session 135 (release 2.3.15); plan status log.

### Testing

- Core suite on the final tree: **5 551 / 0 failed / 0 errors / 1 skipped** (522.0 s, 2026-12-18).
- Canaries: `RecordReadCacheTests` (9: repeated point reads at-rest and plaintext, same-length in-place UPDATE
  visible after a warm read, DELETE + re-INSERT of the same key, buffered transaction update visible inside the
  transaction and after commit with rollback, compaction after warm reads, bounded cache under capacity pressure,
  `EnablePageCache=false`, read-only handle beside a writer) and `PkPointReadFastPathTests` (5).
- After the constructor-overload compatibility fix: targeted regression set 20 classes **158/158** on the
  rebuilt binary (`RecordReadCacheTests`, `PkPointReadFastPathTests`, `ReadOnlyModeTests`, `BufferedAppendTests`,
  `SqlInPlaceUpdateTests`, the FixedWidth set, `DeleteInsertSameKeyTests`, `InsertBatchPrimaryKeyKeyReuseTests`,
  `SimpleSelectProjectionTests`, `BatchPreScanAndMixedTests`, `BatchParallelClassificationTests`,
  `BTreeIndexTests`); `DocumentationConsistencyTests` 9/9. Clean pack `SharpCoreDB.2.3.15.nupkg` validates
  against 2.3.14 with no ApiCompat errors.

## [2.3.14] - 2026-12-18

> **Fair-PK CRUD parity and a DROP TABLE handle fix; no public signature removed.** The encrypted contiguous
> DELETE no longer decrypts the record payload, the contiguous UPDATE batch buffers under one `appendLock`, a
> primary-key point read answers straight from the PK B-tree (single pread, memoised header probe, no per-read
> closure), the commit-time tombstone batch writes only the touched pages, `DROP TABLE` releases the storage
> handles and memos of the table's data file, the literal-SQL UPDATE classifier parses numeric SET literals as
> spans behind a per-batch shape memo, and the fair SQLite INSERT/READ harness arms are in place. On the quiet
> box (8 paired reps) the fair-PK SQL-free batch arm is ahead of SQLite on UPDATE (+72 %), DELETE (+16 %) and
> INSERT (+11 %) and at parity on READ; the literal-SQL chart arm sits at 0.88x on UPDATE (per-statement
> parse). `DatabaseProbe` now requires a real JSON object prefix before reading a directory `meta.dat` as
> plaintext (#768). The core package validates against the published 2.3.13 API baseline. Full detail below.

### Changed

- **DELETE without a payload decrypt (encrypted, deferred-index contiguous DELETE).**
  `TryResolveDeferredDeleteTargets` resolves every key through the PK B-tree and accepts the batch only when
  every resolved offset sits at the encrypted fixed-width stride and every 4-byte length prefix equals the live
  ciphertext payload size; anything else keeps the decrypt-and-verify path
  (`TryReadContiguousFixedWidthRecords`). No payload byte is decrypted and the batch-wide plaintext range is not
  allocated on the proof path. Canaries: `FixedWidthBulkDeleteEncryptedProofTests` (out-of-order layout, stale
  deferred index, no-decrypt proof, byte-identical twins).
- **One `appendLock` per contiguous UPDATE batch.** The contiguous fixed-width UPDATE opens each AEAD frame
  straight into the row buffer it patches and re-seals (`ICryptoService.TryDecrypt`,
  `IStorage.TryDecryptRecordPayload`), then buffers the whole batch under a single lock
  (`IStorage.SealInPlaceOverwritePayload` / `TryBufferInPlaceOverwrites`, `IStorageEngine.SealInPlaceUpdatePayload`
  / `TryUpdateInPlaceSameLengthBatch`). Encrypted 10k SQL UPDATE batch: 26.5-27.8 -> 19.9-21.9 ms (probe, two
  runs per state).
- **PK point-lookup fast path.** `Table.TrySelectIndexedPointLookup` answers a primary-key `WHERE pk = value`
  lookup directly from the PK B-tree (a B-tree hit plus a live record read; a miss, tombstone or undecodable
  record falls back to the legacy chain). `Storage.Append.ReadBytesFrom` fetches a small record (<= 508 bytes
  payload) with one pread and decrypts straight into the returned array; `FileHasEncryptedHeader` is memoised
  per path and invalidated in `InvalidateFileHandles`; `AppendOnlyEngine.GetTableFilePath` no longer allocates
  a closure per read.
- **Uniform-slot tombstone commit.** `IStorage.BufferTombstonesForCommit(path, offsets, slotSize)` and
  `TombstoneRecordsWithSlotSize` write only the touched pages of a verified uniform-slot batch instead of
  reading the whole data file back (10k-delete batch allocation 4,398 -> 2,693 KB in a 20k-row probe).

- **Literal-SQL UPDATE classifier.** `SqlParser.TryParsePlainNumericLiteral(ReadOnlySpan<char>, DataType, out
  object?)` parses bare numeric SET literals as spans (quoted text, NULL, hex, expressions and other column
  types keep the text route); `UpdateShapeMemo` resolves the table and the SET/WHERE columns once per batch
  shape; `Table.IsSimpleWhereValueSpan` has a numeric fast path. Classifier allocation 120 -> 56 B/statement;
  profiled `parse` stage 18.4 -> 11.8 ms per 10,000 statements; quiet-box `--pk-default` UPDATE 0.80x -> 0.88x.
- **Fair SQLite INSERT/READ harness arms.** SQLite INSERT and READ now hold one prepared command built outside
  the timed window (READ consumes the row's columns); the SharpCoreDB READ arm reuses one parameter dictionary;
  the INSERT arms build their input rows/strings before the stopwatch.

### Fixed

- **`DROP TABLE` releases the storage-level cached handles and per-path memos** of the table's data file
  (`Table.InvalidateDataFileHandles` from `ExecuteDropTable`; `Storage.InvalidateFileHandles` also clears the
  write-encryption decision memo and its single-entry fast-path copy), so a table re-created at the same path
  no longer answers point reads with the dropped row. Canary:
  `PkPointReadFastPathTests.PointRead_AfterDropAndRecreate_SamePath_AnswersTheNewTable`.
- **`DatabaseProbe` requires a JSON object prefix before treating a directory `meta.dat` as plaintext (#768).**
  An encrypted directory `meta.dat` frame whose random nonce starts with `{` (1 in 256) was read as plaintext
  and reported `IsEncrypted=false`, flaking `ProviderDiagnosticsTests` on Linux/macOS. The probe now requires a
  real JSON object start within a 256-byte window; deterministic tests cover both a brace-leading encrypted
  frame and plaintext metadata.

### Documentation

- `docs/performance/CRUD_PARITY_FEASIBILITY_REVIEW.md` §7-8 (slices, quiet-box 8-rep results, verdict),
  `docs/performance/SQL_UPDATE_PARITY_DEEP_DIVE.md` (the two remaining levers: WHERE-literal string / PK B-tree
  span search and parallel batch classification, with yields, design, risks and test plan), and
  `docs/performance/WORKLOG.md` sessions 118-128.

### Testing

- Core suite on the final tree: **5 252 / 0 failed / 0 errors / 1 skipped** (2026-12-18).
- New canaries: `FixedWidthBulkDeleteEncryptedProofTests` (4), `FixedWidthBulkUpdateBufferIsolationTests` (2),
  `Net11/FixedWidthBulkUpdatePkVerificationAllocationTests`, `Net11/FixedWidthBulkUpdateEncryptedAllocationTests`,
  `PkPointReadFastPathTests` (5), `BatchCanonicalUpdateFastPathTests` (3), and the Manual
  `BenchmarkProtocolArchiveTests.PkDefaultArchive_RecordsPerRepRows_AndPairedRatios`.

## [2.3.13] - 2026-12-17

> **Performance, SQLite compatibility and security; no public signature removed.** The two published security
> advisories are closed (GHSA-86xv — single-file encryption / plaintext refusal, GHSA-64x6 — ADO.NET pool key), the
> strict parser refuses unreadable SQL instead of running it truncated, SQLite function/expression parity and
> PostgreSQL transactions with Npgsql parity land, the tool surface (#676) and both-layout process lock (#675) arrive,
> parameters no longer travel through SQL text (#674), and the .NET 11 / C# 15 performance campaign trims
> INSERT/READ/parser allocations (#758–#763) under the core PackageValidation gate (#764), now validated against the
> published 2.3.12 baseline. Full detail in the sections below.

### Added

- **The PostgreSQL endpoint takes part in the database's transactions (#706, from #564).** `BEGIN` / `START
  TRANSACTION` opens a session transaction whose first write takes ownership of the storage transaction, `COMMIT` /
  `ROLLBACK` end it and release the gate, and every other statement enters the database's `TransactionGate` for its own
  run — so a second connection's statement waits for an open transaction (and fails with `55P03` after the same 10 s
  gRPC uses). A statement that fails inside a transaction fails the transaction (`25P02` until it ends; `COMMIT` then
  answers `ROLLBACK`), several statements in one simple query are one implicit transaction, and ReadyForQuery reports
  the real status (`I` / `T` / `E`), so `NpgsqlTransaction` works. `PgWireTransaction` is the new per-connection
  object; `BinaryProtocolTransactionTests` (336 lines) pin it.
- **Npgsql drives the PostgreSQL endpoint end to end (#708 — tests only).** `NpgsqlInteropTests` opens real
  `NpgsqlConnection`s over loopback against the fixture's handler: open + type loading, typed parameters in and out, the
  row count of `ExecuteNonQuery`, `Prepare()` with a `LIMIT $1` parameter and repeated Executes, `NpgsqlTransaction`
  rollback-then-commit, and an `NpgsqlBatch` whose failing statement rolls the batch back. On the master of 2026-12-16
  five of the six failed; all six pass with #704, #706 and #707 merged.
- **A page for tool authors (#676 item 7).** `docs/TOOL_AUTHORS.md` collects what a database tool needs in one place:
  identifier quoting (bare, `"…"`, `[…]`, `` `…` ``), string literals and the doubled-quote escape, `@name` parameters,
  `LIMIT`/`OFFSET` (with SQLite's refusal of an `OFFSET` without a `LIMIT`), which statements change data so a read-only
  connection can refuse the rest, the SQL type names with their `DataType` and CLR type, the `EXPLAIN` JSON contract
  (`version`/`format`/`plan`, the same model the server's `Explain` RPC returns), the supported-version policy, and the
  two forms this dialect does *not* accept yet (`INSERT OR IGNORE`/`INSERT OR REPLACE`, `MERGE`).
- **`SampleDatabase.Seed(db)` — one call, one documented database (#676 item 8).** Two tables with keys, a unique index and
  a plain one, a view, a stored procedure and a `VECTOR(3)` column with unit vectors; idempotent, and pinned in both
  storage layouts by `SampleDatabaseTests`, so a tool that shows something different is showing a real difference.
- **Schema collections a tool asks for first (#676, item 1).** `GetSchema("Indexes")` and `GetSchema("DataTypes")` threw
  `ArgumentException`, and `GetSchema("Columns")` without a table restriction returned zero rows, so a tool could not list
  a database it had not opened before. `Indexes` now reports the key and every declared index from the same catalogue
  `information_schema.indexes` answers from — so both surfaces agree, and a handle opened after a restart reports the same
  indexes — `DataTypes` lists the DDL types with their CLR type and create format, `Columns` without a restriction covers
  every table and view, and `MetaDataCollections` advertises both new collections so a tool discovers them. Tests:
  `SchemaCollectionsTests` (9).

- **Failures a tool can tell apart (#676 item 3).** Reopening a protected database with no password and with a wrong
  password both produced `Failed to decrypt database metadata…`. `SharpCoreDBException` now carries
  `SharpCoreDBErrorCode` — `PasswordRequired`, `PasswordIncorrect`, `DatabaseInUse`, `UnsupportedFormatVersion`,
  `NotADatabase`, `ReadOnlyViolation` — and the engine gained the typed exceptions behind it
  (`DatabaseInUseException`, `DatabasePasswordIncorrectException`, `ReadOnlyDatabaseException`,
  `UnsupportedDatabaseFormatException`). The password case is decided in the provider, which is the only layer that knows
  whether a password was supplied. Tests: `ProviderDiagnosticsTests`.
- **`DatabaseProbe.Identify(path)` — recognise a database without opening it (#676 item 4).** A plain text file used to
  "open" without an error. The probe reports the layout (`SingleFile`/`Directory`), whether the data is encrypted, the
  single-file format version and whether this build opens it, and explains a negative answer. It is read-only: it creates
  no file, takes no lock, and works on a read-only volume. The 512-byte header is documented in
  `docs/DATABASE_FILES.md`, and the provider refuses a path that exists but is not a database with
  `SharpCoreDBErrorCode.NotADatabase`.
- **The read-only guarantee and the lock written down (#676 item 5).** `docs/DATABASE_FILES.md` states what a read-only
  open guarantees (no write, nothing created, refused writes named, a legacy format refused rather than migrated,
  readers not pooled so `open → read → close` shows current data) and what happens when another process holds the
  database. A refused write is `ReadOnlyDatabaseException` in the engine and `ReadOnlyViolation` through the provider.
- **A read-only mode that never writes, and that reads current data.** `DatabaseFactory.Create(path, password,
  isReadOnly: true)` — and `ReadOnly=true` in an ADO.NET connection string — opens a database for reading only: every
  write statement is refused, the directory and the `.salt` are not created, a single-file database is opened with
  `FileAccess.Read` (so no code path can modify it) and a legacy format-v1 file is refused instead of being migrated.
  **A read-only connection is deliberately not pooled**: the provider builds a fresh instance per `Open` and disposes it
  on `Close`, so reopening a reader — the normal `open / read / close` shape — always shows what another instance has
  written since. Before this, a second connection was handed the first one's instance whatever mode it asked for. A
  single, long-lived read-only *instance* is still a snapshot at open (the engine caches per instance); reopen it, or
  use a read-write instance, to see later writes. Read-write stays the default and remains pooled, which is correct for
  writers in one process. Tests: `tests/SharpCoreDB.Tests/ReadOnlyModeTests.cs` (both storage modes, side by side with a
  writer, every write statement refused, the file content hash unchanged, a missing file and a missing salt refused
  rather than created, a read-only connection reopened after a write seeing the new row, and two open readers with their
  own instance).

- **One writer per database per process.** A read-write connection with the same path and password shares one instance
  with every other such connection — that is why two writers in one process see each other's data without reopening
  anything — and a second read-write connection to the same database with a *different* password is now refused instead
  of opening a second writer with its own caches and WAL on one file. Read-only connections never share (see above), and
  cross-process access is the separate lock work tracked in #675. Tests: `ReadOnlyModeTests`
  (`Provider_TwoReadWriteConnections_WithTheSamePassword_ShareOneInstanceAndSeeEachOther`,
  `Provider_TwoReadWriteConnections_WithDifferentPasswords_IsRefused`).

- **One process at a time on a single-file database (#675).** Two processes wrote one `.scdb` file with their own block
  caches, free-space maps and WAL state, so the second overwrote the first one's blocks and committed rows vanished
  silently. A `.scdb` file is now guarded by `<file>.lock`, opened with `FileShare.None` for the lifetime of the instance:
  the second process gets `InvalidOperationException` — *"already open by another process … close it there first"* —
  instead of corrupting the file. The OS releases the lock when a process exits, so a lock file left behind blocks
  nobody, and it records the owning pid for diagnosis. Within one process the lock is reference counted per path, so the
  provider's shared instance and a read-only reader beside a writer keep working; a read-only open never creates the lock
  file. The directory layout got the same lock in the same release (`<dir>.lock` beside the directory — see the Fixed
  entry below, issue #675 was closed with it). Tests: `DatabaseLockTests` (10).

### Changed

- **The legacy `ScdbFile` prototype is marked `[Obsolete]` (2026-12-16, nothing removed).** The type stays in the
  shipped assembly for binary compatibility, but `ReadBlock`/`WriteBlock`/`Flush`/`Vacuum*` are unfinished stubs; the
  attribute message points every caller at `SingleFileStorageProvider`, the supported `.scdb` path. **Single-file
  storage itself is unaffected:** `.scdb` stays a supported mode (`SingleFileStorageProvider` / `SingleFileDatabase` /
  `SingleFileTable`, selected automatically by a `.scdb` path), covered by the `SingleFile*` suites and the
  `SingleFileDirectoryParityTests` canary. Regression test:
  `tests/SharpCoreDB.Tests/Storage/ScdbFileDeprecationTests.cs`; the finish-or-remove decision stays an owner call
  (`ROADMAP.md` › In Progress › Legacy `ScdbFile` prototype).
- **Build hygiene from the .NET 11 / C# 15 audit (2026-12-16; see `docs/net11/NET11_C15_AUDIT.md`).**
  `src/SharpCoreDB/SharpCoreDB.csproj` now sets `IsAotCompatible`, so the AOT/trim analyzers run on every build
  (0 IL2026/IL3050 warnings), and the two properties that never existed in the .NET 11 SDK
  (`TieredPGOOptimize`, `PublishTieredAot`) are removed. `src/SharpCoreDB/Directory.Build.props` now imports the
  repository-root `Directory.Build.props`, so the root `NoWarn` list and package pins actually reach the engine
  project (its Release build drops from 274 to 48 warnings with no code change behind the difference).
- **Engine internals follow the project's own standards (2026-12-16).** `Table._engineLock` is a
  `System.Threading.Lock` instead of `new object()` (`CODING_STANDARDS.md` §5; the Table partials already used
  `Lock` for `_indexDefinitionLock`), and the never-called `RequiresEnhancedParser` helper in `SqlParser.DML.cs`
  — which allocated a full uppercase copy of the statement per call — is removed. Neither is behaviour-visible;
  both are covered by the core suite (4 185 tests, 0 failed, 1 skipped).
- **GZip and Brotli block compression use the .NET 11 span encoders (2026-12-16; audit §4.2).**
  `BlockCompressor.Compress` no longer allocates a `MemoryStream` + `GZipStream`/`BrotliStream` pair per block:
  GZip reuses a thread-static `GZipEncoder` through `Reset()` (quality 1/6/9 for Fastest/Optimal/SmallestSize),
  Brotli calls the one-shot `BrotliEncoder.TryCompress` (quality 1/4/11, window 22 — the mapping `BrotliStream`
  uses), both into an `ArrayPool<byte>.Shared` destination sized by `GetMaxCompressedLength`. Standalone probe,
  4 KB / 64 KB payloads, min of 5 rounds after warm-up: GZip 9 632 → 3 144 B/op and 148 040 → 49 392 B/op
  (76,8 → 71,0 µs / 1 376,7 → 1 354,7 µs), Brotli 9 488 → 3 112 B/op and 147 732 → 49 192 B/op (332,0 → 171,3 µs,
  ~1,9× faster on 4 KB, and 548,6 → 498,7 µs on 64 KB). Frames stay readable by the stream decoder and the BCL's
  own `GZipStream`/`BrotliStream` (round-trip + cross-reader tests), and an empty payload produces a valid frame
  that round-trips to empty (the .NET 11 GZip-stream behaviour), pinned by
  `BlockCompressor_EmptyPayload_ProducesValidFrameThatRoundTrips`. Decompression stays stream-based, like Zstd,
  for the reason documented on `Decompress`.
- **A parameter value no longer travels through the SQL text — reads, and INSERT / UPDATE writes (#674, steps 1 and 2,
  closes the issue).** `ExecuteQuery(sql, parameters)` and `ExecuteSQL(sql, parameters)` used to render every value into
  the statement (`BindParameters`), so the parser read it back out of the text — the round trip behind #672 (a value with
  a newline, a tab or a double space matched no row, and `'a  b'` shared a cached plan with `'a b'`). #697 stopped
  rendering early on the read path, but the typed route it wired could not actually run: `EnhancedSqlParser` had no
  production for `@name` (only `?`) and nothing in `src` constructed a `ParameterNode`, so
  `ParseStrictWithEnhancedParser(template)` threw and the statement was bound after all. Now:
  - **Reads.** The parser reads `@name` / `:name` into a `ParameterNode`; the executor normalises the dictionary keys the
    way `ParameterBinder` does (`@p`, `:p` and `p` all resolve, and a missing parameter is the binder's "Missing required
    parameter" error instead of a NULL); and a parameterised `SELECT` this path can read in full runs from its template
    with the dictionary — no bound copy of the statement is built. `NOT` over a comparison follows SQL's three-valued
    logic, so `WHERE NOT kind = @kind` no longer keeps a row whose `kind` is NULL.
  - **Writes (step 2).** `INSERT … VALUES` and `UPDATE … SET … [WHERE …]` whose values are parameters or literals build the
    row / the SET values from the parameter objects and convert them to the column's storage type (`float[]` for a
    VECTOR, `byte[]` for a BLOB, `Guid`, `DateTime` pass straight through; anything else converts through the computed-SET
    converter) — the value never becomes statement text. An UPDATE's WHERE is evaluated by the same AST evaluator with the
    same dictionary (a qualified column, `[Table].[id] = @id` as linq2db writes it, is resolved against the statement's
    table) and handed to a new `ITable.UpdateAffectedCount(Func<Dictionary<string, object>, bool>, updates)`
    overload, under which `Table` and `SingleFileTable` run their usual position-aware (in-place), constraint-checking
    update path.
  - **What still renders, deliberately:** a statement with a `JOIN` (the legacy join executor is the reference), a
    positional `?` placeholder, SQLite's `IN (VALUES (…))` form, a subquery, a `CASE` / `GROUP_CONCAT` / `STRING_AGG`
    select item, a `sqlite_master` / `information_schema` / `GRAPH_RAG` query, a statement the parser cannot read in full,
    `INSERT … SELECT` / `ON CONFLICT` / `INSERT OR …` / `RETURNING`, a computed SET value (`SET n = n + 1`), and `DELETE`.
  - Tests: `ParameterReadPathTests` (8), `ParameterTypedReadTests` (8: the `ParameterNode` the parser produces, a
    parenthesised OR, an OR chain, an IN list, `NOT` over NULL, a missing parameter — both layouts) and
    `ParameterWritePathTests` (7 × 2 layouts: values with `=`, quotes, line breaks, tabs and NULL through INSERT and
    UPDATE, a multi-row UPDATE, a no-match UPDATE, an update without a WHERE, and a value that looks like a SET clause).

### Security

- **GHSA-86xv-48fp-47r6 — a single-file database created with a password is now encrypted.** `DatabaseFactory.Create`
  turned the caller's password into `options.EncryptionPassword` and left `options.EnableEncryption` at its default
  `false`, so `factory.Create("app.scdb", password)` wrote the file in plain text and then opened it with *any*
  password — the password protected nothing. Supplying a password (or a raw key) is the statement of intent, so it now
  enables encryption; `DatabaseConfig.NoEncryptMode` remains the explicit opt-in to a plaintext file. This also covers
  `SharpCoreDB.Server` with `StorageMode: SingleFile`, which builds its instance the same way.
- **GHSA-86xv-48fp-47r6 — a plaintext `.scdb` is refused when a password is supplied.** A plaintext file cannot honour
  a password, so opening one with a password now throws an `InvalidOperationException` that names the way out (open it
  once without a password and run `DatabaseFactory.ChangePassword`, or rewrite it with `StorageFormatSwitcher` and
  `EnableEncryption = true`). `DatabaseOptions.AllowPlaintextFileWithPassword` keeps the old behaviour for a host that
  must keep serving such a file while it migrates. **Existing `.scdb` files may be plaintext** — check them before
  upgrading.
- **GHSA-64x6-xm68-562m — the ADO.NET provider's instance pool is keyed by the database path and the exact password.**
  `SharpCoreDBInstancePool.GenerateCacheKey` hashed `"{connectionString}|{password}".ToLowerInvariant()` to 32 bits and
  `AcquireInstance` trusted a hit, so two databases could share one instance (one tenant reading another's rows) and a
  password that differed only in case was accepted. The key is now the full path plus the password verbatim, a hit is
  verified with a constant-time password comparison, and the path is lower-cased only on the file systems that ignore
  case. `ReleaseInstance` takes the database path and uses the same password the acquisition used, so a
  password-less connection no longer leaks a pooled reference.

### Fixed

- **`SimdHelper.ComputeHashCode` no longer loads a vector only to read it back byte by byte (2026-12-16).** The
  "AVX2/SSE2/NEON" bodies did the serial FNV-1a work through `GetElement(j)` per byte, paying a vector load and an
  extraction for nothing; the hash is now one bounds-check-free scalar FNV-1a loop (`SimdHelper.Operations.cs`).
  The output is bit-identical — persisted page checksums stay valid, pinned by
  `SimdHelperTests.ComputeHashCode_MatchesThePinnedFnv1aReferenceValues` — and a standalone probe measured 0–8 %
  faster on 64 B / 4 KB buffers and equal at 512 B. `BufferConstants.SIMD_HASH_THRESHOLD`'s comment no longer
  claims AVX2 acceleration.
- **`CA2014` stackalloc-in-loop in `Storage.Append.FlushBufferedOverwrites` hoisted out of the loop (2026-12-16).**
- **`changes()`, `total_changes()` and `last_insert_rowid()` answer with a `FROM` too (#718).** They lived only in the
  no-FROM path, so with a table `SELECT last_insert_rowid() FROM t` returned every column of the scanned row (the hidden
  row key included) and `WHERE changes() IS NOT NULL` matched nothing. The three now live in the shared evaluator
  (`SqlScalarExpression`) and read the parser the statement runs on, which `SqlScalarExpression.UseConnection` makes
  available for the length of a statement that names one of them; outside a statement they answer NULL. Tests:
  `ConnectionFunctionTests`.
- **A `SELECT` without `FROM` answers an aggregate over its single row (#719).** `SELECT sum(1)`, `SELECT avg(2)`,
  `SELECT count(*), sum(2)` and the scalar `SELECT min(1, 5)` returned no row (the aggregate routing reads a table) and
  `SELECT group_concat('a')` was a syntax error on the strict AST parser. A no-FROM SELECT is now answered by
  `ExecuteSelectLiteralQuery` before that routing, and the string aggregates go to the AST path only when the statement
  has a `FROM`; in the literal path an aggregate is its value over that single row (`count(*)` is 1, `sum(x)` is x as a
  number, `total(x)`/`avg(x)` a real, …). Tests: `AggregateWithoutFromTests`.
- **`CURRENT_TIMESTAMP`, `CURRENT_DATE` and `CURRENT_TIME` answer on every path (#720).** They worked only in a SELECT
  without `FROM`; the select list (single table, JOIN and AST), a `WHERE` in directory storage and a `WHERE` in
  single-file storage read them as a column ("no such column: current_timestamp" / no row). Each path now evaluates the
  keyword through `SqlScalarExpression` — UTC text, as SQLite answers it. Tests: `CurrentTimeKeywordTests`.
- **`min` and `max` with two or more arguments are the scalar functions with a `FROM` (#721).** Any `MIN(`/`MAX(` in the
  select list sent the statement to the aggregate path, which reads a one-column call, so `SELECT min(id, 5) FROM t`
  returned no row; the AST path's own `EvalMinMax` made every number a real and answered NULL for a third argument.
  Only a one-argument call is routed as an aggregate now (`HasMinMaxAggregate`), and the scalar forms reach the shared
  evaluator, whose `EvalMinMax` copy is removed. Tests: `ScalarMinMaxTests`.
- **`glob()`, `like()` and `total()` answer as SQLite's functions (#722).** On the string path `SELECT glob('a*', name)
  FROM t` returned the scanned rows, `SELECT like('a%', 'abc')` the call's own text, `WHERE glob('a*', name)` was "WHERE
  predicate is not supported" and `SELECT total(id) FROM t` returned the scanned rows (the AST path NULL per row).
  `glob()` and `like()` (with SQLite's optional escape) are in the shared evaluator's function set — 1, 0 or NULL on the
  string and AST paths alike — with a new single-pattern matcher `SqlGlobPattern` (`*`, `?`, `[set]`, ranges, `[^…]`,
  case-sensitive), and the aggregate `total(x)` is answered as a real (`0.0` over no rows). Tests:
  `GlobLikeTotalFunctionTests`.
- **The AST path reads arithmetic, concatenation and a comparison as a select item (#723).** On a statement with a
  subquery, a set operation or a typed parameter, `SELECT id + 1`, `id * 2 - 1`, `(id + 1) * 2`, `-id`,
  `name || 'x'`, `SELECT id = 1 AS v`, `==` and `WHERE id + 1 = 2` were syntax errors ("Unexpected trailing content") or
  "Expression type 'BinaryExpressionNode' is not supported for value extraction"; the string path answered them all
  already. The parser now has the comparison layer over `||`, then `* / %`, then `+ -`, unary sign and `==` (a sign in
  front of a number stays the literal's own, #711), and the AST executor evaluates the same way. Tests:
  `AstSelectExpressionTests`. The negative-literal math cases #710 had to leave out of its AST theory now run there
  too (#717).
- **A call to a function the engine has nowhere now raises SQLite's `no such function` (#709).** `SELECT no_such_fn(id)
  FROM t` answered every column of every row, `SELECT format_type(23, -1)` answered the text `format_type(23, -1)`, and
  `WHERE no_such_fn(name) = 'a'` matched nothing — each evaluator answered the functions it knows and handed the rest
  back, and the caller read the call as a literal, a column or NULL. All four paths now raise `InvalidOperationException`
  ("no such function: …"); `SqlFunctionNames` lists the names another path does answer (the AST row functions,
  `SqlFunctions`, aggregates, window functions, `CHANGES`, `LAST_INSERT_ROWID`, `ULID`/`NEWID`, `MATCH`, graph
  functions), so only a name no path knows is refused. Tests: `UnknownFunctionTests`.
- **`ceil`, `floor`, `mod`, `pow`, `power`, `sqrt`, `char`, `unicode` and `unhex` answer on every path (#710).** They
  lived only in the AST evaluator (or nowhere), so a `SELECT` without a subquery answered `ceil(1.5)` as the text
  `ceil(1.5)` and `ceil(x)` as every column of every row. They are now the shared evaluator's (`SqlScalarExpression`),
  with SQLite's results: an integer stays an integer, a math argument counts only when all of it is a number, NaN
  (`mod(7, 0)`, `sqrt(-1)`, `pow(-1, 0.5)`) is NULL, `char` gives U+FFFD for a value that is no code point. Tests:
  `ScalarMathFunctionTests`.
- **The AST parser reads a number as SQLite does (#711).** `ParseLiteral` accepted only `\d+(\.\d+)?`, so on a statement
  with a subquery or a JOIN `WHERE x = -2.5`, `abs(-3)`, `IN (-1, 2)` and `SELECT -1 AS v` were syntax errors, `1e3`
  was cut at the `e`, and an integer past `int.MaxValue` threw `OverflowException`. It now reads a sign (spaces allowed
  after it), `.5` / `5.`, and an exponent, as `int` when it fits, `long` past that, `double` for a fraction or an
  exponent. Tests: `AstNegativeLiteralTests`.
- **A comparison inside an expression is the value 1, 0 or NULL (#712).** `SqlScalarExpression`'s parser read only `||`
  and arithmetic, so `iif(1 = 1, 'y', 'n')` answered the text `iif(1 = 1, 'y', 'n')`, `iif(id = 1, 'y', 'n')` answered
  every column of every row, `id = 1 AS v` answered every column, `ORDER BY id = 2` did not order, and on the AST path
  `EvaluateBinaryValueExpression` returned NULL for any condition. The parser now reads `= == != <> < <= > >=` at
  SQLite's precedence and both evaluators give 1 / 0 / NULL through `TryCompare`. Tests: `ScalarComparisonTests`.
- **A JOIN's `WHERE` compares a row value with the invariant text, not the current culture (#715).**
  `EvaluateSingleJoinCondition` compared `val.ToString()` with the literal text, so on a comma-decimal machine (nl-NL)
  `JOIN … WHERE a.x = -2.5` matched no row (`(-2.5).ToString()` is `"-2,5"`) while the en-US CI stayed green. The value
  is formatted with `SqlLiteralFormatter.Invariant`, the formatter the literal text is written with.
- **The PostgreSQL endpoint decodes binary `Bind` parameters and describes a statement's parameters (#707).** Bind
  skipped the parameter format codes and turned every value into a UTF-8 string, and Parse dropped the parameter
  types — so an `int4` 42 reached the engine as `"\0\0\0*"` and any parameterised Npgsql command failed. Parse keeps the
  types, `PgParameterDecoder` decodes a binary value by type (bool, bytea, text family, int2/int4, int8/oid,
  float4/float8, numeric, uuid, date/timestamp/timestamptz) into the CLR value the engine binds, a text value stays a
  string, and an undecodable value is refused (`0A000` / `22P03`). Describe of a statement reports one type per
  parameter (`$n`), and a `Bind` no longer leaves its portal name on other statements. Tests:
  `BinaryProtocolBinaryParameterTests`.
- **Describing a statement no longer runs its query (#704).** `Describe` of a statement (`'S'`, what Npgsql's
  `Prepare()` sends) ran its SELECT to learn its columns — every `$n` read as NULL (a `LIMIT $1` failed and was
  described as `NoData`) and every prepare cost a run. A statement's columns now come from its projection and the live
  schema (`QueryResultColumns`, which #684 already used), and the statement keeps its types (`StatementTypeOids`) so a
  later Execute sends its values in them; a portal is still described by running it once and keeping the rows (#683).
  Tests: `BinaryProtocolDescribeStatementTests`.
- **Npgsql 6, 7 and 8 type loading is recognised (#705).** Those versions load enum labels with
  `SELECT pg_type.oid, enumlabel FROM pg_enum …` (the type table not aliased) where 9 and later write `typ.oid`; the
  enum result's columns came back wrong. `NpgsqlEnumLabelsPattern` accepts both. Tests:
  `NpgsqlTypeLoadingTests` replays the captured text of each version.
- **`POST /api/v1/execute` reports the rows its statement changed (#702).** `DatabaseController.ExecuteNonQueryAsync`
  answered `RowsAffected = 0` whatever the statement changed; it now reads `IDatabase.GetLastChanges()` straight after
  `ExecuteSQL`, as the gRPC `ExecuteNonQuery` and the ADO.NET provider do (#682 fixed the same zero on the PostgreSQL
  wire). The test project now references the host project under an alias to reach the REST controllers. Tests:
  `RestExecuteRowsAffectedTests`.
- **A binary-protocol connection closed under an in-flight read is reported as a disconnect, not a server error
  (#701).** On Windows a `NetworkStream` whose socket is closed while a read is pending reports a
  `NullReferenceException` (its internal socket field is cleared by `Dispose`) instead of the `ObjectDisposedException`
  the platform documents; `BinaryProtocolReader.ReadMessageAsync` let it escape, so the handler logged
  "Binary protocol error … NullReferenceException" at the read's resume point and counted a failed request for a client
  that had simply gone away. The reader's reads now go through one guard that maps that exception to
  `ObjectDisposedException` — which `IsClientDisconnect` already classifies as a disconnect — while keeping the message
  semantics (partial reads reassembled, a peer that closes mid-message is an `EndOfStreamException`). The test client's
  `ConverseAsync` also closes its socket and awaits the handler on **every** outcome now: a conversation that threw used
  to skip both and leave the handler reading a socket disposed underneath it, which is how one fault became a cluster
  of failures. Tests: `BinaryProtocolReaderResilienceTests` (5) and
  `BinaryProtocolDisconnectTests.ConverseAsync_WhenTheConversationThrows_PropagatesItAndLeavesNoLiveHandlerBehind`.
- **`UNION` / `INTERSECT` / `EXCEPT` now honour their arms — both layouts.** Found by re-measuring the SQL support
  matrix ([`docs/storage/SINGLE_FILE_SQL_LIMITATIONS.md`](storage/SINGLE_FILE_SQL_LIMITATIONS.md)) on 2026-12-15:
  `SELECT id FROM t WHERE id = 1 UNION SELECT id FROM t WHERE id = 2` answered **one row in directory mode and none in
  single-file mode**, `INTERSECT` answered both rows, `EXCEPT` answered the row it should have removed, and a union of
  two identical arms only looked right because the same table was scanned twice. The routing in
  `SqlParser.ExecuteSelectQuery` never sent a set operation to `AstExecutor.ExecuteSetOperation` (the helper that named
  them, `RequiresEnhancedParser`, was never called), so the legacy single-table path read the second arm as part of the
  first arm's `WHERE` clause. A top-level `UNION`/`UNION ALL`/`INTERSECT`/`EXCEPT` is now detected outside string
  literals, quoted identifiers and parentheses (`SqlParser.HasTopLevelSetOperation`) and routed to the set-operation
  executor, and a set operation whose arm carries a named parameter is re-parsed from its bound text (the enhanced
  parser reads `?` but not `@name` in an expression). Tests: `SetOperationQueryTests` (7 cases × 2 layouts; 11 of the 14
  were red before the change).
- **`ExecuteCompiledQuery` with parameters returned no rows in directory mode, and an aggregate compiled to the wrong
  shape.** Found on the same pass: `Prepare("SELECT id FROM t WHERE id = @id")` + `ExecuteCompiledQuery(stmt, { id = 1 })`
  answered zero rows on directory storage, because `CompiledQueryExecutor.Execute` ignored its `parameters` argument and
  filtered with the delegate the plan compiled (it compared the column to the parameter's *name*); single-file already
  answered the row. `QueryCompiler.Compile` also built a plan for a select list it cannot aggregate, so
  `Prepare("SELECT COUNT(*) AS c FROM t")` answered one empty row per table row. A plan with parameters, an aggregate, a
  window function, `DISTINCT`, `GROUP BY`/`HAVING` or a `JOIN` now runs through the parser on its own SQL text — the
  same rows `ExecuteQuery` returns — and the compiled executor keeps the plain single-table filter/projection. Tests:
  `CompiledQueryParameterTests` (5 cases × 2 layouts; 4 of the 10 were red before the change).
- **Three gaps in #685, found by CastleSoft's follow-up pull requests (#693, #694, #695).** All three were measured on
  master first, with their test files in place: 12 of the 51 assertions failed before any change here.
  - **`IS NULL` in an AST condition threw.** A searched-form `CASE WHEN kind IS NULL THEN …` — and any `WHERE` that
    reaches the AST evaluator with `IS [NOT] NULL` — raised `NotSupportedException: Operator 'IS NULL' is not supported in
    AST WHERE evaluation`: the parser emits `IS NULL`, `IS NOT NULL`, `IS NOT SOME` and `IS NOT NONE` as operators of
    their own, and the evaluator knew only `IS SOME` and `IS NONE`. All six are handled now.
  - **`group_concat` / `string_agg` of a group holding only NULLs returned `''`** instead of SQLite's `NULL`, found by
    PR #694's `ExecuteQuery_GroupConcatOfOnlyNulls_IsNull`.
  - **A lone `WHERE NOT` in single-file storage returned no rows, and a nested negation over NULL returned the NULL row**
    (PR #695, taken as sent): `SingleFileTable`'s simple-condition fast path compiled a lookup of a column named
    `NOT kind`, and the three-valued check behind `NOT` looked only at the outermost operand, so `NOT NOT kind = 'r'`
    returned a row whose `kind` is NULL. `SqlInPredicate.IsUnknown` follows the negations through `TryParseNot`,
    `SqlInPredicate.HasUnquotedWhitespace` keeps a multi-token "column" out of the fast path, and the two identical
    `IsComparisonOnNull` copies became one.
  - Their three test files are here as the pins: `SelectCaseExpressionTests` (11, CASE in both storage modes),
    `GroupConcatTests` (14, `group_concat`/`string_agg`, GROUP BY, the all-NULL group) and `WhereNotTests` (26, bare
    `NOT`, `NOT ( … )`, `NOT EXISTS`, a parameter, an indexed column and the NULL cases, in both storage modes).
- **`CREATE VIEW IF NOT EXISTS` registered the view under the name `IF`.** The name was read from a fixed position, so the
  clause shifted it and `SELECT … FROM <view>` then answered `Table <view> does not exist` — a view that existed everywhere
  except under its own name. `IF NOT EXISTS` is now recognised and skipped, and repeating the statement is a no-op.
  Found while building the sample database for issue #676 item 8; pinned by
  `SampleDatabaseTests.CreateView_WithIfNotExists_RegistersUnderItsOwnNameAndRepeatsAsANoOp`.
- **A directory-layout database is now locked to one process too (#675).** The single-file layout has held a
  `<file>.lock` since the previous change, but a directory database was still open to two writers — the defect the issue
  describes: separate block caches and free-space maps over one set of files, so the second process overwrites the first
  one's rows. The directory lock sits **beside** the directory (`app.lock` for `app/`) rather than inside it, so
  `Directory.Delete(path, true)` on an open database still works and a backup that copies the directory does not copy the
  lock. A second process gets `DatabaseInUseException`; a read-only open takes the shared holder when one exists and never
  creates the file; the lock is released last, after every table and storage engine has flushed.
- **A read-only open no longer leaves the next read-write open without a lock.** `DatabaseFileLock.Acquire` registered a
  holder for a read-only open that found no lock file; that holder owned no handle, so the read-write open after it joined
  it and held **no** operating-system lock at all. Such an open now returns a no-op lock and registers nothing, pinned by
  `DatabaseLockTests.Directory_WriterAfterALockFreeReadOnlyOpen_ReallyHoldsTheLock`.
- **`SingleFileWriteTests` reopens after an `await using`, not a sync `Dispose`.** The single-file provider releases its
  handles (and the lock) in `DisposeAsync`; the sync path leaves the lock behind for the next open in the same process,
  which made the reopen assertion flake once the lock existed.
- **SQL the parser could not read is now refused instead of run truncated (#685).** The query paths parsed a statement,
  printed `Unexpected trailing content` to the console and executed the part before it, so a caller received an empty or
  wrong result and no error — indistinguishable from a real answer. The execution paths now parse strictly
  (`SqlParser.ParseStrictWithEnhancedParser`) and throw `SharpCoreDB.Services.SqlSyntaxException`, which carries the
  statement, the position and the unread text (`RemainingText`). **This is a behaviour change**: a statement that used to
  "succeed" with the tail silently dropped now fails. `SqlQueryValidator.WarningSink` receives parser diagnostics instead
  of the console. PostgreSQL's `::` cast operator is refused by name (write `CAST(value AS type)`), which is the row this
  bit hardest — it had looked like a `:name` parameter to the router and returned no columns and no rows.
- **`WHERE NOT <comparison>` now filters instead of returning no rows (#685).** `NOT kind = 'r'` was not recognised by the
  condition evaluator (only the parenthesised `NOT (…)` form was), so the row set came back empty. Both storage layouts
  share `SqlInPredicate.TryParseNot`, so both are fixed, with SQL's three-valued reading kept (a NULL comparison stays
  UNKNOWN, so the row is not returned).
- **`NOT EXISTS (…)` is parsed and evaluated (#685).** Unary `NOT` had no production, so the parser read `NOT` as a column
  reference and dropped the whole clause; it now sits where SQL puts it — above a comparison and below `AND`, so
  `NOT a = 1 AND b = 2` still means `(NOT a = 1) AND b = 2`.
- **`CASE … WHEN … THEN … END` in a select list is evaluated (#685).** The select list had no `CASE` production, so the
  statement was answered with *every column of the table* and the `CASE` ignored. Both the simple form
  (`CASE kind WHEN 'r' THEN …`) and the searched form (`CASE WHEN … THEN …`) work, with `ELSE` and NULL when no branch
  matches.
- **`group_concat` / `string_agg` aggregate (#685).** The legacy aggregate path knew five function names, so a select list
  with `group_concat(label, ', ')` returned the raw rows, one per row. `ColumnNode` now carries the separator and the AST
  executor evaluates the string aggregates.
- **A correlated scalar subquery in the select list returns its value (#685).** `(SELECT COUNT(*) FROM child c WHERE
  c.parent_id = p.id)` was NULL for every row: the projection had no scalar-subquery case. The AST executor evaluates it
  per outer row, and `COUNT`/`SUM`/`AVG`/`MIN`/`MAX` (`GROUP BY` included) are evaluated by the same new aggregate
  projection, with SQLite's typing (counts are `long`).
- **`SELECT *` over a derived table returns each column once (#685).** The derived table's rows carry both the bare and the
  alias-qualified form of every column, so copying the row produced `t.name, name, t.kind, kind`.
- **A whole-file database write buffered inside a storage transaction is no longer encrypted twice.** `Storage.Write`
  and `Storage.WriteBytes` encrypted before handing the bytes to `TransactionBuffer`, and the commit drained that
  buffer back through `Storage.WriteBytes`, which encrypted a second time. `meta.dat` therefore landed on disk as
  ciphertext wrapped in ciphertext: it decrypted once to garbage, so the next open failed with `Failed to parse
  database metadata JSON (length: N)` — "The master password may be incorrect or the metadata is corrupted" — and the
  database (and `SharpCoreDB.Server`, whose every write runs inside a session storage transaction) refused to start
  until the file was deleted. Measured on the 2.3.12 container: `CREATE TABLE` via the REST API, then `docker stop` /
  `docker start` → `Exited (1)`; decrypting the file twice returned the valid JSON, which pinned the defect.
  Buffered bytes stay plaintext now and the commit is the single encode point. Regression tests:
  `tests/SharpCoreDB.Tests/DirectoryMetadataReopenAfterDdlTests.cs` (the `Storage` unit shape plus the server's
  transaction + DDL + `Flush` + commit sequence, and the plain-dispose, `ForceSave`, server-construction and
  concurrent-DDL reopen shapes).

- **A table name longer than 17 characters no longer overflows the single-file block name.** A block name is stored
  in the fixed 32-byte `BlockEntry.Name` field (31 usable characters), and `table:{table}:{suffix}` reached that limit
  early: the server's own tenant catalog creates `tenant_lifecycle_events`, so `table:tenant_lifecycle_events:columns`
  is 37 characters and the block registry threw `ArgumentException: Block name too long: 37 > 31` at the first flush —
  every `StorageMode: SingleFile` database was unstartable, and so was the documented example in
  `docs/server/CONFIGURATION_SCHEMA.md` §2. All block names now go through `Storage/Scdb/BlockNames.cs`, which returns
  every name that fits byte-for-byte unchanged and shortens a name that does not to
  `table:{head}:{sha256-prefix}:{suffix}` — deterministic, at most 31 characters, and distinct per table and per
  suffix. Vector-index artifacts (`sys:vec:{table}.{column}`) are shortened the same way. No migration is needed:
  over-long names could never be written. Regression tests: `tests/SharpCoreDB.Tests/SingleFileLongTableNameTests.cs`
  (the tenant-catalog table hosted and reopened twice, two long names sharing a prefix, a rename, and the naming
  contract itself).

- **A database left double-encrypted by an earlier release now repairs itself on open.** `Storage.Read` recovers one
  extra encryption layer when — and only when — the result is valid UTF-8, and rewrites the file with a single
  encryption so the repair happens once; anything else keeps its previous behaviour. A host that ran 2.3.12 with a
  storage transaction therefore reopens its data instead of failing with "Failed to parse database metadata JSON".
  Regression tests: `tests/SharpCoreDB.Tests/DoubleEncryptedMetadataRepairTests.cs` (the `Storage` unit shape, the
  idempotent rewrite, a binary blob that must not be "repaired", and a database whose `meta.dat` is wrapped in a
  second layer and is reopened twice).

- **A duplicate `CREATE TABLE` is an error again, the way SQLite answers `table t already exists`.** Both storage
  paths returned early only for `IF NOT EXISTS` and otherwise fell through, so a second `CREATE TABLE t (…)` replaced
  the catalog entry while the previous table's data block stayed on disk: the reported columns and the stored rows
  disagreed (measured in the server: a two-column `CREATE TABLE` over its own catalog table answered with that
  table's six columns and the new row inside). `IF NOT EXISTS` stays a silent no-op, which the tenant catalog and the
  EF migrations rely on. Regression tests: `tests/SharpCoreDB.Tests/CreateTableDuplicateTests.cs` (both storage
  modes, plus the `IF NOT EXISTS` no-op in both).

- **ADO.NET `ServerVersion` reports the released version.** `SharpCoreDBConnection.ServerVersion` answered the literal
  `SharpCoreDB 1.0.0` on every release, so a database tool that displays the value or branches on it read
  1.0.0 for 2.3.12 (issue #676 item 2). It now reads the provider assembly's version in three components. Regression
  test: `tests/SharpCoreDB.Tests/ProviderVersionAndWarningSinkTests.cs`.

- **Lenient SQL validation no longer writes to the host's console.** Every statement with a literal in it printed
  "SQL Security Validation Warnings" through `Console.WriteLine`, which lands in an IDE's, a service's or a test
  runner's output as if the application produced it (issue #676 item 6). The warning now goes to
  `SqlQueryValidator.WarningSink`, which is `null` by default; a host that wants it assigns its own logger. Regression
  test: `tests/SharpCoreDB.Tests/ProviderVersionAndWarningSinkTests.cs`.

### Documentation

- **Every promise in the manual was executed against both storage layouts (2026-12-15) and the wrong ones were
  corrected.** A probe ran ~110 SQL statements side by side against a `.scdb` file and a directory database; the claims
  that did not hold are fixed in the docs and the engine defects behind them are in the two Fixed entries above. Also
  corrected: `README`/`FEATURE_MATRIX` no longer say single-file mode lacks JOIN/GROUP BY/subqueries/aggregates (it
  shares the parser and was measured row-for-row); `manual/query.md` §6.3 now says the 100+ statistical aggregates and
  the window functions are the `SharpCoreDB.Analytics` **API** (a SQL `STDDEV(...)`/`ROW_NUMBER() OVER` answers the
  table's rows unchanged), §6.5 no longer lists `INSERT … ON CONFLICT` as an upsert (not honoured: the key violation is
  still raised), §6.7 says `information_schema.columns` lists a view's derived columns, §6.6 describes what the compiled
  executor answers; `SINGLE_FILE_SQL_LIMITATIONS` is re-measured with the new rows (`GROUP_CONCAT`/`STRING_AGG`, `NOT
  <comparison>`, `CASE`, correlated scalar subquery, derived-table `SELECT *`), the set-operations section, the corrected
  "choosing the right mode" table and error table; `DATABASE_FILES.md` documents the directory lock (`<dir>.lock` beside
  the directory); `TOOL_AUTHORS.md` no longer hard-codes a not-yet-released version.
- **Obsolete documentation removed, broken links fixed.** The four superseded per-release reports (`2.0.0.0`,
  `2.0.0.2`, `2.0.0.3`, `2.1.0-RC.3` "what changed") and the v1.7.0 `.github/issue-drafts/` folder are gone — the
  `CHANGELOG.md` sections are the canonical history — and every reference to them was pointed at the changelog. Five
  dead relative links in `Examples/`, `Examples/EventSourcing/` and the benchmark baselines README were fixed.

## [2.3.12] - 2026-12-12

> **A patch release: one file-handle defect and four security sinks, no API change.** A directory database now releases
> every table file when it is disposed asynchronously, so `DatabaseFactory.ChangePassword` can rotate its master password
> from the very process that opened it; and the engine no longer asks the filesystem whether a path exists before using
> it — four SonarCloud `VULNERABILITY` findings, fixed at the sink.

### Fixed

- **`IDatabase.DisposeAsync` now releases a directory database completely (issue #663).** The async teardown had
  drifted from the synchronous one: it disposed the storage engine, the WAL and the caches, but never closed
  `Services.Storage`'s cached file handles, so `<table>.dat` and the fixed-width overflow arena `<table>.ovf`
  stayed open after `DisposeAsync` returned. The directory was then locked for a rename — and a rename is exactly
  what `DatabaseFactory.ChangePassword` performs on a directory layout (`Directory.Move` of the live folder to a
  backup, then of the rewritten folder into place) — so rotating the master password of a directory database
  failed with `IOException: Access to the path '<db dir>' is denied` in any process that had opened it once.
  Both dispose paths now run one shared teardown, and the cached handles are closed again **after** the tables are
  disposed, because a table's final flush/compaction can re-open a write handle. The directory swap no longer relies on
  that being enough by itself: it names the cause instead of Windows' bare "access denied", and it retries a few times,
  because a directory whose files were just written is briefly held on Windows by a scanner or the search indexer —
  measured at ~1 in 200 rotations under concurrent load, with every file openable exclusively immediately afterwards, so
  neither this process nor another held it. A genuinely open handle still ends in the explicit message once the attempts
  are spent. Pinned by `DirectoryDisposeReleaseTests` (6 cases: `DisposeAsync`/`Dispose` leave every file openable with
  `FileShare.None` — with the `.ovf` arena present —, the folder rename itself, `ChangePassword` succeeds in the same
  process that opened and closed the database, with and without a user store, and a `.scdb` file is renameable after
  `DisposeAsync`); the three directory cases failed before the fix (the handle case naming both `welcome.dat` and
  `welcome.ovf`, exactly the reporter's output) and pass after it. The retry's own contract — attempt count, growing
  pause, only IO refusals retried, and everything the final message has to name — is unit-tested by
  `DirectorySwapRetryTests` (6 cases; with the retry disabled, exactly the two retry-dependent cases fail). Core suite
  stays green (3,576 tests, 0 failed).

### Security

- **A recorded data-file path can no longer leave the database directory.** `Database.ResolveDataFilePath` reduced a
  metadata-supplied path to its file name and resolves it against the directory that was opened; it used to prefer
  the recorded path whenever that one existed, which let a metadata document point a table at a file outside its
  folder and let any recorded value probe for the existence of an arbitrary path (`S6549`). A database written by an
  older build (absolute paths) keeps working and is rewritten in its relative form on the next save.
- **Vector-artifact cleanup no longer enumerates the database directory** (`S2083`, BLOCKER). The pass writes the
  "nothing here" marker for the artifacts this handle built or restored; the previous form listed `vec_*.bin` under
  the configured root and wrote through whatever the listing returned.
- **`SingleFileStorageProvider.Open` no longer probes the database file with `File.Exists`** (`S6549`). It attempts
  `FileMode.CreateNew` when `CreateImmediately` is set and falls back to `OpenOrCreate`, which removes both the
  existence oracle and the race with another process.
- **The four `Storage` read members open the file instead of testing it** (`S6549`): `Read`, `ReadBytes`,
  `ReadBytesWithRecordOffsets` and `ReadMemoryMapped` return `null` on `FileNotFoundException` /
  `DirectoryNotFoundException` / `UnauthorizedAccessException`, the same answer the probe gave, without the oracle.

Pinned by `DirectoryDatabaseRelocationTests`
(`DirectoryDatabase_RecordedPathOutsideTheOpenedDirectory_IsNotFollowed`) and
`VectorArtifactPersistenceTests.DroppedIndex_ClearsItsArtifact_SoNothingIsRestoredFromIt`. No public signature
changed; the gate state this closes is in [`quality/SONAR_AND_COVERAGE.md`](quality/SONAR_AND_COVERAGE.md).

## [2.3.11] - 2026-12-11

> **Catalog completeness and backup parity.** Three gaps closed without changing an existing signature: stored
> procedures now reach every metadata consumer, and the embedded engine and the .NET client each get the backup
> surface they were missing.

### Added

- **Stored procedures in the metadata contract (issue #658).** `IMetadataProvider.GetProcedures()` is an additive
  default member (→ `[]`), backed by the public `ProcedureInfo`/`ProcedureParameterInfo` records;
  `information_schema.routines` and `information_schema.parameters` are populated instead of answering empty by
  design; gRPC `GetSchema` takes `include_procedures` and fills `SchemaResponse.procedures[]`
  (`ProcedureSchema`/`ProcedureParameterSchema`); REST `/api/v1/schema?includeProcedures=true` answers
  `procedures[]`. Both layouts report the same records through `MetadataProjection.DescribeProcedures`, so a
  reopened database reports its procedures exactly as the creating session did. Pinned by `ProcedureMetadataTests`
  (18 cases: both layouts, the reopen, the empty database, tenant isolation, both metadata views and the
  pre-existing-implementation default member).
- **The ADO.NET provider names the catalog objects it could see (issues #570, #658).** `MetaDataCollections` now
  declares `Views` and `Procedures`, and `GetSchema("Views")` / `GetSchema("Procedures")` answer from the same
  `IMetadataProvider` records: `VIEW_NAME`/`IS_MATERIALIZED`/`DEFINITION`/`COLUMNS` per view, and
  `PROCEDURE_NAME`/`PARAMETER_COUNT`/`PARAMETERS`/`BODY` per procedure, where `PARAMETERS` is spelled the way
  `CREATE PROCEDURE` accepts it (`@emp_id INTEGER IN, @new_sal INTEGER OUT`). A schema tool that walks the
  collections used to stop at tables. Pinned by `ProviderSchemaCollectionsTests` (13 cases, both layouts).
- **An embedded backup API (issue #660).** `DatabaseFactory.CreateBackup(...)` with `BackupMode.LogicalCopy` — the
  default: schema as DDL, rows as SQL, the catalogue replayed, either layout, either direction, a different target
  password — and `BackupMode.Snapshot`, a `.scdb` file copy taken under an exclusive handle on the source. A
  snapshot is **refused with the reason** while another handle has the file open and for a directory database
  (which has no whole-database handle to serialize against); it never produces a silently torn copy. A
  `CreateBackup(IDatabase, …)` overload covers a database the caller already holds open. `BackupResult` reports
  `TablesCopied`/`RowsCopied`, and a wrong password, a missing source or an existing target leaves everything
  untouched. Pinned by `EmbeddedBackupTests`.
- **Typed backup operations in the .NET client (issue #659).** `SharpCoreDBConnection.ListBackupsAsync`,
  `StartBackupAsync` and `RestoreBackupAsync` ride the connection's own channel, TLS configuration and bearer token,
  with `BackupKind`/`BackupDescriptor`/`RestoreOutcome`, `BackupKindNames` (an unknown wire kind maps to `Full` and
  stays visible in `RawKind` instead of throwing), the differential `baseId` rule enforced locally, and one
  documented `BackupPermissionException` for the administrator-only refusal. Pinned by `BackupClientTests`.

### Changed

- `SharpCoreDBConnection.GetSchemaAsync` takes `includeProcedures` and forwards it (issue #658).
- Docs corrected where they contradicted the code: `manual/server.md` still said a view is not persisted (2.3.9
  persisted it) and `manual/database.md` still said a layout conversion is unavailable
  (`ScdbMigrator`/`StorageFormatSwitcher` ship it). Both sections now also point at the embedded backup API.

## [2.3.10] - 2026-12-10

> **A log-hygiene patch.** Two CodeQL alerts — 156 (*clear-text storage of sensitive information*) and 157 (*exposure of
> private information*) — pointed at the same debug line in `ExecuteQuery`: when batch logging was enabled it wrote the
> first row's column name **and its value** into the log. It now reports only whether the result set carries data.

### Fixed

- **A row value no longer reaches a log line.** `SingleFileDatabase.ExecuteQuery` wrote `first row first value:
  key=…, value=…` to the batch log (gated by `SCDB_BATCH_LOG`), so any query result could put a caller's data into a log
  file. It now writes `result set contains data` or `result set is empty` and nothing else — the same rule the 2.3.7
  log-forging sweep applied to statements (a class plus a length, never the text). Landed as PR **#657**, the stronger of
  the two autofix proposals; **#656**, which redacted only the value, is closed as superseded because both alerts point at
  the same line. CodeQL closes both alerts on its next analysis of `master`.

## [2.3.9] - 2026-12-10

> **The catalog-persistence release.** A CHECK constraint, a view and a stored procedure were schema objects that only
> the session which created them could see, so the metadata route a client opens per call reported half a database — and
> a reopened database accepted rows its own CHECK constraints reject. Both storage layouts now persist the whole
> constraint set and the catalog, single-file storage enforces CHECK for the first time, and the stored-procedure
> registry is no longer process-wide.
>
> **Version note:** the branch carried `2.3.8` while this work was in progress. The first publish run of this release pushed
> **SharpCoreDB 2.3.9** but the 27 satellite packages still at `2.3.8` (each package project carries its own `<Version>`);
> a follow-up aligned all of them on **2.3.9**, which is the coherent set. The `2.3.8` satellite packages therefore exist on
> the feed with this content and can be unlisted if unwanted — `2.3.9` is the release to use. Version numbers in the text
> below ("against 2.3.8") name that intermediate build.

### Fixed

- **A literal in a `SELECT` list is a value, and a qualified column the row does not carry is no longer refused.** Two
  shapes the "unknown column is refused" rule rejected even though they are legal: `SELECT 1` (a literal has no column to
  resolve against a row — EF Core projects `1` for an `EXISTS` check) and `SELECT v.company_id` where the derived row is
  keyed `c0.Id`/`Id` because the join materialized only the columns its `ON` matched (EF Core's `Include` shape). Both threw
  `no such column: 1` / `no such column: CompanyId`, which broke **6 of 116** `SharpCoreDB.EntityFrameworkCore.Tests` cases
  that pass on 2.3.7. A SELECT-list literal is now parsed as a literal by both projection paths (it used to be looked up as
  a column and projected `NULL`), and the refusal is scoped to what it promised: an **unqualified** name the row does not
  carry at all — `SELECT body FROM a_view_without_body` and `SELECT missing FROM t` still answer `no such column`, and a
  qualified reference keeps the `NULL` 2.3.7 returned. Pinned by `ViewMissingColumnTests` (+4 cases, both layouts) and the
  full EF Core suite — **4 of the 8 cases in that file fail with the `src` change stashed**, while the two refusal cases
  stay green in both states.

- **An outer join's empty side contributed no columns, and a JOIN after a derived table was not executed at all.** Two
  shapes made a qualified projection resolve to nothing: `FROM t c LEFT JOIN u v` with **no rows** in `u` produced rows
  without any `v.*` key (`JoinExecutor` derived its NULL placeholders from a sample row, and an empty side has none), and
  `FROM (SELECT …) c0 LEFT JOIN t v` dropped the join entirely (`AstExecutor.ResolveSourceRows` returned from its derived
  branch before the join loop). Before 2.3.8 the first returned `NULL` silently; with part 7's unknown-column rule it threw
  `no such column: title`, which is how 6 of 116 `SharpCoreDB.EntityFrameworkCore.Tests` cases broke and why part 11 had to
  scope the rule back. Both are fixed at the cause — an outer join's declared columns answer when a side has no rows, and the
  derived branch now shares one join loop with the base-table branch — so a row is authoritative for **both** forms and the
  refusal applies to qualified names again (`no such column: v.missing`). The full investigation, the measured shape-by-shape
  matrix and the two candidates the measurements refuted are in `internals/DERIVED_TABLE_PROJECTION_PLAN.md`. Pinned by
  `JoinProjectionColumnTests` (8 cases × both layouts) and `ViewMissingColumnTests` — **8 of the 20 cases those files first
  held fail against the pre-fix build**, while the EF Core suite stays **116/116** and the core suite **3504 passed / 0
  failed**.
- **Silent zero-row joins: a chained `FULL OUTER JOIN`, `LEFT`/`RIGHT OUTER JOIN`, and a literal in an `ON` predicate.**
  Asking "is that chained-join note not a future bug?" found three defects in the legacy join path, each silently wrong:
  `… INNER JOIN … FULL OUTER JOIN …` produced **zero rows** (the look-ahead knew `FULL` but not `FULL OUTER`, so the first
  join's `ON` swallowed the second join); `LEFT OUTER JOIN`/`RIGHT OUTER JOIN` were **not in the parser's vocabulary at
  all** (as a second join the first `ON` swallowed them, as a first join nothing matched the pattern); and a **literal in an
  `ON` predicate never matched** (`ON c.id = 1`, `ON c.name = 'Acme'` — every side was resolved as a column name on both
  rows). All three are fixed: the pattern accepts `(?:LEFT|RIGHT|FULL|INNER|CROSS)(?:\s+OUTER)?` in the capture and the
  look-ahead and the type is compared by prefix, an `ON` side that is a literal is compared as a value, and a chained outer
  join takes its left-side NULL placeholders from **every** source merged so far (`LeftKeysForNulls`). Pinned by
  `ChainedFullOuterJoin_KeepsTheUnmatchedRightRow`, `ChainedFullOuterJoin_ReturnsBothUnmatchedSides`,
  `ChainedLeftOuterJoin_IsExecuted`, `ChainedRightJoin_EmptyMergedLeftSide_ProjectsNullForEveryLeftSource` and
  `InnerJoin_OnALiteral_Matches` (both layouts) — **6 of the 22 cases in `JoinProjectionColumnTests` fail against the build
  before these fixes**.

- **Always the newest stable package, and never a vulnerable or deprecated one, is now the repository's rule** (owner
  directive, 2026-12-10): `Directory.Packages.props` carries the newest stable pin, the CI gates
  (`dotnet list package --deprecated` / `--vulnerable` / `--outdated` over `SharpCoreDB.CI.slnf`) must all report nothing,
  and a project that needs to deviate does it through central package management rather than an inline version. This release
  is the first measured against that rule, and all three gates report nothing.

- **`Serilog.Sinks.PeriodicBatching` is gone — the sink uses Serilog's own batching.** The package is deprecated for
  **every** version ("legacy, no longer maintained"), and Serilog 4.x batches natively, so `SharpCoreDB.Serilog.Sinks`
  implements `Serilog.Core.IBatchedLogEventSink` (note the `IReadOnlyCollection<LogEvent>` batch signature) and configures
  `LoggerSinkConfiguration.Sink(sink, new BatchingOptions { … }, level)` instead of wrapping a `PeriodicBatchingSink`. The
  public API is unchanged — the same `batchPostingLimit`/`period` arguments now map to `BatchSizeLimit` /
  `BufferingTimeLimit`. Verified live: a logger writing through `WriteTo.SharpCoreDB(db)` puts **5 of 5** events in the log
  table and they read back as `Message`/`Level` rows.

- **`Microsoft.Bcl.Cryptography` is pinned at 11.0.1 for CVE-2026-128145** (GHSA-jhxf-6qff-p2jg, High, CVSS 7.5): every
  `10.0.0`–`10.0.15` and `11.0.0` is affected, the fixes are `10.0.16`/`11.0.1`. The vulnerable copies arrived
  **transitively** (via the Sqlite/EF dependencies) in six projects, so the pin is central and
  `CentralPackageTransitivePinningEnabled` — already on — raises them; `--vulnerable --include-transitive` now reports
  nothing.

- **`MessagePack` 4.1.1 and `Google.Protobuf` 3.37.0** are the newest stable. `SharpCoreDB.AppHost` (which must opt out of
  central package management for the Aspire SDK) and `SharpCoreDB.Aspire.Hosting`'s `VersionOverride` carried `4.0.0`
  inline, which is why the central pin alone left the old version resolved.

- **`Microsoft.Identity.Web` is pinned at 4.16.1 for CVE-2026-80092** (GHSA-699m-v2jh-245p, Moderate): `<3.16.0`,
  `4.0.0`–`4.15.0` and `4.16.0` are affected. OrchardCore's sample pulls `4.10.0` transitively. With it, the four packages
  that solution reached behind `SharpCoreDB.CI.slnf` were taken to their newest stable — `AWSSDK.Core` 4.1.3,
  `Elastic.Clients.Elasticsearch` 9.6.1, `HtmlSanitizer` 11.0.88 and `MailKit` 5.1.0 — so `SharpCoreDB.sln` (not only the CI
  filter) reports nothing for `--deprecated`, `--vulnerable --include-transitive` and `--outdated`.

### Changed

- **Single-file storage runs a vector query through the optimizer for the first time.** `SingleFileDatabase` never attached
  an `IVectorQueryOptimizer`, so on a `.scdb` file `CREATE VECTOR INDEX` registered a definition and built nothing, and
  `ORDER BY vec_distance_*(…) LIMIT k` always scanned and sorted every row. The factory now passes a per-database scoped
  optimizer (the same `CreateScoped` the directory layout uses) and the parser receives it when it is created, so both
  layouts accelerate the same query and persist the same artifact.

- **A format conversion between the two storage layouts is refused instead of silently producing an empty database.**
  `ScdbMigrator.MigrateAsync` and `StorageFormatSwitcher.SwitchToScdbAsync`/`SwitchToDirectoryAsync` streamed the source's
  `*.dat` blocks into the target and reported `Success = true` — but the layouts are not block-compatible: directory
  storage keeps its schema in `meta.dat` (read through `IStorage`, not as a block) and encrypts every record with a key
  derived from the master password, while a `.scdb` file keeps its schema in `sys:tabledir` with its own key material,
  and a target's table directory is only written by the engine's own DDL. Measured before the fix: a directory database
  with a table, a row and a view migrated "successfully" into a `.scdb` whose `GetTables()` was **empty**. Both entry
  points now return a failed result with the reason and the supported alternative (a logical copy: schema through
  `IMetadataProvider.GetCreateTableScript`/`GetConstraints`/`GetViews`, rows through SQL), and leave the source untouched;
  the dead block-copy machinery is gone. Pinned by `DirectoryToSingleFileMigrationTests` (both directions, nothing
  exported, source still readable) and by `ScdbMigratorTests`, whose four "migration succeeds" cases were rewritten —
  they never opened the target, which is exactly how the defect hid. `StorageFormatSwitcher` still refuses: it wraps an
  already-open provider and has no password with which to open a second database — the supported route is `ScdbMigrator`
  with both master passwords, described under **Added** below.

### Added

- **A built vector index survives a restart, on both storage layouts.** `CREATE VECTOR INDEX` built an HNSW graph that
  lived only in the process: closing the database threw it away, so the next open rebuilt it from the rows (minutes on a
  large table). The engine now persists the built index as an artifact — `vec_<table>_<column>.bin` beside a directory
  database, a `sys:vec:<table>.<column>` block inside a `.scdb` file — and restores it at open, so the first query after a
  restart answers from the stored graph instead of rebuilding it. The artifact carries a SHA-256 **fingerprint of the vector
  column** plus the row count; on open the fingerprint is recomputed and a mismatch discards the artifact, after which the
  query scans (correct, just not accelerated). The fingerprint covers the vectors and nothing else, so an update of an
  unrelated column keeps the index while an insert, a delete or an edited embedding retires it — and a close **after** such a
  write deletes the artifact rather than re-stamping the stale graph with the new row set's fingerprint, so a later open can
  never be told the graph is fresher than it is. The payload is opaque to the engine
  (`IVectorQueryOptimizer.TrySerializeIndex`/`LoadIndex`, both default members, so an optimizer with nothing to persist
  still compiles and simply scans); a database without a vector index carries no artifact, and `DROP INDEX` leaves nothing
  to restore. Pinned by `VectorArtifactPersistenceTests` (the engine's own seam, both layouts, recording optimizer) and
  `VectorIndexPersistenceTests` (the shipped package: same ids and distances before and after the restart, restored without
  a rebuild, discarded after a vector insert, nothing to restore after `DROP INDEX`) — **4 of the 8 new cases fail with the
  `src` change stashed**, on both layouts of the two stale-graph cases.

- **The user store can be managed, not only populated.** `GetUsers()`, `UserExists(name)`, `DeleteUser(name)` and
  `ChangeUserPassword(name, current, next)` are now on `IDatabase`/`IUserService` — added as **default interface members**
  (`false`/empty), so an implementation that predates them still compiles. `ChangeUserPassword` verifies the current
  password and rotates the user's random salt, so a captured salt+hash pair cannot be reused. Both layouts implement them
  over the same `UserService`, and every change persists (a deleted user stays deleted after a reopen). Pinned by
  `UserManagementTests` (both layouts, the full lifecycle plus a reopen).

- **`StorageFormatSwitcher` converts a database when it is given both master passwords.** `SwitchToScdbAsync(path,
  sourcePassword, targetPassword)` and `SwitchToDirectoryAsync(path, sourcePassword, targetPassword)` run the same logical
  copy as `ScdbMigrator` and, on success, point `CurrentProvider` at the new layout — opened with the target password and
  encryption, because the conversion created an encrypted target — and dispose the old provider. The password-less
  overloads keep refusing, and now say why in the same breath: the switcher holds an already-open provider and cannot open
  a second database without the passwords. Pinned by `StorageFormatSwitcherTests` (both directions, the swap, and the
  refusal leaving the provider and the target untouched).

- **A migration between the two storage layouts is now a real logical copy, and it takes the source and target master
  passwords.** `new ScdbMigrator(sourcePath, targetPath, sourcePassword, targetPassword)` opens the source, replays its
  schema (tables with their CHECK constraints and column extras, then the declared indexes, then the views and the stored
  procedures) and copies the rows with SQL through `LogicalDatabaseCopy` — the engine's own write path, so every
  constraint, default and codec behaves exactly as it would in a freshly created database. Both directions work
  (directory → `.scdb` and `.scdb` → directory), `MigrationResult.TablesCopied`/`RowsCopied` report what was copied, the
  target must not exist (an existing database is never overwritten), a wrong source password fails with no half-written
  target left behind, and a target created with a password is **encrypted** — a migration must not hand back less
  protection than the source had. It carries the whole catalogue: CHECK constraints, declared indexes (including a
  `UNIQUE` one, which the target now enforces), views, stored procedures and the user store — in either direction, because
  both layouts keep a user store. Pinned by `DirectoryToSingleFileMigrationTests` (directory → `.scdb`, `.scdb` →
  directory, target exists, wrong password, unique index carried and enforced), `SingleFileUserStoreTests` (the user store
  crossing both ways) and `ScdbMigratorTests`.

- **`DatabaseFactory.ChangePassword(dbPath, currentPassword, newPassword)` changes the master password of an existing
  database.** The two layouts cost very different amounts of work, and both are handled: a `.scdb` file already stores a
  random data-encryption-key in its header wrapped by a key derived from the password (`KdfSalt` + `WrappedDek` +
  `KdfIterations`, with an `EncryptionKeyId` rotation counter), so the password change re-wraps **that same DEK** under a
  fresh salt and bumps the counter — **O(1), no data rewritten**; a directory database has no data-key indirection
  (every record is encrypted with a key derived from the password), so it is rewritten by the logical copy into a
  sibling directory with the new password and swapped in atomically, carrying rows, CHECK constraints, indexes, views,
  procedures and `users.json`. A wrong current password is refused and the database is left exactly as it was (the
  original directory is restored, the temporary one deleted), and so is a request whose new password equals the old one.
  Pinned by `PasswordChangeTests` — both layouts, reopening with the new password (row, both CHECK constraints, view and
  index intact, and the CHECK still refuses a violating row), the old password refused, `users.json` carried, a wrong
  current password refused with the database untouched.

  Two defects surfaced by making this work are fixed with it: directory metadata stored an **absolute** `DataFile` per
  table, so a copied or moved database folder pointed every table at the old location (`Database.ResolveDataFilePath`
  now resolves the path against the directory that was opened — see Fixed), and an **encrypted `.scdb` could not be
  opened with its password alone** (also Fixed).

- **Single-file storage enforces a declared `UNIQUE` index.** It has no index objects, as 2.3.8's refusal said — but it
  does have the table's unique-key machinery (the primary-key tuple sets, canonicalised per collation), so a unique column
  list is enforced through that: `CREATE UNIQUE INDEX` is accepted, checked on INSERT, batch INSERT and UPDATE, dropped by
  `DROP INDEX`, and rebuilt on open from the catalog block. Two honest rules, both matching SQLite: a tuple with a `NULL`
  part cannot collide, and `CREATE UNIQUE INDEX` over rows that already hold a duplicate is refused instead of registering
  a constraint the data violates. The declared definition now records **every** column too — `CREATE INDEX … ON t(a, b)`
  used to persist only `a`, which described a different index than the one declared. Pinned by
  `SingleFileUniqueIndexTests` — **all 9 of its cases fail against 2.3.8**, because the statement was refused outright and
  a column-level `UNIQUE` was not enforced at all.

- **A single-file database has a user store.** `CreateUser`/`Login` used to throw `NotSupportedException` there, so a
  `.scdb` deployment had no database users at all while a directory one did. The store is the same document `users.json`
  holds — a JSON map of user to salt and derived key — kept in a `sys:users` block of the file, so the file's encryption
  covers it and a write follows the same durability path as a schema write. The credential logic is shared: `UserService`
  now takes an `IUserStoreBacking`, and the two layouts differ only in where the document lives (one credential
  implementation, not two). A migration carries the store in **both** directions, so the earlier "users only travel
  between directory databases" limitation is gone. Pinned by `SingleFileUserStoreTests` (login after a reopen, login after
  a password change, no plaintext user name in an encrypted file, both migration directions) — **all 5 cases fail against
  2.3.8**.

- **`CREATE MATERIALIZED VIEW` no longer pretends to materialize.** The statement stored the definition **and** ran the
  query once, caching the rows in a member nothing ever read: the query path has always re-executed the definition, so
  the cache paid for a full `SELECT` at CREATE time and bought nothing — and it made the statement execute and validate
  its query, so a view over a table that does not exist yet was rejected where SQLite accepts it and fails at use.
  `MATERIALIZED` is now a **declared** flag end to end: stored, persisted, reported by `IMetadataProvider.GetViews()`,
  and documented as "not cached, no `REFRESH`" (`ViewInfo.IsMaterialized`, `manual/advanced.md` §13.2,
  `features/README.md`, `FEATURE_MATRIX.md`), with `ViewDefinition.CachedResults`/`LastRefresh` marked reserved. Pinned by
  `MaterializedViewSemanticsTests` — a materialized view sees rows inserted after it was created (the canary that keeps a
  future cache from landing without a refresh), and a view over a missing table is accepted at CREATE and fails at query
  (that one failed before).

### Fixed

- **A user change could be lost by a second handle.** The user store is one JSON document, so every operation is a
  read-modify-write of the **whole document**; each handle held the copy it loaded at open, so the later write dropped the
  other's change — a user deleted through one handle came back on the next write from the other (a resurrected account),
  and a rotated password silently reverted to the old hash. Mutations now run under **one gate per store document** (shared
  by every handle in the process, keyed by the file path) and re-read the document inside it; `Login`, `UserExists` and
  `GetUsers` re-read rather than trusting the snapshot (cached-first, so the common path stays cheap). Pinned by
  `UserManagementTests.TwoHandles_DoNotLoseEachOthersUserChanges`.
  <br/>Scope, stated honestly: **directory storage is coherent across handles in one process**. A **single-file** handle
  cannot see another *live* handle's write at all — the provider keeps its block registry per instance, which is true for
  tables as much as for users — so the model there is one handle for user changes, and other handles pick them up when they
  open the file (`SingleFileUserStore_IsManagedThroughOneHandle` pins exactly that). Two **processes** are last-writer-wins
  on both layouts; that needs a lock outside the language.

- **An auto-increment sequence no longer restarts, and a logical copy carries it.** Two halves of one thing: single-file
  storage kept its key generator in memory only — re-derived from the surviving rows on every open — so a key deleted from
  the top of the range was handed out **again**, and a copy of a table whose keys had come in with explicit ids made the
  generator produce an already-used key (`UNIQUE constraint failed: notes.id`). The high-water mark is persisted in the
  catalog block now (`DatabaseCatalogDto.TableAutoIncrement`, written on flush and on close, and only when it changed), the
  generator also observes the key of any row that arrives with one, and `LogicalDatabaseCopy` carries each table's sequence
  to the target — both directions, across layouts — so a retired key stays retired. Measured before: `.scdb` after a delete
  handed out 3 where 4 was due, and a migrated table handed out 3 where 6 was due. Pinned by `AutoIncrementTests` (reopen,
  delete-then-reopen, both copy directions — **3 of its 6 cases failed before**).

- **An unknown column is refused instead of projected as a blank one.** `SELECT body FROM <view>` where the view projects
  only `id` — and `SELECT missing FROM t` on a plain table — returned a result set whose column was `NULL` in every row: the
  query "succeeded" against a column that does not exist. SQLite answers `no such column: body`, and so does this now, on
  both the row-projection path and the derived-table/`AstExecutor` path that expands a view (which is why a view was the
  most visible case). A computed item (`upper(name) AS n`) is unaffected, and a column whose value is `NULL` is not mistaken
  for a missing one. Pinned by `ViewMissingColumnTests` — **all 4 of its cases failed before this** (both layouts, view and
  table).

- **A table's data-file path is stored relative, not absolute.** Directory metadata recorded `D:\…\mydb\notes.dat`, so it
  described the machine and folder the table was created in; the loader resolves that (part 5), but the stored document
  itself stayed location-bound. It is the bare file name now (`notes.dat`), resolved against whichever directory is opened,
  and a database written by an older build — still holding absolute paths — keeps working and becomes relative on its next
  save. Pinned by `DirectoryDatabaseRelocationTests.DirectoryDatabase_PersistsItsDataFilesByFileName` plus the move/copy
  cases.

- **`QueryPlan.ToJson()` no longer needs reflection.** It called `JsonSerializer.Serialize(object)`, which is
  `[RequiresUnreferencedCode]`/`[RequiresDynamicCode]` and raised **IL2026 + IL3050** for every native-AOT consumer of the
  plan contract — exactly the deployment the plan exists for. It serializes through the source-generated metadata now
  (`AotJsonSerializer`, with `QueryPlan`/`QueryPlanNode` registered in `SharpCoreDBJsonContext`), and a measured
  `dotnet publish -p:PublishAot=true` went from **4 warnings to 0**. The JSON is byte-identical (PascalCase, declaration
  order), pinned by `QueryPlanJsonTests`.

- **A reopened single-file table forgot its column-level `UNIQUE` constraint.** `CREATE TABLE t (email TEXT UNIQUE)` on
  `.scdb` recorded the constraint in the session that created it and in no other: the table directory has a slot for a
  column's flags but none for a unique column list, so a second handle accepted the duplicate the first one rejected. The
  constraints now travel in the catalog block (`DatabaseCatalogDto.TableUniques`, where the table CHECKs already live) and
  are restored on open —
  `SingleFileUniqueIndexTests.ColumnUniqueConstraint_OnSingleFile_IsEnforcedAndSurvivesAReopen` failed before this and
  passes after.

- **An encrypted `.scdb` can be opened with its password alone.** `DatabaseFactory.Create("db.scdb", password)` built its
  options from `DatabaseOptions.CreateSingleFileDefault()`, which has `EnableEncryption = false`, and never put the
  password into the options — so a file created with encryption could not be reopened through the factory at all: the
  provider saw an encrypted header with encryption switched off and threw *"This SCDB file is encrypted; open it with
  EnableEncryption = true and the correct EncryptionKey"*, and the password the caller had just supplied was never even
  considered. The factory now passes the master password to the provider when the caller supplied no raw key, and the
  provider treats *encrypted header + supplied key material* as "open it encrypted". This is **detection, not a default
  change**: a new file still follows `options.EnableEncryption` exactly, so nothing starts being encrypted behind a
  caller's back, and a raw-key caller keeps its key. Found while making `ChangePassword` work, pinned by
  `PasswordChangeTests` (the `.scdb` cases reopen with the new password through a plain `Create`).

- **Moving or copying a directory database no longer keeps the schema and loses the rows — and a copy no longer writes
  into the original.** Directory metadata records an **absolute** data-file path per table, captured at `CREATE TABLE`
  time, and `Database.Load` used it verbatim. So `Directory.Move` on a database folder left every table pointing at the
  old location (`GetTables()` listed them, `SELECT` returned zero rows, and nothing said why) — and a **copy** was worse
  than broken: while the original was still in place, the copy resolved to the *original's* data file, so writing through
  the copy modified the database it had been copied from (measured: two rows in the original became three). The path now
  resolves at load against the directory that was actually opened (`Database.ResolveDataFilePath`), which makes Explorer
  or `xcopy` a valid way to move or back up a directory database. Pinned by `DirectoryDatabaseRelocationTests` — moved
  folder, copied folder, and a write through the copy that must leave the original at two rows (**2 of its 3 cases
  failed before the fix**, one of them reporting the original with three rows).

- **A CHECK constraint, a view and a stored procedure now survive a reopen — and single-file storage enforces CHECK at
  all.** Three persistence paths lost half of a database's schema, which is what a client's metadata route (one fresh
  handle per call) exposed: `TableMetadataDto` had no field for `ColumnCheckExpressions`/`TableCheckConstraints`, so
  `Database.Load` padded both lists with nulls and a **reopened database accepted rows SQLite rejects**; a view lived
  only in the parser's registry, so `CREATE VIEW` was visible to the session that issued it and gone for the next
  handle; and single-file storage wrote the column entry's reserved `CheckLength` tail as zero while no table-level slot
  existed at all — and `SingleFileTable` evaluated a CHECK **nowhere**, so `.scdb` storage accepted rows a CHECK should
  have rejected even in the creating session. Both layouts now persist the whole constraint set (two `TableMetadataDto`
  fields for directory storage; the column tail's schema extras plus a new `sys:catalog` block for single-file, whose
  table directory has no slot for a column check's expression, a table check, a view or a procedure), views and
  procedures travel in the same catalog document (`catalog` key / `sys:catalog`) and are re-seeded **lazily** when the
  parser is created, so a read-only metadata handle pays nothing for them. Enforcement is one resolver per layout, on
  every write path (INSERT, batch INSERT, and the shared UPDATE applier, which covers the WHERE-matched,
  computed-value, batch-by-key and by-primary-key entry points). Four defects found while fixing it are fixed with it:
  the procedure registry was `static`, so a procedure created in one database was **executable from every other
  database in the process** and its body ran there — the tenant leak #570 closed for views, still open for procedures;
  a column CHECK containing a nested call was truncated at the first `)` (`CHECK (length(code) = 3)` was stored as
  `length(code)`, so the table rejected every row — one depth- and quote-aware reader, `SqlCheckClause`, now serves both
  layouts); `SingleFileTable.AddColumn` did not extend the per-column CHECK list, which drifted it out of alignment and
  dropped the last column's check from the catalog; and a `COLLATE LOCALE(…)` column lost its culture on reopen
  (`ColumnLocaleNames` was persisted by neither layout). Pinned by `ConstraintPersistenceTests`,
  `ViewPersistenceTests` and `ProcedurePersistenceTests` (directory, page-based and single-file, each reopening through
  `DatabaseFactory` — a second handle, the shape the studio uses), `TableCheckConstraintTests` (single-file added to its
  matrix) and `TableDirectoryManagerTests`. **38 of the first 42 new cases failed before the fix**; the wider core suite
  is green (3.404 tests). The reported case was also re-run end to end — a second handle on the same path, per layout,
  `artifacts/checkview-probe.txt` — and reports both checks, the view, a round-tripping script and a rejected violating
  insert. The `catalog` metadata key is written only when there is a view or a procedure to store, so a database without
  catalog objects keeps its document shape; old files read back unchanged.

- **A declared index now survives a reopen — and a `UNIQUE` index is still enforced.** `CREATE INDEX`,
  `CREATE UNIQUE INDEX` and `CREATE VECTOR INDEX` registered the index in the engine's in-memory registry only, so
  `information_schema.indexes`, the gRPC `GetSchema` and REST `/schema` index lists, `CREATE INDEX IF NOT EXISTS`,
  `DROP INDEX <name>` and the `sqlite_master` index probe all described a different table on the next handle; a
  `CREATE UNIQUE INDEX` stopped rejecting duplicates after a reopen — the same silent integrity loss as the CHECK
  defect above — and in `.scdb` it was recorded but **never** enforced. The declared definition
  (`PersistedIndexDto`: name, columns, kind, vector algorithm, uniqueness, SQL) is now part of the schema — the
  per-table `Indexes` list for directory storage, the catalog block's `TableIndexes` for single-file — replayed through
  the same registration path the DDL uses and read by every catalogue surface through one reader (`IndexCatalog`).
  Vector-index **definitions** persist too; their index data does not (it is rebuilt on demand by the optional
  optimizer), and the definition is reported as such rather than pretending the acceleration is there. Two deliberate
  behaviour changes: `information_schema.indexes` lists **declared** indexes only — the automatic per-column hash
  indexes were an engine detail a reopened handle could never reproduce, so the same table described itself differently
  on every open — and a `UNIQUE` index is enforced by both layouts, single-file through the table's unique-key sets (it
  has no index objects) instead of refusing the statement. Pinned by `IndexPersistenceTests` (**all 21 of its cases fail
  against 2.3.8**).

### Testing

- **The native-AOT probe lives in the repository now**: `tests/SharpCoreDB.AotProbe` (its `README.md` has the commands). It
  creates a database, closes it and reopens it through a second handle on **both** layouts, asserting that CHECK
  constraints, a view, a stored procedure, a declared index, a declared `UNIQUE` index, a column `UNIQUE`, the user store
  and the query-plan JSON all survive — with `JsonSerializerIsReflectionEnabledByDefault=false`, so a plain `dotnet run`
  checks the same thing a publish does. It stays outside `SharpCoreDB.CI.slnf` on purpose: the publish needs the platform's
  native toolchain, and it is the only place IL2026/IL3050 surface, so it is a documented manual gate before a release.

## [2.3.7] - 2026-12-09

> **The hardening and studio-parity release.** Everything a database studio needs over the network was verified
> contract by contract — all 32 gRPC RPCs implemented, per-session transactions, `GetSchema`, real `rowsAffected`,
> zero-row metadata, `sqlite_master`, and backups — and the defects that verification and CI surfaced were fixed:
> a tenant scope that failed open, unauthenticated schema/database enumeration, statements copied into log lines,
> 90 `cs/log-forging` findings, a `WHERE` the engine cannot evaluate matching every row, `COUNT(*)` dropping the
> rest of the select list, a `.scdb` header write that read 80 bytes past its struct (a process crash), and a
> backup surface that answered `500`. The operational surface grew too: full/incremental/differential backups with
> scheduling and retention, live activity (`GetActivity`), `EXPLAIN` (`Explain`), the security-audit stream
> (`GetSecurityAudit`), queryable views, constraint/DDL metadata, and per-session transactions (#564). The public
> surface is **additive only** — new members and additive proto fields, nothing removed — and the version is a
> patch by the owner's decision. Notes: [`SCDMS.md`](SCDMS.md) records the studio contract check.

> **Issue #572 — the server can take a full backup.** There was no backup or restore management surface at all, so a
> studio could not offer Operate › Backup. Create + list + restore now ship over both REST and gRPC. Scheduling,
> retention and the incremental/differential kinds remain and are tracked in #612.

### Security
- **Log-injection hardening: one resolver, and the 90 `cs/log-forging` findings that were dismissed as false
  positives.** Code scanning reported 90 `This log entry depends on a user-provided value` instances (CWE-117) across
  13 server files — tenant keys, database names, principals (login names), grant ids, operation ids and paths were
  written into log lines verbatim, so a value carrying a line break forged a second, convincing entry
  (`admin\n[12:00:00 INF] Grant changed for tenant admin`). Only two were ever open; the rest had been dismissed, and
  CodeQL reuses a dismissal for the same location, so the "0 open" count hid them. Every such value now goes through
  the new `LogText.OneLine` (`Server.Core`), and the **six private copies** of that strip are gone (the
  `DatabaseInstance` field, `DatabaseRegistry.ForLog`, `TenantEncryptionKeyRotationService.SanitizeForLog`, the inline
  chains in `TenantSecurityAudit` and `TenantAuthorizationPolicyService`, plus the two in `DatabaseBackupService` and
  `DatabaseController`). The audit store and the tenant catalog keep the exact value; only the log line is flattened.
  Pinned by `LogForgingTests` (6 `OneLine` contract cases, the audit and registry lines, and a source guard that
  refuses a seventh copy of the strip) and
  `TenantCatalogRepositoryTests.CreateTenant_KeyWithLineBreak_LogsOneLine` — **7 of the 12 focused cases fail** with
  the resolver neutered, and the guard failed on the one copy the sweep had missed.
- **Server hardening: a configured tenant scope silently failed open (`AllowedDatabases` could not restrict anything).**
  The configuration binder *adds* JSON array items to the list a property is initialized with, so a user configured as
  `"AllowedDatabases": ["master"]` came out as `["*", "master"]` — the wildcard default survived and won. A reader
  who was meant to see one database could `GET /api/v1/databases` and enumerate every database, read any database's
  schema, and reach them over gRPC. The default is now empty (`[]`, resolved to `["*"]` only when nothing is
  configured, in `UserAuthenticationService.BuildTenantScope`), so a configured scope is authoritative. Pinned by
  `SecurityHardeningTests.ConfigurationBinding_ConfiguredAllowedDatabases_IsAuthoritative` (fails on the old
  default) and `Authenticate_UserScopedToOneDatabase_TokenDoesNotGrantAnother`. Verified live: `GET /api/v1/databases`
  for a reader scoped to `master` returned `other,master` before and `master` after.
- **`GET /api/v1/schema` and `GET /api/v1/databases` skipped authorization.** Schema resolution went straight to the
  registry, so any authenticated principal — any role, any tenant — could read another database's table names,
  columns, keys, constraints and generated DDL (`?database=other` answered 200). Both endpoints now run the same
  two-layer check as a read (tenant policy + per-database grants): the schema path through `ResolveSessionAsync`, the
  list through the new `TenantAuthorizationPolicyService.FilterAccessibleDatabases` (denials are audited like any
  other). Verified live: `?database=other` for a scoped reader answers 403.
- **Per-principal login lockout (`FailedLoginThrottle`).** The server rate-limited requests per client IP, which does
  not stop a slow or distributed password guess against one account: 5 failures inside 5 minutes now lock that
  principal for 60 seconds, `POST /api/v1/auth/login` answers `429` with `Retry-After` and code `LOGIN_THROTTLED`
  instead of another `401`, a correct password is refused while the lockout lasts, and a successful sign-in clears the
  history. The audit trail records `LOGIN_THROTTLED`; the tracked-principal dictionary is bounded (10 000) and never
  evicts an active lockout. Pinned by 5 `SecurityHardeningTests` cases.
- **Password hashes are compared in constant time** (`CryptographicOperations.FixedTimeEquals`) instead of a
  byte-at-a-time `string.Equals`, so a mismatching guess no longer returns earlier than a nearly-matching one. Hex case
  is folded first, so a configuration that stored an upper-case hash keeps authenticating (pinned).
- **Request-size limits are shared by every protocol (`RequestLimits`).** A statement over 1 MiB, a batch over 1 000
  statements or 4 MiB now answers `400 SQL_TOO_LONG` / `400 BATCH_TOO_LARGE` on REST and `InvalidArgument` on gRPC,
  before the parser and the planner see it. Kestrel's 30 MB body limit was the only guard, and it lets a 20 MB
  statement through to a full parse.
- **The anonymous diagnostics payload no longer carries exception text.** `/api/v1/health/detailed` and
  `/api/v1/health` reported the raw startup failure message (database name, path, key reference) and a per-database
  `ex.Message`; they now report `errorCode: STARTUP_FAILED` / `STARTUP_IN_PROGRESS` and
  `Database 'x' could not be opened`, with the exception logged server-side, and the per-database list is capped at
  32 entries (tenant databases are registered at runtime, so the list is not bounded by the config file).
- **Failed-statement log lines no longer copy the statement.** `REST query failed: {Sql}` wrote the whole statement —
  a failed `INSERT INTO users VALUES ('secret')` put the literal in the log and every aggregator behind it. The log now
  records a fixed class (`READ`/`WRITE`/`DDL`/`OTHER`) and the length as a number, so a statement can neither leak a
  literal nor forge a log entry (CodeQL flagged the previous shape as "Log entries created from user input"); the
  engine's own exception still carries the position. Startup also logs the real version
  (`ProductVersion.Current`) instead of the literal `v1.7.0`.
### Fixed
- **The 512-byte `.scdb` header block was written from an over-read of the 432-byte struct.** `ScdbFileHeader.WriteTo`
  copied `HEADER_SIZE` (512) bytes out of `&this`, so the block's final 80 bytes were whatever followed the struct on
  the stack — non-deterministic file bytes that could include adjacent stack memory — and on a thread-pool
  continuation that read could cross an unmapped page and abort the process with `AccessViolationException`. It was
  found in the coverage job of a documentation-only pull request (2026-12-09): `Fatal error …
  at System.Buffer.MemoryCopy … at SharpCoreDB.Storage.Scdb.ScdbFileHeader.WriteTo …
  SingleFileStorageProvider.WriteHeaderAsync`. The struct is now copied at its own size and the padding is zeroed, so
  the block is deterministic. Pinned by `ScdbFileHeaderTests` (4 cases; the padding case fails on the previous
  behaviour with 80 non-zero bytes).
- **An empty result set describes its columns (REST).** Both protocol surfaces derived the column list from row 0, so a
  filter that matched nothing answered with `columns: []` — a studio then rendered an empty grid with no headers and
  could not tell "no rows" from "the query failed". gRPC already resolved the projection from the statement
  (`SqlProjection`, issue #554); REST now uses the same resolver through the new `QueryResultColumns`, which reports the
  projected names and their real types (`SELECT id, title, price …` → `Int32`, `String`, `Double`; `SELECT *` expands
  the schema; `AS` aliases are honoured). Ordinals are now correct on the non-empty path too (every column used to
  report `ordinal: 0`). Pinned by `QueryResultColumnsTests` (3 of 4 cases fail on the previous behaviour) and verified
  live against a running server.
- **A `WHERE` predicate the engine cannot evaluate no longer matches the whole table (directory mode) or nothing
  (single file).** `SELECT … WHERE MATCH(title) AGAINST('engine')` is two top-level tokens: the directory evaluator
  fell through to `return true` and returned **every** row, so a keyword filter looked like it matched everything,
  while the single-file evaluator failed closed and returned **no** row. Both now try the predicate as a boolean
  expression and otherwise raise `WHERE predicate is not supported: …`, the way SQLite answers
  "no such function: MATCH" (an unimplemented clause is an error, not a wildcard). The single-column truth test
  (`WHERE is_active`, linq2db's shape) is unchanged. The SQL layer additionally validates the predicate **once** per
  statement against an all-NULL probe row (`SqlParser.EnsureWhereClauseIsEvaluable` via `ITable.MatchesPredicate`), so
  the refusal cannot depend on which of the table's scan implementations (encrypted, plaintext, fixed-width, struct,
  page-based) happens to run. Pinned by
  `WherePredicateDiscriminatingTests.WhereMatchAgainst_FailsLoudlyInsteadOfReturningEveryRow` (both modes fail without
  the fix), `WhereMatchAgainst_ThroughTheLegacyDatabaseEntryPoint_FailsLoudly` (both encryption modes, through the
  entry point the server uses) and `WhereMatchAgainst_OnAConstrainedFixedWidthTable_FailsLoudly`; verified live —
  `POST /api/v1/query` answers `500 QUERY_ERROR` with that message instead of `200` with an empty result set.
- **`COUNT(*)` keeps the rest of the select list and honours its alias.** The fast count path triggered on "the select
  clause contains `COUNT(*)`" and always answered a single column named `cnt`, so
  `SELECT grp, COUNT(*) AS n FROM t GROUP BY grp` came back as one row with one column — every other column and the
  grouping silently dropped — and `SELECT COUNT(*) AS c` answered `cnt`, a name a caller cannot look up. The shortcut
  now applies only when the select list *is* `COUNT(*)`, the column is named by its alias (`c`), and the aggregate path
  recognises `COUNT(*)` per group (aliased the same way). An unaliased `COUNT(*)` still answers `cnt`, which the EF Core
  provider and the information_schema views read. **Behaviour change:** a `COUNT(*)` that names an alias now reports that
  alias instead of `cnt` (SQLite's rule); `SingleFileEncryptionTests` pinned the old name and was corrected. Pinned by
  `SqlAggregateProjectionTests` (4 cases; 3 fail without the fix).
- **`VACUUM` is valid SQLite and used to throw.** `VACUUM;` answered "VACUUM requires a table name" (a 500 through
  `POST /api/v1/execute`, because a single-word statement keeps its terminating `;` through the whitespace split), and
  `VACUUM <table>` announced the result on `Console.WriteLine` — a server-side library must not write to stdout.
  Directory storage has no page-level fragmentation to compact, so the statement now accepts the optional table name,
  validates it when present, and succeeds; the keyword is trimmed before dispatch so `VACUUM;` reaches the handler.
  Pinned by `SqlVacuumTests` (3 of 4 cases fail without the fix).
- **`POST /api/v1/execute` and the gRPC `ExecuteNonQuery` rejected an empty statement as an internal error.** An empty
  or whitespace-only `sql` reached the engine and came back as `500 EXECUTE_ERROR` / `Internal` with an engine message;
  `POST /api/v1/query` already answered `400 INVALID_SQL`. Both now validate before touching the database. Pinned by
  `SecurityHardeningTests.ExecuteNonQuery_EmptyStatement_IsInvalidArgumentNotInternal` plus the oversized-statement
  pair (3 of 12 new cases fail without the fix: `Internal` instead of `InvalidArgument`).

- **A table name can no longer reach outside the database directory (`S2083`, BLOCKER — real, not a false positive).**
  A directory-mode table is one file, `<database directory>/<name>.dat` (or `.pages`), and both the `CREATE TABLE` name
  and the `ALTER TABLE … RENAME TO` target came straight from the statement: `CREATE TABLE "../x" (…)` wrote `x.dat`
  **beside** the database directory, and `ALTER TABLE t RENAME TO "..\x"` moved the table's file out of it. The new
  `TableNameRules` (engine root) rejects a name that is not exactly one path segment — separators, `.`/`..`, rooted
  paths, a trailing dot or space, and the characters no portable file name accepts — and it runs where the name enters
  the engine: both `CREATE TABLE` branches (through `ReadCreateTableName`) and the rename target, which is now also
  quote-stripped like every other identifier (`ALTER TABLE notes RENAME TO [renamed]` used to be catalogued as
  `[renamed]`). Quoted names that stay one segment (`[my.table]`, names with spaces) keep working. This is the one
  deliberate deviation from SQLite's identifier freedom: a file-backed table cannot honour a name SQLite would accept
  but no filesystem can (`../x`, `a/b`), so it is refused instead of escaping the directory. Pinned by
  `TableNamePathSafetyTests` (19 cases; 7 fail without the fix, and the CREATE cases assert that nothing was written
  outside the database directory).

### Added (per-session transactions, #564 slice 1)
- **`BeginTransaction` is logical.** It no longer opens the engine's single storage transaction, so two sessions can
  begin at the same time (the #564 headline). The first write in a transaction takes a per-database
  `DatabaseTransactionGate` and begins the storage transaction; the owner reads its own uncommitted writes, and
  commit, rollback and session removal release the gate.
- **Everything else serializes behind the owner.** Any other statement — transaction or not — waits (bounded, 10s) for
  the owner to commit or roll back instead of executing inside another session's transaction or reading its uncommitted
  rows. This also closes the old window where a non-transactional write could join an open transaction.
- The buffered read-through overlay (the fuller B1-b) is deferred: it needs an in-memory shadow engine or a reusable
  predicate evaluator, which the engine does not expose yet. See `docs/server/PER_SESSION_TRANSACTION_ISOLATION.md`.
- Pinned by `PerSessionTransactionIsolationTests` (4 cases: concurrent begin, read-your-writes + rollback, commit
  visibility, serialized sequential transactions). Server suite 324/0.
- Quality: a `server-transactions` Stryker slice now targets `DatabaseTransactionGate` with fast unit tests
  (`DatabaseTransactionGateTests`); measured 88.89 % (8/9, the one survivor an equivalent `ConfigureAwait(false)`
  mutant). Codecov/coverage already cover the integration path through `PerSessionTransactionIsolationTests`.
- Groundwork for slice 2 (#613): a public, mode-agnostic `MatchesPredicate` on `Table` and `SingleFileTable` exposes the
  engine's WHERE evaluator for the server-side read-through overlay (no `ITable` change). Design in
  `docs/server/SLICE2_OVERLAY_DESIGN.md`.
- **Slice 2 implemented (#613): buffered read-through overlay.** In a transaction a single-row `INSERT` is now buffered
  and applied at commit (or when a read cannot be overlaid), so two transactions can hold writes without serializing at
  `Begin`. Reads inside the transaction see committed state plus the buffer (read-your-writes) via the engine's
  `MatchesPredicate`; UPDATE/DELETE (and any non-overlayable read) materialise the buffer under the gate and continue as
  before. `TransactionCoordinator` (`Server.Core/Transactions/`) owns the buffer; `SessionManager` discards it on
  removal. Tests: `PerSessionTransactionIsolationTests` (7, incl. explicit projection + UPDATE-in-transaction
  materialise).

### Quality (SonarCloud security)
- Triaged the **10 open `VULNERABILITY` findings on `master`** — all false positives (sanitized/engine-internal paths
  and a diagnostic probe) — transitioning each to *false positive* with its justification, so `security_rating`
  returns to **A(0)**; reliability and maintainability were already A. Recorded in `docs/quality/SONAR_AND_COVERAGE.md`.
- Added a **weekly `schedule`** (`0 3 * * 1`) to `ci.yml` so the SonarCloud analysis re-runs on a fixed cadence even
  without a push (`coverage` skips on the scheduled run to bound cost). The PR gate still enforces
  `new_security_rating = A`, so a real regression cannot merge.
- **Correction (2026-12-09, measured via `api/measures/component`):** the project's overall `security_rating` is
  **5.0 (E)**, not A — three `VULNERABILITY` findings are open on the engine, all created before that triage
  (2025-12-13 and 2026-01-04). The quality *gate* is `OK` because it judges new code only. Two of the three
  (`S2083` in the ALTER TABLE parser) were **real** and are fixed under *Security* above; the third (`S6549` in
  `SingleFileStorageProvider.Open`) is the documented host-configured-path trust boundary. Recorded in
  `docs/quality/SONAR_AND_COVERAGE.md`.

### Quality (SonarCloud maintainability, #612)
- **One source of truth for the storage-mode strings.** `StorageModeNames` (`SharpCoreDB.Server.Core`) declares
  `Directory` and `SingleFile` with `nameof` against the engine's `SharpCoreDB.StorageMode` enum, and every one of the
  **eleven** server copies of the literal — the hosted-instance configuration default, the runtime and tenant
  registration defaults, the tenant mapping record, the catalog fallback and the system-database configurations — now
  uses it. This closes the last new-code finding of the single-file hosting work (Sonar `S1192`: `'Directory'` repeated
  four times in `DatabaseRegistry.cs`) and removes the drift that once labelled directory databases `SingleFile`.
  Pinned by `StorageModeNamesTests` (3 cases; setting the default back to `SingleFile` fails 2 of them).

### Fixed
- **`PageSerializer.CreatePage` wrote pages that failed `ValidatePage`.** The checksum covered only the payload, while
  the validator recomputes it over the whole data area, so a page created this way was rejected by the engine's own
  integrity check. Both sides now checksum the same bytes (issue #630, found by the new `engine-core` module tests).
- **`BinaryRowSerializer` mis-read any row with a `DateTime`, `string` or `byte[]` column.** Those three readers did not
  count their type marker in the returned size, so the offset drifted one byte per such value and a multi-column row
  threw `ArgumentOutOfRangeException` on deserialize (issue #630).
- **MVCC deletes did not delete, and a committed transaction pinned the vacuum.** A tombstone was skipped by the
  visibility scan, so the pre-delete version stayed visible forever, and only `Dispose` retired a transaction from the
  active map, so `Vacuum` could never advance its horizon. `GetVisibleVersion` now returns the version that *applies* to
  the snapshot, `Get`/`Scan`/`Update`/`Delete` treat a tombstone as absent, a delete stamps the version its commit will
  assign, and `CommitTransaction` retires the transaction (issue #630).
- **The REST backup endpoints answered `500` on every call.** `POST /api/v1/backup/start` and `…/backup/restore`
  carried `[ValidateAntiForgeryToken]`, which asks MVC for `ValidateAntiforgeryTokenAuthorizationFilter` — a type this
  API-only pipeline never registers — so the filter itself threw
  `InvalidOperationException: No service for type …ValidateAntiforgeryTokenAuthorizationFilter has been registered`
  before the action ran. Nothing in the unit suites could see it: they call the service, not the HTTP surface. The
  attribute is removed (this API authenticates with the **JWT bearer** scheme only, so there is no ambient cookie to
  forge; the WebAdmin Razor pages keep their own `@Html.AntiForgeryToken()`), and
  `tests/CompatibilitySmoke/smoke_tests.py` now runs a **full → incremental → list → restore** round-trip over HTTPS on
  every smoke run so the endpoint cannot silently regress again.
- **A directory database named `*.scdb` could not be backed up.** The full-backup copy derived the shape from the path
  extension (`TenantBackupRestoreService.IsSingleFile`), so the shipped smoke configuration — `StorageMode: Directory`
  with a `smokedb.scdb` path — was copied as a file and failed with `UnauthorizedAccessException: Access to the path
  … is denied`. The copy now uses the live engine's `Layout`, exactly as `RestoreAsync` already did after #612. Pinned by
  `DatabaseBackupServiceTests.CreateAsync_DirectoryDatabaseNamedScdb_CopiesItAsADirectory` (red before: the same
  `UnauthorizedAccessException`), and the smoke round-trip above covers it end-to-end.
  *Known follow-up:* the tenant-scoped backup/restore service still derives the shape from the extension. Fixing it must
  read the hosted instance's layout (not the tenant's stored `StorageMode`, which historical catalog rows may hold
  wrongly), so it needs the registry inside that service — an owner decision, tracked in the #612 comment.

### Added (backup scheduling + retention, #612)
- **Scheduled full backups + retention.** `Server:Backups` (`Enabled`, `IntervalMinutes`, `RetentionCount`,
  `Databases`) drives `DatabaseBackupSchedulerService` (a `BackgroundService`): every interval it takes a full backup of
  each selected database (all hosted databases when none are named) and then calls `DatabaseBackupService.Prune` to keep
  only the newest `RetentionCount` per database (`0` = keep all). Disabled by default, so a server that has not opted in
  never writes a backup.
- `DatabaseBackupService.Prune` deletes stale backup directories only after proving each resolved path stays inside the
  database's own backup root (`EnsureWithinRoot`), and it keeps **every backup a retained backup depends on** (issue
  #612). Two defects surfaced while wiring that rule: `Prune` computed a delta's directory with
  `GetDirectoryName(Path)`, which returns the backup *root* for a delta (a delta's `Path` **is** its directory), so the
  containment guard rejected it and retention could never delete a delta; and retention ignored `BaseId`, so it could
  delete the full that a kept differential/incremental descends from. Both are fixed — pinned by
  `DatabaseBackupIncrementalTests.Prune_KeepsTheBaseOfARetainedIncremental` (red before: the base was deleted and the
  kept delta could no longer be reconstructed) and
  `…Prune_StillDeletesOlderBackups_AndEveryRemainingDeltaStaysRestorable` (red before: the containment exception).
  `Prune_RetainsOnlyTheNewestBackups` / `Prune_WithKeepZero_DeletesNothing` still cover the full-only policy.
- **Differential groundwork (#612): `BinaryDelta`.** A fixed-block (64 KiB) binary diff computes the changed blocks
  between a base full backup and the current database file and reconstructs the exact file (`Compute`/`Apply`), so a
  differential/incremental can store only the delta with **no engine change**. Pinned by `BinaryDeltaTests` (3).
  Backup-service wiring lands in the next two bullets.
- **Mode-aware differential (#612).** `DatabaseBackupService.CreateDifferentialAsync` / `ReconstructAsync` now handle
  **both** storage layouts by inspecting the real path: a **directory** database is diffed per file
  (`DirectoryBackupDelta`), a **single-file** database as one file (`BinaryDelta`). No engine change and no forced
  mode. Pinned by `DatabaseBackupDifferentialTests` (directory end-to-end) and `DirectoryBackupDeltaTests`.
- **Incremental backups and their chain (#612 — the kinds are complete).** `CreateIncrementalAsync` measures the
  changed blocks against the **previous backup of any kind** (default: the newest), so a schedule can take one full and
  then deltas. `ReconstructAsync` walks `BaseId` up to the full and applies every delta in order — one implementation
  for both kinds, with a missing link or a loop reported instead of a silently wrong rebuild — and `RestoreAsync`
  reconstructs any delta, not only a differential, before replacing the live database. The kind is on the server
  surface: `POST /api/v1/backup/start?kind=&baseId=` and gRPC `StartBackup{kind, base_id}` with `BackupInfo.base_id`
  (an empty kind is `full`, so existing callers are unchanged). Pinned by `DatabaseBackupIncrementalTests` (7: the
  directory chain, the single-file chain, the two retention invariants, restore-from-incremental and the two rejected
  shapes) and `GrpcCapabilityContractTests` (3: kind over the contract, a differential without a base, an unknown kind).
- **Single-file visibility warning (#612 slice 2).** `DatabaseInstance` now logs a warning when a `.scdb` path is
  hosted as a directory (the server engine is directory-only), so an operator who set `StorageMode: SingleFile` is
  not silently surprised. **Full single-file support stays deferred**: refining `IsSingleFile` to the *on-disk shape*
  and hosting a true single file both need work beyond a slice — probing a config-derived path trips the Sonar S6549
  / CodeQL path rules (so the detection must move behind a validated, rooted path at startup), and the server still
  holds the concrete `Database` rather than the interface, whereas single file is a separate `SingleFileDatabase`
  with its own SQL path and limitations. Both are tracked on #612. Pinned by `StorageModeDetectionTests`.
- **Mutation roadmap: more engine slices enabled (#614).** Validated the `test-case-filter` for the remaining engine
  slices by counting the tests each one selects (`-list tests` on the NUnitLite host, 2 212 tests) and enabled them in
  the nightly tier: `engine-database` (`~Database|~Execution|~Executor`, 123/17/58 tests), `engine-optimizations`
  (`~Pooling|~Indexing|~Optimiz`, 5/30/100) and `engine-misc` (`~Compress|~Net11|~Migrat|~Compilation`, 74/9/85/14),
  each at a 120-minute budget. `engine-core` stays disabled with evidence — **0 of 269** test classes match
  `Core/Interfaces/Memory/MVCC/Platform`, so it needs dedicated module tests first. The vectorsearch slices moved to
  `nightly` with a 2-3 h budget (`timeout-minutes: 180`) instead of a sub-60-minute split. A first nightly run
  confirms timing; an overrun reports `timeout` (score unknown), never a false pass.
- **Restore routing by authoritative layout (#612, first refactor step).** `DatabaseInstance` now exposes `Layout` —
  the engine-derived on-disk fact (`Directory` today, whatever the configured `StorageMode` or a `.scdb` path). The
  differential and restore paths route by it (`CreateDifferentialAsync`, `RestoreAsync`) instead of probing the path or
  the `.scdb` extension, which fixes a latent bug: a **directory** database named `*.scdb` was copied/replaced as a
  single file during restore. Pinned by `StorageLayoutTests`. This is the foundation for true single-file hosting
  (config-driven `Layout` + `SingleFileDatabase`) on #612.
- **`IDatabase` seam for single-file hosting (#612, step 2).** `DatabaseInstance`, `ConnectionPool` and
  `PooledConnection` now hold the `IDatabase` interface rather than the concrete directory `Database`, and
  `DatabaseInstance.Layout` is derived from the live engine's `IDatabase.StorageMode`. `BeginStorageTransactionOnly` /
  `CommitStorageTransaction` / `RollbackStorageTransaction` gained no-op defaults on `IDatabase` (the directory engine
  overrides them), so the directory engine and a future `SingleFileDatabase` host share one seam. No behaviour change:
  the server still builds the directory engine (the single flip point is `BuildDatabase`). `StorageLayoutTests` also
  proves the engine materialises a real `.scdb` (factory → `StorageMode.SingleFile`). Full server suite green (362).
  Flipping `BuildDatabase` to honour `StorageMode` is the remaining step, gated on correcting the configs/tenant
  defaults that currently label directory databases `"SingleFile"`.
- **Honour `StorageMode`: real single-file hosting (#612, step 3).** `DatabaseInstance.BuildDatabase` now creates a
  true single `.scdb` via the public `DatabaseFactory` when `StorageMode = "SingleFile"` (the directory engine
  otherwise), and `Layout` reflects what was built. Storage defaults were made truthful — the
  `DatabaseInstanceConfiguration.StorageMode` default, the runtime/registration `storageMode` defaults, the
  tenant/provisioning defaults and the catalog fallback all default to `"Directory"` (the engine reality), so existing
  databases keep their on-disk layout; only an explicit `"SingleFile"` produces a single file. `StorageLayoutTests`
  proves a `SingleFile` instance hosts a real `.scdb`. Full server suite 363/0.

### Changed (dependencies)
- **Every external NuGet pin is on its latest stable version (2026-12-09).** The 11.0.0 → 11.0.1 servicing train for
  `Microsoft.Extensions.*`, `Microsoft.EntityFrameworkCore.*` and `Microsoft.AspNetCore.*` (`Http.Resilience` goes
  11.0.1 → 11.1.0); `Microsoft.Data.Sqlite(.Core)` 11.0.1 **in both** the central file and the `Directory.Build.props`
  override, which had been left on the 10.x line while the central pin already said 11.0.0; `Microsoft.NET.Test.Sdk`
  18.12 → 18.13; `Microsoft.SourceLink.GitHub` 11.0.100 → 11.0.101 in the central file **and** in the two Aspire
  projects that build with `ManagePackageVersionsCentrally=false`; `System.Diagnostics.PerformanceCounter` 11.0.1;
  `System.Security.Cryptography.Pkcs` 10.0.15 → 11.0.1 (a .NET 11 repository pinning the 10.x line);
  `Aspire.Hosting` / `Aspire.Hosting.AppHost` 13.6.5 → **17.0.1** (already the version `SharpCoreDB.Aspire.Hosting`
  requires); `KubernetesClient` 21.0.41, `Elastic.Clients.Elasticsearch` 9.6.0, `AWSSDK.Core` 4.1.2, `MimeKit` 5.1.0;
  and the two OrchardCore transitive security pins move to their fixed **majors** — `SixLabors.ImageSharp` 3.2.0 →
  **4.1.4**, `MySqlConnector` 2.6.2 → **3.0.0** (OrchardCore 3.0.1 still compiles against both, with no NU1608/NU1605
  conflict and no NU1902/NU1903 left).
  Verified after the bump: CI solution (`SharpCoreDB.CI.slnf`, local project references) **0 errors / 317 warnings** —
  the same warning count as before, so the update introduces no new warning class; `SharpCoreDB.AppHost` and the
  OrchardCore example build on the new majors; core **3 266 / 0** (1 skipped), server **378 / 0**, VectorSearch
  **372 / 0**, EF Core **116 / 0** (on EF Core + Sqlite 11.0.1), linq2DB **96 / 0**, and the live compatibility smoke
  **8 / 8**.
- **MessagePack 3.1.12 → 4.0.0** in every pin (central `Directory.Packages.props`, `SharpCoreDB.AppHost`,
  `SharpCoreDB.Aspire.Hosting`; #611). The Aspire/StreamJsonRpc stack is not run by the unit suites, so
  `MessagePackRuntimeSmokeTests` now pins that the resolved assembly is really 4.x and that it loads and round-trips
  at runtime (#615) — a future bump can no longer break it silently.

### Added (backups, #572)
- **`DatabaseBackupService`** (`SharpCoreDB.Server.Core.Tenancy`) — a full backup is: `IDatabase.Flush()` (WAL and table
  metadata checkpoint), copy the database path to `<database root>/backups/<utc>-full-<random>/`, write a
  `manifest.json` (`id`, `database`, `kind`, `createdUtc`, `sizeBytes`, `path`). Nothing writes into the storage
  format, so a directory database copies as a directory and a `.scdb` as one file.
- **`POST /api/v1/backup/start?database=`** and **`GET /api/v1/backup/list`** — `admin` only (a backup copies the whole
  database to disk). Documented in `docs/server/REST_API.md`; recorded in `docs/FEATURE_MATRIX.md`.
- `DatabaseBackupServiceTests` — 4 cases (the copy + manifest exist and are non-empty, `List` is newest-first, a hosted
  database without backups lists nothing, an unknown database throws), against the fixture's hosted database. Server
  suite 311/0.

### Changed (backups, #572) — one oracle-free copy
- **The database copy no longer probes the filesystem.** `TenantBackupRestoreService.CopyDatabaseAsync` now takes the
  layout as a parameter (`IsSingleFile`: a path ending in `.scdb` is one file, anything else a directory — the rule the
  engine itself applies in `DatabaseExtensions`) and returns the number of bytes it copied. The old `CopyPathAsync`
  (which chose file-vs-directory with `File.Exists`/`Directory.Exists`) and `GetPathSizeBytes`/`SizeOfPath` are removed.
- **One copy implementation.** The tenant backup, the tenant restore/rollback and `DatabaseBackupService` all funnel
  through that helper, and the backup manifest's `sizeBytes` is now that helper's return value rather than a second
  filesystem sweep. That removes the "filesystem oracle" the analyser reported (Sonar `S6549`) instead of suppressing
  it — no `NOSONAR`, no exclusion, no false-positive transition.
- Server suite 311/0; the backup/tenant cases (6) pass unchanged.

### Added (backup restore, #572, second slice)
- **`DatabaseBackupService.RestoreAsync(database, backupId)`** — flush, copy the current database aside as a rollback,
  unregister it, replace it with the backup and reopen it with the original settings to validate; the pre-restore copy is
  put back if any step fails. Uses the oracle-free `CopyDatabaseAsync`, so a directory database and a `.scdb` each
  round-trip in their own layout.
- **`POST /api/v1/backup/restore?database=&backupId=`** — administrator only; returns `DatabaseRestoreInfo`
  (`database`, `backupId`, `restoredPath`, `bytesRestored`, `validated`, `rolledBack`). Documented in
  `docs/server/REST_API.md`; recorded in `docs/FEATURE_MATRIX.md`.
- `DatabaseBackupServiceTests` — 2 new cases (a restore puts the backed-up rows back and drops a post-backup change; an
  unknown backup id throws). Server suite 318/0.

### Added (backups over gRPC, #572)
- **`rpc StartBackup` / `ListBackups` / `RestoreBackup`** — the gRPC surface for the REST backup endpoints (issue #572's
  title is "gRPC + REST"). `StartBackup` takes a full backup and returns `BackupInfo`; `ListBackups` returns the manifests
  newest first; `RestoreBackup` restores over the live database and returns `RestoreInfo`. Administrator only —
  `StartBackup`/`RestoreBackup` map to `Permission.CreateDatabase`, `ListBackups` to `Permission.ViewDiagnostics`; listed
  in `GrpcCapabilityContract` / `GRPC_CAPABILITY_MATRIX`.
- Pinned by `GrpcCapabilityContractTests.StartBackup_ThenListBackups_ContainsIt` and
  `RbacServiceTests.BackupRpcs_AreAdministratorOnly`. Server suite 320/0.

### Not in this slice (scheduling/retention/incremental tracked in #612)
- **No incremental/differential backups** — tracked in #612. Scheduling, retention, gRPC parity
  (`StartBackup`/`ListBackups`/`RestoreBackup`, #605) and REST are all shipped.
- The copy is a live-path copy after a flush, not a snapshot: taking a backup while another session writes is not
  coordinated with that write.
### Fixed (SQL aggregates, #580 gap 3)
- **`SUM` / `AVG` / `MIN` / `MAX` no longer throw on a column that contains a `NULL`.** Both storage modes answered
  `InvalidCastException: Object cannot be cast from DBNull to other types`: the engine projects a stored `NULL` as
  `DBNull.Value`, and the aggregate filter used `v is not null`, so the sentinel reached `Convert.ToDecimal`. The eight
  call sites in `SqlParser.ExecuteAggregateQuery` (grouped and ungrouped) now skip both `null` and `DBNull`, which is
  what SQL and SQLite do.
- **`COUNT(column)` no longer counts a `NULL` row.** The same block set `count` to the row count without looking at the
  column at all, so `COUNT(amount)` over `(100, NULL)` answered 2 instead of 1. It now counts the non-NULL values, while
  `COUNT(*)` still counts every row — the distinction SQL defines.
- Pinned by `NullAggregateTests` (4 cases, directory **and** single-file, red on the previous code: the aggregate case
  failed with the `InvalidCastException`, the count case with `Expected: 1, Actual: 2`). Core suite 3234/0.

### Fixed (SQL NULL predicates, #580 gap 2)
- **A `WHERE` predicate that meets a `NULL` now agrees between both storage modes and with SQL's three-valued logic.**
  With rows `(1,'Ann',30)`, `(2,'Bob',40)`, `(3,'Cid',NULL)`: directory mode let the `NULL` satisfy `<>`, `!=`, `<` and
  `NOT (=)` (its scan guarded `rowValue == null`, but a stored `NULL` is `DBNull.Value`); single-file mode answered
  **zero rows** for `NOT (…)`; and `NOT IN` kept the `NULL` in both. All of those now return the one SQL-correct row.
  `Table.EvaluateWhere` and `SingleFileTable.EvaluateCondition` treat a comparison with `NULL` as UNKNOWN (the row is
  dropped), `NOT (col op literal)` is evaluated UNKNOWN-preservingly, and `IN`/`NOT IN` go through
  `SqlInPredicate.MatchesWhere`, which drops a `NULL` subject for both. `IS NULL` / `IS NOT NULL` and the
  `AND col IS NOT NULL` form are unchanged.
- Pinned by `NullPredicateTests` (3 cases × directory + single-file; the harness was `Skip`ped and is now green on the
  fixed code). Core suite 3345/0.

### Fixed (sqlite_master / sqlite_schema parity, #580 gap 4)
- **`sqlite_master` and its `sqlite_schema` alias answer the same rows on both storage layouts.** Before: single-file
  returned 0 rows for `sqlite_master` (its handler understood only `type = 'index'`), and the `sqlite_schema` alias threw
  on directory mode. Both handlers now list tables and views (`type`, `name`, `tbl_name`, `rootpage`, `sql`) and honour
  `type = '…'`, `name = '…'` and `name LIKE '…'`. Pinned by `SingleFileDirectoryParityTests` (3 parity cases
  directory + single-file; red on the previous code). Core suite 3348/0.

### Fixed (queryable views, #580 gap 1)
- **`SELECT … FROM <view>` now returns the view's rows in both storage modes.** A view was created and described (since
  #570) but never expanded in a `FROM`: the query answered `Table <view> does not exist`. A view now expands as a derived
  table — `FROM (<view select>) AS <view>` — through the derived-table path the parser already had, so the outer
  projection / `WHERE` / `ORDER BY` apply on top. Pinned by `ViewQueryTests` (directory + single-file, same session —
  the in-memory view registry does not survive a reopen yet). Core suite 3350/0.


> **Issue #573 — Operate can see what the server is doing.** The server exposed health and Prometheus counters, not the
> queries in flight or which session is blocked on a transaction. Slice 1 added a bounded in-memory activity registry,
> the gRPC query path feeding it, the transaction-conflict path recording it, and the admin REST endpoint; slice 2 adds
> the **gRPC RPC** for the same data.

### Added (Operate, #573)
- **`ManagementActivityRegistry`** (`SharpCoreDB.Server.Core.Observability`) — a bounded, lossy, in-memory record of
  active queries (session, database, user, 160-character single-line SQL preview, start + elapsed) and of transaction
  conflicts (a session refused `BeginTransaction` because another holds the database's storage transaction, with the
  holder named when it can be identified). An entry exists only while the call is genuinely executing; the conflict
  queue keeps the last 50.
- **`GET /api/v1/management/activity`** — administrator only (the payload names sessions, users and SQL text).
  Documented in `docs/server/REST_API.md` › *Management: live activity*.
- **Recorded on the real paths** — `DatabaseService.ExecuteQuery` and `ExecuteNonQuery` mark a statement while the
  engine executes it (the scope is disposed with the call, so an idle server reports nothing), the REST `/query` and
  `/execute` endpoints do the same, and the `BeginTransaction` `FailedPrecondition` branch records the conflict.
- `ManagementActivityTests` — 6 cases (live entry for the whole scope, truncation, single-line flattening, conflict with
  holder, bounded queue, empty-but-well-formed snapshot). Server suite 307/0.

### Added (Operate gRPC RPC, #573, second slice)
- **`GetActivity(GetActivityRequest) returns (GetActivityResponse)`** — the gRPC surface for the live activity snapshot
  (active queries and recent transaction conflicts), mirroring `GET /api/v1/management/activity`. **Administrator only**:
  it maps to the new admin-only `Permission.ViewDiagnostics` (a payload that names sessions, users and a SQL preview must
  not be reader-level), and `GrpcCapabilityContract` lists it — the contract test reflects over the proto, so the RPC
  cannot ship unlisted. The proto gains `GetActivityRequest`, `GetActivityResponse`, `ActivityQuery` and
  `ActivityConflict`.
- Pinned by `GrpcCapabilityContractTests.GetActivity_ReturnsTheLiveSnapshot` (a live registry entry appears in the
  response) and `RbacServiceTests.GetActivity_IsAdministratorOnly` (reader/writer denied, admin allowed). Server suite
  313/0.

### Not in this slice
- No durable history and no per-query plan/lock introspection — the engine has exactly one storage transaction per
  database, so a "lock wait" *is* a transaction conflict; nothing here invents queue positions. A durable record is the
  audit stream's job (#576), not this live view.

> **Issue #569 — a versioned, serializable query plan (EXPLAIN) contract.** SCDMS wanted a plan explorer, but `EXPLAIN`
> printed a free-text line to stdout and returned no rows, and there was no serializable model shared by the engine and
> gRPC. This adds one versioned JSON plan model used by both.

### Added (query plan, #569)
- **`QueryPlanExplainer`** (`SharpCoreDB.Services`) — a versioned (`v1`), JSON-serializable logical plan for a SELECT:
  an operator tree (`Project` → `Limit` → `Sort` → `Aggregate` → `Filter` → `Join`/`Scan`) derived from the statement
  text alone, so the embedded engine and gRPC produce byte-identical JSON. `estimatedRows`/`actualRows`/`estimatedCost`
  are `null` in v1 (no statistics yet); the shape is additive.
- **`EXPLAIN SELECT …`** now returns one row — `version`, `format` (`"json"`), `plan` (the JSON) — in **both** storage
  modes, instead of printing to stdout and returning nothing. The old string plan (`GenerateQueryPlan`) is retired.
- **`rpc Explain(ExplainRequest) returns (ExplainResponse)`** (`version`, `format`, `plan_json`) returns the same JSON
  over gRPC; listed in `GrpcCapabilityContract` / `GRPC_CAPABILITY_MATRIX`, mapped to `Permission.SchemaRead`.
- Pinned by `QueryPlanExplainTests` (directory + single-file: version/format, the operator tree, deterministic) and
  `GrpcCapabilityContractTests.Explain_ReturnsTheVersionedPlanModel` (gRPC JSON equals the engine's). Core suite 3352/0,
  server suite 314/0.

> **Issue #576 — a security audit event stream.** A Security view needs RLS policy hits and failed auth as events, not
> only a REST snapshot. This adds the gRPC read surface and records row-level policy evaluations.

### Added (security audit stream, #576)
- **`rpc GetSecurityAudit(GetSecurityAuditRequest) returns (GetSecurityAuditResponse)`** — recent security events
  (`SecurityAuditEvent`: timestamp, event_type, tenant, database, principal, protocol, is_allowed, decision_code,
  reason) plus `total_retained`. Administrator only (`Permission.ViewDiagnostics`); mirrors the REST
  `tenant-security/audit` endpoint. Backed by the existing bounded `TenantSecurityAuditStore` (retention = last N,
  default 10 000; backpressure = drop-oldest), now readable via `TenantSecurityAuditService.GetRecent` / `RetainedCount`.
- **Row-level policy evaluations are recorded.** `DatabaseService` emits a `RowLevelPolicy` event when a policy hides
  rows on a read (`ROW_POLICY_FILTERED`) or denies a write (`ROW_POLICY_WRITE_DENIED`). Failed connections were already
  recorded (`ConnectDenied`), so the stream covers RLS hits, failed auth and grant/provisioning changes.
- Pinned by `GrpcCapabilityContractTests.GetSecurityAudit_ReturnsRecentEvents` (an event in the store is returned) and
  `RbacServiceTests.GetSecurityAudit_IsAdministratorOnly`. Server suite 316/0.


> **Issue #574 — foreign keys and CHECK constraints reach every metadata route, and a table can be scripted
> again.** SCDMS could not offer a table designer, an ER diagram or a schema compare: the client metadata route
> exposed a constraint's *kind* but not what a foreign key referenced, the ADO.NET provider exposed no constraint
> collection at all, and no round-trip existed — a generated `CREATE TABLE` was "approximate" and could silently
> drop a constraint.

> **Issue #570 — views became catalog objects, and one database's views stopped leaking into another's.** The
> object explorer could only list tables: the metadata contract had no record for anything else, `GetColumns` knew
> nothing about a view, and the view registry was a process-wide `static` dictionary — so as soon as the schema route
> started reporting views, every database (and every tenant behind the server) would have listed every other one's.

### Added (views, #570)
- **`IMetadataProvider.GetViews()`** — name, defining `SELECT`, the `MATERIALIZED` flag and the view's columns.
  A view is also reported by `GetTables()` with `Type = VIEW`, and `GetColumns()` answers its columns, so the gRPC
  `GetSchema` RPC, REST `/api/v1/schema`, the ADO.NET `Tables`/`Columns` collections and
  `information_schema.columns` all describe it without any protocol-specific code.
- **`DataStructures/ViewInfo`** and the static projection reader `Services/SqlViewColumns`: `*` and `alias.*`
  expand to the base table's columns, a plain (possibly qualified) column keeps its base type, an aliased expression
  keeps its alias (and `String` when its type cannot be derived), and an unaliased expression keeps its own text —
  SQLite's naming. The query is never executed to describe a view.
- **`information_schema.columns` lists a view's columns** (it already listed the view in `information_schema.tables`),
  so the SQL route and the metadata contract agree.

### Fixed (views, #570)
- **The view registry was `static`, i.e. process-wide.** A view created in database A was listed by database B —
  including another tenant's database in server mode. It now lives on the database's own parser, which is exactly
  one instance per database.

### Added (capabilities, #575)
- **`SharpCoreDB.Server.Core.GrpcCapabilityContract`** — one source of truth for what `DatabaseService` answers:
  every proto RPC with its state (`implemented` / `UNIMPLEMENTED` plus how to reach the capability instead), the
  optional packages with `overGrpc`/`overSql`, and the advertised feature list. `supported_features` on `Connect` and
  `GetServerInfo` now come from it, so the server no longer claims `Analytics` and `Graph` while `ExecuteAnalytics`,
  `GraphTraverse` and `GraphShortestPath` answer `UNIMPLEMENTED`.
- **`docs/server/GRPC_CAPABILITY_MATRIX.md`** — the matrix SCDMS needs to label a studio "remote" or "local only"
  honestly (its ADR-0004 capability contract), including the three unimplemented-but-reachable-otherwise families
  (batch/prepared/direct DDL), and the other protocols' status.
- `GrpcCapabilityContractTests` (3 cases) reflects over `DatabaseServiceBase` so a proto RPC that is not in the
  contract fails the build, and invokes all 26 RPCs to assert each one behaves as documented.

### Known limitations (recorded, not hidden)
- **A view is not persisted.** `CREATE VIEW` registers it in the database's parser and it is gone after a reopen —
  it is not part of the directory or `.scdb` format yet, so a catalog shows it for the lifetime of the process
  only. Persisting it is a storage-format change, not a metadata one.
- **A table or column name that contains a space** cannot be created by either `CREATE TABLE` reader (the
  single-file reader matches the table name with `\w+`, the directory reader splits the statement on whitespace).
  The generator quotes such a name correctly for when that changes.

### Added
- **`IMetadataProvider.GetConstraints(table)`** — one reader (`DataStructures/TableConstraints`, already behind
  `information_schema` and the gRPC RPC) now answers per table through the client contract: primary key, unique,
  NOT NULL, CHECK (with its column when it belongs to one) and FOREIGN KEY, each with its referenced
  table/column, the referenced key's constraint name and `ON UPDATE`/`ON DELETE` in SQL spelling.
- **`IMetadataProvider.GetCreateTableScript(table)`** — a new `DataStructures/TableDdlGenerator` emits a
  `CREATE TABLE` that recreates the table from metadata: single-column key inline (`AUTOINCREMENT` included),
  composite key as a table constraint, single-column CHECK inline and table CHECK as a constraint, uniques,
  `DEFAULT` (literal or expression), `NOT NULL`, and `FOREIGN KEY … REFERENCES t(c) ON DELETE/ON UPDATE`.
  Identifiers are quoted only when the reader would otherwise misread them, and the injected `_rowid` is never
  scripted. Pinned by `TableDdlGeneratorTests` (17 cases, both storage layouts): every script is executed against
  a fresh database and the two tables' metadata is compared field by field.
- **ADO.NET provider collections** — `GetSchema` gains `Constraints`, `ForeignKeys`, `CheckConstraints` and
  `TableScripts` (all listed in `MetaDataCollections`, all accepting a table-name restriction), and the `Columns`
  collection now carries `IS_PRIMARY_KEY`, `IS_UNIQUE`, `IS_AUTO_INCREMENT`, `DEFAULT_VALUE`,
  `DEFAULT_EXPRESSION` and `COLLATION`. Pinned by `ProviderSchemaCollectionsTests` (8 cases).
- **Protocol and REST fields (additive)** — `ConstraintSchema.referenced_table` / `referenced_columns` /
  `referenced_constraint` / `on_update` / `on_delete`, `TableSchema.create_table_script` and
  `SchemaRequest.include_create_table_script` on gRPC; `RestConstraintInfo`, `RestTableInfo.constraints`
  and `RestTableInfo.createTableScript` (`GET /api/v1/schema?includeScripts=true`) on REST. The .NET client's
  `GetSchemaAsync` takes `includeCreateTableScript` and hands the caller the server's answer unchanged.

### Fixed
- **Single-file storage dropped a table-level `CHECK` constraint entirely.** The `CREATE TABLE` reader skipped
  every definition that starts with `CHECK`, so `CREATE TABLE t (a INTEGER, CHECK (a > 0))` kept the constraint on
  directory storage and lost it on `.scdb` — the same DDL described two different tables.
- **Single-file storage ignored `ON DELETE` / `ON UPDATE`.** Both clauses were unread, so a foreign key lost its
  referential rule (and defaulted to `NO ACTION` instead of the `RESTRICT` the directory reader records).
- **A quoted identifier inside a foreign-key definition was stored with its quotes.** `FOREIGN KEY ("customer_id")
  REFERENCES "customers"("id")` recorded `"customer_id"` / `"customers"` / `"id"`, naming a table and columns that
  do not exist; the reader now unquotes `"…"`, `[ … ]` and `` `…` `` forms.

## [2.3.6] - 2026-12-05

> **The client-disconnect patch, the engine-version metadata fix and a nightly probe.** `SharpCoreDB.Client`
> now ends its server session on close (#566); the engine assembly carries its declared version (it shipped
> `FileVersion 0.0.0.0` because assembly-info generation was off); and a scheduled workflow probes the
> published server image against `:latest` so a regression surfaces before a consumer upgrades.

> **Issue #566 — the .NET client now ends its server session when it closes.** `CloseAsync()`/`DisposeAsync()`
> dropped the gRPC channel without sending `Disconnect`, so a gracefully closed session — and the shared storage
> transaction it held — lingered until the 30-minute reaper, and every later `BeginTransaction` from **any**
> session failed with `FailedPrecondition: "Batch update already active."` for that window. 2.3.5 bounded the
> window (the removal path rolls the transaction back); this removes the reliance on the timeout for the common,
> graceful case.

### Fixed
- **`SharpCoreDBConnection.CloseAsync`/`DisposeAsync` send a best-effort `Disconnect` before dropping the
  channel.** Idempotent, short internal timeout, failures swallowed — a vanished channel or an already-reaped
  session must not make `DisposeAsync` throw. The 2.3.5 reaper still reclaims a client that disappears without
  closing (#563). New public `DisconnectAsync()` for callers that control session lifetime. Refs #566.
- **`SharpCoreDB.ServerProbe` runs against a TCP-only image again.** Its connection string now splits a
  `host:port` value into `Server`/`Port` (the doubled form produced `https://localhost:5001:5001`) and sets
  `PreferHttp3=false`, because the published image publishes TCP only and a QUIC attempt failed with "a socket
  operation was attempted to an unreachable host" before any check ran.

### Tests
- `SharpCoreDBConnectionDisconnectTests` (6 facts) — `DisposeAsync`/`CloseAsync` send `Disconnect` with the
  session and bearer token, `DisconnectAsync` is idempotent, and a failed goodbye does not throw. The two
  close-path facts failed on the pre-fix `CloseAsync` (only `Connect` was recorded) and pass after.
- `ServerProbe`'s session check is now the graceful-close path (`graceful close releases an open transaction
  (#566)`) — no raw `Disconnect` detour — verified end-to-end against the published 2.3.5 image
  (`PROBE OK`, 11/11 checks).
- `EngineAssemblyVersionTests` (3 facts) — the engine assembly carries a real `AssemblyVersion`,
  `FileVersion` and `InformationalVersion`. All 3 fail on the pre-fix build (`0.0.0.0`, attributes absent)
  and pass after.

### Fixed (engine metadata)
- **The engine assembly now carries its declared version.** `src/SharpCoreDB/SharpCoreDB.csproj` had
  `GenerateAssemblyInfo=false` while `Properties/AssemblyInfo.cs` held only `InternalsVisibleTo`, so the
  `Version`/`FileVersion`/`AssemblyVersion` properties were never emitted: the DLL shipped with
  `FileVersion 0.0.0.0` and no `InformationalVersion`, which is why a consumer (SCDMS) displayed a
  placeholder engine version. Assembly-info generation is now on, so the assembly reports the version the
  project declares (`2.3.6` / `2.3.6.0`; assembly version stays `2.2.0.0` by design).

### CI
- Added `.github/workflows/server-probe-nightly.yml`: runs `SharpCoreDB.ServerProbe` daily against
  `ghcr.io/mpcoredeveloper/sharpcoredb-server:latest`, so an upstream image regression surfaces before a
  consumer (SCDMS) upgrades into it instead of after the fact.

## [2.3.5] - 2026-12-05

> **Issue #563 — an abandoned session no longer keeps the storage transaction open.** `BeginTransaction`
> opens a storage transaction on the shared `Database` (2.3.3, #560), but only `Commit`, `Rollback` and the
> explicit `Disconnect` used to release it. A client that disappeared without `Disconnect` (crash, killed
> process, dropped network, 30-minute expiry, quota cleanup) left the database in batch mode for the life of
> the process, so every later `BeginTransaction` from **any** session failed with
> `FailedPrecondition: "Batch update already active."`.

### Fixed
- **`SessionManager.RemoveSessionAsync` rolls back the session's active storage transaction before dropping
  it.** Every removal path (gRPC `Disconnect`, expiry, quota cleanup, REST) funnels through it, so they now
  behave identically and `DatabaseService.Disconnect` is a thin caller. Refs #563.
- **`SessionReaperService` schedules `CleanupExpiredSessionsAsync`.** The 30-minute sweep existed but nothing
  called it, so an abandoned session was never reaped. It now runs every minute (matching the 30-minute
  session timeout) and releases the transaction of every session it removes. Refs #563.

### Tests
- `SessionAbandonmentTests` (3 facts) — session removal, the expiry sweep, and the cleared batch flag. All 3
  failed on the pre-fix sources with the exact `"Batch update already active."` status and pass after.
- `SharpCoreDB.ServerProbe` gains an "abandoned session releases transaction" check for the release gate.
- `docs/server/PER_SESSION_TRANSACTION_ISOLATION.md` records why true concurrent per-session transactions
  need a storage-engine change and is tracked separately (not part of this fix).

## [2.3.4] - 2026-12-05

> **The 2.3.3 server fixes, plus the modern toolchain, tests and release gates.** 2.3.3 shipped the eight
> server-mode fixes; this release makes the *current published version* carry everything that followed on
> `master`: C# 15 pinned as GA, a full unit-test suite for the new server-core code, Stryker mutation coverage
> for it, the server integration tests wired into CI, and a deterministic fix for a flaky Windows test.

### Toolchain
- `LangVersion` pinned to `15.0` (C# 15 is GA since November 2026, not preview) across all projects; the
  "C# 15 preview" wording in comments/docs is now "C# 15".

### Tests & coverage
- New unit tests for every method added in 2.3.3: `SqlProjection`, `SqliteMasterQuery`, `SchemaCatalog`
  (default/identity metadata + type/constraint/index mappings) and the new `DatabaseService` surface
  (`GetServerInfo`, `GetMetrics`, honest `Unimplemented`, transactions incl. rollback, multi-row `rowsAffected`,
  zero-row projection, real column types, `sqlite_master`, `ExecuteWithTimeoutAsync`).
- Measured coverage on the new code: `SqlProjection` 92.3%, `SqliteMasterQuery` 91.5%, `SchemaCatalog` 95.3%.
- `SharpCoreDB.Server.IntegrationTests` (291 tests) is now part of `SharpCoreDB.CI.slnf` and runs in the pipeline
  on Windows/macOS/Linux.

### Mutation testing
- Added a `server-core` Stryker slice (`scripts/mutation-matrix.json` + a committed `stryker-config.json`) scoped
  to `SqlProjection`, `SqliteMasterQuery` and `SchemaCatalog`, break threshold 60.

### CI fix
- Made `ExecuteWithTimeout_SlowOperation_ThrowsDeadlineExceeded` deterministic (gated on a `ManualResetEventSlim`
  instead of a wall-clock race), fixing a Windows-only CI flake.

### Version
- `Version` → `2.3.4`; `FileVersion` → `2.3.4.0`.

## [2.3.3] - 2026-12-04

> **Server-mode correctness: the eight defects found while moving a real client (SCDMS) onto the 2.3.2
> artifacts.** Each is fixed to the behaviour its issue asked for. The embedded engine and the local ADO.NET
> provider were already correct; these fixes bring the gRPC/server path in line with them.
> `Version`/`FileVersion` bumped to 2.3.3 across all packable projects.

### Server / protocol fixes

- **#560 — real server transactions.** `BeginTransaction` opens a storage-level transaction on the shared
  engine (`Database.BeginStorageTransactionOnly`), `CommitTransaction` persists it and `RollbackTransaction`
  discards it (the engine tombstones the rows a transaction inserted, so a reopen cannot resurrect them). A
  transaction is rolled back on `Disconnect`/session removal. Previously every statement autocommitted and a
  "rollback" kept its writes.
- **#558 — `sqlite_master` over gRPC.** Catalog queries are answered from the engine metadata
  (`SqliteMasterQuery`), honouring the SELECT projection and `ORDER BY`, returning index rows for
  `type='index'`, and emitting a real `CREATE TABLE`/`CREATE INDEX` DDL instead of the fabricated
  `CREATE TABLE x (...)`. Column names are no longer empty.
- **#554 — zero-row result sets carry their projection.** The column list is taken from the SQL projection
  (with `SELECT *` expanded from the schema) when the result is empty, instead of from row 0.
- **#556 — real column types, bounded execution.** Column metadata reports the real `DataType` (a `REAL`
  column is numeric, not `String`), and `timeout_ms` plus the call cancellation token now bound the RPC
  (`ExecuteWithTimeoutAsync`), so a cancelled/timed-out query stops waiting on a worker.
- **#557 — `rowsAffected`.** `ExecuteNonQuery` returns the engine's own affected-row count
  (`IDatabase.GetLastChanges`, SQLite `changes()` parity) for single- and multi-row INSERT/UPDATE/DELETE and
  DDL, instead of a pre-count guess plus an `INSERT => 1` shortcut.

### Client / schema

- **#559 — `GetSchema` on the client.** `SharpCoreDBConnection.GetSchemaAsync(...)` calls the existing
  `GetSchema` RPC using the session and bearer token the connection already owns. `ColumnMetadata` gained
  `default_value`, `default_expression`, `is_unique` and `is_auto_increment`, populated from `ColumnInfo`, so
  the remote contract matches the embedded one.

### Observability / protocol surface

- **#555 — monitoring RPCs and honest `UNIMPLEMENTED` messages.** `GetServerInfo` and `GetMetrics` are
  implemented (version, `supported_features`, databases, connection/session/request/byte metrics). Every RPC
  the proto still declares but the server does not implement now answers `Unimplemented` **with an actionable
  message** instead of an empty status detail.
- **#553 — release gate.** Added `tools/SharpCoreDB.ServerProbe`, a consumer-shaped probe (client-only) that
  exercises connect/token, version, `sqlite_master`, `PRAGMA table_info`, zero-row projection,
  `rowsAffected`, transaction rollback, `GetSchema` and every RPC, wired into `docker-publish.yml` before the
  image tag is moved.

### Version

- `Version` → `2.3.3` across all packable projects; `FileVersion` corrected from the stale `2.3.1.0` to `2.3.3.0`.

## [2.3.2] - 2026-12-04

> **The container release path, and the version the server reports about itself.** Producing the 2.3.1 server
> image for SCDMS (which pins the published container) turned up six defects; each is fixed here with a
> red→green test or a live container check. The image is now produced by the release itself:
> `ghcr.io/mpcoredeveloper/sharpcoredb-server:2.3.1` + `:latest` on `linux/amd64` and `linux/arm64`.
> [#550](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/550) then showed that the shipped image could
> not be used end-to-end at all — duplicate `master` on startup and a gRPC `Connect` that was never public —
> so its two defects, the RBAC name-resolution copy behind the second one and the discarded Connect JWT are
> fixed here too. **Verified against the published artifacts after release**: `SharpCoreDB.Client 2.3.2` from
> nuget.org against `ghcr.io/mpcoredeveloper/sharpcoredb-server:2.3.2`, in the reporter's call shape —
> `token=issued`, `ROW id=1 note=hello`, `PROBE OK`, with zero `already registered`, `Unauthenticated` and
> `no valid credentials` lines in the container log. Issue #550 is closed on that run.

### Added

- **`ConnectResponse.AccessToken` (proto field 5) and `SharpCoreDBConnection.AccessToken`.** The gRPC
  handshake now hands the caller the JWT it already minted, and the .NET client attaches it as
  `authorization: Bearer …` on every subsequent call — see the `Connect` entry under *Fixed*
  ([#550](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/550)). Additive on the wire: an older client
  ignores the field, an older server leaves it empty (the client then sends no metadata).
  `GrpcMethodName` (`src/SharpCoreDB.Server.Core/Security/GrpcMethodName.cs`) is the new public
  `Service/Method` resolver both the interceptor and the RBAC map use, and
  `DatabaseAuthorizationService.HasAnyGrantsAsync` exposes the "does this principal own a grant at all" rule
  that the interceptor now shares with `SessionManager`. `SharpCoreDBConnection` also gained a
  `(connectionString, CallInvoker)` constructor, so a caller can bring its own channel — client certificates,
  retry policy, a custom `HttpHandler` — instead of the one the client builds from the connection string;
  `SharpCoreDBConnectionAuthTests` drives the real client over a recording `CallInvoker` and asserts the
  `authorization: Bearer …` metadata on `ExecuteNonQuery`, `ExecuteQuery`, `BeginTransaction`,
  `CommitTransaction` and `RollbackTransaction` (and that it is absent when the server issues no token; 1 of
  the 3 facts fails with the header injection disabled).

### Changed

- **The server container is part of the release now, instead of a manual afterthought.** `docker-publish.yml`
  also triggers on a green `CI/CD Pipeline` run on `master`: it reads `<Version>` from
  `SharpCoreDB.Server.csproj`, publishes `<version>` + `latest` when GHCR does not already carry that tag,
  and skips the multi-arch build when it does (so every other master push costs one registry call, and a
  failed CI run never publishes). `scripts/validate-docker-workflow.ps1` runs the workflow's real
  tag/version script block against five simulated events — the tag, dispatch-with-version, dispatch-without,
  the green-master path and a nonsense version — and is a step of the ubuntu CI leg. Proved red by removing
  the tag's `TrimStart('v')` (1 of 5 cases failed) and green after restoring it. `docs/CONTRIBUTING.md`'s
  release process now lists the image as a release output rather than a follow-up step.

### Fixed

- **A default `docker run` of the server image could not start: `master` was registered twice**
  ([#550](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/550)). The shipped `appsettings.json` lists
  master and model in `Server:Databases` (with their own paths, key files and pool sizes) *and* leaves
  `Server:SystemDatabases:Enabled` at its default `true`, so `DatabaseRegistry.InitializeAsync` registered the
  configured master and then the system-database pass registered a second one — startup died with
  `Database 'master' is already registered` and the container never became healthy. The configured entry now
  wins and the derived `<databases[0]>/../master.db` path stays a fallback for a configuration that lists the
  database nowhere (`RegisterSystemDatabaseIfMissingAsync`). Pinned by
  `SystemDatabaseRegistrationTests.InitializeAsync_WhenConfiguredDatabasesAlreadyListTheSystemDatabases_RegistersEachOnce`
  (red: `Database 'master' is already registered`), by the complementary
  `…_WhenTheSystemDatabasesAreNotConfigured_RegistersThemAnyway`, and by a contract fact over the shipped
  `appsettings.json` itself. Live check: the built server started from the shipped configuration and logged
  `System database 'master' is already provided by Server:Databases` and
  `Database registry initialized with 5 databases`.
- **gRPC `Connect` was never reachable, so `SharpCoreDB.Client` could not open a server connection at all**
  ([#550](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/550)). Two name lists were written without the
  proto's package version while the wire form carries it: the interceptor's public-method list held
  `sharpcoredb.DatabaseService/Connect` (wire: `/sharpcoredb.v1.DatabaseService/Connect`) and the RBAC map held
  `sharpcoredb.DatabaseService/<Method>`, so `Connect` and `HealthCheck` were rejected with
  `Unauthenticated` — `Authorization required (JWT bearer token or client certificate)` — and **every other
  method fell through the RBAC lookup as "unknown" (= public)**: a reader could `ExecuteNonQuery`, and the
  WebSocket handler, which already passed the correct fully-qualified path, was enforced by nothing. Both sides
  now resolve names through one `GrpcMethodName.Normalize` (`Service/Method`, package and version dropped), so a
  future `v1`→`v2` package bump cannot switch authorization off again; `DatabaseService/ExecuteBatch` is mapped
  to `Permission.Batch` (it was the last write-shaped method with no entry, and the REST map already required
  it). `Connect` also **minted a JWT and threw it away**: `ConnectResponse` carries it in a new `access_token`
  field (5, wire-compatible), the token is bound to the session the caller is actually given
  (`SessionManager.CreateSessionAsync` accepts a pre-allocated id), and `SharpCoreDBConnection` sends it as
  `authorization: Bearer …` on every call, exposed as `AccessToken`. Two further defects on the same path are
  fixed with it: the interceptor's grant check denied **every** principal that owns no grant
  (`AuthorizeOperationAsync` answers false for a grant-less user), contradicting `SessionManager`'s rule that
  grants restrict only principals that have them — the interceptor now asks
  `DatabaseAuthorizationService.HasAnyGrantsAsync` first; and a `Connect` without a password surfaced as
  `SERVER_UNAVAILABLE` because `Authenticate` throws on empty input and the catch-all swallowed it — it is now
  `InvalidCredentials`. Pinned by `GrpcAuthorizationInterceptorTests` (6 facts, 5 red before),
  `RbacServiceTests` (wire-form name matrix, 5 red before) and `ConnectionLifecycleTests`
  (`Connect_ReturnsAccessToken_BoundToTheCreatedSession`,
  `Connect_WithEmptyPassword_ReturnsInvalidCredentials_NotServerUnavailable`). Live check in the reporter's own
  call shape against the built server over TLS: `OPENED session=… version=2.3.1 token=issued`, `ROW id=1
  note=hello`, `PROBE OK` — with zero `Unauthenticated`, zero `no valid credentials` and zero `already
  registered` lines in the server log.
- **The server reported the wrong version of itself on three surfaces.** The REST root document and the detailed health payload both answered `"version": "1.7.0"`, and the gRPC `ConnectResponse.ServerVersion` answered `"1.5.0"`, on a `2.3.1` build — measured 2026-12-04 against the freshly built container (`{"name":"SharpCoreDB Server","version":"1.7.0",…}` from `curl -k https://localhost:8443/`), so a client that displays the negotiated server version shows a release nobody is running, and monitoring cannot tell a patched server from an unpatched one. The four surfaces now read one resolver, `ProductVersion.Current` (`src/SharpCoreDB.Server.Core/ProductVersion.cs`), which the PostgreSQL-wire `version()` string had already been fixed to do on its own — that copy is folded in too. Pinned by `ConnectionLifecycleTests.Connect_ReportsTheAssemblyProductVersion` and `ObservabilityContractTests.GetDetailedHealth_ReportsTheAssemblyProductVersion` (3 of the 6 focused cases failed with the literals restored).
- **No container image could be published for a release that carries no `v*` tag**, which is how 2.2.0, 2.2.1, 2.3.0 and 2.3.1 all shipped: `.github/workflows/docker-publish.yml` only fired on a tag push, so GHCR still answered `latest` = `2.1.4` while `master` was three releases past it — and SCDMS had to pin the stale tag. The workflow now also accepts a `version` on `workflow_dispatch` (publishes `<version>` + `latest`; an empty `version` still publishes only the short SHA, so a scratch build cannot move `latest`), and a last step reads the version back out of the pushed image's `org.opencontainers.image.version` label and its `/app/.project-version`.
- **The container compiled the server differently from every package and from CI.** `Directory.Build.targets` was not copied into the build context, so `Features=runtime-async=on` — the repository-wide .NET 11 Runtime Async switch — was absent from the image's `net11.0` build.
- **A hardcoded `ARG VERSION=2.1.4` in the Dockerfile labelled every image built without `--build-arg` with a version superseded three releases earlier.** The build now reads `<Version>` from `src/SharpCoreDB.Server/SharpCoreDB.Server.csproj` (before the restore, so a mismatch fails in seconds rather than after a full build), refuses to build when a passed `VERSION` disagrees with it, and writes the project version into the image. `dev` is the default, so a local build never claims a release it is not. Verified both ways: `--build-arg VERSION=9.9.9` fails with `image version '9.9.9' does not match the project version '2.3.1'`, `--build-arg VERSION=2.3.1` labels `2.3.1` and reports `2.3.1` in `/app/.project-version`.
- **The local Docker test harness could never become healthy.** `scripts/test-server-docker.ps1` wrote the dev PFX password into `Server__Security__TlsPrivateKeyPath`, which the server only reads for PEM certificates, instead of `Server__Security__TlsCertificatePassword` — so Kestrel opened a password-protected PFX without a password and threw during startup. Both the script and `docker-compose.override.local.yml` now set the password where it is read; the container reaches `healthy` and answers `https://localhost:8443/health` with `200 Healthy`.
- **The image advertised two of its three listeners.** `EXPOSE` listed gRPC (5001) and the HTTPS API (8443) while the PostgreSQL-wire binary protocol listens on 5433 by default (`EnableBinaryProtocol`), so publishing that endpoint needed a guess. `EXPOSE` and the sample compose file now include 5433.

## [2.3.1] - 2026-12-04

> **The transaction-and-ALTER patch.** Five defects found by re-running [#546](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/546)'s
> own cases against the **published** `2.3.0` packages — the closing rule working as intended: a version that
> "has the fix" is not a version whose case passes. Every item below was reproduced red first, then fixed, then
> re-run against the shipped artifact.

### Fixed

- **A committed transaction made every table with a primary key unreadable on the same connection (issue #546).** `Database.EndBatchUpdate` — what every ADO.NET `transaction.Commit()` calls — rebuilt the primary-key index by clearing it and then looking each row's storage position up in *that same, now empty, index*: nothing was ever re-inserted, and because reads resolve rows through this index, `SELECT` returned **zero rows** for the rest of the connection's life. Only a reopen recovered, because the load path rebuilds the index from storage — which is exactly what the existing tests did, so the defect hid behind them. The rebuild now enumerates the storage engine's records and their positions (the same shape as the reopen and PageBased rebuilds) and keeps the column's collation. Measured 2026-12-03 on the published 2.3.0: `INSERT` inside a transaction, `Commit()`, `SELECT` → `[]`; with this fix → the row. Pinned by `AdoNetProviderTransactionTests.Commit_OnTheSameConnection_SeesTheCommittedRows`.
- **A folded constant `DEFAULT` crashed the insert with `InvalidCastException`.** `score INTEGER DEFAULT (2 * 3)` is folded to a `long`, while an `INTEGER` column is `Int32`, and the fixed-width writer requires the column's own type: `Unable to cast object of type 'System.Int64' to type 'System.Int32'`. One coercion (`TypeConverter.CoerceToType`) now serves the directory resolver and `SingleFileTable.ApplyDefaults`. Pinned by `CreateTableDefaultValueTests.Insert_FoldedArithmeticDefault_IsCoercedToTheColumnType`.
- **A default read back from the metadata JSON was a `JsonElement`, not the declared value.** Directory storage persists `DefaultValues` in `TableMetadataDto`, so a reopened database handed a `JsonElement` to the resolver and the coercion threw `Unable to cast object of type 'System.Text.Json.JsonElement' to type 'System.IConvertible'`. `CoerceToType` unwraps JSON scalars before converting. Pinned by `CreateTableDefaultValueTests.Directory_Reopen_AppliesBothDefaultKindsFromPersistedMetadata`.
- **`ALTER TABLE … ADD/DROP COLUMN` left every existing row unreadable on directory storage.** The fixed-width layout is positional and the table cached it: the schema grew to three columns while the stored records still held two, so the next read threw `IndexOutOfRangeException` from `FixedWidthCodec.DeserializeRow` (a reopen hid it, because the load path recomputes the layout from metadata). `AddColumn`/`DropColumn` now invalidate the cached layout, and the DDL rewrites the existing records under the new column set (rows read before the change, written to a temp file and swapped in atomically, indexes rebuilt). An added column takes its declared `DEFAULT`, or NULL when it has none — SQLite's rule, not the type's zero value. Pinned by `AlterTableColumnShapeTests` (4 cases).
- **A rolled-back insert came back after a reopen.** On append-only storage the record is already in the file when the transaction rolls back, and the reopen rebuilds the primary-key index from the records — so the index-only rollback resurrected the "rolled back" row: measured 2026-12-03, `Rollback()` left 0 rows in the session and **1 row after reopening**, on both layouts. Directory storage now tombstones the recorded storage positions (the engine's own delete marker) before discarding the transaction buffer, and the single-file rollback re-persists the restored cache after the storage rollback, so the file matches the rolled-back state. Pinned by `AdoNetProviderTransactionTests.Rollback_AfterAReopen_DiscardsTheInsertedRows` (both layouts; 8 of the 11 new cases failed before the fixes).

## [2.3.0] - 2026-12-03

> **Schema discovery, column defaults and single-file schema changes** — the client-metadata half of
> [issue #546](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/546), the munarium M2–M5 artifact
> round, and the defects the two found. Everything below is additive: no public member was removed and
> no data file written by `2.2.1` needs a migration (single-file column defaults use the variable tail
> the layout already reserved). The one internal format that changes is the sealed-artifact manifest
> (`ArtifactId` / `IndexVersionId`, see **Changed**), which has no on-disk store in this release.

### Added

- **`CREATE TABLE … DEFAULT` is parsed and enforced (issue #546).** Neither storage layout read a column's `DEFAULT`: the directory DDL stored `null` unconditionally and the insert path had four copies of "absent column → type zero", so a declared default was silently ignored (and a `NOT NULL DEFAULT 'x'` column rejected an insert that omitted it). One reader (`Services/SqlDefaultClause.cs`) now parses the clause — quote- and parenthesis-aware, stopping at the next constraint — for constants, for the expressions the engine evaluates (`CURRENT_TIMESTAMP`, `GETDATE`, `GETUTCDATE`, `NEWID`, `NEWSEQUENTIALID`, with or without `()`), and for folded constants such as `DEFAULT (2 * 3)`; one resolver (`Table.ResolveAbsentColumnValue`) replaces the four duplicated chains and reads the declared default for the single-row, both batch-validation and object-array paths; `SingleFileTable.ApplyDefaults` evaluates expressions too. An explicit `NULL` still stores NULL (SQLite's rule). Both layouts persist the declaration across a reopen: directory storage stores `DefaultValues` and the new `DefaultExpressions` in `TableMetadataDto`, and single-file storage fills the variable tail `ColumnDefinitionEntry` has always reserved (`DefaultValueLength`) through one codec - an upgrade-only use of the existing layout, since a file written before this holds a zero length there and reads back as "no default". Pinned by `CreateTableDefaultValueTests` (17 cases: both layouts, both reopen round-trips, the explicit-NULL rule and the zero-tail compatibility case).
- **`information_schema` answers its constraint views (issue #546).** `table_constraints`, `key_column_usage`, `referential_constraints`, `constraint_column_usage` and `check_constraints` were recognised and answered **empty**, so a SQL client — including the binary (PostgreSQL-wire) and WebSocket protocols — could not discover a primary key, a unique constraint or a foreign key at all. They now read the engine's model through one new reader, `DataStructures/TableConstraints`, which is also what the gRPC `GetSchema` RPC and the REST `/schema` endpoint use; the PostgreSQL-wire catalog answers the four it intercepts by executing the views, so no protocol can describe one table differently. Constraint names are deterministic (`PRIMARY_KEY:<table>`, `UNIQUE:<table>:<c1,c2>`, `NOT_NULL:<table>:<col>`, `CHECK:<table>:<n|col>`, `FOREIGN_KEY:<table>:<col>:<ref>`), a keyless table reports no `PRIMARY_KEY` (its locator is `_rowid`), and `NOT NULL` stays in `columns.is_nullable` as the standard defines it. Pinned by `InformationSchemaConstraintTests` (7 cases).
- **Additive protocol fields for schema discovery (issue #546).** `ColumnMetadata.ordinal` (the zero-based column position), `TableSchema.row_id_column` (the documented locator for a keyless table) and the `IndexType` values `FLAT` and `DISKANN` — all optional additions, so existing clients and older servers keep interoperating — and the REST column DTO gains `ordinal` while `RestTableInfo` gains `rowIdColumn`. Pinned by `SchemaRpcTests` (`GetSchema_ReportsEachColumnOrdinal`, `GetSchema_ForAKeylessTable_ReportsTheRowIdLocatorAndNoPrimaryKey`, `SchemaCatalog_MapsEveryEngineIndexTypeToItsProtocolValue`).
- **The gRPC `GetSchema` RPC is implemented (issue #546).** It was declared in `sharpcoredb.proto` but had no server override, so a gRPC client received `UNIMPLEMENTED` while the embedded `IMetadataProvider` answered tables, columns and keys — the report's "gRPC metadata path" half. `DatabaseService.GetSchema` now answers the same contract through one reader, `SharpCoreDB.Server.Core.Catalog.SchemaCatalog`: tables (optionally one), columns with `name`/`type`/`nullable` and their ordinal as list position, and — on request — constraints (`PRIMARY_KEY`, `UNIQUE`, `NOT_NULL`, `CHECK`, `FOREIGN_KEY` with `expression`) and indexes (hash/B-tree/vector/full-text, read from `Table.GetIndexCatalogSnapshot()` and the `vector_index:*` metadata, the same source `information_schema.indexes` uses). A session may only read the database it is bound to (`PERMISSION_DENIED` otherwise), an unknown `table_name` returns no tables, and payload/rows metrics follow the other RPCs. Pinned by `SchemaRpcTests` (8 cases — all 8 failed with the override removed — plus the whole server suite at **216 / 0**). Documented in `docs/manual/server.md` §9.7.
- **A client-visible row identity on `IMetadataProvider` (issue #546).** The metadata contract exposed `Table`, `Name`, `DataType`, `Ordinal`, `IsNullable`, `Collation` and `IsHidden` and nothing about keys, while the public `FindByPrimaryKey` / `UpdateByPrimaryKey` / `DeleteByPrimaryKey` methods required exactly that knowledge — so a client could not discover which column to pass. `ColumnInfo` gains `IsPrimaryKey`, `IsUnique`, `IsAutoIncrement`, `DefaultValue` and `DefaultExpression`; `TableInfo` gains `PrimaryKeyColumns`, `UniqueConstraints` and `RowIdColumn` (the documented stable locator — the hidden ULID `_rowid` — for a directory table without a declared key, and `null` where no locator exists). One projection (`DataStructures/MetadataProjection.cs`) now serves both storage layouts instead of two hand-written copies, and `ITable.PrimaryKeyOrdinals` carries the composite key single-file storage records. Pinned by `ClientMetadataIdentityTests` (directory and single-file).
- **`PRAGMA table_info(name)` on directory storage (issue #546).** The SQLite schema probe — and FluentMigrator's `ColumnExists` / `DefaultValueExists` — threw `Unsupported SQL statement: PRAGMA TABLE_INFO('PEOPLE')` on a directory database while single-file storage already answered it. One implementation (`Services/SqlPragma.cs`) now answers both, in SQLite's row shape (`cid, name, type, notnull, dflt_value, pk`), for the `table_info(name)`, `table_info = name`, quoted/bracketed/backticked and schema-qualified forms; an unknown table returns no rows, as in SQLite. Pinned by `ClientMetadataIdentityTests.PragmaTableInfo_*`.
- **`docs/manual/query.md` §6.8 states the exact paging, ordering and schema-discovery syntax**, including the accepted `LIMIT`/`OFFSET` forms and the boundaries that are reported rather than guessed (keyless single-file tables, composite keys, `CREATE TABLE … DEFAULT`, and the gRPC `GetSchema` contract in `docs/manual/server.md` §9.7).

- **Manifest v2: a logical `idx2-…` identity plus a physical artifact id.** `BuildSpec` (scope, ordered sources, snapshot, shape, chunker, extractor, embedder, analyzer contract), `ArtifactBuildPlan` (engine ids/revisions, envelope, graph parameters, shaper decisions), `ArtifactProbe`, `ArtifactCounts` and `ReaderRange` are new artifact types. `ArtifactManifest` now carries the build-spec hash, plan hash, `engines[]`, `components[]`, `range_map`, `counts`, `reader` and `probes[]`; `IndexVersionId` is `idx2-` + the canonical `BuildSpec` hash, and `ArtifactId` is the canonical manifest hash over the physical plan. Flat, HNSW and DiskANN manifests are v2, and one shared `IndexArtifact` verifier replaces the three duplicated implementations. Pinned by `ManifestV2Tests`: the logical id is shared across Flat/HNSW for the same shape, a physical knob (`M`, `EfConstruction`) changes only `ArtifactId`, a dimension change changes both, and counts/features are enforced. This changes artifact ids; a v1 flat manifest keeps the legacy algorithm only when it has no v2 fields.
- **`VectorIndexManager` retains and verifies the manifest of a content-verified build.** New `GetManifest`, `SerializeManifest`, `VerifyIndex` and `ManifestCount`; `UseContentVerifiedArtifacts` now makes `BuildIndex` require an `IVerifiableIndex`, compute and self-verify the v2 manifest, and fail the build rather than publish an unverified index. `FlatIndex` now implements `IVerifiableIndex` too, so the option works for every engine. Pinned by seven `VectorIndexManagerTests` cases (all three engines, disabled, drop/rebuild, and a post-build mutation reported as drift).
- **`HybridSearchOptions.FusionAlpha`.** A per-query scalar that maps to `(LexicalWeight, VectorWeight) = (alpha, 1 - alpha)`; 0 runs vector-only, 1 runs lexical-only, and a zero-weight leg is not executed at all. An invalid alpha throws. `VectorSearchOptions.HybridFusionAlpha` is now read by `HybridSearchEngine` when it is constructed with those options and no explicit `HybridSearchOptions`. Pinned by five `HybridSearchEngineTests` cases.
- **Sealed artifacts: `ShardWriter` → `SealedArtifact` → `OpenShard` (milestone M2 of the munarium round-2 plan).** `ShardWriter.Add(PreparedChunk)` accumulates caller-supplied chunks — refusing a duplicate id, a source path that is not artifact-relative, a text hash that does not describe its text, an empty or non-finite embedding, and embeddings of two different sizes — and `Seal(BuildSpec, ArtifactBuildPlan, IArtifactStore)` writes the fixed component set (`records/chunks.bin`, `records/chunks.idx`, `vector/flat.bin`, `build-spec.canonical.json`, `artifact-plan.canonical.json`) and computes the v2 manifest from the component hashes. `SealedArtifact.PublishManifest` writes `manifest.json` **last**, so components in a store without a manifest are staging data and `OpenShard` refuses them. `OpenShard.Open(store, expectedArtifactId, capabilities, limits)` is the fail-closed read path: the fetched manifest bytes must hash to the id, the parsed document must re-hash to it, limits and reader capabilities are enforced before any component is fetched, each component is verified against its declared length and SHA-256, the sealed spec/plan must reproduce `idx2-…` and the plan hash, declared counts must match the content, and every probe must pass. `Records`/`Record`, `VectorCandidates` (row id mapped back to its chunk id) and `RunProbes` are the query surface, and `SealingPlan` produces a correct spec/plan pair. New layers: `FlatVectorComponent` (ids + float32 rows), `Bytes` (checked little-endian readers) and `ArtifactManifestCodec`. Pinned by 53 new cases across `ShardRoundTripTests`, `ShardProbeTests`, `ShardWriterTests`, `RecordsFormatTests`, `CheckedBytesTests` and `ArtifactVerifyFromBytesTests` — VectorSearch **334/334**, Search 257/257, HybridSearch 11/11, `SharpCoreDB.CI.slnf` 0 errors: a byte-identical rebuild converges, every tamper case names the component it refused, a declared `long.MaxValue` row count is a `Limit` refusal rather than an allocation, and an already-open shard keeps answering after a newer generation is published.
- **`ChunkRecord.Metadata` and records format `sharpcoredb-records@2`.** Optional per-chunk metadata (source revision, page, language, ACL tags) is written in ordinal key order — so two builds of the same content produce the same bytes — omitted when absent, and a `@1` body cannot carry it in either direction (a v1 writer refuses it; reading a `@2` body as `@1` is `Integrity`, not a silent loss). `ChunkRecords.FormatV1`/`FormatV2`/`CurrentFormat` and format-aware `Write`/`Read` overloads carry the contract, which the sealed plan records so the reader never has to guess.
- **`IVerifiableIndex.Verify(byte[] manifestBytes, string expectedArtifactId)` and `Verify(IArtifactStore)`.** Default-implemented fail-closed overloads: the bytes that were fetched must hash to the claimed id, parse back to the same document, satisfy the default limits and capabilities, and describe the index; the store overload fetches `manifest.json` first. A re-serialization of the parsed manifest is refused.
- **`CandidateDiagnostics` and diagnosed search (milestone M3 of the munarium round-2 plan).** `SharpCoreDB.Diagnostics.CandidateDiagnostics` carries requested / candidate limit / fetched / accepted / rejected / rejection reason / distance computations / visited / refill / work limit / search list / analyzed terms / exhausted — every counter nullable, so "not measured" is never reported as a zero. `CandidateBatch<T>` returns candidates with their diagnostics, and `IVectorDiagnosable` lets a fusion layer ask a vector engine whether it explains itself. `FlatIndex.SearchDiagnosed` reports the full scan (fetched = live rows, rejected = rank cutoff, exhausted = true); `DiskAnnIndex.SearchDiagnosed(query, k, searchListSize)` reports the beam it ran, the nodes it visited, the distances it computed, and whether it drained the graph or was cut by the beam; `FullTextIndex.SearchDiagnosed` reports fetched/accepted/rejected with `rank_cutoff` or `below_minimum_should_match`. The plain `Search` overloads are unchanged and allocate nothing for diagnostics they do not read. `HybridSearchEngine.Search` fills `HybridSearchResult.LexicalDiagnostics` / `VectorDiagnostics` per leg — null when the leg did not run (every in-process engine implements `IVectorDiagnosable`, so a silent engine is no longer a reason). Pinned by `CandidateDiagnosticsTests` (6) and `HybridDiagnosticsTests` (3).
- **`LexicalPlan`: the query as data.** `PlanTerm` (with an informational `Expanded` flag that deliberately does not change weight), `PlanDemotion`, phrase groups, `MinimumShouldMatch` and the analyzer contract that produced the terms. `FullTextIndex.Search(LexicalPlan, k)` executes a plan, and `LexicalPlan.FromQuery` reproduces the string API exactly — the string overloads now route through the plan, so there is one scoring implementation and the 257 pre-existing Search tests stay green. A plan from a different analyzer contract is refused with `NotSupportedException` rather than reinterpreted; a demotion lowers a score without removing the document; `MinimumShouldMatch` filters and reports `below_minimum_should_match`. Pinned by `LexicalPlanTests` (9).
- **A sealed lexical leg: `LexicalIndexBlob` → `ShardWriter.AddLexical` → `OpenShard.LexicalCandidates`.** `LexicalIndexBlob` serializes a `FullTextIndex` deterministically (terms ordinal-sorted, postings id-sorted, documents id-sorted, so two builds of the same corpus produce the same bytes) and refuses a truncated, foreign, trailing-byte or newer-version blob. The artifact layer seals the bytes as `lexical/index.bin` under a new `lexical.fulltext.v1` feature bit and records the declared term count; the opener verifies them like any other component. Because the artifact layer must not reference the search package, the leg becomes searchable through `ILexicalComponentReader` — `OpenShard.Open(..., lexicalFactory:)` takes one, and a lexical probe is executed instead of refused as `Unsupported`; without a factory the component is still verified and a lexical query reports `Unsupported`. `LexicalIndexReader.FromBytes` (hybrid package) is the adapter, and `LexicalArtifactTests` runs the whole path end to end: real index → serialized → sealed → opened → `LexicalCandidates` returns the right chunk.
- **HNSW diagnostics.** `HnswIndex` implements `IVectorDiagnosable`: `SearchDiagnosed` reports the ef it ran, the nodes it examined, the distances it computed and whether layer 0 drained or the beam cut the list. Pinned by three `CandidateDiagnosticsTests` cases. Every vector engine now explains itself, so a hybrid result's vector diagnostics are never null for an in-process engine.
- **Incremental DiskANN.** An `Add` into a built graph now links the new vector in (greedy search from the medoid, robust prune for its edges, reverse edge + one prune per chosen neighbour) and publishes a new graph snapshot instead of invalidating the graph; `DiskAnnIndex.GraphBuildCount` exposes the observable contract. `Remove` tombstones a slot and only forces a rebuild once tombstones exceed `max(64, live/10)`. The neighbour array is capacity-sized, so an insert never copies it. Pinned by `DiskAnnIncrementalTests` (5): an insert into a built graph does not rebuild it, the new id is findable, 50 incremental inserts keep recall ≥ 0.85 against the exact oracle, and a delete tombstones without rebuilding.
- **Hydration policy: residency classes, leases, watermarks, manifest-aware fetch.** `ResidencyClass` (opportunistic / staged prewarm / serving required / pinned) is a caller's *policy*, deliberately distinct from `Residency`, which stays the artifact's *state* on disk. Eviction now orders weakest class first and least-recently-used second, skips a leased key instead of deleting a file a read is using (`HydrationCache.Lease`), and evicts down to a low watermark so the next arrival does not evict again. `HydrationCache.Hydrate(IArtifactStore, key, expectedArtifactId, capabilities, limits)` verifies the fetched manifest before a component is read, so an unservable or oversized artifact is refused before the download; a missing component is not quarantined (no byte was checked) while a tampered one is, and `ClearQuarantine` re-admits it. Pinned by `HydrationPolicyTests` (7).
- **`MultiPoolSearch`: the caller the merge and routing modules were missing.** Several pools (engine pairs over different corpora) run their own legs, every measurement carries the domain that produced it, and `PoolMerge` decides whether raw magnitudes are comparable or the merge must fall back to per-pool ranks (`PoolMergeDiagnostics.MixedDomain`). Each pool's `RoutingEvidence` (bounded term coverage, multi-term and phrase fractions, top margin) rides along, so a caller can see which pool holds the query's vocabulary. Pinned by `MultiPoolSearchTests` (4), including the two-incomparable-metrics case.
- **DiskANN storage compaction.** `DiskAnnIndex.Compact()` rewrites the struct-of-arrays with only the live rows — ids and vectors preserved, id-to-slot map and graph rebuilt — and `Remove` triggers it automatically once tombstones pass twice the graph-rebuild threshold, so a churned index no longer keeps every dead slot. `TombstoneCount` exposes the state. Pinned by three `DiskAnnIncrementalTests` cases.
- **GraphRAG hybrid node retrieval (opt-in).** `VectorSearchIntegration.HybridSemanticSimilaritySearchAsync` fuses the semantic leg with a lexical leg over each node's `content` column by rank, with `GraphRagHybridOptions.FusionAlpha` (0 = vector-only, 1 = lexical-only). The lexical leg is an explicit term-overlap score rather than a pretend BM25, because this package does not reference the lexical index. The vector-only path is unchanged and remains the default. Pinned by `GraphRagHybridTests` (4).
- **A sealed graph vector component (HNSW and DiskANN).** `DiskAnnIndex.ToGraphBytes`/`FromGraphBytes` serialize a built Vamana graph (vectors, ids, adjacency, entry slot; the writer compacts first so row order equals slot order, and every declared count is bounded before allocation). `ShardWriter.AddVectorGraph` seals it as `vector/graph.bin` under `vector.hnsw.v1`/`vector.diskann.v1`, `SealingPlan.CreateBuildPlan(..., vectorEngineId:)` produces a plan whose engine matches, and `OpenShard` reconstructs the engine through `SealedVectorIndex.FromBytes` (HNSW via `HnswPersistence`, DiskANN via the new codec) and answers `VectorCandidates` from it. A shard has one vector leg, so a graph shard refuses chunk embeddings instead of ignoring them, and a tampered graph is `Integrity` naming the component. Pinned by `ShardGraphTests` (5).

### Changed

- **`ShardLayout.Fnv1a64` now hashes the UTF-8 bytes it documents, not folded UTF-16 code units.** `PolicyVersion` moves to 2. ASCII chunk ids hash identically; a non-ASCII id may move once. The change is the only one interoperable with an FNV-1a implementation in another language. Pinned by the FNV-1a 64 reference vectors (`""`, `a`, `abc`, `foobar`) and independently computed `é`/`café` values in `ShardLayoutTests`.
- **Artifact ids are new.** A v2 manifest's `ArtifactId` covers the plan hash/counts/reader range, and `IndexVersionId` is derived from `BuildSpec`. The v2 field set is part of the canonical document even for a v1-shaped manifest, so old v1 ids do not round-trip either; there is no sealed-artifact store yet, so no on-disk migration is required in this repository.
- **`CheckedBytes` lives in the core assembly.** The checked little-endian readers (`SliceAt`, `ArrayAt`, `LeU32At`, `LeI32At`, `LeI64At`, `FloatsAt`, `CheckedSize`) moved from the vector package to `SharpCoreDB.Serialization`, so the vector and lexical parsers share one implementation instead of growing a second copy; `InvalidBinaryRangeException` is translated to `ArtifactException.Integrity` at the artifact boundary. No behaviour change — the previous public `Bytes` class was never shipped.
- **`HybridHit.ChunkId` is the authoritative fused key; `Id` no longer throws on a non-numeric one.** A row-id leg still fills `Id` exactly as before; a leg keyed by an artifact chunk id (`s1#0`) fills `ChunkId` and leaves `Id` at 0 instead of failing the whole query in `long.Parse`.
- **`CacheBudget` takes a low watermark.** `HighWatermarkBytes` is now a property rather than a positional record member, `LowWatermarkBytes` defaults to three quarters of it, and an inverted or non-positive pair is refused at construction. Existing `new CacheBudget(x)` call sites are source-compatible.

### Fixed

- **Single-file `ALTER TABLE` was in-memory only, so a reopen silently reverted it (issue #546 follow-up).** `ALTER TABLE … ADD/DROP/RENAME COLUMN` changed the loaded table and nothing else — the persisted column block was written only by `CREATE TABLE` — and `RENAME TO` moved a dictionary entry, so the name-keyed blocks (`table:<name>:data|overflow|columns|indexes`) stayed under the old name. Probed 2026-12-03: create `t (id, a)`, `ALTER TABLE t ADD COLUMN b TEXT`, reopen → the column list is `id, a`. The ALTER now persists on both row layouts: the rows are flushed in the new shape (the fixed-width layout is positional, so an ADD/DROP re-serializes every record), the column block and the directory entry are rewritten, `ADD COLUMN` reads the same constraints as `CREATE TABLE` (`NOT NULL`, `UNIQUE`, `AUTO`, `PRIMARY KEY`, `COLLATE`, `DEFAULT` through the shared reader) and rejects a `NOT NULL` column without a default on a non-empty table as SQLite does, and `RENAME TO` copies the column/index blocks, re-keys the entry and deletes the old name's blocks. Pinned by `SingleFileAlterTableTests` (6 cases: 5 failed with persistence disabled, the sixth is the rejection rule).
- **A column-level `REFERENCES …` was silently ignored (issue #546).** The directory DDL parsed only the table-level `FOREIGN KEY (col) REFERENCES t(c)` form, so `customer_id INTEGER REFERENCES customers(id)` produced no `ForeignKeyConstraint` at all — no referential metadata, no `ON DELETE`/`ON UPDATE` rule, and no `ROWREF` validation. It is now read as the same constraint, and `ParseForeignKeyFromString` no longer rejects a minimal five-token definition with "Invalid FOREIGN KEY definition" (its `< 6` guard made every foreign key written without trailing `ON` clauses unparseable). Found while filling `information_schema.referential_constraints`; pinned by `InformationSchemaConstraintTests.SelectReferentialConstraints_NamesTheReferencedKey`, with the pre-existing FK cases re-run by the full core suite.
- **REST `/api/v1/schema` returned every table with an empty column list.** The endpoint projected only `TableSchema.Name` (`Columns = []`), so a REST client could learn that a table exists and nothing about it, while the engine's metadata contract already had the columns, keys and constraints. It is now built from `SchemaCatalog` — the reader the gRPC `GetSchema` RPC uses — and each column carries `name`, `type`, `nullable` plus the additive `isPrimaryKey`, `isUnique` and `isAutoIncrement` flags.
- **A bare `OFFSET n` was silently ignored (issue #546).** `SELECT … ORDER BY "id" ASC OFFSET 1` returned the first page and no error — worse than a failure, because a client that asked for page 2 believed it had received it. SQLite answers `near "OFFSET": syntax error`; the statement is now rejected with an `ArgumentException` that names the supported form (`LIMIT -1 OFFSET n` skips rows without a count). Pinned by `SelectPagingAndOrderingSyntaxTests.Offset_WithoutLimit_IsRejectedInsteadOfIgnored`.
- **The legacy SELECT path compared its keywords ordinally, so a lower-case statement lost every clause.** `select id from t where id > 1 order by id limit 2` was answered as a literal SELECT — one row containing the SELECT text — because `FROM`, `WHERE`, `ORDER` and `LIMIT` were located with `Array.IndexOf` (ordinal). All clause lookups now go through one case-insensitive `IndexOfKeyword`, on the single-table path, `COUNT(*)`, `EXPLAIN` and the grouped-select helper. Found while reproducing issue #546; pinned by `SelectPagingAndOrderingSyntaxTests.Select_LowerCaseKeywords_AreHonoured`.
- **Single-file metadata lost its unique constraints, and reported every column nullable.** A column-level `UNIQUE` was recorded only in the persisted column flag — never in `UniqueConstraints` — so `IMetadataProvider` reported `IsUnique = false`, and the flag list mixes a declared `UNIQUE` with the implied uniqueness of an inline `PRIMARY KEY`, which is why the reopen path could not rebuild it. The parser now records the constraint (distinguishing the two with the `PrimaryKey` flag) and `LoadSchemaFromProvider` rebuilds it, so the metadata survives a reopen; `IsNullable` reports NOT NULL instead of always `true`, and directory storage records an inline `PRIMARY KEY` as NOT NULL too so the two modes agree (it enforces no NOT NULL today, so this bit is metadata-only there). Pinned by `ClientMetadataIdentityTests.GetColumns_ReportsKeyIdentityAndNullability` and `PragmaTableInfo_AfterReopen_StillReportsTheKeyAndUniqueColumns`.
- **The published `2.2.1` package does not contain the `TransactionBuffer.Flush()` fix that the `[2.2.1]` section below records.** Measured 2026-12-03 against `SharpCoreDB.Data.Provider` 2.2.1 from nuget.org: a provider transaction with one INSERT still fails `Commit()` with `Collection was modified; enumeration operation may not execute.` at `SharpCoreDB.Core.File.TransactionBuffer.Flush()` — the exact stack issue #546 reports — while the same case passes on `master` (`AdoNetProviderTransactionTests`, directory and single-file). The fix commit (`39f4e888`, 2026-11-30 11:25) postdates the packed artifact, so the entry belongs to the release that carries it. Consumers hitting #546 on 2.2.1 need that release; the issue stays open until it ships.
- **`ExecuteSQL("SELECT …")` no longer prints the result rows to the console.** The method executed the query and then wrote one line per row to `stdout`, skipping only when `CI`, `TF_BUILD` or `GITHUB_ACTIONS` was set — so a library caller had no way to stop it but an environment variable meant for build servers. Measured 2026-12-03: one 100 000-row benchmark phase produced a **10 GB** log file and was still adding 49 MB per minute when it was stopped. `ExecuteQuery` is the API that returns rows; `ExecuteSelect` now executes and discards, exactly as its sibling comment ("Removed Console.WriteLine from hot path") already claimed for the query path. Pinned by `ExecuteSelectConsoleSilenceTests` (red before, green after, with the rows still reachable through `ExecuteQuery`).
- **The CQRS quickstart documented an API that lives in a different package, with member names that do not exist.** `docs/cqrs/README.md` and `docs/cqrs/QUICKSTART.md` showed `using SharpCoreDB.CQRS;` with `ICommand`/`ICommandHandler<T>`/`CommandDispatchResult` — those types moved to the standalone `SharpDispatch` package in 2.1.0 — and `CommandDispatchResult.Success()`/`.Failure(…)` where the package exposes `Ok()`/`.Fail(…)`. Both documents now import `SharpDispatch` for the dispatch snippets and use the real member names, so a reader can paste them into a project.
- **`tests/benchmarks/SharpCoreDB.CQRS.Benchmarks` builds again.** It referenced only `SharpCoreDB.CQRS` and failed with four `CS0246: The type or namespace name 'CommandDispatchResult' could not be found` errors once that API moved to `SharpDispatch`; the project now references the package and `using SharpDispatch;`. (Its BenchmarkDotNet run is still blocked on the pinned 0.15.8, which does not recognise the .NET 11 runtime moniker.)
- **The BLite benchmark harness generated non-invariant and non-unique data.** `DataGenerator.ToInsertSQL`/`ToUpdateSQL` interpolated `Score` and the dates with the current culture, so on a comma-decimal culture (nl-NL, de-DE, fr-FR …) `88.5` became `88,5` and the engine correctly rejected the statement with "VALUES tuple 0 produced 11 values but 10 can be consumed"; the generator also produced 100 distinct e-mails for 100 000 rows against an `email TEXT UNIQUE` column. Both are now invariant-formatted and the e-mail carries a per-call suffix, and the BLite scenarios open their databases with SQL validation disabled (the default `Lenient` mode wrote a warning block per literal statement, inside the measurement).
- **A `"` inside a `'…'` literal is an ordinary character (SQLite's rule) and now has a regression net.** `JsonLiteralInsertTests` pins that a JSON array (tags) or object (metadata) round-trips through an INSERT and an UPDATE literal — five cases covering commas, double quotes and empty containers.
- **The published HNSW recall figure was one `ef_search` value presented as the engine's accuracy.** `docs/benchmarks/SHARPCOREDB_VS_ZVEC_COMPARISON.md` reported `Recall@10 = 65.5% (needs ef_search tuning)`, and the harness behind it measured only the shipped default (`EfSearch = 50`), while `BENCHMARK_METHOD.md` §Z4 specifies a curve over ef ∈ {10, 50, 100, 200, 500}. `QuickZvecTest`'s Z4 now runs that curve (20-query warm-up per point, 100 queries, recall plus p50/p99) and the result retires the wrong conclusion: 25.8% @ ef=10, **66.1% @ ef=50 (0.207 ms p50)**, 85.2% @ 100, **96.0% @ 200 (0.634 ms p50)**, 99.8% @ 500. The comparison document's Z4 section, matrix row and takeaway now carry the curve instead of a single point.
- **Two `Category=Performance` canaries measured noise instead of the code.** `FsmBenchmarks.Benchmark_PageAllocation_UnderOneMicrosecond` timed ONE allocation in a fresh process — tier-0 JIT and first-touch included — and failed its 1000 µs bound in 3 of 3 isolated runs (1.060 / 1.283 / 1.124 ms) although the allocator is an O(n) scan over 100 extents; `HashIndex_SELECT_WHERE_Performance_5to10xFaster` decided a `>= 0.8×` guard from one unstabilised round and failed once at exactly 0.80×. Both now warm up (200 iterations / 200 queries) and publish the **median of several rounds** (5 × 200 allocate+free pairs, 3 × 1000 queries per side), with the thresholds unchanged. Core `Category=Performance` afterwards: 99 tests, 0 failed.
- **The new verify-from-bytes overload would have accepted a re-serialized manifest.** In `IVerifiableIndex.Verify(byte[] manifestBytes, string expectedArtifactId)` the fetched-bytes check ran *after* parsing, so a document that parses back to the same manifest — a pretty-printed or re-ordered copy written by any encoder — was accepted as the artifact's bytes. The check now runs first and the parse is a second, independent proof; the overload is documented as "the bytes that were FETCHED". Caught while writing the case that pins it, before the API shipped: `ArtifactVerifyFromBytesTests.Verify_AReSerializedManifest_IsRefused` returned `Success` with the check removed and `VerificationFailed` with it in place.
- **GraphRAG could not read a vector column back, because it stringified the vector.** `VectorSearchIntegration.SemanticSimilaritySearchAsync` read every row's `embedding` with `Convert.ToString`, which for a `VECTOR(n)` column (returned as `float[]`) produces `"System.Single[]"` and then threw `FormatException: The input string 'System.Single' was not in a correct format` from the text parser. The table GraphRAG itself creates has exactly that column type, so any lookup that bypassed the in-memory cache failed. One `ReadEmbedding` reader now accepts a typed `float[]`, `ReadOnlyMemory<float>` or the textual form, and both call sites use it. Caught by `GraphRagHybridTests.HybridSearch_WithAlphaZero_MatchesTheVectorOnlySearch` (red with the exception, green with the reader), and it also fixed the pre-existing vector-only path.

- **HNSW's cached manifest never invalidated.** `HnswIndex.Manifest` was computed once and never reset by `Add`, `Remove`, `Clear` or `RestoreNode`, so after the first access its `Count` — and therefore its artifact id — described an older index. It is nulled on every mutation; `ManifestV2Tests.Manifest_Cache_IsInvalidatedByAdd` covers Flat, HNSW and DiskANN.
- **A count/dimension mismatch was reported as `LimitExceeded`.** The two duplicated `Verify` implementations classified a content mismatch as a limit. The shared `IndexArtifact.Verify` now reports `VerificationFailed`, leaving `LimitExceeded` to actual limit checks; `BuildResult.LimitExceeded` is no longer used for content drift.
- **The v2 manifest's limits were dead fields.** `ArtifactVerifier.ValidateManifest(manifest, limits, capabilities)` now enforces `MaxChunks`, `MaxDimensions`, the vectors/dimensions contradiction and `Reader.RequiredFeatures` against `ReaderCapabilities.Features`. Pinned by `ManifestV2Tests.ValidateManifest_EnforcesCountsAndRequiredFeatures`.

- **A vector index's serialized manifest could not pass the package's own manifest verification.** `HnswIndex.SerializeManifest()` and `DiskAnnIndex.SerializeManifest()` returned `JsonSerializer.Serialize(Manifest)` bytes, while `ArtifactVerifier.VerifyManifestBytes` hashes the **canonical** document (sorted members, audit fields pinned, no indentation) whose SHA-256 is the artifact id. The two were different documents, so the documented "verify the fetched bytes" path always failed against an index's own output. Both copies now return `Manifest.CanonicalBytes()`. Pinned by `ManifestSerializationTests` — `SerializeManifest_DiskAnnIndex_HashesToArtifactId` and `SerializeManifest_HnswIndex_HashesToArtifactId` failed with two different hashes before the fix and pass after.
- **A manifest reloaded from storage could never verify, because the id is deliberately not stored.** `ArtifactId` is `[JsonIgnore]` + private init (it names the bytes, it is not a field of them), so `JsonSerializer.Deserialize` produces an empty id and `IVerifiableIndex.Verify(manifest)` compared the index's id against that empty string — a byte-perfect artifact was reported as tampered. `Verify` now compares against the recomputed content id and only checks a claimed id when one is present; a stale claimed id or a tampered field still fails. Pinned by `Verify_DiskAnnManifestLoadedFromStoredBytes_Succeeds`, its HNSW twin and `Verify_DiskAnnTamperedStoredManifest_Fails` (the two success cases were red before). Both index copies fixed.
- **The hydration cache counted the incoming artifact twice and could evict the artifact it had just sealed.** `EvictIfNeeded` ran after the sealed leaf was moved into place, enumerated that leaf among the residents and then added `incoming` again: two artifacts that fit together were over-evicted, and an artifact larger than the whole budget was deleted by its own hydration, so `Hydrate` returned a path that no longer existed. A failed delete also subtracted bytes that were never freed. Eviction now excludes the just-sealed leaf from the victim list, counts it once, evicts oldest-first only until the high watermark is met, and discounts bytes only on a successful delete. Pinned by `HydrationBudgetTests` (both cases red before). Found while re-verifying the munarium artifact module against upstream `hydrate.rs`, which carries the same regression case (`a_just_hydrated_artifact_is_not_evicted_by_its_own_hydration`).
- **The round-2 munarium gap analysis is in `docs/Vectors/MUNARIUM_GAP_ANALYSIS_ROUND2.md`** — re-verified against upstream `main` on 2026-11-30, with an implementation update for the manifest-v2/wiring/FNV work landed in the same session. It records what the 2026-09-13 snapshot got right and wrong, the four surfaces upstream added (`bytes.rs`, diagnostics, record metadata, seal/open `shard.rs`), the remaining artifact-lifecycle gaps ranked, the artifact-identity/option changes above, and the M1–M4 sequence. The stale "DiskANN is a linear scan" sentences in the inspiration plan and DDL guide were corrected.

### Security

- **`glob` 13.0.7 → 14.0.7 in the JavaScript client (GHSA-qxr8-q827-836c, CVE-2026-137196, moderate).** Three `jest` packages ask for `glob ^13.0.6`, the range the advisory covers (`>= 13.0.5, <= 14.0.5`), and no 13.x release carries the patch, so an `overrides` entry pins `^14.0.6` and the lockfile is regenerated — which also collapses the nested `test-exclude` copy (`glob` 10.5.0) onto the same 14.0.7 and removes 19 now-unused transitive packages. `glob` 14 keeps the `sync` alias that `jest-config`, `@jest/reporters`, `jest-runtime` and `test-exclude` call, and the override applies to this project's install only, so the published `@sharpcoredb/client` graph is unchanged. Verified live: the advisory's 14-group `**/..` payload is now rejected on the ignore path exactly as on the pattern path (`RangeError: optimizationLevel 2: too many patterns from '**/..'`), where `glob` 13.0.7 accepted it after 6,7 s of CPU on this box; `npm ci` from the new lockfile, `tsc --noEmit`, `eslint`, `tsup` and the 16 client tests (plus `jest --coverage`, which exercises `test-exclude`) all pass. Closes Dependabot alert #645.
- **`ws` 8.22.2 → 8.23.1 and `cross-spawn` 7.0.6 → 7.1.2 in the same client (GHSA-37g9-w4hg-h9qr, high; GHSA-ghv9-86vm-4v8m, critical).** Both were found by `npm audit` while verifying the `glob` fix, and neither had a Dependabot alert yet (#645 was the only open one). `ws` is a **runtime** dependency — the client's WebSocket transport — and 8.0.0–8.22.2 grows its output buffers without bound on unsolicited pongs, so the declared floor moves to `^8.23.0` and a fresh `npm install` of `@sharpcoredb/client` can no longer pick a vulnerable copy. `cross-spawn` is development-only (via `eslint` and `jest` → `execa`) and moves inside its existing `^7.0.6`/`^7.0.3` ranges to 7.1.2, so the manifest does not change. `npm audit` now reports 0 vulnerabilities, and `ws` 8.23.1 completes a live loopback echo round-trip alongside the green `tsc --noEmit`, `eslint`, `tsup` and 16/16 client tests.

## [2.2.1] - 2026-11-30

> **`2.2.1`** is the quality release on the net11.0 / C# 15 line: four new test suites over previously
> untested public surfaces, six product defects found by them and fixed red→green (storage-provider
> read-your-writes and its durability flag, `PageBasedAdapter` persistence, single-file UPDATE statement
> atomicity, RTRIM/collation-aware key uniqueness, `HorizontalSum`, `DeserializeBatchDouble`), the plan-009
> owner decisions (D1=A composite keys, D2=A `COLLATE`), prepared-batch DELETE parity, parallel AES-GCM for
> the batch crypto path, `SingleFileDatabase : IMetadataProvider`, and 24 SonarCloud S3358 sites refactored.
> Validated across all 17 test projects: **4,968 tests / 0 failed / 1 skipped**; line coverage **49.00 %**
> (engine assembly 56.92 %); the mutation baseline re-measured (26.40 % on the `SqlFunctions` slice); the
> write-path gate **PASSED** (8/8 capability metrics `ok`, tolerance 1.50×).

### Added

- **Four test suites for public surfaces that had no test at all, and the coverage they buy.** `PageBasedAdapter` (the page-based engine's window onto a single-file database: insert/read/update/delete/batch/metrics/transactions/reopen — 0 % covered) and `CorruptionDetector` (all four validation modes, report shape, disposal — 0 % covered) are now pinned by `PageBasedAdapterTests` and `CorruptionDetectorTests`; `SimdHelperTests` drives every public SIMD primitive on a span shorter than a vector and on one longer than it (both branches plus the scalar tail), including the four batch deserializers' wire layouts; `SingleFileKeyMoveTests` pins owner decision D1=A on every UPDATE and DELETE path. Writing them found six defects, all fixed below. Line coverage of the shipped assemblies moves **47,89 % → 49,00 %** (`SharpCoreDB` **55,32 % → 56,92 %** — 30 766 of 62 791 lines covered, measured by `tools/measure-coverage.ps1` on the four CI suites); the per-assembly numbers and the tiered targets are in `docs/quality/SONAR_AND_COVERAGE.md`.
- **`COLLATE RTRIM` is honoured end to end, and key uniqueness follows the declared collation.** The DDL parsed and persisted `RTRIM` but the evaluator compared ordinally (a trailing-blank difference counted) and the key-tuple set always compared ordinal text, so a `NOCASE` key accepted `'aa'` and `'AA'` as distinct rows while `WHERE k = 'AA'` matched both. RTRIM now trims before comparing in WHERE, BETWEEN, ORDER BY and in the key set; `NOCASE` and `UNICODE` keys canonicalise with `ToUpperInvariant` / culture-upper; every key-column canonicalisation is one helper (`CanonicalKeyPart`). Pinned by `SingleFileCollationTests` (RTRIM WHERE survives reopen, RTRIM ORDER BY treats `'a '` and `'a'` equal) and `SingleFileKeyMoveTests` (`NoCaseKey_*`, `RTrimKey_*` — both red before).
- **`SingleFileDatabase` now implements `IMetadataProvider`, so the schema probe answers the same in both storage modes.** `db is IMetadataProvider` was true for a directory database and false for a `.scdb` file, even though the single-file database already answered `GetTables()` / `GetColumns()` (they come from `IDatabase`). The interface is now declared on the class (implicit implementation, the same shape `Database` uses), so metadata discovery works consistently. Pinned by `SingleFileMetadataParityTests`, which asserts the probe and column-for-column metadata equality across the two modes (red before the declaration). Plan: `specs/008-single-file-metadata-parity/`.
- **`ExecuteBatchPrepared` now accepts the canonical DELETE template, not only UPDATE.** `DELETE FROM <t> WHERE <key> = @param` is classified **once** for the whole batch (through the same `TryScanCanonicalDml` the raw SQL batch classifier uses) and each parameter set binds its already-typed key into `DeleteBatchStructured` — the same primary-key / hash-index / contiguous resolvers the SQL batch DELETE path runs — instead of re-scanning and re-parsing a raw statement per row. The UPDATE template and the method signature are unchanged, so no caller or interface breaks. A DELETE template whose WHERE value is a literal (not an `@parameter`), a non-canonical statement, or a parameter set missing the WHERE key throws `ArgumentException`; a null key is rejected by `DeleteBatchStructured`. Pinned by `ExecuteBatchPreparedTests` — `Delete_RemovesEveryParameterSet` (PK shape) and `Delete_OnIndexedColumn_ResolvesThroughHashIndex` (the benchmark's indexed-column shape) both failed before the change (**2 failures**) and pass after, plus `DeleteNonParameterTemplate_Throws` for the rejection. No storage, format, encryption or durability change: the branch runs inside the same `RunInBatchTransaction` every batch path uses.

### Changed

- **Dependency patch/minor bumps (dependabot, all green through the full matrix).** `Serilog` 4.4.0 → 4.4.1, `AngleSharp` 1.10.5 → 1.11.0, `HtmlSanitizer` 11.0.26 → 11.0.74, `KubernetesClient` 21.0.8 → 21.0.41 (AppHost), `linq2db` 6.5.1 → 6.6.0 (adapter suite 96/96), `System.Security.Cryptography.Pkcs` 10.0.14 → 10.0.15, `Microsoft.Data.SqlClient` 7.1.2 → **8.0.0** (consumed only by the Orchard Core example, not by any shipped package or CI project), `dotnet-stryker` tool 5.1.0 → 5.2.0, and the `component-detection` dependency-submission action 0.2.0 → 0.2.1.
- **At-rest batch UPDATE/DELETE now encrypt and decrypt their records across cores.** The contiguous fixed-width span is the engine's hot batch path, and on an encrypted table it paid one sequential AEAD open per record (row-locate) plus one sequential seal per overwritten record. Both loops are now `Parallel.For` above 64 records (below it the per-batch overhead exceeds the work), which is safe because `AesGcmEncryption` keeps one cipher per thread and derives every nonce from an `Interlocked` counter. The storage buffer's base-length cache is resolved inside its lock — it was outside, a latent race once the batch path calls it from parallel workers. Measured on the `--pk` arm, same-session A/B, at-rest tax vs the same run's plaintext arm: UPDATE **1,945× → 1,585× (−19 %)**, DELETE directionally better too; the diagnostics (`BulkContiguousParallelDecryptBatches` / `BulkContiguousParallelEncryptBatches`) prove the branch engaged, and the records are byte-identical (full-scan after reopen). No storage format, encryption-strength or durability change. Plan: `specs/006-parallel-record-encryption/`.

### Fixed

- **A batch that touched two or more files failed at commit with `Collection was modified`.** `TransactionBuffer.Flush()` drained its pending-write list while `Storage.WriteBytes()` re-entered the same buffer — every write is buffered while the transaction is open — so the enumeration threw as soon as a commit had two or more pending writes. The public shape that hit it: `ExecuteBatchSQL(["CREATE TABLE …", "INSERT …", "INSERT …"])`, because the schema file and the rows are separate writes (an insert-only batch passed, since it never buffers schema files). `Flush()` now clears `isInTransaction` before draining, so each drained write goes straight to disk — which is what committing means — and `BufferWrite()`'s auto-flush path re-begins the transaction immediately, so it is unaffected. Pinned by `BatchTransactionFlushTests` (red with that exact exception, green with the reopen assertion after). Found while adding the #532 patch-coverage test.
- **`SimdHelper.SequenceEqual` returned `false` for equal buffers on ARM, and the ARM vector width was under-reported.** The NEON path compared the whole `Vector64` that `AdvSimd.Arm64.MinAcross` returns against all-`0xFF`, but `MinAcross` writes its result into lane 0 only — so any equal pair of 16 bytes or more compared unequal on ARM (x64 used `MoveMask` and was correct). It now reads lane 0. `GetOptimalVectorSizeBytes` ignored `AdvSimd` entirely and reported **4** on ARM instead of the 128-bit 16, under-sizing callers that allocate by it. Both were found by the macOS CI runner — the first ARM host these paths ever ran on (`SimdHelperTests`).
- **The mutation-testing workflow's required `Aggregate` check failed on every pull request that carried no `mutation` label.** The aggregate job always ran, so with no slice executed it found no reports and threw "No results to aggregate". The job is now skipped when no slice ran (GitHub reports a skipped required check as success) and keeps its hard failure for the case it exists for — slices ran but their reports are missing; `run-mutation-matrix.ps1 -AggregateOnly` reports an empty run as "nothing to aggregate" with exit 0. Also new: **CI surfaces the failing test names as check-run annotations** when a suite fails, because a run's raw log needs an authenticated download — that is how the three ARM defects above were identified.
- **The batch deserializers meant different things on different CPUs, and the NEON ASCII encoder wrote past its output.** `SimdHelper.DeserializeBatchInt32`/`DeserializeBatchDouble` read a *flags-first* layout in their AVX2/SSE2 paths but a *flag-then-value* layout in their scalar tails, and `DeserializeBatchInt64` stepped a fixed 9 bytes per item in its blocks (a NULL kept eight reserved bytes) while its tail consumed only the flag — so the same buffer parsed differently on x64 and on the ARM macOS runner, and `DeserializeBatchDouble`'s vector path also ignored the null flags. All four readers now implement one layout on every platform (1 flag byte per item, then its value bytes; a NULL consumes only the flag; a truncated item stops the read), pinned by `SimdHelperTests` with a span wider than the old vector block and a NULL item. Separately, `EncodeAsciiToUtf8Simd`'s NEON path stored `narrowed.ToVector128Unsafe()` — 16 bytes with an undefined upper lane — where 8 belong, writing past the encoded output and past the caller's buffer when `destination.Length == source.Length`; it now stores exactly the eight narrowed bytes. Found by the macOS CI runner failing the first tests these NEON/AVX paths ever had (2.2.1's Linux/Windows runs were green).
- **Reading a block right after writing it returned zeros — and the checksum "self-heal" then overwrote the registry entry to match.** `SingleFileStorageProvider.WriteBlockAsync` only *queues* the bytes for the write-behind worker, and `ReadBlockAsync` read the file without draining the queue: a read issued in between saw the zero fill of an unwritten region, reported a checksum mismatch and repaired the *registry* checksum to the zeros, so the block was lost even to later reads. `ReadBlockAsync` now flushes pending writes before taking the I/O gate, and the pending-writes flag is cleared only when the queue is empty (a write enqueued during a flush used to be hidden from `HasPendingChanges`, which let `FlushAsync` early-return and leave it queued — a durability gap on close). Found by the first `PageBasedAdapter` test ever written (every insert failed with `Page full`); `PageBasedAdapterTests.Insert_ThenRead_RoundTripsTheRecord` and `Reopen_SeesThePersistedTableAndItsRecords` pin both halves.
- **`PageBasedAdapter.Dispose` never flushed the provider, so a reopen of the same file lost every page written through the adapter.** The adapter deliberately does not dispose the shared provider, but nothing pushed its still-queued page blocks and table metadata to the file; `Dispose` now calls `FlushAsync` (drains the queue, flushes the registry, fsyncs). Second half of the `Reopen_…` test above.
- **A rejected single-file `UPDATE` left the row altered.** All four UPDATE paths applied the new values and only then checked whether a moved primary key landed on another row, so the statement threw with the bad value already in the row cache (`UPDATE t SET id = 2 WHERE id = 1` left two rows with id 2). The check now runs on the prospective row **before** the first write, for every matched row — including two matched rows moving onto the same key — through one shared applier (`ApplyMatchedUpdates`). `UpdateByPrimaryKey` had no uniqueness check at all and now shares the same applier; `DELETE FROM t` without a WHERE clause clears the key set (it used to leave every key claimed, so re-inserting any of them failed). Pinned by `SingleFileKeyMoveTests` — 9 cases red before the fix.
- **`SimdHelper.HorizontalSum` answered wrong for spans of 4–7 elements.** The 128-bit path widened only the low two int32s of each four-element lane and skipped the upper two, so `[1,2,3,4,5]` summed to 8 instead of 15; the upper half is now widened and accumulated, with a scalar fallback when SSE4.1 is absent. Pinned by `SimdHelperTests.HorizontalSum_ScalarAndVectorPaths_SumTheSpan` (red before).
- **`SimdHelper.DeserializeBatchDouble` ignored its null flags.** The vector path stored the four doubles as-is ("assumes no nulls for performance"), so a null slot returned whatever bytes sat behind its flag; the flag block is now honoured (a zero flag writes `0.0`). Pinned by `SimdHelperTests.DeserializeBatchDouble_ReadsTheFlagBlockThenTheValues`, which reserves `9.0` behind a null flag (red before).
- **Two single-file databases whose tables shared a name but not a shape corrupted each other's batch INSERTs.** The single-file batch path kept a **static** prepared-INSERT cache keyed by the table *name* only, so once one database's `docs (id, body)` shape filled it, a valid `INSERT INTO docs (name, age)` on another database was mapped through that foreign column list and failed with `Column 'name' cannot be NULL` (or silently misplaced values). The key now carries the table's column signature (name + ordered columns + their types), and the cache is bounded (256 shapes). Pinned by `SingleFileBatchSchemaIsolationTests`, which fails with exactly that message when the name-only key is restored. Found by the wider suite: two single-file tests using `docs` with different columns ran in parallel.
- **Two stale documentation claims told callers that single-file Zstandard compression does not work.** `BlockCompressionMode.Zstd` said "on this runtime, using this mode will throw NotSupportedException" (it has worked since the .NET 11 in-box `System.IO.Compression.ZstandardStream` landed), and `BlockFlags.Compressed` said "reserved, always 0 for .scdb" (it is set on every compressed block). Both corrected, and the missing end-to-end proof added: `SingleFileCompressionTests` writes a Zstd-compressed `.scdb`, round-trips 200 rows after reopen, updates a row, and asserts that opening the file with the wrong mode throws the actionable `BlockCompression = Zstd` message; an encrypted variant pins the compress-then-encrypt ordering. The file header already records the mode, so a mismatch fails fast instead of returning garbled rows.
- **Single-file storage now honours a column's declared `COLLATE`.** `CREATE TABLE t (name TEXT COLLATE NOCASE)` behaved as BINARY on `.scdb` storage: the DDL parser never read the clause, the column entry had nowhere to keep it, and the evaluator/ordering had no collation support. The collation is now parsed, persisted in free bits 8–11 of the column entry's flags (a file written before decodes to BINARY — its behaviour), reloaded on reopen, honoured by the WHERE evaluator (`=`, ranges, BETWEEN; the ordinal fast path is bypassed for such a column) and by ORDER BY. Directory storage already honoured it. Plan: `specs/009-owner-decisions/` D2.
- **Single-file storage enforces PRIMARY KEY uniqueness for tables it creates, and models composite keys.** A duplicate insert (or an UPDATE moving a key onto an existing row) went through on `.scdb` storage, and `PRIMARY KEY (a, b)` was rejected as unsupported. Every key column is now parsed and persisted, a free flag bit marks the file as key-modelled, and the key tuple's uniqueness is enforced on INSERT, multi-row INSERT and every UPDATE path. Files written before the marker stay unenforced — their key columns were never recorded, so enforcing there could reject legitimate rows. `PrimaryKeyIndex` (the storage key) is still the last key column. Plan: `specs/009-owner-decisions/` D1.
- **A too-large number in a batch INSERT was stored as 0, and the `UseSqliteIntegerAffinity` advice did not work on single-file storage.** The batch literal path (`PreparedInsertStatement.ParseValueFast`) silently coerced an out-of-range `INTEGER`/`BIGINT` to 0 — a value the caller never wrote — while the single-statement path threw an actionable message; the batch path now throws the same message and keeps the lenient 0 only for non-numeric text. Separately, the single-file DDL hardcoded the integer-affinity opt-in off, so the message's advice ("set `DatabaseConfig.UseSqliteIntegerAffinity = true`") had no effect there; it now reads the config. `IntegerAffinityTests` (3 cases). Plan: `specs/009-owner-decisions/` D3.

- **`Database.Flush()` no longer re-serializes every table's metadata on a data-only flush (issue #532).** `Flush()` used to call `SaveMetadata()` unconditionally, so any caller that flushed per operation (a durable queue write, a log append, a move or a delete) paid a full `TableMetadataDto` build + JSON serialization + `meta.dat` rewrite on every row — measured by the reporter at **1,368 vs 2,271 ops/sec** (`IDatabase.Flush()` vs `ITable.Flush()`) on NTFS (~1.45 ms of metadata work per operation) and **184 vs 2,127 ops/sec** on ReFS (~24.8 ms). The fix introduces a dedicated schema-dirty signal (`_schemaDirty`) — separate from the existing `_metadataDirty`, which tracks pending **data** writes for SELECT visibility and is set by every INSERT/UPDATE/DELETE — and calls `SaveMetadata()` from `Flush()` only when the schema actually changed. The DDL path already persists the schema eagerly through `ForceSave()` (and the batch dispatcher and `Dispose` save it directly), so a data-only flush now skips the metadata work while the data flush (WAL batch buffer, tables, storage provider, storage engine) and its durability are unchanged. Pinned by `DatabaseFlushMetadataTests` (4 cases; 2 failed before the fix — `MetadataSaveCount` 1→2 on one flush and 1→21 over 20 flushes — and the reopen round-trips guard that schema and data still survive).

## [2.2.0] - 2026-11-28

> **`2.2.0`** was cut from this line's `HEAD` on 2026-11-28. The .NET 11 dependency majors (EF Core / ASP.NET
> Core / Extensions 11.0.0, Aspire.Hosting 17.0.0, MailKit/MimeKit 5.0.0, Serilog 11.0.0), EF Core 11
> compatibility for the provider, and **option 2 of issue #525** (unquoted `UPDATE … SET` / `INSERT … VALUES`
> values are evaluated as expressions). Validated across all 17 test projects: 4,886 tests / 0 failed / 6 skipped.

### Added

- **linq2db adapter: `TransactionAsync((context, token) => …)`**, an overload that hands the action the `FunctionalLinq2DbContext` and the cancellation token, so the work inside is visibly bound to the transaction's connection. The original `TransactionAsync(() => …)` delegates to it.
- **linq2db adapter: `InsertBatchAsync(entities, BulkCopyOptions)`** takes the caller's linq2db bulk-copy options (batch size, parameters, row-copied notifications) instead of a fixed `MaxBatchSize = 1000`. `BulkCopyType.ProviderSpecific` is mapped to `MultipleRows`, because the provider-specific path needs a native SQLite connection the adapter never has; the caller's options instance is not modified.
- **linq2db adapter: `AddSharpCoreDBLinq2Db` also registers `FunctionalLinq2DbContext`**, with the same lifetime and over the scope's own connection. A registration the caller already made is kept (`TryAdd`). Previously every caller wired the context by hand — often as a singleton over one shared connection.

### Changed

- **`DatabaseConfig.EnableAtRestRecordEncryption` now defaults to `true` (it defaulted to `false` up to 2.0.0.x) — documented as a behaviour *and* performance change (issue #531).** Beyond the write/scan costs already recorded (~1.11× CREATE/INSERT, one whole-file decrypt per full scan), every **point read** now decrypts the record envelope, measured at **≈1.66×** (≈40% of read throughput) on a store whose payloads the caller already seals itself, and the record key/area/timestamps are no longer plaintext in the data file. The secure default is deliberate (the constitution requires encryption at rest), so this is a documentation and expectation fix, not a flip back; `NoEncryptMode = true` remains the documented raw-speed opt-out. The property docs now also state how this interacts with `EnableBatchEncryption` (a different layer — it makes the bulk write cheaper but does not remove the point-read cost) and record the flip so an upgrade is not mistaken for a regression.
- **Unquoted values in `UPDATE … SET` and `INSERT … VALUES` are now evaluated as expressions, the way SQLite evaluates them (option 2 of issue #525).** An `INSERT … VALUES (…, 2 * 3, …)` into a `TEXT` column stored the four characters `2 * 3` and into an `INTEGER` column failed with *"Invalid value '2 * 3'"*; a function call such as `upper('abc')` was stored as its own text. Both lists now evaluate a value that parses as an expression — constant arithmetic, a function of literals, a comparison — while a bare word that names no column (`SET status = active`) keeps the lenient literal reading, which is where SQLite itself raises *"no such column"*. One deliberate exception is kept: an unquoted date in a `DATETIME` column stays a date, because a typed column cannot hold the integer `2008` that SQLite's `2024-01-15` arithmetic would store. The `ExecuteBatchSQL` INSERT fast path reads through a second parser (`PreparedInsertStatement.ParseValuesToArray`) and follows the same rule, so a batched insert and a plain one agree. Pinned by `ValuesExpressionSqliteCompatTests` (20 cases; 10 failed before) and a **511-case differential matrix** (`ValuesExpressionMatrixTests`) that asserts every expression stores exactly what its equivalent literal stores — across integer/bigint/real/decimal/text/boolean columns × columnar/page-based/single-file storage × INSERT/UPDATE/batch. The matrix also exposed and fixed two parse inconsistencies: `ParseInsertValues` did not track parenthesis depth, so a multi-argument call such as `substr('abcdef', 2, 3)` in a VALUES tuple was split at its own commas — it is now one value, as in SQLite; and the batch `ParseValueFast` reads a numeric boolean the way `ParseValue` does (any non-zero number is true), so the batch and single-statement INSERT paths agree. Full run before release: **4886 tests / 0 failed / 6 skipped** across all 17 test projects.
- **linq2db adapter: the package depends on `Microsoft.Data.Sqlite.Core` instead of the `Microsoft.Data.Sqlite` metapackage.** linq2db's SQLite dialect only reflects over the managed Microsoft.Data.Sqlite types when it builds its provider; every command runs on a `SharpCoreDBConnection`. The metapackage also pulled in `SQLitePCLRaw.bundle_e_sqlite3` — the native SQLite library for 29 runtime identifiers (66 MB in the package cache) — into every consumer, for nothing. Verified with a clean build of the adapter's test suite on `Microsoft.Data.Sqlite.Core`: no `e_sqlite3` binary in the output, and all 91 tests pass. `Directory.Packages.props` gains a `Microsoft.Data.Sqlite.Core` entry at the same 10.0.14 as `Microsoft.Data.Sqlite`.
- **linq2db adapter: cancellation always surfaces as `OperationCanceledException`.** The adapter's error contract is now written down and uniform: methods returning `Option`/`Seq` throw on a failure, methods returning `Fin` capture it as `Fail`, and cancellation throws whether the token was cancelled before the call or during it. Up to 2.1.4 every `Fin` method caught everything, so a token cancelled before the call threw but one cancelled during the call came back as a `Fail`. The seven copies of that try/catch are now one helper.
- **linq2db adapter: package text.** The README no longer carries a stale `v1.9.5` version line or a pinned `--version 2.0.0.0` install, and neither it nor the package description claims "zero-dependency" or Native AOT, which were never verified (the `aot` package tag is removed). The README now documents the error/cancellation/transaction contract and the batch options. No version or release-notes metadata changed.

- **Coverage measures the linq2db adapter suite.** `tools/measure-coverage.ps1` defaults to the four suites CI runs; `SharpCoreDB.Functional.Linq2DB.Tests` was left out, so the adapter assembly never entered the coverage figure.
- **Removed dead code.** `SqlParser.EvaluateScalarFunction` / `EvaluateFunctionCall` (no caller — the live evaluators are the AST executor's and `SqlScalarExpression`), and `Database.GetOrCompileWhereClause` / `ClearWhereClauseCache` / `LruCache`, which served only the `ExecuteQueryFast` predicate path replaced below.

### Deprecated

- **`SharpCoreDBMappingSchema.ConfigureCustomMapping`** (linq2db adapter) is `[Obsolete]`: it changed the
  process-wide `Instance` that every connection shares. Register converters on your own `MappingSchema` and add it
  with `DataOptions.UseAdditionalMappingSchema` — since this release the adapter keeps a caller's schema and gives it
  priority (see *Fixed*).

### Fixed

- **`Microsoft.EntityFrameworkCore.InMemory` was left at 10.0.14 while EF Core moved to 11.0.0, so `SharpCoreDB.Functional.EntityFrameworkCore` threw `TypeLoadException: TranslateFullJoin … does not have an implementation` at runtime.** The in-memory provider now moves to 11.0.0 with the rest of the EF Core group; the adapter suite passes **3 / 3** on EF Core 11.0.0. (That test project is not in `SharpCoreDB.CI.slnf`, which is why CI did not surface it; found by running all 17 test projects before a release.)
- **Entity Framework Core 11 compatibility: the `SharpCoreDBTypeMappingSource` overrides returned the old `CoreTypeMapping?` type.** EF Core 11 changed `RelationalTypeMappingSource.FindMapping(IProperty)` and `FindMapping(IElementType)` to return `RelationalTypeMapping`, so the two overrides failed to compile against `Microsoft.EntityFrameworkCore` 11.0.0 (`CS0508`). Both now match the new signatures and `SharpCoreDB.CI.slnf` builds with 0 errors on EF Core 11.0.0; pinned by the EF Core suite (**116 / 0**). This release also moves the Microsoft.* dependency group to 11.0.0 (EF Core, ASP.NET Core, Extensions), `Aspire.Hosting` to 17.0.0, MailKit/MimeKit to 5.0.0 and Serilog to 11.0.0.
- **`ExecuteBatchSQL` reordered a mixed batch, so `[DELETE …, INSERT …]` lost the row it had just inserted.** The dispatcher classifies a batch into INSERT / UPDATE / DELETE buckets and runs the buckets in a fixed order (inserts, then updates, then deletes) — a pure win for a homogeneous batch, and a behaviour change for a mixed one, because SQLite applies a batch's statements in the order it was given. Measured on a two-statement batch of exactly the shape `SharpCoreDbProjectionCheckpointStore.SaveCheckpointAsync` uses: `DELETE FROM t WHERE k = 'a'` followed by `INSERT INTO t VALUES ('a', 20)` left the table **empty** (the INSERT ran first and the DELETE removed it), while the same two statements issued one at a time left the single row `seq = 20`. Through the store the symptom is worse than an empty table: overwriting an existing checkpoint kept returning the **old** sequence, so a projection would re-process events from a checkpoint that never advanced. The fix keeps the grouped fast path for a homogeneous batch — all INSERTs, all UPDATEs or all DELETEs, which is what the bulk-insert benchmarks use — and applies a mixed batch statement by statement in the caller's order, on both the sync and the async dispatcher (they share the classifier, so they now share the ordering contract). Pinned by `tests/SharpCoreDB.Tests/BatchStatementOrderTests.cs` (5 cases: delete-then-insert, insert-then-delete, update-then-delete, all-inserts fast path, and the async twin; 2 of them fail with the guard disabled) and by `SharpCoreDbProjectionCheckpointStoreBehaviorTests.SaveCheckpointAsync_WhenCalledTwice_KeepsLatestSequence` at the store layer. Core suite 2270/2270, projections suite 44/44. Found by mutation testing: the store's overwrite path had one test asserting only `GlobalSequence`, so a green suite covered a batch application that deleted the checkpoint it was writing.
- **linq2db adapter: `FunctionalLinq2DbContext.GetByIdAsync` ignored its keys and returned the first row of the table.** The method ran `GetTable<T>().Take(1)` and never read `keyValues`, so `GetByIdAsync<Row>([2])` and `GetByIdAsync<Row>([999])` both answered with row 1 — a lookup for one user could hand back another — and it caught every exception into `None`, so a failing query read as "not found". It now reads the entity's mapped primary key from the mapping schema (`GetEntityDescriptor`, columns ordered by `PrimaryKeyOrder`), builds `row.Key1 == k1 && …` with the values bound as parameters (one cached query per entity type, not per key), converts a value of another numeric type to the member's type (`[3]` for a `long` key), and throws `ArgumentException` on a key-count mismatch or an unconvertible value and `InvalidOperationException` when the entity has no mapped key; query errors propagate as they do from `FindOneAsync`. Pinned by `GetByIdAsyncTests` (9 cases, all red before — including composite keys — and green after).
- **linq2db adapter: every DI scope shared one ADO.NET connection, the `Action<DataOptions>` registration could not work, and a caller's mapping schema was discarded.** Three defects in how the adapter builds `DataOptions`, each reproduced before the fix: (1) `CreateOptions`/`UseSharpCoreDB` captured one live `SharpCoreDBConnection`, so `AddSharpCoreDBLinq2Db(connectionString)` gave every scope — every web request — the *same* connection and its transaction state for the application's lifetime, and nothing disposed it (linq2db only disposes a connection it created); the options now carry a connection **factory**, so each `SharpCoreDBDataConnection` opens and disposes its own connection, sharing the database through `SharpCoreDBInstancePool`. (2) `AddSharpCoreDBLinq2Db(Action<DataOptions>)` discarded what the callback built — `DataOptions` is immutable — and resolving the connection threw *"Configuration string is not provided"*; the overload now takes `Func<DataOptions, DataOptions>` (an expression lambda such as `o => o.UseSharpCoreDB(cs)` compiles unchanged). (3) The `DataOptions` constructor and `UseSharpCoreDB` applied the SharpCoreDB schema with `UseMappingSchema`, which linq2db documents as *"replaces all previous registrations"*: a fluent mapping of an entity to `custom_table` silently queried `[Entity]`. The SharpCoreDB schema is now combined with the caller's, once, with the caller's schema first so its converters win. Pinned by `DependencyInjectionTests` (5 cases) and the first four `MappingSchemaTests`, all red before and green after; the adapter README gains a *Dependency injection, connections and mapping schemas* section.
- **Values rendered into SQL text were formatted with the current culture — a date stored under th-TH read back as year 1483, and a `DateTimeOffset` was stored as `'1/1/2026 12:30:15 PM +10:00'`.** Found through the linq2db adapter and fixed at both layers. In the adapter's `SharpCoreDBMappingSchema`, stored dates were parsed with `DateTime.Parse(str)`: under a Buddhist-calendar culture (th-TH) `2026-01-01` read back as 1483, and a round-trip `…Z` string came back as local time; dates are now parsed with the invariant culture and `RoundtripKind`, and `Guid → string` uses the same hyphenated `D` form as the Guid parameter (it used `N`, which never matched a stored value). In the engine, the four copies of the value-to-SQL-literal switch — `ParameterBinder.FormatParameter` (the ADO.NET binder), `CompiledQueryExecutor.FormatParameterValue`, `SqlFunctions.Quote` and `Table.FormatValue` — formatted dates with the current culture's calendar (th-TH stored 2026 as 2569), rendered `DateTimeOffset`/`DateOnly`/`TimeOnly` through their culture-dependent `ToString()` (without milliseconds), three of them dropped a `DateTime`'s milliseconds, sv-SE wrote a negative integer with U+2212 instead of `-`, and `Table.FormatValue` wrote a `double` as `1,5` under a comma-decimal culture. All four now go through one `SqlLiteralFormatter`: SQLite's canonical `yyyy-MM-dd HH:mm:ss.fff` (plus `±HH:MM` for an offset), invariant numbers. Pinned by `SqlLiteralCultureTests` (72 cases across en-US, th-TH, sv-SE and de-DE and all four formatters; 54 failed before, 72 pass after) and the date cases in `MappingSchemaTests`. Suites: core **2237 / 0 failed**, VectorSearch 255 / 0, EF Core 116 / 0, linq2DB 71 / 0, regression canaries 51 / 0; `SharpCoreDB.CI.slnf` builds with 0 errors.
- **A scalar function applied to a column was never evaluated, so every DateTime filter written through linq2db matched no row.** Only a SELECT without FROM evaluated functions. Over a table, the single-table SELECT path returned the scanned row unchanged when the list held an expression — `SELECT upper(name) FROM t` handed an ordinal-based reader the row's first column (its `id`) — and every WHERE evaluator read the left operand as a column name, so `strftime('%Y', at) = '2026'`, `length(name) = 4` and `upper(name) = 'X'` matched nothing. linq2db's SQLite dialect wraps every `DateTime` comparison in `strftime('%Y-%m-%d %H:%M:%f', …)` (and `.Year` in `CAST(strftime('%Y', …) AS int)`), so `Where(x => x.At == d)`, `x.At > d`, `x.At.Year == 2026`, `x.Name.ToUpper() == …` and `x.Name.Length == …` all returned no rows, and an UPDATE or DELETE with such a WHERE silently changed nothing. The cause was in five places, all fixed: the directory-mode evaluator (`Table.EvaluateWhere`), the single-file evaluator (`SingleFileTable.EvaluateSingleCondition`, whose compiled fast path also "compiled" `strftime('%Y', at) = …` into a lookup of a column literally named `strftime('%Y', at)`), the UPDATE/DELETE/parallel-scan evaluator (`SqlParser.EvaluateJoinWhere`, which split a function call apart at its spaces), the single-table SELECT list (`ApplySelectListToRows`), and the AST executor, which mapped a function operand in WHERE to NULL and did not know the date functions. They now share one evaluator, `SqlScalarExpression` — literals, column references, SQLite's scalar string/numeric functions, `CAST`, `||` and arithmetic — and one implementation of SQLite's date and time functions, `SqlDateTimeFunctions` (`date`, `time`, `datetime`, `julianday`, `unixepoch`, `strftime` over values, with SQLite's modifiers, its month-overflow rule, `±HH:MM` handling and NULL for an invalid date). A SELECT without FROM uses the same code, which adds `date`, `time` and `datetime` there and replaces its own text-based copies of the other three. A condition is only taken by the shared evaluator when one of its operands is computed, so plain `column op literal` conditions keep their existing evaluators, collations and fast paths. Pinned by `ScalarFunctionOverColumnTests` (51 cases on directory and single-file storage — SELECT list, WHERE with AND/OR/LIKE/IS NULL/CAST, COUNT(\*), UPDATE, DELETE, the AST path and SELECT without FROM; 48 failed before) and the linq2db adapter's `DateAndStringFilterTests` (9 LINQ shapes run end to end, including a date-filtered `DeleteWhereAsync`; 9 of 9 failed against the previous engine). Suites: core **2288 / 0 failed**, VectorSearch 255 / 0, EF Core 116 / 0, linq2DB 80 / 0, regression canaries 51 / 0. Not covered: `ORDER BY` an expression and the `ExecuteQueryStruct` path, which reads rows by ordinal rather than by name.

- **linq2db adapter: `TransactionAsync` replaced the action's error with "The operation was canceled".** It rolled back with the caller's token; once that token was cancelled the rollback itself threw, and the outer catch returned that exception instead of the action's. The rollback now runs with `CancellationToken.None`. Pinned by `FunctionalContextContractTests.TransactionAsync_WhenActionThrowsAfterTokenIsCancelled_ReportsTheActionsError`, red before and green after, with `TransactionAsync_WhenCancelledDuringTheAction_ThrowsOperationCanceled` for the cancellation contract above.
- **linq2db adapter: `InsertBatchAsync` cast its row count from `long` to `int`**, so a count above `int.MaxValue` came back as a wrapped negative number. It is now a `Fail` carrying an `OverflowException` (`ToRowCount`, unit-tested on both sides of the limit).
- **linq2db adapter: smaller defects.** `FindOneAsync` read one row into a list (`Take(1).ToListAsync()`) and now calls linq2db's `FirstOrDefaultAsync` explicitly, which avoids the BCL `AsyncEnumerable` ambiguity that led to the workaround; `QueryAsync`/`GetAllAsync` read rows into a list that `toSeq` then copied, and now read straight into the array the `Seq` wraps; `SharpCoreDBDataProvider.cs` is renamed after the type it holds (`SharpCoreDBProviderExtensions.cs`) and loses its unused usings; the test fixture no longer retries deletion of SQLite `-wal`/`-shm` files that the adapter stopped producing in 2.1.3. Suites: core 2288 / 0 failed, VectorSearch 255 / 0, EF Core 116 / 0, linq2DB **91 / 0**, regression canaries 51 / 0.

- **ORDER BY on the single-table SELECT path read only its first token.** A second key was ignored — `ORDER BY grp, name` came back unsorted, which is what linq2db emits for `OrderBy(…).ThenBy(…)` and EF Core for composite orderings — an expression or alias key (`ORDER BY length(name)`, `ORDER BY u`) left the rows unsorted, a qualified key (`[x].[name]`) matched no row value, and a single text column was ordered with the machine's culture (case-insensitively under en-US) instead of SQLite's BINARY collation. A new `SqlOrderBy` reads the whole list — every key with its own direction, expressions through `SqlScalarExpression`, result-column aliases and ordinals, `COLLATE`, `NULLS FIRST|LAST` — and sorts stably with SQLite's rules (NULLs first ascending, BINARY unless the key or the column's declared collation says otherwise) before OFFSET/LIMIT. A list it cannot read (`vec_distance_*`, which keeps its vector-index route) keeps the previous handling. Pinned by `SingleTableOrderByTests` (directory + single-file) and the adapter's `OrderingTests`.
- **`LIMIT n OFFSET m` and `LIMIT m, n` threw "Invalid LIMIT clause"; `LIMIT 0` returned every row.** `ParseLimitClause` accepted only `LIMIT n`, so every linq2db `Skip()`/`Take()` failed on the single-table path; a negative count now means no limit (linq2db writes `LIMIT -1 OFFSET m` for `Skip` alone) and `LIMIT 0` returns no rows, as in SQLite.
- **`Database.ExecuteQueryFast` with a WHERE returned no rows — or all of them.** It keyed each row's values `col0`, `col1`, … before evaluating the WHERE, so a condition naming a column matched nothing (`grp = 2` → 0 rows), and a condition its compiled predicate could not parse fell back to "accept every row" (`length(name) = 3` → the whole table). It now evaluates by column name with the table's own WHERE evaluator — the one `ExecuteQuery` uses. The public `SqlParserPerformanceOptimizations.CompileWhereClause` no longer accepts a row it cannot evaluate: a computed operand or an unparseable condition goes to the shared evaluator. Pinned by `ExecuteQueryFastWhereTests`.
- **Single-file storage did not enforce NOT NULL.** Its INSERT paths only applied defaults, so a NULL went into a NOT NULL column in any session, and its constructor reset the NOT NULL and AUTOINCREMENT flags it had just copied. INSERT, batch INSERT and UPDATE now reject the NULL (UPDATE only when a row matches, as in SQLite), and a single-file multi-row INSERT takes the batch path, which validates every row before keeping any — one failing row used to leave the rows before it in place. Pinned by `ColumnNotNullConstraintTests` and `PrimaryKeyUniquenessTests.MultiRowInsert_WithANotNullViolation_KeepsNoRow`.
- **Two text values compared as numbers in the shared expression evaluator** (from the scalar-function fix above): `substr(at, 6, 2) = '1'` matched `'01'`. Text is now read as a number only against an actual number, as SQLite's affinity rules do.
- **`SqlFunctions.EvaluateFunction` answered SQLite's date functions only for a `DateTime` argument** (`STRFTIME`, `DATE`; anything else was NULL) and threw for `TIME`, `DATETIME`, `JULIANDAY`, `UNIXEPOCH`. They now go through `SqlDateTimeFunctions` with SQLite's argument order and format language; the legacy `(DateTime, .NET format)` shape keeps its behaviour. `SqlFunctions.StrFTime` formatted with the current culture (th-TH printed 2026 as 2569) and is now invariant. Pinned by `SqlFunctionsDateFamilyTests`.
- **Recorded, not fixed (`docs/sharpcoredb-known-issues.md` §8–§11):** an UPDATE that moves a primary key onto an existing key loses a row on directory storage and duplicates it on single-file storage; a column-level `UNIQUE` is enforced on neither mode; single-file storage ignores a declared `COLLATE`; and single-file storage enforces no PRIMARY KEY uniqueness, which cannot be switched on safely until composite keys are modelled — EF Core declares one inline `PRIMARY KEY` per key column and both modes keep only the last. Turning single-file enforcement on was tried and backed out: `CompleteExampleIntegrationTests.CompositeKey_*` showed existing EF Core databases would reject legitimate inserts. §8 and §9 need the write-path performance gate; §10 and §11 need an owner decision on the column-entry format. Suites: core **2360 / 0 failed (5 skipped: the documented single-file cases)**, VectorSearch 255 / 0, EF Core 116 / 0, linq2DB **96 / 0**, regression canaries 51 / 0.

- **An UPDATE that moved a PRIMARY KEY onto an existing key lost a row (directory storage).** `UPDATE t SET id = 1 WHERE id = 3` with a row 1 present was accepted: the primary-key index was re-pointed at the moved row and the original row 1 became unreachable. Every UPDATE path — `Table.UpdateAffectedCount` (SQL UPDATE), `UpdateMultipleCore` (`ExecuteBatchSQL`, the structured batch API) and `UpdateByPrimaryKey` — now validates new key values before any row is written, counting what earlier operations of a batch claim and release; a SET of the key matching more than one row is rejected too. The check starts with a test that allocates nothing and returns at once for an UPDATE that does not touch a key. Pinned by `PrimaryKeyUpdateTests` (columnar and page-based, in the session and after a reopen). Known issue §8; its single-file half stays with §11.
- **A UNIQUE constraint was never enforced; a UNIQUE index only partly.** A column declared `UNIQUE` (or `UNIQUE (col)`) accepted duplicates on every storage mode: the INSERT-time check was a stub. A UNIQUE *index* was checked only by a single-row INSERT into a columnar table — not on page-based tables, not by a multi-row INSERT, not by an UPDATE — and rejected a second NULL as a duplicate. A single-column UNIQUE now gets an automatic unique hash index on directory storage, as SQLite's `sqlite_autoindex_…` (registered at CREATE TABLE and on every open, so existing tables are covered; rows stored earlier never block an open). One validator covers INSERT, both batch critical sections and every UPDATE path; NULLs never conflict; and a table with a unique index keeps the batched — atomic — multi-row INSERT, which it used to give up for a per-row loop that left earlier rows behind. Pinned by `UniqueConstraintTests` (columnar, page-based) and `MultiRowInsertBatchingTests.CanUseBatchedInsert_IsTrue_WithUniqueSecondaryIndex_BecauseTheBatchCoreEnforcesIt`, which replaces the test that pinned the old per-row fallback. Known issue §9. Still open: single-file storage, whose persisted `ColumnFlags.Unique` is also written for every inline PRIMARY KEY column, so a reopened file cannot tell a declared UNIQUE from an EF Core composite key's column (the format decision of §10/§11; enforcing it was tried and backed out when `CompleteExampleIntegrationTests.CompositeKey_*` failed); and a composite `UNIQUE (a, b)` on INSERT. Suites: core **2392 / 0 failed (6 skipped: documented single-file cases)**, VectorSearch 255 / 0, EF Core 116 / 0, linq2DB 96 / 0, regression canaries 51 / 0; write-path gate: GATE PASSED on a NOISY box (WSearch and Defender need elevation), every metric ok, worst best-of-reps ratio 1.22x on raw UPDATE against a 1.50x limit while its median ratio was 0.60x (faster).

- **Composite keys and multi-column UNIQUE constraints (directory storage).** A table-level `PRIMARY KEY (a, b)` was read as a column called `PRIMARY` — with `CONSTRAINT pk PRIMARY KEY (a, b)`, a column called `CONSTRAINT` — that became the primary key: always NULL, so the table held one row and every further INSERT was a key violation. `PRIMARY KEY` written on several columns, as EF Core's `EnsureCreated` declares a composite key, made the last column the whole key, so rows sharing it were refused. And a multi-column `UNIQUE (a, b)` was never checked. A composite key is now enforced as SQLite enforces it in a rowid table: a UNIQUE constraint over all its columns (the row id stays the storage key), checked on INSERT, multi-row INSERT and every UPDATE path, with a hash index on the constraint's first column narrowing the check. NULLs never conflict. `PRIMARY KEY (id)` on one column makes that column the key. A directory table created before keeps the key it was created with; re-create it to drop the false violations. Pinned by `CompositeKeyTests`. Known issues §9 and §11 (single-file storage is unchanged: owner decision).
- **`ExecuteBatchSQL` executed some UPDATEs as DELETEs.** When the batch UPDATE fast path declined a statement — a quoted SET column such as `SET "n" = 5`, which linq2db and EF Core write — the DELETE classifier tried next accepted the canonical UPDATE shape and ran it as `DELETE … WHERE <col> = <literal>`: the batch deleted the rows it was asked to update (columnar and page-based, durable after reopen). A statement the scanner reads as an UPDATE is never a DELETE now, and the reverse. Pinned by `BatchUpdateClassificationTests`.
- **An UPDATE's SET value can be an expression.** Every SET value was parsed as a literal of the column's type: `SET n = n + 5` failed with "Invalid value 'n + 5'", and `SET label = name` on a TEXT column stored the four letters `name`. A value that reads a column of the table or calls a function is computed per row from the row as it was before the statement (so `SET a = b, b = a` swaps), on directory and single-file storage and through `ExecuteBatchSQL`; constant arithmetic keeps its literal reading and is evaluated only when that fails (`SET n = 2 * 3`). Pinned by `UpdateSetExpressionTests`.
- **A multi-row UPDATE that failed part-way kept the rows before the failure.** NOT NULL and CHECK were checked row by row as rows were written, so `UPDATE t SET n = 2 WHERE id > 0` failing a CHECK on its second row kept the first row changed. Every matched row is validated before the first is written now (SQLite's statement atomicity); the NOT NULL check reads through the SET list without allocating, and only a table with CHECK constraints builds the updated row. Pinned by `UpdateSetExpressionTests.Update_LiteralFailingAColumnCheckOnALaterRow_LeavesEveryRowUnchanged`.
- **An UPDATE without WHERE threw "Invalid UPDATE syntax"**, and a SET literal containing the word `where` was cut at it. SQLite's `UPDATE t SET n = 0` changes every row; the SET list and WHERE clause are now split at the first WHERE outside quotes and parentheses.
- **Table-level CHECK constraints rejected every row.** A table-level `CHECK (lo <= hi)` was stored with its keyword, failed to evaluate and so failed every INSERT. CHECK constraints are now evaluated with SQLite's semantics: a NULL result passes (`CHECK (price > 0)` accepts a row without a price — it failed before), `<>` is an operator, and functions and expressions work; syntax that evaluator does not cover keeps the previous evaluator. Pinned by `TableCheckConstraintTests`.
- **ORDER BY on JOIN and subquery queries.** The JOIN path read only the first token of the first ORDER BY key — `ORDER BY LENGTH(p.name) DESC` sorted by nothing, `ORDER BY c.score * -1` sorted ascending by score — and ignored OFFSET; LIMIT 0 returned every row. The AST path (derived tables, IN-subqueries) read each key as a bare name, so `ORDER BY UPPER(name)` left "(name)" unparsed and sorted nothing, and its subquery executor read the first key only. Both now read the whole list — every key with its direction, expression keys — the JOIN path through the single-table path's `SqlOrderBy`, and the JOIN path honours `LIMIT n OFFSET m` and `LIMIT m, n`. Pinned by `JoinAndSubqueryOrderByTests`. Suites: core **2449/0 failed (6 skipped)**, VectorSearch 255/0, EF Core 116/0, linq2DB 96/0, regression canaries 51/0; write-path gate: GATE PASSED (worst best-of-reps ratio 1.24× on raw UPDATE, limit 1.50×).

## [2.1.4] - 2026-11-13

> The issue #497 follow-up: a quoted identifier in `CREATE TABLE` is catalogued without its quoting, so a schema
> generated by a query builder (linq2db, EF Core, FluentMigrator) can insert into the table it just created, on
> either storage layout — the case the 2.1.3 adapter fix alone did not cover. No API breaks. This is also the
> release where NuGet publishing moved to trusted publishing, and the reporter's own reproduction was re-run
> against the published packages before the issue was closed.

### Fixed

- **Quoted identifiers in `CREATE TABLE` were catalogued with their quoting, so every later statement missed the table or the columns.** linq2db's SQLite dialect, EF Core and most generators quote every identifier — `CREATE TABLE [notes] ([id] INTEGER, [body] TEXT)` — and the DDL parser took both name tokens verbatim: the table was keyed as `[notes]` and the columns as `[id]`/`[body]`. The INSERT path resolves identifiers through `SqlIdentifierScanner.IdentifierText`, so on a directory-mode database (`Data Source=probe.db`, i.e. without the `.scdb` extension that selects single-file storage) the table lookup threw `Table notes does not exist`, and once the name resolved the column lookup threw `ArgumentOutOfRangeException` from `table.ColumnTypes[IndexOf("id") == -1]`. Both sites now read the name as one identifier token (`ReadCreateTableName`, `ReadColumnName`), which also covers a quoted name containing spaces and a name written without a space before its column list (`notes(id INTEGER)`); `ALTER TABLE … ADD COLUMN` shares the column reader and had the same defect. Contents of the file(s) were never affected — a plain-ADO.NET probe in the same modes always worked, which is how the fault was narrowed to the DDL parser rather than storage. Found while reproducing issue #497 end to end with the reporter's own snippet: single-file `.scdb` worked with and without a password, while directory mode could create its table and then not insert a single row through LINQ to DB. Pinned by `tests/SharpCoreDB.Tests/QuotedIdentifierDdlTests.cs` — 9 of its 11 cases fail on the previous parser and all 11 pass now, across `[…]`, `"…"`, `` `…` `` and bare names — and by `StorageTests.DataConnection_WithoutPassword_StillWritesASharpCoreDbFile`, which runs the report's exact no-password case (linq2DB adapter suite 26/26). Thanks to [@CastleSoft](https://github.com/CastleSoft) for the report, the reproduction and the environment detail — see `CONTRIBUTORS.md`.

### Changed

- **NuGet publishing moved to nuget.org trusted publishing: there is no long-lived API key any more, and the pushing job lives in `.github/workflows/publish.yml`.** The shared `NUGET_API_KEY` secret expired, so master's first push after the promotion passed build, coverage and pack and then died in `Publish to NuGet.org` with `403: The specified API key has expired` (run 43313201150) — the 27 packages that make up `2.1.3` were built and never published. The new nuget.org policy `SharpCoreDBPolicy` binds this repository **and the workflow file name `publish.yml`**, and `NuGet/login@v1` exchanges that job's OIDC token for a one-hour key; the exchange is refused from any other workflow file, which is why publishing cannot stay in `ci.yml`. `publish.yml` runs on `workflow_run` after a green `CI/CD Pipeline` on master and reuses the `nuget-packages` artifact that run already packed, so nothing is built or tested twice; a manual `workflow_dispatch` either re-publishes the newest successful CI run's packages or packs an explicit `version`. It needs `id-token: write` (the token) and `actions: read` (the artifact), asks the flat-container feed what already exists before pushing, and keeps the dependency-ordered layer push with a 30 s index wait between layers that actually pushed. `ci.yml` keeps `build`, `coverage` and `pack` and loses both publisher jobs (`publish` and `publish-core`); `publish-manual.yml` is deleted, since its explicit-version job is the `version` input; `.github/NUGET_PUBLISHING_GUIDE.md` is rewritten for the new flow (including why the job must stay in `publish.yml` and the note that `ci-net10.yml`, dormant on `release/v2.0`, still uses the shared key). Verified live: run 43374570079 logged `Push complete: 27 published, 0 already on NuGet.org`, and every one of the 27 `2.1.3` nupkgs answers `200` on the flat container with `2.1.3` in each package's version index.

## [2.1.3] - 2026-11-12

> The issue #497 patch: the linq2db adapter executes on SharpCoreDB instead of SQLite — a password is honoured
> and rows land in an encrypted SharpCoreDB file — and the SQL shapes that blocked it (and any other SQL
> generator) are fixed in the engine: pretty-printed statements, SELECT-list projection, boolean truth tests,
> `LIKE … ESCAPE`, scalar `EXISTS`, and hex `byte[]`/`Guid` literals. No API breaks.

### Security

- **Aspire 13.6.4 → 13.6.5 (CVE-2026-120006, high; CVE-2026-118740, critical).** The four pins move together for the first time: the AppHost's `Aspire.AppHost.Sdk`, `Aspire.Hosting`, `Aspire.Hosting.AppHost` and the two `Directory.Packages.props` entries. Dependabot's two PRs bumped one package each, which would have left the SDK and the central entries on the vulnerable version while the repository comment claimed they matched. These close Dependabot alerts #341/#342/#343/#644.
- **`minimatch` 9.0.9 and 10.2.6 → 11.0.8 in the JavaScript client (GHSA-g3hv-75wg-m249, moderate).** Two copies resolved inside the vulnerable range (via `eslint`/`glob` and via `ts-jest` → `test-exclude` → `glob`); an `overrides` entry pins `^11.0.1` and the lockfile is regenerated. `overrides` applies to this project's install only, so the published `@sharpcoredb/client` graph is unchanged. Closes Dependabot alert #249. `deepmerge` (#246, low) has no patched release and stays open.

### Added

- **Opt-in C# 15 union outcomes (`SharpCoreDB.Unions`).** `QueryOutcome` (rows / not found / failure), `ExecuteOutcome` (rows affected / failure) and `TableLookup` (found / missing) ship as `union` declarations with seven `record class` case types (`src/SharpCoreDB/Net11/Unions/UnionOutcomes.cs`), so a `switch` over them is exhaustive at compile time — dropping an arm is a build error. Purely additive: `QueryResult`, `ExecuteResult` and every `ExecuteSQL` signature are byte-identical, and `BuildResult` is deliberately **not** retrofitted (that would break a shipped type; it stays a `record` hierarchy). Unions are structs and case values box into `IUnion.Value`, so both pattern matching and generic inspection work. Tests: `tests/SharpCoreDB.Tests/Net11/UnionOutcomeTests.cs` — 3/3, with no discard arm in any switch, which is what makes exhaustiveness a compiler guarantee rather than a runtime assertion.
- **GA-runtime validation recorded for this line.** The write-path regression gate was run on the GA runtime: the first attempt was `INCONCLUSIVE` (exit 2, worst rep spread 3,20× on `default UPDATE`, rep 1 coldest), and after one `scripts/quiet-machine.ps1` check the single documented re-run came out **`GATE PASSED` (exit 0) with 8/8 metrics `ok`, worst rep spread 2,39×, `raw UPDATE 0,61×` / `default UPDATE 0,75×`** — faster than the recorded baseline, nothing above 1,08× against a 1,50× tolerance. No new baseline was recorded in that pass: the box was `NOISY` (`WSearch`, elevation-only) and recording one requires `QUIET`. It was recorded afterwards from an elevated shell (`quiet-machine.ps1 -Apply -StopServices` stopped `WSearch` and made the Defender probe effective, `2026-11-12T09:23:01Z`, 3 reps) - and that exposed an open measurement defect rather than closing the item: the gate's `raw UPDATE` cell picks a mode of ~215.000 or ~420.000 ops/sec (1,86-1,95x) and holds it, so the fresh reference failed `raw UPDATE 2,05x` minutes later on the same binary and its re-run came out `INCONCLUSIVE` (2,55x). Machine load, warm-up depth and the workload data are ruled out (`INSERT`/`READ` in the same reps stayed within 1,07x/1,08x; 16 warm-up passes produced one fast and one slow run); `baselines/README.md` carries the defect and session 87 of the worklog the profiler signature. The baseline is kept - the owner's decision - until the switch behind the mode is found.The server image rebuilds on the GA base images (`sharpcoredb-server:net11-ga`, 604 MB, reports runtime `11.0.0`).

### Fixed

- **The linq2db adapter stored its rows in an unencrypted SQLite file instead of a SharpCoreDB database, and refused a password.** `SharpCoreDBDataConnection` passed the connection string to `ProviderName.SQLite`, which resolves to Microsoft.Data.Sqlite and the native `e_sqlite3` library: `Data Source=test.scdb;Password=…` threw `InvalidOperationException: You specified a password in the connection string, but the native SQLite library 'e_sqlite3' doesn't support encryption`, and without a password `CreateTableAsync`/`InsertAsync` wrote a file whose header is `SQLite format 3` — data outside SharpCoreDB, unencrypted, readable by nothing SharpCoreDB ships. The adapter is the SQLite *dialect*, not the SQLite *engine*: `SharpCoreDBDataConnection.CreateOptions` now pairs `SQLiteTools.GetDataProvider(...)` with a live `SharpCoreDBConnection`, so linq2db generates SQLite SQL and SharpCoreDB executes it, owns the file and applies its AES-256-GCM encryption; bulk copy is set to `MultipleRows` so the provider-specific native path is never taken, the GUID mapping writes text instead of a 16-byte blob literal, and `GetUnderlyingConnection()` returns the SharpCoreDB connection (it used to close it to release a SQLite file handle). `SharpCoreDBProviderExtensions.CreateSharpCoreDBOptions` and `Extensions.UseSharpCoreDB` route through the same definition, so the three entry points cannot drift. Pinned by `tests/SharpCoreDB.Functional.Linq2DB.Tests/StorageTests.cs` (password accepted, `SQLite format 3` header absent, the file reopens through the core provider) and by the 24 existing adapter tests, which previously ran against SQLite while using `.scdb` names.
- **SQL was layout-sensitive in the paths a SQL generator hits: a pretty-printed `INSERT` was rejected, the SELECT list was not applied, and the boolean / LIKE / EXISTS shapes linq2db emits matched nothing.** Making the adapter execute on SharpCoreDB exposed these one by one, and each is a SQLite-compatibility defect in its own right: (1) `ExecuteInsert` assumed exactly one space after `INSERT INTO` and read the table name as "everything up to the next space", so `INSERT INTO notes\n(\n\t[id],\n\t[body]\n)\nVALUES\n(1, 'it''s a probe')` — what linq2db, DbUp, Flyway and most pretty-printers emit — failed with `Table notes]\n(\n\t[id],… does not exist` (the name ran to the first space *inside the string literal*), and `INSERT\nINTO t …` threw `ArgumentOutOfRangeException` from a `-1` slice; the same scan existed in all three INSERT parsers of the batch path, and `WHERE a=1 AND\tn=2` was one unusable token in the JOIN evaluator. One definition now reads the token (`Services/SqlIdentifierScanner.cs`: any whitespace, `[…]`/`"…"`/backtick quoting, `INSERT OR REPLACE INTO`, quoted column lists) and every copy uses it. (2) A SELECT list was ignored — `SELECT c, b, a` returned `a, b, c` from the table scan, `SELECT name` returned `id` too, `AS` aliases were dropped and a cached point-lookup skipped the projection entirely — so an ADO.NET consumer that maps by ordinal read the wrong column (linq2db failed with *"The input string 'Test User' was not in a correct format"* while mapping `name` as an INT). The list is now applied on both the scan and the cached-plan path, with qualified `t.col` resolving to the single-table row's own key. (3) `WHERE [t].[is_active]` (a bare boolean column) returned **every** row in directory mode and **none** in single-file mode, and `WHERE NOT [t].[is_active]` matched none: both are SQLite truth tests and are now evaluated as such in both engines (`Services/SqlBooleanValue.cs`), on the whole condition only, so the `AND` inside `BETWEEN 10 AND 16` keeps its meaning. (4) `LIKE … ESCAPE '~'` — linq2db's rendering of `string.StartsWith` — matched nothing: the clause was not implemented in any of the five copies of the LIKE matcher, which are now one (`Services/SqlLikePattern.cs`). (5) `SELECT EXISTS (SELECT …)` — linq2db's `Any()`/`Exists()` — never reached an executor (the AST parser read `EXISTS(` as a function call and rejected the `*`); the scalar form is answered with `1`/`0`. Pinned by `SelectSemanticsTests` (14 cases, both storage modes), `MultilineStatementTests` (6) and `BlobLiteralTests` (3), and by the adapter suite (25/25) and the core suite (2.133/2.133).
- **A `byte[]` or `Guid` written as SQL could not be stored: only base64 was accepted, and a hex literal failed with *"not a valid Base-64 string"*.** SQL has three textual blob forms and generators pick different ones — SharpCoreDB's own parameter renderer writes base64, SQLite's hex blob literal is `X'0102'`, and linq2db's SQLite dialect writes `0x0102` (and `0x…` for a `Guid`). `DataType.Blob` accepted only base64 and `DataType.Guid` only the textual `Guid.Parse` forms, so an INSERT generated from a bound `byte[]` property failed outright. Both now accept all three forms (`ParseBlobValue` / `ParseGuidValue`), with the 16-byte blob read back in .NET's byte order. Pinned by `BlobLiteralTests`.
- **The ADO.NET reader threw `InvalidOperationException: Invalid read position` when a consumer asked for a column's type before the first `Read()`.** `GetDataTypeName` and `GetFieldType` read the current row's value; linq2db builds its row mapper before reading (that is how `Any()`/`Exists()` failed after the SQL was answered), and any consumer doing the same tripped over it. Both now infer the type from the result set when no row is current, and keep the O(1) current-row answer while one is.
- **Functional SQL's `IS SOME` / `IS NONE` / `MATCH` filters depended on columns the statement never selected.** The translator removes those predicates from the SQL and enforces them in the functional post-filter, which reads the columns from the returned row — so it only worked because the engine ignored SELECT lists and returned every column. With a real projection (`SELECT Id, Name, Email OPTIONALLY FROM Users WHERE Email IS SOME AND ManagerId IS NONE`), `ManagerId` was absent, the "is NONE" test treated a missing column as null and **every** row passed. The translator now appends the filter columns to the projection when they are not selected (a wildcard needs nothing; a `DISTINCT` projection is left alone rather than change its meaning). Caught by `SharpCoreDB.Functional.Tests` (38/38).
- **A surplus value in a batched `INSERT … VALUES` is rejected instead of silently dropped — the last copy of the known-issue-7 truncation.** The prepared-insert fast path, the one `ExecuteBatchSQL` uses for bulk inserts, stopped counting a tuple at the table's column count: `INSERT INTO docs VALUES (1, 'a', 0,5, 21)` against a three-column table bound the first three values, discarded the rest and **succeeded**, where the statement path has rejected that shape since `[2.1.2]`. Both paths now throw, and the message names the table, the tuple and both counts; a *short* tuple keeps its documented meaning (the missing columns fall to `NULL`). Found by `tests/SharpCoreDB.Tests/PreparedInsertValuesParsingTests.cs`, which parses every case through **both** prepared parsers and asserts they agree — nothing covered either one before, which is how the two could drift. Verified on this tree: core **2118 / 0 failed**, and the §7 reproduction published in `docs/sharpcoredb-known-issues.md` still prints the fixed output for all five bound-value shapes.

### Changed

- **The line builds on the .NET 11 GA SDK, and Runtime Async now covers every net11.0 project — one awaited, synchronously-completing call allocates nothing at all.** .NET 11 GA shipped 2026-11-10, so `global.json` pins `11.0.100` with `rollForward: latestPatch` and `allowPrerelease` is gone (in both copies; an RC SDK no longer satisfies the pin), and the five workflows that build this line moved from the RC build string to `11.0.x` without `include-prerelease` (`ci-net10.yml`, the parked net10 line, is untouched). Separately, `Features=runtime-async=on` existed as **three hand-copied project lines** — the core engine, `SharpCoreDB.EventSourcing` and its test project — while the other 72 projects compiled classic, although `docs/net11/UPGRADE.md` already described it as a property of the whole line; it is now defined **once** in a new repository-root `Directory.Build.targets`, conditioned on `net11.0`, with `<UseRuntimeAsync>false</UseRuntimeAsync>` as the per-project opt-out. Measured on the GA runtime with a 1.000-call loop: an awaited call to a synchronously-completing `async Task<int>` allocated **71.424 bytes before (71,4 B/call) and 0 bytes after**, and `SharpCoreDB.dll` went from **163 compiler-generated `IAsyncStateMachine` types to 2** — the two async iterators (`ColumnarDataReader.ReadBatchesAsync`, `PageBasedDataWriter`), which runtime async does not cover at GA. Two shapes are documented rather than assumed: a **non-awaited** call (`.GetAwaiter().GetResult()` or a discarded task) still materialises the `Task<int>` at **72,0 B/call**, and an `async IAsyncEnumerable<T>` iterator keeps its compiler state machine. Note the placement trap this closed: a TFM-conditioned switch in `Directory.Build.props` is evaluated before the project body, where `$(TargetFramework)` is still empty, so it silently never applies — `Directory.Build.targets` is imported after it. Canary: `tests/SharpCoreDB.Tests/Net11/RuntimeAsyncCodegenTests.cs`, which fails on both facts with `-p:UseRuntimeAsync=false` (163 state machines; 71,4 B/call) and passes on the GA build. Verified on this tree: `SharpCoreDB.Tests` **2120 / 0 failed / 0 errors / 0 skipped in 90,0 s**, `SharpCoreDB.CI.slnf` builds with the GA SDK (0 errors).
- **Internal: the batch INSERT path no longer allocates a presence mask per row.** `Table.NormalizeInsertRow` built a `bool[Columns.Count]` for every row out of the same `columnIndexMap`; which columns a statement names is a property of the *statement*, so the mask is derived once per batch now. Measured through the new `InsertBatchAllocationTests` canary (2.000 rows, dictionary-free `object[]` + column-order overload): **1.838.776 → 1.787.608 bytes, i.e. 919 → 894 B/row (−25 B/row, −2,7 %)**, behaviour identical — an absent column still takes its default and an explicit `NULL` still stays `NULL`. The session 87 worklog entry carries the per-stage attribution (`validate-only` 384 B/row, `encode` 192, `engine-write` 191, `row-locate` 77, `index-maint` 38) and the gate verdict that followed it.
- **Internal: one VALUES splitter and one literal skipper instead of five copies.** `PreparedInsertStatement.ParseValues` and `ParseValuesToArray` carried identical splitting loops; they now share a `ValueRangeEnumerator` `ref struct` (allocation-free, one branch per character, identical behaviour). The two canonical-shape scanners in `Database.Batch.cs` re-implemented the quote machine a third and fourth time and now call `SqlLiteralScanner` through a `TrySkipLiteral` helper, and `PreparedStatement`'s `?`-position extractor — a byte-for-byte copy of `ParameterBinder.ExtractPositionalParameterPositions` — is gone. This is what the CI Sonar gate flagged (duplication above the 3 % ceiling on new lines).

## [2.1.2] - 2026-10-26

> **What this release is.** A patch release with no API changes, cut from `v2.1.1..HEAD`, and a data-correctness
> one rather than a performance one. `ExecuteSQL(sql, parameters)` never binds: it renders every value back
> into the statement text and hands that text to the ordinary parser, so the formatter and the scanners have
> to agree about escaping — and they did not. A bound `TEXT` value holding an apostrophe, a doubled quote or a
> backslash was re-scanned as SQL, and the damage was silent: the value landed in the neighbouring column, or
> the statement was rejected with "Mismatched parentheses in VALUES clause". Any consumer that stores prose,
> source code or Windows paths through a parameter was exposed; SharpAgent's code-evidence index hit both
> faces of it. One scanner now owns the rules (`Services/SqlLiteralScanner.cs`), every literal reader on the
> statement path uses it, and a tuple that still cannot fit its statement fails loudly instead of shifting
> values. Verified on this tree: core **2107 / 0 failed**, VectorSearch **255 / 0**, EF Core **116 / 0**,
> linq2DB **24 / 0**, `SharpCoreDB.CI.slnf` builds clean, and the reproduction published in
> `docs/sharpcoredb-known-issues.md` §7 prints the fixed output when extracted from the document.

### Fixed

- **A bound string parameter was re-parsed as SQL text, so an apostrophe or a backslash in the value corrupted the row — it could land in the next column, or the statement failed with "Mismatched parentheses in VALUES clause".** `ExecuteSQL(sql, parameters)` renders every value back into the statement text (`ParameterBinder.FormatParameter` emits `'it''s'` for `it's`, SQL's doubled-quote convention) and hands the *rendered* statement to the ordinary parser, so the formatter and the scanner have to agree about escaping — and they did not: the VALUES scanner dropped the quote of a doubled pair (standard SQL doubling was not an escape) and let a backslash suppress a quote toggle, which also meant a value ending in a backslash could not be written at all. SharpAgent's code-evidence index hit it as rows rejected with "Mismatched parentheses in VALUES clause" and, worse, as a value silently landing in the neighbouring column (`Invalid VECTOR literal '… iterations)'` on `embedding`). The rules are now SQL's and SQLite's, defined once in `Services/SqlLiteralScanner.cs` and used by every literal reader on the statement path — the VALUES and `SET` splitters, the matching-parenthesis scan, all four parameter extractors, the batch INSERT parsers, `FastSqlLexer.ReadString`, the expression tokenizer, the `WHERE` tokenizer (`Table.Scanning.EvaluateWhere`, which split on spaces and therefore truncated *any* quoted value at its first space) and the wire protocol's `$n` → `?` translation (which needed `InternalsVisibleTo("SharpCoreDB.Server.Core")`): a doubled quote is one quote and does not close the literal, and a backslash is data. `ParseValue` now removes exactly **one** pair of quotes and collapses the doubling — the old `while`-strip removed every edge quote, so a parameter holding `'` stored an empty string, and `'it''s'` reached storage as `it''s`. `UPDATE … SET col = @v` splits at the first `=` instead of every `=` (a value containing `=` silently dropped that assignment), a quoted empty literal stores an empty string as SQLite does (a trailing `''` used to become `NULL`), and a tuple that still produces more values than the statement can consume throws **before any row is written**, naming the table, the tuple index, both counts and the column list, instead of shifting values into the next column. Verified red→green: `ParameterLiteralRoundTripTests` (74 cases — apostrophes, doubled quotes, backslash before a quote, trailing backslash, commas, brackets, braces, newlines, non-ASCII, `NULL`, the empty string, `'`, `''`, `\`, each through an interior and a trailing INSERT value, multi-row INSERT, positional `?`, `UPDATE … SET`, and a `WHERE val = @val` lookup) failed 32 of 57 assertions before the fix and passes 74/74 after; `InsertValuesParsingTests` was corrected to SQL semantics (`'it''s'` → `it's`, a trailing backslash is data, a trailing `''` is an empty string) and the suites are **core 2107 / 0 failed**, VectorSearch 255 / 0, EF Core 116 / 0, linq2DB 24 / 0 (`SharpCoreDB.CI.slnf` builds clean). Two latent test bugs surfaced on the way: `EncryptionCoverageTests` and `WritePathProfilerTests` interpolated `{i * 0.5}` straight into SQL, which renders `0,5` on a comma-decimal machine and is a four-value tuple — the old parser silently dropped the overflow value, the new arity check rejects it, so both now format invariantly. `docs/sharpcoredb-known-issues.md` §7 now carries a self-contained, runnable reproduction (two files, `dotnet run`) with the before/after console output, and the same cases are pinned by `ParameterLiteralRoundTripTests`.

## [2.1.1] - 2026-10-25

> **What this release is.** A patch release with no API changes, cut from `v2.1.0..HEAD`. The SQL vector
> surface works end to end for the first time in a published package: a bound `float[]` parameter reaches
> a `VECTOR(n)` column as a vector, and `ORDER BY vec_distance_*() LIMIT k` reaches the vector index
> instead of scanning. The entries the `[Unreleased]` bucket had collected since `v2.1.0` ship here too.

### Added

- **The 18% coverage floor is measured and enforced by a dedicated CI job instead of being carried unmeasured.** There was no working coverage route in this repository: `dotnet test` is rejected because xUnit v3 runs on Microsoft.Testing.Platform, `SharpCoreDB.Tests.exe --coverage` answers `error: unknown option: --coverage` (and `--help` lists no coverage option) because the host is xUnit's own in-process runner, `Microsoft.Testing.Extensions.CodeCoverage` registers that switch with an MTP host only, and `coverlet.collector` is a VSTest data collector. `.github/workflows/ci.yml` now has a `coverage` job (ubuntu-latest, once) that measures the three suites `codecov.yml` counts through the standalone collector wrapped around the same test hosts the build job runs, and `tools/measure-coverage.ps1` binds it together: it builds, collects one Cobertura report per suite, merges them, prints a per-assembly table and fails below the floor (exit 0 at or above it, 1 below, 2 when a suite failed — verdict withheld — 3 when no measurement was possible). `dotnet-coverage` **18.11.2** is pinned in a new `.config/dotnet-tools.json`, so the measurement is reproducible from one version pin, and the job uploads the reports as an artifact and to Codecov. Measured on this branch: **45.53% of 60050 shipped lines** (core 52.96%, VectorSearch 83.66%, Graph 67.46%, EF Core 39.76%), with all three suites green — 1946 + 248 + 116 tests, 0 failed — against the 18% floor.
- **`information_schema` now works — implemented in the engine, so every protocol answers it, not just the PostgreSQL handshake.** The server's `PgCatalogService` had served the PostgreSQL binary protocol since v1.7.0, but the REST endpoint (`POST /api/v1/query`) and the embedded API went straight to the engine, where `SELECT … FROM information_schema.tables` failed with `InvalidOperationException: Table information_schema.tables does not exist` (HTTP 500 plus an error-level stack in the server log) while `tests/CompatibilitySmoke/README.md` listed that layer as covered and `docs/Vectors/VECTOR_MIGRATION_GUIDE.md` documented an `information_schema.indexes` query. The views are now built in `SqlParser` (`SqlParser.InformationSchema.cs`) from the live schema: `tables` (base tables **and** views, PostgreSQL-compatible 12-column shape), `columns` (the 44-column standard shape with real `ordinal_position` / `column_default` / `is_nullable` / `data_type`; the rest nullable), `schemata`, `views`, `triggers`, and the SharpCoreDB-specific `indexes` (`HASH` / `BTREE` / `FLAT` / `HNSW` / `DISKANN`). Explicit column lists with aliases, `WHERE` with `=`, `<>`, `LIKE`, `IN`, `IS [NOT] NULL`, `AND`/`OR` and parentheses, `ORDER BY`, `LIMIT`/`OFFSET` and `COUNT(*)` are supported; anything the layer cannot answer exactly (an unknown view, a column the view does not expose, an expression projection) throws instead of returning a plausible-but-wrong row set, and the constraint/routine views answer empty with their standard column list because the engine keeps no catalog for them. Covered by `InformationSchemaTests` (21 tests), and the smoke harness no longer accepts HTTP 500 as a pass — `run-smoke.ps1` reports **7/7 on a hard assertion** (`200`, ≥1 row, `table_schema` + `table_name` present) and the same run's `smoke-logs/server-stdout.log` contains no `REST query failed` / `does not exist`. Documented in `docs/manual/query.md` §6.7.
- **Existing databases upgrade their record layout themselves on the first writable open — the compatibility half of decision 8, so "open it and it upgrades" is true rather than half true.** New tables got the inline capacity; a table created before this release kept the capacity stored in its metadata and was never rewritten. `Table.MigrateToInlineCapacity` (multi-file) and `SingleFileTable.MigrateToInlineCapacity` (single-file) close that: an existing table whose **stored** capacity is below the configured one is rewritten once — every row read through the *old* layout, re-serialised under the new one, the data file swapped atomically, the arena swept and the indexes rebuilt — and the new capacity is persisted (metadata DTO / SCDB table-directory entry) so the next open finds nothing to do. Three properties make it safe unattended: it happens only on a **writable** open (a read-only database never rewrites), it is **one-way** (a config asking for a lower capacity, the historical `0` included, never re-layouts anything), and until the rewrite happens the **stored** capacity stays authoritative for reading — so a skipped or interrupted upgrade is harmless. Multi-file mode is guarded by `FixedWidthInlineValueTests.ExistingTable_AutoUpgradesInlineCapacity_OnWritableOpen_AndTheRowsStayReachable` and `…_IsNeverDowngraded_ByALowerConfiguredCapacity`, single-file mode by `SingleFileInlineCapacityUpgradeTests`.
- **How much a single-file (`.scdb`) database grows at a time is configurable — `DatabaseConfig.SingleFileMinExtensionBytes`.** The file starts at **1.037 pages** and extends by `max(requiredPages, currentSize / 2, minExtensionPages)`, which is why its size is a policy and not a coincidence: this property sets that third term. `0` means the product default (**1 MiB** since 2026-09-24 — see Changed), the historical 10 MiB is one configuration line away, and the value is read **per open** and is **not part of the on-disk format**, so it is safe to set on an existing file. Covered by `SingleFileFileGrowthTests`, which pins the default floor, the historical floor under an explicit 10 MiB, and the fact that any value below the halving term changes nothing.


### Changed

- **The published benchmark pages now carry the 2026-10-11 v2.1.0 numbers, and the fair-PK "ahead on UPDATE/DELETE" claim they used to carry is corrected rather than dropped — because it was measured against a crippled SQLite arm.** `README.md`, `docs/BENCHMARK_RESULTS.md`, `docs/manual/performance.md`, `docs/benchmarks/SHARPCOREDB_COMPARATIVE_BENCHMARKS.md` and `docs/benchmarks/default-config-pk.md` are restamped to v2.1.0 / .NET 11 / `92794084` and re-tabulated from one **same-run** measurement set (`pk_default_20261011_125413.json`, `comparative_20261011_125436.json`): default posture fair-PK **INSERT 1,17× (1,03–1,27), READ 1,13× (1,12–1,15), UPDATE 0,53× (0,42–0,53), DELETE 0,47× (0,46–0,62)** against that run's own SQLite, and the record-layout A/B shows the fixed-width layout **1,2–1,5× ahead of the legacy variable-length layout** on UPDATE/DELETE at a **1,2–1,9×** per-record-encryption cost. Two published figures were wrong and are now stated with their cause: the inline-capacity default is **24** bytes, not the 16 the README still said (worth **+34 %** on the batched multi-row INSERT shape and fair-PK INSERT ratio **0,63× → 0,87×**), and the "fair-PK layout ahead of SQLite on UPDATE (0,8×) / DELETE (0,5×)" reading came from the window in which the harness left the ***SQLite*** arm allocating a command and two parameters per row — SQLite's own PK references are **3,05×** higher with the prepared comparator (288.108 → 878.557 / 385.116 → 1.172.704), so the honest reading is *behind* on those two cells and the earlier band is superseded, not better. Three harness defects were found while publishing and fixed in the same session: the `--pk` banner's "legacy variable-length" arm now genuinely opts out of the fixed-width layout (`BuildConfig(legacyVariableLength: true)` → `AutoFixedWidthRecords = false`; before the fix the two layout arms read ~3 % apart instead of the 1,3–2,3× the layout is worth), the `[diag]` line prints the **resolved** config instead of the requested parameters (the encrypted stock arm had printed `noEncrypt=True`), and `RunPkMedian` now stamps `Reps`, so a `pk_comparative_*.json` archive describes its protocol as measured instead of claiming `"Reps": 1` for a 3-rep median. Pinned by `BenchmarkProtocolArchiveTests` (`PkLegacyArm_ResolvesToVariableLengthRecords_AsItsBannerClaims`, `PkComparisonArchive_RecordsTheMeasuredRepCount_NotTheSingleShotDefault`; both **red before, green after**), Manual-tagged and skipping when the harness exe is absent. No engine code, config default, threshold or version moved.

- **The front page is a `2.1`-line page, and the last current-line documents that still sent a reader to the superseded install are corrected.** `README.md` now states the line it actually describes: the Quick Start installed `2.0.0.3` — the parked net10 line — in all three of its snippets (core, `SharpCoreDB.Server.Core`, `SharpCoreDB.Client`), so a `.NET 11` user following it got the wrong line entirely; the "What's new in v2.x" list mixed the v2.0-era foundation into the current release and is now split into the areas the `2.1.0` packages actually ship (storage and record layout, SQLite-parity SQL semantics, performance and allocation, server, toolchain), with the v2.0-era work kept and labelled **Carried from the v2.0.x line**; the SIMD bullet claimed `Vector<T>` batch filtering, which this line does **not** use — `Query/SimdFilter.cs` is intrinsics-only (AVX-512 → AVX2 → SSE2 → scalar, `int32`/`double`, the 512-bit tier gated at 1.024 elements), as `.github/SIMD_STANDARDS.md` requires; the validated-by line pinned the core suite at the promotion's 1.995 against **1.998 / 0 failed** measured on 2026-10-11; a **Requirements and the two release lines** table was added (TFM, language, SDK pin, pipeline, package version and status per line, plus the SQLite-compatibility and SIMD standards); the package block now lists the complete packable set of **27** instead of 19 and no longer warns that a *stable* `2.1.0` needs the prerelease filter; and the previous-releases section gained `2.0.0.3`. The same defect — a current-line document pinning a superseded install — was fixed where the sweep found it: `docs/manual/quickstart.md` (`2.0.0` → `2.1.0`, and "the idiomatic v2.0 API surface"), `docs/manual/README.md` (title, description and version line), `docs/scdb/PRODUCTION_GUIDE.md` (`2.0.0` → `2.1.0` and "should show 10.0 or higher" → 11.0), `docs/analytics/README.md`, `docs/cqrs/README.md`, `docs/graphrag/README.md`, the `v2.0` labels in `docs/INDEX.md` (Performance Guide, manual, changelog reference) and `docs/BENCHMARK_RESULTS.md`'s executive summary, which still called the engine a `.NET 10` database. No code, config, threshold or version moved.

- **A Columnar table now registers an automatic hash index for a column the first time an operation filters on it, instead of registering one per column at `CREATE TABLE` — so a write stops maintaining indexes the workload never uses.** `DatabaseConfig.EnableHashIndexes` (default `true`) had always meant "auto-create a hash index per column": `SqlParser.DDL.cs` registered the primary key *and every other column*, and because `Table.EnsureAllRegisteredIndexesLoaded()` loads every **registered** index before a write on the append/Columnar engines, the five-column `docs` shape paid a hash remove+add per row on all five columns while the workload filtered on one — the measured 20.000 `index-maint` calls per 10.000 updates. Registration is now on demand: a user-declared primary key is still registered up front, every other column registers itself through the single gate `Table.EnsureAutoHashIndexRegistered`, which every lookup path now shares (the read path, the position-aware update locate, both delete cores, the parallel scan, both struct-scan fast paths and structured DML), and the hidden `_rowid` fallback is never registered because the PK B-tree already serves its point lookups. *Building* was already lazy (`Table.EnsureIndexLoaded`), so nothing else in the index lifecycle changed, `HashIndexAutoCreationGateTests` was rewritten to the new contract (primary key eagerly, others on the first filtered operation, none with the dial off) rather than loosened, and `SHARPCOREDB_HASH_INDEXES=0` still turns automatic indexes off entirely. **Measured on arms B and C (`--pk-default-batch` / `--docs-batch`, INSERT vs SQLite, median with the run's own per-rep range): arm B batch 0,95× → 1,60× (1,05–1,92) and arm B SQL 0,83× → 1,05× (0,94–1,26); arm C batch 1,26× (1,19–1,54) and arm C SQL 0,90× → 0,98× (0,98–1,29)** — with same-build `SHARPCOREDB_HASH_INDEXES=0` runs as the ceiling on the day (arm B 1,68× batch / 1,31× SQL, arm C 1,25× batch / 0,95× SQL), i.e. what is left of the margin is the eagerly registered declared-primary-key index. On the query side the cost is now visible instead of hidden: `--auto-index-benefit` reports the **first** filtered query separately, because that is the query that pays for building the index — 20.000 rows, 2.000 point queries per column, two runs: the **first** query costs 35,5–71,0 ms on `email`/`score`/`age` and the warm queries after it cost 4,7–14,1 µs (`email`, `score`) against 4,8–5,0 ms with the dial off (**354×–988×** and **3.106×–7.656×**), with the explicitly indexed control unchanged (63–68 µs first, 5,9–6,3 µs repeated) and identical row counts in both configurations. Core suite **1952 / 0 failed / 0 errors**; `--gate` **PASSED, 8/8 metrics `ok`**, all eight ahead of the recorded baseline (default INSERT 0,78×, default UPDATE 0,31×).
- **The single-file growth minimum is now 1 MiB (was 10 MiB), which takes every small `.scdb` database from 14,7 MB to 6,4 MB.** The 10 MiB minimum was what made a 100-row `.scdb` file 14,7 MB: a fresh file is 1.037 pages and the extension is `max(requiredPages, currentSize / 2, minExtensionPages)`, where 10 MiB is 2.560 pages at a 4 KiB page size — so the minimum won the contest and the first extension landed on 3.597 pages = **14.733.312 B**, the same size at 1 row and at 2.000 rows (measured 2026-09-23, which is what proved it was a floor rather than growth). At the new 1 MiB default the minimum no longer binds (256 pages against the halving term's 518) and the same database lands on **6.369.280 B, −56,8 %**, measured at **1 / 100 / 200 / 500 / 2.000 / 20.000 / 200.000 / 1.000.000 rows** with **byte-identical allocation per row** and no measurable throughput difference — the single-file blocks are compressed, so even a million rows of the benchmark schema stay inside that first extension. Existing databases are unaffected: the value is read **per open**, never changes how a file is read, and the historical 14,7 MB floor is one configuration line away (`SingleFileMinExtensionBytes = 10 * 1024 * 1024`), pinned by `SingleFileFileGrowthTests.ExplicitHistoricalTenMiBMinimum_StillProducesTheOldFloor` so the old behaviour stays reproducible byte for byte.
- **The inline capacity's default is now 24 bytes (was 16), and it is worth 0,63× → 0,87× on the fair-PK INSERT ratio.** `DatabaseConfig.FixedWidthInlineValueBytes` decides how many payload bytes a variable-length column may keep **inside** its fixed-width record slot instead of writing them to the overflow arena, and 16 was two bytes short of the most common short-value shape: on the benchmark schema the 18-byte `user99999@test.com` overflowed for every row whose index is ≥ 1.000, so **99.000 of 100.000 rows paid an arena write each**. At 24 every value in that schema fits inline and `arena-write`, `arena-append` and `encode-scratch` fall to **zero calls**, measured on the harness's own `[diag]` counter and on `--pk-profile-insert`.
  - **Measured, shipped default, same machine and session (`REGIME: no SHARPCOREDB_* switches set`), `--pk` median of three runs with each arm's own same-run SQLite arm:** fair-PK INSERT **0,63× → 0,87×** (0,85 / 0,87 / 0,92 across three runs), absolute **130–135K → 162–171K ops/s** (above the plan's 150K acceptance target), READ 1,26×, UPDATE 1,29×, DELETE 1,62× (all ahead, unchanged in direction); the engine's own allocation per inserted row **1.923 → 1.436 B**; `--multirowinsert` **62.668 → 84.263/85.467 rows/s** with 3.555 B/row; `--pk-default` (encrypted pure default) INSERT **0,59–0,61× → 0,68–0,75×** and READ 0,50× → 0,59–0,64×.
  - **24 is the knee, not a guess:** 32 measures 94.558 ops/s against 24's 91.041 (inside the arm's noise) at +20 % of the file, so the extra 8 bytes buy nothing.
  - **The cost is disk, and it is a wash on the tracked schemas:** each variable-length column reserves `2 + N` bytes, so the data file grows (1.840.000 → 2.320.000 B on the multi-row schema) while the arena shrinks to zero — **the combined total moves −0,4 % there and +2,0 % on the fair-PK schema**. A schema whose values are *shorter* than 24 bytes pays the reserve with no arena write left to save (~27 % record growth on a table of 5-byte codes), which is the deliberate trade.
  - **No rewrite and no format break:** the capacity is part of the persisted layout on **both** storage paths (multi-file metadata DTO; the single-file `TableMetadataEntry`, carved out of its reserved bytes so the entry size and every offset are unchanged), and a reopened table always decodes with the capacity it was *written* with. An existing database therefore keeps its stored capacity — `0` (historical), `16`, whatever it was — while **new** tables get 24. Verified: core suite **1920 / 0 failed / 16 skipped**, including `ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`, `SingleFileDirectoryParityTests`, `FixedWidthBulkUpdate/Delete/PatchTests` and `WritePathProfilerTests`. `Default_InlineCapacity_IsPinned_AndZeroKeepsTheHistoricalLayout` asserts the new default, so the next change to it has to be deliberate too.
- **Single-key index operations no longer dispatch through reflection.** `IndexManager`, `GenericHashIndex` and `Table.BTreeIndexing` located an index's `Add`/`FindRange` with `GetType().GetMethod(...)` and suppressed the resulting `IL2075` trimming diagnostics, so a trimmed or AOT build was free to break index maintenance and lookups at run time. `BTreeIndex<T>` and `GenericHashIndex<TKey>` now implement a small non-generic `ITypeErasedIndex` (`ColumnName`, `Count`, `Add(object?, long)`, `FindRange(object?, object?)`, `GetStatistics()`) and the call sites use interface members; the two suppressions are gone from the assembly. The typed surface is unchanged, keys are still converted where they were (`Table.ConvertValueForBTreeKey`), a mismatched key throws as before and a hash index still answers a range query with a linear filter. `dotnet build src/SharpCoreDB -c Release -f net11.0 -p:IsAotCompatible=true --no-incremental` reports **0** `ILxxxx` diagnostics and 0 errors.

- **The documentation set is pruned back to the maintained set `docs/INDEX.md` advertises, and the three documents that were unique but unreachable are linked instead of lost.** Ten files were removed after a reference sweep — exact path, two-segment path suffix, and bare basename where that basename is unique in the repository — over every tracked file: the Phase-12 GraphRAG implementation reports (`docs/features/advanced-graphrag.md`, `docs/features/graphrag-enhancement.md`, superseded by `docs/graphrag/*`), the Dotmim.Sync proposal summary (`docs/proposals/README.md`, whose four linked documents were all already gone — the shipped provider is documented in `docs/sync/README.md`), the January-2026 `FAIR_COMPARISON_IMPLEMENTATION.md` and `FAIR_COMPARISON_TEMPLATE.md` notes in `tests/SharpCoreDB.Benchmarks/` (that harness was replaced by `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/`), a 0-byte stray duplicate of `docs/internals/JOIN_IMPLEMENTATION.md` left under `src/SharpCoreDB/docs/internals/`, and the scratch artifacts of the SanitizeSql fix, whose fix now lives in code and tests (`SANITIZE_SQL_BUG_FIX.md`, `test_debug.ps1`, `patch_dml.ps1` — which patched an absolute path from a different checkout — and the stale `all_packages.json` dump). Kept and linked from `docs/INDEX.md` §1/§2/§7 instead of deleted, because the content is unique: `../Examples/README.md`, `../src/SharpCoreDB.Data.Provider/REGISTRATION.md`, `Vectors/GRAPHRAG_WITH_DISKANN_EXAMPLE.md`. Also in this pass: `docs/server/README.md`, `docs/distributed/README.md` and `docs/sync/README.md` claimed `Version line: v1.9.5` while `SharpCoreDB.Server`, `SharpCoreDB.Distributed` and `SharpCoreDB.Provider.Sync` all ship 2.1.0. The tracked stray backup `src/SharpCoreDB/DatabaseExtensions.cs.bak` went with them — a copy of a file that exists, compiled by nothing and referenced by nothing; `git ls-files` now reports no `*.bak`, `*.orig`, `*.tmp` or `*.rej` anywhere.
- **The dead `SanitizeSql` helper is gone from `SqlParser`.** Removing its call sites in the 2026-09 fix left the private method behind with no caller anywhere in the repository, together with the `HasActualParameters` comment that cited it as the source of escaped quotes. Both are removed; `HasActualParameters` still skips `''` *inside* a string literal, which was always about user-written SQL and never depended on that helper.
- **The one file the 2.1.0 promotion sweep left half-updated is complete.** The root `NuGet.README.md` is on no pack path, but it is the file a maintainer reads for publish guidance (`README.md`) and is therefore kept in sync deliberately (`docs/net11/PROMOTION_TO_MAIN.md`); its install snippets and requirements had been moved to `2.1.0` / `.NET 11.0+` while its header still advertised the `.NET-10.0` and `C%23-14.0` badges and `(v2.0.0)`. It now reads `.NET 11.0` / `C# 15.0` / `v2.1.0`, and its dead `](CONTRIBUTING.md)` link (the guide lives in `docs/`) points at `docs/CONTRIBUTING.md`. It escaped the earlier sweep because a bare-basename match on `NuGet.README.md` hits the 21 `<PackageReadmeFile>` entries in the `.csproj` files, so the root copy looked referenced by packages that actually pack their own — the same false positive the two-segment and uniqueness guards exist for. Checked alongside it: every relative link in it and in the other 22 readmes resolves, and `src/SharpCoreDB/SharpCoreDB.nuspec` was swept in full (`net11.0` dependency group, tags, description).

### Changed

- **`master` is now the `net11.0` / C# 15 line; the `net10.0` / C# 14 line is parked on `release/v2.0`.** The 2026-10-10 owner decision (superseding the 2026-09-25 one in `docs/performance/BEAT_SQLITE_ALL_AXES_PLAN.md` §9 row 9) promotes the v2.1 RC line to the main branch at **2.1.0**. .NET 11 GA is 2026-11-10, so until then the SDK pin stays `11.0.100-rc.1.26425.128` with `allowPrerelease`, and that is the one reason an RC pin appears on `master`. Prepared on `promote/net11-main-20261010` as a six-commit series: a convergence merge of `origin/master` (dependency bumps, install-doc fixes, and the Dockerfile `ARG VERSION=2.0.0.3` bump the net11 line had lost — verified `build` 0 errors and core suite **1995 / 0 failed / 0 skipped in 80,3 s**), the CI restructure, the net11 Dockerfile, the docs, and an isolated release-metadata commit.
- **The CI pipelines are split by line instead of by SDK.** `.github/workflows/ci.yml` (what `master` triggers) becomes the net11.0 pipeline: the .NET 11 SDK pin with `include-prerelease`, the four test hosts under `bin/Release/net11.0`, and the `coverage` job plus the core-only dispatch `publish-core` job carried over from the deleted `ci-net11.yml`, so no capability is lost. `.github/workflows/ci-net10.yml` is the old master pipeline retargeted to `release/v2.0` (tags `v2.0*`, pack/publish gated on that branch). `compatibility-smoke.yml` and `dependency-submission.yml` move to the same pin, because the server and the solution they exercise are net11 now.
- **The server image is net11-aware again, closing the open item in the 2.1.0-RC.3 release notes.** The Dockerfile moves to `sdk:11.0` / `aspnet:11.0` and `docker-publish.yml` drops the `!v2.1*` exclusion (excluding `v2.0.x` instead, which belongs to the parked line). The container deliberately does **not** copy `global.json`: it builds with the image's own SDK, so the repository's RC pin cannot fail an image build on a missing SDK. Full record, the flip procedure and the GA checklist: `docs/net11/PROMOTION_TO_MAIN.md`.
- **`codecov.yml` no longer declares a flag that nothing uploads, and its PR comment no longer advertises two sections that can never render.** The `unittests` flag (`paths: [src/]`, `carryforward: true`) was the repository's only entry in Codecov's flag list with **no coverage at all** — `/flags/` answers `{"count": 1, "results": [{"flag_name": "unittests", "coverage": 0.0}]}` — and it could never be anything else: the `coverage` job hands all three Cobertura reports to a *single* `codecov/codecov-action` call and deliberately uploads **unflagged** (a status that names no flag would have no data to read), which Codecov records as one upload for the commit — confirmed against the API for `4283626d8235b4e2175097a929a9b0e1613a17b2` (the endpoint wants the full 40-character SHA), whose `uploads/` endpoint answers `count: 1` with `"flags": []`. The file's own header comment asserted the opposite ("we expect exactly 3 uploads"), which is what made the mismatch look like a missing upload; it now states the measured shape, and `after_n_builds` stays unset for that reason (waiting for three uploads would leave every commit without a comment or a status). `flags` and `components` are dropped from `comment.layout` (`header, diff, tree`) because this file defines no `component_management` either. No status reads a flag, so pass/fail behaviour is unchanged; validated with `codecov.io/validate` (*Valid!*). The flag **registry entry** Codecov holds for the repository is *not* removed by deleting the declaration — measured after this landed on `master` (merge `b4b9a70d`, 2026-10-13, with the merge commit's flag-free upload processed at 04:04:43Z): `/flags/` still answers `{"count": 1, "results": [{"flag_name": "unittests", "coverage": 0.0}]}` and `/flags/unittests/` is still live. That entry costs nothing (no upload carries the flag, no status reads it) and removing it is a Codecov dashboard action, recorded as `BLOCKED` in `codecov.yml` rather than left as an inference.


### Fixed

- **`ORDER BY vec_distance_cosine(...) LIMIT k` never reached the vector index and `CREATE VECTOR INDEX` never built one — two independent breaks, either of which alone leaves the symptom.** (1) **The planner branch was a stub:** `SqlParser.TryExecuteVectorOptimized` returned `null` unconditionally with four unused parameters; `e220461e` had a working implementation (argument extractor included) and `997103be` replaced it, while `VectorQueryOptimizer` itself stayed intact — only the call path was gone. (2) **Nothing was ever wired to the parser:** `SqlParser.VectorQueryOptimizer` was an `internal static` property no engine code assigned and no other assembly *could* assign (the parser is `internal`), and `SharpCoreDB.VectorSearch` only registers the optimizer with the DI container — so both null-conditional consumers, the ranking branch *and* `CREATE VECTOR INDEX`, were dead, which is why the whole SQL surface looked like "the optimizer declined". `Database.GetSharedSqlParser` now resolves `IVectorQueryOptimizer` from the service provider (the pattern `IGraphRagProvider` already used) and attaches it per parser instance through `SetVectorQueryOptimizer`, the duplicate `new SqlParser(...)` in the `ExecuteCompiledQuery` fallback routes through `GetSharedSqlParser` so there is one construction point, and the restored planner projects onto the SELECT list (`SELECT *`, aliases and the distance expression substituted), accepts an `ORDER BY` that names either the alias or the function, and refuses `DESC` and a non-empty `WHERE` — an ascending top-k cannot answer those, and returning a plausible-but-wrong shape silently is what made the original bug hard to see, so those two fall back to a scan. A `float[]` argument is sent unquoted as `[1,0,0,0]`, and the argument splitter tracks bracket and brace nesting instead of parentheses only, since a query vector is not a call argument. The existing `VectorQueryOptimizer` unit tests stayed green through all of this because they exercise the optimizer directly and never through `Database`; the new `SqlVectorQueryTests` go through `AddVectorSupport()` + `Database` + SQL — the only level where the wiring is observable — and cover the index built by `CREATE VECTOR INDEX`, `ORDER BY vec_distance_cosine` with a literal and with a parameter vector, the alias form, the `SELECT *` form, `DESC` and `WHERE` falling back to a scan, and a query against an index that does not exist. VectorSearch 255/255, core 2137/2137 (16 skipped), 0 errors.
- **The ubuntu leg of `CI/CD Pipeline` was red on `master`, and the `Coverage (net11.0)` job withheld its verdict with it, because two documentation links carried the wrong case.** `docs/Vectors/VECTOR_MIGRATION_GUIDE.md` pointed its *Documentation* and *API Reference* links at `../vectors/README.md` while the directory is `docs/Vectors`: a path that resolves on Windows and macOS — the windows and macos legs were green — and 404s on a case-sensitive host, where the link guard `DocumentationMarkdownLinks_ShouldResolveToExistingFiles` (added in this line's own documentation audit, commit `bdb4e094`, which ran on Windows and macOS) failed with `Collection: ["Vectors/VECTOR_MIGRATION_GUIDE.md:793 -> ../vector…", ":794 -> ../vector…"]`, so `tools/measure-coverage.ps1` exited 2 (`FAILED SUITES: SharpCoreDB.Tests - coverage verdict withheld`) instead of evaluating the 18 % floor. Both links now read `../Vectors/README.md` — the form every other vector link in `docs/` already used — and the guard no longer depends on the host filesystem's case sensitivity: both copies of that resolution (the link sweep and `DocumentationIndex_ShouldOnlyReferenceExistingDocumentationFiles`) go through one `PathExistsWithExactCase` helper that matches every path segment ordinally, so a wrong-case link fails on Windows too instead of only in CI. Verified red→green: with only the helper in place the test failed locally with exactly the two entries above, and passes after the link fix (documentation tests 9/0; core suite **2032 / 0 failed**, VectorSearch 248/0, EF Core 116/0, linq2DB 24/0).
- **A `VECTOR(N)` column stored nothing that could be read back: the vector case was missing from eight copies of the per-type row codec, five value tokenizers, the single-file JSON reader and both parameter binders, so a `float[]` was persisted as the literal text `"System.Single[]"`.** The breakage had three independent layers, each confirmed against the source before it was touched. (1) **Row codecs:** `DataType.Vector` was absent from every per-type switch — `Table.Serialization`'s fixed-size map, `WriteTypedValueToSpan`/`ReadTypedValueFromSpan`, `GetEncodedSize`, `EncodeVariablePayload`/`DecodeVariablePayload`, and the same switch again in `FixedWidthRecordLayout`, `InsertBatchOptimized` (writer *and* size estimate), `StreamingRowEncoder`, `BulkInsertValuePipeline`, `BinaryRowDecoder`, `PageBasedDataWriter`, `ColumnarDataReader`, `StructRow` (write, `DeserializeValue<T>` and `DeserializeValueBoxed`), `Table.ParallelScan` and `Table.GetColumnSize` — so a vector fell through to `default`, where the writers store `value.ToString()`. (2) **Tokenizers:** the VALUES literal splitter (`SqlParser.DML.ParseInsertValues`), the UPDATE `SET` splitter, `Database.Batch.ParseValues`, `SingleFileDatabase.Batch.ParseValueList` and `SqlParserExtensions.ExtractValues` all split on every comma outside quotes, so the bracketed literal `[0.5, 0.25, 0.125, 0.0625]` arrived at the value parser as `[0.5` and raised `Invalid value '[0.5' for data type Vector: The input is not a valid Base-64 string`. `ParseInsertValues`' fast path and its documented reference loop now both honour a bracketed literal, and the string-based splitters share one `SqlInPredicate.SplitTopLevelComma`. (3) **Binding:** `ParameterBinder.FormatParameter` (and `CompiledQueryExecutor`) rendered a `float[]` parameter as `'System.Single[]'`, and the single-file store — which writes rows as JSON — read a vector back as a `JsonElement` (`"[0.5,0.25]"`) because `SingleFileTable.FromSerializableRow` converted by JSON kind only. Fixing the cause rather than nine symptoms, the format and the coercion now have one definition: `SharpCoreDB.DataStructures.VectorBinaryCodec` owns the `VEC\0` blob (`docs/Vectors/TECHNICAL_SPEC.md` §7 — magic, version 1, flags, 2 reserved bytes, LE dimension count, float32 payload), the length-prefixed framing the row codecs store, and the accepted representations (`float[]`, `Memory<float>`/`ReadOnlyMemory<float>`, `IEnumerable<float>`, `double[]`, `byte[]` blob or raw float32, JSON array, base64, `0x` hex); `SharpCoreDB.VectorSearch.VectorSerializer` now delegates to it, so the engine and the HNSW/FLAT index cannot disagree about the layout. A value that is not a vector is now a type error naming the accepted forms instead of being stored as text. Two further copies were fixed on the way: the fixed-width codec's string fast path wrote raw UTF-8 into a VECTOR slot where the reader expects the blob (`types[i] is not (DataType.Blob or DataType.Vector)` now, mirroring the Blob exclusion), and `SharpCoreDB.Client`'s `GetFieldType` advertised `double[]` for a VECTOR column while every other surface produces `float[]`. Round trips are pinned by `VectorColumnStorageTests` (9), `VectorColumnRegressionTests` (11 — literal insert, binary `VEC\0` bytes present in the file, JSON-string/`float[]`/`ReadOnlyMemory<float>`/`double[]` parameters, base64, quoted JSON, multi-row VALUES, UPDATE with two assignments, `InsertBatch`, the `StreamingRowEncoder`→`BinaryRowDecoder` pair, NULL, the single-file reopen matrix, and the two loud-failure cases) and `VectorBinaryCodecTests` (8); the storage round trips were red before the fix (8 of the 9 cases failed, first failure `Invalid value '[0.5' for data type Vector`), the 28 are green after it, and the 248-test VectorSearch suite is unchanged by the delegation.

- **The documentation set was audited against the shipped 2.1 engine, and every page that described an API, file or format the engine does not have was corrected.** The sweep diffed each backticked identifier, file path and package id in `docs/**` against the source (symbol sets, the project list, `Test-Path`) and then read every suspect site rather than inferring. What was wrong: `docs/server/CONFIGURATION_SCHEMA.md` advertised *"Supported Formats: TOML, JSON, YAML"* and built ~400 lines of underscore-keyed TOML (`server_name`, `tls_enabled`) for a server that registers **JSON configuration sources only** — no TOML or YAML parser exists anywhere in the repository — listed `sharpcoredb.toml`/`sharpcoredb.yaml` in the load order, documented `Logging`/`Performance`/`Security` property sets that do not exist, invented `[server.replication]`/`[server.monitoring]` sections no type binds (and a `SHARPCOREDB_*` environment prefix where the server uses `Server__…`), and named `sharpcoredb/server:1.7.0` against the real `ghcr.io/mpcoredeveloper/sharpcoredb-server`; it is **rewritten** from `ServerConfiguration`, `Program.cs` and the shipped `appsettings.json`, including the real startup validation (TLS cannot be disabled, 32-character JWT secret, private key required unless the certificate is a `.pfx`). `docs/internals/OPTIMIZER_GUIDE.md` documented components that do not exist — `SubqueryOptimizer` (EXISTS→semi/anti-join rewriting; `SemiJoin`/`AntiJoin` appear nowhere in the source), `JoinReorderer`, `OptimizerCache`, `QueryOptimizerExtensions`, `OptimizerIntegration.GetOrOptimize(...)`, `InvalidateOptimizationCache()`, `FilterExecutor`, `PredicateAnalyzer` — and a 2-5×/5-20×/50-1000× "Execution Impact" table; it now describes the real path (`Optimization.QueryOptimizer` + `CostEstimator`, wired from `Services/QueryCompiler.cs`), the real plan cache (`Database/Caching/Database.PlanCaching.cs` + `Services/QueryPlanCache.cs`), the real subquery subsystem (`SubqueryClassifier`/`Planner`/`Executor`/`Cache`) and the honest placeholders (`JoinsReordered = hasJoins`, `SubqueriesEliminated = !hasSubquery`, `HashJoinThreshold = int.MaxValue`, so joins are nested-loop). `docs/QUERY_PLAN_CACHE.md` presented `db.GetPlanCacheStats()` and `db.ClearPlanCache()` as consumer code; both are `internal` (`InternalsVisibleTo` reaches tests and benchmarks only), and the page now says so. `docs/manual/migration.md`/`providers.md` named a **`SharpCoreDB.FluentMigrator`** package that does not exist — the integration ships inside `SharpCoreDB.Extensions` as `AddSharpCoreDBFluentMigrator()` — and `docs/Vectors/TECHNICAL_SPEC.md` claimed `SharpCoreDB.EntityFrameworkCore` exposes `HasVectorProperty()` + `VectorDistance()` LINQ support and `Microsoft.Extensions.AI` compatibility, where the EF provider contains no vector support at all and no project references `Extensions.AI`. `docs/benchmarks/ISSUE_56_ACCEPTANCE_CRITERIA.md` carried "✅" marks for `REPORT_V1.md`, `REPORT_V2.md`, `REPRODUCING.md`, `INTERPRETING_RESULTS.md` and a committed `tests/benchmarks/results/` directory, none of which exist; it now states per-artefact status. `docs/sharpcoredb-known-issues.md` — a 1.9.3-era external report — was verified item by item against 2.1: items 2-5 are fixed (`Load()` pads all seven per-column lists, `SingleFileTable` keeps a PK hash index, `ExecuteQuery` flushes pending batch writes, `SqlQueryValidator.NormalizeKey` strips `@`/`:`), item 6 (`INTEGER` → Int32) remains the default with the documented `UseSqliteIntegerAffinity` opt-in, and the non-existent `DurabilityMode.FlushToDisk` is corrected. Dead references were also repaired in `docs/INDEX.md` (two `storage/*_v1.7.0.md`, two `migration/FLUENTMIGRATOR_*_v1.7.0.md`), `docs/serialization/README.md` (two `SERIALIZATION_DOCUMENTATION_*.md`), `docs/graphrag/EF_CORE_DOCUMENTATION_INDEX.md` (three never-written files), `docs/analytics/README.md` (a `docs/compatibility/…` page), and the `Option.FromNullOrEmpty` fiction in `docs/FUNCTIONAL_NULL_SAFETY.md` was replaced with the real `Prelude.Optional` (null-only — semantic nulls are handled by the functional read path), alongside stale `v1.7.0` titles and a pointer to a `PERFORMANCE_VALIDATION_AND_ADVICE_CSHARP15_NET11.md` that was never created. Five new `DocumentationConsistencyTests` guards pin each class of defect (INDEX paths resolve; no TOML samples or "Supported Formats: TOML" in the server guide; no internal plan-cache API shown as public; every known-issue item annotated; every install-snippet package id real), each demonstrated red by planting the defect and green after removing it.


- **The docs marketed a NativeAOT throughput win that measurement had already refuted, and the benchmark file carried no AOT arm at all.** Plan item S4 of the SQLite plan asked whether .NET 11's NativeAOT *shared dispatch helper* speeds up the per-row `IStorageEngine`/`IStorage` dispatch every cell pays for. Session 78 answered it by measurement: publishing the comparative harness with `-p:PublishAot=true` (native `win-x64` image, 14.023.680 B) and running it against its own JIT build — all 16 cells, fresh processes, identical options, same box — leaves AOT **at or behind the JIT on 12 of 16 cells** (one at exactly 1,00; the SQLite control on the same rig reads 0,98–1,01, which is what makes the 2–12 % READ/UPDATE deficits readable; the sole clear AOT lead is the legacy arm's DELETE at 1,25, at n=2 processes and a 0,92–1,38 pair spread), so S4 closed `REJECTED` with no AOT profile and no AOT recommendation. Three maintained documents still stated the un-measured expectation as a win — `docs/manual/performance.md` §7.10 listed *"AOT interface-dispatch improvements → faster interface-heavy storage paths under NativeAOT"* among the v2.1 items, `docs/performance/V2_PERFORMANCE_PLAN.md` §4.1 presented the helper as a speedup for `IStorage`/`IStorageEngine`/`ITable`, and the front page's AOT bullet read as a capability with no statement of what it is worth — and `docs/BENCHMARK_RESULTS.md`, the file users read for benchmark status, had no AOT number in it. All four now carry the measured result: the front page and the manual row state that AOT is a deployment option (image size, startup, no JIT) and not a speed lever here, `V2_PERFORMANCE_PLAN` §4.1 keeps the vendor expectation but marks it measured-and-not-transferring, and `BENCHMARK_RESULTS.md` gains a **NativeAOT arm** section with the per-cell AOT ÷ JIT table, the reproducible publish command, the two harness defects that nearly published the opposite verdict (the `--pk` warm-up ramp that made AOT look 1,85× on UPDATE, and the AOT profile failing on reflection-based JSON serialization, now pinned in the harness `.csproj`), and pointers to plan §S4, worklog session 78 and the archived runs.
- **`SELECT version()` reported the pre-promotion product version *and* runtime to every client of the shipped 2.1.0 server.** The PostgreSQL handshake's `server_version` was a `const` literal, `SharpCoreDB 1.7.0 on .NET 10 (PostgreSQL protocol ...)`, so once 2.1.0 was published a client read a version two releases stale on a runtime the server no longer runs. It is now derived - the assembly's informational version plus `Environment.Version.Major` - so it tracks the build it ships in instead of being edited by hand, and it is pinned by `PgCatalogServiceTests.TryHandleCatalogQuery_Version_ReportsCurrentRuntimeAndProductVersion` (failed against the old literal with `Not found: "SharpCoreDB 2.1.0"`; passes after the change). Integration suite 19 / 0 failed.
- **The 2.1.0 promotion left ".NET 10 / C# 14" as a *current requirement* in 70 files: front page (which also pinned the test count at 1,916 against 1,995 on this tree), `ROADMAP.md`, `CODING_STANDARDS.md`, around 12 shipped package READMEs (`NuGet.README.md` install snippets still pinning `2.1.0-rc.*`, the `Aspire` image tag `2.0.0.3` against `2.1.0`), around 14 `docs/**` requirement pages - including the load-bearing runtime requirement in `docs/server/INSTALLATION.md` - the publish-guide template, both `.runsettings` target frameworks, `PLATFORM_SUPPORT.md`, `SharpCoreDB.nuspec` (16 `net10.0` lib paths, tags, the `Microsoft.Data.Sqlite` floor), the `Examples/**` / `tests/**` guides and the decorative source labels - **589 `C# 14` labels across 260 `.cs` files and 26 stale `C# 14` claims in 11 `.md` files**, both measured in a follow-up sweep that verified the substitution line-for-line (in those 260 files every changed line *is* the label and nothing else, and the non-ASCII bytes on those lines are unchanged).** The promotion itself had refreshed the *build* metadata (props, packages, `.csproj`) and was validated by building, packing and publishing, so nothing in that route could see a claim that lives in prose. The sweep changed statements about the current line only: dated records (`STABILITY_REPORT.md`, the parked-line comment in `SharpCoreDB.csproj`, the `2.0.0.x` changelog sections, `ci-net10.yml`'s name), `#if NET10_0` regions and upstream package facts that merely mention a net10-era version are correct as written and were left alone - the boundary is recorded in `docs/net11/PROMOTION_TO_MAIN.md`, together with the note that the README text embedded in the already-published `2.1.0` packages only changes with the next version published.

- **An `INSERT` with an explicit column list written through the SQL batch path (`ExecuteBatchSQL`) wrote the row positionally, so a permuted or partial list stored the values in the wrong columns — silently.** `INSERT INTO t (score, id, name) VALUES (9.5, 1, 'perm')` stored `id=0, name=1, score=0`: `score` went into `id`, `id` into `name`, and the REAL `9.5` was coerced to `0` by its new INTEGER/TEXT target, with no error raised. SQLite assigns `VALUES` by name, so the list is now parsed and kept as the statement's value order, and `Table.InsertBatch` re-maps the names to table positions; a list with its own shape gets its own prepared statement and its own bucket, so two shapes in one batch no longer share a column order. The async batch dispatcher (`ExecuteBatchSQLAsync`) was correct here before and still is — the two now share one classifier and one executor instead of two copies. Covered by `AsyncBatchDispatcherParityTests` (permuted list, two shapes in one batch, cross-dispatcher parity; the permuted-list fact failed before the fix and passes after it).
- **`ExecuteBatchSQLAsync` inside a caller's transaction threw `InvalidOperationException: Transaction already in progress`, where `ExecuteBatchSQL` worked.** The async dispatcher opened a storage transaction unconditionally, so the ordinary "make this batch atomic with the work around it" shape — `BeginStorageTransactionOnly(); await ExecuteBatchSQLAsync(…); CommitStorageTransaction();` — failed on the async arm and succeeded on the sync one. It now follows the sync contract: begin only when the caller holds no transaction, and commit — and roll back — only what it started. Pinned by `AsyncBatchDispatcherParityTests.ExecuteBatchSQLAsync_WhileACallerTransactionIsOpen_LeavesTheCommitToTheCaller` (failed before the fix: both engines reject a second begin).
- **`ExecuteSQLAsync` skipped SQL validation entirely, so the asynchronous entry points accepted statements their synchronous twins reject.** Both `ExecuteSQLAsync(string)` and `ExecuteSQLAsync(string, Dictionary<string, object?>)` now run `SqlQueryValidator.ValidateQuery` with the same arguments and in the same position as `ExecuteSQL`/`ExecuteSQL(sql, parameters)` — statement validation, plus the parameter/statement match check under `StrictParameterValidation`. This **tightens** behaviour on the async path only: under `SqlValidationMode.Strict` an unparameterized statement or a parameter-set mismatch that the sync call already refused now throws from the async call too, while the lenient default and every configuration value are unchanged. Pinned by `AsyncEntryPointValidationTests` (the two rejection facts fail against the pre-change build).
- **`DELETE FROM t` with no `WHERE` now deletes every row, as SQLite does — it used to be refused with `Invalid DELETE syntax`.** The parser's `DeleteRegex` (`src/SharpCoreDB/Services/SqlParser.DML.cs`) required a `WHERE`, while the table layer had always read a null/empty predicate as "all rows" (the full-scan filter is `string.IsNullOrEmpty(where) || EvaluateSimpleWhere(...)`), so the capability was *missing* rather than broken and the statement never got past the door. The `WHERE` group is now optional and `Groups[2].Success` decides between a predicate and "every row"; `DELETE FROM t WHERE …` still deletes only the matching rows, which is pinned in both directions. Found in session 73 while profiling the second batch dispatcher, and the same two-line rule was applied to `DatabaseExtensions.ExecuteDeleteInternal`, which carries a second copy of the regex and has no caller anywhere in the repository.
- **A hash index built from the data file after a length-changing UPDATE returned the superseded row, so `CREATE INDEX` (and the on-demand build) could answer a query with a row no scan returns.** The Columnar engines append a new version when an update grows a record and leave the old record in the file — compaction drops it, no tombstone marks it — while the index build walked the file with only a tombstone check, not the version rule the scan applies (the current version is the one the PK index points at). Measured on a 3-row variable-length table: `UPDATE t SET v = 'newvalue1-newvalue1-newvalue1' WHERE id = 1` followed by `CREATE INDEX … ON t(v)` made `SELECT … WHERE v = 'old1'` answer with **1 row where SQLite returns 0**, in both the PK and the PK-less shape, while the same table's scan correctly returned 3 rows. The rule now lives in one method, `Table.IsCurrentRecordVersion`, used by both the Columnar scan and the index rebuild (the at-rest and the plaintext walk), so an index and the scan that replaces it cannot disagree about which rows exist. Red→green: `HashIndexAutoCreationGateTests.LateIndexBuild_AfterLengthChangingUpdate_IgnoresTheSupersededRow` and `LateIndexBuild_OnDemandAfterLengthChangingUpdate_IgnoresTheSupersededRow`, each answering with the superseded row before the fix (live before/after on the same scenario: 1 → 0).
- **The single-row UPDATE's append fallback left the hash-index entries of columns the statement did not name pointing at the record it abandoned — which surfaced as a ghost row once that row's indexed value changed.** `Table.CRUD.cs`'s `UpdateColumnarRow` snapshots the old values of indexed columns only when the statement touches a loaded index (the S2 shortcut, whose reasoning — "every entry still holds the same key at the same position" — is valid only while the record stays in place), and the append fallback moves the record. The abandoned entry is invisible while the indexed value is unchanged (the record it points at still carries that key) and becomes a returned ghost the moment it changes, because then the entry names a key the current row no longer has: on a 3-row variable-length table the loaded index held **4 entries for 3 rows** and `WHERE v = 'old1'` answered with the abandoned record (**1 row where SQLite returns 0**, and no scan shows it). The append path now captures the old keys of every loaded index from the record it is about to leave (`CaptureHashKeysAt`, reusing the bytes already read for the patch attempt). Red→green: `AppendUpdateIndexMaintenanceTests.AppendUpdate_OfAColumnNoIndexNames_LeavesNoEntryForThePositionItAbandoned` (4 entries and the ghost row on the pre-fix build, 3 entries and no ghost now); the pre-existing `SqlInPlaceUpdateTests.SqlUpdate_VariableWidth_GrowsWhenStoredLengthChanges_StillCorrect` failed on the intermediate build that made the per-column index set optional, which is how the defect was found.
- **The coverage tool handed the collector an argument file instead of the test host, because three of the files the coverage tooling leaves in a build directory also end in `.Tests`.** `tools/measure-coverage.ps1` resolved the xUnit v3 host by name suffix alone, and a bin directory that has ever been collected holds `CoverletSourceRootsMapping_<suite>.Tests`, `.msCoverageSourceRootsMapping_<suite>.Tests` and `.msCoverageExtensionSourceRootsMapping_<suite>.Tests` — all matching the suffix, all sorting before `SharpCoreDB.Tests.exe` — so the collector was asked to run one of them and answered `An error occurred trying to start process '…\.msCoverageExtensionSourceRootsMapping_SharpCoreDB.Tests' with working directory '…' The specified executable is not a valid application for this OS platform`, producing no report and no test run (exit 3, twice in a row, until the resolver was read out of the code). The resolver now probes the exact host name (`<suite>.exe` on Windows, `<suite>` elsewhere) and its fallback scan skips dot-prefixed names and `*SourceRootsMapping*`. Red→green: two self-test cases plant all three argument files next to the host; both fail with the pre-fix resolver (`SELFTEST FAIL - 8 passed, 2 failed`, exit 1) and both pass now (`SELFTEST PASS - 10 passed, 0 failed`).
- **A covered line was counted once per class and once per test project's copy of the assembly, so the coverage rate was compared against a threefold denominator.** Cobertura writes a line once for every class that owns it, and every test project's bin directory holds its own copy of every product assembly: counting the raw `<line>` elements made one report's 59515 real lines look like 120419, the core assembly's 91090 lines look like 273270 across three reports, and the merged rate **20.37%** where the same reports merged by line give **45.53%**. The aggregation now keys on `(assembly, source file, line number)`, ORs the hits and counts each line once — which is what codecov does with the uploaded reports — and skips the generated sources `codecov.yml` ignores (`**/*.g.cs`, `**/*.g.i.cs`, `**/*.Designer.cs`, `GlobalUsings.cs`). Red→green: `a line owned by two classes counts once` and `the same file in two reports counts once` fail under the old counting (exit 1) and pass under the fix.
- **A server whose master database cannot be resolved no longer answers with an HTTP 500 plus a stack trace — it resolves the master database once, at startup, with an actionable message.** `TenantCatalogRepository` and `DatabaseGrantsRepository` were registered as singletons whose factory resolved the master database lazily, from `DatabaseRegistry` at *first request*. With `Server:DefaultDatabase` (or the configured system-database name) absent from `Server:Databases`, every request that constructed a controller — the anonymous readiness endpoint `/api/v1/health` included — failed with `InvalidOperationException: Unable to resolve master database for tenant catalog repository.` at error level plus a ~33-line ASP.NET stack, and that endpoint's documented `503 {"status":"starting"}` was unreachable; a request arriving between `app.StartAsync` and the registry's `InitializeAsync` took the same path (two unhandled-exception blocks in the harness's own server log). The startup sequence now initializes the registry, starts `NetworkServer` and resolves both repositories **before Kestrel starts listening**, so the window no longer exists and a misconfigured master database fails exactly once, loudly, at startup: `[FTL] SharpCoreDB Server failed startup validation` with the cause, and a **non-zero exit code** where the process previously exited 0. The three copies of the resolution logic (`Program.cs` twice, `NetworkServer`'s catalog bootstrap) now share one `MasterDatabaseLocator`, whose failure message names the configured system database, the default database, the databases the registry actually holds and whether it finished initializing. `DatabaseRegistry` also reports a configuration error instead of `Sequence contains no elements` when system databases are enabled but `Server:Databases` is empty. Measured live on the built server with a 24-database config whose `DefaultDatabase` is missing: before the fix `/api/v1/health` answered **500 on every probe**, with **10** `Unable to resolve` occurrences and **10** unhandled-exception blocks; after it the process exits **1** without ever opening the port (15/15 probes refused) and reports the misconfiguration once, while a correct config reaches 200 with **0** unresolved blocks and **0** unhandled blocks. Pinned by `MasterDatabaseLocatorTests` (7 facts); server integration suite **205 / 0 failed**, smoke **7/7**, core suite **2049 / 0 failed / 16 skipped**.

- **A declared column type is now honored the way SQLite honors it — `DOUBLE`/`FLOAT` are REAL columns, `INT`/`SMALLINT`/`INT8` are INTEGER columns, and a size argument no longer defeats the match.** The type map was copied into **five** places (`CREATE TABLE` in `SqlParser.DDL.cs`, `Table.ParseDataType`, `SingleFileTable.ParseDataType` and two legacy string-DDL paths in `DatabaseExtensions.cs`), every copy recognised canonical names only and routed the rest to `DataType.String`, so `DOUBLE`, `FLOAT`, `VARCHAR`, `INT` and `SMALLINT` were **TEXT** columns, `DECIMAL(10,2)` matched nothing (the size argument defeated the exact-name comparison), and a column with no declared type at all threw `IndexOutOfRangeException`. All five now call one resolver, `src/SharpCoreDB/Services/SqlTypeAffinity.cs`: canonical engine names, SQL/PostgreSQL aliases (`INT`, `INT2/4/8/16/32/64`, `SMALLINT`, `TINYINT`, `MEDIUMINT`, `VARCHAR`, `NVARCHAR`, `NCHAR`, `CHARACTER`, `CLOB`, `BOOL`, `UUID`, `TIMESTAMP`, `DATE`, `NUMBER`, `BYTEA`, …) and SQLite's documented affinity rules for everything else (a name containing `INT` is INTEGER, `CHAR`/`CLOB`/`TEXT` is TEXT, `BLOB` is BLOB, `REAL`/`FLOA`/`DOUB` is REAL — which is why `DOUBLE PRECISION` and `UNSIGNED BIG INT` land correctly), with the size argument stripped, the INTEGER bucket still honouring `DatabaseConfig.UseSqliteIntegerAffinity`, and no declared type meaning BLOB affinity. Consequences that were wrong before: `information_schema.columns.data_type` and the PostgreSQL catalog layer now agree about a `DOUBLE` column (`double precision` / `float8` / OID 701 instead of `text`), and an `INT` column answers `WHERE id = 5`. Two deliberate limits are documented in the code rather than papered over: an unrecognised name keeps the historical TEXT mapping (SQLite's NUMERIC catch-all can hold numbers *and* non-numeric text in one column, which a strongly typed engine cannot), and only *new* tables are affected because the column types of an existing table are persisted in its metadata. Covered by `DeclaredTypeAffinityTests` — **7 of its 8 facts failed before the change** (expected `double precision`/`integer`/`bigint`/`numeric`, actual `text`) while 8 facts + 39 resolver/extraction theory cases pass after it, including the single-file `ALTER TABLE` path.
- **An ordinary client disconnect no longer logs as an authentication failure.** A peer that aborts its socket (TCP reset, Winsock 10053/10054) while the server writes the startup response was caught by the catch-all in `AuthenticateAndCreateSessionAsync` and reported as `Authentication failed for user …` **at error level with the `IOException`/`SocketException` stack**, and a disconnect during the message loop as `Binary protocol error for client …` — neither is a server fault. `BinaryProtocolHandler` now classifies "the peer is gone" once (`IsClientDisconnect` / `IsConnectionLost`: the socket error codes `ConnectionReset`/`ConnectionAborted`/`Shutdown`/`NetworkReset`/`NotConnected`/`Disconnecting`/`TimedOut`, an `IOException` carrying a Winsock code in its HResult, `EndOfStreamException` at connection level, `OperationCanceledException`, `ObjectDisposedException`), and the three connection-level catches log **one information line without a stack trace**, skip the error response that cannot be delivered (the socket is gone) and no longer count a failed request; a genuine server-side failure — including a storage `IOException` during query execution — still logs loudly. Red→green is pinned by `BinaryProtocolDisconnectTests` (in-process `TcpListener` + `SO_LINGER 0` abort: both tests failed on the pre-change build with the reported error-level entry, both pass now), supported by a `TestServerFixture.CreateBinaryProtocolHandler(ILogger<>)` overload so a test can assert on what the handler reports.
- **The single-file (`.scdb`) storage mode ignored the configured inline capacity for every new table — so it never got the inline layout, and never the 20–33 % INSERT win that layout buys.** The SQL `CREATE TABLE` path constructed its `SingleFileTable` without a config and then forwarded only the fixed-width flag, so a new `.scdb` table always began at capacity 0 and persisted 0 in its directory entry whatever the caller configured, while the multi-file path had taken the capacity from the config all along. One line forwards it now, which also lets the upgrade path above work on both modes.
- **A block whose payload is legitimately empty (zero bytes) threw on both halves of a rewrite.** A single-file table whose values all fit inline has an *empty* overflow block, and `SingleFileStorageProvider.WriteBlockAsync` derived its page count from the payload length, so `FreeSpaceManager.AllocatePages(0)` threw `ArgumentOutOfRangeException` — and once that half was fixed, `FreePages(offset, 0)` threw the same way on the free half. Zero pages now skip the allocation (offset 0, and the defensive registry-area guard no longer applies to a block no reader dereferences, since every read honours the entry's length) and a zero-page free is a documented no-op, while a negative count still throws. This is the root cause behind the historical "the 16-byte default broke the single-file reopen matrix" note: that schema still overflowed at 16, so nothing had ever exercised an empty arena. The canary that proved it is `ReopenRoundTripMatrixTests.RoundTrip_ReopenWithEmptyValues_KeepsDataIntact(singlefile-fixedwidth)`, which failed until both halves were fixed; the full suite is **1924 / 0 failed / 16 skipped**.
- **The server bootstrapped the tenant catalog and the database grants on throwaway repository instances, so the schema it created was not the schema it served.** `NetworkServer.InitializeServerAsync` built its own `TenantCatalogRepository` and `DatabaseGrantsRepository` bound to whatever `MasterDatabaseLocator` resolved, while the container handed the API, gRPC and binary-protocol endpoints *different* singletons — and with the grants repository a second `TenantSecurityAuditService`, hence a second audit store. On any configuration where the locator's pick differs from the database the endpoints serve, the tables were created in one database and read from another (`Tenants table not found in master database`) and tenant-security audit entries were split across two stores. Both repositories are now constructor-injected — the very instances the container serves — and `Program.cs` resolves the master database for both registrations through one local function, so a misconfiguration fails once with `MasterDatabaseLocator.DescribeUnresolved` instead of differing per copy. Red→green is pinned by `NetworkServerBootstrapTests` (2 facts; the container serves repositories bound to `testdb` while the locator resolves `master` for the same configuration): **2/2 failed** on the pre-change build, **2/2 pass** now, server integration suite **207 / 0 failed / 0 errors**, core suite **2049 / 0 failed / 0 errors / 16 skipped**.
- **The SonarCloud quality gate on `master` failed on the promotion's own analysis (`58f297e9`, 2026-10-10 18:14) — `new_reliability_rating` 3 (C) and `new_security_rating` 4 (D) where A is required — and the cause was *4 MAJOR bugs and 13 vulnerabilities on new code*, not coverage.** The promotion made the whole 2.1 line "new code", so the gate was measuring the release; the two ratings were read from `qualitygates/project_status` and their causes from `issues/search?sinceLeakPeriod=true` (the platform's own API, not an inference), and all 17 are cleared in place. **Reliability:** the scalar double comparison in `SimdFilter.Matches` has to agree with the per-lane `Vector128/256/512.Equals` the vector bodies use, so its exact equality is annotated as deliberate — an epsilon there would make the scalar tail return a different match set than the SIMD body for the same input — and the medoid's `distance == bestDistance` tie-break in `DiskAnnIndex` is exact for the same reason, because it is what decides the selection; `Database.Load` now binds `config` with a pattern instead of testing the field and re-reading it; and the comparative harness's hand-rolled aggregation — which carried an emptiness test the analyzer could prove always true, since `reps` is 3 or a positive `SHARPCOREDB_BENCH_REPS` — now goes through the existing `MedianArm` helper, with the comparator's regime taken from a guarded `ArmRegime` helper used by all four call sites. **Security:** workflow-level `packages: write` is scoped to the publishing job in `ci.yml` and `ci-net10.yml` (S8233), the `codecov/codecov-action` step is pinned to a commit SHA rather than the moving `v5` tag (S7637), the SQLite reference pragmas and the fair arm's index DDL are validated and prebuilt instead of interpolated into SQL at the call site — the regime can come from outside the process, and `SHARPCOREDB_SQLITE_PRAGMAS` now rejects anything that is not a plain identifier/single token (S2077 x3) — the harness writes into a private, owner-only subdirectory of the temp path instead of the world-writable root (S5443; `SHARPCOREDB_BENCH_TEMP` still overrides it, and the run banner prints the resolved directory), the two deterministic RNGs in `DiskAnnIndex` are annotated rather than swapped for a cryptographic one that would destroy index reproducibility (S2245), `TableMetadataEntry.Reserved` is an `[InlineArray(22)]` region instead of an `unsafe fixed` buffer — byte-identical, and pinned by `ScdbStructureLayoutTests` (offsets 0x8E/0x92, a 22-byte region, a packed size of 0xA8 inside the 256-byte on-disk stride) (S6640) — and the benchmark-picking skill scripts draw from the platform CSPRNG while the category-hue hash moved from MD5 to SHA-256 (S2245/S4790, in the Python *and* the JS, which lives both in the asset and in `brain.py`'s HTML template). Verified: tests and benchmark projects build with **0 errors**, the layout guard is **3/3**, the core suite is **1998 / 0 failed / 0 errors / 0 skipped**, and the `// NOSONAR` mechanism the four deliberate cases rely on is proven on this project's own data — `Database.Batch.cs` reports `S3776` at lines 1050, 962, 1359, 1436 and 1749 and **not** at 710/1217, which are exactly its two NOSONAR-annotated lines. **The gate has since re-evaluated on the default branch: the fix was pushed as `b7bd563e` (2026-10-11 07:01:39Z), the GitHub App analysed it at 07:05:54Z, and the project's gate now reads `OK` on all five conditions — both ratings back to `1 (A)` — with the leak period's unresolved issues down 278 → 261, exactly the 17 (0 BUG, 0 VULNERABILITY, and `S8233`/`S7637`/`S2077`/`S5443`/`S2245`/`S6640`/`S1244` at 0 apiece, which is also the production proof that the four NOSONAR annotations held).** Coverage is not one of the gate's inputs because analysis here is automatic (GitHub App).
- **The `docs/scdb/` pages described an engine that was never shipped — every sample in the production guide named an option or a method that does not exist in the v2.1 code.** The configuration blocks passed `EnableWalCheckpointing`, `WalCheckpointIntervalMs`, `WalDurabilityMode.Fsync`, `EnablePerformanceMetrics`, `EnablePageCache` and `PageCacheCapacity` through `DatabaseOptions`; the real surface is split — `DatabaseOptions` (`StorageMode`, `PageSize`, `FsmSizePages`, `WalBufferSizePages`, `AutoVacuum`, `AutoVacuumMode`, `FragmentationThreshold`, `FileShareMode`, `UseUnbufferedIO`, `EnableMemoryMapping`) and `DatabaseConfig` (`WalDurabilityMode`, `WalBufferSize`, `EnableAdaptiveWalBatching`, `EnablePageCache`, `PageCacheCapacity`, `EnableQueryCache`, `QueryCacheSize`, `BufferPoolSize`, `WorkloadHint`, …) — `DurabilityMode` has exactly `FullSync` and `Async` (no `Fsync`), and the `Database` constructor takes a `DatabaseConfig`, so a `DatabaseOptions` argument does not compile. The backup section ran `db.ExecuteSQL("CHECKPOINT")` and `await db.BackupAsync(...)`: neither exists (there is no `CHECKPOINT` statement, and the WAL is a region inside the `.scdb` file flushed with `db.Flush()`), and its "incremental backup" copied sidecar `*.wal` files the format never writes. The monitoring and maintenance sections called `db.GetStatistics()` and `db.GetPerformanceMetrics()`; the real surface is `GetStorageStatistics()` (`TotalSize`, `UsedSpace`, `FreeSpace`, `FragmentationPercent`, `BlockCount`, `DirtyBlocks`, `PageCount`, `FreePages`, `WalSize`, `LastVacuum`), `GetQueryCacheStatistics()`, `GetPageCacheStatistics()` and `GetDatabaseStatistics()`, with per-stage write timings in `Diagnostics/WritePathProfiler.cs`. The security section hung access control on `db.CreateUser`/`db.Login`, which `DatabaseExtensions` rejects in single-file mode with `NotSupportedException` ("User management is not supported in single-file mode"), and the disaster-recovery samples handed `CorruptionDetector`/`RepairTool` the DI service provider where they require the `SingleFileStorageProvider` (the `SingleFileStorageProvider.Open` path, `RepairOptions`/`RepairAggressiveness`/`VacuumResult` names were kept because they are real). Two ratio claims with no run behind them ("7,765x faster analytics", "1.37x faster INSERTs") were deleted in favour of pointers to the measured pages, and the guide now states where each number comes from.
- **32 relative links in `docs/` pointed at files that do not exist, and two benchmark pages carried placeholder stubs whose link target was the literal word `link`.** `docs/migration/MIGRATION_GUIDE.md` pointed six times at `SCDB_FILE_FORMAT_DESIGN.md`/`SCDB_IMPLEMENTATION_STATUS.md`/`SCDB_PHASE1_IMPLEMENTATION.md` (the SCDB docs live in `docs/scdb/`), `docs/QUERY_PLAN_CACHE.md` at `DATABASE_ARCHITECTURE.md`/`CONFIGURATION.md`/`BEST_PRACTICES.md`, and `docs/analytics`, `docs/collation`, `docs/features`, `docs/graphrag`, `docs/manual`, `docs/migration` and `docs/benchmarks` at the rest (a 33rd, `docs/scdb/README.md` → `FILE_FORMAT_DESIGN.md`, was redirected earlier in the same session); the `REPORT_V1.md`/`REPORT_V2.md`/PR/`results` links in the issue-#56 closure template were unresolvable stubs. All of them now resolve to real files, or name `tests/benchmarks/` in text where no artefact is checked in. Red→green: `DocumentationConsistencyTests.DocumentationMarkdownLinks_ShouldResolveToExistingFiles` — the same algorithm reported **32 dangling links across 11 files** before the sweep and **0** after, and the guard's sensitivity was demonstrated in-session by planting one link (`__link_probe.md:3 -> ./does-not-exist.md`), watching it fail on exactly that line, and removing the probe.

### Performance

- **The single-file mode now uses the same record layout as the multi-file mode, and it had never used it** (see Fixed): a `.scdb` table created through SQL stored 5-byte variable slots whatever the config said, so the measured inline-capacity win — 62.668 → 84.263 rows/s on the batched multi-row shape and 0,63× → 0,87× on the fair-PK INSERT ratio — had applied to the multi-file path only. That mode now has a harness arm of its own (`--scdb`), and **once the caller batches it is the fastest INSERT path in this codebase**: 2.000 rows sent as one `ExecuteBatchSQL` call run at **368.535 rows/s, 1.444 B allocated per row and no gen0 collections**, against 84.263 rows/s at 3.555 B/row for the multi-file batched arm. The same arm measures the shape a loop produces — one `ExecuteSQL` per statement — at **703 rows/s and 844.563 B/row**, because a solo statement still pays a whole-block flush; the guidance ("batch your inserts on `.scdb`"), its numbers and the capacity effect (0 → 24 lifts the batched shape 300.436 → 368.535 rows/s and the solo shape 545 → 703) are documented in `docs/storage/SINGLE_FILE_SQL_LIMITATIONS.md`. One space caveat belongs with those figures: a 2.000-row `.scdb` measured **14,7 MB in every cell** of that comparison (block rewrites allocate fresh pages and the file never shrinks), recorded as a space finding on that mode rather than as an insert cost.
- **The fixed-width codec no longer allocates two `List<>` scratch collections per row — 706 → 547 B per row on the fair-PK INSERT arm (−22.4 % of its serialization).** `FixedWidthCodec.SerializeRow` (both overloads) collected the column indexes and payloads of the values that have to go to the overflow arena in a fresh `List<int>` + `List<byte[]>` pair per row: two list objects plus their first backing arrays, measured at **158.4 B/row** — more than the record itself on a 6-column schema. The pair is now rented per thread (`[ThreadStatic]`, cleared in a `finally`, with a private pair for the nested-call case), so the codec's call surface and the `WriteMany` call shape are unchanged and a row whose values all fit inline never touches it. Measured with `--pk-profile-insert` (100,000 rows via 10 `db.InsertBatch` calls, tuned plaintext fixed-width, default engine): `encode` **7,058,333 → 5,474,352 B per batch call** (`validate`, which nests it, moves identically); allocation is the load-independent column, and the timed arms read 78,438 → 81,638 ops/s in the same two runs, which is recorded and not claimed as the verdict. The profile split that named it is kept: `encode-layout` (**0 B/row** over 100,000 calls — the layout is cached per table, so "layout computation" is refuted as the cost) and `encode-scratch` (**48 B/row**, the arena-bound payload array, which is output rather than scratch because `OverflowArena` caches it and serves it back from `Read`).
- **The encrypted UPDATE locate no longer copies every record's ciphertext frame before decrypting it — 431 → 279 B per record (−35 %), and the encrypted arm's per-record allocation is now identical to the plaintext arm's.** `Table.TrySlicePayloadFromFile` sliced the AEAD frame out of the whole-file snapshot into its own array and then decrypted it, so every located row allocated two arrays (ciphertext copy + plaintext) instead of one; the encrypted contiguous fixed-width path did the same. Two additive members remove the copy: `IStorage.DecryptRecordPayload(byte[], int, int)` and `ICryptoService.Decrypt(byte[], ReadOnlySpan<byte>)` — both with defaults (`null` / copy-and-delegate) so any other implementation keeps the copy path, and the plaintext arm's code path stays byte-identical so it remains a within-run control. Measured with `--dual-mode` + `SHARPCOREDB_MAIN_PROFILE_UPDATE=1` (10,000 updates per arm, 6 reps): `row-locate-index` on the **default (encrypted)** arm **4.1 MB → 2.7 MB per batch** (`431 → 279 B/call`) while the **raw (plaintext)** arm is unchanged at 279 B/call. The per-record **AEAD open itself stays** — it is the encryption contract — and the whole-file snapshot (12.6 MB read for ~1.5 MB touched) remains the coarser, unmeasured knob.

- **An in-place UPDATE read the record a second time — a whole-row decode, 623 B per row on the default no-PK job — purely to recover the old values its index maintenance removes, and on a fixed-width record it read them *after* the patch had freed the overflow block that held them.** The branch now captures those values **before** the patch, reading only the updated, hash-indexed columns: legacy records by walking the encoded fields, fixed-width records from the layout through the same reader the fixed-width deserializer uses. Measured on the default job (encrypted, no PK): `row-decode` fell from **623 → 144 B/call (−77 %, 6,0 → 1,4 MB per 10.000-row update batch)** with the call count and the index behaviour unchanged, and the 144 B is the decoded key string itself. Two behaviour details come with it: an updated indexed column set to **NULL** now drops its superseded entry and adds nothing — the rule the append path already applied and the fast-path branch did not — and an unwalkable record keeps the whole-row decode as a fallback rather than silently skipping index maintenance. Ops/s is **not** claimed: the paired 3-rep measurement straddles (batch ÷ SQLite 0,190–0,327 before, 0,189–0,368 after), so the change is accepted on the allocation column. Core suite 2051 / 0 failed / 16 skipped, `--gate` PASSED (exit 0, all eight metrics `ok`). The candidate correctness defect this code shape suggested — a stale index entry surviving because the old value could not be read — was **refuted by measurement** (`GetHashIndexStatistics(...).TotalRows == 1`, `FindByIndex(old) == 0`, `FindByIndex(new) == 1` after the update, on both builds) and is recorded as refuted rather than fixed blind.

- **The write-path profiler now attributes the batch UPDATE pass end to end (≥ 90 %, the plan §2 acceptance), and the remainder it used to leave un-attributed turned out to be one-time cost inside the benchmark's window rather than per-operation work.** Three stages were added — `op-setup` (the per-operation head of `UpdateMultipleCore`: key resolution, the fast-patch gate, the touch-the-index scan), `batch-prep` (the operation re-listing **both** entry points perform before the shared core) and `db-flush` (the caller's explicit `Database.Flush()`, which the harness calls inside its timed window) — and `wal-flush`, which the plan's §2 recorded as having **no writer anywhere in the codebase**, got its first writer (the WAL-batch-buffer half of that flush). Measured on the default no-PK `docs` job, SQL-free batch route: **81,4 % attributed cold (1 rep, no warm-up) against 92,7 % (plaintext) and 98,8 % (encrypted) warm with one discarded warm-up rep**, and the per-operation head the previous reading named as the remaining lever is **0–24 B and 0,8–2,0 ms per 10.000 operations**. The load-independent columns are unchanged and now priced: the entry points' re-listing is **320.112 B per batch** and the explicit flush **0,3 ms** of which the WAL half is **0,0 ms**. Diagnostics only — no engine behaviour, record format, durability or encryption path changed, and the stages cost nothing when the profiler is off (core suite 2051 / 0 failed / 16 skipped, canary filter 175 / 0, `--gate` PASSED on the documented re-run after one INCONCLUSIVE run caused by machine load).

- **The arm-B reference band the performance plan tracked for its encrypted default posture was two measurement generations out of date, and tracking it made a correct engine read as a 20–40 % UPDATE/DELETE regression.** `docs/performance/INSERT_UPDATE_PERFORMANCE_PLAN.md` §0.1 decision 10 recorded the `--pk-default` no-regression obligation as INSERT 0,70× / READ 0,57× / UPDATE 0,48× / DELETE 0,59×, measured while the benchmark left the **SQLite** arm allocating a command and two parameters per row. A second generation (0,82 / 1,12 / 1,05 / 0,98), taken once discarded warm-ups and paired interleaving landed, made UPDATE look like near-parity — and it was the comparator, not the engine: the moment SQLite got the same one-prepared-command correction our arm had already received, its own PK UPDATE/DELETE references jumped **3,05×** (288.108 → **878.557** and 385.116 → **1.172.704**) while ours moved +19 % / +11 %, and the cells landed at **INSERT 0,83× / READ 1,10× / UPDATE 0,39× / DELETE 0,41×**. Re-measured **2026-09-27** on the current build the same cells read **0,81–0,87× / 1,01–1,03× / 0,39× / 0,31–0,35×** (two runs, three paired reps each, arm order alternated) — a reproduction of the corrected reading, not a regression — while our own absolute columns are equal or better than the 2026-09-24 run everywhere they can be compared (`--pk` fixed-width plaintext UPDATE 318.799 → **426.821**, DELETE 416.411 → **629.453**, READ 114.004 → **157.161**). Decision 10, its §8e close note and `BEAT_SQLITE_ALL_AXES_PLAN.md` §1.2 now carry the symmetric-protocol cells and mark the older ones superseded, so the three documents agree. Same-session verification: core suite **2051 / 0 failed / 16 skipped**, six provider suites **319 / 0 failed**, `--gate` **PASSED (exit 0, all eight metrics `ok`)**.
- **Zstd-compressed blocks no longer round-trip through a stream — 2.480 → 0 B of managed allocation per 4 KB block and 33.896 → 0 B per 64 KB block, with the returned frame the only allocation left.** `BlockCompressor.Compress` wrapped every Zstd block above `CompressionThreshold` in a `MemoryStream` + `ZstandardStream` pair, each with its own buffers; it now uses a thread-static `ZstandardEncoder` (`Reset()`-ed per block), fills a destination rented from `ArrayPool<byte>.Shared` and sized by `GetMaxCompressedLength`, and falls back to the unchanged stream path if the encoder does not finish in one call — so a sizing surprise costs a slower block, never a truncated one. **The compressed bytes change:** the frame the span encoder emits is not byte-identical to the stream wrapper's (measured at quality 5: 83 → 77 bytes on a 4 KB block, 784 → 785 on a 64 KB one), so a database with `BlockCompression = Zstd` writes different — still standard — Zstandard frames. Both directions remain readable and are pinned by tests: blocks written by earlier builds still decompress through `BlockCompressor.Decompress`, and frames written now stay readable by a plain `ZstandardStream`, i.e. by an older build. Brotli and GZip keep the stream path, decompression is untouched, and the codec runs before encryption, so no durability or encryption guarantee is involved. `CompressionLevelTests` gains five Zstd facts, including the allocation ceiling as a red→green guard.


- **The batch INSERT path's hash-index maintenance no longer rebuilds its key map once per batch — `hash-index` 4.611.325 → 3.530.478 B per 10.000-row call (−23,4 %) and the whole 100.000-row INSERT pass 1.438 → 1.330 B/row (−7,5 %).** `HashIndex.AddBatchKeys` pre-sized its `Dictionary<object, List<long>>` with `EnsureCapacity(Count + keys.Length)` on every call, and a hint computed from the *growing* count leaves the map with zero headroom, so each batch reallocated the entry and bucket arrays again: ten 10.000-key batches meant ten grow-and-rehash passes, ~12,6 MB of garbage per index per 100.000 rows and O(total keys) of copying per call — quadratic across a batched insert loop. The hint (and the helper behind it) are gone, so `Dictionary`'s own amortised doubling applies. Measured on the 100.000-row INSERT arm with three interleaved reps per binary, the pre-change binary built from the stashed source outside the repository: `hash-index` 4.611.244 / 4.611.240 / 4.611.325 → 3.530.478 / 3.530.478 / 3.530.480 B per call, `index-maint` 5.425.083 → 4.344.239 B per call, allocation reproducing to a few bytes between runs of the same binary. The residue against the dictionary-ordered INSERT arm is now exactly that arm's key-slice array (80.016 B = 8 B/row), which is what closed the array arm's 116 B/row gap to it. An intermediate geometric hint was measured too (3.817.030 B/call) and dropped — it allocates more than no hint for the same result. **No throughput claim:** the three paired comparisons sit inside this machine's noise band (medians 194,1 K against 191,1 K ops/s, per-binary rep spread 7–11 %), so this is an allocation win with no measured time regression. `HashIndexTests.AddBatchKeys_EqualSizedBatches_DoNotRebuildTheKeyMapPerBatch` fails against the pre-change code (the fourth batch allocated 411.784 B against the third's 372.416 B — a rebuild per batch) and passes after.
- **The dictionary-free batch INSERT is now attributed end to end instead of showing 62 % of its pass.** `Database.InsertBatch(table, rows, columns)` — the overload `PreparedInsertStatement` and `SHARPCOREDB_BATCH_DML` route through — carried no write-path-profiler stamps at all, so that arm's profile could not say where its time went (`index-maint` at 43,6 % with no `validate`/`encode` row beside it). It now stamps `Validate` and `RowLocate`, with `ValidateOnly` and `Encode` inside its helper, mirroring the dictionary overload. The four extra `Stamp`/`Add` pairs cost nothing measurable (interleaved 4-run A/B: 0,59 / 0,50 s before against 0,53 / 0,54 s after) and the attributed total moves 344,7 → 632,2 ms precisely because the invisible stages are now measured; the total exceeding the pass is pre-existing nesting in the report (the dictionary arm reads 740,6 ms over a 0,66 s pass), and `validate` decomposes as `validate-only` + `encode` (153,1 = 58,8 + 92,8 + 1,5 ms). Pinned by `WritePathEntryPointCoverageTests.DictionaryFreeBatchInsertPath_IsAttributedOnEveryStage`, which records nothing against the pre-change source.

## [2.1.0] - 2026-10-10

> The RC.3 line below, promoted to the main branch as **2.1.0**: `master` is the net11.0 / C# 15
> line and the net10.0 / C# 14 line is parked on `release/v2.0`. **The promotion commit itself** changes
> the release identity and the metadata that ships with it, and nothing else — the engine work between the
> `v2.1.0-RC.3` tag and this one had already landed on the line and is recorded in the `[Unreleased]` bucket
> above, whose entries up to the `v2.1.0` tag are part of these packages. Procedure and
> gates: [`net11/PROMOTION_TO_MAIN.md`](net11/PROMOTION_TO_MAIN.md). Verified on the promoted tree:
> build 0 errors and **2,383 tests / 0 failed / 0 errors / 0 skipped** across the four CI suites
> (core 1,995 · VectorSearch 248 · EF Core 116 · linq2db 24). **Published to NuGet.org on 2026-10-10**:
> the `master` push published **25 packages at 2.1.0** — every project that is packable (the `v2.1.0`
> tag added the container image and the gates; its `publish` job is skipped for a tag ref);
> `SharpCoreDB.Server` ships as the server image (`<IsPackable>false</IsPackable>`) and has
> never been a package. The same push produced the parked line's first pipeline run; see
> [`net11/PROMOTION_TO_MAIN.md`](net11/PROMOTION_TO_MAIN.md) §Outcome.

### Changed

- **The version metadata says `2.1.0` everywhere it ships.** `SharpCoreDBVersion` in
  `Directory.Packages.props`, all 46 packable `.csproj` `<Version>` fields, the Dockerfile `VERSION`
  argument, the README install commands (20 sites) and the version lines in `docs/INDEX.md`,
  `docs/PROJECT_STATUS.md`, `docs/net11/UPGRADE.md` and `README.md`.
- **The shipped NuGet metadata no longer describes a release candidate.** 22 `<PackageReleaseNotes>` —
  stamped `v2.1.0-RC.3`, 17 of them linking to the `release/v2.1.0.0-RC.3` branch — now read
  `v2.1.0 (2026-10-10)` and link to `master`; the 21 `NuGet.README.md` files that are packed into the
  packages (25 × `2.1.0-RC.3` and 37 × `v2.1.0-RC.3`, including the `dotnet add package --version …`
  commands a reader copies from the package page) name 2.1.0.
- **The package descriptions and tags name the line that actually ships.** ~20 `.csproj` files
  advertised `.NET 10` / `C# 14` / `net10` / `csharp14` in `<Description>` or `<PackageTags>`; the one
  EF Core description that still claimed compatibility with SharpCoreDB 1.7.1 now names 2.1.0.
- **Docs that called the line a release candidate are corrected** — `docs/FEATURE_MATRIX.md`
  (header, status and toolchain rows), `docs/Vectors/README.md` and `docs/graphrag/README.md` status
  and install lines — and `docs/CHANGELOG.md`'s coverage entry no longer points at the deleted
  `ci-net11.yml`.

### Fixed

- **The parked net10.0 line had no pipeline of its own.** A workflow is loaded from the ref being pushed,
  so `ci-net10.yml` on `master` can never run for a `release/v2.0` push or a `v2.0*` tag, and the parked
  branch's own `ci.yml` triggers on `master`/`develop` only — so its branch pushes and PRs were
  unbuilt. The operative copy is prepared on `fix/net10-parked-ci` (merge it fast-forward into
  `release/v2.0`; see [`net11/PROMOTION_TO_MAIN.md`](net11/PROMOTION_TO_MAIN.md)). Its SIMD gate is left
  to an owner decision, because the parked line still carries 33 banned `Vector<T>` usages in
  `src/SharpCoreDB/Query/SimdFilter.cs`.

### Removed

- **`package_inventory.json`** — generated `dotnet list package --include-transitive` output from an old
  checkout (absolute `D:/source/...` paths, the whole family at `net10.0`, 10.0.9-era dependency
  versions) and referenced by nothing in the repository. It can be restored as a historical snapshot
  with `git checkout f841de22 -- package_inventory.json`.
- **Two inert `net10.0` / `net8.0` -conditioned `PackageReference`s in `SharpCoreDB.Provider.YesSql`** —
  dead since the project became net11.0-only, and inert in the packed `.nuspec` as well.

## [2.1.0-RC.3] - 2026-09-17

> Full release notes: this section is the record (the separate `2.1.0-RC.3_WHAT_CHANGED.md` report was removed
> on 2026-12-15 and its content lives here).
> Scope: the net11.0 / C# 15 release candidate line (`release/v2.1.0.0-RC.3`), validated by
> **2,897 tests across 16 suites (0 failed, 0 errors, 16 skipped)** plus the full benchmark arm set.

### Fixed

- **AES-GCM ciphers were shared across threads — a data-integrity defect off Windows, found by the Linux CI job and fixed by making every cached cipher thread-affine.** `CryptoService` cached one `AesGcm` per key and `AesGcmEncryption` cached one per instance, and both are long-lived objects used from several threads (`CryptoService` is a DI singleton; `DatabaseFile`, `PageEncryption` and the single-file provider each hold one `AesGcmEncryption`). That was wrong on every platform except Windows: dotnet/runtime#53320 states that "AesGcm.Encrypt is thread-safe on Windows but not on other operating systems", with "corruption of the managed buffer, corruption of the underlying native handle, or even nonce reuse (which would destroy GHASH)" among the failure modes. The repository's own two concurrency tests proved it — `CryptoServiceNonceTests.Encrypt_IsThreadSafe_AndNoncesStayUniqueUnderConcurrency` and `AesGcmEncryptionNonceTests.OneInstance_IsSafeUnderConcurrentUse` failed on `ubuntu-latest` with `CryptographicException : Error occurred during a cryptographic operation` out of `AesGcm.EncryptCore` while passing on Windows — and a standalone repro on WSL Ubuntu 24.04 (OpenSSL 3.0.13) pins the mechanism: one shared `AesGcm` across 12 threads fails with `OpenSslCryptographicException: error:1C800066:Provider routines::cipher operation failed`, one instance per call succeeds. Both caches are now keyed by thread (`CryptoService` by (key, thread), `AesGcmEncryption` per thread), which keeps the measured key-import win (0.69 µs of a 1.34 µs `Encrypt` call) with no lock, no contention and no cross-thread native handle. Verified: the CI-filtered suite is **1813 tests / 0 failed / exit 0** on Linux and the core suite **1916 / 0 failed / 16 skipped** on Windows, with five consecutive green Linux runs of the nonce tests.
- **`CryptoService.ResetEncryptionCounter` could pair a pre-reset counter value with the post-reset nonce prefix.** The counter was incremented first and the prefix read afterwards, so a reset landing between the two produced a (new prefix, old-sequence counter) nonce that a later call could legitimately repeat under that same prefix — a GCM nonce repeat, the failure that class documents as defended. `Encrypt` now reads the pair with a seqlock (re-read the prefix after the increment and retry if it changed), so a reset inside a call can no longer mix the two; the hot path pays one cached load.

### Added (Munarium-inspired features — net11.0 / C# 15)

- **Content-verified immutable artifacts**: `ArtifactManifest`, canonical SHA-256 `artifact_id`, `IVerifiableIndex` with `Verify()` and `BuildResult` (Success/VerificationFailed/LimitExceeded). `Verify()` is content-addressed, so tampering with any manifest field is reported as `VerificationFailed`. Inspired by munarium-datastore `model.rs`, `canonical.rs` and `verify.rs`.
- **Hybrid fusion**: `HybridFusionAlpha` in `VectorSearchOptions` for balanced lexical + vector scoring (0.0–1.0). Recorded in the artifact manifest; wiring the weighted scorer into GraphRAG ranking is still open (Phase 3, partial).
- **DiskANN index**: `DiskAnnIndex` + `DiskAnnConfig` — a real **Vamana** graph (seeded R-regular init, greedy search, robust prune with α=1.2, medoid entry point) with `MeasureRecallAgainstExact` for crossover testing. Inspired by `vector_diskann.rs` and `tests/vector_crossover.rs`. Implements `IVerifiableIndex`.
  - **Tuning knobs**: `MaxNeighbors` (R), `ConstructionSearchListSize` (L_build), `QuerySearchListSize` (L_search floor), `Alpha`, `BuildPasses`, plus a per-query beam override `Search(query, k, searchListSize)` so recall/latency can be traded per query without rebuilding the graph.
- **SQL DDL**: `CREATE VECTOR INDEX … USING DISKANN` is recognised by the parser, stored as table metadata, and now builds a real `DiskAnnIndex` through the optimiser (see Fixed below).

### Added (INSERT performance — opt-in buffered appends)

- **`DatabaseConfig.EnableBufferedAppends` (default `false`)** — single-row `INSERT`s can now share the in-memory append buffer the transaction path already uses, so N rows cost **one** open/write/close per flush boundary instead of a write-through `FileStream` open/close *per row* (measured ~512 µs → ~4.5 µs per 64-byte record for the write itself). `AppendBufferFlushThresholdBytes` (default 1 MB) and `AppendBufferFlushIntervalMs` (default 10 ms) bound the durability window and the memory footprint. **Measured end-to-end** (2000 single-row `INSERT` statements through `ExecuteSQL`, Release build): raw **732 → 18,775 INSERT/s (25.6×)**, default encrypted posture **974 → 23,822 INSERT/s (24.4×)**. The residual is the SQL/engine path (~50 µs/row), not the I/O — the 0.43 µs/record storage ceiling still needs a batch API.
- **Correctness of buffered rows is explicit, not assumed** — a buffered row is visible immediately: point lookups overlay a `position → payload` index over the buffer (the shape that already existed for buffered *overwrites*) and `ReadAllRecords` appends the buffered tail in offset order (also covering a file that does not exist yet because its first rows are still buffered). Every structural boundary flushes first — `Database.Flush()`, commit, `BeginTransaction`, compaction, fixed-width migration, overflow-arena compaction, `DROP TABLE`, dispose — because those operations replace or delete the file the buffered offsets were computed against. Guarded by `BufferedAppendTests` (14 tests: read-your-writes, threshold auto-flush, flush + reopen, rollback keeps pre-transaction rows, compaction keeps every row exactly once, `DROP TABLE` does not recreate the file, and a test that pins the default configuration as unbuffered).

### Changed

- **The fixed-width record layout now inlines short variable-length values by default (`DatabaseConfig.FixedWidthInlineValueBytes = 16`, was 0).** A fixed-width record stores String/Blob columns as a 5-byte `[null-flag(1)][overflow offset(4)]` slot, so at capacity 0 *every* variable-length value, however short, cost an overflow-arena write. At 16 the slot becomes `[null-flag(1)][offset(4)][inline length(2)][inline payload(16)]` — still a constant size per schema, so the position-stable record and every in-place update and delete fast path are unaffected — and a value that fits is written in the slot. **Measured on the batched multi-row INSERT shape (1,000 rows/statement, median of 5): 62,545 → 70,145–74,634 rows/s (+12 % to +19 %), 15.99 → 13.40–14.26 µs/row, 4,943 → 4,348 B allocated per row, and the overflow arena halved (1,006,670 → 488,890 B).** **The cost is space:** every variable-length column reserves `2 + 16` bytes per record, so that schema's table file grew 2.4× (760,000 → 1,840,000 B), and a value *longer* than the capacity pays the reserve as well as its arena write. Set `FixedWidthInlineValueBytes = 0` to restore the historical layout byte for byte.
  **Upgrade-only, and safe because the layout is self-describing.** The capacity is persisted per table on both storage paths — the multi-file metadata DTO and the single-file `TableMetadataEntry`, where it was carved out of the entry's *reserved* bytes, so the entry size and every field offset are unchanged — and a reopened database decodes with the capacity its records were **written** with rather than with whatever the opening config says. A database created under the old default therefore keeps its capacity-0 layout and needs no rewrite, while tables created from now on get 16. There is no downgrade path: an older build reading a new file would misread its inline slots. This also fixes a defect in its own right — before it, a table created with a non-zero capacity came back from a reopen decoding every inline slot as an arena offset and returning `DBNull` (`FixedWidthInlineValueTests.Reopen_KeepsInlineAndOverflowValues`, previously skipped, now passes).
- **`DatabaseConfig.WalDurabilityMode` now governs the table append, so `Async` means asynchronous.** Both append entry points hard-coded `FileOptions.WriteThrough`, so a caller who explicitly chose `DurabilityMode.Async` — which the `HighPerformance`, `BulkImport`, in-memory and read-heavy presets all select, each documented as trading durability for speed — still paid a synchronous write per record, and `EnableBufferedAppends` was the only route to the append buffer. `Async` now engages that same buffer, with the same `AppendBufferFlushThresholdBytes` (1 MB) / `AppendBufferFlushIntervalMs` (10 ms) bounds and the same flush boundaries: `Database.Flush()`, a commit, `BeginTransaction` (which flushes what is already buffered, so a rollback cannot discard rows the caller holds positions for), compaction, fixed-width migration, overflow-arena compaction, `DROP TABLE` and dispose. **The default is unchanged** — `WalDurabilityMode` defaults to `FullSync`, which stays write-through per record, so no existing database silently gains a durability window, and `EnableBufferedAppends` remains the explicit opt-in for callers who keep `FullSync`. **The trade, stated plainly:** with `Async`, rows still in the buffer are lost by a process crash as well as by power loss — they have not left managed memory. A previous note in the plan said "a process crash is already safe (the OS cache survives it)"; that is true of the write-through path and **not** true of the buffered one, and the plan is corrected. Guarded by `AsyncDurabilityAppendTests` (12 cases: read-your-writes before any flush, durability across a reopen after `Flush()` and after a commit, the overflow arena resolving its blocks after a reopen on a fixed-width table, the `BeginTransaction`/rollback ordering asserted at the storage level, a `DROP TABLE`/recreate boundary, and the counterpart assertion that `FullSync` is still not buffered).
- **Table data is now encrypted at rest by default.** `DatabaseConfig.EnableAtRestRecordEncryption` defaults to `true`, so a new database protects its table payloads — records *and* the overflow arena — with per-record AES-256-GCM, alongside the metadata and transaction files that were already encrypted. Previously the default encrypted the metadata while leaving the user's data on disk in the clear: the cost of protection without the guarantee. `NoEncryptMode = true` stays the single, documented raw-speed opt-out (every file plaintext). Measured cost of the default versus that opt-out: ≈1.11× CREATE/INSERT, no measurable UPDATE penalty on the contiguous paths, roughly double the file size for the per-record GCM framing, and one whole-file decrypt per full-scan-shaped query. Existing plaintext databases remain byte-for-byte readable and are never mixed with encrypted records; their tables are upgraded to the encrypted format when they are compacted. Guarded by `EncryptionCoverageTests`, which fails if the default ever stops protecting table payloads.
- **`DELETE` now defers its index maintenance by default.** `DatabaseConfig.EnableDeferredDeleteIndexes` defaults to `true`: a DELETE writes the durable tombstone and skips the per-key primary-key B-tree and hash-index removals, deferring them to the reopen rebuild — or, if `DeferredDeleteIndexThreshold` is crossed, to the next non-transactional delete. That threshold's default is deliberately high (100,000) because the rebuild is a full index pass, not an incremental one. Readers are unaffected — a point lookup already treats a tombstoned position as absent, and insert-time uniqueness verifies the stored position is live before rejecting a re-INSERT. The observable difference is that `GetHashIndexStatistics` counts tombstoned entries until the index is rebuilt; set `EnableDeferredDeleteIndexes = false` for the eager behaviour. Full details and measurements under Performance below.

### Fixed

- **A table with an inline capacity lost every inlined value on reopen.** `FixedWidthInlineValueBytes` (plan §4b) is part of the fixed-width record layout, but the layout was computed from the database *config* at decode time — and the reopen path rebuilds each table by JSON-deserializing the `Table` from metadata, so no config survives. A table created with a 16-byte inline capacity therefore came back reading its slots at capacity 0, decoding the inline marker (flag 2) as an overflow-arena offset and returning `DBNull` for every value that had been stored inline; rows inserted *after* the reopen round-tripped correctly, which is what made the defect look inconsistent, and no factory probe fired because the table is built from metadata rather than by a factory. The capacity is now persisted with the layout flag — a settable `Table.FixedWidthInlineValueBytes` (seeded from config at construction, clearing the cached layout on set), the same field on `TableMetadataDto`, and its write in `Database.Core.cs` — so the record layout is **self-describing**: the stored layout is always the one used to decode. Backward compatible by construction, since metadata written before this change has no such field and 0 is the historical layout. `FixedWidthInlineValueTests.Reopen_KeepsInlineAndOverflowValues` is un-skipped and passes (baseline: 17 skipped → 16). This was the acceptance criterion for enabling §4b, whose inline capacity measures **+19.3 % rows/s, −16.2 % µs/row and −12 % allocation** on the batched multi-row INSERT shape (1,000 rows/statement, median of 5), at the cost of a 2.4× larger data file on that schema.
  ⚠️ **The follow-up default change is not part of this fix, and it is blocked on one path.** Making 16 the default was attempted and reverted the same day: it breaks the **single-file (`.scdb`)** variant of the reopen round-trip matrix, because that format still takes the capacity from the opening config rather than storing it — so `SingleFileTable.IsFixedWidthDataBlock`'s record-length test fails on a block whose capacity disagrees, the block falls through to the legacy JSON branch, and `EnsureCacheLoaded` throws `JsonException: '0x14' is an invalid start of a value` on a binary record. That is the same class of defect this entry fixes, one layer out. Persisting the capacity in the SCDB format is the prerequisite, and `Default_InlineCapacity_IsPinned_AndZeroKeepsTheHistoricalLayout` pins the current default so the flip has to be deliberate rather than accidental.
- **The batched append path allocated 64 KiB per call whatever it was writing.** `Storage.AppendBytesMultiple` opened its write stream with a hard-coded `bufferSize: 65536`, and the overflow arena calls that path **once per row** with a single ~46-byte block — so a per-row `INSERT` on a fixed-width table allocated a 64 KiB buffer per row in order to write 46 bytes. Measured over a 20,000-row per-row-statement pass: **76,462 B allocated per row and 244 gen0 collections** before, **15,023 B and 49** after, with `arena-append` falling from 65,856 to 4,416 B/call. The buffer is now sized to the payload and clamped to 4096..65536, so small writes stay buffered and a genuine multi-row batch keeps the coalescing it had (a ~3,000-payload batch still receives 65,536). Durability, file sharing and the record format are untouched. The wall clock on that shape is unchanged and is expected to be: it is bound by the per-value open and flush-to-disk, so this is an **allocation and GC win (5×) rather than a speed win** — the speed story for that posture is `EnableBufferedAppends`, measured at 34×. Found by splitting the append with new `append-open`/`append-write` profiler stages after the per-call allocation had been cross-checked against the single-value path, which showed 4,371 B/call for the same method.
- **The query cache's capacity gate read `ConcurrentDictionary.Count` on every miss, and on a workload whose statements all differ that cost 25 µs per statement.** `Count` is not O(1) — it takes the dictionary's locks and counts every entry — and `QueryCache.GetOrAdd` consulted it on each miss, so a per-row `INSERT` with distinct literals (20,000 distinct statements, one per row) paid a full locked count of a ~1,024-entry dictionary per statement. The gate now reads an `Interlocked` counter, incremented on a successful `TryAdd` and decremented per successful eviction removal, reset in `Clear`; `GetStatistics` still reports the dictionary's real count. **Measured on that shape:** 17,332 → **39,269 rows/s** (2.27×), 57.70 → **25.47 µs/row**. Neutral where it should be — the batched shape (1,000 rows/statement) 58,205 → 56,672 rows/s, the default job's SQL path 94,022 → 92,434 INSERT and 67,811 → 67,524 UPDATE, and the `--pk` fair-PK fixed-width UPDATE 55,578 → 56,885 — because those arms bind by parameter (identical statement text) or use one statement per batch, so the gate never fired. The profiler attributed 25.3 of the 26.2 µs of previously unaccounted per-statement time to the tokenisation region that wraps this lookup, while the `Split` it is named after costs ~0.2 µs. Guarded by the full core suite (1915 tests).
- **A batch `INSERT` rejected a re-INSERT of a just-deleted primary key** — with deferred DELETE index maintenance (on by default), a DELETE leaves the PK B-tree holding an entry whose target is a tombstone, and the batch-insert validator read that B-tree directly (`Table.CRUD.cs`, `ValidateBatchPrimaryKeysUpfront` — both the `object[][]` and the `List<Dictionary>` overload) and treated any hit as a live key. A delete followed by a *batch* `INSERT` of the same key therefore threw `InvalidOperationException: Duplicate key value '…' violates unique constraint on primary key`, while the single-statement path accepted the identical operation. `ExecuteBatchSQL` routes `INSERT`s of **any** row count to that validator, which is how every outbox requeue/reset hit it (`SharpCoreDB.CQRS.Tests.SharpCoreDbOutboxStoreTests.RequeueDeadLetterAsync_*`). Both overloads now use the liveness-aware `IsPrimaryKeyTaken` that the other insert paths — and this feature's own documentation, which already promised that "insert-time uniqueness verifies the stored position is live before rejecting a re-INSERT" — specified: no reclaim is needed, because `BTree.Insert` overwrites the value of an existing key, and the extra liveness read only happens for a key that is actually present, so the happy path is unchanged. Guarded by `DeferredDeleteIndexTests.DeferredDelete_ReinsertDeletedPrimaryKey_InBatch_Succeeds` (both storage postures) and `DeferredDelete_DefaultConfig_ReinsertInBatch_Succeeds`; reverting the fix fails exactly those three cases and nothing else.
- **`CREATE TABLE; INSERT; DROP TABLE` failed on Windows in the default configuration** — with at-rest encryption enabled (the default), dropping a table that had received at least one row threw `IOException: The process cannot access the file ... because it is being used by another process`, while the identical sequence passed with `NoEncryptMode = true`. The DROP path validated the data file by opening it with `FileShare.None`, and on Windows an exclusive open is refused by *any* live handle — including the read handle SharpCoreDB itself caches for at-rest record files — even though the `File.Delete` that follows succeeds with those handles present. The probe now asks for the sharing a delete actually needs (`FileShare.ReadWrite | FileShare.Delete`), so genuine locks still throw and are retried by the existing backoff loop; the identical probe in the CREATE path is fixed the same way.
- **The first `INSERT` pinned a read handle on the data file for the lifetime of the database** — the once-per-file write decision (does this file already carry the encrypted magic header?) used the *per-read* cached-handle probe, so an at-rest database kept a live read handle on every table it had inserted into, which also blocked the DDL exclusive-open probe above. The decision — memoised per path, so it is not a hot path — now opens the file briefly and closes it, while the per-record read probe keeps its cache.
- **An at-rest database could not be scanned** — with `EnableAtRestRecordEncryption = true` a whole-table scan (and `COUNT(*)`) returned **zero rows**, in-session and after a reopen, while primary-key lookups kept working. The scan compared each record's offset in its decrypted buffer against the PK index's physical file offsets, so every row was misread as a superseded version; the parallel scan and the `StructRow` scan had the same shape, and the hash indexes — rebuilt from that scan — came back empty after a reopen. Scans now receive the records' physical offsets, so scans, counts and index rebuilds are correct on encrypted files.
- **`WHERE <numeric column> = <literal with decimals>` matched nothing** — a simple numeric equality compared the row value's *text* against the literal, so `score = 5.0` could never match a stored 5.0 (`double.ToString()` yields `"5"`) while `score = 5` matched by accident, and the ordering operators parsed literals with the machine's culture (a decimal literal did not even parse under a comma-decimal culture). Numbers are now compared numerically against an invariant-culture parse of the literal; string comparisons are unchanged.
- **A hash index built on a fixed-width table missed rows** — `CREATE TABLE` registers a hash index for every column, and the lazy build decoded fixed-width records with the variable-length parser, so on a default table only the rows that happened to parse were indexed: `WHERE <non-unique column> = value` returned **a single row instead of every match**, and the build stopped at the first tombstone, hiding every live row behind a deleted one. The build now decodes with the layout the records were written in and skips tombstoned and empty slots.
- **With `EnableAtRestRecordEncryption = true`, indexed lookups, struct queries and compaction were broken** — three defects of the opt-in flag itself: the lazily built hash index came out **empty** for an at-rest file (the build walked the raw file and read the 8-byte magic header as a record length), so every indexed lookup missed; `GetAllRecords` reported **buffer** offsets where every caller resolves records by **physical** offset, so the `StructRow` numeric/SIMD paths filtered every row away; and `CompactStorage` matched its active set against the decrypted buffer walk, so **compaction dropped nearly every row** of an at-rest table — and would have rewritten it as plaintext. All three now go through the decrypting, physical-offset-aware read path. Those fixes took the flip of the at-rest default from **≥45 test failures to zero**, which is what made it safe to ship as the default (see **Changed** above).
- **`USING DISKANN` silently built a `FlatIndex`** — `VectorQueryOptimizer.BuildIndex` fell through to the `Flat` default arm for the `"DISKANN"` string, so the DDL produced an exact scan behind a DiskANN-shaped name. `DISKANN` now maps to `VectorIndexType.DiskAnn`.

### Performance

- **The SQL DML path no longer warms a plan cache that nothing reads — 59.64 → 51.29 µs per standalone statement, allocation 9.75 → 8.32 B/row.** `Database.ExecuteSQL` called `GetOrAddPlan(sql, …, INSERT/UPDATE/DELETE)` on every statement and **discarded the result**, and nothing anywhere reads a DML plan entry: `CachedPlan` is consumed in exactly two places (`Database.Core.cs:939`, the struct-query path, and `ExecuteQuery`, both SELECT paths) and the only reader, `TryGetCachedPlan`, has **no callers at all**. So for DML the whole chain was cost without effect — and it was self-defeating as a warm-up too, because the cache key is built from the normalized SQL *including literal values* (`GetNormalizedSql` collapses whitespace but not literals), so statements that differ only in their literals miss every time while the cache accumulates one unusable entry per distinct statement. Each statement paid a normalized copy, a cache key, a `Split` of the whole statement, a `CachedQueryPlan`, a cache insert and a `DateTime.UtcNow`. Removed from both `ExecuteSQL` overloads; the statement classification that existed only to feed it went with it. The SELECT path keeps its cache, which is consumed and does hit. Measured with `--multirowinsert` at 1 row/statement (median of 5) through the write-path profiler: `parse` fell from **465.8 ms across two stamps to 71.0 ms across one** — ~21 µs of per-statement warm-up replaced by 3.55 µs of actual parsing. Making DML plans *useful* would be a feature rather than this change: the DML path is handed raw SQL, not a plan.
- **PageBased `UPDATE` now has a profile, and it refutes both earlier explanations: most of the cost is in code with no instrumentation.** `--pk-profile [--engine=…]` gives the `--pk` harness the treatment `--multirowinsert` already had — one untimed pass of the UPDATE arm with the write-path profiler on, report printed, timed arms untouched. Back to back in one session the trap reproduces at **3.4×**: AppendOnly **13.38 µs/update (74,757 ops/s)** against PageBased **45.84 µs (21,815 ops/s)**, with the absolute values contention-affected so that it is the ratio and the shares that mean anything. AppendOnly attributes ~79 % of its time — `row-locate` 51.5 % (a single call: the contiguous in-place path), `commit` 29.7 %, `parse` 18.8 %. PageBased attributes only ~24 % — `arena-write` **60.3 %** of that (6.81 µs/update, allocating **2,829 B per update**), `parse` 17.3 %, `commit` 3.1 % — and `in-place-patch`, `engine-write`, `index-maint` and `encode` have **zero calls**, so roughly **34 µs/update sits in code with no stamp at all**. The measured arena traffic is also the first hard evidence for what §6 of the plan had recorded by reading alone: a PageBased update re-serializes the entire record — **2,829 B/update against the INSERT path's ~1.1 KB per row for the same record**. Instrumentation was then added to the batch-update core (`Table.BatchUpdate.cs`, five PageBased branches) and to `UpdatePageBasedRow` (`Table.CRUD.cs`) — every one of them previously emitted nothing — and **none of it fired for this arm**: the batch is dispatched *per statement* into `Table.UpdateAffectedCount`, whose contiguous, PK-lookup and raw-byte fast paths are all gated away from PageBased, so each of the 10,000 statements takes the generic per-op route (`SelectInternal` materialization plus a full re-serialize). The two regions still unstamped in that route are named in plan §6 with line numbers; stamping them is what splits the last ~75 % between materialization, serialization and the page write. **The first of them now has a number:** stamping the `SelectInternal` full materialization and its per-row re-search in `UpdateAffectedCount` gives `row-locate` **5.15 µs/update with 1,022 B/update allocated** on that arm, where a single 1.1 ms stamp had hidden the whole region — so attribution rises from ~24 % to **~31 %** (`arena-write` 8.4, `row-locate` 5.15, `parse` 3.2, `commit` 0.2), and the materialization turns out to be real but **not** the dominant cost. What remains is the generic per-op route *after* the resolve, which is the second region named here and is still unstamped: the PageBased write itself, which the `fastPatch` branch's `engine-write` stamp does **not** cover, because `fastPatch` requires `StorageMode.Columnar` and so never runs on this engine. **The remaining two suspects for the single-row INSERT cost were then stamped too, and both are refuted:** the per-row uniqueness probe is **0.26 µs/statement** (`row-locate`, 31 B/call) and the per-row index maintenance — PK B-tree insert, hash-index adds, B-tree row indexing — is **2.06 µs/statement** (`index-maint`, 1,032 B/statement), so ~30 µs/statement stays inside the `Dispatch` envelope and outside every stage; what is left uninstrumented there is the parser's own statement-execution glue (which the `Parse` stamp does not cover) and `Table.Insert`'s remaining bookkeeping (the unloaded/stale index scans and the per-row `RecordBatchInsert` call that lets a batch update be cancelled). **And a stamp added for the PageBased write missed, informatively:** the `else` of `TryUpdateInPlace` — append a new version, re-point the PK index — sits *inside* `if (StorageMode == StorageMode.Columnar)` (`:2517`), so it is Columnar-only and PageBased never reaches it, which is exactly why the new `engine-write`/`index-maint` stages did not appear on that arm. The PageBased write is therefore still unfound, but now **bounded**: it lies past the Columnar block, in code this session did not reach — the one remaining unknown in the PageBased UPDATE package, with the two stamps added here standing as real coverage for the Columnar update path. **It has since been located by reading past that block:** `Table.CRUD.cs:2627 else // PageBased` — `SerializeRowExact` on `:2629`, the write itself `engine.Update(Name, position, rowData)` on **`:2643`**, then either `RepointIndexesAfterRelocation` or in-place hash moves. Two stamps there (serialize → `Encode`, the engine call → `engine-write`) are all the PageBased arm still needs, so the search is closed and only the stamping remains. **And the last "concrete" suspect for the single-row ~30 µs died to a read rather than a run:** `RecordBatchInsert` (`Database/Transactions/Database.BatchUpdateTransaction.cs:316`) opens with `if (!_batchUpdateActive || primaryKey == null) return;`, so on a plain insert it is a bool test and a return — it cannot be the missing 30 µs. That leaves the unloaded/stale index scans in `Table.Insert` and the parser's `ExecuteInsert` glue as the only named candidates.
- **The A1 coupling is removed — `Async` means the WAL again and buffering is the explicit `EnableBufferedAppends` opt-in — worth +20 % to +67 % on the mixed workload and free for bulk.** The decision recorded above was taken and implemented: `Storage.BuffersAppends` is now `enableBufferedAppends` alone (the `|| asyncAppends` term and its field are gone), the bulk-oriented callers that had been getting buffering from `Async` ask for it explicitly — **`BulkImport`** and the **Serilog sink** (write-once logs) set `EnableBufferedAppends = true` — and every contract comment that promised the old behaviour is rewritten: `WalDurabilityMode`'s own doc, `Storage.BuffersAppends`, the append path's comment, and the harness arm's. Re-measured on the new build under the same protocol (detached, isolated, medians of 3): `--pk` fixed-width plaintext **INSERT 81,344 → 97,316 (+20 %), READ 110,162 → 120,166 (+9 %), UPDATE 230,722 → 385,668 (+67 %), DELETE 168,804 → 213,727 (+27 %)**, with UPDATE back to **0.8× ahead of SQLite** from 1.24× behind. **Bulk is untouched:** the `--multirowinsert` arm (20,000 rows, 1,000 rows/statement, median of 5) is **17.18 µs/row / 58,205 rows/s write-through** against **17.46 µs/row / 57,277 rows/s buffered** — 1.6 % apart, inside noise — because the multi-row path never used `BuffersAppends`. Tests: the 12 A1 tests are repointed to the opt-in, so they now pass under `FullSync` and thereby prove the opt-in is the cause, and **two new tests pin the new contract** — `Async_Alone_DoesNotBufferTableAppends` (both at-rest settings) and `EnableBufferedAppends_Buffers_AtEitherDurabilityMode` — which is what catches the coupling if it ever returns. Core suite 1897 → **1901 tests, 0 failed**; all nine suites green. The 2026-09-16 §2-protocol re-run of `--pk` flagged a *ratio* regression against SQLite — fixed-width UPDATE was 0.6× **ahead** on 2026-09-15 and 1.24× **behind** on 2026-09-16, while SQLite's own UPDATE rose 6 % — and the suspect was already visible in the code: `Storage.BuffersAppends` is `enableBufferedAppends || asyncAppends` (`Storage.Core.cs:49`, with `asyncAppends` from `:89`), so the term A1 added makes an `Async` arm buffer the version append an UPDATE falls back to. The harness could not test it as documented: `SHARPCOREDB_BUFFERED_APPENDS` only *enables* `EnableBufferedAppends` (`Program.cs:648`) and the tuned `--pk` config hardcodes `Async` (`:634`), so the `||` was already true. The durability mode was therefore made overridable — `SHARPCOREDB_WAL_DURABILITY=fullsync` — which yields a one-variable A/B on the same build. Result (medians of 3, isolated): **UPDATE 230,722 → 356,135 (+54 %), DELETE 168,804 → 216,909 (+28 %), INSERT 81,344 → 99,575 (+22 %), READ flat**, with SQLite's reference within 5 % between the two runs. UPDATE returns to **0.8× ahead** of SQLite, i.e. the 2026-09-15 posture restored. So buffered table appends cost on *every* phase of a workload that interleaves reads with appends — the opposite of A1's standalone 9.4× (1,127.61 → 119.79 µs/row), because A1's shape appends and measures throughput while `--pk` reads (a PK probe per statement) and must make the deferred bytes visible. `WalDurabilityMode` is named for the WAL and A1 made it silently govern table-file appends as well; the choice between scoping it back to the WAL (`Async` = WAL only, table buffering only on the explicit opt-in) and scoping it to bulk-only appends is recorded in plan §8a. ⚠️ An earlier version of this entry claimed the 12 `AsyncDurabilityAppendTests` would stay valid under either option. **That was wrong and is corrected here:** those tests asserted `Async must buffer an append made outside a transaction` and built their fixtures from an `Async` config, so removing the coupling required repointing them to the opt-in — which is also what let them keep passing.
- **The SQL `VALUES` scanner is now slice-based: −69 % on the parse stage, −9.5 % of total per-row allocation, and no measured wall-time change.** `ParseInsertValues` (`SqlParser.DML.cs:654`) appended **one character at a time** to a `StringBuilder` for every literal; it now slices literals straight out of the statement text and keeps that character loop only as the fallback for literals a slice cannot express (an interior toggling quote, as in `'it''s'` → `its`, or an unterminated one) — so the semantics are unchanged by construction. Measured on `--multirowinsert` (20,000 rows, 1,000 rows/statement): **`parse` 66.5 → 20.8 ms (3.33 → 1.04 µs/row, −69 %)**, its allocation **18.4 → 8.5 MB (962 → 443 KB per statement, −54 %)**, total allocation **5,456 → 4,937 B/row (−9.5 %, gen0 17 → 14)** — and the **wall median did not move (17.18 → 17.53 µs/row, inside the noise band)**, which is the honest headline: parse was not on the critical path at the margin. It is now 2.3 % of the pass, so the remaining INSERT budget is table-side (`dispatch` 26.6 %, `table-batch` 21.5 %, encode + arena ~16 %, index ~13 %) — i.e. §4b. Eight new `InsertValuesParsingTests` pin the scanner's four observable rules and were **green against the old implementation before the replacement**; they then caught two of my own mistakes (rule 4 is "an interior literal is emitted unconditionally at its comma, so `('', 2)` stores an empty string while a *trailing* empty literal is suppressed"; and the comma flag must be set where the comma is seen, because a literal whose closing quote ends the tuple also ends at length). All nine suites green (2,465 tests).
- **Comparative CRUD re-benchmarked against SQLite and LiteDB on both engines — `docs/benchmarks/SQLITE_LITEDB_COMPARISON_2026-09-16.md`.** AppendOnly, median of 3, 100K inserts in 10K batches then 10K READ/UPDATE/DELETE by PK (ops/sec): **SharpCoreDB SQL 94,022 / 83,539 / 67,811 / 130,542**, **Direct API 132,610 / 110,708 / 106,303 / 179,292**, **StructRow 141,706 / 113,892**, **SQLite 147,874 / 101,518 / 276,063 / 373,337**, **LiteDB 78,597 / 15,629 / 11,080 / 14,432**. So SharpCoreDB beats LiteDB on every operation in both engines (1.2–1.8× INSERT, 5.3–7.3× READ, 6.1–9.7× UPDATE, 9.0–18.1× DELETE), is ahead of SQLite on READ (1.09× Direct, 1.12× StructRow), level on INSERT (0.90–0.96×, and 1.49× ahead on PageBased StructRow) and behind on single-row UPDATE (0.25–0.39×) and DELETE (0.35–0.48×). LiteDB's weakness is point access rather than bulk write — its INSERT is within 1.9× of everything else while its point operations are 6–26× behind — and BLite remains unmeasurable (its `BsonDocumentBuilder` exposes no public setter API in 4.0.1, caught as a `NotSupportedException` by the harness). ⚠️ **But the UPDATE/DELETE columns of that job are not like-for-like, and this is the important part of the finding:** the default job's SharpCoreDB arms declare no primary key (`Program.cs:738/:858/:977`) so their DML predicates on a non-key column (`WHERE name = …`), while the SQLite arm targets `id INTEGER PRIMARY KEY` — a rowid, in-place page edit. On the fair-PK job, where both engines use `WHERE id = @pk`, the same UPDATE column is **SharpCoreDB 385,668 vs SQLite 325,813 = 1.18× ahead**, READ 120,166 vs 101,695 = 1.18× ahead, INSERT 97,316 vs 196,404 = 0.50× and DELETE 213,727 vs 418,093 = 0.51×. So SharpCoreDB already wins READ and UPDATE on the comparable shape, the two deficits are INSERT and DELETE at ~2×, and the same build produced UPDATE figures spanning 67,811 → 385,668 (5.7×) purely from the DML predicate and route. The report now leads with this caveat.
- **DELETE beats SQLite now — 4.0× faster — because the contiguous bulk-delete fast path was the one route that ignored the deferred-index default.** `TryBulkDeleteContiguousFixedWidth` (`Table.CRUD.cs:4277`) still removed the PK B-tree entries and decoded + removed every loaded hash index unconditionally, while every other delete route went through `DeleteRecordsCore`'s deferred branch — even though `EnableDeferredDeleteIndexes` has been the product default since §7a, and §7 had already measured index maintenance at 58.6–81.9 % of a DELETE batch. A new `--pk-profile-delete` arm (`--pk-profile`'s twin, both in the harness) attributed the batch: **`index-maint` 42.6 %** (7 calls, 3.63 µs/delete) + **`index-decode` 26.9 %** (6 calls, 2.29 µs) = 69.5 %, with `parse` 17.3 % (10,000 calls, 1.47 µs) and `commit` 10.8 %, while `engine-write` and `row-locate` were **one call each** — the single-call stamps proving the fast path *was* engaged, which refutes the routing hypothesis and leaves the eager index work as the cost. The fast path now mirrors `DeleteRecordsCore`: `MarkPrimaryKeyIndexStale` instead of `Index.DeleteBulk`, and the hash decode + removal skipped entirely (deliberately without a stale mark, for §7a's measured reason). Fair PK shape, fixed-width plaintext, median of 3: **DELETE 213,727 → 859,387 ops/s (4.68 → 1.16 µs/delete), 0.51× → 2.2× ahead of SQLite**; legacy layout 127,545 → 359,376 (0.31× → 0.92×); at-rest 207,695 → 413,840 (**1.06× — ahead**). §8's DELETE ≥150K target is therefore met on all three postures. Pinned by `Deferred_ContiguousFixedWidthBatchDelete_DefersIndexMaintenance_AndKeepsTheContract`, which asserts the fast path engaged *and* the deferred contract on it — the pre-existing deferral tests all drive their batches descending, which that path rejects (strictly ascending keys required), so the route had never been covered. All nine suites green (2,455 tests, 0 failed).
- **Honouring `Async` durability took standalone single-row `INSERT` from 887 to 8,348 rows/s — 9.4×.** The same build, same session, one row per statement (20,000 standalone `INSERT … VALUES` statements through `ExecuteSQL`, no batch and no transaction, so each row is its own append): baseline **1,127.61 µs/row** with the mode ignored, **119.79 µs/row** with it honoured. That is the 477.97 µs/record write-through append the plan measured at the `IStorage` level, gone for every caller who asked for `Async`. The fixed-width layout is the default for a table with an explicit `PRIMARY KEY`, so the win includes the **overflow arena**, whose per-value appends ride the same buffer — which is what this item was opened for. **What is left is now measurable rather than hidden:** with storage out of the per-statement cost, a single-row statement still costs ~115 µs, which is not the append — it is SQL dispatch, WAL and metadata, the same shape as the multi-row path's remaining overhead one level up, and the write-path profiler can now attribute it. One correction to the plan's own framing, recorded because it cost a wrong entry: the multi-row path was **already** buffered, since its storage transaction made `IsInTransaction` true; the 63.3 ms `arena-append` in the batch case was per-payload buffered work, not a per-row file open.
- **The write-path profiler now measures allocated bytes per stage, and the first thing it found was that the multi-row `INSERT` allocates 6.2 KB per row.** The SQL `INSERT` path allocated **6,195 B/row** — 124 MB per 20,000-row pass, with 16-19 gen0 collections — for a payload of roughly 90 B, and the stage timings could not say where. Four hand-measured suspects each came back small or nil: the PK key's per-row `ToString` (the whole PK B-tree insert plus bulk indexing is only **7.9 ms** of the 77 ms `index-maint` bucket), the per-key `List<long>` (the hash index's ~950 B/row turned out to be mostly `Dictionary` growth reallocation), the UTF-8 key buffer (only on the opt-in native-memory backend, which is off by default — the dictionary path normalizes under `Binary` collation and allocates no key at all), and per-record at-rest encryption (forcing it off measured **6,195 vs 6,196 B/row**). Building bytes into the existing `Stamp`/`Add` pair — a thread-local allocation checkpoint per stage, closed in LIFO order, with the report naming any checkpoint left open rather than hiding it — resolved the cost instead: `arena-write` **1,256 B/row** for ~50 B of payload, `hash-index` ~950 B/row, `parse` 962 B/row, `row-build` 536 B/row. The column is a floor, not a total (it is per-thread, so `Parallel.For` serialisation under-counts), and the harness now prints total allocation and gen0 collections per pass alongside it.
- **Three measured allocation reductions on the SQL `INSERT` path — 6,189 → 5,893 B/row (−4.8%) — with wall time unchanged inside the noise band.** `row-build` now sizes its row dictionary exactly and resolves the statement's column mapping once instead of running `table.Columns.IndexOf` per value (**536 → 400 B/row**, and in one same-session pair the stage fell 58.5 → 22.7 ms); `HashIndex` pre-sizes its key map for a batch via `EnsureCapacity` instead of growing it incrementally, which stops both the repeated reallocations and the rehashing of keys already present (`hash-index` 68.1 → 39.6 ms in that pair; its bytes are unchanged because it now allocates the final arrays once); and `OverflowArena.WriteMany` reuses two instance scratch lists instead of allocating them per row (**1,256 → 1,096 B/row**). **Honesty note:** the throughput effect is *not* demonstrable here — the same-session A/B gave baseline **21.72-24.25 µs/row** against **18.44-21.86 µs/row** for the edits, overlapping ranges, so these land on garbage volume and on the two stage wins, not on a µs/row claim. One of the three also shipped a concurrency bug in its first form: the arena scratch buffers were cleared *after* releasing the gate, so a finishing thread wiped the list a second thread was still filling — `OverflowArenaConcurrencyTests` failed that build (the lists are now only ever touched while holding the gate). The largest remaining lever in that table is `arena-append` at **63.3 ms** — one `FileOptions.WriteThrough` file open **per row** for the overflow arena, which is exactly what the append buffer removes elsewhere; it needs the `WalDurabilityMode`-style owner decision already open in the plan.
- **The write-path profiler now attributes the whole SQL `INSERT` path — measured attribution went from ~19% to ~89% of the pass, and the cost it exposed had never been named.** `WritePathProfiler`'s `index-maint` and `commit` stages existed in the enum with **no writer anywhere in the codebase**, `engine-write` was stamped in only one of the four batch critical sections, and the entire statement side (`VALUES` scanning, literal-to-typed conversion, row assembly) had no instrumentation at all — which is why the previous attempts to name the multi-row INSERT's remaining cost had to be measured by hand, two of them producing wrong answers. `index-maint` (the per-row PK B-tree insert plus the batch hash-index update), `engine-write` and `commit` are now stamped in the batch critical sections, `parse` covers the one-pass `VALUES` scan, `commit` also covers `RunInStorageTransaction`'s `CommitSync` (the engine's own commit is skipped once that storage transaction is open — the report proved it by showing `commit` at 0 ms), and `row-build` is a new stage for the per-row literal conversion, the one place a new stage was genuinely needed: folding it into `parse` would have merged two different costs into a single number. Top-level shares on the multi-row workload (20,000 rows, 1,000 rows/statement): `validate` (table validation + serialization) **34.2%**, **`index-maint` 18.2%**, `row-build` 14.3%, `parse` 10.7%, `engine-write` 5.7%, `commit` 4.3% (**0.98 ms per statement**), `row-locate` 1.6%. `index-maint`, at **4.15 µs/row**, is now the largest addressable cost that was previously invisible; `wal-append` and `wal-flush` still have no writer, and the report remains a sum of stages rather than wall time where stages nest.
- **`DELETE` no longer maintains its indexes per key — 1.92× faster on the random-key workload** (opt-out available; see Changed above). The per-key index maintenance — the primary-key B-tree removal plus one hash-index removal per loaded index, which together were 58.6% of a 10K-delete batch — is now skipped: the tombstone is written and the PK B-tree is rebuilt from the data file (dropping tombstones) at reopen or when `DeferredDeleteIndexThreshold` is crossed. Measured on the `--dual-mode` random-key workload (100K inserts / 10K deletes, medians of 3 alternating reps) as a **same-session interleaved A/B on a quiet machine**: DELETE **153,158 → 294,185 ops/s (1.92×)** plaintext and **76,424 → 101,733 (1.33×)** in the encrypted default. Repeated same-session A/Bs land at 1.78×–1.92× plaintext, so the low end is the conservative figure. **Three pitfalls were found and fixed while building it, all measured** — and the third is the one worth remembering: marking a loaded hash index stale made the *next* DELETE's `EnsureAllRegisteredIndexesLoaded` rebuild it **per delete** (raw DELETE **97K → 1.4K ops/s**); an O(n) rebuild at `Table.Flush()` cost **1380 ms plaintext / 36 ms at-rest** for 20K records and dwarfed the batch win; and reconciling the deferred entries at `Flush()` — the obvious place, and the first thing this work tried — made DELETE **slower** (294,185 → **70,248 ops/s**) because the reconcile is a full O(n) PK-index rebuild and the transactional batch path would pay it at the same frequency as the deletes it was avoiding. `Flush()` therefore does not reconcile, and the rebuild's threshold default is high for the same reason. The `--pk` harness is unchanged: its ascending-PK DELETE rides the contiguous fixed-width fast path, which never reaches the delete core. Guarded by `DeferredDeleteIndexTests`.
- **The plaintext record walk no longer opens two file handles per record — 31× on the PK index rebuild.** `ReadAllRecords`' whole-file read buffer (which avoids a per-record `FileStream` open/close) was gated on `encrypted`, so plaintext files paid roughly two handle open/close pairs per record. `RebuildPrimaryKeyIndexFromDisk` over a 20,000-row plaintext table: **1380 ms → 44 ms** (at rest was already ~52 ms). Every reopen and compaction over a plaintext table benefits, not just the deferred-delete reconcile.
- **The overflow arena is thread-safe** (a correctness fix with a performance-visible failure mode). `Table.ValidateAndSerializeBatchOutsideLock` serialises batches larger than 10,000 rows with `Parallel.For`, and every variable-length value reaches the shared `OverflowArena` through `FixedWidthCodec.WriteSlot`; the arena's cache and free-list were plain `Dictionary` instances, so a fixed-width table with a TEXT column (the default layout for an explicit `PRIMARY KEY`) threw `InvalidOperationException: Operations that change non-concurrent collections must have exclusive access…` on a large `InsertBatch` — data ingestion failed outright. The cache is now a `ConcurrentDictionary` and the compound operations (free-list claim, offset allocation, cache record) hold a gate, so two writers can neither corrupt the collections nor resolve the same file offset. Guarded by `OverflowArenaConcurrencyTests` (25,000-row TEXT `InsertBatch`, both postures, plus a reopen).
- **SQL multi-row `INSERT … VALUES (…), (…), …` now uses the batched insert core — 1.45× on that shape, and it removes a write-through file open per row.** The statement used to lower to one `Table.Insert` call per row, i.e. one standalone `FileOptions.WriteThrough` append each; it now hands the whole statement to `Table.InsertBatch` when nothing needs per-row semantics (no INSERT trigger, no CHECK constraint, no unique secondary index, no active batch update) and the statement carries at least **two rows**. Measured with the new `--multirowinsert` mode (20,000 rows, 1,000 rows/statement, 20 statements, median of 5, same machine, `src/` swapped between the two commits): **2,069.77 → 1,430.30 µs/row (483 → 699 rows/s)**. Two honest caveats. **(a) Failures are now atomic for this shape:** the batch core validates every row before writing any, so a statement that fails part-way inserts nothing, where the per-row loop left the rows it had already written in place — this matches SQLite, where one multi-row INSERT is one unit. **(b) The floor was 1,000 rows for an afternoon and is now 2, because a single suspect data point was re-measured.** The first version justified a 1,000-row floor with one observation — "200 statements of 100 rows did not finish inside 300 s" for the same 20,000 rows — read as per-statement work scaling with table size. Re-measured in isolation that shape takes **40.5 s**: the 300 s reading was machine contention. Per-row cost is in fact **flat in the statement size** on both paths (at 20,000 rows: 1,000 rows/statement batched = 1,428 µs/row; 500 rows/statement loop = 2,076 µs/row, batched = 1,420.80; 100 rows/statement loop = 2,023 µs/row, batched = 1,428.73), so the high floor was silently withholding the win from ordinary statements. The loop costs one arena append per variable-length value *plus* one write-through table append per row; the batched path costs the arena appends and one append for the whole statement — only the once-per-statement engine transaction argues for any floor, and two rows is where it is amortised. `RETURNING`, `last_insert_rowid()` and `IDatabase.GetLastInsertRowId()` are unchanged. Guarded by `MultiRowInsertBatchingTests` (9 tests).
- **Found while measuring that change, now the top INSERT work item: the overflow arena dominates the fixed-width INSERT path.** Established: the arena is heavily used — 20,000 rows on that schema write a **1,006,670 B `.ovf` against a 760,000 B data file** — the write-path profiler attributes **100%** of the time to the validate-and-serialize stamp (1.47–1.59 ms/row), and that serialization reaches `OverflowArena.Write`, which calls `_storage.AppendBytes` — the same open-per-call `FileOptions.WriteThrough` append measured at **477.97 µs/record**. `EnableBufferedAppends` does **not** cover the arena; it only buffers single-row appends to the table data file. **Now fully attributed.** Instrumenting the arena and splitting the coarse stamp shows **exactly 60,000 arena writes for 20,000 rows — three per row**, so every TEXT column overflows and nothing inlines; `arena-write` is **99.4%** `arena-append` (the per-value `AppendBytes` call) at 27,583 ms ÷ 60,000 = **0.4597 ms per value**, matching the 477.97 µs/record measurement of that same call; `validate-only` is **2.9 ms**, so validation is free; and `arena-load` runs **once**, which refutes the per-statement-O(arena) hypothesis this bullet first recorded — the ">300 s" reading behind it was machine contention. It is a larger lever than the append-buffer work that preceded it, it needs no format change, and it explains why the non-PK shape (values inline) inserts at ~7.7 µs/row while this one costs ~1.6 ms/row. The fix is to stop paying one file open + `WriteThrough` per overflow value — one `AppendBytesMultiple`-style call per row or batch, or extending the append buffer to the arena; `docs/performance/INSERT_UPDATE_PERFORMANCE_PLAN.md` §5 item 1b carries the stage table and the candidates.
- **The overflow arena no longer opens its file once per value — 2.73× on the fixed-width INSERT path.** A fixed-width record keeps variable-length values out of line, and `OverflowArena.Write` wrote each one through `IStorage.AppendBytes`, which opens the arena file with `FileOptions.WriteThrough` on every call (measured **0.4597 ms per value**). Three TEXT columns meant three file opens per row, ~1.4 ms of the ~1.43 ms a fixed-width INSERT cost — the write-path profiler put **97%** of the INSERT there and **0.009%** in row validation. `IOverflowArena.WriteMany` now receives a row's payloads at once: freed blocks are still reused in place per value, and everything that has to be appended goes out in a single `AppendBytesMultiple` call, after which `FixedWidthCodec.SerializeRow` patches each returned offset into its slot. Measured on the multi-row VALUES workload (20,000 rows, 1,000 rows/statement, median of 5): **1,428 → 523.51 µs/row**, and the profiler's `arena-append` call count fell from 3 per row to **exactly 1** with its per-call cost unchanged (0.4625 ms against 0.4597 ms) — so the entire gain is the two file opens per row that are gone. `WriteMany` is a default interface member, so `SingleFileOverflowArena` (blocks in memory, serialized as one provider block) is untouched, and the one remaining `arena.Write` call site is a single-value update path that keeps the per-value form. Guarded by the existing fixed-width, reopen-round-trip, single-file-parity and arena-concurrency suites (84 tests) plus the full core suite.
- **The multi-row `VALUES` scanner no longer re-copies the statement per tuple — 2.10× on that shape, 91× cumulatively.** `ParseMultiRowInsertValues` advanced by re-slicing the *remainder* every time it consumed a tuple (`remaining = remaining[(closeParenIdx + 1)..].Trim()`), so a 1,000-tuple statement copied roughly 45 MB and cost grew with statement length — the opposite of what a batch wants. It now walks the statement once by index and parses each tuple straight out of it (the existing depth- and quote-aware scanner finds the closing paren, and `ParseInsertValues` already took a `ReadOnlySpan<char>`, so no tuple text is copied at all). It is deliberately no *more* permissive than before: a trailing separator still ends the scan instead of being silently ignored. Measured on the multi-row VALUES workload (20,000 rows): **47.74 → 22.72 µs/row** at 1,000 rows/statement, and the length penalty **inverted** — longer statements used to be worse per row (47.74 against 33.72 for 100-row statements) and are now better (22.72 against 30.45), which is what removing a superlinear term looks like. Cumulative for this shape across the session: **2,069.77 → 22.72 µs/row (91×)**, now 2.4× off the direct batch API's 9.3 µs/row on the same table. Guarded by three new scanner tests in `MultiRowInsertBatchingTests` (parens and commas inside string literals, whitespace/newline separators, trailing-separator stop).
- **The SQL multi-row `INSERT … VALUES` path now runs inside a storage transaction, exactly as the direct batch API always has — 9.65× on that shape.** The overflow arena (and every other append) only buffers inside a storage transaction: `IStorage.AppendBytes` and `AppendBytesMultiple` both check `IsInTransaction`, and outside one an append is an open + `FileOptions.WriteThrough` + close per call. `Table.InsertBatchCriticalSection` opened an **engine** transaction, which does not set that flag, so a fixed-width table's variable-length values — three per row on the benchmark schema — each paid a full write-through open *during serialization*. `Table.InsertBatch` (both entry points) now wraps serialization **and** the critical section in `storage.BeginTransaction()` / `CommitSync()` when one is not already open, which is what `Database.InsertBatch` has always done (`Database.Batch.cs:409`); the guard makes this a no-op for that caller, so no existing boundary changes and a batch that was storage-atomic stays storage-atomic. Measured on the multi-row VALUES workload (20,000 rows, 1,000 rows/statement, median of 5): **523.51 → 54.26 µs/row**, `arena-append` **9,653.8 → 20.4 ms** (0.4625 ms → ~0.001 ms per value), `arena-write` **9,857.0 → 28.5 ms**. Cumulative with the batching and arena work on this shape: **2,069.77 → 54.26 µs/row (38×)**. The arena is no longer the bottleneck — `encode` now leads the stage report and most of the wall time sits *outside* the instrumented stages, which the plan records as the next thing to profile rather than guess at.
- **Single-statement SQL now allocates ~15% less per statement.** `IsSchemaChangingCommand` allocated a full uppercased copy of the statement on every `ExecuteSQL`; `FireTriggers` took a lock and ran a LINQ `Where/ToList` projection **twice per INSERT/UPDATE/DELETE** even with no triggers registered; `ExecuteInsert` copied every inserted row into a second dictionary and ran a LINQ projection to find the `last_insert_rowid` column; `SqlParser.Execute` allocated an empty parameter dictionary per statement; and the plan-cache key derived its command-type suffix (two strings plus interpolation) per call. Measured with `GC.GetTotalAllocatedBytes` over 5,000 single-statement `INSERT`s through `ExecuteSQL`: **7070 → 6015 bytes/row**. The allocation number is the honest one — wall-clock on this path sits inside the machine's documented ±20% band. (Recorded for the future: routing the single-statement INSERT through `Table.InsertBatch` is *not* the answer — its transaction begin/commit per call measures ~615 µs/row, ~130× slower than the direct call.)
- **Page/blob encryption no longer imports the key per operation** — `AesGcmEncryption` (used by `DatabaseFile`, `PageEncryption` and the single-file provider, all of which hold one instance for a long time) constructed a fresh `AesGcm` and drew an OS-CSPRNG nonce on every page or blob operation. It now caches one cipher per instance and builds nonces as `[random prefix(8)][operation counter(4)]` with the same uniqueness argument as `CryptoService` (no repeat within an instance, 2^-64 across instances — stronger than a random nonce per call), and it throws rather than wrapping the invocation field. `Dispose` releases the cached cipher, so a reuse-after-dispose cannot silently encrypt with the pre-clear key. Pinned by `AesGcmEncryptionNonceTests`, including that one instance is safe under concurrent use (an assumption this project had never measured) and that page nonces are unique.

- **Per-record encryption is no longer dominated by cipher setup** — `CryptoService` constructed a fresh `AesGcm` (key import: **0.69 µs of a 1.34 µs call**, 59%) and drew a nonce from the OS CSPRNG on *every* `Encrypt`/`Decrypt`, while the storage layer calls it once per record **and once per overflow-arena block** — so a row with three TEXT columns paid that setup three to four times, which turned out to be the entire at-rest write tax (measured per-row: +1.5 µs fixed-size = one call; +6.4 µs with TEXT = three to four calls). The cipher is now cached per key (keyed by the full key bytes with structural comparison — never a fingerprint, which could serve a wrong-but-similar key and silently corrupt data), nonces are `[random prefix(8)][operation counter(4)]` built from the counter that already guards GCM exhaustion, and `ResetEncryptionCounter` swaps the prefix *first* so even a reset without key rotation cannot replay a nonce. That construction is a **stronger** uniqueness guarantee than a random nonce per call, whose collision probability grew with the record count. Published, same-machine, four-arm fair-PK comparison: at-rest tax **INSERT 1.90× → 1.34×, UPDATE 1.62× → 1.31×, READ 1.51× → 1.34×, DELETE 1.10× → 1.08×** (INSERT **63,532 → 88,906 ops/s**, +40%; UPDATE +24%; READ +20%), and the gaps vs SQLite in the shipping default posture close to **UPDATE 1.8× → 1.6×, INSERT 2.8× → 2.1×, READ 1.33× → 1.08×**. The security-relevant properties are pinned by `CryptoServiceNonceTests` (nonce uniqueness + counter sequence, key-switch round-trips, thread safety under concurrency, prefix swap on reset, per-instance prefixes).



- **Arena in-place overwrites no longer open a file handle per write.** `WriteRecordInPlace` special-cased the overflow arena (`*.ovf`) to open — and close — a fresh `FileStream` for every in-place overwrite, so a **same-length** TEXT update (the shape that reuses a freed arena block instead of appending) cost ~123 µs per row against ~16 µs for a different-length update. It now uses the same cached write handle as table files, which became safe once whole-file replacement drops handles. On the 2,000-row batch: **8.9K → 19.1K ops/s** with a hash index on the updated column, **11.3K → 35.7K** without one. Found by the §2 profiler, which showed the write path was only ~10% of the wall time and sent the investigation to the arena.
- **The write-path profiler honours an explicit `Disable()` over `SHARPCOREDB_WRITE_PROFILE`.** The environment auto-enable used to re-arm the profiler on the next `Stamp()`, so `Disable()` behaved like "stop until the next write" — which made `WritePathProfilerTests` fail for anyone running the suite with that variable set.
- **The encrypted default was ~11× slower on reads — that was a filesystem probe, not the encryption.** `FileHasEncryptedHeader`, asked on **every** per-record read, did `File.Exists` + `FileInfo.Length` + a fresh `FileStream` open/read/close per record; the `NoEncryptMode=true` arm short-circuits that probe, which is why only the encrypted arm paid it (storage-layer per-record read: **57 µs encrypted vs 4.9 µs raw**, while `AesGcm` construction measures 0.77 µs). The probe now does one 8-byte `RandomAccess.Read` through the storage's cached read handle. Measured on the two-arm `--dual-mode` harness (random-key CRUD, 100K inserts / 10K reads-updates-deletes, medians of 3 alternating reps): READ **11.32× → 1.24×**, UPDATE **10.82× → 2.20×**, DELETE **11.87× → 1.58×**, INSERT 1.12× → 1.29× versus the opt-out (run-to-run spread puts the honest band at ~1.2–2.2×). Cached handles are now dropped after a whole-file replacement — `IStorage.InvalidateFileHandles`, called by the fixed-width layout migration, the arena compaction and the table compaction — because a stale handle keeps reading the replaced file, which is exactly what turned this optimisation into garbage reads until it was wired up.
- **DiskANN build 2.06× faster with better recall** — the build was dominated by back-edge pruning: a full prune ran after *every* overflowing insertion (O(R³) per target). Back-edges are now batched per target and pruned **once** per target, then applied in parallel. At n=10,000 / dims=256: build **13.8 s → 6.7 s** and recall@10 **90.7% → 91.9%**.
- **DiskANN queries are effectively allocation-free** — the traversal state (visited set, two heaps, hit list) moved to per-thread scratch buffers, cutting the per-query allocation from **2,376 B to 184 B** (12.9×; the remainder is the returned result array).
- **Measured at 100K vectors**: 7.0× over the exact scan at 80.6% recall@10, or **22.5× at 73.0%** with one extra build pass. Full curve in `docs/Vectors/PERFORMANCE_NOTES.md`.
- **Graph-construction candidate dedup** — the prune's candidate list was the greedy search's hits *plus* the node's current edges, and those overlap, so ~13% of the prune's working set was duplicate slots and the dominance loop recomputed the same pairs. Skipping candidates the search already returned (via the hit set the search now publishes) cut **14.4% off the prune and 2.7% off the whole build at identical recall**.
- **Beam-search visited marking moved from `HashSet<int>` to a stamped `int[]`** — the visited set is touched once per neighbour examined, and an array read is several times cheaper than hashing plus a bucket probe. The stamp keeps a reused per-thread array safe (a slot counts as visited only if it carries this search's id), so semantics — and recall — are identical. Build: **2,976 ms → ~2,735 ms** at n=10,000 and **17,727 ms → ~16,600 ms** at n=40,000 (dims=64, R=32, L_build=64, 2 passes).
- **Cosine distance hoists the query's squared norm out of the traversal** — a search evaluates thousands of candidates against one query, so the query-side norm is constant; `DistanceMetrics.SquaredNorm` + `CosineDistanceWithQuerySquaredNorm` compute it once. Accumulation order is unchanged, so distances are **bit-identical** (guarded by 21 cases over every SIMD tier in `CosineNormHoistingTests`), and a cosine call drops from 20.4 ns to 17.0 ns at dims=64 in isolation. **End-to-end it is neutral, which is itself the finding: the search phase is memory-bound**, so the remaining lever is a block-parallel search phase (a deliberate recall trade) rather than more arithmetic work.
- **Pairwise-distance caching was evaluated and rejected on measurement** — a build-wide memo showed **83.8% reuse but ran 54× slower** (44.8 s vs 0.825 s at n=2,000) and needed 195 MB of memo at that size. A 64-dim SIMD distance (~15–30 ns) is cheaper than a dictionary lookup+insert (~30–80 ns), so caching costs more than recomputing. Recorded in `docs/Vectors/PERFORMANCE_NOTES.md` §4 so it is not re-attempted.
- **Phase instrumentation showed the build's bottleneck has moved** from the prune (now 29%) to the sequential greedy search (**65%** of build time at n=10,000 / dims=64 / R=32 / L_build=64) — that is the next target.
- **Build targets**: the v2.1 RC branch is **net11.0-only** with **C# 15** (`LangVersion=preview`). The net10.0 / C# 14 line remains the v2.0 stable packages on `master`.
- All features are **opt-in**, pure managed C# 15 / .NET 11, and work alongside existing HNSW, SIMD, and EventSourcing (conditional appends). Phase status is tracked in `docs/Vectors/MUNARIUM_INSPIRATION_PLAN.md`.

See `docs/Vectors/MUNARIUM_INSPIRATION_PLAN.md` for details and usage.

## [2.0.0.3] - 2026-09-12

> Maintenance release after 2.0.0.2: code-quality refactors and dependency updates **only** — no
> public-API changes, no storage-format changes, no behavior changes. Full notes: this section (the separate
> `2.0.0.3_WHAT_CHANGED.md` report was removed on 2026-12-15).

### Maintenance

- **SonarCloud cognitive-complexity quick wins (S3776)** — 13 methods refactored across `BTree.cs`,
  `HashIndex.cs`, `Table.CRUD.cs`, `Table.Serialization.cs`, `Table.cs`,
  `Table.FixedWidthMigration.cs`, `Storage.Append.cs`, `ColumnStore.Aggregates.cs` and the
  comparative-benchmark harness (method extraction only — behavior unchanged, **1679 tests green**).
- **NuGet dependency updates** — Microsoft.* servicing train to **10.0.12** (AspNetCore,
  EF Core, Extensions.*, Data.Sqlite, ObjectPool, PerformanceCounter), Dapper **2.1.86**,
  linq2db **6.5.0**, Microsoft.Identity.Client **4.89.0**, Microsoft.NET.Test.Sdk **18.10.0**,
  Microsoft.Testing.Extensions.CodeCoverage **18.11.2**, Microsoft.SourceLink.GitHub **10.0.401**,
  SharpDispatch **1.0.2**.
- **Benchmark verification (no regression)** — INSERT **187K ops/s** (Direct), READ **178K ops/s**,
  fair-PK UPDATE/DELETE consistent with the 2.0.0.2 baseline (fixed-width UPDATE ~237K ops/s).

## [2.0.0.2] - 2026-09-04

> Full release notes incl. the 2.x-vs-1.9.x major steps: this section (the separate `2.0.0.2_WHAT_CHANGED.md`
> report was removed on 2026-12-15).

### Hardening

- **NoEncryptMode root cause quantified + explained (P3d)** - definitive 3-rep same-window `--pk-ab`
  (tuned vs plain, only NoEncryptMode differs): UPDATE 1.62x, DELETE 1.59x, INSERT 1.31x, READ 1.45x
  in favour of `NoEncryptMode=true`. Code audit shows two encryption layers in Storage: per-record
  at-rest (`EnableAtRestRecordEncryption`, default off) AND file-level wrappers
  (`Storage.ReadWrite`/`PageCache`, `effectiveNoEncrypt = noEncrypt || noEncryption`) gated purely
  by `NoEncryptMode`. The default therefore pays AES work on resolution/point/page-cache reads even
  though the raw contiguous fast paths are plaintext and still engage. Follow-up (measured via
  `--pk-ab`): route hot reads through the raw range path or make the wrapper a no-op when
  at-rest encryption is off. Documented in `docs/benchmarks/default-config-pk.md`.

- **Same-window interleaved A/B harness (`--pk-ab`) (P3c)** - new harness mode runs two default-
  config variants as alternating rep pairs (A1,B1,A2,B2,...) and reports the per-rep paired median
  ratio B/A per phase, so machine drift affects both arms of a pair and cancels out. Smoke (1 rep,
  pure default vs `plain`/NoEncryptMode=true): UPDATE 1.41x, DELETE 1.28x, INSERT 1.21x, READ 1.10x
  in the same window. Use `SHARPCOREDB_PK_AB_ARM_A` / `SHARPCOREDB_PK_AB_ARM_B` /
  `SHARPCOREDB_BENCH_REPS`; documented in `docs/benchmarks/default-config-pk.md`.

- **Default-config benchmark follow-up: FullSync hypothesis falsified (P3b)** - single-knob
  isolation via `SHARPCOREDB_PK_DEFAULT_VARIANT` (`async`, `bufferedio`, `novalidate`,
  `noadaptive`, `hsinsert`, `plain`, `tuned`) disproved the earlier “FullSync dominates the
  default gap” claim: the durability mode is only honored by GroupCommitWAL (off by default) and
  the `async` variant measured the same. `NoEncryptMode` moves default UPDATE ~1.3x (144K vs
  109K), machine drift spans ~275-315K on SQLite itself. `docs/benchmarks/default-config-pk.md`
  is corrected accordingly; the next step is a same-window interleaved A/B mode before any
  further optimization is implemented.

- **Default-config benchmark published (P3)** - `docs/benchmarks/default-config-pk.md` records a
  median-of-3 fair-PK run where the SharpCoreDB arm uses a PURE default `DatabaseConfig`
  (NoEncryptMode=false, no harness flags). Honest result: the default path engages the Columnar
  fixed-width fast paths (verified by counters) but UPDATE/DELETE land at ~84K/~93K ops/s
  (~3.5x/~4.2x behind SQLite) versus ~245K/~172K with the tuned harness config — the gap is
  dominated by the default `WalDurabilityMode.FullSync` per-commit flush. The default durability
  stays FullSync (safe); the follow-up is to optimize the synchronous commit flush itself. New
  harness mode: `--pk-default`.

- **Upgrade/downgrade policy documented + format-compat regression tests** - new
  `docs/manual/upgrade-and-downgrade.md` records the compatibility matrix: reading legacy
  (variable-length, pre-marker) databases with the current version is supported; opening a database
  that already contains commit-time tombstone markers with a version that predates them is **not**
  supported (negative length-prefix markers), and the recommended read-only-first upgrade order.
  `FormatCompatPolicyTests` locks in the two forward-compatibility guarantees: legacy files read
  back and accept marker writes across reopens, and commit-time tombstone markers stay stable
  across reopen cycles while rows appended afterwards coexist.

- **Auto engine selection no longer lands on PageBased (production hardening)** - with default
  configuration (`StorageEngineType.Auto` + `WorkloadHint.General`) `GetOptimalStorageEngine`
  returned PageBased, which is not yet OLTP-ready (measured UPDATE ~26K ops/s vs ~245K ops/s on the
  fixed-width Columnar path). Auto selection now routes General / WriteHeavy / unknown hints to
  AppendOnly/Columnar; PageBased remains reachable only through an explicit
  `StorageEngineType.PageBased` until its UPDATE/DELETE fast paths reach parity. Regression tests
  assert the mapping AND that a default database creates Columnar fixed-width PK tables that engage
  the single-pass contiguous DELETE path (no `.pages` artifacts). Full suite 1768 tests, 0 failed.

### Performance

- **Fixed-width record layout is now the default for new columnar PK tables (B7)** ÔÇö
  `DatabaseConfig.AutoFixedWidthRecords` (default `true`) creates new directory-mode Columnar tables
  with an explicitly declared PRIMARY KEY in the fixed-width layout (constant record size,
  out-of-line overflow arena, in-place UPDATE/DELETE). Tables without a declared PK, PageBased and
  single-file (.scdb) layouts are unchanged; existing tables are never rewritten (the persisted
  per-table flag stays authoritative). Fair-PK harness (`--pk`, AppendOnly): INSERT ~128K,
  UPDATE ~51K, DELETE ~75K vs 87K/41K/65K on the legacy layout.
- **Single-pass contiguous UPDATE / DELETE (B8/B9)** ÔÇö batch `UPDATE/DELETE ... WHERE pk = literal`
  statements with strictly ascending keys on a **plaintext** fixed-width columnar table now read the
  target records as **one contiguous byte range** (storage cached handle) and patch/remove them in
  memory: no per-row pread. UPDATE ~45K ÔåÆ **~84K ops/s** (gap vs SQLite 5.1├ù ÔåÆ **3.2├ù**); DELETE
  ~55-77K ÔåÆ **~135K ops/s** (gap ~4-6├ù ÔåÆ **2.1├ù**). Any shape deviation (gaps, descending keys,
  PK writes, CHECK constraints, variable-length indexed columns, per-record encryption) falls back
  to the generic per-row loop before any row is touched. New primitives:
  `IStorage.HasBufferedOverwrite`, `IStorage.ReadBytesRange` (shared-handle range read) and the
  runtime `AreRecordsEncrypted` gate (so default-config plaintext databases benefit without
  `NoEncryptMode`). Fixed-size hash-indexed SET columns are re-pointed with one lock per index
  (`HashIndex.RemoveBatchKeys`/`AddBatchKeys`).
- **FW contiguous path: per-key B-tree probe replaced by decode verification + `DeleteBulk` (M3)** -
  the shared B8/B9 probe resolved every key with one `Index.Search` (~10K per batch) and the FW
  DELETE removed the PK entries one `Delete` at a time. The probe now locates only the FIRST key
  through the tree, computes the remaining positions by the fixed-width stride, reads the
  contiguous span once and verifies every record by its length prefix AND its decoded fixed-width
  PK slot (equal to the batch key); the DELETE removes the PK entries with one `DeleteBulk` pass.
  The same batches are rejected as before (gaps/tombstones surface as prefix mismatches; a
  differing PK falls back like a tree miss). Fair-PK median-of-3 (sequential, uncontended):
  fixed-width UPDATE ~245K and DELETE ~172K ops/s on this branch (master baseline reported in the PR).
- **Sequential ascending-PK batch resolution for legacy DELETE (Fase B: legacy fast paths)** -
  `DeleteMultipleKeys` on a legacy (variable-length, plaintext, non-fixed-width) Columnar table now
  resolves a strictly-ascending INTEGER-PK literal batch with a single sequential decode pass that
  starts at the first target's position and early-exits once every target matched — instead of one
  B-tree search + row decode per target. Strictly gated: page-based/fixed-width/encrypted layouts,
  non-PK or non-ascending keys, sparse batches spanning more than 2 MB and physically unordered
  files (detected by a monotonicity pre-pass) all fall back to the existing per-row path, so the
  result is identical. Two regression tests cover an ascending batch over an **unordered** physical
  layout (must delete exactly the requested keys across reopen) and re-validate the existing
  legacy prefix delete; full suite 1766 tests, 0 failed. Legacy `--pk` DELETE stays within noise on
  this harness; the gate is groundwork for the wide-row legacy arms.
- **Buffered in-place UPDATE overwrites are now flushed per storage page (C6, Fase B)** - the
  UPDATE commit path buffered one record per row (B7) and flushed each with two pwrites
  (length prefix + payload), so ~10K-row UPDATEs were dominated by per-row write syscalls
  (~88K ops/s on the fair-PK fixed-width table). `FlushBufferedOverwrites` now batches: the
  current on-disk page content is read once, the row payloads are patched into the copy, and each
  touched page is written once (payloads crossing a page boundary take the direct path first;
  length prefixes are unchanged because same-length overwrites are the only in-place case).
  Fair-PK harness (`--pk`, same machine as master): fixed-width UPDATE ~88K -> **~153-164K ops/s**
  (+75-85%, gap vs SQLite ~2,75x -> ~1,7x); legacy UPDATE ~53-56K -> ~64-70K (+20-25%); DELETE
  unchanged within noise. Runs under the same commit lock; rollback semantics unchanged.
- **Duplicate-key hash-index removal is no longer quadratic (P5)** - `HashIndex.RemoveBatchKeys`/
  `RemoveBatch` previously removed every position from a key's list with one O(list) shift per
  duplicate, i.e. O(m·n) for a key holding n rows with m duplicate-key deletions in one batch.
  Batch removal now keeps the direct allocation-free path for single-row keys and defers
  duplicate-key positions into a per-key set that is applied in one O(list) compaction. New
  regression tests cover full and partial duplicate-group deletes on both index backends
  (managed `List` + unsafe native backend) including a reopen; full suite 1764 tests, 0 failed.
- **Commit-time tombstones now batch the marker writes (C5)** - the DELETE commit phase read the
  whole file once (#373) but still applied one 4-byte negative-prefix marker per row
  (one pwrite each). `TombstoneRecords` now patches every marker into the in-memory snapshot first
  (markers may straddle page boundaries, so patching happens on the contiguous buffer) and flushes
  each touched storage page once, byte-for-byte equivalent. Fair-PK harness (`--pk`, median of runs,
  same machine as master): legacy DELETE ~70K -> **~81K ops/s** (+16%); fixed-width DELETE
  ~97K -> **~141K ops/s** (+45%) - the DELETE gap vs SQLite on fixed-width drops to ~2.4x.
- **Bulk descending PK-delete on the generic DELETE path** - `IIndex` now offers `DeleteBulk`;
  `BTree.DeleteBulk` sorts each batch in **descending key order** so consecutive removals run along
  the rightmost leaf path (dramatically fewer internal-separator promotions than deleting in
  arbitrary per-row resolution order). `DeleteRecordsCore` collects the batch's PK keys once and
  removes them through `DeleteBulk` instead of per-key `Delete`. Correctness is unchanged (identical
  key set, one visit per key). Fair-PK harness (`--pk`, AppendOnly legacy): DELETE stays ~69-72K
  ops/s on strictly ascending batches (within noise), with the win concentrating on unordered key
  sets (hash-filtered subselects, reverse/random batches) that previously paid a separator
  promotion per jump. Regression test drives the generic bulk path on a legacy-layout table and
  reopens to prove tombstones + PK-index rebuild do not resurrect rows.
- **BTree separator-delete corruption fixed (correctness)** - `BTree.Delete` removed separator keys
  from internal nodes without repairing the child-pointer mapping, so sizable delete batches could
  leave whole key ranges unreachable (and scans/COUNT(*) under-counted). Internal separators are
  now replaced by their in-order successor from the right subtree's leftmost leaf (leaf underflow is
  harmless), with empty-neighbour fallbacks keeping child counts consistent. Full suite
  **1655/1655**.
- **DELETE now survives a reopen (durability)** ÔÇö Columnar deletes were logical only (index removal),
  so the on-load PK-index rebuild resurrected deleted rows from the untouched `.dat`. Logically
  deleted rows are now counted (`_pendingLogicalDeletes`) and physically compacted at flush/dispose
  (`Table.CompactPendingDeletes`, outside a transaction, Columnar tables with a PK). Flush
  compaction rewrites only the data file (live PK positions via B-tree traversal, single-pass index
  rebuild) so the cost is proportional to the remaining rows (~0.4s for a 90K-live table); the
  overflow arena is reclaimed on the next explicit VACUUM/compaction. Regression: delete half the
  rows, `Flush`, reopen ÔÇö exactly the remaining rows come back. Measured DELETE in the `--pk`
  harness now includes this durability rewrite (~18.6K ops/s when deleting 10K of 100K rows).
- **Durable DELETE is now in-place via tombstones (no rewrite)** ÔÇö Columnar deletes write a
  tombstone marker (the record's 4-byte length prefix is replaced by the NEGATIVE slot size)
  instead of queueing a flush-time rewrite, and every raw record enumerator/compactor skips the
  slot, so DELETE survives a reopen in O(delete). Non-transactional deletes write the marker at
  delete time; transactional deletes (e.g. any `ExecuteBatchSQL` batch, which runs inside a storage
  transaction) buffer the offsets and apply the markers at COMMIT ÔÇö rollback discards the buffer,
  so a rolled-back delete keeps its row, and the flush-time full-file rewrite (`CompactPendingDeletes`)
  is no longer on the batch-DELETE path. Tombstoned space is reclaimed by the tombstone-aware
  `CompactTable`, including the ULID-migration compaction (which previously produced an empty file
  when tombstones were present because `CompactTable` broke on a negative prefix). Measured `--pk`
  DELETE (10K of 100K rows): ~0.54s/18.6K ops/s (flush rewrite) ÔåÆ **~0.16s/~64K ops/s (legacy)** and
  **~0.13s/~78K ops/s (fixed-width)**; comparative-harness DELETE (docs table): SQL ~0.82s/~12K ÔåÆ
  **~0.24s/~41K ops/s**, Direct ~0.63s/~16K ÔåÆ **~0.17s/~58K ops/s** ÔÇö DELETE is back on par with UPDATE.
- **Whole-file DML resolution + marker range-read (2026-09-03)** ÔÇö batch DELETE/UPDATE on the
  comparative docs table no longer pays one pread pair per touched row: the small (Ôëñ32 MB,
  plaintext, legacy variable-length) `.dat` is read once and every target record is resolved from
  that snapshot (B1 key-only decode for DELETE, raw slice for the UPDATE fastPatch). Positions with
  an in-batch buffered overwrite are detected via `IStorage.HasBufferedOverwriteAt` and always fall
  back to the per-record read, so transaction write-behind semantics stay intact. DELETE tombstone
  markers resolve their record lengths from a single whole-file read instead of one pread per marker.
  The canonical-DELETE scanner (which never consumed `WHERE`, so the structured batch path was dead
  code in the harness) is fixed and covered by `CanonicalBatchDelete_EngagesStructuredPath`.
  Measured (same machine, Release, median of 3): comparative DELETE SQL ~12K ÔåÆ **~59K ops/s** and
  Direct ~16K ÔåÆ **~86K ops/s**; UPDATE SQL ~35K ÔåÆ **~44K ops/s**, Direct ~49K ÔåÆ **~63K ops/s**;
  `--pk` DELETE legacy ~64K ÔåÆ **~68K ops/s**, fixed-width ~78K ÔåÆ **~93K ops/s**. Session plan +
  results: `docs/performance/V2_PERFORMANCE_PLAN.md`.
- **Dedicated SQL batch-INSERT fast path (WP14)** ÔÇö `ExecuteBatchSQL` INSERTs no longer build a
  per-row `Dictionary<string, object>`; VALUES clauses are parsed directly into column-ordered
  `object[]` rows (`PreparedInsertStatement.ParseValuesToArray`) and inserted via the new
  `Table.InsertBatch(object[][], columnOrder)` path with full dict-path parity (defaults, AUTO,
  explicit NULL, NOT NULL, PK, hash/B-tree indexes). SQL INSERT throughput measured **+80%**
  (54.5K/s ÔåÆ 98.2K/s in the comparative benchmark), closing the INSERT gap vs SQLite from ~1.9├ù to
  ~1.5├ù. Batch UPDATE also reuses the WP11 in-place field-overwrite fast path (runtime offsets now
  resolve fixed-size fields after variable-length columns; monitored via `Table.TotalInPlacePatches`).
- **AVX-512 validation on real hardware (2026-09-01)** ÔÇö 6-run benchmark on an AVX-512 machine
  confirmed the adaptive SIMD tier (AVX-512 **2ÔÇô26├ù over scalar**, up to **2.7├ù over AVX2** for
  `EuclidSq`/`Normalize`, dims 64ÔÇô1024) and the CRUD profile (beats LiteDB on every operation; INSERT
  at 0.69ÔÇô0.85├ù of SQLite). Full report:
  `docs/benchmarks/AVX512_2026-09-01.md` (+ raw per-run `.md`/`.json` in `docs/benchmarks/avx512-2026-09-01/`).

### Fixed

- **Fixed-width overflow arena silently dropped later rows after an empty value on reopen**
  - the per-table `.ovf` loader (`Storage.ReadAllRecords`) treated a valid zero-length block (written
    for an empty TEXT/BLOB value, e.g. the CQRS outbox `last_error`/`next_attempt_utc` columns) as the
    end of the file. After a reopen every arena block written after such an empty value was never
    loaded, so later rows came back with empty string/BLOB fields and later in-place UPDATE payloads
    read as empty. The persisted `.dat`/`.ovf` bytes were intact - only the reload scan stopped early.
  - Fixed by parsing length-0 records as valid empty records and continuing the scan in both
    `Storage.ReadAllRecords` and the default `IStorage.ReadAllRecords`.
  - Reproduced and verified via the SharpCoreDB.CQRS outbox integration tests
    (`GetUnpublishedAsync` scheduled-future exclusion, `RecordFailureAsync` retry metadata,
    `RequeueDeadLetterAsync` attempt reset) - all previously failed, all green again. Regression
    tests `DirectoryFixedWidthDefaultTests.DefaultConfig_EmptyTextValue_DoesNotHideLaterRowsAfterReopen`
    and `..._UpdateToEmptyAndReopen_KeepsAllRowsIntact`.

- **Single-file (.scdb) fixed-width overflow arena lost values after a reopen with freed blocks**
  - freed arena blocks were serialized as zero-filled gaps; the sequential arena loader misreads the
    first dead region as a corrupt/truncated stream and silently drops every later block, so updated
    and later values came back empty after a reopen (same writer/reader edge-value class as the
    directory-mode fix above, found by the new reopen round-trip matrix). Fixed by persisting freed
    slots as negative-length tombstone markers that are tracked across sessions (`_deadSlots`) and
    skipped on load - the byte stream stays aligned and dead space is reclaimed by the existing
    copy-on-compact pass.

- **New reopen round-trip matrix (`ReopenRoundTripMatrixTests`)** - four storage variants
  (directory fixed-width default, directory legacy variable-length, single-file JSON,
  single-file fixed-width) run insert/update/delete cycles with empty TEXT values interleaved with
  non-empty ones across three reopen + content-verification rounds.

- **Legacy (1.x-upgrade) variable-length delete-after-update resurrection fixed (critical)** - on a
  directory-mode table without fixed-width records (`AutoFixedWidthRecords = false`, i.e. 1.x /
  pre-B7 databases that have not been migrated), an UPDATE appends a new version and the durable
  DELETE tombstone only marked the newest version. An older stale version of the key then won the
  reopen index rebuild ("keep latest position") and the deleted row reappeared after a reopen -
  any 1.x database upgraded to 2.0 was exposed to this on the normal update-then-delete workflow.
  Fixed by purging every remaining (non-tombstoned) record of a deleted key at DELETE time for
  legacy columnar tables (single buffered scan for plaintext files, storage-layer fallback for
  per-record encrypted files). Fixed-width tables (the 2.0 default for new PK tables) were
  unaffected. Regression: `ReopenRoundTripMatrixTests.DirectoryLegacy_UpdateThenDelete_DoesNotResurrectAfterReopen`
  and the round-trip matrix legacy variant now exercises delete-after-update across reopen.

  Full core suite 1777 tests, 0 failed; SharpCoreDB.CQRS.Tests 64/64.

## [2.0.0.1] - 2026-09-01

### Fixed

- **Single-file data corruption under concurrent writes (critical)** ÔÇö the WAL manager wrote to
  the shared file stream with a bare `Position` + `WriteAsync`, while the background write-behind
  worker wrote data pages under a lock. A concurrent `Position` mutation could land WAL bytes on a
  data page, so a table's data block could read back as WAL/registry bytes instead of JSON after a
  reopen (sporadic `JsonException '0x02'` / "Expected 100 rows, got 0"). All `FileStream.Position`
  use is now serialized through `SingleFileStorageProvider.WriteAt` (header, WAL, delta writes,
  reads, defrag). Regression covered by `VacuumStressTests` (failed ~50% before, stable after).
- **4-part patch versioning** ÔÇö this patch ships as `2.0.0.1` (NuGet shows `2.0.0.1`).

## [2.0.0.0] - 2026-09-01

### Release highlights

- **Performance-first engine** ÔÇö point reads **beat SQLite** on the default engine, batch INSERTs
  beat SQLite on PageBased (**194ÔÇô206K vs 109K ops/s**), and the UPDATE/DELETE gap vs SQLite narrowed
  from ~5ÔÇô7├ù to ~1ÔÇô4├ù (in-place field patches + unified delete core).
- **Single-file storage format v2** ÔÇö dynamic/growable metadata layout (Block Registry, FSM, Table
  Directory) with **automatic crash-safe v1 ÔåÆ v2 migration on open** (original preserved as
  `<file>.backup`).
- **Block-level compression** ÔÇö Brotli/GZip/Zstd with configurable presets
  (`BlockCompressionLevel`, `MetadataCompressionLevel`, `CompressionThreshold`).
- **Envelope encryption + full at-rest metadata encryption** (`EncryptionPassword`, per-file DEK,
  key/password rotation) and **configurable metadata sizing** (`FsmSizePages`,
  `BlockRegistrySizePages`, `TableDirectorySizePages`).
- **4-part versioning** ÔÇö all packages now use `n.n.n.n` (this release: `2.0.0.0`).
- **Full change/benchmark report** ÔÇö see
  the `[2.0.0.0]` section: everything that changed
  vs the 1.9 line (the separate `2.0.0.0_WHAT_CHANGED.md` report was removed on 2026-12-15; the benchmark tables live
  in `docs/benchmarks/`).

### SingleFile storage ÔÇö critical compression read-path fixes + configurable presets (PR #352)

- **Fix: zero-copy read paths returning compressed bytes** ÔÇö `GetReadStream()` and `GetReadSpan()`
  served the raw Brotli/GZip bytes when encryption was disabled, causing `JsonException` on
  database reopen. Both methods now check the block's `BlockFlags.Compressed` bit and fall back
  to `ReadBlockAsync` so compressed blocks are always decompressed. Affected databases created
  with `BlockCompression != None` and `EnableEncryption = false` in v1.9.8.
- **Fix: stale `Compressed` flag on block overwrite** ÔÇö `WriteBlockAsync` preserved old flags and
  never updated the `Compressed` bit based on the current write, so a block that grew past the
  compression threshold (256 B default) could be stored compressed but marked uncompressed.
  The flag is now cleared and re-set on every write while preserving all other flags.
- **Configurable compression presets** ÔÇö new `DatabaseOptions.MetadataCompressionLevel`
  (default `Fastest`) and `BlockCompressionLevel` (default `Optimal`) map to the BCL
  `CompressionLevel` via the new `SharpCoreDB.Compression.OptionalCompressionLevel` enum;
  `BlockBrotliCompressionLevel` remains as an obsolete alias. `VacuumMode.Full` preserves the
  block compression level when it creates the temporary file.
- **Zstd support** ÔÇö `BlockCompressionMode.Zstd` (`.NET 11+`, `ZstandardStream`) with a
  `PlatformNotSupportedException` fallback on older runtimes.
- **Regression tests:** `CompressionLevelTests` (31 tests) cover preset defaults, roundtrips,
  size ordering across levels, metadata roundtrips, `GetReadStream`/`GetReadSpan` decompression
  without encryption, and the multi-write stale-flag scenario.


## [2.1.0-preview] - 2026-08-31

### Performance
- **Single-pass SQL DELETE/UPDATE (Issue #7/#8)** ÔÇö the SQL paths no longer materialize matching
  rows twice:
  - `ITable.DeleteAffectedRows(where)` deletes AND returns the affected rows; `ExecuteDelete` uses
    it for RETURNING + `CHANGES()` from a single pass (`Table`/`SingleFileTable` override the
    default; third-party `ITable` implementers keep the two-pass fallback).
  - `ITable.UpdateAffectedCount(where, updates)` applies the update and returns the affected count;
    `ExecuteUpdate` no longer runs a full `Select().Count` for change-tracking.
- **PK fast path extended to batch DML** ÔÇö simple `pk = value` WHERE clauses resolve via the
  primary-key B-tree directly (single search + one read) in `Delete`/`DeleteMultiple`/
  `UpdateMultiple` instead of full-row materialization + per-row PK re-search.
- **Field-level in-place patch on the columnar UPDATE path (fixed-width layout step)** ÔÇö when the
  row's storage position is known (PK B-tree / hash index), only the updated fields are patched at
  their **actual** record offsets (`ComputeActualColumnOffsets` + `TryOverwriteFieldsInPlaceActual`)
  instead of deserialize ÔåÆ mutate ÔåÆ re-serialize of the whole row. A fixed-size field keeps the
  record length unchanged ÔåÆ the write is an in-place overwrite (no file growth), even for columns
  that sit after variable-length TEXT columns. `UpdateAffectedCount`/`UpdateMultiple` now resolve
  rows as (position, row) pairs; variable-width fields that change size still fall back to append.
- **Stale-index regression fix** ÔÇö WHERE-based UPDATE/DELETE entry points load all registered hash
  indexes up front (`EnsureAllRegisteredIndexesLoaded`), so append updates / logical deletes remove
  the stale record from every index (an unloaded index would otherwise be rebuilt from the data
  file including the stale record, resurrecting the pre-update row).
- **Regression tests:** `DmlSinglePassTests` (9 cases) + `FixedWidthPatchTests` (5 cases) ÔÇö
  affected counts, RETURNING pre-delete rows, range/non-indexed WHERE fallbacks, batch PK
  deletes/updates, in-place patch no-growth (after variable columns / by PK), variable-growth
  append fallback, compound WHERE. Full suite green: **1,649 tests, 0 failures**.
- **Single-file `.scdb` (A-track):**
  - **PK hash index (A1)** ÔÇö `FindByPrimaryKey` / `UpdateByPrimaryKey` / `DeleteByPrimaryKey` and
    `SELECT ÔÇª WHERE pk = value` resolve in O(1) instead of an O(N) cache scan (index maintained on
    all mutations, rebuilt on reopen/rollback; numeric literals normalized).
  - **In-place block overwrite (A2)** ÔÇö pinned: a same-length update does not grow the `.scdb`
    (`WriteBlockAsync` reuses the table block offset when the JSON fits).
- **Out-of-line overflow (B1, opt-in):** `DatabaseConfig.FixedWidthRecordLayout` ÔÇö fixed-width
  records with constant size per schema; TEXT/BLOB values in a per-table overflow arena (`.ovf`),
  referenced by a 4-byte offset in the record. Every UPDATE (fixed **or** variable column) is an
  in-place overwrite (`.dat` does not grow). Includes `OverflowArena` (append + cache +
  copy-on-compact), `FixedWidthRecordLayout`, and fixed-width serialize/deserialize/in-place-patch
  wired into the Table dispatcher, PK index rebuild, full-scan guards and StructRow fallback.
  Flag persisted in table metadata, restored from config on reopen.
- **Overflow arena GC (B3)** ÔÇö `CompactStorage` now compacts the overflow arena together with the
  data file: live arena offsets are collected from the current records, the `.ovf` is rewritten
  (copy-on-compact), and the active records' variable slots are re-pointed in place. Dead arena
  blocks from variable updates / deletes are reclaimed.
- **Constant-offset read-path wins (B4)** ÔÇö early-WHERE re-enabled for fixed-width tables using the
  constant slot offsets of `FixedWidthRecordLayout`: numeric predicates read the column directly at
  its slot offset (also when a variable-length column precedes it), string predicates compare the
  arena payload byte-wise against the pre-encoded expected UTF-8, and the StructRow numeric-SIMD
  batch filter (`Vector<T>`) now serves fixed-width tables. Also fixed a latent bug where arena
  block offset 0 (the first block) was treated as "no block" and dropped by compaction / early-WHERE.
- **1.x ÔåÆ 2.0 record-format migration path (B5)** ÔÇö the fixed-width flag is now persisted per table
  in metadata (authoritative on reopen; config no longer overrides the on-disk format). A legacy
  (variable-length) database opened with `DatabaseConfig.FixedWidthRecordLayout = true` auto-migrates
  its columnar tables, and `IDatabase.MigrateTableToFixedWidth(tableName)` provides on-demand
  conversion. A format probe adopts already-fixed-width tables that predate flag persistence and
  skips byte-identical fixed-size-only legacy tables.
- **Arena free-list (B6)** ÔÇö freed overflow blocks are tracked per payload length and reused in
  place (`OverwriteRecordAt`) when a new value has the exact same length, so same-length
  variable-column updates no longer grow the `.ovf` within a session (copy-on-compact still
  reclaims the rest). Also fixed a latent B1 leak where the first arena block (offset 0) was never
  freed on update.
- **Single-file (.scdb) fixed-width (B6)** ÔÇö the fixed-width out-of-line-overflow model now also
  serves single-file tables: with `DatabaseConfig.FixedWidthRecordLayout` the table stores binary
  fixed-width records (variable values in a dedicated overflow block) instead of the legacy JSON row
  array, so value-only updates keep the data block constant-size. The on-disk format is detected on
  reopen (binary blocks are parsed untrimmed), legacy JSON tables migrate via
  `MigrateTableToFixedWidth` (or automatically when the config opts in), and the shared
  `FixedWidthCodec` keeps directory-mode and single-file record formats in sync.
- **Automatic PageBased ÔåÆ Columnar + fixed-width conversion (B6)** ÔÇö `MigrateToFixedWidth` now
  converts page-based tables to Columnar storage in-process (rows re-read via the page engine,
  `.pages` files removed, `DataFile`/`StorageMode`/metadata updated) before rewriting the records
  as fixed-width, and the database-load auto-migration covers PageBased tables as well. Also fixed
  a pre-existing PageBased data-loss bug: single INSERT/UPDATE never flushed the page cache (only
  `CommitAsync`/`Flush` did), so reopened tables returned zero rows ÔÇö dirty pages are now flushed
  when the table/storage engine is disposed.
- **Cross-session arena free-list (B6)** ÔÇö the directory-mode `OverflowArena` derives its free-list
  on load: the fixed-width records in the data file are scanned and every arena block no record
  references is freed, so same-length value updates reuse dead blocks across sessions without
  persisting the free-list itself (single-file tables already restore it per flush via the
  unreferenced-sweep). This closes the last open storage-performance follow-up.
- **Regression tests:** `SingleFilePkIndexTests` (7), `SingleFileWriteTests` (2),
  `FixedWidthRecordLayoutTests` (14, incl. cross-session free-list), `FixedWidthMigrationTests` (8),
  `SingleFileFixedWidthTests` (5). Full suite green: **1,686 tests, 0 failures**.


## [2.0.0-preview.3] - 2026-08-30

### Added
- **Dynamic metadata layout (format v2, #345 Phase 2)** ÔÇö the Free Space Map and Block Registry
  are no longer fixed header regions but **growable named blocks**:
  - the Block Registry is a single growable block rooted at `header.RegistryRootOffset`
    (`[RegistryChunkHeader][BlockEntry...]`), which relocates (grows) automatically when it
    outgrows its current block;
  - the FSM is a named block (`sys:fsm`) tracked in the registry; its serialized bitmap relocates
    (grows) automatically when the database outgrows the initial `FsmSizePages` capacity;
  - `FormatVersion` is bumped to **2** (`FEATURE_DYNAMIC_METADATA`); `BlockRegistrySizePages`
    sizes the **initial** registry block (default 4 pages Ôëê 170 entries; the registry still
    grows on demand beyond that);
  - **automatic v1 ÔåÆ v2 migration on open**: legacy files with fixed-offset metadata are rebuilt
    via a crash-safe temp-file swap (data blocks are never moved ÔÇö checksums/ciphertexts stay
    valid) and the original is preserved as `<file>.backup`;
  - system metadata blocks (`sys:fsm`) are hidden from `EnumerateBlocks()`.
- **Regression tests** ÔÇö format-v1 ÔåÆ v2 migration round-trip (`LegacyMigrationTests`),
  FSM-block growth + data round-trip, dynamic registry growth (300+ blocks), tampered registry
  detection at the new dynamic location.


### Added
- **Block-level Brotli/GZip compression for single-file (`.scdb`) storage** (#344) ÔÇö transparent
  per-block compression applied before encryption on write and removed after decryption on read.
  A per-block `Compressed` flag tracks state, so compressed and uncompressed blocks can coexist in
  one file; defaults to `None` (fully backward compatible). New `DatabaseOptions.BlockCompression`
  and `CompressionThreshold` options.
- **Configurable SingleFile metadata region sizes** (#345) ÔÇö the FSM, Block Registry and Table
  Directory are no longer hard-coded to 4 pages: `DatabaseOptions.FsmSizePages`,
  `BlockRegistrySizePages` and `TableDirectorySizePages` size the regions for large databases
  (>512 MB), and the minimum file extension is now byte-based (~10 MB regardless of `PageSize`).
- **Unicode & large-blob storage regression tests** (#346) ÔÇö CJK, emoji (incl. ZWJ sequences), RTL
  and combining-character roundtrips, plus 16 MB blob block-chaining coverage.
- **Full at-rest encryption for single-file (`.scdb`) databases** ÔÇö beyond block data (#341),
  the **block registry, free-space map and WAL are now encrypted too** (`EncryptionMode = 2`),
  closing the metadata-leakage gap: block/table names, offsets, lengths and allocation patterns
  are no longer visible in plaintext on disk (header + wrapped-key bundle remain the only
  plaintext bootstrap).
- **Envelope-encryption key model** ÔÇö `DatabaseOptions.EncryptionPassword` creates a random
  per-file data-encryption-key (DEK) wrapped by a PBKDF2-HMAC-SHA256-derived key
  (per-file salt, OWASP-2024 iteration default). Raw `EncryptionKey` mode remains supported.
- **Password & key rotation** ÔÇö
  - `IDatabase.ChangeEncryptionPasswordAsync(newPassword)` re-wraps the same DEK with the new
    password (O(1), no data rewrite; increments the header `EncryptionKeyId` rotation counter).
  - `IDatabase.RotateEncryptionKeyAsync(newKey|newPassword)` fully re-keys the database
    (re-encrypts every block + registry + FSM + WAL) via a crash-safe temp-file swap
    (same pattern as Issue #343).
  - Wrong key/password now fails loudly at open (GCM authentication failure) instead of
    silently returning an empty schema.

### Fixed
- **Issue #343 ÔÇö `VacuumAsync(VacuumMode.Full)` crashed with `ObjectDisposedException` under .NET 10
  trimming / Native AOT** (same fix set as the v1.9.8 line on `master`):
  - the full-vacuum stream swap uses direct field assignment (`SwapFileStream`) instead of reflection,
    and error paths read the file size safely (`GetFileSizeSafely`, `-1` fallback);
  - the temp-file extension mismatch that broke full vacuum (`<file>.vacuum.tmp.scdb` vs `<file>.vacuum.tmp`)
    is fixed;
  - single-file (`.scdb`) mode is now fully Native AOT-safe: the row-cache JSON serialization uses the
    source-generated `SingleFileTableJsonContext` + `PolymorphicObjectConverter` (byte-for-byte identical
    output, existing files stay readable), and the batch-flush reflection + `dynamic` calls were replaced
    with internal `TableDirectoryManager`/`BlockRegistry` accessors;
  - regression test `SingleFileDatabase_VacuumFull_Works_And_SurvivesReopen`; `SharpCoreDB.AotSmoke`
    publishes with `PublishAot=true` and runs exit 0 including the single-file full-vacuum path.
  - **Follow-up:** full VACUUM now reloads the block registry / FSM / WAL after the file swap so
    in-memory offsets match the compacted file (fixes stale-offset writes after vacuum).
- **Issue #344 ÔÇö compressed single-file (`.scdb`) databases crashed on reopen + SELECT with
  `JsonException: '0x0B' is an invalid start of a value`**:
  - `WriteBlockAsync` only stamped the per-block `Compressed` flag for brand-new blocks; a table
    row-cache block that was rewritten while it already existed (auto-flush as the JSON grows past
    the compression threshold, or a grow/realloc) was stored compressed **without** the flag, so on
    reopen the raw Brotli/GZip bytes were handed to the JSON parser;
  - `SingleFileTable.EnsureCacheLoaded` now reads the row-cache block through `ReadBlockAsync`
    (which decrypts and decompresses transparently) instead of `GetReadStream` (which returns raw
    on-disk bytes when encryption is off);
  - regression tests `DatabaseFactory_Compression_GrowingTable_ReopenSelectShouldSurvive` and
    `DatabaseFactory_CompressionPlusEncryption_GrowingTable_ReopenSelectShouldSurvive` cover the
    reopen + SELECT path for compression alone and compression + encryption.

## [2.0.0] - 2026-08-28

### Performance-first release ­ƒÜÇ

The v2.0 release closes the v1.x benchmark gap (was **16ÔÇô52x slower than SQLite** on point reads,
updates and deletes). Measured final two-run ranges vs SQLite/LiteDB:

| Operation | v2.0 | SQLite | LiteDB |
|-----------|-----:|-------:|-------:|
| READ ÔÇö Direct / StructRow | 70ÔÇô126K ops/s | 87ÔÇô97K | 14ÔÇô16K |
| READ ÔÇö SQL | 51ÔÇô59K ops/s | 87ÔÇô97K | 14ÔÇô16K |
| INSERT (batch) | 91ÔÇô133K ops/s | 145ÔÇô150K | 66ÔÇô77K |
| UPDATE (batch) | 41ÔÇô59K ops/s | 241ÔÇô296K | 10ÔÇô11K |
| DELETE (batch) | 30ÔÇô142K ops/s | 320ÔÇô367K | 13ÔÇô14K |

### Added
- **`ExecuteQueryStruct(sql, params)`** ÔÇö first-class zero-allocation struct-row SQL reads with a
  cached `VariableLengthSchema` (column layout parsed once, not per row).
- **`FindByPrimaryKey(table, key)` / `FindByIndex(table, col, value)` direct reads** ÔÇö no-SQL
  point lookups (Direct API tier, the benchmark's "Direct" path).
- **`SimpleSelectPlan` zero-reparse SELECT fast path** ÔÇö simple `SELECT ÔÇª WHERE key = @p` plans
  resolve from the query plan cache without re-lexing or re-parsing.
- **SIMD numeric WHERE batch filters** ÔÇö `Vector<T>` batch predicate evaluation for Integer/Long
  columns plus a fixed-offset numeric predicate fast path in columnar scans.
- **Native AOT readiness** ÔÇö AOT-safe `TypeConverter`, `Option<T>` reader,
  `[RequiresDynamicCode]` annotations, source-generated `TableMetadataDto` and
  `SharpCoreDBJsonContext`. `tools/SharpCoreDB.AotSmoke` publishes and runs successfully
  (CREATE/INSERT/query/StructRow/reopen, exit 0).
- **New benchmark APIs & tests** ÔÇö `ExecuteQueryStruct` benchmark path + 5 tests;
  regression test for positional `?` placeholders falling back to the legacy binder.

### Changed
- **Removed hot-path debug file I/O** ÔÇö unconditional `File.AppendAllText` writes to `D:\*.log`
  (per SELECT, per ExecuteSQL, per transaction, per INSERT) are gone. This single artifact was the
  dominant v1.x read bottleneck.
- **`NormalizeSql` is regex-free** with an allocation short-circuit for query-plan-cache keys.
- **All hot-path regexes are compiled** (batch UPDATE/DELETE parsing, provider detection,
  `ExecuteQueryFast`).
- **`HashIndex.Add/Remove` operate on the key only** ÔÇö no full row copies during index maintenance.
- **`UpdateMultiple` no longer copies rows** (`new Dictionary(row)` removed);
  `DeduplicateByPrimaryKey` early-exits on redundant keys.
- **`LookupPositionsUnsafe`** ÔÇö no-copy position lookup under an explicit write-lock contract.
- **DI cached** ÔÇö `IGraphRagProvider` is resolved once instead of per call in
  `GetSharedSqlParser`.
- **Provider fast paths** ÔÇö `OPTIONALLY` keyword check avoids a full parse per `ExecuteReader`;
  span-based single-file and `sqlite_master` detection.
- **Fixed regression** ÔÇö positional `?` placeholders now fall back to the legacy parameter binder
  (previously treated as SQL literals by the fast path).

### Compatibility
- **100% backward compatible** with v1.9.x ÔÇö no public API breaking changes; the fast-path APIs are additive.
- Toolchain locked to **.NET 10 / C# 14** for v2.0.x; .NET 11 / C# 15 planned for v2.1.

### Validation
- **2,412 tests / 0 failures** across all 15 test projects.
- Comparative benchmark recorded after every phase:
  `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/comparative_20260828_*.json`.
- Plan and results: `docs/performance/V2_PERFORMANCE_PLAN.md`.

## [1.9.6] - 2026-08-28

### Fixed
- **Issue 339 ÔÇö `WHERE col IN (...)` silently returned ALL rows (regression)**: every `IN` variant
  (literal lists, parameterized lists, single-value lists, `NOT IN`) was ignored by the predicate
  evaluators and fell through to an "accept all" path:
  - `SingleFileTable.EvaluateSingleCondition` did not recognize `IN`/`NOT IN` at all (single-file
    `.scdb` mode) and returned `true` for every row.
  - `Table.EvaluateWhere` (directory mode) split the value list on spaces ÔÇö `IN ('a', 'b')` lost
    everything after the first value ÔÇö and non-string columns fell into the switch's `default:
    return true`.
  - `SqlParser.EvaluateOperator` (enhanced/AST path) did not strip the surrounding parentheses from
    the value list.
  All three paths now evaluate `IN`/`NOT IN` from the full parenthesized list (quote-trimmed,
  comma-separated) for both string and non-string columns.
- **Single-file parameterized queries threw "Missing required parameter"**: `SingleFileDatabase.BindPreparedSql`
  bound parameters with a local implementation that did not normalize `@`-prefixed keys, so `IN (@p0, @p1)`
  failed against names extracted without the `@` prefix. It now delegates to `ParameterBinder.Bind`, the
  single source of truth for parameter binding.

### Added
- **Regression tests for issue 339**: `WhereInRegressionTests` (12 tests) assert `IN`/`NOT IN` row
  counts for literal and parameterized lists in both single-file and directory mode, and
  `WhereInRegressionEfCoreTests` (2 tests) reproduce the reporter's exact `SharpCoreDBConnection` +
  `.scdb` scenario end-to-end.

## [1.9.5] - 2026-08-27

### Added
- **Regression tests for parameter binding**: `ParametricInsertTests` (9 tests) round-trip
  parameterized INSERT/SELECT/UPDATE with 4ÔÇô11 named parameters and assert the values land in the
  columns the SQL specifies.
- **Regression tests for server parameter pass-through**: `ParameterRoundTripTests` (2 tests)
  validate parameterized INSERT + SELECT over gRPC.
- **ULID specification compatibility tests**: 6 new tests in `UlidTests` validate generation,
  parsing and timestamp extraction against the official ULID test vector
  (`0000XSNJG0MQJHBF4QX1EFD6Y3` / timestamp `1000000000` ms), the 128-bit range (`7ZZZÔÇªZ` accepted,
  `8ZZZÔÇªZ` rejected) and the 48-bit timestamp limit.

### Fixed
- **Issue 336 ÔÇö parameterized INSERT bound values to the wrong columns**: `SqlParser.BindParameters`
  used substring-based replacement, so a parameter name that is a prefix of another (`@t` vs `@tid`)
  corrupted the longer placeholder (e.g. `@tid` ÔåÆ `200id`). Binding is now token-aware via
  `ParameterBinder.Bind` ÔÇö the single source of truth for named and positional parameters ÔÇö and
  replaces every occurrence of each placeholder.
- **Issue 337 ÔÇö SharpCoreDB.Server dropped `request.Parameters`**: `DatabaseService.ExecuteQuery` and
  `ExecuteNonQuery` now translate `request.Parameters` into the parameter dictionary expected by the
  engine. The binary protocol handler now parses bind-message parameter values (and `$n` placeholders)
  and forwards them, and the WebSocket handler forwards parameters as well.
- **ULID encoding was not standards-compliant**: the Crockford Base32 encoder/decoder treated a ULID
  as a plain 128-bit bit stream (RFC-4648 style), so generated ULIDs were not interchangeable with
  other standards-compliant implementations (Python/Java/Go). Encoding now follows the ULID
  specification ÔÇö the first character carries only 3 significant bits ÔÇö and decoding rejects values
  above the 128-bit range. `Ulid.NewUlid(long)` also enforces the 48-bit timestamp limit.
  *Breaking change vs 1.9.4 for previously stored ULID strings, mirroring posseth.global.ulid v2.0.0.*
- **Upgrade path for legacy ULIDs**: new `Ulid.FromLegacy(string)` / `Ulid.TryFromLegacy(...)` convert
  ULIDs generated before 1.9.5 into the current spec-compliant encoding. The 128-bit value
  (timestamp + randomness) is preserved exactly ÔÇö only the Base32 text changes ÔÇö so existing
  `_rowid` values and ULID columns can be migrated one-to-one. The legacy encoder/decoder is kept as
  `Base32.LegacyEncode`/`Base32.LegacyDecode` for migration tooling.
- **Automatic legacy-database detection and one-shot ULID migration**: `Database.NeedsLegacyUlidMigration()`
  tells you whether a database was created before 1.9.5 ÔÇö the ULID encoding generation is recorded in
  the database metadata (directory mode) and in the file-header feature flags (single-file `.scdb` mode),
  so no schema or version guessing is needed. `Database.MigrateLegacyUlids()` rewrites every ULID value
  in every `ULID`-typed column of every table (including hidden `_rowid` primary keys) to the
  spec-compliant encoding, preserving the 128-bit value exactly, and permanently marks the database as
  migrated (subsequent calls are no-ops). Run it once right after upgrading, before writing new rows;
  ULIDs mirrored in plain `TEXT` columns are not rewritten automatically and should be converted with
  `Ulid.FromLegacy` by the application.
- **Flaky `QueryCache_CacheSizeLimit_EvictsLeastUsed`**: the shared (static) trigger registry could
  leak a trigger registered by another test into parallel test runs ("Table audit_log does not
  exist"). Trigger tests now run serialized (`SerialTriggerTests` collection) and clear the registry
  in both setup and teardown.

### Changed
- **Graphical UI moved to SCDMS**: `tools/SharpCoreDB.Viewer` (Avalonia desktop viewer),
  `tools/SharpCoreDB.WebViewer` (Razor Pages web admin portal), `tests/SharpCoreDB.Viewer.Tests` and
  `docs/viewer/*` were removed from this repository. The UI now lives in the standalone repo
  [MPCoreDeveloper/SCDMS](https://github.com/MPCoreDeveloper/SCDMS). See `docs/SCDMS.md`.
- **Documentation is now English-only**: all Dutch-language documentation was translated, including
  the SCDMS migration note, the Examples hub README and the query-routing refactoring plan.
- **NuGet dependencies updated** to their latest stable versions across the whole repository
  (`Directory.Packages.props` and `SharpCoreDB.AppHost`): Aspire.Hosting.AppHost 13.5.3 +
  Aspire.AppHost.Sdk 13.5.3, AWSSDK.Core 4.0.102.1, BLite 5.0.9, MessagePack 3.1.8,
  Microsoft.EntityFrameworkCore.InMemory 10.0.11; the script-client versions (JS `package.json`,
  Python `pyproject.toml`) were synchronized to 1.9.5 and the legacy `SharpCoreDB.nuspec` dependency
  pins were refreshed. Unused Avalonia-related package pins from the removed viewer were deleted.
- **Full version synchronization to 1.9.5** across all packages, internal project references,
  `PackageReleaseNotes`, documentation, NuGet READMEs and test projects.


## [1.9.4] - 2026-08-22

### Added
- **Known Issue 1 ÔÇö opt-in at-rest per-record encryption**: `DatabaseConfig.EnableAtRestRecordEncryption`
  (default `false` for full backward compatibility). When enabled, table data files carry an 8-byte
  magic header and each appended record is AES-256-GCM encrypted; point reads, full scans, PK index
  rebuilds and compaction decrypt transparently. Legacy plaintext files and `NoEncryptMode` remain
  byte-for-byte unchanged; legacy/encrypted file mixing is prevented per file.
- **Known Issue 6 ÔÇö opt-in SQLite integer affinity**: `DatabaseConfig.UseSqliteIntegerAffinity`
  (default `false`). When enabled, `INTEGER` DDL maps to `DataType.Long` (Int64) so values like
  `DateTime.UtcNow.Ticks` fit; the default Int32 path now throws an actionable overflow message
  pointing to `BIGINT`/the flag.
- **Single-file Ôåö directory SQL parity**: single-file mode now handles the full WHERE operator set
  identically to directory mode ÔÇö `LIKE` / `NOT LIKE` (case-insensitive, `%`/`_`, NULL never matches),
  `IS NULL` / `IS NOT NULL`, and `BETWEEN` (inclusive, culture-independent numeric comparison).
  Aggregates (`COUNT`, `SUM`, `AVG`, `MIN`, `MAX`), `GROUP BY`, `IN`, `ORDER BY`, `LIMIT`, `DISTINCT`
  and JOINs already matched via the shared `SqlParser` and are now covered by regression tests.
- **New tests**: `KnownIssuesFixTests` (8, one per known issue incl. backward-compat guards) and
  `SingleFileDirectoryParityTests` (17 parity cases). Final suite: **1,474 tests, 0 failures**,
  15 intentionally-skipped CPU-timing performance benchmarks.

### Changed
- **Version bump 1.9.3 ÔåÆ 1.9.4** across all packable `.csproj` files, `Directory.Packages.props`
  (`SharpCoreDBVersion`), test projects, and documentation (hub docs, per-package READMEs,
  NuGet-readme info, script clients). `DocumentationConsistencyTests` now enforces `1.9.4` as the
  current release label.
- **Known Issue 2 ÔÇö reopen AOORE fix**: `Database.Load()` now pads `DefaultExpressions`,
  `ColumnCheckExpressions` and `ColumnLocaleNames` to the column count, so `ITable.Insert` after a
  reopen no longer throws `ArgumentOutOfRangeException`.
- **Known Issue 3 ÔÇö single-file point operations**: `SingleFileTable.FindByPrimaryKey` /
  `UpdateByPrimaryKey` / `DeleteByPrimaryKey` are now functional (transaction-aware, respect
  `AutoFlush`) instead of returning `null`/`false`.
- **Known Issue 4 ÔÇö read-after-write**: `ExecuteQuery` flushes pending batch-update writes
  (`_batchUpdateActive`) before executing, matching `ExecuteSQL(SELECT)`; plain metadata dirtiness is
  no longer force-flushed per query (avoids page-based engine read regressions).
- **Known Issue 5 ÔÇö SQL validator**: parameter keys are normalized by stripping `@`/`:` prefixes
  (consistent with `SqlParser.ResolveParameter`), removing false "Missing/Unused parameters" warnings
  while genuine mismatches are still reported.
- **Benchmark test fix**: `InsertOptimizationsTests.Baseline_10K_Inserts_Without_Optimizations` used
  an inverted `> 100 ms` assertion (faster machines were marked as failing); replaced by a correct
  functional upper-bound check.

### Fixed
- Directory-mode full-table scan now delegates `LIKE`/`NOT LIKE`/`BETWEEN` single-condition filtering
  to the shared evaluator (previously `BETWEEN` threw "Unsupported operator" and `LIKE` matched NULL
  rows), making directory and single-file semantics identical.

## [1.9.3] - 2026-07-28

### Added
- **SharpCoreDB.Functional.Linq2DB v1.9.3** ÔÇö Full production release of the linq2db adapter.
  - `FunctionalLinq2DbContext` providing `Option<T>`, `Fin<T>`, `Seq<T>` APIs over linq2db (`FindOneAsync`, `QueryAsync` with builder/predicate, `GetAllAsync`, `InsertAsync`/`InsertBatchAsync` (BulkCopy), `UpdateAsync`, `Delete*Async`, `CountAsync`, `ExistsAsync`, `TransactionAsync`).
  - High-performance `BulkCopyAsync` support for batch operations (critical for GraphRAG, AI ingestion, analytics).
  - Complete type mapping schema (`Ulid`, `Guid` (compact N format), `DateTime`/`DateTimeOffset` (ISO), `bool` Ôåö integer for SQLite compatibility).
  - Modern `DataOptions`-based constructors (fixes linq2db deprecation warnings).
  - Comprehensive documentation, examples, and cross-references in root README, `FEATURE_MATRIX`, GraphRAG guide, functional SQL docs, and dedicated package README.

### Changed
- Bumped central `SharpCoreDBVersion` to **1.9.3** in `Directory.Packages.props` and updated all references, package metadata, and documentation.
- All documentation refreshed to highlight the new library as a first-class, production-ready functional LINQ option (especially valuable for agentic/AI and GraphRAG workloads).

### Fixed
- Test projects updated to use compatible SQLite connection strings (`"Data Source=..."`) ÔÇö resolves linq2db `Microsoft.Data.Sqlite` provider parsing errors with SharpCoreDB's `"Path=..."` format.
- `GetByIdAsync` improved with safe fallback and explicit limits.
- All tests in `SharpCoreDB.Functional.Linq2DB.Tests` now pass reliably.
- Build and CI compatibility verified (including Release configuration).

**This is a production-grade release.** The Linq2DB functional adapter is now stable, well-tested, fully documented, and ready for real-world high-throughput use alongside the existing Dapper and EF Core functional packages.

## [1.9.2] - 2026-05-02

### Added
- Explicit backwards compatibility documentation for the optional `SharpCoreDB.Identity` package (confirmed fully compatible with 1.9.1 when paired with matching core version; no API or behavior changes in this release; all Identity tests passing).
- Current test count (2,223) now published in root README, package README patch notes, script client READMEs, and this changelog (per release prep requirements).

### Changed
- **All version numbers updated from 1.9.1 to 1.9.3** across every packable .csproj (Version, internal PackageReference, PackageReleaseNotes), test projects, and all documentation files (root README, docs/INDEX.md, docs/README.md, every src/*/README.md + NuGet.README.md + USAGE.md, script client READMEs, and Identity README).
- DocumentationConsistencyTests.cs updated to enforce "1.9.3" as the current release label in all hub documentation files.
- Root README and per-package documentation now prominently document the changes from 1.9.1 to 1.9.3 (version synchronization, docs refresh, test count publication, release readiness) and the exact current test count of 2,223.
- Identity README expanded with full backwards compatibility section (API stability, dependency pinning guidance, test status).
- All script client (Python/JS) patch notes and documentation labels aligned to 1.9.3.
- Plan execution completed to 100% (all steps from the release prep plan executed, including investigation, documentation, validation, and coverage verification).

### Fixed / Verified
- No remaining current-version "1.9.1" strings in active tags, install commands, or current release labels (only historical references such as "from 1.9.1 to 1.9.3" or "v1.9.1 highlights (previous)" remain, as required for accurate changelog/release notes).
- Identity package: reviewed public surface (SharpCoreDbIdentityService + entities + hasher + options + token provider); confirmed no breaking changes for 1.9.3. Recommended pairing with core at exact same version for optional packages.
- DocumentationConsistencyTests and Identity tests validated as part of release prep.
- Code coverage threshold (18% MIN per CI) verified passing (see validation steps in plan execution).

This release is a pure preparation/synchronization release with zero functional changes and 100% backwards compatibility for all packages including Identity.

## [1.8.0] - 2026-04-29

### Changed
- Synchronized repository versioning for the 1.8.0 release across .NET packages, script clients, and README/NuGet documentation.

## [1.7.2] - 2026-04-28

### Added
- **SIMD LoadUnsafe Optimization**: All 16 columnar SIMD aggregate methods (`SumInt32`, `SumInt64`, `SumDouble`, `MinInt32`, `MinInt64`, `MinDouble`, `MaxInt32`, `MaxInt64` ÔÇö both single-threaded and parallel variants) now use `Vector256.LoadUnsafe(ref data[i])` instead of `Vector256.Create(data.AsSpan(i))`. This eliminates per-iteration `Span<T>` construction and bounds checking overhead in SIMD hot loops, yielding tighter codegen on AVX2 hardware.
- **Auto-ROWID**: Tables created without an explicit `PRIMARY KEY` now receive a hidden `_rowid` column (ULID type, auto-generated). Follows the SQLite rowid pattern ÔÇö invisible in `SELECT *`, visible when explicitly queried via `SELECT _rowid, ...`. See [`docs/features/AUTO_ROWID.md`](features/AUTO_ROWID.md) for full documentation.
- `Table.HasInternalRowId` property (persisted in metadata) to track tables with auto-generated `_rowid`.
- `Table.SelectIncludingRowId()` method for queries that explicitly request `_rowid`.
- `Database.GetColumnsIncludingHidden()` for schema discovery including hidden columns (with `IsHidden` flag).
- `ColumnInfo.IsHidden` property for metadata-driven schema tools.
- `PersistenceConstants.InternalRowIdColumnName` constant (`"_rowid"`).
- 9 dedicated tests for the Auto-ROWID feature in `AutoRowIdTests.cs`.
- **GRAPH_RAG SQL clause**: New top-level `GRAPH_RAG` SELECT clause with `LIMIT`, `WITH SCORE > X`, `WITH CONTEXT`, and `TOP_K` options, plus provider-based execution integration via `IGraphRagProvider`.
- **OPTIONALLY SQL projection mode**: New `OPTIONALLY` keyword after SELECT list enabling `Option<T>` mapping in ADO.NET readers, integrated with `SharpCoreDB.Functional`.
- **SOME/NONE predicates**: New `IS SOME` and `IS NONE` predicates (and NOT variants) supported in parser and runtime evaluators.
- **Major Avalonia UI Viewer update**: SharpCoreDB.Viewer now ships a significantly upgraded Avalonia UI with multi-tab query editor, typed table designer dropdown (including ULID and GUID), multi-language support (EN/DE/FR/ES/IT/NL), and network SharpCoreDB server connection support.
- **FluentMigrator default alignment**: `AddSharpCoreDBFluentMigrator()` now defaults both FluentMigrator generator and processor to SQLite-compatible mode, preventing SQL mismatches between the generator and processor.
- **`Microsoft.Extensions.Logging.Abstractions` bumped to 10.0.7** across all packages.

### Fixed
- Unified `IS NULL` / `IS NOT NULL` behavior across runtime scan, join-helper, and compiled predicate paths.
- Added parser support for scalar function expressions in SELECT columns (including `COALESCE(...)`) and parenthesized subquery expressions.
- Improved `EnhancedSqlParser` malformed SQL detection by flagging unparsed trailing content via `HasErrors`.
- Added LINQ translator handling for `ExpressionType.Convert` / `ConvertChecked` in enum-related comparison scenarios.
- Improved German locale comparison behavior for `├ƒ/ss` equivalence in locale-aware matching.
- Fixed PAGE_BASED mixed-predicate filtering (`column = value AND other_column <= value`) by routing scan-time predicate evaluation through the shared SQL condition evaluator; added regression coverage for `ORDER BY ... LIMIT` retrieval.
- **ColumnStore SIMD consistency**: Cleaned up inconsistent `MaxInt64SIMDDirect` implementation (previously used manual `ref` + `Unsafe.Add` pattern) to use the same `Vector256.LoadUnsafe(ref data[i])` pattern as all other SIMD methods.

### Changed
- Updated project documentation and status reports to reflect current implementation and validation baseline.
- Explicitly documented the remaining deferred single-file parameterized `ExecuteCompiled` disposal deadlock path.
- **Performance test hardening**: `ColumnStore_Average_10kRecords_Under2ms` now runs 10 iterations and asserts the best (minimum) time, with an additional warmup call. This eliminates false failures caused by concurrent test execution, GC pauses, or OS scheduling jitter.
- Ecosystem-wide package version synchronization on `1.7.2`.

## [1.7.1] - 2026-04-15

### Added
- Synchronized package release across the entire ecosystem (`1.7.1`).
- Release automation now publishes all packable SharpCoreDB packages in CI/CD.

### Changed
- Aligned package metadata and version references to the synchronized `1.7.1` release line.

## [1.7.0] - 2026-04-06

### Added
- `SharpCoreDB.Graph.Advanced` package for advanced graph analytics and GraphRAG workflows.
- Functional package family: `SharpCoreDB.Functional`, `SharpCoreDB.Functional.Dapper`, `SharpCoreDB.Functional.EntityFrameworkCore`.
- Expanded optional package guidance for `SharpCoreDB.EventSourcing`, `SharpCoreDB.Projections`, and `SharpCoreDB.CQRS`.

### Changed
- Ecosystem-wide package version synchronization on `1.7.0`.
- Documentation refresh across root/docs/src package README files with per-project features and v1.7.0 changes.
- SIMD aggregate hot loops updated to `Vector256.LoadUnsafe` pattern in columnar paths.

### Fixed
- SQL lexer/parser reliability for parameterized compiled-query execution.
- Metadata flush/reopen reliability paths with backward-compatible metadata format handling.

## [1.6.0] - 2026-03-30

### ­ƒÄë Major Achievement - Phase 12: GraphRAG Enhancement & Vector Search Integration COMPLETE

SharpCoreDB v1.6.0 introduces **GraphRAG (Graph Retrieval-Augmented Generation)** - a comprehensive graph analytics platform with semantic vector search integration for contextually rich search results.

### Ô£¿ Added - Phase 12: GraphRAG Enhancement

#### GraphRAG Engine
- **Real Semantic Search**: Vector search integration with HNSW indexing and SIMD acceleration (50-100x faster than SQLite)
- **Multi-Factor Ranking**: Combines semantic similarity + topological importance + community context
- **Intelligent Caching**: TTL-based result caching with automatic cleanup and memory monitoring
- **Production Performance**: Sub-50ms end-to-end search with linear scaling
- **Enhanced Search Results**: Rich context descriptions combining multiple ranking factors

#### Advanced Community Detection
- **Louvain Algorithm**: O(n log n) modularity optimization - highest accuracy for community detection
- **Label Propagation**: O(m) fast approximation - optimized for large graphs
- **Connected Components**: O(n + m) simple grouping - perfect for basic clustering
- **SQL Integration**: Direct SQL functions for community analysis (`DETECT_COMMUNITIES_LOUVAIN`, `GET_COMMUNITY_MEMBERS`)

#### Comprehensive Centrality Metrics
- **Degree Centrality**: O(n) - Direct connection count measuring popularity
- **Betweenness Centrality**: O(n ├ù m) - Bridge detection for information flow analysis
- **Closeness Centrality**: O(n┬▓) - Distance efficiency measuring accessibility
- **Eigenvector Centrality**: O(k ├ù m) - Influence measurement for prestige analysis
- **SQL Functions**: Direct database functions for all centrality calculations

#### Advanced Subgraph Queries
- **K-Core Decomposition**: Find densely connected subgraphs and core structures
- **Triangle Detection**: Identify mutual relationships and friend-of-friend patterns
- **Clique Detection**: Find complete subgraphs and tightly knit groups
- **Subgraph Extraction**: Extract neighborhoods, paths, and local structures

#### Performance & Optimization Suite
- **Performance Profiler**: Comprehensive operation timing, memory tracking, and benchmarking
- **Memory Optimization**: Batch processing, pooling, and efficient resource management
- **Scaling Strategies**: Horizontal/vertical partitioning for massive graph processing
- **Health Monitoring**: Cache statistics, performance alerts, and diagnostic tools

### ­ƒôÜ Documentation & Examples

#### Comprehensive Documentation Suite
- **API Reference**: Complete XML-documented API with complexity analysis
- **Basic Tutorial**: 15-minute getting started guide for new users
- **Advanced Patterns**: Multi-hop reasoning, custom ranking, production deployment
- **Performance Tuning**: Optimization strategies, scaling guides, troubleshooting
- **Integration Guides**: OpenAI, Cohere, and local embedding provider examples

#### Integration Examples
- **OpenAI Embeddings**: Complete integration with cost tracking and rate limiting
- **Custom Providers**: Extensible interface for any embedding service
- **Production Patterns**: Error handling, caching, monitoring, and scaling

### ­ƒº¬ Testing & Quality Assurance

#### Comprehensive Test Suite
- **20 integration tests** covering all major functionality
- **100% pass rate** with extensive edge case coverage
- **Performance validation** with automated benchmarking
- **Memory safety** verified through comprehensive testing

### ­ƒôè Performance Metrics

#### Benchmark Results
```
GraphRAG Search (k=10):     45ms  (222 ops/sec)
Vector Search (k=10):       12ms  (833 ops/sec)
Community Detection:        28ms  (178 ops/sec)
Enhanced Ranking:            5ms (2000 ops/sec)
```

#### Scaling Characteristics
- **Linear performance scaling** with graph size for all operations
- **Memory efficient**: < 10MB for 10K node graphs with intelligent caching
- **SIMD acceleration**: Hardware-optimized vector operations
- **Batch processing**: Handles large datasets without memory pressure

### ­ƒº╣ Documentation Migration & Cleanup
- Removed obsolete phase-status, kickoff, completion, and superseded planning documents across `docs/archived`, `docs/server`, and `docs/graphrag`.
- Consolidated documentation navigation to canonical entry points:
  - `docs/INDEX.md`
  - `docs/README.md`
  - `docs/server/README.md`
  - `docs/scdb/README_INDEX.md`
  - `docs/graphrag/00_START_HERE.md`
- Updated root `README.md` documentation pointer to canonical index.
- Cleaned stale references to removed files and validated documentation link consistency for removed targets.
