# 7. Performance Guide

> **The headline:** SharpCoreDB v2.3.22 is the current *performance-first* release, on the .NET 11 /
> C# 15 line. The v1.x gap (point reads/updates/deletes ~16–52x behind SQLite, because every update
> appended a new row) is closed as an engine behaviour. On the latest provisional fair-PK run
> (NOISY ARM64 box, 2026-12-30, warm-up + median of three 16-rep runs after the T025 cache-invalidation
> fix) the **default encrypted posture is ahead of same-run SQLite on all four medians — INSERT 1,14x,
> READ 1,04x, UPDATE 1,09x, DELETE 1,79x** — see §7.1 and §7.14. Every benchmark verdict here remains
> provisional: the box stayed NOISY, ranges are wide, and no cross-session absolute comparison is a
> verdict.
>
> This chapter explains **when SharpCoreDB is fastest**, how to write code that gets there, and —
> honestly — where the measurement is still uncertain. Run the current numbers yourself with
> `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative` (Release; `--pk-default` for the product
> posture, `--pk` for tuned record-layout diagnostics), or read `docs/performance/SPEC019_T025_RECORD_READ_CACHE.md`
> and `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md` §9 for the latest addendum and raw archives.

---

## 7.1 The current v2.3.22 numbers (provisional, NOISY box, 2026-12-30)

Harness: `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative` — `--pk-default` (the product posture:
pure `DatabaseConfig` with the engine pinned to `AppendOnly`, encryption on, no harness flags),
warm-up plus three separate 16-rep paired runs on the ARM64 X2 Elite box, commit `469ee272` plus the
T025 follow-up. Every ratio is **same-run** against that run's own SQLite arm, because SQLite's own
reference drifts between sessions — ratios are the comparable part, never lone absolutes. Archives:
`pk_default_20261230_165542.json`, `..._165552.json`, `..._165603.json` (warm-up `..._165530.json`).

**Default posture (`--pk-default`, encryption on) — ratio is SharpCoreDB ÷ SQLite (> 1,00x means
SharpCoreDB is ahead). The table gives the median of the three run-medians and the median of the
per-run paired medians, with the range of those three per-run ratios:**

| Operation (ops/s) | **SharpCoreDB v2.3.22 (default, encrypted)** | SQLite (same runs) | paired median ratio (3-run range) |
|---|---:|---:|---:|
| **INSERT** | **836,740** | 744,521 | **1,139x** (1,087–1,180) |
| **READ** | **624,367** | 623,029 | **1,035x** (1,017–1,098) |
| **UPDATE** | **1,548,946** | 1,487,895 | **1,085x** (0,871–1,340) |
| **DELETE** | **3,295,544** | 1,881,467 | **1,790x** (1,771–1,866) |

**Read the table honestly:**

- ✅ **All four medians are at or ahead of same-run SQLite** on this NOISY ARM64 box, and the
  UPDATE/DELETE regression introduced by the first T025 implementation is fixed: before the fix the
  same protocol measured UPDATE 0,720x and DELETE 1,095x; the pre-T025 control measured 1,098x /
  1,769x. The fix makes batch cache invalidation O(1) for dense batches while keeping bounded range
  invalidation for single/sparse writes (see §7.14 and `SPEC019_T025_RECORD_READ_CACHE.md` §5).
- ⚠️ **Every verdict is provisional.** The box reported NOISY throughout (`WSearch`/`SysMain`/`DiagTrack`,
  balanced power plan, non-elevated shell); the three-run UPDATE range (0,871–1,340) still straddles
  1,00x and per-rep slow tails are wide. Do not quote the absolute numbers across sessions; re-run the
  paired harness on a quiet box before making a deployment claim.
- ⚠️ **No unmeasured encryption/durability change was made:** at-rest record encryption remains the
  default, fixed-width layout remains the default for new PK tables, and WAL/FullSync semantics are
  unchanged.
- ✅ **Analytics remain a separate strength** — SIMD columnar aggregates run far faster than SQLite
  on `GROUP BY` SUM workloads (see §7.5); this fair-PK chapter does not measure analytics.

### 7.1.1 Historical reference — v2.1.0 (2026-10-11) and v2.0.0 launch numbers (2026-08-29)

The superseded 2026-10-11 v2.1.0 run (`pk_default_20261011_125413.json`) reported INSERT 1,17x, READ
1,13x, UPDATE 0,53x and DELETE 0,47x on the old Dell i7. Its tuned `--pk` two-run layout table
(fixed-width plaintext ~0,8x INSERT / 0,6–0,8x READ / 1,3–1,5x SQLite faster UPDATE / 1,4–1,5x SQLite
faster DELETE; per-record encryption tax 1,2–1,9x) is historical and is kept in
`docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md` §6.3. Do not use those v2.1.0 cells as the current
status; use §7.1/§7.14. The v2.0.0 launch table below remains for the AppendOnly-vs-PageBased archive.

Superseded by §7.1 (the fixed-width layout is now the default for new PK tables); kept for the
AppendOnly-vs-PageBased roadmap archive. Runs: 2026-08-29, 12 cores, .NET 10.0.11, Windows 11,
NVMe SSD; 100K inserts in 10K batches, 10K reads/updates/deletes.

| Operation | **v2.0 — AppendOnly** | **v2.0 — PageBased** | SQLite | LiteDB |
|-----------|-----------------------|----------------------|--------|--------|
| **READ – Direct** | **114K** | 34K | 99K | 16K |
| **READ – StructRow** | 93K | 36K | 99K | 16K |
| **READ – SQL** | 64K | 30K | 99K | 16K |
| **INSERT – batch (Direct/StructRow)** | 100–103K | **194–206K** | 109–144K | 75K |
| **UPDATE** | 42–50K | **58–65K** | 239–279K | 10–11K |
| **DELETE** | 29–128K | **107–129K** | 317–376K | 13–14K |

> Raw JSON: `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/`
> (`comparative_20260829_135914.json` AppendOnly, `comparative_20260829_140203.json` PageBased).

---

## 7.2 When SharpCoreDB has the **best** performance

Use SharpCoreDB as your *first choice* for these workloads:

