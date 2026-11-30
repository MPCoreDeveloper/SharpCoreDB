# Tasks: Close the SQLite UPDATE/DELETE gap

**Input**: `/specs/002-sqlite-update-delete-parity/{spec,plan}.md`

**Tests**: Allocation canary is required (deterministic floor). Wall-clock is noise-dominated; the
allocation column + same-run ratio carry the verdict.

## Phase 1: Setup / measurement

- [x] T001 Capture the same-run baseline: `--pk` FW plaintext INSERT 230.983 / READ 138.795 / UPDATE 548.970 (0,73×) / DELETE 636.395 (0,82×) vs SQLite 171.670 / 107.380 / 752.439 / 780.019.
- [ ] T002 [P] Record the `parse` stage share on both arms via `--pk-profile` (`SHARPCOREDB_WRITE_PROFILE`) as the before-number.

## Phase 2: Foundational

- [x] T003 Add `BatchUpdateClassificationAllocationTests` (allocation canary, `[Trait("Category","Allocation")]`) pinning the current B/statement for a warmed 2.000-statement canonical UPDATE batch.
- [ ] T004 Add `DatabaseConfig.EnableDeferredSpanClassification` (default false) + XML doc (default-off, format-neutral).

## Phase 3: US3 — deferred-span classification (P1)

- [ ] T005 [US3] Make `TryScanCanonicalDml` return `ReadOnlySpan<char>` halves (C# 15 `ref struct` result); callers materialise only the strings the lookup needs.
- [ ] T006 [US3] Add the single-assignment path: `UpdateAssignment(string Column, object Value)` + `UpdateMultiplePreparedSingle`, running the identical core body; the `Dictionary` is materialised only on the `SelectInternal` fallback.
- [ ] T007 [US3] Wire the classifier to the single-assignment path when `EnableDeferredSpanClassification` is on; the text route is unchanged when off.
- [ ] T008 [US3] Prove the allocation canary red→green: ceiling lowered to the post-change B/statement.

### Tests for US1/US2 (correctness matrix) ⚠️

- [ ] T009 [P] [US1] Full statement/parameter/type matrix: single/multi-column SET, quoted/bracketed keys, all operators (`=`,`<>`,`<`,`>`), unquoted literals, computed SET, missing WHERE — on columnar, page-based and single-file storage, with the flag on and off.
- [ ] T010 [P] [US2] DELETE matrix: canonical and non-canonical (`WHERE id IN`, `WHERE col = <lit>`), deferred-index contract preserved (`DeferredDeleteIndexTests`).

## Phase 4: Measurement & shipping gate

- [ ] T011 [US1] `--pk` + `--pk-default` interleaved A/B (flag on/off), median-of-3: UPDATE ratio ≥ 1,0×, INSERT/READ ≥ 1,0×; encrypted and `NoEncryptMode` side by side.
- [ ] T012 Ship only on a measured win; if "the same", record as **not shipped** (NET11 rail) and keep the canary.

## Phase 5: Polish

- [ ] T013 Standing canaries green: `ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`, `FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`, `WritePathProfilerTests`, `FixedWidthInlineValueTests`, `SingleFileDirectoryParityTests`.
- [ ] T014 `--gate` PASSED (capability statistic); wider core suite green.
- [ ] T015 Worklog entry with `Session:`/`Verdict:`/`NEXT:` (append-only).

## Dependencies

T001→T002; T003/T004 foundational; T005→T006→T007→T008; T009/T010 gate correctness before T011; T011 gates T012; T013–T015 last.

---

## Phase 6 (execution-ready design, verified this session)

**Verified facts that make the refactor safe in principle:**
- The `updates` dictionary is **read-only** on the `UpdateMultipleCore` path — a grep for `updates.(Remove|Clear|Add|TryAdd)` and `updates[…] =` over `Table.CRUD.cs` returns **nothing**. So widening the parameter type from `Dictionary<string, object>` to `IReadOnlyDictionary<string, object>` is source-compatible for every `Dictionary` producer.
- The only per-statement heap allocation on the canonical UPDATE path is `new Dictionary<string,object> { [setCol] = parsed }` (~216–240 B of the ~497 B `parse` allocation). The 5 strings and the boxed value remain necessary (they are used as lookup keys / typed values).

**Minimal viable design — widen, then add a value-type-free single-item view:**
1. Add `DatabaseConfig.EnableDeferredSpanClassification` (default **false**).
2. Widen the tuple's `Updates` field from `Dictionary<string, object>` to `IReadOnlyDictionary<string, object>` at:
   - `Database.Batch.cs:1431` (`UpdatesByTable`), `:1519` (`BatchOperationList<…>`), the `TryParseUpdateForBatch` out-tuple and its three `operation = …` assignments.
   - `Table.CRUD.cs:2415`, `:2446` (`UpdateMultiplePrepared`), `:2473`, `:2516` (`UpdateMultipleCore`), `:3171` (`TryBulkUpdateContiguousFixedWidth`).
3. Widen the helper params on the `UpdateMultipleCore` path to `IReadOnlyDictionary<string, object>`: `TryPatchOrSerializeRow` (:1978), `TryOverwriteFixedWidthInPlace`, `TryOverwriteFieldsInPlaceActual`, `TryDecodeIndexedOldValues`, `TryCaptureIndexedOldValues`. Leave the **public** `Update`/`UpdateAffectedCount`/`UpdateByPrimaryKey`/`UpdateMultiple` input signatures as `Dictionary` (widening a callee is safe; changing a public API is not).
4. Add `internal sealed class SingleItemUpdate : IReadOnlyDictionary<string, object>` (Count=1, one Key/Value, `ContainsKey`/`TryGetValue`/`Keys`/`Values`/`this[]`/`GetEnumerator`) — ~80 B vs a `Dictionary`'s ~216 B.
5. In `TryParseUpdateForBatch`, when the flag is on, pass `new SingleItemUpdate(setCol, parsed ?? DBNull.Value)` instead of the `Dictionary`; the fallback (`SelectInternal`) materialises a `Dictionary` only when it actually runs.
6. Prove with `--pk-profile` that `parse`'s `B/call` drops (deterministic — no quiet machine needed for the allocation column), and with `--pk` interleaved A/B for the ratio (quiet machine for the verdict).

**Honest predicted outcome:** the allocation drops (~+130 B/statement = ~27 % of `parse` allocation), but `parse` is ~35 % of the *profiled* pass and allocation is ~12 % of per-statement cost (NET11 §2), so the wall win is low-single-digit and likely inside this box's noise. Per the NET11 rail, that is a **“not shipped”** outcome unless a quiet-machine A/B shows a real timing win. The change is therefore only worth landing if the allocation canary is treated as the accepted deliverable (the same basis P1's insert work was accepted on).

