# Spec 019 T022 — provider write paths (ADO.NET, EF Core, linq2db)

Issue: #1135 (epic #1116, User Story 5). Date: 2026-12-30.
Status: **profiled and promoted in documentation; no provider API change** (one EF Core experiment was
measured and rejected — see §4).

## 1. Question and method

T022 asks where the provider layers (ADO.NET, EF Core `SaveChanges`, linq2db) sit relative to each
other and to the engine's raw/prepared/batch write paths, and to promote the fastest safe path.

New reproducible harness: `tests/benchmarks/SharpCoreDB.Benchmarks.ProviderPaths`.

```powershell
dotnet build tests\benchmarks\SharpCoreDB.Benchmarks.ProviderPaths\SharpCoreDB.Benchmarks.ProviderPaths.csproj `
  -c Release -f net11.0 --configfile NuGet.Config /p:UseSharpCoreDBPackage=false
$env:SHARPCOREDB_BENCH_TEMP = 'D:\scdb-bench-tmp'
tests\benchmarks\SharpCoreDB.Benchmarks.ProviderPaths\bin\Release\net11.0\SharpCoreDB.Benchmarks.ProviderPaths.exe `
  --rows 500 --reps 5
```

- Schema: `prov_items (id INTEGER PRIMARY KEY, name TEXT NOT NULL, value REAL NOT NULL, group_id INTEGER NOT NULL)`.
- Posture: encrypted single-file `.scdb` through the public provider connection string
  (`Password=…;Cache=Shared`), engine defaults; one fresh database per arm/rep.
- 500 rows per operation, 5 reps, one warm-up pass over every arm before recording.
- Machine: ARM64 Snapdragon X2 Elite, Windows, .NET 11.0.1. Quiet gate remains **NOISY** (provisional
  measurements; ratios only, same-run).
- Archive: `tests/benchmarks/SharpCoreDB.Benchmarks.ProviderPaths/results/provider_paths_t022.json`.

## 2. Results (median ops/s, 5 reps)

| Arm | INSERT | UPDATE | DELETE |
|---|---:|---:|---:|
| ADO.NET literal SQL per row, one transaction | 2,406 | 4,410 | 5,309 |
| ADO.NET parameterised SQL per row, one transaction | 1,968 | — | — |
| ADO.NET `ExecuteBatchPrepared` (one template, N parameter sets) | — | 2,500 | 6,565 |
| EF Core `SaveChanges` (tracked Add/Modify/Remove) | 1,740 | 1,520 | 2,216 |
| linq2db per-row `Insert` in one transaction | 3,884 | — | — |
| linq2db `BulkCopy` (`BulkCopyType.MultipleRows`) | 6,758 | — | — |

Paired per-rep ratios (median, range, sign count; two-sided sign test p):

| Comparison | Ratio | Range | Sign | p |
|---|---:|---|---:|---:|
| ADO parameterised ÷ literal INSERT | **0.80x** | 0.63–0.93 | 0/5 faster | 0.0625 |
| ADO `ExecuteBatchPrepared` ÷ literal UPDATE | **0.57x** | 0.41–0.60 | 0/5 faster | 0.0625 |
| ADO `ExecuteBatchPrepared` ÷ literal DELETE | **1.20x** | 0.69–1.28 | 4/5 faster | 0.375 |
| linq2db `BulkCopy` ÷ per-row `Insert` | **1.87x** | 1.37–2.03 | 5/5 faster | 0.0625 |
| EF `SaveChanges` ÷ ADO literal INSERT | 0.71x | 0.21–0.75 | 0/5 | 0.0625 |
| EF `SaveChanges` ÷ ADO literal UPDATE | 0.35x | 0.31–0.49 | 0/5 | 0.0625 |
| EF `SaveChanges` ÷ ADO literal DELETE | 0.44x | 0.39–0.85 | 0/5 | 0.0625 |

Wide absolute ranges (first reps and slow-tail reps) are kept in the archive; the medians and the
paired sign counts carry the direction, and every verdict is provisional on this NOISY box.

