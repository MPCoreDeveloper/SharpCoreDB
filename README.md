<div align="center">
  <img src="https://raw.githubusercontent.com/MPCoreDeveloper/SharpCoreDB/master/SharpCoreDB.jpg" alt="SharpCoreDB Logo" width="180"/>

# SharpCoreDB

**High-Performance Encrypted Database for .NET 11**  
**Embedded engine + production gRPC server in one ecosystem**

[![GitHub stars](https://img.shields.io/github/stars/MPCoreDeveloper/SharpCoreDB?style=for-the-badge)](https://github.com/MPCoreDeveloper/SharpCoreDB/stargazers)
[![NuGet](https://img.shields.io/nuget/v/SharpCoreDB?style=for-the-badge)](https://www.nuget.org/packages/SharpCoreDB)
[![NuGet downloads](https://img.shields.io/nuget/dt/SharpCoreDB?style=for-the-badge)](https://www.nuget.org/packages/SharpCoreDB)
[![.NET 11](https://img.shields.io/badge/.NET-11-blue?style=for-the-badge)](https://dotnet.microsoft.com/download)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow?style=for-the-badge)](https://opensource.org/licenses/MIT)
[![Platforms](https://img.shields.io/badge/Platforms-Windows%20%7C%20Linux%20%7C%20macOS-informational?style=for-the-badge)](#)
[![Roadmap](https://img.shields.io/badge/Roadmap-View%20Plan-blueviolet?style=for-the-badge)](./ROADMAP.md)
[![SonarCloud Quality Gate](https://img.shields.io/sonar/quality_gate/MPCoreDeveloper_SharpCoreDB?server=https%3A%2F%2Fsonarcloud.io&style=for-the-badge&logo=sonarcloud)](https://sonarcloud.io/dashboard?id=MPCoreDeveloper_SharpCoreDB)
</div>

---

SharpCoreDB is for .NET teams that want **SQLite-like simplicity**, **enterprise-grade security**, and **server-scale capabilities** without leaving the .NET ecosystem.

Use it when you need:
- Fast embedded storage with **AES-256-GCM encryption** and ACID guarantees
- A secure network database via **gRPC (HTTP/2 + HTTP/3)**
- Built-in **vector search**, **advanced analytics**, and **GraphRAG/graph algorithms**
- A production-focused stack validated by the core suite (**5 551 / 0 failed / 0 errors / 1 skipped**) and the
  server integration suite — including the write-path regression gate and the reopen round-trip matrix

> **Current release: v2.3.15 (2026-12-18) — the .NET 11 / C# 15 line, on `master`.** A **milestone release:
> SharpCoreDB is ahead of SQLite on all four CRUD axes of the fair-PK `--pk-default` chart arm for the first
> time** — quiet box, 2×24-rep, 48 pooled reps: INSERT **1.090x** (42/48, p < 0.0001), READ **1.495x** (43/48,
> p < 0.0001), UPDATE **1.451x** (38/48, p = 0.0001), DELETE 1.197x (25/48, p = 0.89 — ahead on the point
> estimate, not yet significant). The append-only **record read cache** (`Storage.RecordReadCache.cs`) serves a
> point-read record from a cached table-file page instead of one `RandomAccess.Read` per row,
> generation-invalidated on every mutation, pooled page buffers, writable handles only,
> `SHARPCOREDB_RECORD_READ_CACHE=0` dial; the INSERT regression it first caused
> (`ConcurrentDictionary.IsEmpty` taking every lock on the buffered per-record append path) was root-caused and
> fixed with one `volatile bool` guard. Ahead on every axis was never the goal and was not expected to be
> reachable — it is a bonus on top of the parity campaign. Validated against the published 2.3.14 API on every
> pack.
> Full notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.15]` ·
> chart: [`docs/performance/sharpcoredb-pk-default-prev-vs-curr-2026-12-18.png`](docs/performance/sharpcoredb-pk-default-prev-vs-curr-2026-12-18.png) ·
> studio contract: [`docs/SCDMS.md`](docs/SCDMS.md).
>
> **What changed between the 2.3.x versions** (per-version detail in
> [`docs/CHANGELOG.md`](docs/CHANGELOG.md) and the release history in [`ROADMAP.md`](ROADMAP.md)):
>
> - **2.3.15 (2026-12-18) — milestone: ahead of SQLite on all four CRUD axes.** The append-only record read
>   cache (`Storage.RecordReadCache.cs`: cached table-file pages, generation-invalidated on every mutation,
>   ciphertext pages, pooled buffers, writable handles only) answers point reads from a cached page instead of
>   one pread per record, and the INSERT regression it first caused (`ConcurrentDictionary.IsEmpty` taking
>   every lock on the buffered per-record append path) was fixed with a single `volatile` guard. On the quiet
>   box (2×24-rep `--pk-default`, 48 pooled reps): INSERT 1.090x, READ 1.495x, UPDATE 1.451x, DELETE 1.197x
>   — the first release ahead of SQLite on every CRUD cell of the chart arm.
> - **2.3.14 (2026-12-18) — fair-PK CRUD parity and a DROP TABLE handle fix.** DELETE without a payload decrypt,
>   one-lock contiguous UPDATE commit, PK point-lookup READ fast path (single pread, header-probe memo, no
>   per-read closure), uniform-slot tombstone commit, the literal-SQL UPDATE classifier's span fast paths, the
>   `DatabaseProbe` JSON prefix fix (#768), and the fair SQLite INSERT/READ harness arms.
> - **2.3.13 (2026-12-17) — performance, SQLite compatibility and security.** The two published advisories are
>   closed, the strict parser refuses what it cannot read, PostgreSQL transactions and Npgsql parity land, the tool
>   surface (#676) and both-layout process lock (#675) are in, and INSERT/READ/parser allocations are trimmed.
> - **2.3.12 (2026-12-12) — the password-rotation fix and the security sinks.** `DisposeAsync` releases a directory
>   database completely (issue #663), so the folder swap behind `DatabaseFactory.ChangePassword` works in the process
>   that opened the database; the four SonarCloud vulnerabilities are fixed at the sink — no path-existence probe, no
>   directory enumeration.
> - **2.3.11 (2026-12-11) — catalog completeness and backup parity.** Procedures in the metadata contract (both
>   layouts, both SQL views, gRPC + REST + ADO.NET), `DatabaseFactory.CreateBackup` with `LogicalCopy`/`Snapshot`, and
>   typed backup operations in `SharpCoreDB.Client`.
> - **2.3.10 (2026-12-10) — log hygiene.** `ExecuteQuery` reports whether a result set carries data, never what it holds;
>   the first row's column value no longer reaches the batch log (CodeQL alerts 156 / 157).
> - **2.3.9 (2026-12-10) — catalog persistence, vector-index artifacts, honest projections.** CHECK constraints, views,
>   stored procedures and index definitions persist; the built HNSW index is serialized with a fingerprint of the vector
>   column, restored on open and discarded when the vectors moved; logical migration + in-place password change;
>   single-file `UNIQUE` enforcement, user store and vector optimizer; newest-stable/never-vulnerable dependency policy; and
>   four silent zero-row join defects fixed (empty joined side, join after a derived table, chained `FULL`/`LEFT OUTER`,
>   `ON` literals) with the unknown-column rule tightened to qualified names.
> - **2.3.7 (2026-12-09) — hardening and studio parity.** Tenant scope, authorization, login lockout, request
>   limits, log hygiene; `WHERE`/`COUNT(*)`/`VACUUM`/empty-result-set fixes; the `.scdb` header crash fix;
>   full/incremental/differential backups, the Operate surface, `EXPLAIN` and per-session transactions.
> - **2.3.6 (2026-12-05) — the #566 client fix + engine metadata.** Graceful close ends the session; the
>   engine assembly carries its real version; a nightly probe watches `:latest`.
> - **2.3.5 (2026-12-05) — the #563 fix.** Abandoned sessions release their storage transaction; the
>   expiry sweep is scheduled.
> - **2.3.4 (2026-12-05) — toolchain, tests, CI.** C# 15 pinned as GA; server-core unit tests + Stryker
>   coverage; the server integration suite (294 tests) wired into CI; one Windows-only test made deterministic.
> - **2.3.3 (2026-12-04) — server-mode correctness (#553–#560).** Real gRPC transactions (#560),
>   `sqlite_master` over gRPC (#558), zero-row projections (#554), real column types + bounded execution
>   (#556), real `rowsAffected` (#557), client `GetSchema` (#559), the monitoring RPCs (#555) and the
>   `ServerProbe` release gate (#553).
> - **2.3.2 (2026-12-04) — the container release path (#550).** Default `docker run` startup fixed (duplicate
>   `master`), gRPC `Connect` made public, the minted JWT returned in `ConnectResponse`, and the grant check
>   aligned; the image is produced by the release itself.
> - **2.3.1 (2026-12-04) — the transaction/ALTER patch (#546).** Five defects found by re-running #546's own
>   cases against the **published** 2.3.0 (details in the section below).
>
> **Previous release — v2.3.1 (2026-12-04) — the .NET 11 / C# 15 line, on `master`.** A patch on top of 2.3.0,
> and the reason the closing rule exists: re-running
> [issue #546](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/546)'s own cases against the **published**
> 2.3.0 packages found five defects that "fixed in master" had not caught. A committed ADO.NET transaction made
> **every table with a primary key unreadable on the same connection** (the index rebuild cleared the B-tree and
> then looked positions up in that same empty index — a reopen hid it, which is what the tests did); a folded
> constant default (`DEFAULT (2 * 3)`) crashed the insert with `InvalidCastException`; a default read back from
> the metadata JSON arrived as a `JsonElement` and failed to convert; `ALTER TABLE … ADD/DROP COLUMN` left every
> existing row unreadable on directory storage (the cached positional layout was stale); and a **rolled-back
> insert reappeared after a reopen**. All five are fixed red→green — 8 of the 11 new cases failed before them.
> Validated by the core suite **3 153 / 0 failed / 1 skipped** and the server integration suite
> **219 / 0 / 0** (2026-12-04), canaries green. Full notes:
> [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.1]`.

> **Previous release — v2.3.0 (2026-12-03) — the .NET 11 / C# 15 line.** The **schema-discovery release**: a
> client can now find out what a table *is* before it edits it. `IMetadataProvider` gained the key identity
> (`ColumnInfo.IsPrimaryKey`/`IsUnique`/`IsAutoIncrement`/`DefaultValue`/`DefaultExpression`,
> `TableInfo.PrimaryKeyColumns`/`UniqueConstraints`/`RowIdColumn`), `PRAGMA table_info(name)` answers on **both**
> storage layouts, `information_schema`'s five constraint views are populated instead of empty, and the gRPC
> **`GetSchema`** RPC (declared but never implemented) plus REST `/api/v1/schema` return real columns, keys,
> constraints and indexes — all three from one reader. `CREATE TABLE … DEFAULT` is parsed, enforced and
> persisted on both layouts, a column-level `REFERENCES` is honoured, a bare `OFFSET` is rejected instead of
> silently ignored, lower-case SQL keeps its clauses, and **single-file `ALTER TABLE` now persists**.
> Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.0]`.

> **Previous release — v2.2.1 (2026-11-30) — the .NET 11 / C# 15 line.** A quality patch: four new test
> suites over public surfaces that had none (`PageBasedAdapter`, `CorruptionDetector`, `SimdHelper`,
> single-file key moves) and **six defects they found, all fixed red→green** — storage-provider
> **read-your-writes**, `PageBasedAdapter` persistence on dispose, single-file **UPDATE atomicity**, **RTRIM**
> and collation-aware key uniqueness, `HorizontalSum` on 4–7-element spans, and `DeserializeBatchDouble`'s
> null flags — plus the closing owner-decision work (composite keys, `COLLATE` persistence). Notes:
> [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.2.1]`.

> **Previous release — v2.2.0 (2026-11-28) — the .NET 11 / C# 15 line.** A minor release with
> the .NET 11 dependency majors (EF Core / ASP.NET Core / Extensions **11.0.0**, Aspire.Hosting **17.0.0**,
> MailKit/MimeKit **5.0.0**, Serilog **11.0.0**), **EF Core 11 compatibility** for the provider, and the
> engine hardening that landed since 2.1.4 (composite keys, atomic UPDATE, CHECK/CASE, PageBased durability,
> page checksums, crash-safety). The headline SQL change is **option 2 of
> [issue #525](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/525)**: an unquoted value in
> `UPDATE … SET` / `INSERT … VALUES` is now evaluated as an expression, as SQLite evaluates it — a bare word
> that names no column keeps the lenient literal reading, and an unquoted date in a `DATETIME` column stays a
> date. Validated by **4,886 tests / 0 failed / 6 skipped across all 17 test projects**, including a
> **511-case differential matrix** for #525. Notes:
> [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.2.0]`.

> **Previous release — v2.1.4 (2026-11-13) — the .NET 11 / C# 15 line, on `master`.** The quoted-identifier
> patch, found by re-running [issue #497](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/497)'s own
> reproduction against the 2.1.3 packages: `CREATE TABLE` catalogued a quoted name with its quoting
> (`[notes]`, `[id]`) — exactly what linq2db, EF Core and FluentMigrator emit — so a table could be created
> and then not receive a single row (*Table notes does not exist*, then `ArgumentOutOfRangeException` from a
> `-1` column index) whenever the data source was not a `.scdb` file. Table and column names are now read as
> one identifier token, in **`CREATE TABLE` and `ALTER TABLE … ADD COLUMN`**. Full notes:
> [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.1.4]`.

> **Earlier release — v2.1.3 (2026-11-12) — the .NET 11 / C# 15 line, on `master`.** The LINQ to DB patch:
> `SharpCoreDBDataConnection` used to hand its connection string to `ProviderName.SQLite`, so a password was
> refused and the rows landed in an unencrypted `SQLite format 3` file. It now executes on SharpCoreDB's own
> connection — SQLite stays the SQL **dialect**, SharpCoreDB owns the file and the AES-256-GCM encryption —
> and the SQL shapes that blocked it are fixed in the engine: **pretty-printed `INSERT`s, SELECT-list
> projection (order and aliases included), bare and negated boolean `WHERE`, `LIKE … ESCAPE`, scalar
> `EXISTS`, and hex `byte[]`/`Guid` literals**. Validated by **core 2,149 tests / 0 failed, linq2DB 25 / 0,
> EF Core 116 / 0, Functional 38 / 0, Dapper 3 / 0**. Full notes:
> [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.1.4]`.

> **Earlier release — v2.1.2 (2026-10-26) — the .NET 11 / C# 15 line, on `master`.** A data-correctness
> patch with no API changes: a **bound string parameter holding an apostrophe, a doubled quote or a
> backslash was re-scanned as SQL**, so the value could land in the neighbouring column, and a value
> ending in a backslash could not be written at all. One scanner now owns SQL's and SQLite's escaping
> rules for every literal reader on the statement path. Validated by **core 2,107 tests / 0 failed,
> VectorSearch 255 / 0, EF Core 116 / 0, linq2DB 24 / 0**, and a two-file runnable reproduction ships in
> [`docs/sharpcoredb-known-issues.md`](docs/sharpcoredb-known-issues.md) §7. Full notes:
> [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.1.2]`.

> **Earlier release — v2.1.0 (2026-10-10) — the .NET 11 / C# 15 line, on `master`.** **Published on
> NuGet.org** (all 27 packable packages) from `master`, `net11.0` only. Highlights: the fixed-width inline capacity
> ships at 24 bytes by default on both storage paths (worth **+34 %** on the batched multi-row INSERT
> shape and **0,63× → 0,87×** on the tracked fair-PK INSERT ratio), the overflow arena appends a row's payloads in one call instead of one
> file open per value, and in-place UPDATE/DELETE with deferred index maintenance now run the
> fixed-width fair-PK layout **1,2–1,5× ahead of the legacy variable-length layout** on UPDATE and DELETE.
> Validated by **2,897 tests across 16 suites (0 failed, 16 skipped)** and the write-path regression
> gate (PASSED). Benchmarks re-measured and republished on 2026-10-11 (`92794084`), every ratio
> same-run: on the default-posture fair-PK shape SharpCoreDB is **INSERT 1,17× (1,03–1,27) and READ
> 1,13× (1,12–1,15) ahead** of SQLite and **UPDATE 0,53× (0,42–0,53) and DELETE 0,47× (0,46–0,62)**
> of it, and per-record encryption costs the otherwise-identical fixed-width arm **1,2–1,9×**. This
> corrects the earlier "ahead on UPDATE/DELETE" reading, which was taken while the benchmark left the
> *SQLite* arm allocating a command and two parameters per row — SQLite's own PK UPDATE/DELETE
> references rose **3,05×** (288.108 → 878.557 / 385.116 → 1.172.704) once the comparator held one
> prepared command, so that band is superseded, not better. Full notes:
> [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.1.0-RC.3]` / `[2.1.0]` — the RC.3 validation record
> (its own install snippets pin the RC.3 packages; the shipped line is `2.1.0`);
> the promotion itself re-verified the core suite at **1995 / 0 failed** and is documented in
> [`docs/net11/PROMOTION_TO_MAIN.md`](docs/net11/PROMOTION_TO_MAIN.md).

> **Previous line — net10.0 / C# 14 stable, parked on `release/v2.0`: v2.0.0.3 (2026-09-12)** — the v2.x engine line: fixed-width record layout is the
> default for new PK tables, UPDATE/DELETE run in-place with commit-time tombstones, and a reopen
> data-integrity hardening batch closed silent-data-loss edge cases (empty-value overflow reload,
> single-file fixed-width arena markers, legacy 1.x delete-after-update purge).
>
> **Performance (fair-PK, median-of-3, tuned harness):** UPDATE **~163–245K ops/s**, DELETE
> **~106–172K ops/s**, INSERT **~125–152K ops/s**, READ **~72–110K ops/s** (SQLite reference:
> UPDATE ~270–315K, DELETE ~353–420K, INSERT ~186–190K, READ ~95–107K). Honest default-config
> caveat: the pure default config runs ~1.3–1.6x slower because the file-level wrapper still pays
> AES work while per-record at-rest encryption is off (`NoEncryptMode` root cause, P3d). Full
> note: the SQLite references in this block are the pre-comparator-correction ones described above,
> so read them as that line's history rather than as today's reference. Full report:
> [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.0.0.2]` and
> [`docs/benchmarks/default-config-pk.md`](docs/benchmarks/default-config-pk.md).

> Full documentation: **`docs/INDEX.md`** · Manual: **`docs/manual/README.md`** · Performance: **`docs/manual/performance.md`**

---

> **🖥️ Looking for the graphical UI?** The `SharpCoreDB.Viewer` / `SharpCoreDB.WebViewer` projects have
> moved to the standalone repo **[MPCoreDeveloper/SCDMS](https://github.com/MPCoreDeveloper/SCDMS)**.
> This repository now contains only the engine, providers, and server. See [docs/SCDMS.md](docs/SCDMS.md).

## Requirements and the two release lines

| | **v2.3.15 — this line (`master`)** | **v2.0.0.3 — parked line (`release/v2.0`)** |
|---|---|---|
| Target framework | `net11.0` only (every project under `src`) | `net10.0` |
| Language | C# 15 (`LangVersion=15.0`, GA) | C# 14 |
| SDK | .NET 11 GA, pinned in `global.json` (`11.0.100`, `rollForward: latestPatch`) | .NET 10 (`10.0.x`) |
| Pipeline | `.github/workflows/ci.yml` | `.github/workflows/ci-net10.yml` |
| Packages | `2.3.15` — the 28 packable projects under `src` | `2.0.0.3` |
| Status | current release, receives new work | servicing only |

- **Pick one line per solution.** The package references are line-specific: a `net10.0` project uses the
  `2.0.0.x` packages, a `net11.0` project the `2.3.x` ones. Do not mix them in one solution.
- **The .NET 11 SDK is required to build** — the `global.json` pin is deliberate and `dotnet test` is not
  this repository's runner (Microsoft.Testing.Platform is; run the built test executable, or see
  [`docs/INDEX.md`](docs/INDEX.md)).
- **Runtimes shipped:** `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`.
- **SQLite compatibility:** supported SQLite syntax and features are never fewer than SQLite's; extra
  capability is fine. `INTEGER PRIMARY KEY` shapes are the like-for-like comparison in the numbers below.
- **SIMD standard:** `System.Runtime.Intrinsics` only (`AVX-512 → AVX2 → SSE2 → scalar`), never
  `System.Numerics.Vector<T>` — see [`.github/SIMD_STANDARDS.md`](.github/SIMD_STANDARDS.md).
- **Encryption and durability are never traded for speed:** AES-256-GCM at rest, WAL semantics and the
  crash-consistency / reopen round-trip matrix are release gates.

## Why SharpCoreDB?

- **One stack, two deployment models**: embedded and server mode
- **Performance-first design**: SIMD acceleration, zero-allocation read paths, optimized query paths
- **Security by default**: TLS 1.2+, JWT, optional mTLS, RBAC, encrypted single-file storage
- **Modern .NET 11-native**: C# 15, optional ecosystem packages, production-ready modules

### Quick comparison

| Capability | SharpCoreDB | LiteDB | SQLite | RavenDB / MongoDB |
|---|---|---|---|---|
| .NET-native embedded experience | ✅ First-class | ✅ | ⚠️ via provider wrappers | ❌ network-first |
| Built-in encrypted single-file DB (AES-256-GCM) | ✅ | ⚠️ limited/variant approaches | ❌ (extensions/custom setup) | ❌ |
| Built-in gRPC server mode in same ecosystem | ✅ | ❌ | ❌ | ⚠️ different server architecture |
| Vector search + GraphRAG tooling | ✅ | ❌ | ⚠️ extension-dependent | ⚠️ feature varies by product/tier |
| Advanced analytics + SIMD focus | ✅ | ⚠️ basic querying | ⚠️ strong SQL, fewer .NET-specific SIMD paths | ⚠️ server-side analytics patterns |
| Optional Event Sourcing / CQRS packages | ✅ | ❌ | ❌ | ⚠️ usually external patterns |

---

## What's new in v2.3.15 (current release)

**Milestone: SharpCoreDB is ahead of SQLite on every CRUD axis of the fair-PK `--pk-default` chart arm — the
first time all four cells read above parity in one release.** That was never the goal (the work was about
closing the remaining parity gaps, not passing SQLite everywhere) and it is a bonus on top of the parity
campaign. No public signature removed; the core package is validated against the published 2.3.14 API on
every pack.

- **Append-only record read cache (`Storage.RecordReadCache.cs`).** A primary-key point read used to pay one
  `RandomAccess.Read` per record (~3.0 µs of the 4.3 µs `SELECT * ... WHERE id = @id`); the cache keeps raw
  table-file pages (4 KiB blocks, `config.PageCacheCapacity`, ciphertext for an at-rest encrypted file — the
  existing per-read decrypt is unchanged) and serves a record wholly inside one page from it. Every mutating
  Storage entry bumps the file's cache generation, so a page loaded before a write is never served after it;
  buffers are rented from `ArrayPool<byte>.Shared`; the cache is enabled only for a writable handle (a
  read-only handle beside a writer stays on the direct pread path); `SHARPCOREDB_RECORD_READ_CACHE=0` turns it
  off for an A/B against itself.
- **The INSERT regression, root-caused and fixed.** The first arm read INSERT at 0.945x while READ had jumped
  to 1.313x. The dictionary `InsertBatch` runs inside an engine transaction, so `AppendBytesMultiple` takes the
  buffered branch and calls `AppendBytes` once per record; the invalidation hook's guard
  `recordReadCaches.IsEmpty` (`ConcurrentDictionary.IsEmpty` acquires every lock, ~0.2 µs per call, 100,000
  calls per rep) cost ~20 ms per rep. A plain `volatile bool recordReadCachePopulated` guard keeps a cache
  that has not been used yet off that path completely — same-binary on/off A/B after the fix: INSERT 0.96-1.06
  (median 1.02), READ 1.30-2.04 (median 1.44).
- **The milestone numbers (quiet gate QUIET, 2×24-rep `--pk-default`, archives `pk_default_20261218_173237.json`,
  `..._173305.json`, 48 pooled reps):** INSERT **1.090x** (42/48, p < 0.0001), READ **1.495x** (43/48,
  p < 0.0001), UPDATE **1.451x** (38/48, p = 0.0001), DELETE 1.197x (25/48, p = 0.89 — ahead on the point
  estimate, not yet significant). Interleaved A/B vs `de339746` (6 pairs): engine ops READ +50.2 % (6/6
  pairs), INSERT equal (median pair ratio 1.02), UPDATE +19.3 %, DELETE cell 0.958x → 1.014x. Cross-session
  absolute ops/s are not comparable (box drift); the same-session A/B and the pooled-rep rule are the claim.
- **Verification.** Core suite **5 551 / 0 failed / 0 errors / 1 skipped** (2026-12-18, 522.0 s);
  `RecordReadCacheTests` (9) + `PkPointReadFastPathTests` (5) + `DocumentationConsistencyTests` (9). Chart:
  [`docs/performance/sharpcoredb-pk-default-prev-vs-curr-2026-12-18.png`](docs/performance/sharpcoredb-pk-default-prev-vs-curr-2026-12-18.png);
  analysis in `docs/performance/SQL_UPDATE_PARITY_DEEP_DIVE.md` §0.4. Notes:
  [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.15]`.

### v2.3.14 — fair-PK CRUD parity and a DROP TABLE handle fix (2026-12-18)

**Fair-PK CRUD parity and a DROP TABLE handle fix; no public signature removed.** The core package is validated
against the published 2.3.13 API on every pack.

- **DELETE without a payload decrypt.** The encrypted, deferred-index contiguous DELETE resolves every key
  through the PK B-tree and proves each record with its 4-byte length prefix (a live ciphertext size); only a
  disagreement falls back to the decrypt-and-verify path. The commit-time tombstone batch writes only the touched
  pages instead of reading the whole data file, and the durable delete stays byte-identical (the twins test).
- **READ: PK point lookup straight from the PK B-tree.** A `SELECT ... WHERE pk = @p` point read no longer
  rebuilds and re-parses a WHERE string; a small record is fetched with one pread and decrypted straight into the
  returned array, the encrypted-header probe is memoised per path, and the per-read closure in the storage engine's
  path lookup is gone.
- **One lock per contiguous UPDATE batch.** The encrypted contiguous UPDATE opens each AEAD frame into the row
  buffer it patches, seals on the workers and buffers the whole batch under a single `appendLock`.
- **Literal-SQL UPDATE classifier.** Bare numeric SET literals parse as spans (no literal string, one parse), and
  a per-batch shape memo resolves the table and columns once for a same-shape batch.
- **`DROP TABLE` releases the storage handles.** The cached read/write handles and per-path memos for the table's
  data file are dropped with the table, so a re-created table at the same path no longer serves the dropped row.
- **`DatabaseProbe` requires a JSON object prefix (#768)** before reading a directory `meta.dat` as plaintext (a
  brace-leading encrypted frame could flake the probe).
- **Harness fairness.** The SQLite INSERT and READ arms hold one prepared command (and READ consumes the row's
  columns), matching the arms UPDATE and DELETE already had.
- **Verification.** Core suite **5 252 / 0 failed / 0 errors / 1 skipped** (2026-12-18); the quiet-box 8-rep
  numbers are in `docs/performance/CRUD_PARITY_FEASIBILITY_REVIEW.md` §8 and the follow-up analysis in
  `docs/performance/SQL_UPDATE_PARITY_DEEP_DIVE.md`. Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.14]`.

### v2.3.13 — performance, SQLite compatibility and security (2026-12-17)

**Performance, SQLite compatibility and security; no public signature removed.** The core package is validated
against the published 2.3.12 API on every pack.

- **The two published security advisories are closed.** GHSA-86xv encrypts a single-file database created with a
  password and refuses a plaintext `.scdb` when a password is supplied; GHSA-64x6 keys the ADO.NET instance pool by
  database path and exact password.
- **SQLite compatibility and strict parsing (#685, #709–#723).** The parser refuses SQL it cannot read instead of
  running it truncated; `WHERE NOT`, `NOT EXISTS`, `CASE`, `group_concat`/`string_agg`, correlated scalar subqueries
  and `SELECT *` over a derived table work; scalar functions (`ceil`, `floor`, `mod`, `pow`, `power`, `sqrt`, `char`,
  `unicode`, `unhex`, `glob`, `like`, `total`), `min`/`max` with multiple arguments, `changes()`,
  `total_changes()`, `last_insert_rowid()`, `CURRENT_TIMESTAMP`/`CURRENT_DATE`/`CURRENT_TIME`, arithmetic,
  concatenation and comparison expressions answer; `UNION`/`INTERSECT`/`EXCEPT` honour their arms; `no such function`
  is raised for unknown functions; and a database left double-encrypted by an earlier release repairs itself on open.
- **PostgreSQL endpoint parity (#704–#708).** `BEGIN`/`COMMIT`/`ROLLBACK` take part in the database's transactions
  with real `ReadyForQuery` status, binary `Bind` parameters and parameter description, `Describe` no longer runs
  the query, Npgsql 6/7/8 type loading is recognised, and real `NpgsqlConnection` tests drive the endpoint end to end.
- **A tool surface (#676).** Typed `SharpCoreDBErrorCode`, `DatabaseProbe.Identify`, `GetSchema("Indexes"|"DataTypes")`,
  `SampleDatabase.Seed`, `docs/TOOL_AUTHORS.md`, `docs/DATABASE_FILES.md`, explicit read-only mode, the lock on both
  layouts, and a database locked to one writer per process.
- **Parameters no longer travel through SQL text (#674),** and the read path no longer re-scans a bound value as SQL.
- **The .NET 11 / C# 15 performance campaign (#758–#763).** INSERT row-locate presize, inline hash-index postings,
  binary-search buffered appends without a per-row overlay, READ skipping the hidden `_rowid` decode on point
  lookups, and parser span DML dispatch with copy-free WHERE/logical/boolean parsing.
- **API stability gate (#764).** `EnablePackageValidation` on the core package with baseline 2.3.12, run by the pack
  job in CI. The pre-release core suite was **5 216 / 0 failed / 0 errors / 1 skipped** (2026-12-17); CI runs the full
  suite on this release. Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.13]`.

### v2.3.12 — the password-rotation fix and the security sinks (2026-12-12)

**A patch release: one behaviour fix and four security sinks closed.** No public signature changed.

- **A directory database is fully released on `DisposeAsync` (issue #663).** The asynchronous teardown never closed
  `Services.Storage`'s cached file handles, so `<table>.dat` and the overflow arena `<table>.ovf` stayed open after
  `DisposeAsync` returned — and `DatabaseFactory.ChangePassword`, whose directory path ends in `Directory.Move` of the
  live folder, then failed with `Access to the path '<db dir>' is denied` in any process that had opened the database
  once. Both dispose paths now run one shared teardown, the handles are closed again after the tables are disposed (a
  table's final flush can re-open one), and the swap reports the cause — and retries a transient Windows refusal — rather
  than a bare "access denied". Pinned by `DirectoryDisposeReleaseTests` (6 cases, three of them red before the fix) and
  the retry's contract by `DirectorySwapRetryTests` (6 unit cases).
- **Four `VULNERABILITY` findings fixed at the sink.** The engine no longer asks the filesystem whether a path exists
  before using it: `Database.ResolveDataFilePath` resolves a metadata-supplied path against the directory that was
  opened (and rewrites absolute paths on the next save), vector-artifact cleanup writes the "nothing here" marker instead
  of enumerating `vec_*.bin` under the configured root, `SingleFileStorageProvider.Open` attempts `CreateNew`/`OpenOrCreate`
  instead of `File.Exists`, and the four `Storage` read members return `null` on the missing-file exceptions the probe
  used to catch. Pinned by `DirectoryDatabaseRelocationTests` and `VectorArtifactPersistenceTests`.
- Both suites re-run for this release: core **3 576 / 0 failed / 1 skipped**, server integration **408 / 0 / 0**
  (2026-12-12). Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.12]`.

### v2.3.11 — catalog completeness and backup parity (2026-12-11)

- **Stored procedures reach every metadata consumer.** The engine has persisted procedures since 2.3.9 and no client
  could read them back: `IMetadataProvider.GetProcedures()` (an additive default member) now returns
  `ProcedureInfo` — name, declared parameters and body — from the registry the catalogue writes, on both storage
  layouts, so a reopened database reports them. SQL gets the same facts from `information_schema.routines` and
  `information_schema.parameters` (both used to answer empty by design), gRPC `GetSchema(include_procedures: true)`
  fills `SchemaResponse.procedures[]`, REST `/api/v1/schema?includeProcedures=true` answers `procedures[]`, and the
  ADO.NET provider finally names `Views` and `Procedures` in `MetaDataCollections` with a `Parameters` column that is
  ready-to-use `CREATE PROCEDURE` syntax.
- **The embedded engine gets a backup API.** `DatabaseFactory.CreateBackup(...)` with two modes that name their
  guarantee: `LogicalCopy` (the default — schema as DDL, rows as SQL, catalogue replayed; either layout, either
  direction, a different target password) and `Snapshot` (a `.scdb` file copy under an exclusive handle). A snapshot is
  refused with the reason while the database is open and for the directory layout — never a silently torn copy — and a
  failed backup removes its target, so an existing database is never overwritten. `CreateBackup(IDatabase, …)` covers
  a caller that already holds the database open.
- **The .NET client gets typed backup operations.** `ListBackupsAsync`/`StartBackupAsync`/`RestoreBackupAsync` ride the
  connection's own channel, TLS configuration and bearer token, with `BackupKind`/`BackupDescriptor`/`RestoreOutcome`,
  the differential `baseId` rule enforced locally, an unknown wire kind preserved in `RawKind` instead of throwing, and
  one documented `BackupPermissionException`. Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.11]`.

### v2.3.10 — log hygiene (2026-12-10)

**A log-hygiene patch.** `SingleFileDatabase.ExecuteQuery` wrote the first row's column name **and its value** into the
batch log when batch logging was enabled, so any query result could put a caller's data into a log file. It now writes
`result set contains data` or `result set is empty` and nothing else — the same rule 2.3.7's log-forging sweep applied to
statements. Closes CodeQL alerts **156** (clear-text storage of sensitive information) and **157** (exposure of private
information), which both pointed at that line. Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.10]`.

### v2.3.9 — catalog persistence (2026-12-10)

**The catalog-persistence release.** A schema object that only the creating session could see is not schema: CHECK
constraints, views, stored procedures and index definitions now survive a reopen on both layouts, single-file storage
enforces CHECK and `UNIQUE` for the first time, and an unknown column is refused the way SQLite refuses it.

- **The built vector index is data, not just a definition.** `CREATE VECTOR INDEX` serializes the HNSW graph into an
  artifact (`vec_<table>_<column>.bin` beside a directory database, a `sys:vec:<table>.<column>` block in a `.scdb`) with a
  SHA-256 fingerprint of the vector column; the next open restores it instead of rebuilding, and a fingerprint that no
  longer matches (an insert, a delete, an edited embedding) discards it. Single-file storage gets a vector optimizer here
  for the first time — before, `CREATE VECTOR INDEX` there built nothing and every vector query scanned.
- **Migration and passwords.** A cross-layout migration is a real logical copy — schema through the metadata contract, rows
  through SQL — that takes both master passwords, refuses an existing target and carries the user store either way.
  `DatabaseFactory.ChangePassword` re-wraps a `.scdb`'s data key in O(1) and rewrites a directory database atomically,
  leaving it untouched on a wrong current password.
- **Single-file parity.** `CREATE UNIQUE INDEX` and a column `UNIQUE` are enforced through the table's unique-key sets, the
  user store lives in a `sys:users` block, data-file paths are stored relative, and `QueryPlan.ToJson` is AOT-safe.
- **Honest projections and joins.** Four shapes answered with **no rows** and are fixed: an outer join whose side has no
  rows contributed no columns, a JOIN after `FROM (SELECT …)` was dropped entirely, a chained `FULL`/`LEFT OUTER` join lost
  its second join (the parser did not know `LEFT OUTER` at all), and a literal in an `ON` predicate never matched. A literal
  in the select list is now projected as a value, and the unknown-column rule covers qualified names too.
- **Dependencies.** Newest stable only, never deprecated or vulnerable: `Serilog.Sinks.PeriodicBatching` is gone in favour of
  Serilog 4.x's own batching, `Microsoft.Bcl.Cryptography` 11.0.1 closes CVE-2026-128145 and `Microsoft.Identity.Web` 4.16.1
  closes CVE-2026-80092.

Validated by the core suite **3 516 / 0 / 1**, the server integration suite **408 / 0 / 0**, all 17 test projects
(**5 772 tests / 0 failed / 1 skipped**) and the regression canaries (60 / 0). Notes:
[`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.9]`.

### v2.3.7 — hardening and studio parity

**The hardening and studio-parity release.** Everything the official studio (SCDMS) needs over the network was
verified contract by contract — see [`docs/SCDMS.md`](docs/SCDMS.md) — and what that check and CI found was fixed in
the same pass.

- **Server security.** A configured `AllowedDatabases` tenant scope no longer fails open (the binder added `*` to the
  developer's list, so the wildcard won), `GET /api/v1/schema` and `GET /api/v1/databases` now run the same two-layer
  authorization as a read, a per-principal login lockout answers `429` with `Retry-After`, password hashes are
  compared in constant time, request-size limits are shared by REST and gRPC, the anonymous health payload carries an
  error code instead of exception text, and a failed statement is logged as a class plus a length instead of its text.
- **Log hygiene.** One resolver (`LogText.OneLine`) reduces every request-derived value that reaches a log line to a
  single printable line; it closed **90 `cs/log-forging`** code-scanning findings across 13 server files, and a source
  guard refuses a second copy of the strip.
- **Engine correctness.** An unevaluable `WHERE` raises instead of returning every row, `COUNT(*)` keeps the rest of
  the select list and honours its alias, `VACUUM;` is valid, an empty result set reports its columns, and a table name
  can no longer escape the database directory.
- **The `.scdb` header crash.** `ScdbFileHeader.WriteTo` copied 512 bytes out of a 432-byte struct, so the header's
  last 80 bytes were an over-read of the stack (non-deterministic file bytes) and could abort the process with
  `AccessViolationException`. It is now copied at its own size with deterministic zero padding.
- **Operate surface.** Full, incremental and differential backups with scheduling and retention (issues #572 / #612),
  live activity (`GetActivity`), `EXPLAIN` (`Explain`), the security-audit stream (`GetSecurityAudit`), a capability
  contract (`GrpcCapabilityContract`), queryable views, constraint/DDL metadata and per-session transactions (#564).

Validated by the core suite **3 353 / 0 / 1**, the server integration suite **408 / 0 / 0**, all 17 test projects
(**5 609 tests / 0 failed**) and the regression canaries (60 / 0). Notes:
[`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.7]`.

### v2.3.6 — the session-close fix

**The #566 fix — a graceful close ends the session.** `SharpCoreDB.Client` dropped the gRPC channel on
`CloseAsync`/`DisposeAsync` without sending `Disconnect`, so a cleanly closed session (and the shared storage
transaction it held) lingered until the 30-minute reaper. It now sends a best-effort `Disconnect` first
(idempotent, short timeout, failures swallowed — a client that truly vanishes is still reclaimed by the reaper),
so the next `BeginTransaction` works immediately. Pinned by `SharpCoreDBConnectionDisconnectTests` (6 facts, red
before / green after) and the end-to-end `ServerProbe` check. The engine assembly also now reports its declared
version (it shipped `FileVersion 0.0.0.0`), and a nightly workflow probes `sharpcoredb-server:latest`.
Notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.6]`.

### v2.3.4 — toolchain, tests and CI

**The modern toolchain and the release discipline.** C# 15 pinned as GA (no longer "preview"), a full unit-test
suite for the 2.3.3 server-core code (`SqlProjection` 92.3%, `SqliteMasterQuery` 91.5%, `SchemaCatalog` 95.3%),
`SharpCoreDB.Server.IntegrationTests` (**294 tests**) wired into `SharpCoreDB.CI.slnf` so it runs on
Windows/macOS/Linux, a `server-core` Stryker slice, and one Windows-only test made deterministic.

### v2.3.3 — server-mode correctness

**The eight defects found while moving a real client (SCDMS) onto 2.3.2.** Real gRPC transactions (#560),
`sqlite_master` over gRPC (#558), zero-row projections (#554), real column types and bounded execution (#556),
real `rowsAffected` (#557), client `GetSchema` (#559), the monitoring RPCs with an honest `UNIMPLEMENTED` (#555)
and the consumer-shaped `ServerProbe` release gate (#553).

### v2.3.2 — the container release path

**The published image could not be used end-to-end (#550).** A default `docker run` died on a duplicate `master`
registration, gRPC `Connect` was never public, the minted JWT was discarded, and the grant check denied every
grant-less principal — all fixed, and the image is now produced by the release itself.

### v2.3.1 — the transaction/ALTER patch

**The patch that re-ran the reporter's cases against the package they would actually install.** Publishing 2.3.0
was not the end of issue #546: executing its own snippet against the NuGet artifact found five defects that the
green suite and "fixed in master" had not caught — each one now fixed red→green and pinned by a test that failed
first.

1. **A committed transaction made every table with a primary key unreadable on the same connection.** The commit
   path rebuilt the primary-key B-tree by clearing it and then looking each row's storage position up in *that
   same, now empty, index* — nothing was re-indexed, and reads resolve rows through that index, so `SELECT`
   returned zero rows until the database was reopened (which is what the old tests did, so they passed).
2. **A folded constant default crashed the insert**: `INTEGER DEFAULT (2 * 3)` is folded to a `long` and the
   fixed-width writer needs the column's own `Int32`.
3. **A default read back from the metadata JSON was a `JsonElement`**, not the declared value, and failed to
   convert.
4. **`ALTER TABLE … ADD/DROP COLUMN` left every existing row unreadable on directory storage** — the cached
   positional layout was stale, so the decoder read three columns from two-column records.
5. **A rolled-back insert reappeared after a reopen** — the record was already in the file and the reopen's index
   rebuild resurrected it.

8 of the 11 new cases failed before the fixes. Docs updated with the exact behaviours
([`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.3.1]`).

## What's new in v2.3.0

**A client can finally describe the table it is editing — and the schema it changes survives the reopen.**
[Issue #546](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/546) reported a client that could not stage
an edit: key-based methods (`FindByPrimaryKey`, `UpdateByPrimaryKey`, `DeleteByPrimaryKey`) required knowledge
of the primary key, while the metadata contract exposed no key at all, `PRAGMA table_info` threw on directory
storage, `information_schema`'s constraint views answered empty, gRPC `GetSchema` returned `UNIMPLEMENTED` and
REST `/schema` returned every table with `Columns = []`. All five now answer from **one** reader
(`MetadataProjection` → `SchemaCatalog` → the constraint views), so no protocol can describe one table
differently:

- `IMetadataProvider` — `ColumnInfo.IsPrimaryKey` / `IsUnique` / `IsAutoIncrement` / `DefaultValue` /
  `DefaultExpression`, `TableInfo.PrimaryKeyColumns` / `UniqueConstraints` / `RowIdColumn`.
- `PRAGMA table_info(name)` — SQLite's row shape (`cid, name, type, notnull, dflt_value, pk`) on **both**
  storage layouts, quoted/bracketed/backticked and schema-qualified, so FluentMigrator's `ColumnExists` works.
- `information_schema.table_constraints` / `key_column_usage` / `referential_constraints` /
  `constraint_column_usage` / `check_constraints` — populated, with deterministic names.
- gRPC `GetSchema` and REST `/api/v1/schema` — columns with `ordinal`, `row_id_column`, constraints and
  indexes (additive proto/JSON fields, so old clients keep working).

Alongside it, SQL surface that used to be silently wrong now behaves as SQLite does: `CREATE TABLE … DEFAULT`
is parsed, enforced **and persisted** on both layouts (constants and the expressions the engine evaluates),
a column-level `REFERENCES` produces the foreign key it names, a bare `OFFSET` is rejected instead of
returning page 1, lower-case `select … order by … limit` keeps its clauses, and single-file `ALTER TABLE`
(ADD / DROP / RENAME COLUMN, `RENAME TO`) is written to the file instead of being lost on the next open.
Docs: [`docs/manual/query.md`](docs/manual/query.md) §6.7–6.8,
[`docs/manual/server.md`](docs/manual/server.md) §9.7,
[`docs/manual/data-modeling.md`](docs/manual/data-modeling.md) §4.1.2.

## What's new in v2.2.1

**Tests first, then the defects they found.** The release adds four suites over surfaces that had no test at
all — `PageBasedAdapter` (the page engine's window onto a `.scdb` file), `CorruptionDetector`, `SimdHelper`
(every public SIMD primitive, both the vector path and the scalar tail) and the single-file key-move matrix
— and fixes what they exposed: (1) the storage provider's **read-your-writes** was broken (`WriteBlockAsync`
only queues; `ReadBlockAsync` read the file anyway, reported a checksum mismatch and then repaired the
registry *to the zeros*, so the block was lost) and the pending-writes flag could hide a write queued during
a flush (a durability gap on close); (2) `PageBasedAdapter.Dispose` never flushed the shared provider, so a
reopen lost every page; (3) a rejected single-file `UPDATE` left the row altered on all four paths — one
shared applier now validates the prospective key set before the first write; (4) `COLLATE RTRIM` was parsed
but compared ordinally, and key uniqueness always compared ordinal text (`NOCASE` keys accepted `'aa'` and
`'AA'`); (5) `SimdHelper.HorizontalSum` summed 8 instead of 15 on a five-element span; (6)
`DeserializeBatchDouble` ignored its null flags. Coverage moved **47.89 % → 49.00 %** (engine assembly
56.92 %). Full notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.2.1]`.

## What's new in v2.2.0

**Dependency majors, EF Core 11, and SQLite expression parity for `INSERT`/`UPDATE`.** Every Microsoft.*
package moves to **11.0.0** (EF Core, ASP.NET Core, Extensions), **Aspire.Hosting to 17.0.0**,
**MailKit/MimeKit to 5.0.0** and **Serilog to 11.0.0**; the EF Core provider was updated for EF Core 11's
`RelationalTypeMappingSource` signatures (`CS0508`), and `Microsoft.EntityFrameworkCore.InMemory` is kept in
step at 11.0.0 (a 10.0.14 / 11.0.0 mix threw `TypeLoadException: TranslateFullJoin`). The engine change is
**option 2 of [#525](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/525)**: an unquoted value in an
`UPDATE … SET` or `INSERT … VALUES` list is now evaluated as an expression, as SQLite evaluates it —
`INSERT … VALUES (…, 2 * 3, …)` into a `TEXT` column stores `'6'` (it stored the four characters `2 * 3`),
into an `INTEGER` column it stores `6` (it used to be an error), and `upper('abc')` stores `'ABC'`. A bare
word that names no column (`SET status = active`) keeps the lenient literal reading, where SQLite itself
raises *"no such column"*; an unquoted date in a `DATETIME` column stays a date. `ExecuteBatchSQL`'s INSERT
fast path follows the same rule, and a multi-argument call such as `substr('abcdef', 2, 3)` in a VALUES tuple
is now one value. Validated by **4,886 tests / 0 failed / 6 skipped across all 17 projects**, including a
**511-case differential matrix** for #525. Full notes: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.2.0]`.

## What's new in v2.1.4

**Quoted identifiers are no longer catalogued with their quoting.** `CREATE TABLE [notes] ([id] INTEGER,
[body] TEXT)` — the shape linq2db's SQLite dialect, EF Core and FluentMigrator generate — registered the
table as `[notes]` and the columns as `[id]`/`[body]`, while every later statement resolves the bare names.
On a directory-mode database (`Data Source=probe.db`, i.e. any data source that is not a `.scdb` file) the
INSERT then threw *Table notes does not exist*, and once the table name resolved, `ArgumentOutOfRangeException`
from `table.ColumnTypes[IndexOf("id") == -1]`. Both DDL paths now read the name as one identifier token
(`ALTER TABLE … ADD COLUMN` shares the reader), including a quoted name containing spaces and a name with no
space before its column list (`notes(id INTEGER)`). Found by re-running the reporter's own reproduction from
[#497](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/497) against the published 2.1.3 packages; pinned
by `QuotedIdentifierDdlTests` (11 cases, 9 of them red on the previous parser) and by the reporter's
no-password case in `StorageTests`. Validated: **core 2,160 / 0 failed**, linq2DB **26 / 0**. Full notes:
[`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.1.4]`.

## v2.1.3 — LINQ to DB executes on SharpCoreDB

**The LINQ to DB adapter now executes on SharpCoreDB.** `SharpCoreDBDataConnection` passed its connection
string to `ProviderName.SQLite`, which resolves to Microsoft.Data.Sqlite and the native `e_sqlite3` library:
a password was refused (*"the native SQLite library doesn't support encryption"*) and, without one, the rows
landed in an unencrypted `SQLite format 3` file that SharpCoreDB cannot read. The adapter is the SQLite
**dialect**, not the SQLite **engine** — linq2db still generates the SQL, and SharpCoreDB owns the
connection, the file and the encryption.

Running real statements through it exposed seven engine defects, each fixed with a test that failed first:
a pretty-printed `INSERT` was rejected; a SELECT list was not a projection (aliases dropped, columns
returned in table order, cached point lookups skipped it); `WHERE col` and `WHERE NOT col` were not boolean
truth tests; `LIKE … ESCAPE` matched nothing; `SELECT EXISTS (…)` never reached an executor; `byte[]`/`Guid`
written as `0x…`/`X'…'` failed as base64; and the reader threw `Invalid read position` when a type was asked
for before the first `Read()`. The functional SQL translator also selects the columns its `IS SOME`/`IS NONE`
post-filter reads.

```csharp
// A password is honoured, and the rows live in a SharpCoreDB file.
await using var db = new SharpCoreDBDataConnection("Data Source=app.scdb;Password=…");
await db.CreateTableAsync<Note>();
await db.InsertAsync(new Note { Id = 1, Body = "it's a probe" });

var notes = await db.GetTable<Note>().Where(n => n.Body.StartsWith("it's")).ToListAsync();
```

Validated: **core 2,149 / 0 failed**, linq2DB **25 / 0**, EF Core **116 / 0**, Functional **38 / 0**, Dapper
**3 / 0**, `SharpCoreDB.CI.slnf` clean. Full list:
[`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.1.4]`.

## What's new in v2.1.2 (previous release)

**A data-correctness patch with no API changes.** `ExecuteSQL(sql, parameters)` does not bind values at the
engine level: it renders each one back **into the statement text** and hands that text to the ordinary
parser, so the formatter and the statement scanners have to agree about escaping — and they did not. A
bound `TEXT` value holding an apostrophe, a doubled quote or a backslash was re-scanned as SQL: the value
could land in the **neighbouring column**, and a value ending in a backslash could not be written at all
(`Mismatched parentheses in VALUES clause`). Any consumer storing prose, source code or Windows paths
through a parameter was exposed, and both faces of the failure were silent.

The rules now live once, in [`SqlLiteralScanner`](src/SharpCoreDB/Services/SqlLiteralScanner.cs), and every
literal reader on the statement path uses it: the `VALUES` and `SET` splitters, the matching-parenthesis
scan, all four parameter extractors, the batch `INSERT` parsers, `FastSqlLexer.ReadString`, the expression
tokenizer, the `WHERE` tokenizer (`EvaluateWhere` split on spaces and truncated *any* quoted value at its
first space) and the server's `$n` → `?` translation. A doubled quote is one quote and does not close the
literal; a backslash is data. `ParseValue` removes exactly one quote pair and collapses the doubling (a
parameter holding `'` used to store an empty string), a quoted `''` stores an empty string as SQLite does
instead of `NULL`, `UPDATE … SET col = @v` splits at the first `=` instead of every `=`, and a tuple that
cannot fit its statement throws before any row is written — naming the table, the tuple index, both counts
and the column list — instead of shifting values right.

```csharp
// Before 2.1.2 the body landed in `Source` (or the INSERT threw "Mismatched parentheses").
// After: both round-trip byte-for-byte, Windows paths and prose included.
db.ExecuteSQL("INSERT INTO Passages (Id, Source, Body) VALUES (@id, @src, @body)",
    new Dictionary<string, object?>
    {
        ["@id"] = 7,
        ["@src"] = @"C:\src\app\",
        ["@body"] = @"It's O(n log n) — see docs\draft.pdf, 'quoted' too"
    });
```

Validated on this tree: **core 2,107 tests / 0 failed**, VectorSearch **255 / 0**, EF Core **116 / 0**,
linq2DB **24 / 0**, and `SharpCoreDB.CI.slnf` builds clean. A two-file runnable reproduction with the
before/after console output ships in [`docs/sharpcoredb-known-issues.md`](docs/sharpcoredb-known-issues.md)
§7, and the consumer that reported it — SharpAgent's code-evidence index, which writes source text and
Windows paths as `TEXT` — runs its **144 indexing tests green** against this build with **no code change**.
Full list: [`docs/CHANGELOG.md`](docs/CHANGELOG.md) › `[2.1.2]`.

## What's new in v2.1.0 (previous release)

The v1.x benchmark gap (point reads/updates/deletes **16–52x behind SQLite** because every update
appended a new row) is closed as an engine behaviour. The numbers below are re-measured on
**2026-10-11** (`92794084`, v2.1.0 / .NET 11) on the **fair-PK harness (median of 3 runs, `id INTEGER
PRIMARY KEY`, ascending-PK batches)**, and every ratio is taken against **that run's own SQLite arm** —
this project reports ratios, never lone absolutes, because SQLite's own reference drifts between runs.

**Default posture, `--pk-default` (pure `DatabaseConfig`: encryption on, no harness flags).** Ratio is
SharpCoreDB ÷ SQLite, so **> 1,00x means SharpCoreDB is ahead**; the range is the paired per-rep range,
and one that straddles 1,00x means the cell is inside this box's noise:

| Operation (ops/s) | **SharpCoreDB v2.1.0 (default, encrypted)** | SQLite (same run) | ratio |
|---|---:|---:|---:|
| **INSERT** | **204.263** | 174.469 | **1,17x** (1,03–1,27) ✅ |
| **READ** | **134.634** | 116.916 | **1,13x** (1,12–1,15) ✅ |
| **UPDATE** | **398.709** | 773.323 | **0,53x** (0,42–0,53) |
| **DELETE** | **509.941** | 1.085.140 | **0,47x** (0,46–0,62) |

**Record-layout A/B on the tuned `--pk` harness** — same workload, three interchangeable layouts,
plaintext so the layout is the only variable: the **fixed-width** layout is **1,2–1,5× ahead of the
legacy variable-length layout** on UPDATE (534–629K vs 360–372K) and DELETE (687–716K vs 425–466K)
while level on INSERT/READ. Per-record encryption costs the same fixed-width arm **1,2–1,9×**
(INSERT 1,18–1,25× · READ 1,22–1,32× · UPDATE 1,83–1,91× · DELETE 1,41–1,57×).

Honest notes: these are ascending-PK batches on the fixed-width Columnar fast path — other query
shapes fall back to correct-but-slower generic paths. SQLite's PK UPDATE/DELETE references are really
~0,80M / ~1,00M ops/s on this box; the ~270–315K / ~353–420K references published earlier were
measured while the harness left the SQLite arm allocating a command and two parameters per row, so
they understate SQLite and are superseded. Full tables and the API ladder:
**[Performance Guide](docs/manual/performance.md)** · **[`docs/BENCHMARK_RESULTS.md`](docs/BENCHMARK_RESULTS.md)**. Roadmap:
**[`docs/performance/V2_PERFORMANCE_PLAN.md`](docs/performance/V2_PERFORMANCE_PLAN.md)**.

Headline changes, grouped by area. Everything below is in the shipped `2.1.0` packages — the
`2.1.0-RC.3` line plus the work that landed between that tag and `v2.1.0`.

**Storage and record layout**

- ⚡ **Fixed-width record layout is the default for new PK tables** — constant-stride records with an
  out-of-line `.ovf` overflow arena; UPDATE/DELETE are **in-place overwrites** with commit-time
  tombstone markers (no full-file rewrite)
- ⚡ **The inline capacity ships at 24 bytes on both storage paths** — multi-file and single-file
  (`.scdb`) — worth **+34 %** on the batched multi-row INSERT shape and **0,63× → 0,87×** on the tracked
  fair-PK INSERT ratio; 32 measures inside the noise at +20 % of the file, so 24 is the knee
- ⚡ **Existing databases upgrade their record layout themselves on the first writable open** — no
  rewrite, no export/import, and no format break (the capacity is part of the persisted layout)
- ⚡ **Single-file (`.scdb`) mode now uses the same record layout as multi-file mode** (it never had) and
  honours the configured inline capacity
- ⚙️ **`.scdb` growth is configurable** — `DatabaseConfig.SingleFileMinExtensionBytes`, minimum **1 MiB**
  (was 10 MiB): every small database drops from 14,7 MB to **6,4 MB**
- 🗜️ **Block-level Brotli/GZip compression** for single-file (`.scdb`) storage — transparent, per-block,
  applied before encryption / removed after decryption (#344)
- 🛡️ **Envelope encryption + full at-rest metadata encryption** — password-based per-file DEK
  (PBKDF2-HMAC-SHA256), encrypted block registry / FSM / WAL, key & password rotation APIs (#341 follow-on)
- ⚙️ **Configurable metadata region sizing** — `FsmSizePages` / `BlockRegistrySizePages` /
  `TableDirectorySizePages` remove the 512 MB single-file ceiling (#345)

**SQL semantics (SQLite parity)**

- ⚡ **A declared column type is honoured the way SQLite honours it** — `DOUBLE`/`FLOAT` are REAL
  columns, `INT`/`SMALLINT`/`INT8` are INTEGER columns, resolved by a single type map
- ⚡ **`DELETE FROM t` with no `WHERE` deletes every row**, as SQLite does — it used to be refused
- ⚡ **`INSERT` with an explicit column list writes the named order** through every batch path, not
  positionally
- ⚡ **`information_schema` is implemented in the engine**, so every protocol answers it
- ⚡ **The async entry points validate like their synchronous twins** — `ExecuteSQLAsync` validates,
  `ExecuteBatchSQLAsync` composes inside a caller's transaction

**Performance and allocation (this line)**

- ⚡ **Index maintenance left the write path** — automatic hash indexes register **on demand**, the first
  time an operation filters on a column, instead of one per column at `CREATE TABLE`; arm-B/C INSERT
  reaches **1,60× / 1,26×**
- ⚡ **Single-key index operations no longer dispatch through reflection** (`IndexManager`,
  `GenericHashIndex`, `Table.BTreeIndexing`)
- ⚡ **Batch INSERT's hash-index maintenance no longer rebuilds its key map per batch** —
  `hash-index` 4.611.325 → 3.530.478 B per 10.000-row call
- ⚡ **The fixed-width codec allocates no `List<>` scratch per row** (706 → 547 B/row on the fair-PK
  INSERT arm), and the encrypted UPDATE locate no longer copies every ciphertext frame before decrypting
  it (431 → 279 B/record)
- ⚡ **Zstd blocks no longer round-trip through a stream** — 2.480 → 0 B of managed allocation per 4 KB block
- 🧪 **CI is split by line instead of by SDK** (`ci.yml` here, `ci-net10.yml` on the parked branch), and
  the 18 % coverage floor is measured by a dedicated job rather than carried unmeasured

**Server**

- 🔧 **A plain client disconnect is no longer logged as an authentication failure** — a peer that aborts
  its socket (TCP reset, Winsock 10053/10054) is now reported as what it is
- 🔧 **The server image is net11-aware** (`sdk:11.0` / `aspnet:11.0`)

### Carried from the v2.0.x line

- ⚡ **Single-pass contiguous UPDATE/DELETE (B8/B9)** — strictly ascending `pk = literal` batches
  resolved as ONE contiguous range with decode verification (no per-key B-tree search)
- ⚡ **Zero-allocation reads** — first-class `ExecuteQueryStruct(sql, params)` API + `VariableLengthSchema` cache
- ⚡ **In-place UPDATE patches (WP11)** — single-row UPDATE overwrites changed fields at cached fixed column offsets
  (no deserialize → re-serialize round trip); growing records relocate across pages with correct PK/hash re-pointing
- ⚡ **Unified DELETE core (WP12)** — one shared delete path with key-only hash index cleanup
- ⚡ **Exact-size row serialization (WP13)** — one allocation per insert/update (no `ArrayPool.Rent` + `ToArray()` double allocation)
- ⚡ **Zero-reparse SELECT fast path** — `SimpleSelectPlan` resolves simple point-lookup plans without re-lexing
- ⚡ **SIMD WHERE filters** — tiered `System.Runtime.Intrinsics` kernels (AVX-512 → AVX2 → SSE2 → scalar,
  mask-based, with the 512-bit tier gated at 1.024 elements) for `int32` and `double` columns;
  `System.Numerics.Vector<T>` is deliberately **not** used, so codegen is deterministic under NativeAOT
- ⚡ **Compiled regexes everywhere** on hot paths; regex-free `NormalizeSql`; cached DI
- ⚡ **Removed hidden `D:\*.log` debug writes** that throttled every SELECT/execute/transaction/INSERT
- 🛡️ **Native AOT readiness** — AOT-safe `TypeConverter`, `Option<T>` reader, `[RequiresDynamicCode]` annotations,
  source-generated DTOs/JSON (`tools/SharpCoreDB.AotSmoke` publishes + runs, exit 0). Measured for value as
  well: the harness's **AOT ÷ JIT** A/B leaves native AOT **at or behind the JIT on 12 of 16 cells**, so AOT is
  a deployment option (image size, startup, no JIT) and **not** a speed lever here —
  [`docs/BENCHMARK_RESULTS.md`](docs/BENCHMARK_RESULTS.md)
- 🛡️ **Reopen data-integrity hardening (2.0.0.2)** — empty-value overflow reload, single-file
  fixed-width arena markers, and legacy 1.x delete-after-update purge (`ReopenRoundTripMatrixTests`)
- ✅ **Validated by the core suite on this line (1,998 tests, 0 failed, measured 2026-10-11)** — the
  **RC.3 sweep covered 2,897 tests across 16 suites** (CQRS 64, VectorSearch 248, EF Core 116, Provider.Sync 135, Search 58, HybridSearch 6, Functional.Linq2DB 24, …)

## Quick Start (under 30 seconds)

### 1) Embedded mode

```bash
dotnet add package SharpCoreDB --version 2.3.15
```

```csharp
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;

// DI-wired factory (recommended):
var services = new ServiceCollection();
services.AddSharpCoreDB();
using var provider = services.BuildServiceProvider();
var factory = provider.GetRequiredService<DatabaseFactory>();

using var db = factory.Create(@"C:\data\appdb", masterPassword: "s3cret!");
db.ExecuteSQL("CREATE TABLE Users (Id INT, Name TEXT)");
db.ExecuteBatchSQL([
    "INSERT INTO Users VALUES (1, 'Ada')",
    "INSERT INTO Users VALUES (2, 'Linus')"
]);
db.Flush();
```

> ⚡ v2.x hot paths: read point lookups with `db.FindByPrimaryKey("Users", key: 1)` (Direct API,
> no SQL parsing) and batch-load with `db.InsertBatch("Users", rows)`. See the [Performance Guide](docs/manual/performance.md).

### 2) Server mode (gRPC-first)

```bash
dotnet run --project src/SharpCoreDB.Server -c Release
```

Health endpoint: `https://localhost:8443/health`  
gRPC endpoint: `https://localhost:5001`

Install client/server packages:

```bash
dotnet add package SharpCoreDB.Server.Core --version 2.3.15
dotnet add package SharpCoreDB.Client --version 2.3.15
```

> The server host is a standalone executable (`src/SharpCoreDB.Server`), distributed as the
> `sharpcoredb-server` binary and the `ghcr.io/mpcoredeveloper/sharpcoredb-server` container image —
> it is **not** published as the `SharpCoreDB.Server` NuGet package. The packable server-side
> libraries are `SharpCoreDB.Server.Core` and `SharpCoreDB.Server.Protocol`.


---

## Previous releases

- **v2.1.1** — patch, no API changes: a bound `float[]` reaches a `VECTOR(n)` column as a vector,
  `ORDER BY vec_distance_*() LIMIT k` reaches the vector index instead of scanning, `information_schema`
  is answered by the engine itself (so REST and the embedded API see the catalog the PG handshake does),
  and the 18 % coverage floor is measured and enforced in CI.
- **v2.0.0.3** — the net10.0 / C# 14 stable line, parked on `release/v2.0` and built by `ci-net10.yml`
  (the complete package list is above). Engine foundation it carries: fixed-width record layout by default
  for new PK tables, in-place UPDATE/DELETE with commit-time tombstones, and the reopen data-integrity
  hardening batch.
- **v1.9.6** — fixed the critical `WHERE col IN (...)` regression (Issue #339); SonarCloud quality-gate onboarding; 2,404 tests passing.
- **v1.9.5** — full version synchronization across all packages; token-aware named-parameter binding fix (Issue #336); server parameter forwarding fix (Issue #337); standards-compliant Crockford Base32 ULID encoding; new `SharpCoreDB.Functional.Linq2DB` adapter.
- **v1.9.1** — EF Core provider with Guid-keyed entity CRUD + reliable two-query relationship materialization; 22/22 EF Core integration tests; runnable EF Core demo; version alignment across 25+ packages.

> Full history: [`docs/CHANGELOG.md`](docs/CHANGELOG.md)

---

## Available NuGet packages

### v2.3.15 — current release (`master`, net11.0 / C# 15)

```bash
# Core
dotnet add package SharpCoreDB --version 2.3.15

# Server/client
dotnet add package SharpCoreDB.Server.Core --version 2.3.15
dotnet add package SharpCoreDB.Server.Protocol --version 2.3.15
dotnet add package SharpCoreDB.Client --version 2.3.15
dotnet add package SharpCoreDB.Client.Protocol --version 2.3.15
dotnet add package SharpCoreDB.Data.Provider --version 2.3.15

# Engines and extensions
dotnet add package SharpCoreDB.Analytics --version 2.3.15
dotnet add package SharpCoreDB.VectorSearch --version 2.3.15
dotnet add package SharpCoreDB.Search --version 2.3.15
dotnet add package SharpCoreDB.HybridSearch --version 2.3.15
dotnet add package SharpCoreDB.Graph --version 2.3.15
dotnet add package SharpCoreDB.Graph.Advanced --version 2.3.15
dotnet add package SharpCoreDB.Distributed --version 2.3.15
dotnet add package SharpCoreDB.Provider.Sync --version 2.3.15
dotnet add package SharpCoreDB.Provider.YesSql --version 2.3.15
dotnet add package SharpCoreDB.EntityFrameworkCore --version 2.3.15
dotnet add package SharpCoreDB.Extensions --version 2.3.15
dotnet add package SharpCoreDB.Identity --version 2.3.15
dotnet add package SharpCoreDB.Serilog.Sinks --version 2.3.15

# Optional architecture packages
dotnet add package SharpCoreDB.EventSourcing --version 2.3.15
dotnet add package SharpCoreDB.Projections --version 2.3.15
dotnet add package SharpCoreDB.CQRS --version 2.3.15

# Optional functional adapters
dotnet add package SharpCoreDB.Functional --version 2.3.15
dotnet add package SharpCoreDB.Functional.Dapper --version 2.3.15
dotnet add package SharpCoreDB.Functional.EntityFrameworkCore --version 2.3.15
dotnet add package SharpCoreDB.Functional.Linq2DB --version 2.3.15

# Hosting and tooling
dotnet add package SharpCoreDB.Aspire.Hosting --version 2.3.15
```

> The 28 commands above are the complete packable set of this line. **`2.3.0` is a stable release**, so
> NuGet selects it by default for a `net11.0` project; a `net10.0` project resolves to the `2.0.0.3` line
> instead. Pin the version explicitly (as above) when you want to be certain, and tick *Include
> prerelease* only if you are deliberately testing an RC build.
>
> The **server host is a standalone executable**, not a NuGet package: run
> `dotnet run --project src/SharpCoreDB.Server -c Release` or use the
> `ghcr.io/mpcoredeveloper/sharpcoredb-server` container image. The packable server-side libraries are
> `SharpCoreDB.Server.Core` (hosting) and `SharpCoreDB.Server.Protocol` (wire contracts).

### v2.0.0.3 — stable (parked on `release/v2.0`, net10.0 / C# 14)

```bash
# Core
dotnet add package SharpCoreDB --version 2.0.0.3

# Server/client
dotnet add package SharpCoreDB.Server.Core --version 2.0.0.3
dotnet add package SharpCoreDB.Client --version 2.0.0.3

# Engines and extensions
dotnet add package SharpCoreDB.Analytics --version 2.0.0.3
dotnet add package SharpCoreDB.VectorSearch --version 2.0.0.3
dotnet add package SharpCoreDB.Graph --version 2.0.0.3
dotnet add package SharpCoreDB.Graph.Advanced --version 2.0.0.3
dotnet add package SharpCoreDB.Distributed --version 2.0.0.3
dotnet add package SharpCoreDB.Provider.Sync --version 2.0.0.3
dotnet add package SharpCoreDB.EntityFrameworkCore --version 2.0.0.3
dotnet add package SharpCoreDB.Extensions --version 2.0.0.3

# Optional architecture packages
dotnet add package SharpCoreDB.EventSourcing --version 2.0.0.3
dotnet add package SharpCoreDB.Projections --version 2.0.0.3
dotnet add package SharpCoreDB.CQRS --version 2.0.0.3

# Optional functional adapters
dotnet add package SharpCoreDB.Functional --version 2.0.0.3
dotnet add package SharpCoreDB.Functional.Dapper --version 2.0.0.3
dotnet add package SharpCoreDB.Functional.EntityFrameworkCore --version 2.0.0.3
dotnet add package SharpCoreDB.Functional.Linq2DB --version 2.0.0.3
```

---

## Important documentation links

- **Manual (start here):** [`docs/manual/README.md`](docs/manual/README.md) — full feature manual with index
- **SCDMS (the studio):** [`docs/SCDMS.md`](docs/SCDMS.md) — what the official studio consumes, verified contract by contract
- **Performance Guide:** [`docs/manual/performance.md`](docs/manual/performance.md) — when SharpCoreDB is fastest + measured v2.x numbers
- **Roadmap:** [`ROADMAP.md`](./ROADMAP.md) — shipped features, near-term plans, long-term vision
- Documentation hub: `docs/INDEX.md`
- Feature matrix: `docs/FEATURE_MATRIX.md`
- ANSI SQL conformance profile: `CONFORMANCE.md` (Core areas + declared optional packages, gated in CI)
- Server docs: `docs/server/README.md` · Server quick start: `docs/server/QUICKSTART.md`
- GraphRAG docs: `docs/graphrag/00_START_HERE.md`
- SQL dialect: `docs/manual/query.md`
- Migration docs: `docs/migration/README.md`
- Single-file SQL support and limits: `docs/storage/SINGLE_FILE_SQL_LIMITATIONS.md`
- EF Core provider docs: `src/SharpCoreDB.EntityFrameworkCore/README.md`, `src/SharpCoreDB.EntityFrameworkCore/USAGE.md`
- Functional adapters: `src/SharpCoreDB.Functional.Linq2DB/README.md` and sibling projects
- Optional architecture packages: `src/SharpCoreDB.EventSourcing/README.md`, `src/SharpCoreDB.Projections/README.md`, `src/SharpCoreDB.CQRS/README.md`
- Package publish/readme guidance: `NuGet.README.md` and per-package `src/<package>/NuGet.README.md`


---

## Contributing

Contributions are welcome. Please open an issue for ideas, bug reports, and feature proposals, or submit a PR directly.

Everyone who has improved the project is acknowledged in [`CONTRIBUTORS.md`](CONTRIBUTORS.md) — including the
reporter of [issue #497](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/497), whose minimal reproduction
exposed two DDL defects that the suite had missed.

---

## License

This project is licensed under the MIT License. See `LICENSE` for details.

---

**Made with ❤️ for the .NET community**




