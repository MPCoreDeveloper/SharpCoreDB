# Tasks: READ / INSERT / UPDATE / DELETE parity — what is actually left

**Input**: `/specs/004-read-insert-delete-parity/{spec,plan}.md`

**Tests**: The red→green DELETE tests are required (correctness + the one-classification-per-batch contract).
The wall-clock numbers are measured by the comparative benchmark's existing arms; the deterministic claim
proven here is correctness, not an absolute ops/s figure (constitution §III: ratios only).

## Phase 1: Setup / measurement (done in earlier sessions)

- [x] T001 Capture the same-run `--pk` baseline: INSERT 199.364–230.983 (plaintext) / 167.421 (at-rest) / READ 107.380 / UPDATE 632.755 / DELETE 636.395 vs SQLite 185.766 / 138.795 / 710–726K / 780.019.
- [x] T002 Record the `--pk-profile` stage shares on the UPDATE arm (`parse` 35,4 %, `row-locate` 30,5 %, `commit`+`commit-ovw-*` ~19 %) in `specs/002` Phase 10.

## Phase 2: Foundational (done in earlier sessions)

- [x] T003 `specs/002` Phase 7 — contiguous fixed-width UPDATE patch (`TryOverwriteFixedWidthInPlaceSpan` + O(1) column cache): `row-locate` alloc −21 %, UPDATE gap ~1,4× → ~1,2×.
- [x] T004 PR #534 — `IDatabase.ExecuteBatchPrepared` + `--pk-prepared` arm: 4,69× raw UPDATE (25,0 vs 117,4 ms).
- [x] T005 PR #534 — ADO.NET provider passthrough (`SharpCoreDBConnection.ExecuteBatchPrepared`).

## Phase 3: US1 — Prepared DELETE (P1) 🎯 DELIVERED

**Goal**: `ExecuteBatchPrepared` accepts the canonical DELETE template and routes the typed key into the same
resolvers the SQL batch DELETE path uses, with one classification for the whole batch.

**Independent Test**: `ExecuteBatchPreparedTests` — 5/5 green; the two positive DELETE tests were 2 failures
before the change.

### Tests (written first, proven red) ⚠️

