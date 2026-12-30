// <copyright file="IStorage.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Interfaces;

/// <summary>
/// Interface for encrypted file storage operations, supporting memory-mapped files for performance.
/// </summary>
public interface IStorage
{
    /// <summary>
    /// Begins a transaction for batched write operations.
    /// All writes after this call are buffered and must be committed with Commit() or rolled back with Rollback().
    /// </summary>
    void BeginTransaction();

    /// <summary>
    /// Commits the current transaction, writing all buffered data to disk.
    /// Returns a task that completes when writes are durable.
    /// </summary>
    Task CommitAsync();

    /// <summary>
    /// Commits the current transaction synchronously without thread-pool overhead.
    /// Use in hot paths where <see cref="CommitAsync"/> would cause an unnecessary thread switch.
    /// Default implementation falls back to <see cref="CommitAsync"/> for compatibility.
    /// </summary>
    void CommitSync() => CommitAsync().GetAwaiter().GetResult();

    /// <summary>
    /// Rolls back the current transaction, discarding all buffered writes.
    /// </summary>
    void Rollback();

    /// <summary>
    /// Writes the open transaction's whole write set to <paramref name="commitLogPath"/> and marks it committed
    /// (issue #930): the directory layout's single commit point, written <b>before</b> <see cref="CommitAsync"/> so a
    /// process killed during the flush of the record files is finished by the next open instead of leaving the
    /// transaction half applied. The default is a no-op (storage that does not flush its commit across several files).
    /// </summary>
    /// <param name="commitLogPath">The log to write, inside the database directory.</param>
    void WriteCommitLog(string commitLogPath) { }

    /// <summary>
    /// Flushes transaction buffer to disk without committing the transaction.
    /// Used for intermediate flushes during bulk insert operations to prevent excessive memory buildup.
    /// </summary>
    void FlushTransactionBuffer();

    /// <summary>
    /// Checks if currently inside a transaction.
    /// </summary>
    bool IsInTransaction { get; }

    /// <summary>
    /// Writes data to an encrypted file.
    /// </summary>
    /// <param name="path">The file path.</param>
    /// <param name="data">The data to write.</param>
    void Write(string path, string data);

    /// <summary>
    /// Reads data from an encrypted file.
    /// </summary>
    /// <param name="path">The file path.</param>
    /// <returns>The read data, or null if file does not exist.</returns>
    string? Read(string path);

    /// <summary>
    /// Reads data using memory-mapped file for large files.
    /// </summary>
    /// <param name="path">The file path.</param>
    /// <returns>The read data.</returns>
    string? ReadMemoryMapped(string path);

    /// <summary>
    /// Writes binary data to an encrypted file.
    /// </summary>
    /// <param name="path">The file path.</param>
    /// <param name="data">The data to write.</param>
    void WriteBytes(string path, byte[] data);

    /// <summary>
    /// Reads binary data from an encrypted file.
    /// </summary>
    /// <param name="path">The file path.</param>
    /// <returns>The read data, or null if file does not exist.</returns>
    byte[]? ReadBytes(string path);

    /// <summary>
    /// Reads binary data from an encrypted file with optional encryption bypass.
    /// </summary>
    /// <param name="path">The file path.</param>
    /// <param name="noEncrypt">If true, bypasses encryption for this operation.</param>
    /// <returns>The read data, or null if file does not exist.</returns>
    byte[]? ReadBytes(string path, bool noEncrypt);

    /// <summary>
    /// Table-scan read: like <see cref="ReadBytes(string, bool)"/> but also returns the PHYSICAL file
    /// offset of every record in the returned length-prefixed buffer, in walk order.
    /// On a plaintext file the buffer IS the file, so <paramref name="physicalOffsets"/> comes back
    /// null and callers use the buffer offset directly. On an at-rest file
    /// (<see cref="AreRecordsEncrypted"/>) the buffer is a decrypted, header-stripped re-pack of the
    /// records: a record's buffer offset is then NOT its physical offset, so any caller that matches
    /// records against the PK index (whose values ARE physical offsets) must use this map — otherwise
    /// every row gets misread as a superseded version and dropped. The default returns the plain
    /// buffer with a null map (mock/alternative storages have no at-rest record layout).
    /// </summary>
    byte[]? ReadBytesWithRecordOffsets(string path, bool noEncrypt, out long[]? physicalOffsets)
    {
        physicalOffsets = null;
        return ReadBytes(path, noEncrypt);
    }

