# Promise ledger — every public promise mapped to the test that would fail without it

This ledger exists to be ahead of the reporter: an AI-style tester reads `README.md`, `NuGet.README.md`,
`FEATURE_MATRIX.md` and the release notes, then probes the product against what it just read. The class of
issue that wins most often is **doc drift** — a sentence that promises behaviour no test pins, or that the
engine stopped honouring. The ledger closes that gap on the product's side of the table.

Rules, enforced by `PromiseLedgerTests` (CI, `tests/SharpCoreDB.Tests/Promises/PromiseLedgerTests.cs`):

- **Every row names a source and an exact quote.** The test fails when the quote no longer appears in that
  source file (the doc changed without the ledger following), or when the source file is gone.
- **Every `Proven` / `Partial` row names at least one proof test class.** The test fails when a named test
  class no longer exists anywhere under `tests/**` — so deleting or renaming a pinned test is a red build.
- **`Unproven` means exactly that: a public promise with no pinning test.** It is an open promise and an
  issue candidate, not a finished row. A row is only `Proven` when the named test fails if the promise stops
  being true — a test that merely touches the area does not count.
- **Every `README.md` → `## Core capabilities` bullet must be covered by at least one row.** A new headline
  promise cannot be added to the README without a proof or an explicit `Unproven` row.
- `Partial` is used when the promise is pinned only for some surfaces, storages or profiles, and the
  `Surface` / `Storage` columns say which — the missing combinations are the backlog.
- **A proof names the test method and the case it would fail on, not only the class** (issue #986, outside review
  §5.2 item 4): `Class.Method`, e.g.
  `RollbackDurabilityTests.Rollback_ThenProcessKilled_ReopenReadsTheRestoredRows`. The class-only form still validates for
  the rows that predate this rule; a new or edited row uses the method form.

Status: `Proven` (a test pins it) · `Partial` (pinned for part of the promise, see Surface/Storage) ·
`Unproven` (no test — open promise).

The `Quote` cell is copied verbatim from the source document (single line, backticks included, `|` escaped as
`\|`). It is not a paraphrase.

