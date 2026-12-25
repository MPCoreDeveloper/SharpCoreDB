// <copyright file="MvccSpikeEngineTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Text;

namespace SharpCoreDB.Tests.Mvcc;

/// <summary>
/// The spike's proof for requirement R-CW (<c>docs/storage/CONCURRENT_WRITERS_REQUIREMENT.md</c>, design in
/// <c>docs/storage/MVCC_ENGINE_DESIGN.md</c>): the rules that make R1–R4 hold — snapshot visibility, commit-LSN
/// ordering, first-committer-wins per row — and that a commit which returned is the one a reopen finds.
/// </summary>
public sealed class MvccSpikeEngineTests : IDisposable
{
    private readonly string _walPath =
        Path.Combine(Path.GetTempPath(), $"scdb_mvcc_spike_{Guid.NewGuid():N}.wal");

    public void Dispose()
    {
        try
        {
            if (File.Exists(_walPath))
            {
                File.Delete(_walPath);
            }
        }
        catch (IOException)
        {
            // best effort
        }
    }

    [Fact]
    public void R1_TwoTransactionsWritingDifferentRows_BothMakeProgressAndCommit()
    {
        using var engine = new MvccSpikeEngine();
        var first = engine.Begin();
        var second = engine.Begin();

        // Neither write waits for the other transaction: the conflict is a row, not the store.
        engine.Set(first, "jobs", "1", "claimed-by-one");
        engine.Set(second, "jobs", "2", "claimed-by-two");

        engine.Commit(first);
        engine.Commit(second);

        var reader = engine.Begin();
        Assert.Equal("claimed-by-one", engine.Read(reader, "jobs", "1"));
        Assert.Equal("claimed-by-two", engine.Read(reader, "jobs", "2"));
        engine.Rollback(reader);
    }

