# Implementation Plan: SQLite-performance parity and improvement (spec 019)

**Spec**: `specs/019-sqlite-performance-parity/spec.md`
**Research**: `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`
**Branch**: `mpcoredeveloper-honest-benchmark-arm64`
**Status**: **Plan, tasks and GitHub issues only â€” no implementation in this delivery.**

## Summary

Turn the 2026-12-30 ARM64 research into a sequenced, measurable plan to improve SharpCoreDB CRUD performance
against SQLite without touching the correctness rails. The work is deliberately lower priority than real bugs:
the epic is roadmap `priority:p2`/`priority:p3` and every child issue is labelled `performance` +
`priority:p2`/`priority:p3` (never `priority:p1`, never `bug`).

The plan starts with a trustworthy quiet-box measurement baseline and READ allocation canaries. It then attacks
the deterministic READ waste found by prototype (PK catalogue-name cache, cached connection-scope flag, closure/
allocation removal in the SQL wrapper), followed by INSERT index/validation cuts, UPDATE/DELETE tail and encrypted
update work, SQL/ORM/mixed-workload improvements, and finally design-only structural options behind an owner gate.

**Measured starting point (noisy ARM64 box, 2026-12-30, SharpCoreDB 2.3.22)**:

- Fair-PK default arm, 8 paired reps: SharpCoreDB 536,825 INSERT / 378,389 READ / 1,277,857 UPDATE /
  2,396,989 DELETE ops/s vs SQLite 516,815 / 419,180 / 975,847 / 1,221,045; paired ratios **1.07x / 0.90x /
  1.35x / 1.97x** (READ range 0.44â€“1.14).
- Tuned plaintext arm: READ 0.77x; at-rest tuned: READ 0.81x; legacy variable plaintext: READ 0.72x.
- `--readtest`: SQL 374,263 vs Direct 794,963 ops/s (SQL/Direct 2.12x).
- SQL-free batch arm: batch/SQLite INSERT 0.98x, READ 0.99x, UPDATE 1.45x, DELETE 1.66x; SQL/SQLite 1.01x /
  1.02x / 1.52x / 1.98x.
- `--pk-prepared`: raw `ExecuteBatchSQL` 45.2 ms / 221,310 ops/s vs prepared `ExecuteBatchPrepared` 6.1 ms /
  1,628,479 ops/s (7.36x on the noisy box; 10â€“13x on the quiet Dell reference).
- Prototype READ cuts (reverted, not committed): `RecordPrimaryKeySeek` 504 â†’ 0 B/op; `TrySelectâ€¦` 1,446 â†’ 942 B/op;
  parser 1,734 â†’ 1,230 B/op; full SQL query 1,872 â†’ 1,368 B/op; with plan-cached connection scope, manual
  column loop and temporal `foreach`, full SQL query 1,240 B/op (âˆ’34%).

## Technical Context

- **Language/runtime**: C# 15 (`LangVersion=preview`), .NET 11 (`net11.0`), pinned SDK 11.0.100 in `global.json`;
  no downgrade, no new packages, no version bump.
- **Engine layout**: AppendOnly default (single-file and directory), PageBased secondary; fixed-width layout default
  unchanged; WAL + `FullSync` durability unchanged; AES-256-GCM default on.
- **Benchmark harness**: `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative` (Release, `net11.0`). Modes:
  `--pk`, `--pk-default`, `--pk-default-batch`, `--pk-prepared`, `--readtest`, `--update-parse-cost`,
  `--pk-profile*`, `--pk-ab`, plus the ladder. Environment knobs: `SHARPCOREDB_BENCH_TEMP`,
  `SHARPCOREDB_BENCH_REPS`, `SHARPCOREDB_LADDER_REPS`, `SHARPCOREDB_PK_DEFAULT_VARIANT=tuned`,
  `SHARPCOREDB_PK_AB_ARM_A/B`.
