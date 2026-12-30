# Feature Specification: SQLite-performance parity and improvement — ARM64 baseline, READ path and allocation-driven CRUD gains

**Feature Branch**: `mpcoredeveloper-honest-benchmark-arm64` (spec-kit feature directory `019-sqlite-performance-parity`)

**Created**: 2026-12-30

**Status**: **Plan and issues only — no product code in this delivery** (owner instruction, 2026-12-30). Every task is
an open GitHub issue; nothing in `src/` or `tests/` is changed by this specification delivery.

**Input**: User description: "onderzoek zeer zorgvuldig hoe we kunnen verbeteren tov sqlite in performance" and
"ik wil dat je volgens spec-kit dit oppakt en er een epic voor maakt met alle tasks geef duidelijk guides voor de
agent of persoon die de taak oppakt in een later stadium codeer niet maak alleen en plan met tasks zet de prio en
zet de juiste labels dit heeft geen hoogste prio maar willen we wel doen, hoogste prio zijn overigens echte bugs".

**Source research**: `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md` (gap analysis,
prototype evidence and roadmap), `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md` (published ARM64 numbers) and the
archives under `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/`.

**Machine and baseline**: ASUS Zenbook A16 UX3607OA, Snapdragon X2 Elite Extreme X2E94100 (Qualcomm Oryon), 18 cores /
18 threads up to 4.8 GHz, 47.6 GB RAM, Windows 11 Home build 10.0.28000 (ARM64), .NET 11.0.1 / SDK 11.0.101,
Release/JIT, SharpCoreDB 2.3.22 (`c8b8bcf0`), AppendOnly.

**Priority rule (owner, 2026-12-30)**: this work is **not** the highest priority. Real bugs are the top priority
(`priority:p1`). The epic is roadmap `priority:p2` (P1/P2 user stories) or `priority:p3` (P3 stories); no task in this
epic may carry `priority:p1`. The P1/P2/P3 labels inside this spec are **relative priorities within the epic** and do
not raise the issue's GitHub priority above a bug.

## User Scenarios & Testing

### User Story 1 - A maintainer can measure every claim reproducibly and trust the verdict (Priority: P1 within epic; roadmap p2)

A maintainer or contributor picks up a performance task later on the ARM64 machine (or the quiet Linux/Windows CI
box) and needs a protocol that produces quotable ratios rather than noise. They run the quiet-machine gate, capture
per-rep archives for the fair-PK arms, verify the plan-cache and allocation counters, and compare every after-run
with the same-run SQLite arm using paired ratios and the sign test.

**Why this priority**: every later performance claim depends on it. The 2026-12-30 research measured 1.6–1.8x
drift between consecutive runs of the same binary; a single 3-rep median is not evidence. Without this, a change
cannot be accepted or rejected honestly.

**Independent Test**: A contributor can follow `quickstart.md`, run the documented baseline commands on the quiet
box and produce an archive + report where every cell has a same-run SQLite ratio, a paired range, rep count and sign
test result, and the contract in `contracts/performance-acceptance.md` is satisfied.

**Acceptance Scenarios**:

1. **Given** a clean repository at 2.3.22 (or later) and the ARM64 machine, **When** the contributor runs the
   quiet-machine gate and the documented baseline modes, **Then** the gate verdict and every raw archive are saved,
   and a summary names each mode's rep count, paired median ratio, range and sign test.
2. **Given** a quiet gate verdict of NOISY, **When** a claim is made, **Then** the claim is marked provisional and
   the noisy finding is listed; no cell is quoted as a win from that run.
3. **Given** an allocation canary/test for a READ task, **When** the test runs on the changed build, **Then** it
   asserts the documented B/op ceiling and fails on the baseline before the change.

### User Story 2 - SQL point reads are at least as fast as SQLite on the fair-PK shape (Priority: P1 within epic; roadmap p2)

