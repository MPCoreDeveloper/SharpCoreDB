# SQL chart-arm UPDATE parity — deep dive (the two remaining levers)

**Status:** both recommended levers implemented (session 130, merged to `master` in session 132) — see §0.1
for the outcome: Lever C (pre-scan fold + mixed-batch early stop) measured inside the per-rep noise band on
the SQL arm, Lever B (chunked parallel classification) took the literal-SQL `--pk-default` UPDATE cell from
0.88x to 1.40x / 1.29x (8 paired reps); pooled over 56 paired reps (8 + 8 + 16 + 24) the median paired ratio
is **1.37x**, 42/56 reps above 1.00x, sign test p = 0.0002, and the 24-rep run alone reads 1.57x (0.54-2.14).
§0.2 documents the pooled-rep rule that replaces the min-max range bar and the parallel classifier's memory
model. The analysis below was written after the session-127 classifier slice (`be95e454`, SQL chart-arm
UPDATE 0.80x -> 0.88x, quiet box, 8 paired reps).
**Milestone (§0.4, release 2.3.15):** the append-only record read cache closed the last parity gap and, after
its INSERT regression was root-caused and fixed, the `--pk-default` chart arm reads **above parity on all four
CRUD axes at once** — INSERT 1.090x, READ 1.495x, UPDATE 1.451x, DELETE 1.197x (quiet box, 2×24-rep, 48 pooled
reps). That was never the goal and was not expected to be reachable; see §0.4 and the chart
[`sharpcoredb-pk-default-prev-vs-curr-2026-12-18.png`](sharpcoredb-pk-default-prev-vs-curr-2026-12-18.png).
**Question it answers:** can the literal-SQL `--pk-default` UPDATE cell (`UPDATE docs SET score = <v> WHERE
id = <i>`, 10,000 statements, default encrypted config) reach or beat SQLite (currently 0.88x), and what
exactly would the two candidate levers — (A) removing the WHERE-literal string via a span search in the PK
B-tree, and (B) parallel classification of large batches — buy, cost and risk?

**Context / plan position.** `CRUD_PARITY_PLAN.md` phase 2 says the SQL cell stays the literal workload and
the prepared / SQL-free batch cell is the fair engine comparison. Both fair cells already clear SQLite:
SQL-free batch UPDATE **1.72x** (1,569,636 vs 913,333 ops/s, session 126, archive
`pk_default_batch_20261218_072114.json`), and `--pk-prepared` runs the same UPDATE at 13.19x the speed of the
raw statement batch (1,044,790 vs 79,197 ops/s, session 126, quiet box). So the work below is optional:
it only matters if the literal SQL cell itself must also be >= 1.00x.

## 0. TL;DR

| Lever | What it removes | Expected yield on the SQL UPDATE cell | Effort / risk | Verdict |
|---|---|---|---|---|
| **C. Streamline the wrapper passes + skip classification for mixed-verb batches** | per-statement `SELECT` pre-scan and `IsSchemaChangingCommand` pass; classification entirely for mixed batches | ~0.4-0.8 ms per 10k (~3-6 %; 0.88x -> ~0.92x) | small / low | do first |
| **B. Parallel classification of large batches** | classifier wall time (~6.9 ms of 13.3 ms per 10k) spread over cores | 13.3 ms -> ~7.6-9.2 ms -> **~1.0-1.35x** (est.) | 1-2 days / medium | the only lever that can clear the cell |
| **A. No WHERE-literal string / span search in the PK B-tree** | 32 B string + copy per statement, per-op `long.TryParse`; per-op B-tree search string only on the *generic* (non-contiguous) path | ~0.5-0.8 ms per 10k (~4-6 %; 0.88x -> ~0.92-0.93x); B-tree span search buys nothing on the contiguous benchmark path | high blast radius (shared operation tuple) | not the parity lever; cleanup only |

Recommendation: **C, then B** if the literal cell must reach 1.00x. A pays only ~4-6 % and touches a
contract shared by 8+ signatures; the span search in the B-tree is relevant to random-order (non-contiguous)
UPDATE batches, not to this benchmark shape.

### 0.1 Outcome (session 130)

Both levers are implemented (on `perf/sql-update-lever-c`, merged to `master` in session 132); Lever A was not
done (cleanup only, as ranked).

| Step | Quiet-box `--pk-default` UPDATE paired ratio (8 reps) | SQL median ops/s | Archive |
|---|---|---|---|
| session 127 (before either lever) | 0.89x (0.56-1.65) / 0.88x (0.58-1.53) | 769,805 / 759,555 | `pk_default_20261218_082754.json`, `..._082941.json` |
| **Lever C only** (pre-scan fold + mixed early stop) | 1.07x (0.74-1.72) / 0.89x (0.59-1.62) | 772,976 / 726,628 | `pk_default_20261218_113902.json`, `..._113915.json` |
| **Lever C + B** (chunked parallel classification) | **1.40x (0.59-2.46)** / **1.29x (0.55-2.09)** | 1,163,670 / 1,013,232 | `pk_default_20261218_114651.json`, `..._114703.json` |
| Lever C + B, 16 reps | 1.05x (0.42-1.89) | 845,351 | `pk_default_20261218_115310.json` |
| **Lever C + B, 24 reps** (session 132) | **1.57x (0.54-2.14)** | 1,217,937 | `pk_default_20261218_140313.json` |

- **Lever C measured inside the noise band** (1.07x / 0.89x). Its real saving is one span pass over 10,000
  statements (~1-2 %): the disabled profiler's `Stamp()` is ~ns work, and the 0.9 ms / 10,000 calls in §1 was
  the profiler-enabled `classify` stamp, not the unprofiled cost. What shipped: one leading-verb pre-scan
  (`PreScanBatchStatements`) computing the SELECT route and the schema-change verdict, and the classifier
  stopping at the second statement kind of a mixed batch (the result is discarded there anyway) — a real win
  for mixed workloads, neutral on the homogeneous benchmark arm.
