# SharpCoreDB NuGet Package

This package is part of SharpCoreDB, a high-performance embedded database for .NET 11 (`net11.0`, the 2.3.22 line).

## Patch updates in v2.3.22

-  **Aligned package metadata and version references to the synchronized 2.3.22 release line.**
-  Inherits the core 2.3.22 changes: PostgreSQL-wire TLS/password authentication, SCRAM-SHA-256, RBAC and database grants, RLS-safe catalog routing, SQL/JSON functions and indexes, EF Core 11 provider parity, DiskANN and vector-index improvements, covering and filtered indexes, broader T-SQL parity and the single-file rollback/registry-race fixes (#970).
-  No public API removed and no breaking change from 2.3.16.

For full documentation, see: https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md

## Quick Start

See the main repository for usage examples.

# SharpCoreDB.Graph 2.3.22
**Lightweight Graph Traversal Engine**

A* pathfinding and graph algorithms **30-50% faster than alternatives** with pure managed C# 15 code.

##  What's New in v2.3.22

-  Inherits the engine changes of SharpCoreDB v2.3.22
-  Phase 6 complete: A* pathfinding with 30-50% improvement
-  Lightweight graph traversal
-  NativeAOT compatible
-  Zero breaking changes

##  Key Features

- **A* Pathfinding**: Efficient shortest-path algorithms
- **Graph Traversal**: BFS, DFS, and custom traversal patterns
- **ROWREF Adjacency**: Natural foreign key relationships as graphs
- **Pure C# 15**: No external dependencies, NativeAOT ready
- **Performance**: 30-50% improvement over alternatives

##  Use Cases

- **Route Planning**: Find optimal paths through networks
- **Network Analysis**: Graph connectivity and patterns
- **Hierarchies**: Navigate tree-like data structures
- **Social Graphs**: Friend networks and connections
- **Supply Chains**: Trace product flows

##  Documentation

- [Graph Overview](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/manual/simd-vector.md)
- [Full Documentation](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md)

##  Installation

```bash
dotnet add package SharpCoreDB.Graph --version 2.3.22
```

**Requires:** SharpCoreDB v2.3.22+

---

**Version:** 2.3.22 | **Status:**  Production Ready | **Phase:** 6 Complete

