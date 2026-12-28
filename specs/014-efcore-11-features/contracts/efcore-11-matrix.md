# Contract — EF Core 11 feature matrix for the SharpCoreDB provider (epic #951)

One row per entry of **What's New in EF Core 11** and **EF Core 11 breaking changes** (sources in §References of
`../spec.md`). Status values:

- **free** — EF-side; works if the engine runs the SQL EF 11 emits. Pinned by a test in
  `EfCore11CompatibilityTests` (issue #944).
- **provider** — needs provider work; the issue that owns it is named.
- **blocked** — the engine cannot back it; the engine gap is named. Never emulated silently.
- **n/a** — Azure Cosmos DB or SQL Server-only surface; not a SharpCoreDB target.

## What's New in EF Core 11

### Complex types

| EF 11 item | Status | SharpCoreDB today / what it needs | Pin / issue |
|---|---|---|---|
| Complex types and JSON columns on TPT/TPC inheritance | provider (columns) / provider (JSON) | columns: EF flattens to `Details_BirthDate`; no complex-type coverage exists yet. JSON mapping (`ToJson()` on a complex property): **not the engine's anymore** — SQL/JSON shipped (#958/#957) and the provider's half of #1078 landed (`EF.Functions.JsonPathExists`, `EF.Functions.JsonContains`, `HasJsonIndex`); what is left is the EF mapping itself: `ToJson()` fails while the model is built with "Property `Contact.Address#Address.City` cannot have both a column name (`Address_City`) and a JSON property name (`City`) configured" because the provider's flattened-column naming (#945) writes a column name onto a JSON-mapped complex type, and the provider still has no `StructuralJsonTypeMapping` nor a `QuerySqlGenerator.VisitJsonScalar` for the JSON path reads | #945, #1078 |
| Complex types in Azure Cosmos DB | n/a | Cosmos only | — |
| Configuring complex type properties via lambda chaining (`Property(e => e.Details.Description)`) | free | EF-side model building | #944 |
| Keys and indexes on complex type properties (`HasKey(c => c.CustomerId.Value)`, `HasIndex(c => c.Address.PostalCode)`, `HasIndex("Address.PostalCode")`) | provider | index/PK over flattened columns must create DDL and be usable | #945 |
| Stabilization and bug fixes (nested comparison, nested `ExecuteUpdate` #37395, null complex `ReloadAsync` #37559, TPT #35392, TPH JSON #37404, projections #37551) | provider | exercise each fix against SharpCoreDB | #945 |

### LINQ and SQL translation

| EF 11 item | Status | SharpCoreDB today / what it needs | Pin / issue |
|---|---|---|---|
| Better SQL for to-one joins (`AsSplitQuery` join pruning, redundant `ORDER BY` key removed) | free (observed shape pinned) | EF Core 11.0.1 still joins a to-one `Include` under `AsSplitQuery` into the parent query (`INNER JOIN "Authors"`); pinned as the emitted shape by `EfCore11CompatibilityTests.ToOneInclude_WithSplitQuery_PinsTheSqlShapeEF1101Emits` so a later pruning lands noticed | #944 |
| GroupBy enhancements (compose after `First`/`Single`/`Last`; aggregates over reference navigations via a join) | free | window functions + joins exist in the engine. `GroupBy(…).Select(g => g.OrderByDescending(…).First())` answers the top row per group on both layouts — pinned by `EfCore11CompatibilityTests.GroupBy_ThenFirstPerGroup_AnswersTheTopRowOfEveryGroup`; the reference-navigation aggregate half is still to pin | #944 |
| Reuse of single-result subqueries (`ROW_NUMBER` + `LEFT JOIN`) | free â€” pinned | EF Core 11.0.1 does not rewrite the query to a window; it emits a correlated scalar subquery with `ORDER BY â€¦ LIMIT 1` in the select list, which the engine answers correctly â€” the NULLs came from the EF reader's "a value equal to its column's name is NULL" rule (issue #1024, fixed): a column `First` holding `"first"` read NULL. Pinned by `DataReaderValueTests.FirstOrDefaultPerRow_AnswersTheNewestPostOrNull` on both layouts | #944, #1024 |
| New collection predicate translations (`List.Exists`, `byte[].Any()` -> `length(x) > 0`) | free for `List.Exists`; provider for `byte[].Any()` | `List.Exists` translates (`IN (…)`) and is pinned by `EfCore11CompatibilityTests.ListExists_TranslatesAndFilters`. `byte[].Any()` is **not translated** by EF Core 11.0.1's relational translator (the SQLite provider carries its own) — issue #948 translates it to `LENGTH(x) > 0` (`SharpCoreDBByteArrayMethodCallTranslator`, registered in `SharpCoreDBMethodCallTranslatorPlugin`), pinned by `EfCore11CompatibilityTests.ByteArrays_RoundTrip_AndByteArrayAnyTranslatesToLengthGreaterThanZero` and by `TypeAndMemberTranslationParityTests.ByteArrayAny_TranslatesToLengthGreaterThanZero` (empty and NULL blobs are not non-empty; the `ToQueryString()` prints `LENGTH(…) > 0`). The same pin covers the provider's blob write: `FormatSqlValue` had no `byte[]` arm and wrote `System.Byte[]`, refused by the engine as "Invalid value … for data type Blob"; it now writes `X'…'` and the bytes round-trip | #944, #948 |
| More compact SQL for null handling (`NULLIF`, null-propagation simplification) | free | `NULLIF` exists (`SqlParser.DML.cs:8954`) | #944 |
| Support for the new .NET 11 `FullJoin` operator (`FULL JOIN`) | free (was a provider defect) | engine has `FULL OUTER JOIN` (`JoinExecutor.cs:34/132`) and answers the EF SQL (`SELECT "a"."Name" AS "Author", "p"."Title" AS "Post" FROM "Authors" AS "a" FULL JOIN "Posts" AS "p" ON …`) correctly — but the provider's projection dropped every column of an **aliased** select item (`ExtractRequestedColumns` kept `"a"."Name" AS "Author"` as the column name), so EF shaped `null`. Fixed in #944 (`TryGetSelectAlias`); pinned by `EfCore11CompatibilityTests.FullJoin_EmitsAFullJoinAndKeepsBothSides` | #944 |
| Stripping of no-op `CAST`s | free | EF post-processing; assert no `CAST` for an already-matching column | #944 |
| `MaxBy` / `MinBy` | free — pinned | EF 11 translates them to `ORDER BY … LIMIT @p` (the limit is parameterised, not the literal `1`); `EfCore11CompatibilityTests.MaxBy_And_MinBy_AnswerTheExtremeRow_ThroughOrderByLimitOne` | #944 |
| `EF.Functions.JsonPathExists()` | **free — pinned** | EF Core 11.0.1's relational base carries the API (`RelationalDbFunctionsExtensions.JsonPathExists(object json, string path)`, which the SQL Server provider translates to `JSON_PATH_EXISTS`), so consumers write `EF.Functions.JsonPathExists(...)` with no SharpCoreDB reference. `SharpCoreDBJsonMethodCallTranslator` (issue #1078) translates it to the engine's ANSI SQL:2023 `JSON_EXISTS(doc, path)` (#958) — the one spelling every dialect profile answers, and the standard's `FALSE ON ERROR` default means a malformed document answers 0 where SQL Server raises. The engine's 1/0 is the predicate itself (`IsTruthy`), so `WHERE JSON_EXISTS(…)` filters and a projection reads back as a bool. Pinned by `EfCore11CompatibilityTests.JsonPathExists_TranslatesToAnsiJsonExists_AndFiltersTheRows` (`ToQueryString()` shows `JSON_EXISTS(…)` and no `JSON_PATH_EXISTS`; the row with a malformed document answers 0) | #1078 |

### SQL Server provider features (mirrored or not)

| EF 11 item | Status | SharpCoreDB today / what it needs | Pin / issue |
|---|---|---|---|
| `VECTOR_SEARCH()` and vector indexes (`HasVectorIndex`, `VectorSearch`, `WithApproximate`) | **shipped** (provider) | mirror the API shape on `CREATE VECTOR INDEX` + `ORDER BY vec_distance_* LIMIT k`, not on `VECTOR_SEARCH()` SQL: `float[]` → `VECTOR` round trip, `HasVectorIndex(d => d.Embedding, "HNSW" \| "FLAT" \| "DISKANN")` → `CREATE VECTOR INDEX … USING <alg>` from both `EnsureCreated` and a migration, `EF.Functions.VectorDistance(metric, a, b)` → `VEC_DISTANCE_COSINE\|L2\|DOT` (unknown metric refused by name), `VectorSearch(...).WithApproximate()` → `ORDER BY vec_distance_* LIMIT k`, `VEC_DISTANCE_*` as a scan-path projection; the API is marked experimental with the provider's named diagnostic `SCDB9105` (EF 11's counterpart of `EF9105`), pinned by `VectorProviderTests` | #946, #1034, #1035 |
| Vector properties not loaded by default (`IsAutoLoaded = false`) | **shipped** (provider) | EF Core 11.0.1 already has the `IMutableProperty.IsAutoLoaded` facet and its query pipeline; the provider sets it to `false` for every `float[]`/`VECTOR` property (`SharpCoreDBModelCustomizer.ApplyVectorAutoLoad`, an explicit consumer configuration wins), so the default entity `SELECT` omits the column, `Select(d => new { d.Id, d.Embedding })` loads it, and the column stays usable in `WHERE`/`ORDER BY`. `ToQueryString()` asserted for both shapes by `VectorProviderTests` | #946, #1035 |
| Full-text search improvements (`HasFullTextIndex`, `ContainsTable`/`FreeTextTable`) | **blocked** | engine has no full-text SQL surface (`IIndexKey.FullText` exists, nothing else) | — |
| Hybrid search (vector + full-text rank fusion) | **blocked** | engine has no full-text SQL: `IIndexKey.FullText` exists and nothing else — no `CONTAINS`/`FREETEXT`/table-valued full-text surface to rank a vector result against, so a fusion query cannot be expressed. Not emulated in the provider | — |
| Contains operations using `JSON_CONTAINS` | **free on the T-SQL profile, refused by name on the Native surface** | `JSON_CONTAINS` is a T-SQL profile spelling in the engine (spec 015 tier 3a: under `Native`/`Sqlite`/`Postgres` the name stays invalid, and the engine answers "WHERE predicate is not supported"). The provider therefore translates the call only on a connection whose connection string carries `Dialect=TSql` and raises a named `NotSupportedException` ("EF.Functions.JsonContains is not supported by SharpCoreDB on this connection: JSON_CONTAINS is a T-SQL profile spelling (SQL Server 2025) and the engine answers it only while the connection runs Dialect=TSql, whereas the Native SQL/JSON surface has no containment function…") on any other dialect — never SQL the engine would reject with its generic text. The dialect is read from the context's options, which is what the provider's service provider is keyed on (issue #1078). Pinned by `EfCore11CompatibilityTests.JsonContains_TranslatesToJsonContains_OnTheTsqlProfile` and `JsonContains_IsRefusedByName_OnTheNativeProfile` | #1078 |
| `EF.Functions.JsonContains()` (experimental `EF9106`) | **provider extension — pinned** | EF Core 11.0.1's relational base has no `JsonContains` (it is SQL Server's `SqlServerDbFunctionsExtensions.JsonContains`, marked experimental `EF9106`), so the provider carries its own in the style of `DateTrunc` (#948): `SharpCoreDBDbFunctionsExtensions.JsonContains(json, searchValue[, path[, searchMode]])` returning the engine's `1`/`0`/`NULL`, marked experimental with the provider's `SCDB9106` (the counterpart of `EF9106`, as `SCDB9105` is of `EF9105`). Translated to `JSON_CONTAINS(doc, search[, path[, mode]])` where the connection runs `Dialect=TSql` and refused by name elsewhere (see the row above); the search value's SQL type decides what it can match (a string matches JSON strings, a wildcard in the path names the elements — a selected array is not unwrapped, as on SQL Server 2025). Pinned by the two `JsonContains_…` tests above | #1078 |
| JSON indexes (`CREATE JSON INDEX ... FOR (...)`) | **shipped** (provider) | `HasJsonIndex(d => d.Doc, "$.Address.City")` (issue #1078, `SharpCoreDBJsonIndexExtensions`) declares the engine's path index of issue #957: `EnsureCreated` emits `CREATE JSON INDEX IX_<table>_<column>_<path token> ON table(column) FOR ('$.path')`, and the declaration is also a real EF index carrying the path on its own annotation (`SharpCoreDB:JsonIndexPath`), so a migration's `CreateIndexOperation` becomes the same statement in `SharpCoreDBMigrationsSqlGenerator` (create and rename paths) — the shape `HasVectorIndex` uses for a vector index (#946/#1035). The path is part of the name, so several JSON indexes may sit on one document column. Pinned by `EfCore11CompatibilityTests.HasJsonIndex_CreatesTheJsonPathIndex_ReportedInInformationSchema` (`information_schema.indexes`: `index_type = 'JSON'`, `column_name`, `index_path = '$.a'`) and `MigrationsCreateJsonIndexSql_IsAcceptedByTheEngine` (the generated DDL is executed by the engine) | #1078 |
| Temporal period properties mapped to CLR properties (`IsTemporal(t => t.HasPeriodStart(e => e.PeriodStart))`) | provider | the #802 mapping is a `PropertyBuilder` chain; add the EF 11 shape beside it | #947 |
| Visible temporal period columns (`TemporalPeriodPropertyBuilder.IsHidden(false)`) | provider | period columns are hidden; add `IsHidden` | #947 |
| Translation of `Parse` methods (`int.Parse(code) > 5` -> `CAST`) | provider | **translated** (issue #948): `SharpCoreDBParseMethodCallTranslator` maps the `Parse(string)` / `Parse(string, IFormatProvider)` overloads of `sbyte`/`byte`/`short`/`ushort`/`int`/`uint`/`long`/`ulong` to `CAST(x AS INTEGER)`, `decimal` to `CAST(x AS DECIMAL)` and `double`/`float` to `CAST(x AS REAL)`. Pinned by `TypeAndMemberTranslationParityTests.ParseFamily_TranslatesToCast` (`ToQueryString()` shows `CAST(… AS INTEGER)`, rows `int.Parse(e.Code) > 5` answers). The styles/culture overloads stay untranslated (the engine's `CAST` has no knob for them). **Divergence from SQL Server:** the engine's `CAST` follows SQLite — text that is not a number (`'x'`) converts to `0` instead of raising, so the pin asserts the invalid row converts to 0 rather than the SQL Server conversion error; SQLite's own provider behaves the same | #948 |
| Additional `DateTimeOffset` and date/time translations (`DateTime`, `UtcDateTime`, `LocalDateTime`, `Offset.TotalMinutes`, `ToOffset`, `new DateTimeOffset(...)`, `EF.Functions.DateTrunc`) | provider | **translated** (issue #948) over the engine's `strftime`, in the round-trip (`o`) UTC text the columns store so a rendered instant compares as text with a stored column or a bound parameter. Members (`SharpCoreDBMemberTranslator`): `DateTimeOffset.DateTime`/`UtcDateTime` = `strftime('%Y-%m-%dT%H:%M:%f0000Z', x)`, `LocalDateTime` = the same with the engine's `'localtime'` modifier (`'%Y-%m-%d %H:%M:%f'`), `Offset` = the constant `TimeSpan.Zero` (the store keeps the UTC instant only) and `Offset.TotalMinutes` folds to `0.0`. `ToOffset(o)` answers the column (it changes only the offset label). `new DateTimeOffset(dt[, offset])`: EF Core 11.0.1 never hands a constructor to a provider's `IMethodCallTranslator` (a predicate with the constructor was refused, "could not be translated"), so `SharpCoreDBQueryTranslationPreprocessor` rewrites the 1- and 2-argument constructors into `EF.Functions.MakeDateTimeOffset(…)`, which `SharpCoreDBDateTimeMethodCallTranslator` translates (`offset` becomes a `±N minutes` modifier, constant offsets only). `EF.Functions.DateTrunc`: absorbed into `SharpCoreDBDbFunctionsExtensions.DateTrunc(part, value)`; `year`/`month`/`day`/`hour`/`minute`/`second` render `strftime` formats (`'%Y-%m-01T00:00:00.0000000Z'` for `month`), `week`/`quarter`/sub-second raise `NotSupportedException("EF.Functions.DateTrunc('week', …) is not supported by SharpCoreDB: …")` rather than emitting SQL the engine would answer with NULL (the engine has no `DATETRUNC`). Pinned by `TypeAndMemberTranslationParityTests.DateTimeOffsetParts_TranslateToStrftime`, `DateTimeOffset_ToOffset_KeepsTheInstant_AndOffsetIsTheZeroConstant`, `NewDateTimeOffset_TranslatesTheInstantTheArgumentsDenote`, `DateTrunc_TranslatesToStrftime_AndRefusesThePartsTheEngineCannotExpress` | #948 |
| Other changes (compatibility level 160 default) | n/a | SQL Server only | — |

### SQLite provider features (parity candidates)

| EF 11 item | Status | SharpCoreDB today / what it needs | Pin / issue |
|---|---|---|---|
| Ordering in string aggregation (`group_concat(x, sep ORDER BY y DESC)` from `string.Join`/`Concat`) | provider | no `string.Join`/`Concat` translator; engine has `LISTAGG … WITHIN GROUP`, no ordered `group_concat` | #949 |
| `UInt128` support (zero-padded 39-digit `TEXT`) | provider | **mapped** (issue #948): `UInt128TypeMapping` (store type `TEXT`, converter to the 39-digit zero-padded invariant text, `DbDataReader.GetFieldValue<UInt128>` reads it back), registered in `SharpCoreDBTypeMappingSource`; `SharpCoreDBDatabaseCreator.GetColumnType`/`SharpCoreDBMigrationsSqlGenerator.GetColumnType` ask for `TEXT`, both `FormatSqlValue` copies write the quoted padded text and `SharpCoreDBCommand.BuildParameterDictionary` pads a bound parameter. The padding is what makes SQL ordering the numeric ordering. Pinned by `TypeAndMemberTranslationParityTests.UInt128_RoundTrips` and `UInt128_OrderInSql_IsTheNumericOrder` (10 < 42 < 10^20 < `UInt128.MaxValue` in `ORDER BY` and `>`, the literal `'000…042'` in `ToQueryString()`) | #948 |
| `Half` support (`REAL`) | provider | **mapped** (issue #948): `HalfTypeMapping` (store type `REAL`, converter `Half <-> double`, invariant real literal, `DbDataReader.GetFieldValue<Half>` narrows the `double` the engine returns), registered in `SharpCoreDBTypeMappingSource`; `GetColumnType` in `SharpCoreDBDatabaseCreator` and `SharpCoreDBMigrationsSqlGenerator` ask for `REAL`, both `FormatSqlValue` copies write the invariant real (`Half` does not implement `IFormattable`, so the fallback wrote the culture's `0,5`) and `SharpCoreDBCommand.BuildParameterDictionary` binds the `double`. Pinned by `TypeAndMemberTranslationParityTests.Half_RoundTrips` (0.5, 1.5, -2.25, `Half.MaxValue`; SQL filter `>= 1.5`) and the `Half` rows of `SqlValueFormattingTests` | #948 |
| `TimeOnly` component translations (`Hour`/`Minute`/`Second` via `strftime`) | provider | **translated** (issue #948) by `SharpCoreDBMemberTranslator` to `CAST(strftime('%H'|'%M'|'%S', x) AS INTEGER)`, as EF Core 11's SQLite provider does — the column holds the model converter's `HH:mm:ss.fffffff` text and the engine's `strftime` reads a time-only value. Pinned by `TypeAndMemberTranslationParityTests.TimeOnly_Components_TranslateToStrftimeCastToInteger` (`ToQueryString()` shows the three casts, the projected components and the `>= 12` predicate answer the right rows) | #948 |

### Azure Cosmos DB provider (n/a for SharpCoreDB)

Complex types as embedded JSON; indexes and indexing policy; transactional batches; bulk execution; session token
management; modernized JSON serializer (`System.Text.Json`); consistent `undefined` projections; casts and conversions;
retries on transient failures - all **n/a**.

### Migrations

| EF 11 item | Status | SharpCoreDB today / what it needs | Pin / issue |
|---|---|---|---|
| Excluding foreign key constraints from migrations (`ExcludeForeignKeyFromMigrations()`) | provider | generator has no `AddForeignKeyConstraint` at all; EF 11 now suppresses the constraint while keeping the FK index | #950 |
| Unconstrained relationships (`IsConstrained(false)`, navigation becomes a `LEFT JOIN`) | provider + free | model annotation + generator; the `LEFT JOIN` SQL is free | #950, #944 |
| Latest migration ID recorded in model snapshot (`ModelSnapshot.LastMigrationId`) | audit | EF-side snapshot content; `Migrate()` must accept it and a merge conflict must surface in source control | #950 |
| Create and apply migrations in one step (`dotnet ef database update --add`, PMC `-Add`) | tooling | no provider code expected; verify with the provider's design-time services | #950 |
| File-scoped namespaces in generated migrations | provider (breaking) | EF 11 emits file-scoped namespaces and class names with the migration ID (`_20261118152232_AddBlog`, CA1707-sensitive); the generator must accept those migrations | #950 |
| Warning for snapshots created by older EF versions (`OldMigrationVersionWarning`) | provider | `Migrate()` must log instead of throwing when the snapshot is from an older EF major version | #950 |
| Index changes use `DROP_EXISTING` on SQL Server | n/a | SQL Server-only optimisation | — |
| Other migrations improvements (no `ALTER COLUMN` for an unchanged computed column; TPC sequence switch; `migrations bundle` with CPM; `ProjectDepsFileName`) | free / tooling | EF-side; an unchanged computed column must not be altered or must be a no-op | #944 |
| Connection and offline options for `migrations remove`/`database drop` (`--connection`, `--offline`) | tooling | no provider code expected | #950 |
| File-based app support in `dotnet ef` (`--file`, `--startup-file`) | tooling | verify design-time discovery for a single-file app | #950 |
| Configuration file for `dotnet ef` (`.config/dotnet-ef.json`) | tooling | no provider code expected | #950 |
| `-NoBuild` for PMC migrations commands | tooling | no provider code expected | #950 |
| Wildcard context support (`--context "*"`) | tooling | multiple contexts against SharpCoreDB databases; no provider code expected | #950 |

### Change tracking and DbContext configuration

| EF 11 item | Status | Pin / issue |
|---|---|---|
| Getting tracked entries by state (`ChangeTracker.GetEntriesForState`) | free — pinned | EF 11's signature is bool-per-state (`GetEntriesForState(added: true)`), not an `EntityState`; `EfCore11CompatibilityTests.ChangeTracker_GetEntriesForState_ReportsTheTrackedEntries` | #944 |
| Removing DbContext registrations (`RemoveDbContext`) | free — pinned | `EfCore11CompatibilityTests.RemoveDbContext_TakesTheContextAndItsOptionsOutOfTheCollection` | #944 |
| Pooled factory without a configuration delegate (`AddPooledDbContextFactory`) | free — pinned | `EfCore11CompatibilityTests.ServiceCollection_AddPooledDbContextFactoryWithoutADelegate_ResolvesTheFactory` | #944 |

### Other improvements

| EF 11 item | Status | Pin / issue |
|---|---|---|
| EF CLI writes logging to stderr, stdout only for output | tooling | #944 |
| `EF1004` analyzer (warns on `ToAsyncEnumerable`) | free | #944 |

## EF Core 11 breaking changes

| Breaking change | Status | SharpCoreDB today / what it needs | Pin / issue |
|---|---|---|---|
| Cosmos: unmapped properties are no longer preserved | n/a | Cosmos only | — |
| Cosmos: sync I/O has been fully removed | n/a | Cosmos only | — |
| `Microsoft.Data.SqlClient` updated to 7.0 | n/a | not used by the provider | — |
| Cosmos: illegal `id` characters no longer escaped | n/a | Cosmos only | — |
| Cosmos: exception thrown when a projection evaluates to `undefined` | n/a | Cosmos only | — |
| Cosmos: `__jObject` removed, `JObject` no longer used | n/a | Cosmos only | — |
| SQL Server compatibility level defaults to 160 | n/a | SQL Server only | — |
| EF Core now throws by default when no migrations are found (`RelationalEventId.MigrationsNotFound`) | audit | `Migrate()` on an empty migration list throws EF 11's error; a project relying on the old silence ignores/logs the event | #944, #950 |
| Scaffolded migration class names include the migration ID | audit | `_20261118152232_AddBlog` names (CA1707 guidance in `.editorconfig`); the generator must handle them | #950 |
| `EFOptimizeContext` MSBuild property removed | n/a | build-time EF tooling; nothing in the provider relies on it (verify) | #944 |
| EF tools packages no longer reference `Microsoft.EntityFrameworkCore.Design` | audit | a consuming project must add `Microsoft.EntityFrameworkCore.Design` directly; document in the provider README | #944 |
| `SqlVector<T>` properties no longer loaded by default | **shipped** (provider mirror) | the SharpCoreDB vector type (`float[]` → `VECTOR`) follows the same `IsAutoLoaded = false` default through the provider's own model customization; the SQL Server `SqlVector<T>` type itself is not mirrored | #946, #1035 |
| Cosmos: empty owned collections return an empty collection | n/a | Cosmos only | — |
| Cosmos: discriminator named `Discriminator` | n/a | Cosmos only | — |
| Cosmos: floating-point values truncated to fixed point | n/a | Cosmos only | — |
| Owned JSON collections without an explicit key are obsolete (`OwnedEntityMappedToJsonCollectionWarning`) | audit (needs the `ToJson()` mapping) | the engine is no longer in the way (SQL/JSON shipped, #959); the EF JSON mapping itself is open — `ToJson()` does not build yet (see the *Complex types* row). The pin waits for that mapping: the warning has to surface and the mapping fail with the named message | #944, #945, #1078 |
| `Property` no longer configures primitive collections | audit | no primitive-collection mapping of its own; verify a `List<int>`/`byte[]` model maps as before | #944 |
| Split queries now throw when concurrent modifications are detected (`DbQueryConcurrencyException`) | audit | EF-side; pin that a stable split query is unaffected and a concurrent change surfaces EF's exception | #944 |
| Assigning the same owned instance to more than one navigation throws | audit | EF-side; pin the throw | #944 |
| Microsoft.Data.Sqlite breaking changes | n/a | not the SharpCoreDB runtime | — |

## Blocked rows (engine gaps)

| Row | Blocked by |
|---|---|
| `HasFullTextIndex`, `FreeTextTable`, `ContainsTable`, hybrid vector + full-text search | Engine full-text SQL: `IIndexKey.FullText` exists, no `CONTAINS`/`FREETEXT`/TVF surface (1 hit in `src/SharpCoreDB`) |

A blocked row may only change status when the engine gains the capability (its own spec), not inside this epic.

The SQL/JSON row left this table in #1078: the engine half shipped in #959 and the provider half landed —
`EF.Functions.JsonPathExists` → ANSI `JSON_EXISTS`, `EF.Functions.JsonContains` → `JSON_CONTAINS` on a `Dialect=TSql`
connection (refused by name on the Native surface), and `HasJsonIndex` → `CREATE JSON INDEX … FOR ('$.path')` from
`EnsureCreated` and from a migration. What is left of that row is provider work, not an engine gap: mapping a complex
property (or an owned type) to a JSON column with `ToJson()` — it needs a `StructuralJsonTypeMapping` for the `json`
column type, a `QuerySqlGenerator.VisitJsonScalar` for the JSON path reads, and the provider's flattened-column naming
(#945) to leave a JSON-mapped complex type's properties alone.


