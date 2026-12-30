# Spec 019 T028 — Design notes: DELETE slot reuse and PageBased evaluation

Issue: #1141 (epic #1116, User Story 6). Date: 2026-12-30.
Status: **DESIGN ONLY — OWNER DECISION REQUIRED. No `src/` or `tests/` changes were made for these notes.**

Related: T018 at-rest tax verdict (`SPEC019_T018_AT_REST_TAX_VERDICT.md`), T019 encrypted UPDATE allocation
(`SPEC019_T019_ENCRYPTED_UPDATE_ALLOC.md`), T020 delete proof audit (`SPEC019_T020_DELETE_PROOF_AUDIT.md`),
T021 UPDATE/DELETE verdict (`SPEC019_T021_UPDATE_DELETE_VERDICT.md`), T025 cache note
(`SPEC019_T025_RECORD_READ_CACHE.md`), `docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`,
`PERFORMANCE_AUDIT_2026-12-23.md`, `CRUD_PARITY_PLAN.md`, `FixedWidthBulkDeleteTests`,
`FixedWidthBulkDeleteEncryptedProofTests`, `ReopenRoundTripMatrixTests`, `SingleFileDirectoryParityTests`.

---

## A. Storage-level DELETE slot reuse (roadmap v2.5)

### A.1 Goal / non-goals

- **Goal:** when a row is deleted in an append-only table, make its freed byte slot reusable by a later insert of a
  compatible record size instead of leaving a permanent tombstone hole that only compaction reclaims.
- **Non-goals:** no change to the fixed-width layout default, no change to encryption/durability/WAL semantics, no
  change to SQL DELETE semantics or `last_insert_rowid`; not a replacement for compaction or deferred-delete index
  rebuild.

### A.2 Measured evidence and cost attribution

- T021 (24 paired reps, NOISY, encrypted product default): DELETE **1.95x (0.32–3.37, 23/24, p≈0)** vs SQLite —
  provisionally ahead; `--pk-ab` runs are noisy (0.51–0.58x vs plaintext/tuned adjacent arms in T018/T019), so the
  real deficit is in encrypted/at-rest writes, not raw delete throughput alone.
- T018: second `db.Flush()` = **0.0 ms** (`db-flush`/`wal-flush`); cost sits in commit, row locate and engine write;
  at-rest tax 1.2–1.9x on the identical fixed-width arm.
- T019: encrypted UPDATE allocation 593.8 → 425.2 B/op after span sealing; T020 audited the existing phase-3
  non-decrypt delete proof (`TryResolveDeferredDeleteTargets` + 4-byte length-prefix witness + decrypt fallback).
- DELETE currently writes a negative length-prefix marker (4 bytes) and leaves payload bytes in the append-only file;
  deferred index maintenance (default threshold 100,000) avoids per-key index removal. **Storage growth/tombstone
  holes**, not per-delete CPU, is the real reason to consider slot reuse for long-lived churn workloads.

### A.3 Proposed model (if approved)

- Maintain a per-table free-slot structure keyed by `(slotSizeClass)` → list of reusable offsets, populated at
  tombstone time (or discovered by compaction) and consumed by the append path when a new record fits in a free
  slot. Slot ownership must be crash-safe: a free-slot entry may only be reused after the tombstone marker is
  durable; on reopen the free list is rebuilt from tombstones (authoritative data file), so no separate persistent
  free-list format is required in the first version.
- **Compatibility:** free-list is an in-memory index rebuildable from the existing tombstone marks — **no on-disk
  format change** required if slot reuse only writes into existing tombstoned regions using the existing record
  framing. A format change is only needed if slot-size classes/versioning or cross-segment reuse are added.
- **Encryption:** overwrite writes fresh ciphertext (new nonce) into the slot, preserving AES-256-GCM at-rest
  semantics; `TryResolveDeferredDeleteTargets`/encrypted proof must treat a reused slot as a new record, not a
  deleted one.
- **Constraints:** only exact/same-size-class slots with a matching 4-byte prefix capacity; never reuse a slot whose
  bytes are referenced by an old encrypted proof witness or by an unflushed transaction; multi-writer/MVCC paths must
  lock the slot allocator; rollback restores the tombstoned marker and returns the slot to the free list.

