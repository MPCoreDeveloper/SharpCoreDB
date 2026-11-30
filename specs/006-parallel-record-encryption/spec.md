# Feature Specification: Parallel record encryption for the fixed-width batch (at-rest tax)

**Feature Branch**: `[006-parallel-record-encryption]`

**Created**: 2026-11-30

**Status**: Plan approved; US1 (parallel decrypt) is the first cut.

**Input**: Benchmark 2026-11-29 (`--pk`, same-run SQLite, median of the harness's paired reps):

| | plaintext | at-rest | tax |
|---|---:|---:|---:|
| INSERT | 248.930 (1,25× ahead) | 215.972 (1,11× ahead) | 1,15× |
| READ | 178.155 (1,43× ahead) | 130.481 (parity) | 1,37× |
| UPDATE | 742.853 (0,91×) | **353.933 (0,47×)** | **2,10×** |
| DELETE | 833.423 (0,77×) | 585.161 (0,54×) | 1,42× |

The at-rest UPDATE tax is the largest remaining gap on the engine's own arms. It is **per-record AES-GCM
work, executed sequentially on one thread**: `TryReadContiguousFixedWidthRecords` opens 10.000 AEAD records
one after another, and the overwrite path re-encrypts 10.000 records one after another. The cipher instances
are already **thread-affine** (`AesGcmEncryption._ciphersByThread`, the Linux-safety fix in 2.1.0) and the
nonce counter is `Interlocked`-incremented, so the crypto is safe to run concurrently — nothing in the engine
does.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Parallel decryption of the contiguous span (Priority: P1)

A batch UPDATE or DELETE on an encrypted fixed-width table reads its target records as one contiguous
ciphertext range and then decrypts each record. That decrypt loop is embarrassingly parallel — each record
reads a disjoint slice of the range and writes a disjoint slice of the plaintext-laid-out buffer.

**Why this priority**: it is the contained half of the tax (no storage-interface change) and the row-locate
stage is where the encrypted arm diverges first.

**Independent Test**: an encrypted fixed-width table with ≥ 1000 rows gets a 1000-statement contiguous
UPDATE; every row must read back byte-identically (and after reopen), and the new diagnostic counter must
show the parallel branch engaged. Proven by flipping the parallel guard (counter stays 0, test fails).

**Acceptance Scenarios**:

1. **Given** an encrypted fixed-width table and a contiguous `pk = literal` UPDATE batch, **When** the span is decrypted, **Then** the result is byte-identical to the sequential loop's (every field of every row, after reopen).
2. **Given** a batch smaller than the parallel threshold (64 records), **When** it runs, **Then** the sequential loop is used (no `Parallel.For` overhead on small batches).
3. **Given** a span that contains a tombstoned or layout-mismatched slot, **When** it is decrypted, **Then** the whole batch still falls back to the generic per-row path (nothing is modified).

---

### User Story 2 - Parallel re-encryption of the overwrite batch (Priority: P2)

The overwrite path re-encrypts every patched record. Batch the encryption across cores (encrypt the payload
set in parallel, then buffer/write the results serially), the mirror of US1 on the write side.

**Why this priority**: the second half of the 2,10× tax, but it needs a storage-overwrite batch entry point;
it ships only if US1 measures a win and the interface addition stays contained.

**Independent Test**: the same encrypted batch UPDATE; the deterministic column is the at-rest UPDATE ratio
against the plaintext arm (tax), pre/post binaries, plus the counter showing how many records were encrypted
in the parallel phase.

**Acceptance Scenarios**:

1. **Given** an encrypted contiguous UPDATE batch above the threshold, **When** the patched payloads are encrypted, **Then** the ciphertext written equals what the per-row `EncryptRecord` produces (a reopen + read-back of every row proves it).
2. **Given** a small batch, **When** it runs, **Then** the per-row path is used unchanged.

---

### Edge Cases

- A single record (or any batch under the threshold): sequential, unchanged.
- A decrypt failure or a prefix mismatch inside the parallel loop: the batch rejects as a whole (the existing contract) — the parallel loop must not return early from a worker.
- `Parallel.For` inside the table write lock: the workers touch only their own slices plus the shared, thread-safe cipher cache and nonce counter — no table state.
- Encrypted and plaintext arms must be measured side by side, never one alone (§III).

## Requirements *(mandatory)*

- **FR-001**: `TryReadContiguousFixedWidthRecords` MUST decrypt the span's records in parallel when `count >= 64`, producing a byte-identical plaintext buffer to the sequential loop.
- **FR-002**: The nonce discipline MUST be unchanged: every nonce still comes from `AesGcmEncryption.BuildNonce`'s `Interlocked` counter, and every cipher stays thread-affine.
- **FR-003**: The failure contract MUST be unchanged: any failed decrypt or layout mismatch rejects the whole batch (`null`), before anything is modified.
- **FR-004**: No storage format, encryption strength or durability change (§I).
- **FR-005**: A diagnostic counter MUST show the parallel branch engaged, so the test can pin it (red→green).
- **FR-006**: US2 (parallel re-encrypt) MUST NOT land unless US1 shows a measured at-rest win; otherwise it is recorded as refuted.

## Success Criteria *(mandatory)*

- **SC-001**: The at-rest UPDATE tax drops (2,10× → measured lower) on the `--pk` arm, pre/post binaries, encrypted and plaintext side by side; or the change is reverted and recorded as refuted.
- **SC-002**: `ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`, `FixedWidthBulkUpdateTests`, `FixedWidthBulkDeleteTests`, `FixedWidthPatchTests` and `FixedWidthInlineValueTests` stay green; the wider core suite stays green.
- **SC-003**: `--gate` PASSED (or a documented re-run).
- **SC-004**: The parallel path is byte-identical (full-scan after reopen over every row of the batch).

## Assumptions

- The crypto share of the at-rest UPDATE arm is `(2,10 − 1) / 2,10 ≈ 52 %`; with ~10 cores the theoretical bound is `0,48 + 0,52/N`, so the realistic expectation is a tax of ~1,4–1,7× rather than parity.
- `Parallel.For`'s per-batch overhead is ~10–50 µs; the threshold (64 records) keeps it off small batches and off the per-statement paths.
- The box's core count and the cipher's memory-bandwidth behaviour decide the actual scaling; the ratio, not the absolute, is the deliverable.

## Delivery record (2026-11-30)

**US1 + US2 shipped.** `TryReadContiguousFixedWidthRecords` decrypts the span on `Parallel.For` when
`count >= 64`, and `TryBulkUpdateContiguousFixedWidth` seals the patched payloads the same way when the file
is encrypted; both latch a failure instead of returning from a worker, and both are observable through
`BulkContiguousParallelDecryptBatches` / `BulkContiguousParallelEncryptBatches`. `BufferOrWriteOverwriteInPlace`
resolves its base-length cache INSIDE `appendLock` — it was outside, a latent race once the batch path calls
it from parallel workers. `ParallelRecordEncryptionTests` (2 cases) pins the engagement and the byte-identical
result after reopen; both counters were proven red (`Expected: 1, Actual: 0`) by disabling each guard.

**Same-session A/B** (`--pk`, PRE binary vs POST, 4 pairs; the at-rest tax = at-rest ÷ plaintext **within the
run**, which is the self-normalising column):

| pair | POST UPDATE tax | PRE UPDATE tax | POST DELETE tax | PRE DELETE tax |
|---|---:|---:|---:|---:|
| 1 (US1) | 1,61 | 1,81 | 1,55 | 1,86 |
| 2 (US1) | 2,16 | 2,07 | 1,61 | 1,68 |
| 3 (US1+US2) | **1,56** | **2,05** | **1,16** | **1,40** |
| 4 (US1+US2) | **1,61** | **1,84** | 1,44 | 1,30 |

Median UPDATE tax **1,945 → 1,585 (−19 %)** on the US1+US2 pairs; US1 alone was neutral on UPDATE (the write
side dominates) and consistently better on DELETE (2/2 pairs), which is exactly why US2 was needed. READ is
untouched by the change (point-read decrypt path) — its movement in the table is box noise and is recorded as
such. Verification: build 0 errors, focused 38/38, wider suite **2987 / 0 / 6**, canaries **59 / 0**,
`--gate` PASSED on the documented re-run (first run `default UPDATE` 1,61× on a NOISY box, re-run 1,10×).


