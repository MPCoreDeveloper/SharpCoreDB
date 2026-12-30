# SharpCoreDB Documentation

This folder contains the maintained documentation set for SharpCoreDB (`v2.3.22`).

## Start Here

- `manual/README.md` — **Manual index** — the full feature manual with an index of every capability
- `manual/performance.md` — **Performance Guide** — when SharpCoreDB is fastest, with current v2.3.22 provisional fair-PK numbers (§7.1/§7.14) and code examples
- `INDEX.md` - Canonical documentation index.
- `FEATURE_MATRIX.md` - Consolidated feature coverage by package.
- `../CONFORMANCE.md` - Declared ANSI SQL conformance profile (Core areas + optional packages, gated by `ConformanceProfileTests`).
- `PROJECT_STATUS.md` - Current project status and upcoming roadmap TODOs.
- `CHANGELOG.md` - Release notes and notable behavior changes.
- `../README.md` - Product overview and quick start.

## Maintained documentation areas

- `server/` - Server operation, security, APIs, and protocols.
- `manual/query.md` - SQL dialect, aggregates, joins, subqueries, set operations (there is no separate `sql/` folder).
- `storage/` - SQL support matrix (`SINGLE_FILE_SQL_LIMITATIONS.md`) and storage-mode guidance.
- `scdb/` - Storage engine and SCDB guidance.
- `serialization/` - Binary format and serialization internals.
- `analytics/` - Analytics capabilities and usage.
- `Vectors/` - Vector search and semantic retrieval (`Vectors/DISKANN.md` is the DiskANN landing page).
- `graphrag/` - GraphRAG and advanced graph workflows.
- `promo/` - Launch and social copy with its rendered images (`promo/linkedin/`).
- `distributed/` - Distributed architecture components.
- `sync/` - Dotmim.Sync provider usage.
- `migration/` - Migration and interoperability guides.
- `cqrs/` - CQRS, event sourcing worked examples, and external-API/outbox transaction patterns (`cqrs/EVENT_SOURCING_CQRS_GUIDE.md`, `cqrs/EXTERNAL_API_TRANSACTIONS.md`).
- `functional/` - `SharpCoreDB.Functional` practical guide with Option/Fin/Seq and Functional SQL examples.

## Current package entry points

- Core: `../src/SharpCoreDB/README.md`, `../src/SharpCoreDB/NuGet.README.md`
- Data access: `../src/SharpCoreDB.Data.Provider/README.md`, `../src/SharpCoreDB.EntityFrameworkCore/README.md`, `../src/SharpCoreDB.EntityFrameworkCore/USAGE.md`, `../src/SharpCoreDB.Extensions/README.md`
- Analytics and search: `../src/SharpCoreDB.Analytics/README.md`, `../src/SharpCoreDB.VectorSearch/README.md`, `../src/SharpCoreDB.Graph/README.md`, `../src/SharpCoreDB.Graph.Advanced/README.md`
- Server and clients: `../src/SharpCoreDB.Server/README.md`, `../src/SharpCoreDB.Client/README.md`
- Optional architecture modules: `../src/SharpCoreDB.EventSourcing/README.md`, `../src/SharpCoreDB.Projections/README.md`, `../src/SharpCoreDB.CQRS/README.md`; guides in `cqrs/`
- Optional functional adapters: `../src/SharpCoreDB.Functional/README.md`, `../src/SharpCoreDB.Functional.Dapper/README.md`, `../src/SharpCoreDB.Functional.EntityFrameworkCore/README.md`; guide in `functional/FUNCTIONAL_GUIDE.md` and runnable demo in `../Examples/Functional/OrderManagement.FunctionalDemo/`
- Additional integrations: `../src/SharpCoreDB.Identity/README.md`, `../src/SharpCoreDB.Serilog.Sinks/README.md`, `../src/SharpCoreDB.Provider.Sync/README.md`

## SQL extension docs

- `graphrag/GRAPH_RAG_SINGLE_SQL.md` - Single-statement GraphRAG SQL syntax and DI integration.

## Migration and compatibility docs

- `migration/README.md` - FluentMigrator and migration scenarios overview.
- `storage/SINGLE_FILE_SQL_LIMITATIONS.md` - Single-file SQL support matrix and parser behavior details.

## Cleanup policy

Obsolete phase-status, kickoff, duplicate, and superseded planning docs are removed during maintenance. Historical snapshots are not canonical product docs unless they are explicitly linked from `INDEX.md`.

