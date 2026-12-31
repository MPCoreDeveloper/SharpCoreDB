# SharpCoreDB.Graph.Advanced

Advanced graph analytics and GraphRAG package for `SharpCoreDB`.

**Version:** `v2.3.23`
**Package:** `SharpCoreDB.Graph.Advanced`

## Patch updates in v2.3.23

-  **Aligned package metadata and version references to the synchronized 2.3.23 release line.**
-  Inherits the core 2.3.23 changes: the #1181?#1222 issue sweep (Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC and shard validation, backup snapshot re-keying/atomic copies, Serilog ownership, Functional SQL predicates, analytics overflow, tokenizer fixes, Error equality, password-hasher empty hash, file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator) and the documentation audit.
-  No public API removed and no breaking change from 2.3.16.

## Features

- Centrality metrics: Degree, Betweenness, Closeness, Eigenvector, Clustering
- Subgraph analysis: K-core, clique, and triangle detection
- Graph-aware ranking for GraphRAG workflows
- SQL integration helpers, result caching, and profiling support

## What's new in v1.9.1

- Advanced graph analytics package aligned with the `v2.3.23` ecosystem release line
- Maintained GraphRAG SQL registration guidance for DI-based applications
- Documentation consolidated around current graph, vector, and observability workflows

## Installation

```bash
dotnet add package SharpCoreDB.Graph.Advanced --version 2.3.23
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

