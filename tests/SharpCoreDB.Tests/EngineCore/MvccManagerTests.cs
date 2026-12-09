// <copyright file="MvccManagerTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.EngineCore;

using System;
using System.Linq;
using SharpCoreDB.MVCC;
using Xunit;

/// <summary>
/// Pins <see cref="MvccManager{TKey,TData}"/>'s read/write contract (issue #630, the <c>MVCC/**</c> part of the
/// <c>engine-core</c> slice): what a transaction sees after an insert, an update and a delete, and what an older
/// snapshot keeps seeing.
/// </summary>
public sealed class MvccManagerTests
{
    private sealed record Row(string Value);

    [Fact]
    public void InsertThenCommit_IsVisibleToALaterTransaction()
    {
        using var manager = new MvccManager<int, Row>();
        var writer = manager.BeginTransaction();
        manager.Insert(1, new Row("a"), writer);
        manager.CommitTransaction(writer);

        using var reader = manager.BeginTransaction();

        Assert.Equal("a", manager.Get(1, reader)?.Value);
        Assert.Single(manager.Scan(reader));
        Assert.Single(manager.GetMany([1, 2], reader));
    }

    [Fact]
    public void ATransactionThatStartedEarlier_DoesNotSeeALaterInsert()
    {
        using var manager = new MvccManager<int, Row>();
        using var early = manager.BeginTransaction();

        var writer = manager.BeginTransaction();
        manager.Insert(1, new Row("a"), writer);
        manager.CommitTransaction(writer);

        Assert.Null(manager.Get(1, early));
    }

    [Fact]
    public void InsertInAReadOnlyTransaction_Throws()
    {
        using var manager = new MvccManager<int, Row>();
        using var readOnly = manager.BeginTransaction(isReadOnly: true);

        Assert.Throws<InvalidOperationException>(() => manager.Insert(1, new Row("a"), readOnly));
        Assert.Throws<InvalidOperationException>(() => manager.Update(1, new Row("b"), readOnly));
        Assert.Throws<InvalidOperationException>(() => manager.Delete(1, readOnly));
    }

    [Fact]
    public void UpdateThenCommit_IsVisibleToALaterTransaction()
    {
        using var manager = new MvccManager<int, Row>();
        var writer = manager.BeginTransaction();
        manager.Insert(1, new Row("a"), writer);
        manager.CommitTransaction(writer);

        var updater = manager.BeginTransaction();
        Assert.True(manager.Update(1, new Row("b"), updater));
        manager.CommitTransaction(updater);

        using var reader = manager.BeginTransaction();

        Assert.Equal("b", manager.Get(1, reader)?.Value);
    }

    [Fact]
    public void UpdateOfAMissingKey_ReturnsFalse()
    {
        using var manager = new MvccManager<int, Row>();
        using var writer = manager.BeginTransaction();

        Assert.False(manager.Update(42, new Row("b"), writer));
    }

    [Fact]
    public void DeleteThenCommit_HidesTheRowFromALaterTransaction()
    {
        using var manager = new MvccManager<int, Row>();
        var writer = manager.BeginTransaction();
        manager.Insert(1, new Row("a"), writer);
        manager.CommitTransaction(writer);

        var deleter = manager.BeginTransaction();
        Assert.True(manager.Delete(1, deleter));
        manager.CommitTransaction(deleter);

        using var reader = manager.BeginTransaction();

        // A deleted row must not come back: it is exactly what a reader after the commit must not see.
        Assert.Null(manager.Get(1, reader));
        Assert.Empty(manager.Scan(reader));
    }

    [Fact]
    public void Delete_KeepsTheRowVisibleToAnOlderSnapshot()
    {
        using var manager = new MvccManager<int, Row>();
        var writer = manager.BeginTransaction();
        manager.Insert(1, new Row("a"), writer);
        manager.CommitTransaction(writer);

        using var older = manager.BeginTransaction();

        var deleter = manager.BeginTransaction();
        manager.Delete(1, deleter);
        manager.CommitTransaction(deleter);

        Assert.Equal("a", manager.Get(1, older)?.Value);
    }

    [Fact]
    public void Vacuum_CollectsAVersionNoSnapshotCanSee()
    {
        using var manager = new MvccManager<int, Row>();
        var writer = manager.BeginTransaction();
        manager.Insert(1, new Row("a"), writer);
        manager.CommitTransaction(writer);

        var deleter = manager.BeginTransaction();
        manager.Delete(1, deleter);
        manager.CommitTransaction(deleter);

        // One more commit moves the horizon past the tombstone's version, which is what a vacuum collects — a version
        // exactly *at* the horizon is kept, because a snapshot taken there could still need it.
        manager.CommitTransaction(manager.BeginTransaction());

        Assert.True(manager.Vacuum() >= 1);
    }

    [Fact]
    public void GetStatistics_ReportsKeysVersionsAndTheClock()
    {
        using var manager = new MvccManager<int, Row>();
        var writer = manager.BeginTransaction();
        manager.Insert(1, new Row("a"), writer);
        manager.Insert(2, new Row("b"), writer);
        manager.CommitTransaction(writer);

        var statistics = manager.GetStatistics();

        Assert.Equal(2, statistics.TotalKeys);
        Assert.Equal(2, statistics.TotalVersions);
        Assert.True(statistics.CurrentVersion >= 1);
        Assert.Equal(0, statistics.ActiveTransactions);
    }
}