- **Tests**: xunit.v3 4.0.0 only; **never `dotnet test`**. Build with
  `dotnet build tests/SharpCoreDB.Tests/SharpCoreDB.Tests.csproj -c Release -f net11.0 --configfile NuGet.Config /p:UseSharpCoreDBPackage=false`
  and run `tests/SharpCoreDB.Tests/bin/Release/net11.0/SharpCoreDB.Tests.exe -filterVSTest "FullyQualifiedName~<Class>"`.
  TRX via `-result-trx <path>`. Default CI excludes `Category=Debug|Manual|Performance`; coverage job also excludes
  `Category=Allocation`.
- **Quiet gate**: `powershell -NoProfile -ExecutionPolicy Bypass -File scripts/quiet-machine.ps1 -BenchTempDir D:\scdb-bench-tmp`
  (no `pwsh` installed in this session). Exit 0 = QUIET, 1 = NOISY; `-Apply -StopServices` clears what it names.
  Current ARM box was NOISY (Balanced plan, WSearch/SysMain/DiagTrack, ineffective Defender exclusion, non-elevated
  shell); every final claim needs a QUIET verdict or must be labelled provisional.
- **Storage/doc touchpoints**: `docs/performance/WORKLOG.md`, `docs/performance/CRUD_PARITY_PLAN.md`,
  `docs/performance/SQL_UPDATE_PARITY_DEEP_DIVE.md`, `docs/performance/PERFORMANCE_AUDIT_2026-12-23.md`,
  `docs/manual/performance.md`, `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`, `docs/CHANGELOG.md`.

## Constitution Check

*GATE: evaluated against `.specify/memory/constitution.md` and `.clinerules/40-definition-of-done.md`; all gates
must remain satisfied for every task.*

| Principle / rail | Plan compliance | Evidence / gate |
|---|---|---|
| Security & durability non-negotiable | **PASS** â€” no task disables encryption, weakens WAL/FullSync, or removes integrity verification; encrypted and plaintext arms reported side by side; DELETE-no-decrypt is fallback-gated with a disagreement canary | FR-005/FR-006; `ReopenRoundTripMatrixTests`, `FixedWidthBulkDeleteTests` |
| SQLite compatibility floor | **PASS** â€” no SQL feature or syntax is reduced; simple-select fast-path changes must keep general-parser parity on quoted names, temporal columns, hidden columns, `rowid` aliases and collations | FR-006; parity test classes listed in tasks |
| Measured performance honestly | **PASS** â€” same-run SQLite ratios, interleaved paired reps (16â€“24 pooled), sign test p < 0.05, quiet gate, per-rep archives, ranges never lone absolutes, only `--pk*` arms treated as like-for-like | `contracts/performance-acceptance.md`, `quickstart.md` |
| Verified fixes / canaries | **PASS** â€” every task names a red-before/green-after canary and the existing regression canaries; allocation canaries tagged `Category=Allocation` | tasks T006â€“T030; FR-007 |
| Optional modular capability | **PASS** â€” all work stays inside core engine/benchmark/docs; no new dependency, no server/optional package changes | Technical Context; Out of Scope |
| No format/default change | **PASS** â€” no on-disk format change, fixed-width default untouched, no API break (ApiCompat); structural items are design-only owner-gated | FR-006/FR-010; `FormatCompatPolicyTests` |
| Definition of done | **PASS** â€” build clean, core suite, coverage floor 18% + 50% new lines, Sonar gate OK (0 vulnerabilities, ratings A, hotspots reviewed), worklog + CHANGELOG + issue links | FR-007/FR-012; `.clinerules/40-definition-of-done.md` |

**Post-design re-check**: no violations; complexity tracking not required (no constitution exceptions requested).

## Project Structure

### Documentation / spec artifacts (this delivery)

