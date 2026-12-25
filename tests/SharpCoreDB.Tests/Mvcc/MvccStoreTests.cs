// <copyright file="MvccStoreTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Text;
using Microsoft.Extensions.DependencyInjection;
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

    /// <summary>A reader's view of the newest committed state: one fresh snapshot, the shape a plain SELECT takes (R2).</summary>
    private static string? ReadAtLatest(IMvccStore store, string table, string key)
    {
        using var snapshot = store.AcquireSnapshot();
        return Text(snapshot.Read(table, key));
    }

    [Fact]
    public void R1_TwoTransactionsWritingDifferentRows_BothMakeProgressAndCommit()
    {
        using var store = new MvccStore(_logPath);
        var first = store.Begin();
        var second = store.Begin();

        // Neither write waits for the other transaction: the conflict is a row, not the store.
        first.Write("jobs", "1", Utf8("claimed-by-one"));
        second.Write("jobs", "2", Utf8("claimed-by-two"));

        first.Commit();
        second.Commit();

        var reader = store.Begin();
        Assert.Equal("claimed-by-one", Text(reader.Read("jobs", "1")));
        Assert.Equal("claimed-by-two", Text(reader.Read("jobs", "2")));
        reader.Rollback();
    }

    [Fact]
    public void R1_TwentyConcurrentTransactions_EachOnItsOwnRow_AllCommitAndAllAreVisible()
    {
        using var store = new MvccStore(_logPath);

        Parallel.For(0, 20, i =>
        {
            var tx = store.Begin();
            tx.Write("u", i.ToString(System.Globalization.CultureInfo.InvariantCulture), Utf8("done"));
            tx.Commit();
        });

        var reader = store.Begin();
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal("done", Text(reader.Read("u", i.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        }

        Assert.Equal(20, store.LastCommitLsn);
        reader.Rollback();
    }

    [Fact]
    public void R2_AReaderIsNotBlockedByAnOpenWriter_AndSeesItsSnapshot()
    {
        using var store = new MvccStore(_logPath);
        var seed = store.Begin();
        seed.Write("jobs", "1", Utf8("old"));
        seed.Commit();

        var writer = store.Begin();
        writer.Write("jobs", "1", Utf8("new")); // open, not committed

        // The reader does not wait for the writer, and sees the committed value of its snapshot.
        var reader = store.Begin();
        Assert.Equal("old", Text(reader.Read("jobs", "1")));

        writer.Commit();

        // The reader's snapshot was taken before that commit: it still sees the old version.
        Assert.Equal("old", Text(reader.Read("jobs", "1")));

        // A transaction begun after the commit sees the new one.
        var after = store.Begin();
        Assert.Equal("new", Text(after.Read("jobs", "1")));

        after.Rollback();
        reader.Rollback();
    }

    [Fact]
    public void R3_CommitOfOneTransaction_DoesNotWaitForAnotherOpenTransaction()
    {
        using var store = new MvccStore(_logPath);
        var open = store.Begin();
        open.Write("jobs", "1", Utf8("still-open")); // holds row 1, uncommitted

        // A second transaction writes another row and commits while the first is still open.
        var second = store.Begin();
        second.Write("jobs", "2", Utf8("committed"));
        var commitLsn = second.Commit();

        Assert.True(commitLsn > 0);
        var reader = store.Begin();
        Assert.Equal("committed", Text(reader.Read("jobs", "2")));
        Assert.Null(reader.Read("jobs", "1")); // the open transaction's write is not visible

        reader.Rollback();
        open.Rollback();
    }

    [Fact]
    public void R4_WritersOfTheSameRow_ConflictIsConfinedToThatRow()
    {
        using var store = new MvccStore(_logPath);
        var first = store.Begin();
        first.Write("jobs", "1", Utf8("one"));

        var second = store.Begin();
        var conflict = Assert.Throws<MvccWriteConflictException>(() => second.Write("jobs", "1", Utf8("two")));
        Assert.Equal("jobs", conflict.Table);
        Assert.Equal("1", conflict.Key);

        // The same transaction still writes any other row, and the store is not blocked.
        second.Write("jobs", "2", Utf8("two"));
        second.Commit();

        // Once the first transaction ends, the row is free again — the refusal rolled nothing back.
        first.Rollback();
        var third = store.Begin();
        third.Write("jobs", "1", Utf8("three"));
        third.Commit();

        var reader = store.Begin();
        Assert.Equal("three", Text(reader.Read("jobs", "1")));
        Assert.Equal("two", Text(reader.Read("jobs", "2")));
        reader.Rollback();
    }

    [Fact]
    public void R4_ACommittedWrite_IsNotOverwrittenByATransactionWithAnOlderSnapshot()
    {
        // Issue #917, the reporter's real-server A/B table: A commits its claim while B is still open on the
        // snapshot from before that commit. B's write of the same row must be refused — checking only the open
        // holders let B commit over A, and A's committed claim was gone (two workers, one job).
        using var store = new MvccStore(_logPath);
        var seed = store.Begin();
        seed.Write("jobs", "1", Utf8("pending"));
        seed.Write("jobs", "2", Utf8("pending"));
        seed.Commit();

        var a = store.Begin();
        var b = store.Begin();                          // B's snapshot predates A's commit
        var aId = a.Id;

        a.Write("jobs", "1", Utf8("claimed-by-a"));
        a.Commit();

        var conflict = Assert.Throws<MvccWriteConflictException>(() => b.Write("jobs", "1", Utf8("claimed-by-b")));
        Assert.Equal("jobs", conflict.Table);
        Assert.Equal("1", conflict.Key);
        Assert.True(conflict.OwnerCommitted);
        Assert.Equal(aId, conflict.OwnerTransactionId);

        // The refusal is the row only: B keeps the other row it wrote and commits.
        b.Write("jobs", "2", Utf8("claimed-by-b"));
        b.Commit();

        // A's committed claim survived, and a transaction begun after the conflict sees it and may take the row.
        Assert.Equal("claimed-by-a", ReadAtLatest(store, "jobs", "1"));
        Assert.Equal("claimed-by-b", ReadAtLatest(store, "jobs", "2"));
        var retry = store.Begin();
        Assert.Equal("claimed-by-a", Text(retry.Read("jobs", "1")));
        retry.Write("jobs", "1", Utf8("claimed-by-retry"));
        retry.Commit();
        Assert.Equal("claimed-by-retry", ReadAtLatest(store, "jobs", "1"));
    }

    [Fact]
    public void R4_ACommittedDelete_IsNotResurrectedByATransactionWithAnOlderSnapshot()
    {
        // The tombstone is a version too: a writer whose snapshot predates the commit that deleted the row would
        // bring it back, so the delete conflicts like any other committed change.
        using var store = new MvccStore(_logPath);
        var seed = store.Begin();
        seed.Write("jobs", "1", Utf8("pending"));
        seed.Commit();

        var oldest = store.Begin();
        var deleter = store.Begin();
        deleter.Write("jobs", "1", null);
        deleter.Commit();

        var conflict = Assert.Throws<MvccWriteConflictException>(() => oldest.Write("jobs", "1", Utf8("resurrected")));
        Assert.True(conflict.OwnerCommitted);
        oldest.Rollback();

        Assert.Null(ReadAtLatest(store, "jobs", "1"));
        var after = store.Begin();
        after.Write("jobs", "1", Utf8("re-inserted"));
        after.Commit();
        Assert.Equal("re-inserted", ReadAtLatest(store, "jobs", "1"));
    }

    [Fact]
    public void Rollback_DiscardsTheWrites_AndReleasesTheRow()
    {
        using var store = new MvccStore(_logPath);
        var seed = store.Begin();
        seed.Write("jobs", "1", Utf8("old"));
        seed.Commit();
        var versionsAfterSeed = store.VersionCount;

        var writer = store.Begin();
        writer.Write("jobs", "1", Utf8("rolled-back"));
        Assert.Equal("rolled-back", Text(writer.Read("jobs", "1"))); // reads its own write
        writer.Rollback();

        Assert.Equal(versionsAfterSeed, store.VersionCount);
        Assert.Equal(0, store.OpenTransactions);
        var reader = store.Begin();
        Assert.Equal("old", Text(reader.Read("jobs", "1")));
        reader.Rollback();
    }

    [Fact]
    public void Delete_IsAVersion_SoAnEarlierSnapshotStillSeesTheRow()
    {
        using var store = new MvccStore(_logPath);
        var seed = store.Begin();
        seed.Write("jobs", "1", Utf8("row"));
        seed.Commit();

        var beforeDelete = store.Begin();
        var deleter = store.Begin();
        deleter.Write("jobs", "1", null);
        deleter.Commit();

        var afterDelete = store.Begin();
        Assert.Null(afterDelete.Read("jobs", "1"));
        Assert.Equal("row", Text(beforeDelete.Read("jobs", "1"))); // its snapshot is older than the delete

        beforeDelete.Rollback();
        afterDelete.Rollback();
    }

    [Fact]
    public void Reopen_AfterADelete_StillSeesTheRowAsDeleted()
    {
        using (var store = new MvccStore(_logPath))
        {
            var seed = store.Begin();
            seed.Write("jobs", "1", Utf8("row"));
            seed.Commit();
            var deleter = store.Begin();
            deleter.Write("jobs", "1", null);
            deleter.Commit();
        }

        using var reopened = new MvccStore(_logPath);
        var reader = reopened.Begin();
        Assert.Null(reader.Read("jobs", "1"));
        reader.Rollback();
    }

    [Fact]
    public void Reopen_AppliesCommitsInLsnOrder_SoTheLatestVersionWins()
    {
        using (var store = new MvccStore(_logPath))
        {
            for (int i = 0; i < 3; i++)
            {
                var tx = store.Begin();
                tx.Write("jobs", "1", Utf8($"v{i}"));
                tx.Commit();
            }

            var open = store.Begin();
            open.Write("jobs", "1", Utf8("never-committed"));
            // Disposed with `open` still open: exactly what a kill leaves behind.
        }

        using var reopened = new MvccStore(_logPath);
        Assert.Equal(3, reopened.LastCommitLsn);
        Assert.Equal(3, reopened.VersionCount);
        var reader = reopened.Begin();
        Assert.Equal("v2", Text(reader.Read("jobs", "1")));
        reader.Rollback();

        // The log stays usable after the recovery: a further commit survives the next reopen.
        var next = reopened.Begin();
        next.Write("jobs", "1", Utf8("v3"));
        next.Commit();
        Assert.Equal(4, reopened.LastCommitLsn);
    }

    [Fact]
    public void Reopen_ATornLastRecord_IsDiscarded_AndTheStoreStillOpens()
    {
        using (var store = new MvccStore(_logPath))
        {
            var first = store.Begin();
            first.Write("jobs", "1", Utf8("kept"));
            first.Commit();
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
        Assert.Equal("kept", Text(reader.Read("jobs", "1")));
        reader.Rollback();

        // A commit after the truncation is a clean append and survives its own reopen.
        var next = reopened.Begin();
        next.Write("jobs", "2", Utf8("after-recovery"));
        next.Commit();
    }

    [Fact]
    public void Reopen_AfterATornTailRecovery_TheNextCommitIsOnDiskToo()
    {
        using (var first = new MvccStore(_logPath))
        {
            var committed = first.Begin();
            committed.Write("jobs", "1", Utf8("acknowledged"));
            committed.Commit();
        }

        using (var stream = new FileStream(_logPath, FileMode.Open, FileAccess.Write))
        {
            stream.Seek(0, SeekOrigin.End);
            stream.Write([64, 0, 0, 0, 1, 2, 3]); // torn record
        }

        using (var recovered = new MvccStore(_logPath))
        {
            var next = recovered.Begin();
            next.Write("jobs", "2", Utf8("after-recovery"));
            next.Commit();
        }

        using var third = new MvccStore(_logPath);
        Assert.Equal(2, third.LastCommitLsn);
        var reader = third.Begin();
        Assert.Equal("acknowledged", Text(reader.Read("jobs", "1")));
        Assert.Equal("after-recovery", Text(reader.Read("jobs", "2")));
        reader.Rollback();
    }

    [Fact]
    public void Crash_ACommittedTransactionIsOnDisk_AnOpenOneIsNot()
    {
        // A kill -9 leaves the log as it stands: a commit that returned (flushed) is there, an open transaction never
        // wrote a record. Dropping the instance with the transaction still open is the whole crash here.
        using (var first = new MvccStore(_logPath))
        {
            var committed = first.Begin();
            committed.Write("jobs", "1", Utf8("acknowledged"));
            committed.Commit();

            var open = first.Begin();
            open.Write("jobs", "2", Utf8("never-committed"));
        }

        using var reopened = new MvccStore(_logPath);
        Assert.Equal(1, reopened.LastCommitLsn);
        var reader = reopened.Begin();
        Assert.Equal("acknowledged", Text(reader.Read("jobs", "1")));
        Assert.Null(reader.Read("jobs", "2"));
        reader.Rollback();
    }

    [Fact]
    public void Reopen_ACorruptedRecord_IsRejectedByItsChecksum()
    {
        using (var store = new MvccStore(_logPath))
        {
            var first = store.Begin();
            first.Write("jobs", "1", Utf8("aaaa"));
            first.Commit();
        }

        // Flip one payload byte in place: the length is intact, the checksum is not.
        var bytes = File.ReadAllBytes(_logPath);
        bytes[6] ^= 0xFF;
        File.WriteAllBytes(_logPath, bytes);

        using var reopened = new MvccStore(_logPath);
        Assert.Equal(0, reopened.LastCommitLsn);
        var reader = reopened.Begin();
        Assert.Null(reader.Read("jobs", "1"));
        reader.Rollback();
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
                tx.Write("u", i.ToString(System.Globalization.CultureInfo.InvariantCulture), Utf8($"name-{i}"));
            }

            tx.Commit();
        }

        using var reopened = new MvccStore(_logPath);
        Assert.Equal(RowCount, reopened.VersionCount);
        var reader = reopened.Begin();
        Assert.Equal("name-0", Text(reader.Read("u", "0")));
        Assert.Equal("name-249", Text(reader.Read("u", "249")));
        Assert.Null(reader.Read("u", "250"));
        reader.Rollback();
    }

    [Fact]
    public void Checkpoint_CompactsTheLogToTheLiveRows()
    {
        using var store = new MvccStore(_logPath);
        var seed = store.Begin();
        seed.Write("jobs", "1", Utf8("v0"));
        seed.Write("jobs", "2", Utf8("gone"));
        seed.Write("jobs", "3", Utf8("stay"));
        seed.Commit();

        for (int i = 1; i <= 2; i++)
        {
            var update = store.Begin();
            update.Write("jobs", "1", Utf8($"v{i}"));
            update.Commit();
        }

        var delete = store.Begin();
        delete.Write("jobs", "2", null);
        delete.Commit();

        Assert.Equal(6, store.VersionCount); // 3 + 2 superseding versions + 1 tombstone
        long lengthBefore = new FileInfo(_logPath).Length;

        var checkpointLsn = store.Checkpoint();

        Assert.Equal(5, checkpointLsn); // four commits happened, so the next LSN was 5
        Assert.Equal(5, store.LastCommitLsn);
        Assert.Equal(2, store.VersionCount); // row 1 (live), row 3 (live); the tombstone is dropped
        Assert.True(new FileInfo(_logPath).Length < lengthBefore);
        Assert.False(File.Exists(_logPath + ".compact"));

        var reader = store.Begin();
        Assert.Equal("v2", Text(reader.Read("jobs", "1")));
        Assert.Null(reader.Read("jobs", "2"));
        Assert.Equal("stay", Text(reader.Read("jobs", "3")));
        reader.Rollback();

        // The store keeps working on the compacted log.
        var next = store.Begin();
        next.Write("jobs", "1", Utf8("v3"));
        next.Commit();
        Assert.Equal(6, store.LastCommitLsn);
    }

    [Fact]
    public void Checkpoint_StateAndLsnSurviveReopen()
    {
        using (var store = new MvccStore(_logPath))
        {
            var tx = store.Begin();
            tx.Write("jobs", "1", Utf8("a"));
            tx.Write("jobs", "2", Utf8("b"));
            tx.Commit();
            store.Checkpoint();
        }

        using var reopened = new MvccStore(_logPath);
        Assert.Equal(2, reopened.LastCommitLsn);
        Assert.Equal(2, reopened.VersionCount);
        var reader = reopened.Begin();
        Assert.Equal("a", Text(reader.Read("jobs", "1")));
        Assert.Equal("b", Text(reader.Read("jobs", "2")));
        reader.Rollback();

        var next = reopened.Begin();
        next.Write("jobs", "3", Utf8("c"));
        next.Commit();
        Assert.Equal(3, reopened.LastCommitLsn);
    }

    [Fact]
    public void Checkpoint_WithAnOpenTransaction_RunsAndKeepsWhatItReads()
    {
        using var store = new MvccStore(_logPath);
        var seed = store.Begin();
        seed.Write("jobs", "1", Utf8("v1"));
        seed.Commit();

        var open = store.Begin(); // snapshot 1: reads v1
        var update = store.Begin();
        update.Write("jobs", "1", Utf8("v2"));
        update.Commit();
        open.Write("jobs", "2", Utf8("x")); // the open transaction's own write

        var checkpointLsn = store.Checkpoint(); // a checkpoint with a transaction open: phase 2b-1

        Assert.Equal(3, checkpointLsn);
        Assert.Equal("v1", Text(open.Read("jobs", "1"))); // repeatable read across the checkpoint
        Assert.Equal("x", Text(open.Read("jobs", "2")));
        open.Commit();

        var after = store.Begin();
        Assert.Equal("v2", Text(after.Read("jobs", "1")));
        Assert.Equal("x", Text(after.Read("jobs", "2")));
        after.Rollback();
    }

    [Fact]
    public void Checkpoint_WithASnapshotLease_KeepsTheLeaseVersion_AndTheLogReopensToTheLiveState()
    {
        using (var store = new MvccStore(_logPath))
        {
            var seed = store.Begin();
            seed.Write("jobs", "1", Utf8("a"));
            seed.Commit(); // lsn 1

            using (var lease = store.AcquireSnapshot())
            {
                var update = store.Begin();
                update.Write("jobs", "1", Utf8("b"));
                update.Commit(); // lsn 2

                var checkpointLsn = store.Checkpoint();

                Assert.Equal(3, checkpointLsn);
                Assert.Equal(2, store.VersionCount); // the lease's version and the live one
                Assert.Equal("a", Text(lease.Read("jobs", "1"))); // the lease still reads its snapshot
                var reader = store.Begin();
                Assert.Equal("b", Text(reader.Read("jobs", "1")));
                reader.Rollback();
            }
        }

        using var reopened = new MvccStore(_logPath);
        Assert.Equal(3, reopened.LastCommitLsn);
        var after = reopened.Begin();
        Assert.Equal("b", Text(after.Read("jobs", "1")));
        after.Rollback();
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
            Assert.Equal(2, empty.Commit());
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
        first.Write("jobs", "1", Utf8("a"));
        first.Commit();

        var lease = store.AcquireSnapshot();
        var writer = store.Begin();
        writer.Write("jobs", "1", Utf8("b"));
        Assert.Equal("a", Text(lease.Read("jobs", "1"))); // a writer's uncommitted version is never visible
        writer.Commit();

        Assert.Equal("a", Text(lease.Read("jobs", "1"))); // committed after the lease: the lease keeps its snapshot
        Assert.Equal(1, store.OldestActiveSnapshot);      // the lease pins the horizon at its commit LSN

        lease.Dispose();
        Assert.Equal(2, store.OldestActiveSnapshot);
        Assert.Equal("b", ReadAtLatest(store, "jobs", "1"));
    }

    [Fact]
    public void Purge_DropsOnlyTheVersionsNoSnapshotCanSee()
    {
        using var store = new MvccStore(_logPath);
        var seed = store.Begin();
        seed.Write("jobs", "1", Utf8("v1"));
        seed.Write("jobs", "2", Utf8("x"));
        seed.Commit(); // lsn 1

        var second = store.Begin();
        second.Write("jobs", "1", Utf8("v2"));
        second.Commit(); // lsn 2

        var lease = store.AcquireSnapshot(); // pins snapshot 2
        var third = store.Begin();
        third.Write("jobs", "1", Utf8("v3"));
        third.Write("jobs", "2", null); // a tombstone
        third.Commit(); // lsn 3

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
        Assert.Equal("v3", Text(reader.Read("jobs", "1")));
        Assert.Null(reader.Read("jobs", "2"));
        reader.Rollback();
    }

    [Fact]
    public void DisposingAnUnfinishedTransaction_RollsItBack_AndReleasesItsRow()
    {
        using var store = new MvccStore(_logPath);
        using (var abandoned = store.Begin())
        {
            abandoned.Write("jobs", "1", Utf8("never-committed"));
        }

        Assert.Equal(0, store.OpenTransactions);
        using var next = store.Begin();
        Assert.Null(next.Read("jobs", "1"));
        next.Write("jobs", "1", Utf8("taken-over")); // no conflict: the abandoned claim is gone too
        next.Commit();
        Assert.Equal("taken-over", ReadAtLatest(store, "jobs", "1"));
    }

    [Fact]
    public void TheStore_IsResolvedThroughDependencyInjection_AsTheInterface()
    {
        using var provider = new ServiceCollection()
            .AddMvccStore(_logPath)
            .BuildServiceProvider();

        var store = provider.GetRequiredService<IMvccStore>();
        using var transaction = store.Begin();
        transaction.Write("jobs", "1", Utf8("through-di"));
        transaction.Commit();

        Assert.Equal("through-di", ReadAtLatest(store, "jobs", "1"));
        Assert.Same(store, provider.GetRequiredService<IMvccStore>()); // one store per container
    }

    [Fact]
    public void DropTable_RemovesTheRowsDurably_AndAReopenNeverResurrectsThem()
    {
        using (var store = new MvccStore(_logPath))
        {
            using (var seed = store.Begin())
            {
                seed.Write("jobs", "1", Utf8("a"));
                seed.Write("jobs", "2", Utf8("b"));
                seed.Write("other", "1", Utf8("kept"));
                seed.Commit();
            }

            var dropLsn = store.DropTable("jobs");
            Assert.True(dropLsn > 0);
            Assert.Equal("kept", ReadAtLatest(store, "other", "1"));

            using var reader = store.Begin();
            Assert.Null(reader.Read("jobs", "1"));
            reader.Rollback();
        }

        using var reopened = new MvccStore(_logPath);
        using var afterReopen = reopened.Begin();
        Assert.Null(afterReopen.Read("jobs", "1"));
        Assert.Null(afterReopen.Read("jobs", "2"));
        Assert.Equal("kept", Text(afterReopen.Read("other", "1")));

        // The name is free again: a new row of the same table is exactly what was written.
        afterReopen.Write("jobs", "1", Utf8("fresh"));
        afterReopen.Commit();
        Assert.Equal("fresh", ReadAtLatest(reopened, "jobs", "1"));
    }

    [Fact]
    public void TheLogIsTheWal_EveryCommitCarriesItsTransactionIdAndCommitLsn_AcrossAReopen()
    {
        using (var store = new MvccStore(_logPath))
        {
            using (var first = store.Begin())
            {
                Assert.Equal(1, first.Id);
                Assert.Equal(0, first.SnapshotLsn);
                first.Write("jobs", "1", Utf8("a"));
                Assert.Equal(1, first.Commit());
                Assert.Equal(1, store.LastCommitLsn);
            }

            using var second = store.Begin();
            Assert.Equal(2, second.Id);
            Assert.Equal(1, second.SnapshotLsn);
            second.Write("jobs", "2", Utf8("b"));
            Assert.Equal(2, second.Commit());
            Assert.Equal(2, store.LastCommitLsn);
        }

        // The watermark, the next transaction id and the next LSN all come back from the log itself: the log is the
        // write-ahead record of every commit, not a side file.
        using var reopened = new MvccStore(_logPath);
        Assert.Equal(2, reopened.LastCommitLsn);
        using var third = reopened.Begin();
        Assert.Equal(3, third.Id);
        Assert.Equal(2, third.SnapshotLsn);
        third.Write("jobs", "3", Utf8("c"));
        Assert.Equal(3, third.Commit());
        Assert.Equal("a", ReadAtLatest(reopened, "jobs", "1"));
        Assert.Equal("c", ReadAtLatest(reopened, "jobs", "3"));
    }

    [Fact]
    public void DropTable_WithAnOpenTransactionOrLease_IsRefused()
    {
        using var store = new MvccStore(_logPath);
        var transaction = store.Begin();
        Assert.Throws<InvalidOperationException>(() => store.DropTable("jobs"));
        transaction.Rollback();

        var lease = store.AcquireSnapshot();
        Assert.Throws<InvalidOperationException>(() => store.DropTable("jobs"));
        lease.Dispose();

        // With nothing open the drop is accepted (and an unknown table is simply empty afterwards).
        Assert.True(store.DropTable("jobs") > 0);
    }
}