    /// <summary>
    /// Appends binary data to a file (used for high-performance inserts).
    /// </summary>
    /// <param name="path">The file path.</param>
    /// <param name="data">The data to append.</param>
    /// <returns>The offset where the data was appended.</returns>
    long AppendBytes(string path, byte[] data);

    /// <summary>
    /// Overwrites a length-prefixed record in place at <paramref name="offset"/> (in-place UPDATE).
    /// Returns true only when the new (encrypted) record fits the existing slot — i.e. the stored
    /// length is unchanged, so every following record stays at a valid offset. When the lengths
    /// differ the caller must fall back to <see cref="AppendBytes"/>. Not available inside a
    /// transaction (buffered appends + rollback are append-only by design).
    /// </summary>
    bool OverwriteRecordAt(string path, long offset, byte[] data);

    /// <summary>
    /// Like <see cref="OverwriteRecordAt"/> for the case where the caller guarantees
    /// <paramref name="data"/> has the same byte length as the stored record payload (an in-place
    /// field patch built from the existing row). Implementations may skip the length-prefix
    /// read/verification; the default routes to <see cref="OverwriteRecordAt"/>.
    /// </summary>
    bool OverwriteRecordAtSameLength(string path, long offset, byte[] data) =>
        OverwriteRecordAt(path, offset, data);

    /// <summary>
    /// True when an in-place overwrite is currently buffered for <paramref name="path"/> (the
    /// transaction write-behind buffer overlays reads of those offsets). Callers that bypass the
    /// per-record read path must check this first so they never read stale disk bytes.
    /// </summary>
    bool HasBufferedOverwrite(string path) => false;

    /// <summary>
    /// True when an in-place overwrite is currently buffered for exactly <paramref name="offset"/>
    /// of <paramref name="path"/>. Used by whole-file row-resolution fast paths (DELETE/UPDATE) to
    /// decide whether a disk snapshot slice of a position is fresh or must go through the
    /// per-record read path (which honors the write-behind buffer). Defaults to false (mock/
    /// alternative storages have no write-behind buffer to bypass).
    /// </summary>
    bool HasBufferedOverwriteAt(string path, long offset) => false;

    /// <summary>
    /// True when an append is currently buffered for <paramref name="path"/> — i.e. a position returned
    /// by <see cref="AppendBytes"/> that is not on disk yet (opt-in buffered append mode, or inside a
    /// transaction). Whole-file fast paths must check this before slicing a disk snapshot, exactly like
    /// <see cref="HasBufferedOverwrite"/>. Defaults to false (buffering is opt-in).
    /// </summary>
    bool HasBufferedAppends(string path) => false;

    /// <summary>
    /// Writes every pending buffered append to disk. Called by structural operations that rewrite or
    /// replace a data file (compaction, fixed-width migration, overflow-arena compaction, DROP TABLE)
    /// because offsets handed out while buffered only stay valid on the file they were computed for.
    /// Default is a no-op (mock/alternative storages never buffer appends).
    /// </summary>
    void FlushPendingAppends() { }

    /// <summary>
    /// Appends multiple binary data blocks to a file in a single batch operation (used for batch inserts).
    /// </summary>
    /// <param name="path">The file path.</param>
    /// <param name="dataBlocks">The list of data blocks to append.</param>
    /// <returns>Array of offsets where each data block was appended.</returns>
    long[] AppendBytesMultiple(string path, List<byte[]> dataBlocks);

