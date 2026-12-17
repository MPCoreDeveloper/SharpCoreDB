# UPDATE regression and CRUD improvement investigation

> Date: 2026-12-16 (session 98) · Branch: `master` @ `63b53ed0` · SDK 11.0.101 / runtime 11.0.1 · Windows 10.0.26300, 12 cores
> Status: **investigation only — no code changed by this document.** Every number names the command or the
> file/line it came from; follow-up work items are ranked in §5.

## 1. The question, and the short answer

**Question (owner, 2026-12-16):** how do we roll back or improve the UPDATE regression — and, while we are at it,
is there improvement room in every CRUD operation?

**Answer: no reproducible code regression exists on the UPDATE path.** The gate's single `REGRESSED` verdict was
the documented per-rep `default UPDATE` mode: run 1 read capability `default UPDATE` **1.60×** (332,458 → 208,287,
its three reps 195,908 / 182,738 / 208,287 carried no fast-mode rep, run spread 3.30×), the confirmation re-run
**PASSED** with 8/8 capability `ok` — `default UPDATE` **1.10×** (302,357) and the other seven cells 1.03–1.11×,
`raw UPDATE` 1.34× `watch`. That is the same band and the same FAILED/PASSED shape the worklog recorded before
this week's changes (session 90: run 1 1.56–1.61× → run 2 1.10×; session 93: 1.31× `watch`). `default UPDATE`
has read 1.04× (2026-11-30) → 1.31× `watch` (2026-12-02/03) → 1.10× (2026-12-16) against one fixed baseline,
and nothing in the two 2026-12-16 change sets (PR #725 / #727) touches the UPDATE path (hash, compression,
lock type, stackalloc hoist, dead-code removal, build props). The benchmark harness itself did not change the
default-arm UPDATE workload since the baseline (`git diff e0047eb9..HEAD -- Program.cs` — the UPDATE hunks add
the batch prepared/DELETE shapes and the gate's best-of-reps statistic, not the docs-arm statements or loop).

**But there is a real cost structure to attack.** The profile below attributes default-arm UPDATE to its stages
and per-op allocations: the parse/classifier (487 B/op), the hash-index locate (279 B/op), the in-place patch
(175 B/op) and the at-rest encryption in engine-write (246 B/op, 13 % slower than the raw arm) — plus one
whole-file snapshot allocation per batch (12.6 MB on the 100k-row fixture). §5 lists the candidates with their
expected gain and risk; §6 surveys INSERT, READ and DELETE.

## 2. Gate evidence (2026-12-16, baseline committed 2026-11-12)

Capability = best-of-reps (the statistic the verdict uses; the baseline carries `rawBest`/`defaultBest`).

| capability metric | baseline | run 1 (best) | ratio | run 2 (best) | ratio |
|---|---|---|---|---|---|
| raw INSERT | 213,624 | 223,191 | 0.96× ok | 199,618 | 1.07× ok |
| raw READ | 189,046 | 181,917 | 1.04× ok | 171,458 | 1.10× ok |
| raw UPDATE | 477,824 | 412,716 | 1.16× ok | 357,445 | 1.34× **watch** |
| raw DELETE | 552,971 | 540,000 | 1.02× ok | 498,626 | 1.11× ok |
| default INSERT | 193,369 | 168,077 | 1.15× ok | 187,280 | 1.03× ok |
| default READ | 147,968 | 131,565 | 1.12× ok | 141,877 | 1.04× ok |
| default UPDATE | 332,458 | 208,287 | **1.60× REGRESSED** | 302,357 | **1.10× ok** |
| default DELETE | 158,846 | 154,403 | 1.03× ok | 152,984 | 1.04× ok |

- Run 1's rep spreads: raw I 1.24× · R 1.42× · U 1.92× · D 3.30×; default I 1.04× · R 1.28× · U 1.14× · D 1.04×
  — raw UPDATE `390,824 / 214,916 / 412,716` is the documented mode, and default UPDATE's three reps never
  reached the fast mode in that run. Run 2's default UPDATE reps `163,945 / 215,743 / 302,357` did.
- Run 2 ratios match session 93's gate (2026-12-02/03: raw INSERT 1.04× · raw READ 1.07× · raw UPDATE 1.12× ·
  raw DELETE 1.08× · default INSERT 1.05× · default READ 1.03×), so the tree behaves like it did two weeks ago.
- Quiet check (`scripts/quiet-machine.ps1`) showed one finding: `WSearch` (the standing, privilege-limited one
  that has never blocked a gate verdict); the build servers were shut down before the runs.
- Worklog record: `docs/performance/WORKLOG.md` session 97; raw outputs kept in `%TEMP%` only (not repo files).

## 3. UPDATE cost model (dual-mode profiled run, 2026-12-16)

Command: `SHARPCOREDB_MAIN_PROFILE_UPDATE=1 SHARPCOREDB_PHASE_DIAG=1 SHARPCOREDB_BENCH_REPS=1
SHARPCOREDB_WARMUP_REPS=1 dotnet run -c Release --no-build -- --dual-mode`.

**Measured rep, raw vs default (one paired rep):**

| op | raw (`NoEncryptMode=true`) | default (encrypted) | raw/default |
|---|---|---|---|
| INSERT | 197,612 | 171,058 | 1.16× |
| READ | 109,894 | 111,028 | 0.99× |
| UPDATE | 175,625 (5.69 µs/op) | 156,065 (6.41 µs/op) | **1.13×** |
| DELETE | 305,056 | 132,997 | **2.29×** |

**UPDATE stages (WritePathProfiler, profiler ON — shares are indicative, not gate-verdict numbers):**

| stage | raw ms (%) | raw B/op | default ms (%) | default B/op |
|---|---|---|---|---|
| parse | 24.9 (44.9 %) | 487 | 9.4 (14.6 %) | 487 |
| row-locate-index | 12.1 (21.8 %) | 279 | 13.2 (20.5 %) | 279 |
| engine-write | 3.6 (6.5 %) | 94 | **22.1 (34.3 %)** | **246** |
| in-place-patch | 4.1 (7.4 %) | 175 | 7.5 (11.6 %) | 175 |
| row-snapshot | 3.2 (5.9 %) | 9.9 MB / 1 call | 4.7 (7.4 %) | 12.6 MB / 1 call |
| commit (+overwrites) | 2.3 (4.2 %) | 720 KB / 1 call | 2.8 (4.3 %) | 552 KB / 1 call |
| op-setup | 1.6 (2.9 %) | 24 | 0.8 (1.2 %) | 24 |
| classify | 0.2 (0.4 %) | 0 | 0.2 (0.3 %) | 0 |