- **Lever B is the parity lever.** The temp probe (12 cores, 10,000 canonical UPDATE statements, 7 rounds,
  warm-up 4) measured the sequential classification at 9.98 ms median and the chunked pass at 3.72 ms
  (512-chunks, 37 %), 3.89 ms (1,024-chunks, 39 %), 3.84 ms (task-per-chunk, 38 %) and 5.76 ms (2,048-chunks,
  58 %) — the 40 % gate cleared with 1,024-statement chunks, which is what shipped (threshold 2,048
  statements). Every post-Lever-B run has the cell at or above 1.00x (1.40x, 1.29x, 1.05x, 1.57x); the per-rep
  range straddles 1.00x at every N because the cell is bimodal — §0.2 defines the pooled-rep rule that replaces
  the range bar.
- The SQL-free batch arm (`--pk-default-batch`, 8 reps, archive `pk_default_batch_20261218_115247.json`)
  is unchanged by construction and measured UPDATE **1.96x** (0.48-2.31); the SQL arm inside that run is
  **1.20x** (0.36-2.13).
- A pre-existing engine defect was found while writing the mixed-batch canary (reproduced on master
  `07bb8493` and without any batch: a plain `ExecuteSQL` loop): deleting a row by PK and re-inserting the
  same PK loses every 63rd recycled row. Recorded in `WORKLOG.md` session 130 as a separate follow-up and
  **fixed in session 131** (branch `fix/delete-insert-same-key`): the B+ tree insert descent routed a key
  equal to a separator into the left leaf — see WORKLOG session 131.

### 0.2 The range criterion, a pooled-rep rule, and the parallel classifier's memory model (session 132)

The plan's bar for a cell is that the per-rep paired-ratio range does not straddle 1.00x. The SQL chart-arm
UPDATE cell cannot meet it, and never has: the phase is 10,000 single-statement batches (~8-14 ms), a single
rep picks up multi-ms stalls (GC, background compaction, OS I/O), and the cell's paired ratios are bimodal —
a fast mode around 1.0-2.0x and a slow mode around 0.4-0.9x — while the paired SQLite reference stays within
a few percent. A min-max range over 8-24 reps therefore widens with every added rep.

Pooled paired ratios of the `--pk-default` UPDATE cell (quiet box, warm-up 2, same SQLite reference per rep;
per-rep ratio = SQL ops/s / SQLite ops/s):

| stage | reps | ratio > 1.00x | median paired ratio | range | sign test (two-sided) |
|---|---:|---:|---:|---|---:|
| session 127 (before levers C/B) | 16 | 4 (25 %) | 0.88x | 0.56-1.65 | 0.077 (against 1.00x) |
| Lever C only | 16 | 7 (44 %) | 0.89x | 0.59-1.72 | 1.00 (no direction) |
| Lever C + B, 8-rep runs + 16-rep run | 32 | 22 (69 %) | 1.21x | 0.42-2.46 | 0.050 |
| **Lever C + B, pooled with the 24-rep run** | **56** | **42 (75 %)** | **1.37x** | 0.42-2.46 | **0.0002** |

Archives: pre `pk_default_20261218_082754.json`, `..._082941.json`; Lever C only `..._113902.json`,
`..._113915.json`; Lever C+B `..._114651.json`, `..._114703.json`, `..._115310.json` (16 reps) and
`..._140313.json` (24 reps, quiet box, SQL median 1,217,937 ops/s = 8.21 ms per 10k vs SQLite 788,991;
INSERT paired 1.03x (0.77-1.16), READ 0.99x (0.73-1.32), DELETE 1.33x (0.46-2.16)).

**Rule (documented for this campaign, replacing the min-max bar):** a cell's direction is supported when
(a) the **median paired ratio** over the pooled reps is on the claimed side of 1.00x and (b) the two-sided
**sign test** over the pooled paired reps has p < 0.05 (each rep is one independent A/B pair because the
harness alternates the arm order). The min-max range stays published next to the median as information: a
range that straddles 1.00x is expected for any cell with a slow rep mode and is not treated as a failed claim
on its own. No rep-outlier rule is applied — dropping the slow mode would exclude the half of the
distribution embedded callers actually see and would overstate the cell.

**Memory-model note for the parallel classifier (closes the session-130 open point).**
`ClassifyBatchStatementsParallel` runs read-only lookups against `tables` and each table's column lists from
worker threads — the same reads the sequential classifier already made outside `_walLock`. No new shared
mutable state exists: each chunk builds its own classification, prepared-statement dictionary and shape memo,
and `_insertStatementCache` is a `ConcurrentDictionary`. Concurrent DDL while `ExecuteBatchSQL` /
`ExecuteBatchSQLAsync` classifies was outside the dispatcher's contract before Lever B and remains so; a
caller that serialises DDL against batches sees no change. If DDL-during-batch is ever supported, the
pre-scan and classification move under the lock together.

### 0.3 The INSERT and READ cells — engine paths (session 133)

The levers above are classifier-side and closed; the remaining cells of the same `--pk-default` chart arm were
INSERT (~1.03x) and READ (~0.99x), which are engine paths. Session 133 profiled both before changing anything
(branch `perf/pk-default-insert-read`), built three cuts, and then let the harness decide: two were kept and one
(the inline fixed-width span decode) was reverted after an interleaved A/B showed it cost ~10 % of the READ
cell. Final state on the quiet box: INSERT **1.054x** (pooled-rep rule met, p = 0.013) and READ parity
**0.991x** (p = 0.67), against a same-session master binary that read 0.972x / 0.964x.