| Workload | Why SharpCoreDB wins | Section |
|----------|----------------------|---------|
| **PK/unique point reads in a hot loop** | zero-allocation `StructRow`/Direct path, hash-index keyed lookup, zero-reparse plan fast path | §7.3.1 |
| **Bulk ingestion** (`InsertBatch`) | SQL-free insert path, batched WAL fsync, keyed index maintenance | §7.3.2 |
| **SIMD columnar analytics** | `Vector<T>` aggregates over contiguous column segments | §7.5 |
| **Numeric range filters over wide tables** | fixed-offset predicate fast path + SIMD batch filtering (integer/long) | §7.5.2 |
| **Vector similarity search** | SIMD distance kernels + HNSW, sub-millisecond p50 at 10M+ vectors | §7.6 |
| **Encrypted-at-rest embedded storage** | AES-256-GCM built in — no external FDE needed | — |
| **Everything compared with LiteDB** | faster on every CRUD axis, plus SQL, vector, analytics | — |

**Be aware of where it is not yet fastest:**

| Workload | Honest guidance |
|----------|-----------------|
| **Single-row UPDATE vs SQLite** | current provisional fair-PK median is 1,085x SQLite on the NOISY ARM64 box (§7.1/§7.14), with a wide range (0,871–1,340) and ascending-PK batch shape; single-row random updates are not separately proven |
| **Pure DELETE vs SQLite** | current provisional fair-PK median is 1,790x SQLite on the same box (§7.1/§7.14); earlier v2.1 data had SQLite ahead, so treat this as a provisional lead until a QUIET-box rerun (§7.3.3) |
| **Pure default config** | runs ~1.3–1.6x slower than the tuned harness (`NoEncryptMode` file-level wrapper overhead — documented root cause, see `docs/benchmarks/default-config-pk.md`) |
| **Very large complex multi-way joins** | SQLite's mature query engine can still win on pathological joins; profile first. |
| **Maximum raw INSERT** | SQLite edges ahead by ~10–20% using its fastest C bulk path. |

---

## 7.3 The API tiers — pick the right tool per hot path

SharpCoreDB exposes read/write APIs on a deliberate **performance ladder**. The further down
the ladder, the faster the loop. Use the top tiers for *correctness and convenience*, and the
bottom tiers for *hot paths*:

### 7.3.1 Reads

```csharp
// TIER 1 — ad-hoc, dynamic SQL, max flexibility. Allocates one Dictionary per row.
foreach (var row in db.ExecuteQuery("SELECT * FROM t WHERE age > @a",
    new Dictionary<string, object?> { ["@a"] = 30 }))
{
    Console.WriteLine(row["name"]);
}

// TIER 2 — zero-allocation struct rows. The v2.0 fast path. (⭐ fastest SQL reads)
foreach (var row in db.ExecuteQueryStruct(
    "SELECT * FROM t WHERE name = @n",
    new Dictionary<string, object?> { ["@n"] = "Ada" }))
{
    int age = row.GetValue<int>("age");          // by column name
    string name = row.GetValue<string>("name");
}

// TIER 3 — Direct API: no SQL parsing at all. (⭐ fastest point reads)
var row = db.FindByPrimaryKey("t", key: 42);      // by primary key → Dictionary or null
var byName = db.FindByIndex("t", "name", "Ada");  // by any indexed column → List<Dictionary>
```

**Rules of thumb for hot read loops:**

1. Prefer `FindByPrimaryKey(table, key)` / `FindByIndex(table, column, value)` over
   `SELECT ... WHERE pk = @p` for pure point lookups — the Direct API bypasses SQL parsing.
2. Prefer `ExecuteQueryStruct` over `ExecuteQuery` for SQL reads inside loops.
3. **Reuse the parameter dictionary** (mutate in place) — avoid allocating a fresh dictionary
   per iteration.
4. Read `GetColumnNames()` once outside the loop and cache your column indexes.
5. Keep the working set of SQL statements small enough to stay in the `QueryPlanCache`
   (one cached plan per normalized SQL).

### 7.3.2 Writes

```csharp
// TIER 1 — single-row convenience.
db.Insert("t", new Dictionary<string, object> { ["name"] = "Ada" });

// TIER 2 — parameterized SQL.
db.ExecuteSQL("INSERT INTO t (name) VALUES (@n)",
    new Dictionary<string, object?> { ["@n"] = "Ada" });

// TIER 3 — multi-row statement.
db.ExecuteSQL("INSERT INTO t (name) VALUES ('A'),('B'),('C')");

// TIER 4 — batch API. (⭐ fastest ingestion: no SQL, one fsync per batch)
var batch = new List<Dictionary<string, object?>>();
for (int i = 0; i < 100_000; i++)
    batch.Add(new Dictionary<string, object?> { ["name"] = $"C{i}", ["age"] = i });
db.InsertBatch("t", batch);
db.Flush();   // single durability point for the whole batch
```

**Why `InsertBatch` is fast:** the SQL parser is bypassed, column order is resolved once from
the cached schema, index maintenance happens in keyed batches, and the WAL groups the whole
batch into a single fsync. This is why SharpCoreDB inserts ~1.3–1.9x faster than LiteDB and
within ~15% of SQLite.

**There are two `InsertBatch` overloads and the column-ordered one is measurably faster.** The
dictionary overload allocates one `Dictionary<string, object>` per row and makes the engine do one
name-based lookup per column per row; the array overload hands over column-ordered values aligned with
a column list, so neither happens:

```csharp
// ✅ Dictionary overload (convenient, self-describing):
db.InsertBatch("t", new List<Dictionary<string, object>>
{
    new() { ["name"] = "u1", ["score"] = 1.5 },
});

// ✅ Column-ordered overload (dictionary-free; 1,10–1,25× the row rate of the one above,
//    measured on the encrypted default posture and on a no-PK document table):
string[] columns = ["name", "score"];
db.InsertBatch("t", new List<object[]> { ["u1", 1.5] }, columns);
db.Flush();
```

Both apply the same defaults, AUTO values, NOT NULL checks and index maintenance; a column omitted
from `columns` gets the engine default (for a TEXT column that is the empty string, not NULL), and the
internal `_rowid` column must not be listed. Engine-side allocation is identical between the two
(a measured 2.304 vs 2.313–2.342 B/row, same file size) — the difference is the per-column name
lookups and the caller's much smaller row objects.

