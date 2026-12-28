// <copyright file="VectorIndexManagerWriteTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch.Tests;

using SharpCoreDB.Interfaces;

/// <summary>
/// Issue #963, T024: the manager translates a row key to the index id through the id → row-key map (issue #962) and
/// writes the vector there — and on anything it cannot apply it <b>drops</b> the live index, so the next query scans
/// instead of answering from a stale graph.
/// <para>
/// Driven through <see cref="IVectorQueryOptimizer.OnRowChanged"/> / <see cref="IVectorQueryOptimizer.OnRowRemoved"/>,
/// the members a write path calls, over a <see cref="FakeVectorTable"/> that keeps the assertion on the manager's
/// contract: the id space, the map, and what happens when one of them cannot serve the change.
/// </para>
/// </summary>
public sealed class VectorIndexManagerWriteTests
{
    private const string TableName = "docs";
    private const string Column = "embedding";

    [Fact]
    public void Write_OfAnExistingKey_ReplacesTheVectorAtItsId()
    {
        using var manager = new VectorIndexManager(new VectorSearchOptions());
        var optimizer = new VectorQueryOptimizer(manager);
        var table = new FakeVectorTable(ThreeVectors());
        manager.BuildIndex(table, TableName, Column, VectorIndexType.Flat);

        optimizer.OnRowChanged(table, TableName, 1L, new float[] { 0.02f, 0.03f, 0.04f });

        Assert.True(manager.HasIndex(TableName, Column));
        Assert.Equal(1, manager.GetIndex(TableName, Column)!.Search([0.02f, 0.03f, 0.04f], 1)[0].Id);
        Assert.Equal(3, manager.GetIndex(TableName, Column)!.Count);
    }

    [Fact]
    public void Write_OfANewKey_AppendsAnIdAndIsSearchable()
    {
        using var manager = new VectorIndexManager(new VectorSearchOptions());
        var optimizer = new VectorQueryOptimizer(manager);
        var table = new FakeVectorTable(ThreeVectors());
        manager.BuildIndex(table, TableName, Column, VectorIndexType.Flat);

        // A key the map never saw takes the next id: the index grows rather than losing the row.
        optimizer.OnRowChanged(table, TableName, 9L, new float[] { 0.9f, 0.1f, 0.0f });

        var index = manager.GetIndex(TableName, Column)!;
        Assert.Equal(4, index.Count);
        Assert.Equal(3, index.Search([0.9f, 0.1f, 0.0f], 1)[0].Id);
    }

    [Fact]
    public void Write_OfANullVector_RemovesOnlyThatRowsVector()
    {
        using var manager = new VectorIndexManager(new VectorSearchOptions());
        var optimizer = new VectorQueryOptimizer(manager);
        var table = new FakeVectorTable(ThreeVectors());
        manager.BuildIndex(table, TableName, Column, VectorIndexType.Flat);

        // An UPDATE that clears the embedding: the index must stop answering with a vector the row no longer holds.
        optimizer.OnRowChanged(table, TableName, 0L, null);

        Assert.Equal(2, manager.GetIndex(TableName, Column)!.Count);
        Assert.DoesNotContain(
            manager.GetIndex(TableName, Column)!.Search([1.0f, 0.0f, 0.0f], 3),
            hit => hit.Id == 0);
    }

    [Fact]
    public void Removal_StopsTheIndexAnsweringWithTheRow()
    {
        using var manager = new VectorIndexManager(new VectorSearchOptions());
        var optimizer = new VectorQueryOptimizer(manager);
        var table = new FakeVectorTable(ThreeVectors());
        manager.BuildIndex(table, TableName, Column, VectorIndexType.Flat);

        optimizer.OnRowRemoved(table, TableName, 2L);

        var index = manager.GetIndex(TableName, Column)!;
        Assert.Equal(2, index.Count);
        Assert.DoesNotContain(index.Search([0.0f, 0.0f, 1.0f], 3), hit => hit.Id == 2);
    }

