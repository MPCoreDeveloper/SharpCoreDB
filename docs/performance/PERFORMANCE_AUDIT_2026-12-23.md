# SharpCoreDB Performance-Audit 2.3.x (.NET 11 / C# 15) — 2026-12-23

**Scope:** volledige kern-engine (`src/SharpCoreDB`, 430 bronbestanden, ±6,2 MB) op de branch
`feat/ansi-phase4a-ddl-core` (HEAD `1b29efcc`). Baseline-build geverifieerd: `dotnet build src\SharpCoreDB\SharpCoreDB.csproj -c Release`
slaagt (0 fouten) op .NET SDK 11.0.101.

**Randvoorwaarden (zoals opgegeven):**
1. Gebruik de nieuwste functionaliteit van C# 15 / .NET 11.
2. De externe (publieke) API blijft **ongewijzigd**.
3. Database-bestanden blijven **backwards compatible**; in-place upgrade is toegestaan.

**Conclusie vooraf:** de codebase is op veel punten al uitzonderlijk scherp (RecordReadCache met
generatie-stempels, ArrayPool, `SearchValues<char>`, thread-affine `AesGcm`-instanties, zero-copy `StructRow`,
`SimpleSelectPlan`-fast path). De resterende winst zit — zoals verwacht — **niet** meer in algemene C#-trucs,
maar in **allocatie- en invalidatie-architectuur op de hot paths**. De zes aandachtsgebieden uit de opdracht
zijn stuk voor stuk teruggevonden in de code, elk met concrete bestand:regel-referenties hieronder.

---

## 0. Samenvattingstabel

