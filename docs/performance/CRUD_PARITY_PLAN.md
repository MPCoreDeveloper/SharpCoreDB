# Fair-PK CRUD parity plan

**Status:** draft for owner review. No engine change is authorized by this file.
**Date:** 2026-12-17.
**Branch context:** `master` @ `2d1d21c3` (2.3.13).
**Question it answers:** can SharpCoreDB match or beat SQLite on every CRUD operation with the C# 15 / .NET 11 line already in this tree, without disabling encryption, weakening durability, or flipping the fixed-width default?

This plan is the implementation schedule for that question. It is not a new storage engine. The reporting channel, once work starts, stays `docs/performance/WORKLOG.md` (append-only).

## 0. Verdict this plan is built on

Equivalent on all four CRUD operations is technically achievable on the fair-PK shape, batched, with the C# 15 / .NET 11 runtime already shipping. A stable clear win (about 1.2×) on encrypted `FullSync` against SQLite plaintext `synchronous=NORMAL` is not a realistic claim. C# does not make AES-GCM free, and it does not make a managed string B-tree as cheap as SQLite's integer rowid for a random single-row autocommit.

The gap the chart names is small enough that language sugar will not close it, and large enough that one extra heap array plus one AES call per row explains it.

Source of the chart: `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/pk_default_20261217_180427.json`, run after `2d1d21c3`. SQLite reference: `journal_mode=wal, synchronous=1`. Ratio is SharpCoreDB ÷ SQLite. The chart's headline is the paired median; the JSON stores median ops only, so the two statistics diverge on DELETE.

| Operation | SharpCoreDB | SQLite | ratio of medians | chart (paired median) |
|---|---:|---:|---:|---|
| INSERT | 246,484 | 158,214 | 1.56× | 1.56× (1.15–1.67) |
| READ | 116,154 | 104,160 | 1.12× | 1.10× (1.00–1.20) |
| UPDATE | 630,171 | 736,214 | 0.86× | 0.86× (0.67–0.99) |
| DELETE | 795,336 | 963,799 | 0.83× | 0.91× (0.49–0.91) |

UPDATE needs +16.8% to match: 15.87 ms versus 13.58 ms on 10,000 rows, **229 ns/row**. DELETE on the ratio of medians needs +21% (**219 ns/row**). The chart's 0.91× is the optimistic paired median; with three reps and a range of 0.49–0.91 the median equals the ceiling, so at least one rep collapsed. Those per-rep rows are not in the JSON. They cannot be reconstructed.

Trajectory of the same `--pk-default` cell:

| Date | UPDATE | DELETE |
|---|---:|---:|
| 2026-10-11, published v2.1.0 | 0.53× | 0.47× |
| 2026-11-29 | 0.56× | 0.63× |
| 2026-12-17 | 0.86× | 0.83–0.91× |

November `--pk` fixed-width, same run: plaintext UPDATE 0.92× SQLite, at-rest UPDATE 0.44× (tax 2.10×); plaintext DELETE 0.77×, at-rest DELETE 0.54× (tax 1.42×). Parallel record encryption (plan 006) later cut the UPDATE tax from about 1.95× to about 1.59×. Today's encrypted default UPDATE at 630k can mean either that the tax has collapsed (story A: the remainder is parse, copies, lock, flush) or that plaintext is now ahead and the chart is the remaining tax (story B). Those two stories imply opposite next code changes. Phase 0 exists to choose.
## 1. What "every CRUD" means here

Three readings, only the first is in scope.

1. **In scope.** INSERT, READ, UPDATE, DELETE on the fair-PK shape the chart measures: `id INTEGER PRIMARY KEY`, product `DatabaseConfig`, encryption on, AppendOnly, 100,000 inserts then 10,000 ascending updates of `score` and 10,000 ascending deletes, one batch transaction. This is `--pk-default`.
2. **Out of scope.** The PK-less `docs` job and PageBased, compared with SQLite's `INTEGER PRIMARY KEY` rowid. That is a different operation (secondary index versus rowid). Trap 4. Flipping the fixed-width default to chase it is a measured regression and stays forbidden.
3. **Out of scope as a win condition.** One autocommit single-row UPDATE, encrypted, `FullSync`, against SQLite `synchronous=NORMAL`. AES and a possible fsync cannot be hidden there. The benchmark, and any serious application, runs this work in a transaction. That transactional shape is the one this plan can make equivalent.

