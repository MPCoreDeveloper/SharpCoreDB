# SharpCoreDB.Graph.Advanced 2.3.23

> Current package version **2.3.23**; the release notes below describe the version they name.
Advanced graph analytics and GraphRAG package for `SharpCoreDB`.

## Patch updates in v2.3.23

-  **Aligned package metadata and version references to the synchronized 2.3.23 release line.**
-  Inherits the core 2.3.23 changes: the #1181?#1222 issue sweep (Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC and shard validation, backup snapshot re-keying/atomic copies, Serilog ownership, Functional SQL predicates, analytics overflow, tokenizer fixes, Error equality, password-hasher empty hash, file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator) and the documentation audit.
-  No public API removed and no breaking change from 2.3.16.

## Features

- Community detection (Louvain, Label Propagation, Connected Components)
- Centrality metrics (degree, betweenness, closeness, eigenvector, clustering)
- Subgraph analysis (K-core, clique, triangle)
- Graph-aware semantic ranking and profiling helpers
- SQL integration for graph analytics workflows

## Changes in v2.3.23

- Advanced package delivered as part of the synchronized `v2.3.23` release
- Documentation aligned for GraphRAG + analytics usage patterns

## Installation

```bash
dotnet add package SharpCoreDB.Graph.Advanced --version 2.3.23
```

## Documentation

- `docs/INDEX.md`
- `docs/graphrag/00_START_HERE.md`