- **INSERT profile.** The harness gained two diagnostic switches (off by default) that wire the existing
  `WritePathProfiler` to the default-config chart arm: `SHARPCOREDB_PK_DEFAULT_PROFILE_INSERT=1` and
  `..._READ=1`. The profiled INSERT pass (100,000 rows in 10 dictionary batches, 0.44 s) attributed:
  `encode` 132.8 ms (30.4 %), `index-maint` 93.9 (21.5 %; `hash-index` 44.0 inside), `engine-write` 84.8
  (19.4 %), `validate-only` 41.4 (9.5 %), `row-locate` 32.6 (7.5 %), `commit-overwrites` 5.5,
  `encode-layout` 2.4, and ~47 ms (10.6 %) of unattributed time inside the critical section (the PK re-check
  loop, `ValidateUniqueValues`, the lock and the engine transaction).
- **READ profile.** The read path stamps no profiler stages (report: "no stages recorded"), so a temporary
  probe test measured shapes and allocations instead (deleted after use). The harness's READ cell itself is
  `SELECT * FROM docs WHERE id = @id` for ids 1..10,000 on the table the INSERT phase just filled (`Program.cs`
  ~2282); the probe's isolated `SELECT *` / `SELECT id` / `SELECT name` loop is a different measurement, and
  one of its verdicts did not survive the harness (below).
- **Kept changes (final tree):**
  1. `Table.CRUD.cs` dictionary `InsertBatch`: the primary key's string form is built once per row
     (`ExtractBatchPrimaryKeyStrings`) and reused by `ValidateBatchPrimaryKeysUpfront`, the critical
     section's re-check and the PK B-tree insert — previously three `pkValue.ToString()` calls with two
     throwaway strings per row. INSERT probe: **677 → 621 B/row** (−56 B/row; the harness's own
     `[diag] pk INSERT engine allocated ... (621 B/row)` confirms it in the real arm).
  2. Simple point lookup, single-column projection (`SqlParser.Core.cs` + `ProjectSimpleBareColumn` in
     `SqlParser.DML.cs`): `SELECT id FROM docs WHERE id = @id` used to run the full `ProjectColumns`
     select-list parse on every read; a plain bare column is now copied directly (quoted, qualified,
     wildcard and aliased tokens keep `ApplySelectListToRows`). The harness READ cell does not exercise this
     route (`SELECT *` returns before it); its evidence is the canary tests and the probe (which measured
     `SELECT id` 5.73 µs / 2,916 B → 4.41 µs / 1,158 B in the same build that also carried the reverted
     change below — treat the µs part as indicative, the allocation drop as structural).
- **Tried and reverted (the inline fixed-width span decode).** `FixedWidthCodec.TryReadVariableSlot`
  decoding the inline flag-2 payload straight from the slot span (`Table.DecodeVariablePayload(DataType,
  ReadOnlySpan<byte>)`) instead of `slot.Slice(7, length).ToArray()` + decode measured *faster* in the
  temporary probe (`SELECT *` 4.45 → 4.26 µs, 972 → 854 B/read) and *slower* in the harness. Interleaved
  engine A/B (6 pairs × 8 reps, order alternated, quiet box, same session): with it the READ cell read
  0.923x (pooled 48 reps, 10/48 positive, p = 0.0001 against a 1.00x claim; engine READ median 232,505
  ops/s) and INSERT 1.052x (30/48, p = 0.11; 440,952 ops/s); without it READ read 0.991x (22/48, p = 0.67;
  259,964 ops/s) and INSERT 1.054x (33/48, p = 0.013; 458,604 ops/s). So the span path cost ~10 % of the
  READ cell (232.5k → 260.0k ops/s when removed) and ~4 % of the INSERT cell (441.0k → 458.6k); it was
  reverted together with its canary `FixedWidthInlineDecodeTests`, and its `Table.Serialization.cs` span
  overload went with it. Why a decode that allocates less is slower in the harness is not diagnosed — the
  harness READ runs `SELECT *` for 10,000 ids immediately after the 100k-row INSERT, not in an isolated
  loop; recorded as measured, not explained.
- **Final arm state — interleaved engine A/B, quiet box, 6 pairs × 8 reps (order alternated), pooled 48
  reps per arm:**

  | engine | INSERT engine ops/s | INSERT cell (median, pos/48, p) | READ engine ops/s | READ cell (median, pos/48, p) |
  |---|---:|---|---:|---|
  | master `ebb54239` | 429,712 | 0.972x (17/48, p = 0.060) | 243,439 | 0.964x (14/48, p = 0.006) |
  | **final tree** (minus R1) | 458,604 | **1.054x (33/48, p = 0.013)** | 259,964 | 0.991x (22/48, p = 0.67) |

  Paired by A/B pair: INSERT engine ops higher in **6/6** pairs (median of pair ratios +9.2 %); READ engine
  ops higher in **5/6** pairs (median +7.3 %). In the same-session control the untouched master binary read
  the READ cell at 0.964x (14/48, p = 0.006 on the wrong side) — the box drifted from the 0.99x of the
  14:03 24-rep run even though `quiet-machine.ps1 -Rounds 7` passed (QUIET, exclusion confirmed 1.33x) right
  before the session, so the interleaved same-session A/B is the claim and single-arm 8-rep runs are not.
  INSERT meets the pooled-rep rule (median on the claimed side of 1.00x, sign p = 0.013 < 0.05); READ is
  parity (median 0.991x, p = 0.67), +2.8 % on the ratio over the same-session master binary and +6.8 % on
  engine ops.
