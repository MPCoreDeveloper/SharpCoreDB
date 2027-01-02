// <copyright file="Storage.ReadWrite.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Unicode;
using System.Runtime.CompilerServices;

/// <summary>
/// Storage implementation - Read/Write partial class.
/// Handles basic file read and write operations with encryption support.
/// </summary>
public partial class Storage
{
    /// <inheritdoc />
    public void Write(string path, string data)
    {
        path = Path.GetFullPath(path);
        var plain = Encoding.UTF8.GetBytes(data);
        
        // ✅ CRITICAL FIX: Check if in transaction - if so, buffer the write!
        // The buffer stores the *plaintext*: TransactionBuffer.Flush writes every pending write through
        // WriteBytes below, which is the single place a buffered file is encoded. Encrypting here first put
        // ciphertext into the buffer, and the commit encrypted it a second time — a whole-file write inside a
        // transaction (meta.dat, the users store) then decrypted once to ciphertext, so the next open failed
        // with "Failed to parse database metadata JSON".
        if (IsInTransaction)
        {
            InvalidateReadEncryption(path);
            InvalidateRecordReadCache(path);
            this.transactionBuffer.BufferWrite(path, plain);
            return;
        }
        
        // Normal write (not in transaction). Issue #1289: replace the file atomically — File.WriteAllBytes
        // truncates the destination first, so a process kill between the truncate and the write left
        // meta.dat at 0 bytes and the database unopenable. Drop cached handles before the rename so the
        // replacement can replace the file on Windows, and again afterwards for any handle opened during it.
        InvalidateFileHandles(path);
        if (this.noEncryption)
        {
            AtomicFile.WriteAllBytes(path, plain);
        }
        else
        {
            var encrypted = this.crypto.Encrypt(this.key, plain);
            AtomicFile.WriteAllBytes(path, encrypted);
        }

        InvalidateReadEncryption(path);
        InvalidateFileHandles(path);
    }