| ID | Promise | Source | Quote | Surface | Storage | Proof | Status |
|---|---|---|---|---|---|---|---|
| P-001 | Single-file and directory storage layouts | `README.md` | Single-file (`.scdb`) and directory storage layouts | SQL, ADO.NET | both | `SingleFileDirectoryParityTests`, `SingleFileMetadataParityTests` | Proven |
| P-002 | AES-256-GCM encryption, key management, read-only/open modes | `README.md` | AES-256-GCM encryption, key management, and read-only/open modes | SQL, ADO.NET | both | `EncryptionCoverageTests`, `SingleFileEncryptionTests`, `ReadOnlyModeTests` | Proven |
| P-003 | ACID transactions, WAL, savepoints, reopen persistence | `README.md` | ACID transactions, WAL, savepoints, and reopen persistence checks | SQL | both — not pinned: `CREATE`/`DROP INDEX` and `CREATE`/`DROP VIEW` inside a transaction (#974 follow-up), the multi-writer MVCC layout | `AnsiPhase5Tests`, `AnsiPhase5SavepointTests`, `ReopenRoundTripMatrixTests`, `RollbackDurabilityTests.Rollback_ThenProcessKilled_ReopenReadsTheRestoredRows`, `CreateTableInTransactionTests.Rollback_AfterCreateTableInTransaction_LaterWritesSurviveReopen`, `DdlInTransactionTests.Rollback_AfterCreateTable_RemovesTable_BothLayouts`, `DdlInTransactionTests.Rollback_AfterAlterTableWithUncommittedUpdate_KeepsTheCommittedRows_BothLayouts`, `SavepointFollowupTests.RollbackToSavepoint_AfterReadInTransaction_RemovesInsertedRow_BothLayouts`, `TransactionReadYourWritesTests.Transaction_OwnUpdate_Scan_SeesNewValue_BothLayouts`, `TransactionCrashAtomicityTests.ReplayCommitLog_FinishesTheCommitTheKillInterrupted` | Partial |
| P-004 | SQL surface: joins, subqueries, CTEs, window functions, set operations, views, triggers, generated columns, RETURNING, ON CONFLICT | `README.md` | SQL: joins, subqueries, CTEs, window functions, set operations, views, triggers, generated columns, `RETURNING`, `ON CONFLICT` | SQL | both | `SqliteSyntaxOracleTests`, `CommonTableExpressionTests`, `SetOperationTests`, `DdlProcedureViewTriggerTests`, `ViewPersistenceTests`, `OnConflictUpsertTests`, `WindowFunctionTests`, `AnsiPhase3Tests` | Proven |
| P-005 | Indexes: B-tree, hash, unique, and vector (FLAT, HNSW, DISKANN) | `README.md` | Indexes: B-tree, hash, unique, and vector indexes (`FLAT` exact, `HNSW`, and a **DiskANN / Vamana graph**) | SQL | both | `BTreeIndexTests`, `HashIndexTests`, `SingleFileUniqueIndexTests`, `VectorIndexPersistenceTests`, `DiskAnnIndexTests` | Proven |
| P-006 | Schema metadata: sqlite_master, sqlite_schema, PRAGMA table_info/index_list/foreign_key_list, information_schema | `README.md` | Schema metadata: `sqlite_master`, `sqlite_schema`, `PRAGMA table_info`/`index_list`/`foreign_key_list`, `information_schema` | SQL | both | `SqliteSchemaIntrospectionTests`, `InformationSchemaTests`, `SchemaMetadataTests` | Proven |
| P-007 | Adjustable SQL dialect profiles: Native, SQLite strict, PostgreSQL, T-SQL | `README.md` | Adjustable SQL dialect profiles: Native, SQLite strict, PostgreSQL, T-SQL | SQL | both | `SqlDialectTests`, `DialectProfileTests`, `ProviderDialectSelectionTests` | Proven |
| P-008 | Parameterized queries and prepared/batched execution | `README.md` | Parameterized queries and prepared/batched execution | SQL, ADO.NET | both | `ParameterWritePathTests`, `PreparedStatementTests`, `ExecuteBatchPreparedTests` | Proven |
| P-009 | One encrypted database file (.scdb) with AES-256-GCM and ACID transactions | `README.md` | **One encrypted database file** (`.scdb`) with AES-256-GCM and ACID transactions. | SQL | single-file — not pinned: `CREATE`/`DROP INDEX` and `CREATE`/`DROP VIEW` inside a transaction (#974 follow-up) | `EncryptionCoverageTests`, `SingleFileEncryptionTests`, `RollbackDurabilityTests.Rollback_ThenTheNextTransactionClosedInside_ReopenReadsTheRestoredRows`, `DdlInTransactionTests.Rollback_AfterDropTable_RestoresTable_BothLayouts`, `SavepointFollowupTests.RollbackToSavepoint_AfterReadInTransaction_RemovesInsertedRow_BothLayouts` | Partial |
| P-010 | No native SQLCipher dependency — managed encryption and storage layers | `README.md` | **No native SQLCipher dependency** — the encryption and storage layers are managed .NET code. | packaging | both |  | Unproven |
| P-011 | SQLite-compatible SQL surface with parameterized queries, joins, views, CTEs, RETURNING, ON CONFLICT, schema introspection | `README.md` | **SQLite-compatible SQL surface** with parameterized queries, joins, views, CTEs, `RETURNING`, `ON CONFLICT`, and schema introspection. | SQL | both | `SqliteSyntaxOracleTests`, `ParameterWritePathTests` | Proven |
| P-012 | Embedded and server modes on one engine with ADO.NET, EF Core, linq2db, Dapper, gRPC and PostgreSQL-wire endpoints | `README.md` | **Both embedded and server modes** on the same engine, with optional ADO.NET, EF Core, linq2db, Dapper, gRPC, and PostgreSQL-wire endpoints. | ADO.NET, EF Core, linq2db, Dapper, gRPC, PG wire | both | `AdoNetProviderTransactionTests`, `TemporalPeriodMappingTests`, `FunctionalLinq2DbContextGuardTests`, `FunctionalDapperDbTests`, `GrpcCapabilityContractTests`, `NpgsqlClientToolTests` | Proven |
| P-013 | Deterministic durability tests covering reopen, encryption modes, WAL, single-file storage, crash/restart | `README.md` | **Deterministic durability tests** covering reopen round-trips, encryption modes, WAL, single-file storage, and crash/restart paths. | server, embedded | both | `ReopenRoundTripMatrixTests`, `DurabilityKill9Tests` | Proven |
| P-014 | A .scdb path opened as MultiWriter is refused with NotSupportedException (#917) | `docs/CHANGELOG.md` | A `.scdb` path with `ConcurrencyMode=MultiWriter` is refused by the engine with its existing `NotSupportedException` (directory layout only) | ADO.NET | single-file | `MultiWriterProviderTests` | Proven |
| P-015 | mvcc.layout marker; single-writer open of a multi-writer directory is refused (#917) | `docs/CHANGELOG.md` | `Database.EnsureConcurrencyLayout` now writes `mvcc.layout` into a multi-writer database's directory and refuses a single-writer open of a directory that holds that marker (or the store's `mvcc.log`, for a directory from before the marker) with an `InvalidOperationException` naming `ConcurrencyMode.MultiWriter`. | embedded | directory | `MvccDatabaseTests` | Proven |
| P-016 | A single-file flush racing a queued write persists that write (#921) | `docs/CHANGELOG.md` | The flag is now raised after the enqueue, and `FlushInternalAsync` only clears it when the queue is empty and the registry holds nothing dirty, re-draining (bounded) anything that arrived while it ran. | embedded | single-file | `SingleFileWriteQueueFlushTests` | Proven |
| P-017 | PRAGMA table_info answers SQLite's row shape on both layouts | `docs/FEATURE_MATRIX.md` | SQLite's row shape (`cid, name, type, notnull, dflt_value, pk`) on directory **and** single-file storage | SQL | both | `SqliteSchemaIntrospectionTests` | Proven |
| P-018 | A view survives a reopen on both layouts | `docs/FEATURE_MATRIX.md` | A view **survives a reopen on both layouts** | SQL | both | `ViewPersistenceTests` | Proven |
| P-019 | PostgreSQL wire: SET/SHOW/RESET/DISCARD per connection, read-only connections, FOR UPDATE, RETURNING | `docs/FEATURE_MATRIX.md` | `SET`/`SHOW`/`RESET`/`DISCARD` (settings kept per connection, unsupported values refused), read-only connections and transactions | PG wire | both | `NpgsqlClientToolTests` | Proven |
| P-020 | EXPLAIN returns a versioned JSON plan | `docs/FEATURE_MATRIX.md` | `EXPLAIN <select>` returns a versioned JSON plan (`version`, `format`, `plan`) | SQL, gRPC | both | `QueryPlanExplainTests` | Proven |
| P-021 | Embedded backups: CreateBackup with BackupMode.LogicalCopy (either layout, either direction) | `docs/FEATURE_MATRIX.md` | `DatabaseFactory.CreateBackup` with `BackupMode.LogicalCopy` | embedded | both | `EmbeddedBackupTests` | Proven |
| P-022 | A built vector index is persisted and restored on the next open (both layouts) | `docs/FEATURE_MATRIX.md` | a built index is persisted and restored on the next open (both storage layouts) | VectorSearch | both | `VectorIndexPersistenceTests` | Proven |
| P-023 | Single-file DROP TABLE removes the table's blocks (#919) | `docs/CHANGELOG.md` | Single-file `DROP TABLE` left the table's blocks behind | SQL | single-file | `SingleFileDropTableTests` | Proven |
| P-024 | A UTC DateTime keeps its instant and milliseconds through EF Core (#922) | `docs/CHANGELOG.md` | A UTC `DateTime` saved through EF Core comes back as the instant it was, with its milliseconds (issue #922). | EF Core, SQL | both | `UtcDateTimeRoundTripTests`, `UtcDateTimeStorageTests` | Proven |
| P-025 | The affected-row count belongs to the caller's own statement (#923) | `docs/CHANGELOG.md` | The affected-row count belongs to the caller's own statement again | SQL, ADO.NET | both | `ConcurrentAffectedRowCountTests` | Proven |
| P-026 | A multi-writer table gets no 0-byte record placeholder; NULL survives a reopen | `docs/CHANGELOG.md` | A multi-writer table no longer gets a 0-byte `<table>.dat` placeholder from `CREATE TABLE` | SQL | directory | `MvccDatabaseTests` | Proven |
| P-027 | EF Core temporal types round-trip, plain and nullable (#924) | `docs/FEATURE_MATRIX.md` | EF Core temporal types (`DateTimeOffset`, `DateOnly`, `TimeOnly`, `TimeSpan`, plain and nullable) | EF Core | both | `TemporalPeriodMappingTests` | Proven |
| P-028 | PostgreSQL wire catalog views are answered by executing the engine's views | `docs/FEATURE_MATRIX.md` | are answered by executing the engine's views, so no protocol describes a table differently | PG wire | both | `PgInformationSchemaSchemaTests` | Proven |
| P-029 | ADO.NET GetSchema collections: Tables, Columns, Constraints, ForeignKeys, CheckConstraints, TableScripts, Views, Procedures | `docs/FEATURE_MATRIX.md` | Collections `Tables`, `Columns` (with the key identity flags), `Constraints`, `ForeignKeys`, `CheckConstraints`, `TableScripts`, `Views` and `Procedures` | ADO.NET | both | `ProviderSchemaCollectionsTests`, `SchemaCollectionsTests` | Proven |
| P-030 | gRPC GetSchema reports tables, columns, constraints, indexes and scripts | `docs/FEATURE_MATRIX.md` | Tables, columns (+`ordinal`), `row_id_column`, `type`, `schema_name`, constraints | gRPC | both | `GrpcCapabilityContractTests`, `ClientMetadataIdentityTests` | Proven |
| P-031 | Server backups: differential and incremental chains restore over the live database | `docs/FEATURE_MATRIX.md` | a **differential** stores the blocks changed since a named full, an **incremental** the blocks changed since the previous backup of any kind | REST, gRPC | directory | `DatabaseBackupServiceTests` | Proven |
| P-032 | Server durability: the kill -9 suite proves acknowledged commits survive | `docs/FEATURE_MATRIX.md` | the kill -9 durability suite | server | both | `DurabilityKill9Tests` | Proven |
| P-033 | The ANSI SQL conformance profile is pinned row by row | `CONFORMANCE.md` | every row below is pinned by tests in this repository and guarded by `ConformanceProfileTests` (CI) | SQL | both | `ConformanceProfileTests` | Proven |
| P-034 | Cross-process lock and read-only guarantees on both layouts (#675, #676) | `docs/FEATURE_MATRIX.md` | the cross-process lock on both layouts (#675), read-only guarantees with `ReadOnlyViolation` (#676 item 5) | embedded | both | `ReadOnlyModeTests` | Partial |
| P-035 | ORDER BY reads the whole list: direction, expressions, aliases, ordinals, COLLATE, NULLS FIRST\|LAST | `docs/FEATURE_MATRIX.md` | `ORDER BY` reads the whole list — direction, expressions, aliases, ordinals, `COLLATE`, `NULLS FIRST\|LAST`, quoted identifiers | SQL | both | `SqlAggregateOrderByTests`, `SqliteSyntaxOracleTests`, `WindowFunctionTests` | Proven |

## Open promises (issue candidates)

`P-010` — "no native SQLCipher dependency" is a packaging promise nothing fails on. The natural pin is a test
that asserts the shipped `SharpCoreDB` assembly (and its package closure) carries no native SQLCipher
binary/`DllImport` and that encryption keeps working with only managed code — a reporter could challenge it
with a runtime check and we would have no failing test to show.

## Adding a row

1. Copy the sentence from the source document **verbatim** into `Quote` (single line; escape `|` as `\|`).
2. Name the test **method** in `Proof` that would fail if the promise stopped being true, as `Class.Method` — the
   method name carries the case it fails on (issue #986; the class-only form is kept for the rows that predate the
   rule).
3. If no such test exists yet, add the row with `Status = Unproven` and an empty `Proof` — that row is the
   ticket for the missing test. Never leave a promise out of the ledger.