    /// <summary>
    /// Reads binary data from a file starting from the specified offset.
    /// </summary>
    /// <param name="path">The file path.</param>
    /// <param name="offset">The offset to start reading from.</param>
    /// <returns>The read data from offset to end, or null if file does not exist.</returns>
    byte[]? ReadBytesFrom(string path, long offset);

    /// <summary>
    /// Reads binary data from a file starting at the specified position with a maximum length.
    /// </summary>
    /// <param name="path">The file path.</param>
    /// <param name="position">The position to start reading from.</param>
    /// <param name="maxLength">The maximum number of bytes to read.</param>
    /// <returns>The read data, or null if file does not exist or position is invalid.</returns>
    byte[]? ReadBytesAt(string path, long position, int maxLength);

    /// <summary>
    /// Reads binary data from a file starting at the specified position with a maximum length, with optional encryption bypass.
    /// </summary>
    /// <param name="path">The file path.</param>
    /// <param name="position">The position to start reading from.</param>
    /// <param name="maxLength">The maximum number of bytes to read.</param>
    /// <param name="noEncrypt">If true, bypasses encryption for this operation.</param>
    /// <returns>The read data, or null if file does not exist or position is invalid.</returns>
    byte[]? ReadBytesAt(string path, long position, int maxLength, bool noEncrypt);

    /// <summary>
    /// Reads a raw contiguous byte range starting at <paramref name="offset"/> using the storage
    /// layer's cached file handle (no per-call handle open). Used by the fixed-width contiguous
    /// UPDATE/DELETE fast paths: on a plaintext file the range holds the logical records, and on an
    /// encrypted file (<see cref="AreRecordsEncrypted"/>) it holds their ciphertext, which the caller
    /// repacks with <see cref="DecryptRecordPayload(byte[])"/>. Implementations that cannot serve a raw range
    /// (mocks) return null so the caller falls back to per-record reads.
    /// </summary>
    byte[]? ReadBytesRange(string path, long offset, int length) => null;

    /// <summary>
    /// Reads <paramref name="length"/> bytes at <paramref name="offset"/> into the first
    /// <paramref name="length"/> bytes of <paramref name="destination"/> using the storage layer's cached
    /// handle. Returns false when the range is invalid, the read is short/fails, or the implementation does
    /// not support a caller-provided buffer — callers then fall back to
    /// <see cref="ReadBytesRange(string, long, int)"/>. Added 2026-12-16 (U5/D1) so a whole-file snapshot can
    /// come from a pooled buffer instead of allocating the file per batch.
    /// </summary>
    bool ReadBytesRange(string path, long offset, int length, byte[] destination) => false;

    /// <summary>
    /// True when the file at <paramref name="path"/> stores per-record encrypted (ciphertext)
    /// payloads (it carries the encrypted-table magic header). Such a file keeps a constant record
    /// stride, so a raw range read stays usable as long as every payload is passed through
    /// <see cref="DecryptRecordPayload(byte[])"/> before it is interpreted. The default returns false
    /// (plaintext / legacy layouts).
    /// </summary>
    bool AreRecordsEncrypted(string path) => false;

    /// <summary>
    /// Decrypts a single per-record payload — the bytes that FOLLOW the 4-byte length prefix, i.e.
    /// <c>[nonce(12)][cipher][tag(16)]</c> — for callers that read a raw ciphertext span directly
    /// (the fixed-width contiguous fast paths) instead of going through the per-record read path.
    /// Returns the payload unchanged when record encryption is not enabled by the configuration, and
    /// <see langword="null"/> when it is corrupt or legacy. The default returns null (plaintext /
    /// mock storage), which makes the caller fall back to per-record reads.
    /// </summary>
    byte[]? DecryptRecordPayload(byte[] payload) => null;