    /// <inheritdoc />
    public string? Read(string path)
    {
        path = Path.GetFullPath(path);

        byte[] data;
        try
        {
            // Shared read access: an atomic replace of the file must not be blocked by this brief read.
            data = SharedFileRead.ReadAllBytes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            // A directory, or a file this process may not read. The File.Exists probe this replaced answered "not
            // there" for both, and callers already treat that as a missing file — and it cost a filesystem oracle,
            // i.e. an existence test on whatever path the caller supplied.
            return null;
        }

        try
        {
            if (this.noEncryption)
            {
                return Encoding.UTF8.GetString(data);
            }

            var plain = this.crypto.Decrypt(this.key, data);
            if (Utf8.IsValid(plain))
            {
                return Encoding.UTF8.GetString(plain);
            }

            // A whole-file write buffered inside a storage transaction was encrypted before it was buffered and
            // again when the commit drained the buffer (2.3.12 and earlier), so this file decrypts once to
            // ciphertext. One more pass recovers it; the plaintext then has to be valid UTF-8, which is what every
            // text blob written here is, so a second layer is accepted only when it really is one. The repaired
            // bytes are written back so the next open needs no repair at all.
            if (TryRecoverDoubleEncrypted(plain) is { } recovered)
            {
                RewriteRecovered(path, recovered);
                return Encoding.UTF8.GetString(recovered);
            }

            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Decrypts <paramref name="onceDecrypted"/> a second time, returning the plaintext only when it is valid
    /// UTF-8 — the shape a text blob has, and the signature of a file that was encrypted twice.
    /// </summary>
    /// <param name="onceDecrypted">Bytes that came out of one decrypt pass and are not valid UTF-8.</param>
    /// <returns>The recovered plaintext, or <see langword="null"/> when there is no second layer.</returns>
    private byte[]? TryRecoverDoubleEncrypted(byte[] onceDecrypted)
    {
        try
        {
            var recovered = this.crypto.Decrypt(this.key, onceDecrypted);
            return Utf8.IsValid(recovered) ? recovered : null;
        }
        catch
        {
            // Not a second layer: a wrong key, a torn write or genuine binary content. The caller keeps the
            // single-decrypt result, exactly as before.
            return null;
        }
    }

    /// <summary>
    /// Writes the recovered plaintext back with a single encryption, so the repair happens once.
    /// </summary>
    /// <param name="path">Path of the file that was just read.</param>
    /// <param name="recovered">Recovered plaintext.</param>
    private void RewriteRecovered(string path, byte[] recovered)
    {
        // Never write while a transaction is open: the repair would land outside the buffer the commit owns.
        if (IsInTransaction)
        {
            return;
        }

        try
        {
            AtomicFile.WriteAllBytes(path, this.crypto.Encrypt(this.key, recovered));
            InvalidateReadEncryption(path);
        }
        catch
        {
            // Read-only media (or a file another process holds): the caller still gets the recovered content.
        }
    }

    /// <inheritdoc />
    public byte[]? ReadBytes(string path)
    {
        return ReadBytes(path, false);
    }

    /// <inheritdoc />
    public byte[]? ReadBytes(string path, bool noEncrypt)
    {
        byte[] fileData;
        // B7: open with FileShare.ReadWrite so the cached write handle (in-place overwrites) can
        // coexist with full-file reads. File.ReadAllBytes defaults to FileShare.Read, which fails
        // while a write handle is open.
        //
        // The open is also what decides whether the file is there. A File.Exists probe first (what this used to do)
        // is a filesystem oracle — it answers an existence question about any path the caller supplies — and it
        // races a writer that creates or removes the file between the probe and the open.
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fileData = new byte[fs.Length];
            fs.ReadExactly(fileData);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            // A directory, or a file this process may not read: the probe answered "not there" for both.
            return null;
        }

        var effectiveNoEncrypt = noEncrypt || this.noEncryption;
        if (effectiveNoEncrypt)
        {
            return fileData;
        }

        // ✅ Known Issue 1 FIX (opt-in): table data files carrying the encrypted per-record magic
        // header store each record as AES-256-GCM ciphertext. Decrypt every record and rejoin
        // them into a plaintext length-prefixed buffer so existing full-table scan/compaction
        // parsers work unchanged. This is gated on UseRecordEncryption (config flag) — when the
        // flag is off, behavior is byte-for-byte identical to the original engine.
        if (FileHasEncryptedHeader(path))
        {
            return DecryptTableFileToPlaintext(path) ?? fileData;
        }

        // Legacy single-blob whole-file encryption (meta.dat, .salt, etc.). The verdict is memoised:
        // probing by "decrypt and catch" costs a full-size allocation plus an exception, and for a
        // plaintext file that used to be the price of every single read.
        if (!ShouldAttemptLegacyDecrypt(path))
        {
            return fileData;
        }

        try
        {
            byte[] plain = this.crypto.Decrypt(this.key, fileData);
            RememberLegacyEncryption(path, encrypted: true);
            return plain;
        }
        catch
        {
            // Legacy plaintext file (no header, not encrypted) — return raw bytes, and remember the
            // answer so the next read does not pay for the probe again.
            RememberLegacyEncryption(path, encrypted: false);
            return fileData;
        }
    }

    /// <summary>
    /// Decrypts every record in an encrypted per-record table file (magic header present)
    /// and rejoins them into a plaintext length-prefixed buffer. Returns null if the file
    /// doesn't exist or no complete records could be read.
    /// </summary>
    private byte[]? DecryptTableFileToPlaintext(string path) => DecryptTableFileToPlaintext(path, out _);

    /// <summary>
    /// Same as <see cref="DecryptTableFileToPlaintext(string)"/>, additionally reporting the PHYSICAL
    /// file offset of each record in the rejoined buffer (index i = the i-th record in walk order).
    /// Scan callers need that map because the rejoined buffer's offsets are not the file's, while the
    /// PK index stores physical offsets.
    /// </summary>
    private byte[]? DecryptTableFileToPlaintext(string path, out long[]? physicalOffsets)
    {
        physicalOffsets = null;

        var records = ReadAllRecords(path)?.ToList();
        if (records is null || records.Count == 0)
        {
            return null;
        }

        var offsets = new long[records.Count];
        using var ms = new MemoryStream();
        Span<byte> lengthBuffer = stackalloc byte[4];
        for (int i = 0; i < records.Count; i++)
        {
            offsets[i] = records[i].RecordOffset;
            BinaryPrimitives.WriteInt32LittleEndian(lengthBuffer, records[i].Data.Length);
            ms.Write(lengthBuffer);
            ms.Write(records[i].Data);
        }

        physicalOffsets = offsets;
        return ms.ToArray();
    }

    /// <inheritdoc />
    public byte[]? ReadBytesWithRecordOffsets(string path, bool noEncrypt, out long[]? physicalOffsets)
    {
        physicalOffsets = null;

        // ✅ Buffered append mode: this path materialises the WHOLE file and hands out disk offsets
        // (row-resolution fast paths slice it directly), so every pending buffered row must be on disk
        // first. Only outside a transaction — inside one the buffer belongs to the transaction and
        // flushing it here would make rollback impossible (callers use FlushTransactionBuffer for that).
        if (!IsInTransaction && HasBufferedAppends(path))
        {
            FlushPendingAppends();
        }

        // No existence probe here: the plaintext branch answers through ReadBytes (which opens the file and reports a
        // missing one), and FileHasEncryptedHeader answers "no" for a file that is not there. A probe would be the
        // filesystem oracle the other read paths just lost.
        if (noEncrypt || this.noEncryption || !FileHasEncryptedHeader(path))
        {
            // Issue #975 (E.12): inside a transaction the scan must see this transaction's own DELETE and UPDATE.
            // Both are buffered (a commit-time tombstone, a sealed in-place overwrite) while the file still holds the
            // old record, so the raw file read answered the old value. Re-pack the record walk with those buffers
            // applied; the walk reports the PHYSICAL offset of every record, which is what the primary-key index
            // holds and the scan's stale-row check compares against. Without buffered changes the raw read stays
            // the fast path.
            if (HasBufferedTransactionRecords(path))
            {
                return DecryptTableFileToPlaintext(path, out physicalOffsets);
            }

            return ReadBytes(path, noEncrypt);
        }

        return DecryptTableFileToPlaintext(path, out physicalOffsets);
    }

    /// <inheritdoc />
    public void WriteBytes(string path, byte[] data)
    {
        // ✅ CRITICAL FIX: Check if in transaction - if so, buffer the write!
        // Buffered bytes stay plaintext on purpose: the commit drains them back through this method with
        // the transaction closed, so the file is encoded exactly once. Encoding before buffering made the
        // commit encode a second time (see the note in Write(string, string)).
        if (IsInTransaction)
        {
            InvalidateReadEncryption(path);
            InvalidateRecordReadCache(path);
            this.transactionBuffer.BufferWrite(path, data);
            return;
        }
        
        // Normal write (not in transaction). Issue #1289: whole-file replacement must be atomic, like
        // Write(string, string) — this path drains buffered transaction writes (meta.dat, users.json,
        // vector artifacts) and used to truncate the destination before writing.
        InvalidateFileHandles(path);
        if (this.noEncryption)
        {
            AtomicFile.WriteAllBytes(path, data);
        }
        else
        {
            var encrypted = this.crypto.Encrypt(this.key, data);
            AtomicFile.WriteAllBytes(path, encrypted);
        }
        
        // The file behind this path was replaced: drop cached handles and pages, and re-decide what the
        // file is on the next read.
        InvalidateReadEncryption(path);
        InvalidateFileHandles(path);
        if (this.pageCache != null)
        {
            this.pageCache.Clear(flushDirty: false);
        }
    }

    /// <inheritdoc />
    public string? ReadMemoryMapped(string path)
    {
        byte[]? pooledBuffer = null;
        try
        {
            using var mmf = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(path, FileMode.Open);
            using var accessor = mmf.CreateViewAccessor();
            var length = accessor.Capacity;
            
            pooledBuffer = this.bufferPool.Rent((int)length);
            accessor.ReadArray(0, pooledBuffer, 0, (int)length);
            
            ReadOnlySpan<byte> dataSpan = pooledBuffer.AsSpan(0, (int)length);
            
            if (this.noEncryption)
            {
                return Encoding.UTF8.GetString(dataSpan);
            }
            else
            {
                var dataArray = dataSpan.ToArray();
                var plain = this.crypto.Decrypt(this.key, dataArray);
                return Encoding.UTF8.GetString(plain);
            }
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            // A directory, or a file this process may not read: the File.Exists probe this replaced answered
            // "not there" for both.
            return null;
        }
        finally
        {
            if (pooledBuffer != null)
            {
                this.bufferPool.Return(pooledBuffer, clearArray: true);
            }
        }
    }
}
