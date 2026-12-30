# Spec 019 — T019 encrypted contiguous UPDATE per-row buffer reduction

**Task:** T019 (#1132), epic #1116. **Date:** 2026-12-30. **Decision from T018:** GO (see
[`SPEC019_T018_AT_REST_TAX_VERDICT.md`](SPEC019_T018_AT_REST_TAX_VERDICT.md)).
**Quiet gate:** NOISY (provisional), same ARM64 box. No format/API/cipher change; encryption stays default.

## 1. Design and ownership / copy policy

Before: the encrypted contiguous fixed-width UPDATE (`TryBulkUpdateContiguousFixedWidth` →
`TryReadContiguousFixedWidthRecords`, `decryptIntoRowBuffers: true`) allocated **one plaintext
`byte[layout.FixedSize]` per row** to open each AEAD frame into, patched it, then sealed it into an owned
ciphertext array per row because `Storage.BufferOrWriteOverwriteInPlace` / `TryBufferInPlaceOverwrites`
retain the sealed array **reference** (plaintext `EncryptRecord` is the identity).

After (T019):

- `TryReadContiguousFixedWidthRecords` allocates **one batch-wide plaintext scratch**
  (`count * layout.FixedSize`) and decrypts every AEAD frame into its slice with the existing destination
  offset overload (`TryDecryptRecordPayload(..., destination, destinationOffset)`; array fallback retained
  for mock storages). No per-row plaintext array.
- `PrepareRow` patches the scratch slice in place (`TryOverwriteFixedWidthInPlaceSpan(Span<byte>, ...)`) and
  seals it through the new **span** sealing overloads:
  `ICryptoService.Encrypt(byte[] key, ReadOnlySpan<byte>)` (implemented by `CryptoService` with the same
  `[nonce][cipher][tag]` frame and nonce-counter seqlock; default interface copies and delegates),
  `IStorage.SealInPlaceOverwritePayload(string, ReadOnlySpan<byte>)` (returns a **fresh owned array**
  always — encrypted frame or `ToArray()` copy when unencrypted), and
  `IStorageEngine.SealInPlaceUpdatePayload(string, ReadOnlySpan<byte>)` (`AppendOnlyEngine` forwards to
  storage; the default interface copies and delegates). The sealed ciphertext array per row remains a
  distinct owned instance (pinned by `FixedWidthBulkUpdateBufferIsolationTests`).
- **Ownership:** the batch scratch is caller-owned and valid only inside the method; storage retains only
  the sealed ciphertext arrays. The scratch is zeroed with `CryptographicOperations.ZeroMemory` in a
  `finally` on every success/failure/exception path (including the decrypt-validation early returns).
- **Fallback:** if `TryUpdateInPlaceSameLengthBatch` returns false (mock/non-append-only engine), the
  per-row `TryUpdateInPlaceSameLength` fallback copies the plaintext slice with `ToArray()` (rare path)
  before sealing; semantics preserved. Parallel decrypt/seal (`count >= 64`) writes disjoint slices of the
  scratch and distinct sealed arrays, no shared mutable scratch across rows.
- No on-disk format change, no cipher change, no public `Database`/SQL API change; the added interface
  members are additive default methods used only internally.

## 2. Canary evidence (red/green)

`tests/SharpCoreDB.Tests/Net11/FixedWidthBulkUpdateEncryptedAllocationTests.cs`
(`[Trait("Category","Allocation")]`, 32-row sequential batch below the parallel threshold):

| Revision | Measured allocation |
|---|---:|
| master baseline (phase 1 cut 1+2) | 593.8 B/op |
| after T019 (batch scratch + span sealing) | **425.2 B/op** (−168.6 B/op, −28.4%) |

The ceiling was tightened 610 → **440 B/op** (~3% headroom). Added parallel-path/reopen canary
`ContiguousEncryptedUpdateBatch_ParallelDecryptPath_KeepsEveryRowAcrossReopen` (128 rows above the 64-row
threshold, every row verified after reopen). Regression canaries green: `FixedWidthBulkUpdateTests`,
`FixedWidthBulkDeleteTests`, `FixedWidthPatchTests`, `ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`,
`WritePathProfilerTests`, `SingleFileDirectoryParityTests`, `FixedWidthBulkUpdateBufferIsolationTests` —
59/59 pass (tagged allocation canary included).

## 3. Paired A/B and profile evidence (provisional, NOISY box)

Archive `results/pk_ab_plain_tuned_20261230_114010.json` (16 interleaved reps, A=plain vs B=at-rest; append-only):

| Phase | A (plain) median | B (at-rest) median | B/A median (range) | Sign test |
|---|---:|---:|---:|---:|
| UPDATE | 1,087,728 | 956,520 | 1.11x (0.38–2.48) | 9 pos / 7 neg, p 0.80 |
| DELETE | 3,685,132 | 2,423,396 | 0.58x (0.11–4.26) | 5 pos / 11 neg, p 0.21 |
| INSERT | 643,592 | 530,256 | 0.83x (0.63–1.20) | 1 pos / 15 neg, p 0.0005 |
| READ | 277,816 | 371,254 | 1.30x (0.58–1.98) | 14 pos / 2 neg, p 0.0042 |

The NOISY box makes the paired UPDATE number undecided/noisy (T018's adjacent run had B/A 0.76x; this run
1.11x) — no claim is made that the at-rest UPDATE tax is eliminated; the deterministic allocation drop is the
T019 evidence. `--pk-profile-enc` (single rep) shows `row-locate` 34.2 ms / 3.2 MB current-thread stage
accounting (the single batch scratch is charged to the main thread whereas the removed per-row plaintext
arrays were allocated on parallel workers); `db-flush` 0.0 ms, `commit` 12.9 ms unchanged, wall within the
noise of the T018 128k-profile. Encrypted and plaintext sides reported side by side; no durability/encryption
setting changed.

## 4. T020 note

T020 (#1133) was audited in the same session: the non-decrypt deferred-delete proof
(`TryResolveDeferredDeleteTargets`) and its R10 canaries (`FixedWidthBulkDeleteEncryptedProofTests`) are
already present on the baseline (CRUD parity phase 3). See
[`SPEC019_T020_DELETE_PROOF_AUDIT.md`](SPEC019_T020_DELETE_PROOF_AUDIT.md). T019 made no DELETE change.