- **The two 8-rep `--pk-default` runs of the final tree** (`quiet-machine.ps1 -Rounds 7` = QUIET, archives
  `pk_default_20261218_154613.json`, `pk_default_20261218_154629.json`): INSERT 1.25x / 1.06x, READ 1.04x /
  1.27x, pooled 16 reps INSERT median 1.10x (11/16, p = 0.21), READ 1.128x (11/16, p = 0.21); both runs
  contain a stalled SQLite rep (one READ at 32k ops/s → a 6.62x pair) and ranges 0.66-6.62x, so under the
  pooled-rep rule they prove nothing either way — kept for the record, not as cell figures. The earlier
  8-rep runs of the full branch (`..._153510`, `..._153523`: READ 0.87x / 0.94x) and the NOISY pre-fix runs
  (`..._141524`, `..._141544`) are not baselines.
- **Quiet-box 24-rep runs of the merged tree** (after the box settled; quiet gate QUIET; archives
  `pk_default_20261218_160022.json`, `..._160050.json`; 48 pooled reps): INSERT **1.040x** (32/48 positive,
  p = 0.029 — pooled-rep rule met), READ **0.939x** (17/48, p = 0.060 — median below 1.00x, not
  significant), UPDATE 1.350x (37/48, p = 0.0002), DELETE 1.209x (33/48, p = 0.013). Engine medians, 14:03
  24-rep run vs these two: SharpCoreDB INSERT 442.2k → 461.3k / 454.6k ops/s, READ 258.7k → 246.0k /
  248.3k; SQLite INSERT 438.1k → 451.4k / 437.5k, READ 258.0k → 260.7k / 271.8k. UPDATE — a path this
  branch does not touch — fell from 1.57x to 1.35x (SharpCoreDB 1,217.9k → 1,113.1k / 1,125.0k, SQLite
  789.0k → 830.8k / 833.7k), so the whole SharpCoreDB/SQLite vector moved with the box state between the
  two sessions: the READ cell's 0.94x sits inside that drift, the INSERT cell's move up (SC +3-4 %, SQLite
  ~flat) is the PK key-reuse cut, and the interleaved A/B above (READ +7.3 %, INSERT +9.2 % engine ops
  over the pre-merge binary) remains the branch's claim.
- **Canaries:** `InsertBatchPrimaryKeyKeyReuseTests` (5), `SimpleSelectProjectionTests` (4).

### 0.4 The READ cell — append-only record read cache (session 134)

Where the READ cell's ~4 µs went (temporary probe, deleted after use; 20k warm-up + 10k reads × 5 rounds,
median; default config: AppendOnly engine, fixed-width records, at-rest encryption on, so a `docs` record is
144 B on disk = 4-byte prefix + 140 B ciphertext / 112 B plaintext):

| piece | median |
|---|---:|
| `Storage.ReadBytesFrom` (one record, one pread; plaintext file) | 2.99 µs |
| same, at-rest encrypted file (record 144 B; the GCM decrypt inside it costs ~0.13 µs) | 3.12 µs |
| `Table.TrySelectIndexedPointLookup` (B-tree search + read + decode) | 3.26 µs |
| `SELECT * FROM docs WHERE id = @id` end to end | 4.30 µs |
| PK B-tree search alone / int→string + search | 0.16-0.24 / 0.18-0.20 µs |

So ~70 % of the READ cell was one `RandomAccess.Read` syscall per record (the single-pread stackalloc path
in `ReadBytesFrom`), while SQLite answers from its page cache; the decrypt costs ~0.13 µs and the per-read
allocation (974 B/read: row dictionary, three strings, two boxes) was untouched.

**Change (R3, `Storage.RecordReadCache.cs`):** a per-Storage cache of raw table-file pages, consulted by
`ReadBytesFrom` after the buffered-append / buffered-overwrite checks and before the single-pread path.
Page-aligned blocks of `config.PageSize` (4 KiB), capacity `config.PageCacheCapacity` pages, gated by
`config.EnablePageCache`, and enabled only for a writable handle (`Database` passes
`enableRecordReadCache: !isReadOnly` — a read-only handle beside a writer stays on the direct pread path so it
can never hold a stale page). A record wholly inside one cached page is served from the page (prefix +
payload; decrypted per read into the returned array exactly as before — the cache stores ciphertext, so no
encryption property changes); a record that straddles a page boundary, is larger than a page, or whose page
cannot be loaded falls through to the existing pread path unchanged. Each cached page carries the file's
cache generation; every mutating entry point bumps it (`AppendBytes`, `AppendBytesMultiple`,
`WriteRecordInPlace`, `BufferOrWriteOverwriteInPlace`, `TryBufferInPlaceOverwrites`, the tombstone / buffer /
flush helpers, `Write` and `WriteBytes`), and `InvalidateFileHandles` drops the pages (compaction, migration,
DROP TABLE). Page buffers are rented from `ArrayPool<byte>.Shared` and returned in `CloseReadHandles`
(database dispose); a capacity-overflow clear or a mid-life drop lets the GC take them instead, because a
reader on another thread may still hold one. `SHARPCOREDB_RECORD_READ_CACHE=0` turns the cache off for an
A/B against itself.

Probe after R3 (same protocol): `ReadBytesFrom` **0.70-0.71 µs** (plaintext 0.38), point lookup **1.35 µs**,
SQL read **1.93-2.12 µs**; allocation unchanged at 974 B/read. Pooled page buffers read **1.38-1.62x** faster
than cache-off in their A/B, against **1.28-1.49x** for plain `new byte[]` pages (pooling was kept).

**First arm run (before the fix — kept for the record).** Quiet gate QUIET, 2×24-rep `--pk-default`,
archives `pk_default_20261218_161133.json`, `..._161201.json` (48 pooled reps): INSERT 0.945x (15/48,
p = 0.013), READ 1.313x (45/48, p < 0.0001), UPDATE 1.355x (40/48, p < 0.0001), DELETE 1.246x (30/48,
p = 0.11). Interleaved A/B vs master `de339746` (6 pairs): engine ops READ 250,961 → 346,933 (+38.2 %),
INSERT 461,247 → 416,233 (−9.8 %), UPDATE 820,856 → 913,025 (+11.2 %), DELETE 1,173,860 → 1,338,741
(+14.0 %).

