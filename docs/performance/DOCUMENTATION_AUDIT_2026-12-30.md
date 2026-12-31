# Documentation freshness audit — 2026-12-30

**Scope:** every Markdown file under `docs/`, `src/` and `Examples/` was scanned for stale version labels,
outdated package install versions and superseded performance/verification figures. This page records what was
updated, what is deliberately historical, and where the current numbers live.

## Current status of record

- **Current release label:** SharpCoreDB **2.3.22** (.NET 11 / C# 15, `master`). The v2.0 line remains parked on
  `release/v2.0`.
- **Current fair-PK status:** [`docs/manual/performance.md`](../manual/performance.md) §7.1 and §7.14;
  [`docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`](../benchmarks/ARM64_X2_ELITE_2026-12-30.md) §9;
  [`docs/performance/SPEC019_T025_RECORD_READ_CACHE.md`](SPEC019_T025_RECORD_READ_CACHE.md) §5.
- **Latest measured fair-PK product-default encrypted arm** (NOISY ARM64 box, warm-up + median of three 16-rep
  runs, provisional): INSERT **1.14x**, READ **1.04x**, UPDATE **1.09x**, DELETE **1.79x** vs same-run SQLite.
  The T025 per-record cache-invalidation regression was fixed in `469ee272` (before fix 0.720x/1.095x;
  pre-T025 control 1.098x/1.769x).
- **Final verification after the fix and the Functional/docs round:** core suite **10,966 / 0 failed / 1 documented
  skip**; Functional **99/99**, Functional.Dapper 3/3, Functional.EntityFrameworkCore 3/3, Functional.Linq2DB 99/99;
  coverage **PASS 65.48%** over five suites (`97,416` lines / `63,785` covered; SharpCoreDB 72.02%; Functional
  67.53%; EF Core 337/337; linq2db 99/99). `tools/measure-coverage.ps1` now includes `SharpCoreDB.Functional.Tests`
  in its default CI projects so Functional package changes are measured by their own suite (the prior four-suite
  run measured 65.21% at the T025 fix, 65.20% before the Functional suite was added, and left new `FunctionalDb`
  lines uncovered in `codecov/patch`); CI solution filter build 0 errors; `dotnet format whitespace
  --verify-no-changes` clean; SonarCloud PR #1158 gate **OK** at `650a5621` (A/A/A, 0 vulnerabilities, 0.0% new
  duplication, 100% hotspots reviewed).

## Updated active documents

