# SharpCoreDB — Comparative Benchmark Report

> **Historical report (v1.7.0 -> v2.1.0, last updated 2026-10-11):** the current v2.3.22 fair-PK results and
> the T025 follow-up are in [`docs/manual/performance.md`](../manual/performance.md) §7.1 and §7.11–§7.14 and
> [`ARM64_X2_ELITE_2026-12-30.md`](ARM64_X2_ELITE_2026-12-30.md) §9. The tables below remain the dated record.

**Date:** 2026-03-06 (original) · **Updated:** 2026-10-11 (v2.1.0, .NET 11)
**SharpCoreDB Version:** 1.7.0 (original) → 2.1.0 (historical report)
**Test Machine:** Intel i7-10850H (6C/12T), 32 GB RAM, Windows 10, NVMe SSD

---

## ⚡ v2.1.0 Update (2026-10-11, .NET 11 / C# 15)

Re-measured with the same harness, same schema and same machine as the v2.0.0 run below, on the
promoted tree `92794084` (v2.1.0). Ladder: `comparative_20261011_125436.json` (median of 3 runs);
fair-PK: `pk_default_20261011_125413.json`. **Every ratio is same-run**, against that run's own SQLite
and LiteDB arms.

**Document CRUD shape (no PK — the workload of this report), ops/sec, median of 3:**

| Database | INSERT | READ | UPDATE | DELETE |
|---|---:|---:|---:|---:|
| **SharpCoreDB v2.1.0 (Direct)** | 186.718 | **191.474** 🥇 | 221.092 | 326.445 |
| **SharpCoreDB v2.1.0 (StructRow)** | **187.838** 🥇 | 169.684 | — | — |
| **SharpCoreDB v2.1.0 (SQL)** | 144.706 | 105.250 | 176.570 | 134.022 |
| **SQLite** | 175.138 | 109.429 | **717.926** 🥇 | **975.609** 🥇 |
| **LiteDB** | 70.410 | 15.774 | 11.038 | 14.880 |

`—` = that phase is deliberately not run on the StructRow arm (plan §5.5); the Direct row carries
those cells through the same batch call path, table and indexes. **BLite 4.0.1 is still skipped**, for
the same reason as in 2026-03-06: its `BsonDocumentBuilder` has no public setter API
(`Set`/`Add`/`Write` all missing), so `DynamicCollection.CreateDocument()` compiles but cannot be
populated — the harness prints that reason rather than a zero.

**Headline takeaways:**

- ✅ **READ beats SQLite on the Direct and StructRow APIs** — 191.474 / 169.684 vs 109.429 ops/sec
  (**1,75x / 1,55x**), and INSERT is ahead on both (186.718 / 187.838 vs 175.138, **1,07x**).
- ✅ **Every CRUD operation beats LiteDB** on the best API — INSERT 2,7x, READ 12,1x, UPDATE 20,0x,
  DELETE 21,9x.
- ⚠️ **The generic document shape still trails SQLite on UPDATE/DELETE** (Direct 221.092/326.445 =
  **0,31x / 0,33x**; SQL path 0,25x / 0,14x) — improved over the v2.0 reading of ~0,1–0,2x by the
  in-place UPDATE/DELETE work, but not closed. On the **fair-PK shape**, where that work is the design
  target, the default posture reads UPDATE 398.709 (0,53x) and DELETE 509.941 (0,47x) with INSERT
  1,17x and READ 1,13x ahead — the fair-PK table and the encryption posture are in
  [`docs/manual/performance.md`](../manual/performance.md) §7.1 and
  [`docs/benchmarks/default-config-pk.md`](default-config-pk.md).
- ⚠️ **The SQL path pays for the generic planner** — same engine, same table: Direct is 1,29x faster
  on INSERT, 1,82x on READ, 1,25x on UPDATE and 2,44x on DELETE. If a hot path is SQL, that is the
  cost of the parse/resolve layer, measured rather than inferred.

---


## ⚡ v2.0.0 Update (historical, 2026-08-28)

The v2.0 performance-first release **closed the benchmark gap**. Same harness, same schema,
same machine, same protocol — two-run range (`comparative_20260828_*.json`):