    [Fact]
    public void R1_TwentyConcurrentTransactions_EachOnItsOwnRow_AllCommitAndAllAreVisible()
    {
        using var engine = new MvccSpikeEngine();

        Parallel.For(0, 20, i =>
        {
            var tx = engine.Begin();
            engine.Set(tx, "u", i.ToString(System.Globalization.CultureInfo.InvariantCulture), "done");
            engine.Commit(tx);
        });

        var reader = engine.Begin();
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal("done", engine.Read(reader, "u", i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        Assert.Equal(20, engine.LastCommitLsn);
        engine.Rollback(reader);
    }

    [Fact]
    public void R2_AReaderIsNotBlockedByAnOpenWriter_AndSeesItsSnapshot()
    {
        using var engine = new MvccSpikeEngine();
        var seed = engine.Begin();
        engine.Set(seed, "jobs", "1", "old");
        engine.Commit(seed);

        var writer = engine.Begin();
        engine.Set(writer, "jobs", "1", "new"); // open, not committed

        // The reader does not wait for the writer, and sees the committed value of its snapshot.
        var reader = engine.Begin();
        Assert.Equal("old", engine.Read(reader, "jobs", "1"));

        engine.Commit(writer);

        // The reader's snapshot was taken before that commit: it still sees the old version.
        Assert.Equal("old", engine.Read(reader, "jobs", "1"));

        // A transaction begun after the commit sees the new one.
        var after = engine.Begin();
        Assert.Equal("new", engine.Read(after, "jobs", "1"));

        engine.Rollback(after);
        engine.Rollback(reader);
    }

    [Fact]
    public void R3_CommitOfOneTransaction_DoesNotWaitForAnotherOpenTransaction()
    {
        using var engine = new MvccSpikeEngine();
        var open = engine.Begin();
        engine.Set(open, "jobs", "1", "still-open"); // holds row 1, uncommitted

        // A second transaction writes another row and commits while the first is still open.
        var second = engine.Begin();
        engine.Set(second, "jobs", "2", "committed");
        var commitLsn = engine.Commit(second);

        Assert.True(commitLsn > 0);
        var reader = engine.Begin();
        Assert.Equal("committed", engine.Read(reader, "jobs", "2"));
        Assert.Null(engine.Read(reader, "jobs", "1")); // the open transaction's write is not visible

        engine.Rollback(reader);
        engine.Rollback(open);
    }

    [Fact]
    public void R4_WritersOfTheSameRow_ConflictIsConfinedToThatRow()
    {
        using var engine = new MvccSpikeEngine();
        var first = engine.Begin();
        engine.Set(first, "jobs", "1", "one");

        var second = engine.Begin();
        var conflict = Assert.Throws<MvccWriteConflictException>(() => engine.Set(second, "jobs", "1", "two"));
        Assert.Equal("jobs", conflict.Table);
        Assert.Equal("1", conflict.Key);

        // The same transaction still writes any other row, and the store is not blocked.
        engine.Set(second, "jobs", "2", "two");
        engine.Commit(second);

        // Once the first transaction ends, the row is free again — the refusal rolled nothing back.
        engine.Rollback(first);
        var third = engine.Begin();
        engine.Set(third, "jobs", "1", "three");
        engine.Commit(third);

        var reader = engine.Begin();
        Assert.Equal("three", engine.Read(reader, "jobs", "1"));
        Assert.Equal("two", engine.Read(reader, "jobs", "2"));
        engine.Rollback(reader);
    }

    [Fact]
    public void Rollback_DiscardsTheWrites_AndReleasesTheRow()
    {
        using var engine = new MvccSpikeEngine();
        var seed = engine.Begin();
        engine.Set(seed, "jobs", "1", "old");
        engine.Commit(seed);
        var versionsAfterSeed = engine.VersionCount;

        var writer = engine.Begin();
        engine.Set(writer, "jobs", "1", "rolled-back");
        Assert.Equal("rolled-back", engine.Read(writer, "jobs", "1")); // reads its own write
        engine.Rollback(writer);

        Assert.Equal(versionsAfterSeed, engine.VersionCount);
        var reader = engine.Begin();
        Assert.Equal("old", engine.Read(reader, "jobs", "1"));
        engine.Rollback(reader);
    }

    [Fact]
    public void Crash_ACommittedTransactionIsOnDisk_AnOpenOneIsNot()
    {
        // A kill -9 leaves the WAL as it stands: a commit that returned (flushed) is there, an open transaction never
        // wrote a record. The engine instance is simply dropped here — that is the whole crash.
        using (var first = new MvccSpikeEngine(_walPath))
        {
            var committed = first.Begin();
            first.Set(committed, "jobs", "1", "acknowledged");
            first.Commit(committed);

            var open = first.Begin();
            first.Set(open, "jobs", "2", "never-committed");
        }

        using var reopened = new MvccSpikeEngine(_walPath);
        var reader = reopened.Begin();
        Assert.Equal("acknowledged", reopened.Read(reader, "jobs", "1"));
        Assert.Null(reopened.Read(reader, "jobs", "2"));
        reopened.Rollback(reader);

        Assert.Equal(1, reopened.LastCommitLsn);
    }

    [Fact]
    public void Crash_ATornLastRecord_IsDiscarded_AndTheNextWriteStillLands()
    {
        using (var first = new MvccSpikeEngine(_walPath))
        {
            var committed = first.Begin();
            first.Set(committed, "jobs", "1", "acknowledged");
            first.Commit(committed);
        }

        // A record cut in half by a kill: appended after the last good one, no newline.
        File.AppendAllText(_walPath, "W 9 am9icw== amk=", Encoding.UTF8);

        using (var reopened = new MvccSpikeEngine(_walPath))
        {
            var reader = reopened.Begin();
            Assert.Equal("acknowledged", reopened.Read(reader, "jobs", "1"));
            Assert.Null(reopened.Read(reader, "jobs", "9")); // the torn record's row does not exist
            reopened.Rollback(reader);

            // Recovery terminated the torn record, so the next commit appends as its own record and survives.
            var next = reopened.Begin();
            reopened.Set(next, "jobs", "2", "after-recovery");
            reopened.Commit(next);
        }

        using var third = new MvccSpikeEngine(_walPath);
        var check = third.Begin();
        Assert.Equal("acknowledged", third.Read(check, "jobs", "1"));
        Assert.Equal("after-recovery", third.Read(check, "jobs", "2"));
        third.Rollback(check);
    }

    [Fact]
    public void Reopen_AppliesCommitsInLsnOrder_SoTheLatestVersionWins()
    {
        using (var first = new MvccSpikeEngine(_walPath))
        {
            var one = first.Begin();
            first.Set(one, "jobs", "1", "v1");
            first.Commit(one);

            var two = first.Begin();
            first.Set(two, "jobs", "1", "v2");
            first.Commit(two);
        }

        using var reopened = new MvccSpikeEngine(_walPath);
        var reader = reopened.Begin();
        Assert.Equal("v2", reopened.Read(reader, "jobs", "1"));
        Assert.Equal(2, reopened.LastCommitLsn);
        reopened.Rollback(reader);
    }
}
