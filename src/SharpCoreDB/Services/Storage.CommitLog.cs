// <copyright file="Storage.CommitLog.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SharpCoreDB.Constants;

/// <summary>
/// The single commit point of a directory-layout transaction (issue #930).
/// <para>
/// A transaction's writes live in this class's buffers until commit (appends, in-place overwrites, tombstone markers),
/// so the commit is the only moment they reach the record files. That flush writes one file after another, which is
/// not atomic: a process killed half way through left the UPDATE of a transaction on disk and its INSERT not — and the
/// batch undo journal then removed the INSERT as well, so a committed transaction lost rows (measured: counter 17, log
/// rows 16 in the issue's own loop).
/// </para>
/// <para>
/// This log makes the commit atomic by giving it one point: the whole write set is written to
/// <c>batch.commit</c> and flushed to the OS, and only then the end marker is written. Recovery reads the marker:
/// present -> the transaction committed, so every entry is replayed (each one is a byte-exact write at a recorded
/// offset, so replaying twice is a no-op); absent -> the flush never started, so nothing was applied and the log is
/// merely deleted, leaving the undo journal's work to roll the transaction back.
/// </para>
/// </summary>
public partial class Storage
{
    private static readonly byte[] CommitLogHeader = "SCDB-BATCH-COMMIT-1\n"u8.ToArray();
    private static readonly byte[] CommitLogEnd = "SCDB-BATCH-COMMIT-END\n"u8.ToArray();

    /// <summary>Upper bound on one logged record, so a damaged length cannot make the replay allocate the machine.</summary>
    private const int MaxCommitRecordLength = 256 * 1024 * 1024;

    private const byte CommitFileRecord = 1;
    private const byte CommitAppendRecord = 2;
    private const byte CommitOverwriteRecord = 3;
    private const byte CommitTombstoneRecord = 4;
    private const byte CommitFileHeaderPending = 0x01;

    /// <summary>
    /// Writes the open transaction's whole write set to <paramref name="commitLogPath"/> and marks it committed. Call
    /// it <b>before</b> <see cref="CommitAsync"/>: until that flush runs, nothing in the record files has changed, so a
    /// kill before the marker leaves a transaction that never applied and a kill after it leaves one that replays.
    /// </summary>
    /// <param name="commitLogPath">The commit log to write (inside the database directory).</param>
    public void WriteCommitLog(string commitLogPath)
    {
        lock (appendLock)
        {
            using var log = new FileStream(commitLogPath, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 0);
            log.Write(CommitLogHeader);

            foreach (var path in CommitLogFiles())
            {
                WriteCommitLogSection(log, path);
            }

            log.Flush();                 // the write set reaches the OS before the marker that commits it
            log.Write(CommitLogEnd);
            log.Flush(flushToDisk: true);
        }
    }

    /// <summary>Every file the open transaction has buffered writes for, in the order they are logged.</summary>
    /// <returns>The file paths.</returns>
    private List<string> CommitLogFiles()
    {
        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string path)
        {
            if (seen.Add(path))
            {
                files.Add(path);
            }
        }

        foreach (var path in bufferedAppends.Keys)
        {
            Add(path);
        }

        foreach (var path in bufferedOverwrites.Keys)
        {
            Add(path);
        }

        foreach (var path in bufferedTombstones.Keys)
        {
            Add(path);
        }

        foreach (var tombstoneSet in bufferedUniformTombstones.Keys)
        {
            Add(tombstoneSet.Path);
        }