A user calling `SELECT * FROM docs WHERE id = @id` through `ExecuteQuery` gets point-read performance at parity
with or ahead of SQLite on the same-run ARM64 box, without changing the public API or the on-disk format. Today the
SQL route is 0.90x on the default arm, 0.77x on the tuned plaintext arm, and `--readtest` shows SQL 374K vs Direct
795K ops/s (2.12x). The research identified deterministic per-read waste (PK catalogue index-name rebuild 504 B and
~0.60 µs per read, SQL wrapper checks and LINQ allocations). A prototype cut SQL point-read allocation from
1,872 B/op to 1,240 B/op (−34%) without changing semantics.

**Why this priority**: READ is the only fair-PK cell consistently on the wrong side of SQLite; it is also the path
most applications exercise through a database driver. It is the highest-value, lowest-risk engine cut found.

**Independent Test**: On the quiet ARM64 box, `--pk-default` (16–24 pooled paired reps) shows a READ median paired
ratio ≥ 1.00x with a sign test p < 0.05, or the documented allocation-bound parity outcome in
`contracts/performance-acceptance.md`; the SQL point-read allocation canary passes at the agreed ceiling; the
existing parity/projection/PkPointRead tests and the regression canaries remain green.

**Acceptance Scenarios**:

1. **Given** a cached plan for `SELECT * FROM docs WHERE id = @id`, **When** `RecordPrimaryKeySeek` is called on
   the repeated PK path, **Then** it allocates 0 B/call and does not enumerate `IndexCatalog.DescribeWithKey` per
   read; index-definition changes (`CREATE`/`DROP`/`ALTER INDEX`) invalidate the cached names.
2. **Given** a cached simple-select plan that names no `CHANGES`/`LAST_INSERT_ROWID`/`LASTVAL`/`VALUE FOR`/`NEXTVAL`/
   `CURRVAL`/`SETVAL` and uses neither PostgreSQL nor T-SQL profile, **When** it executes repeatedly, **Then** the
   connection-scope decision is computed once per plan and not rescanned with seven `Contains` calls per read.
3. **Given** rows with temporal values, quoted/doubled-quote names, `rowid`/`oid`/`_rowid_`, hidden storage columns
   or a non-binary collation, **When** the simple point-read path executes, **Then** the result matches the general
   parser exactly (parity tests).
4. **Given** the post-change build, **When** the contributor runs the paired A/B, **Then** READ allocation per
   cached point read is ≤ 1,100 B/op (stretch ≤ 1,000 B/op) and the SQL-vs-Direct `--readtest` gap is materially
   smaller than the 2.12x baseline.

### User Story 3 - INSERT is a clear lead on the fair-PK shape (Priority: P2 within epic; roadmap p2)

On the fair-PK product-default arm INSERT moves from parity (1.07x, range 0.96–1.19) to a clean ≥ 1.15x lead by
removing redundant work: the PK table currently maintains two hash indexes (`id` and `name`) plus the PK B-tree;
hash-index maintenance is 8.3% of the stage time and 16.1 MB/100k rows; validation is 12.4% and encoding 20.2% of
the profiled pass; total engine allocation is 453 B/row plaintext and 621 B/row at-rest.

**Why this priority**: INSERT is already at parity; the cuts are medium risk and do not block READ. A clean lead
protects the product narrative and the batch-insert API.

**Independent Test**: A quiet-box `--pk-default` INSERT paired ratio ≥ 1.15x with sign test p < 0.05, the engine
allocation B/row drops, and unique/PK/NOT NULL constraint tests plus the full core suite are green.

**Acceptance Scenarios**:

1. **Given** a fixed-width PK table with an explicit secondary index, **When** rows are inserted, **Then** the PK
   path does not maintain a redundant hash index that is never the authoritative point-read route, or a measured A/B
   justifies the decision in the task issue.
2. **Given** a 10k-row batch, **When** `UpdateHashIndexes` runs, **Then** it reuses one key slice array across
   indexes and the hash-index dictionary growth is measured and improved (no quadratic per-batch rehash).