```text
specs/019-sqlite-performance-parity/
â”œâ”€â”€ spec.md                              # feature spec + priority rule (this delivery)
â”œâ”€â”€ plan.md                              # this file
â”œâ”€â”€ research.md                          # condensed findings, decisions, rejected alternatives
â”œâ”€â”€ quickstart.md                        # reproducible baseline/validation commands
â”œâ”€â”€ contracts/
â”‚   â””â”€â”€ performance-acceptance.md        # invariants, reference rows, state checklist, issue guide template
â”œâ”€â”€ checklists/
â”‚   â””â”€â”€ requirements.md                  # spec-kit quality checklist
â””â”€â”€ tasks.md                             # full task breakdown with guides (T001â€“T030)
```

Existing source-linked docs (read-only context, updated by tasks T030/T031 when results exist):
`docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`,
`docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`, `docs/performance/WORKLOG.md`.

### Source files touched by future tasks (per task guide)

```text
src/SharpCoreDB/
â”œâ”€â”€ DataStructures/
â”‚   â”œâ”€â”€ Table.IndexUsage.cs          # T007 PK catalogue index-name cache + invalidation
â”‚   â”œâ”€â”€ Table.CRUD.cs                # T013/T014/T015 INSERT cuts; T019/T020 encrypted UPDATE/DELETE
â”‚   â”œâ”€â”€ Table.Indexing.cs            # T013 auto hash-index registration on PK columns
â”‚   â”œâ”€â”€ Table.Serialization.cs       # T016 design (batch span encode)
â”‚   â”œâ”€â”€ CachedQueryPlan.cs           # T008/T010 cached connection-scope flag / validated simple plan
â”‚   â”œâ”€â”€ HashIndex.cs                 # T014 growth policy + key slice reuse
â”‚   â”œâ”€â”€ BTree.cs                     # T011 optional numeric PK B-tree search (design-gated)
â”‚   â””â”€â”€ Table.Scanning.cs            # T023 compiled WHERE / StructRow filter materialization
â”œâ”€â”€ Services/
â”‚   â”œâ”€â”€ SqlParser.Core.cs            # T008/T009/T010/T011 simple SELECT wrapper
â”‚   â”œâ”€â”€ SqlScalarExpression.cs       # T008 UseConnection plan-cached scope
â”‚   â”œâ”€â”€ SqlParser.DML.cs             # T024 projection before decode (select projection)
â”‚   â”œâ”€â”€ QueryExecutor.cs             # T023/T024 filtered scan/projection
â”‚   â”œâ”€â”€ Storage.RecordReadCache.cs   # T025 range invalidation + per-file LRU
â”‚   â””â”€â”€ Database.Statistics.cs       # T026 opt-in EventCounters
â”œâ”€â”€ Storage/                         # T019/T020 buffered-overwrite copy policy / tombstone proof
â”œâ”€â”€ Crypto/                          # T019 encrypted contiguous update buffer chain (no cipher change)
â””â”€â”€ Database.PerformanceOptimizations.cs # T023 compiled predicate hooks
tests/
â”œâ”€â”€ SharCoreDB.Tests (actual: tests/SharpCoreDB.Tests/)  # canaries and parity tests listed per task
â””â”€â”€ benchmarks/SharpCoreDB.Benchmarks.Comparative/
    â”œâ”€â”€ Program.cs                   # T005 READ-allocation probe, T018 AB/flush attribution, T026 mixed workload
    â””â”€â”€ results/                     # archives (never delete old archives)
```

## Design Overview and Sequencing

### Phase 1 â€” Setup and planning (done, T001â€“T003)

Spec-kit directory, research report, benchmark archives and issue set are created; no engine code is modified.
The source research report remains the long-form evidence; `research.md` is the condensed decision record.

### Phase 2 â€” Foundational (blocking, T004â€“T005)

1. **T004 Measurement protocol and baseline runbook** â€” document the exact quiet-box gate, paired-rep protocol,
   archive naming and sign test in `docs/performance/` (or extend the research/quickstart); no engine code.
   Acceptance: a contributor can run `quickstart.md` without asking questions; every mode names its arm/config/env.