`parse` is 10,000 calls (the batch classifier, once per statement) and varied 9–25 ms between the two arms of
the same rep — read its share as "the largest single raw-arm cost, 15–45 %"; `row-locate-index`,
`in-place-patch` and `engine-write` are 10,000 calls each; `row-snapshot` and `commit` are ONE call per batch.
Per-op allocation in the default arm is ≈ **1.2 KB/update** (487 + 279 + 175 + 246 + 24), ≈ 12 MB per 10k batch
plus the 12.6 MB whole-file snapshot.

## 4. Why the default arm pays 13 % more on UPDATE (and 2.29× on DELETE)

- `Table.CRUD.cs:2936-2938` calls `AppendOnlyEngine.TryUpdateInPlaceSameLength` → `Storage.Append.cs:766-774`
  `OverwriteRecordAtSameLength`: `ShouldEncryptWrites(path)` (a `ConcurrentDictionary.GetOrAdd` per call,
  `Storage.Append.cs:118-129`) → `EncryptRecord` → `CryptoService.Encrypt` (`CryptoService.cs:150-190`).
- `CryptoService.Encrypt` allocates the ciphertext array (record + 28 B nonce/tag — the 246 vs 94 B/op delta)
  and resolves its `AesGcm` through `GetCipher(key)` (`CryptoService.cs:301-324`): a `ConcurrentDictionary`
  lookup keyed by `byte[]` with a structural `KeyComparer` (`HashCode.AddBytes` over the 32-byte key per call,
  `CryptoService.cs:326-340`) and then a nested per-thread dictionary lookup — on every Encrypt **and** every
  Decrypt (the locate decrypts the record for the patch: `Table.CRUD.cs::TrySlicePayloadFromFile`,
  `:4795-4805`). A nonce counter (`Interlocked.Increment`) and `BufferOrWriteOverwriteInPlace`'s
  `lock (appendLock)` + two dictionary lookups (`Storage.Append.cs:696-731`) follow per record.