3. **Given** a batch of rows with known schema and no computed/generated columns, **When** validation runs, **Then**
   the fast validation plan avoids per-row/per-column dictionary lookups where the schema permits and produces the
   same errors for NULL/type/unique violations.

### User Story 4 - UPDATE/DELETE stay ahead and the slow-rep tail and encrypted cost shrink (Priority: P2 within epic; roadmap p3)

On the fair-PK default arm UPDATE/DELETE are ahead on the median but bimodal (UPDATE 1.35x, range 0.84–1.76; one
at-rest UPDATE arm measured per-rep 874K / 375K / 347K). The work first settles the real at-rest tax with an
interleaved plain-vs-tuned A/B and attributes the second `db.Flush()`; then reduces the encrypted contiguous-update
allocation chain (per-row plaintext buffer because the storage buffered-overwrite path stores the array reference)
and evaluates DELETE without payload decrypt (PK-slot proof with fallback and disagreement canary).

**Why this priority**: the engine is already ahead on the median; this is robustness and encryption-cost work with
higher correctness risk, so it follows READ/INSERT and the measurement baseline.

**Independent Test**: pooled 16–24 paired reps show UPDATE/DELETE median ratios ≥ 1.0x with the slow-mode range
reported, the at-rest tax is quoted from a paired interleaved run, and the update/delete/reopen canaries stay green.

**Acceptance Scenarios**:

1. **Given** the quiet box and a complete `plain` vs `tuned` interleaved A/B, **When** the contributor quotes an
   at-rest tax, **Then** it names the paired median, range, rep count and archive; a single 3-rep median is not
   quoted as a tax.
2. **Given** encrypted UPDATE on a contiguous fixed-width batch, **When** a storage buffered-overwrite stores the
   sealed record, **Then** the result exposes the same durable bytes after commit/reopen as today and the per-row
   new-array count is reduced only if the storage contract guarantees it is safe.
3. **Given** a DELETE batch and a deliberately corrupted/mismatched PK prefix, **When** the delete-without-decrypt
   proof is used, **Then** it falls back to the decrypt-and-verify path and never tombstones the wrong record.

### User Story 5 - SQL/ORM and mixed-workload users see less SQL-layer overhead and no mixed read/write cliff (Priority: P3 within epic; roadmap p3)

The SQL path is 1.65–1.75x slower than the Direct batch API on the no-PK shape; prepared/batch APIs are 7.36x
faster than raw literal batches in the ARM diagnostic (10–13x on the quiet Dell box). For non-point queries the
2026-12-23 audit lists per-row WHERE re-parsing, StructRow filter dictionary materialization and
projection-after-decode; for mixed workloads the RecordReadCache invalidates all pages per file mutation and clears
globally on overflow, and there are no EventCounters to measure lock/cache tails.

**Why this priority**: these are broad, higher-effort changes that help real applications and the no-PK shape as a
side effect, but they do not block the fair-PK READ/INSERT/UPDATE/DELETE milestone.

**Independent Test**: each cut has its own paired A/B and allocation/coverage test; a new mixed 70R/20U/10D
workload benchmark and opt-in EventCounters exist and show no regression on the pure-read/write arms.

**Acceptance Scenarios**:

1. **Given** an ADO.NET/EF Core/linq2db hot path, **When** the prepared/batch API is used, **Then** the provider
   benchmark or profile shows the documented cost and the docs name the recommended API shape.
2. **Given** a filtered struct-row scan or a projection query, **When** the compiled predicate/projection-before-
   decode cut is applied, **Then** results match the general path and per-row allocations drop; the WHERE corpus
   stays green.
3. **Given** a mixed read/write loop over a warm table, **When** a write touches one page, **Then** the read cache
   keeps unaffected pages warm and logs hit/evict counters; correctness after update/delete/compaction/reopen is
   preserved.

### User Story 6 - Structural options are specified and owner-gated, not started speculatively (Priority: P3 within epic; roadmap p3)