2. **T005 READ allocation diagnostics** â€” add a diagnostic mode (or focused xunit probe) that reports B/op for
   `RecordPrimaryKeySeek`, `TrySelectIndexedPointLookup`, parser-only and full `ExecuteQuery` on a cached PK plan,
   and scaffolds the `[Trait("Category","Allocation")]` canary. Acceptance: baseline prints 504 B / 1,446 B /
   1,734 B / 1,872 B (within tolerance) and the canary is red before the cuts.

### Phase 3 â€” US1: Trustworthy measurement baseline (T006)

**T006 Quiet-box baseline archive and acceptance thresholds** â€” run the documented baseline on the ARM64 box
(or a quiet box), save archives for `--pk-default` (16â€“24 pooled reps), `--readtest`, `--pk-prepared`, `--pk-ab`
and the ladder; write a concise baseline table with paired ratios/ranges/sign tests + quiet verdict into the
research/WORKLOG. Blocks all implementation verdicts. No source change.

**Dependency**: T004/T005 â†’ T006 â†’ all US2â€“US5 verification tasks.

### Phase 4 â€” US2: READ SQL point-read path (T007â€“T012)

Target: cached `SELECT * FROM docs WHERE id = @id` allocation â‰¤ 1,100 B/op (stretch â‰¤ 1,000), READ paired median
â‰¥ 1.00x with sign test p < 0.05; `--readtest` SQL/Direct gap materially below 2.12x.

1. **T007 `Table.IndexUsage.cs` PK catalogue-name cache** â€” `RecordPrimaryKeySeek` (`:68-85`) calls
   `ResolveCatalogueIndexNames(includePrimaryKey: true)`; the PK branch ignores the cached map and calls
   `PrimaryKeyIndexNames` (`:192`) which rebuilds catalogue names via `IndexCatalog.DescribeWithKey` on every
   indexed point read (measured 504 B/op, ~0.60 Âµs/read; 1.68M ops/s). Cache the PK names per table/index-version,
   invalidate in `InvalidateIndexUsageMap()` (`:95`) and any index-definition mutation path. Tests: point-read
   parity after `CREATE/DROP/ALTER INDEX`, `RecordPrimaryKeySeek` allocation 0 B/op, schema-change invalidation.
   Guide: change only `Table.IndexUsage.cs` + tests; do not alter result rows or column metadata; measure with the
   T005 probe and T012 paired A/B. Expected: SQL allocation âˆ’504 B/op.
2. **T008 Plan-cached connection scope** â€” `SqlParser.Core.cs:496` `ExecuteQueryPlan` calls
   `SqlScalarExpression.UseConnection(this, plan.Sql)` (`SqlScalarExpression.cs:109`) which does seven
   case-insensitive `Contains` checks (`CHANGES`, `LAST_INSERT_ROWID`, `LASTVAL`, `VALUE FOR`, `NEXTVAL`, `CURRVAL`,
   `SETVAL`) per execution (~0.22 Âµs). Compute the flag once when building `CachedQueryPlan` (or cache on first
   normalised SQL) and consult it per execution; keep semantics for PostgreSQL/T-SQL profiles and functions in
   comments/literals. Tests: all `CHANGES`/sequence/`VALUE FOR` SQL tests + a spy/counter test that the scan is not
   repeated; zero regressions in TSQL parser tests.
3. **T009 Remove closure/list waste in the simple SELECT wrapper** â€” `TryExecuteSimpleSelect` (`SqlParser.Core.cs:555`)
   uses `table.Columns.Any(col => ...)` closures at `:587` and `:618`, creates a spare `results = []`, and
   `NormalizeTemporalRows` (`:456`) calls `row.Values.Any(value => value is DateTime or DateTimeOffset)` per row.
   Replace with manual loops, drop the spare list, keep exact parity for quoted/doubled-quote names,
   `rowid`/`oid`/`_rowid_`, hidden columns, non-binary collations and temporal normalisation. Prototype: SQL full
   query 1,368 â†’ 1,240 B/op (âˆ’34% from baseline); parser 1,230 â†’ 1,102 B/op. Add allocation canary â‰¤ 1,100 B/op.
