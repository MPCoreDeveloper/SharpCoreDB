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
/// This is the <see cref="IMvccStore"/> implementation; callers hold the interface, and the store itself is not
/// wired into <c>Database</c>/<c>Table</c> yet (phase 2b-2/3): nothing in the SQL or server path creates one, so the
/// existing single-writer engine is untouched. Its contract is pinned by <c>MvccStoreTests</c>; transactions and
/// snapshots are handed out as <see cref="IMvccTransaction"/> and <see cref="IMvccSnapshot"/>.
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
public sealed class MvccStore : IMvccStore
{
    private const byte WriteRecord = 1;
    private const byte CommitRecord = 2;

    // Checkpoint records (phase 2b-1): a checkpoint written while snapshots are open must keep the versions those
    // snapshots read, with their own begin/end LSNs — the commit-LSN rewriting of a plain checkpoint would move them.
    private const byte CheckpointVersionRecord = 3;
    private const byte CheckpointCommitRecord = 4;

    // Phase 2b-2, slice 5: a durable DROP TABLE — the table name at its commit LSN. Recovery removes the table's chains
    // so a reopen of the log never resurrects rows a dropped table left behind.
    private const byte DropTableRecord = 5;

    private readonly string _logPath;
    private readonly ReaderWriterLockSlim _stateLock = new(LockRecursionPolicy.NoRecursion);
    private readonly Lock _logLock = new();

    private readonly Dictionary<(string Table, string Key), List<MvccVersion>> _chains = [];
    private readonly Dictionary<(string Table, string Key), long> _rowOwners = [];
    private readonly Dictionary<long, MvccTransaction> _open = [];
    private readonly Dictionary<long, long> _snapshots = [];

    private FileStream _log;
    private long _nextTxId = 1;
    private long _nextCommitLsn = 1;
    private long _lastCommitLsn;
    private long _nextSnapshotId = 1;
    private int _versionCount;
    private int _disposed;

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

    /// <summary>
    /// Whether a transaction or a snapshot lease is open on the store (issue #1017: DDL is exclusive — design §5
    /// decision 4; <see cref="DropTable"/> refuses on the same condition). The parser asks this before a schema
    /// statement, so CREATE/DROP INDEX, CREATE/DROP VIEW and CREATE/ALTER TABLE are refused inside an open MVCC
    /// transaction like DROP TABLE is, instead of being accepted and left behind by a ROLLBACK.
    /// </summary>
    public bool HasOpenTransactionOrSnapshot
    {
        get
        {
            _stateLock.EnterReadLock();
            try
            {
                return _open.Count > 0 || _snapshots.Count > 0;
            }
            finally
            {
                _stateLock.ExitReadLock();
            }
        }
    }

    /// <summary>
    /// Gets the oldest snapshot anything may still read: the lowest snapshot of an open transaction or of a snapshot
    /// lease, or the last commit LSN when neither exists (design §4: the horizon purge and checkpoints respect). A
    /// version whose end LSN is at or below it can never be visible again.
    /// </summary>
    public long OldestActiveSnapshot
    {
        get { _stateLock.EnterReadLock(); try { return OldestActiveSnapshotLocked(); } finally { _stateLock.ExitReadLock(); } }
    }

    /// <summary>
    /// Pins a read snapshot without opening a transaction — an autocommit reader (requirement R2): it reads the state
    /// at the moment of the call and keeps the versions it can see alive (purge and checkpoint never drop them) until
    /// the lease is disposed. Takes no write lock and never waits for a writer.
    /// </summary>
    /// <returns>The lease.</returns>
    public IMvccSnapshot AcquireSnapshot()
    {
        _stateLock.EnterWriteLock();
        try
        {
            var id = _nextSnapshotId++;
            _snapshots[id] = _lastCommitLsn;
            return new MvccSnapshotLease(this, id, _lastCommitLsn);
        }
        finally
        {
            _stateLock.ExitWriteLock();
        }
    }