Remaining structural levers (integer PK B-tree / rowid-like key, batch engine insert API with span slices, storage
DELETE slot reuse from roadmap v2.5, PageBased evaluation) are documented as designs with cost/risk and an explicit
owner go/no-go. They are not implemented before P1/P2 empirical results exist.

**Why this priority**: high cost and blast radius; the research says only start after the low-risk cuts have been
measured on a quiet box and the remaining gap is still meaningful.

**Independent Test**: a design document exists in the repo or spec folder, with benchmark expectations, file/format
impact, migration/rollback plan and owner decision; no code change is made without that decision.

**Acceptance Scenarios**:

1. **Given** the P1/P2 results, **When** structural items are reviewed, **Then** each has a written go/no-go,
   expected gain from the research evidence, and explicit statement of on-disk/API compatibility impact.
2. **Given** no owner approval, **When** a contributor looks at the epic, **Then** the structural issues are marked
   design-only and are not picked up as implementation work.

### Edge Cases

- Quiet gate is NOISY (Balanced power plan, WSearch, Defender exclusion ineffective, build servers): claims are
  provisional; record the finding list and do not drop a slow rep to make a range look clean.
- Same-run SQLite reference drifts or spikes between reps (the ARM box showed SQLite INSERT 517K → 820K within an
  hour): use paired interleaved reps and the sign test; never compare an old absolute number to a new one.
- The SQLite native provider differs between v2.1.0 (`e_sqlite3`) and v2.3.22 (`sqlite3mc`); cross-version SQLite
  absolutes are not comparable; within a run the provider is fixed.
- Index-definition changes (`CREATE INDEX`, `DROP INDEX`, `ALTER TABLE` affecting indexes) after a PK-name cache is
  warm: cache must be invalidated and the next lookup must see the new names.
- Simple-select parity edge cases: quoted/doubled-quote names, `rowid`/`oid`/`_rowid_`, hidden storage columns,
  non-binary collations, `ORDER BY`, LIMIT/OFFSET, temporal columns, trailing semicolons, comments.
- Table with no PK, composite PK, multi-writer/MVCC layout, read-only handle, random-order keys, empty table,
  tombstoned records, stale B-tree entries.
- Encrypted vs plaintext: `NoEncryptMode=true` is diagnostics only; default posture stays encrypted and must be
  reported side by side with plaintext.
- Allocation canaries under GC / tiering: assert deterministic allocation counts, not single timings; CI excludes
  `Category=Performance` and `Category=Allocation` where appropriate (coverage job excludes Allocation).
- Second `db.Flush()` inside the timed window: distinguish a redundant barrier from the real FullSync fsync; never
  change durability to win.

## Requirements

### Functional Requirements

- **FR-001**: Every performance claim in this epic MUST be based on same-run ratios against the same-run SQLite
  arm, with per-rep values archived, pooled paired reps (minimum 16, target 24 for final claims), a paired range
  and a two-sided sign test p < 0.05. A range that straddles 1.00x is reported as undecided, not rounded.
- **FR-002**: The measurement protocol MUST gate on `scripts/quiet-machine.ps1` (QUIET verdict for quotable claims)
  and MUST report the quiet verdict, machine/OS/.NET/engine specs, arm mode and SQLite pragma regime with every
  archive. Noisy-box runs are provisional and labelled as such.
- **FR-003**: The SQL point-read path MUST reduce avoidable per-call allocation and CPU overhead so a cached
  `SELECT * FROM docs WHERE id = @id` allocation falls from 1,872 B/op to **≤ 1,100 B/op** (stretch ≤ 1,000 B/op)
  and `Table.TrySelectIndexedPointLookup` from 1,446 B/op to **≤ 1,000 B/op**, with `RecordPrimaryKeySeek`
  allocating **0 B/call** on the cached path. Target outcome on the quiet ARM64 box: READ paired ratio ≥ 1.00x
  with sign test p < 0.05, or a written explanation if noise blocks the claim.
