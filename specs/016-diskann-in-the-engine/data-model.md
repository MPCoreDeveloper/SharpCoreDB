# Data model: DiskANN in the engine

**Feature**: `specs/016-diskann-in-the-engine` | **Created**: 2026-12-26

Everything here already exists except where marked **new** — the point of the model is to name which record grows and
which stays untouched.

## 1. Index definition (declared, persisted with the table)

`PersistedIndexDto` (`src/SharpCoreDB/Database/DatabaseCatalogDto.cs`) — today: `Name`, `Columns`, `Kind = VectorKind`,
`Algorithm` (`FLAT` | `HNSW` | `DISKANN`), `IsUnique`, `Sql`.

| Field | Today | After E1 |
|---|---|---|
| `Algorithm` | the type string from `USING` | unchanged |
| `Sql` | the statement as written (the record for `sqlite_master` round-trip) | unchanged |
| `Parameters` | — | **new** canonical map (`SortedDictionary<string,string>`, invariant culture, `key=value`): the graph knobs and, for HNSW, the existing `m`/`ef_construction` if ever surfaced. Absent ⇒ defaults. |

The definition is what survives a reopen. A parameter that is not in the map is a default, never a guess: E2 compares
the map with the artifact that claims to be its graph.

## 2. Graph parameters (physical knobs, one validator)

`DiskAnnConfig` (`src/SharpCoreDB.VectorSearch/Index/DiskAnnConfig.cs`) — already: `MaxNeighbors`,
`ConstructionSearchListSize`, `QuerySearchListSize`, `TargetRecall`, `Alpha`, `BuildPasses`, `Dimensions`,
`DistanceFunction`.

The SQL spelling (E1) maps 1:1 and is validated by the same code:

| SQL key | `DiskAnnConfig` | Bound |
|---|---|---|
| `max_neighbors` | `MaxNeighbors` | 4‥256 |
| `construction_list_size` | `ConstructionSearchListSize` | 10‥10 000 |
| `query_list_size` | `QuerySearchListSize` | 10‥10 000 |
| `alpha` | `Alpha` | finite, ≥ 1.0 |
| `build_passes` | `BuildPasses` | ≥ 1 |
| `target_recall` | `TargetRecall` | (0, 1] |

`TargetRecall` is today recorded and never read (gap G7); either it becomes the input of a documented beam policy or it is
marked informational in the manifest. The issue for E1 decides which, and the manifest says which it is.

## 3. Vector index artifact (persisted, engine-owned payload)

`VectorIndexArtifact` (`src/SharpCoreDB/Storage/VectorIndexArtifact.cs`) — today: index type, column, row count, the
SHA-256 fingerprint of the vector column, and the opaque payload.

| Field | Today | After E2 |
|---|---|---|
| `IndexType` | `"HNSW"` in practice (`TrySerialize` refuses anything else) | `"HNSW"` or `"DISKANN"` |
| `Payload` | HNSW snapshot | DiskANN: `ToGraphBytes()` — magic `SCDNDG01`, version, dimensions, distance, the graph parameters, alpha, entry slot, rows, `[id][float32 × dims]` per row, adjacency as row indices |
| `EngineId` / `EngineRevision` | — | **new**: `diskann@1.0.0-csharp-vamana` (the same string Munarium.NET folds into its index-version identity) |
| `Parameters` | — | **new**: the map from §2, compared on restore |
| `Fingerprint` | SHA-256 over the vector column + row count | unchanged — the rule that a graph outlived by its rows is discarded stays |

**Restore rule** (unchanged in spirit, extended in reach): a graph is used only when the fingerprint matches **and** the
engine revision and parameters match the definition. Otherwise it is discarded and the query scans.

## 4. Id → row-key map (**new**, E3)

Today an index id is the row's position in `table.Select()` (gap G4/G5). After E3 it is the row's identity.

| Concept | Definition |
|---|---|
| `RowKey` | the primary key value when the table has one, otherwise the internal `_rowid` |
| `IndexId` | a stable `long` derived from / mapped to `RowKey` — stable across deletes, so it cannot shift |
| Map | `IndexId ↔ RowKey`, built in the same pass as the graph, covered by the same vector fingerprint, dropped with the index |

The map is what turns a top-k answer into k row lookups (`FindByPrimaryKey`, or the `_rowid` locator) instead of a table
scan, and it is what makes a write able to say "this row's vector changed".

## 5. Filtered search request (**new**, E5)

| Concept | Definition |
|---|---|
| `IVectorCandidateFilter` | `bool Accept(long id)` + optional `int? MaxCandidates` — a predicate over ids, not over rows |
| Beam policy | start at `max(k, L_search)`; widen (×2 per refill) up to a documented ceiling; stop when k are accepted or the frontier drains |
| Diagnostics | `CandidateDiagnostics.Rejected` + `RejectionReason = "filter"`, `SearchList`, `Exhausted` — an answer shorter than k is explained |

The SQL admission is deliberately narrow: only a predicate that reduces to an id set (`col IN (…)`, or `col = ?` on a
hash-indexed column) is handed to the index. Everything else keeps the scan, because post-filtering a limited set returns
fewer rows than asked (`SqlParser.DML.cs:2664`).

## 6. What does **not** change

`VectorIndexType` (enum and wire value `DISKANN = 5`), `IVectorIndex`'s existing members, the artifact manifest v2 and
its `idx2-`/`artifact_id` split, `ArtifactFeatures.DiskAnn = "vector.diskann.v1"`, the `VectorSearchOptions` HNSW
defaults, and every existing public signature that this plan overloads rather than edits.