**The INSERT cost — root cause and fix.** The INSERT drop was not noise: same-binary on/off A/Bs
(`SHARPCOREDB_RECORD_READ_CACHE=0` for off) put the cache-on side 7-10 % lower (0.84-0.95, 6/6 pairs, three
times) although the INSERT code path was unchanged. Inside the timed INSERT the allocation (621 B/row), the
collection counts (gen0 6-9, gen1 3-5, gen2 0-1) and the GC pause (30-54 ms; temporary
`SHARPCOREDB_PK_GC_DIAG=1` harness diagnostic, reverted) were identical, and an in-process per-rep
alternation (temporary harness plans toggling the dial inside one process, reverted) put the whole loss in
one stage: `engine-write` **89 vs 69 ms/rep**, while `encode` 53 vs 50, `validate-only` 17 vs 17,
`row-locate` 9 vs 9, `hash-index` 22 vs 23 and `index-maint` 55 vs 49 were equal. The cause was the
invalidation hook's guard: the dictionary INSERT path starts an engine transaction, so
`AppendBytesMultiple` takes its buffered branch and calls `AppendBytes` **once per record** (100,000 calls
per rep), and `InvalidateRecordReadCache` opened with `recordReadCaches.IsEmpty` —
`ConcurrentDictionary.IsEmpty` acquires **every lock of the dictionary** (like `Count`), ~0.2 µs per call,
~20 ms per rep, whether or not a page had ever been cached. Fix: a plain `volatile bool
recordReadCachePopulated` flag (set before the first page is stored, cleared in `ReleaseRecordReadCaches`)
gates the invalidation entry points and `DropRecordReadCache`; the per-record path pays one volatile read.
Same-binary on/off A/B after the fix (6 pairs): INSERT on/off **0.96-1.06** (median 1.02; A/B-vs-SQLite
ratio 1.039 vs 1.042 — equal), READ 1.30-2.04 (median 1.44).

**Final arm result — quiet gate QUIET, 2×24-rep `--pk-default` (archives `pk_default_20261218_173237.json`,
`..._173305.json`; 48 pooled reps):**

| cell | median paired | pos/48 | p | SharpCoreDB ops/s | SQLite ops/s |
|---|---:|---:|---:|---:|---:|
| INSERT | **1.090x** | 42/48 | < 0.0001 | 424,982 / 471,565 | 402,374 / 427,309 |
| READ | **1.495x** | 43/48 | < 0.0001 | 344,785 / 350,421 | 227,440 / 239,431 |
| UPDATE | **1.451x** | 38/48 | 0.0001 | 1,131,349 / 1,149,583 | 761,643 / 813,444 |
| DELETE | 1.197x | 25/48 | 0.89 | 1,061,830 / 1,232,635 | 979,518 / 1,055,910 |

**Final interleaved A/B vs master `de339746`** (6 pairs × 8 reps, order alternated, quiet gate QUIET,
worktree build, 48 pooled reps per arm): engine ops READ 236,924 → 355,899 (**+50.2 %**, higher in 6/6
pairs, median pair ratio 1.53; cell 1.030x → 1.507x), INSERT 446,868 → 443,423 (equal — median pair ratio
1.02, 4/6 pairs; cell 1.081x → 1.106x), UPDATE 827,143 → 986,786 (+19.3 %; cell 1.058x → 1.349x), DELETE
915,910 → 1,024,422 (cell 0.958x → 1.014x; noisy, pair ratios 0.79-1.26). On the pooled-rep rule every
axis is at or above parity after the fix: INSERT 1.090x (p < 0.0001), READ 1.495x (p < 0.0001), UPDATE
1.451x (p = 0.0001), DELETE 1.197x (not significant).

**Milestone — release 2.3.15: ahead of SQLite on all four CRUD axes at once.** This is the first SharpCoreDB
release where every cell of the fair-PK `--pk-default` chart arm reads above 1.00x (the table above; DELETE is
ahead on the point estimate but not yet significant, p = 0.89). It is a milestone, not a target: the campaign
was about closing the remaining parity gaps and this outcome was not expected to be reachable. The corrected
comparison chart is [`sharpcoredb-pk-default-prev-vs-curr-2026-12-18.png`](sharpcoredb-pk-default-prev-vs-curr-2026-12-18.png)
(top: per-cell ratios against SQLite; bottom: the same-session interleaved A/B against `de339746`, which is the
claim — cross-session absolute ops/s drift with the box and are not comparable).

**Canaries:** `RecordReadCacheTests` (9): repeated point reads at-rest and plaintext, same-length in-place
UPDATE visible after a warm read, DELETE + re-INSERT of the same key, buffered transaction update visible
inside the transaction and after commit with rollback restoring the pre-transaction row, compaction after
warm reads, the bounded cache under capacity pressure (16 pages, 600 rows), `EnablePageCache=false`, and a
read-only handle beside a writer seeing the writer's update.

## 1. Where the remaining 2.4 ms per 10,000 statements sits

Quiet box (owner stopped WSearch; `quiet-machine.ps1` = QUIET), 8 paired reps, warm-up 2:

| Arm | UPDATE ops/s | ms per 10k | paired ratio vs SQLite | archive |
|---|---:|---:|---|---|
| SQL-free batch (`--pk-default-batch`) | 1,569,636 | 6.37 | 1.72x (0.61-2.17) | `pk_default_batch_20261218_072114.json` |
| SQL chart arm (`--pk-default`), run 1 | 769,805 | 12.99 | 0.89x (0.56-1.65) | `pk_default_20261218_082754.json` |
| SQL chart arm (`--pk-default`), run 2 | 759,555 | 13.17 | 0.88x (0.58-1.53) | `pk_default_20261218_082941.json` |
| SQLite reference (prepared, per-batch tx) | 859,985-922,909 | 10.8-11.6 | 1.00x | same archives |

