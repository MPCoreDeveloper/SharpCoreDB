# Feature 026: DELETE slot reuse and PageBased UPDATE evaluation

**Issue**: #1260 epic; owner decision #1261; implementation #1262–#1264.
**Status**: Implemented and verified (2027-01-02): slot reuse is opt-in and improves own-baseline churn throughput 11.23x/11.57x (encrypted/plain) with zero file growth; PageBased remains opt-in after 0.54x/0.58x paired evaluation; fixed-width AppendOnly default unchanged.

## Goal

Reuse freed append-only record slots (exact stored payload length) for later inserts, when opted in, to reduce
file growth and write amplification under delete/insert churn. Evaluate PageBased UPDATE with instrumentation
and paired benchmarks against the current AppendOnly/fixed-width default; keep PageBased opt-in unless it
measurably beats the current default.

## Requirements

- **FR-001**: `DatabaseConfig.EnableSlotReuse` is opt-in, default `false`; no on-disk format change.
- **FR-002**: Slot reuse applies only to regular append-only table data files, outside transactions and outside
  buffered-append mode; exact stored payload length match only. Overflow arenas and single-file storage keep
  their existing behavior.
- **FR-003**: Tombstone markers remain the durable source of truth. Register a slot only after its tombstone
  marker is written; rebuild the in-memory free list from tombstone markers on reopen; clear it when a file is
  replaced/invalidated.
- **FR-004**: With slot reuse enabled, DELETE index maintenance must not leave stale index entries pointing at a
  reusable offset; deleted keys are removed eagerly so reused positions cannot answer for old keys.
- **FR-005**: Reused slot writes keep per-record encryption (fresh AES-GCM nonce), rollback safety, deferred
  delete tombstones, and reopen durability.
- **FR-006**: PageBased UPDATE exposes instrumentation for in-place vs same-page relocation vs cross-page
  relocation and cache hits/misses/evictions through `StorageEngineMetrics.CustomMetrics`.
- **FR-007**: Benchmarks compare the new behavior against the same engine with the feature off and against
  SQLite, with encrypted/default and `NoEncryptMode=true` arms reported side by side.

## Out of scope

- Changing the fixed-width layout default, the product-default engine, or the on-disk record framing.
- Persistent free-list metadata or cross-record size classes beyond exact stored payload length.
- Changing existing deferred/tombstone durability semantics.
