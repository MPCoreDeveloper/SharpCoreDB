// <copyright file="TransactionUndoLog.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Microsoft.Win32.SafeHandles;
using SharpCoreDB.Services;
using SharpCoreDB.Storage.Scdb;

/// <summary>
/// The single-file transaction's undo log (issue #930): the pages a transaction overwrites, written <em>before</em>
/// the transaction's own bytes reach the file, so an open after a killed process puts every touched page back the way
/// it was when the transaction began.
/// <para>
/// 2.3.20 copied the whole file to <c>&lt;db&gt;.scdb.txn.bak</c> at <c>BeginTransaction</c>, which lost data twice:
/// an image the kill interrupted sat under its final name and the next open copied that fragment over the good file,
/// and every transaction paid for a copy of the entire database whatever it changed. This log writes one entry per
/// changed page (a page the write leaves identical — the table block a one-row INSERT rewrites around the row — is
/// not logged at all), so a transaction costs the pages it actually changes.
/// </para>
/// <para>
/// Format: a 28-byte header (<c>SCDB-TXN-UNDO-1\n</c>, the file's length before the transaction, the page size) and
/// then, per page, <c>[offset:8][length:4][bytes][crc32:4]</c>. The file is append-only and each entry is flushed to
/// the OS before the write it protects, so a kill can only leave the last entry short — and that entry describes a
/// write that never happened. A header that never completed means no transaction write happened at all. A power loss
/// is outside what this log promises: it covers a process kill, exactly like the image it replaces.
/// </para>
/// </summary>
internal sealed class TransactionUndoLog : IDisposable
{
    /// <summary>Suffix of the log, kept from the image it replaces so the files on disk stay recognisable.</summary>
    internal const string Suffix = ".txn.bak";

    /// <summary>
    /// Suffix of the copy a 2.3.20 image restore keeps of the database it replaces (issue #930 follow-up): the image is
    /// moved into place only after the database has been renamed aside, so a wrong restore costs one rename and never
    /// the data. The copy is removed again once the restored file has been verified block by block.
    /// </summary>
    internal const string RestoreBackupSuffix = ".before-restore";

    /// <summary>Identifies a page log. A file without it is a 2.3.20 whole-file image (see <see cref="Recover"/>).</summary>
    private static readonly byte[] Magic = "SCDB-TXN-UNDO-1\n"u8.ToArray();

    private const int OriginalLengthOffset = 16;
    private const int PageSizeOffset = 24;
    private const int HeaderLength = 28;
    private const int EntryHeaderLength = 12;
    private const int EntryFooterLength = 4;

    private readonly FileStream _stream;
    private readonly HashSet<long> _capturedPages = [];
    private readonly MemoryStream _pending = new();
    private int _pageSize;
    private bool _capturing;
    private bool _disposed;

    private TransactionUndoLog(FileStream stream)
    {
        _stream = stream;
    }

    /// <summary>The database file's length when the transaction began; a restore truncates back to it.</summary>
    internal long OriginalLength { get; private set; }

    /// <summary>How many pages the transaction changed so far — the log's whole footprint.</summary>
    internal int CapturedPageCount => _capturedPages.Count;

    /// <summary>True when the file holds nothing: the transaction committed or rolled back and left no undo work.</summary>
    internal bool IsEmpty => _stream.Length == 0;

    /// <summary>True while new writes are being recorded as pre-images.</summary>
    internal bool IsCapturing => _capturing;