    [Fact]
    public void Write_ToAnIndexWithNoRowKeyMap_DropsTheLiveIndex()
    {
        using var manager = new VectorIndexManager(new VectorSearchOptions());
        var optimizer = new VectorQueryOptimizer(manager);

        // A table with no key: the build records no id → row-key map, so no id of the index can be tied to a row.
        var table = new FakeVectorTable(3, 3, primaryKeyIndex: -1);
        manager.BuildIndex(table, TableName, Column, VectorIndexType.Flat);
        Assert.True(manager.HasIndex(TableName, Column));

        optimizer.OnRowChanged(table, TableName, 1L, new float[] { 0.5f, 0.5f, 0.5f });

        // Dropped, not guessed: the next query scans instead of answering from an id space nobody can resolve.
        Assert.False(manager.HasIndex(TableName, Column));
    }

    [Fact]
    public void Write_OfAVectorTheEngineRefuses_DropsTheLiveIndex()
    {
        using var manager = new VectorIndexManager(new VectorSearchOptions());
        var optimizer = new VectorQueryOptimizer(manager);
        var table = new FakeVectorTable(ThreeVectors());
        manager.BuildIndex(table, TableName, Column, VectorIndexType.Flat);

        // A NaN makes every distance comparison false; the engines refuse it, and an index that cannot take the row in
        // must not keep answering for it.
        optimizer.OnRowChanged(table, TableName, 0L, new float[] { float.NaN, 0.0f, 0.0f });

        Assert.False(manager.HasIndex(TableName, Column));
    }

    [Fact]
    public void Write_OfAVectorOfTheWrongDimension_IsSkippedLikeTheBuildSkipsIt()
    {
        using var manager = new VectorIndexManager(new VectorSearchOptions());
        var optimizer = new VectorQueryOptimizer(manager);
        var table = new FakeVectorTable(ThreeVectors());
        manager.BuildIndex(table, TableName, Column, VectorIndexType.Flat);

        // The build holds only the rows whose vector fits the index (VectorIndexManager.Populate); a later write of a
        // vector that does not fit is skipped the same way instead of dropping an index that still answers correctly.
        optimizer.OnRowChanged(table, TableName, 0L, new float[] { 1.0f, 0.0f });

        Assert.True(manager.HasIndex(TableName, Column));
        Assert.Equal(3, manager.GetIndex(TableName, Column)!.Count);
    }

    [Fact]
    public void Write_ToATableWithTwoVectorIndexes_DropsThemRatherThanGuessTheColumn()
    {
        using var manager = new VectorIndexManager(new VectorSearchOptions());
        var optimizer = new VectorQueryOptimizer(manager);
        var table = new FakeVectorTable(ThreeVectors());
        manager.BuildIndex(table, TableName, Column, VectorIndexType.Flat);
        manager.BuildIndex(table, TableName, "second_embedding", VectorIndexType.Flat);

        optimizer.OnRowChanged(table, TableName, 1L, new float[] { 0.5f, 0.5f, 0.5f });

        // The hook carries one vector and no column name: with two indexes the value could belong to either, and a
        // neighbour list from the wrong column is worse than the scan.
        Assert.False(manager.HasIndex(TableName, Column));
        Assert.False(manager.HasIndex(TableName, "second_embedding"));
    }

    [Fact]
    public void IsIndexInStep_IsTrueForTheTableItWasBuiltFrom_AndFalseForARowItNeverSaw()
    {
        using var manager = new VectorIndexManager(new VectorSearchOptions());
        var optimizer = new VectorQueryOptimizer(manager);
        var table = new FakeVectorTable(ThreeVectors());
        manager.BuildIndex(table, TableName, Column, VectorIndexType.Flat);

        Assert.True(optimizer.IsIndexInStep(table, TableName, Column));

        // The index now holds a row the table does not: it has fallen behind, so no artifact may be stamped with the
        // table's current fingerprint on close.
        optimizer.OnRowChanged(table, TableName, 99L, new float[] { 0.3f, 0.3f, 0.3f });

        Assert.False(optimizer.IsIndexInStep(table, TableName, Column));
    }

    /// <summary>Three well-separated vectors the fake table (and therefore the build) holds.</summary>
    /// <returns>The vectors.</returns>
    private static float[][] ThreeVectors() =>
    [
        [1.0f, 0.0f, 0.0f],
        [0.0f, 1.0f, 0.0f],
        [0.0f, 0.0f, 1.0f],
    ];
}
