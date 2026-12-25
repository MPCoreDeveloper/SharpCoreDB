// <copyright file="MvccStoreTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Text;
using SharpCoreDB.Storage.Mvcc;

namespace SharpCoreDB.Tests.Mvcc;

/// <summary>
/// The proof of <see cref="MvccStore"/> — the disk-backed MVCC store of requirement R-CW
/// (<c>docs/storage/CONCURRENT_WRITERS_REQUIREMENT.md</c>, design in <c>docs/storage/MVCC_ENGINE_DESIGN.md</c>):
/// snapshot visibility, commit-LSN ordering, first-committer-wins per row, a log that survives a torn tail, and a
/// checkpoint that bounds the version count.
/// </summary>
public sealed class MvccStoreTests : IDisposable
{
    private readonly string _logPath =
        Path.Combine(Path.GetTempPath(), $"scdb_mvcc_store_{Guid.NewGuid():N}.mvcc");

    public void Dispose()
    {
        foreach (var path in new[] { _logPath, _logPath + ".compact" })
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (IOException)
            {
                // best effort
            }
        }
    }

    private static byte[]? Utf8(string? value) => value is null ? null : Encoding.UTF8.GetBytes(value);

    private static string? Text(byte[]? value) => value is null ? null : Encoding.UTF8.GetString(value);

    [Fact]
    public void R1_TwoTransactionsWritingDifferentRows_BothMakeProgressAndCommit()
    {
        using var store = new MvccStore(_logPath);
        var first = store.Begin();
        var second = store.Begin();

        // Neither write waits for the other transaction: the conflict is a row, not the store.
        store.Set(first, "jobs", "1", Utf8("claimed-by-one"));
        store.Set(second, "jobs", "2", Utf8("claimed-by-two"));

        store.Commit(first);
        store.Commit(second);

        var reader = store.Begin();
        Assert.Equal("claimed-by-one", Text(store.Read(reader, "jobs", "1")));
        Assert.Equal("claimed-by-two", Text(store.Read(reader, "jobs", "2")));
        store.Rollback(reader);
    }

    [Fact]
    public void R1_TwentyConcurrentTransactions_EachOnItsOwnRow_AllCommitAndAllAreVisible()
    {
        using var store = new MvccStore(_logPath);

        Parallel.For(0, 20, i =>
        {
            var tx = store.Begin();
            store.Set(tx, "u", i.ToString(System.Globalization.CultureInfo.InvariantCulture), Utf8("done"));
            store.Commit(tx);
        });

        var reader = store.Begin();
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal("done", Text(store.Read(reader, "u", i.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        }

        Assert.Equal(20, store.LastCommitLsn);
        store.Rollback(reader);
    }

    [Fact]
    public void R2_AReaderIsNotBlockedByAnOpenWriter_AndSeesItsSnapshot()
    {
        using var store = new MvccStore(_logPath);
        var seed = store.Begin();
        store.Set(seed, "jobs", "1", Utf8("old"));
        store.Commit(seed);

        var writer = store.Begin();
        store.Set(writer, "jobs", "1", Utf8("new")); // open, not committed

        // The reader does not wait for the writer, and sees the committed value of its snapshot.
        var reader = store.Begin();
        Assert.Equal("old", Text(store.Read(reader, "jobs", "1")));

        store.Commit(writer);

        // The reader's snapshot was taken before that commit: it still sees the old version.
        Assert.Equal("old", Text(store.Read(reader, "jobs", "1")));

        // A transaction begun after the commit sees the new one.
        var after = store.Begin();
        Assert.Equal("new", Text(store.Read(after, "jobs", "1")));

        store.Rollback(after);
        store.Rollback(reader);
    }

    [Fact]
    public void R3_CommitOfOneTransaction_DoesNotWaitForAnotherOpenTransaction()
    {
        using var store = new MvccStore(_logPath);
        var open = store.Begin();
        store.Set(open, "jobs", "1", Utf8("still-open")); // holds row 1, uncommitted

        // A second transaction writes another row and commits while the first is still open.
        var second = store.Begin();
        store.Set(second, "jobs", "2", Utf8("committed"));
        var commitLsn = store.Commit(second);

        Assert.True(commitLsn > 0);
        var reader = store.Begin();
        Assert.Equal("committed", Text(store.Read(reader, "jobs", "2")));
        Assert.Null(store.Read(reader, "jobs", "1")); // the open transaction's write is not visible

        store.Rollback(reader);
        store.Rollback(open);
    }

    [Fact]
    public void R4_WritersOfTheSameRow_ConflictIsConfinedToThatRow()
    {
        using var store = new MvccStore(_logPath);
        var first = store.Begin();
        store.Set(first, "jobs", "1", Utf8("one"));

        var second = store.Begin();
        var conflict = Assert.Throws<MvccWriteConflictException>(() => store.Set(second, "jobs", "1", Utf8("two")));
        Assert.Equal("jobs", conflict.Table);
        Assert.Equal("1", conflict.Key);

        // The same transaction still writes any other row, and the store is not blocked.
        store.Set(second, "jobs", "2", Utf8("two"));
        store.Commit(second);

        // Once the first transaction ends, the row is free again — the refusal rolled nothing back.
        store.Rollback(first);
        var third = store.Begin();
        store.Set(third, "jobs", "1", Utf8("three"));
        store.Commit(third);

        var reader = store.Begin();
        Assert.Equal("three", Text(store.Read(reader, "jobs", "1")));
        Assert.Equal("two", Text(store.Read(reader, "jobs", "2")));
        store.Rollback(reader);
    }

    [Fact]
    public void Rollback_DiscardsTheWrites_AndReleasesTheRow()
    {
        using var store = new MvccStore(_logPath);
        var seed = store.Begin();
        store.Set(seed, "jobs", "1", Utf8("old"));
        store.Commit(seed);
        var versionsAfterSeed = store.VersionCount;

        var writer = store.Begin();
        store.Set(writer, "jobs", "1", Utf8("rolled-back"));
        Assert.Equal("rolled-back", Text(store.Read(writer, "jobs", "1"))); // reads its own write
        store.Rollback(writer);

        Assert.Equal(versionsAfterSeed, store.VersionCount);
        Assert.Equal(0, store.OpenTransactions);
        var reader = store.Begin();
        Assert.Equal("old", Text(store.Read(reader, "jobs", "1")));
        store.Rollback(reader);
    }

    [Fact]
    public void Delete_IsAVersion_SoAnEarlierSnapshotStillSeesTheRow()
    {
        using var store = new MvccStore(_logPath);
        var seed = store.Begin();
        store.Set(seed, "jobs", "1", Utf8("row"));
        store.Commit(seed);

        var beforeDelete = store.Begin();
        var deleter = store.Begin();
        store.Set(deleter, "jobs", "1", null);
        store.Commit(deleter);

        var afterDelete = store.Begin();
        Assert.Null(store.Read(afterDelete, "jobs", "1"));
        Assert.Equal("row", Text(store.Read(beforeDelete, "jobs", "1"))); // its snapshot is older than the delete

        store.Rollback(beforeDelete);
        store.Rollback(afterDelete);
    }

    [Fact]
    public void Reopen_AfterADelete_StillSeesTheRowAsDeleted()
    {
        using (var store = new MvccStore(_logPath))
        {
            var seed = store.Begin();
            store.Set(seed, "jobs", "1", Utf8("row"));
            store.Commit(seed);
            var deleter = store.Begin();
            store.Set(deleter, "jobs", "1", null);
            store.Commit(deleter);
        }

        using var reopened = new MvccStore(_logPath);
        var reader = reopened.Begin();
        Assert.Null(reopened.Read(reader, "jobs", "1"));
        reopened.Rollback(reader);
    }

    [Fact]
    public void Reopen_AppliesCommitsInLsnOrder_SoTheLatestVersionWins()
    {
        using (var store = new MvccStore(_logPath))
        {
            for (int i = 0; i < 3; i++)
            {
                var tx = store.Begin();
                store.Set(tx, "jobs", "1", Utf8($"v{i}"));
                store.Commit(tx);
            }

            var open = store.Begin();
            store.Set(open, "jobs", "1", Utf8("never-committed"));
            // Disposed with `open` still open: exactly what a kill leaves behind.
        }

        using var reopened = new MvccStore(_logPath);
        Assert.Equal(3, reopened.LastCommitLsn);
        Assert.Equal(3, reopened.VersionCount);
        var reader = reopened.Begin();
        Assert.Equal("v2", Text(reopened.Read(reader, "jobs", "1")));
        reopened.Rollback(reader);

        // The log stays usable after the recovery: a further commit survives the next reopen.
        var next = reopened.Begin();
        reopened.Set(next, "jobs", "1", Utf8("v3"));
        reopened.Commit(next);
        Assert.Equal(4, reopened.LastCommitLsn);
    }

    [Fact]
    public void Reopen_ATornLastRecord_IsDiscarded_AndTheStoreStillOpens()
    {
        using (var store = new MvccStore(_logPath))
        {
            var first = store.Begin();
            store.Set(first, "jobs", "1", Utf8("kept"));
            store.Commit(first);
        }

        // A record header that promises 64 payload bytes with only 3 bytes behind it: the tail of a record cut by a kill.
        long cleanLength = new FileInfo(_logPath).Length;
        using (var stream = new FileStream(_logPath, FileMode.Open, FileAccess.Write))
        {
            stream.Seek(0, SeekOrigin.End);
            stream.Write([64, 0, 0, 0, 1, 2, 3]);
        }

        Assert.True(new FileInfo(_logPath).Length > cleanLength);

        using var reopened = new MvccStore(_logPath);
        Assert.Equal(cleanLength, new FileInfo(_logPath).Length); // the torn tail is truncated
        Assert.Equal(1, reopened.LastCommitLsn);
        var reader = reopened.Begin();
        Assert.Equal("kept", Text(reopened.Read(reader, "jobs", "1")));
        reopened.Rollback(reader);

        // A commit after the truncation is a clean append and survives its own reopen.
        var next = reopened.Begin();
        reopened.Set(next, "jobs", "2", Utf8("after-recovery"));
        reopened.Commit(next);
    }

    [Fact]
    public void Reopen_AfterATornTailRecovery_TheNextCommitIsOnDiskToo()
    {
        using (var first = new MvccStore(_logPath))
        {
            var committed = first.Begin();
            first.Set(committed, "jobs", "1", Utf8("acknowledged"));
            first.Commit(committed);
        }

        using (var stream = new FileStream(_logPath, FileMode.Open, FileAccess.Write))
        {
            stream.Seek(0, SeekOrigin.End);
            stream.Write([64, 0, 0, 0, 1, 2, 3]); // torn record
        }

        using (var recovered = new MvccStore(_logPath))
        {
            var next = recovered.Begin();
            recovered.Set(next, "jobs", "2", Utf8("after-recovery"));
            recovered.Commit(next);
        }

        using var third = new MvccStore(_logPath);
        Assert.Equal(2, third.LastCommitLsn);
        var reader = third.Begin();
        Assert.Equal("acknowledged", Text(third.Read(reader, "jobs", "1")));
        Assert.Equal("after-recovery", Text(third.Read(reader, "jobs", "2")));
        third.Rollback(reader);
    }

    [Fact]
    public void Crash_ACommittedTransactionIsOnDisk_AnOpenOneIsNot()
    {
        // A kill -9 leaves the log as it stands: a commit that returned (flushed) is there, an open transaction never
        // wrote a record. Dropping the instance with the transaction still open is the whole crash here.
        using (var first = new MvccStore(_logPath))
        {
            var committed = first.Begin();
            first.Set(committed, "jobs", "1", Utf8("acknowledged"));
            first.Commit(committed);

            var open = first.Begin();
            first.Set(open, "jobs", "2", Utf8("never-committed"));
        }

        using var reopened = new MvccStore(_logPath);
        Assert.Equal(1, reopened.LastCommitLsn);
        var reader = reopened.Begin();
        Assert.Equal("acknowledged", Text(reopened.Read(reader, "jobs", "1")));
        Assert.Null(reopened.Read(reader, "jobs", "2"));
        reopened.Rollback(reader);
    }

    [Fact]
    public void Reopen_ACorruptedRecord_IsRejectedByItsChecksum()
    {
        using (var store = new MvccStore(_logPath))
        {
            var first = store.Begin();
            store.Set(first, "jobs", "1", Utf8("aaaa"));
            store.Commit(first);
        }

        // Flip one payload byte in place: the length is intact, the checksum is not.
        var bytes = File.ReadAllBytes(_logPath);
        bytes[6] ^= 0xFF;
        File.WriteAllBytes(_logPath, bytes);

        using var reopened = new MvccStore(_logPath);
        Assert.Equal(0, reopened.LastCommitLsn);
        var reader = reopened.Begin();
        Assert.Null(reopened.Read(reader, "jobs", "1"));
        reopened.Rollback(reader);
    }

    [Fact]
    public void Reopen_RestoresManyRows()
    {
        const int RowCount = 250;
        using (var store = new MvccStore(_logPath))
        {
            var tx = store.Begin();
            for (int i = 0; i < RowCount; i++)
            {
                store.Set(tx, "u", i.ToString(System.Globalization.CultureInfo.InvariantCulture), Utf8($"name-{i}"));
            }

            store.Commit(tx);
        }

        using var reopened = new MvccStore(_logPath);
        Assert.Equal(RowCount, reopened.VersionCount);
        var reader = reopened.Begin();
        Assert.Equal("name-0", Text(reopened.Read(reader, "u", "0")));
        Assert.Equal("name-249", Text(reopened.Read(reader, "u", "249")));
        Assert.Null(reopened.Read(reader, "u", "250"));
        reopened.Rollback(reader);
    }

    [Fact]
    public void Checkpoint_CompactsTheLogToTheLiveRows()
    {
        using var store = new MvccStore(_logPath);
        var seed = store.Begin();
        store.Set(seed, "jobs", "1", Utf8("v0"));
        store.Set(seed, "jobs", "2", Utf8("gone"));
        store.Set(seed, "jobs", "3", Utf8("stay"));
        store.Commit(seed);

        for (int i = 1; i <= 2; i++)
        {
            var update = store.Begin();
            store.Set(update, "jobs", "1", Utf8($"v{i}"));
            store.Commit(update);
        }

        var delete = store.Begin();
        store.Set(delete, "jobs", "2", null);
        store.Commit(delete);

        Assert.Equal(6, store.VersionCount); // 3 + 2 superseding versions + 1 tombstone
        long lengthBefore = new FileInfo(_logPath).Length;

        var checkpointLsn = store.Checkpoint();

        Assert.Equal(5, checkpointLsn); // four commits happened, so the next LSN was 5
        Assert.Equal(5, store.LastCommitLsn);
        Assert.Equal(2, store.VersionCount); // row 1 (live), row 3 (live); the tombstone is dropped
        Assert.True(new FileInfo(_logPath).Length < lengthBefore);
        Assert.False(File.Exists(_logPath + ".compact"));

        var reader = store.Begin();
        Assert.Equal("v2", Text(store.Read(reader, "jobs", "1")));
        Assert.Null(store.Read(reader, "jobs", "2"));
        Assert.Equal("stay", Text(store.Read(reader, "jobs", "3")));
        store.Rollback(reader);

        // The store keeps working on the compacted log.
        var next = store.Begin();
        store.Set(next, "jobs", "1", Utf8("v3"));
        store.Commit(next);
        Assert.Equal(6, store.LastCommitLsn);
    }

    [Fact]
    public void Checkpoint_StateAndLsnSurviveReopen()
    {
        using (var store = new MvccStore(_logPath))
        {
            var tx = store.Begin();
            store.Set(tx, "jobs", "1", Utf8("a"));
            store.Set(tx, "jobs", "2", Utf8("b"));
            store.Commit(tx);
            store.Checkpoint();
        }

        using var reopened = new MvccStore(_logPath);
        Assert.Equal(2, reopened.LastCommitLsn);
        Assert.Equal(2, reopened.VersionCount);
        var reader = reopened.Begin();
        Assert.Equal("a", Text(reopened.Read(reader, "jobs", "1")));
        Assert.Equal("b", Text(reopened.Read(reader, "jobs", "2")));
        reopened.Rollback(reader);

        var next = reopened.Begin();
        reopened.Set(next, "jobs", "3", Utf8("c"));
        reopened.Commit(next);
        Assert.Equal(3, reopened.LastCommitLsn);
    }

    [Fact]
    public void Checkpoint_WithAnOpenTransaction_RunsAndKeepsWhatItReads()
    {
        using var store = new MvccStore(_logPath);
        var seed = store.Begin();
        store.Set(seed, "jobs", "1", Utf8("v1"));
        store.Commit(seed);

        var open = store.Begin(); // snapshot 1: reads v1
        var update = store.Begin();
        store.Set(update, "jobs", "1", Utf8("v2"));
        store.Commit(update);
        store.Set(open, "jobs", "2", Utf8("x")); // the open transaction's own write

        var checkpointLsn = store.Checkpoint(); // a checkpoint with a transaction open: phase 2b-1

        Assert.Equal(3, checkpointLsn);
        Assert.Equal("v1", Text(store.Read(open, "jobs", "1"))); // repeatable read across the checkpoint
        Assert.Equal("x", Text(store.Read(open, "jobs", "2")));
        store.Commit(open);

        var after = store.Begin();
        Assert.Equal("v2", Text(store.Read(after, "jobs", "1")));
        Assert.Equal("x", Text(store.Read(after, "jobs", "2")));
        store.Rollback(after);
    }

    [Fact]
    public void Checkpoint_WithASnapshotLease_KeepsTheLeaseVersion_AndTheLogReopensToTheLiveState()
    {
        using (var store = new MvccStore(_logPath))
        {
            var seed = store.Begin();
            store.Set(seed, "jobs", "1", Utf8("a"));
            store.Commit(seed); // lsn 1

            using (var lease = store.AcquireSnapshot())
            {
                var update = store.Begin();
                store.Set(update, "jobs", "1", Utf8("b"));
                store.Commit(update); // lsn 2

                var checkpointLsn = store.Checkpoint();

                Assert.Equal(3, checkpointLsn);
                Assert.Equal(2, store.VersionCount); // the lease's version and the live one
                Assert.Equal("a", Text(lease.Read("jobs", "1"))); // the lease still reads its snapshot
                var reader = store.Begin();
                Assert.Equal("b", Text(store.Read(reader, "jobs", "1")));
                store.Rollback(reader);
            }
        }

        using var reopened = new MvccStore(_logPath);
        Assert.Equal(3, reopened.LastCommitLsn);
        var after = reopened.Begin();
        Assert.Equal("b", Text(reopened.Read(after, "jobs", "1")));
        reopened.Rollback(after);
    }

    [Fact]
    public void Checkpoint_OnAnEmptyStore_KeepsTheWatermarkAcrossReopen()
    {
        using (var store = new MvccStore(_logPath))
        {
            Assert.Equal(1, store.Checkpoint());
            Assert.Equal(1, store.LastCommitLsn);
        }

        using (var reopened = new MvccStore(_logPath))
        {
            Assert.Equal(1, reopened.LastCommitLsn);
            Assert.Equal(0, reopened.VersionCount);

            // A commit with no writes still advances the watermark.
            var empty = reopened.Begin();
            Assert.Equal(2, reopened.Commit(empty));
        }

        using var third = new MvccStore(_logPath);
        Assert.Equal(2, third.LastCommitLsn);
        Assert.Equal(0, third.VersionCount);
    }

    [Fact]
    public void SnapshotLease_ReadsTheCommittedStateAtItsMoment_AndPinsTheHorizon()
    {
        using var store = new MvccStore(_logPath);
        var first = store.Begin();
        store.Set(first, "jobs", "1", Utf8("a"));
        store.Commit(first);

        var lease = store.AcquireSnapshot();
        var writer = store.Begin();
        store.Set(writer, "jobs", "1", Utf8("b"));
        Assert.Equal("a", Text(lease.Read("jobs", "1"))); // a writer's uncommitted version is never visible
        store.Commit(writer);

        Assert.Equal("a", Text(lease.Read("jobs", "1"))); // committed after the lease: the lease keeps its snapshot
        Assert.Equal(1, store.OldestActiveSnapshot);      // the lease pins the horizon at its commit LSN

        lease.Dispose();
        Assert.Equal(2, store.OldestActiveSnapshot);
        Assert.Equal("b", Text(store.ReadAt(store.LastCommitLsn, "jobs", "1")));
    }

    [Fact]
    public void Purge_DropsOnlyTheVersionsNoSnapshotCanSee()
    {
        using var store = new MvccStore(_logPath);
        var seed = store.Begin();
        store.Set(seed, "jobs", "1", Utf8("v1"));
        store.Set(seed, "jobs", "2", Utf8("x"));
        store.Commit(seed); // lsn 1

        var second = store.Begin();
        store.Set(second, "jobs", "1", Utf8("v2"));
        store.Commit(second); // lsn 2

        var lease = store.AcquireSnapshot(); // pins snapshot 2
        var third = store.Begin();
        store.Set(third, "jobs", "1", Utf8("v3"));
        store.Set(third, "jobs", "2", null); // a tombstone
        store.Commit(third); // lsn 3

        Assert.Equal(5, store.VersionCount);

        // The lease still reads v2: v1 (superseded at LSN 2, at or below the horizon) is the only version no snapshot
        // can see any more.
        Assert.Equal(1, store.Purge());
        Assert.Equal(4, store.VersionCount);
        Assert.Equal("v2", Text(lease.Read("jobs", "1")));

        lease.Dispose();

        // No snapshot is older than the last commit now: v2, x and the whole tombstone chain can go.
        Assert.Equal(3, store.Purge());
        Assert.Equal(1, store.VersionCount);
        var reader = store.Begin();
        Assert.Equal("v3", Text(store.Read(reader, "jobs", "1")));
        Assert.Null(store.Read(reader, "jobs", "2"));
        store.Rollback(reader);
    }
}