    /// <summary>Releases a snapshot lease (called by <see cref="MvccSnapshotLease.Dispose"/>).</summary>
    /// <param name="leaseId">The lease's id.</param>
    internal void ReleaseSnapshot(long leaseId)
    {
        _stateLock.EnterWriteLock();
        try
        {
            _snapshots.Remove(leaseId);
        }
        finally
        {
            _stateLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Reads a row at a snapshot LSN with no transaction: the visibility rule of <see cref="Read"/> without own
    /// writes. A reader takes the in-memory read lock for the lookup only.
    /// </summary>
    /// <param name="snapshotLsn">The snapshot (a lease's commit LSN).</param>
    /// <param name="table">The table.</param>
    /// <param name="key">The row key.</param>
    /// <returns>The visible value, or <see langword="null"/> when the row does not exist for this snapshot.</returns>
    internal byte[]? ReadAt(long snapshotLsn, string table, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        _stateLock.EnterReadLock();
        try
        {
            return ReadVisibleLocked(table, key, snapshotLsn);
        }
        finally
        {
            _stateLock.ExitReadLock();
        }
    }

    /// <summary>
    /// Drops the versions no snapshot can ever see again (design §4: purge is incremental, piggybacked on the
    /// version count going down): a superseded version whose end LSN is at or below
    /// <see cref="OldestActiveSnapshot"/>, and a chain whose newest committed version is a tombstone every live
    /// snapshot is past. The log keeps its records until the next checkpoint.
    /// </summary>
    /// <returns>How many versions were dropped.</returns>
    public int Purge()
    {
        _stateLock.EnterWriteLock();
        try
        {
            var oldest = OldestActiveSnapshotLocked();
            var dropped = 0;
            List<(string Table, string Key)>? emptied = null;
            foreach (var (row, chain) in _chains)
            {
                dropped += chain.RemoveAll(version => version.EndLsn is { } end && end <= oldest);
                var newest = chain.Count > 0 ? chain[^1] : null;
                if (newest is null || (newest.EndLsn is null && newest.Value is null && newest.BeginLsn is { } began && began <= oldest))
                {
                    // The whole chain is invisible at every live snapshot: a tombstone no one is old enough to look past.
                    dropped += chain.Count;
                    (emptied ??= []).Add(row);
                }
            }

            if (emptied is not null)
            {
                foreach (var row in emptied)
                {
                    _chains.Remove(row);
                }
            }

            _versionCount -= dropped;
            return dropped;
        }
        finally
        {
            _stateLock.ExitWriteLock();
        }
    }

    /// <summary>Begins a transaction: its snapshot is the committed watermark now. Never waits for a writer.</summary>
    /// <returns>The transaction handle.</returns>
    public IMvccTransaction Begin()
    {
        _stateLock.EnterWriteLock();
        try
        {
            var transaction = new MvccTransaction(this, _nextTxId++, _lastCommitLsn);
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
    /// transaction already owns the row — the conflict is that row, not the store — and when the row was committed by
    /// someone else after this transaction's snapshot (first-committer-wins against the committed history, see
    /// <see cref="Set"/>).
    /// </summary>
    /// <param name="transaction">The writing transaction.</param>
    /// <param name="table">The table.</param>
    /// <param name="key">The row key.</param>
    /// <param name="value">The value, or <see langword="null"/> to delete the row.</param>
    internal void Set(MvccTransaction transaction, string table, string key, byte[]? value)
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

            // First-committer-wins against the committed history too (issue #917, the reporter's real-server run):
            // a row whose newest committed version landed after this transaction's snapshot has been changed by
            // someone else since the snapshot was taken, and writing it would silently overwrite that commit — two
            // workers claimed the same job and the first one's committed write was gone. Only ownership of *open*
            // transactions was checked, so the check ended the moment the other transaction committed. The refused
            // transaction keeps every other row it wrote and retries, exactly as for an open holder.
            if (NewestCommittedVersion(table, key) is { BeginLsn: { } newestLsn } newest && newestLsn > transaction.SnapshotLsn)
            {
                throw new MvccWriteConflictException(table, key, newest.BeginTx, committed: true);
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
    internal byte[]? Read(MvccTransaction transaction, string table, string key)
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

            return ReadVisibleLocked(table, key, transaction.SnapshotLsn);
        }
        finally
        {
            _stateLock.ExitReadLock();
        }
    }

    /// <summary>
    /// Every row of <paramref name="table"/> visible to <paramref name="transaction"/>: its own uncommitted writes
    /// first, then the state at its snapshot. A row the transaction deleted is absent.
    /// </summary>
    /// <param name="transaction">The reading transaction.</param>
    /// <param name="table">The table to scan.</param>
    /// <returns>The visible rows — key and value bytes.</returns>
    internal List<MvccRow> Scan(MvccTransaction transaction, string table)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        _stateLock.EnterReadLock();
        try
        {
            ThrowIfFinished(transaction);
            var rows = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
            foreach (var ((chainTable, key), chain) in _chains)
            {
                if (chainTable == table)
                {
                    rows[key] = VisibleValueLocked(chain, transaction.SnapshotLsn);
                }
            }

            foreach (var write in transaction.Writes)
            {
                if (write.Table == table)
                {
                    rows[write.Key] = write.Value;
                }
            }

            return Collect(rows);
        }
        finally
        {
            _stateLock.ExitReadLock();
        }
    }

    /// <summary>Every row of <paramref name="table"/> visible at a snapshot LSN (a reader lease) — no own writes.</summary>
    /// <param name="snapshotLsn">The snapshot (a lease's commit LSN).</param>
    /// <param name="table">The table to scan.</param>
    /// <returns>The visible rows — key and value bytes.</returns>
    internal List<MvccRow> ScanAt(long snapshotLsn, string table)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        _stateLock.EnterReadLock();
        try
        {
            var rows = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
            foreach (var ((chainTable, key), chain) in _chains)
            {
                if (chainTable == table)
                {
                    rows[key] = VisibleValueLocked(chain, snapshotLsn);
                }
            }

            return Collect(rows);
        }
        finally
        {
            _stateLock.ExitReadLock();
        }
    }

    private static List<MvccRow> Collect(Dictionary<string, byte[]?> rows)
    {
        List<MvccRow> visible = [];
        foreach (var (key, value) in rows)
        {
            if (value is not null)
            {
                visible.Add(new MvccRow(key, value));
            }
        }

        return visible;
    }

    /// <summary>The visibility rule at a snapshot: begin LSN at or below it, no end LSN at or below it; latest wins.</summary>
    private byte[]? ReadVisibleLocked(string table, string key, long snapshotLsn) =>
        _chains.TryGetValue((table, key), out var chain) ? VisibleValueLocked(chain, snapshotLsn) : null;

    /// <summary>
    /// The newest <b>committed</b> version of a row — the last entry of its chain that carries a begin LSN, which is
    /// what a first-committer-wins check compares a writer's snapshot against. Uncommitted writes never reach a chain
    /// (they live in their transaction until <see cref="Apply"/>), so every chain entry here is a commit.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="key">The row key.</param>
    /// <returns>The newest committed version, or <see langword="null"/> for a row that was never committed.</returns>
    private MvccVersion? NewestCommittedVersion(string table, string key)
    {
        if (!_chains.TryGetValue((table, key), out var chain))
        {
            return null;
        }

        for (int i = chain.Count - 1; i >= 0; i--)
        {
            if (chain[i].BeginLsn is not null)
            {
                return chain[i];
            }
        }

        return null;
    }

    /// <summary>The value a version chain shows at <paramref name="snapshotLsn"/>, or <see langword="null"/>.</summary>
    private static byte[]? VisibleValueLocked(List<MvccVersion> chain, long snapshotLsn)
    {
        MvccVersion? visible = null;
        foreach (var version in chain)
        {
            if (version.BeginLsn is not { } beginLsn || beginLsn > snapshotLsn)
            {
                continue;
            }

            if (version.EndLsn is { } endLsn && endLsn <= snapshotLsn)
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

    /// <summary>The lowest snapshot still in use — open transactions and snapshot leases — or the last commit LSN.</summary>
    private long OldestActiveSnapshotLocked()
    {
        var oldest = _lastCommitLsn;
        foreach (var transaction in _open.Values)
        {
            if (transaction.SnapshotLsn < oldest)
            {
                oldest = transaction.SnapshotLsn;
            }
        }

        foreach (var snapshotLsn in _snapshots.Values)
        {
            if (snapshotLsn < oldest)
            {
                oldest = snapshotLsn;
            }
        }

        return oldest;
    }

    /// <summary>
    /// Commits <paramref name="transaction"/>: takes the next commit LSN, appends its write set and a commit record to
    /// the log, flushes the log to disk and only then makes the versions visible. When this returns, the commit is
    /// durable; a process killed before the flush leaves nothing on disk and nothing visible after a reopen.
    /// </summary>
    /// <param name="transaction">The transaction to commit.</param>
    /// <returns>The commit LSN.</returns>
    internal long Commit(MvccTransaction transaction)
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
    internal void Rollback(MvccTransaction transaction)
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
    /// Drops a table's rows, durably: a drop record — the table name at the next commit LSN — reaches the log and the
    /// disk before the table's version chains and row claims are removed, so a reopen of the log never resurrects the
    /// rows. DDL is exclusive (design §5 decision 4): the drop is refused while a transaction or a snapshot is open.
    /// The log keeps the table's older records until the next checkpoint, which no longer writes them.
    /// </summary>
    /// <param name="table">The table to drop.</param>
    /// <returns>The commit LSN the drop was written at.</returns>
    /// <exception cref="InvalidOperationException">A transaction or a snapshot lease is still open.</exception>
    public long DropTable(string table)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        lock (_logLock)
        {
            _stateLock.EnterWriteLock();
            try
            {
                if (_open.Count > 0 || _snapshots.Count > 0)
                {
                    throw new InvalidOperationException(
                        "DROP TABLE on the MVCC store needs no open transaction or snapshot (DDL is exclusive).");
                }

                var dropLsn = _nextCommitLsn;
                var record = EncodeDropTable(table, dropLsn);
                var before = _log.Length;
                try
                {
                    _log.Write(record, 0, record.Length);
                    _log.Flush(flushToDisk: true);
                }
                catch
                {
                    // A failed append must not leave a partial record in front of later ones.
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

                RemoveTableRowsLocked(table);
                _lastCommitLsn = dropLsn;
                _nextCommitLsn = dropLsn + 1;
                return dropLsn;
            }
            finally
            {
                _stateLock.ExitWriteLock();
            }
        }
    }

    /// <summary>Removes a table's version chains and row claims (the in-memory half of a drop).</summary>
    private void RemoveTableRowsLocked(string table)
    {
        List<(string Table, string Key)>? chains = null;
        foreach (var row in _chains.Keys)
        {
            if (row.Table == table)
            {
                (chains ??= []).Add(row);
            }
        }

        if (chains is not null)
        {
            foreach (var row in chains)
            {
                _versionCount -= _chains[row].Count;
                _chains.Remove(row);
            }
        }

        List<(string Table, string Key)>? owners = null;
        foreach (var row in _rowOwners.Keys)
        {
            if (row.Table == table)
            {
                (owners ??= []).Add(row);
            }
        }

        if (owners is not null)
        {
            foreach (var row in owners)
            {
                _rowOwners.Remove(row);
            }
        }
    }

    private static byte[] EncodeDropTable(string table, long commitLsn)
    {
        var payload = new List<byte> { DropTableRecord };
        AppendInt64(payload, commitLsn);
        AppendBytes(payload, Encoding.UTF8.GetBytes(table));
        var buffer = new List<byte>();
        AppendRecord(buffer, payload);
        return [.. buffer];
    }

    /// <summary>
    /// Compacts the log to the store's state. With no snapshot open it keeps the live rows only (superseded versions
    /// and tombstones dropped) and re-stamps them at the checkpoint LSN, as it always did. With snapshots open (an
    /// open transaction or a snapshot lease — phase 2b-1) it keeps, per row, the version the oldest active snapshot
    /// reads as well as the live one, with their own LSNs, so a reader's repeatable read survives the rewrite; a
    /// reopen needs neither, since snapshots live in the sessions. The rewrite is written to a temporary file,
    /// flushed and moved over the log, so a kill during the checkpoint leaves either the old log or the new one.
    /// </summary>
    /// <returns>The commit LSN the checkpoint was written at (the new watermark).</returns>
    public long Checkpoint()
    {
        lock (_logLock)
        {
            _stateLock.EnterWriteLock();
            try
            {
                var checkpointLsn = _nextCommitLsn;
                var hasSnapshots = _open.Count > 0 || _snapshots.Count > 0;
                var retained = hasSnapshots ? RetainForOpenSnapshotsLocked() : RetainLiveRowsLocked(checkpointLsn);

                var temporary = _logPath + ".compact";
                var bytes = hasSnapshots
                    ? EncodeCheckpoint(retained, checkpointLsn)
                    : EncodeWriteSet(retained, transactionId: 0, commitLsn: checkpointLsn);
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }

                _log.Dispose();
                File.Move(temporary, _logPath, overwrite: true);
                _log = OpenLog(_logPath);

                // The retained versions are now the whole state: per row what an open snapshot reads and the live row.
                _chains.Clear();
                _versionCount = 0;
                foreach (var version in retained)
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

    /// <summary>The live rows only, re-stamped at the checkpoint LSN — what a checkpoint with no snapshot open writes.</summary>
    private List<MvccVersion> RetainLiveRowsLocked(long checkpointLsn)
    {
        var retained = new List<MvccVersion>();
        foreach (var chain in _chains.Values)
        {
            foreach (var version in chain)
            {
                if (version.EndLsn is null && version.Value is not null && version.BeginLsn is not null)
                {
                    retained.Add(new MvccVersion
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

        return retained;
    }

    /// <summary>
    /// The versions open snapshots still read, with their own LSNs (phase 2b-1): per row the version visible at
    /// <see cref="OldestActiveSnapshot"/> when it is not the live one, then the live version. A tombstone every live
    /// snapshot is past is not kept.
    /// </summary>
    private List<MvccVersion> RetainForOpenSnapshotsLocked()
    {
        var oldest = OldestActiveSnapshotLocked();
        var retained = new List<MvccVersion>();
        foreach (var chain in _chains.Values)
        {
            var live = chain.LastOrDefault(static version => version.BeginLsn is not null && version.EndLsn is null);
            if (live is null)
            {
                continue;
            }

            MvccVersion? visibleAtOldest = null;
            foreach (var version in chain)
            {
                if (version.BeginLsn is not { } beginLsn || beginLsn > oldest)
                {
                    continue;
                }

                if (version.EndLsn is { } endLsn && endLsn <= oldest)
                {
                    continue;
                }

                if (visibleAtOldest is null || beginLsn > visibleAtOldest.BeginLsn!.Value)
                {
                    visibleAtOldest = version;
                }
            }

            if (visibleAtOldest is not null && !ReferenceEquals(visibleAtOldest, live))
            {
                retained.Add(Copy(visibleAtOldest));
            }

            if (live.Value is not null)
            {
                retained.Add(Copy(live));
            }
        }

        return retained;

        static MvccVersion Copy(MvccVersion version) => new()
        {
            Table = version.Table,
            Key = version.Key,
            Value = version.Value,
            BeginTx = version.BeginTx,
            BeginLsn = version.BeginLsn,
            EndLsn = version.EndLsn,
        };
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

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

    /// <summary>
    /// The log bytes of a checkpoint written while snapshots are open (phase 2b-1): one checkpoint-version record per
    /// retained version, carrying its own begin/end LSNs, then the checkpoint-commit record with the new watermark — a
    /// plain write set would apply every version at the checkpoint LSN and lose what an open snapshot reads.
    /// </summary>
    private static byte[] EncodeCheckpoint(List<MvccVersion> retained, long checkpointLsn)
    {
        var buffer = new List<byte>(64);
        foreach (var version in retained)
        {
            var payload = new List<byte> { CheckpointVersionRecord };
            AppendInt64(payload, version.BeginLsn!.Value);
            AppendInt64(payload, version.EndLsn ?? 0);
            AppendBytes(payload, Encoding.UTF8.GetBytes(version.Table));
            AppendBytes(payload, Encoding.UTF8.GetBytes(version.Key));
            payload.Add(version.Value is null ? (byte)0 : (byte)1);
            if (version.Value is not null)
            {
                AppendBytes(payload, version.Value);
            }

            AppendRecord(buffer, payload);
        }

        var commit = new List<byte> { CheckpointCommitRecord };
        AppendInt64(commit, checkpointLsn);
        AppendRecord(buffer, commit);
        return [.. buffer];
    }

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

    /// <summary>Applies one checkpoint-version record: a version a snapshot-aware checkpoint kept, with its own LSNs.</summary>
    private bool ApplyCheckpointVersion(byte[] payload)
    {
        int offset = 1;
        if (!TryReadInt64(payload, ref offset, out var beginLsn) ||
            !TryReadInt64(payload, ref offset, out var endLsn) ||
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

        var version = new MvccVersion
        {
            Table = Encoding.UTF8.GetString(tableBytes),
            Key = Encoding.UTF8.GetString(keyBytes),
            Value = value,
            BeginTx = 0,
            BeginLsn = beginLsn,
            EndLsn = endLsn == 0 ? null : endLsn,
        };

        Chain(version.Table, version.Key).Add(version);
        _versionCount++;
        return true;
    }

    /// <summary>Applies one decoded record: a write joins its transaction's pending set, a commit applies it.</summary>
    private bool ApplyRecord(byte[] payload, Dictionary<long, List<MvccVersion>> pending, ref long highestTx)
    {
        if (payload[0] == CheckpointVersionRecord)
        {
            return ApplyCheckpointVersion(payload);
        }

        if (payload[0] == CheckpointCommitRecord)
        {
            int checkOffset = 1;
            if (!TryReadInt64(payload, ref checkOffset, out var checkpointLsn))
            {
                return false;
            }

            _lastCommitLsn = Math.Max(_lastCommitLsn, checkpointLsn);
            return true;
        }

        if (payload[0] == DropTableRecord)
        {
            int dropOffset = 1;
            if (!TryReadInt64(payload, ref dropOffset, out var dropLsn) ||
                !TryReadBytes(payload, ref dropOffset, out var droppedBytes))
            {
                return false;
            }

            // The drop removes the table's chains built so far, and any not-yet-committed write to it (a drop is only
            // written with no open transaction, so that is defensive).
            var dropped = Encoding.UTF8.GetString(droppedBytes);
            foreach (var writes in pending.Values)
            {
                writes.RemoveAll(write => write.Table == dropped);
            }

            RemoveTableRowsLocked(dropped);
            _lastCommitLsn = Math.Max(_lastCommitLsn, dropLsn);
            return true;
        }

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
