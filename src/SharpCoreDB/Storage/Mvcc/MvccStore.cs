// <copyright file="MvccStore.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>
/// Phase 2 of requirement R-CW (<c>docs/storage/CONCURRENT_WRITERS_REQUIREMENT.md</c>, design in
/// <c>docs/storage/MVCC_ENGINE_DESIGN.md</c>): a <b>disk-backed</b> multi-version row store — the log-structured form
/// of the proven spike. Append-only log of version records with a commit record per transaction, flushed to disk
/// before a commit returns; a version-aware in-memory index (one chain per row) rebuilt from the log on open; snapshot
/// visibility by commit LSN; row-level first-committer-wins conflicts; a checkpoint that compacts the log to the live
/// rows.
/// <para>
/// Not wired into <c>Database</c>/<c>Table</c> yet (that is phase 3): nothing in the SQL or server path uses this
/// type, so the existing single-writer engine is untouched. It is <c>internal</c> and its contract is pinned by
/// <c>MvccStoreTests</c>.
/// </para>
/// <para><b>Log format</b> (little-endian, one record after another):</para>
/// <code>
/// [int32 payloadLength][payload][uint64 fnv1a checksum over payload]
/// payload type 1 (write):  [byte 1][int64 txId][str table][str key][byte hasValue][bytes value?]
/// payload type 2 (commit): [byte 2][int64 txId][int64 commitLsn]
/// str = [int32 byteCount][utf8]
/// </code>
/// <para>
/// A record whose length runs past the end of the file, or whose checksum does not match, is a torn tail from a kill:
/// recovery stops there, truncates the file to the last good record and ignores every transaction that has no commit
/// record. A committed transaction is applied at its commit LSN — the same visibility rule as a live commit.
/// </para>
/// </summary>
internal sealed class MvccStore : IDisposable
{
    private const byte WriteRecord = 1;
    private const byte CommitRecord = 2;

    private readonly string _logPath;
    private readonly ReaderWriterLockSlim _stateLock = new(LockRecursionPolicy.NoRecursion);
    private readonly Lock _logLock = new();

    private readonly Dictionary<(string Table, string Key), List<MvccVersion>> _chains = [];
    private readonly Dictionary<(string Table, string Key), long> _rowOwners = [];
    private readonly Dictionary<long, MvccTransaction> _open = [];

    private FileStream _log;
    private long _nextTxId = 1;
    private long _nextCommitLsn = 1;
    private long _lastCommitLsn;
    private int _versionCount;

