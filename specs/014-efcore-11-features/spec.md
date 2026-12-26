# Feature Specification: EF Core 11 feature support for the SharpCoreDB provider — triage and plan

**Feature Branch**: `[014-efcore-11-features]`

**Created**: 2026-12-26

**Status**: **Plan and issues only — no product code in this delivery** (owner instruction, 2026-12-26). Every
implementation task is an open GitHub issue.

**Input**: User description: "maak ook een [soortgelijk] plan voor de nieuwste EF core 11 features die we eventueel met
sharpcoredb kunnen ondersteunen"

**Related**: epic #951; child issues #944 (compatibility matrix and breaking changes), #945 (complex types mapped to
columns), #946 (vector support), #947 (temporal CLR period properties and `IsHidden`), #948 (type/member translation
parity), #949 (ordered string aggregation), #950 (migrations generator completeness). Reference sources: EF Core 11
"What's New in EF Core 11" and "EF Core 11 breaking changes" (both updated 2026-12-14).

## 1. Problem statement

EF Core 11.0 shipped in November 2026 and the provider already builds against `11.0.1`
(`Directory.Packages.props:82-85`). EF Core 11's What's New has ~35 entries and its breaking-changes page has ~25. Most
of them are **EF-side** - they change the SQL EF emits - so they "work" with SharpCoreDB only as long as the emitted
SQL is SQL the engine can run. A few are **provider work** (new metadata, new DDL, new translations), and three are
**blocked** on engine capabilities SharpCoreDB does not have.

What the provider is today (evidence):

- A relational provider registered through `EntityFrameworkRelationalServicesBuilder`
  (`SharpCoreDBServiceCollectionExtensions.cs:38-57`): connection, type mappings, SQL generator, migrations generator,
  update SQL generator, two translator plugins, model customizer, query translation preprocessor.
- Query SQL: `LIMIT`/`OFFSET` (`SharpCoreDBQuerySqlGenerator.cs:140-158`), no join override (default relational join
  text), no `COLLATE` translation beyond `SharpCoreDBCollateTranslator`.
- Translations: 11 string methods and `DbFunctions.Like` (`SharpCoreDBStringMethodCallTranslator.cs:17-49`); member
  translations `DateTime.Now`, `DateTime.UtcNow`, `string.Length` (`SharpCoreDBMemberTranslator.cs:26-42`).
- **No** complex-type, JSON or vector support: 0 hits for `ComplexProperty|ComplexCollection|ToJson` and 0 hits for
  `Vector|SqlVector` in `src/SharpCoreDB.EntityFrameworkCore` and its tests.
- Type mappings (`SharpCoreDBTypeMappingSource.cs:26-45`): no `Half`, no `UInt128`.
- Migrations: `SharpCoreDBMigrationsSqlGenerator` handles 9 operations (`:27-66`, plus a `PrimaryKeyConstraint`
  override at `:421`); 2 migrations tests, both `InsertData`.
- Temporal: a #802 period mapping (`HasPeriodStart()` on `PropertyBuilder`, `_History` table, `TemporalAll`/
  `TemporalAsOf`), in the pre-EF-11 API shape.

What the engine can back (evidence): `FULL OUTER JOIN` (`Execution/JoinExecutor.cs:34/132`), window functions
(`CONFORMANCE.md` T611), `NULLIF` (`SqlParser.DML.cs:8954`), `OCTET_LENGTH`/`length` (`SqlScalarExpression.cs:71`),
`group_concat`/`STRING_AGG`/`LISTAGG … WITHIN GROUP` (`EnhancedSqlParser.Select.cs:832/1025`),
`CREATE VECTOR INDEX` with `FLAT`/`HNSW`/`DISKANN` plus `ORDER BY vec_distance_* LIMIT k`
(`Database/Execution/Database.Execution.cs:63`, `Database/DatabaseCatalogDto.cs` `PersistedIndexDto.VectorKind`),
temporal history tables, `LIMIT`/`OFFSET`.

What the engine cannot back today:

- **SQL/JSON** - `CONFORMANCE.md`: SQL/JSON *Not supported*; 0 hits for JSON SQL functions (`json_extract`,
  `JSON_VALUE`, `JSON_PATH_EXISTS`, `OPENJSON`) in `src/SharpCoreDB`.