## 3. Findings and promoted guidance

1. **linq2db ingestion: `BulkCopy` / `InsertBatchAsync` wins clearly.** Multiple-row SQL is **1.87x**
   the per-row `Insert` loop (5/5 reps faster). The adapter already forces
   `BulkCopyType.MultipleRows` for `ProviderSpecific`; the documentation now tells callers to use
   `BulkCopyAsync` / `InsertBatchAsync` rather than row-by-row inserts for batches.
2. **EF Core `SaveChanges` is the unit-of-work path, not the bulk path.** It runs at 0.71x / 0.35x /
   0.44x of a transaction-wrapped ADO.NET literal loop for INSERT / UPDATE / DELETE — the cost is EF
   change tracking plus per-entity SQL generation, not the engine. For thousands of rows prefer a
   bulk route (`InsertBatch` / `BulkCopyAsync` / `ExecuteBatchPrepared` or engine batch APIs), or keep
   one `SaveChanges` per moderate unit of work.
3. **ADO.NET per-row writes need a transaction.** The measured literal loop is transaction-wrapped
   (one flush at commit); without an explicit transaction `SharpCoreDBCommand` flushes after every
   write. Keep multi-row ADO work inside a transaction, or use a batch API.
4. **Parameterised SQL is not a free win on single-file storage.** Per-row parameter binding cost
   ~20% more than the literal parser on this INSERT shape (0.80x, 5/5 slower), so the EF provider was
   *not* changed to parameterise `SaveChanges`.
5. **`ExecuteBatchPrepared` is shape-dependent on single-file storage.** Bulk DELETE is 1.20x the
   literal loop (4/5 faster, p 0.375 — directional only), but bulk UPDATE was 0.57x (5/5 slower) on
   this encrypted single-file schema, because single-file storage runs each parameter set through
   the parameterised statement path. Directory-mode storage keeps its own prepared UPDATE fast path;
   callers should measure UPDATE on their layout rather than assuming the prepared path wins.

## 4. Rejected experiment: EF Core `SaveChanges` parameterisation

Before profiling, `SharpCoreDBDatabaseProvider.ExecuteUpdateEntry` was changed to emit
`INSERT/UPDATE/DELETE … VALUES (@p0, @p1, …)` with a per-entry parameter dictionary (preserving
`FormatSqlValue` literals for the types whose literal carries semantics: `Half`, `UInt128`, vectors,
blobs, and the non-`DateTime` temporal mappings). All 337 EF Core tests passed, including the temporal
round-trip and `TypeAndMemberTranslationParityTests` suites. But the paired benchmark showed the
parameterised provider slower on every write axis:

| EF literal ÷ EF parameterised | Ratio (median) | Range | Sign | p |
|---|---:|---|---:|---:|
| INSERT | 1.09x | 0.81–1.16 | 4/5 literal faster | 0.375 |
| UPDATE | **1.50x** | 1.03–1.62 | 5/5 literal faster | 0.0625 |
| DELETE | **1.26x** | 1.12–1.54 | 5/5 literal faster | 0.0625 |

Archives: `provider_paths_t022_before_ef_parameterization.json` (literal) and
`provider_paths_t022_after_ef_parameterization_experiment.json` (parameterised). The patch was
reverted; the provider keeps literal SQL formatting. The finding is consistent with ADO.NET's
0.80x parameterised/literal INSERT ratio: on this encrypted single-file path, dictionary binding and
`ConvertParameterValue` cost more than literal parsing.

## 5. Documentation delivered

`docs/manual/performance.md` §7.3.4 now lists the provider tier table with the measured ratios and
the recommended routes (transaction-wrapped ADO loops, `ExecuteBatchPrepared` for DELETE, EF
`SaveChanges` as unit-of-work, linq2db `BulkCopyAsync`/`InsertBatchAsync` for ingestion).

No memory-format, durability, encryption, or public API change was made.