- The profiler's `engine-write` difference (3.6 ms → 22.1 ms) is that chain; the raw arm only copies bytes.
- DELETE's `engine-write` is one call per batch (0.3 MB), so its 2.29× default gap is NOT encryption of the
  delete itself: the DELETE profile (`SHARPCOREDB_MAIN_PROFILE_DELETE=1`) attributes it to `parse` (222 B/op,
  10,000 calls) and `commit` (4.1–11.6 ms, **10.0–13.3 MB per batch** — the delete resolution's whole-file
  snapshot, `Table.CRUD.cs:4251` / `4728`, the same 32 MB-capped pattern as UPDATE's `row-snapshot`).

## 5. Improvement candidates (ranked by expected gain / risk)

### U4 — CryptoService: cache the per-thread cipher per key; resolve the encrypt decision once (LOW risk, best first step)
- **Where:** `CryptoService.GetCipher` (`CryptoService.cs:301-324`), `KeyComparer.GetHashCode`
  (`CryptoService.cs:330-340`), `Storage.Append.cs:118-129` (`ShouldEncryptWrites`), `:766-774`.
- **What:** every Encrypt/Decrypt does a `ConcurrentDictionary` lookup on a 32-byte `byte[]` key (structural
  hash built with `HashCode` per call) plus a nested thread-id lookup. A single-entry thread-static cache
  keyed by `(instance, key reference)` removes both lookups from the 10,000-op loop while keeping the existing
  cache for misses and key rotation (a rotated key is a new array instance). `ShouldEncryptWrites` is decided
  once per file and can be cached in a field on first use instead of a `ConcurrentDictionary.GetOrAdd` per op.
- **Expected:** a material cut of the 13 % default-vs-raw UPDATE tax and of the per-record decrypt/encrypt in
  the locate; the DELETE default gap shares the same crypto helpers. Small, testable (allocation probe + gate).
- **Risk:** security-sensitive — keep the one-cipher-per-(key, thread) invariant the class documents
  (dotnet/runtime#53320). Tests: `CryptoServiceNonceTests`, encryption/at-rest suites.
- **Status (2026-12-16, session 99):** implemented. Hot-vs-dictionary A/B on the crypto probe:
  Encrypt −52…−97 ns/call (−14…−22 %), Decrypt −51…−72 ns/call (−14…−19 %); full core suite 4330 / 0 failed
  / 0 errors / 17 skipped; gate PASSED with 8/8 capability `ok` (`default UPDATE` 1.06×, `raw INSERT` 0.95×).

### U2 — In-place patch: drop the per-update `int[]` and the second record copy (LOW–MEDIUM risk)
- **Where:** `Table.Serialization.cs:388-435` (`TryOverwriteFieldsInPlaceActual`), `:340-379`
  (`ComputeActualColumnOffsets`), `Table.CRUD.cs:2930-2934`.
- **What:** `ComputeActualColumnOffsets` allocates `new int[Columns.Count]` per update (`:343`), then
  `TryOverwriteFieldsInPlaceActual` copies the whole record into `new byte[existingRow.Length]` (`:422-423`).
  In the batch fast-patch path the source array (`rawData`, from `TrySlicePayloadFromFile` / `engine.Read`) is a
  fresh per-op buffer, so a variant can write the patched fields into it in place (no second array, no copy);
  the offsets walk can use a thread-static scratch buffer instead of an allocation. Keep the non-mutating
  overload for the single-row path, whose `existingRecord` is still needed for `CaptureHashKeysAt` after a
  failed in-place write.
- **Expected:** the 175 B/op of `in-place-patch` drops to the result array only, or to zero for the owned
  variant, plus the memcpy; pinned with an allocation canary.
- **Risk:** buffer ownership must be explicit; tests: `SqlInPlaceUpdateTests`, `FixedWidthPatchTests`.
- **Status (2026-12-16, session 100):** implemented. Update-probe A/B against a `master` worktree
  (`b3504015`): 1072.6 → 900.6 B/op (−172 B/op); profiled dual-mode `in-place-patch` stage 175 → 0 B/call;
  core suite green; gate PASSED with 8/8 capability `ok` (`default UPDATE` 1.03×, `default DELETE` 0.95×).

### U1 — Update batch classifier: kill the per-statement dictionary + span→string copies (MEDIUM risk, biggest raw-arm lever)
- **Where:** `Database.Batch.cs:852-1004` (`TryScanCanonicalDml` — five `.ToString()` at `:908,923,936,964,1002`),
  `:1177-1230` (`TryParseUpdateForBatch` — `new Dictionary<string, object>` per statement at `:1204`),
  `:1619-1686` (`ClassifyBatchStatements`), `Table.CRUD.cs:2596` (`UpdateMultipleCore` signature).
- **What:** per statement the classifier allocates 5 strings, a `Dictionary<string,object>` (216–240 B) and a
  boxed literal, then hands the tuple to `UpdateMultipleCore` — the plan's P2 description. Replace the
  table/column lookups with span-based alternate lookups (`Dictionary<string,ITable>.GetAlternateLookup<
  ReadOnlySpan<char>>()`, a span-based column-index lookup) so `table`, `setCol`, `whereCol` need no
  materialised string; replace the per-op `Dictionary<string,object>` with a specialised single-assignment
  struct for the classifier→core contract (keep the dictionary overload for public APIs).
- **Expected:** up to ~250–300 B of the 487 B/op plus a large share of the `parse` stage (the largest raw-arm
  cost, 15–45 %). This is the plan's P2 work — flag-gated and measured per its rails.
- **Risk:** medium — full statement/parameter/type matrix; `IsComputedSetValue`, multi-column SET fallback,
  quoted identifiers and the public `UpdateBatch` shape must stay byte-for-byte compatible.
- **Status (2026-12-16, session 102):** implemented. `TryScanCanonicalDml` now returns spans into the
  statement instead of five materialised strings; the classifier resolves the table through
  `tables.GetAlternateLookup<ReadOnlySpan<char>>()` and the SET/WHERE columns with `IndexOfColumnOrdinal` /
  `ResolveColumnName`, carrying the registry's own name strings (no per-statement table/column copies) and only
  materialising the SET literal and WHERE literal it genuinely needs. The classifier→core operation carries its
  single assignment in the new `UpdateSet` value type instead of a `Dictionary<string,object>`; the dictionary
  overload stays for the public APIs and multi-column fallbacks through an implicit conversion (its own comparer
  is preserved). `ExecuteBatchPrepared` uses the same single-assignment form per parameter set. Measured on a
  `master` worktree (`175ef899`) with a probe (`%TEMP%\scdb-u13probe`: 2,000-row legacy variable-length docs
  fixture, 1,000 canonical `UPDATE docs SET score = … WHERE name = 'User…'` statements after a 200-statement
  warm-up, `GC.GetAllocatedBytesForCurrentThread`): `ExecuteBatchSQL` **1,179.3 → 707.8 B/op (−471.5 B/op,
  −40.0 %)**; `ExecuteBatchPrepared` **786.9 → 411.0 B/op (−375.9, −47.8 %)**. Profiled dual-mode
  (`SHARPCOREDB_MAIN_PROFILE_UPDATE=1`, 1 warm-up + 1 rep): the `parse` stage **487 → 175 B/op (−312, −64.1 %)**
  on the measured rep (warm-up pass 552 → 267). New `UpdateSetTests` (5), `UpdateSetBatchTests` (5) and
  `Net11/UpdateSetBatchAllocationTests` (2 canaries, ceilings 850 / 500 B/op); core suite **4,242 / 0 failed /
  0 errors / 1 skipped**; gate PASSED on the re-run (run 1 failed on the untouched `raw READ` cell, 1.55×;
  run 2: default UPDATE **0.84× ok** (397,393), raw UPDATE 1.36× `watch`, raw INSERT/READ 1.35× `watch`,
  default READ 1.33× `watch`, others `ok`).

### U3 — Row locate: hoist the per-op key-column set-up, avoid the per-op `List` (MEDIUM risk)
- **Where:** `Table.CRUD.cs:2652-2833` (`UpdateMultipleCore` loop: `EnsureAutoHashIndexRegistered`,
  `EnsureIndexLoaded`, `Columns.IndexOf`, `CoerceStructuredKeyForHashLookup`, `updates.ContainsKey` and the
  `hashIndexes` scan; `rows = []` at `:2796`; `TrySlicePayloadFromFile` per record).
- **What:** the same key column is resolved for every op of a batch (10,000 times on the benchmark workload):
  cache the resolved `(hashIndex, column index, type, coercion)` for the current key column and reuse it while
  the column is unchanged; for the common single-match case avoid the per-op `List` allocation and the
  `rows.Count` indirection. The per-record payload `byte[]` remains (the patch needs it) unless U2 mutates it
  in place.
- **Expected:** part of the 279 B/op and the per-op dictionary checks in `row-locate-index` (≈20 % both arms).
- **Risk:** medium — every routing branch (PK fast path, hash index, `SelectInternal` fallback) must resolve
  identically; the existing update tests cover these routes.
- **Status (2026-12-16, session 102):** implemented in the same change as U1. `UpdateMultipleCore` hoists the
  fast-patch gate's structural half (the column CHECK scan) out of the loop, refreshes the per-key-column
  resolution (PK match, auto-registered hash index, index load, column index and data type) only when the key
  column changes, tests a single-assignment `UpdateSet` with one ordinal compare instead of walking a set, and
  reuses one row list per call (`rows.Clear()`) instead of allocating a `List` per operation. The profiled
  `row-locate-index` stage fell **279 → 127 B/op (−152, −54.5 %)** and `op-setup` **24 → 0 B/op** (`in-place-patch`
  stays 0 from U2); the combined U1+U3 effect is the `ExecuteBatchSQL` probe above (−471.5 B/op), while the
  prepared path's −375.9 B/op is the core-side share because its template is classified once. The routing tests
  (`SqlInPlaceUpdateTests`, `BatchCanonicalParseTests`, `StructuredBatchDmlTests`, `UpdateSetBatchTests`) pin the
  PK, hash-index and `SelectInternal` fallback branches; core suite **4,242 / 0 failed / 0 errors / 1 skipped**;
  gate PASSED (see U1).

### U5 / D1 — Whole-file snapshots: threshold for small batches and a pooled buffer (LOW–MEDIUM risk)
- **Where:** `Table.CRUD.cs:4837-4850` (`TryLoadWholeFileForUpdatePatch`, used at `:2624`), `:4728-4740`
  (`TryLoadWholeFileForRowAccess`, used at `:4251`), cap `WholeFileDeleteResolutionLimitBytes = 32 MB` (`:4726`).
- **What:** both snapshots read the entire data file into a fresh `byte[]` per batch (9.9–12.6 MB on the
  100k-row fixture; up to 32 MB cap). For the 10k-op gate batch it is amortised (5–7 % of UPDATE), but a small
  batch — including `ExecuteBatchSQL` with one UPDATE/DELETE — still copies the whole file (up to 32 MB, a LOH
  allocation) per call. Take the snapshot only when `operations.Count` exceeds a threshold (e.g. 64) and use a
  pooled buffer (or a range-read-into-destination overload) so the large-array allocation is not per batch.
- **Expected:** removes the small-batch cliff and the per-batch LOH churn; canary: allocation per 1-op batch.
- **Risk:** low–medium; a threshold changes only which read path runs, not the result.
- **Status (2026-12-16, session 101):** implemented. Snapshot threshold `max(64, fileLength / 4096)` operations
  plus `ArrayPool<byte>`-backed `IStorage.ReadBytesRange(path, offset, length, destination)`; probe on the
  1.2 MB legacy docs fixture: one-op UPDATE 1,201,936 B → 2,184 B (100,2 % → 0,2 % of the file), a 342-op batch
  1,556,584 B → 356,776 B (129,7 % → 29,7 %); profiled `row-snapshot` stage 16 MB (first rent) then 0,0 MB /
  96 B per batch; gate PASSED 8/8 capability `ok` (`default UPDATE` 1.00×, `default DELETE` 0.99×).

### Smaller observations (not separately ranked)
- `Database.Batch.cs:1197` calls `SqlParser.IsComputedSetValue` per statement (added after 2.1.3); it
  short-circuits on `IsPlainSetLiteral`, so it is cheap for literals — re-check only if the parse stage is
  attacked in U1.
- `ShouldEncryptWrites` / `AreRecordsEncrypted` / `HasBufferedOverwriteAt` are per-op cache lookups inside the
  loop (`Table.CRUD.cs:2801`, `Storage.Append.cs:118`) — fold into U4 where practical.
- `commit` for UPDATE is small (4 %, 0.5–0.7 MB per batch) — leave alone.

## 6. All-CRUD survey (same dual-mode run; raw = `NoEncryptMode=true`, default = encrypted)

| operation | raw ops/s | default ops/s | raw/default | main cost (where measured) | improvement candidates |
|---|---|---|---|---|---|
| INSERT | 197,612 | 171,058 | 1.16× | phase diag: wall 506→585 ms, **GC pause 194–211 ms (≈38 %)**, gen0 28–30 / gen1 17–18 / gen2 4–5 per phase; the timed loop builds 100k dictionaries of 5 entries in the harness (`Program.cs:1770-1798`), which dominates that GC | profiled 2026-12-17 (§11): harness switch `SHARPCOREDB_MAIN_PROFILE_INSERT=1`; per-row stage allocation 899 B/row raw (`validate-only` 259, `encode` 183, `hash-index` 165, `engine-write` 191, `row-locate` 64) — hidden `_rowid` ULID generation cut `validate-only` 259 → 104 B/row; remaining candidates named in §11 |
| READ | 109,894 | 111,028 | 0.99× | raw ≈ default (encryption is not paying here); 10k reads at 9.1 µs each; the harness allocates a `Dictionary<string,object?>` + `$"User{i}"` per read (`Program.cs:1812-1819`) — client-side cost is inside the window | measured 2026-12-17 (§8): engine-side key/projection allocations removed — parameterized `ExecuteQuery` 1,743.5 → 1,135.5 B/call raw / 1,893.9 → 1,285.9 B/call default; result-row materialization remains |
| UPDATE | 175,625 | 156,065 | **1.13×** | §3/§4: parse 487 B/op, row-locate-index 279 B/op, in-place-patch 175 B/op, engine-write 94→246 B/op (crypto), 12.6 MB snapshot/batch | **U4 → U2 → U1 → U3 → U5** (§5) |
| DELETE | 305,056 | 132,997 | **2.29×** | parse 222 B/op, 10k calls; `commit` 4.1–11.6 ms with **10.0–13.3 MB/batch** (whole-file snapshot in the delete resolve, `Table.CRUD.cs:4251`), engine-write 1 call 0.3 MB | D1/U5 (snapshot threshold/pool); parse strings same as U1; re-check the default-arm gap with a non-profiled DELETE run |

Across all four operations the same three levers recur: **per-statement string/dictionary allocation in the SQL
batch classifier** (also the DELETE parse), **whole-file snapshots per batch** (LOH allocation), and
**per-record crypto cache lookups** in the default (encrypted) posture.

## 7. What to do next (proposed order) and caveats

1. **No rollback needed** — the UPDATE "regression" is the documented measurement mode, confirmed by the re-run;
   a baseline re-record is owner-only and would need a quiet box (only `WSearch` remains as a finding).
2. **U4 first** (CryptoService single-entry thread cache + cached encrypt decision): small, isolated, attacks the
   34 % default-arm engine-write share and the default DELETE gap. Measure with the dual-mode run and the gate.
3. **U2** (in-place patch offsets/copy): isolated, allocation-canary proof, no routing change.
4. **U1 + U3** (classifier dictionary/strings + locate set-up): the P2-class structural work; flag-gated per the
   plan, full statement matrix, measured before shipping.
5. **U5/D1** (snapshot threshold + pool): removes the small-batch cliff; low risk.
6. **INSERT / READ**: profile with the stage tables first; do not act on the absolute ops/s without separating the
   harness's own client-side allocations (dictionaries/strings) from engine work. READ was measured on
   2026-12-17 — see §8 (plan-cache key memoization, closure-free plan factory, SELECT projection fast path);
   INSERT was profiled on 2026-12-17 — see §11 (stage switch + hidden `_rowid` ULID allocation cut 259 → 104 B/row).

**Caveats.** The stage report is taken with the profiler ON (`WritePathProfiler`) — shares are directional, not
gate-verdict numbers; the profiler's own stamp/add runs inside the loop. All numbers are one machine (12 cores,
Windows, WSearch running), one rep; the gate verdicts come from the 8-warm-up × 3-rep protocol, not this run.
The comparative benchmark's SharpCoreDB arms run `NoEncryptMode=true` (plaintext raw-speed); the encrypted
default posture is the gate's `default` arm and the dual-mode run. Do not turn these stage numbers into
published ratios — quote the gate capability and comparative ladder ratios as session 97 recorded them.



## 8. READ path follow-up (2026-12-17, session 107)

Probe: `%TEMP%\scdb-readprobe` — a warmed point lookup on the docs fixture (`SELECT * FROM docs WHERE
name = @name`, 500 rows, explicit index; 1,000 warm-up then 20,000 measured calls; allocations are
`GC.GetAllocatedBytesForCurrentThread`, deterministic across two runs, timings are one shared box and
indicative only).

| subject (per call) | before | after | change |
|---|---:|---:|---:|
| `ExecuteQuery` param, raw (`NoEncryptMode=true`) | 1,743.5 B | **1,135.5 B** | −608.0 B (−34.9 %) |
| `ExecuteQuery` param, default (encrypted) | 1,893.9 B | **1,285.9 B** | −608.0 B (−32.1 %) |
| `ExecuteQuery` no-params (literal), raw | 1,264.0 B | **928.0 B** | −336.0 B (−26.6 %) |
| `ExecuteQuery` no-params (literal), default | 1,392.8 B | **1,054–1,072 B** | −320…−339 B (−23…−24 %) |
| `QueryPlanCache.BuildKey` (single param) | 248.0 B, 269–335 ns | **128.0 B**, 112–180 ns | −48.4 % B |
| `GetOrAddPlan` single-param lookup | ≈490 B/op (96 B closure + 248 B key + ~146 B suffix) | **0 B/op** | closure + key gone |

Note the probe's parameterized loop creates a `Dictionary<string, object?>` per call (as the benchmark
does), which is ~207 B of the total; with a reused dictionary the engine-side parameterized cost now
equals the literal form (the new canary asserts that).