    /// <summary>Opens (or creates) the store on a log file and recovers its committed state.</summary>
    /// <param name="logPath">The log file.</param>
    public MvccStore(string logPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logPath);
        _logPath = logPath;
        _log = OpenLog(logPath);
        Recover();
    }

    /// <summary>Gets the highest commit LSN — the snapshot a transaction begun now takes.</summary>
    public long LastCommitLsn
    {
        get { _stateLock.EnterReadLock(); try { return _lastCommitLsn; } finally { _stateLock.ExitReadLock(); } }
    }

    /// <summary>Gets how many versions the store holds (live and superseded; a checkpoint drops the superseded ones).</summary>
    public int VersionCount
    {
        get { _stateLock.EnterReadLock(); try { return _versionCount; } finally { _stateLock.ExitReadLock(); } }
    }

    /// <summary>Gets the number of open transactions.</summary>
    public int OpenTransactions
    {
        get { _stateLock.EnterReadLock(); try { return _open.Count; } finally { _stateLock.ExitReadLock(); } }
    }

    /// <summary>Begins a transaction: its snapshot is the committed watermark now. Never waits for a writer.</summary>
    /// <returns>The transaction handle.</returns>
    public MvccTransaction Begin()
    {
        _stateLock.EnterWriteLock();
        try
        {
            var transaction = new MvccTransaction(_nextTxId++, _lastCommitLsn);
            _open[transaction.TxId] = transaction;
            return transaction;
        }
        finally
        {
            _stateLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Writes a row version in <paramref name="transaction"/>: a new version, never an in-place change. A
    /// <see langword="null"/> value deletes the row. Throws <see cref="MvccWriteConflictException"/> when another open
    /// transaction already owns the row — the conflict is that row, not the store.
    /// </summary>
    /// <param name="transaction">The writing transaction.</param>
    /// <param name="table">The table.</param>
    /// <param name="key">The row key.</param>
    /// <param name="value">The value, or <see langword="null"/> to delete the row.</param>
    public void Set(MvccTransaction transaction, string table, string key, byte[]? value)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        _stateLock.EnterWriteLock();
        try
        {
            ThrowIfFinished(transaction);
            if (_rowOwners.TryGetValue((table, key), out var owner) && owner != transaction.TxId)
            {
                throw new MvccWriteConflictException(table, key, owner);
            }

            _rowOwners[(table, key)] = transaction.TxId;
            transaction.Writes.Add(new MvccVersion
            {
                Table = table,
                Key = key,
                Value = value,
                BeginTx = transaction.TxId,
            });
        }
        finally
        {
            _stateLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Reads a row as <paramref name="transaction"/>'s snapshot sees it: its own uncommitted write first, then the
    /// version in the row's chain whose commit LSN is at or below the snapshot and which no later commit has
    /// superseded. A reader takes the in-memory read lock for the lookup only — never a transaction's duration.
    /// </summary>
    /// <param name="transaction">The reading transaction.</param>
    /// <param name="table">The table.</param>
    /// <param name="key">The row key.</param>
    /// <returns>The visible value, or <see langword="null"/> when the row does not exist for this snapshot.</returns>
    public byte[]? Read(MvccTransaction transaction, string table, string key)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        _stateLock.EnterReadLock();
        try
        {
            ThrowIfFinished(transaction);

            // Own uncommitted writes are visible to their writer, latest one wins.
            for (int i = transaction.Writes.Count - 1; i >= 0; i--)
            {
                var own = transaction.Writes[i];
                if (own.Table == table && own.Key == key)
                {
                    return own.Value;
                }
            }

            if (!_chains.TryGetValue((table, key), out var chain))
            {
                return null;
            }

            MvccVersion? visible = null;
            foreach (var version in chain)
            {
                if (version.BeginLsn is not { } beginLsn || beginLsn > transaction.SnapshotLsn)
                {
                    continue;
                }

                if (version.EndLsn is { } endLsn && endLsn <= transaction.SnapshotLsn)
                {
                    continue;
                }

                if (visible is null || beginLsn > visible.BeginLsn!.Value)
                {
                    visible = version;
                }
            }

            return visible?.Value;
        }
        finally
        {
            _stateLock.ExitReadLock();
        }
    }

    /// <summary>
    /// Commits <paramref name="transaction"/>: takes the next commit LSN, appends its write set and a commit record to
    /// the log, flushes the log to disk and only then makes the versions visible. When this returns, the commit is
    /// durable; a process killed before the flush leaves nothing on disk and nothing visible after a reopen.
    /// </summary>
    /// <param name="transaction">The transaction to commit.</param>
    /// <returns>The commit LSN.</returns>
    public long Commit(MvccTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        lock (_logLock)
        {
            ThrowIfFinished(transaction);
            var commitLsn = _nextCommitLsn;
            var bytes = Encode(transaction, commitLsn);
            var before = _log.Length;
            try
            {
                _log.Write(bytes, 0, bytes.Length);
                _log.Flush(flushToDisk: true);
            }
            catch
            {
                // A failed append must not leave a partial record in front of later ones: cut it off so the next
                // commit starts at the last good record. The transaction stays open and can retry.
                try
                {
                    _log.SetLength(before);
                    _log.Seek(0, SeekOrigin.End);
                }
                catch (IOException)
                {
                    // the original failure is the one to report
                }

                throw;
            }

            _stateLock.EnterWriteLock();
            try
            {
                Apply(transaction.Writes, commitLsn);
                _lastCommitLsn = commitLsn;
                _nextCommitLsn = commitLsn + 1;
                Finish(transaction);
            }
            finally
            {
                _stateLock.ExitWriteLock();
            }

            return commitLsn;
        }
    }

    /// <summary>Rolls <paramref name="transaction"/> back: its versions are dropped and its row claims released.</summary>
    /// <param name="transaction">The transaction to roll back.</param>
    public void Rollback(MvccTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        _stateLock.EnterWriteLock();
        try
        {
            ThrowIfFinished(transaction);
            Finish(transaction);
        }
        finally
        {
            _stateLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Compacts the log to the store's current state: one version per live row (deleted rows are dropped, superseded
    /// versions are gone). The rewrite is written to a temporary file, flushed, and moved over the log, so a kill
    /// during the checkpoint leaves either the old log or the new one. Requires no open transactions: their snapshots
    /// point into the log being replaced.
    /// </summary>
    /// <returns>The commit LSN the checkpoint was written at (the new watermark).</returns>
    /// <exception cref="InvalidOperationException">A transaction is open.</exception>
    public long Checkpoint()
    {
        lock (_logLock)
        {
            _stateLock.EnterWriteLock();
            try
            {
                if (_open.Count > 0)
                {
                    throw new InvalidOperationException(
                        "A checkpoint needs no open transactions: their snapshots read the log it replaces.");
                }

                var checkpointLsn = _nextCommitLsn;
                var checkpointWrites = new List<MvccVersion>();
                foreach (var chain in _chains.Values)
                {
                    foreach (var version in chain)
                    {
                        if (version.EndLsn is null && version.Value is not null && version.BeginLsn is not null)
                        {
                            checkpointWrites.Add(new MvccVersion
                            {
                                Table = version.Table,
                                Key = version.Key,
                                Value = version.Value,
                                BeginTx = 0,
                                BeginLsn = checkpointLsn,
                            });
                        }
                    }
                }

                var temporary = _logPath + ".compact";
                var bytes = EncodeWriteSet(checkpointWrites, transactionId: 0, commitLsn: checkpointLsn);
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }

                _log.Dispose();
                File.Move(temporary, _logPath, overwrite: true);
                _log = OpenLog(_logPath);

                // The live versions now live at the checkpoint LSN: one version per row, nothing superseded.
                _chains.Clear();
                _versionCount = 0;
                foreach (var version in checkpointWrites)
                {
                    Chain(version.Table, version.Key).Add(version);
                    _versionCount++;
                }

                _lastCommitLsn = checkpointLsn;
                _nextCommitLsn = checkpointLsn + 1;
                return checkpointLsn;
            }
            finally
            {
                _stateLock.ExitWriteLock();
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _log.Dispose();
        _stateLock.Dispose();
    }

    /// <summary>Makes a committed write set visible at <paramref name="commitLsn"/>: supersede the row's current version, then append.</summary>
    private void Apply(List<MvccVersion> writes, long commitLsn)
    {
        foreach (var write in writes)
        {
            var chain = Chain(write.Table, write.Key);
            if (chain.Count > 0 && chain[^1].EndLsn is null)
            {
                chain[^1].EndLsn = commitLsn;
            }

            write.BeginLsn = commitLsn;
            chain.Add(write);
            _versionCount++;
        }
    }

    /// <summary>The version chain of a row, created empty on first use — the version-aware index.</summary>
    private List<MvccVersion> Chain(string table, string key)
    {
        if (!_chains.TryGetValue((table, key), out var chain))
        {
            chain = [];
            _chains[(table, key)] = chain;
        }

        return chain;
    }

    private void Finish(MvccTransaction transaction)
    {
        foreach (var write in transaction.Writes)
        {
            if (_rowOwners.TryGetValue((write.Table, write.Key), out var owner) && owner == transaction.TxId)
            {
                _rowOwners.Remove((write.Table, write.Key));
            }
        }

        transaction.Writes.Clear();
        transaction.Finished = true;
        _open.Remove(transaction.TxId);
    }

    private static void ThrowIfFinished(MvccTransaction transaction)
    {
        if (transaction.Finished)
        {
            throw new InvalidOperationException("The transaction has already committed or rolled back.");
        }
    }

    private static FileStream OpenLog(string path)
    {
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        stream.Seek(0, SeekOrigin.End);
        return stream;
    }

    private static byte[] Encode(MvccTransaction transaction, long commitLsn) =>
        EncodeWriteSet(transaction.Writes, transaction.TxId, commitLsn);

    /// <summary>The log bytes of a write set and its commit record (one record per version, then the commit).</summary>
    private static byte[] EncodeWriteSet(List<MvccVersion> writes, long transactionId, long commitLsn)
    {
        var buffer = new List<byte>(64);
        foreach (var write in writes)
        {
            var payload = new List<byte> { WriteRecord };
            AppendInt64(payload, transactionId);
            AppendBytes(payload, Encoding.UTF8.GetBytes(write.Table));
            AppendBytes(payload, Encoding.UTF8.GetBytes(write.Key));
            payload.Add(write.Value is null ? (byte)0 : (byte)1);
            if (write.Value is not null)
            {
                AppendBytes(payload, write.Value);
            }

            AppendRecord(buffer, payload);
        }

        var commit = new List<byte> { CommitRecord };
        AppendInt64(commit, transactionId);
        AppendInt64(commit, commitLsn);
        AppendRecord(buffer, commit);
        return [.. buffer];
    }

    /// <summary>[int32 length][payload][uint64 checksum of the payload].</summary>
    private static void AppendRecord(List<byte> buffer, List<byte> payload)
    {
        var payloadBytes = payload.ToArray();
        var length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, payloadBytes.Length);
        buffer.AddRange(length);
        buffer.AddRange(payloadBytes);
        var checksum = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(checksum, Checksum(payloadBytes));
        buffer.AddRange(checksum);
    }

    private static void AppendInt64(List<byte> buffer, long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        buffer.AddRange(bytes);
    }

    private static void AppendBytes(List<byte> buffer, byte[] value)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, value.Length);
        buffer.AddRange(length);
        buffer.AddRange(value);
    }

    /// <summary>FNV-1a 64: a torn or corrupted record fails this check and ends the replay.</summary>
    private static ulong Checksum(ReadOnlySpan<byte> data)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offset;
        foreach (var value in data)
        {
            hash ^= value;
            hash *= prime;
        }

        return hash;
    }

    /// <summary>
    /// Replays the log from the start: a record whose length runs past the file or whose checksum does not match is a
    /// torn tail — the replay stops there and the file is truncated to the last good record, so the next append is a
    /// clean one. A transaction without a commit record is ignored (its writes never became acknowledged); a committed
    /// one is applied at its commit LSN.
    /// </summary>
    private void Recover()
    {
        _log.Seek(0, SeekOrigin.Begin);
        var pending = new Dictionary<long, List<MvccVersion>>();
        var header = new byte[4];
        var trailer = new byte[8];
        long position = 0;
        long highestTx = 0;
        long length = _log.Length;

        while (position + 4 + 8 <= length)
        {
            _log.Position = position;
            if (!TryReadExactly(header, 4))
            {
                break;
            }

            int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (payloadLength <= 0 || position + 4 + payloadLength + 8 > length)
            {
                break; // a length that runs past the end: the record was cut by a kill
            }

            var payload = new byte[payloadLength];
            if (!TryReadExactly(payload, payloadLength) || !TryReadExactly(trailer, 8))
            {
                break;
            }

            if (BinaryPrimitives.ReadUInt64LittleEndian(trailer) != Checksum(payload))
            {
                break; // checksum mismatch: torn or corrupted
            }

            if (!ApplyRecord(payload, pending, ref highestTx))
            {
                break; // malformed record
            }

            position += 4 + payloadLength + 8;
        }

        if (position < length)
        {
            _log.SetLength(position);
        }

        _log.Seek(0, SeekOrigin.End);
        _nextCommitLsn = _lastCommitLsn + 1;
        _nextTxId = highestTx + 1;
    }

    /// <summary>Applies one decoded record: a write joins its transaction's pending set, a commit applies it.</summary>
    private bool ApplyRecord(byte[] payload, Dictionary<long, List<MvccVersion>> pending, ref long highestTx)
    {
        int offset = 1;
        if (payload[0] == WriteRecord)
        {
            if (!TryReadInt64(payload, ref offset, out var writeTx) ||
                !TryReadBytes(payload, ref offset, out var tableBytes) ||
                !TryReadBytes(payload, ref offset, out var keyBytes) ||
                offset >= payload.Length)
            {
                return false;
            }

            bool hasValue = payload[offset++] == 1;
            byte[]? value = null;
            if (hasValue && !TryReadBytes(payload, ref offset, out value))
            {
                return false;
            }

            if (!pending.TryGetValue(writeTx, out var writes))
            {
                writes = [];
                pending[writeTx] = writes;
            }

            writes.Add(new MvccVersion
            {
                Table = Encoding.UTF8.GetString(tableBytes),
                Key = Encoding.UTF8.GetString(keyBytes),
                Value = value,
                BeginTx = writeTx,
            });
            highestTx = Math.Max(highestTx, writeTx);
            return true;
        }

        if (payload[0] == CommitRecord)
        {
            if (!TryReadInt64(payload, ref offset, out var commitTx) ||
                !TryReadInt64(payload, ref offset, out var commitLsn))
            {
                return false;
            }

            highestTx = Math.Max(highestTx, commitTx);
            if (pending.Remove(commitTx, out var writes))
            {
                Apply(writes, commitLsn);
            }

            // Even a commit with no writes (a checkpoint of an empty store) advances the watermark.
            _lastCommitLsn = Math.Max(_lastCommitLsn, commitLsn);
            return true;
        }

        return false;
    }

    private bool TryReadExactly(byte[] buffer, int count)
    {
        int read = 0;
        while (read < count)
        {
            int got = _log.Read(buffer, read, count - read);
            if (got <= 0)
            {
                return false;
            }

            read += got;
        }

        return true;
    }

    private static bool TryReadInt64(byte[] payload, ref int offset, out long value)
    {
        value = 0;
        if (offset + 8 > payload.Length)
        {
            return false;
        }

        value = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(offset, 8));
        offset += 8;
        return true;
    }

    private static bool TryReadBytes(byte[] payload, ref int offset, out byte[] value)
    {
        value = [];
        if (offset + 4 > payload.Length)
        {
            return false;
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(offset, 4));
        offset += 4;
        if (length < 0 || offset + length > payload.Length)
        {
            return false;
        }

        value = payload.AsSpan(offset, length).ToArray();
        offset += length;
        return true;
    }
}