        return files;
    }

    /// <summary>Logs one file's slice of the write set: its name and flags, then appends, overwrites and tombstones.</summary>
    /// <param name="log">The commit log being written.</param>
    /// <param name="path">The record file.</param>
    private void WriteCommitLogSection(FileStream log, string path)
    {
        Span<byte> buffer = stackalloc byte[12];
        byte[] name = Encoding.UTF8.GetBytes(Path.GetFileName(path));

        log.WriteByte(CommitFileRecord);
        BinaryPrimitives.WriteInt32LittleEndian(buffer, name.Length);
        log.Write(buffer[..4]);
        log.Write(name);
        log.WriteByte(headerPendingFiles.Contains(path) ? CommitFileHeaderPending : (byte)0);

        if (bufferedAppends.TryGetValue(path, out var appends))
        {
            foreach (var (data, position) in appends)
            {
                log.WriteByte(CommitAppendRecord);
                WriteOffsetAndLength(log, buffer, position, data.Length);
                log.Write(data);
            }
        }

        if (bufferedOverwrites.TryGetValue(path, out var overwrites))
        {
            foreach (var (offset, record) in overwrites)
            {
                log.WriteByte(CommitOverwriteRecord);
                WriteOffsetAndLength(log, buffer, offset, record.Length);
                log.Write(record);
            }
        }

        if (bufferedTombstones.TryGetValue(path, out var tombstones))
        {
            foreach (var offset in tombstones)
            {
                WriteTombstoneRecord(log, buffer, offset);
            }
        }

        foreach (var ((uniformPath, _), offsets) in bufferedUniformTombstones)
        {
            if (!string.Equals(uniformPath, path, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var offset in offsets)
            {
                WriteTombstoneRecord(log, buffer, offset);
            }
        }
    }

    /// <summary>Writes an offset and a payload length for the record that follows.</summary>
    /// <param name="log">The commit log.</param>
    /// <param name="buffer">A 12-byte scratch buffer.</param>
    /// <param name="offset">The file offset.</param>
    /// <param name="length">The payload length.</param>
    private static void WriteOffsetAndLength(FileStream log, Span<byte> buffer, long offset, int length)
    {
        BinaryPrimitives.WriteInt64LittleEndian(buffer, offset);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[8..], length);
        log.Write(buffer);
    }

    /// <summary>Writes a tombstone entry for one record offset.</summary>
    /// <param name="log">The commit log.</param>
    /// <param name="buffer">A 12-byte scratch buffer.</param>
    /// <param name="offset">The record's offset.</param>
    private static void WriteTombstoneRecord(FileStream log, Span<byte> buffer, long offset)
    {
        log.WriteByte(CommitTombstoneRecord);
        BinaryPrimitives.WriteInt64LittleEndian(buffer, offset);
        log.Write(buffer[..8]);
    }

    /// <summary>
    /// Completes a commit a killed process left half applied (issue #930): replays every entry when the log carries
    /// the end marker, and only deletes the log when it does not — an unterminated log means the flush never started,
    /// so the transaction's pages were never touched and the undo journal rolls it back.
    /// </summary>
    /// <param name="commitLogPath">The log to read (inside the database directory).</param>
    /// <param name="databaseRoot">The database directory every file name in the log is resolved under.</param>
    /// <returns><see langword="true"/> when a committed transaction was replayed — its undo journal is then spent.</returns>
    internal static bool ReplayCommitLog(string commitLogPath, string databaseRoot)
    {
        bool committed;
        var log = new FileStream(commitLogPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 65536);
        try
        {
            committed = CommitLogIsCommitted(log);
            if (committed)
            {
                ApplyCommitLog(log, databaseRoot);
            }
        }
        finally
        {
            log.Dispose();
        }

        // Only after the replay: a kill inside it leaves the log, and the next open repeats the (idempotent) replay.
        TryDeleteCommitLog(commitLogPath);
        return committed;
    }

    /// <summary>True when the log at <paramref name="commitLogPath"/> carries the end marker of a committed transaction.</summary>
    /// <param name="commitLogPath">The log to read.</param>
    /// <returns><see langword="true"/> for a committed transaction.</returns>
    internal static bool IsCommitLogCommitted(string commitLogPath)
    {
        using var log = new FileStream(commitLogPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0);
        return CommitLogIsCommitted(log);
    }

    /// <summary>Deletes a commit log whose transaction never committed: nothing was applied, so there is nothing to replay.</summary>
    /// <param name="commitLogPath">The log to delete.</param>
    internal static void DiscardCommitLog(string commitLogPath) => TryDeleteCommitLog(commitLogPath);

    /// <summary>True when the log carries our header and its end marker — the marker is the whole commit decision.</summary>
    /// <param name="log">The open log.</param>
    /// <returns><see langword="true"/> for a committed transaction.</returns>
    private static bool CommitLogIsCommitted(FileStream log)
    {
        if (log.Length < CommitLogHeader.Length + CommitLogEnd.Length)
        {
            return false;
        }

        Span<byte> header = stackalloc byte[CommitLogHeader.Length];
        log.Position = 0;
        log.ReadExactly(header);
        if (!header.SequenceEqual(CommitLogHeader))
        {
            return false;
        }

        Span<byte> tail = stackalloc byte[CommitLogEnd.Length];
        log.Position = log.Length - CommitLogEnd.Length;
        log.ReadExactly(tail);
        return tail.SequenceEqual(CommitLogEnd);
    }

    /// <summary>Applies every entry of a committed log to its record file, then fsyncs each file it touched.</summary>
    /// <param name="log">The open, committed log.</param>
    /// <param name="databaseRoot">The database directory.</param>
    private static void ApplyCommitLog(FileStream log, string databaseRoot)
    {
        Span<byte> header = stackalloc byte[CommitLogHeader.Length];
        log.Position = 0;
        log.ReadExactly(header);

        FileStream? target = null;
        try
        {
            target = ApplyCommitLogRecords(log, databaseRoot, target);
        }
        catch
        {
            CloseCommitLogTarget(target);
            throw;
        }

        CloseCommitLogTarget(target);
    }

    /// <summary>Applies the log's records, one record file at a time; returns the file that is still open.</summary>
    /// <param name="log">The open, committed log.</param>
    /// <param name="databaseRoot">The database directory.</param>
    /// <param name="target">The file open from an earlier call, or <see langword="null"/>.</param>
    /// <returns>The record file the replay ended on, still open for the caller to flush and close.</returns>
    private static FileStream? ApplyCommitLogRecords(FileStream log, string databaseRoot, FileStream? target)
    {
        Span<byte> buffer = stackalloc byte[12];
        while (true)
        {
            int kind = log.ReadByte();
            if (kind == CommitFileRecord)
            {
                CloseCommitLogTarget(target);
                target = OpenCommitLogTarget(log, databaseRoot);
                continue;
            }

            if (target is null || kind < CommitAppendRecord || kind > CommitTombstoneRecord)
            {
                return target;   // the end marker (or a damaged record): the replay is done
            }

            if (kind == CommitTombstoneRecord)
            {
                log.ReadExactly(buffer[..8]);
                WriteTombstoneAt(target, BinaryPrimitives.ReadInt64LittleEndian(buffer));
                continue;
            }

            log.ReadExactly(buffer);
            long offset = BinaryPrimitives.ReadInt64LittleEndian(buffer);
            int length = BinaryPrimitives.ReadInt32LittleEndian(buffer[8..]);
            if (offset < 0 || length < 0 || length > MaxCommitRecordLength)
            {
                throw new InvalidDataException(
                    $"The batch commit log entry at {log.Position} is not readable (offset {offset}, length {length}).");
            }

            byte[] payload = new byte[length];
            log.ReadExactly(payload);

            // Both kinds are the same on-disk shape — [length:4][payload] at the recorded offset: an append lands past
            // the old end, an in-place overwrite keeps the stored record's length.
            target.Position = offset;
            BinaryPrimitives.WriteInt32LittleEndian(buffer, payload.Length);
            target.Write(buffer[..4]);
            target.Write(payload);
        }
    }

    /// <summary>Flushes a record file the replay wrote to and closes it; a no-op when there is none.</summary>
    /// <param name="target">The record file, or <see langword="null"/>.</param>
    private static void CloseCommitLogTarget(FileStream? target)
    {
        if (target is null)
        {
            return;
        }

        target.Flush(flushToDisk: true);
        target.Dispose();
    }

    /// <summary>Opens the record file a <see cref="CommitFileRecord"/> names, under the database directory.</summary>
    /// <param name="log">The open log, positioned after the record kind.</param>
    /// <param name="databaseRoot">The database directory.</param>
    /// <returns>The open file.</returns>
    private static FileStream OpenCommitLogTarget(FileStream log, string databaseRoot)
    {
        Span<byte> buffer = stackalloc byte[4];
        log.ReadExactly(buffer);
        byte[] name = new byte[BinaryPrimitives.ReadInt32LittleEndian(buffer)];
        log.ReadExactly(name);
        int flags = log.ReadByte();

        // The root is rebuilt and the file name re-applied through Path.GetFileName — the same recomposition the undo
        // journal uses — so a log entry can only name a file inside the database directory.
        var rootFull = Path.GetFullPath(databaseRoot);
        var rootParent = Path.GetDirectoryName(rootFull);
        var root = rootParent is null ? Path.GetFileName(rootFull) : Path.Combine(rootParent, Path.GetFileName(rootFull));
        var fileName = Path.GetFileName(Encoding.UTF8.GetString(name));
        if (fileName.Length == 0)
        {
            throw new InvalidDataException("The batch commit log names a file without a name.");
        }

        var file = new FileStream(
            Path.Combine(root, fileName),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);

        if ((flags & CommitFileHeaderPending) != 0 && file.Length == 0)
        {
            // A brand-new encrypted table file carries the 8-byte magic before its first record; the appended records'
            // offsets were computed with it, so a replay that creates the file writes it first.
            file.Position = 0;
            file.Write(PersistenceConstants.EncryptedTableMagic);
        }

        return file;
    }

    /// <summary>Writes the negative-length marker for the record at <paramref name="offset"/> (idempotent).</summary>
    /// <param name="target">The record file.</param>
    /// <param name="offset">The record's 4-byte length prefix.</param>
    private static void WriteTombstoneAt(FileStream target, long offset)
    {
        if (offset < 0 || offset + 4 > target.Length)
        {
            return;
        }

        Span<byte> prefix = stackalloc byte[4];
        target.Position = offset;
        target.ReadExactly(prefix);
        int currentLength = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (currentLength <= 0)
        {
            return;   // already tombstoned
        }

        BinaryPrimitives.WriteInt32LittleEndian(prefix, -(4 + currentLength));
        target.Position = offset;
        target.Write(prefix);
    }

    /// <summary>Deletes the log; a leftover one is a no-op on the next open (the replay is idempotent).</summary>
    /// <param name="commitLogPath">The log to delete.</param>
    private static void TryDeleteCommitLog(string commitLogPath)
    {
        try
        {
            File.Delete(commitLogPath);
        }
        catch (IOException)
        {
            // Leaving it only repeats the (idempotent) replay on the next open.
        }
    }
}