| # | Bevinding | Categorie | Impact | Prioriteit |
|---|-----------|-----------|--------|------------|
| 1 | WHERE-clause wordt per rij opnieuw geparsed (`EvaluateWhere`, `EvaluateWhereOnStructRow`) | Query | CPU + allocaties per rij (Gen0) | **Hoog** |
| 2 | StructRow-filter in `QueryExecutor` materialiseert per rij een tijdelijke `Dictionary` + boxing | Query | allocaties per rij | **Hoog** |
| 3 | `CompiledQueryExecutor` "indexed path" alloceert *meer* dan het gewone pad (`Select()` → alle rijen → `IndexedRowData` per rij) | Query | allocaties per rij | Hoog |
| 4 | `NormalizeTemporalRows`: `new List<string>(row.Keys)` per rij van élk resultaat | Query | allocatie per rij | **Hoog** (triviaal) |
| 5 | `UpdateByPrimaryKey`: altijd volledige `SerializeRowExact` + altijd append in columnar mode; in-place patchpad (`TryPatchOrSerializeRow`/`TryUpdateInPlace`) wordt niet hergebruikt | UPDATE | serialize-kosten + stale versions/compaction | **Hoog** |
| 6 | `RecordReadCache`: invalidatie = per-bestand generatie-bump (alle warme pagina's weg bij élke append); capaciteitsoverschrijding = globale `Clear()` (geen LRU) | Cache | hitrate-verlies bij mixed read/write | Hoog |
| 7 | `PageEncryption.EncryptPage/DecryptPage`: per pagina `ToArray()` + `new byte[20]` AAD + nieuw resultaat-array (3 allocaties/pagina) | Crypto | allocaties per pagina | Middel |
| 8 | `RecordReadCache.TryReadRecordFromCache`: per point read nieuwe plaintext-array (encrypted én plaintext pad) | Crypto | allocatie per read | Middel |
| 9 | `StructRow.CalculateColumnOffset`: O(k) scan per kolomtoegang → O(n²) voor brede rijen | Row | CPU bij brede rijen | Middel |
| 10 | UPDATE met CHECK-constraints: volledige rij-kopie per rij (`ValidateRowAfterUpdate`) | UPDATE | allocatie per rij (alleen bij CHECK) | Laag–Middel |
| 11 | `ExecuteCompiledQuery`: `new CompiledQueryExecutor(tables)` per aanroep | DI/lookup | allocatie per query | Laag |
| 12 | `ExecuteQueryFast`: `ToUpperInvariant()` + regex per aanroep; `FastSqlLexer` bestaat maar wordt niet benut | Query | allocatie per query | Laag |
| 13 | Geen `EventCounter`/`EventSource`-telemetrie → lock-contentie/cache-statistiek niet met `dotnet-counters` te isoleren; geen dedicated DELETE/mixed BenchmarkDotNet-suite | Telemetrie | verificatiegat (opdracht-punt 6) | Middel |
| 14 | Lege bestanden `Services/Compilation/QueryPlanCache.cs` + `CompiledQueryPlan.cs` (0 bytes); dubbele `QueryPlanCache`-klasse (`Services` vs `Database/Execution`); onbegrensde `_normalizedSqlCache` | Hygiëne | onderhouds-/geheugenrisico | Laag–Middel |

---

## 1. Query-pad: re-parsing / re-binding (opdracht-punt 1)

### 1.1 WHERE wordt per rij opnieuw geparsed — `Table.Scanning.cs` / `Database.PerformanceOptimizations.cs`

`Table.EvaluateWhere` (via `MatchesWhere`) voert **per rij** uit: `SqlInPredicate.StripOuterParentheses`,
`SqlInPredicate.TryParseNot`, `SqlLiteralScanner.SplitTopLevelWhitespace` (nieuwe `List<string>`),
`string.Join(' ', …)` voor LIKE/GLOB-delegatie en meerdere `Contains(…, OrdinalIgnoreCase)`-scans
(`Table.Scanning.cs:281-484`). In de SIMD-scan `ScanRowsWithSimd` gebeurt dat voor elke overlevende rij
(`Table.Scanning.cs:163`).

`Database.ExecuteQueryFast` erger nog: `EvaluateWhereOnStructRow` bouwt per rij een `Dictionary<string,object>`
met boxing (`GetValueBoxed`) **en** laat die dan door de per-rij-parser lopen
(`Database/Execution/Database.PerformanceOptimizations.cs:130-140`). Het zero-copy-voordeel van `StructRow`
gaat daarmee bij een gefilterde scan volledig verloren.

**Voorstel:** éénmalig parse + compileer de WHERE naar een predicate-AST/`Func` die direct op
`StructRow` + kolomindices evalueert (de `SimpleSelectPlan`-aanpak uitbreiden van alleen `col = @p` naar
`AND`/`OR`/vergelijkingen). Evalueer op `ReadOnlySpan<byte>` zonder boxing; fallback naar de huidige
string-parser behouden voor parity. API-wijziging: geen. Bestandswijziging: geen.
*C# 15/.NET 11:* `FrozenSet`/`FrozenDictionary` voor kolomnaam→index-maps, `SearchValues<char>` voor token-scan.

### 1.2 `QueryExecutor` filter-pad — `Services/Compilation/QueryExecutor.cs:167-190`

`FilterStructRowsWithParameters` bouwt per rij `new Dictionary<string, object>(columnIndexMap.Count)` en
doet `row.GetValueBoxed(...)` per kolom, uitsluitend om de legacy-signatuur
`Func<Dictionary<string, object>, Dictionary<string, object?>?, bool>` te voeden. De code zegt het zelf:
*"This is a compatibility layer - ideally filters would work on StructRow directly"*. Idem
`OrderStructRows` (`GetValueBoxed` per vergelijking, `OrderBy` → delegate-allocatie per rij).

**Voorstel:** gecompileerd predicate op `StructRow` + index-toegang (geen Dictionary, geen boxing);
legacy-delegate alleen als fallback voor `ITable`-implementaties van derden. API: ongewijzigd
(`ExecutionPlan` blijft bestaan; intern een extra snelpad).

### 1.3 `CompiledQueryExecutor` "indexed" pad alloceert méér — `Services/CompiledQueryExecutor.cs:64-167`

`ExecuteWithIndexedRows` roept `table.Select()` aan (materialiseert **alle** rijen als Dictionaries), maakt
daarna per rij een `IndexedRowData` **en** kopieert alle waarden via `PopulateFromDictionary`. Netto méér
allocaties dan het simpele pad; "direct column access" is geen directe toegang. Bovendien wordt de executor
per aanroep aangemaakt in `Database.Execution.cs:515` (`new Services.CompiledQueryExecutor(tables)`).

**Voorstel:** indexed path rechtstreeks op `ScanStructRowsWhere`/index-lookups bouwen (geen
`Select()`-voormaterialisatie), executor per engine-instantie hergebruiken (pre-bound delegates, opdracht-punt 4).

### 1.4 `NormalizeTemporalRows` — `Services/SqlParser.Core.cs:365-384`

`new List<string>(row.Keys)` per rij, op **elk** queryresultaat, ook zonder temporal kolommen.

**Voorstel:** mutatie direct over `row.Keys` (of KeyValuePair-iteratie); alleen opslaan als er temporal
kolommen in het schema zitten. Triviale fix, meetbaar in Gen0-druk.

### 1.5 `ExecuteQueryFast` — `Database.PerformanceOptimizations.cs:56-120`

Per aanroep `sql.Trim()`, `sql.ToUpperInvariant()` (nieuwe string) en twee regex-matches (wel static compiled).
De bestaande `FastSqlLexer` wordt hier niet gebruikt.

**Voorstel:** span-based detectie (`SearchValues<char>`, `FirstToken`) zoals `Database.Execution.FirstToken`
al doet; regex alleen als fallback.

---
## 2. Rijmaterialisatie & UPDATE (opdracht-punt 2)

### 2.1 `UpdateByPrimaryKey` (direct API) — `DataStructures/Table.CRUD.cs:6324-6448`

De SQL-UPDATE-pad heeft inmiddels een volwassen in-place patchpad: `TryPatchOrSerializeRow` →
`TryOverwriteFieldsInPlaceActual`/`TryOverwriteFixedWidthInPlace` → `engine.TryUpdateInPlace`
(`Table.CRUD.cs:2106-2216`). De direct API (`UpdateByPrimaryKey`) doet dat **niet**:
- altijd volledige `SerializeRowExact(row)` (alle kolommen opnieuw encoden, ook onveranderde), en
- in `StorageMode.Columnar` altijd `engine.Insert` (append van een nieuwe versie → stale versions,
  `_updatedRowCount`-groei, `TryAutoCompact`-druk), terwijl `TryUpdateInPlace` beschikbaar is.

Dit is exact de "rij-klonen bij UPDATE bij gedeeltelijke kolomwijzigingen" uit de opdracht. In-place
delta-patches op kolom-offsets (reeds bewezen op het SQL-pad) schalen veel beter bij brede rijen.

**Voorstel:** `UpdateByPrimaryKey` dezelfde keuze laten maken: eerst `TryPatchOrSerializeRow` op de
bestaande bytes + `engine.TryUpdateInPlace`; alleen bij niet-pasbare wijzigingen full-serialize + append.
Parity-tests met het SQL-pad. API: ongewijzigd. Bestanden: ongewijzigd (zelfde opmaak, Issue #6-aanpak).

### 2.2 UPDATE met CHECK-constraints — `Table.CRUD.cs:2031-2065`

`ValidateRowAfterUpdate` bouwt bij aanwezigheid van CHECK-constraints per rij een volledige kopie
`new Dictionary<string, object>(row, row.Comparer)` + overlay van de SET-kolommen. Alleen actief bij
CHECK-tabellen; een kolom-gewijze validator (alleen betrokken kolommen) vermijdt de kopie.

### 2.3 `StructRow.CalculateColumnOffset` — `DataStructures/StructRow.cs:378-396`

Variable-length schema: elke `GetValue*(i)` scan kolommen `0..i-1` opnieuw → O(n²) voor volledige rijtoegang.
**Voorstel:** per rij éénmalig een offset-array (`int[]` gepoold of `stackalloc` in een enumerator) of
per-schema kolom-offsets wanneer het record fixed-offset-deel heeft; daarna O(1)-toegang.
Daarnaast `DeserializeValue<T>` met `typeof(T)`-checks per aanroep: vervang door per-kolom-gecachte
deserializer-delegates (of `GenericMethodHelper`-patroon) voor de hot types.

### 2.4 Projectie vóór decodering

`QueryExecutor.ConvertStructRowsToDictionaries` decodeert eerst **alle** kolommen (boxing) en past daarna
pas de projectie toe (`QueryExecutor.cs:225-251`); legacy-pad idem (`ProjectResults`). Bij `SELECT col`
uit brede rijen wordt dus alles gedecodeerd. **Voorstel:** kolom-projectie (welke indices/typen) vóór
decodering bepalen en alleen die kolommen lezen. Dit is het "kolom-projectie vóór decodering"-punt
uit de opdracht.

---

## 3. Cache-invalidatie — `Services/Storage.RecordReadCache.cs` (opdracht-punt 3)

De 4 KiB-block cache is sterk voor point reads (1 pread per ~28-36 records, stempels per generatie,
volatile bool guard — allen terecht). Twee architecturale zwaktes:

1. **Invalidatie is per bestand.** `InvalidateRecordReadCache(path)` → `cache.Invalidate()` = één
   `Interlocked.Increment` op een generatie die **elke** cached page van het bestand ongeldig maakt
   (`RecordReadCache.cs:72-101`). Elke INSERT/UPDATE/DELETE op een tabel gooit daarmee alle warme
   pagina's van die tabel weg — bij mixed read/write-workloads (bijv. point reads op vroege pagina's
   terwijl er aan het einde wordt geappended) is dat onnodig evictieverlies.
   **Voorstel:** page-range/generation-map: mutaties invalideren alleen de aangeraakte page-range
   (append: laatste page + evt. nieuwe page; in-place overwrite: exact die page). Backwards compatible
   (on-disk formaat ongewijzigd; het is puur een in-memory cache).
2. **Capaciteitsoverschrijding = globale `Clear()`** (`TryLoadRecordPage`, regels 284-294): alle caches
   van alle bestanden tegelijk leeg, geen LRU/clock. **Voorstel:** eenvoudige clock/LRU-evictie per cache
   (of ten minste per-bestand evictie in plaats van globaal), met strakke ArrayPool-lifetimes zoals nu
## 4. DI- en parser-lookups (opdracht-punt 4)

De status is goed: `AttachOptionalProviders` cachet de GRAPH_RAG/vector-resoluties op de Database
(`Database.Execution.cs:61-84`) en `GetSharedSqlParser` herbruikt één parser. Restpunten:
- `ExecuteCompiledQuery` creeërt per aanroep `new Services.CompiledQueryExecutor(tables)` (`Database.Execution.cs:515`).
- `QueryExecutor` bouwt per executie opnieuw `columnIndexMap` (`QueryExecutor.cs:122-126`): cache als
  `FrozenDictionary<string,int>` per `Table` (eenmalig bij schema-wijziging).
- `GetPlanCache()`/`GetNormalizedSql`/`GetCacheKey` zijn al goed gememoïseerd; echter
  `_normalizedSqlCache` (`Database/Caching/Database.PlanCaching.cs:58-59`) heeft **geen** capaciteitsgrens
  (in tegenstelling tot `PlanCacheKeyCapacity` voor de keys) → onbegrensde groei bij SQL met unieke
  literals. Voeg een gebonden LRU/clear toe (zelfde patroon als `_planCacheKeys`).

**Voorstel (algemeen):** pre-bound delegates + frozen options per engine-instantie; geen service-lookup
op de per-query inner loop (is al grotendeels zo; de twee bovenstaande punten sluiten het gat).

---

## 5. Encryptie- en buffer-recycling (opdracht-punt 5)

`AesGcmEncryption` zelf is goed (thread-affine ciphers, stackalloc nonce/tag, pool voor cipher-buffer,
`EncryptPage`/`DecryptPage` in-place). De kosten zitten in de **omringende** paden:

- **`Core/File/PageEncryption.cs:65-108`:** `EncryptPage`/`DecryptPage` doen per pagina
  `plaintext.ToArray()`/`ciphertext.ToArray()` (kopie), `BuildPageAad` alloceert per pagina een nieuwe
  `byte[20]` AAD (pagina-grootte + pageId + key-length zijn per instantie constant!) en `aes.Encrypt`
  returnt weer een nieuw resultaat-array → 3 allocaties per pagina, terwijl de span-overloads
  `Encrypt(ReadOnlySpan, Span, AAD)` en `EncryptPage(Span, AAD)` bestaan en ongebruikt blijven.
  **Voorstel:** één keer per instantie de AAD bouwen (alleen pageId variabel → 8 bytes per pagina
  schrijven in een gedeelde stackalloc), output via ArrayPool met strakke lifetime.
- **`RecordReadCache.TryReadRecordFromCache:204-227`:** per cache-hit `new byte[cipherLength]` (encrypted)
  of `new byte[length]` + `CopyTo` (plaintext) — per record, elke keer. **Voorstel:** per-thread gepoolde
  plaintext-buffer (de cache hit-array is nieuw voor de caller; de tussenbuffer hoeft dat niet te zijn),
  of `AesGcmEncryption.Decrypt(Span, Span)` met poolrent die direct het resultaat is.
- Batch/scanpaden: `Storage.ReadWrite.cs:25` (`Encoding.UTF8.GetBytes(data)` per metadata-write) en
  JSON-serialisatie per write: `Utf8JsonWriter` naar een gepoolde `ArrayBufferWriter<byte>` scheelt
  per-write allocaties. Compressie (Zstd): controleer of er per block een nieuwe decompressie-buffer
  wordt gealloceerd in plaats van een poolrent (geldt voor de `ColumnCompression`-paden).

---

## 6. DELETE en mixed workloads: lock-contentie & statistiek (opdracht-punt 6)

- **Lock-structuur:** `Database.ExecuteSQL` (DML) loopt achter `lock (_walLock)` (`Database.Execution.cs:167`);
  `UpdateByPrimaryKey`/`DeleteByPrimaryKey` nemen bovendien `table.rwLock.EnterWriteLock()`
  (`Table.CRUD.cs:6335,6466`). Alle DML is dus single-writer; SELECTs die `Flush()` triggeren
  (`_metadataDirty`/`_batchUpdateActive`) concurreren met diezelfde lock. `DeleteByPrimaryKey` is al
  key-only waar mogelijk (WP12, `Table.CRUD.cs:6478-6501`) — goed — maar de index/free-space-structuren
  blijven per operatie onder dezelfde write-lock.
- **Statistische verificatie ontbreekt:** er zijn géén `EventCounter`/`EventSource`-bronnen in de engine
  (`Database.Statistics` is poll-only, geen `dotnet-counters`-ondersteuning) en de benchmark-suite
  (`tests/SharpCoreDB.Benchmarks`) heeft wel UPDATE-, batch- en cache-benchmarks maar **geen** dedicated
  DELETE-only / mixed-workload suite met herhalingen voor lock-contentie-isolatie.

**Voorstel (verificatie eerst, dan pas optimaliseren):**
1. `EventCounters` toevoegen (per stage: `lock-wait` op `_walLock`/`rwLock`, plan-cache hit/miss,
   record-cache hit/evict, DELETE-ops/s, WAL-latency) zodat `dotnet-counters monitor` de contentie
   direct kan isoleren. API: alleen toevoegend (nieuwe opt-in `DatabaseTelemetry`-bron).
2. BenchmarkDotNet-suite: `DeleteOnlyBenchmark`, `MixedWorkloadBenchmark` (bijv. 70R/20U/10D),
   met `ThreadingDiagnoser`/`LockContention`-diagnosers en minstens 10 iteraties voor statistische
   significantie; DELETE direct vs SQL vs SQLite-side-by-side zoals de bestaande matrix in
   `PERFORMANCE_DEEP_DIVE.md` (waar DELETE op de point estimate voor ligt maar statistisch het minst
   hard is bewezen).

---

   (buffers pas terug bij `CloseReadHandles` — dat contract blijft).
3. **Klein:** per point read `GetOrAdd(path)` (string-hash per read) en per cache-hit op een encrypted
   bestand een nieuwe plaintext-array (`RecordReadCache.cs:214`) — zie §5.

---

## 7. Code-hygiëne

- `Services/Compilation/QueryPlanCache.cs` en `Services/Compilation/CompiledQueryPlan.cs` zijn **0 bytes**
  (lege restanten; verwijderen of vullen).
- Dubbele `QueryPlanCache`-klassen: `Services/QueryPlanCache.cs` én `Database/Execution/QueryPlanCache.cs`
  (twee implementaties met eigen statistieken — verwarrend; consolideren).
- `CompiledQueryExecutor.ExecuteParameterized` doet string-substitutie van parameters
  (`BindParametersInWhereClause`, `result.Replace(...)`) — SQL-injectiegevoelig én traag; route via de
  bestaande `ParameterBinder` (parity + veiligheid).

---

## 8. C# 15 / .NET 11-kansen per bevinding

| Waar | Middel | Effect |
|------|--------|--------|
| `ExecutionPlan.ParameterNames` / kolom-maps | `FrozenSet`/`FrozenDictionary` (net11) | éénmalige opbouw, snellere lookups |
| Per-rij tijdelijke filter-dicts | `DictionarySlim<string,object>` (net11, alleen intern) | 0 allocaties voor kleine dicts |
| WHERE-token detectie / `FirstToken`-dispatch | `SearchValues<char>` + span-switches | geen substring/allocatie per token |
| `ExecuteSQL(string, params object?[])` | `params ReadOnlySpan<object?>` (C# 13+, net11) | geen `Dictionary` + `$"@p{i}"`-strings per call |
| AST-nodes (`SqlAst.*`) | C# 15 union types / closed hierarchies | minder virtual dispatch op de parser-hotpath (onderzoek) |
| Collectie-expressies als argumenten | C# 15 collection-expression arguments (reeds ingeschakeld in csproj) | minder `new[]`/`List` boilerplate in hot code |
| Locking | `System.Threading.Lock` (reeds in `RowMaterializer`), `Interlocked`-gebaseerde stats | lagere lock-overhead |
| AOT-veiligheid | span-overloads i.p.v. `Expression.Compile` op paden die AOT doorlopen (reeds bewaakt via `RuntimeFeature.IsDynamicCodeSupported`) | Native AOT blijft werken |

Let op: `CompiledQueryPlan`/`QueryCompiler` gebruiken `Lambda.Compile` (dynamic code). Waar de nieuwe
prepared-predicates in de engine zelf landen, bouwen we die met **gewone delegates/AST-interpretatie**
zodat het AOT-verhaal (IsAotCompatible=true) intact blijft.

---

## 9. Issue-voorstellen (7)

| # | Titel (kort) | Prioriteit | API-impact | Bestandsimpact |
|---|--------------|------------|------------|----------------|
| 1 | Prepared WHERE-predicates op StructRow i.p.v. per-rij re-parsing (`EvaluateWhere`, `EvaluateWhereOnStructRow`, `QueryExecutor`-filter) | Hoog | geen | geen |
| 2 | `UpdateByPrimaryKey`: in-place patchpad hergebruiken (geen full-serialize + append) | Hoog | geen | geen (zelfde recordformaat) |
| 3 | RecordReadCache: page-range-invalidatie + LRU i.p.v. per-bestand generatie-bump + globale Clear | Hoog | geen | geen |
| 4 | StructRow O(n²)-offsetberekening, boxing in filter/conversie, `NormalizeTemporalRows` per-rij allocatie | Hoog | geen | geen |
| 5 | PageEncryption + RecordReadCache: span-API's met pooled buffers (geen per-pagina/record allocaties) | Middel | geen | geen |
| 6 | EventCounters + DELETE/mixed BenchmarkDotNet-suite voor statistische lock-contentie-verificatie | Middel | alleen toevoegend | geen |
| 7 | Hygiëne: lege Compilation-bestanden, dubbele QueryPlanCache, onbegrensde `_normalizedSqlCache`, string-substitutie in `CompiledQueryExecutor.ExecuteParameterized` | Laag–Middel | geen | geen |

---

## 10. Backwards-compatibiliteit

Alle voorstellen zijn in-memory/engine-intern: het on-disk recordformaat, de WAL, de encryptie-framing
(`[nonce][ciphertext][tag]`) en alle publieke methodes blijven gelijk. Bestaande database-bestanden
openen en werken ongewijzigd; eventuele nieuwe metadata zou via het bestaande migratie-pad
(ScdbMigrator/`Database.Migration`) gaan. De API-compatibiliteitsgate
(`EnablePackageValidation`, baseline 2.3.14) blijft de rem op publieke wijzigingen.

## Bijlage — bestand:regel-referenties

- `Services/Storage.RecordReadCache.cs:72-101, 241-297` (generatie-invalidatie, globale Clear)
- `Services/Compilation/QueryExecutor.cs:115-190, 225-251` (per-rij dict, boxing, projectie-na-decodering)
- `Services/CompiledQueryExecutor.cs:64-167, 326-338` (indexed pad, string-substitutie)
- `Services/SqlParser.Core.cs:365-384` (NormalizeTemporalRows), `:386-441` (plan/SimpleSelect-route)
- `Database/Execution/Database.PerformanceOptimizations.cs:56-140` (ExecuteQueryFast, EvaluateWhereOnStructRow)
- `Database/Execution/Database.Execution.cs:61-84, 113-186, 426-529` (DI-caching, _walLock, ExecuteCompiledQuery)
- `Database/Caching/Database.PlanCaching.cs:54-69, 98-156` (normalized-SQL memo zonder grens)
- `DataStructures/Table.Scanning.cs:22-173, 281-484` (SIMD-scan, per-rij EvaluateWhere)
- `DataStructures/Table.CRUD.cs:1921-1957, 2031-2065, 2106-2216, 6324-6511` (UPDATE/DELETE-paden)
- `DataStructures/StructRow.cs:245-340, 378-436` (GetValue/Boxed, O(n²)-offsets)
- `Core/File/PageEncryption.cs:65-108, 206-214` (per-pagina allocaties)
- `Services/AesGcmEncryption.cs:224-434` (span-overloads die onbenut blijven in PageEncryption)
- `Database/Core/Database.Statistics.cs:27-114` (poll-only statistieken, geen EventCounters)