| Area | Files updated | Change |
|---|---|---|
| Performance guide | `docs/manual/performance.md` | Headline and §7.1 replaced with current v2.3.22 provisional fair-PK results; v2.1.0/v2.0 numbers moved to historical §7.1.1; §7.2 guidance refreshed; §7.3.5 mixed path notes later rounds; §7.14 added with T025 root cause, fix, before/after/control table and final verification |
| ARM64 report | `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md` | Top pointer and §9 final fair-PK addendum; sections 1–8 retained as the dated baseline/addenda record |
| Benchmark entry docs | `docs/BENCHMARK_RESULTS.md`, `docs/scdb/README.md`, `docs/PROJECT_STATUS.md`, `docs/benchmarks/default-config-pk.md`, `docs/benchmarks/SHARPCOREDB_COMPARATIVE_BENCHMARKS.md`, `docs/benchmarks/SQLITE_LITEDB_COMPARISON_2026-09-16.md`, `docs/benchmarks/V198_V20_V21_PERFORMANCE_COMPARISON.md`, `docs/benchmarks/AVX512_2026-09-01.md`, `docs/benchmarks/FIXED_WIDTH_BENCHMARK.md`, `docs/benchmarks/ISSUE_56_ACCEPTANCE_CRITERIA.md`, `docs/benchmarks/SHARPCOREDB_VS_ZVEC_COMPARISON.md`, `docs/performance/SPEC019_T021_UPDATE_DELETE_VERDICT.md`, `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md` | Current v2.3.22 status/latest pointers added; old benchmark tables explicitly marked historical snapshots |
| Docs navigation | `docs/INDEX.md`, `docs/README.md`, `README.md`, `NuGet.README.md`, `docs/manual/README.md` | Removed stale "v2.1 manual/measured v2.1 numbers/current line 2.3.18" labels; added links to CQRS/EventSourcing guide, Functional guide and runnable demo |
| CQRS / EventSourcing / Projections | `docs/cqrs/README.md`, `docs/cqrs/QUICKSTART.md`, `docs/cqrs/EVENT_SOURCING_CQRS_GUIDE.md` (new), `src/SharpCoreDB.CQRS/README.md`, `src/SharpCoreDB.EventSourcing/README.md`, `src/SharpCoreDB.Projections/README.md`, `docs/server/EVENT_STREAM_MODEL_FINAL.md`, `docs/manual/ecosystem.md` | Version labels `v2.0.0`/`v1.7.0` updated to `v2.3.22`; install snippets updated; new worked-example guide linked from index and package READMEs |
| Functional | `docs/functional/FUNCTIONAL_GUIDE.md` (new), `src/SharpCoreDB.Functional/README.md`, `src/SharpCoreDB.Functional.Dapper/README.md`, `src/SharpCoreDB.Functional.EntityFrameworkCore/README.md`, `docs/FUNCTIONAL_NULL_SAFETY.md`, `docs/manual/ecosystem.md`, `Examples/README.md`, `Examples/Functional/OrderManagement.FunctionalDemo/` (new runnable example) | New practical guide with corrected Option/Fin composition examples, CRUD, Functional SQL and limits; README chaining example fixed to compile; runnable demo added and executed |
| Active version headers / install snippets | `docs/analytics/README.md`, `docs/analytics/TUTORIAL.md`, `docs/api/SharpCoreDB.Graph.Advanced.API.md`, `docs/collation/COLLATION_GUIDE.md`, `docs/features/AUTO_ROWID.md`, `docs/graphrag/00_START_HERE.md`, `docs/graphrag/README.md`, `docs/graphrag/GRAPH_RAG_SINGLE_SQL.md`, `docs/graphrag/QUERY_PLAN_CACHING.md`, `docs/internals/PROJECTIONS_OPEN_TELEMETRY_METRICS.md`, `docs/scdb/PRODUCTION_GUIDE.md`, `docs/server/ADMIN_TOOLING_GUIDE.md`, `docs/server/ODBC_JDBC_STRATEGY.md`, `docs/server/SECURITY.md`, `docs/storage/STORAGE_MODE_GUIDANCE.md`, `docs/Vectors/README.md`, `docs/Vectors/VECTOR_MIGRATION_GUIDE.md`, `docs/examples/graphrag-*.md`, `docs/examples/integration-openai.md`, `docs/manual/README.md`, `docs/manual/overview.md`, `docs/manual/quickstart.md`, `docs/manual/advanced.md`, `docs/migration/SQLITE_VECTORS_TO_SHARPCORE.md`, `docs/net11/UPGRADE.md`, `src/SharpCoreDB.EntityFrameworkCore/USAGE.md`, `src/SharpCoreDB.EntityFrameworkCore/NuGet.README.md`, `Examples/README.md`, `Examples/CQRS/OrderManagement.CqrsDemo/README.md`, `Examples/Web/SharpCoreDB.CrudApp/README.md` | Version/install labels aligned to `2.3.22` (historical date/version references kept where explicitly historical) |

## New worked-example documentation

- [`docs/cqrs/EVENT_SOURCING_CQRS_GUIDE.md`](../cqrs/EVENT_SOURCING_CQRS_GUIDE.md) — multiple complete examples:
  persistent event-sourced order aggregate, optimistic concurrency with `TryAppendEventsAsync`, snapshots,
  projections/checkpoints, event-to-outbox bridge, event upcasting and embedded-vs-server placement, with
  guarantees/limits and source references.
- [`docs/functional/FUNCTIONAL_GUIDE.md`](../functional/FUNCTIONAL_GUIDE.md) — practical `Option<T>` / `Fin<T>` /
  `Seq<T>` guide with a complete repository/workflow, corrected composition examples, Functional SQL
  (`OPTIONALLY FROM`, `IS SOME`/`IS NONE`, `UNWRAP`), adapters, limits and test commands.
