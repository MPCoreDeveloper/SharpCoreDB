# SharpCoreDB

**Encrypted, single-file SQL database for .NET — AES-256-GCM at rest, without native SQLCipher binaries.**

SharpCoreDB is an embedded SQL database for .NET 11 / C# 15. It keeps an SQLite-like single-file workflow, protects data with page-level AES-256-GCM encryption in managed code, and also ships the providers and server components needed when an application grows beyond one process.

[![NuGet](https://img.shields.io/nuget/v/SharpCoreDB)](https://www.nuget.org/packages/SharpCoreDB)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](https://opensource.org/licenses/MIT)
[![.NET 11](https://img.shields.io/badge/.NET-11-blue)](https://dotnet.microsoft.com/download)
[![SonarCloud Quality Gate](https://img.shields.io/sonar/quality_gate/MPCoreDeveloper_SharpCoreDB?server=https%3A%2F%2Fsonarcloud.io)](https://sonarcloud.io/dashboard?id=MPCoreDeveloper_SharpCoreDB)

## Why SharpCoreDB

SQLite is an excellent default until you need encryption without shipping platform-specific SQLCipher binaries, or until one file has to serve both embedded and networked workloads. SharpCoreDB focuses on that gap:

- **One encrypted database file** (`.scdb`) with AES-256-GCM and ACID transactions.
- **No native SQLCipher dependency** — the encryption and storage layers are managed .NET code.
- **SQLite-compatible SQL surface** with parameterized queries, joins, views, CTEs, `RETURNING`, `ON CONFLICT`, and schema introspection.
- **Both embedded and server modes** on the same engine, with optional ADO.NET, EF Core, linq2db, Dapper, gRPC, and PostgreSQL-wire endpoints.
- **Deterministic durability tests** covering reopen round-trips, encryption modes, WAL, single-file storage, and crash/restart paths.

If you mainly need unencrypted SQLite on a single process, SQLite remains the smaller choice. SharpCoreDB is for teams that want encryption and a clear path to a networked/server deployment without changing the data model.

**Server mode, in one sentence:** `SharpCoreDB.Server` hosts one or more databases for .NET applications that have outgrown a single process — a few services, modest write concurrency — with TLS, RBAC, tenants, backups and metrics around them. Writes serialize per database (each hosted database has its own transaction gate), so it is not a drop-in for concurrent-write PostgreSQL workloads; see [ROADMAP.md](ROADMAP.md#server-mode-scope-and-direction) for the scope and [discussion #907](https://github.com/MPCoreDeveloper/SharpCoreDB/discussions/907) for the reasoning.

## Quick start

```bash
dotnet add package SharpCoreDB --version 2.3.24
```

```csharp
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.Interfaces;

var services = new ServiceCollection();
services.AddSharpCoreDB();
var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();

using var db = factory.Create("app.scdb", "change-me");

db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
db.ExecuteSQL("INSERT INTO notes VALUES (1, 'encrypted at rest')");

var rows = db.ExecuteQuery("SELECT id, body FROM notes WHERE id = 1");
```

The same API works with the directory storage layout when you pass a directory path instead of a `.scdb` file.

## 45-second demo

A visual walkthrough of the single-file encryption story:

1. Start the SharpCoreDB viewer from [SCDMS](https://github.com/MPCoreDeveloper/SCDMS) (`docs/SCDMS.md` in this repository).
2. Open an encrypted `.scdb` file, run `SELECT * FROM notes`, and show the rows.
3. Close the database, then open the raw `.scdb` file in a text/hex editor. The header and pages are ciphertext, not readable table rows.

That sequence is intentionally short and reproducible: queryable through SharpCoreDB, unreadable as a raw file on disk.

## Reproducible benchmarks

Benchmarks are only useful when another person can rerun them. The comparative harness, dataset generation, hardware capture, and methodology live in the repository:

- [`tests/benchmarks/README.md`](tests/benchmarks/README.md) — run harness, configuration, and result layout.
- [`docs/performance/`](docs/performance/) — benchmark reports and methodology.
- [`docs/benchmarks/`](docs/benchmarks/) — methodology and interpretation notes.

For a fair comparison, record:

- CPU, RAM, OS, .NET runtime, and storage type;
- dataset size and key distribution;
- durability/fsync settings and transaction mode;
- encryption parity (SharpCoreDB encrypted vs SQLCipher encrypted, not encrypted vs plain SQLite).

Published numbers in `docs/performance` describe the exact hardware and configuration used there. Re-run the harness on your own hardware before making a deployment decision.

## Core capabilities

- Single-file (`.scdb`) and directory storage layouts
- AES-256-GCM encryption, key management, and read-only/open modes
- ACID transactions, WAL, savepoints, and reopen persistence checks
- SQL: joins, subqueries, CTEs, window functions, set operations, views, triggers, generated columns, `RETURNING`, `ON CONFLICT`
- Indexes: B-tree, hash, unique, and vector indexes (`FLAT` exact, `HNSW`, and a **DiskANN / Vamana graph**)
- Schema metadata: `sqlite_master`, `sqlite_schema`, `PRAGMA table_info`/`index_list`/`foreign_key_list`, `information_schema`
- Adjustable SQL dialect profiles: Native, SQLite strict, PostgreSQL, T-SQL
- Parameterized queries and prepared/batched execution

## AI-ready search, in the same file

Embeddings, vector search, keyword search and GraphRAG do not have to mean a second database. The same encrypted `.scdb`
file answers all of it, and the graph is C# — no native library, no sidecar service:

- **Three vector engines** — `FLAT` (exact, the oracle everything is measured against), `HNSW`, and **`DISKANN`**, a real
  Vamana graph: robust prune with α = 1.2, greedy beam search, incremental insert without a rebuild, tombstones with
  compaction, and a sealed graph artifact (`ToGraphBytes`/`FromGraphBytes`). Measured at 100,000 × 128-dim vectors:
  **7.0× over the exact scan at 80.6% recall@10**, or **22.5× at 73.0%** with one extra build pass — 184 bytes allocated
  per query.
  → [`docs/Vectors/DISKANN.md`](docs/Vectors/DISKANN.md)
- **Hybrid retrieval** — BM25 (the engine's own tokenizer, stemmer and stop words) fused with the vector leg **by rank**
  (reciprocal-rank fusion, because a BM25 score and a cosine distance share no scale).
  → [`src/SharpCoreDB.HybridSearch`](src/SharpCoreDB.HybridSearch)
- **GraphRAG** — graph traversal, community detection, centrality, heuristics and RAG ranking over the same tables.
  → [`docs/graphrag/README.md`](docs/graphrag/README.md)
- **Content-verified index artifacts** — a logical `idx2-…` version identity, a canonical `artifact_id`, per-component
  SHA-256, probes, and an open path that refuses a tampered artifact instead of serving it.
  → [`docs/Vectors/README.md`](docs/Vectors/README.md)

```sql
CREATE TABLE docs (id INTEGER PRIMARY KEY, embedding VECTOR(1536));
CREATE VECTOR INDEX vx ON docs(embedding) USING DISKANN;
SELECT id FROM docs ORDER BY vec_distance_l2(embedding, '[...]') LIMIT 10;
```

SQL knobs (`USING DISKANN (max_neighbors = 64, …)`), restart persistence without a rebuild, filtered queries answered
from the graph when the predicate is a key set, and GraphRAG reading the index all landed since. The engine identity
(`diskann`, `1.0.0-csharp-vamana`, `vector.diskann.v1`) is pinned by `DiskAnnContractTests`. The graph is in memory
today — no memory-mapped adjacency and no product quantization on the search path; the remaining DiskANN work
(quantization, the on-disk decision, gated on a 1M-vector measurement) is tracked openly in epic
[#968](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/968).

## Optional extensions

The core package stays focused on storage and SQL. Everything else is opt-in:

| Area | Packages |
|---|---|
| Data access | `SharpCoreDB.Data.Provider`, `SharpCoreDB.EntityFrameworkCore`, `SharpCoreDB.Extensions`, Functional adapters |
| Server and clients | `SharpCoreDB.Server`, `SharpCoreDB.Server.Core`, `SharpCoreDB.Server.Protocol`, `SharpCoreDB.Client` |
| Analytics and search | `SharpCoreDB.Analytics`, `SharpCoreDB.Search`, `SharpCoreDB.VectorSearch`, `SharpCoreDB.HybridSearch` |
| Graph and GraphRAG | `SharpCoreDB.Graph`, `SharpCoreDB.Graph.Advanced` |
| Architecture modules | `SharpCoreDB.CQRS`, `SharpCoreDB.EventSourcing`, `SharpCoreDB.Projections`, `SharpCoreDB.Distributed` |
| Integrations | `SharpCoreDB.Identity`, `SharpCoreDB.Provider.Sync`, `SharpCoreDB.Provider.YesSql`, `SharpCoreDB.Serilog.Sinks`, `SharpCoreDB.Aspire.Hosting` |

Each package has its own `README.md` and `NuGet.README.md` under `src/`.

## Current release

**v2.3.24 (2027-01-02)** — the .NET 11 / C# 15 line on `master`.

A reliability and feature release:

- **Crash durability fixes (p1)** — single-file `FullSync` statements are now durable flush points (#1287) and directory metadata is written through an atomic temporary-file replace, so a process kill can no longer leave `meta.dat` empty (#1289); both fixes were confirmed by the reporter across kill matrices.
- **Change notifications and event streaming** — an opt-in, off-by-default server change feed with gRPC, WebSocket and PostgreSQL-wire subscriptions, resume tokens and `scdb_changes_<table>` NOTIFY channels (#1230–#1243), TLS-only cross-node fan-out (#1244–#1249), and the EventSourcing/CQRS/Projections change-feed bridge with persistent checkpoints and projection rebuild (#1250–#1254).
- **Storage and maintenance** — opt-in DELETE slot reuse (`DatabaseConfig.EnableSlotReuse`, 11.23x/11.57x churn throughput, zero file growth; #1260–#1264), optional automatic maintenance with guarded full/incremental VACUUM and adaptive index maintenance plans (#1267–#1272), and a parser/hash-join/correlated-subquery pass so catalog reads of many tables no longer time out.
- **SIMD kernels** — quantized int8/uint8 dot-product kernels for AVX-VNNI, AVX-512 VNNI and ARM64 SVE2 `SDOT`/`UDOT`, plus an SVE2/NEON binary Hamming kernel (#1255).
- **SQL details** — chaos/differential SQLite fixes (#1274–#1280, #1285–#1286) and single-file concurrent flush integrity.

See [`docs/CHANGELOG.md`](docs/CHANGELOG.md) for the full record and [`ROADMAP.md`](ROADMAP.md) for direction. The previous release, **v2.3.23 (2027-01-01)**, was an issue-care, reliability and documentation release fixing #1181–#1184 and #1186–#1222 and auditing the documentation.

The v2.0 line remains parked on the `release/v2.0` branch for net10.0 consumers.

## Documentation

- [`docs/README.md`](docs/README.md) — documentation map
- [`docs/INDEX.md`](docs/INDEX.md) — canonical index
- [`docs/manual/README.md`](docs/manual/README.md) — SQL and feature manual
- [`docs/manual/query.md`](docs/manual/query.md) — query language reference
- [`docs/cqrs/EVENT_SOURCING_CQRS_GUIDE.md`](docs/cqrs/EVENT_SOURCING_CQRS_GUIDE.md) — event sourcing, CQRS, snapshots, projections and outbox worked examples
- [`docs/functional/FUNCTIONAL_GUIDE.md`](docs/functional/FUNCTIONAL_GUIDE.md) — `SharpCoreDB.Functional` guide and runnable example
- [`CONFORMANCE.md`](CONFORMANCE.md) — declared ANSI SQL conformance profile
- [`docs/SCDMS.md`](docs/SCDMS.md) — viewer/studio relationship

## License

MIT. See [LICENSE](LICENSE).
