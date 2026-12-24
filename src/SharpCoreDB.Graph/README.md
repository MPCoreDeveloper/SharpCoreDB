# SharpCoreDB.Graph

Graph traversal and pathfinding extension for `SharpCoreDB`.

**Version:** `v2.3.17`
**Package:** `SharpCoreDB.Graph`

## Patch updates in v2.3.17

-  **Aligned package metadata and version references to the synchronized 2.3.17 release line.**
-  Inherits the core 2.3.17 engine changes: schema-qualified names, sequences and identity/computed-column metadata, the PostgreSQL-wire catalog parity fixes, and the single-file storage durability fixes (#899, #903-#906).
-  No public API removed and no breaking change from 2.3.16.

## Features

- A* pathfinding for shortest-path workloads
- SQL integration via graph traversal helpers
- Traversal strategy optimization and metrics components
- Hybrid graph/vector optimization integration points

## Changes in v2.3.17

- Package release aligned to `v2.3.17`
- Documentation updated to current graph package scope
- Inherits v2.3.17 core parser/durability improvements
- Companion package `SharpCoreDB.Graph.Advanced` added for analytics + GraphRAG workflows

## Installation

```bash
dotnet add package SharpCoreDB.Graph --version 2.3.17
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Graph.Advanced/README.md`

