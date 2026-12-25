// <copyright file="MvccTableTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Storage.Mvcc;

namespace SharpCoreDB.Tests.Mvcc;

/// <summary>
/// The proof of <see cref="MvccTable"/> — the <c>ITable</c> the SQL layer speaks, on the MVCC row store
/// (phase 2b-2 of requirement R-CW, <c>docs/storage/MVCC_ENGINE_DESIGN.md</c>): a transaction's writes are visible
/// to it and hidden from everyone else until it commits, a reader is never blocked by an open writer, two
/// transactions on different rows both commit, and the conflict is the contested row.
/// </summary>
public sealed class MvccTableTests : IDisposable
{
    private readonly string _logPath =
        Path.Combine(Path.GetTempPath(), $"scdb_mvcc_table_{Guid.NewGuid():N}.mvcc");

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

    private static Dictionary<string, object> Row(long id, string value) =>
        new(StringComparer.OrdinalIgnoreCase) { ["id"] = id, ["v"] = value };

    // The table evaluates WHERE with the engine's shared SqlWhereEvaluator over its own schema (no injected
    // evaluator, no shadow Table): these helpers only build the table.
    private static MvccTable CreateTable(MvccStore store) =>
        new(store, "items", ["id", "v"], [DataType.Integer, DataType.String], primaryKeyIndex: 0);


    [Fact]
    public void Insert_OutsideATransaction_CommitsAtOnceAndIsReadBack()
    {
        using var store = new MvccStore(_logPath);
        var table = CreateTable(store);

        table.Insert(Row(1, "a"));

        var row = Assert.Single(table.Select());
        Assert.Equal("a", row["v"]);
        Assert.Equal(1L, Convert.ToInt64(table.FindByPrimaryKey(1L)!["id"]));
        Assert.Equal(1L, table.GetCachedRowCount());
    }

    [Fact]
    public void InATransaction_WritesAreVisibleToIt_AndHiddenFromEveryoneElseUntilCommit()
    {
        using var store = new MvccStore(_logPath);
        var table = CreateTable(store);
        var transaction = store.Begin();

        using (MvccContext.Use(transaction))
        {
            table.Insert(Row(1, "a"));
            Assert.Single(table.Select());
            Assert.NotNull(table.FindByPrimaryKey(1L));
        }

        // Outside the scope the row is not there yet: it is uncommitted.
        Assert.Empty(table.Select());
        Assert.Null(table.FindByPrimaryKey(1L));

        // And another transaction that began before the commit does not see it either.
        var other = store.Begin();
        using (MvccContext.Use(other))
        {
            Assert.Empty(table.Select());
        }

        transaction.Commit();
        other.Rollback();

        Assert.Single(table.Select());
        Assert.NotNull(table.FindByPrimaryKey(1L));
    }

    [Fact]
    public void SnapshotIsolation_AReaderTransactionKeepsItsSnapshotAfterALaterCommit()
    {
        using var store = new MvccStore(_logPath);
        var table = CreateTable(store);
        table.Insert(Row(1, "a"));

        var reader = store.Begin();
        table.Update("id = 1", new Dictionary<string, object> { ["v"] = "b" });

        using (MvccContext.Use(reader))
        {
            var row = Assert.Single(table.Select());
            Assert.Equal("a", row["v"]);
        }

        // A new read (its own lease) sees the commit.
        Assert.Equal("b", Assert.Single(table.Select())["v"]);
        reader.Rollback();
    }

    [Fact]
    public void R2_AnOpenWriter_DoesNotBlockAReader_AndItsWriteAppearsOnCommit()
    {
        using var store = new MvccStore(_logPath);
        var table = CreateTable(store);
        table.Insert(Row(1, "a"));

        var writer = store.Begin();
        using (MvccContext.Use(writer))
        {
            table.Update("id = 1", new Dictionary<string, object> { ["v"] = "uncommitted" });
            Assert.Equal("uncommitted", Assert.Single(table.Select())["v"]);
        }

        // The reader runs while the writer is still open: no lock, and no uncommitted value.
        Assert.Equal("a", Assert.Single(table.Select())["v"]);

        writer.Commit();
        Assert.Equal("uncommitted", Assert.Single(table.Select())["v"]);
    }

