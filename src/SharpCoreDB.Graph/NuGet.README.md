# SharpCoreDB NuGet Package

This package is part of SharpCoreDB, a high-performance embedded database for .NET 11 (`net11.0`, the 2.3.23 line).

## Patch updates in v2.3.23

-  **Aligned package metadata and version references to the synchronized 2.3.23 release line.**
-  Inherits the core 2.3.23 changes: the #1181?#1222 issue sweep (Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC and shard validation, backup snapshot re-keying/atomic copies, Serilog ownership, Functional SQL predicates, analytics overflow, tokenizer fixes, Error equality, password-hasher empty hash, file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator) and the documentation audit.
-  No public API removed and no breaking change from 2.3.16.

For full documentation, see: https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md

## Quick Start

See the main repository for usage examples.

# SharpCoreDB.Graph 2.3.23
**Lightweight Graph Traversal Engine**

A* pathfinding and graph algorithms **30-50% faster than alternatives** with pure managed C# 15 code.

##  What's New in v2.3.23

-  Inherits the engine changes of SharpCoreDB v2.3.23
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
dotnet add package SharpCoreDB.Graph --version 2.3.23
```

**Requires:** SharpCoreDB v2.3.23+

---

**Version:** 2.3.23 | **Status:**  Production Ready | **Phase:** 6 Complete

