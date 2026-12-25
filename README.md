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
dotnet add package SharpCoreDB --version 2.3.18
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

**v2.3.18 (2026-12-25)** — the .NET 11 / C# 15 line on `master`.

The **concurrent-writers** release (requirement R-CW, issue #917) plus a PostgreSQL-wire feature pass:

- **Multi-writer databases** — `ConcurrencyMode.MultiWriter` puts a database's tables on an MVCC store: commit-LSN snapshots, append-only row versions with per-row first-committer-wins conflicts, a crash-safe log that is its own WAL, durable `DROP TABLE`, secondary indexes, one shared `WHERE` evaluator for both layouts, and the server hosting that layout (a session's transaction is its own handle on the store, a write conflict answers retryable `40001`).
- **Row locks over the wire** — `SELECT … FOR UPDATE [NOWAIT | SKIP LOCKED]` locks rows, not the database; a write statement's `IN (SELECT … FOR UPDATE SKIP LOCKED)` (literal or bound `LIMIT $n`) and a `WITH` CTE body carrying the clause claim the rows they chose, so queue workers skip each other's rows instead of colliding.
- **PostgreSQL wire** — advisory locks (`pg_advisory_xact_lock`/`pg_advisory_lock`, the shared variants, `pg_advisory_unlock_all()`, `hashtext`/`hashtextextended` keys), `LISTEN`/`NOTIFY` with transactional delivery, row-level security through `CREATE POLICY`/`DROP POLICY`, a `NoticeResponse` when a row-locking clause is dropped, and the kill -9 durability suite (#912–#916, #920). A closed connection now gives its session back, and a tenant at its session quota is refused with `53300` (#925).
- **EF Core** — `DateTime` UTC instants, `DateTimeOffset`, `DateOnly`, `TimeOnly` and `TimeSpan` round-trip, plain and nullable (#922, #924); two live `DbContext`s on one file share the process-wide engine pool (#918).
- **Queue-safe writes** — a `WITH … UPDATE … RETURNING` answers its rows instead of breaking the connection, and `SELECT CHANGES()` / `ExecuteNonQuery()` report the connection's own last statement on any thread (#923).
- **Single-file storage** — `DROP TABLE` takes the table's blocks with it, so a table created again under the same name starts empty (#919).

See [`docs/CHANGELOG.md`](docs/CHANGELOG.md) for the full record and [`ROADMAP.md`](ROADMAP.md) for direction. The previous release, **v2.3.17 (2026-12-24)**, was the schema and metadata contract (issue #874) with the PostgreSQL-wire catalog pass and the single-file durability fixes.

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
