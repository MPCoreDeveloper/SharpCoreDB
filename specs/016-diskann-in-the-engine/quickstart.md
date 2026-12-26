# Quickstart: reproducing the DiskANN gaps and proving them closed

**Feature**: `specs/016-diskann-in-the-engine` | **Created**: 2026-12-26

Three scenarios, each runnable by hand today. Each one **fails now** and is the acceptance of one epic.

## Prerequisites

```powershell
# build the two suites this feature touches (xunit.v3 runs on Microsoft.Testing.Platform: no `dotnet test` here)
dotnet build tests/SharpCoreDB.VectorSearch.Tests/SharpCoreDB.VectorSearch.Tests.csproj -c Release -f net11.0
dotnet build tests/SharpCoreDB.Tests/SharpCoreDB.Tests.csproj -c Release -f net11.0
```

## Scenario 1 — the parameter you asked for is not the parameter you got (E1)

```csharp
// services: AddSharpCoreDB() + AddVectorSupport(); factory: DatabaseFactory
var db = factory.Create(path, "pw");
db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, embedding VECTOR)");
// ... insert vectors ...
db.ExecuteSQL("CREATE VECTOR INDEX vx ON docs(embedding) USING DISKANN(max_neighbors = 64)");

// what the graph actually was built with:
var plan = db.ExecuteQuery("EXPLAIN SELECT id FROM docs ORDER BY vec_distance_l2(embedding, '[1,0,0]') LIMIT 5");
// today: "Vector Index Scan (DiskAnn)" — no R, and R was 32.
// after E1: "Vector Index Scan (DiskAnn, count=…, R=64, L_build=200, L_search=100, diskann@1.0.0-csharp-vamana)"
```

A typo proves the same thing louder: `USING DISKANN(max_neighbours = 64)` is accepted today and silently ignored; after
E1 it throws naming `max_neighbours`.

## Scenario 2 — the index disappears after a close (E2)

```csharp
var first = factory.Create(path, "pw");          // CREATE VECTOR INDEX … USING DISKANN, then query
(first as IDisposable)?.Dispose();

// today: no vec_docs_embedding.bin (or sys:vec:docs.embedding) artifact is written for a DISKANN index,
//        the restore returns false and the next query scans the table.
var second = factory.Create(path, "pw");
// after E2: the graph is restored, the same ids and distances come back, and the build counter does not move.
```

The existing proof for HNSW is the class to copy: `tests/SharpCoreDB.Tests/Vector/VectorIndexPersistenceTests.cs`
(`Index_SurvivesRestart_WithoutARebuild`, `VectorInsert_DiscardsTheArtifact`, `DropIndex_LeavesNothingToRestore`,
both storage layouts).

## Scenario 3 — the graph is fast, the row fetch is not (E3)

Seed 100 000 rows with a 128-dim embedding, declare the index, then time:

```sql
SELECT id FROM docs ORDER BY vec_distance_l2(embedding, '[...]') LIMIT 10;
```

Today `VectorQueryOptimizer.ExecuteOptimized` (`VectorQueryOptimizer.cs:71`) calls
`table.Select(null, null, true, noEncrypt)` — it materialises every row and then keeps ten. The 7.0×/22.5× the graph
measures in `docs/Vectors/PERFORMANCE_NOTES.md` is measured against the exact scan, not against a 100 000-row dictionary
build, so the SQL-level number is dominated by the fetch. After E3 the optimizer resolves ten rows by key; the harness
number (encrypted and `NoEncryptMode=true` side by side) goes into that file.

## Scenario 4 — a write, then a stale answer (E4)

```csharp
db.ExecuteSQL("CREATE VECTOR INDEX vx ON docs(embedding) USING DISKANN");
db.ExecuteSQL("INSERT INTO docs (id, embedding) VALUES (999, '[1,0,0]')");
db.ExecuteQuery("SELECT id FROM docs ORDER BY vec_distance_l2(embedding, '[1,0,0]') LIMIT 1");
// today: 999 cannot win — the live graph was built before the insert and `Add` is never called from any write path.
// after E4: 999 wins, and GraphBuildCount did not change (the insert linked into the graph).
```

## Running the epics' tests once they exist

```powershell
tests/SharpCoreDB.VectorSearch.Tests/bin/Release/net11.0/SharpCoreDB.VectorSearch.Tests.exe `
  -filterVSTest 'FullyQualifiedName~DiskAnnDdlParameterTests|FullyQualifiedName~DiskAnnContractTests|FullyQualifiedName~DiskAnnFilteredSearchTests'
tests/SharpCoreDB.Tests/bin/Release/net11.0/SharpCoreDB.Tests.exe `
  -filterVSTest 'FullyQualifiedName~DiskAnnIndexPersistenceTests|FullyQualifiedName~VectorQueryRowFetchTests|FullyQualifiedName~VectorIndexConsistencyTests'
```

The durability canaries that must stay green after E3/E4:

```powershell
tests/SharpCoreDB.Tests/bin/Release/net11.0/SharpCoreDB.Tests.exe -filterVSTest `
  'FullyQualifiedName~ReopenRoundTripMatrixTests|FullyQualifiedName~SingleFileDirectoryParityTests|FullyQualifiedName~FixedWidthBulkUpdateTests|FullyQualifiedName~FixedWidthBulkDeleteTests|FullyQualifiedName~FixedWidthPatchTests'
```