- [`Examples/Functional/OrderManagement.FunctionalDemo`](../../Examples/Functional/OrderManagement.FunctionalDemo/README.md)
  — runnable functional facade demo verified on .NET 11 / C# 15.

The demo also exposed and fixed a Functional SQL defect: `UNWRAP ... AS alias DEFAULT 'x'` wrote the default to
the source-column key while the row carried the alias, so the default was lost. `FunctionalDb` now updates the
alias key (or falls back to the source column when no alias key exists); pinned by
`FunctionalSqlSyntaxTests.Unwrap_Default_AppliesToAliasColumn_WhenEmailIsMissing`.

## Deliberately historical documents

These retain their dated numbers because they are records of specific runs or designs, not current status; each
has a top banner or explicit historical heading pointing to the current status:

- `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md` §1–§8 (morning baseline and T021/T025 addenda; §9 is current)
- `docs/benchmarks/default-config-pk.md`, `docs/benchmarks/SHARPCOREDB_COMPARATIVE_BENCHMARKS.md`,
  `docs/benchmarks/SQLITE_LITEDB_COMPARISON_2026-09-16.md`, `docs/benchmarks/V198_V20_V21_PERFORMANCE_COMPARISON.md`,
  `docs/benchmarks/AVX512_2026-09-01.md`, `docs/benchmarks/FIXED_WIDTH_BENCHMARK.md`,
  `docs/benchmarks/ISSUE_56_ACCEPTANCE_CRITERIA.md`, `docs/benchmarks/SHARPCOREDB_VS_ZVEC_COMPARISON.md`
- `docs/BENCHMARK_RESULTS.md` v1.x/v2.0/v2.1 tables below the current-status block
- `docs/manual/performance.md` §7.1.1 and §7.11–§7.13 dated task verdicts
- `docs/performance/SPEC019_T021_UPDATE_DELETE_VERDICT.md`, `SPEC019_ROUND2_PARAMETERIZED_DML.md`,
  `SPEC019_ROUND3_POINT_LOOKUP.md` and `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`
- `docs/performance/WORKLOG.md` and `docs/CHANGELOG.md` (append-only history; never rewritten)
- older design/plan documents (`docs/performance/V2_PERFORMANCE_PLAN.md`,
  `docs/performance/INSERT_UPDATE_PERFORMANCE_PLAN.md`, `docs/net11/UNION_TYPES_DESIGN.md`,
  `docs/performance/research/`) — retained as design history; current status is §7.1/§7.14 and `WORKLOG.md`

## Addendum — 2026-12-31: documentation audit after the resolved-issue sweeps

