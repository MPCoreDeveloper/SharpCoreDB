# SharpCoreDB NuGet Package

This package is part of SharpCoreDB, a high-performance embedded database for .NET 11 (`net11.0`, the 2.3.24 line).

## Patch updates in v2.3.24

-  **Aligned package metadata and version references to the synchronized 2.3.24 release line.**
-  Inherits the core 2.3.24 changes: the single-file FullSync and directory meta.dat durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity and faster catalog reads, plus the optional new capabilities - automatic maintenance (#1272), secure change notifications (#1230), cross-node fan-out (#1244), the EventSourcing/Projections change-feed bridge (#1250), DELETE slot reuse (#1260) and SIMD VNNI/SVE2 kernels (#1255).
-  No public API removed and no breaking change from 2.3.16.

For full documentation, see: https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md

## Quick Start

See the main repository for usage examples.

# SharpCoreDB.Analytics 2.3.24
**Advanced Analytics Engine for SharpCoreDB**

Unlock enterprise-grade analytics with 100+ aggregate functions, window functions, and statistical analysis tools - **150-680x faster than SQLite**.

##  What's New in v2.3.24

-  Inherits the core 2.3.24 changes: the single-file FullSync and directory meta.dat durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity and faster catalog reads, plus the optional new capabilities - automatic maintenance (#1272), secure change notifications (#1230), cross-node fan-out (#1244), the EventSourcing/Projections change-feed bridge (#1250), DELETE slot reuse (#1260) and SIMD VNNI/SVE2 kernels (#1255).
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
dotnet add package SharpCoreDB.Analytics --version 2.3.24
```

**Requires:** SharpCoreDB v2.3.24+

---

**Version:** 2.3.24 | **Status:**  Production Ready | **Phase:** 9 Complete

