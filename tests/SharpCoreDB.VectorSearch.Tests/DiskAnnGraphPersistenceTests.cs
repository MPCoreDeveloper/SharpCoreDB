// <copyright file="DiskAnnGraphPersistenceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch.Tests;

using System.Text;
using SharpCoreDB.Interfaces;
using SharpCoreDB.VectorSearch.Index;

/// <summary>
/// Issue #961 — a built DISKANN graph is stored as its sealed graph component (<c>ToGraphBytes</c> /
/// <c>FromGraphBytes</c>) and restored into a live index, and every refusal leaves no index behind so the query falls
/// back to a scan instead of trusting a graph that could not be read.
/// </summary>
public sealed class DiskAnnGraphPersistenceTests
{
    private const string Column = "embedding";

    [Fact]
    public void TrySerialize_ForDiskAnn_IsTheSealedGraphComponent()
    {
        using var manager = NewManager();
        manager.BuildIndex(Table(24), "docs", Column, VectorIndexType.DiskAnn);

        var payload = manager.TrySerialize("docs", Column);

        Assert.NotNull(payload);
        Assert.Equal(
            DiskAnnIndex.GraphMagic.ToArray(),
            payload!.AsSpan(0, DiskAnnIndex.GraphMagic.Length).ToArray());
        Assert.True(payload.Length > DiskAnnIndex.GraphHeaderSize);
    }

    [Fact]
    public void RestoredGraph_AnswersTheSameNeighbours_WithoutRebuilding()
    {
        using var manager = NewManager();
        var table = Table(24);
        manager.BuildIndex(table, "docs", Column, VectorIndexType.DiskAnn);
        var payload = manager.TrySerialize("docs", Column);

        using var restored = NewManager();
        Assert.True(restored.LoadSerialized(table, "docs", Column, "DISKANN", payload!));

        var original = Assert.IsType<DiskAnnIndex>(manager.GetIndex("docs", Column));
        var graph = Assert.IsType<DiskAnnIndex>(restored.GetIndex("docs", Column));
        Assert.Equal(original.Count, graph.Count);

        // Restored, not rebuilt: the graph came out of the bytes (the build counter stays at the one build the bytes
        // already paid for — issue #961 T016).
        Assert.Equal(1, graph.GraphBuildCount);

        float[] query = [0.1f, 0.2f, 0.3f, 0.4f];
        var expected = original.Search(query, 5).Select(result => (result.Id, Math.Round(result.Distance, 5))).ToArray();
        var actual = graph.Search(query, 5).Select(result => (result.Id, Math.Round(result.Distance, 5))).ToArray();
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void LoadSerialized_WithAForeignMagic_ReturnsFalseAndLeavesNoIndex()
    {
        using var manager = NewManager();
        var foreign = Encoding.ASCII.GetBytes("SCDNDG99" + new string('x', 64));

        Assert.False(manager.LoadSerialized(Table(4), "docs", Column, "DISKANN", foreign));
        Assert.False(manager.HasIndex("docs", Column));
    }

    [Fact]
    public void LoadSerialized_WithATruncatedGraph_ReturnsFalseAndLeavesNoIndex()
    {
        using var manager = NewManager();
        manager.BuildIndex(Table(24), "docs", Column, VectorIndexType.DiskAnn);
        var payload = manager.TrySerialize("docs", Column)!;
        var truncated = payload[..(payload.Length / 2)];

        using var restored = NewManager();
        Assert.False(restored.LoadSerialized(Table(24), "docs", Column, "DISKANN", truncated));
        Assert.False(restored.HasIndex("docs", Column));
    }

    [Fact]
    public void FlatIndex_HasNoStoredForm_AndIsNeverRestored()
    {
        using var manager = NewManager();
        manager.BuildIndex(Table(24), "docs", Column, VectorIndexType.Flat);

        Assert.Null(manager.TrySerialize("docs", Column));
        Assert.False(manager.LoadSerialized(Table(24), "docs", Column, "FLAT", [1, 2, 3]));
    }

    [Fact]
    public void DescribeEngine_NamesTheEngineAndRevisionOfEveryIndexKind()
    {
        using var manager = NewManager();
        var optimizer = new VectorQueryOptimizer(manager);

        var diskAnn = new VectorIndexIdentity(DiskAnnIndex.EngineId, DiskAnnIndex.EngineRevision);

        // The identity an artifact is stamped with and compared against (#961): the declared spelling does not matter.
        Assert.Equal(diskAnn, optimizer.DescribeEngine("DISKANN"));
        Assert.Equal(diskAnn, optimizer.DescribeEngine("diskann"));
        Assert.Equal(new VectorIndexIdentity(HnswIndex.EngineId, HnswIndex.EngineRevision), optimizer.DescribeEngine("HNSW"));
        Assert.Equal(new VectorIndexIdentity(FlatIndex.EngineId, FlatIndex.EngineRevision), optimizer.DescribeEngine("FLAT"));
        Assert.Null(optimizer.DescribeEngine("BM25"));
    }

    private static VectorIndexManager NewManager() => new(new VectorSearchOptions());

    private static FakeVectorTable Table(int rows) => new(4, rows);
}
