// <copyright file="CandidateDiagnosticsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Cases ported from munarium-datastore diagnostics.rs.
// </copyright>

using SharpCoreDB.Diagnostics;
using SharpCoreDB.VectorSearch;
using SharpCoreDB.VectorSearch.Index;
using Xunit;

namespace SharpCoreDB.VectorSearch.Tests;

/// <summary>
/// M3 — a search that cannot explain its own result list is untunable. These cases pin that the exact
/// scan reports a full scan, the beam search reports its work and whether it was cut or exhausted, and
/// that the diagnosed call returns exactly what the plain call returns.
/// </summary>
public class CandidateDiagnosticsTests
{
    private static FlatIndex Flat()
    {
        var index = new FlatIndex(4);
        index.Add(1, [1f, 0f, 0f, 0f]);
        index.Add(2, [0f, 1f, 0f, 0f]);
        index.Add(3, [0f, 0f, 1f, 0f]);
        return index;
    }

    private static DiskAnnIndex DiskAnn()
    {
        var index = new DiskAnnIndex(DiskAnnConfig.Default(4));
        for (int i = 1; i <= 8; i++)
        {
            var vector = new float[4];
            vector[(i - 1) % 4] = 1f;
            vector[(i % 3)] += 0.1f * i;
            index.Add(i, vector);
        }

        return index;
    }

    [Fact]
    public void FlatIndex_SearchDiagnosed_ReportsAFullScan()
    {
        using FlatIndex index = Flat();

        CandidateBatch<VectorSearchResult> batch = index.SearchDiagnosed([1f, 0f, 0f, 0f], 2);

        Assert.Equal(2, batch.Count);
        Assert.Equal(2, batch.Diagnostics.Requested);
        Assert.Equal(3, batch.Diagnostics.Fetched);
        Assert.Equal(2, batch.Diagnostics.Accepted);
        Assert.Equal(1, batch.Diagnostics.Rejected);
        Assert.Equal("rank_cutoff", batch.Diagnostics.RejectionReason);
        Assert.Equal(3, batch.Diagnostics.DistanceComputations);
        Assert.True(batch.Diagnostics.Exhausted);
    }

    [Fact]
    public void FlatIndex_SearchDiagnosed_WithKLargerThanTheIndex_CutsNothing()
    {
        using FlatIndex index = Flat();

        CandidateBatch<VectorSearchResult> batch = index.SearchDiagnosed([1f, 0f, 0f, 0f], 10);

        Assert.Equal(3, batch.Count);
        Assert.Equal(3, batch.Diagnostics.Accepted);
        Assert.Equal(0, batch.Diagnostics.Rejected);
        Assert.Null(batch.Diagnostics.RejectionReason);
    }

    [Fact]
    public void DiskAnnIndex_SearchDiagnosed_ReportsTheWorkItDid()
    {
        using DiskAnnIndex index = DiskAnn();

        CandidateBatch<VectorSearchResult> batch = index.SearchDiagnosed([1f, 0f, 0f, 0f], 3);

        Assert.Equal(3, batch.Count);
        Assert.True(batch.Diagnostics.Visited > 0, "the traversal must report the nodes it marked");
        Assert.True(
            batch.Diagnostics.DistanceComputations >= batch.Diagnostics.Visited,
            $"every visited node is at least one distance computation ({batch.Diagnostics.DistanceComputations} vs {batch.Diagnostics.Visited})");

        // The beam is max(request, the configured floor), and the diagnostics name the width that ran.
        int expectedBeam = Math.Max(3, index.Config.QuerySearchListSize);
        Assert.Equal(expectedBeam, batch.Diagnostics.SearchList);
        Assert.NotNull(batch.Diagnostics.Exhausted);
    }

