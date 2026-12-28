# Tasks: EF Core 11 feature support for the SharpCoreDB provider (epic #951)

**Feature**: `specs/014-efcore-11-features` | **Created**: 2026-12-26

**Status**: planning only. Phase 1 (plan + issues) is done; Phases 2–8 are the implementation tasks, each owned by a
GitHub issue and **not started** by this delivery.

## Phase 1 — Plan and issues (done, no product code)

- [x] T001 Read EF Core 11 "What's New" and "breaking changes" (both updated 2026-12-14) and record every item.
- [x] T002 Read the provider sources (`SharpCoreDBServiceCollectionExtensions.cs`, `Query/*`, `Storage/*`, `Migrations/*`,
  `Temporal/*`, `Infrastructure/SharpCoreDBModelCustomizer.cs`) and the engine capabilities the EF 11 SQL leans on
  (FULL OUTER JOIN, window functions, NULLIF, OCTET_LENGTH, group_concat/STRING_AGG/LISTAGG, CREATE VECTOR INDEX,
  temporal history) and the two engine gaps (SQL/JSON, full-text SQL).
- [x] T003 Write `specs/014-efcore-11-features/spec.md`, `plan.md`, `tasks.md`, `contracts/efcore-11-matrix.md`,
  `quickstart.md`, `checklists/requirements.md`.