    [Fact]
    public void R1_TwoTransactionsOnDifferentRows_BothCommit()
    {
        using var store = new MvccStore(_logPath);
        var table = CreateTable(store);
        table.Insert(Row(1, "one"));
        table.Insert(Row(2, "two"));

        var first = store.Begin();
        var second = store.Begin();

        using (MvccContext.Use(first))
        {
            table.Update("id = 1", new Dictionary<string, object> { ["v"] = "first" });
        }

        using (MvccContext.Use(second))
        {
            table.Update("id = 2", new Dictionary<string, object> { ["v"] = "second" });
        }

        first.Commit();
        second.Commit();

        var rows = table.Select(orderBy: "id");
        Assert.Equal(new[] { "first", "second" }, rows.Select(row => (string)row["v"]));
    }

    [Fact]
    public void R4_TwoTransactionsOnTheSameRow_TheSecondWriteIsTheRowConflict()
    {
        using var store = new MvccStore(_logPath);
        var table = CreateTable(store);
        table.Insert(Row(1, "a"));

        var first = store.Begin();
        var second = store.Begin();
        using (MvccContext.Use(first))
        {
            table.Update("id = 1", new Dictionary<string, object> { ["v"] = "first" });
        }

        using (MvccContext.Use(second))
        {
            var conflict = Assert.Throws<MvccWriteConflictException>(
                () => table.Update("id = 1", new Dictionary<string, object> { ["v"] = "second" }));
            Assert.Equal("items", conflict.Table);
            Assert.Equal("1", conflict.Key);
        }

        second.Rollback();
        first.Commit();
        Assert.Equal("first", Assert.Single(table.Select())["v"]);
    }

    [Fact]
    public void APinnedSnapshotScope_KeepsTheReaderOnItsMoment_WhileWritersCommit()
    {
        using var store = new MvccStore(_logPath);
        var table = CreateTable(store);
        table.Insert(Row(1, "a"));

        using (var snapshot = store.AcquireSnapshot())
        {
            table.Update("id = 1", new Dictionary<string, object> { ["v"] = "b" });

            using (MvccContext.Use(snapshot))
            {
                Assert.Equal("a", Assert.Single(table.Select())["v"]);
                Assert.Equal("a", table.FindByPrimaryKey(1L)!["v"]);
            }
        }

        Assert.Equal("b", Assert.Single(table.Select())["v"]);
    }

    [Fact]
    public void Delete_AndDeleteByPrimaryKey_RemoveTheRow()
    {
        using var store = new MvccStore(_logPath);
        var table = CreateTable(store);
        table.InsertBatch([Row(1, "a"), Row(2, "b"), Row(3, "c")]);

        table.Delete("v = 'b'");
        Assert.True(table.DeleteByPrimaryKey(3L));
        Assert.False(table.DeleteByPrimaryKey(3L));

        var remaining = Assert.Single(table.Select());
        Assert.Equal("a", remaining["v"]);
    }

    [Fact]
    public void UpdateByPrimaryKey_RewritesTheRow_AndReportsWhetherItExisted()
    {
        using var store = new MvccStore(_logPath);
        var table = CreateTable(store);
        table.Insert(Row(1, "a"));

        Assert.True(table.UpdateByPrimaryKey(1L, new Dictionary<string, object> { ["v"] = "b" }));
        Assert.False(table.UpdateByPrimaryKey(99L, new Dictionary<string, object> { ["v"] = "x" }));
        Assert.Equal("b", table.FindByPrimaryKey(1L)!["v"]);
    }

    [Fact]
    public void Rollback_DiscardsWhatTheTransactionWrote()
    {
        using var store = new MvccStore(_logPath);
        var table = CreateTable(store);
        table.Insert(Row(1, "a"));

        var transaction = store.Begin();
        using (MvccContext.Use(transaction))
        {
            table.Insert(Row(2, "b"));
            table.Delete("id = 1");
            Assert.Single(table.Select());
        }

        transaction.Rollback();

        var row = Assert.Single(table.Select());
        Assert.Equal("a", row["v"]);
    }

    [Fact]
    public void Select_FiltersWithTheEvaluator_AndOrdersByAColumn()
    {
        using var store = new MvccStore(_logPath);
        var table = CreateTable(store);
        table.Insert(Row(1, "b"));
        table.Insert(Row(2, "b"));
        table.Insert(Row(3, "c"));

        Assert.Equal(2, table.Select(where: "v = 'b'").Count);
        Assert.Equal(new[] { "c", "b" }, table.Select(orderBy: "v", asc: false).Select(row => (string)row["v"]).Take(2));
        Assert.Equal(new[] { "b", "b", "c" }, table.Select(orderBy: "v").Select(row => (string)row["v"]));
    }

