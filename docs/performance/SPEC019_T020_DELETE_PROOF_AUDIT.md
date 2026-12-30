# Spec 019 — T020 DELETE-without-decrypt proof audit

**Task:** T020 (#1133), epic #1116. **Date:** 2026-12-30. **Verdict:** already implemented in the baseline
(CRUD parity plan phase 3); audited, no new code required in this session, current verification retained.
**T018 decision:** the at-rest DELETE median tax (~1.95x, wide tails) justified checking the decrypt path;
the audit below confirms the proof path exists, is gated by default (`EnableDeferredDeleteIndexes=true`),
and has mandatory decrypt-and-verify fallback.

## 1. What is verified today without decrypting

`Table.CRUD.cs` `TryBulkDeleteContiguousFixedWidthResolved` (encrypted + deferred-index default) calls
`TryResolveDeferredDeleteTargets(keys, stride, layout, positions)`:

1. every requested key resolves through the authoritative PK B-tree (`Index.Search(key)`), so positions are
   the engine's own PK→offset map, not the caller's assumption;
2. positions must be physically adjacent at the encrypted fixed-width stride (`base + i *
   (4 + FixedSize + 28)`), otherwise the batch falls back;
3. the 4-byte length prefix at each resolved position must equal `FixedSize + AES-GCM overhead` — the
   durable witness of a live encrypted fixed-width record. A tombstone (negative prefix), gap, stale
   deferred-index entry or foreign layout fails here and falls back;
4. only then are the index entries invalidated/marked stale and the offsets tombstoned through
   `BufferTombstonesForCommit` / `TombstoneDeletedPositions` (same slot size). Nothing was decrypted.
5. **Mandatory fallback:** any failure re-enters `TryReadContiguousFixedWidthRecords(...)` (decrypt +
   PK-slot verification) or the generic per-row loop; a mismatched/corrupt slot therefore cannot tombstone
   the wrong record.

## 2. Failure analysis

| Failure mode | Behaviour |
|---|---|
| stale deferred-index entry pointing at a tombstone | negative prefix fails proof → fallback decrypt-verify → generic outcome (pinned by `StaleDeferredIndexEntry_FallsBackOnTheTombstonedPrefix`) |
| keys physically out of order / non-adjacent | stride check fails → fallback; proof rejects (pinned by `OutOfOrderPhysicalLayout_RejectsTheProof_AndDeletesOnlyTheRequestedRows`) |
| stale/corrupted length prefix, gap, mixed layout | prefix check fails → fallback; never tombstone |
| truncated/overflow record | prefix mismatch → fallback; generic error/outcome retained |
| variable-length/composite PK | contiguous gate requires fixed-width with explicit single PK numeric key; otherwise generic route |
| overflow arena | fixed-width PK/record layout; variable values stay in arena untouched; tombstone only changes slot presence/prefix |
| rollback/transaction visibility | tombstone buffered through existing `BufferTombstonesForCommit`/rollback; no new state |
| compaction/reopen | tombstone is the durable truth; PK/hash indexes rebuild from file skipping tombstones (existing matrix green) |
| multi-writer | same `rwLock` write lock / database batch lock as before; no new shared state |
| PK B-tree itself corrupt/pointing at a live foreign row in a contiguous run | length prefix alone cannot distinguish ciphertext, but the PK B-tree is the authoritative index and is rebuilt from decrypted PK slots at reopen/commit; any mismatch in layout/stride/prefix falls back. No integrity check was removed; the proof path is the existing phase-3 design. |

## 3. Evidence / canaries (all green this session)

`tests/SharpCoreDB.Tests/FixedWidthBulkDeleteEncryptedProofTests.cs` (R10):

- `EncryptedContiguousDelete_UsesThePrefixProof_WithoutDecryptingPayloads` — 80 ascending keys above the
  parallel threshold: `BulkContiguousDeleteBatches` increments once and `BulkContiguousParallelDecryptBatches`
  does not change; reopen leaves exactly the 20 unrequested rows.
- `OutOfOrderPhysicalLayout_RejectsTheProof_AndDeletesOnlyTheRequestedRows` — non-adjacent layout rejects
  the proof, fallback deletes exactly the requested keys (1,5,6 remain).
- `StaleDeferredIndexEntry_FallsBackOnTheTombstonedPrefix` — stale deferred entry falls back; remaining rows
  correct after reopen.
- `BytesAfterReopen_MatchTheGenericDeletePath` — proof path and descending (generic) delete leave
  byte-identical files after reopen.

Additional green runs this session: `FixedWidthBulkDeleteTests`, `FixedWidthBulkUpdateEncryptedAllocationTests`,
`DeferredDeleteIndexTests`, `DeleteIndexCleanupTests` (35/35 in the combined T020 run; full
fixed-width/reopen/format/single-file suite 59/59 in T019 run). No source change was needed; no integrity
check was removed; no format/encryption change.

## 4. Measurement note

T018's encrypted DELETE profile: `parse` 33.7 ms (52.8%), `commit` 16.7 ms (26.2%), `row-locate` 7.4 ms
(11.6%), `engine-write` 5.8 ms (9.0%), `db-flush` 0.0 ms; paired 16-rep median B/A 0.51x (wide tails, NOISY).
The proof path is already the default for the contiguous encrypted deferred-index DELETE, so there is no
further T020 code lever beyond this audit; T021 remains the dedicated UPDATE/DELETE paired verdict. No
`priority:p1`/`bug` label; no archive deleted; no durability/encryption weakening.
