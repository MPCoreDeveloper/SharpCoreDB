# Feature 026: Implementation plan

## Slot reuse (#1262)

- Add `DatabaseConfig.EnableSlotReuse` (default `false`).
- In `Services/Storage.Append.cs`, add a per-path in-memory free list keyed by stored payload length:
  - lazily scan a table data file's existing ghost/tombstone prefixes on first use (skip the 8-byte encrypted
    header when present); no disk format change;
  - register offsets after tombstone markers are written by `TombstoneRecord`, `TombstoneRecords`,
    `WriteTombstoneMarkersBatched`, and `TombstoneRecordsWithSlotSize`;
  - clear the free list and initialized marker in `InvalidateFileHandles`.
- `AppendBytes` takes a matching free slot in the unbuffered, non-transaction path and writes the encrypted
  payload followed by the positive length prefix (so a crash before the prefix leaves the tombstone marker
  intact). `AppendBytesMultiple` does the same for immediate batches; buffered/transactional paths append.
- Exclude `.ovf` overflow files; reuse exact stored payload length (ciphertext length on encrypted files).
- In `Table.CRUD`, disable deferred DELETE index maintenance when slot reuse is enabled so no stale PK/hash
  entry can observe a recycled offset; keep eager index removal and the existing durability path.

## PageBased UPDATE evaluation (#1263)

- Add counters to `PageManager` and expose them in `PageBasedEngine.GetMetrics()` custom metrics:
  updates-in-place, same-page relocation, cross-page relocation, deletes, cache hits/misses/evictions.
- Keep the existing in-place UPDATE path; measure paired PageBased vs AppendOnly/default workloads using the
  comparative harness. Do not change the default or PageBased layout unless the paired result is a measurable
  improvement; record the verdict in the report and docs.

## Tests

- New `SlotReuseTests` covering opt-in off/on, exact-size reuse, no reuse for mismatched length, encrypted and
  plaintext reopen, tombstone rebuild after reopen, transaction rollback and buffered appends, index correctness
  after deleting and recycling keys, and compaction/invalidation.
- Extend PageBased engine tests for the new metrics counters.
- Run durability canaries (`ReopenRoundTripMatrixTests`, `FixedWidthBulkDeleteTests`,
  `FixedWidthBulkUpdateTests`, `SingleFileDirectoryParityTests`), core suite, server suite where affected, and
  coverage.

## Benchmarks / docs (#1264)

- Add a self-comparison benchmark report comparing slot reuse off/on and PageBased vs AppendOnly with encrypted
  and plaintext arms, plus SQLite reference ratios where the harness supplies them.
- Update `docs/CHANGELOG.md`, `docs/FEATURE_MATRIX.md`, config/docs and the performance report/worklog.