    /// <summary>
    /// Opens the undo log for the database and starts the first transaction's log in it (issue #930, follow-up): the
    /// file is opened <b>once</b> per database handle and reused by every transaction, which is truncated to its header
    /// at <see cref="Begin"/> and to nothing at <see cref="Clear"/>. A create and a delete per transaction was the
    /// fixed cost the reporter's 6 MB measurement was paying (file-system and anti-virus work, not data).
    /// </summary>
    /// <param name="databasePath">The database file the transaction belongs to (without suffix).</param>
    /// <param name="originalLength">The database file's length now.</param>
    /// <param name="pageSize">The database's page size.</param>
    /// <returns>The open log.</returns>
    internal static TransactionUndoLog Open(string databasePath, long originalLength, int pageSize)
    {
        var stream = new FileStream(
            databasePath + Suffix,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.Read,
            bufferSize: 0);

        try
        {
            var log = new TransactionUndoLog(stream);
            log.Begin(originalLength, pageSize);
            return log;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Starts a transaction's log in the open file: the file is truncated to its header and the header is handed to the
    /// OS before the transaction can write anything.
    /// </summary>
    /// <param name="originalLength">The database file's length now.</param>
    /// <param name="pageSize">The database's page size.</param>
    internal void Begin(long originalLength, int pageSize)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        OriginalLength = originalLength;
        _pageSize = pageSize;
        _capturedPages.Clear();
        _pending.SetLength(0);

        _stream.SetLength(0);
        Span<byte> header = stackalloc byte[HeaderLength];
        Magic.CopyTo(header);
        BinaryPrimitives.WriteInt64LittleEndian(header[OriginalLengthOffset..], originalLength);
        BinaryPrimitives.WriteInt32LittleEndian(header[PageSizeOffset..], pageSize);
        _stream.Write(header);
        _stream.Flush();   // into the OS page cache: a kill from here on keeps a header that names the file's length
        _capturing = true;
    }

    /// <summary>
    /// Ends the transaction's log: the transaction committed (its data is flushed) or was fully rolled back (the file
    /// matches the restored state), so nothing in the log is undo work any more — it is truncated to nothing and kept
    /// open for the next transaction. A kill before this line leaves the entries, and the next open restores them.
    /// </summary>
    internal void Clear()
    {
        _capturing = false;
        _capturedPages.Clear();
        _pending.SetLength(0);
        if (_disposed)
        {
            return;
        }

        try
        {
            _stream.SetLength(0);
        }
        catch (IOException)
        {
            // A handle that is already gone leaves the entries on disk: the next open restores them, never loses data.
        }
    }

    /// <summary>Stops logging the pre-images — the transaction rolled back; the entries stay until <see cref="Clear"/>.</summary>
    internal void StopCapture() => _capturing = false;

    /// <summary>
    /// Records the pre-image of every page <paramref name="incoming"/> changes, for a write of
    /// <paramref name="incoming"/> at <paramref name="position"/>. Call it while holding the write-batch lock, right
    /// before the bytes are written: the pre-image has to be the file as it is at that moment.
    /// <para>
    /// A page is logged once per transaction (the first pre-image is the one a reopen needs) and only when the write
    /// changes it, so rewriting a block the transaction barely touched costs the changed pages and nothing else.
    /// </para>
    /// </summary>
    /// <param name="handle">The database file, read through its handle (the stream is unbuffered).</param>
    /// <param name="fileLength">The database file's current length.</param>
    /// <param name="position">Where the write starts.</param>
    /// <param name="incoming">The bytes about to be written.</param>
    internal void CaptureRange(SafeFileHandle handle, long fileLength, long position, ReadOnlySpan<byte> incoming)
    {
        if (incoming.Length == 0 || !_capturing || _disposed)
        {
            return;
        }

        long firstPage = position / _pageSize * _pageSize;
        long end = position + incoming.Length;
        long lastPage = (end - 1) / _pageSize * _pageSize;

        // One read for the whole range instead of one per page: a full-block write covers a thousand pages.
        long readEnd = Math.Min(lastPage + _pageSize, fileLength);
        int readLength = (int)Math.Clamp(readEnd - firstPage, 0, int.MaxValue);
        byte[]? before = readLength > 0 ? ArrayPool<byte>.Shared.Rent(readLength) : null;

        try
        {
            int read = before is null ? 0 : ReadFully(handle, before.AsSpan(0, readLength), firstPage);

            for (long page = firstPage; page <= lastPage; page += _pageSize)
            {
                if (_capturedPages.Contains(page))
                {
                    continue;
                }

                int pageStartInBuffer = (int)(page - firstPage);
                int existing = before is null ? 0 : Math.Clamp(read - pageStartInBuffer, 0, _pageSize);

                long writtenStart = Math.Max(position, page);
                int inPageStart = (int)(writtenStart - page);
                int inPageEnd = (int)(Math.Min(end, page + _pageSize) - page);
                ReadOnlySpan<byte> written = incoming.Slice((int)(writtenStart - position), inPageEnd - inPageStart);

                // A page the write leaves byte-for-byte as it is needs no entry: a reopen would read what is already
                // there. This is the case that matters — a one-row INSERT rewrites the whole table block around the
                // row, and only the pages that actually moved are logged.
                if (existing >= inPageEnd
                    && before.AsSpan(pageStartInBuffer + inPageStart, inPageEnd - inPageStart).SequenceEqual(written))
                {
                    continue;
                }

                AppendEntry(page, before is null
                    ? ReadOnlySpan<byte>.Empty
                    : before.AsSpan(pageStartInBuffer, existing));
                _capturedPages.Add(page);
            }

            FlushPendingEntries();   // the entries reach the OS before the caller writes the pages they protect
        }
        finally
        {
            if (before is not null)
            {
                ArrayPool<byte>.Shared.Return(before);
            }
        }
    }

    /// <summary>
    /// Applies the log a killed process left behind and removes it (issue #930). Runs on open before the header,
    /// registry or free-space map is read, so every page a transaction touched comes back as one.
    /// </summary>
    /// <param name="databasePath">The database file being opened (without suffix).</param>
    /// <param name="isReadOnly">Whether the open is read-only — it cannot restore, and says so.</param>
    internal static void Recover(string databasePath, bool isReadOnly)
    {
        // Every path this method touches is recomposed from its own directory and file name first — the sanitizer the
        // journal and the registry probe use too — so the path a caller hands in names a file inside its own directory
        // and nowhere else (SonarCloud S2083).
        var databaseFile = Recompose(databasePath);
        var logPath = databaseFile + Suffix;
        if (!DatabaseFileLock.LockFileExists(logPath))
        {
            return;
        }

        if (IsEmptyLog(logPath))
        {
            // The log exists but holds nothing: the transaction that opened it committed or rolled back (the file is
            // truncated at that point and reused by the next transaction, so a kill between the truncate and the close
            // leaves an empty file). Nothing to undo — the file only has to go.
            if (!isReadOnly)
            {
                File.Delete(Recompose(logPath));
            }

            return;
        }

        if (isReadOnly)
        {
            throw new InvalidOperationException(
                $"The single-file database '{databaseFile}' carries an unfinished transaction log " +
                $"('{Path.GetFileName(logPath)}'): a transaction was open when its process ended. Open the database " +
                "read-write once so the uncommitted transaction can be undone; a read-only open cannot restore it.");
        }

        if (IsLegacyWholeFileImage(logPath))
        {
            if (!HasValidHeader(logPath))
            {
                // Not even a database header: a copy killed inside its first block. It cannot be a database, so the
                // database it sits beside is left alone and the fragment is removed.
                File.Delete(Recompose(logPath));
                return;
            }

            // A database header is the start of the proof, not the proof: the provider verifies every block after the
            // restore and puts the database back when the image turns out to be a prefix of one (issue #930 follow-up).
            RestoreLegacyImage(databaseFile, logPath);
            return;
        }

        ApplyPageLog(databaseFile, logPath);
        File.Delete(Recompose(logPath));
    }

    /// <summary>
    /// The path of the copy a legacy-image restore keeps of the database it replaced.
    /// </summary>
    /// <param name="databasePath">The database file (without suffix).</param>
    /// <returns>The backup path.</returns>
    internal static string RestoreBackupPath(string databasePath) => Recompose(databasePath) + RestoreBackupSuffix;

    /// <summary>
    /// Puts a 2.3.20 whole-file image in place of the database (issue #930 follow-up). The database is <b>renamed
    /// aside</b> first, never overwritten: the provider then verifies the restored file block by block
    /// (<c>IsRestoredLegacyImageComplete</c>) and keeps or drops the copy on that verdict, so an image that is only a
    /// fragment costs one rename instead of the database. The image's header alone proves nothing — a copy that was
    /// killed half way has a valid header as soon as its first block was written.
    /// </summary>
    /// <param name="databaseFile">The recomposed database path.</param>
    /// <param name="logPath">The image beside it.</param>
    private static void RestoreLegacyImage(string databaseFile, string logPath)
    {
        var backup = databaseFile + RestoreBackupSuffix;
        var hasDatabase = DatabaseFileLock.LockFileExists(databaseFile);
        if (hasDatabase)
        {
            File.Move(databaseFile, backup, overwrite: true);
        }

        try
        {
            File.Move(Recompose(logPath), databaseFile);
        }
        catch
        {
            if (hasDatabase)
            {
                File.Move(backup, databaseFile, overwrite: true);   // the database goes back exactly as it was
            }

            throw;
        }
    }

    /// <summary>
    /// Undoes a legacy-image restore the provider rejected: the fragment is removed and the copy that was renamed
    /// aside is put back in its place (issue #930 follow-up).
    /// </summary>
    /// <param name="databasePath">The database file (without suffix).</param>
    /// <returns><see langword="true"/> when an original database was put back.</returns>
    internal static bool RollBackLegacyRestore(string databasePath)
    {
        var databaseFile = Recompose(databasePath);
        var backup = databaseFile + RestoreBackupSuffix;
        if (!DatabaseFileLock.LockFileExists(backup))
        {
            return false;   // the image was the only copy: there is nothing better to put back
        }

        if (DatabaseFileLock.LockFileExists(databaseFile))
        {
            File.Delete(Recompose(databaseFile));
        }

        File.Move(backup, databaseFile, overwrite: true);
        return true;
    }

    /// <summary>
    /// Rebuilds a path from its own directory and file name, the recomposition the SonarCloud path rules honour: a
    /// name cannot climb out of the directory it came from (no <c>..</c>, no second directory part).
    /// </summary>
    /// <param name="path">The path to recompose.</param>
    /// <returns>The same file, named through <see cref="Path.GetFileName(string)"/>.</returns>
    private static string Recompose(string path)
    {
        var full = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(full);
        return parent is null ? Path.GetFileName(full) : Path.Combine(parent, Path.GetFileName(full));
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _stream.Dispose();
        }
        catch (IOException)
        {
            // A closed handle is all the discard needs; the file is removed by the caller.
        }
    }