Three engine-side costs were removed:
1. **Plan-cache key memoization** (`Database.PlanCaching.cs`): the cache key string was rebuilt on every
   call (`QueryPlanCache.BuildKey` 248 B + the `|SELECT` suffix concat ~146 B). The key is a pure
   function of (normalized SQL, command type, parameter name, parameter type), so a value-type
   `PlanCacheKey` shape memoizes the materialised string for the no-parameter and single-parameter forms
   (bounded at 1,024 shapes, clear-on-full; the multi-parameter builder is unchanged).
2. **Closure-free plan-cache factory** (`QueryPlanCache.GetOrAdd<TState>`): the capturing
   `_ => new CacheEntry { … }` lambda allocated a display class + delegate (96 B) *before* the hit check on
   every lookup; the state-passing overload with a static lambda allocates nothing on a hit.
3. **SELECT projection fast path** (`SqlParser.Core.cs`, `SqlParser.DML.cs`): the simple-SELECT fast path
   called `ExtractSelectClause` (array slice + `string.Join`) and `ApplySelectListToRows` (which split the
   clause) on every point lookup even for `SELECT *`. The simple plan admits only `SELECT *` or one bare
   column, so `*` now returns the scanned rows directly and a single column projects from `parts[1]`;
   `ExtractSelectClause` is deleted and `ApplySelectListToRows` returns early for `*`.

