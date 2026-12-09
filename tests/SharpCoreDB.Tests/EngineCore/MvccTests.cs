// <copyright file="MvccTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.EngineCore;

using System;
using System.Linq;
using SharpCoreDB.MVCC;
using Xunit;

/// <summary>
/// Pins the MVCC module (issue #630, the <c>MVCC/**</c> part of the <c>engine-core</c> mutation slice): the visibility
/// rules of a versioned row, the version chain and the transaction state machine. The module had no tests at all, which
/// is why the slice's <c>test-case-filter</c> could not be scoped.
/// </summary>
public sealed class MvccTests
{
    private sealed record Row(string Value);

    [Fact]
    public void VersionedRow_CreatedAfterTheSnapshot_IsNotVisible()
    {
        var row = new VersionedRow<Row>(new Row("v"), Version: 5);

        Assert.False(row.IsVisibleTo(4));
    }

    [Fact]
    public void VersionedRow_CreatedAtTheSnapshot_IsVisible()
    {
        var row = new VersionedRow<Row>(new Row("v"), Version: 5);

        Assert.True(row.IsVisibleTo(5));
        Assert.True(row.IsVisibleTo(6));
    }

    [Fact]
    public void VersionedRow_DeletedAtOrBeforeTheSnapshot_IsNotVisible()
    {
        var row = new VersionedRow<Row>(new Row("v"), Version: 1, DeletedVersion: 5);

        Assert.False(row.IsVisibleTo(5));
        Assert.False(row.IsVisibleTo(6));
    }

    [Fact]
    public void VersionedRow_DeletedAfterTheSnapshot_IsStillVisible()
    {
        var row = new VersionedRow<Row>(new Row("v"), Version: 1, DeletedVersion: 5);

        Assert.True(row.IsVisibleTo(4));
    }

    [Fact]
    public void VersionedRow_MarkDeleted_KeepsTheDataAndRecordsTheVersion()
    {
        var row = new VersionedRow<Row>(new Row("v"), Version: 1);

        var deleted = row.MarkDeleted(7);

        Assert.Same(row.Data, deleted.Data);
        Assert.Equal(7, deleted.DeletedVersion);
        Assert.Equal(1, deleted.Version);
        Assert.Null(row.DeletedVersion); // the original instance is unchanged
    }

    [Fact]
    public void VersionedRow_Update_CreatesANewVersionWithoutADeletionMarker()
    {
        var row = new VersionedRow<Row>(new Row("old"), Version: 1, DeletedVersion: 4);

        var updated = row.Update(new Row("new"), newVersion: 9);

        Assert.Equal("new", updated.Data.Value);
        Assert.Equal(9, updated.Version);
        Assert.Null(updated.DeletedVersion);
    }

    [Fact]
    public void VersionChain_GetVisibleVersion_ReturnsTheLatestVisibleVersion()
    {
        var chain = new VersionChain<Row>();
        chain.AddVersion(new VersionedRow<Row>(new Row("v1"), 1));
        chain.AddVersion(new VersionedRow<Row>(new Row("v2"), 2));

        Assert.Equal("v2", chain.GetVisibleVersion(2)?.Data.Value);
        Assert.Equal("v1", chain.GetVisibleVersion(1)?.Data.Value);
        Assert.Null(chain.GetVisibleVersion(0));
    }

    [Fact]
    public void VersionChain_CountsAndReturnsEveryVersion()
    {
        var chain = new VersionChain<Row>();
        chain.AddVersion(new VersionedRow<Row>(new Row("v1"), 1));
        chain.AddVersion(new VersionedRow<Row>(new Row("v2"), 2));

        Assert.Equal(2, chain.Count);
        Assert.Equal([1L, 2L], chain.GetAllVersions().Select(version => version.Version).ToArray());
    }

    [Fact]
    public void VersionChain_RemoveOldVersions_DropsOnlyVersionsBelowTheHorizon()
    {
        var chain = new VersionChain<Row>();
        chain.AddVersion(new VersionedRow<Row>(new Row("old"), 1, DeletedVersion: 2));
        chain.AddVersion(new VersionedRow<Row>(new Row("alive"), 3));

        var removed = chain.RemoveOldVersions(oldestActiveVersion: 5);

        Assert.Equal(1, removed);
        Assert.Equal(1, chain.Count);
        Assert.Equal("alive", chain.GetAllVersions()[0].Data.Value);
    }

    [Fact]
    public void MvccTransaction_CommitAndAbort_MoveTheStateMachine()
    {
        var committed = new MvccTransaction(transactionId: 1, snapshotVersion: 3);
        committed.Commit(commitVersion: 4);
        Assert.Equal(TransactionState.Committed, committed.State);
        Assert.Equal(4, committed.CommitVersion);

        var aborted = new MvccTransaction(transactionId: 2, snapshotVersion: 3);
        aborted.Abort();
        Assert.Equal(TransactionState.Aborted, aborted.State);
    }

    [Fact]
    public void MvccTransaction_CommitTwice_Throws()
    {
        var transaction = new MvccTransaction(transactionId: 1, snapshotVersion: 1);
        transaction.Commit(2);

        Assert.Throws<InvalidOperationException>(() => transaction.Commit(3));
        Assert.Throws<InvalidOperationException>(() => transaction.Abort());
    }

    [Fact]
    public void MvccTransaction_Dispose_AbortsAnActiveTransactionAndNotifies()
    {
        MvccTransaction? disposed = null;
        var transaction = new MvccTransaction(transactionId: 1, snapshotVersion: 1, onDispose: tx => disposed = tx);

        transaction.Dispose();

        Assert.Equal(TransactionState.Aborted, transaction.State);
        Assert.Same(transaction, disposed);
    }
}
