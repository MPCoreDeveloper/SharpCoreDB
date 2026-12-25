# SharpCoreDB.Graph.Advanced 2.3.18

> Current package version **2.3.18**; the release notes below describe the version they name.
Advanced graph analytics and GraphRAG package for `SharpCoreDB`.

## Patch updates in v2.3.18

-  **Aligned package metadata and version references to the synchronized 2.3.18 release line.**
-  Inherits the core 2.3.18 engine changes: multi-writer databases (requirement R-CW: MVCC with commit-LSN snapshots, ConcurrencyMode.MultiWriter, row locks FOR UPDATE / SKIP LOCKED), the PostgreSQL-wire feature set (advisory locks including the shared forms and pg_advisory_unlock_all(), LISTEN/NOTIFY, CREATE POLICY row-level security) and the temporal, queue and EF Core fixes.
-  No public API removed and no breaking change from 2.3.16.

## Features

- Community detection (Louvain, Label Propagation, Connected Components)
- Centrality metrics (degree, betweenness, closeness, eigenvector, clustering)
- Subgraph analysis (K-core, clique, triangle)
- Graph-aware semantic ranking and profiling helpers
- SQL integration for graph analytics workflows

## Changes in v2.3.18

- Advanced package delivered as part of the synchronized `v2.3.18` release
- Documentation aligned for GraphRAG + analytics usage patterns

## Installation

```bash
dotnet add package SharpCoreDB.Graph.Advanced --version 2.3.18
```

## Documentation

- `docs/INDEX.md`
- `docs/graphrag/00_START_HERE.md`

