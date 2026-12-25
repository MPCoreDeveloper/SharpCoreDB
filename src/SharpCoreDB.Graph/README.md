# SharpCoreDB.Graph

Graph traversal and pathfinding extension for `SharpCoreDB`.

**Version:** `v2.3.18`
**Package:** `SharpCoreDB.Graph`

## Patch updates in v2.3.18

-  **Aligned package metadata and version references to the synchronized 2.3.18 release line.**
-  Inherits the core 2.3.18 engine changes: multi-writer databases (requirement R-CW: MVCC with commit-LSN snapshots, ConcurrencyMode.MultiWriter, row locks FOR UPDATE / SKIP LOCKED), the PostgreSQL-wire feature set (advisory locks including the shared forms and pg_advisory_unlock_all(), LISTEN/NOTIFY, CREATE POLICY row-level security) and the temporal, queue and EF Core fixes.
-  No public API removed and no breaking change from 2.3.16.

## Features

- A* pathfinding for shortest-path workloads
- SQL integration via graph traversal helpers
- Traversal strategy optimization and metrics components
- Hybrid graph/vector optimization integration points

## Changes in v2.3.18

- Package release aligned to `v2.3.18`
- Documentation updated to current graph package scope
- Inherits the v2.3.18 engine improvements
- Companion package `SharpCoreDB.Graph.Advanced` added for analytics + GraphRAG workflows

## Installation

```bash
dotnet add package SharpCoreDB.Graph --version 2.3.18
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Graph.Advanced/README.md`

