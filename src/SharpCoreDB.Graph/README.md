# SharpCoreDB.Graph

Graph traversal and pathfinding extension for `SharpCoreDB`.

**Version:** `v2.3.22`
**Package:** `SharpCoreDB.Graph`

## Patch updates in v2.3.22

-  **Aligned package metadata and version references to the synchronized 2.3.22 release line.**
-  Inherits the core 2.3.22 changes: PostgreSQL-wire TLS/password authentication, SCRAM-SHA-256, RBAC and database grants, RLS-safe catalog routing, SQL/JSON functions and indexes, EF Core 11 provider parity, DiskANN and vector-index improvements, covering and filtered indexes, broader T-SQL parity and the single-file rollback/registry-race fixes (#970).
-  No public API removed and no breaking change from 2.3.16.

## Features

- A* pathfinding for shortest-path workloads
- SQL integration via graph traversal helpers
- Traversal strategy optimization and metrics components
- Hybrid graph/vector optimization integration points

## Changes in v2.3.22

- Package release aligned to `v2.3.22`
- Documentation updated to current graph package scope
- Inherits the v2.3.22 engine improvements
- Companion package `SharpCoreDB.Graph.Advanced` added for analytics + GraphRAG workflows

## Installation

```bash
dotnet add package SharpCoreDB.Graph --version 2.3.22
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Graph.Advanced/README.md`