- **Full-text search SQL** - `IIndexKey.FullText` exists and the server schema reports a `FULLTEXT` index type
  (`docs/manual/server.md:85`), but there is no `CONTAINS`/`FREETEXT`/table-valued search surface (1 hit in
  `src/SharpCoreDB`).

## 2. Triage summary (the full matrix is `contracts/efcore-11-matrix.md`)

| EF Core 11 area | Status | Issue |
|---|---|---|
| Better SQL for to-one joins, `GroupBy` enhancements, single-result subquery reuse, `List.Exists`, `MaxBy`/`MinBy`, compact `NULLIF`, no-op `CAST` stripping, .NET 11 `FullJoin` | **free** — EF-side, pinned by tests | #944 |
| `ChangeTracker.GetEntriesForState`, `RemoveDbContext`, `AddPooledDbContextFactory` overload, `EF1004` analyzer, EF CLI on stderr | **free** | #944 |
| Seven breaking changes (no-migrations throw, migration class naming, `Property` vs primitive collections, split-query concurrency throw, owned-instance reuse throw, owned JSON collections obsolete, old-snapshot warning) | **audit + pin** | #944, #950 |
| Complex types stabilised; **keys and indexes on complex-type properties**; lambda chaining | **provider** (columns) | #945 |
| Complex types / JSON columns mapped to JSON, JSON indexes, `EF.Functions.JsonPathExists`, `JSON_CONTAINS` | **blocked** — engine SQL/JSON absent | — |
| `VECTOR_SEARCH()`/vector indexes, vectors not auto-loaded, hybrid search | **provider** on SharpCoreDB's own vector engine (API shape mirrored, SQL not copied) | #946 |
| Temporal period properties as CLR properties, `IsHidden(false)` | **provider** (align the #802 mapping with EF 11's shape) | #947 |
| Ordered `string.Join`/`string.Concat` over a group | **provider** → `LISTAGG … WITHIN GROUP` | #949 |
| `Half`, `UInt128`, `TimeOnly` components, `Parse`, `DateTimeOffset` parts, `EF.Functions.DateTrunc`, `byte[].Any()` | **provider** type/member translation parity | #948 |
| Migrations (FK exclusion, unconstrained relationships, snapshot `LastMigrationId`, class naming, `--add`, `--offline`, `--file`, config file, `-NoBuild`, `--context '*'`) | **provider** (generator covers 9 of ~20 operations) | #950 |
| Full-text search (catalog/index DDL, `FreeTextTable`/`ContainsTable`, hybrid search) | **blocked** — engine has no full-text SQL surface | — |
| Cosmos DB (12 items) and SQL Server-only surface (compat level 160, `DROP_EXISTING`, `SWITCHOFFSET`/`TODATETIMEOFFSET` spellings) | **n/a** | — |

## 3. Decisions (open questions resolved)

| # | Question | Decision |
|---|---|---|
| D1 | Which EF Core 11 features does SharpCoreDB support? | Only those the engine can actually back. Everything else is recorded **blocked** with the engine gap named (SQL/JSON; full-text) — never emulated silently. |
| D2 | Are EF-side ("free") improvements supported without work? | Not until a test pins rows **and** the generated SQL: EF 11 changed the emitted SQL, so `EfCore11CompatibilityTests` is the contract and runs on both storage layouts (#944 first). |
| D3 | How is vector search shaped? | Mirror EF 11's **API** (`HasVectorIndex`, `VectorSearch`, `WithApproximate`, `IsAutoLoaded=false`) on SharpCoreDB's `CREATE VECTOR INDEX` (`FLAT`/`HNSW`/`DISKANN`) + `ORDER BY vec_distance_* LIMIT k` — not SQL Server's `VECTOR_SEARCH()` syntax. |
| D4 | Complex types: columns or JSON first? | Columns first (including keys/indexes on complex-type properties). JSON-mapped complex types and JSON indexes stay blocked on engine SQL/JSON; a JSON mapping must fail with a named error instead of a parse error from generated SQL. |
| D5 | Temporal API shape? | Add the EF 11 shape (`IsTemporal(t => t.HasPeriodStart(e => e.PeriodStart))` / `HasPeriodEnd`, `IsHidden`) beside the existing `PropertyBuilder.HasPeriodStart()` chain; existing models keep working. |
| D6 | How is ordered aggregation expressed? | Translate `string.Join(sep, group.OrderBy(...).Select(...))` to the engine's `LISTAGG … WITHIN GROUP (ORDER BY …)`; do not require ordered `group_concat` in the engine. A shape the engine cannot express falls back to client evaluation with a recorded reason. |
| D7 | Type rules? | `Half` → `REAL`; `UInt128` → zero-padded 39-digit `TEXT` (lexicographic order equals numeric order); `TimeOnly` components and `DateTimeOffset` parts over the engine's date functions; `Parse` → `CAST`; `EF.Functions.DateTrunc` engine-backed or refused by name. |
| D8 | How complete must migrations be? | Cover the operations an EF Core 11 migration actually emits for a relational model: PK/unique/FK add-drop, rename column, rename index, ensure schema, update data, raw SQL — because EF 11's `ExcludeForeignKeyFromMigrations()`/`IsConstrained(false)` change what it emits and the generator handles 9 operations today. |
| D9 | Breaking changes? | Audit each one against the provider and pin it: "throws when no migrations are found" (EF 11 default), migration class names with the migration ID, `Property` no longer configures primitive collections, split-query concurrency throw, owned-instance reuse throw, owned JSON collections obsolete, old-snapshot warning. |

## 4. Functional requirements

### FR-1 — Compatibility matrix and breaking-change audit (issue #944)

`contracts/efcore-11-matrix.md` keeps one row per EF Core 11 What's New entry and per breaking change with status
`free` / `provider` / `blocked` / `n/a`. Every `free` row is pinned by `EfCore11CompatibilityTests` — rows **and**
`ToQueryString()` — on directory and single-file. Every breaking change is audited (no-migrations throw, migration class
names with the id, `Property` vs primitive collections, split-query concurrency throw, owned-instance reuse throw, owned
JSON collection warning, old-snapshot warning). A row that fails moves to its child issue; nothing is `free` without a
test.

### FR-2 — Complex types mapped to columns (issue #945)

A `[ComplexType]` model round-trips on both layouts (insert/read/update, nested `ExecuteUpdate`, nested comparison,
`AsNoTracking` projections, null complex `ReloadAsync`). `HasKey` and `HasIndex` over complex-type properties produce
the flattened columns and the index DDL, and a query filtering on the nested property uses the index. A migration from
an empty database to that model runs. **Blocked:** complex types mapped to JSON (`ToJson`), JSON indexes — those must
fail with a named message naming the engine SQL/JSON gap.

### FR-3 — Vector support in the provider (issue #946)

A vector CLR shape maps to the engine's `VECTOR` column; `HasVectorIndex(prop, algorithm)` emits
`CREATE VECTOR INDEX … HNSW|FLAT|DISKANN` in migrations and `EnsureCreated`; `EF.Functions.VectorDistance(metric, a, b)`
translates to the engine's `vec_distance_*`; `VectorSearch(prop, query, k)` with `.WithApproximate()` translates to
`ORDER BY vec_distance_*(…) LIMIT k` and returns the same ordering as the hand-written engine query; vector properties
default to `IsAutoLoaded = false` (omitted from the entity `SELECT`, loaded on explicit projection, usable in
`WHERE`/`ORDER BY`); the new APIs carry an experimental diagnostic. Hybrid search is blocked on engine full-text search.

### FR-4 — Temporal period properties as CLR properties and `IsHidden` (issue #947)

The EF 11 temporal shape (`IsTemporal(t => t.HasPeriodStart(e => e.PeriodStart))` / `HasPeriodEnd(e => …)`) compiles
against the provider and writes the same annotations as the existing `PropertyBuilder.HasPeriodStart()` chain. A mapped
period property is `ValueGenerated.OnAddOrUpdate`, excluded from INSERT/UPDATE, usable in LINQ including
`TemporalAll()`/`TemporalAsOf()`. `IsHidden(false)` includes the period columns in the entity `SELECT`; the default stays
hidden. Existing temporal tests stay green.

### FR-5 — Ordered string aggregation (issue #949)

`string.Join(separator, grouping.Select(x => v).OrderBy/OrderByDescending(k))` and `string.Concat` over a grouping
translate to the engine's `LISTAGG(v, separator) WITHIN GROUP (ORDER BY k ASC|DESC)` (unordered: `group_concat`/
`LISTAGG`), with no client evaluation. A shape the engine cannot express falls back to client evaluation with a recorded
reason and never emits invalid SQL. NULL semantics follow the engine's aggregate and are pinned.

### FR-6 — Type and member translation parity (issue #948)

`Half` maps to `REAL`; `UInt128` maps to a zero-padded 39-digit `TEXT` (SQL ordering equals numeric ordering);
`TimeOnly.Hour/Minute/Second` and `DateTimeOffset.DateTime/UtcDateTime/LocalDateTime/Offset.TotalMinutes` translate;
`Parse(string)` translates to `CAST`; `ToOffset`, `new DateTimeOffset(...)` and `EF.Functions.DateTrunc` translate to
engine expressions or throw a named "not supported" message; `byte[].Any()` translates over a BLOB column. Every
translation is pinned by a `ToQueryString()` assertion and a row-equality test.

### FR-7 — Migrations generator completeness (issue #950)

`SharpCoreDBMigrationsSqlGenerator` handles the operations an EF Core 11 migration emits: `AddPrimaryKey`/`DropPrimaryKey`,
`AddForeignKeyConstraint`/`DropForeignKeyConstraint`, `AddUniqueConstraint`/`DropUniqueConstraint`, `RenameColumn`,
`RenameIndex`, `EnsureSchema`, `UpdateData`, `SqlOperation` (beside the nine it handles today). An EF 11-generated
migration (file-scoped namespace, class name with the migration id) applies and reverts on both layouts;
`ExcludeForeignKeyFromMigrations()`/`IsConstrained(false)` emit the index and no FK constraint; `Migrate()` with no
migrations throws EF 11's error; an older-version snapshot logs `OldMigrationVersionWarning`; the snapshot keeps
`LastMigrationId`.

### FR-8 — No regression (every issue)

No engine format change, no EF package version change, no change to default behaviour outside the new opt-in APIs (the
`IsAutoLoaded` default for vector properties is the one deliberate default change and is documented in the CHANGELOG).
EF Core suite (180 tests), engine suite and linq2db suite stay green; Sonar gate green; every new public API has XML
docs and an English `docs/CHANGELOG.md` entry under `[Unreleased]`.

## 5. User scenarios

### US1 — every EF Core 11 "free" feature is measured, not assumed (Priority: P1)

The compatibility matrix names every EF Core 11 What's New item and breaking change, and `EfCore11CompatibilityTests`
pins each `free` row on directory and single-file — rows **and** `ToQueryString()`. A feature that EF 11 rewrote and
SharpCoreDB cannot run (or runs differently) fails in the suite instead of in a user's application.

**Independent test**: run the class; a row without a test is a defect in the matrix.

### US2 — a model with complex types migrates and queries (Priority: P1)

```csharp
[ComplexType] public class Address { public string City { get; set; } public string PostalCode { get; set; } }

modelBuilder.Entity<Customer>().HasIndex(c => c.Address.PostalCode);
```

The model creates the flattened columns and the index, round-trips, and `Where(c => c.Address.PostalCode == "1234")`
returns the right rows after reopen. `ToJson()`-mapped complex types fail with a named message ("engine SQL/JSON").

### US3 — vector search through EF Core (Priority: P1)

```csharp
modelBuilder.Entity<Doc>().HasVectorIndex(d => d.Embedding, "HNSW");
var nearest = await context.Docs.VectorSearch(d => d.Embedding, query, k: 10).WithApproximate().ToListAsync();
```

The migration creates an `HNSW` index; the query orders like the engine's `ORDER BY vec_distance_* LIMIT 10`; the entity
`SELECT` omits the vector column and an explicit projection loads it.

### US4 — the EF 11 temporal mapping (Priority: P2)

`IsTemporal(t => { t.HasPeriodStart(e => e.PeriodStart); t.HasPeriodEnd(e => e.PeriodEnd); })` compiles, updates write
history rows, `TemporalAll()` returns them, `Where(e => e.PeriodStart > d)` filters in SQL, and `IsHidden(false)` puts
the period columns into the entity `SELECT`.

### US5 — ordered string aggregation without client evaluation (Priority: P2)

`string.Join(", ", posts.OrderByDescending(p => p.Id).Select(p => p.Title))` inside a projection translates to
`LISTAGG(p.Title, ', ') WITHIN GROUP (ORDER BY p.Id DESC)`; rows and `ToQueryString()` are asserted.

### US6 — EF 11 types and translations (Priority: P3)

`Half` and `UInt128` round-trip; `TimeOnly.Hour`, `DateTimeOffset.UtcDateTime`, `int.Parse(code) > 5`,
`EF.Functions.DateTrunc("day", d)` translate (or `DateTrunc` is refused by name); `b.Data.Any()` translates.

### US7 — EF Core 11 migrations apply and revert (Priority: P1)

An EF 11-generated migration (file-scoped namespace, class name with the migration id) with a PK, an FK, an index, a
`RenameColumn`, a data seed and `ExcludeForeignKeyFromMigrations()` applies green on both layouts and reverts; the
snapshot keeps `LastMigrationId`; a missing-migrations `Migrate()` throws EF 11's error; an old snapshot logs
`OldMigrationVersionWarning`.

## 6. Non-goals and blocked rows

- **Blocked on engine SQL/JSON** (recorded in the matrix, not in scope): JSON columns / complex types mapped to JSON
  (`ToJson`), JSON indexes, `EF.Functions.JsonPathExists`, `EF.Functions.JsonContains`, `JSON_CONTAINS` translations.
- **Blocked on engine full-text search**: `HasFullTextIndex`, `FreeTextTable`, `ContainsTable`, hybrid vector +
  full-text search.
- **Not applicable**: every Azure Cosmos DB item (12 in What's New, 9 in breaking changes) and the SQL Server-only
  surface (compatibility level 160 default, `DROP_EXISTING` index rebuild, `SWITCHOFFSET`/`TODATETIMEOFFSET` spellings,
  full-text catalog SQL, `VECTOR_SEARCH()` SQL).
- **Out of scope**: changing the engine's SQL/JSON or full-text surface (separate specs); EF Core version bumps;
  EF tools internals; `Microsoft.Data.SqlClient` 7.0.

## 7. Phases and issue mapping

| Phase | Issue | Content | Blocks |
|---|---|---|---|
| 0 | epic #951 | this spec, plan, tasks, matrix, quickstart, checklist | — |
| 1 | #944 | compatibility matrix, `EfCore11CompatibilityTests`, breaking-change audit | every other child (the matrix decides what is broken) |
| 2a | #945 | complex types mapped to columns, keys/indexes on complex-type properties | #950 (index/PK DDL) |
| 2b | #950 | migrations generator operations, EF 11 migration shape, FK exclusion, tooling rows | #945, #946 (new operations) |
| 3 | #946 | vector type mapping, `HasVectorIndex`, `VectorDistance`, `VectorSearch`/`WithApproximate`, `IsAutoLoaded` | — |
| 4 | #947 | EF 11 temporal shape, CLR period properties, `IsHidden` | — |
| 5 | #949 | ordered string aggregation -> `LISTAGG … WITHIN GROUP` | — |
| 6 | #948 | `Half`, `UInt128`, `TimeOnly` components, `Parse`, `DateTimeOffset` parts, `DateTrunc`, `byte[].Any()` | — |
| 7 | epic #951 | close-out: matrix complete, SC-1..SC-7 measured, CHANGELOG + FEATURE_MATRIX | — |

## 8. Acceptance tests

| Class (new unless stated) | Issue | What it pins |
|---|---|---|
| `EfCore11CompatibilityTests` | #944 | one test per `free` matrix row: rows + `ToQueryString()` on directory and single-file; the seven breaking-change rows |
| `ComplexTypeColumnTests` | #945 | `[ComplexType]` round-trip, nested `ExecuteUpdate`, `HasKey`/`HasIndex` over complex-type properties, migration DDL, JSON mapping refused by name |
| `VectorEfCoreTests` | #946 | vector mapping round-trip, `HasVectorIndex` -> `CREATE VECTOR INDEX … HNSW`, `VectorDistance`, `VectorSearch(...).WithApproximate()` ordering equals the engine query, `IsAutoLoaded` default |
| `TemporalPeriodMappingTests` (existing, extended) | #947 | EF 11-shaped configuration, CLR period properties in LINQ, `TemporalAll()`/`TemporalAsOf()`, `IsHidden(false)` in the SELECT |
| `StringAggregateTranslationTests` | #949 | `string.Join`/`string.Concat` over a grouping, ordered and unordered, `ToQueryString()`, fallback shapes |
| `TypeTranslationParityTests` | #948 | `Half`, `UInt128` ordering, `TimeOnly` components, `DateTimeOffset` parts, `Parse`, `DateTrunc`, `byte[].Any()` |
| `SharpCoreDBMigrationsSqlGeneratorTests` (existing, extended) + `MigrationsEfCore11Tests` | #950 | every implemented operation, EF 11-shaped migration apply/revert, `ExcludeForeignKeyFromMigrations`, no-migrations throw, old-snapshot warning, snapshot `LastMigrationId` |
| `EfCoreCommonCallTests`, `TemporalPeriodMappingTests`, the remaining EF suite (180 tests today) | all | no regression |

## 9. Risks

- **"Free" rows are not free.** EF 11 changed the SQL it emits (join pruning, `ROW_NUMBER` subqueries, `NULLIF`,
  `FULL JOIN`, `CAST` stripping). Mitigation: #944 first, every row asserted by rows **and** `ToQueryString()` on both
  layouts; a failing row becomes its own fix, not a skipped test.
- **Blocked rows pulled in by accident.** A JSON or full-text model would surface as an engine parse error from the
  middle of generated SQL. Mitigation: the JSON mapping fails with a named message; the matrix lists the blocked rows
  and the engine gap; a blocked row only changes status with an engine spec.
- **Vector API drift.** EF 11's vector APIs are experimental (`EF9105`/`EF9106`). Mitigation: SharpCoreDB mirrors the
  API shape behind its own experimental diagnostic, documents it as experimental, and answers with the engine's own
  `vec_distance_*`/`CREATE VECTOR INDEX` rather than SQL Server syntax.
- **Default change (`IsAutoLoaded = false`).** A vector property silently absent from an entity could surprise a reader.
  Mitigation: documented in the CHANGELOG and the provider README; an explicit projection and `IsAutoLoaded = true` both
  documented; tests assert both paths.
- **Migration shape change (class names, file-scoped namespaces, `LastMigrationId`).** Existing SharpCoreDB migrations
  are untouched by EF 11; new ones must work. Mitigation: #950 tests a new EF 11-shaped migration and an old snapshot.
- **SQL Server-specific translations are not portable.** `Parse` -> `CAST`, `DateTrunc`, `DateTimeOffset` parts exist
  for SQL Server/SQLite providers in EF 11; implementing them for SharpCoreDB must keep ANSI/SQLite behaviour
  unchanged in the other profiles. Mitigation: translations are provider-only, pinned by `ToQueryString()` and by the
  SQLite oracle suite staying green.
- **Scope drift into engine work.** A blocked row may tempt an engine change mid-epic. Mitigation: §6 excludes it; the
  engine gap gets its own spec when chosen.

## 10. References

- EF Core 11: "What's New in EF Core 11" - https://learn.microsoft.com/en-us/ef/core/what-is-new/ef-core-11.0/whatsnew
- EF Core 11: "Breaking changes" - https://learn.microsoft.com/en-us/ef/core/what-is-new/ef-core-11.0/breaking-changes
- Epic #951; child issues #944, #945, #946, #947, #948, #949, #950.
- Provider sources: `src/SharpCoreDB.EntityFrameworkCore/SharpCoreDBServiceCollectionExtensions.cs`,
  `Query/SharpCoreDBQuerySqlGenerator.cs`, `Query/SharpCoreDBStringMethodCallTranslator.cs`,
  `Query/SharpCoreDBMemberTranslator.cs`, `Storage/SharpCoreDBTypeMappingSource.cs`,
  `Migrations/SharpCoreDBMigrationsSqlGenerator.cs`, `Temporal/SharpCoreDBTemporalPropertyExtensions.cs`,
  `Infrastructure/SharpCoreDBModelCustomizer.cs`, `Infrastructure/SharpCoreDBDatabaseProvider.cs`.
- Engine capabilities: `src/SharpCoreDB/Execution/JoinExecutor.cs`, `Services/EnhancedSqlParser.Select.cs`,
  `Services/AstExecutor.Window.cs`, `Services/SqlParser.DML.cs` (`NULLIF`), `Services/SqlScalarExpression.cs`
  (`OCTET_LENGTH`), `Database/DatabaseCatalogDto.cs` (`PersistedIndexDto.VectorKind`), `DatabaseExtensions.cs` (vector
  index artifacts), `CONFORMANCE.md`, `docs/manual/server.md`.
- Tests: `tests/SharpCoreDB.EntityFrameworkCore.Tests/` (180 tests), `tests/SharpCoreDB.Tests/` (engine suite).
- `AGENTS.md`, `.clinerules/40-definition-of-done.md`, `.specify/memory/constitution.md`.