- **FR-004**: `INSERT` on the fair-PK product-default arm MUST improve from parity (1.07x, range straddling 1.00x)
  to a clean **≥ 1.15x** paired median ratio with sign test p < 0.05 by removing redundant index maintenance and
  validation/encoding allocations, without changing on-disk format, constraint semantics or durability.
- **FR-005**: `UPDATE` and `DELETE` MUST retain median ratios ≥ 1.00x vs SQLite and the slow-rep bimodality must be
  quantified and improved where measurable; the at-rest encryption tax MUST be measured with an interleaved
  `plain` vs `tuned` A/B and never reduced by disabling or weakening encryption defaults. DELETE without payload
  decrypt is gated on a disagreement canary and reopen byte-identity evidence.
- **FR-006**: All existing guarantees MUST remain green: SQLite compatibility suite, WAL/FullSync default,
  reopen round-trip matrix, format compatibility policy, fixed-width layout default unchanged, single-file/
  directory parity, public API surface compatible (ApiCompat), and the repository regression canaries listed in the
  constitution. No task may weaken a guarantee to win a benchmark.
- **FR-007**: Each task MUST ship with a guide for the implementer (goal, files, design constraints, canaries,
  measurement commands, acceptance criteria) and the exact verification steps in `quickstart.md`. A task is done
  only after its canary fails before/passes after, the paired A/B is archived, the full core suite is green, the
  coverage floor (18% project, 50% of new lines) and Sonar gate are satisfied, and the worklog/CHANGELOG entry is
  written.
- **FR-008**: Prepared/batch/SQL-free APIs and ORM/ADO.NET routes MUST be profiled and documented so consumers can
  use the fastest supported shape; the SQL literal cell remains published beside the prepared cell, never averaged.
- **FR-009**: Mixed-workload and non-point-query findings from the 2026-12-23 audit that are selected for
  implementation (compiled WHERE predicates, projection before decode, range-based read-cache invalidation/LRU,
  opt-in EventCounters) MUST each have an independent benchmark/canary and preserve general-path parity.
- **FR-010**: Structural items (integer PK B-tree/rowid-like key, batch span insert API, DELETE slot reuse,
  PageBased evaluation) MUST remain design-only until the owner approves based on measured P1/P2 results; no
  implementation issue may start from this epic without that approval.
- **FR-011**: Every GitHub issue in this epic MUST carry `type:epic` for the parent and applicable labels from the
  repository set: `performance` (all task issues), `enhancement` or `investigation` or `documentation` as accurate,
  and `priority:p2` or `priority:p3` per the owner's rule — **never `priority:p1`**, which is reserved for real
  bugs. The issue body MUST include the task ID, the guide, labels/priority, size/estimate, dependencies and
  acceptance criteria; the epic body MUST link every child and the spec artifacts.
- **FR-012**: The worklog (`docs/performance/WORKLOG.md`) and `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md` /
  `docs/manual/performance.md` as applicable MUST record the final outcome, including unflattering results and any
  withdrawn claims; no superseded reading is silently removed.

### Key Entities

- **Epic task**: one GitHub child issue with a `Tnnn` ID in `tasks.md`, a guide, labels, priority, size, dependency
  links and acceptance criteria.
- **Measurement archive**: JSON under `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/` with run
  metadata (mode, engine, config, SQLite pragmas, reps, per-rep rows, paired ratios).
- **Acceptance contract**: `contracts/performance-acceptance.md` — invariants, reference rows, state checklist,
  per-phase entry/exit gates and the implementer guide template.

## Success Criteria

- **SC-001**: A contributor can reproduce the 2026-12-30 baseline on the ARM64 machine (or quiet box) using only
  `quickstart.md`; the archive set and summary match the documented baseline within the box-noise protocol, and the
  quiet-gate verdict is recorded.
- **SC-002**: READ allocation canary passes at ≤ 1,100 B/op (stretch ≤ 1,000) for cached SQL point reads, and the
  quiet-box `--pk-default` READ paired median ratio is ≥ 1.00x with sign test p < 0.05 (or a written provisional
  verdict with all evidence).