> **One statement per row is the slowest ladder.** Measured on one-row writes, a single
> `ExecuteSQL("INSERT …")` costs **~25 µs/row more** than the equivalent `Table.Insert(dictionary)`
> call — the SQL layer classifies, tokenizes, plan-caches and re-parses every statement. For per-row
> writes prefer the Direct API or a batch; reserve one-statement-per-row SQL for the shapes that need
> it. `DatabaseConfig.EnableBufferedAppends = true` additionally lets single-row INSERTs share one
> append buffer (measured **25×** on 2,000 inserts), and `EnableDeferredDeleteIndexes` (default on)
> covers the delete side.

### 7.3.3 Bulk update/delete

For `UPDATE`/`DELETE` of many rows, **always batch** rather than one statement per row. Two batch
routes exist and both amortize the statement-parse and WAL costs:

* **`ExecuteBatchSQL(List<string>)`** — the SQL route. The v2.0 batch parser uses **compiled regexes**
  (no per-call `Regex.Match`), recognises the canonical single-row DML shape with a quotes-aware span
  scan, and `DeduplicateByPrimaryKey` short-circuits redundant rows. Best when you already have SQL text.
* **`db.UpdateBatch` / `db.DeleteBatch`** — the SQL-free route. You hand the engine the key column with
  an already-typed value plus typed SET values, so no statement is classified, no `WHERE` string is
  rebuilt and no literal is parsed back into a value. Best for bulk mutation from data you already hold
  in CLR types.

```csharp
// ⚠️ Slow pattern (one statement per row, ~25 µs/row of SQL-layer work):
for (int i = 0; i < 10_000; i++)
    db.ExecuteSQL("UPDATE t SET score = @s WHERE id = @id",
        new Dictionary<string, object?> { ["@s"] = i, ["@id"] = i });

// ✅ SQL batch (statement list, one transaction):
db.ExecuteBatchSQL(updateStatements);
db.Flush();

// ✅ SQL-free batch (typed keys and values; no SQL text at all):
db.UpdateBatch("t", operations);   // List<(string KeyColumn, object? KeyValue, Dictionary<string, object> Values)>
db.DeleteBatch("t", keys);         // List<(string KeyColumn, object? KeyValue)>
db.Flush();
```

Both `UpdateBatch` and `DeleteBatch` return the number of rows changed. The key column must be the
primary key or carry an index for the batch to resolve through the engine's direct locate paths — an
unindexed key column still works, through a predicate fallback. On a fixed-width table with a primary
key and ascending keys they reach the same contiguous, single-range-write fast path the SQL route uses.

**Measured (same-engine attribution, three-arm paired protocol, `docs/performance/WORKLOG.md`
sessions 45–48): the SQL-free route is 1,5–3,5× the SQL batch route on the fair no-PK shape, 1,53× on
UPDATE and 1,91× on DELETE in the encrypted default posture, and 1,35× / 1,16× on the no-PK `docs`
job. It is the same engine doing the same work; what differs is the per-statement text layer. Ranges
straddle on isolated slow reps, so treat those as medians rather than floors.**

**`DELETE` index maintenance is deferred by default (v2.1).** A DELETE writes only the durable
tombstone and skips its per-key index removal; the primary-key B-tree is rebuilt from the data file
(dropping tombstones) on reopen — or, if `DeferredDeleteIndexThreshold` is crossed (default 100,000,
deliberately high), at the next non-transactional delete. Readers are unaffected — a point lookup
treats a tombstoned position as absent and a re-INSERT of a deleted key still succeeds. Measured as a
same-session interleaved A/B on the random-key delete workload: DELETE **1.92×** faster plaintext and
**1.33×** in the encrypted default. The observable difference is that `GetHashIndexStatistics` counts
tombstoned entries until the index is rebuilt; set `DatabaseConfig.EnableDeferredDeleteIndexes = false`
for the eager behaviour.

### 7.3.4 Provider write paths (ADO.NET, EF Core, linq2db)

