# DISKANN SQL DDL — `USING DISKANN ( knob = value, … )`

`CREATE VECTOR INDEX … USING DISKANN` builds a Vamana graph (`DiskAnnIndex`) instead of a flat scan or an HNSW graph,
and the statement that declares the index **configures it**: the optional parameter list after `USING DISKANN` is read,
validated and persisted with the definition (issue #960, spec `specs/016-diskann-in-the-engine`, epic #968).

## Syntax

```sql
CREATE VECTOR INDEX idx_name
ON table_name(vector_column)
USING DISKANN ( max_neighbors = 64, query_list_size = 200 );
```

The parenthesised list is optional: `USING DISKANN` on its own uses the defaults below. Keys are case-insensitive and
the list may be written with any spacing (`USING DISKANN(max_neighbors=64)` works too).

### Parameters

| Key | Graph knob (`DiskAnnConfig`) | Bound | Default |
|---|---|---|---|
| `max_neighbors` | `MaxNeighbors` — edges kept per node (R in the Vamana paper) | whole number, 4‥256 | 32 |
| `construction_list_size` | `ConstructionSearchListSize` — build-time search width (L_build) | whole number, 10‥10 000 | 200 |
| `query_list_size` | `QuerySearchListSize` — query-time search width (L_search) | whole number, 10‥10 000 | 100 |
| `alpha` | `Alpha` — robust-prune diversity factor (1.0 switches the prune off) | finite number ≥ 1.0 | 1.2 |
| `build_passes` | `BuildPasses` — Vamana refinement passes over the whole set | whole number ≥ 1 | 2 |
| `target_recall` | `TargetRecall` — the recall a tuning exercise aims for | number in (0, 1] | 0.95 |

- **A knob you do not name is its default** — the value in the last column, or, when a host configures
  `VectorSearchOptions`, `DefaultDiskAnnMaxNeighbors` / `DefaultDiskAnnConstructionListSize` /
  `DefaultDiskAnnQueryListSize` / `DefaultDiskAnnAlpha` / `DefaultDiskAnnBuildPasses`.
- **An unknown key, a non-numeric value or an out-of-range value fails the statement by name and registers nothing**
  — `USING DISKANN(max_neighbours = 64)` is refused with `USING DISKANN does not know the parameter 'max_neighbours'
  (supported: alpha, build_passes, construction_list_size, max_neighbors, query_list_size, target_recall)`.
- The bounds are one table (`SharpCoreDB.Services.DiskAnnParameters`), shared with `DiskAnnConfig.Validate`: a value
  the statement accepts is a value the graph accepts, and the other way round.
- **`target_recall` is informational.** It is validated, stored in the definition and recorded in the artifact
  manifest, but it does not steer a query: the beam is `k` and `query_list_size` (decided in #960).

### What the statement persists

The definition carries the canonical parameter map (`PersistedIndexDto.Parameters`): lower-case keys in sorted order,
values in the invariant culture, for example `{ alpha = "1.4", max_neighbors = "64" }`. A reopened database reads that
map rather than re-parsing the stored SQL, and a logical copy replays it as DDL, so the copy declares the same index.
A key that is absent from the map is a default, never a guess.

`USING HNSW(…)` and `USING FLAT` keep the behaviour they had: the kind is honoured and a parenthesised list after
`HNSW`/`FLAT` is not interpreted by this grammar (their knob list is a separate issue).

### DROP

```sql
DROP VECTOR INDEX idx_name;
-- or
DROP VECTOR INDEX IF EXISTS idx_name ON table_name;
```

## EXPLAIN

`IVectorQueryOptimizer.GetExplainPlan` (and the vector branch of the planner) names the graph's knobs and the engine
that answers with them:

```
Vector Index Scan (DiskAnn, count=10000, R=64, L_build=200, L_search=200, diskann@1.0.0-csharp-vamana)
```

## Persistence across a restart

A built DISKANN graph is stored in the vector artifact beside the database (`vec_<table>_<column>.bin` in directory
storage, a block in a `.scdb`) and restored on the next open — without a rebuild (issue #961, spec 016 E2):

- the artifact records the **engine identity** (`diskann@1.0.0-csharp-vamana`) and the **parameter map** the
  definition carries (`USING DISKANN ( … )`), beside the SHA-256 fingerprint of the vector column;
- on open the graph is restored only when the fingerprint matches **and** the engine revision and the parameters match
  the definition — a graph another engine revision wrote, or a definition with other knobs, is discarded and the query
  scans instead of trusting it;
- an insert, an update or a delete of an embedding moves the fingerprint, so the artifact is cleared rather than
  restored against rows it never saw.

What is still open (epic #968): quantization and the on-disk decision (#966, gated on a 1M-vector measurement). Vector
writes keeping the live index in step (#963), filtered vector search (#965), the vector-index-aware GraphRAG cost model
(#964) and the identity/documentation contract (#967) have landed since. The identity this page names — `diskann`,
`1.0.0-csharp-vamana`, `vector.diskann.v1` — is pinned by
`tests/SharpCoreDB.VectorSearch.Tests/DiskAnnContractTests.cs`, so a change to either string breaks that test first.

## C# equivalent

```csharp
using SharpCoreDB.VectorSearch;
using SharpCoreDB.VectorSearch.Index;

var options = new VectorSearchOptions
{
    DefaultDiskAnnMaxNeighbors = 32,
    DefaultDiskAnnConstructionListSize = 200,
    DefaultDiskAnnQueryListSize = 100,
    DefaultDiskAnnAlpha = 1.2,
    DefaultDiskAnnBuildPasses = 2,
};
using var manager = new VectorIndexManager(options);

// The shape the DDL reaches: the graph parameters go in beside the index kind.
manager.BuildIndex(table, "docs", "embedding", VectorIndexType.DiskAnn, diskAnn: new DiskAnnConfig
{
    Dimensions = 1536,
    MaxNeighbors = 64,
    ConstructionSearchListSize = 200,
    QuerySearchListSize = 200,
    Alpha = 1.2,
    BuildPasses = 2,
});
```

`DiskAnnConfig.HighRecall(dimensions)` and `DiskAnnConfig.Default(dimensions)` are the two presets the tests use.

## Tests

- `tests/SharpCoreDB.VectorSearch.Tests/DiskAnnDdlParameterTests.cs` — the statement: canonical map, bare defaults,
  16 refusals, unterminated list, close/reopen on both storage layouts, the built graph's reported config, `EXPLAIN`,
  the configured options defaults and the shared bound in `DiskAnnConfig`.
- `tests/SharpCoreDB.Tests/Vector/DiskAnnParameterCopyTests.cs` — the logical copy preserves the parameter list.
- `tests/SharpCoreDB.VectorSearch.Tests/DiskAnnIndexTests.cs`, `DiskAnnTuningTests.cs`, `DiskAnnIncrementalTests.cs` —
  the graph itself (recall crossover, pruning, incremental inserts).
- `tests/SharpCoreDB.VectorSearch.Tests/DiskAnnContractTests.cs` — the pinned identity (`diskann`,
  `1.0.0-csharp-vamana`, `vector.diskann.v1`), the `1 - cos` sign convention, the `max(k, L_search)` beam floor and
  "empty index = exhausted" (issue #967).

```powershell
dotnet build tests/SharpCoreDB.VectorSearch.Tests/SharpCoreDB.VectorSearch.Tests.csproj -c Release -f net11.0
tests/SharpCoreDB.VectorSearch.Tests/bin/Release/net11.0/SharpCoreDB.VectorSearch.Tests.exe -filterVSTest 'FullyQualifiedName~DiskAnnDdlParameterTests'
```

See also: `src/SharpCoreDB/Services/DiskAnnParameters.cs`, `src/SharpCoreDB.VectorSearch/Index/DiskAnnIndex.cs`,
`specs/016-diskann-in-the-engine/spec.md`.