    [Fact]
    public void Where_IsTheEnginesSharedEvaluator_NoInjectedEvaluatorAndNoShadowTable()
    {
        using var store = new MvccStore(_logPath);
        var table = new MvccTable(store, "items", ["id", "v"], [DataType.Integer, DataType.String], primaryKeyIndex: 0);
        table.Insert(Row(1, "alpha"));
        table.Insert(Row(2, "beta"));
        table.Insert(Row(3, "gamma"));

        // The shapes the single-writer table answers, answered here by the same code (SqlWhereEvaluator): comparison,
        // a range on the key, LIKE, IN, IS NULL and a compound AND/OR.
        Assert.Equal("alpha", Assert.Single(table.Select(where: "v = 'alpha'"))["v"]);
        Assert.Equal(2, table.Select(where: "id >= 2").Count);
        Assert.Equal(2, table.Select(where: "v LIKE 'b%' OR v LIKE 'g%'").Count);
        Assert.Equal("beta", Assert.Single(table.Select(where: "id IN (2, 9)"))["v"]);
        Assert.Empty(table.Select(where: "v IS NULL"));
    }

    [Fact]
    public void ATableWithoutAnExplicitPrimaryKey_IsRefusedAtConstruction()
    {
        using var store = new MvccStore(_logPath);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new MvccTable(store, "items", ["id", "v"], [DataType.Integer, DataType.String], primaryKeyIndex: -1));
    }

    [Fact]
    public void AnIndex_AnswersLookupsAcrossWrites_AndReportsItsStatistics()
    {
        using var store = new MvccStore(_logPath);
        var table = CreateTable(store);
        table.Insert(Row(1, "a"));
        table.Insert(Row(2, "b"));
        table.Insert(Row(3, "a"));

        table.CreateHashIndex("v");
        Assert.True(table.HasHashIndex("v"));
        Assert.False(table.HasHashIndex("id"));
        Assert.Equal(
            ["1", "3"],
            table.FindByIndex("v", "a").Select(row => Convert.ToString(row["id"])!).OrderBy(static id => id, StringComparer.Ordinal));

        // A write makes the next lookup rebuild the map, so the new row is found...
        table.Insert(Row(4, "a"));
        Assert.Equal(3, table.FindByIndex("v", "a").Count);

        // ...and a row that left the value is no longer returned for it.
        table.Update("v = 'a'", new Dictionary<string, object> { ["v"] = "c" });
        Assert.Empty(table.FindByIndex("v", "a"));
        Assert.Equal(3, table.FindByIndex("v", "c").Count);

        var statistics = table.GetHashIndexStatistics("v")!.Value;
        Assert.Equal(2, statistics.UniqueKeys);   // "b" and "c"
        Assert.Equal(4, statistics.TotalRows);
        Assert.Equal(2d, statistics.AvgRowsPerKey);
    }

    [Fact]
    public void AnIndex_SeesATransactionsOwnWrites_AndNotAConcurrentWriters()
    {
        using var store = new MvccStore(_logPath);
        var table = CreateTable(store);
        table.CreateHashIndex("v");
        table.Insert(Row(1, "a"));
        Assert.Single(table.FindByIndex("v", "a"));

        using var writer = store.Begin();
        using (MvccContext.Use(writer))
        {
            table.Insert(Row(2, "a"));
            Assert.Equal(2, table.FindByIndex("v", "a").Count);
        }

        // The uncommitted row is in nobody else's answer.
        Assert.Single(table.FindByIndex("v", "a"));

        writer.Commit();
        Assert.Equal(2, table.FindByIndex("v", "a").Count);
    }

    [Fact]
    public void AUniqueIndex_IsRefused_AndAnIndexCanBeRemoved()
    {
        using var store = new MvccStore(_logPath);
        var table = CreateTable(store);
        table.Insert(Row(1, "a"));

        Assert.Throws<NotSupportedException>(() => table.CreateHashIndex("ix_v", "v", isUnique: true));
        Assert.False(table.HasHashIndex("v"));

        table.CreateBTreeIndex("ix_v", "v");
        Assert.True(table.HasIndex("ix_v"));
        Assert.True(table.HasIndex("v"));
        Assert.Single(table.FindByIndex("v", "a"));

        Assert.True(table.RemoveIndexDefinition("ix_v"));
        Assert.False(table.HasIndex("v"));
        // Without an index the lookup scans instead of failing.
        Assert.Single(table.FindByIndex("v", "a"));
        Assert.Null(table.GetHashIndexStatistics("v"));
    }
}