### A.4 Risks and expected gain

- Risks: stale PK/B-tree entries pointing to a reused slot, deferred-delete tombstone race, crash between marker
  and slot reuse, encrypted proof false positives, multi-writer visibility, fragmentation if size classes mismatch.
  Correctness risk is high; a conservative first version only reuses slots for identical fixed-width record sizes in
  single-writer append-only mode.
- Expected gain: bounded file growth and fewer compaction pauses under delete/insert churn; **throughput gain per
  delete is likely neutral to small** (T021 DELETE is already ≥1x SQLite provisionally), while write amplification
  and disk usage improve. On the benchmark schema with 10k–100k rows, file-size growth savings are workload-dependent.

### A.5 Test plan (if approved)

`FixedWidthBulkDeleteTests` + `FixedWidthBulkDeleteEncryptedProofTests` reuse/encryption proof, reopen matrix,
crash/truncation injection between tombstone and reuse, transaction rollback, multi-writer MVCC, WAL/FullSync
durability, SQLite sequence oracle, paired T017/T021/T026 mixed benchmarks + storage-size measurement.

### A.6 Recommendation and owner questions

Recommendation: **do not implement now unless disk-growth/compaction pressure is a real user problem**; keep the
tombstone + deferred-index design (documented v2.1) and revisit as a post-v2.3 storage feature. No default/format
change is proposed without owner approval.

1. Approve an opt-in slot-reuse feature (which mode: single-writer append-only only, or all engines)? Is an in-memory
   free-list rebuilt from tombstones acceptable (no on-disk format change), or is a persistent free-list/version bump
   wanted?
2. Should a config flag gate it (default off)? What compaction/threshold interaction is required?
3. Is the target file-growth/compaction reduction enough to prioritize this over other roadmap work?

---

## B. PageBased evaluation for read/optimized workloads

### B.1 Goal / non-goals

- **Goal:** decide whether PageBased storage (the secondary engine; `StorageMode.PageBased`) has a role for
  read/optimized workloads versus AppendOnly, without changing the fixed-width default or the product-default engine.
- **Non-goals:** no default flip to PageBased, no format change, no new public API.

### B.2 Measured evidence

- `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md` and `docs/benchmarks/default-config-pk.md` compare tuned AppendOnly
  vs PageBased: PageBased is not the default and historical numbers show AppendOnly fixed-width is faster on
  UPDATE/DELETE while PageBased has different cache/space trade-offs. T012/T017/T021/T025/T026 all measure the
  AppendOnly/product-default arm; no current paired evidence shows PageBased beating AppendOnly on the fair-PK read
  or mixed workloads.
- T026 mixed 70R/20U/10D (encrypted product-default AppendOnly Directory, 500 rows, 2k ops/rep): SharpCoreDB 1,307
  ops/s vs SQLite 335,531 ops/s; record cache 62% hit rate, 0 evictions, plan/index caches ~99.9% — the bottleneck is
  per-statement SQL/parameter execution, not the storage engine. PageBased will not fix that top-level gap.
- T025 added per-file LRU + range invalidation on the record read cache; PageBased uses its own page cache
  (`Storage/pageCache` / `EvictPage` paths) and would need equivalent range/LRU instrumentation before any comparison.

### B.3 Recommendation and owner questions

Recommendation: **keep AppendOnly/fixed-width as the default; treat PageBased as an experimental/secondary engine
only**, and require a dedicated paired workload (read-heavy random point reads, churn with compaction, large working
set) before promoting it for any workload. If PageBased is evaluated later, benchmark both engines on the same
`--pk-default`, `--mixed`, and read-cache hit/evict counters with encryptions side by side.

1. Is there a target workload where PageBased is expected to beat AppendOnly? (None is evidenced today.)
2. Approve an evaluation-only benchmark mode/paired study (no default change) for PageBased, or close as
   not-prioritized?
3. Confirm the fixed-width default and AppendOnly engine remain unchanged (no flip without owner decision).
