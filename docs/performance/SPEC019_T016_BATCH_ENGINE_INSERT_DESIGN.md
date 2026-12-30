# Spec 019 — T016 design note: batch engine insert with span/slice rows

**Task:** T016 (#1129), epic #1116. **Status:** design-only — **no production code in this delivery**.
**Owner decision required before implementation: YES (go/no-go).**

## 1. Goal and non-goals

**Goal.** Cut the per-row `byte[]` allocation in the INSERT encode/storage path by encoding a batch into one
rented contiguous buffer and handing the storage engine length-delimited slices of that buffer, instead of a
`List<byte[]>` of one fresh array per row.

**Non-goals / rails.** No on-disk format change (the bytes written per record stay identical), no public API
change, no encryption/durability weakening (per-record encryption and WAL/FullSync semantics stay), no change
to fixed-width layout defaults, no acceptance leniency, no package additions. The public
`Database.InsertBatch(IDatabase/IDatabaseExtensions)`, ADO.NET/EF Core and SQL batch paths stay unchanged; the
new capability is internal behind the table/engine boundary.

## 2. Evidence chain (measured 2026-12-30, ARM64 NOISY box — provisional)

- `--pk-profile-insert` (plaintext fixed-width, 100k rows in 10 × 10k batches): `encode` ~103–116 ms
  (**~20–25%** of the pass) and **13.7 MB allocated per 100k rows** (≈137 B/row), the largest remaining INSERT
  allocation after T015 cut `validate-only` to 36.3 ms. Engine allocation is **368 B/row** plaintext
  (`--pk-profile-insert` diag) and ~500+ B/row at-rest (`--pk-default` diag `pk INSERT engine allocated`).
- `Table.Serialization.cs` `SerializeRowExact(Dictionary)` / `SerializeRowExact(object[])` and the fixed-width
  hoisted helpers allocate `new byte[exactSize]` per row; `SerializeBatchOptimized` returns
  `List<byte[]>`; `Table.CRUD.cs` `InsertBatchCriticalSection` hands that list to
  `IStorageEngine.InsertBatch(string, List<byte[]>)` (`IStorageEngine.cs:33`).
- `AppendOnlyEngine.InsertBatch` (`Storage/Engines/AppendOnlyEngine.cs:77`) calls
  `storage.AppendBytesMultiple(filePath, dataBlocks)`; `PageBasedEngine` (`PageBasedEngine.cs:91`) inserts each
  `byte[]` into pages synchronously.
- `Storage.Append.cs` `AppendBytesMultiple` (line 1720) checks `IsInTransaction || BuffersAppends` and, in the
  buffered branch, calls `AppendBytes` per block; `AppendBytes` (line 725) calls
  `EncryptRecord(data, encryptWrites)`, and **`EncryptRecord` returns the input array unchanged when
  encryption is off** (`Storage.Append.cs:229: encryptWrites ? crypto.Encrypt(key, data) : data`). The buffered
  branch stores `(record, futurePosition)` in `bufferedAppends[path]` until commit, so it **retains the array
  reference** for plaintext writes. That is why a pooled scratch buffer cannot simply be passed as the current
  `byte[]`: it must copy into owned storage when buffering, or write synchronously into the file.

## 3. Proposed internal API shape (not implemented)

```csharp
// SharpCoreDB/DataStructures (internal):
internal interface IPackedRowBatchWriter // or extend IStorageEngine with a default-interface-free internal path
{
    // Rows are length-delimited slices of one packed buffer; storage copies/encrypts/duplicates as needed.
    long[] AppendPackedBatch(string tableName, ReadOnlySpan<byte> packedRows, ReadOnlySpan<int> rowLengths);
}
```

Two implementation levels, chosen by the owner:

1. **Minimal (recommended first):** keep the existing `IStorageEngine.InsertBatch(List<byte[]>)` contract and
   only change the table side to encode into a pooled/contiguous batch buffer and slice each row into an
   exact-size `byte[]` only when the engine requires ownership. This removes the *intermediate* allocation only
   if the slice is copied once; it does not remove the per-row final `byte[]` unless the engine path changes —
   expected gain is therefore small and should not be sold as the full 137 B/row.
2. **Full (owner-gated):** add an internal storage method that accepts the packed buffer and row lengths:
   - **Immediate write path (not buffered / not in transaction):** write each length-prefixed/encrypted record
     directly from the span to the `FileStream`; no per-row plaintext `byte[]` is needed. Encryption still
     produces a ciphertext array per record unless the crypto provider can encrypt into a destination span
     (follow-up).
   - **Buffered/transaction path:** copy each plaintext record into storage-owned buffered storage (or keep the
     packed buffer alive until commit and retain row offsets/lengths), respecting the existing rollback
     semantics; plaintext pooled buffers must be zeroed (`CryptographicOperations.ZeroMemory`/`ArrayPool`
     `clearArray: true`) before return.
   - **PageBased:** `PageManager.InsertRecord` copies into the page (verify before choosing the zero-copy
     path); `InsertBatch` can consume slices of the packed buffer.
   - **Overflow arena:** fixed-width rows write variable payloads through `OverflowArena` (`Table.MEMORY`); the
     arena currently keeps `byte[]` payloads in its cache (`OverflowArena.cs` `_cache[offset] = appendPayloads[k]`).
     The design must include the arena in the copy policy, or pool-clear each arena payload after the batch;
     otherwise the arena cache would retain cleared/overwritten buffers.

Ownership rule (must be written into the implementation): **the batch buffer is caller-owned and valid only
for the duration of the call; storage must copy it, encrypt it into owned storage, or complete the write before
returning.** Dictionary rows (`Dictionary<string, object>`) and public `InsertBatch` results are unaffected.

## 4. Encoding layout fit and compatibility

- The encoded record bytes are unchanged: `SerializeRowExact`/`SerializeRowFixedWidthHoisted` already write
  into a `Span<byte>`; changing the allocation from `new byte[size]` to a slice of a rented batch buffer does not
  change the layout, length prefix, encryption framing or header.
- `ComputeExactRowSize`/`SerializeRowFixedWidthHoisted` can remain the size/write pair; the new helper writes
  row `i` at `buffer[rowOffset..(rowOffset+size)]` and records `rowLengths[i] = size`.
- `FormatCompatPolicyTests`, `ReopenRoundTripMatrixTests`, `FixedWidthInlineValueTests` and the reopen matrix
  must stay byte-identical (no format version bump).
- Existing SQL/array/dictionary paths can migrate one at a time; the public `IDatabase`/`ITable` API and
  ADO.NET/EF Core/linq2db adapters keep their current contracts and behavior.

## 5. Security and memory considerations

- Pooled buffers that held plaintext rows must be cleared before returning to `ArrayPool` (`clearArray: true` or
  `CryptographicOperations.ZeroMemory`); never leave plaintext in pooled arrays shared with other code.
- Encrypted-at-rest rows already encrypt before buffering/writing (`EncryptRecord` before `AppendBytes`
  buffering); the span path must preserve that order and never buffer plaintext on an encrypted file.
- Buffer lifetime must not outlive the call unless storage explicitly takes ownership (documented above); no
  mutable dictionary/array key reuse is involved.
- Memory bound: the packed buffer is `rows.Count * maxRecordSize` worst case; cap batch size or grow/rent in
  bounded chunks to avoid large LOH allocations for very large batches (e.g. 10k rows × ~144 B ≈ 1.4 MB, still
  below LOH if rented from `ArrayPool<byte>.Shared`; validate with a 100k-row batch test).

## 6. Concurrency / locking

- Encode remains outside the table write lock (as today); validation plan T015 is already per batch and
  immutable during the batch. Storage buffer lifetime is per call/transaction; existing `appendLock` /
  `rwLock` ordering is preserved. Multiple writers keep the existing serialization/transaction guarantees.

## 7. Expected gain and acceptance metrics (if implemented later)

- Remove up to ~137 B/row of plaintext encode allocation (13.7 MB / 100k rows) on the non-buffered path, and
  reduce pressure on gen0 (currently gen0 4–6 per 100k rows). At-rest encryption still allocates ciphertext;
  report encrypted and plaintext separately (do not quote a single blended number).
- Canaries: `--pk-profile-insert` `encode` B/row and ms before/after; engine B/row before/after; paired
  `--pk-default` INSERT A/B with 16–24 interleaved reps and sign test (T017-style), archive names append-only;
  full reopen/format/durability canaries green; all existing insert/constraint/validation parity tests green;
  allocation canary tagged `Category=Allocation` (excluded from coverage job as per policy).
- No on-disk format implication is expected; state explicitly in the implementation PR that the encoded bytes
  are unchanged.

## 8. Risks, alternatives, open questions for the owner

- **Risk:** wrong ownership/copy policy corrupts buffered transaction rows or leaks plaintext through pooled
  buffers; mitigation is explicit storage copy policy + clearing tests + stress under transaction rollback.
- **Risk:** LOH/large batch memory and arena cache retention; mitigation is bounded chunking and arena lifecycle
  audit before enabling.
- **Alternative:** keep per-row `byte[]` but pool and return it immediately after the engine call if storage
  copies on enqueue; that is a subset of the design and can be measured first as a go/no-go probe.
- **Open questions:** (a) Does the owner approve touching `IStorageEngine`/storage buffer ownership (internal
  only) or prefer the minimal table-side pooling first? (b) Is a two-phase approach acceptable — first remove
  intermediate allocations, then the engine span path? (c) Budget for encrypted-path direct-to-span encryption
  if owners want the same gain at-rest?

**Decision required:** owner go/no-go before any code. No `src/` or `tests/` changes are part of T016.