INSERT 1.56× and READ 1.10× are not yet claims. SQLite's INSERT arm still allocates a command and five parameters per row (`RunSQLite` in `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/Program.cs`). READ allocates a command per row. UPDATE and DELETE on that arm are already one prepared command. Phase 5 makes INSERT and READ the same shape before either number is published as a win.

## 2. Done

Not "the median crept to 1.01× on one three-rep run". Done, same run, SharpCoreDB ÷ SQLite:

- Fair-PK plaintext: all four operations ≥ 1.00×, the range does not straddle 1.00×, and no rep halves.
- Fair-PK encrypted default: UPDATE and DELETE ≥ 1.00×, or ≥ 0.95× only when the phase-0 split shows the rest is AES plus `FullSync` and plaintext is already ahead. Range clean.
- INSERT and READ claimed only against a SQLite arm that also holds one prepared command. The current 1.56× INSERT does not count.

Rails that do not move:

- Encryption stays on in the product default. `NoEncryptMode` is a labeled opt-out, never the published win.
- `WalDurabilityMode` stays `FullSync` unless the owner labels a separate arm. Matching SQLite `NORMAL` by weakening the default is not a win.
- The fixed-width default is not flipped (trap 3, measured −24% on the PK-less shape).
- No format change, no WAL-semantics change, no `System.Numerics.Vector<T>`.
- A change that measures "the same" is recorded as not shipped.

Quote ratios, never lone absolutes. Eight reps minimum before a cell is quoted. Per-rep rows are archived next to the median (phase 0). The harness rule already in `ReportPaired` stands: a range that straddles 1.00× is re-run, not rounded.

## 3. Why C# 15 is enough, and which features are not the lever

The C# 15 surface was already audited (`docs/net11/NET11_C15_AUDIT.md` §4.9). Union types, extension members, collection expressions and closed hierarchies do not move this cell. NativeAOT measured 0.85–0.88× of JIT on this UPDATE cell (session 78). SIMD and AVX-512 do not touch a scalar `score` patch or an AES-NI call. Runtime Async does not touch this synchronous path. Server GC is a host lever, not an embedded default; it may calm collapsed reps, it is not the algorithm.

What can close 229 ns is already in the runtime and not yet used to the end on this path:

| What SQLite does not pay | What this path still pays | Lever already in the tree | Effect on the 229 ns |
|---|---|---|---|
| One prepared command | Scanning 10,000 distinct SQL strings | Not a smarter parser. `specs/003` refuted an internal shape cache: building the template requires the scan. `ExecuteBatchPrepared` already classifies once. Measured 4.69× faster than the raw arm, on a different workload. | If parse is still 0.3–0.6 µs/row, this is larger than the whole gap. |
| No per-row object | Decrypt array, second `new byte[FixedSize]`, encrypt array, `pk.ToString()` | `Span`, one slab, compare the PK as `long` | Removes the collapse (0.49× and 0.67×) and part of the median. |
| No per-row lock | `appendLock` plus a dictionary insert per sealed row, while AES already runs on `Parallel.For` | Merge thread-local lists once under the lock | The serial tail after AES is amortized across 12 cores. |
| One commit | `CommitSync` plus `FlushTransactionBuffer`, then `db.Flush()` inside the timed window | Measure first. Dropping a redundant flush is not a durability trade if commit already made the batch durable. | 0.5–2 ms on a 16 ms phase is half the gap. |

AES compute is not the ceiling on this batch. 10,000 frames of about 130 bytes, parallel across 12 cores, is tens of microseconds of wall time, not milliseconds. The November 2.10× tax was overhead around the call. That overhead is C# work.

The path the chart actually takes is already the fast path, not the generic loop: `ExecuteBatchSQL` → `TryScanCanonicalDml` → `TryBulkUpdateContiguousFixedWidth` / `TryBulkDeleteContiguousFixedWidth`. Fixed-width, inline 24, no overflow, ascending keys, physically contiguous. DELETE defers index maintenance and only writes a tombstone. The decrypt on DELETE exists to prove the PK slot matches the requested key.

Refuted, do not reopen: internal DML shape cache (`specs/003`); commit page-assembly (`specs/005`, commit 10.6 → 32.0 ms); `new Dictionary(1)` (no saving); identity-remap INSERT fast path (894 → 891 B/row); flipping the fixed-width default.

## 4. Phases

A day is one focused session: the change, a canary, the core suite, and one gate. The first gate on this box often fails on noise. A confirmation re-run is included in the range. Do not bundle cuts. A bundled change has already been unattributable in this campaign.

### Phase 0 — measure, almost no engine code

**1 day. Blocks everything else.**