`QueryPlanCache.BuildKey`'s single-parameter path also dropped `parameters.First()` (LINQ boxed the
dictionary enumerator) and uses the `ReadOnlySpan<string>` `string.Concat` overload (one 128 B string
allocation for the 52-char key). The key format is unchanged.

Tests: new `ReadPlanCacheTests` (6: same shape → same entry, different parameter type/name/command →
distinct entries, 1,100 distinct shapes reset the memo safely, `BuildKey` shape pinned including the
multi-parameter ordering and null case, cached `SELECT *` returns the whole row, cached single-column
projection returns only that column) and `Net11/ReadPlanCacheAllocationTests` (2 canaries:
`GetOrAddPlan` single-parameter ≤ 32 B/op, and parameterized `ExecuteQuery` ≤ literal twin + 64 B/op —
the cross-platform relative form; before the change it was ~270 B/op heavier).

### Result-row materialization follow-up (2026-12-17, session 114)

Same `%TEMP%\scdb-readprobe` (1,000 warm-up + 20,000 measured calls; deterministic allocations):

| subject (per call) | before | after | change |
|---|---:|---:|---:|
| `ExecuteQuery` param, raw | 1,135.5 B | **1,031.5 B** | −104.0 B (−9.2 %) |
| `ExecuteQuery` param, default | 1,285.9 B | **1,181.9 B** | −104.0 B (−9.2 %) |
| `ExecuteQuery` no-params (literal), raw | 928.0 B | **824.0 B** | −104.0 B (−11.2 %) |
| `ExecuteQuery` no-params (literal), default | 1,072.0 B | **968.0 B** | −104.0 B (−9.7 %) |
| direct indexed point lookup, raw (engine side) | 864.0 B | **760.0 B** | −104.0 B (−12.0 %) |

The removed 104 B is the hidden auto `_rowid` decode on a single-row lookup: a 26-char string (80 B) plus the
`Ulid` record (24 B). `Select`/the simple-plan point lookup returned rows without `_rowid`, but both
`DeserializeRowWithSimd` and the direct `TrySelectIndexedPointLookup` path materialised it first.

- `Table.DeserializeRowWithSimd`/`DeserializeRow` take an optional `includeInternalRowId` (default true);
  with false and `HasInternalRowId`, the `_rowid` field is skipped with `ReadColumnEncodedSize` and the row
  dictionary is sized `Columns.Count - 1`.