- [x] T004 Open the child issues (#944–#950) with context, proposal, acceptance and references, and the epic #951.

## Phase 2 — Compatibility matrix and breaking changes (issue #944, do first)

- [ ] T005 Build `tests/SharpCoreDB.EntityFrameworkCore.Tests/EfCore11CompatibilityTests.cs` with one test per `free`
  matrix row, asserting rows and `ToQueryString()` on directory and single-file.
- [x] T006 Pin the LINQ rows: split-query join pruning + `ORDER BY` key removal; `GroupBy` top-row and reference-nav
  aggregate; single-result subquery reuse (`ROW_NUMBER`); `List.Exists`; `MaxBy`/`MinBy`; `NULLIF`; no-op `CAST`
  stripping; `Queryable.FullJoin` (`FULL JOIN`); `byte[].Any()`.
  Done (#1079 for the last row): EF 11 compacts a conditional that answers NULL into `NULLIF(...)`, the engine answers it
  (`SqlParser.DML.cs` `EvalNullIf`) — pinned by
  `EfCore11CompatibilityTests.NullIf_IsWhatEF11EmitsForAConditionalNull_AndTheEngineAnswersIt` (the SQL text, the rows,
  and the engine's own `NULLIF(10, 10)`/`NULLIF(10, 20)` over the provider's connection). The rest are pinned in the
  same class (`MaxBy_And_MinBy_…`, `FullJoin_…`, `ListExists_…`, `ToOneInclude_WithSplitQuery_…`,
  `GroupBy_…` two tests, `AnEqualityTheColumnAlreadyMatches_CarriesNoCast`, `ByteArrays_…`) and the single-result
  subquery reuse by `DataReaderValueTests.FirstOrDefaultPerRow_AnswersTheNewestPostOrNull`.
- [x] T007 Pin the context rows: `ChangeTracker.GetEntriesForState`, `RemoveDbContext`, `AddPooledDbContextFactory`
  overload, `EF1004` analyzer note.
  Done (#1079): the three context rows are pinned in `EfCore11CompatibilityTests`; the `EF1004` note is pinned by
  `EfCore11BreakingChangesTests.EF1004_ToAsyncEnumerableAnalyzer_ShipsWithTheEFCoreAnalyzers_OfTheVersionThisSuiteBuildsAgainst`
  — the analyzer is EF's own (it ships in `Microsoft.EntityFrameworkCore.Analyzers`, the package EF Core brings in), so
  the provider has nothing to implement: the pin reads that assembly of the EF Core version the suite builds against
  and holds `EF1004` plus its `ToAsyncEnumerableOnQueryableCodeFixProvider`.
- [x] T008 Audit and pin the seven breaking changes (no-migrations throw, migration class naming, `Property` vs
  primitive collections, split-query concurrency throw, owned-instance reuse throw, owned JSON collection warning,
  old-snapshot warning); note the `Microsoft.EntityFrameworkCore.Design` transitive reference guidance in the provider
  README.
  Done (#1079), all in `EfCore11BreakingChangesTests` except the two migrations rows, which are in
  `EfCore11MigrationTests`: no-migrations (`Migrate_WithNoMigrations_…`: EF 11.0.1 defines the event at `Error` level, so
  it logs and the throw needs `ConfigureWarnings(w => w.Throw(RelationalEventId.MigrationsNotFound))` — both halves
  pinned); migration class naming (`EfCore11ShapedMigration_IsAppliedByMigrate_…`); `Property` vs primitive collections
  (`Property_OnAPrimitiveCollection_…`: `IsPrimitiveCollection` false for `Property(...)`, true for the convention-
  discovered member, both `TEXT` and both round-trip); split-query concurrency throw (recorded, not green:
  `SplitQuery_WithAChildRowCorrelatingToNoParent_PinsTheObservedShape` — EF's
  `SplitQueryResultCoordinator.VerifyNoOrphanedChildRows` does not fire on this provider's reader, so a dangling child
  row answers); owned-instance reuse (`OwnedInstance_SharedByTwoOwnedNavigations_ThrowsWhenTheOwnerIsTracked`); owned
  JSON collection warning (`OwnedJsonCollection_WithoutAKey_RaisesTheEF11Warning_AndStopsAtTheOwnedTableGap` — the
  warning fires, `EnsureCreated` then stops at the owned-type table gap); old-snapshot warning
  (`OldSnapshot_MigrateLogsOldMigrationVersionWarning_…`). The `Microsoft.EntityFrameworkCore.Design` guidance is a new
  *Migrations* section in `src/SharpCoreDB.EntityFrameworkCore/README.md`. Two provider defects came out of the audit and
  were fixed here: the model customizer refused every owned type (it called `modelBuilder.Entity(clrType)` for every
  primary key), and `Migrate()` could not be activated at all (no `IHistoryRepository`/`IRelationalDatabaseCreator`
  registration).
- [ ] T009 Move any row that fails to its child issue with the failing test; update `contracts/efcore-11-matrix.md`
  statuses; red proof where a fix was needed; `docs/CHANGELOG.md` entry.

## Phase 3 — Complex types mapped to columns (issue #945)

- [ ] T010 [US2] A `[ComplexType]` model round-trips on both layouts (insert, read, update, `AsNoTracking` projection of
  nested members, nested `ExecuteUpdate`).
- [ ] T011 [US2] `HasKey` on a complex-type property and `HasIndex(c => c.Address.PostalCode)` produce the flattened
  columns and DDL; a query filtering on `Address.PostalCode` uses the index after reopen.
- [x] T012 [US2] Migration from an empty database to that model runs; generated SQL asserted; JSON-mapped complex type
  fails with the named message (`blocked: engine SQL/JSON`).
  Done (#1079): `ComplexTypeTests.Migration_ToTheComplexTypeModel_CreatesTheFlattenedColumns_AndTheEngineRunsIt` on both
  layouts — the model differ → generator → engine sequence, the SQL (`"Address_PostalCode" TEXT NOT NULL`,
  `"Shipping_PostalCode" TEXT,`, `CREATE INDEX "IX_Customers_Address_PostalCode" …`) and a round-tripping row — and
  the JSON row was then pinned as a failure (`ComplexTypeMappedToJson_FailsWithTheNamedColumnNameMessage`: "Property
  'JsonCustomer.Address#Address.PostalCode' cannot have both a column name ('Address_PostalCode') and a JSON property
  name ('PostalCode') configured", the provider's flattened-column naming of #945 standing in the way, not the engine).
  Closed by #1082: a ToJson() complex type is now one json column with json_extract path reads (JsonColumnTests, 9 cases
  on both layouts), and the #1079 pin became the positive `ComplexTypeTests.ComplexTypeMappedToJson_NowBuildsAsOneJsonColumn`.
- [x] T013 [US2] Cover the EF 11 bug-fix scenarios (nested comparison, null complex `ReloadAsync`, TPT, TPH JSON note);
  red proof, EF suite green, `docs/CHANGELOG.md`.
  Done (#1079): nested comparison + nested `ExecuteUpdate` (`NestedProperty_Comparison_And_ExecuteUpdate_…`, already
  there) and the null complex property (`NullComplexProperty_SurvivesReloadAsync`, EF 11's dotnet/efcore#37559). **TPT
  is recorded, not pinned** — the provider does not support it yet: `EnsureCreated` writes one table per entity type (so
  the derived table gets the base columns too) and the `OfType<Dog>()` join answers 0 rows after a successful insert;
  provider work, out of this issue. The TPH-JSON note stays as the matrix records it (a TPH hierarchy needs JSON columns,
  which the mapping above still refuses), so nothing green is possible there either.

## Phase 4 — Vector support (issue #946)

- [ ] T014 [US3] Vector CLR shape -> engine `VECTOR` column mapping with round-trip (confirm the engine storage path
  first); `HasVectorIndex(p => p.Embedding, algorithm)` -> `CREATE VECTOR INDEX … HNSW|FLAT|DISKANN` in migrations and
  `EnsureCreated`; `information_schema.indexes` reports it.
- [ ] T015 [US3] `EF.Functions.VectorDistance(metric, a, b)` -> `vec_distance_*`; `VectorSearch(prop, query, k)` and
  `.WithApproximate()` -> `ORDER BY vec_distance_*(…) LIMIT k`, same ordering as the hand-written engine query.
- [ ] T016 [US3] `IsAutoLoaded = false` default: vector column omitted from the entity SELECT, loaded on explicit
  projection, usable in `WHERE`/`ORDER BY`; `ToQueryString()` asserted; experimental diagnostic on the new APIs.
- [ ] T017 [US3] Red proof, EF suite green, `docs/CHANGELOG.md`; hybrid search stays blocked in the matrix.

## Phase 5 — Temporal CLR period properties and `IsHidden` (issue #947)

- [ ] T018 [US4] EF 11-shaped temporal builder (`IsTemporal(t => t.HasPeriodStart(e => e.PeriodStart))` /
  `HasPeriodEnd`) writing the existing annotations; existing `PropertyBuilder.HasPeriodStart()` chain keeps working.
- [ ] T019 [US4] Mapped period properties: `ValueGenerated.OnAddOrUpdate`, excluded from INSERT/UPDATE, usable in LINQ
  incl. `TemporalAll()`/`TemporalAsOf()`; `IsHidden(false)` includes them in the entity SELECT (default hidden).
- [ ] T020 [US4] Red proof, `TemporalPeriodMappingTests` green, both layouts + reopen, `docs/CHANGELOG.md`.

## Phase 6 — Ordered string aggregation (issue #949)

- [ ] T021 [US5] Verify the engine's `LISTAGG … WITHIN GROUP (ORDER BY …)` on both layouts; record what it cannot express.
- [ ] T022 [US5] Provider translator for `string.Join`/`string.Concat` over a grouping (ordered and unordered) ->
  `LISTAGG … WITHIN GROUP` / `group_concat`; unsupported shapes fall back to client evaluation with a recorded reason.
- [ ] T023 [US5] `ToQueryString()` + row equality against hand-written SQL; red proof, EF suite green,
  `docs/CHANGELOG.md`.

## Phase 7 — Type and member translation parity (issue #948)

- [x] T024 [US6] `Half` -> `REAL` and `UInt128` -> 39-digit zero-padded `TEXT` mappings + round-trip and ordering tests.
  Done (`HalfTypeMapping`, `UInt128TypeMapping`; `TypeAndMemberTranslationParityTests.Half_RoundTrips`,
  `UInt128_RoundTrips`, `UInt128_OrderInSql_IsTheNumericOrder`).
- [x] T025 [US6] `TimeOnly.Hour/Minute/Second` and `DateTimeOffset.DateTime/UtcDateTime/LocalDateTime/Offset.TotalMinutes`
  translations; `Parse(string)` -> `CAST`; `ToOffset`, `new DateTimeOffset(...)`, `EF.Functions.DateTrunc`
  (engine-backed or refused by name).
  Done: `strftime`-backed members, `CAST` for the `Parse` family, `ToOffset` = the column,
  `MakeDateTimeOffset` (preprocessor rewrite of the constructor), `DateTrunc` -> `strftime` and a named refusal for
  `week`/`quarter`/sub-second.
- [x] T026 [US6] `byte[].Any()` over a BLOB column; `ToQueryString()` assertions per translation; red proof, EF suite
  green, `docs/CHANGELOG.md`.
  Done: `LENGTH(x) > 0`; every translation has a `ToQueryString()` assertion and a row-equality test; the red proof is
  the pre-change refusal recorded in the matrix rows (`byte[].Any()` and `TimeOnly.Hour` "could not be translated",
  no `Half`/`UInt128` mapping); EF suite green; CHANGELOG entry added.

## Phase 8 — Migrations generator completeness (issue #950) and close-out

- [ ] T027 [US7] Implement the missing operations: `AddPrimaryKey`/`DropPrimaryKey`, `AddForeignKeyConstraint`/
  `DropForeignKeyConstraint`, `AddUniqueConstraint`/`DropUniqueConstraint`, `RenameColumn`, `RenameIndex`,
  `EnsureSchema`, `UpdateData`, `SqlOperation` - SharpCoreDB-valid SQL, both layouts.
- [x] T028 [US7] EF 11-shaped migration (file-scoped namespace, class name with the migration ID) applied by `Migrate()`;
  snapshot `LastMigrationId` round-trip; `ExcludeForeignKeyFromMigrations()`/`IsConstrained(false)` emit the index and no
  FK constraint; no-migrations throw; old-snapshot warning.
  Done (#1079), in `Migrations/EfCore11MigrationTests.cs` with the migrations in `Migrations/EfCore11MigrationClasses.cs`:
  `_20261118152232_AddBlog` (file-scoped namespace) is applied by `Migrate()` and its history row is read back
  (`EfCore11ShapedMigration_IsAppliedByMigrate_…`); the snapshot's `LastMigrationId` and the old-snapshot warning are
  `OldSnapshot_MigrateLogsOldMigrationVersionWarning_…`; the two FK rows stay pinned in
  `SharpCoreDBMigrationsSqlGeneratorTests` (`Generate_WithAConstrainedAndAnExcludedForeignKey_…`,
  `Generate_WithANonConstrainedForeignKey_…`); the no-migrations row is
  `EfCore11BreakingChangesTests.Migrate_WithNoMigrations_…`. **Provider work this needed:** the provider registered no
  `IHistoryRepository` and no `IRelationalDatabaseCreator`, so `Migrate()` threw while the migrator was activated; issue
  #1079 adds `SharpCoreDBHistoryRepository` (history table in the engine's `information_schema`, the `IF NOT EXISTS`
  create script, named refusals for the `IF … END IF` block scripts the engine cannot write) and registers both
  services. Still open, recorded: `EnsureCreated` writes one `CREATE TABLE` per entity type, so a model with an owned
  type (`OwnsOne`) stops at "Table … already exists".
- [x] T029 [US7] Tooling rows verified (`--add`, `--offline`, `--file`, `.config/dotnet-ef.json`, `-NoBuild`,
  `--context '*'`); matrix updated; `docs/CHANGELOG.md`.
  Done (#1079) as far as a provider test can reach: `--context "*"` and `--offline` are pinned by
  `EfCore11MigrationTests.TwoContextsInOneAssembly_EachResolvesItsOwnMigrations_WithoutOpeningTheDatabase` (two contexts
  in one assembly, each with its own `[DbContext]`-filtered migration assembly; the migration list and the snapshot are
  read without creating a database file). `--add` (create and apply in one step) is the `Migrate()` pin above. `--file`
  / `--startup-file`, `.config/dotnet-ef.json`, `-NoBuild` and the CLI's stdout/stderr split are `dotnet ef`/PMC
  behaviour: they need the EF CLI and touch no provider code, so the matrix rows stay `tooling` with this audit note
  instead of a pin.
- [ ] T030 [US1-US7] Close-out: update `contracts/efcore-11-matrix.md` with every pinned test, `docs/FEATURE_MATRIX.md`
  EF row, measure SC-1..SC-7 (matrix coverage, EF suite count, SQL assertions, round-trips, suites green, Sonar gate).
  **Partly done (#1079):** the matrix carries every pinned test of this issue (the seven breaking-change rows, the
  `EF1004` row, the `NULLIF` row, the complex-type migration and JSON refusal, the four migrations/tooling rows) plus a
  *Provider findings of issue #1079* section, and `docs/FEATURE_MATRIX.md`'s EF Core count was refreshed from the suite
  run of this issue. Still open: the SC-1..SC-7 measurement is the epic's close-out and waits for **#1078** (the JSON
  rows), and two rows of this issue stay recorded rather than pinned (TPT, and the split-query concurrency exception —
  see T013 and T008).

- **#1082** - the JSON-column half of #1078 (ToJson() on a complex property): landed (SharpCoreDBJsonTypeMapping, VisitJsonScalar -> json_extract, the flattened naming skips a JSON-mapped complex type, SharpCoreDBJsonColumns on INSERT/UPDATE; JsonColumnTests 9 cases on both layouts). Open: an owned type mapped to JSON, a JSON column on TPT/TPC, ExecuteUpdate of a JSON member.

## Status (2026-12-28) - what closes the epic

Audit of #951: every child (#944-#950) is closed and the delivered work is pinned - EfCore11CompatibilityTests,
ComplexTypeTests, VectorProviderTests, TemporalPeriodClrPropertyTests + TemporalPeriodMappingTests (14),
OrderedStringAggregationTests (16), SharpCoreDBMigrationsSqlGeneratorTests (25). The two follow-ups:

- **#1078** (open) - the JSON rows the SQL/JSON epic (#959) unblocked (EF.Functions.JsonPathExists / JsonContains, ToJson
  columns, JSON indexes, JSON_CONTAINS); the matrix rows now read engine free, EF translation open.
- **#1079** (this issue) - the remaining pins and audits, done: T008 (seven breaking changes + the Design readme note),
  T007 (EF1004 note), T006 (NULLIF pin), T012/T013 (complex-type migration run + EF 11 bug-fix scenarios), T028/T029 (an
  EF 11-shaped migration applied by Migrate(), tooling rows) and T030 (the FEATURE_MATRIX EF count). Provider work that
  came out of it: `SharpCoreDBHistoryRepository` + `IRelationalDatabaseCreator` (so `Database.Migrate()` runs at all) and
  an owned-type-safe model customizer. Recorded, still open: `EnsureCreated` writes one table per entity type (owned
  types and TPT hierarchies), and EF 11's split-query concurrency exception does not fire on the provider's reader.

