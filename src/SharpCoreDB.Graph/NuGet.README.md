# SharpCoreDB NuGet Package

This package is part of SharpCoreDB, a high-performance embedded database for .NET 11 (`net11.0`, the 2.3.24 line).

## Patch updates in v2.3.24

-  **Aligned package metadata and version references to the synchronized 2.3.24 release line.**
-  Inherits the core 2.3.24 changes: the single-file FullSync and directory meta.dat durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity and faster catalog reads, plus the optional new capabilities - automatic maintenance (#1272), secure change notifications (#1230), cross-node fan-out (#1244), the EventSourcing/Projections change-feed bridge (#1250), DELETE slot reuse (#1260) and SIMD VNNI/SVE2 kernels (#1255).
-  No public API removed and no breaking change from 2.3.16.

For full documentation, see: https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md

## Quick Start

See the main repository for usage examples.

# SharpCoreDB.Graph 2.3.24
**Lightweight Graph Traversal Engine**

A* pathfinding and graph algorithms **30-50% faster than alternatives** with pure managed C# 15 code.

##  What's New in v2.3.24

-  Inherits the core 2.3.24 changes: the single-file FullSync and directory meta.dat durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity and faster catalog reads, plus the optional new capabilities - automatic maintenance (#1272), secure change notifications (#1230), cross-node fan-out (#1244), the EventSourcing/Projections change-feed bridge (#1250), DELETE slot reuse (#1260) and SIMD VNNI/SVE2 kernels (#1255).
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
dotnet add package SharpCoreDB.Graph --version 2.3.24
```

**Requires:** SharpCoreDB v2.3.24+

---

**Version:** 2.3.24 | **Status:**  Production Ready | **Phase:** 6 Complete

