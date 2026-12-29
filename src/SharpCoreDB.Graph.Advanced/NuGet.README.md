# SharpCoreDB.Graph.Advanced 2.3.22

> Current package version **2.3.22**; the release notes below describe the version they name.
Advanced graph analytics and GraphRAG package for `SharpCoreDB`.

## Patch updates in v2.3.22

-  **Aligned package metadata and version references to the synchronized 2.3.22 release line.**
-  Inherits the core 2.3.22 changes: PostgreSQL-wire TLS/password authentication, SCRAM-SHA-256, RBAC and database grants, RLS-safe catalog routing, SQL/JSON functions and indexes, EF Core 11 provider parity, DiskANN and vector-index improvements, covering and filtered indexes, broader T-SQL parity and the single-file rollback/registry-race fixes (#970).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Community detection (Louvain, Label Propagation, Connected Components)
- Centrality metrics (degree, betweenness, closeness, eigenvector, clustering)
- Subgraph analysis (K-core, clique, triangle)
- Graph-aware semantic ranking and profiling helpers
- SQL integration for graph analytics workflows

## Changes in v2.3.22

- Advanced package delivered as part of the synchronized `v2.3.22` release
- Documentation aligned for GraphRAG + analytics usage patterns

## Installation

```bash
dotnet add package SharpCoreDB.Graph.Advanced --version 2.3.22
```

## Documentation

- `docs/INDEX.md`
- `docs/graphrag/00_START_HERE.md`