    /// <summary>
    /// Range variant of <see cref="DecryptRecordPayload(byte[])"/>: decrypts one AEAD frame that already sits
    /// inside a larger caller-owned buffer (a whole-file snapshot, a contiguous range read) starting at
    /// <paramref name="offset"/> and <paramref name="length"/> bytes long, so no intermediate ciphertext copy is
    /// needed. The plaintext is still a fresh array — it is the caller's record — but the ciphertext copy that
    /// used to precede every AEAD open is gone (one allocation per record instead of two). The default returns
    /// <see langword="null"/> so implementations without it keep the copy-then-decrypt path.
    /// </summary>
    /// <param name="buffer">The buffer holding the AEAD frame.</param>
    /// <param name="offset">The frame's start offset inside <paramref name="buffer"/>.</param>
    /// <param name="length">The frame's length (including nonce and tag).</param>
    byte[]? DecryptRecordPayload(byte[] buffer, int offset, int length) => null;

    /// <summary>
    /// Destination-buffer variant of <see cref="DecryptRecordPayload(byte[] buffer, int offset, int length)"/>:
    /// opens the AEAD frame at <paramref name="offset"/> (starting at the frame's nonce, i.e. the bytes after
    /// the 4-byte length prefix) straight into <paramref name="destination"/>, so the caller can decrypt into
    /// the very record buffer it will patch and re-seal — one plaintext array per row instead of two, and no
    /// repack copy (CRUD parity plan phase 1, cut 2). <paramref name="destination"/> receives the plaintext at
    /// offset 0; the frame's plaintext length is <paramref name="length"/> minus the GCM overhead. Returns
    /// <see langword="false"/> when the frame is invalid, does not fit, fails authentication, or the
    /// implementation does not support a caller-supplied destination — callers keep the array overload as the
    /// fallback, so a mock or alternate storage stays correct.
    /// </summary>
    /// <param name="buffer">The buffer holding the AEAD frame.</param>
    /// <param name="offset">The frame's start offset inside <paramref name="buffer"/>.</param>
    /// <param name="length">The frame's length (including nonce and tag).</param>
    /// <param name="destination">The caller's record buffer that receives the plaintext.</param>
    bool TryDecryptRecordPayload(byte[] buffer, int offset, int length, byte[] destination) => false;

    /// <summary>
    /// Destination variant with a destination offset: decrypts the AEAD frame at <paramref name="offset"/>
    /// straight into <paramref name="destination"/> starting at <paramref name="destinationOffset"/>, so a
    /// batch repack can decrypt into the batch-wide plaintext range at each record's slot — no per-record
    /// plaintext array and no copy (the at-rest DELETE repack loop). The default decrypts through the range
    /// overload and copies into the offset slice, so a mock or alternate storage stays correct; the storage
    /// overrides it with a direct decrypt.
    /// </summary>
    /// <param name="buffer">The buffer holding the AEAD frame.</param>
    /// <param name="offset">The frame's start offset inside <paramref name="buffer"/> (the bytes after the 4-byte length prefix).</param>
    /// <param name="length">The frame's length (including nonce and tag).</param>
    /// <param name="destination">The batch-wide buffer that receives the plaintext.</param>
    /// <param name="destinationOffset">Where the plaintext starts inside <paramref name="destination"/>.</param>
    bool TryDecryptRecordPayload(byte[] buffer, int offset, int length, byte[] destination, int destinationOffset)
    {
        var plain = DecryptRecordPayload(buffer, offset, length);
        if (plain is null || destinationOffset < 0 || destinationOffset + plain.Length > destination.Length)
        {
            return false;
        }

        plain.CopyTo(destination, destinationOffset);
        return true;
    }

    /// <summary>
    /// Seals one in-place-overwrite payload for <paramref name="path"/> exactly as
    /// <see cref="OverwriteRecordAtSameLength"/> would before buffering or writing it (an encrypted frame when
    /// the file's records are encrypted, the payload itself otherwise), so a caller that seals rows on worker
    /// threads can hand the result to <see cref="TryBufferInPlaceOverwrites"/> — one storage lock for the whole
    /// batch instead of one per record (CRUD parity plan phase 1, cut 3). The default returns the payload
    /// unchanged and only pairs with a <see cref="TryBufferInPlaceOverwrites"/> that returns false, in which
    /// case the caller takes the per-row path.
    /// </summary>
    /// <param name="path">The table data file path.</param>
    /// <param name="payload">The plaintext record payload (same length as the stored plaintext).</param>
    byte[] SealInPlaceOverwritePayload(string path, byte[] payload) => payload;