4. **T010 Cache validated simple-plan state per table schema** (gated after T007â€“T009 measurement) â€” the remaining
   gap to Direct is simple-select validation/wrapper work. Cache the validated plan/column-resolution state keyed
   by table schema/version, invalidated on ALTER/DROP/RENAME/plan eviction; preserve `CachedQueryPlan` capacity and
   diagnostics. Only implement if T012 still shows READ < 1.00x or allocation > 1,000â€“1,100 B/op; otherwise close as
   measured-not-needed with the archive.
5. **T011 Optional numeric PK span search in B-tree** (design + only if needed) â€” the PK B-tree compares serialized
   string/byte keys; point reads call `value.ToString()` per lookup. Evaluate a span/typed-key search path with a
   written A/B; keep numeric/string/date/GUID semantics and collation. Do not change on-disk format. Design first;
   only code if READ target is still missed after T007â€“T010.
6. **T012 READ verification** â€” run `--pk-default` (tuned + plain + at-rest A/B) and `--readtest` with 16â€“24 pooled
   paired reps on a quiet box; archive JSON; report READ ratio/range/sign test, allocations before/after, SQL/Direct
   gap, and any noise caveats; update WORKLOG + benchmark report if needed.

**Independent test for US2**: `ReadPathAllocationTests` canary + `--pk-default` READ paired median â‰¥ 1.00x
(p < 0.05) or explicit provisional report; all existing point-read, projection, quoted-identifier and TSQL tests
green.

### Phase 5 â€” US3: INSERT clear lead (T013â€“T017)

Target: `--pk-default` INSERT paired median â‰¥ 1.15x (p < 0.05), engine B/row down from 453 plain / 621 at-rest;
no constraint or format change.

1. **T013 Redundant auto hash index on PK columns** â€” a PK table maintains hash indexes for `id` and `name` plus a
   PK B-tree; the PK hash index is not the authoritative point-read route and costs ~8.3% of INSERT stage time
   (hash-index 23.6 ms / 16.1 MB per 100k rows). Guide: inspect `Table.Indexing.cs` / `Table.cs` auto-index creation
   and `HashIndex.cs` usage; build a feature-flagged A/B or direct change that skips the redundant auto hash index
   for the PK when the PK B-tree is authoritative; verify unique/PK enforcement, `FindByIndex`/`FindByPrimaryKey`,
   `DROP INDEX`, snapshot/reopen, multi-writer and `IndexUsage` stats. Do not remove user-created indexes. If A/B
   shows no gain or breaks an invariant, close with evidence and keep the existing index.
2. **T014 Hash-index batch growth and key-slice reuse** â€” `HashIndex._index` is an unbounded plain
   `Dictionary<object,long>` (`HashIndex.cs:25`); `UpdateHashIndexes` (`Table.CRUD.cs:1189`) allocates one key slice
   array per index per batch; `AddBatchKeys:546` / `AddLocked:235`. Guide: pre-size/measure dictionary growth,
   reuse one key-slice buffer per batch where safe, and test rehash/capacity/count invariants; no API change.
3. **T015 Batch validation plan** â€” validation is 12.4% of the profiled INSERT pass (`validate-only` 35.0 ms,
   `encode` 57.3 ms). Guide: precompute per-batch validation metadata once from schema (no computed/generated
   columns path), avoid `TryGetValue`/type checks per row where safe, preserve exact exception types/messages for
   NOT NULL/type/unique/CHECK; add targeted tests for each constraint and allocation measurement.