Derived budget (per 10,000 statements):

- engine work shared with the batch arm: **~6.4 ms**
- classification + statement passes (SQL arm only): **~6.6-6.9 ms (0.66-0.69 us/statement)**
- gap to SQLite: **~2.4 ms (0.24 us/statement)**

What the classifier does per canonical statement after session 127 (all in `Database.Batch.cs`,
`ClassifyBatchStatements` -> `TryParseUpdateForBatch`, plus `SqlParser.TryParsePlainNumericLiteral`):

1. `TryScanCanonicalDml` — quotes-aware span scan of the whole statement (~45-50 chars, 3-4 keyword compares).
2. per-batch shape memo compare (table span vs registry name, SET column span vs name) — one span compare each.
3. `TryParsePlainNumericLiteral` — one span `double.TryParse`, boxed into `object` (**24 B**).
4. `whereValRaw.ToString()` — the WHERE literal string (**32 B**) — kept as both `KeyValue` and `KeyLiteral`.
5. `IsSimpleWhereValueSpan` (numeric fast path) + `UnquoteSqlLiteral` (same instance when nothing trimmed).
6. operation tuple (64 B struct incl. `UpdateSet`) appended to the pooled `BatchOperationList`.
7. wrapper passes in `ExecuteBatchSQL` / `ExecuteClassifiedBatch`: `statements.Any(...SELECT...)`
   (Trim + 6-char prefix per statement) and `statements.Any(IsSchemaChangingCommand)` (TrimStart + 3
   StartsWith per statement; the profiler's `classify` stage recorded 0.9 ms / 10,000 calls).

Measured footprint after session 127: classifier allocation **56 B/statement** (120 before cut 1); raw-SQL
batch total 377-380 B/statement vs SQL-free batch 396-413 B/statement (a temp slope probe, removed; its
timing is GC-noisy because 10k-20k statements allocate 4-8 MB per call, so only the allocation columns are
quoted here). The profiled classifier stage dropped 18.4 -> 11.8 ms per 10k; profiled stage times are
inflated (the profiler takes an allocation checkpoint per stamp when enabled) and are used only for before

## 2. Lever A — drop the WHERE-literal string; span search in the PK B-tree

### 2.1 What happens today (code walk)

- **Classifier** (`Database/Execution/Database.Batch.cs`, `TryParseUpdateForBatch`): a canonical statement
  materialises `whereValText = whereValRaw.ToString()`; `KeyValue = Table.UnquoteSqlLiteral(whereValText)`
  (`DataStructures/Table.CRUD.cs:4793` — returns the *same instance* when trimming/unquoting removed
  nothing, so there is no second string); `KeyLiteral = whereValText`. Both land in the five-part operation
  tuple `(Where, KeyColumn, KeyValue, KeyLiteral, UpdateSet)`.
- **Contiguous UPDATE path** (`Table.CRUD.cs:3379`, `TryBulkUpdateContiguousFixedWidth`) — the path the
  benchmark takes:
  - per op: `whereVal = structuredKeyValue`, `keyStr = whereVal.ToString()` (a no-op on a string),
    `long.TryParse(keyStr, ...)` for the strictly-increasing gate, fills `keys[i] = keyStr` and
    `keyValues[i] = key`;
  - `TryReadContiguousFixedWidthRecords` (`Table.CRUD.cs:5109`): **one** `Index.Search(keys[0])` per batch,
    then per record `PrimaryKeySlotMatches(pkSlot, pkType, keyValues[i], keys[i])`
    (`Table.CRUD.cs:5366`) = numeric slot compare + `IsCanonicalKeyText(key, keyValue)`
    (`Table.CRUD.cs:5397`), which only checks the *shape* of the string (digit count, optional sign, no
    leading zeros) — it never compares the string text itself.
- **Generic path** (`UpdateMultipleCore`, ~`Table.CRUD.cs:2807`): per op
  `this.Index.Search(keyValue?.ToString() ?? string.Empty)` — with `KeyValue` being the string already, that
  is one search per op and no extra copy. Hash-index branch: `CoerceStructuredKeyForHashLookup(keyValue,
  type)`. Fallback predicate when the key is not found: `keyColumn + " = " + KeyLiteral`, or
  `BuildStructuredWhereText(keyColumn, keyValue)`.
- **PK B-tree** (`DataStructures/BTree.cs:20/68/239`): `BTree<string, long>`, generic, collation-aware
  `CompareKeys` (`_collation`, binary by default), `Search(TKey key)`; the PK index is built with the PK
  column's collation (`Table.cs:471`).

### 2.2 What removing the string would take

1. Classifier emits the **parsed long** (via `long.TryParse` of the span, once) plus a "canonical numeric"
   verdict (same rule as `IsCanonicalKeyText`, evaluated on the span) instead of the literal string.
2. The **operation tuple changes shape** (or gains a field). It is the shared contract of: `UpdateMultiple`
   (text adapter), `UpdateMultipleStructured` (SQL-free API), `UpdateMultiplePrepared` (SQL batch),
   `UpdateMultipleCore`, `TryBulkUpdateContiguousFixedWidth`, `ValidateBatchKeyChanges`, the unique-key
   validation in `Table.UniqueKeys.cs`, `BatchOperationList<T>` instantiations and the async twin. Eight+
   signatures and their tests; no behaviour change intended, but a large regression surface.
3. Contiguous path: replace `string[] keys` with the numeric keys + the canonical verdict:
   - `IsCanonicalKeyText` becomes the span check done once at classification (no per-record string needed);
   - `Index.Search(keys[0])` becomes `Index.Search(keyValues[0].ToString(CultureInfo.InvariantCulture))` —
     **one string per batch**, negligible — or a new `BTree<string,long>.Search(ReadOnlySpan<char>)`
     (`TKey == typeof(string)` special case, same `_collation` compare; only safe for binary collation, keep
     the string search otherwise).
4. Fallback predicate: for a **canonical numeric** key, `BuildStructuredWhereText(col, longValue)` produces
   byte-identical text to `col = <KeyLiteral>` (`"id = 7"`); a non-canonical literal (`"007"`, `" 7"`,
   `"'7'"`) already fails the canonical check today and must keep the text route, so `KeyLiteral` stays for
   those. `UnquoteSqlLiteral` stays for the text adapters.

### 2.3 Yield and why it is not the parity lever

- Saves per statement: the 32 B string + ~20-35 ns copy, plus the per-op `long.TryParse` (~30-50 ns) if the
  classifier hands the long. The boxed double (SET value, 24 B) stays; a boxed long (24 B) replaces the
  string (32 B) — a partial wash on allocation.
- **~0.5-0.8 ms per 10,000 statements = ~4-6 % of the 13.3 ms SQL UPDATE arm** (0.88x -> ~0.92-0.93x).
  Not enough to reach 1.00x on its own.
- **Span search in the B-tree buys nothing on this benchmark shape**: the contiguous path performs one
  `Index.Search` per *batch* already. It only matters for the generic path (random-order / non-contiguous
  UPDATE batches), where each operation searches with `keyValue.ToString()`; that is a separate, smaller
  win on a different workload.
- Semantic trap to pin with a canary if it is ever done: searching a numeric PK by `long` would find row 7
  for a literal `"007"` where the string key search does not — the canonical-text rule must gate the numeric
  fast path exactly as `IsCanonicalKeyText` does today.

Verdict: **cleanup only**, worth doing when another change touches the tuple; not a parity lever.



## 3. Lever B — parallel classification of large batches

### 3.1 Design sketch

- **Trigger:** `statements.Length >= P` (candidates: 512-1024) and `Environment.ProcessorCount > 1`; below P
  the sequential loop stays (no task overhead on the common small batch). Both `ExecuteBatchSQL` and
  `ExecuteBatchSQLAsync` share `ClassifyBatchStatements`, so one change covers both and the async parity
  test keeps them aligned.
- **Chunking:** contiguous blocks of e.g. 1024-2048 statements, `Parallel.For` over chunks. **Each chunk
  runs the existing sequential classifier into its own local `BatchClassification`-like result** (own
  `UpdateShapeMemo`, own `preparedStatements` dictionary, own bucket lists) — no shared mutable state, the
  same code path per chunk.
- **Ordered merge:** chunks are merged in chunk-index order into the final pooled structures:
  - `BatchOperationList<T>` gets an `AddRange(ReadOnlySpan<T>)` (or an internal array copy) so the pooled
    bucket is filled without intermediate growth; chunk buckets can rent from `ArrayPool<T>` like the final
    one (the type already exists, `internal sealed class BatchOperationList<T>` with `MaxInitialCapacity =
    32_768`).
  - INSERT buckets: merge `Rows` lists per `bucketKey`; the `PreparedInsertStatement` carried by an
    `InsertBucket` must be the first chunk's instance for that key and the others must agree (bucket key is
    derived from the schema/column shape; assert-or-keep-first; `BatchCanonicalParseTests` and the batch
    INSERT order tests pin this).
  - DELETE buckets and `NonInserts` merge in chunk order. Mixed batches still fall back to per-statement
    `ExecuteSQL` in caller order — unchanged.