| Database | INSERT ops/s | READ ops/s | UPDATE ops/s | DELETE ops/s |
|---|---:|---:|---:|---:|
| **SharpCoreDB v2.0 (Direct)** | 105–110K | **121–126K** 🥇 | 56–59K | 78–142K |
| **SharpCoreDB v2.0 (StructRow)** | 122–133K | 70–100K | — | — |
| **SharpCoreDB v2.0 (SQL)** | 91–107K | 51–59K | 41–42K | 30K |
| **SQLite** | 145–150K 🥇 | 87–97K | 241–296K 🥇 | 320–367K 🥇 |
| **LiteDB** | 66–77K | 14–16K | 10–11K | 13–14K |

**Headline takeaways:**

- ✅ **READ (Direct/StructRow) now beats SQLite** — 121–126K vs 87–97K (Direct). The v1.9
  gap was **16x slower**; v2.0 SQL-path reads are ~51–59K (was 6K).
- ✅ **Every CRUD operation beats LiteDB** — reads ~5–8x, updates ~5x, deletes ~2–10x.
- ✅ **INSERT remains SQLite-competitive** (0.6–0.9x, within 15–20%).
- ⚠️ **Single-row UPDATE/DELETE still behind SQLite** (~0.1–0.2x) — SQLite's fixed-length C
  record format writes in place; SharpCoreDB row stores still append-on-update. This was the top v2.1
  priority, and the v2.1.0 section at the top of this file records what shipped and where the ratio
  stands today (fair-PK default posture UPDATE 0,53x / DELETE 0,47x).
- ✅ **Columnar SIMD analytics remain in a class of their own** — `GROUP BY` SUM over 10M rows
  in ~2 ms vs ~1,300 ms for SQLite (**~682x**).

Full analysis, the API ladder, and how to reproduce:
[`docs/manual/performance.md`](../manual/performance.md).

---

## v1.7.0 Original Report (historical)