    /// <summary>
    /// Span sibling of <see cref="SealInPlaceOverwritePayload(string, byte[])"/>: seals the payload from a
    /// batch-wide plaintext scratch straight into an owned ciphertext frame (spec 019 T019), so the encrypted
    /// contiguous UPDATE no longer creates one plaintext array per row. Always returns a fresh owned array
    /// (the buffered-overwrite path retains the reference). The default copies the span and delegates.
    /// </summary>
    /// <param name="path">The table data file path.</param>
    /// <param name="payload">The plaintext record payload (same length as the stored plaintext).</param>
    byte[] SealInPlaceOverwritePayload(string path, ReadOnlySpan<byte> payload) =>
        SealInPlaceOverwritePayload(path, payload.ToArray());

    /// <summary>
    /// Buffers a batch of same-length in-place overwrites — records already sealed by
    /// <see cref="SealInPlaceOverwritePayload"/> — under ONE lock acquisition: the base-length lookup and the
    /// per-file dictionary lookup that <see cref="OverwriteRecordAtSameLength"/> pays per record are resolved
    /// once for the batch (CRUD parity plan phase 1, cut 3: the measured appendLock hold tail). Returns false
    /// — with nothing buffered — when the storage is not in a transaction, when any offset falls outside the
    /// file's flushed boundary (the per-row rule), or when the implementation does not support a batch; the
    /// caller then falls back to the per-row calls.
    /// </summary>
    /// <param name="path">The table data file path.</param>
    /// <param name="offsets">The physical file offsets of the records' 4-byte length prefixes.</param>
    /// <param name="sealedRecords">The sealed record payloads, aligned with <paramref name="offsets"/>.</param>
    bool TryBufferInPlaceOverwrites(string path, long[] offsets, byte[][] sealedRecords) => false;

    /// <summary>
    /// Drops (and closes) any cached file handles for <paramref name="path"/>. Callers MUST invoke this
    /// after a whole-file replacement — write a temp file, then move it over the target — because a
    /// cached handle keeps reading the REPLACED file: both the record bytes and the per-record format
    /// verdict would be stale, the latter surfacing as ciphertext being read as plaintext (this broke
    /// the fixed-width layout migration and the arena compaction). The default is a no-op
    /// (mock/alternative storages hold no handles).
    /// </summary>
    void InvalidateFileHandles(string path) { }

    /// <summary>
    /// Marks the record whose 4-byte length prefix sits at <paramref name="offset"/> as deleted by
    /// replacing the prefix with the NEGATIVE slot size (4-byte prefix + payload). Every record
    /// enumerator treats a negative prefix as a deleted record and skips |value| bytes, so the
    /// delete survives a reopen without rewriting the file. The default returns false (unsupported
    /// layout / mock storage).
    /// </summary>
    bool TombstoneRecord(string path, long offset) => false;

    /// <summary>
    /// Registers a record position to be tombstoned when the CURRENT transaction commits. Deletes
    /// issued inside a transaction must not write the marker at delete time (it would survive a
    /// rollback that restores the row), so callers buffer the physical offset here and the storage
    /// layer applies the in-place marker once the owning transaction commits — durable in O(delete)
    /// without the flush-time full-file rewrite. On rollback the buffered offsets are discarded.
    /// The default is a no-op (unsupported layout / mock storage).
    /// </summary>
    void BufferTombstoneForCommit(string path, long offset) { }

