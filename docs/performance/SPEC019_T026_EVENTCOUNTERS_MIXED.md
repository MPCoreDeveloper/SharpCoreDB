# Spec 019 T026 — opt-in EventCounters and mixed 70R/20U/10D benchmark

Issue: #1139 (epic #1116, User Story 5, audit item 13). Date: 2026-12-30.
Status: **implemented; listener test + mixed benchmark archive green; provisional on NOISY box**.

## 1. EventCounters

`src/SharpCoreDB/Diagnostics/DatabaseEventSource.cs` (EventSource name `SharpCoreDB`) adds additive
`IncrementingEventCounter` counters beside the existing statement counters. With no listener, `Increment()` is a
plain allocation-free counter increment with no event emission (verified by the existing allocation canaries and the
listener test); no public API or package change.

| Counter | Unit | Hook site |
|---|---|---|
| `record-cache-hits` | hits | `Storage.RecordReadCache.TryReadRecordFromCache` valid page |
| `record-cache-misses` | misses | `TryReadRecordFromCache` missing/stale page |
| `record-cache-evictions` | pages | per-file LRU eviction + `ClearPages`/drop |
| `plan-cache-hits` / `plan-cache-misses` | hits / misses | `Services.QueryPlanCache.GetOrAdd` |
| `index-usage-cache-hits` / `index-usage-cache-misses` | hits / misses | `Table.IndexUsage.ResolveCatalogueIndexNames` |
| `statement-lock-waits` | waits | `DatabaseExtensions.ExecuteSQL` contended `Monitor.TryEnter` on `_statementLock` |
| existing `select-count` / `insert-count` / `update-count` / `delete-count` | ops | unchanged |

Collect out-of-process with `dotnet-counters monitor --process-id <pid> --counters SharpCoreDB` or in-process with an
`EventListener` enabling source `SharpCoreDB` and `EventCounterIntervalSec` (in-process payload is
`System.Diagnostics.Tracing.EventPayload`, which implements `IDictionary<string, object?>`; non-generic
`IDictionary` is the out-of-process shape).

Test: `tests/SharpCoreDB.Tests/EventCountersTests.cs` enables source `SharpCoreDB`, runs reads/updates over an
AppendOnly page-cached database, and asserts the listener sees `record-cache-hits`, `record-cache-misses`,
`plan-cache-hits`, `plan-cache-misses`, `index-usage-cache-hits`, `index-usage-cache-misses`. Green (2.6 s test;
EventCounter timer emits on a ~1 s cadence).

## 2. Mixed workload mode

`tests/benchmarks/SharpCoreDB.Benchmarks.Comparative --mixed`
(new `MixedWorkloadBenchmark.cs`, dispatch in `Program.cs`). Defaults: 70% read / 20% update / 10% delete, 500 rows,
2,000 ops/rep, 3 reps, one warmup, concurrency 1, one storage transaction per rep on both arms (commit included).
Environment overrides: `SHARPCOREDB_MIXED_ROWS`, `SHARPCOREDB_MIXED_OPS`, `SHARPCOREDB_BENCH_REPS`; honours
`SHARPCOREDB_BENCH_TEMP`. Archive JSON under `results/mixed_workload_*.json` with workload metadata (weights, rows,
ops, warmup, reps, concurrency, transaction mode), per-rep results, same-run SQLite ratio and observed EventCounters.

Arms: encrypted product-default SharpCoreDB (`DatabaseFactory` default config) and plaintext Microsoft.Data.Sqlite
reusing prepared commands (clearly labelled measurement-only).

Result (final run, `results/mixed_workload_t026.json`, ARM64 X2 Elite, .NET 11.0.1, NOISY):
- SharpCoreDB median **1,307 ops/s** (1,224–3,029), SQLite median **335,531 ops/s** (106,577–437,388); paired median
  ratio **0.0039x**. Same-run SQLite variance is large; the direction is unambiguous (prepared plaintext SQLite
  commands vs SharpCoreDB per-statement SQL/parameter path).
- EventCounters snapshot: `record-cache-hits` 1,842 / misses 1,120 / evictions 0, `plan-cache-hits` 3,357 / misses 3,
  `index-usage-cache-hits` 3,959 / misses 3, `statement-lock-waits` 0, `select-count` 3,360, `update-count` 958,
  `delete-count` 479 (warmup included in cumulative counters; recorded reps are 70/20/10 exactly).

Honest reading: the engine's per-statement SQL execution path on the product-default single-writer Directory layout
is ~2 orders of magnitude below prepared SQLite on this mixed shape; record/plan/index caches are warm and not the
bottleneck (62% record-cache hit rate, 99.9% plan-cache hit). This is recorded as a real finding for T029 and future
optimization, not hidden by the benchmark.

## 3. T025 coordination

T025 used this mode/archive to report cache hit/evict/throughput and pure-arm checks; see
`SPEC019_T025_RECORD_READ_CACHE.md`. No pure read/write regression in `RecordReadCacheTests` (11/11) or the R13
suite (3/3); full core suite/coverage gate recorded in T030.
