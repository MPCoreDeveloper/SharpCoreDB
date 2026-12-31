# SharpCoreDB NuGet Package

This package is part of SharpCoreDB, a high-performance embedded database for .NET 11 (`net11.0`, the 2.3.23 line).

## Patch updates in v2.3.23

-  **Aligned package metadata and version references to the synchronized 2.3.23 release line.**
-  Inherits the core 2.3.23 changes: the #1181?#1222 issue sweep (Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC and shard validation, backup snapshot re-keying/atomic copies, Serilog ownership, Functional SQL predicates, analytics overflow, tokenizer fixes, Error equality, password-hasher empty hash, file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator) and the documentation audit.
-  No public API removed and no breaking change from 2.3.16.

For full documentation, see: https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md

## Quick Start

See the main repository for usage examples.

# SharpCoreDB.Analytics 2.3.23
**Advanced Analytics Engine for SharpCoreDB**

Unlock enterprise-grade analytics with 100+ aggregate functions, window functions, and statistical analysis tools - **150-680x faster than SQLite**.

##  What's New in v2.3.23

-  Inherits the engine changes of SharpCoreDB v2.3.23
-  Phase 9 complete: 100+ aggregate and window functions
-  Statistical functions: STDDEV, VARIANCE, PERCENTILE, CORRELATION
-  SIMD-accelerated computations
-  Zero breaking changes

##  Key Features

- **100+ Aggregate Functions**: COUNT, SUM, AVG, MIN, MAX, STDDEV, VARIANCE, PERCENTILE
- **Window Functions**: ROW_NUMBER, RANK, DENSE_RANK, PARTITION BY
- **Performance**: 150-680x faster than SQLite for analytics
- **Production Ready**: 1,468+ tests, enterprise reliability

##  Performance

- COUNT (1M rows): **682x** faster than SQLite
- Window Functions: **156x** faster
- STDDEV/VARIANCE: **320x** faster
- PERCENTILE: **285x** faster

##  Documentation

- [Analytics Overview](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/analytics/README.md)
- [Analytics Tutorial](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/analytics/TUTORIAL.md)
- [Full Documentation](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md)
- [Changelog](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/CHANGELOG.md)

##  Installation

```bash
dotnet add package SharpCoreDB.Analytics --version 2.3.23
```

**Requires:** SharpCoreDB v2.3.23+

---

**Version:** 2.3.23 | **Status:**  Production Ready | **Phase:** 9 Complete

