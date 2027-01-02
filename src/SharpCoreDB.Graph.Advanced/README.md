# SharpCoreDB.Graph.Advanced

Advanced graph analytics and GraphRAG package for `SharpCoreDB`.

**Version:** `v2.3.24`
**Package:** `SharpCoreDB.Graph.Advanced`

## Patch updates in v2.3.24

-  **Aligned package metadata and version references to the synchronized 2.3.24 release line.**
-  Inherits the core 2.3.24 changes: the single-file FullSync and directory meta.dat durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity and faster catalog reads, plus the optional new capabilities - automatic maintenance (#1272), secure change notifications (#1230), cross-node fan-out (#1244), the EventSourcing/Projections change-feed bridge (#1250), DELETE slot reuse (#1260) and SIMD VNNI/SVE2 kernels (#1255).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Centrality metrics: Degree, Betweenness, Closeness, Eigenvector, Clustering
- Subgraph analysis: K-core, clique, and triangle detection
- Graph-aware ranking for GraphRAG workflows
- SQL integration helpers, result caching, and profiling support

## What's new in v1.9.1

- Advanced graph analytics package aligned with the `v2.3.24` ecosystem release line
- Maintained GraphRAG SQL registration guidance for DI-based applications
- Documentation consolidated around current graph, vector, and observability workflows

## Installation

```bash
dotnet add package SharpCoreDB.Graph.Advanced --version 2.3.24
```

## Quick start

```csharp
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Graph.Advanced.SqlIntegration;
using SharpCoreDB.Interfaces;

var services = new ServiceCollection();
services.AddSharpCoreDB();
services.AddSingleton<IDatabase>(sp =>
    sp.GetRequiredService<DatabaseFactory>().Create("./graph.scdb", "StrongPassword!"));

services.AddSharpCoreDBGraphRagSql(options =>
{
    options.GraphTableName = "graph_edges";
    options.EmbeddingTableName = "document_embeddings";
    options.EmbeddingDimensions = 16;
});
```

## Maintained docs

- `../../docs/graphrag/00_START_HERE.md`
- `../../docs/graphrag/README.md`
- `../../docs/graphrag/GRAPH_RAG_SINGLE_SQL.md`
- `../../docs/graphrag/METRICS_AND_OBSERVABILITY_GUIDE.md`
- `NuGet.README.md`

## Notes

- Register a concrete `Database`/`IDatabase` before calling `AddSharpCoreDBGraphRagSql(...)`.
- Keep GraphRAG guidance in the maintained docs above instead of adding phase-specific duplicate package notes.