**Why this is not landed in the current turn:** it is ~15 coordinated signature changes across the shared UPDATE core + dispatcher, and a blind landing risks the `ReopenRoundTripMatrixTests` / `format` / durability canaries for a predicted-neutral timing result. The baseline is green (27/27 of the fixed-width + reopen canaries, this session), so the tree is clean for the dedicated session.

### Phase 6a — what the live attempt revealed (2026-11-29, reverted)

A mechanical `Dictionary<string,object>` → `IReadOnlyDictionary<string,object>` widening was attempted and **reverted** (tree clean, build green). It confirmed the refactor is mechanical but genuinely cascading, and pinned the exact edit list for the dedicated session:

1. **The widening cascades through more helpers than the plan first listed.** Beyond `TryPatchOrSerializeRow` / `TryOverwriteFixedWidthInPlace` / `TryOverwriteFieldsInPlaceActual` / `TryCaptureIndexedOldValues` / `TryDecodeIndexedOldValues` (`Table.Serialization.cs`), it also reaches `TryResolveRuntimeOffsets`, `AllUpdatedColumnsFit` (`Table.Serialization.cs`), and `ValidateBatchKeyChanges`, `ValidateBatchKeyChangesCore`, `UpdateTouchesKeyColumns`, `TryGetUpdateValue` plus the local `changes` list type (`Table.UniqueKeys.cs`). Each widened signature reveals the next.
2. **Variance blocks widening the adapter INPUT signatures.** `IReadOnlyList<(… Dictionary Updates)>` is not `IReadOnlyList<(… IReadOnlyDictionary Updates)>` (value-tuple + generic invariance). So `UpdateMultiple` and `UpdateMultipleStructured` keep `Dictionary` inputs and convert element-wise when building the internal `structured` list.
3. **The public `ITable` surface must stay `Dictionary`.** `Update`, `UpdateAffectedCount`, `UpdateByPrimaryKey` implement `ITable`; widening them breaks the interface. Widen only private/internal helpers (a widened *callee* accepts a `Dictionary` argument).
4. **`BatchClassification.UpdatesByTable` and the `BatchOperationList<…>` element type** and the `TryParseUpdateForBatch` out-tuple must widen together (`Database.Batch.cs`), or the bucket add is a type mismatch.