    /// <summary>
    /// Whether the record at <paramref name="offset"/> in <paramref name="path"/> is waiting for its commit-time
    /// tombstone: it was deleted inside the open transaction and the negative-prefix marker is applied at commit. A read
    /// still returns the old bytes until then, so a writer checking for a duplicate key must treat such a position as
    /// gone — a DELETE followed by an insert of the same key in one transaction is not a conflict. The default is
    /// <see langword="false"/> (no buffered tombstones / mock storage).
    /// </summary>
    /// <param name="path">The data file path.</param>
    /// <param name="offset">The physical offset of the record's 4-byte length prefix.</param>
    /// <returns><see langword="true"/> when a commit-time tombstone is buffered for that offset.</returns>
    bool IsTombstonePending(string path, long offset) => false;

    /// <summary>
    /// Batch sibling of <see cref="BufferTombstoneForCommit(string, long)"/> for a set of records that all
    /// have the <b>same</b> slot size — 4-byte length prefix + <paramref name="slotSize"/> payload bytes — and
    /// whose length prefixes the caller has already verified. The commit then knows every marker's value
    /// (<c>-slotSize</c>) and can write the touched storage pages instead of reading the whole data file back
    /// to resolve each record's current length (the contiguous fixed-width DELETE fast path validates every
    /// prefix before it buffers the batch). The default applies the per-offset overload, so storages without
    /// the batched form stay correct.
    /// </summary>
    /// <param name="path">The data file path.</param>
    /// <param name="offsets">The physical offsets of the records' 4-byte length prefixes.</param>
    /// <param name="slotSize">The verified stored payload length (prefix excluded).</param>
    void BufferTombstonesForCommit(string path, long[] offsets, int slotSize)
    {
        for (int i = 0; i < offsets.Length; i++)
        {
            BufferTombstoneForCommit(path, offsets[i]);
        }
    }

    /// <summary>
    /// Bulk <see cref="TombstoneRecord"/>: marks every listed record offset as deleted. The default
    /// implementation applies <see cref="TombstoneRecord"/> per offset (for alternative/mock
    /// <see cref="IStorage"/> implementations); the real storage backend batches the in-place
    /// marker writes and de-duplicates page-cache evictions per page.
    /// </summary>
    void TombstoneRecords(string path, long[] offsets)
    {
        if (offsets is null)
        {
            return;
        }

        foreach (var offset in offsets)
        {
            TombstoneRecord(path, offset);
        }
    }

    /// <summary>
    /// Enumerates every record in a table data file, yielding the literal file offset of the
    /// 4-byte length prefix (the offset returned by <see cref="AppendBytes"/>) together with the
    /// decrypted (or plaintext) record payload. Format-agnostic: transparently handles both legacy
    /// plaintext files and per-record AES-256-GCM encrypted files (those carrying the magic header
    /// <c>SharpCoreDB.Constants.PersistenceConstants.EncryptedTableMagic</c>).
    /// Used by full-table scans, primary-key index rebuilds and compaction so B-tree positions
    /// always match point-lookup offsets. Default implementation parses plaintext only for
    /// compatibility with alternative <see cref="IStorage"/> implementations.
    /// </summary>
    /// <param name="path">The table data file path.</param>
    /// <returns>Sequence of (recordOffset, recordData) tuples in file order.</returns>
    IEnumerable<(long RecordOffset, byte[] Data)> ReadAllRecords(string path)
    {
        if (!File.Exists(path))
        {
            yield break;
        }

        var data = ReadBytes(path, noEncrypt: true);
        if (data is null || data.Length == 0)
        {
            yield break;
        }

        const int MaxRecordSizeLocal = 1_000_000_000;
        long position = 0;
        while (position + 4 <= data.Length)
        {
            int length = BitConverter.ToInt32(data, (int)position);
            if (length == 0)
            {
                // Valid zero-length record (e.g. an overflow-arena block for an empty TEXT/BLOB
                // value). Yield an empty payload and keep scanning so later records/blocks are
                // not silently dropped on reload.
                yield return (position, []);
                position += 4;
                continue;
            }

            if (length < 0 || length > MaxRecordSizeLocal || position + 4 + length > data.Length)
            {
                yield break;
            }

            var record = new byte[length];
            Array.Copy(data, position + 4, record, 0, length);
            yield return (position, record);
            position += 4 + length;
        }
    }
}