- **SC-003**: The INSERT paired median ratio on `--pk-default` is ≥ 1.15x with sign test p < 0.05, with engine
  B/row reduced from 453 B/row (plaintext) / 621 B/row (at-rest) and no constraint/format regression.
- **SC-004**: UPDATE/DELETE medians remain ≥ 1.00x; the slow-rep range is documented over ≥ 16 pooled reps; the
  at-rest tax is quoted from an interleaved plain-vs-tuned A/B; the DELETE proof (if attempted) has a red/green
  disagreement canary and reopen evidence.
- **SC-005**: SQL/ORM/mixed tasks have benchmark or allocation evidence and preserve parity; optional EventCounters
  are additive and off by default.
- **SC-006**: All regression canaries, the full core suite, coverage floor and Sonar quality gate are green for the
  completed phases; no public API, format, encryption, durability or fixed-width-default change was introduced
  without an owner decision.
- **SC-007**: Every open task is tracked by its own labelled GitHub issue linked from the epic, and every closed
  issue cites its archive, test/canary and worklog/CHANGELOG update.

## Assumptions

- The ARM64 machine (Snapdragon X2 Elite Extreme, 18 cores up to 4.8 GHz, 47.6 GB, Windows 11 build 28000) is the
  reference box for developer-facing benchmarks; the quiet gate must pass before any final claim. If it cannot be
  quieted, claims stay provisional and are repeated with interleaved paired reps on a quiet box.
- SQLite's reference is live SQLite via the existing `Microsoft.Data.Sqlite.Core` + `SQLite3MC.PCLraw.bundle`
  provider with `journal_mode=WAL, synchronous=NORMAL`; the provider is fixed within a comparison run and never
  swapped mid-A/B.
- No new NuGet packages, no upgrade of the pinned .NET 11 SDK, no version bump or pack/publish in this epic.
- `xunit.v3` 4.0.0 test projects; new slow/benchmark tests carry `[Trait("Category","Performance")]` (and allocation
  canaries `[Trait("Category","Allocation")]`) so default CI excludes them correctly.
- The 2026-12-30 research and benchmark archives are the starting evidence; the next session re-validates baseline
  on a quiet box before implementing any cut.

## Out of Scope

- **Real bug fixes** (`priority:p1`): they outrank this epic and are not part of it (e.g., open bug issues and any
  new bug found while working here must be fixed in its own session under the bug-fix duty rule).
- **Functional SQL feature work, server mode, pgwire, T-SQL, EF Core features, DiskANN, vector search, event
  sourcing, CQRS**: specs 013–018 and their epics; nothing here edits those subsystems.
- **Disabling encryption, weakening WAL/FullSync durability, flipping the fixed-width layout default, changing the
  on-disk format, breaking public API/package validation, using `System.Numerics.Vector<T>`**: forbidden rails.
- **LiteDB/BLite parity work**: LiteDB is already 1.7–26x behind on every ARM cell; BLite remains unmeasurable.
- **PageBased engine adoption/default change**: out of scope unless a future owner decision and design say
  otherwise (evaluated only as a design note in US6).
- **Implementation in this delivery**: only specification, plan, research, tasks, checklist, contract and GitHub
  issues/links — no source or test code changes.

## Dependencies and Coordination

- Depends on the completed research report and ARM64 benchmark publication (already in the repo, commits `2ea79c31`
  and `d5a3368c` on branch `mpcoredeveloper-honest-benchmark-arm64`).
- Coordination boundary: do not touch `Services/SqlParser.TSql*.cs`, `Tsql*` test classes, `SharpCoreDB.Server*`,
  or the T-SQL/Postgres probe corpora owned by specs 013–018; the READ SQL fixes touch `SqlParser.Core.cs` and must
  keep the T-SQL parser tests green.
- The epic itself is roadmap `priority:p2`; children follow the per-task priority in `tasks.md` and the issue guide.