The concrete, verified sequence and the `SingleItemUpdate` addition are therefore a focused session, not a drive-by. This is the same conclusion `NET11_C15_PERFORMANCE_PLAN.md` P2 records.

### Phase 7 — a SAFE lever was found and landed (2026-11-29)

A deeper read of the full `--pk-profile` (all stages, not just the top two) overturned the "whole-file snapshot" hypothesis and found a real, contained win in the **contiguous fixed-width UPDATE patch** (`TryBulkUpdateContiguousFixedWidth`):

- **The whole-file snapshot is a dead end for this arm.** `TryLoadWholeFileForUpdatePatch` returns `(null, false)` immediately when `_fixedWidthRecords` is set, so a fixed-width `--pk` update never loads it (the profile's `row-snapshot` is 0,2 %). It only serves the legacy variable-length layout.
- **The `row-locate` 30,7 % stage allocates ~one record per row for nothing.** The patch loop allocated a fresh `new byte[layout.FixedSize]` per row *and* `TryOverwriteFixedWidthInPlace` allocated a second copy. The per-row buffer is required (the storage layer buffers the array **reference** — `BufferOrWriteOverwriteInPlace` stores `record`, and plaintext `EncryptRecord` returns the same instance, so a shared scratch corrupts every row — caught by 3 canaries), but the **second** copy is not.
- **The gate ran an O(columns) linear scan per statement** (`for c … Columns[c].Equals(updateKey, OrdinalIgnoreCase)`), while the shared `GetColumnIndexCache()` already exists — 10.000 × columns string compares per batch.

**Landed (safe, contained):** a span-in-place `TryOverwriteFixedWidthInPlaceSpan` (patches the caller's per-row buffer, no second `byte[]`) + the O(1) column cache in the gate.

**Measured:**
- Deterministic: `row-locate` allocation **6,41 MB → 5,05 MB per batch (−21 %)**; one record alloc per row instead of two.
- `--pk` FW plaintext UPDATE **0,73× → 0,83–0,89×** across clean runs (UPDATE 548.970 → 632.755 ops/s on the cleanest run; SQLite reference 710–726K, noisy as always — needs a quiet-machine A/B to certify the exact ratio).
- INSERT 0,9× gap (≈1,1× **ahead**) and READ 0,7–1,0× — **no regression**.
- Correctness: canaries **53/53**, wider suite **3085 / 0 failed / 22 skipped**.

The bigger remaining levers (per the same profile) are **`parse`/classification 34,5 %** (the deferred-span P2, still predicted-neutral on wall) and **`commit`/`commit-overswrites` ~27 %** (the buffered-overwrite flush — a durability/write-volume trade, not a free win).

### Phase 8 — quiet-machine A/B (2026-11-29)

Box quieted with `scripts/quiet-machine.ps1` (`-Apply` stopped the build servers; WSearch is the one standing finding that needs elevation and does not block a verdict). Interleaved A/B, two binaries (fixed vs pre-fix), 3 pairs, `--pk`, FW plaintext UPDATE gap vs same-run SQLite (lower = SharpCoreDB faster):

| pair | fixed | prefix |
|---|---:|---:|
| 1 | 1,4× | 1,4× |
| 2 | **1,2×** | 1,3× |
| 3 | **1,1×** | 1,5× |
| **median** | **1,2×** | **1,4×** |

The fixed arm is better in 2 of 3 pairs and tied in the third — a consistent direction on top of the deterministic −21 % allocation. The box still has a 1,1–1,5× per-run spread (WSearch), so the exact ratio wants more reps, but the sign is not in doubt: the plaintext UPDATE gap moved ~1,4× → ~1,2× (≈0,71× → ≈0,83× of SQLite). INSERT (≈1,1× ahead) and READ are structurally untouched by the change and unchanged in the runs.

### Phase 9 — the `parse` lever investigated to a conclusion (2026-11-29)

`parse`/classification is 34,5 % of the *profiled* UPDATE pass, so it was the next target. The investigation (this time reading the classifier bodies, not the ratio) ruled it out as a safe contained win:

- `IsComputedSetValue` **short-circuits for a plain literal** (`IsPlainSetLiteral` → `false` with no column scan), so the value side is not the cost.
- The only per-statement `O(columns)` scan left, `Columns.IndexOf(setCol)`, is ~60 K string compares over 10 K statements (~0,06 ms) — negligible, and not cleanly cacheable without an `ITable` interface change.
- The real per-statement allocation is the 5 strings + a one-entry `Dictionary<string,object>` + the boxed value (~497 B). The deferred-span idea targets the `Dictionary`. A mechanical `Dictionary<string,object>` → `IReadOnlyDictionary<string,object>` widening **compiles** (done and reverted), but a `SingleItemUpdate` only saves ~30–100 B because every `IReadOnlyDictionary` consumer enumerates through the interface (iterator/state-machine allocations) — and NET11 §2 already prices allocation at ~12 % of the per-statement cost, so the wall is neutral. This is exactly the P2 gate ("allocation alone is not enough; ship only on a measured timing win") and it **fails** it. The widening was reverted (neutral type churn is not a win).

**Conclusion / real lever:** material `parse` improvement needs a **prepared/template DML shape cache** — normalise a statement's literals, classify the *shape* once, and bind literals per row — i.e. the DML half of the compiled-plan cache that session 75's cleanup found had no reader. That is a feature (normalisation rules, cache invalidation, a full statement/parameter/type matrix), not a micro-optimisation, and it is the honest answer for anyone re-opening this item. The larger *modelled* lever remains **`commit`/`commit-overwrites` ~27 %** (buffered-overwrite write-volume, a durability trade).

### Phase 10 — the `commit`/write-volume lever investigated (2026-11-29)

Full `--pk-profile`, AppendOnly fixed-width plaintext, 10.000 updates over 100.000 rows (profiled pass
86 ms):

| stage | total ms | calls | share | B/call |
|---|---:|---:|---:|---:|
| parse | 28,9 | 10.000 | 35,4 % | 497 |
| row-locate (contiguous read/patch) | 24,9 | 1 | 30,5 % | 5,05 M |
| commit | 10,8 | 1 | 13,2 % | 1,86 M |
| commit-ovw-prep | 5,0 | 1 | 6,1 % | 652 K |
| commit-ovw-write | 0,1 | 2 | 0,1 % | 0 |

- **The I/O syscalls are already refuted as the cost** (the code's own 2026-09-21 note: coalescing 640 page writes into 4 moved nothing). `commit-ovw-write` is 0,1 %.
- **`commit-ovw-prep` is the 10.000-entry iteration itself**, not the page-bucket lookup: a last-page cache in `BucketOverwritesByPage` (reuse the previous page's bucket for adjacent records) was implemented and measured — **5,2 → 5,0 ms, within noise** — and reverted ("the same is not a win").
- **The real lever is the write VOLUME.** A same-length in-place overwrite rewrites the whole fixed-width record (~620 B) even when a single field (`score`, 8 B) changed: 10.000 × 620 B = **6,2 MB per batch**. A **field-level in-place write** — `OverwriteFieldAt(recordPosition + fieldOffset, 8 bytes)` that patches only the changed field bytes and records the change in the WAL — would cut the touched bytes ~75× and could move the commit dramatically.

**Why it is not landed:** a field-level write is a **write-path / durability change**. The current model buffers the whole record and fsyncs it at commit; a field-level write must keep WAL replay and crash atomicity identical (a torn 8-byte field write must not be observable). The constitution (§I) makes durability non-negotiable, so this is an **owner decision with new evidence**, not a drive-by — the same class as decision 5/6 in `INSERT_UPDATE_PERFORMANCE_PLAN.md` §0.1. Recorded here as the single largest remaining modelled lever on UPDATE, fully scoped.