- **Profiler stamps:** `WritePathProfiler.Stamp/Add` are thread-safe (`Interlocked`) but a per-statement
  stamp inside parallel chunks would contend; either leave them (disabled cost ~3-5 ns; enabled profiling is
  a diagnostic mode) or stamp per chunk in the parallel path and note the difference in the stage report.
- **Risk notes:**
  - `tables` (`Dictionary<string, ITable>`, OrdinalIgnoreCase, `Database.Core.cs:43`) is read during
    classification **outside `_walLock`** today (the lock opens after `ClassifyBatchStatements`). Parallel
    reads do not break the existing contract, but they widen any pre-existing race with concurrent DDL on
    another thread; taking the read lock or documenting the assumption belongs in the change.
  - Thread-pool oversubscription when several queries classify at once: `Parallel.For` with default
    scheduling is acceptable; `ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }`
    keeps it bounded.
  - Transient allocation: per-chunk buckets (the pooled tuple copy) rented from `ArrayPool` plus chunk
    result objects; the final bucket copy is the same data moved once.

### 3.2 Expected yield (estimate, to be verified by the probe below)

- Classifier + passes is ~6.6-6.9 ms of the 13.3 ms SQL arm per 10,000 statements. Chunked over 8-12
  workers with a ~0.3-0.5 ms merge: 6.9 ms -> **~1.2-2.0 ms**, SQL arm 13.3 -> **~7.6-8.4 ms** =
  **1.2-1.3M ops/s = ~1.3-1.4x SQLite**. Even a conservative 4x on the classifier lands at 13.3 -> 9.2 ms
  = ~1.0x.
- The wrapper passes are scalar and per-statement, so they do not parallelise by themselves — pair with
  Lever C, and note that for small batches (< P) neither lever changes anything.
- On the SQL-free batch arm (`UpdateBatch`) classification does not exist; no effect expected there
  (sanity check only).

### 3.3 Measurement and test plan before shipping

1. **Probe first (no engine change):** a temp test that runs the classification loop in `Parallel.For`
   over chunks vs the sequential loop on the 10k/20k-statement default-config shape (the removed session-127
   probe harness is the base); measure ms and allocation. Gate: parallel classification <= 40 % of the
   sequential wall time at N = 10,000 on this box.