    /// <summary>Stages one page entry; <see cref="FlushPendingEntries"/> hands it to the OS before the write lands.</summary>
    /// <param name="pageOffset">The page's file offset.</param>
    /// <param name="before">The page's bytes before the write — possibly shorter than a page at the file's old end.</param>
    private void AppendEntry(long pageOffset, ReadOnlySpan<byte> before)
    {
        Span<byte> header = stackalloc byte[EntryHeaderLength];
        BinaryPrimitives.WriteInt64LittleEndian(header, pageOffset);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], before.Length);
        _pending.Write(header);
        if (!before.IsEmpty)
        {
            _pending.Write(before);
        }

        Span<byte> footer = stackalloc byte[EntryFooterLength];
        BinaryPrimitives.WriteUInt32LittleEndian(footer, EntryChecksum(pageOffset, before));
        _pending.Write(footer);
    }

    /// <summary>
    /// Writes the entries one <see cref="CaptureRange"/> call staged in one go and hands them to the OS before the
    /// caller's write lands. One write and one flush per range instead of three writes and a flush per page — the
    /// sixteen pages a one-row transaction moves cost two syscalls rather than sixty-four.
    /// </summary>
    private void FlushPendingEntries()
    {
        if (_pending.Length == 0)
        {
            return;
        }

        _stream.Write(_pending.GetBuffer(), 0, (int)_pending.Length);
        _pending.SetLength(0);
        _stream.Flush();   // into the OS page cache: a kill keeps it, the write it protects has not happened yet
    }

    /// <summary>Replays a page log onto the database file, newest entry first, then truncates to the old length.</summary>
    /// <param name="databasePath">The database file to restore.</param>
    /// <param name="logPath">The log to read.</param>
    private static void ApplyPageLog(string databasePath, string logPath)
    {
        using var log = new FileStream(Recompose(logPath), FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0);

        Span<byte> header = stackalloc byte[HeaderLength];
        if (!TryReadExactly(log, header) || !header[..OriginalLengthOffset].SequenceEqual(Magic))
        {
            // The header never completed, so the transaction never wrote: Create hands it to the OS before
            // BeginTransaction returns, and every write is preceded by its own entry. There is nothing to undo.
            return;
        }

        long originalLength = BinaryPrimitives.ReadInt64LittleEndian(header[OriginalLengthOffset..]);
        int pageSize = BinaryPrimitives.ReadInt32LittleEndian(header[PageSizeOffset..]);
        if (originalLength < 0 || pageSize <= 0)
        {
            return;
        }

        var entries = ReadEntries(log, pageSize);

        using var database = new FileStream(
            Recompose(databasePath),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 0,
            FileOptions.RandomAccess);

        for (int i = entries.Count - 1; i >= 0; i--)
        {
            var (offset, bytes) = entries[i];
            if (bytes.Length > 0)
            {
                RandomAccess.Write(database.SafeFileHandle, bytes, offset);
            }
        }

        // Pages a transaction appended past the old end are cut off here; the entries above put back what was there.
        database.SetLength(originalLength);
        database.Flush(flushToDisk: true);
    }

    /// <summary>Reads every complete entry; a short or failing entry ends the log (it describes a write that never ran).</summary>
    /// <param name="log">The open log, positioned at the first entry.</param>
    /// <param name="pageSize">The page size the header names.</param>
    /// <returns>The entries in the order they were written.</returns>
    private static List<(long Offset, byte[] Bytes)> ReadEntries(FileStream log, int pageSize)
    {
        var entries = new List<(long Offset, byte[] Bytes)>();
        Span<byte> entryHeader = stackalloc byte[EntryHeaderLength];
        Span<byte> footer = stackalloc byte[EntryFooterLength];

        while (TryReadExactly(log, entryHeader))
        {
            long offset = BinaryPrimitives.ReadInt64LittleEndian(entryHeader);
            int length = BinaryPrimitives.ReadInt32LittleEndian(entryHeader[8..]);
            if (offset < 0 || offset % pageSize != 0 || length < 0 || length > pageSize)
            {
                break;
            }

            byte[] bytes = length == 0 ? [] : new byte[length];
            if (length > 0 && !TryReadExactly(log, bytes))
            {
                break;
            }

            if (!TryReadExactly(log, footer)
                || BinaryPrimitives.ReadUInt32LittleEndian(footer) != EntryChecksum(offset, bytes))
            {
                break;
            }

            entries.Add((offset, bytes));
        }

        return entries;
    }

    /// <summary>Checksum of one entry: the page's CRC32 folded with the offset it was written at.</summary>
    /// <param name="pageOffset">The page's file offset.</param>
    /// <param name="bytes">The page's pre-image bytes.</param>
    /// <returns>The checksum.</returns>
    private static uint EntryChecksum(long pageOffset, ReadOnlySpan<byte> bytes) =>
        Crc32.Compute(bytes) ^ (uint)pageOffset ^ (uint)((ulong)pageOffset >> 32);

    /// <summary>True when the file is a 2.3.20 whole-file image rather than a page log.</summary>
    /// <param name="logPath">The file beside the database.</param>
    /// <returns><see langword="true"/> for a whole-file image.</returns>
    private static bool IsLegacyWholeFileImage(string logPath)
    {
        try
        {
            using var image = new FileStream(Recompose(logPath), FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0);
            Span<byte> magic = stackalloc byte[Magic.Length];
            return !TryReadExactly(image, magic) || !magic.SequenceEqual(Magic);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>True when the log file holds no bytes at all — nothing was captured, nothing can be undone.</summary>
    /// <param name="logPath">The log beside the database.</param>
    /// <returns><see langword="true"/> for an empty log.</returns>
    private static bool IsEmptyLog(string logPath)
    {
        try
        {
            using var log = new FileStream(Recompose(logPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return log.Length == 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when the file starts with a database header that parses and passes validation — the least a usable copy
    /// must have. The blocks behind it are what the provider verifies after the restore (issue #930 follow-up).
    /// </summary>
    /// <param name="imagePath">The image file.</param>
    /// <returns><see langword="true"/> for a file that can be a database copy.</returns>
    private static bool HasValidHeader(string imagePath)
    {
        try
        {
            using var image = new FileStream(Recompose(imagePath), FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0);
            if (image.Length < ScdbFileHeader.HEADER_SIZE)
            {
                return false;
            }

            Span<byte> buffer = stackalloc byte[(int)ScdbFileHeader.HEADER_SIZE];
            return TryReadExactly(image, buffer) && ScdbFileHeader.Parse(buffer).IsValid;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Reads <paramref name="destination"/>.Length bytes, or reports that the file ends first.</summary>
    /// <param name="stream">The stream to read.</param>
    /// <param name="destination">The bytes wanted.</param>
    /// <returns><see langword="true"/> when every byte was read.</returns>
    private static bool TryReadExactly(Stream stream, Span<byte> destination)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = stream.Read(destination[total..]);
            if (read <= 0)
            {
                return false;
            }

            total += read;
        }

        return true;
    }

    /// <summary>Reads <paramref name="destination"/>.Length bytes at <paramref name="offset"/> through the handle.</summary>
    /// <param name="handle">The database file's handle.</param>
    /// <param name="destination">The bytes wanted.</param>
    /// <param name="offset">Where to read from.</param>
    /// <returns>The number of bytes read (short only when the file ends).</returns>
    private static int ReadFully(SafeFileHandle handle, Span<byte> destination, long offset)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = RandomAccess.Read(handle, destination[total..], offset + total);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
