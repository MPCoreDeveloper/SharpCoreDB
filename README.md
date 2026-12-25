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
dotnet add package SharpCoreDB --version 2.3.20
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
- Indexes: B-tree, hash, unique, vector
- Schema metadata: `sqlite_master`, `sqlite_schema`, `PRAGMA table_info`/`index_list`/`foreign_key_list`, `information_schema`
- Adjustable SQL dialect profiles: Native, SQLite strict, PostgreSQL, T-SQL
- Parameterized queries and prepared/batched execution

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

**v2.3.20 (2026-12-25)** — the .NET 11 / C# 15 line on `master`.

A patch on top of the concurrent-writers release:

- **Multi-writer from the ADO.NET provider** — `ConcurrencyMode` is a connection-string option (`SingleWriter` default, `MultiWriter`), carried into `DatabaseConfig`; the connection pools key it, so a single-writer and a multi-writer handle of one path never share an instance. A `.scdb` path opened as `MultiWriter` is refused with `NotSupportedException` (issue #917).
- **A multi-writer database records its layout** — `mvcc.layout` is written beside the store, and a single-writer open of a multi-writer directory is refused with an `InvalidOperationException` naming `ConcurrencyMode.MultiWriter` instead of reporting an empty database (requirement R-CW, phase 4 readiness).
- **Single-file flush race** — a write queued while a flush is in its tail is persisted by that flush: the pending flag is raised after the enqueue, and a flush clears it only when the queue is empty and the registry holds nothing dirty, re-draining anything that arrived meanwhile. Pinned in a fixed order by `SingleFileWriteQueueFlushTests` (issue #921).

See [`docs/CHANGELOG.md`](docs/CHANGELOG.md) for the full record and [`ROADMAP.md`](ROADMAP.md) for direction. The previous release, **v2.3.18 (2026-12-25)**, was the concurrent-writers release (requirement R-CW, issue #917) with the PostgreSQL-wire feature pass, temporal and queue fixes.

The v2.0 line remains parked on the `release/v2.0` branch for net10.0 consumers.

## Documentation

- [`docs/README.md`](docs/README.md) — documentation map
- [`docs/INDEX.md`](docs/INDEX.md) — canonical index
- [`docs/manual/README.md`](docs/manual/README.md) — SQL and feature manual
- [`docs/manual/query.md`](docs/manual/query.md) — query language reference
- [`CONFORMANCE.md`](CONFORMANCE.md) — declared ANSI SQL conformance profile
- [`docs/SCDMS.md`](docs/SCDMS.md) — viewer/studio relationship

## License

MIT. See [LICENSE](LICENSE).
