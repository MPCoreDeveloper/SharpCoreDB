# Performance Acceptance Contract (spec 019)

Per the owner directive of 2026-12-26 (outside-review appendix G, issue #986), every change with a reference or
concurrency is judged against a live reference. This contract fixes the invariants, reference rows, state checklist
and issue guide format used by every child of the spec 019 epic. **Planning only: no code in this delivery.**

## 1. Invariants (what must never happen)

1. **No guarantee weakening**: encryption stays default-on (AES-256-GCM), WAL + `FullSync` durability unchanged, no
   check/integrity verification removed, fixed-width layout default unchanged, on-disk format unchanged without an
   owner decision, public API/ApiCompat unchanged.
2. **No correctness divergence**: after any point-read/simple-select/insert/update/delete/scan/read-cache change, a
   reopen round-trip produces identical rows/bytes to the pre-change build and to the SQLite reference where
   applicable; a deliberately corrupted/mismatched PK slot never causes a wrong tombstone.
3. **No false performance claim**: every quotable claim has a same-run SQLite ratio over interleaved paired reps
   (≥16, target 24 for final), median + min–max + sign test p-value, quiet-gate verdict, machine/engine config, and
   archived JSON; a range spanning 1.00x is undecided; encrypted and plaintext sides reported side by side; old
   archives are never overwritten/deleted.
4. **No cache staleness**: cached PK index names, connection-scope decision, validated simple plan, compiled
   predicate and read-cache pages are invalidated on every schema/index/DDL/mutation/eviction path; a DDL or
   mutation test must prove the next operation sees fresh state.
5. **No scope creep into bugs/other specs**: real bugs (`priority:p1`) outrank this epic; no task edits
   T-SQL/server/pgwire/vector/ES/CQRS/UI code or specs 013–018; no `priority:p1` label on any child.

## 2. Reference rows (statement + state → reference result → test name)

The reference is live SQLite 3.x (same harness/provider within the run) and the pre-change SharpCoreDB build for
byte-identical durability. Tests are named `MethodName_StateUnderTest_ExpectedBehavior` (xunit v3). A row without a
test name is not done; a test that contradicts a row is a defect in the test.

| # | Statement, with the state it runs in | Reference result | Test name (to create/extend; check actual class names in repo) |
|---|---|---|---|
| R1 | Cached `SELECT * FROM docs WHERE id = @id` on a PK table with one row; repeated executions | Same single row and column metadata as general parser; SQLite point read returns the same row | `ReadPathAllocationTests.ExecuteQuery_CachedPrimaryKeySelection_MatchesGeneralParserAndAllocationCeiling` |
| R2 | `RecordPrimaryKeySeek(1)` on a warm table index-usage map; repeated calls | 0 B/op on cached path; same index-usage stats as before; no `IndexCatalog.DescribeWithKey` per read | `TableIndexUsageCacheTests.RecordPrimaryKeySeek_WarmCache_AllocatesZeroBytes` |
| R3 | Create/drop index (and ALTER/DROP/RENAME table/index) after PK cache warm; read PK usage | Cache invalidated; next lookup sees updated catalogue names, same as cold table | `TableIndexUsageCacheTests.CreateOrDropIndex_AfterWarmCache_InvalidatesCatalogueNames` |
| R4 | Cached simple SELECT with no special function vs one containing `CHANGES()` / `LAST_INSERT_ROWID()` / `LASTVAL()` / `VALUE FOR` / sequence funcs | Connection scope required exactly when special function present; results equal general parser for both | `SqlParserConnectionScopeTests.ExecuteQueryPlan_SpecialFunctions_RequireConnectionLikeBaseline` |
| R5 | Simple SELECT with quoted/doubled-quote identifiers, `rowid`/`oid`/`_rowid_`, hidden storage columns, temporal DateTime/DateTimeOffset values, non-binary collation, ORDER BY/LIMIT/OFFSET | Identical rows/order/types to general parser and SQLite reference | `SimpleSelectFastPathTests.<Case>_MatchesGeneralParser` (table per case) |
| R6 | PK point read after index changes; unique PK/secondary index enforcement | Same rows/errors as SQLite/pre-change; no duplicate PK accepted; no missing lookup | `PkPointReadTests` / `IndexUsageTests` extended cases |
| R7 | Batch INSERT into PK table with secondary index and constraints (NOT NULL, type, CHECK, UNIQUE); reopen | Same constraint errors (type/message) and byte-identical reopen rows as baseline/SQLite; allocation B/row not worse | `HashIndexAutoCreationGateTests` / `BatchInsertConstraintParityTests` extended |
| R8 | Batch INSERT 10k rows into fixed-width table; 100k profile | Engine B/row < baseline 453 plain / 621 at-rest; no overflow arena growth; hash-index counts correct | `InsertAllocationCanaryTests.BatchInsert_FixedWidth_StaysBelowAllocationCeiling` |
| R9 | Encrypted contiguous UPDATE of N fixed-width rows, commit + reopen | Bytes identical to pre-change; plaintext/encrypted both correct; no new-array per row if storage copy-policy proven | `FixedWidthBulkUpdateTests` / `ReopenRoundTripMatrixTests` extended with allocation assertion |
| R10 | DELETE batch with valid PK slot and with a deliberately corrupted/mismatched PK prefix | Valid: row tombstoned exactly as baseline + reopen identical; corrupted: fallback decrypt/verify, wrong row never deleted, defined error/fallback | `DeleteWithoutDecryptCanaryTests.CorruptedPrefix_FallsBackToDecryptAndNeverDeletesWrongRecord` |
| R11 | At-rest `plain` vs `tuned` A/B, interleaved on same box; second `db.Flush()` inside timed window | Paired median/range + sign test archived; flush attribution documented; no durability flag changed | `PkAbProtocolTests` (or benchmark archive check) + manual archive review |
| R12 | Filtered struct-row scan with WHERE (`=`, `IN`, range, LIKE, NULL/three-valued logic, collations) and `SELECT a,b` projection | Rows/order match general path and SQLite reference; per-row allocations drop | `CompiledWhereParityTests` / `ProjectionDecodeTests` (new, per operator) |
| R13 | Mixed 70R/20U/10D workload with warm cache, update/delete/compaction/reopen | Unaffected pages stay cached after single-page write; no stale read; hit/evict counters visible; pure read/write arms do not regress | `RecordReadCacheRangeInvalidationTests.MutationOfOnePage_KeepsUnaffectedPagesWarm` + mixed benchmark archive |
| R14 | `SELECT *` with missing/invalid/unbound parameters; unbound positional parameter errors | Same error/exception surface as baseline; no new exception swallowed by fast path | Existing parameter-binding tests + `SqlParserFastPathErrorTests` extended |

For R1–R14, **before** implementation the canary must be run RED (or the baseline allocation printed) and recorded
in the issue; after implementation it must be GREEN, with the paired archive cited. Correctness tests must be able
to fail against a deliberately wrong implementation (mutation check: break the invalidation/fallback line, watch
the test fail).

## 3. State checklist (anything keeping state outside the rows)

Answer each item in the issue/PR/commit: **checked with test name** or **n/a, because …**.

- [ ] **PK catalogue-name cache (T007)**: keyed by table + schema/index version; invalidated on `CREATE INDEX`,
      `DROP INDEX`, `ALTER TABLE`, `DROP/CREATE/RENAME` table/index, reopen, and `InvalidateIndexUsageMap()`;
      bounded/no unbounded growth across many DDLs; concurrency (multi-writer) safe; stats unchanged.
- [ ] **Plan caches (`CachedQueryPlan`, T008/T010)**: plan cache key includes SQL/profile/connection; invalidation on
      schema change, `DROP/RENAME/ALTER TABLE`, parameter type changes if applicable; capacity/eviction behaviour
      unchanged; no cross-connection state leakage; T-SQL/Postgres plans still correct.
- [ ] **Validation/encode scratch (T015/T019)**: buffers never shared across concurrent writers without lock;
      cleared/overwritten safely; exceptions do not leave half-written state; GC/pooling does not leak secrets;
      encrypted plaintext buffers cleared per existing policy.
- [ ] **Hash indexes (T013/T014)**: count/lookup/remove/rebuild after DROP INDEX, table rebuild, reopen, rollback,
      transaction abort, multi-writer; unique constraint enforcement independent of hash-index presence; no stale
      index entries after delete/update; bounded dictionary growth/capacity.
- [ ] **Delete tombstone proof (T020)**: proof cannot commit on truncated/corrupt/encrypted-mismatch slot; fallback
      path exercised; index/B-tree/row ownership consistent after reopen, rollback, crash/partial write, compaction.
- [ ] **Read cache (T025)**: range invalidation covers page boundaries/overflow/records straddling pages; eviction
      per-file LRU bounded; multi-writer invalidation; compaction/truncate/reopen; no stale read after update/delete.
- [ ] **EventCounters (T026)**: additive/opt-in, disabled path allocates/does nothing measurable, no hot-path lock
      contention or exception when no listener attached; names/units documented; disposed with database.
- [ ] **Benchmark artifacts**: archives immutable (append-only directory), metadata includes mode, config/env,
      quiet verdict, machine/.NET/engine build, rep count, paired/sign test summary; results documented in WORKLOG.

## 4. Per-phase entry/exit gates

| Phase | Entry | Exit gate |
|---|---|---|
| P0 Measurement (T004–T006) | Research + ARM64 benchmark report merged | `quickstart.md` reproducible; quiet gate recorded; baseline archives exist with paired ratios/ranges/sign tests; T005 allocation probe baseline printed and canary scaffolded |
| P1 READ (T007–T012) | P0 baseline + canary scaffold | R1–R6 + existing canaries green; allocation ≤1,100 B/op (stretch ≤1,000); quiet `--pk-default` READ ratio ≥1.00x p<0.05 or written provisional report; `--readtest` gap improved; WORKLOG + archives |
| P2 INSERT (T013–T017) | P1 or parallel if disjoint files, with P0 baseline | R7–R8 + HashIndex/constraint/reopen tests green; quiet `--pk-default` INSERT ratio ≥1.15x p<0.05; B/row down; batch arm checked; archives |
| P3 UPDATE/DELETE (T018–T021) | P0 baseline; T018 before T019/T020 code | R9–R11 + FixedWidth*/Reopen matrix green; medians ≥1.00x over ≥16 reps; at-rest tax + flush attribution documented; archives; no durability/encryption change |
| P4 SQL/ORM/Mixed (T022–T026) | P1–P3 outcomes or independent evidence | R12–R14 + parity/allocation/cache tests green; mixed benchmark + counters documented; pure arms no regression; archives |
| P5 Structural (T027–T028) | P1–P3 measured results | Design note with format/API impact, expected gain, risk and explicit owner go/no-go; **no code** |
| Polish (T029–T030) | Completed tasks | Docs/CHANGELOG/WORKLOG sync; all canaries + full core suite + coverage + Sonar gate green; issues/epic updated |

## 5. Implementer guide template (used in every child issue)

```markdown
## Goal
<one-sentence measurable outcome tied to spec FR/SC and research finding>

## Context and evidence
<why this cut exists; baseline numbers + archive path; machine/box note; relevant spec/research links>

## Files and where to look
<exact file paths + methods/line anchors; say "read the code before editing; line numbers drift">

## Guide for the implementer
1. <read spec/plan/research/contract; check dependencies/owners>
2. <reproduce baseline on quiet box or note provisional; write failing canary first>
3. <what to change and why; design constraints / invariants / edge cases>
4. <how to measure before/after; paired reps; archive naming>
5. <rollback/abandon condition if no gain or invariant fails>

## Acceptance criteria
- [ ] canary red before / green after (name test)
- [ ] R-row/state checklist items satisfied
- [ ] paired A/B evidence archived (ratio/range/sign test, quiet verdict)
- [ ] regression canaries + targeted tests + full core suite green
- [ ] coverage floor (18%/50% new lines), build clean, ApiCompat, Sonar gate OK
- [ ] WORKLOG (+ CHANGELOG if user-visible) updated; docs/issue linked

## Out of scope / rails
<what NOT to touch; no priority:p1/bug; no encryption/durability/format/default weakening>

## Labels / priority / size / dependencies
<labels, priority:p2|p3, size, depends on #...>
```