- `Select` passes false through `SelectInternal`; `SelectIncludingRowId` keeps true. `SelectInternal` only
  skips when the WHERE/ORDER text does not mention `_rowid` and the lookup is a single-row hash/PK hit
  (multi-row SQL results are de-duplicated by PK afterwards, which reads `_rowid`).
- `SimpleSelectPlan.SelectColumn` exposes the single selected column; `TryExecuteSimpleSelect` asks
  `TrySelectIndexedPointLookup` for `includeInternalRowId` only when the query explicitly selects `_rowid`.
  The direct lookup skips the decode when the hash lookup has one position; with several positions it carries
  `_rowid` through `DeduplicateByPrimaryKey` and strips it before returning, matching the general SELECT path
  (also closing a hidden-`_rowid` leak on multi-row simple indexed lookups).
- Residual 760 B/call engine-side is the returned row `Dictionary<string, object>` (5 entries), its string and
  boxed scalar values, the result `List`, and the record `byte[]` read by the engine; the API returns
  `List<Dictionary<string, object>>`, so removing more needs a different result representation or a
  pooled/streaming read API.

Tests: two new `AutoRowIdTests` cases pin the indexed simple-plan path — `SELECT * … WHERE indexed = @param`
hides `_rowid`, and `SELECT _rowid … WHERE indexed = @param` still returns the ULID; targeted
AutoRowId/ReadPlanCache/SingleFileQuery/SimpleSelect/QueryPlan suites **32 / 0**.




## 9. Single-file query path follow-up (2026-12-17, session 108)

Probe: `%TEMP%\scdb-sfprobe` — a single-file `.scdb` database (plaintext, two rows, one table), measured with
`GC.GetAllocatedBytesForCurrentThread` over 1,000–20,000 calls; allocations deterministic across runs, timings on
the shared box indicative only.

| subject (per call) | before | after | change |
|---|---:|---:|---:|
| `ExecuteSQL` no-op trigger dispatch (20k calls) | 144.0 B, 3,385 ns | **0.0 B**, 1,827 ns | −100 % B |
| `ExecuteQuery` param point lookup | 207,375.9 B, 358,689 ns | **1,312.0 B**, 3,906 ns | −99.4 % B, −98.9 % time |
| `ExecuteQuery` literal point lookup | 2,744.0 B, 11,848 ns | **1,176.0 B**, 3,302 ns | −57.1 % B, −72 % time |
| `ExecuteSQL` single-row INSERT | 298,245 B, ~1.8 ms | 297,982 B, ~1.8 ms | unchanged (open) |

Three fixes in `DatabaseExtensions.cs` (`SingleFileDatabase`):
1. **SELECT plan cache**: `ExecuteSelectInternal` now builds the plan once through `QueryPlanCache` (key from
   `QueryPlanCache.BuildKey`, `CachedQueryPlan` from `SqlLiteralScanner.SplitStatement`) and calls
   `SqlParser.ExecuteQuery(plan, parameters)`, the route the directory `Database` already uses. Before, single-file
   bypassed the plan route: literal queries re-tokenized per call and a parameterised template fell into
   `TryExecuteTypedSelect`, which ran `EnhancedSqlParser` + `AstExecutor` on every execution — 207 KB and 359 µs
   per point lookup. The cached plan holds the `SimpleSelectPlan` descriptor, so repeats hit the fast path and
   non-simple statements reuse the tokenized parts; `EnableCompiledPlanCache = false` keeps the old parser call.
2. **Span dispatch**: `ExecuteSQL` checks the trimmed statement span with `OrdinalIgnoreCase` prefixes instead of
   `sql.Trim().ToUpperInvariant()` per statement (144 B per no-op call); `ExecuteCatalogDdl` takes the span too.
3. **Guarded batch log**: `SingleFileDatabase.ExecuteQuery` no longer formats its two `WriteBatchLog` interpolated
   strings (incl. a `Substring`) when the opt-in `SHARPCOREDB_BATCH_LOG` is off.

Tests: new `SingleFileQueryPlanCacheTests` (6: parameterized lookup answers and sees later inserts; parameterized and
literal agree on the whole row; single-column projection on cached plan; non-simple COUNT select via cached parts;
`EnableCompiledPlanCache = false` fallback; case-insensitive dispatch + ignored trigger) and
`Net11/SingleFileQueryAllocationTests` (2 canaries: no-op dispatch ≤ 16 B/op; parameterized lookup ≤ literal twin
+ 256 B/op, was ~207 KB/op heavier).

Still open on the same probe: single-row `INSERT` through single-file `ExecuteSQL` costs ~298 KB and ~1.8 ms per
statement (unchanged by this work) — the next single-file target.


## 10. Single-file INSERT / JSON flush follow-up (2026-12-17, session 109)

Probe: `%TEMP%\scdb-sfinsertprobe` — the single-file docs table on the legacy JSON row layout (no PK,
`NoEncryptMode = true`), 200 warm-up/measurement inserts after an initial table population; allocations are
`GC.GetAllocatedBytesForCurrentThread` (calling thread, so background write-worker work is not counted), timings
on the shared box and indicative only.

| subject (per call or per row) | before | after | change |
|---|---:|---:|---:|
| `SingleFileTable.Insert` (autocommit JSON flush, 300 ops from 22 rows) | 94,700.7 B; ~966 µs | **19,714.9 B; ~411 µs** | −79.2 % B, −57 % time |
| `ExecuteSQL` single-row INSERT (300 ops from 322 rows) | 271,715.7 B; ~2,199 µs | **57,906.1 B; ~1,194 µs** | −78.7 % B, −46 % time |
| `SingleFileTable.InsertBatch` (300 rows, one flush) | 2,140.2 B/row; ~24.7 µs/row | **778.9 B/row; ~12.0 µs/row** | −63.6 % B, −51 % time |

The probe confirmed the suspicion: a single-row autocommit INSERT on the JSON table rewrites the whole table
block, so its cost grows linearly with the table size (94.7 KB at ~172 average rows, 271.7 KB at ~482). Three
copies/clones per flush were removable without changing the format or the autocommit contract:

1. **No per-row clone for JSON** (`SingleFileTable.cs`, `SingleFileTableJsonContext.cs`): `FlushCache` called
   `_rowCache.Select(ToSerializableRow).ToList()` on every flush, allocating a fresh `Dictionary<string, object?>`
   per cached row (~276 B/row) just to map `DBNull.Value` to JSON `null`. `PolymorphicObjectConverter.Write` now
   writes `DBNull` as `null` itself; `ToSerializableRow` is gone and the snapshot list (`_rowCache.ToList()`,
   refs only) serializes directly. `FlushCache` also only computes the fixed-width row copy on the fixed-width
   layout (it previously built both representations on every flush).
2. **Owned block buffers** (`SingleFileTable.cs`, `SingleFileStorageProvider.cs`): JSON, fixed-width record and
   arena buffers are freshly built and never reused, yet `WriteBlockAsync` copied the whole block again with
   `data.ToArray()`. A new internal `WriteBlockOwnedAsync` takes ownership when the memory is an exact-length
   fresh array (compression/encryption output, or the caller's handed-over buffer), skipping the copy; the
   public `WriteBlockAsync` keeps the defensive copy contract for every other caller.
3. **Direct write-batch path** (`SingleFileStorageProvider.WriteBatchToDiskCoreLocked`): every `WriteOperation` is
   already a full block write with data + pre-computed SHA-256. When no block appears twice in a batch, the
   `CoalescedWriteBuffer` added two more full-size copies (pooled rent + a new `byte[]` per coalesced write) and a
   second SHA-256 for nothing; the fast path writes `op.Data` directly and reuses `op.Checksum`. Batches with a
   repeated block keep the coalescing path (last full-block write wins).

The remaining ~19.7 KB per autocommit insert is dominated by the serialized JSON block itself (plus serializer
transients) and still grows with the table — inherent to the legacy JSON layout; batch inserts / transactions
(`InsertBatch` is ~779 B/row now) remain the right shape for multi-row writes.

Also hardened `SingleFileStorageProvider.DisposeAsync`: the cross-process `_fileLock` is now released in the
`finally` block, so a subsystem `Dispose` that throws can no longer skip it and leave the file locked for an immediate
reopen (a parallel test run surfaced a `DatabaseInUseException` on `SingleFileCompressionTests`).

Tests: new `SingleFileFlushRoundTripTests` (2: JSON table with NULL values and rows, and a fixed-width table with
normal/overflow/NULL values, both closed and reopened) and `Net11/SingleFileJsonFlushAllocationTests`
(1 canary: single-row autocommit JSON insert ≤ 20,000 B/op; the row-clone path was ~2–3× higher).

## 11. INSERT stage profile follow-up — hidden `_rowid` ULID allocation (2026-12-17, session 110)

The all-CRUD survey (§6) asked for INSERT's stage table before touching it. The harness now has a per-phase
switch mirroring the UPDATE/DELETE overrides: `SHARPCOREDB_MAIN_PROFILE_INSERT=1` resets and enables
`WritePathProfiler` for the INSERT phase only and disables it after printing the stage report (command:
`SHARPCOREDB_MAIN_PROFILE_INSERT=1 SHARPCOREDB_PHASE_DIAG=1 SHARPCOREDB_BENCH_REPS=1 SHARPCOREDB_WARMUP_REPS=1
dotnet run -c Release --no-build --project tests/benchmarks/SharpCoreDB.Benchmarks.Comparative -- --dual-mode`).
The harness's own 100,000 row dictionaries are still built inside the timed window and dominate the phase's GC
(wall ~0.8–0.85 s, GC pause ~255–270 ms); the profiler only attributes engine work, so read the allocation
column, not the ops/s.

Profile of the dictionary `InsertBatch` arm (10 batches × 10,000 rows; raw = `NoEncryptMode=true`, default =
encrypted; B/call is per 10,000-row batch):

| stage | raw before | raw after | default before | default after | notes |
|---|---:|---:|---:|---:|---|
| `validate` (parent of `validate-only` + `encode`) | 44.3 MB | **28.2 MB** | 44.2 MB | **28.2 MB** | 443 → 282 B/row raw |
| `validate-only` | 25.9 MB | **9.9 MB** | 25.9 MB | **9.9 MB** | 259 → 104 B/row (−60 %) |
| `encode` (record arrays) | 18.3 MB | 18.3 MB | 18.3 MB | 18.3 MB | 183 B/row, unchanged |
| `engine-write` | 19.1 MB | **2.3 MB** | 32.6 MB | **16.8 MB** | raw B/call 2,002,416 → 240,302 (200 → 24 B/row, −88 %, session 113); default B/call 3,415,591 → 1,760,723 (342 → 176 B/row, −48 %) |
| `index-maint` (parent; includes `hash-index`) | 20.1 MB | 20.1 MB | 20.1 MB | 20.1 MB | 201 B/row |
| `hash-index` | 16.5 MB | **8.1 MB** | 16.5 MB | **8.1 MB** | 165 → 81 B/row by the table's rounded MB figure (B/call 1,725,229 → 845,229 = 172.5 → 84.5 B/row, −51 %, session 112) |
| `row-locate` (upfront PK probe) | 6.4 MB | **1.9 MB** | 6.4 MB | **1.9 MB** | 64 → 20 B/row (−69 %, session 111) |
| `encode-layout` | 0.0 MB | 0.0 MB | 0.0 MB | 0.0 MB | 100,000 calls, 0 alloc |

Total measured stage allocation per row on raw: **899 B/row before → 735 B/row after session 110 → ~691 B/row
after the `row-locate` presize → ~603 B/row after the `hash-index` split → ~427 B/row after the `engine-write`
buffered-index fix** (the P1 canary measures 894 B/row, matching the pre-change sum); `validate-only` time on the
same runs fell 141 → 77 ms raw and 163 → 57 ms default, though wall/ops/s are noisy on this shared box and no
throughput claim is made.

**Cause and fix.** The `docs` schema has no explicit PK, so `SqlParser.DDL` injects the hidden auto `_rowid`
column (`DataType.Ulid`) at index 0 and makes it the primary key. The dictionary batch validate loop sees the
missing column on every row and calls `ResolveAbsentColumnValue(0)` → `GenerateAutoValue(Ulid, 0)` →
`Ulid.NewUlid()`. The old `NewUlid` allocated `RandomNumberGenerator.Create()` per row, copied
`ulidBytes.ToArray()` just to call `Base32.Encode(byte[])`, and that encoder built through a `StringBuilder`:

- `Ulid.NewUlid(long)` now uses the shared static `RandomNumberGenerator.Fill(span)` and encodes the 16-byte
  stack buffer directly (`src/SharpCoreDB/DataStructures/Ulid.cs`).
- `Base32.Encode(ReadOnlySpan<byte>)` is a new overload (`src/SharpCoreDB/Encoding/Base32.cs`) that writes into a
  stack-allocated `char` buffer (heap array only above 128 chars) and returns only the final string; the existing
  `Encode(byte[])` delegates to it, keeping the public surface and byte-for-byte output.
- Residual 104 B/row `validate-only` is the 26-char string (80 B) plus the `Ulid` record object (24 B), i.e. the
  value the row must store; any further cut would need a struct/rowid-representation change (owner-level).
- **Session 111 — `row-locate` presize:** both `ValidateBatchPrimaryKeysUpfront` overloads created
  `new HashSet<string>()` with default capacity, so a 10,000-row batch grew the entry and bucket arrays through
  ~11 reallocations on its way to the final set. Both now pass the batch size (`rows.Length` / `rows.Count`) to
  the constructor, and the dictionary overload hoists `pkColumn` out of the per-row loop. The final entry +
  bucket arrays remain (~20 B/row; the PK strings are existing references — for the hidden ULID `ToString()`
  returns the `Value` string itself), while the growth copies and doubled buckets disappear: `row-locate`
  **6.4 → 1.9 MB over 10 batches (64 → 20 B/row, −69 %)** raw and default, ~44 B/row off the total.
- **Session 112 — `hash-index` split dictionaries:** the index stored `Dictionary<object, List<long>>`, so every
  distinct key in the `docs(name)` index (10,000 unique names per batch) allocated a `List<long>` (32 B) plus its
  backing `long[4]` (56 B) — ~88 B/row — even though it held one position. `HashIndex` now keeps a lone position
  inline in `Dictionary<object, long>` and moves a key to a lazily allocated `_duplicates` dictionary only when a
  second position arrives (list capacity 2 on promotion). Lookups return the same copies as before;
  `LookupPositionsUnsafe` returns a small `PostingList` read view (inline single or duplicate-list reference)
  that callers enumerate without allocating. All add/remove/compact/rebuild/statistics/contains/clear paths
  handle both maps. Measured: `hash-index` **16.5 → 8.1 MB over 10 batches (B/call 1,725,229 → 845,229;
  ~172.5 → ~84.5 B/row, −88 B/row / −51 %)** in raw and default; total measured raw stage allocation
  **~691 → ~603 B/row**. The dictionary value is the same 8-byte slot the old `List` reference occupied, so
  dictionary growth is unchanged; the saving is the removed per-key list + array.
- **Session 112 — `encode` reviewed, no change:** the 18.3 MB stage is the final exact record arrays plus the
  `List<byte[]>` backing array (8 B/row). `SerializeRowExact` already allocates the exact array once
  (`ArrayPool.Rent + ToArray` was removed in WP13); `IStorageEngine.InsertBatch(List<byte[]>)` and its
  implementations consume/retain exact `byte[]` records, so pooling or a contiguous batch API would be an
  engine-contract change, not an allocation fix. Recorded as investigated/irreducible under the current contract.
- **Session 113 — `engine-write` buffered-append index:** inside the batch transaction,
  `Storage.AppendBytes` kept a second per-row overlay, `bufferedAppendLookup` (`ConcurrentDictionary<long, byte[]>`
  per path), so every buffered record allocated a dictionary node + table slot; the ordered
  `bufferedAppends[path]` list also started at default capacity and grew ~13 times per 10,000-row batch
  (~52 B/row of growth arrays). Positions are strictly increasing, so the overlay is gone:
  `TryGetBufferedAppend` binary-searches the ordered list under `appendLock`, `ReadBufferedAppends` snapshots
  the list under the lock and yields it in append order (no `OrderBy`), `HasBufferedAppends` checks the list,
  and `AppendBytesMultiple` initializes once and `EnsureCapacity`s the per-file list for the whole batch before
  the loop. `bufferWasEmpty` now checks the per-file list count after initialization (the pre-sized entry must
  not suppress the buffered-timestamp start). Measured: raw `engine-write` **19.1 → 2.3 MB over 10 batches
  (B/call 2,002,416 → 240,302; 200 → 24 B/row, −88 %)**; default **32.6 → 16.8 MB (B/call 3,415,591 →
  1,760,723; 342 → 176 B/row, −48 %)**; total measured raw stage allocation **~603 → ~427 B/row**. The remaining
  raw 24 B/row is the returned `long[]` offsets (8 B/row) plus the presized tuple list storage (16 B/row); the
  default-vs-raw delta (~152 B/row) is the per-record ciphertext array, which the encrypted format requires.

Tests: new `Net11/UlidAllocationTests` canary (`Ulid.NewUlid()` ≤ 112 B/call; measured 104 B/call, down from the
~230+ B the old RNG/`ToArray`/StringBuilder shape allocated); existing `UlidTests`, `LegacyUlidMigrationTests` and
`InsertBatchAllocationTests` plus the new canary: **25 / 0**. The session-111 presize ran the targeted batch/PK
suites (`InsertBatch`, `StructuredBatchDml`, `DeferredDeleteIndex`, `UlidAllocationTests`): **56 / 0**. Session 112
ran the targeted HashIndex/batch/delete/collation suites (`HashIndex*`, `InsertBatch`, `StructuredBatchDml`,
`DeferredDeleteIndex`, `Collation`): **276 / 0** (5 skipped performance/manual cases). Session 113 ran the
buffered-append/durability/transaction/insert/storage suites (`BufferedAppend`, `AsyncDurabilityAppend`,
`SqlInPlaceUpdate`, `InsertBatch`, `Storage`, `OverflowArena`, `Transaction`): **479 / 0** (8 skipped
performance/manual cases). The INSERT stage profile now has no large unaddressed stage: the remaining cost is the
final record arrays (`encode`), the final PK/column index entries, and the encrypted payload arrays (`engine-write`
default); the harness's own row dictionaries dominate the timed loop's GC.