**Date:** 2026-03-06
**SharpCoreDB Version:** 1.7.0 (.NET 10, C# 14)
**Test Machine:** Intel i7-10850H (6C/12T), 32 GB RAM, Windows 10, NVMe SSD

---

## Executive Summary

SharpCoreDB was benchmarked against four competing embedded databases across two categories:

| Category | Competitors | SharpCoreDB Result |
|---|---|---|
| **Document CRUD** | SQLite, LiteDB, BLite | 🥇 Fastest INSERT, competitive UPDATE/DELETE |
| **Vector Search** | Zvec (Alibaba, C++) | Competitive for managed .NET; Zvec faster on raw throughput |

**Key finding:** SharpCoreDB delivers the fastest batch INSERT performance of all tested databases (202K ops/sec), while SQLite remains king for point reads and updates. BLite 2.0.2 could not be benchmarked due to severe developer experience issues.

---

## Part 1: Document CRUD Benchmark

### Test Configuration

| Parameter | Value |
|---|---|
| **Inserts** | 100,000 documents (10K batches) |
| **Reads** | 10,000 point queries by name field |
| **Updates** | 10,000 row updates (batched) |
| **Deletes** | 10,000 row deletes (batched) |
| **Schema** | 5 columns: name (TEXT), email (TEXT), age (INTEGER), score (REAL), data (TEXT) |
| **Mode** | All databases: WAL mode, optimal batch settings |

### Results

| Database | Version | INSERT ops/sec | READ ops/sec | UPDATE ops/sec | DELETE ops/sec |
|---|---|---|---|---|---|
| **SharpCoreDB** | 1.7.0 | **202,222** 🥇 | 6,102 | 8,411 | 7,203 |
| **SQLite** | 10.0.3 | 167,363 | **96,724** 🥇 | **252,482** 🥇 | **378,961** 🥇 |
| **LiteDB** | 5.0.21 | 91,845 | 13,317 | 9,218 | 13,907 |
| **BLite** | 2.0.2 | ❌ DNF | ❌ DNF | ❌ DNF | ❌ DNF |

> DNF = Did Not Finish — could not successfully run benchmark (see [BLite Analysis](#blite-202--developer-experience-analysis) below)

### Time Breakdown (seconds)

| Database | INSERT (100K) | READ (10K) | UPDATE (10K) | DELETE (10K) |
|---|---|---|---|---|
| **SharpCoreDB** | 0.49s | 1.64s | 1.19s | 1.39s |
| **SQLite** | 0.60s | 0.10s | 0.04s | 0.03s |
| **LiteDB** | 1.09s | 0.75s | 1.08s | 0.72s |

### Analysis

#### SharpCoreDB — Fastest Batch Inserts

SharpCoreDB's `InsertBatch()` API achieves **202K inserts/sec**, beating SQLite by 21% and LiteDB by 120%. This is powered by:
- SQL-free direct insert path (bypasses SQL parsing entirely)
- Prepared statement caching for repeated schemas
- Batched WAL flushing (single fsync per batch instead of per-row)
- StreamingRowEncoder for zero-allocation bulk inserts

**Trade-off:** Read/Update/Delete performance is behind SQLite. SharpCoreDB's current read path (10K individual `ExecuteSQL` SELECT queries) is bottlenecked by SQL parsing overhead per query. SQLite has 20+ years of B-tree optimization and compiled C native code.

#### SQLite — The Gold Standard for Point Operations

SQLite dominates READ (97K ops/sec), UPDATE (252K ops/sec), and DELETE (379K ops/sec). This is expected — SQLite is a 20+ year C library with:
- Native compiled code (no managed runtime overhead)
- Highly optimized B-tree with page-level caching
- Prepared statement API (parameterized queries avoid reparsing)
- WAL mode with shared memory for concurrent readers

#### LiteDB — Solid .NET Document Database

LiteDB shows balanced performance across all operations. As a pure .NET BSON document database, it's a fair peer comparison to SharpCoreDB:
- INSERT: SharpCoreDB is **2.2x faster** (202K vs 92K)
- READ: LiteDB is **2.2x faster** (13K vs 6K) — LiteDB's FindById uses direct B-tree lookup
- UPDATE: Comparable (9.2K vs 8.4K)
- DELETE: LiteDB is **1.9x faster** (14K vs 7.2K)

**Overall vs LiteDB:** SharpCoreDB wins bulk inserts decisively; LiteDB wins point reads. Both are competitive on updates.

---

### BLite 2.0.2 — Developer Experience Analysis

BLite was intended as a fourth benchmark competitor. It is positioned as a "zero-allocation embedded document database" for .NET with BSON, B-tree indexing, HNSW vector search, and LINQ support. On paper, it's an impressive project.

**However, we were unable to successfully run any BLite benchmarks.** This section documents the issues encountered, because developer experience is just as important as raw performance.

#### What Went Wrong

| # | Issue | Details |
|---|---|---|
| 1 | **Source generator failure** | BLite's `DocumentDbContext` requires a compile-time source generator (`BLite.SourceGenerators`) to emit `InitializeCollections()`. The generator silently produced no output, leaving the `Docs` property `null` at runtime → `NullReferenceException`. |
| 2 | **API documentation mismatch** | The README documents `b.Set("field", value)` for `BsonDocumentBuilder`, but this method does not exist in 2.0.2. Neither do `b["field"]`, `b.Add()`, `b.Write()`, or any other setter we tried. |
| 3 | **`BsonDocument` has no parameterless constructor** | Cannot create a `new BsonDocument()` — the only path is `col.CreateDocument(fields, builder)`, but the builder API is undiscoverable (see #2). |
| 4 | **`BsonDocument` has no indexer** | The README shows `doc.GetString("field")`, `doc.GetInt32("field")`, `doc.Id` — none of these compiled against BLite.Bson 2.0.2. |
| 5 | **No IntelliSense discoverability** | With no parameterless constructors, no working extension methods, and no XML doc comments visible in the NuGet package, the API is essentially undiscoverable without source code access. |
| 6 | **Package structure confusion** | BLite is a meta-package referencing `BLite.Core`, `BLite.Bson`, and `BLite.SourceGenerators`. Adding `BLite.Core` separately alongside `BLite` caused subtle resolution issues. |

#### What We Tried

```
Attempt 1: DocumentDbContext + DocumentCollection<ObjectId, T>  → Source generator silent failure
Attempt 2: BLiteEngine + DynamicCollection + CreateDocument(fields, b => b.Set(...))  → "Set" does not exist
Attempt 3: BLiteEngine + DynamicCollection + CreateDocument(fields, b => { b["key"] = val; })  → No indexer
Attempt 4: BLiteEngine + DynamicCollection + CreateDocument(fields, b => b.Write(...))  → "Write" does not exist
Attempt 5: BLiteEngine + DynamicCollection + new BsonDocument()  → No parameterless constructor
```

#### Verdict

> **BLite may be a capable database engine, but in its 2.0.2 NuGet release, the public API for the schema-less path (`BLiteEngine` + `DynamicCollection`) is not usable without access to the source code.** The documented API does not match the shipped binary. The strongly-typed path (`DocumentDbContext`) requires a source generator that silently fails to produce output.
>
> This is a critical developer experience issue. If a senior .NET developer with AI assistance cannot write a basic Insert → Read → Update → Delete flow after 5+ attempts, the library is not ready for production adoption.

#### Fair Disclosure

- BLite is an active open-source project under development. Version 2.0.2 may have been published ahead of documentation sync.
- The source generator may work correctly in a standalone project (our test was inside a larger solution).
- Future versions may resolve these issues. We recommend re-evaluating when 3.0 ships.
- BLite's feature set (BSON, HNSW, LINQ, zero-allocation) is ambitious and technically interesting.

---

## Part 2: Vector Search Benchmark

### SharpCoreDB HNSW vs Zvec (Alibaba)

Full details: [SHARPCOREDB_VS_ZVEC_COMPARISON.md](SHARPCOREDB_VS_ZVEC_COMPARISON.md)

#### Index Build (128-dimensional vectors)

| Dataset | SharpCoreDB | Zvec (estimated) |
|---|---|---|
| 1K vectors | 2,934 vec/sec | — |
| 10K vectors | 1,676 vec/sec | — |
| 100K vectors | 573 vec/sec | ~10,000+ vec/sec |

#### Search Latency (100K index, K=10)

| Metric | SharpCoreDB | Zvec |
|---|---|---|
| p50 | 0.530ms | <0.5ms (est.) |
| p95 | 0.758ms | — |
| p99 | 0.964ms | — |

#### Search Throughput (100K index, K=10, 10s)

| Threads | SharpCoreDB QPS | Zvec QPS |
|---|---|---|
| 1 thread | 1,815 | — |
| 8 threads | 9,231 | 15,000+ |

#### Key Differentiator: Adaptive SIMD

SharpCoreDB automatically uses the best SIMD instruction set available on the host CPU:

| SIMD Tier | Width | SharpCoreDB | Zvec |
|---|---|---|---|
| AVX-512 | 512-bit (16 floats) | ✅ Auto-detected | ✅ Hard requirement |
| AVX2+FMA | 256-bit (8 floats) | ✅ Auto-detected | ❌ Crashes (`Illegal instruction`) |
| SSE2 | 128-bit (4 floats) | ✅ Auto-detected | ❌ |
| ARM NEON | 128-bit (4 floats) | ✅ Auto-detected | ❌ |
| Scalar | 32-bit | ✅ Fallback | ❌ |

> **Zvec crashed with `Illegal instruction (core dumped)` on our test CPU** (i7-10850H, AVX2) because it hard-requires AVX-512. SharpCoreDB's single binary runs on any CPU and adapts automatically.

> **AVX-512 hardware results (2026-09-01):** measured on a real AVX-512 machine — the AVX-512 tier
> (`EuclidSq`, `Normalize`, `Cosine`, `Dot`, `Hamming`, dims 64–1024) reaches **2–26× over scalar** and
> **up to 2.7× over AVX2** for memory-bound kernels, with adaptive fallback confirmed. Full 6-run report:
> [`AVX512_2026-09-01.md`](AVX512_2026-09-01.md).

---

## Part 3: Overall Comparison Matrix

### CRUD Databases

| Feature | SharpCoreDB | SQLite | LiteDB | BLite |
|---|---|---|---|---|
| **Type** | SQL + Document + Vector | SQL | Document (BSON) | Document (BSON) |
| **Language** | C# (.NET 10) | C (native) | C# (.NET Standard) | C# (.NET 10) |
| **Best at** | Batch INSERT | Point R/U/D | Balanced CRUD | Unknown (untestable) |
| **INSERT 100K** | **202K ops/sec** 🥇 | 167K ops/sec | 92K ops/sec | ❌ |
| **READ 10K** | 6K ops/sec | **97K ops/sec** 🥇 | 13K ops/sec | ❌ |
| **SQL Support** | ✅ Full | ✅ Full | ❌ | ❌ |
| **Vector Search** | ✅ HNSW | ❌ | ❌ | ✅ HNSW |
| **Encryption** | ✅ Built-in | ❌ (extension) | ❌ | ❌ |
| **API Usability** | ✅ Simple | ✅ Standard | ✅ Good | ❌ Undiscoverable |
| **NuGet Package** | ✅ | ✅ | ✅ | ⚠️ Issues |
| **Documentation** | ✅ | ✅ Extensive | ✅ Good | ⚠️ Mismatches |

### Vector Databases

| Feature | SharpCoreDB | Zvec (Alibaba) |
|---|---|---|
| **Type** | Full database + vector | Vector-only |
| **Language** | C# (.NET 10) | C++ |
| **Platform** | Windows + Linux + macOS + ARM | Linux only (AVX-512 only) |
| **QPS (8 threads)** | 9,231 | 15,000+ |
| **Sub-ms latency** | ✅ (p50 = 0.53ms) | ✅ |
| **SQL + Vector** | ✅ Hybrid queries | ❌ |
| **Adaptive SIMD** | ✅ (any CPU) | ❌ (crashes without AVX-512) |
| **Single binary** | ✅ | ❌ |
| **.NET native** | ✅ | ❌ (Python/C++ bridge) |

---

## Conclusions

> ⚡ **These conclusions reflect the original v1.7.0 measurement.** Read the updated
> [v2.0.0 Update](#-v200-update-final-2026-08-28) at the top of this report first — since v2.0,
> SharpCoreDB **beats SQLite on point reads** and **beats LiteDB on every CRUD operation**.

### When to Use SharpCoreDB (as of v2.0)

- **Point-read-heavy workloads** — the Direct/StructRow API beats SQLite (121–126K vs 87–97K ops/s)
- **Bulk data ingestion** — batch INSERT is SQLite-competitive (0.6–0.9x) and 1.3–1.9x faster than LiteDB
- **SIMD columnar analytics** — `GROUP BY` SUM over 10M rows in ~2 ms (**~682x faster than SQLite**)
- **Hybrid workloads** — SQL + vector search + encryption in a single embedded database
- **Cross-platform .NET** — Windows, Linux, macOS, ARM with adaptive SIMD
- **Simplicity** — one NuGet package, no native dependencies, no external processes

### When to Use SQLite (as of v2.0)

- **Update/Delete-heavy** — individual row UPDATE/DELETE is still ~5–7x faster in SQLite
  (fixed-length in-place C records; SharpCoreDB row stores append-on-update — top v2.1 priority)
- **Mature ecosystem** — 20+ years of production use, tooling, and documentation
- **Maximum raw INSERT** — SQLite's C bulk path edges out by ~10–20%

### When to Use LiteDB

- **Balanced .NET document database** — good all-around performance
- **Schema-less BSON** — when you need MongoDB-like document storage embedded in .NET
- **Simple API** — well-documented, easy to pick up

> Note: as of v2.0, SharpCoreDB beats LiteDB on **every** CRUD axis (reads ~5–8x, updates ~5x,
> deletes ~2–10x) while adding SQL, encryption, vector search, and analytics.

### When NOT to Use BLite (as of 2.0.2)

- **Production use** — public API is not usable from NuGet without source code access
- **Quick prototyping** — documented API does not match shipped binary
- **Any project that values time-to-first-query** — basic CRUD required 5+ failed attempts


---

## Methodology & Reproducibility

### Test Harness

All benchmarks used the same test structure:
1. Create database in temp directory
2. INSERT N documents with identical schema across all databases
3. READ M documents by field match
4. UPDATE M documents
5. DELETE M documents
6. Measure wall-clock time per operation
7. Clean up temp files

### Fairness

| Aspect | Approach |
|---|---|
| **Same schema** | All databases used the same 5-column document structure |
| **Same data** | Identical test data generated for all databases |
| **Optimal API** | Each database used its recommended batch/bulk API |
| **WAL mode** | SQLite: `PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL` |
| **Warm start** | All measurements exclude database creation time |
| **No indexing** | No secondary indexes — tests raw storage engine performance |

### Source Code

- Comparative benchmark: `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/`
- Zvec benchmark: `tests/benchmarks/zvec_python/` and `tests/benchmarks/QuickZvecTest/`
- Raw results: `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/`

---

*Report generated 2026-03-06 by SharpCoreDB Benchmark Suite v1.7.0*  
*All tests run on: .NET 10.0.3, Intel i7-10850H, 32GB RAM, NVMe SSD, Windows 10*