**Scope:** active documentation under `docs/`, `src/**/README.md`, `Examples/**/README.md`, root
`README.md`, `CONFORMANCE.md` and `ROADMAP.md` was checked against the closed issues (#1168–#1180 and
#1181–#1222, PRs #1217 and #1225) so that fixed behaviour is no longer described as a current shortcoming or
known issue. Append-only history (`CHANGELOG.md`, `performance/WORKLOG.md`) and dated design/benchmark
snapshots remain untouched as records; any active-behaviour statement in them is superseded by this audit.

| Area | Files updated | Change |
|---|---|---|
| Known-issues report | `docs/sharpcoredb-known-issues.md` | Retitled as historical issue report; every item carries a verified `✅` status note; item 6 is marked intentional default with the `UseSqliteIntegerAffinity` opt-in; "Still open" renamed to resolved design notes. User-store section now describes single-writer rejection (`DatabaseInUseException`) and `MultiWriter` coherence instead of claiming two coherent write handles (#1168, #1201) |
| File layout and single-writer | `docs/DATABASE_FILES.md`, `docs/manual/database.md`, `docs/scdb/PRODUCTION_GUIDE.md` | One writer per database documented for both layouts: second read-write handle rejected (`DatabaseInUseException`, except `ConcurrencyMode.MultiWriter` on directories); read-only handles coexist; truncated `.scdb` reports `ScdbCorruptionException` on open (#1198, #1201); single-file user store documented as supported instead of `NotSupportedException` |
| Backup and restore | `docs/manual/database.md`, `docs/FEATURE_MATRIX.md`, `src/SharpCoreDB.Client/NuGet.README.md` | Snapshot backups re-key to the requested target password and report table/row counts; logical copies/snapshots build under a temporary sibling and move into place only when complete (#1187, #1188); client `VerifyBackupAsync` integrity semantics and `BackupKindNames.Parse` unknown-kind handling documented (#1212, #1213) |
| Transactions and server concurrency | `docs/manual/server.md`, `docs/SCDMS.md`, `docs/server/PER_SESSION_TRANSACTION_ISOLATION.md`, `docs/server/GRPC_CAPABILITY_MATRIX.md`, `docs/server/REST_API.md`, `docs/FEATURE_MATRIX.md`, `ROADMAP.md`, `docs/INDEX.md`, `docs/PROJECT_STATUS.md`, `CONFORMANCE.md` | Removed old "one storage transaction per database / #564 standing limit" framing: `SingleWriter` uses the logical-begin gate model (10 s wait → `TransactionBusy`/`55P03`), `MultiWriter` (directory) gives each session an independent MVCC transaction with per-row first-committer-wins conflicts (`40001`/gRPC `Aborted`; #917); #563/#564/#613 closed; remaining conformance gap is the `CREATE/DROP INDEX/VIEW` in transaction row and old issue references marked closed |
| EF Core | `docs/efcore-provider/Guid-Navigation-Support.md`, `src/SharpCoreDB.EntityFrameworkCore/README.md`, `Examples/SharpCoreDB.EFCoreCrudDemo/README.md`, `docs/manual/providers.md` | Guid FK `Include`/filtered navigation/`AsSplitQuery()` marked resolved and working; workaround/diagnostic section replaced by native support; concurrency tokens included in `UPDATE`/`DELETE` predicates with zero-row `DbUpdateConcurrencyException` (#1219) |
| Providers, sync and extensions | `docs/manual/providers.md`, `src/SharpCoreDB.Data.Provider/REGISTRATION.md`, `src/SharpCoreDB.Data.Provider/README.md`, `docs/sync/README.md`, `Examples/README.md`, `Examples/FluentMigrator/SharpCoreDB.FluentMigratorDemo/README.md` + `Program.cs`, `src/SharpCoreDB.Serilog.Sinks/README.md` + `NuGet.README.md`, `docs/cqrs/EVENT_SOURCING_CQRS_GUIDE.md` | ADO.NET factory auto-registration via module initializer documented (#1218); FluentMigrator `AddSharpCoreDBFluentMigrator()` auto-registers the SQLite generator/processor and the demo no longer calls `AddSQLite()` (#1221); Sync quick starts use `SyncProviderOptions`/`SyncOptions`, crash recovery (#1169/#1215) and SQL→CLR/`DbType`/PK completion (#1206/#1207) documented; Serilog sink ownership documented (#1189); outbox `MessageId` payload-hash formula documented (#1200) |
| Vectors, GraphRAG, server tooling | `docs/Vectors/README.md`, `docs/server/ADMIN_TOOLING_GUIDE.md`, `docs/server/ODBC_JDBC_STRATEGY.md` | Delivered M3/M4 vector features (lexical leg, HNSW/DiskANN sealed component, incremental DiskANN, compaction) moved out of "still open"; `LISTEN/NOTIFY` moved from limitations/not-planned to implemented (#915); remaining rows are genuine backlog or unrelated current limits |

**Deliberately historical records (not rewritten):** `docs/CHANGELOG.md`, `docs/performance/WORKLOG.md`,
dated benchmark/spec reports, the original observation bodies in `docs/sharpcoredb-known-issues.md`
(each prefixed with a resolution note), and historical design documents such as
`docs/server/PER_SESSION_TRANSACTION_ISOLATION.md` (retitled with a resolved status pointing to the
current behaviour). These preserve what was observed at the time; the active guides above are the reference
for current behaviour.