4. **T016 Design only: batch engine insert with span/slice rows** â€” per-row `byte[]` (~137 B/row) is the largest
   INSERT allocation. Design a batch API/scratch-buffer path using `ReadOnlySpan<byte>`/pooled buffers; document
   storage copy policy, API impact and expected gain; **do not implement** until owner approves. This is a design
   issue labelled `investigation`, `performance`, `priority:p3`.
5. **T017 INSERT verification** â€” interleaved paired 16â€“24 reps `--pk-default` + batch arm; archive, report
   ratio/range/sign test and B/row before/after; check `--pk-default-batch` SQL-free arm too.

### Phase 6 â€” US4: UPDATE/DELETE tail and encrypted cost (T018â€“T021)

Target: retain â‰¥ 1.00x medians, quote slow-rep ranges over â‰¥ 16 reps, reduce at-rest update allocation if safe.

1. **T018 At-rest tax and second-flush attribution (measurement)** â€” run interleaved `plain` vs `tuned` A/B
   (`SHARPCOREDB_PK_AB_ARM_A/B`) on a quiet box; profile the extra `db.Flush()` in the timed window; distinguish
   FullSync fsync from redundant pause. Never change durability to win. Archive and publish paired per-mode numbers;
   document why the earlier "4.67x tax" was a fast/slow mode, not uniform.
2. **T019 Reduce encrypted contiguous UPDATE allocation** â€” `TryReadContiguousFixedWidthRecords`
   (`Table.CRUD.cs:5565`, row buffers around `:5625`) allocates `new byte[layout.FixedSize]` per record because
   storage buffered-overwrite stores the array reference. Option: batch scratch buffer with a storage copy policy
   (copy-on-write or explicit copy) that preserves durable bytes and API. High correctness risk: gate on
   `FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`, `ReopenRoundTripMatrixTests`,
   `SingleFileDirectoryParityTests`; measure allocation + encrypted/plain side by side.
3. **T020 DELETE without payload decrypt (design-gated, fallback-safe)** â€” DELETE currently decrypts and verifies
   the PK slot. Evaluate tombstoning from index position + length prefix with fallback on mismatch; require a
   red/green disagreement canary (deliberately corrupt/mismatched prefix must fall back, never tombstone wrong row)
   and reopen byte-identity tests (`FixedWidthBulkDeleteTests`, `ReopenRoundTripMatrixTests`). Only implement if
   T018 confirms decrypt share justifies it and proof is sound; do not remove verification checks.
4. **T021 UPDATE/DELETE verification** â€” pooled 16â€“24 paired reps for default/tuned/at-rest; archive; report
   median, range, slow-mode count, at-rest tax and flush attribution. Widen `--pk-default` if needed so the EDIT case is
   observable in the test loop (no more 3-rep noise).

### Phase 7 â€” US5: SQL/ORM and mixed workloads (T022â€“T026)

All P3 within epic; each needs its own paired A/B and parity tests before merge.

1. **T022 Prepared/batch promotion in provider/ORM paths** â€” raw SQL literal INSERT vs prepared/batch is 7.36x on
   ARM (10â€“13x on Dell). Guide: benchmark `ExecuteBatchSQL` vs `ExecuteBatchPrepared` vs SQL-free batch through
   ADO.NET/EF Core/linq2db paths; document the recommended shape in `docs/manual/performance.md` and the ORM
   benchmarks; if the provider re-parses literals per row, add caching/preparation where API-compatible (ApiCompat).
2. **T023 Compiled WHERE predicates + remove StructRow filter dictionary** â€” audit items 1â€“2: per-row WHERE
   re-parsing and per-row dictionary materialisation in filtered scans. Guide: inspect `Table.Scanning.cs`,
   `QueryExecutor.cs`, `Database.PerformanceOptimizations.cs`; compile predicate once per scan/plan and compare
   columns directly; preserve SQL three-valued logic, type coercion and collations; add parity corpus tests
   (all WHERE operator classes, NULL semantics) + allocation canary.