- [x] T006 [P] [US1] `ExecuteBatchPrepared_Delete_RemovesEveryParameterSet` — PK shape, 100 rows, asserts 100 deleted and the table empty.
- [x] T007 [P] [US1] `ExecuteBatchPrepared_Delete_OnIndexedColumn_ResolvesThroughHashIndex` — explicit `CREATE INDEX` on the non-PK `name` column (the benchmark's fair shape), 100 rows.
- [x] T008 [P] [US1] `ExecuteBatchPrepared_DeleteNonParameterTemplate_Throws` — `DELETE FROM t WHERE id = 0` throws `ArgumentException`.
- [x] T009 [US1] Prove red: revert only `Database.Batch.cs` (stash), rebuild, run → **Failed: 2**; restore → **Failed: 0**.

### Implementation

- [x] T010 [US1] `Database.Batch.cs` `ExecuteBatchPrepared`: accept the DELETE verb (`setCol` empty), validate `whereValRaw` is `@param`, build `(KeyColumn, KeyValue)` list, call `RunInBatchTransaction(() => concrete.DeleteBatchStructured(keys))`.
- [x] T011 [US1] Keep the UPDATE branch byte-for-byte in behaviour: parameter validation before the table lookup so `NonParameterTemplate_Throws` still throws `ArgumentException`.
- [x] T012 [P] [US1] `IDatabase.cs` contract doc — UPDATE or DELETE template, return "matched, updated or deleted".
- [x] T013 [P] [US1] `SharpCoreDBConnection.cs` passthrough doc — UPDATE or DELETE shape.

**Checkpoint**: 5/5 in `ExecuteBatchPreparedTests`; build 0 errors.

---

## Phase 4: US2 — READ finding (P1, no code task)

- [x] T014 [US2] Confirm the point-lookup parse is already skipped (`SimpleSelectPlan.TryCreate` + `TrySelectIndexedPointLookup`) and that `ExecuteQueryStruct` is the StructRow SQL read. **Conclusion**: there is no "compiled SELECT" to build; the residual `ExecuteQuery` gap is the `Dictionary` materialisation (API contract).
- [ ] T015 [US2] (Optional, future) Add a `--pk` read arm that compares `ExecuteQueryStruct` against `FindByIndex` on the same run, so the StructRow SQL parity is a measured column rather than an inference. Not a code change to the engine.

## Phase 5: US3 — INSERT finding (P2, no code task)

- [x] T016 [US3] Separate "plaintext ahead" (1,07–1,35×) from "at-rest encryption tax" (~1,34×, down from 1,90×). **Conclusion**: the at-rest gap is the constitution's encrypted-by-default posture; the only knob is the existing opt-in `EnableBatchEncryption`. No defect to fix.

## Phase 6: US4 — UPDATE/DELETE write-volume (P2, settled by measurement)

- [x] T017 [US4] Record the write-volume lever with evidence (10.000 × 620 B = 6,2 MB per batch for one 8 B field; `commit-ovw-write` 0,1 % so it is not I/O syscalls). **Settled 2026-11-29:** the flush is page-granular read-modify-write, so a field-level patch changes neither the page count, the reads nor the writes — its only saving is transient buffer memory. Not a lever; see `specs/005-commit-full-page-write`.
- [x] T018 [US4] (Refuted) Field-level in-place write. **Verdict: wall-neutral** for the reason above (the page is rewritten whole either way); no implementation shipped.
- [x] T019 [US4] (Refuted) WAL fsync policy vs SQLite `synchronous=NORMAL`. **Verdict: already matched** — the comparator's SharpCoreDB arm runs `WalDurabilityMode = Async`, the overwrite writes are OS-buffered (`RandomAccess.Write`, `FileOptions.None`) and the transaction-buffer flush is empty for a pure UPDATE batch, so the measured `commit` has no fsync. `FullSync` stays the library default.
- [x] T019a [US4] (Refuted) Full-page write without a read — the surviving candidate, built and measured in `specs/005`: `commit` **10,6 → 32,0 ms** (2 coalesced cache-warm 1 MB reads replaced by 284 coverage passes + 284 per-page writes). Reverted in the same session.

---

## Phase 7: Polish & validation

- [x] T020 Build green: `dotnet build tests/SharpCoreDB.Tests/SharpCoreDB.Tests.csproj -c Release -f net11.0` → 0 errors.
- [ ] T021 Wider core suite green (MTP executable, `Category!=Debug&Category!=Manual&Category!=Performance`).
- [ ] T022 Standing canaries green: `ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`, `FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`, `WritePathProfilerTests`, `FixedWidthInlineValueTests`, `SingleFileDirectoryParityTests`.
- [ ] T023 Worklog entry with `Session:`/`Verdict:`/`NEXT:` (append-only), and `docs/CHANGELOG.md` line for the user-visible API extension.

---

## Dependencies & Execution Order

- Phase 1–2 are the earlier sessions' inputs; T003/T004 gate the "safe levers exhausted" conclusion.
- T006–T008 (tests) → T009 (red proof) → T010–T013 (implementation/docs) → T020 (build).
- T014–T017 are findings, not code; T018/T019 are owner-gated and cannot start without an owner decision.
- T021–T023 close the session.

## Notes

- The prepared DELETE is additive: the signature is unchanged, so no caller or interface breaks.
- The DELETE branch takes the exact `RunInBatchTransaction` durability point the SQL batch path takes — no
  new fsync, no new transaction boundary, no format change.
- "The same is not a win": no wall-clock claim is made for this change beyond the class of the prepared
  UPDATE; the delivered proof is correctness + red→green + the wider suite.

