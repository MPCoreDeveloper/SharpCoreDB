# SharpCoreDB Documentation Index

**Status:** Active documentation set (`2.3.24` published — net11.0 / C# 15 on `master`; the v2.0 net10.0 stable line is parked on `release/v2.0`)

## 0. Manual (start here)

The full feature manual with an index of every capability, code examples, and the performance
guide explaining when SharpCoreDB is fastest.

- `manual/README.md` — **Manual index** (table of contents)
- `manual/quickstart.md` — first CRUD in 30 seconds
- `manual/overview.md` — every feature at a glance
- `manual/database.md` — storage, transactions & WAL, encryption
- `manual/data-modeling.md` — types, ULID/rowid keys, constraints, collation
- `manual/indexing.md` — hash, B-tree, expression, partial indexes
- `manual/query.md` — SQL dialect, aggregates, set operations, joins, subqueries
- `manual/performance.md` — ⭐ **Performance Guide** (current v2.3.24 provisional fair-PK status in §7.1/§7.14, historical v2.0/v2.1 reference, API ladder and examples)
- `manual/simd-vector.md` — SIMD analytics, vector search, GraphRAG, time-series
- `manual/server.md` — gRPC/REST server, security, multitenancy, observability
- `server/CHANGE_NOTIFICATIONS.md` — optional change notification service (gRPC/WebSocket/PG auto-NOTIFY, client SDK, resume, backpressure)
- `server/CROSS_NODE_FAN_OUT.md` — optional TLS peer-to-peer change notification fan-out, ordering/de-duplication and metrics
- `cqrs/CHANGE_FEED_BRIDGE.md` — optional Event Sourcing/CQRS change-feed adapter, persistent checkpoints and projection catch-up/rebuild
- `manual/providers.md` — ADO.NET, EF Core, Dapper, linq2db, YesSql, Sync
- `manual/ecosystem.md` — EventSourcing, CQRS, Projections, Distributed, Functional
- `manual/migration.md` — migrate from SQLite / LiteDB / RavenDB

## 0b. Release notes

- `CHANGELOG.md` — **authoritative release history**; `[2.3.24]` (durability and feature release: single-file `FullSync` and directory `meta.dat` crash fixes #1287/#1289; chaos/differential SQLite fixes #1274–#1280/#1285–#1286; faster catalog reads; secure change notifications with cross-node fan-out and the EventSourcing/CQRS/Projections change-feed bridge; automatic maintenance, DELETE slot reuse and SIMD VNNI/SVE2 kernels), `[2.3.23]` (issue-care, reliability and documentation release: fixes #1181–#1184 and #1186–#1222 across Graph/GraphRAG/FullTextIndex, distributed 2PC and shard validation, backup snapshot re-keying and atomic copies, Serilog ownership, Functional SQL, analytics overflow, tokenizer/Error/password-hasher/truncation fixes, outbox ids/retries, directory single-writer enforcement, Provider.Sync metadata/crash recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator; plus the documentation audit), `[2.3.22]` (PostgreSQL-wire TLS/password authentication, SCRAM-SHA-256, RBAC/database grants and RLS-safe catalog routing; SQL/JSON constructors, accessors, aggregates, path indexes and table-valued `json_each`/`json_tree`; EF Core 11 provider parity including JSON columns, vector mapping and migrations; persisted/configured DiskANN and vector-index maintenance; covering and filtered indexes; broader T-SQL and SQLite parity; single-file rollback and registry-flush race fixes #970), `[2.3.21]` (crash-atomic transactions on both layouts — the
single-file page-level undo log `<db>.scdb.txn.bak`, the directory `batch.commit` journal with its end marker and the
block-by-block verification of a 2.3.20 image (#930) — SQL Server's covering-index DDL `CREATE [UNIQUE]
[NON]CLUSTERED INDEX … INCLUDE (…)` with `information_schema.indexes.included_columns` (#931), and `NULLS FIRST|LAST` /
`COLLATE` in a grouped `ORDER BY`), `[2.3.20]` (a patch on the concurrent-writers release: multi-writer transactions
on the MVCC store for every embedded entry point (#927, #929), the single-writer directory refused as MultiWriter with
`DatabaseFactory.ConvertToMultiWriter` beside it (#926) and crash-atomic uncommitted transactions on both layouts
(#928)), `[2.3.18]` (the concurrent-writers release — requirement R-CW,
issue #917: `ConcurrencyMode.MultiWriter` on an MVCC store, row locks `FOR UPDATE`/`NOWAIT`/`SKIP LOCKED` including
the subquery and CTE lifts with a bound `LIMIT` — plus the PostgreSQL-wire feature pass (advisory locks with the
shared forms and `pg_advisory_unlock_all()`, `LISTEN`/`NOTIFY`, `CREATE POLICY`, the dropped-clause notice, the kill -9
durability suite), the session release and `53300` at the session quota, and the fixes for `WITH … UPDATE …
RETURNING`, the EF Core temporal types, two live `DbContext`s, single-file `DROP TABLE` and the per-connection
`CHANGES()`), `[2.3.17]` (the schema and metadata contract — issue #874: schemas, sequences, computed/identity
columns, declared constraint names and `ALTER TABLE … ADD CONSTRAINT` — plus the PostgreSQL-wire catalog pass, the
single-file durability fixes #899/#903–#906, culture-invariant EF Core SQL literals and the WebAdmin removal from
`SharpCoreDB.Server`), `[2.3.16]` (the SQLite/PostgreSQL/T-SQL compatibility
release: the live SQLite syntax oracle, the PostgreSQL wire catalog, the dialect profiles, cryptographic agility
and the ANSI SQL phases), `[2.3.15]` (milestone: ahead of SQLite on all four CRUD
axes of the fair-PK `--pk-default` chart arm — the append-only record read cache, generation-invalidated
table-file pages, the `ConcurrentDictionary.IsEmpty` INSERT regression root-caused and fixed with one volatile
`bool` guard; INSERT 1.090x, READ 1.495x, UPDATE 1.451x, DELETE 1.197x), `[2.3.14]` (fair-PK CRUD parity: DELETE without a payload
decrypt, one-lock contiguous UPDATE commit, the PK point-lookup READ fast path, the uniform-slot tombstone
commit, the literal-SQL UPDATE classifier's span fast paths, the DROP TABLE handle fix, the DatabaseProbe JSON
prefix fix and the fair SQLite INSERT/READ harness arms), `[2.3.13]` (performance, SQLite compatibility and
security: the two advisories closed, strict parser, PostgreSQL transactions/Npgsql, the tool surface, both-layout
lock, parameter binding and the INSERT/READ/parser allocation campaign under the PackageValidation gate),
`[2.3.12]` (a directory database is fully released on
`DisposeAsync`, so `ChangePassword` can rotate its password in-process — issue #663 — plus the four SonarCloud sinks),
`[2.3.11]` (procedure metadata everywhere, the embedded backup
API and the client's typed backup operations), `[2.3.10]` (log hygiene: a query result's value no longer reaches the
batch log — CodeQL 156/157), `[2.3.9]` (catalog persistence, vector-index artifacts, migration
and password change, single-file parity, the dependency policy and the projection/join fixes), `[2.3.7]` (hardening, log hygiene, the `.scdb` header fix and
  the Operate surface), `[2.3.6]` (the #566 session-close fix), `[2.3.5]` (the #563 session-removal fix), `[2.3.4]`
  (toolchain/tests/CI), `[2.3.3]` (server-mode correctness, #553–#560), `[2.3.2]` (container release path, #550),
  `[2.3.1]` (the transaction/ALTER patch), `[2.3.0]` (schema discovery, issue #546), `[2.2.1]`, `[2.2.0]`, and
  the v2.1 line below
- `SCDMS.md` — **what the official studio consumes**, verified contract by contract (gRPC surface, capability ids,
  per-database `SingleWriter`/`MultiWriter` transaction modes)
- `../ROADMAP.md` — **what shipped** (v1.x → 2.3.24) and what is planned (v2.4 / v2.5)
- Per-release reports: the `CHANGELOG.md` sections are the canonical history (`[2.3.x]`, `[2.1.0]`, `[2.0.0.x]`); the
  four superseded `*_WHAT_CHANGED.md` reports were removed on 2026-12-15

## 1. Project Entry Points

- `../README.md`
- `../ROADMAP.md` — shipped vs planned (current line 2.3.24)
- `../Examples/README.md` — runnable end-to-end samples (CQRS, in-memory and persistent EventSourcing, Functional facade, EF Core, FluentMigrator, multi-tenant server, CRUD web, GraphRAG AI assistant; the OrchardCore example lives in its own repository)
- `README.md`
- `FEATURE_MATRIX.md`
- `DATABASE_FILES.md` — database files for tool authors: the two layouts, the `.scdb` header table,
  `DatabaseProbe.Identify`, the one-writer-per-database lock, the read-only guarantees and the error codes
- `TOOL_AUTHORS.md` — what a database tool may rely on: quoting, parameters, paging, which statements write, type names,
  the `EXPLAIN` JSON contract, the supported-version policy, and the sample database
- `PROJECT_STATUS.md`
- `CHANGELOG.md`
- `CONTRIBUTING.md`
- `UseCases.md`
- `manual/README.md` — the v2.3.24 manual (see Section 0)


## 2. Package Documentation (src)

- `../src/SharpCoreDB/README.md`
- `../src/SharpCoreDB/NuGet.README.md`
- `../src/SharpCoreDB/PLATFORM_SUPPORT.md`
- `../src/SharpCoreDB.Server/README.md`
- `../src/SharpCoreDB.Server/NuGet.README.md`
- `../src/SharpCoreDB.Client/README.md`
- `../src/SharpCoreDB.Client/NuGet.README.md`
- `../src/SharpCoreDB.Data.Provider/README.md`
- `../src/SharpCoreDB.Data.Provider/NuGet.README.md`
- `../src/SharpCoreDB.Data.Provider/REGISTRATION.md` — registering the ADO.NET provider in SSMS and other ADO.NET tools
- `../src/SharpCoreDB.EntityFrameworkCore/README.md`
- `../src/SharpCoreDB.EntityFrameworkCore/NuGet.README.md`
- `../src/SharpCoreDB.EntityFrameworkCore/USAGE.md`
- `../src/SharpCoreDB.Extensions/README.md`
- `../src/SharpCoreDB.Extensions/NuGet.README.md`
- `../src/SharpCoreDB.Analytics/README.md`
- `../src/SharpCoreDB.Analytics/NuGet.README.md`
- `../src/SharpCoreDB.VectorSearch/README.md`
- `../src/SharpCoreDB.VectorSearch/NuGet.README.md`
- `../src/SharpCoreDB.Graph/README.md`
- `../src/SharpCoreDB.Graph/NuGet.README.md`
- `../src/SharpCoreDB.Graph.Advanced/README.md`
- `../src/SharpCoreDB.Graph.Advanced/NuGet.README.md`
- `../src/SharpCoreDB.Distributed/README.md`
- `../src/SharpCoreDB.Distributed/NuGet.README.md`
- `../src/SharpCoreDB.Provider.Sync/README.md`
- `../src/SharpCoreDB.Provider.Sync/NuGet.README.md`
- `../src/SharpCoreDB.EventSourcing/README.md`
- `../src/SharpCoreDB.EventSourcing/NuGet.README.md`
- `../src/SharpCoreDB.Projections/README.md`
- `../src/SharpCoreDB.Projections/NuGet.README.md`
- `../src/SharpCoreDB.CQRS/README.md`
- `../src/SharpCoreDB.CQRS/NuGet.README.md`
- `../src/SharpCoreDB.Functional/README.md`
- `../src/SharpCoreDB.Functional.Dapper/README.md`
- `../src/SharpCoreDB.Functional.EntityFrameworkCore/README.md`
- `../src/SharpCoreDB.Functional.Linq2DB/README.md` (new production linq2db adapter with `Option`/`Fin`/`Seq` + BulkCopy)
- `../src/SharpCoreDB.Identity/README.md`
- `../src/SharpCoreDB.Serilog.Sinks/README.md`
- `../src/SharpCoreDB.Serilog.Sinks/NuGet.README.md`
- `../src/SharpCoreDB.Serilog.Sinks/CHANGELOG.md`

## 3. NuGet Publishing

- `../.github/NUGET_PUBLISHING_GUIDE.md`
- `../.github/CI_CD_BEST_PRACTICES.md`

## 4. Server Documentation

- `server/README.md`
- `server/QUICKSTART.md`
- `server/INSTALLATION.md`
- `server/CLIENT_GUIDE.md`
- `server/ADMIN_TOOLING_GUIDE.md`
- `server/REST_API.md`
- `server/BINARY_PROTOCOL_SPEC.md`
- `server/CONFIGURATION_SCHEMA.md`
- `server/SECURITY.md`
- `server/SYSTEM_DATABASES_SECURITY.md`
- `server/PER_SESSION_TRANSACTION_ISOLATION.md` — why true concurrent per-session transactions need a
  storage-engine change, and the B1/B2 options (tracked from #563)
- `cqrs/README.md` — CQRS guide: commands/handlers, aggregate root, outbox retries/dead-letter, hosted worker
- `cqrs/QUICKSTART.md` — fastest CQRS + outbox setup on v2.3.24
- `cqrs/EVENT_SOURCING_CQRS_GUIDE.md` — event sourcing and CQRS worked examples: persistent `SharpCoreDbEventStore`, optimistic concurrency, snapshots, projections/checkpoints, upcasting, event-to-outbox bridge and server-mode placement
- `cqrs/EXTERNAL_API_TRANSACTIONS.md` — external APIs without holding a transaction: the outbox pattern for embedded SharpCoreDB and server mode (sessions, transaction gate, MVCC, dispatcher placement, reconciliation)

## 5. Storage and Engine Internals

- `scdb/README.md`
- `scdb/README_INDEX.md`
- `scdb/ENCRYPTION.md` — full at-rest encryption, key model, password/key rotation, worked example
- `security/CRYPTOGRAPHIC_AGILITY_PLAN.md` — proposed plan for swappable cipher suites, hybrid
  KEM/signatures, crash-safe database-file migration and the swap test
- `scdb/PRODUCTION_GUIDE.md`
- `serialization/README.md`
- `serialization/SERIALIZATION_AND_STORAGE_GUIDE.md`
- `storage/STORAGE_MODE_GUIDANCE.md` — which storage mode to pick, and why
- `storage/SINGLE_FILE_SQL_LIMITATIONS.md` — what `.scdb` single-file SQL does and does not support
- `storage/CONCURRENT_WRITERS_REQUIREMENT.md` — R-CW: concurrent write transactions on one database, the reproducible
  problem and its acceptance tests (R0–R3 in `ConcurrentWriterRequirementTests`)
- `storage/MVCC_ENGINE_DESIGN.md` — the model chosen for R-CW (MVCC commit-LSN snapshots), rules, settled
  decisions, purge/checkpoints, and `MvccStore` (`src/SharpCoreDB/Storage/Mvcc/`, proof in
  `tests/SharpCoreDB.Tests/Mvcc/MvccStoreTests.cs`)
- `serialization/SERIALIZATION_FAQ.md` — common serialization questions

## 6. Engine Implementation Notes

- `internals/JOIN_IMPLEMENTATION.md`
- `internals/DERIVED_TABLE_PROJECTION_PLAN.md` — derived-table/join projection: making a row authoritative for its columns (proposed)
- `internals/SUBQUERY_IMPLEMENTATION.md`
- `internals/SUBQUERY_INTEGRATION_GUIDE.md`
- `internals/OPTIMIZER_ARCHITECTURE.md`
- `internals/OPTIMIZER_GUIDE.md`
- `internals/PROJECTIONS_OPEN_TELEMETRY_METRICS.md`

## 7. GraphRAG, Vector, and Analytics

- `graphrag/00_START_HERE.md`
- `graphrag/README.md`
- `graphrag/GRAPH_RAG_SINGLE_SQL.md`
- `graphrag/METRICS_AND_OBSERVABILITY_GUIDE.md`
- `analytics/README.md`
- `Vectors/DISKANN.md` — ⭐ **DiskANN in SharpCoreDB** — the Vamana graph index: what it does, the measured curve, SQL and C# usage, what it is *not* yet, and the roadmap (epic #968)
- `Vectors/README.md`
- `Vectors/DISKANN_SQL_DDL.md` — `CREATE VECTOR INDEX … USING DISKANN` SQL DDL
- `Vectors/MUNARIUM_INSPIRATION_PLAN.md` — munarium-inspired implementation record + phase status
- `Vectors/MUNARIUM_GAP_ANALYSIS.md` — 2026-09-13 verified module-by-module gaps + borrowed-goodies backlog (historical snapshot)
- `Vectors/MUNARIUM_GAP_ANALYSIS_ROUND2.md` — ⭐ **current (2026-11-30) round-2 analysis + implementation update**: manifest v2/`idx2-` identity, wired `UseContentVerifiedArtifacts`/`HybridFusionAlpha`, UTF-8 shard hash, the remaining seal/open/probes/diagnostics gaps and the M1–M4 sequence
- `Vectors/GRAPHRAG_WITH_DISKANN_EXAMPLE.md` — end-to-end GraphRAG + DISKANN workflow: setup, DDL, conditional ingestion, hybrid query, artifact verification
- `Vectors/PERFORMANCE_NOTES.md` — measured vector-search numbers + open performance work
- `performance/INSERT_UPDATE_PERFORMANCE_PLAN.md` — ⭐ **Insert & Update Performance Plan** (write-path phased plan: measurement protocol, encryption-tax removal, in-place records, targets, owner decisions)
- `performance/NET11_C15_PERFORMANCE_PLAN.md` — ⭐ **.NET 11 GA / C# 15 performance plan** (measured per-stage costs, the refuted-dial list, the UPDATE-mode blocker, phases P0–P3 and the zero-regression rails)
- `performance/CRUD_PARITY_PLAN.md` — draft plan to reach SQLite parity on fair-PK CRUD (phase 0 measurement first, 4–5 day critical path, 8–12 day ceiling)
- `performance/CRUD_PARITY_FEASIBILITY_REVIEW.md` — read-only feasibility evidence against the plan (existing harness arms: SQL-free UPDATE already 1.30× SQLite encrypted, DELETE 0.83× with a 1.47× at-rest tax, second flush 0.0 ms)
- `performance/SQL_UPDATE_PARITY_DEEP_DIVE.md` — deep dive on the two remaining levers for the literal-SQL UPDATE cell: (A) dropping the WHERE-literal string / B-tree span search, (B) parallel classification of large batches, (C) wrapper-pass streamlining — yields, design, risks, test plan

## 7c. Lexical & hybrid search (v2.3.24)

- `../src/SharpCoreDB.Search/NuGet.README.md` — BM25 full-text index, classifying tokenizer, word-only stemmer
- `../src/SharpCoreDB.HybridSearch/NuGet.README.md` — lexical + vector fused by reciprocal-rank fusion
- `performance/graphrag-performance-tuning.md`

## 7b. .NET 11 / C# 15 (the `master` line since the 2026-10-10 promotion)

- `net11/PROMOTION_TO_MAIN.md` — ⭐ **how the net11 line was promoted to `master`** and the net10 line
  parked on `release/v2.0`: the prepared commit series, the flip procedure, the GA checklist
- `net11/UPGRADE.md` — what .NET 11 consumers get (Zstd, Runtime Async, `SharpCoreDB.Net11`)
- `net11/GA_RELEASE_NOTES.md` — ⭐ **.NET 11 GA release notes + checklist** (measured effects, upgrade notes,
  what the repository verified and the owner-only release steps)
- `net11/UNION_TYPES_DESIGN.md` — union-types blueprint; **implemented at GA** as the opt-in
  `SharpCoreDB.Unions` namespace (`QueryOutcome`, `ExecuteOutcome`, `TableLookup`)

## 8. Distributed, Sync, and Migration

- `distributed/README.md`
- `sync/README.md`
- `migration/README.md` — migration scenarios overview + the FluentMigrator FAQ (embedded,
  in-process server and remote gRPC paths, syntax modes)
- `migration/MIGRATION_GUIDE.md` — step-by-step guides per source engine
- `../Examples/FluentMigrator/` — working FluentMigrator + SingleFileDatabase demo

## 9. Functional Programming & Null Safety

- `functional/FUNCTIONAL_GUIDE.md` — practical guide with complete CRUD, Option/Fin/Seq chaining, Functional SQL (`OPTIONALLY FROM`, `IS SOME`/`IS NONE`, `UNWRAP`), adapters and limits
- `../Examples/Functional/OrderManagement.FunctionalDemo/` — runnable functional-facade demo
- `FUNCTIONAL_NULL_SAFETY.md`
- `NULLABLE_VS_OPTIONAL_REBUTTAL.md`

## 10. Benchmarks & Performance

- `CHANGELOG.md` — full per-version change log (`[Unreleased]` on top; `[2.1.0]` and `[2.0.0.x]` for the older lines)
- `manual/upgrade-and-downgrade.md` — compatibility matrix & downgrade policy
- `benchmarks/default-config-pk.md` — default-config fair-PK benchmark + NoEncryptMode root cause
- `manual/performance.md` — ⭐ **Performance Guide**: when SharpCoreDB is fastest + current v2.3.24 provisional results (§7.1/§7.14)
- `performance/DOCUMENTATION_AUDIT_2026-12-30.md` — documentation freshness audits: current performance status, updated labels/guides, deliberately historical snapshots, and the 2026-12-31 resolved-issue sweep addendum
- `benchmarks/ARM64_X2_ELITE_2026-12-30.md` — ARM64 baseline and final §9 addendum (T025 regression fixed; final fair-PK status)
- `performance/SPEC019_T025_RECORD_READ_CACHE.md` — T025 range invalidation/LRU + §5 follow-up fixing the per-record invalidation regression
- `performance/SPEC019_T021_UPDATE_DELETE_VERDICT.md` — dated T021 fair-PK verdict (see §7.14 for final status)
- `performance/SPEC019_ROUND2_PARAMETERIZED_DML.md` — round 2 parameterized DML fast paths
- `performance/SPEC019_ROUND3_POINT_LOOKUP.md` — Spec 019 round 3: authoritative primary-key miss fast path, tests and mixed-workload archives (provisional NOISY box)
- `performance/V2_PERFORMANCE_PLAN.md` — v2.x performance roadmap, root-cause analysis, .NET 11 plan
- `performance/SIMD_VNNI_SVE2.md` — SIMD VNNI/SVE2 quantized kernel survey, parity tests and ratio benchmarks (epic #1255: ARM64 SVE2/NEON measured, x64 VNNI hardware verification pending)
- `benchmarks/SHARPCOREDB_COMPARATIVE_BENCHMARKS.md` — comparative report vs SQLite/LiteDB/BLite
- `BENCHMARK_RESULTS.md` — micro-benchmark suite report (v1.x-era, with v2.0 update)
- `benchmarks/BENCHMARK_METHOD.md`
- `benchmarks/BENCHMARK_SCENARIOS_FINAL.md`
- `benchmarks/SHARPCOREDB_VS_ZVEC_COMPARISON.md`
- `benchmarks/ZVEC_BENCHMARKS_COMPLETE.md`
- `benchmarks/AVX512_2026-09-01.md` — **AVX-512 hardware results** (2026-09-01, real AVX-512 machine): SIMD kernels 2–26× vs scalar + CRUD vs SQLite/LiteDB (raw per-run `.md`/`.json` in `benchmarks/avx512-2026-09-01/`)
- `performance/graphrag-performance-tuning.md`
- `QUERY_PLAN_CACHE.md`
- `../tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/` — runnable harness + `results/*.json`


## 11. Developer Standards

- `../.github/CODING_STANDARDS.md`
- `../.github/SIMD_STANDARDS.md`
- `quality/SONAR_AND_COVERAGE.md` — SonarCloud gate and coverage state; the "a project is only finished when Sonar is green" rule lives in `.clinerules/40-definition-of-done.md`
- `quality/MUTATION_TESTING.md` — Stryker.NET setup, calibrated baselines per slice, and the engine-project scope (runnable since 2026-11-13 with a `test-case-filter`)
- `quality/PROMISE_LEDGER.md` — every public promise mapped to the exact quote in its source document and the test class that would fail without it; `PromiseLedgerTests` gates it, and the seeded SQLite oracle (`SqliteGeneratedOracleTests`) plus `tools/untested-public-api.ps1` are the companion hunters for the next issue

## Documentation Governance

- Files listed in this index are the maintained product documentation set.
- Historical phase-design notes remain in `internals/` for background context.
- Superseded duplicates are removed instead of linked alongside canonical files.
- All documentation is in English only.



