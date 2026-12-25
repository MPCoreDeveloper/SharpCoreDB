// <copyright file="MvccSpikeEngine.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Text;

namespace SharpCoreDB.Tests.Mvcc;

/// <summary>
/// Spike for requirement R-CW (<c>docs/storage/CONCURRENT_WRITERS_REQUIREMENT.md</c>): a multi-version row store with
/// snapshot visibility and commit-LSN ordering — the model chosen in <c>docs/storage/MVCC_ENGINE_DESIGN.md</c>.
/// <para>
/// Deliberately NOT wired into the engine (<see cref="SharpCoreDB.Interfaces.IStorageEngine"/> is record-oriented and
/// single-transaction): this type exists to prove the visibility and conflict rules in-process and across a reopen,
/// before anything in the production storage layer is touched.
/// </para>
/// <list type="bullet">
/// <item>A transaction takes <c>SnapshotLsn = max committed LSN</c> at begin. It never blocks on a writer.</item>
/// <item>Every write appends a version; nothing is modified in place. A version becomes visible at its commit LSN and
/// stops being visible to later snapshots when its successor commits (<c>EndLsn</c>).</item>
/// <item>Two writers of <b>different rows</b> never touch each other. Two writers of <b>the same row</b>: the second is
/// refused with <see cref="MvccWriteConflictException"/> (first-committer-wins) — the conflict is confined to that row.</item>
/// <item>Commit assigns a monotonically increasing commit LSN, appends the write set and a commit record to the WAL and
/// flushes it before it returns: a returned commit is durable, an interrupted one is not visible after a reopen.</item>
/// </list>
/// </summary>
internal sealed class MvccSpikeEngine : IDisposable
{
    private readonly FileStream? _wal;

    private readonly Lock _sync = new();
    private readonly List<Version> _versions = [];
    private readonly Dictionary<(string Table, string Key), long> _rowOwners = [];
    private readonly Dictionary<long, Transaction> _open = [];

    private long _nextTxId = 1;
    private long _nextCommitLsn = 1;
    private long _lastCommitLsn;

    /// <summary>Opens the spike on a WAL file, or in memory when <paramref name="walPath"/> is <see langword="null"/>.</summary>
    /// <param name="walPath">The WAL file to append to and recover from, or <see langword="null"/> for memory only.</param>
    public MvccSpikeEngine(string? walPath = null)
    {
        if (walPath is null)
        {
            return;
        }

        if (File.Exists(walPath))
        {
            Recover(walPath);

            // A record cut in half by a kill does not end in a newline: terminate it before appending, or the next
            // record would be glued to it and lost as one malformed line.
            if (!EndsWithNewline(walPath))
            {
                File.AppendAllText(walPath, "\n");
            }
        }

        _wal = new FileStream(walPath, FileMode.Append, FileAccess.Write, FileShare.Read);
    }

    /// <summary>Gets the highest commit LSN — the snapshot a new transaction takes.</summary>
    public long LastCommitLsn
    {
        get { lock (_sync) { return _lastCommitLsn; } }
    }

    /// <summary>Gets how many versions the store holds (committed and superseded) — purge is not part of the spike.</summary>
    public int VersionCount
    {
        get { lock (_sync) { return _versions.Count; } }
    }

    /// <summary>Begins a transaction: takes the current committed watermark as its snapshot. Never blocks.</summary>
    public Transaction Begin()
    {
        lock (_sync)
        {
            var transaction = new Transaction(_nextTxId++, _lastCommitLsn);
            _open[transaction.TxId] = transaction;
            return transaction;
        }
    }

