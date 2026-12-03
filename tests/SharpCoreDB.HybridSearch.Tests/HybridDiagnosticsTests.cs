// <copyright file="HybridDiagnosticsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Search.Lexical;
using SharpCoreDB.VectorSearch;
using SharpCoreDB.VectorSearch.Index;
using Xunit;

namespace SharpCoreDB.HybridSearch.Tests;

/// <summary>
/// M3 — a fused list must stay explainable per leg: which leg produced what, and why a leg produced
/// nothing. A leg that did not run reports no diagnostics, and an engine that cannot explain itself
/// reports null rather than a zero that reads as "measured, and it was none".
/// </summary>
public class HybridDiagnosticsTests
{
    private const int Dimensions = 4;

    private static FullTextIndex Lexical() => new FullTextIndex()
        .Tap(index => index.Add(1, "the city and its press"))
        .Tap(index => index.Add(2, "boston tea destroyed"))
        .Tap(index => index.Add(3, "a travel narrative"));

    private static FlatIndex Vector()
    {
        var index = new FlatIndex(Dimensions, DistanceFunction.Cosine);
        index.Add(1, [1f, 0f, 0f, 0f]);
        index.Add(2, [0f, 1f, 0f, 0f]);
        index.Add(3, [0f, 0f, 1f, 0f]);
        return index;
    }

    [Fact]
    public void Search_ReportsBothLegsDiagnostics()
    {
        using FlatIndex vector = Vector();
        var engine = new HybridSearchEngine(Lexical(), vector);

        HybridSearchResult result = engine.Search("boston tea", [0f, 1f, 0f, 0f], 3);

        Assert.NotNull(result.LexicalDiagnostics);
        Assert.NotNull(result.VectorDiagnostics);
        Assert.Equal(result.LexicalCandidateCount, result.LexicalDiagnostics!.Accepted);
        Assert.Equal(result.VectorCandidateCount, result.VectorDiagnostics!.Accepted);
        Assert.Equal(1, result.LexicalDiagnostics.Fetched);
        Assert.True(result.VectorDiagnostics.DistanceComputations > 0);
    }

    [Fact]
    public void Search_WithAZeroWeightLeg_ReportsNoDiagnosticsForThatLeg()
    {
        using FlatIndex vector = Vector();
        var engine = new HybridSearchEngine(
            Lexical(),
            vector,
            new HybridSearchOptions { FusionAlpha = 0.0 });

        HybridSearchResult result = engine.Search("boston tea", [0f, 1f, 0f, 0f], 3);

        Assert.Null(result.LexicalDiagnostics);
        Assert.NotNull(result.VectorDiagnostics);
        Assert.Equal(0, result.LexicalCandidateCount);
    }

    [Fact]
    public void Search_WithAnHnswLeg_ReportsItsDiagnostics()
    {
        using var hnsw = new HnswIndex(HnswConfig.Default(Dimensions), seed: 3);
        hnsw.Add(1, [1f, 0f, 0f, 0f]);
        hnsw.Add(2, [0f, 1f, 0f, 0f]);
        var engine = new HybridSearchEngine(Lexical(), hnsw);

        HybridSearchResult result = engine.Search("boston tea", [0f, 1f, 0f, 0f], 3);

        Assert.NotNull(result.VectorDiagnostics);
        Assert.True(result.VectorDiagnostics!.Visited > 0);
        Assert.Equal(result.VectorCandidateCount, result.VectorDiagnostics.Accepted);
    }

    [Fact]
    public void Search_WithAnEngineThatCannotExplainItself_ReportsNoVectorDiagnostics()
    {
        using var opaque = new OpaqueVectorIndex(Dimensions);
        opaque.Add(1, [1f, 0f, 0f, 0f]);
        opaque.Add(2, [0f, 1f, 0f, 0f]);
        var engine = new HybridSearchEngine(Lexical(), opaque);

        HybridSearchResult result = engine.Search("boston tea", [0f, 1f, 0f, 0f], 3);

        Assert.Null(result.VectorDiagnostics);
        Assert.NotNull(result.LexicalDiagnostics);
        Assert.True(result.VectorCandidateCount > 0, "the vector leg still ran; it just cannot explain itself");
    }

    /// <summary>A vector index that deliberately implements only the search contract.</summary>
    private sealed class OpaqueVectorIndex(int dimensions) : IVectorIndex
    {
        private readonly FlatIndex _inner = new(dimensions, DistanceFunction.Cosine);

        public VectorIndexType IndexType => VectorIndexType.Flat;

        public int Count => _inner.Count;

        public int Dimensions => _inner.Dimensions;

        public DistanceFunction DistanceFunction => _inner.DistanceFunction;

        public long EstimatedMemoryBytes => _inner.EstimatedMemoryBytes;

        public void Add(long id, ReadOnlySpan<float> vector) => _inner.Add(id, vector);

        public bool Remove(long id) => _inner.Remove(id);

        public IReadOnlyList<VectorSearchResult> Search(ReadOnlySpan<float> query, int k) => _inner.Search(query, k);

        public void Clear() => _inner.Clear();

        public void Dispose() => _inner.Dispose();
    }
}

/// <summary>Small fluent helper so the fixtures read as a pipeline.</summary>
internal static class TestTapExtensions
{
    /// <summary>Apply a side effect and return the value.</summary>
    public static T Tap<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