    [Fact]
    public void DiskAnnIndex_SearchDiagnosed_OnAnEmptyIndex_IsExhaustedNotCut()
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(4));

        CandidateBatch<VectorSearchResult> batch = index.SearchDiagnosed([1f, 0f, 0f, 0f], 3);

        Assert.Empty(batch.Candidates);
        Assert.Equal(0, batch.Diagnostics.Fetched);
        Assert.Equal(0, batch.Diagnostics.Accepted);
        Assert.True(batch.Diagnostics.Exhausted);
        Assert.Equal(0, batch.Diagnostics.DistanceComputations);
    }

    [Fact]
    public void ABeamWiderThanTheRequest_IsReported()
    {
        using DiskAnnIndex index = DiskAnn();

        CandidateBatch<VectorSearchResult> batch = index.SearchDiagnosed([1f, 0f, 0f, 0f], 2, searchListSize: 5);

        Assert.Equal(5, batch.Diagnostics.SearchList);
        Assert.Equal(5, batch.Diagnostics.CandidateLimit);
        Assert.Equal(2, batch.Diagnostics.Requested);
    }

    [Fact]
    public void HnswIndex_SearchDiagnosed_ReportsTheWorkItDid()
    {
        using var index = new HnswIndex(HnswConfig.Default(4), seed: 3);
        for (int i = 1; i <= 8; i++)
        {
            var vector = new float[4];
            vector[(i - 1) % 4] = 1f;
            vector[i % 3] += 0.1f * i;
            index.Add(i, vector);
        }

        CandidateBatch<VectorSearchResult> batch = index.SearchDiagnosed([1f, 0f, 0f, 0f], 3);

        Assert.Equal(3, batch.Count);
        Assert.True(batch.Diagnostics.Visited > 0, "the traversal must report the nodes it examined");
        Assert.True(
            batch.Diagnostics.DistanceComputations >= batch.Diagnostics.Visited,
            $"every examined node is at least one distance computation ({batch.Diagnostics.DistanceComputations} vs {batch.Diagnostics.Visited})");
        Assert.True(batch.Diagnostics.SearchList >= 3);
        Assert.NotNull(batch.Diagnostics.Exhausted);
    }

    [Fact]
    public void HnswIndex_SearchDiagnosed_OnAnEmptyIndex_IsExhausted()
    {
        using var index = new HnswIndex(HnswConfig.Default(4), seed: 3);

        CandidateBatch<VectorSearchResult> batch = index.SearchDiagnosed([1f, 0f, 0f, 0f], 3);

        Assert.Empty(batch.Candidates);
        Assert.Equal(0, batch.Diagnostics.Fetched);
        Assert.True(batch.Diagnostics.Exhausted);
    }

    [Fact]
    public void HnswIndex_DiagnosedSearch_ReturnsTheSameCandidatesAsThePlainSearch()
    {
        using var index = new HnswIndex(HnswConfig.Default(4), seed: 3);
        index.Add(1, [1f, 0f, 0f, 0f]);
        index.Add(2, [0f, 1f, 0f, 0f]);
        index.Add(3, [0.9f, 0.1f, 0f, 0f]);

        IReadOnlyList<VectorSearchResult> plain = index.Search([1f, 0f, 0f, 0f], 2);
        IReadOnlyList<VectorSearchResult> diagnosed = index.SearchDiagnosed([1f, 0f, 0f, 0f], 2).Candidates;

        Assert.Equal(plain.Select(static hit => hit.Id).ToArray(), diagnosed.Select(static hit => hit.Id).ToArray());
    }

    [Fact]
    public void DiskAnnIndex_DiagnosedSearch_ReturnsTheSameCandidatesAsThePlainSearch()
    {
        using DiskAnnIndex index = DiskAnn();

        IReadOnlyList<VectorSearchResult> plain = index.Search([1f, 0f, 0f, 0f], 3);
        IReadOnlyList<VectorSearchResult> diagnosed = index.SearchDiagnosed([1f, 0f, 0f, 0f], 3).Candidates;

        Assert.Equal(plain.Select(static hit => hit.Id).ToArray(), diagnosed.Select(static hit => hit.Id).ToArray());
        Assert.Equal(plain[0].Distance, diagnosed[0].Distance);
    }
}