    /// <summary>
    /// Sets a row's value in <paramref name="transaction"/>: a new version, never an in-place change. A
    /// <see langword="null"/> value deletes the row. Throws <see cref="MvccWriteConflictException"/> when another open
    /// transaction already owns the row — the conflict is that row, not the store.
    /// </summary>
    /// <param name="transaction">The writing transaction.</param>
    /// <param name="table">The table.</param>
    /// <param name="key">The row key.</param>
    /// <param name="value">The value, or <see langword="null"/> to delete the row.</param>
    public void Set(Transaction transaction, string table, string key, string? value)
    {
        lock (_sync)
        {
            ThrowIfFinished(transaction);
            if (_rowOwners.TryGetValue((table, key), out var owner) && owner != transaction.TxId)
            {
                throw new MvccWriteConflictException(table, key, owner);
            }

            _rowOwners[(table, key)] = transaction.TxId;
            transaction.Writes.Add(new Version
            {
                Table = table,
                Key = key,
                Value = value,
                BeginTx = transaction.TxId,
            });
        }
    }

    /// <summary>
    /// Reads a row as <paramref name="transaction"/>'s snapshot sees it: its own uncommitted write first, then the
    /// committed version whose commit LSN is at or below the snapshot and which no later commit has superseded. A
    /// reader never waits for a writer.
    /// </summary>
    /// <param name="transaction">The reading transaction.</param>
    /// <param name="table">The table.</param>
    /// <param name="key">The row key.</param>
    /// <returns>The visible value, or <see langword="null"/> when the row does not exist for this snapshot.</returns>
    public string? Read(Transaction transaction, string table, string key)
    {
        lock (_sync)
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

            Version? visible = null;
            foreach (var version in _versions)
            {
                if (version.Table != table || version.Key != key || version.BeginLsn is not { } beginLsn)
                {
                    continue;
                }

                if (beginLsn > transaction.SnapshotLsn)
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
    }

    /// <summary>
    /// Commits <paramref name="transaction"/>: assigns the next commit LSN, appends the write set and the commit record
    /// to the WAL, flushes it to disk and only then makes the versions visible. Returns the commit LSN; when the call
    /// returns, the commit is durable.
    /// </summary>
    /// <param name="transaction">The transaction to commit.</param>
    /// <returns>The commit LSN.</returns>
    public long Commit(Transaction transaction)
    {
        lock (_sync)
        {
            ThrowIfFinished(transaction);
            var commitLsn = _nextCommitLsn++;
            WriteWal(transaction, commitLsn);
            _wal?.Flush(flushToDisk: true);
            Apply(transaction.Writes, commitLsn);
            _lastCommitLsn = commitLsn;
            Finish(transaction);
            return commitLsn;
        }
    }

    /// <summary>Rolls <paramref name="transaction"/> back: its versions are dropped and its row claims released.</summary>
    /// <param name="transaction">The transaction to roll back.</param>
    public void Rollback(Transaction transaction)
    {
        lock (_sync)
        {
            ThrowIfFinished(transaction);
            Finish(transaction);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _wal?.Dispose();
    }

    /// <summary>Makes a committed write set visible at <paramref name="commitLsn"/>: supersede, then append.</summary>
    private void Apply(List<Version> writes, long commitLsn)
    {
        foreach (var write in writes)
        {
            write.BeginLsn = commitLsn;
            foreach (var existing in _versions)
            {
                if (existing.Table == write.Table && existing.Key == write.Key && existing.EndLsn is null)
                {
                    existing.EndLsn = commitLsn;
                }
            }

            _versions.Add(write);
        }
    }

    private void Finish(Transaction transaction)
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

    private static bool EndsWithNewline(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length == 0)
        {
            return true;
        }

        stream.Seek(-1, SeekOrigin.End);
        return stream.ReadByte() == '\n';
    }

    private static void ThrowIfFinished(Transaction transaction)
    {
        if (transaction.Finished)
        {
            throw new InvalidOperationException("The transaction has already committed or rolled back.");
        }
    }

    /// <summary>Appends the write set and the commit record for <paramref name="transaction"/> to the WAL.</summary>
    private void WriteWal(Transaction transaction, long commitLsn)
    {
        if (_wal is null)
        {
            return;
        }

        var text = new StringBuilder();
        foreach (var write in transaction.Writes)
        {
            text.Append("W ").Append(transaction.TxId).Append(' ')
                .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(write.Table))).Append(' ')
                .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(write.Key))).Append(' ')
                .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(write.Value ?? string.Empty))).Append(' ')
                .Append(write.Value is null ? '0' : '1').Append('\n');
        }

        text.Append("C ").Append(transaction.TxId).Append(' ').Append(commitLsn).Append('\n');
        var bytes = Encoding.UTF8.GetBytes(text.ToString());
        _wal.Write(bytes, 0, bytes.Length);
    }

    /// <summary>
    /// Replays a WAL: a torn record (crash mid-write) is discarded, a transaction without a commit record is ignored —
    /// its writes never became acknowledged — and a committed one is applied with its commit LSN, the same visibility
    /// rule as a live commit.
    /// </summary>
    private void Recover(string walPath)
    {
        var text = File.ReadAllText(walPath, Encoding.UTF8);
        var pending = new Dictionary<long, List<Version>>();
        long highestCommitted = 0;

        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split(' ');
            if (parts.Length == 0 || parts[0].Length == 0)
            {
                continue;
            }

            if (parts[0] == "W" && parts.Length == 6 &&
                long.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var writeTx))
            {
                if (!pending.TryGetValue(writeTx, out var writes))
                {
                    writes = [];
                    pending[writeTx] = writes;
                }

                writes.Add(new Version
                {
                    Table = Encoding.UTF8.GetString(Convert.FromBase64String(parts[2])),
                    Key = Encoding.UTF8.GetString(Convert.FromBase64String(parts[3])),
                    Value = parts[5] == "1" ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[4])) : null,
                    BeginTx = writeTx,
                });
                continue;
            }

            if (parts[0] == "C" && parts.Length == 3 &&
                long.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var commitTx) &&
                long.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, out var commitLsn) &&
                pending.TryGetValue(commitTx, out var committed))
            {
                Apply(committed, commitLsn);
                highestCommitted = Math.Max(highestCommitted, commitLsn);
                pending.Remove(commitTx);
            }
        }

        _lastCommitLsn = highestCommitted;
        _nextCommitLsn = highestCommitted + 1;
        _nextTxId = pending.Count == 0 ? 1 : pending.Keys.Max() + 1;
    }

    /// <summary>A transaction handle: identity, snapshot and its uncommitted versions.</summary>
    internal sealed class Transaction(long txId, long snapshotLsn)
    {
        /// <summary>Gets the transaction id.</summary>
        public long TxId { get; } = txId;

        /// <summary>Gets the snapshot: the committed watermark the transaction reads at.</summary>
        public long SnapshotLsn { get; } = snapshotLsn;

        /// <summary>Gets the versions this transaction has written but not committed.</summary>
        internal List<Version> Writes { get; } = [];

        /// <summary>Gets or sets a value indicating whether the transaction has finished.</summary>
        internal bool Finished { get; set; }
    }

    /// <summary>One version of a row.</summary>
    internal sealed class Version
    {
        /// <summary>Gets the table.</summary>
        public required string Table { get; init; }

        /// <summary>Gets the row key.</summary>
        public required string Key { get; init; }

        /// <summary>Gets the value, or <see langword="null"/> when the version deleted the row.</summary>
        public string? Value { get; init; }

        /// <summary>Gets the id of the transaction that wrote the version.</summary>
        public required long BeginTx { get; init; }

        /// <summary>Gets or sets the commit LSN at which the version became visible.</summary>
        public long? BeginLsn { get; set; }

        /// <summary>Gets or sets the commit LSN at which a later version superseded it.</summary>
        public long? EndLsn { get; set; }
    }
}

/// <summary>The row is owned by another open transaction: first-committer-wins, confined to that row.</summary>
public sealed class MvccWriteConflictException(string table, string key, long ownerTxId)
    : Exception($"Row {table}.{key} is being written by open transaction {ownerTxId}; the conflict is that row.")
{
    /// <summary>Gets the table of the contested row.</summary>
    public string Table { get; } = table;

    /// <summary>Gets the key of the contested row.</summary>
    public string Key { get; } = key;
}