- Persist per-rep rows and paired ratios in the JSON. `ReportPaired` / `MedianArm` in `Program.cs` today keep the median ops only. Half a day, including a test that the file contains the rows.
- One quiet run, eight reps, three arms in the same session: `--pk-default` (the chart), `--pk` fixed-width plaintext and at-rest, and `--pk-default` with the existing `async` variant (`SHARPCOREDB_PK_DEFAULT_VARIANT=async`).
- One encrypted stage profile of UPDATE and DELETE. `--pk-profile` forces plaintext `BuildConfig` and does not describe this cell. That is a harness flag, not an engine change.
- In the same session, the arms that already exist and that this plan would otherwise rebuild: `--pk-prepared` and `--pk-default-batch`. `ExecuteBatchPrepared` already covers UPDATE and DELETE. `UpdateBatch` / `DeleteBatch` already skip SQL. If either is already ≥ 1.00×, the gap is the literal-SQL layer, not storage.

Written verdict, three lines:

1. Story A or B: is the encryption tax still above about 1.3×, or has it collapsed?
2. What share is parse, what share is the second `Flush()` after `CommitSync`, what share is decrypt on DELETE?
3. Is prepared or SQL-free already at or over 1.00×?

At least one later phase drops out after this. That is the saving.

### Phase 1 — allocation chain on the contiguous path

**2 to 3 days. Do this regardless of story A or B.** It explains the collapsed reps, and it is the only cut that can move the median without a correctness decision.

Three cuts, one at a time, each with a canary before the next.

1. Compare the PK slot as `long`, not via `ToString()` on a box. `TryReadContiguousFixedWidthRecords`, the check around the PK slot compare. Smallest diff, largest noise win. Half a day.
2. Decrypt into the buffer that is patched and sealed. Today: decrypt array, copy into `raw`, second `new byte[FixedSize]`, encrypt array. A shared scratch is forbidden — `BufferOrWriteOverwriteInPlace` stores the array reference. The win is one fewer allocation and one fewer copy per row, not reuse of the same array. 1 to 1.5 days, including a test that two buffered overwrites are not the same instance.
3. Replace the per-row `appendLock` plus dictionary insert with thread-local lists merged once under the lock. AES stays parallel. 1 day. Do this only if the phase-0 profile names the lock as the tail. Otherwise skip it.

Files: `src/SharpCoreDB/DataStructures/Table.CRUD.cs`, `src/SharpCoreDB/Services/Storage.Append.cs`, and `CryptoService.cs` only if decrypt needs a caller-supplied buffer. Tests: an allocation canary under `tests/SharpCoreDB.Tests/Net11/`, plus `FixedWidthBulkUpdateTests`, `FixedWidthPatchTests`, `FixedWidthBulkDeleteTests`, and the reopen matrix. No format change.

Done when the canary pins a drop, and a re-run of `--pk-default` keeps the worst UPDATE rep above about 0.85× and the worst DELETE rep off 0.50×. The median may still be under 1.00×. That decides whether phase 3 is required.

### Phase 2 — do not silently replace the chart

**0.5 to 1 day, and only if phase 0 shows prepared or SQL-free already winning.** No new API unless the dictionaries eat the win.

`ExecuteBatchPrepared` still takes a `Dictionary` per row. If phase 0 shows that overhead consuming the win, the follow-up is an overload with two parallel sequences (`ReadOnlySpan<long>` keys, `ReadOnlySpan<double>` scores), not a new parser. That is one extra day, additive, no signature break.

Publication: the SQL cell (`ExecuteBatchSQL`, the chart) and the prepared cell both stay. The prepared cell is the fair engine comparison, because SQLite is already prepared there. The SQL cell stays the literal workload. Do not average them into one number.

If prepared is already ≥ 1.00× and the SQL cell is not, the remaining product work is documentation plus the paths applications actually take (ADO.NET, EF Core, linq2db), not another scanner. Coalescing a loop of single `ExecuteNonQuery` calls onto the contiguous path is a separate project, listed under out of scope.

### Phase 3 — DELETE without a payload decrypt

**2 to 4 days. Only if phase 0 names decrypt as a material share and phase 1 still leaves DELETE under 1.00×.** This is the only proposal that can structurally clear the DELETE cell, and it is a correctness change.

Tombstone from the index position plus the length prefix. Fall back to the current decrypt-and-verify path when the prefix is not the expected ciphertext size. Deferred indexes already allow a stale index. The tombstone is the durable truth. A test has to prove that, not a comment.

Do not ship without:

- a canary that builds an index/file disagreement and shows the fallback catching it;
- `FixedWidthBulkDeleteTests` and the reopen matrix green;
- a profile where encrypted DELETE `row-locate` drops, and the bytes after reopen are identical.

If the canary finds a disagreement the prefix check misses, this phase stops. No "almost". Expect DELETE on the encrypted default to remain on the tax, and claim equivalence only on the plaintext arm.

### Phase 4 — the second flush

**0.5 to 1.5 days. Only if phase 0 attributes time to it.**

`ExecuteBatchSQL` already calls `CommitSync` and `FlushTransactionBuffer`. The harness then calls `db.Flush()` inside the timed window. Two outcomes:

- The second flush rewrites metadata or syncs again after commit already did. That is a timed-window bug or a redundant barrier. Removing it is not a durability trade. Half a day, plus the existing flush tests (`IDatabase.Flush` versus `ITable.Flush`, the #532 barrier).
- It is the real `FullSync` fsync, and SQLite `NORMAL` does not do that. Do not change the default. Publish it as a labeled arm beside the default. Owner decision, no code in this phase.

### Phase 5 — fair INSERT and READ, then claim

**1 day of harness, plus half a day only if the fair run falls under 1.00×.**

Give SQLite INSERT and READ one prepared command, built outside the timed window. That is the correction UPDATE and DELETE already received in session 31.

Re-measure. If INSERT then falls under 1.00×, that is a separate INSERT phase, not something to hide in this UPDATE/DELETE plan. The December campaign already cut INSERT stage allocation from 899 to 427 B/row. A new INSERT round starts from that profile, not from an assumption.

## 5. Effort

| Phase | When | Days | Code |
|---|---|---:|---|
| 0 Measurement, JSON rows, existing prepared/batch arms | first | 1 | harness |
| 1 Allocation chain | always after 0 | 2–3 | engine |
| Re-measure | after 1 | 0.5 | none |
| 2 Publish prepared versus SQL | only if 0 already shows a win | 0.5–1 | at most a span overload |
| 3 DELETE without decrypt | only if 0 and 1 do not clear it | 2–4 | engine, correctness |
| 4 Second flush | only if 0 attributes time to it | 0.5–1.5 | small or none |
| 5 Fair INSERT/READ | parallel with 1; claim only after the run | 1–1.5 | harness |

Critical path to a verdict on the chart: phase 0 + phase 1 + re-measure, **4 to 5 days**.

If phase 3 is required and one experiment is rejected, add 2 to 4 days plus a lost day. Realistic ceiling of this program: **8 to 12 days**. More than that is scope listed below.

The cheapest stop is after phase 0, if prepared or SQL-free is already ≥ 1.00× and the SQL cell is only paying parse. The remaining work is then a publication choice, not an engine round. That chance is real: `ExecuteBatchPrepared` and `UpdateBatch` exist, and they have not been placed in the same run as this chart.

## 6. Out of scope

- Disabling encryption, switching `FullSync` to `Async`, flipping the fixed-width default, making PageBased the default.
- An internal shape cache. `specs/003` is closed.
- Page-assembly of the commit flush. `specs/005`, 3× slower, closed.
- Storage-level DELETE slot reuse (roadmap v2.5). It helps the next insert, not these 10,000 deletes.
- An integer PK index. 3 to 5 extra days, useful for random point updates only after the batch cell is already equivalent. Do not start it because the session is open.
- Coalescing single ORM statements onto the batch path. 3 to 5 days, a different product problem than the chart.
- The PK-less `docs` job and the single-file JSON rewrite. Different paths. The O(n) rewrite stays an owner layout decision.

## 7. Files a session will touch

Harness only, phase 0 and 5:

- `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/Program.cs`

Engine, phase 1 and maybe 3:

- `src/SharpCoreDB/DataStructures/Table.CRUD.cs`
- `src/SharpCoreDB/Services/Storage.Append.cs`
- `src/SharpCoreDB/Services/CryptoService.cs` only if a caller-buffer decrypt is required

Tests that must stay green, and new canaries beside them:

- `FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`
- `ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`, `WritePathProfilerTests`
- `FixedWidthInlineValueTests.Reopen_KeepsInlineAndOverflowValues`
- a new allocation canary under `tests/SharpCoreDB.Tests/Net11/`

No `DatabaseConfig` default changes. No version bump. No pack or publish.

## 8. Stop rule

Stop when section 2 is met. Do not continue into the integer PK index, ORM coalescing, or slot reuse because the session is warm. An experiment that measures the same is logged as not shipped and the next phase is chosen from the phase-0 verdict, not from the original list.