3. **T024 Projection before decoding** â€” audit item 2.4: `SELECT a,b FROM t` decodes every column. Guide:
   resolve the needed column indexes from the plan and decode only those on the scan path (`QueryExecutor.cs`,
   `SqlParser.DML.cs`); preserve aliases, expressions, `*`, `COUNT(*)`, hidden rowid/rowid aliases and collation;
   parity tests + allocation canary.
4. **T025 RecordReadCache range invalidation + per-file LRU** â€” `Storage.RecordReadCache.cs:97,195,291,367`
   invalidates all pages of a file per mutation, global `Clear()` on overflow. Guide: invalidate only the affected
   page range where a mutation's page set is known, replace global clear with per-file LRU, keep correctness on
   update/delete/compaction/reopen and multi-writer; add cache tests (`RecordReadCacheTests` or equivalent) and a
   mixed 70R/20U/10D benchmark showing hit-rate/throughput with no pure-read regression.
5. **T026 Opt-in EventCounters + mixed workload benchmark** â€” add additive `EventCounter`/`IncrementingEventCounter`
   (lock wait, cache hits/evictions, plan-cache hit/miss, index-usage cache, row encode alloc if practical) that
   are off/no-op by default; add the mixed-workload mode to `Program.cs`; document in `docs/manual/performance.md`
   or research. Ensure no hot-path allocation when disabled and no public API break.

### Phase 8 â€” US6: Structural design-only options (T027â€“T028)

No code until owner go/no-go based on P1/P2 measurements.

1. **T027 Integer PK B-tree / rowid-like key design** â€” design note: typed numeric keys, page layout/format impact,
   migration/rollback, expected gain from `--readtest`/profile evidence, risk to fixed-width/format compatibility,
   SQLite rowid semantics. Deliverable: design doc/spec amendment; owner decision. No implementation.
2. **T028 DELETE slot reuse and PageBased evaluation** â€” design note for storage-level tombstone/slot reuse
   (v2.5 roadmap) and whether PageBased has a role in RD/optimized vs AppendOnly; include risk/cost/expected gain;
   owner decision; no implementation.

### Phase 9 â€” Polish and acceptance (T029â€“T030)

1. **T029 Documentation and claims sync** â€” update `docs/manual/performance.md`, `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`,
   `docs/performance/WORKLOG.md`, `docs/CHANGELOG.md` (user-visible only), and version labels to the latest version;
   record unflattering results and any withdrawn claims; cross-link archives and issues; verify doc consistency tests
   (if present) and markdown links.
2. **T030 Epic acceptance and closure** â€” for all completed tasks: full core suite (CI filter), regression canaries
   listed below, coverage floor â‰¥ 18% and â‰¥ 50% new lines, build warnings baseline (no new warnings), ApiCompat,
   SonarCloud quality gate OK (3 ratings A, 0 vulnerabilities, hotspots reviewed), worklog/CHANGELOG updated; then
   close child issues and update epic checklist; leave design-only items owner-gated.

## Regression Canaries (must stay green after every task)

`ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`, `FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`,
`FixedWidthPatchTests`, `WritePathProfilerTests`, `FixedWidthInlineValueTests.Reopen_KeepsInlineAndOverflowValues`,
`SingleFileDirectoryParityTests`; plus relevant SQL parity suites: `PkPointReadTests`, `SqlProjectionTests`,
`SqlScalarFunctionsTests`, `Tsql*` parser tests, `HashIndexAutoCreationGateTests`, `HashIndex*`, `RecordReadCache*`,
`SqliteSequenceOracleTests` where SQL statements are affected, `IndexUsage`/`IndexCatalog` tests.

## Verification Commands (no `dotnet test`)