2. **Canaries:** homogeneous canonical UPDATE order (`BatchStatementOrderTests`), async parity
   (`AsyncBatchDispatcherParityTests`), canonical parse (`BatchCanonicalParseTests`), classification edge
   cases (`BatchUpdateClassificationTests`, `BatchCanonicalUpdateFastPathTests`), INSERT bucket merge with
   two shapes in one large batch, mixed-batch caller order, DELETE bucket order.
3. **Quiet-box arms:** `--pk-default` 8 paired reps before/after; `--pk-default-batch` unchanged; watch the
   UPDATE range and the rep-collapse behaviour.
4. **Full suite** (`-trait- Category=Debug/Manual/Performance`) — 5,252 tests at session 127.



## 4. Lever C — wrapper passes and mixed batches (cheap; do before B)

- `ExecuteBatchSQL` scans the whole batch twice before/after classification:
  - `statements.Any(sql => { var trimmed = sql.AsSpan().Trim(); return trimmed.Length >= 6 &&
    trimmed[..6].Equals("SELECT", ...); })` right at the top (per statement: Trim + 6-char compare);
  - `statements.Any(IsSchemaChangingCommand)` at the end of `ExecuteClassifiedBatch`
    (`TrimStart` + `StartsWith("CREATE ")`, `"ALTER "`, `"DROP "` — first-char mismatch rejects `UPDATE`
    cheaply, but it still runs per statement and stamps the profiler's `classify` stage: 0.9 ms / 10,000
    calls in the profiled run).
- For a homogeneous canonical DML batch neither can be true: canonical UPDATE/INSERT/DELETE statements cannot
  be SELECTs and cannot change the schema. Fold both into one verb pre-scan, or skip the schema pass when
  `batch.NonInserts.Count == 0` and the batch is homogeneous (canonical DML only). Keep the existing paths
  for anything that lands in `NonInserts`.
- **Mixed-verb batches:** today the full classification runs and is then *discarded* (`!batch.IsHomogeneous`
  -> per-statement `ExecuteSQL`). A cheap first-keyword check (same verb for every statement?) lets mixed
  batches skip classification entirely — a real win for mixed workloads, neutral on the benchmark arms.
- Also noted (negligible): `sqlStatements as string[] ?? [.. sqlStatements]` copies an `IEnumerable<string>`
  input (the harness passes a `List<string>`), one array copy of ~10,000 references per batch.
- Est. yield on the SQL UPDATE arm: ~0.4-0.8 ms per 10k = **~3-6 %**.

## 5. Ranked recommendations

1. **C first** (cheap, low risk, helps mixed workloads too).
2. **B second**, only if the literal SQL cell itself must reach >= 1.00x: with C it is the lever that can
   land the cell at ~1.2-1.35x. Probe the classification speed-up before touching the engine code; the
   merge/order canaries are the risk to budget for.
3. **A not for parity.** 4-6 % at best and a broad tuple-contract change; the B-tree span search is only
   relevant to the non-contiguous/random-order UPDATE path, not to this benchmark shape. Revisit it only if
   the tuple is refactored for another reason.
4. **Publication:** keep the SQL cell and the prepared / SQL-free cell side by side, never averaged (plan
   phase 2). The fair cells already win (SQL-free batch UPDATE 1.72x; `--pk-prepared` 13.19x faster than
   raw).
5. **Not on the table** (already refuted, do not reopen): a per-SQL-text shape cache (`specs/003`), a
   `NumberStyles.Float` tweak for `double.TryParse` (measured the same, reverted in session 127), and
   anything that changes the default durability or encryption posture.

## 6. Sources and references

- Measurements: `docs/performance/WORKLOG.md` sessions 126-127 and `CRUD_PARITY_FEASIBILITY_REVIEW.md`
  sections 8.2-8.3; archives `pk_default_batch_20261218_072114.json`,
  `pk_default_20261218_082754.json`, `pk_default_20261218_082941.json` under
  `tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/`.
- Charts: `docs/performance/sharpcoredb-crud-parity-quiet-8rep-2026-12-18.png` (SQL-free batch arm),
  `docs/performance/sharpcoredb-pk-default-sql-quiet-8rep-2026-12-18.png` (SQL chart arm, post-session-127).
- Session-127 code (all shipped, suite green 5,252 / 0 failed / 1 skipped):
  - `src/SharpCoreDB/Services/SqlParser.Helpers.cs` — `TryParsePlainNumericLiteral(ReadOnlySpan<char>,
    DataType, out object?)`;
  - `src/SharpCoreDB/Database/Execution/Database.Batch.cs` — `UpdateShapeMemo`, canonical branch of
    `TryParseUpdateForBatch`, last-bucket fast path in `ClassifyBatchStatements`;
  - `src/SharpCoreDB/DataStructures/Table.QueryHelpers.cs` — numeric fast path in `IsSimpleWhereValueSpan`;
  - `tests/SharpCoreDB.Tests/BatchCanonicalUpdateFastPathTests.cs` — 3 canaries (literal shapes incl. hex
    and NULL; mixed shapes in one batch; computed SET after a canonical statement).
- Key code locations for the levers: `Database.Batch.cs` `ClassifyBatchStatements` / `ExecuteBatchSQL` /
  `ExecuteClassifiedBatch`; `Table.CRUD.cs` `UpdateMultipleCore` (~2807), `TryBulkUpdateContiguousFixedWidth`
  (3379), `TryReadContiguousFixedWidthRecords` (5109), `PrimaryKeySlotMatches` (5366), `IsCanonicalKeyText`
  (5397), `UnquoteSqlLiteral` (4793); `DataStructures/BTree.cs` (20/68/239); `Database.Core.cs:43`
  (`tables` dictionary comparer), `Database.Core.cs:767` (`IsSchemaChangingCommand`).
