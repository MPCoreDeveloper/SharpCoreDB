# SharpCoreDB.Graph.Advanced 2.3.19

> Current package version **2.3.19**; the release notes below describe the version they name.
Advanced graph analytics and GraphRAG package for `SharpCoreDB`.

## Patch updates in v2.3.19

-  **Aligned package metadata and version references to the synchronized 2.3.19 release line.**
-  Inherits the core 2.3.19 engine changes: `ConcurrencyMode` as an ADO.NET connection-string option (a single-writer and a multi-writer handle of one path never share a pool instance), a multi-writer database's layout marker (a single-writer open of one is refused with the mode named), and the single-file flush race fix (#921).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Community detection (Louvain, Label Propagation, Connected Components)
- Centrality metrics (degree, betweenness, closeness, eigenvector, clustering)
- Subgraph analysis (K-core, clique, triangle)
- Graph-aware semantic ranking and profiling helpers
- SQL integration for graph analytics workflows

## Changes in v2.3.19

- Advanced package delivered as part of the synchronized `v2.3.19` release
- Documentation aligned for GraphRAG + analytics usage patterns

## Installation

```bash
dotnet add package SharpCoreDB.Graph.Advanced --version 2.3.19
```

## Documentation

- `docs/INDEX.md`
- `docs/graphrag/00_START_HERE.md`