```powershell
# Build (Release, .NET 11)
dotnet build src\SharpCoreDB\SharpCoreDB.csproj -c Release -f net11.0 --configfile NuGet.Config /p:UseSharpCoreDBPackage=false
dotnet build tests\SharpCoreDB.Tests\SharpCoreDB.Tests.csproj -c Release -f net11.0 --configfile NuGet.Config /p:UseSharpCoreDBPackage=false

# Targeted tests via MTP executable (never dotnet test)
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -filterVSTest "FullyQualifiedName~ReopenRoundTripMatrixTests"
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -filterVSTest "FullyQualifiedName~FormatCompatPolicyTests"
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -filterVSTest "FullyQualifiedName~FixedWidth"

# Benchmark harness
dotnet build tests\benchmarks\SharpCoreDB.Benchmarks.Comparative\SharpCoreDB.Benchmarks.Comparative.csproj -c Release -f net11.0 --configfile NuGet.Config /p:UseSharpCoreDBPackage=false
$env:SHARPCOREDB_BENCH_TEMP = 'D:\scdb-bench-tmp'
$env:SHARPCOREDB_BENCH_REPS = '8'
$env:SHARPCOREDB_PK_DEFAULT_VARIANT = 'tuned'
tests\benchmarks\SharpCoreDB.Benchmarks.Comparative\bin\Release\net11.0\SharpCoreDB.Benchmarks.Comparative.exe --pk-default

# Quiet gate
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\quiet-machine.ps1 -BenchTempDir D:\scdb-bench-tmp
```

Full paired protocol, env knobs, archive naming and interpretation are in `quickstart.md` and
`contracts/performance-acceptance.md`. The full core suite runs with
`Category!=Debug&Category!=Manual&Category!=Performance`; the coverage job adds `&Category!=Allocation`.

## Risks and Mitigations

| Risk | Likelihood | Impact | Mitigation |
|---|---|---|---|
| Box noise yields false win/loss | High | High | T004/T006 quiet gate + interleaved paired reps 16â€“24 + sign test + archive; provisional label on noisy runs; re-run on quiet box |
| PK-name cache goes stale after DDL | Medium | High | Invalidate in `InvalidateIndexUsageMap()` and every index/schema mutation; DDL-invalidations tests; red/green canary |
| SQL simple-path divergence (quoted names, rowid, temporal, collation) | Medium | High | Parity tests for each edge case; TSQL/Postgres suites; keep general parser fallback |
| Auto hash-index removal breaks a lookup/unique path | Medium | High | Feature-flagged A/B first; full `FindByIndex`/PK/constraint/reopen tests; close as no-gain if any invariant fails |
| Encrypted update scratch buffer changes durable bytes | Medium | High | Storage copy-policy design review; reopen matrix; encrypted/plain side-by-side; canaries red/green |
| DELETE without decrypt tombstones wrong record | Low | Critical | Disagreement canary mandates decrypt fallback on any mismatch; gate on T018 evidence; default to keeping verification if uncertain |
| Read-cache range invalidation stale reads | Medium | High | Conservative page range; mixed read/write/delete/compaction/reopen tests; canary; fallback to existing invalidation if correctness uncertain |
| Structural scope creep | Medium | Medium | Owner-gated design-only tasks T027/T028; no implementation issue until approval |
| Sonar/coverage drop or new vulnerabilities | Low | High | Per-task gate per `.clinerules/40-definition-of-done.md`; 50% new-line coverage; allocation tests tagged; no weakening guarantees |

## Rollback / Abandonment

Each cut is independently revertible (one commit per task, one issue per task). Performance claims are tied to a
specific archive + commit; if a later paired run rejects a cut, revert the cut (or keep it behind an opt-in flag only
if the owner approves) and record the withdrawal in WORKLOG + CHANGELOG. Measurement/protocol tasks (T004â€“T006,
T018, T026) are additive docs/benchmarks and can stay regardless of engine outcomes.

## Complexity Tracking

No constitution violations or exceptions. The only moderately complex changes are storage copy-policy (T019),
DELETE proof (T020) and read-cache invalidation (T025); each has an explicit design gate, canary and fallback and is
sequenced after measured justification.