Measured by `tests/benchmarks/SharpCoreDB.Benchmarks.ProviderPaths` (Spec 019 T022, #1135): encrypted
single-file database, 500 rows per operation, median of 5 reps, ARM64 X2 Elite, .NET 11.0.1;
provisional on a NOISY box. Ratios are same-run and paired per rep; the archive is
`tests/benchmarks/SharpCoreDB.Benchmarks.ProviderPaths/results/provider_paths_t022.json`.

| Provider path | INSERT ops/s | UPDATE ops/s | DELETE ops/s |
|---|---:|---:|---:|
| ADO.NET literal SQL per row, one transaction | 2,406 | 4,410 | 5,309 |
| ADO.NET parameterised SQL per row, one transaction | 1,968 | — | — |
| ADO.NET `ExecuteBatchPrepared` (one UPDATE/DELETE template) | — | 2,500 | 6,565 |
| EF Core `SaveChanges` (tracked Add/Modify/Remove) | 1,740 | 1,520 | 2,216 |
| linq2db per-row `Insert` in one transaction | 3,884 | — | — |
| linq2db `BulkCopy` (`BulkCopyType.MultipleRows`) | 6,758 | — | — |

**Rules of thumb for provider callers:**

1. **linq2db batch ingestion:** use `BulkCopyAsync` / `InsertBatchAsync` rather than row-by-row
   `Insert` — multiple-row bulk copy measured **1.87x** the per-row loop (5/5 reps faster). The
   adapter already defaults `ProviderSpecific` bulk copy to `BulkCopyType.MultipleRows`.
2. **ADO.NET loops:** wrap multiple writes in one explicit transaction so the provider flushes once at
   commit instead of after every row. For bulk DELETE, `SharpCoreDBConnection.ExecuteBatchPrepared`
   measured **1.20x** a transaction-wrapped literal loop (4/5 reps; directional); on encrypted
   single-file storage its UPDATE path measured **0.57x** (5/5 slower), so do not assume prepared
   UPDATE wins on every layout — measure it.
3. **EF Core `SaveChanges` is the unit-of-work path:** its 1,740 / 1,520 / 2,216 ops/s are 0.71x /
   0.35x / 0.44x of a transaction-wrapped ADO literal loop for INSERT / UPDATE / DELETE because of
   change tracking and per-entity SQL generation. For large loads use a bulk route (`InsertBatch`,
   `BulkCopyAsync` or `ExecuteBatchPrepared`) instead of tracking thousands of entities in one
   `SaveChanges`.
4. **Parameterisation is not a free win on single-file writes:** per-row parameterised INSERT was
   **0.80x** literal INSERT (5/5 reps slower) and parameterising EF Core `SaveChanges` was rejected
   after measuring 1.50x slower UPDATE and 1.26x slower DELETE (literal faster). EF Core therefore
   keeps its literal SQL generation; do not hand-parameterise a single-file hot loop expecting a
   speedup — benchmark the shape.

### 7.3.5 Opt-in EventCounters and the mixed workload benchmark

The engine exposes process-wide `EventCounters` on the EventSource named **`SharpCoreDB`** (additive; inert until a
listener enables the source — no listener means no event emission and no allocation on the hot path):

| Counter | Unit | What it measures |
|---|---|---|
| `record-cache-hits` / `record-cache-misses` | hits / misses | append-only record read cache page lookups |
| `record-cache-evictions` | pages | per-file LRU / clear/drop evictions |
| `plan-cache-hits` / `plan-cache-misses` | hits / misses | query plan cache `GetOrAdd` |
| `index-usage-cache-hits` / `index-usage-cache-misses` | hits / misses | catalogue index-name cache resolution |
| `statement-lock-waits` | waits | contended `ExecuteSQL` statement-lock waits |
| `select-count` / `insert-count` / `update-count` / `delete-count` | ops | statement counters (existing) |

Collect them with `dotnet-counters monitor --process-id <pid> --counters SharpCoreDB`, or in-process with an
`EventListener` that enables source `SharpCoreDB` with `EventCounterIntervalSec` (in-process payloads are
`System.Diagnostics.Tracing.EventPayload`, a generic dictionary).

**Mixed 70% read / 20% update / 10% delete benchmark:**

```powershell
tests\benchmarks\SharpCoreDB.Benchmarks.Comparative\bin\Release\net11.0\SharpCoreDB.Benchmarks.Comparative.exe --mixed
```

Defaults: 500 rows, 2,000 ops/rep, 3 reps, one warm-up, 3 reps, one transaction per rep on both arms. Override with
`SHARPCOREDB_MIXED_ROWS`, `SHARPCOREDB_MIXED_OPS`, `SHARPCOREDB_BENCH_REPS`; archives land in
`tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/mixed_workload_*.json` with workload metadata, per-rep
results, the same-run SQLite ratio and observed EventCounters. Measured 2026-12-30 (ARM64 X2 Elite, .NET 11.0.1,
NOISY, provisional): SharpCoreDB encrypted product-default median **1,307 ops/s** vs plaintext SQLite prepared
commands **335,531 ops/s** (paired median ratio 0.0039x). The record cache hit 62% of lookups and the plan cache
99.9%; the gap is the per-statement SQL/parameter execution path on the default single-writer Directory layout, not
cache misses. Treat this mode as a reproduction harness and an honest baseline for the next optimization round.
Later rounds moved the same-shape mixed number from 0,0039x to 0,0325x (round 2 AST/parameterized PK DML) and
then 0,1687x (round 3 authoritative PK miss; §7.12–§7.13); the 0,0039x archive above is the T026 baseline of
record, not the current status. See `SPEC019_T025_RECORD_READ_CACHE.md` §5 for the T025 follow-up that fixed the
per-record cache-invalidation regression on the fair-PK UPDATE/DELETE cells.

---

## 7.4 The v2.0 fast-path machinery (what changed)

Understanding this lets you write code that *hits* the fast paths:

| Mechanism | What it does | Commit |
|-----------|--------------|--------|
| **No debug file I/O** | Removed unconditional `File.AppendAllText` to `D:\*.log` on every SELECT/execute/transaction/INSERT — the single biggest v1.x read bottleneck | `e877375a` |
| **`SimpleSelectPlan` zero-reparse fast path** | Simple `SELECT … WHERE key = @p` plans resolve from cache without re-lexing | `78a418ba` |
| **Compiled regexes** | All hot-path regexes precompiled (batch update/delete parsing, provider detection) | `78a418ba`, `0fc34a95` |
| **Cached DI (`IGraphRagProvider`)** | No per-call `GetService` lookup in `GetSharedSqlParser` | `78a418ba` |
| **Regex-free `NormalizeSql`** | Plan-cache key generation no longer uses regex | `78a418ba`, `0fc34a95` |
| **Keyed `HashIndex.Add/Remove`** | Index maintenance operates on the key only — no full row copy | `09a5b865` |
| **No row copies in `UpdateMultiple`** | Removed `new Dictionary(row)` copying on the batch-update path | `09a5b865` |
| **`LookupPositionsUnsafe`** | No-copy position lookup under an explicit write-lock contract | `0fc34a95` |
| **`ExecuteQueryFast` + allocation short-circuit** | Precompiled regexes + `NormalizeSql` that bails out when no substitution is needed | `0fc34a95` |
| **Provider fast paths** | `OPTIONALLY` keyword check avoids full parse per `ExecuteReader`; span-based single-file/sqlite_master detection | `18c3c1d3` |
| **`ExecuteQueryStruct` + `VariableLengthSchema` cache** | First-class zero-alloc SQL reads; column layout cached, not re-parsed per row | `74756521` |
| **Fixed-offset numeric WHERE fast path** | Numeric predicates skip the generic comparator; `Vector<T>` SIMD batch filters for Integer/Long columns | `68e0f38f` |
| **Native AOT readiness** | AOT-safe type conversion, `[RequiresDynamicCode]` annotations, source-gen DTOs/JSON | `aa9738cd` |

## 7.5 SIMD analytics — where SharpCoreDB is in a class of its own

The columnar engine stores each column as a contiguous array of scalars and evaluates
aggregates with `Vector<T>` (auto-vectorized `Sum`/`Min`/`Max`, AVX2/AVX-512/NEON where
available, scalar fallback otherwise). Measured results on the reference machine:

| Workload | SharpCoreDB | SQLite | Speedup |
|----------|------------|--------|---------|
| `GROUP BY` SUM over 10M rows | ~2 ms | ~1,300 ms | **~682x** |
| `COUNT(*)` / `MIN` / `MAX` / `AVG` over 10M rows | ms-scale | seconds-scale | 100s of x |

### 7.5.1 Use columnar storage for analytic tables

```sql
-- Declare the table columnar:
CREATE TABLE telemetry (
  ts     DATETIME,
  metric INTEGER,
  value  REAL,
  site   TEXT
) STORAGE = COLUMNAR;

-- Hash index over the grouping key for fast group resolution:
CREATE INDEX idx_telemetry_metric ON telemetry (metric);
```

### 7.5.2 Numeric predicates use SIMD batch filtering

For wide tables, a `WHERE score > @min` predicate is evaluated with SIMD compares over whole
column vectors before any row is materialized:

```csharp
// ⭐ This pattern benefits from the v2.0 SIMD numeric filter fast path:
foreach (var row in db.ExecuteQueryStruct(
    "SELECT * FROM telemetry WHERE score > @min AND site = @site",
    new Dictionary<string, object?> { ["@min"] = 99.9, ["@site"] = "us-east" }))
{
    // ...
}
```

**Guidance:**

- Prefer **numeric** predicates on the hot path (Integer/Long/Real) — they use the SIMD filter.
- Put the most selective predicate first in the `WHERE` clause; the early-WHERE in the columnar
  scan prunes rows before column materialization.
- Keep the scan column narrow (`SELECT score` rather than `SELECT *`) when you only need a
  handful of columns — columnar storage makes this nearly free.

## 7.6 Vector search

HNSW index + SIMD distance kernels (cosine, euclidean, dot). On the reference machine:
~9,200 QPS at 8 threads with p50 ≈ 0.53 ms over 10M+ vectors. The engine adapts its SIMD width
to the CPU (`Vector256`/`Vector512`/NEON) instead of crashing when AVX-512 is absent.

```csharp
// Query vectors with SQL:
var rows = db.ExecuteQuery(
    "SELECT id, distance FROM vectors ORDER BY embedding <-> @q LIMIT 10",
    new Dictionary<string, object?> { ["@q"] = queryEmbedding });

// Or via the VectorSearch package API with explicit top-K.
```

See [`docs/Vectors/PERFORMANCE_TUNING.md`](../Vectors/PERFORMANCE_TUNING.md) for index
parameter tuning (`M`, `efConstruction`, `efSearch`).

## 7.7 Configuration knobs that affect performance

| Knob | Effect |
|------|--------|
| `DatabaseConfig.NoEncryptMode = true` | Removes AES-256-GCM per-record cost (use on already-encrypted volumes / benchmarks) |
| `DatabaseConfig.EnableDeferredDeleteIndexes` (default `true`) | Defers DELETE index maintenance to the reopen rebuild — **1.92×** on random-key deletes (same-session A/B). Set `false` for eager maintenance (keeps `GetHashIndexStatistics` exact between deletes) |
| `DatabaseConfig.DeferredDeleteIndexThreshold` (default 100,000) | Deferred DELETE keys that may accumulate before the PK B-tree is rebuilt. ⚠️ the rebuild is a **full O(n) index pass**, so keep it high relative to your delete rate — a low value cancels the deferral win (measured: **294K → 70K** ops/s when a 10,000-delete batch crossed a 10,000 threshold) |
| `DatabaseConfig.EnableBufferedAppends` (default `false`) | Single-row INSERTs share the append buffer — one open/write/close per flush boundary instead of per row (**~512 µs → ~4.5 µs** per 64-byte record; **25×** end-to-end). Bounds via `AppendBufferFlushThresholdBytes` / `AppendBufferFlushIntervalMs` |
| WAL durability batching (`Flush()` / `Commit(force: false)`) | Groups fsyncs; dramatically raises write throughput at the cost of a tiny durability window |
| Append-only vs page-based storage engine | Choose per workload (append-heavy vs update-heavy) |
| `STORAGE = COLUMNAR` | For analytic tables |
| `QueryPlanCache` capacity | A larger working-set capacity avoids cache eviction for hot statements |
| `PreparedStatements` (`db.Prepare(sql)` → `ExecutePrepared`/`ExecuteCompiledQuery`) | Compile once, execute many — removes parse + plan costs from the loop |
| Collation `BINARY` | The only collation eligible for SIMD byte-compare paths |
| Hash index on the lookup key | O(1) point access; enables the Direct/StructRow fast path |
| **.NET GC mode: `DOTNET_gcServer=1`** | On a many-core host the workstation GC leaves most of the write path's allocation on one collector thread. Measured on an 8-core box, .NET 11 GA, same binary: INSERT **359.637 / 347.407 / 343.264** ops/sec against **~200.000** with the default workstation GC (**~1,75×**), READ **+20%**, and the write-path gate's INSERT cell read **0,65×** against its baseline (`= 1,54× faster`). Costs memory — server GC keeps a heap per core — so it is a server/benchmark setting, not an embedded default. `SharpCoreDB.Server` already sets it in its Dockerfile (`ENV DOTNET_gcServer=1`); set it as an environment variable or in your app's `runtimeconfig.json` (`System.GC.Server`). |

**Not a knob, measured:** forcing more collections (`DOTNET_GCgen0size` well below default) raised neither throughput nor
stability, and `DOTNET_TieredCompilation=0` did not change the UPDATE cell's behaviour — neither is a tuning lever for this
engine. The write path is dominated by per-operation allocations on the order of **1 kB per UPDATE** (parse ~528 B,
engine-write ~302 B, row-locate-index ~279 B, `SHARPCOREDB_MAIN_PROFILE_UPDATE=1`), which is why the GC mode moves the
numbers and a micro-tuned JIT does not.

## 7.8 Query-writing rules of thumb

1. **Parameterize everything.** Parameterized statements hit the plan cache; string-built SQL
   does not. Positional `?` placeholders fall back to the legacy binder in v2.0 — prefer
   `@name` for the fast path.
2. **Reuse `IDatabase` instances** and prepared statements across calls.
3. **Batch writes** — never one statement per row in a loop when `InsertBatch` /
   `UpdateMultiple` / `ExecuteBatchSQL` fit.
4. **Keep hot SELECTs simple.** The zero-reparse fast path covers `SELECT … FROM t WHERE
   key = @p` shapes. Complex joins/subqueries parse normally — fine, but don't put them in
   per-request loops without a prepared statement.
5. **Don't `SELECT *` in a hot loop** unless you need every column; fetch only what you consume.
6. **Use `ExecuteQueryStruct` / `FindByPrimaryKey`** for read loops — that is the v2.0 headline path.
7. **Turn off encryption during development** when the volume is already encrypted — it is real,
   measurable write-path cost.
8. **Measure on the target machine.** Numbers vary by CPU/SIMD width, RAM, and storage. Use
   `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative` (Release) and the result JSONs.

## 7.9 Reproducing the benchmarks

```bash
cd tests/benchmarks/SharpCoreDB.Benchmarks.Comparative
dotnet run -c Release
```

The harness prints ops/sec for SharpCoreDB (SQL / Direct / StructRow), SQLite, and LiteDB and
writes a timestamped JSON to `results/`. Every v2.0 work package was validated against this
harness, and the two-run final ranges are recorded in §7.1.

## 7.10 Historical: v2.1 plan snapshot (superseded by §7.11–§7.14)

> This table is the plan as written for the v2.1 line. Current v2.3.22 outcomes after the Spec 019 epic
> and the T025 follow-up are in §7.1, §7.11–§7.14 and `docs/performance/WORKLOG.md`.

| Item | Expected win |
|------|--------------|
| **DELETE fast path — landed (v2.1)** | Deferred index maintenance (default on) cut random-key DELETE to **2.19×**/1.19× (plaintext/encrypted); the remaining gap is the tombstone write plus per-statement overhead |
| **Single-statement SQL ladder** | The SQL layer still adds ~25 µs/row over the direct API on one-row statements; the remaining cost is spread across per-statement parsing and plan-cache work |
| **.NET 11 / C# 15** | Runtime-native async, AVX-VNNI-512/SVE2, SIMD lane APIs, Zstandard, Decimal32/64/128 — free speedups in hot paths |
| **AOT interface-dispatch improvements** — **measured 2026-10-09: no win** | The .NET 11 dispatch helper is *documented* to speed interface-heavy paths, but on this harness native AOT is **at or behind the JIT on 12 of 16 cells** (SQLite's own cells on the same rig read 0,98–1,01), so no AOT profile is recommended — publish AOT for deployment size and startup, not throughput. Per-cell table and both harness defects the measurement exposed: [`../BENCHMARK_RESULTS.md`](../BENCHMARK_RESULTS.md) §NativeAOT · [BEAT plan §S4](../performance/BEAT_SQLITE_ALL_AXES_PLAN.md) |

Track progress in [`docs/performance/V2_PERFORMANCE_PLAN.md`](../performance/V2_PERFORMANCE_PLAN.md).

## 7.11 Spec 019 SQLite performance parity — outcomes (v2.3.22, 2026-12-30)

Epic [#1116](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1116) (spec
`specs/019-sqlite-performance-parity/`) delivered the low-risk cuts below on the **v2.3.22 / .NET 11** line.
**Every benchmark verdict is provisional**: the ARM64 Snapdragon X2 Elite reference box stayed NOISY (`WSearch`
running, balanced power plan, non-elevated shell) throughout; ratios are same-run paired medians with ranges and
two-sided sign tests, never cross-session absolutes. The published 2026-12-30 ARM64 report and its addenda keep the
old numbers as history; the T006 baseline/protocol is in
[`SPEC019_BASELINE_AND_THRESHOLDS.md`](../performance/SPEC019_BASELINE_AND_THRESHOLDS.md) and
[`MEASUREMENT_PROTOCOL.md`](../performance/MEASUREMENT_PROTOCOL.md).

| Area / task | What changed | Measured outcome (provisional) | Evidence |
|---|---|---|---|
| READ (T005–T009, T012) | PK-name cache, connection-scope cache, simple-SELECT cuts | R1 allocation 1,872.6 → 992.0 B/op (ceiling 1,000); T012 READ 1.04x (0.75–1.31, p=0.45 undecided) — not claimed a win | `SPEC019_T012_READ_VERDICT.md` |
| INSERT (T013–T017) | Removed automatic PK hash index, batch key-slice reuse/capacity, per-batch INSERT validation plan | INSERT **1.31x** (1.02–1.49, 24/24, p=1.19e-7) vs SQLite; engine at-rest 621 → 536 B/row; T016 batch engine span API is design-only (owner-gated) | `SPEC019_T017_INSERT_VERDICT.md`, `SPEC019_T016_BATCH_ENGINE_INSERT_DESIGN.md` |
| At-rest UPDATE/DELETE (T018–T021) | Batch-wide plaintext scratch + span sealing in encrypted contiguous UPDATE; audited existing non-decrypt deferred-delete proof | Flush attribution 0.0 ms (`db-flush`/`wal-flush`); UPDATE allocation 593.8 → 425.2 B/op; T021 UPDATE **1.44x** (0.46–2.45, 18/24) and DELETE **1.95x** (0.32–3.37, 23/24) with wide slow tails | `SPEC019_T018_AT_REST_TAX_VERDICT.md`, `SPEC019_T019_ENCRYPTED_UPDATE_ALLOC.md`, `SPEC019_T021_UPDATE_DELETE_VERDICT.md` |
| Provider paths (T022) | Documented promoted paths; EF parameterisation experiment measured and reverted | linq2db `BulkCopy` 1.87x per-row Insert (5/5); EF `SaveChanges` 0.71x/0.35x/0.44x of an ADO transaction loop; parameterised ADO insert 0.80x literal and EF parameterisation 1.50x slower UPDATE — literal kept | `SPEC019_T022_PROVIDER_WRITE_PATHS.md` |
| WHERE/scan (T023) | Compile WHERE once per scan; compiled condition tree evaluates directly on `StructRow` (no per-row dictionary); `StructRow` NULL serialisation fixed; unbound `@param` throws | `ExecuteQueryFast` 15 → 20 ops/s (1.33x), allocation 23.57 → 19.28 MB/scan (2,357 → 1,928 B/scanned row, −18.2%); 45-case R12 parity + 2,100 B/scanned-row canary green | `SPEC019_T023_COMPILED_WHERE.md` |
| Projection (T024) | `StructRow.CopySelectedValuesBoxed` + `QueryExecutor` projected ordinals | Narrow projection 3,550.6 vs full 3,760.6 B/row (−5.6%); `StructRow` materialisation dominates; 10-case R12 parity + allocation canary green | `SPEC019_T024_PROJECTION_DECODE.md` |
| Read cache (T025) | Per-file LRU instead of whole-file clear; batch append/overwrite/tombstone/flush paths invalidate their enclosing touched span once per batch (wide spans fall back to whole-file invalidation) | R13 correctness (mixed 70R/20U/10D with reopen, tight capacity, append/overwrite) + existing 11 cache tests green; follow-up regression test + fair-PK UPDATE/DELETE restored (see T025 follow-up); mixed mode report below | `SPEC019_T025_RECORD_READ_CACHE.md` |
| Observability + mixed (T026) | Opt-in `SharpCoreDB` EventCounters (`record-cache-*`, `plan-cache-*`, `index-usage-cache-*`, `statement-lock-waits`); `--mixed` 70R/20U/10D mode | Mixed: SharpCoreDB median **1,307 ops/s** vs plaintext prepared SQLite **335,531 ops/s** (paired ratio **0.0039x**); record cache 62% hit / 0 evictions, plan-cache hits 3,357/misses 3 — bottleneck is per-statement SQL/parameter execution, not caches | `SPEC019_T026_EVENTCOUNTERS_MIXED.md`, archive `mixed_workload_t026.json` |
| Structural options (T027/T028) | Design notes only — **owner-gated, no implementation**: integer PK rowid-like key; DELETE slot reuse and PageBased evaluation | No code; recommendations: do not start rowid format work without owner go/no-go and a target workload; keep AppendOnly/fixed-width default, PageBased not prioritized without evidence | `SPEC019_T027_INTEGER_PK_DESIGN_NOTE.md`, `SPEC019_T028_DELETE_SLOT_REUSE_PAGEBASED.md` |

**Caveats kept explicit:** the 4.67x encryption-tax figure quoted in earlier discussions was a fast/slow-mode artefact
(see `SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`); at-rest tax is now reported as paired ranges
(1.2–1.9x on identical fixed-width arms). No benchmark in this epic claims a cross-session win; READ remains
provisionally undecided and the mixed SQL path is unflatteringly far behind prepared plaintext SQLite. No encryption,
WAL/FullSync durability, fixed-width default, on-disk format or public API contract was weakened; no version bump,
pack or publish was performed by the epic. Full task detail: [`docs/performance/WORKLOG.md`](../performance/WORKLOG.md)
and [`docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`](../benchmarks/ARM64_X2_ELITE_2026-12-30.md).

## 7.12 Spec 019 round 2 — parameterized DML fast path (v2.3.22, 2026-12-30)

Round 2 ([#1116](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1116), tasks T031–T033, issues #1149–#1151)
attacked the dominant cost left by T022/T025: repeated parameterized SQL DML. The detailed evidence is in
[`SPEC019_ROUND2_PARAMETERIZED_DML.md`](../performance/SPEC019_ROUND2_PARAMETERIZED_DML.md).

| Change | What it does | Deterministic / profile evidence (provisional NOISY box) |
|---|---|---|
| T031 AST cache + PK UPDATE | Bounded cache (128 exact templates) of parsed `InsertNode`/`UpdateNode`/`DeleteNode` trees; simple `pk = @param` UPDATE converts the parameter and uses `Table.UpdateMultipleStructured` (PK B-tree locate + in-place patch) instead of re-parsing a ~302 KB AST and scanning every row | Probe: parameterized UPDATE **470 → 37,274 ops/s** and **1,180,609 → 8,794 B/op** (literal 28,899 ops/s / 8,205 B/op in the same probe); complex/non-PK/alias/computed shapes keep the AST/binder fallback |
| T032 PK DELETE | Simple `DELETE FROM t WHERE pk = @param` converts the key and uses `Table.DeleteBatchStructured`, with `SqlForeignKeyEnforcement.BeforeDelete` preserving CASCADE/RESTRICT; every other DELETE shape keeps the binder/text path | Probe: parameterized DELETE **3,446 → 43,555 ops/s** and **166,692 → 3,730 B/op**; cascade/restrict/text-PK/NULL tests green |
| T033 verification | New `ParameterizedDmlFastPathTests` (6, including ≤50,000 B/op allocation canary), full core + provider suites, mixed/provider benchmark archives, docs | Full core **10,957 / 0 failed / 1 documented skip**; EF Core **337/337**; linq2db **99/99**. Mixed 70R/20U/10D archive `mixed_workload_20261230_160224.json` (16 reps): SharpCoreDB median **12,805 ops/s**, SQLite same-run 393,988, ratio **0.0325x** (T026's 3-rep archive: 1,307 ops/s / 0.0039x — cross-run move provisional; same-run ratio is the quotable figure). Provider archive `provider_paths_20261230_160836.json`: ADO batch UPDATE 4,085 vs 2,500, DELETE 23,459 vs 6,565. |

**Caveats kept explicit:** the mixed workload is still ~0.03x of SQLite's prepared plaintext commands
(per-statement SQL/lock/transaction overhead); literal DML still pays the text path; the remaining levers
(literal DML plan reuse, broader provider prepared-statement fast paths) are next-round work. No on-disk format,
encryption, durability, fixed-width default, SQL surface or public API change was made.

## 7.13 Spec 019 round 3 — authoritative primary-key miss fast path (v2.3.22, 2026-12-30)

Round 3 ([#1116](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/1116), tasks T034–T035, issues #1152–#1153)
fixed a hot point-read defect exposed by the round-2 mixed workload: a simple primary-key equality `SELECT` on a
missing or deleted key fell through to a full table scan. Detailed evidence is in
[`SPEC019_ROUND3_POINT_LOOKUP.md`](../performance/SPEC019_ROUND3_POINT_LOOKUP.md).

| Change | What it does | Deterministic / profile evidence (provisional NOISY box) |
|---|---|---|
| T034 authoritative PK miss | `Table.TryResolvePrimaryKeyLookupKey` converts a simple PK equality to the exact B-tree key; `TrySelectIndexedPointLookup` and `SelectInternal` return an empty result on a Columnar PK miss or tombstoned/superseded slot instead of scanning the whole table. Numeric/boolean parameters avoid a second key allocation; SQLite affinity literals (`'1.0'`, `' 1 '`, `'abc'`), non-binary collations and PageBased keep the legacy predicate path. | Same-shape probe (500 rows, 100 pending deletes, 1,000 point reads): deleted-key parameterized `SELECT` **386.7 ms / 242,644 B/op → 2.4–2.6 ms / 216 B/op**; live-key read unchanged (~866–903 B/op). Allocation canary `PrimaryKeyMissingLookupTests` red before (242,644 B/op vs 25,000 ceiling), green after. |
| T035 verification | 6 new tests (`PrimaryKeyMissingLookupTests`), full core + provider suites, coverage, mixed archive, docs | Full core **10,965 / 0 failed / 1 documented skip** (includes the 2 `SingleFileRowAliasingTests` for #1155); allocation category sequential **25/25**; EF Core **337/337**; linq2db **99/99**; coverage **PASS 65.20%** (97,384 lines / 63,490 covered; core 72.01%); CI solution build 0 errors. Mixed 70R/20U/10D 16-rep final archive `mixed_workload_20261230_164606.json`: SharpCoreDB median **52,630 ops/s** (32,539–62,379), same-run SQLite median **311,969 ops/s** (99,229–329,728), paired ratio **0.1687x**; same-session check archive `mixed_workload_20261230_163318.json`: 51,868 ops/s / 243,959 / **0.2126x** (shows SQLite reference jitter; SharpCoreDB median stable ~52k). Prior round-2 archive: 12,805 ops/s / 0.0325x — cross-run move provisional. |

**Caveats kept explicit:** the mixed workload is still ~0.17–0.21x of same-run prepared plaintext SQLite; the
remaining levers are literal DML plan reuse, broader provider prepared-statement promotion and remaining
per-statement UPDATE/DELETE overhead. No on-disk format, encryption, durability, fixed-width default, SQL surface
or public API change was made; no version bump, pack or publish was performed by this round.

## 7.14 Final fair-PK status after the T025 cache-invalidation fix (v2.3.22, 2026-12-30 late)

The afternoon fair-PK rerun exposed a real regression in the first T025 implementation (`f451f5d6`): batch
writers called `InvalidateRecordReadCacheRange` in a loop for every record. The fair-PK READ phase warms the
record cache, so the following 10,000-row UPDATE/DELETE batches paid 10,000 path lookups, generation bumps and
page-stamp writes. Commit `469ee272` makes the batch writers compute their enclosing touched byte span once and
invalidate that span once; a wide span falls back to the pre-T025 whole-file O(1) invalidation, while single or
sparse writes keep bounded range invalidation. No on-disk format, encryption, durability, fixed-width default,
public API or package version changed.

NOISY-box warm-up plus three 16-rep `--pk-default` runs (median of per-run paired ratios; same-run SQLite
reference; archives committed in `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/`):

| Cell | Before fix (T025 per-record loop) | After fix (`469ee272`) | Pre-T025 control (`e1cb839d`) | Morning T021 (`4f0925bb`) |
|---|---:|---:|---:|---:|
| INSERT | 1.254x | 1.139x | 1.150x | 1.17x |
| READ | 1.050x | 1.035x | 1.071x | 1.08x |
| UPDATE | **0.720x** | **1.085x** | **1.098x** | 1.44x |
| DELETE | **1.095x** | **1.790x** | **1.769x** | 1.95x |

Absolute run-medians after the fix: INSERT 836,740 vs SQLite 744,521; READ 624,367 vs 623,029; UPDATE 1,548,946
vs 1,487,895; DELETE 3,295,544 vs 1,881,467 ops/s. The after-fix UPDATE/DELETE cells match the pre-T025 control;
the remaining difference from the morning T021 run is within the NOISY box's cross-run drift (the morning commit
itself measured 1.22x UPDATE / 1.84x DELETE when rerun on this afternoon's machine). The epic's later rounds
targeted other shapes and produced large wins there — parameterized UPDATE ~470 -> ~37,000 ops/s, parameterized
DELETE ~3,400 -> ~43,000 ops/s, mixed workload 0.0039x -> 0.1687x SQLite, deleted-key point read ~387 ms -> ~2.4 ms
(§7.11–§7.13) — while INSERT/READ fair-PK stayed at the morning level. No cross-session absolute number is a
verdict; a 24-rep QUIET-box confirmation remains required before any final performance claim.

Verification after the fix (latest after the Functional UNWRAP fix, docs audit and five-suite coverage update):
full core suite **10,966 total / 0 failed / 1 documented skip**; coverage
`tools/measure-coverage.ps1 -Floor 0.18 -Filter 'Category!=Debug&Category!=Manual&Category!=Performance&Category!=Allocation'`
**PASS 65.48%** (97,416 lines / 63,785 covered over five suites; core 72.02%; Functional 67.53%; EF Core
337/337; linq2db 99/99); Functional **99/99**, Functional.Dapper 3/3, Functional.EntityFrameworkCore 3/3;
`SharpCoreDB.CI.slnf` build 0 errors; `dotnet format whitespace --verify-no-changes` on changed C# files clean;
SonarCloud PR #1158 gate **OK** at `650a5621` (A/A/A, 0 open vulnerabilities, 0.0% new duplication, 100% hotspots
reviewed). The T025-fix run itself measured 65.21% (97,407 / 63,516) before the new Functional test and suite
were added. Full evidence: `docs/performance/WORKLOG.md`, `docs/performance/SPEC019_T025_RECORD_READ_CACHE.md` §5,
`docs/performance/DOCUMENTATION_AUDIT_2026-12-30.md`, `docs/CHANGELOG.md` `[Unreleased]`.



